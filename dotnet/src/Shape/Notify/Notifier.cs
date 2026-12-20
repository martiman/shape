using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Shape.Auth;
using Shape.Core;

namespace Shape.Notify;

/// <summary>
/// E-mail notifications: a rule is "run this mask, mail the rows". Two phases so a mail-server hiccup never loses
/// or duplicates a notification: <see cref="Enqueue"/> writes one <c>notification_outbox</c> row per recipient
/// (de-duplicated), <see cref="Deliver"/> sends the pending rows with retries.
///
/// Who sees what follows the API's rules: <c>To.Users</c> runs the mask AS each user with the claims their own
/// token would carry (row scopes, tenancy, mask roles), so a notification never contains a row that user could
/// not open. <c>To.Column</c> / <c>To.Emails</c> run once in the explicit <c>RunAs</c> context. Mirror of the PHP
/// <c>Shape\Notify\Notifier</c>.
/// </summary>
public sealed class Notifier
{
    private const int MaxRowsCap = 199;
    private static readonly Regex Ident = new("^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.Compiled);

    private readonly Database _db;
    private readonly BatchExecutor? _executor;
    private readonly LoginService? _login;
    private readonly IMailer _mailer;
    private readonly NotificationsConfig _cfg;
    private readonly string _usersTable;
    private readonly Func<long> _clock;

    /// <summary><c>Skipped</c> = de-duplicated mails, <c>Merged</c> = folded into a pending mail (coalescing), <c>Skips</c> = recipients left out by reason code.</summary>
    public sealed record RuleSummary(int Queued, int Skipped, int Merged, Dictionary<string, int> Skips, List<string> Errors);
    public sealed record EnqueueSummary(int Queued, int Skipped, int Merged, Dictionary<string, RuleSummary> Rules);
    public sealed record DeliverSummary(int Sent, int Failed, int Retry);

    private sealed record Batch(string To, List<Dictionary<string, object?>> Rows, int Total, int More, string? Skip = null);
    private sealed record Group(string To, List<Dictionary<string, object?>> Rows, int Total, int More, string CKey);

    public Notifier(Database db, BatchExecutor? executor, LoginService? login, IMailer mailer,
        NotificationsConfig cfg, string usersTable = "users", Func<long>? clock = null)
    {
        _db = db;
        _executor = executor;
        _login = login;
        _mailer = mailer;
        _cfg = cfg;
        _usersTable = usersTable;
        _clock = clock ?? (() => DateTimeOffset.UtcNow.ToUnixTimeSeconds());
    }

    public EnqueueSummary Enqueue(string? onlyRule = null, bool dryRun = false)
    {
        if (onlyRule != null && !_cfg.Rules.ContainsKey(onlyRule))
            throw new ArgumentException($"Unknown notification rule '{onlyRule}'. Known: {string.Join(", ", _cfg.Rules.Keys)}.");

        var rules = new Dictionary<string, RuleSummary>();
        int queued = 0, skipped = 0, merged = 0;
        foreach (var (name, rule) in _cfg.Rules)
        {
            if (onlyRule != null && name != onlyRule) continue;
            if (rule.Push && string.IsNullOrEmpty(rule.Mask)) continue;   // push-only rule: fed by Push()
            int q = 0, sk = 0, mg = 0;
            var skips = new Dictionary<string, int>();
            var errors = new List<string>();
            try
            {
                foreach (var batch in Batches(name, rule))
                {
                    if (batch.Skip != null)
                    {
                        skips[batch.Skip] = skips.GetValueOrDefault(batch.Skip) + 1;
                        if (!dryRun) RecordSkip(name, batch.To, batch.Skip, rule, batch.Rows);
                        continue;
                    }
                    foreach (var g in Groups(rule, batch))
                    {
                        switch (QueueGroup(name, rule, g, dryRun))
                        {
                            case "queued": q++; break;
                            case "merged": mg++; break;
                            default: sk++; break;
                        }
                    }
                }
            }
            catch (Exception e)
            {
                // One broken rule (bad mask, unknown param) must not stop the others.
                errors.Add(e is ApiException a ? a.ApiCode + ": " + a.Message : e.Message);
            }
            rules[name] = new RuleSummary(q, sk, mg, skips, errors);
            queued += q;
            skipped += sk;
            merged += mg;
        }
        return new EnqueueSummary(queued, skipped, merged, rules);
    }

    /// <summary>
    /// Feed a rule from application code instead of a mask ("this person should hear about these rows"). Uses the rule's
    /// template, <c>DelaySeconds</c>, <c>CoalesceKey</c> (merge with a pending mail), <c>RepeatDays</c> and <c>SubjectMany</c>.
    /// Declare such rules with <c>Push = true</c> (no mask); set <c>RepeatDays = 0</c> when every event must mail.
    /// Returns "queued" | "merged" | "skipped".
    /// </summary>
    public string Push(string rule, string to, List<Dictionary<string, object?>> rows, string? coalesce = null, int? delaySeconds = null)
    {
        var cfg = PushRule(rule);
        if (delaySeconds != null)   // per call, e.g. a delay kept in the app's settings
        {
            var copy = new NotificationRule
            {
                Mask = cfg.Mask, Params = cfg.Params, To = cfg.To, Key = cfg.Key, RepeatDays = cfg.RepeatDays, MaxRows = cfg.MaxRows, Subject = cfg.Subject,
                Intro = cfg.Intro, Outro = cfg.Outro, Columns = cfg.Columns, Labels = cfg.Labels, On = cfg.On, Send = cfg.Send, SubjectMany = cfg.SubjectMany, Render = cfg.Render,
                Push = cfg.Push, CoalesceKey = cfg.CoalesceKey, ExcludeActor = cfg.ExcludeActor, RecipientFilter = cfg.RecipientFilter, DelaySeconds = Math.Max(0, delaySeconds.Value)
            };
            cfg = copy;
        }
        to = to.Trim();
        if (rows.Count == 0 || !MimeMessage.IsEmail(to)) return "skipped";
        var ckey = coalesce ?? (string.IsNullOrEmpty(cfg.CoalesceKey) ? "" : Cell(rows[0].GetValueOrDefault(cfg.CoalesceKey)));
        return QueueGroup(rule, cfg, new Group(to, rows, rows.Count, 0, ckey), false);
    }

    /// <summary>Record that a recipient was deliberately left out (reason code of your choice); needs the extended outbox columns.</summary>
    public void Skip(string rule, string to, string reason, List<Dictionary<string, object?>>? rows = null) =>
        RecordSkip(rule, to, reason, PushRule(rule), rows ?? new());

    private NotificationRule PushRule(string rule) =>
        _cfg.Rules.TryGetValue(rule, out var r) ? r : throw new ArgumentException($"Unknown notification rule '{rule}'.");

    /// <summary>Split one recipient's rows into mails: one per distinct value of <c>CoalesceKey</c>, or a single one.</summary>
    private static List<Group> Groups(NotificationRule rule, Batch batch)
    {
        if (string.IsNullOrEmpty(rule.CoalesceKey)) return new() { new Group(batch.To, batch.Rows, batch.Total, batch.More, "") };
        var by = new Dictionary<string, List<Dictionary<string, object?>>>();
        foreach (var row in batch.Rows)
        {
            var k = Cell(row.GetValueOrDefault(rule.CoalesceKey));
            if (!by.TryGetValue(k, out var l)) by[k] = l = new();
            l.Add(row);
        }
        return by.Select(kv => new Group(batch.To, kv.Value, kv.Value.Count, 0, kv.Key)).ToList();
    }

    /// <summary>Queue (or merge into a pending mail, or de-duplicate) one mail: "queued" | "merged" | "skipped".</summary>
    private string QueueGroup(string name, NotificationRule rule, Group g, bool dryRun)
    {
        var delay = Math.Max(0, rule.DelaySeconds);
        var extended = delay > 0 || !string.IsNullOrEmpty(rule.CoalesceKey);

        if (extended)
        {
            var pending = FindPending(name, g.To, g.CKey);
            if (pending != null)
            {
                // Same recipient + key still waiting: fold the new rows into that mail (the window is fixed by the first event).
                var merged = MergeRows(pending.Value.Rows, g.Rows, rule.Key);
                var changed = !SameRows(merged, pending.Value.Rows);
                if (changed && !dryRun)
                {
                    var max = MaxRows(rule);
                    var mail = Render(name, rule, merged.Take(max).ToList(), merged.Count, Math.Max(0, merged.Count - max), g.CKey);
                    UpdatePending(pending.Value.Id, DedupeKey(name, g.To, rule, merged), mail, merged.Take(MaxRowsCap).ToList());
                }
                return "merged";
            }
        }

        var m = Render(name, rule, g.Rows, g.Total, g.More, g.CKey);
        var key = DedupeKey(name, g.To, rule, g.Rows);
        if (RecentlySent(name, g.To, key, rule.RepeatDays)) return "skipped";
        if (!dryRun) InsertOutbox(name, g.To, key, m, extended ? (_clock() + delay, g.CKey, g.Rows) : null);
        return "queued";
    }

    private static int MaxRows(NotificationRule rule) => Math.Max(1, Math.Min(MaxRowsCap, rule.MaxRows));

    private static List<Dictionary<string, object?>> MergeRows(List<Dictionary<string, object?>> old, List<Dictionary<string, object?>> add, string key)
    {
        var outRows = new List<Dictionary<string, object?>>();
        var index = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var row in old.Concat(add))
        {
            var id = row.TryGetValue(key, out var v) && v != null ? Convert.ToString(v, CultureInfo.InvariantCulture)! : Sha256(Json(row));
            if (index.TryGetValue(id, out var at)) outRows[at] = row;   // newer data for the same item wins, position kept
            else { index[id] = outRows.Count; outRows.Add(row); }
        }
        return outRows;
    }

