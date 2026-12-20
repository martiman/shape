using Shape.Auth;
using Shape.Core;
using Xunit;

namespace Shape.Tests;

/// <summary>Mirror of the PHP LoginThrottle.phpt: auth.login_throttle.</summary>
public sealed class LoginThrottleTests : IDisposable
{
    private readonly string _dbFile = Path.Combine(Path.GetTempPath(), $"shape-thr-{Guid.NewGuid():N}.db");
    private readonly DatabaseConfig _dbConfig;

    public LoginThrottleTests()
    {
        _dbConfig = new DatabaseConfig { Driver = "sqlite", ConnectionString = $"Data Source={_dbFile}" };
        using var db = new Database(_dbConfig);
        db.Exec("CREATE TABLE users (id INTEGER PRIMARY KEY AUTOINCREMENT, email TEXT NOT NULL, password_hash TEXT NOT NULL, display_name TEXT, role TEXT NOT NULL, is_active INTEGER NOT NULL DEFAULT 1)", new());
        db.Exec("CREATE TABLE refresh_tokens (id INTEGER PRIMARY KEY AUTOINCREMENT, user_id INTEGER NOT NULL, token_hash TEXT NOT NULL, expires_at TEXT NOT NULL, revoked_at TEXT, replaced_by_token_id INTEGER)", new());
        db.Exec("CREATE TABLE login_attempts (id INTEGER PRIMARY KEY AUTOINCREMENT, login_key TEXT NOT NULL, ip TEXT NOT NULL, created_at INTEGER NOT NULL)", new());
        var hash = BCrypt.Net.BCrypt.HashPassword("secret-pass-1");
        db.Exec("INSERT INTO users (email, password_hash, role) VALUES ('jan', @h, 'user'), ('eva', @h, 'user')", new() { ["h"] = hash });
    }

    public void Dispose() { try { File.Delete(_dbFile); } catch { } }

    private LoginService Make(Action<LoginThrottleConfig> cfg)
    {
        var auth = new AuthConfig { Driver = "jwt", JwtSecret = "throttle-test-secret-long-enough-0123456789", LoginFormat = "any" };
        cfg(auth.LoginThrottle);
        return new LoginService(_dbConfig, auth, new JwtIssuer(auth));
    }

    private static string Code(Action a) => Assert.Throws<ApiException>(a).ApiCode;
    private static void Bad(LoginService s, string who = "jan", string ip = "203.0.113.7", string? xff = null) =>
        s.Login(new() { ["email"] = who, ["password"] = "wrong" }, ip, xff);
    private long Scalar(string sql) { using var db = new Database(_dbConfig); return Convert.ToInt64(db.Run(sql, new()).Rows[0][0]); }
    private void Exec(string sql) { using var db = new Database(_dbConfig); db.Exec(sql, new()); }

    [Fact]
    public void Disabled_by_default_never_throttles()
    {
        var off = Make(t => t.Enabled = false);
        for (var i = 0; i < 12; i++) Assert.Equal("AUTH_INVALID_CREDENTIALS", Code(() => Bad(off)));
        Assert.Equal(0, Scalar("SELECT COUNT(*) FROM login_attempts"));
    }

    [Fact]
    public void Per_login_limit_returns_429_with_retry_after_and_applies_to_unknown_logins()
    {
        var on = Make(t => { t.Enabled = true; t.MaxPerLogin = 3; t.MaxPerIp = 100; });
        for (var i = 0; i < 3; i++) Assert.Equal("AUTH_INVALID_CREDENTIALS", Code(() => Bad(on)));
        var ex = Assert.Throws<ApiException>(() => on.Login(new() { ["email"] = "jan", ["password"] = "secret-pass-1" }, "203.0.113.7"));
        Assert.Equal("AUTH_RATE_LIMITED", ex.ApiCode);
        Assert.Equal(429, ex.Status);
        var retry = Assert.IsType<int>(ex.Details!["retry_after"]);
        Assert.InRange(retry, 1, 900);
        Assert.Equal("AUTH_RATE_LIMITED", Code(() => Bad(on, "JAN")));
        for (var i = 0; i < 3; i++) Assert.Equal("AUTH_INVALID_CREDENTIALS", Code(() => Bad(on, "ghost")));
        Assert.Equal("AUTH_RATE_LIMITED", Code(() => Bad(on, "ghost")));
        Assert.NotEmpty(on.Login(new() { ["email"] = "eva", ["password"] = "secret-pass-1" }, "203.0.113.7")["access_token"]!.ToString()!);
    }

    [Fact]
    public void Window_expiry_and_success_reset()
    {
        var on = Make(t => { t.Enabled = true; t.MaxPerLogin = 3; t.MaxPerIp = 100; });
        for (var i = 0; i < 3; i++) Code(() => Bad(on));
        Exec("UPDATE login_attempts SET created_at = created_at - 100000");
        Assert.NotEmpty(on.Login(new() { ["email"] = "jan", ["password"] = "secret-pass-1" }, "203.0.113.7")["access_token"]!.ToString()!);
        Assert.Equal(0, Scalar("SELECT COUNT(*) FROM login_attempts WHERE login_key = 'jan'"));

        Code(() => Bad(on, "eva")); Code(() => Bad(on, "eva"));
        on.Login(new() { ["email"] = "eva", ["password"] = "secret-pass-1" }, "203.0.113.7");
        for (var i = 0; i < 2; i++) Assert.Equal("AUTH_INVALID_CREDENTIALS", Code(() => Bad(on, "eva")));
    }

    [Fact]
    public void Per_ip_limit_and_forwarded_for_trust()
    {
        var ipl = Make(t => { t.Enabled = true; t.MaxPerLogin = 100; t.MaxPerIp = 4; });
        foreach (var who in new[] { "a", "b", "c", "d" }) Assert.Equal("AUTH_INVALID_CREDENTIALS", Code(() => Bad(ipl, who)));
        Assert.Equal("AUTH_RATE_LIMITED", Code(() => Bad(ipl, "e")));
        Assert.Equal("AUTH_INVALID_CREDENTIALS", Code(() => Bad(ipl, "e", "198.51.100.9")));

        Exec("DELETE FROM login_attempts");
        Code(() => Bad(Make(t => t.Enabled = true), "jan", "10.0.0.1", "192.0.2.55"));
        Assert.Equal(1, Scalar("SELECT COUNT(*) FROM login_attempts WHERE ip = '10.0.0.1'"));
        Exec("DELETE FROM login_attempts");
        Code(() => Bad(Make(t => { t.Enabled = true; t.TrustedProxies.Add("10.0.0.1"); }), "jan", "10.0.0.1", "192.0.2.55"));
        Assert.Equal(1, Scalar("SELECT COUNT(*) FROM login_attempts WHERE ip = '192.0.2.55'"));
    }

    [Fact]
    public void Missing_table_is_an_explicit_config_error()
    {
        Exec("DROP TABLE login_attempts");
        Assert.Equal("AUTH_CONFIG_ERROR", Code(() => Bad(Make(t => t.Enabled = true))));
    }
}
