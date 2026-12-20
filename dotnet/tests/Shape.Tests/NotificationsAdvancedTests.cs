using Shape.Auth;
using Shape.Core;
using Shape.Notify;
using Xunit;

namespace Shape.Tests;

/// <summary>
/// Notifications, part 2 — mirror of PHP NotificationsAdvanced.phpt: delayed + coalesced mails, skip reasons,
/// ExcludeActor, RecipientFilter and the cron-less runner (batch limit, lock, after-response, key-protected cron).
/// </summary>
public sealed class NotificationsAdvancedTests : IDisposable
{
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"shape-notify2-{Guid.NewGuid():N}.db");
    private readonly Database _db;
    private readonly DatabaseConfig _dbCfg;
    private readonly AuthConfig _auth;
    private readonly Dictionary<string, MaskConfig> _masks;
    private readonly BatchExecutor _executor;
    private readonly LoginService _login;
    private long _now = 1_800_000_000;

    private static readonly Dictionary<string, ScopeConfig> Scopes = new(StringComparer.Ordinal)
    {
        ["owner_id"] = new ScopeConfig { Self = true, UnscopedRoles = new() { "admin" } }
    };

    public NotificationsAdvancedTests()
    {
        _dbCfg = new DatabaseConfig { Driver = "sqlite", ConnectionString = $"Data Source={_file}" };
        _db = new Database(_dbCfg);
        _db.Exec("CREATE TABLE users (id INTEGER PRIMARY KEY AUTOINCREMENT, email TEXT NOT NULL, password_hash TEXT NOT NULL, display_name TEXT, role TEXT NOT NULL, is_active INTEGER NOT NULL DEFAULT 1, notify_email INTEGER NOT NULL DEFAULT 1)", new());
        _db.Exec("CREATE TABLE items (id INTEGER PRIMARY KEY AUTOINCREMENT, owner_id INTEGER NOT NULL, ticket TEXT NOT NULL, title TEXT NOT NULL, updated_by INTEGER NULL)", new());
        _db.Exec("CREATE TABLE prefs (owner_id INTEGER NOT NULL, kind TEXT NOT NULL, enabled INTEGER NOT NULL)", new());
        _db.Exec("CREATE TABLE notification_outbox (id INTEGER PRIMARY KEY AUTOINCREMENT, rule TEXT NOT NULL, recipient TEXT NOT NULL, dedupe_key TEXT NOT NULL, subject TEXT NOT NULL, body_text TEXT NOT NULL, body_html TEXT NULL, status TEXT NOT NULL DEFAULT 'pending', attempts INTEGER NOT NULL DEFAULT 0, last_error TEXT NULL, created_at TEXT NOT NULL, sent_at TEXT NULL, send_after TEXT NULL, coalesce_key TEXT NULL, rows_json TEXT NULL, skip_reason TEXT NULL)", new());
        foreach (var (e, r, active, notify) in new[]
        {
            ("alice@x.cz", "user", 1, 1), ("bob@x.cz", "user", 1, 1), ("root@x.cz", "admin", 1, 1),
            ("carol@x.cz", "user", 0, 1), ("dave@x.cz", "user", 1, 0), ("", "user", 1, 1)
        })
            _db.Exec("INSERT INTO users (email, password_hash, display_name, role, is_active, notify_email) VALUES (@e, 'x', @e, @r, @a, @o)",
                new() { ["e"] = e, ["r"] = r, ["a"] = active, ["o"] = notify });
        // ids: alice 1, bob 2, root 3, carol 4 (inactive), dave 5 (opted out), blank 6 (no e-mail)
        _db.Exec("INSERT INTO prefs (owner_id, kind, enabled) VALUES (1, 'comment', 1), (2, 'comment', 0)", new());

        _masks = new Dictionary<string, MaskConfig>
        {
            ["items.mine"] = new()
            {
                Sql = "SELECT id, ticket, title, updated_by FROM items WHERE owner_id = @__scope_owner_id ORDER BY id",
                SqlUnscoped = "SELECT id, ticket, title, updated_by FROM items ORDER BY id",
                Roles = new() { "admin", "user" }, RowScopes = new List<string> { "owner_id" }, Description = "Items."
            },
            ["prefs.allows"] = new()
            {
                Sql = "SELECT enabled FROM prefs WHERE kind = @kind AND enabled = 1 AND owner_id = @__scope_owner_id",
                SqlUnscoped = "SELECT enabled FROM prefs WHERE kind = @kind AND enabled = 1",
                Params = new() { ["kind"] = new ParamSchema { Type = "string", Required = true } },
                Roles = new() { "admin", "user" }, RowScopes = new List<string> { "owner_id" }, Description = "Preference."
            }
        };
        _auth = new AuthConfig
        {
            Driver = "jwt", JwtSecret = "test-secret-0123456789abcdef0123456789", JwtIssuer = "t", JwtAudience = "t",
            UsersTable = "users", Scopes = Scopes
        };
        _executor = new BatchExecutor(_db, new MaskRegistry(_masks), new ValidatorRegistry(), null, Scopes);
        _login = new LoginService(_dbCfg, _auth, new JwtIssuer(_auth));
    }

    public void Dispose()
    {
        _db.Dispose();
        try { File.Delete(_file); } catch { }
    }

    private (Notifier N, CollectingMailer M) Make(Dictionary<string, NotificationRule> rules, bool skipLog = false)
    {
        var m = new CollectingMailer();
        return (new Notifier(_db, _executor, _login, m, new NotificationsConfig { Rules = rules, MaxAttempts = 3, SkipLog = skipLog }, "users", () => _now), m);
    }

    private sealed record Ob(string Rule, string Recipient, string Status, string Subject, string Text, string? SendAfter, string? SkipReason, string? CKey);

    private List<Ob> Outbox(string where = "1=1") =>
        _db.Run($"SELECT rule, recipient, status, subject, body_text, send_after, skip_reason, coalesce_key FROM notification_outbox WHERE {where} ORDER BY id", new()).Rows
            .Select(r => new Ob(Convert.ToString(r[0])!, Convert.ToString(r[1])!, Convert.ToString(r[2])!, Convert.ToString(r[3])!, Convert.ToString(r[4])!,
                r[5] == null ? null : Convert.ToString(r[5]), r[6] == null ? null : Convert.ToString(r[6]), r[7] == null ? null : Convert.ToString(r[7]))).ToList();

    private static string Ts(long unix) => DateTimeOffset.FromUnixTimeSeconds(unix).UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss");

    [Fact]
    public void Delayed_mails_are_held_and_coalesced_per_recipient_and_key()
    {
        var rule = new NotificationRule
        {
            Mask = "items.mine", To = new() { Users = new() { Roles = new() { "user" } } }, RepeatDays = 7, DelaySeconds = 120,
            CoalesceKey = "ticket", Key = "id", Subject = "Changes on {coalesce}: {count}", Columns = new() { "title" }
        };
        var (n, mailer) = Make(new() { ["c"] = rule });
        _db.Exec("INSERT INTO items (owner_id, ticket, title) VALUES (1, 'T-1', 'first comment'), (2, 'T-1', 'bob only')", new());
        var s = n.Enqueue();
        Assert.Equal(2, s.Queued);                               // alice and bob: one mail each
        var ob = Outbox();
        Assert.Equal(new[] { "alice@x.cz", "bob@x.cz" }, ob.Select(o => o.Recipient).ToArray());
        Assert.Equal(Ts(_now + 120), ob[0].SendAfter);
        Assert.Equal("T-1", ob[0].CKey);
        Assert.Equal(new Notifier.DeliverSummary(0, 0, 0), n.Deliver());   // still inside the window
        Assert.Empty(mailer.Sent);

        _now += 60;                                              // a second change inside the window merges
        _db.Exec("INSERT INTO items (owner_id, ticket, title) VALUES (1, 'T-1', 'second comment'), (1, 'T-2', 'other ticket')", new());
        s = n.Enqueue();
        Assert.Equal(1, s.Queued);                               // T-2 opens its own group
        Assert.Equal(2, s.Merged);
        ob = Outbox("rule = 'c'");
        Assert.Equal(new[] { "alice@x.cz", "bob@x.cz", "alice@x.cz" }, ob.Select(o => o.Recipient).ToArray());
        Assert.Equal("Changes on T-1: 2", ob[0].Subject);
        Assert.Contains("first comment", ob[0].Text);
        Assert.Contains("second comment", ob[0].Text);
        Assert.Equal(Ts(1_800_000_000 + 120), ob[0].SendAfter);  // window fixed by the first event
        Assert.Equal("Changes on T-2: 1", ob[2].Subject);
        Assert.Equal(0, n.Enqueue().Queued);
        Assert.Equal(3, Outbox("rule = 'c'").Count);

        _now += 61;
        Assert.Equal(new Notifier.DeliverSummary(2, 0, 0), n.Deliver());
        Assert.Equal(new[] { "alice@x.cz", "bob@x.cz" }, mailer.Sent.Select(m => m.To).ToArray());
        _now += 60;
        Assert.Equal(1, n.Deliver().Sent);                       // the T-2 mail
        _db.Exec("INSERT INTO items (owner_id, ticket, title) VALUES (1, 'T-1', 'third comment')", new());
        s = n.Enqueue();
        Assert.Equal((1, 0, 2), (s.Queued, s.Merged, s.Skipped));  // earlier mail sent: NEW window for the changed list only
        Assert.Single(Outbox("rule = 'c' AND status = 'pending'"));

        // no DelaySeconds / CoalesceKey: unchanged behaviour (plain insert, legacy columns suffice)
        var (plain, _) = Make(new() { ["p"] = new NotificationRule { Mask = "items.mine", To = new() { Users = new() { Roles = new() { "admin" } } }, RepeatDays = 0, Columns = new() { "title" } } });
        Assert.Equal(1, plain.Enqueue().Queued);
        Assert.Null(Outbox("rule = 'p'")[0].SendAfter);
    }

    [Fact]
    public void Skipped_recipients_are_recorded_with_a_reason_code()
    {
        var (k, _) = Make(new() { ["s"] = new NotificationRule { Mask = "items.mine", To = new() { Users = new() { Roles = new() { "user" }, OptoutColumn = "notify_email" } }, RepeatDays = 7 } }, skipLog: true);
        var s = k.Enqueue();
        Assert.Equal(new Dictionary<string, int> { ["inactive"] = 1, ["opted_out"] = 1, ["no_email"] = 1 }, s.Rules["s"].Skips);
        var sk = Outbox("rule = 's' AND status = 'skipped'");
        Assert.Equal(new[] { "inactive", "opted_out", "no_email" }, sk.Select(o => o.SkipReason).ToArray());
        Assert.Equal(new[] { "carol@x.cz", "dave@x.cz", "" }, sk.Select(o => o.Recipient).ToArray());
        var before = Outbox().Count;
        k.Enqueue();                                             // same skips are not written again within RepeatDays
        Assert.Equal(before, Outbox().Count);
        var (quiet, _) = Make(new() { ["q"] = new NotificationRule { Mask = "items.mine", To = new() { Users = new() { Roles = new() { "user" } } } } });
        Assert.Empty(quiet.Enqueue().Rules["q"].Skips);          // without SkipLog the static skips stay silent
    }

    [Fact]
    public void ExcludeActor_drops_the_recipients_own_changes()
    {
        _db.Exec("INSERT INTO items (owner_id, ticket, title, updated_by) VALUES (1, 'T-9', 'alice edited her own', 1), (2, 'T-9', 'bob item changed by alice', 1), (2, 'T-9', 'bob item changed by bob', 2)", new());
        var (n, _) = Make(new() { ["a"] = new NotificationRule { Mask = "items.mine", To = new() { Users = new() { Roles = new() { "user", "admin" } } }, RepeatDays = 0, ExcludeActor = "updated_by", Columns = new() { "title" } } });
        var s = n.Enqueue();
        Assert.Equal(new Dictionary<string, int> { ["actor"] = 1 }, s.Rules["a"].Skips);   // alice: her only row is her own change
        var a = Outbox("rule = 'a'");
        Assert.Equal(new[] { "skipped", "pending", "pending" }, a.Select(o => o.Status).ToArray());
        Assert.Equal("actor", a.Single(o => o.Recipient == "alice@x.cz").SkipReason);
        var bob = a.Single(o => o.Recipient == "bob@x.cz");
        Assert.Contains("bob item changed by alice", bob.Text);
        Assert.DoesNotContain("bob item changed by bob", bob.Text);
        Assert.Contains("alice edited her own", a.Single(o => o.Recipient == "root@x.cz").Text);
    }

    [Fact]
    public void RecipientFilter_runs_as_the_recipient_and_leaves_out_those_it_rejects()
    {
        _db.Exec("INSERT INTO items (owner_id, ticket, title) VALUES (1, 'T-1', 'a'), (2, 'T-1', 'b')", new());
        var (n, _) = Make(new()
        {
            ["f"] = new NotificationRule
            {
                Mask = "items.mine", To = new() { Users = new() { Roles = new() { "user" } } }, RepeatDays = 0, Columns = new() { "title" },
                RecipientFilter = new RecipientFilter { Mask = "prefs.allows", Params = new() { ["kind"] = "comment" } }
            }
        });
        var s = n.Enqueue();
        Assert.Equal(1, s.Rules["f"].Queued);                    // alice: preference on
        Assert.Equal(new Dictionary<string, int> { ["filter"] = 1 }, s.Rules["f"].Skips);   // bob: preference off
        var f = Outbox("rule = 'f'");
        Assert.Equal(new[] { "pending", "skipped" }, f.Select(o => o.Status).ToArray());
        Assert.Equal("filter", f[1].SkipReason);
        _db.Exec("UPDATE prefs SET enabled = 1 WHERE owner_id = 2", new());
        Assert.Equal(2, n.Enqueue().Rules["f"].Queued);          // preference switched on: bob is mailed now
    }

    [Fact]
    public void Push_feeds_a_rule_from_application_code()
    {
        var (n, _) = Make(new()
        {
            ["evt"] = new NotificationRule
            {
                Push = true, RepeatDays = 0, DelaySeconds = 120, CoalesceKey = "issue", Subject = "Comment on {coalesce}",
                SubjectMany = "{count} updates on {coalesce}", Columns = new() { "text" }
            }
        });
        Dictionary<string, object?> Row(string issue, int id, string text) => new() { ["issue"] = issue, ["id"] = id, ["text"] = text };
        Assert.Equal(0, n.Enqueue().Queued);                     // push-only rules are not evaluated
        Assert.Equal("queued", n.Push("evt", "alice@x.cz", new() { Row("T-1", 1, "one") }));
        Assert.Equal("merged", n.Push("evt", "alice@x.cz", new() { Row("T-1", 2, "two") }));
        Assert.Equal("queued", n.Push("evt", "alice@x.cz", new() { Row("T-2", 3, "other") }));
        Assert.Equal("skipped", n.Push("evt", "not-an-address", new() { Row("T-1", 4, "x") }));
        var e = Outbox("rule = 'evt'");
        Assert.Equal(new[] { "2 updates on T-1", "Comment on T-2" }, e.Select(o => o.Subject).ToArray());
        Assert.Contains("two", e[0].Text);
        n.Skip("evt", "bob@x.cz", "pref_off", new() { Row("T-1", 5, "") });
        Assert.Contains("\"issue\":\"T-1\"", Convert.ToString(_db.Run("SELECT rows_json FROM notification_outbox WHERE status = 'skipped'", new()).Rows[0][0]));
        var (own, _) = Make(new() { ["own"] = new NotificationRule { Push = true, RepeatDays = 0, Render = (r, rows, t, m, k) => ($"Own {t} for {k}", string.Join("+", rows.Select(x => x["x"])), "<b>x</b>") } });
        own.Push("own", "alice@x.cz", new() { new() { ["x"] = "a" } }, "K");
        Assert.Equal("Own 1 for K", Outbox("rule = 'own'")[0].Subject);
        Assert.Equal("pref_off", Outbox("rule = 'evt' AND status = 'skipped'")[0].SkipReason);
        n.Push("evt", "carl@x.cz", new() { Row("T-7", 7, "no wait") }, null, 0);   // per-call delay override
        Assert.Equal(Ts(_now), Outbox("rule = 'evt' AND recipient = 'carl@x.cz'")[0].SendAfter);
        Assert.Contains(MimeMessage.Build("a@x.cz", "", "b@x.cz", "s", "t", null, "reply@x.cz").Headers, h => h.Key == "Reply-To" && h.Value == "reply@x.cz");
        Assert.DoesNotContain(MimeMessage.Build("a@x.cz", "", "b@x.cz", "s", "t", null, "bad\r\nBcc: x@x.cz").Headers, h => h.Key == "Reply-To");
        Assert.Throws<ArgumentException>(() => n.Push("nope", "a@x.cz", new() { Row("T-1", 1, "") }));
    }

    [Fact]
    public void Runner_limits_the_batch_locks_and_protects_the_cron_endpoint_with_a_key()
    {
        _db.Exec("INSERT INTO items (owner_id, ticket, title) VALUES (1, 'T-1', 'a'), (2, 'T-1', 'b'), (3, 'T-1', 'c')", new());
        var cfg = new ShapeConfig
        {
            Db = _dbCfg, Auth = _auth, Masks = _masks,
            Notifications = new NotificationsConfig
            {
                MaxAttempts = 3,
                Rules = { ["r"] = new NotificationRule { Mask = "items.mine", To = new() { Users = new() { Roles = new() { "user", "admin" } } }, RepeatDays = 0, Columns = new() { "title" } } }
            }
        };
        var lockFile = Path.Combine(Path.GetTempPath(), $"shape-notify-test-{Guid.NewGuid():N}.lock");
        var mail = new CollectingMailer();
        long Pending() => Convert.ToInt64(_db.Run("SELECT COUNT(*) FROM notification_outbox WHERE status = 'pending'", new()).Rows[0][0]);
        var opts = () => new NotifyRunner.ProcessOptions { Enqueue = false, Limit = 2, Mailer = mail, LockFile = lockFile };

        var o = opts(); o.Enqueue = true;
        Assert.Equal(new NotifyRunner.ProcessResult(3, 2, 0, 0), NotifyRunner.Process(cfg, o));   // limit caps the batch ...
        Assert.Equal(1, Pending());                                                                // ... the rest waits

        using (var held = new FileStream(lockFile, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))   // someone else is running
        {
            Assert.Null(NotifyRunner.Process(cfg, opts()));
            Assert.Equal(1, Pending());
            Assert.Equal(409, NotifyRunner.Cron(cfg, "k3y", "k3y", opts()).Status);
            Assert.False(NotifyRunner.WithLock(lockFile, () => 1).Ran);
        }
        Assert.Equal((true, 7), NotifyRunner.WithLock(lockFile, () => 7));

        var finished = 0;
        var r = NotifyRunner.RunAfterResponse(cfg, opts(), () => finished++);
        Assert.Equal(1, finished);                                                                 // reply flushed first
        Assert.Equal(1, r!.Sent);
        Assert.Equal(0, Pending());
        Assert.Null(NotifyRunner.RunAfterResponse(new ShapeConfig { Db = _dbCfg }, null, () => { }));   // no notifications block: no-op

        foreach (var (expected, given) in new (string, string?)[] { ("k3y", null), ("k3y", ""), ("k3y", "wrong"), ("", ""), ("", "k3y") })
        {
            var c = NotifyRunner.Cron(cfg, expected, given, opts());
            Assert.Equal(403, c.Status);                                                           // bad / missing key, or endpoint disabled
            Assert.DoesNotContain("k3y", c.Body);
        }
        var ok = NotifyRunner.Cron(cfg, "k3y", "k3y", opts());
        Assert.Equal(200, ok.Status);
        Assert.Matches(@"^queued \d+, sent \d+, retry 0, failed 0$", ok.Body);
        try { File.Delete(lockFile); } catch { }
    }
}