    private static string Json(Dictionary<string, object?> row) => System.Text.Json.JsonSerializer.Serialize(row);

    private static bool SameRows(List<Dictionary<string, object?>> a, List<Dictionary<string, object?>> b) =>
        a.Count == b.Count && a.Zip(b).All(p => Json(p.First) == Json(p.Second));

    private (long Id, List<Dictionary<string, object?>> Rows)? FindPending(string rule, string to, string ckey)
    {
        var t = _db.QuoteIdentifier(Outbox());
        var res = _db.Run(
            $"SELECT id, rows_json FROM {t} WHERE rule = @r AND recipient = @to AND coalesce_key = @k AND status = 'pending' AND attempts = 0 ORDER BY id DESC",
            new() { ["r"] = rule, ["to"] = to, ["k"] = ckey });
        if (res.Rows.Count == 0) return null;
        var rows = new List<Dictionary<string, object?>>();
        var json = Convert.ToString(res.Rows[0][1]);
        if (!string.IsNullOrEmpty(json))
        {
            foreach (var el in System.Text.Json.JsonDocument.Parse(json).RootElement.EnumerateArray())
            {
                var o = new Dictionary<string, object?>(StringComparer.Ordinal);
                foreach (var p in el.EnumerateObject()) o[p.Name] = FromJson(p.Value);
                rows.Add(o);
            }
        }
        return (Convert.ToInt64(res.Rows[0][0], CultureInfo.InvariantCulture), rows);
    }

