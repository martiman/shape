using Shape.Auth;
using Shape.Core;

namespace Shape.Notify;

/// <summary>
/// Entry point for e-mail notifications — run it from cron / a scheduled task:
/// <code>
/// // Program.cs: the one-call host handles it —
/// await ShapeApp.Run(config, args);        // dotnet run -- --notify [--rule=NAME] [--dry-run] [--enqueue-only] [--send-only]
///
/// // or directly:
/// return NotifyRunner.Run(config, args);
/// </code>
/// Exit code 0 = all fine, 1 = a rule failed or a mail permanently failed.
/// </summary>
public static class NotifyRunner
{
    public static bool IsNotifyMode(string[] args) =>
        args.Any(a => string.Equals(a, "--notify", StringComparison.OrdinalIgnoreCase));

    public static int Run(ShapeConfig config, string[] args, IMailer? mailer = null, Action<string>? output = null)
    {
        var @out = output ?? Console.WriteLine;
        string? rule = null;
        bool dryRun = false, enqueueOnly = false, sendOnly = false;
        foreach (var a in args)
        {
            if (a.StartsWith("--rule=", StringComparison.Ordinal)) rule = a["--rule=".Length..];
            else if (a == "--dry-run") dryRun = true;
            else if (a == "--enqueue-only") enqueueOnly = true;
            else if (a == "--send-only") sendOnly = true;
        }

        if (config.Notifications == null)
        {
            @out("No 'Notifications' block in the config.");
            return 1;
        }

        try
        {
            mailer ??= FromConfig(config.Notifications.Transport, @out);
            using var db = CreateNotifier(config, mailer, out var notifier);

            var failed = false;
            if (!sendOnly)
            {
                var s = notifier.Enqueue(rule, dryRun);
                foreach (var (name, r) in s.Rules)
                {
                    @out($"{name}: {r.Queued} queued, {r.Merged} merged, {r.Skipped} skipped (already sent)"
                        + (r.Skips.Count == 0 ? "" : ", left out: " + string.Join(", ", r.Skips.Select(kv => $"{kv.Key}={kv.Value}"))));
                    foreach (var e in r.Errors) { @out($"  ERROR {name}: {e}"); failed = true; }
                }
            }
            if (!enqueueOnly)
            {
                var d = notifier.Deliver(dryRun);
                @out($"delivery: {d.Sent} {(dryRun ? "would be sent" : "sent")}, {d.Retry} to retry, {d.Failed} failed");
                failed = failed || d.Failed > 0;
            }
            return failed ? 1 : 0;
        }
        catch (Exception e)
        {
            @out("notify failed: " + e.Message);
            return 1;
        }
    }

    public static IMailer FromConfig(NotificationTransport t, Action<string>? output = null) => t.Driver switch
    {
        "log" => new LogMailer(output),
        "smtp" => new SmtpMailer(t),
        _ => throw new ArgumentException($"Unknown notifications transport driver '{t.Driver}' (log, smtp).")
    };

    /// <summary>Builds the notifier the CLI uses. Dispose the returned database when done.</summary>
    public static Database CreateNotifier(ShapeConfig config, IMailer mailer, out Notifier notifier)
    {
        var dispatcher = new OpDispatcher(config.Db, config.Auth, config.Masks, config.Validators, config.Commands,
            config.Runtime.AuditLogTable, config.CommandRoles, config.AuditDiff);
        var db = dispatcher.CreateDatabase();
        var executor = dispatcher.CreateExecutor(db);
        var login = new LoginService(config.Db, config.Auth, new JwtIssuer(config.Auth));
        notifier = new Notifier(db, executor, login, mailer, config.Notifications!, config.Auth.UsersTable);
        return db;
    }

    // ── queue processing without a scheduler ─────────────────────────────

