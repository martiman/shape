<?php

/**
 * Notifications, part 2: delayed + coalesced mails, skip reasons, exclude_actor, recipient_filter, and the
 * cron-less runner (after-response batch, key-protected cron endpoint, lock, batch limit).
 *
 *   vendor/bin/tester tests/NotificationsAdvanced.phpt
 */

declare(strict_types=1);

use Shape\Notify\CollectingMailer;
use Shape\Notify\Notifier;
use Shape\Notify\NotifyRunner;
use ShapeRuntime\Auth\JwtIssuer;
use ShapeRuntime\Auth\LoginService;
use ShapeRuntime\Core\BatchExecutor;
use ShapeRuntime\Core\Database;
use ShapeRuntime\Core\MaskRegistry;
use ShapeRuntime\Core\ValidatorRegistry;
use Tester\Assert;

require __DIR__ . '/../vendor/autoload.php';

Tester\Environment::setup();

$tmp = sys_get_temp_dir() . '/shape-notify2-' . bin2hex(random_bytes(4)) . '.sqlite';
$dbCfg = ['dsn' => 'sqlite:' . $tmp];
$db = new Database($dbCfg);
$db->exec('CREATE TABLE users (id INTEGER PRIMARY KEY AUTOINCREMENT, email TEXT NOT NULL, password_hash TEXT NOT NULL, display_name TEXT, role TEXT NOT NULL, is_active INT NOT NULL DEFAULT 1, notify_email INT NOT NULL DEFAULT 1)', []);
$db->exec('CREATE TABLE items (id INTEGER PRIMARY KEY AUTOINCREMENT, owner_id INT NOT NULL, ticket TEXT NOT NULL, title TEXT NOT NULL, updated_by INT NULL)', []);
$db->exec('CREATE TABLE prefs (owner_id INT NOT NULL, kind TEXT NOT NULL, enabled INT NOT NULL)', []);
$db->exec('CREATE TABLE notification_outbox (id INTEGER PRIMARY KEY AUTOINCREMENT, rule TEXT NOT NULL, recipient TEXT NOT NULL, dedupe_key TEXT NOT NULL, subject TEXT NOT NULL, body_text TEXT NOT NULL, body_html TEXT NULL, status TEXT NOT NULL DEFAULT \'pending\', attempts INT NOT NULL DEFAULT 0, last_error TEXT NULL, created_at TEXT NOT NULL, sent_at TEXT NULL, send_after TEXT NULL, coalesce_key TEXT NULL, rows_json TEXT NULL, skip_reason TEXT NULL)', []);
foreach ([['alice@x.cz', 'user', 1, 1], ['bob@x.cz', 'user', 1, 1], ['root@x.cz', 'admin', 1, 1], ['carol@x.cz', 'user', 0, 1], ['dave@x.cz', 'user', 1, 0], ['', 'user', 1, 1]] as [$e, $r, $active, $notify]) {
    $db->exec('INSERT INTO users (email, password_hash, display_name, role, is_active, notify_email) VALUES (:e, :p, :n, :r, :a, :o)', ['e' => $e, 'p' => 'x', 'n' => $e, 'r' => $r, 'a' => $active, 'o' => $notify]);
}
// ids: alice 1, bob 2, root 3, carol 4 (inactive), dave 5 (opted out), blank 6 (no e-mail)
$db->exec('INSERT INTO prefs (owner_id, kind, enabled) VALUES (1, \'comment\', 1), (2, \'comment\', 0)', []);

