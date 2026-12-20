<?php

declare(strict_types=1);

namespace Shape\Notify;

use Shape\ShapeRouter;
use ShapeRuntime\Auth\JwtIssuer;
use ShapeRuntime\Auth\LoginService;
use ShapeRuntime\Core\Database;
use ShapeRuntime\Core\MaskRegistry;
use ShapeRuntime\Core\ValidatorRegistry;

/**
 * Processing the notification queue on hostings WITHOUT a reliable cron:
 *
 *   1. {@see runAfterResponse()}  at the very end of `api.php`: the reply is flushed to the client first, then a
 *      small, time-boxed batch of due mails is delivered. The user never waits for SMTP.
 *   2. {@see cron()}              behind a key-protected URL (`public/cron.php`) that any external scheduler can
 *      call every few minutes (a "web cron"): evaluates the time-based rules and delivers.
 *
 * Both take an exclusive lock, so overlapping requests never deliver the same row twice. Neither throws.
 *
 * Options (all optional): `limit` (max mails per run, default 20), `max_seconds` (wall-time budget, default 8),
 * `enqueue` (also evaluate the rules, default false after a response / true for cron), `lock_file`,
 * `mailer` (a {@see MailerInterface}, default from `notifications.transport`).
 */
final class NotifyRunner
{
    public const DEFAULT_LIMIT = 20;
    public const DEFAULT_MAX_SECONDS = 8.0;

    /**
     * Call this as the LAST line of the request: `Shape\Notify\NotifyRunner::runAfterResponse($config);`
     * No-op when the config has no `notifications` block. Without `fastcgi_finish_request` (CLI, mod_php, the
     * built-in server) it flushes the output buffers and still runs, so it never silently does nothing.
     *
     * @param array<string, mixed> $config result of ShapeApp::fromDatabase / fromEntities
     * @param array<string, mixed> $opts
     * @return array{sent:int, failed:int, retry:int}|null null when nothing ran (no config, or another run holds the lock)
     */
    public static function runAfterResponse(array $config, array $opts = []): ?array
    {
        if (!is_array($config['notifications'] ?? null)) {
            return null;
        }
        $finish = $opts['finish'] ?? null;
        if (is_callable($finish)) {
            $finish();
        } elseif (function_exists('fastcgi_finish_request')) {
            fastcgi_finish_request();
        } else {
            while (ob_get_level() > 0) {
                @ob_end_flush();
            }
            flush();
        }
        @ignore_user_abort(true);
        return self::process($config, $opts + ['enqueue' => false]);
    }

    /**
     * One locked, time-boxed run.
     *
     * @param array<string, mixed> $config
     * @param array<string, mixed> $opts
     * @return array{sent:int, failed:int, retry:int, queued:int}|null null = lock held elsewhere / not configured / failed
     */
    public static function process(array $config, array $opts = []): ?array
    {
        $notify = is_array($config['notifications'] ?? null) ? $config['notifications'] : null;
        if ($notify === null) {
            return null;
        }
        $lock = self::lock((string)($opts['lock_file'] ?? self::defaultLockFile($config)));
        if ($lock === null) {
            return null;
        }
        try {
            $notifier = self::notifier($config, $opts['mailer'] ?? null);
            $queued = 0;
            if (($opts['enqueue'] ?? false) === true) {
                $queued = $notifier->enqueue()['queued'];
            }
            $d = $notifier->deliver(false, max(1, (int)($opts['limit'] ?? self::DEFAULT_LIMIT)), (float)($opts['max_seconds'] ?? self::DEFAULT_MAX_SECONDS));
            return $d + ['queued' => $queued];
        } catch (\Throwable) {
            return null;   // never break the request / the scheduler; pending rows stay pending
        } finally {
            self::unlock($lock);
        }
    }