    private static object? FromJson(System.Text.Json.JsonElement e) => e.ValueKind switch
    {
        System.Text.Json.JsonValueKind.Null => null,
        System.Text.Json.JsonValueKind.True => true,
        System.Text.Json.JsonValueKind.False => false,
        System.Text.Json.JsonValueKind.Number => e.TryGetInt64(out var l) ? l : e.GetDouble(),
        System.Text.Json.JsonValueKind.String => e.GetString(),
        _ => e.GetRawText()
    };

    private void UpdatePending(long id, string dedupeKey, Mail mail, List<Dictionary<string, object?>> rows)
    {
        var t = _db.QuoteIdentifier(Outbox());
        _db.Exec($"UPDATE {t} SET dedupe_key = @k, subject = @s, body_text = @t, body_html = @h, rows_json = @j WHERE id = @id",
            new()
            {
                ["k"] = dedupeKey, ["s"] = mail.Subject.Length > 255 ? mail.Subject[..255] : mail.Subject,
                ["t"] = mail.Text, ["h"] = mail.Html, ["j"] = System.Text.Json.JsonSerializer.Serialize(rows), ["id"] = id
            });
    }

    /// <summary>Keep a trace of a recipient who was left out, once per <c>RepeatDays</c> per rule + recipient + reason + item set.</summary>
    private void RecordSkip(string name, string to, string reason, NotificationRule rule, List<Dictionary<string, object?>> rows)
    {
        to = MimeMessage.CleanHeader(to);
        if (to.Length > 190) to = to[..190];
        var key = DedupeKey(name, to, rule, rows, reason);
        if (RecentlySent(name, to, key, rule.RepeatDays)) return;
        var t = _db.QuoteIdentifier(Outbox());
        _db.Exec(
            $"INSERT INTO {t} (rule, recipient, dedupe_key, subject, body_text, body_html, status, attempts, skip_reason, rows_json, created_at) VALUES (@r, @to, @k, @s, '', NULL, 'skipped', 0, @why, @j, @now)",
            new() { ["r"] = name, ["to"] = to, ["k"] = key, ["s"] = name.Length > 255 ? name[..255] : name, ["why"] = reason, ["j"] = System.Text.Json.JsonSerializer.Serialize(rows.Take(MaxRowsCap).ToList()), ["now"] = Now() });
    }