$scopes = ['owner_id' => ['self' => true, 'unscoped_roles' => ['admin']]];
$masks = [
    'items.mine' => [
        'sql' => 'SELECT id, ticket, title, updated_by FROM items WHERE owner_id = :__scope_owner_id ORDER BY id',
        'sql_unscoped' => 'SELECT id, ticket, title, updated_by FROM items ORDER BY id',
        'params' => [], 'roles' => ['admin', 'user'], 'row_scopes' => ['owner_id'], 'description' => 'Items.',
    ],
    'prefs.allows' => [
        'sql' => 'SELECT enabled FROM prefs WHERE kind = :kind AND enabled = 1 AND owner_id = :__scope_owner_id',
        'sql_unscoped' => 'SELECT enabled FROM prefs WHERE kind = :kind AND enabled = 1',
        'params' => ['kind' => ['type' => 'string', 'required' => true]], 'roles' => ['admin', 'user'], 'row_scopes' => ['owner_id'], 'description' => 'Preference.',
    ],
];
$auth = ['driver' => 'jwt', 'jwt_secret' => 'test-secret-0123456789abcdef0123456789', 'jwt_issuer' => 't', 'jwt_audience' => 't', 'users_table' => 'users', 'scopes' => $scopes];
$executor = new BatchExecutor($db, new MaskRegistry($masks), new ValidatorRegistry([]));
$executor->setScoping([], $scopes);
$login = new LoginService($dbCfg, $auth, new JwtIssuer($auth));

$now = 1_800_000_000;
$clock = static function () use (&$now): int {
    return $now;
};
$make = static function (array $rules, array $extra = [], ?CollectingMailer $mailer = null) use ($db, $executor, $login, &$clock): array {
    $mailer ??= new CollectingMailer();
    return [new Notifier($db, $executor, $login, $mailer, ['rules' => $rules, 'max_attempts' => 3] + $extra, ['table' => 'users'], $clock), $mailer];
};
$outbox = static fn(string $where = '1=1'): array => array_map(
    static fn(array $r): array => array_combine(['id', 'rule', 'recipient', 'status', 'subject', 'text', 'send_after', 'skip_reason', 'ckey'], $r),
    $db->run("SELECT id, rule, recipient, status, subject, body_text, send_after, skip_reason, coalesce_key FROM notification_outbox WHERE {$where} ORDER BY id", [])['rows']
);

// ── delay + coalescing ───────────────────────────────────────────────────────────────────────────
$rule = [
    'mask' => 'items.mine', 'to' => ['users' => ['roles' => ['user']]], 'repeat_days' => 7, 'delay_seconds' => 120,
    'coalesce_key' => 'ticket', 'key' => 'id', 'subject' => 'Changes on {coalesce}: {count}', 'columns' => ['title'],
];
[$n, $mailer] = $make(['c' => $rule]);
$db->exec("INSERT INTO items (owner_id, ticket, title) VALUES (1, 'T-1', 'first comment'), (2, 'T-1', 'bob only')", []);
$s = $n->enqueue();
Assert::same(2, $s['queued']);                                   // alice and bob: one mail each, per recipient
$ob = $outbox();
Assert::same(['alice@x.cz', 'bob@x.cz'], array_column($ob, 'recipient'));
Assert::same(gmdate('Y-m-d H:i:s', $now + 120), $ob[0]['send_after']);
Assert::same('T-1', $ob[0]['ckey']);
Assert::same(['sent' => 0, 'failed' => 0, 'retry' => 0], $n->deliver());   // still inside the window
Assert::count(0, $mailer->sent);

$now += 60;                                                      // a second change inside the window merges
$db->exec("INSERT INTO items (owner_id, ticket, title) VALUES (1, 'T-1', 'second comment'), (1, 'T-2', 'other ticket')", []);
$s = $n->enqueue();
Assert::same(1, $s['queued']);                                   // T-2 opens its own group
Assert::same(2, $s['merged']);                                   // T-1 (alice, now 2 rows) and T-1 (bob, unchanged)
$ob = $outbox("rule = 'c'");
Assert::same(['alice@x.cz', 'bob@x.cz', 'alice@x.cz'], array_column($ob, 'recipient'));   // T-2 is a separate coalesce group
Assert::same('Changes on T-1: 2', $ob[0]['subject']);
Assert::contains('first comment', $ob[0]['text']);
Assert::contains('second comment', $ob[0]['text']);
Assert::same(gmdate('Y-m-d H:i:s', 1_800_000_000 + 120), $ob[0]['send_after']);   // window fixed by the first event
Assert::same('Changes on T-2: 1', $ob[2]['subject']);
Assert::same(0, $n->enqueue()['queued']);                        // nothing new: no extra rows, no change
Assert::count(3, $outbox("rule = 'c'"));