    public sealed class ProcessOptions
    {
        /// <summary>Max mails per run (default 20).</summary>
        public int Limit { get; set; } = 20;
        /// <summary>Wall-time budget in seconds (default 8).</summary>
        public double MaxSeconds { get; set; } = 8;
        /// <summary>Also evaluate the rules before delivering (default false after a response, true for <see cref="Cron"/>).</summary>
        public bool Enqueue { get; set; }
        public string? LockFile { get; set; }
        public IMailer? Mailer { get; set; }
    }

    public sealed record ProcessResult(int Queued, int Sent, int Failed, int Retry);

    /// <summary>
    /// Call after the reply has been sent (ASP.NET: <c>Response.OnCompleted(() => NotifyRunner.RunAfterResponse(cfg))</c>):
    /// delivers a small, time-boxed batch of due mails under an exclusive lock. Never throws; null = nothing ran.
    /// </summary>
    public static ProcessResult? RunAfterResponse(ShapeConfig config, ProcessOptions? opts = null, Action? finish = null)
    {
        if (config.Notifications == null) return null;
        finish?.Invoke();
        return Process(config, opts ?? new ProcessOptions());
    }

    /// <summary>One locked, time-boxed run: optionally enqueue, then deliver up to <c>Limit</c> due mails within <c>MaxSeconds</c>.</summary>
    public static ProcessResult? Process(ShapeConfig config, ProcessOptions? opts = null)
    {
        if (config.Notifications == null) return null;
        opts ??= new ProcessOptions();
        using var lk = TryLock(opts.LockFile ?? DefaultLockFile(config));
        if (lk == null) return null;
        try
        {
            using var db = CreateNotifier(config, opts.Mailer ?? FromConfig(config.Notifications.Transport), out var notifier);
            var queued = opts.Enqueue ? notifier.Enqueue().Queued : 0;
            var d = notifier.Deliver(false, Math.Max(1, opts.Limit), opts.MaxSeconds);
            return new ProcessResult(queued, d.Sent, d.Failed, d.Retry);
        }
        catch
        {
            return null;   // never break the request / the scheduler; pending rows stay pending
        }
    }

    /// <summary>
    /// Body of a key-protected cron endpoint. The key comes from configuration (empty = endpoint disabled), is compared
    /// in constant time and never echoed. 403 wrong/missing key, 409 another run holds the lock, 200 done, 500 failed.
    /// </summary>
    public static (int Status, string Body) Cron(ShapeConfig config, string expectedKey, string? providedKey, ProcessOptions? opts = null)
    {
        if (expectedKey.Length == 0 || string.IsNullOrEmpty(providedKey)
            || !System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
                System.Text.Encoding.UTF8.GetBytes(expectedKey), System.Text.Encoding.UTF8.GetBytes(providedKey)))
            return (403, "forbidden");
        opts ??= new ProcessOptions { Limit = 100, MaxSeconds = 25 };
        opts.Enqueue = true;
        var r = Process(config, opts);
        if (r == null)
        {
            var held = config.Notifications != null && IsLocked(opts.LockFile ?? DefaultLockFile(config));
            return (held ? 409 : 500, "not run");
        }
        return (200, $"queued {r.Queued}, sent {r.Sent}, retry {r.Retry}, failed {r.Failed}");
    }

    /// <summary>
    /// Run <paramref name="fn"/> under the same exclusive lock the runner uses (for apps with their own queue loop).
    /// Returns (false, default) when another run holds the lock.
    /// </summary>
    public static (bool Ran, T? Result) WithLock<T>(string lockFile, Func<T> fn)
    {
        using var lk = TryLock(lockFile);
        return lk == null ? (false, default) : (true, fn());
    }

    private static string DefaultLockFile(ShapeConfig config)
    {
        var id = config.Db.ConnectionString + "|" + (config.Notifications?.OutboxTable ?? "");
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(id))).ToLowerInvariant()[..16];
        return Path.Combine(Path.GetTempPath(), $"shape-notify-{hash}.lock");
    }

    private static FileStream? TryLock(string file)
    {
        try { return new FileStream(file, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    private static bool IsLocked(string file)
    {
        using var f = TryLock(file);
        return f == null;
    }
}
