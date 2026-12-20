<?php

/**
 * auth.login_throttle: failed-login counting per login and per IP, 429 + retry_after,
 * reset on success, window expiry, disabled-by-default behaviour. SQLite file DB.
 *
 *   vendor/bin/tester tests/LoginThrottle.phpt
 */

declare(strict_types=1);

use ShapeRuntime\Auth\JwtIssuer;
use ShapeRuntime\Auth\LoginService;
use ShapeRuntime\Core\ApiException;
use ShapeRuntime\Core\Database;
use Tester\Assert;

require __DIR__ . '/../vendor/autoload.php';

Tester\Environment::setup();

$catch = static function (callable $fn): array {
    try {
        $fn();
    } catch (ApiException $e) {
        return [$e->apiCode(), $e->status(), $e->details()];
    }
    return ['(none)', 0, []];
};

$pw = password_hash('secret-pass-1', PASSWORD_BCRYPT);
$tmp = tempnam(sys_get_temp_dir(), 'shape_thr_') . '.sqlite';
$db = new Database(['dsn' => 'sqlite:' . $tmp]);
$db->exec('CREATE TABLE users (id INTEGER PRIMARY KEY AUTOINCREMENT, email VARCHAR(100) NOT NULL, password_hash VARCHAR(255) NOT NULL, display_name VARCHAR(100), role VARCHAR(20) NOT NULL, is_active INT NOT NULL DEFAULT 1, updated_at VARCHAR(32))', []);
$db->exec('CREATE TABLE refresh_tokens (id INTEGER PRIMARY KEY AUTOINCREMENT, user_id INT NOT NULL, token_hash VARCHAR(64) NOT NULL, expires_at VARCHAR(32) NOT NULL, revoked_at VARCHAR(32), replaced_by_token_id INT, last_used_at VARCHAR(32))', []);
$db->exec('CREATE TABLE login_attempts (id INTEGER PRIMARY KEY AUTOINCREMENT, login_key VARCHAR(190) NOT NULL, ip VARCHAR(45) NOT NULL, created_at INT NOT NULL)', []);
$db->exec("INSERT INTO users (email, password_hash, display_name, role) VALUES ('jan', '{$pw}', 'Jan', 'user'), ('eva', '{$pw}', 'Eva', 'user')", []);

$make = static function (array $throttle) use ($tmp): LoginService {
    $auth = ['driver' => 'jwt', 'jwt_secret' => 'test-secret-please-ignore-0123456789', 'login_format' => 'any'] + ['login_throttle' => $throttle];
    return new LoginService(['dsn' => 'sqlite:' . $tmp], $auth, new JwtIssuer($auth));
};
$val = static fn(string $sql) => $db->run($sql, [])['rows'][0][0];
$bad = static fn(LoginService $l, string $who = 'jan') => $l->login(['email' => $who, 'password' => 'wrong']);
$_SERVER['REMOTE_ADDR'] = '203.0.113.7';

// 1. Disabled (default): never throttles, never touches the table.
$off = $make(['enabled' => false]);
for ($i = 0; $i < 12; $i++) {
    Assert::same('AUTH_INVALID_CREDENTIALS', $catch(fn() => $bad($off))[0]);
}
Assert::same(0, (int)$val('SELECT COUNT(*) FROM login_attempts'));

// 2. Per-login limit: 3 failures, 4th attempt is 429 even with the right password.
$on = $make(['enabled' => true, 'max_per_login' => 3, 'max_per_ip' => 100]);
for ($i = 0; $i < 3; $i++) {
    Assert::same('AUTH_INVALID_CREDENTIALS', $catch(fn() => $bad($on))[0]);
}
[$code, $status, $details] = $catch(fn() => $on->login(['email' => 'jan', 'password' => 'secret-pass-1']));
Assert::same('AUTH_RATE_LIMITED', $code);
Assert::same(429, $status);
Assert::true($details['retry_after'] >= 1 && $details['retry_after'] <= 900);
// Case-insensitive key; unknown login behaves the same as a known one.
Assert::same('AUTH_RATE_LIMITED', $catch(fn() => $bad($on, 'JAN'))[0]);
for ($i = 0; $i < 3; $i++) {
    Assert::same('AUTH_INVALID_CREDENTIALS', $catch(fn() => $bad($on, 'ghost'))[0]);
}
Assert::same('AUTH_RATE_LIMITED', $catch(fn() => $bad($on, 'ghost'))[0]);
// Another login is unaffected (per-IP limit is high).
Assert::notSame('', $on->login(['email' => 'eva', 'password' => 'secret-pass-1'])['access_token']);

// 3. Window expiry: age the rows → login works again, and success clears the counter.
$db->exec('UPDATE login_attempts SET created_at = created_at - 100000', []);
Assert::notSame('', $on->login(['email' => 'jan', 'password' => 'secret-pass-1'])['access_token']);
Assert::same(0, (int)$val("SELECT COUNT(*) FROM login_attempts WHERE login_key = 'jan'"));

// 4. Success resets the per-login counter before the limit is hit.
$on2 = $make(['enabled' => true, 'max_per_login' => 3, 'max_per_ip' => 100]);
$catch(fn() => $bad($on2, 'eva'));
$catch(fn() => $bad($on2, 'eva'));
Assert::notSame('', $on2->login(['email' => 'eva', 'password' => 'secret-pass-1'])['access_token']);
for ($i = 0; $i < 2; $i++) {
    Assert::same('AUTH_INVALID_CREDENTIALS', $catch(fn() => $bad($on2, 'eva'))[0]);
}

// 5. Per-IP limit blocks other logins from the same IP, not other IPs.
$db->exec('DELETE FROM login_attempts', []);
$ipl = $make(['enabled' => true, 'max_per_login' => 100, 'max_per_ip' => 4]);
foreach (['a', 'b', 'c', 'd'] as $who) {
    Assert::same('AUTH_INVALID_CREDENTIALS', $catch(fn() => $bad($ipl, $who))[0]);
}
Assert::same('AUTH_RATE_LIMITED', $catch(fn() => $bad($ipl, 'e'))[0]);
$_SERVER['REMOTE_ADDR'] = '198.51.100.9';
Assert::same('AUTH_INVALID_CREDENTIALS', $catch(fn() => $bad($ipl, 'e'))[0]);

// 6. X-Forwarded-For is ignored unless REMOTE_ADDR is a trusted proxy.
$db->exec('DELETE FROM login_attempts', []);
$_SERVER['REMOTE_ADDR'] = '10.0.0.1';
$_SERVER['HTTP_X_FORWARDED_FOR'] = '192.0.2.55';
$catch(fn() => $bad($make(['enabled' => true])));
Assert::same('10.0.0.1', $val('SELECT ip FROM login_attempts'));
$db->exec('DELETE FROM login_attempts', []);
$catch(fn() => $bad($make(['enabled' => true, 'trusted_proxies' => ['10.0.0.1']])));
Assert::same('192.0.2.55', $val('SELECT ip FROM login_attempts'));

// 7. Missing table with throttling on → explicit config error (not a silent bypass).
$db->exec('DROP TABLE login_attempts', []);
Assert::same('AUTH_CONFIG_ERROR', $catch(fn() => $bad($make(['enabled' => true])))[0]);

@unlink($tmp);