$now += 61;                                                      // window over (alice T-1 due at +120, T-2 at +180)
Assert::same(['sent' => 2, 'failed' => 0, 'retry' => 0], $n->deliver());
Assert::same(['alice@x.cz', 'bob@x.cz'], array_column($mailer->sent, 'to'));
$now += 60;
Assert::same(1, $n->deliver()['sent']);                          // the T-2 mail
$db->exec("INSERT INTO items (owner_id, ticket, title) VALUES (1, 'T-1', 'third comment')", []);
$s = $n->enqueue();
Assert::same([1, 0, 2, 0], [$s['queued'], $s['merged'], $s['skipped'], 0]);   // earlier mail already sent: a NEW window opens for the changed list only
Assert::count(1, $outbox("rule = 'c' AND status = 'pending'"));  // alice T-1 again

// no delay_seconds / coalesce_key: unchanged behaviour (sent at once, plain insert, works on the legacy columns)
[$plain] = $make(['p' => ['mask' => 'items.mine', 'to' => ['users' => ['roles' => ['admin']]], 'repeat_days' => 0, 'columns' => ['title']]]);
Assert::same(1, $plain->enqueue()['queued']);
Assert::null($outbox("rule = 'p'")[0]['send_after']);

// ── skip reasons ─────────────────────────────────────────────────────────────────────────────────
[$k] = $make(['s' => ['mask' => 'items.mine', 'to' => ['users' => ['roles' => ['user'], 'optout_column' => 'notify_email']], 'repeat_days' => 7]], ['skip_log' => true]);
$s = $k->enqueue();
Assert::same(['inactive' => 1, 'opted_out' => 1, 'no_email' => 1], $s['rules']['s']['skips']);
$sk = $outbox("rule = 's' AND status = 'skipped'");
Assert::same(['inactive', 'opted_out', 'no_email'], array_column($sk, 'skip_reason'));   // carol, dave, blank
Assert::same(['carol@x.cz', 'dave@x.cz', ''], array_column($sk, 'recipient'));
Assert::same(0, count($outbox("rule = 's' AND status = 'pending' AND recipient = 'carol@x.cz'")));
$before = count($outbox());
$k->enqueue();                                                   // same skips are not written again within repeat_days
Assert::same($before, count($outbox()));
// without skip_log the static skips stay silent
[$quiet] = $make(['q' => ['mask' => 'items.mine', 'to' => ['users' => ['roles' => ['user']]]]]);
Assert::same([], $quiet->enqueue()['rules']['q']['skips']);

// ── exclude_actor ────────────────────────────────────────────────────────────────────────────────
$db->exec('DELETE FROM items', []);
$db->exec("INSERT INTO items (owner_id, ticket, title, updated_by) VALUES (1, 'T-9', 'alice edited her own', 1), (2, 'T-9', 'bob item changed by alice', 1), (2, 'T-9', 'bob item changed by bob', 2)", []);
[$ea] = $make(['a' => ['mask' => 'items.mine', 'to' => ['users' => ['roles' => ['user', 'admin']]], 'repeat_days' => 0, 'exclude_actor' => true, 'columns' => ['title']]], ['skip_log' => false]);
$s = $ea->enqueue();
Assert::same(['actor' => 1], $s['rules']['a']['skips']);        // alice: her only row is her own change
$a = $outbox("rule = 'a'");
Assert::same(['skipped', 'pending', 'pending'], array_column($a, 'status'));
$byRecipient = [];
foreach ($a as $r) {
    $byRecipient[$r['recipient']][] = $r;
}
Assert::same('actor', $byRecipient['alice@x.cz'][0]['skip_reason']);
Assert::same('skipped', $byRecipient['alice@x.cz'][0]['status']);
Assert::contains('bob item changed by alice', $byRecipient['bob@x.cz'][0]['text']);       // others still hear about it
Assert::notContains('bob item changed by bob', $byRecipient['bob@x.cz'][0]['text']);      // ... but not about their own change
Assert::contains('alice edited her own', $byRecipient['root@x.cz'][0]['text']);            // admin sees all, wasn't the actor
Assert::same(0, (int)$db->run("SELECT COUNT(*) FROM notification_outbox WHERE rule = 'a' AND recipient = 'alice@x.cz' AND status = 'pending'", [])['rows'][0][0]);