    /// <summary>
    /// Event trigger: evaluate the rules whose <c>On</c> matches a committed change, then (unless a rule says
    /// <c>Send = "later"</c>) deliver the queue right away. Never throws: the mutation has already been committed
    /// and a failed mail simply stays pending for the next cron run.
    /// </summary>
    public (int Queued, int Sent) OnChanges(IReadOnlyList<BatchExecutor.Change> changes)
    {
        int queued = 0, sent = 0;
        var sendNow = false;
        foreach (var (name, rule) in _cfg.Rules)
        {
            if (!Matches(rule, changes)) continue;
            var s = Enqueue(name);
            queued += s.Queued;
            sendNow |= s.Queued > 0 && !string.Equals(rule.Send, "later", StringComparison.OrdinalIgnoreCase);
        }
        if (sendNow)
        {
            try { sent = Deliver().Sent; }
            catch { /* stays pending */ }
        }
        return (queued, sent);
    }

    private static bool Matches(NotificationRule rule, IReadOnlyList<BatchExecutor.Change> changes)
    {
        if (rule.On == null) return false;
        foreach (var c in changes)
        {
            if ((rule.On.Tables.Count == 0 || rule.On.Tables.Contains(c.Table))
                && (rule.On.Actions.Count == 0 || rule.On.Actions.Contains(c.Action)))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Send pending outbox rows whose <c>send_after</c> has passed (rules with <c>DelaySeconds</c> hold their mail until then).
    /// <paramref name="maxSeconds"/> stops early once that much wall time was spent; the rest stays pending.
    /// </summary>
    public DeliverSummary Deliver(bool dryRun = false, int limit = 100, double? maxSeconds = null)
    {
        int sent = 0, failed = 0, retry = 0;
        var maxAttempts = Math.Max(1, _cfg.MaxAttempts);
        var t = _db.QuoteIdentifier(Outbox());
        var due = _cfg.UsesExtendedOutbox ? " AND (send_after IS NULL OR send_after <= @now)" : "";
        var p = new Dictionary<string, object?> { ["max"] = maxAttempts };
        if (due.Length > 0) p["now"] = Now();
        var res = _db.Run(
            $"SELECT id, recipient, subject, body_text, body_html, attempts FROM {t} WHERE status = 'pending' AND attempts < @max{due} ORDER BY id", p);
        var n = 0;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        foreach (var row in res.Rows)
        {
            if (++n > limit || (maxSeconds != null && sw.Elapsed.TotalSeconds >= maxSeconds)) break;
            var id = row[0];
            var attempts = Convert.ToInt32(row[5], CultureInfo.InvariantCulture);
            if (dryRun) { sent++; continue; }
            try
            {
                _mailer.Send(Convert.ToString(row[1])!, Convert.ToString(row[2])!, Convert.ToString(row[3])!,
                    row[4] == null ? null : Convert.ToString(row[4]));
                _db.Exec($"UPDATE {t} SET status = 'sent', attempts = attempts + 1, sent_at = @now, last_error = NULL WHERE id = @id",
                    new() { ["now"] = Now(), ["id"] = id });
                sent++;
            }
            catch (Exception e)
            {
                var a = attempts + 1;
                var final = a >= maxAttempts;
                var msg = e.Message.Length > 500 ? e.Message[..500] : e.Message;
                _db.Exec($"UPDATE {t} SET status = @st, attempts = @a, last_error = @err WHERE id = @id",
                    new() { ["st"] = final ? "failed" : "pending", ["a"] = a, ["err"] = msg, ["id"] = id });
                if (final) failed++; else retry++;
            }
        }
        return new DeliverSummary(sent, failed, retry);
    }

    // ── recipients ────────────────────────────────────────────────────

    private IEnumerable<Batch> Batches(string name, NotificationRule rule)
    {
        if (_executor == null || _login == null)
            throw new InvalidOperationException("Rules with a mask need the executor and login service (this Notifier was built for Push only).");
        if (string.IsNullOrEmpty(rule.Mask))
            throw new ArgumentException($"Rule '{name}' needs a 'Mask'.");
        var maxRows = Math.Max(1, Math.Min(MaxRowsCap, rule.MaxRows));
        var to = rule.To;

        if (to.Users != null)
        {
            var actorCol = string.IsNullOrEmpty(rule.ExcludeActor) ? null : rule.ExcludeActor;
            foreach (var (email, why) in UserEmails(to.Users))
            {
                if (why != null)
                {
                    if (_cfg.SkipLog) yield return new Batch(email, new(), 0, 0, why);
                    continue;
                }
                var ctx = _login!.AuthContextForEmail(email);
                if (ctx == null) continue;
                var (rows, more) = RunMask(rule.Mask, rule.Params, ctx, maxRows);
                if (rows.Count == 0) continue;
                if (rule.RecipientFilter != null && !PassesFilter(rule.RecipientFilter, ctx))
                {
                    yield return new Batch(email, rows, rows.Count, more, "filter");
                    continue;
                }
                if (actorCol != null)
                {
                    var me = Convert.ToString(ctx.GetValueOrDefault("id"), CultureInfo.InvariantCulture) ?? "";
                    var kept = rows.Where(r => !(r.TryGetValue(actorCol, out var v) && v != null && Convert.ToString(v, CultureInfo.InvariantCulture) == me)).ToList();
                    if (kept.Count == 0)
                    {
                        yield return new Batch(email, rows, rows.Count, more, "actor");
                        continue;
                    }
                    rows = kept;
                }
                yield return new Batch(email, rows, rows.Count + more, more);
            }
            yield break;
        }

        if (to.RunAs == null || string.IsNullOrEmpty(to.RunAs.GetValueOrDefault("role")?.ToString()))
            throw new ArgumentException($"Rule '{name}': 'To.Column' / 'To.Emails' need 'RunAs' with a role (the context the mask runs in).");

        // The context is explicit config; the system id keeps created_by / audit stamps recognisable.
        var runAs = new Dictionary<string, object?>(to.RunAs);
        runAs.TryAdd("id", 0);
        runAs.TryAdd("sub", "notifications");
        runAs.TryAdd("email", "notifications@localhost");
        var (all, moreRows) = RunMask(rule.Mask, rule.Params, runAs, MaxRowsCap);

        if (!string.IsNullOrEmpty(to.Column))
        {
            var groups = new Dictionary<string, List<Dictionary<string, object?>>>();
            foreach (var row in all)
            {
                var addr = (row.GetValueOrDefault(to.Column)?.ToString() ?? "").Trim().ToLowerInvariant();
                if (addr.Length > 0 && MimeMessage.IsEmail(addr))
                {
                    if (!groups.TryGetValue(addr, out var g)) groups[addr] = g = new();
                    g.Add(row);
                }
            }
            foreach (var (addr, g) in groups)
            {
                var shown = g.Take(maxRows).ToList();
                yield return new Batch(addr, shown, g.Count, g.Count - shown.Count);
            }
            yield break;
        }

        if (to.Emails != null)
        {
            if (all.Count == 0) yield break;
            var shown = all.Take(maxRows).ToList();
            foreach (var addr in to.Emails)
            {
                var a = (addr ?? "").Trim();
                if (MimeMessage.IsEmail(a))
                    yield return new Batch(a, shown, all.Count + moreRows, all.Count + moreRows - shown.Count);
            }
            yield break;
        }

        throw new ArgumentException($"Rule '{name}': 'To' must be one of Users / Column / Emails.");
    }

    /// <summary>Recipients of a <c>To.Users</c> rule with the reason each is left out (null = mail them): inactive, opted_out, no_email.</summary>
    private List<(string Email, string? Why)> UserEmails(UserRecipients cfg)
    {
        var where = new List<string> { "1 = 1" };
        var p = new Dictionary<string, object?>();
        if (cfg.Roles.Count > 0)
        {
            var names = cfg.Roles.Select((r, i) => "@role" + i).ToList();
            where.Add($"role IN ({string.Join(", ", names)})");
            for (var i = 0; i < cfg.Roles.Count; i++) p["role" + i] = cfg.Roles[i];
        }
        var optSel = "1";
        if (!string.IsNullOrEmpty(cfg.OptoutColumn))
        {
            if (!Ident.IsMatch(cfg.OptoutColumn)) throw new ArgumentException($"Invalid OptoutColumn '{cfg.OptoutColumn}'.");
            optSel = _db.QuoteIdentifier(cfg.OptoutColumn);   // a user who switched it off is skipped
        }
        if (!Ident.IsMatch(_usersTable)) throw new ArgumentException($"Invalid users table '{_usersTable}'.");
        var res = _db.Run($"SELECT email, is_active, {optSel} FROM {_db.QuoteIdentifier(_usersTable)} WHERE {string.Join(" AND ", where)} ORDER BY id", p);
        var list = new List<(string, string?)>();
        foreach (var r in res.Rows)
        {
            var e = (Convert.ToString(r[0]) ?? "").Trim();
            string? why = null;
            if (Convert.ToInt32(r[1], CultureInfo.InvariantCulture) != 1) why = "inactive";
            else if (r[2] != null && Convert.ToInt32(r[2], CultureInfo.InvariantCulture) == 0 || r[2] == null) why = "opted_out";
            else if (!MimeMessage.IsEmail(e)) why = "no_email";
            list.Add((e, why));
        }
        return list;
    }

    /// <summary><c>RecipientFilter</c>: a mask run AS the recipient; passes when it returns a row whose first column is truthy.</summary>
    private bool PassesFilter(RecipientFilter f, Dictionary<string, object?> ctx)
    {
        if (string.IsNullOrEmpty(f.Mask)) throw new ArgumentException("'RecipientFilter' needs a 'Mask'.");
        var (rows, _) = RunMask(f.Mask, f.Params, ctx, 1);
        if (rows.Count == 0) return false;
        var first = rows[0].Values.FirstOrDefault();
        return first switch
        {
            null => false,
            bool b => b,
            string str => str != "" && str != "0",
            _ => Convert.ToDouble(first, CultureInfo.InvariantCulture) != 0
        };
    }

    private (List<Dictionary<string, object?>> Rows, int More) RunMask(
        string mask, Dictionary<string, object?> parameters, Dictionary<string, object?> ctx, int top)
    {
        var outcome = _executor!.Execute(
            new List<Dictionary<string, object?>>
            {
                new()
                {
                    ["ref"] = "notify",
                    ["sql"] = mask,
                    ["params"] = new Dictionary<string, object?>(parameters),
                    ["options"] = new Dictionary<string, object?> { ["top"] = top + 1 }
                }
            },
            ctx);
        var first = ((List<Dictionary<string, object?>>)outcome["results"]!)[0];
        var cols = (List<string>)((Dictionary<string, object?>)first["meta"]!)["columns"]!;
        var rows = new List<Dictionary<string, object?>>();
        foreach (var r in (List<object?[]>)first["rows"]!)
        {
            var o = new Dictionary<string, object?>(StringComparer.Ordinal);
            for (var i = 0; i < cols.Count; i++) o[cols[i]] = r[i];
            rows.Add(o);
        }
        var more = Math.Max(0, rows.Count - top);
        return (rows.Take(top).ToList(), more);
    }

    // ── rendering, dedupe, outbox ────────────────────────────────────

    private sealed record Mail(string Subject, string Text, string Html);

    private static Mail Render(string name, NotificationRule rule, List<Dictionary<string, object?>> rows, int total, int more, string ckey = "")
    {
        if (rule.Render != null)
        {
            // Custom layout: the app builds subject + bodies from the (merged) rows itself.
            var m = rule.Render(name, rows, total, more, ckey);
            return new Mail(MimeMessage.CleanHeader(m.Subject), m.Text, m.Html);
        }
        string Interp(string s) => s.Replace("{count}", total.ToString(CultureInfo.InvariantCulture)).Replace("{rule}", name).Replace("{coalesce}", ckey);
        var subject = MimeMessage.CleanHeader(Interp(total > 1 && rule.SubjectMany != null ? rule.SubjectMany : rule.Subject));
        var intro = Interp(rule.Intro);
        var outro = Interp(rule.Outro);

        var columns = rule.Columns is { Count: > 0 } ? rule.Columns : rows.FirstOrDefault()?.Keys.ToList() ?? new List<string>();
        string Label(string c) => rule.Labels != null && rule.Labels.TryGetValue(c, out var l) ? l : c;
        static string H(string s) => WebUtility.HtmlEncode(s);
        static string Br(string s) => s.Replace("\n", "<br>");

        var text = new StringBuilder();
        if (intro.Length > 0) text.Append(intro).Append("\n\n");
        var html = new StringBuilder("<p>" + (intro.Length > 0 ? Br(H(intro)) : "") + "</p><table border=\"1\" cellpadding=\"6\" cellspacing=\"0\" style=\"border-collapse:collapse\"><tr>");
        foreach (var c in columns) html.Append("<th align=\"left\">").Append(H(Label(c))).Append("</th>");
        html.Append("</tr>");
        foreach (var row in rows)
        {
            html.Append("<tr>");
            var cells = new List<string>();
            foreach (var c in columns)
            {
                var v = Convert.ToString(row.GetValueOrDefault(c), CultureInfo.InvariantCulture) ?? "";
                cells.Add(v);
                html.Append("<td>").Append(H(v)).Append("</td>");
            }
            html.Append("</tr>");
            text.Append("- ").Append(string.Join(" | ", cells)).Append('\n');
        }
        html.Append("</table>");
        if (more > 0)
        {
            text.Append("… +").Append(more).Append('\n');
            html.Append("<p>… +").Append(more).Append("</p>");
        }
        if (outro.Length > 0)
        {
            text.Append('\n').Append(outro).Append('\n');
            html.Append("<p>").Append(Br(H(outro))).Append("</p>");
        }
        return new Mail(subject, text.ToString(), html.ToString());
    }

    /// <summary>
    /// Stable fingerprint of "this list to this person": the same items again within <c>RepeatDays</c> are not
    /// re-sent, a changed list (new or removed item) is.
    /// </summary>
    private static string DedupeKey(string rule, string to, NotificationRule cfg, List<Dictionary<string, object?>> rows, string reason = "")
    {
        var ids = rows
            .Select(r => r.TryGetValue(cfg.Key, out var v) && v != null
                ? Convert.ToString(v, CultureInfo.InvariantCulture)!
                : Sha256(System.Text.Json.JsonSerializer.Serialize(r)))
            .OrderBy(x => x, StringComparer.Ordinal);
        return Sha256(rule + "|" + to.ToLowerInvariant() + "|" + string.Join(",", ids) + (reason.Length > 0 ? "|" + reason : ""));
    }

    private bool RecentlySent(string rule, string to, string key, int repeatDays)
    {
        if (repeatDays <= 0) return false;   // RepeatDays = 0: no de-duplication (every event mails)
        var t = _db.QuoteIdentifier(Outbox());
        var since = DateTimeOffset.FromUnixTimeSeconds(_clock() - Math.Max(0, repeatDays) * 86400L).UtcDateTime
            .ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        var r = _db.Run(
            $"SELECT COUNT(*) FROM {t} WHERE rule = @r AND recipient = @to AND dedupe_key = @k AND created_at >= @since",
            new() { ["r"] = rule, ["to"] = to, ["k"] = key, ["since"] = since });
        return Convert.ToInt64(r.Rows[0][0], CultureInfo.InvariantCulture) > 0;
    }

    private void InsertOutbox(string rule, string to, string key, Mail mail, (long SendAfter, string CKey, List<Dictionary<string, object?>> Rows)? ext = null)
    {
        var t = _db.QuoteIdentifier(Outbox());
        var p = new Dictionary<string, object?>
        {
            ["r"] = rule, ["to"] = to, ["k"] = key,
            ["s"] = mail.Subject.Length > 255 ? mail.Subject[..255] : mail.Subject,
            ["t"] = mail.Text, ["h"] = mail.Html, ["now"] = Now()
        };
        if (ext == null)
        {
            _db.Exec($"INSERT INTO {t} (rule, recipient, dedupe_key, subject, body_text, body_html, status, attempts, created_at) VALUES (@r, @to, @k, @s, @t, @h, 'pending', 0, @now)", p);
            return;
        }
        p["sa"] = FormatTime(ext.Value.SendAfter);
        p["ck"] = ext.Value.CKey;
        p["j"] = System.Text.Json.JsonSerializer.Serialize(ext.Value.Rows.Take(MaxRowsCap).ToList());
        _db.Exec($"INSERT INTO {t} (rule, recipient, dedupe_key, subject, body_text, body_html, status, attempts, created_at, send_after, coalesce_key, rows_json) VALUES (@r, @to, @k, @s, @t, @h, 'pending', 0, @now, @sa, @ck, @j)", p);
    }

    private static string Cell(object? v) => v == null ? "" : Convert.ToString(v, CultureInfo.InvariantCulture) ?? "";

    private static string FormatTime(long unix) => DateTimeOffset.FromUnixTimeSeconds(unix).UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    private string Outbox()
    {
        if (!Ident.IsMatch(_cfg.OutboxTable)) throw new ArgumentException($"Invalid OutboxTable '{_cfg.OutboxTable}'.");
        return _cfg.OutboxTable;
    }

    private string Now() => DateTimeOffset.FromUnixTimeSeconds(_clock()).UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    private static string Sha256(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant();
}