    /**
     * Body of a key-protected `cron.php`. The key must come from configuration (an empty configured key disables
     * the endpoint); it is compared in constant time and never echoed or logged.
     *
     *   // public/cron.php
     *   $r = Shape\Notify\NotifyRunner::cron($config, (string)getenv('NOTIFY_CRON_KEY'), $_GET['key'] ?? null);
     *   http_response_code($r['status']); header('Content-Type: text/plain'); echo $r['body'];
     *
     * @param array<string, mixed> $config
     * @param array<string, mixed> $opts see the class doc; `enqueue` defaults to true here
     * @return array{status:int, body:string} 403 wrong / missing key, 409 another run is active, 200 done, 500 failed
     */
    public static function cron(array $config, string $expectedKey, ?string $providedKey, array $opts = []): array
    {
        if ($expectedKey === '' || $providedKey === null || $providedKey === '' || !hash_equals($expectedKey, $providedKey)) {
            return ['status' => 403, 'body' => 'forbidden'];
        }
        $r = self::process($config, $opts + ['enqueue' => true, 'limit' => 100, 'max_seconds' => 25.0]);
        if ($r === null) {
            return ['status' => is_array($config['notifications'] ?? null) && self::lockIsHeld((string)($opts['lock_file'] ?? self::defaultLockFile($config))) ? 409 : 500, 'body' => 'not run'];
        }
        return ['status' => 200, 'body' => sprintf('queued %d, sent %d, retry %d, failed %d', $r['queued'], $r['sent'], $r['retry'], $r['failed'])];
    }

    /** Builds the notifier the CLI uses (same wiring as {@see NotifyCommand}). */
    public static function notifier(array $config, ?MailerInterface $mailer = null): Notifier
    {
        $notify = is_array($config['notifications'] ?? null) ? $config['notifications'] : [];
        $db = new Database($config['db'] ?? []);
        $auth = is_array($config['auth'] ?? null) ? $config['auth'] : [];
        $executor = ShapeRouter::buildExecutor(
            $config,
            is_array($config['_shape'] ?? null) ? $config['_shape'] : [],
            $db,
            new MaskRegistry($config['masks'] ?? []),
            new ValidatorRegistry($config['validators'] ?? [])
        );
        $login = new LoginService($config['db'] ?? [], $auth, new JwtIssuer($auth));
        $mailer ??= NotifyCommand::mailerFromConfig(is_array($notify['transport'] ?? null) ? $notify['transport'] : ['driver' => 'log']);
        return new Notifier($db, $executor, $login, $mailer, $notify, ['table' => $auth['users_table'] ?? 'users']);
    }

    /** @param array<string, mixed> $config */
    private static function defaultLockFile(array $config): string
    {
        $n = is_array($config['notifications'] ?? null) ? $config['notifications'] : [];
        return sys_get_temp_dir() . '/shape-notify-' . substr(hash('sha256', json_encode($config['db'] ?? []) . '|' . ($n['outbox_table'] ?? Notifier::DEFAULT_OUTBOX)), 0, 16) . '.lock';
    }

    /**
     * Run `$fn` under the same exclusive lock the runner uses (for apps with their own queue loop, e.g. extra daily
     * jobs next to the delivery). Returns `['ran' => false]` when another run holds the lock, else `['ran' => true, 'result' => ...]`.
     *
     * @return array{ran:bool, result?:mixed}
     */
    public static function withLock(string $lockFile, callable $fn): array
    {
        $h = self::lock($lockFile);
        if ($h === null) {
            return ['ran' => false];
        }
        try {
            return ['ran' => true, 'result' => $fn()];
        } finally {
            self::unlock($h);
        }
    }

    /** @return resource|null */
    private static function lock(string $file)
    {
        $h = @fopen($file, 'c');
        if ($h === false) {
            return null;
        }
        if (!flock($h, LOCK_EX | LOCK_NB)) {
            fclose($h);
            return null;
        }
        return $h;
    }

    /** @param resource $h */
    private static function unlock($h): void
    {
        flock($h, LOCK_UN);
        fclose($h);
    }

    private static function lockIsHeld(string $file): bool
    {
        $h = self::lock($file);
        if ($h === null) {
            return true;
        }
        self::unlock($h);
        return false;
    }
}