// ── recipient_filter ─────────────────────────────────────────────────────────────────────────────
[$rf] = $make(['f' => ['mask' => 'items.mine', 'to' => ['users' => ['roles' => ['user']]], 'repeat_days' => 0, 'columns' => ['title'],
    'recipient_filter' => ['mask' => 'prefs.allows', 'params' => ['kind' => 'comment']]]]);
$s = $rf->enqueue();
Assert::same(1, $s['rules']['f']['queued']);                    // alice: preference on
Assert::same(['filter' => 1], $s['rules']['f']['skips']);       // bob: preference off
$f = $outbox("rule = 'f'");
Assert::same(['alice@x.cz', 'bob@x.cz'], array_column($f, 'recipient'));
Assert::same(['pending', 'skipped'], array_column($f, 'status'));
Assert::same('filter', $f[1]['skip_reason']);
$db->exec("UPDATE prefs SET enabled = 1 WHERE owner_id = 2", []);
Assert::same(2, $rf->enqueue()['rules']['f']['queued']);        // preference switched on: bob is mailed now

// ── push(): app code feeds a rule (no mask), same delay / coalescing / subject_many ──────────────
$db->exec("DELETE FROM notification_outbox", []);
[$pu, $pm] = $make(['evt' => ['push' => true, 'repeat_days' => 0, 'delay_seconds' => 120, 'coalesce_key' => 'issue', 'subject' => 'Comment on {coalesce}', 'subject_many' => '{count} updates on {coalesce}', 'columns' => ['text']]]);
Assert::same(0, $pu->enqueue()['queued']);                                  // push-only rules are not evaluated
Assert::same('queued', $pu->push('evt', 'alice@x.cz', [['issue' => 'T-1', 'id' => 1, 'text' => 'one']]));
Assert::same('merged', $pu->push('evt', 'alice@x.cz', [['issue' => 'T-1', 'id' => 2, 'text' => 'two']]));
Assert::same('queued', $pu->push('evt', 'alice@x.cz', [['issue' => 'T-2', 'id' => 3, 'text' => 'other']]));
Assert::same('skipped', $pu->push('evt', 'not-an-address', [['issue' => 'T-1', 'id' => 4, 'text' => 'x']]));
$e = $outbox("rule = 'evt'");
Assert::same(['2 updates on T-1', 'Comment on T-2'], array_column($e, 'subject'));
Assert::contains('two', $e[0]['text']);
$pu->skip('evt', 'bob@x.cz', 'pref_off', [['issue' => 'T-1', 'id' => 5]]);
Assert::contains('"issue":"T-1"', (string)$db->run("SELECT rows_json FROM notification_outbox WHERE status = 'skipped'", [])['rows'][0][0]);   // the skipped rows are kept for diagnosis
[$cu, $cm] = $make(['own' => ['push' => true, 'repeat_days' => 0, 'render' => static fn(string $r, array $rows, int $t, int $m, string $k): array => ['subject' => "Own {$t} for {$k}", 'text' => implode('+', array_column($rows, 'x')), 'html' => '<b>x</b>']]]);
$cu->push('own', 'alice@x.cz', [['x' => 'a']], 'K');
Assert::same(['Own 1 for K'], array_column($outbox("rule = 'own'"), 'subject'));
Assert::same('a', $outbox("rule = 'own'")[0]['text']);
Assert::same('pref_off', $outbox("rule = 'evt' AND status = 'skipped'")[0]['skip_reason']);
$pu->push('evt', 'carl@x.cz', [['issue' => 'T-7', 'id' => 7, 'text' => 'no wait']], null, 0);       // per-call delay override
Assert::same(gmdate('Y-m-d H:i:s', $now), $outbox("rule = 'evt' AND recipient = 'carl@x.cz'")[0]['send_after']);
$m = Shape\Notify\MimeMessage::build('a@x.cz', '', 'b@x.cz', 's', 't', null, 'reply@x.cz');
Assert::same('reply@x.cz', $m['headers']['Reply-To']);
Assert::false(isset(Shape\Notify\MimeMessage::build('a@x.cz', '', 'b@x.cz', 's', 't', null, "bad\r\nBcc: x@x.cz")['headers']['Reply-To']));
Assert::throws(fn() => $pu->push('nope', 'a@x.cz', [['id' => 1]]), InvalidArgumentException::class);

// ── runner: batch limit, lock, after-response, key-protected cron ────────────────────────────────
$db->exec("DELETE FROM notification_outbox", []);
$cfg = ['db' => $dbCfg, 'auth' => $auth, 'masks' => $masks, 'scopes' => $scopes, 'notifications' => ['max_attempts' => 3, 'rules' => [
    'r' => ['mask' => 'items.mine', 'to' => ['users' => ['roles' => ['user', 'admin']]], 'repeat_days' => 0, 'columns' => ['title']],
]]];
$lockFile = sys_get_temp_dir() . '/shape-notify-test-' . bin2hex(random_bytes(3)) . '.lock';
$pend = static function () use ($db): int {
    return (int)$db->run("SELECT COUNT(*) FROM notification_outbox WHERE status = 'pending'", [])['rows'][0][0];
};
$mail = new CollectingMailer();
$r = NotifyRunner::process($cfg, ['enqueue' => true, 'limit' => 2, 'mailer' => $mail, 'lock_file' => $lockFile]);
Assert::same(['sent' => 2, 'failed' => 0, 'retry' => 0, 'queued' => 3], $r);                 // limit caps the batch ...
Assert::same(1, $pend());                                                                    // ... the rest waits
$held = fopen($lockFile, 'c');
Assert::true(flock($held, LOCK_EX | LOCK_NB));                                               // someone else is running
Assert::null(NotifyRunner::process($cfg, ['mailer' => $mail, 'lock_file' => $lockFile]));    // -> we back off, nothing sent
Assert::same(1, $pend());
Assert::same(409, NotifyRunner::cron($cfg, 'k3y', 'k3y', ['mailer' => $mail, 'lock_file' => $lockFile])['status']);
Assert::same(['ran' => false], NotifyRunner::withLock($lockFile, static fn() => 1));
flock($held, LOCK_UN);
fclose($held);
Assert::same(['ran' => true, 'result' => 7], NotifyRunner::withLock($lockFile, static fn() => 7));

$finished = 0;
$r = NotifyRunner::runAfterResponse($cfg, ['finish' => static function () use (&$finished): void { $finished++; }, 'mailer' => $mail, 'lock_file' => $lockFile]);
Assert::same(1, $finished);                                                                  // reply flushed first
Assert::same(1, $r['sent']);
Assert::same(0, $pend());
Assert::null(NotifyRunner::runAfterResponse(['db' => $dbCfg], ['finish' => static function (): void {}]));   // no notifications block: no-op

foreach ([[ 'k3y', null], ['k3y', ''], ['k3y', 'wrong'], ['', ''], ['', 'k3y']] as [$expected, $given]) {
    $c = NotifyRunner::cron($cfg, $expected, $given, ['mailer' => $mail, 'lock_file' => $lockFile]);
    Assert::same(403, $c['status']);                                                         // bad / missing key, or endpoint disabled
    Assert::notContains('k3y', $c['body']);
}
$c = NotifyRunner::cron($cfg, 'k3y', 'k3y', ['mailer' => $mail, 'lock_file' => $lockFile]);
Assert::same(200, $c['status']);
Assert::match('queued %d%, sent %d%, retry 0, failed 0', $c['body']);

@unlink($lockFile);
@unlink($tmp);
