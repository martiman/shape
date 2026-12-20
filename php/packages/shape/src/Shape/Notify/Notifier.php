<?php

declare(strict_types=1);

namespace Shape\Notify;

use ShapeRuntime\Auth\LoginService;
use ShapeRuntime\Core\ApiException;
use ShapeRuntime\Core\BatchExecutor;
use ShapeRuntime\Core\Database;

/**
 * E-mail notifications: a rule is "run this mask, mail the rows". Two phases so a mail server hiccup
 * never loses or duplicates a notification:
 *
 *   enqueue()  evaluate the rules and write one `notification_outbox` row per recipient (deduplicated)
 *   deliver()  send the pending rows through the transport, retrying up to `max_attempts`
 *
 * Who sees what is decided by the same rules as the API. `to: users` runs the mask AS each user, with the
 * claims their own token would carry (row scopes, tenancy, mask roles), so a notification can never contain a
 * row that user could not open. `to: column` / `to: emails` run the mask once as the configured `run_as`
 * context — an explicit, reviewable choice.
 *
 * Rule config (see DB-FIRST.md, "E-mail notifications"):
 *
 *   'expiring_contracts' => [
 *       'mask'        => 'contracts.expiring',
 *       'params'      => ['days' => 60],
 *       'to'          => ['users' => ['roles' => ['user']]],     // or ['column' => 'owner_email', 'run_as' => ['role' => 'admin']]
 *                                                               // or ['emails' => ['legal@example.com'], 'run_as' => ['role' => 'admin']]
 *       'key'         => 'id',          // column that identifies an item (default: id)
 *       'repeat_days' => 7,             // same list to the same person at most once per N days (default 7)
 *       'max_rows'    => 50,            // rows listed per mail (default 50, max 199); "… and N more" beyond
 *       'subject'     => 'Contracts ending soon: {count}',
 *       'intro'       => 'These contracts end within 60 days:',
 *       'columns'     => ['title', 'end_date'],
 *       'labels'      => ['title' => 'Contract', 'end_date' => 'Ends'],
 *   ]
 *
 * Event rules: add `'on' => ['table' => 'tickets', 'actions' => ['insert', 'update']]` (`actions` optional, `table`
 * may be a list) and the rule is also evaluated right after a successful mutation of that table, see
 * {@see onChanges()}. `'send' => 'later'` leaves delivery to the next cron run (default: send immediately).
 *
 * Optional per-rule extras (they need the extended outbox columns, see DB-FIRST.md):
 *   'delay_seconds'    => 120,            // hold the mail this long before it may be sent
 *   'coalesce_key'     => 'issue_key',    // result column; rows sharing its value merge into ONE pending mail per recipient
 *   'exclude_actor'    => 'updated_by',   // (true = `updated_by`) rows the recipient changed themselves are dropped
 *   'subject_many'     => '{count} changes on {coalesce}',   // subject when the mail holds more than one row
 *   'render'           => fn(string $rule, array $rows, int $total, int $more, string $ckey): array => [...],   // own layout: ['subject','text','html']
 *   'push'             => true,           // no mask: the rule is fed by Notifier::push()
 *   'recipient_filter' => ['mask' => 'notify.allows', 'params' => ['kind' => 'comment']],   // run AS the recipient; no row = skipped
 * and on the notifications block: 'skip_log' => true records every skipped recipient with a reason code.
 */
final class Notifier
{
    public const DEFAULT_OUTBOX = 'notification_outbox';
    private const DEFAULT_MAX_ROWS = 50;
    private const MAX_ROWS_CAP = 199;
    private const DEFAULT_REPEAT_DAYS = 7;

    /**
     * @param array<string, mixed> $config the `notifications` block
     * @param array<string, mixed> $usersConfig ['table' => 'users'] (login table of the app)
     */
    public function __construct(
        private readonly Database $db,
        private readonly ?BatchExecutor $executor,
        private readonly ?LoginService $login,
        private readonly MailerInterface $mailer,
        private readonly array $config,
        private readonly array $usersConfig = [],
        private readonly ?\Closure $clock = null,
    ) {
    }

    /**
     * Evaluate rules and queue mails.
     *
     * `skipped` counts de-duplicated mails, `merged` mails folded into a pending one (coalescing), `skips` the
     * recipients left out, by reason code (actor, filter, opted_out, inactive, no_email).
     *
     * @return array{queued:int, skipped:int, merged:int, rules: array<string, array{queued:int, skipped:int, merged:int, skips:array<string,int>, errors:list<string>}>}
     */
    public function enqueue(?string $onlyRule = null, bool $dryRun = false): array
    {
        $summary = ['queued' => 0, 'skipped' => 0, 'merged' => 0, 'rules' => []];
        $rules = is_array($this->config['rules'] ?? null) ? $this->config['rules'] : [];
        if ($onlyRule !== null && !isset($rules[$onlyRule])) {
            throw new \InvalidArgumentException("Unknown notification rule '{$onlyRule}'. Known: " . implode(', ', array_keys($rules)) . '.');
        }

        foreach ($rules as $name => $rule) {
            $name = (string)$name;
            if ($onlyRule !== null && $name !== $onlyRule) {
                continue;
            }
            $rule = is_array($rule) ? $rule : [];
            if (($rule['push'] ?? false) === true && (string)($rule['mask'] ?? '') === '') {
                continue;   // push-only rule: fed by push(), nothing to evaluate
            }
            $r = ['queued' => 0, 'skipped' => 0, 'merged' => 0, 'skips' => [], 'errors' => []];
            try {
                foreach ($this->batches($name, $rule) as $batch) {
                    if (isset($batch['skip'])) {
                        $r['skips'][$batch['skip']] = ($r['skips'][$batch['skip']] ?? 0) + 1;
                        if (!$dryRun) {
                            $this->recordSkip($name, $batch['to'], $batch['skip'], $rule, $batch['rows'] ?? []);
                        }
                        continue;
                    }
                    foreach ($this->groups($rule, $batch) as $group) {
                        $res = $this->queueGroup($name, $rule, $group, $dryRun);
                        $r[$res]++;
                    }
                }
            } catch (\Throwable $e) {
                // One broken rule (bad mask, unknown param) must not stop the others.
                $r['errors'][] = $e instanceof ApiException ? $e->apiCode() . ': ' . $e->getMessage() : $e->getMessage();
            }
            $summary['rules'][$name] = $r;
            $summary['queued'] += $r['queued'];
            $summary['skipped'] += $r['skipped'];
            $summary['merged'] += $r['merged'];
        }
        return $summary;
    }

    /**
     * Feed a rule from application code instead of a mask: "this person should hear about these rows". Uses the rule's
     * template, `delay_seconds`, `coalesce_key` (merging with a still-pending mail), `repeat_days` de-duplication and
     * `subject_many`, so an app with its own event capture gets the queue, retries and transports without a mask.
     * Declare such rules with `'push' => true` (no `mask`); set `repeat_days => 0` when every event must mail.
     *
     * @param list<array<string, mixed>> $rows the items (one row per change)
     * @param string|null $coalesce value of the coalesce group (e.g. the issue key); default: the first row's `coalesce_key` column value
     * @param int|null $delaySeconds overrides the rule's `delay_seconds` for this call
     * @return 'queued'|'merged'|'skipped'
     */
    public function push(string $rule, string $to, array $rows, ?string $coalesce = null, ?int $delaySeconds = null): string
    {
        $cfg = $this->pushRule($rule);
        $to = trim($to);
        if ($rows === [] || filter_var($to, FILTER_VALIDATE_EMAIL) === false) {
            return 'skipped';
        }
        $col = (string)($cfg['coalesce_key'] ?? '');
        $ckey = $coalesce ?? ($col !== '' ? self::cell($rows[0][$col] ?? null) : '');
        $rows = array_values($rows);
        if ($delaySeconds !== null) {
            $cfg['delay_seconds'] = max(0, $delaySeconds);   // per call, e.g. a delay kept in the app's settings
        }
        return $this->queueGroup($rule, $cfg, ['to' => $to, 'rows' => $rows, 'total' => count($rows), 'more' => 0, 'ckey' => $ckey], false);
    }

    /**
     * Record that a recipient was deliberately left out (reason code of your choice, e.g. `pref_off`). Written once per
     * `repeat_days` per rule + recipient + reason + item set; needs the extended outbox columns.
     *
     * @param list<array<string, mixed>> $rows
     */
    public function skip(string $rule, string $to, string $reason, array $rows = []): void
    {
        $this->recordSkip($rule, $to, $reason, $this->pushRule($rule), $rows);
    }

    /** @return array<string, mixed> */
    private function pushRule(string $rule): array
    {
        $rules = is_array($this->config['rules'] ?? null) ? $this->config['rules'] : [];
        if (!isset($rules[$rule]) || !is_array($rules[$rule])) {
            throw new \InvalidArgumentException("Unknown notification rule '{$rule}'.");
        }
        return $rules[$rule];
    }

    /**
     * Split one recipient's rows into mails: one per distinct value of `coalesce_key`, or a single one.
     *
     * @param array<string, mixed> $rule
     * @param array{to:string, rows:list<array<string, mixed>>, total:int, more:int} $batch
     * @return list<array{to:string, rows:list<array<string, mixed>>, total:int, more:int, ckey:string}>
     */
    private function groups(array $rule, array $batch): array
    {
        $col = (string)($rule['coalesce_key'] ?? '');
        if ($col === '') {
            return [$batch + ['ckey' => '']];
        }
        $by = [];
        foreach ($batch['rows'] as $row) {
            $by[self::cell($row[$col] ?? null)][] = $row;
        }
        $out = [];
        foreach ($by as $k => $rows) {
            $out[] = ['to' => $batch['to'], 'rows' => $rows, 'total' => count($rows), 'more' => 0, 'ckey' => (string)$k];
        }
        return $out;
    }

    /**
     * Queue (or merge, or de-duplicate) one mail.
     *
     * @param array<string, mixed> $rule
     * @param array{to:string, rows:list<array<string, mixed>>, total:int, more:int, ckey:string} $g
     * @return 'queued'|'skipped'|'merged'
     */
    private function queueGroup(string $name, array $rule, array $g, bool $dryRun): string
    {
        $delay = max(0, (int)($rule['delay_seconds'] ?? 0));
        $extended = $delay > 0 || (string)($rule['coalesce_key'] ?? '') !== '';
        $rows = $g['rows'];
        $total = $g['total'];
        $more = $g['more'];

        if ($extended) {
            $pending = $this->findPending($name, $g['to'], $g['ckey']);
            if ($pending !== null) {
                // Same recipient + key still waiting: fold the new rows into that mail (the window is fixed by the first event).
                $merged = $this->mergeRows($pending['rows'], $rows, (string)($rule['key'] ?? 'id'));
                $changed = count($merged) !== count($pending['rows']) || $merged !== $pending['rows'];
                if ($changed && !$dryRun) {
                    $maxRows = $this->maxRows($rule);
                    $mail = $this->render($name, $rule, array_slice($merged, 0, $maxRows), count($merged), max(0, count($merged) - $maxRows), $g['ckey']);
                    $this->updatePending((int)$pending['id'], $this->dedupeKey($name, $g['to'], $rule, $merged), $mail, array_slice($merged, 0, self::MAX_ROWS_CAP));
                }
                return 'merged';
            }
        }

        $mail = $this->render($name, $rule, $rows, $total, $more, $g['ckey']);
        $key = $this->dedupeKey($name, $g['to'], $rule, $rows);
        if ($this->recentlySent($name, $g['to'], $key, (int)($rule['repeat_days'] ?? self::DEFAULT_REPEAT_DAYS))) {
            return 'skipped';
        }
        if (!$dryRun) {
            $this->insertOutbox($name, $g['to'], $key, $mail, $extended ? ['send_after' => $this->time() + $delay, 'coalesce_key' => $g['ckey'], 'rows' => $rows] : null);
        }
        return 'queued';
    }

    /**
     * @param list<array<string, mixed>> $old
     * @param list<array<string, mixed>> $new
     * @return list<array<string, mixed>>
     */
    private function mergeRows(array $old, array $new, string $key): array
    {
        $out = [];
        $index = [];
        foreach (array_merge($old, $new) as $row) {
            $id = array_key_exists($key, $row) && is_scalar($row[$key]) ? (string)$row[$key] : hash('sha256', (string)json_encode($row));
            if (isset($index[$id])) {
                $out[$index[$id]] = $row;    // newer data for the same item wins, position kept
            } else {
                $index[$id] = count($out);
                $out[] = $row;
            }
        }
        return $out;
    }

    /** @param array<string, mixed> $rule */
    private function maxRows(array $rule): int
    {
        return max(1, min(self::MAX_ROWS_CAP, (int)($rule['max_rows'] ?? self::DEFAULT_MAX_ROWS)));
    }

    /** @return array{id:int, rows:list<array<string, mixed>>}|null */
    private function findPending(string $rule, string $to, string $ckey): ?array
    {
        $t = $this->db->quoteIdentifier($this->outbox());
        $res = $this->db->run(
            "SELECT id, rows_json FROM {$t} WHERE rule = :r AND recipient = :to AND coalesce_key = :k AND status = 'pending' AND attempts = 0 ORDER BY id DESC",
            ['r' => $rule, 'to' => $to, 'k' => $ckey]
        );
        if ($res['rows'] === []) {
            return null;
        }
        $rows = json_decode((string)$res['rows'][0][1], true);
        return ['id' => (int)$res['rows'][0][0], 'rows' => is_array($rows) ? array_values($rows) : []];
    }

    /**
     * @param array{subject:string, text:string, html:string} $mail
     * @param list<array<string, mixed>> $rows
     */
    private function updatePending(int $id, string $dedupeKey, array $mail, array $rows): void
    {
        $t = $this->db->quoteIdentifier($this->outbox());
        $this->db->exec(
            "UPDATE {$t} SET dedupe_key = :k, subject = :s, body_text = :t, body_html = :h, rows_json = :j WHERE id = :id",
            ['k' => $dedupeKey, 's' => mb_substr($mail['subject'], 0, 255), 't' => $mail['text'], 'h' => $mail['html'], 'j' => json_encode($rows, JSON_UNESCAPED_UNICODE), 'id' => $id]
        );
    }

    /**
     * Keep a trace of a recipient who was left out, so "why did I not get it?" has an answer.
     * Written once per `repeat_days` per rule + recipient + reason + item set.
     *
     * @param array<string, mixed> $rule
     * @param list<array<string, mixed>> $rows
     */
    private function recordSkip(string $name, string $to, string $reason, array $rule, array $rows): void
    {
        $to = mb_substr(MimeMessage::cleanHeader($to), 0, 190);
        $key = $this->dedupeKey($name, $to, $rule, $rows, $reason);
        if ($this->recentlySent($name, $to, $key, (int)($rule['repeat_days'] ?? self::DEFAULT_REPEAT_DAYS))) {
            return;
        }
        $t = $this->db->quoteIdentifier($this->outbox());
        $this->db->exec(
            "INSERT INTO {$t} (rule, recipient, dedupe_key, subject, body_text, body_html, status, attempts, skip_reason, rows_json, created_at) VALUES (:r, :to, :k, :s, '', NULL, 'skipped', 0, :why, :j, :now)",
            ['r' => $name, 'to' => $to, 'k' => $key, 's' => mb_substr($name, 0, 255), 'why' => $reason, 'j' => json_encode(array_slice($rows, 0, self::MAX_ROWS_CAP), JSON_UNESCAPED_UNICODE), 'now' => $this->now()]
        );
    }

    /**
     * Event trigger: evaluate the rules whose `on` matches a committed change, then (unless a rule says
     * `'send' => 'later'`) deliver the queue right away. Never throws: the mutation that caused it has already been
     * committed, and a failed mail simply stays pending for the next cron run.
     *
     * @param list<array{table:string,action:string,affected:int}> $changes
     * @return array{queued:int, sent:int}
     */
    public function onChanges(array $changes): array
    {
        $out = ['queued' => 0, 'sent' => 0];
        $rules = is_array($this->config['rules'] ?? null) ? $this->config['rules'] : [];
        $sendNow = false;
        foreach ($rules as $name => $rule) {
            if (!is_array($rule) || !self::matches($rule, $changes)) {
                continue;
            }
            $s = $this->enqueue((string)$name);
            $out['queued'] += $s['queued'];
            $sendNow = $sendNow || ($s['queued'] > 0 && ($rule['send'] ?? 'now') !== 'later');
        }
        if ($sendNow) {
            try {
                $out['sent'] = $this->deliver()['sent'];
            } catch (\Throwable) {
                // stays pending
            }
        }
        return $out;
    }

    /**
     * @param array<string, mixed> $rule
     * @param list<array{table:string,action:string,affected:int}> $changes
     */
    private static function matches(array $rule, array $changes): bool
    {
        $on = $rule['on'] ?? null;
        if (!is_array($on)) {
            return false;
        }
        $tables = array_values(array_map('strval', (array)($on['table'] ?? [])));
        $actions = array_values(array_map('strval', (array)($on['actions'] ?? [])));
        foreach ($changes as $c) {
            if (($tables === [] || in_array($c['table'], $tables, true)) && ($actions === [] || in_array($c['action'], $actions, true))) {
                return true;
            }
        }
        return false;
    }

    /** Whether any rule reacts to events (so the router knows to wire a listener). */
    public static function hasEventRules(array $config): bool
    {
        foreach (is_array($config['rules'] ?? null) ? $config['rules'] : [] as $rule) {
            if (is_array($rule) && is_array($rule['on'] ?? null)) {
                return true;
            }
        }
        return false;
    }

    /** Whether any rule needs the extended outbox columns (send_after, coalesce_key, rows_json, skip_reason). */
    public static function usesExtendedOutbox(array $config): bool
    {
        foreach (is_array($config['rules'] ?? null) ? $config['rules'] : [] as $rule) {
            if (is_array($rule) && (((int)($rule['delay_seconds'] ?? 0)) > 0 || ($rule['coalesce_key'] ?? '') !== '')) {
                return true;
            }
        }
        return false;
    }

    /**
     * Send pending outbox rows whose `send_after` has passed (rules with `delay_seconds` hold their mail until then).
     * `$maxSeconds` stops early once that much wall time has been spent (the rest stays pending for the next run).
     *
     * @return array{sent:int, failed:int, retry:int}
     */
    public function deliver(bool $dryRun = false, int $limit = 100, ?float $maxSeconds = null): array
    {
        $out = ['sent' => 0, 'failed' => 0, 'retry' => 0];
        $maxAttempts = max(1, (int)($this->config['max_attempts'] ?? 3));
        $t = $this->db->quoteIdentifier($this->outbox());
        $due = self::usesExtendedOutbox($this->config) ? ' AND (send_after IS NULL OR send_after <= :now)' : '';
        $params = ['max' => $maxAttempts] + ($due !== '' ? ['now' => $this->now()] : []);
        $res = $this->db->run(
            "SELECT id, recipient, subject, body_text, body_html, attempts FROM {$t} WHERE status = 'pending' AND attempts < :max{$due} ORDER BY id",
            $params
        );
        $n = 0;
        $started = microtime(true);
        foreach ($res['rows'] as $row) {
            if (++$n > $limit || ($maxSeconds !== null && microtime(true) - $started >= $maxSeconds)) {
                break;
            }
            $r = array_combine($res['columns'], $row);
            if ($dryRun) {
                $out['sent']++;
                continue;
            }
            try {
                $this->mailer->send((string)$r['recipient'], (string)$r['subject'], (string)$r['body_text'], $r['body_html'] !== null ? (string)$r['body_html'] : null);
                $this->db->exec(
                    "UPDATE {$t} SET status = 'sent', attempts = attempts + 1, sent_at = :now, last_error = NULL WHERE id = :id",
                    ['now' => $this->now(), 'id' => $r['id']]
                );
                $out['sent']++;
            } catch (\Throwable $e) {
                $attempts = (int)$r['attempts'] + 1;
                $final = $attempts >= $maxAttempts;
                $this->db->exec(
                    "UPDATE {$t} SET status = :st, attempts = :a, last_error = :err WHERE id = :id",
                    ['st' => $final ? 'failed' : 'pending', 'a' => $attempts, 'err' => mb_substr($e->getMessage(), 0, 500), 'id' => $r['id']]
                );
                $out[$final ? 'failed' : 'retry']++;
            }
        }
        return $out;
    }

    // ── recipients ────────────────────────────────────────────────────

    /**
     * @param array<string, mixed> $rule
     * @return \Generator<int, array{to:string, rows:list<array<string, mixed>>, total:int, more:int}>
     */
    private function batches(string $name, array $rule): \Generator
    {
        if ($this->executor === null || $this->login === null) {
            throw new \LogicException('Rules with a mask need the executor and login service (this Notifier was built for push() only).');
        }
        $mask = (string)($rule['mask'] ?? '');
        if ($mask === '') {
            throw new \InvalidArgumentException("Rule '{$name}' needs a 'mask'.");
        }
        $to = is_array($rule['to'] ?? null) ? $rule['to'] : [];
        $params = is_array($rule['params'] ?? null) ? $rule['params'] : [];
        $maxRows = max(1, min(self::MAX_ROWS_CAP, (int)($rule['max_rows'] ?? self::DEFAULT_MAX_ROWS)));

        if (isset($to['users'])) {
            $cfg = is_array($to['users']) ? $to['users'] : [];
            $skipLog = ($this->config['skip_log'] ?? false) === true;
            $actorCol = $this->actorColumn($rule);
            $filter = is_array($rule['recipient_filter'] ?? null) ? $rule['recipient_filter'] : null;
            foreach ($this->userEmails($cfg) as [$email, $why]) {
                if ($why !== null) {
                    if ($skipLog) {
                        yield ['to' => $email, 'skip' => $why];
                    }
                    continue;
                }
                $ctx = $this->login->authContextForEmail($email);
                if ($ctx === null) {
                    continue;
                }
                [$rows, $more] = $this->runMask($mask, $params, $ctx, $maxRows);
                if ($rows === []) {
                    continue;
                }
                if ($filter !== null && !$this->passesFilter($filter, $ctx)) {
                    yield ['to' => $email, 'skip' => 'filter', 'rows' => $rows];
                    continue;
                }
                if ($actorCol !== null) {
                    $all = $rows;
                    $rows = array_values(array_filter($rows, static fn(array $r): bool => !(isset($r[$actorCol]) && (string)$r[$actorCol] === (string)($ctx['id'] ?? ''))));
                    if ($rows === []) {
                        yield ['to' => $email, 'skip' => 'actor', 'rows' => $all];
                        continue;
                    }
                }
                yield ['to' => $email, 'rows' => $rows, 'total' => count($rows) + $more, 'more' => $more];
            }
            return;
        }

        $runAs = is_array($to['run_as'] ?? null) ? $to['run_as'] : null;
        if ($runAs === null || (string)($runAs['role'] ?? '') === '') {
            throw new \InvalidArgumentException("Rule '{$name}': 'to.column' / 'to.emails' need 'run_as' => ['role' => ...] (the context the mask runs in).");
        }
        // The context is explicit config; the system id keeps created_by / audit stamps recognisable.
        $ctx = $runAs + ['id' => 0, 'sub' => 'notifications', 'email' => 'notifications@localhost'];
        [$rows, $more] = $this->runMask($mask, $params, $ctx, self::MAX_ROWS_CAP);

        if (isset($to['column'])) {
            $col = (string)$to['column'];
            $groups = [];
            foreach ($rows as $row) {
                $addr = isset($row[$col]) && is_string($row[$col]) ? strtolower(trim($row[$col])) : '';
                if ($addr !== '' && filter_var($addr, FILTER_VALIDATE_EMAIL) !== false) {
                    $groups[$addr][] = $row;
                }
            }
            foreach ($groups as $addr => $g) {
                $shown = array_slice($g, 0, $maxRows);
                yield ['to' => (string)$addr, 'rows' => $shown, 'total' => count($g), 'more' => count($g) - count($shown)];
            }
            return;
        }

        if (isset($to['emails']) && is_array($to['emails'])) {
            if ($rows === []) {
                return;
            }
            $shown = array_slice($rows, 0, $maxRows);
            foreach ($to['emails'] as $addr) {
                if (is_string($addr) && filter_var(trim($addr), FILTER_VALIDATE_EMAIL) !== false) {
                    yield ['to' => trim($addr), 'rows' => $shown, 'total' => count($rows) + $more, 'more' => count($rows) + $more - count($shown)];
                }
            }
            return;
        }

        throw new \InvalidArgumentException("Rule '{$name}': 'to' must be one of users / column / emails.");
    }

    /**
     * Recipients of a `to: users` rule with the reason each one is left out (null = mail them): `inactive`,
     * `opted_out` (the `optout_column` is 0) or `no_email` (not a valid address).
     *
     * @param array<string, mixed> $cfg ['roles' => [...], 'optout_column' => 'notify_email']
     * @return list<array{0:string, 1:?string}>
     */
    private function userEmails(array $cfg): array
    {
        $table = $this->db->quoteIdentifier((string)($this->usersConfig['table'] ?? 'users'));
        $where = ['1 = 1'];
        $params = [];
        $roles = is_array($cfg['roles'] ?? null) ? array_values(array_map('strval', $cfg['roles'])) : [];
        if ($roles !== []) {
            $where[] = 'role IN (:roles)';
            $params['roles'] = $roles;
        }
        $opt = isset($cfg['optout_column']) ? (string)$cfg['optout_column'] : '';
        $optSel = '1';
        if ($opt !== '') {
            if (preg_match('/^[A-Za-z_][A-Za-z0-9_]*$/', $opt) !== 1) {
                throw new \InvalidArgumentException("Invalid optout_column '{$opt}'.");
            }
            $optSel = $this->db->quoteIdentifier($opt);   // a user who switched it off is skipped
        }
        $res = $this->db->run('SELECT email, is_active, ' . $optSel . ' FROM ' . $table . ' WHERE ' . implode(' AND ', $where) . ' ORDER BY id', $params);
        $out = [];
        foreach ($res['rows'] as $row) {
            $e = trim((string)$row[0]);
            $why = null;
            if ((int)$row[1] !== 1) {
                $why = 'inactive';
            } elseif ((int)$row[2] === 0) {
                $why = 'opted_out';
            } elseif ($e === '' || filter_var($e, FILTER_VALIDATE_EMAIL) === false) {
                $why = 'no_email';
            }
            $out[] = [$e, $why];
        }
        return $out;
    }

    /** @param array<string, mixed> $rule */
    private function actorColumn(array $rule): ?string
    {
        $x = $rule['exclude_actor'] ?? false;
        if ($x === true) {
            return 'updated_by';
        }
        if (is_string($x) && preg_match('/^[A-Za-z_][A-Za-z0-9_]*$/', $x) === 1) {
            return $x;
        }
        return null;
    }

    /**
     * `recipient_filter`: a mask run AS the recipient; the recipient passes when it returns a row (and, if the
     * first column is falsy such as 0 / '' / false, it does not).
     *
     * @param array<string, mixed> $filter ['mask' => ..., 'params' => [...]]
     * @param array<string, mixed> $ctx
     */
    private function passesFilter(array $filter, array $ctx): bool
    {
        $mask = (string)($filter['mask'] ?? '');
        if ($mask === '') {
            throw new \InvalidArgumentException("'recipient_filter' needs a 'mask'.");
        }
        [$rows] = $this->runMask($mask, is_array($filter['params'] ?? null) ? $filter['params'] : [], $ctx, 1);
        if ($rows === []) {
            return false;
        }
        $first = array_values($rows[0])[0] ?? 1;
        return $first !== null && $first !== 0 && $first !== '0' && $first !== '' && $first !== false;
    }

    /**
     * @param array<string, mixed> $params
     * @param array<string, mixed> $ctx
     * @return array{0:list<array<string, mixed>>, 1:int} rows (at most $top) and how many more matched
     */
    private function runMask(string $mask, array $params, array $ctx, int $top): array
    {
        $r = $this->executor->execute(
            [['ref' => 'notify', 'sql' => $mask, 'params' => $params, 'options' => ['top' => $top + 1]]],
            $ctx
        )['results'][0] ?? [];
        $cols = is_array($r['meta']['columns'] ?? null) ? $r['meta']['columns'] : [];
        $rows = [];
        foreach (is_array($r['rows'] ?? null) ? $r['rows'] : [] as $row) {
            $rows[] = array_combine($cols, $row);
        }
        $more = max(0, count($rows) - $top);
        return [array_slice($rows, 0, $top), $more];
    }

    // ── rendering, dedupe, outbox ────────────────────────────────────

    /**
     * @param array<string, mixed> $rule
     * @param list<array<string, mixed>> $rows
     * @return array{subject:string, text:string, html:string}
     */
    private function render(string $name, array $rule, array $rows, int $total, int $more, string $ckey = ''): array
    {
        if (isset($rule['render']) && is_callable($rule['render'])) {
            // Custom layout: the app builds subject + bodies from the (merged) rows itself.
            $m = ($rule['render'])($name, $rows, $total, $more, $ckey);
            if (!is_array($m) || !isset($m['subject'], $m['text'])) {
                throw new \UnexpectedValueException("Rule '{$name}': 'render' must return ['subject' =>, 'text' =>, 'html' =>].");
            }
            return ['subject' => MimeMessage::cleanHeader((string)$m['subject']), 'text' => (string)$m['text'], 'html' => (string)($m['html'] ?? '')];
        }
        $vars = ['count' => (string)$total, 'rule' => $name, 'coalesce' => $ckey];
        $tpl = $total > 1 && isset($rule['subject_many']) ? (string)$rule['subject_many'] : (string)($rule['subject'] ?? '{rule}: {count}');
        $subject = MimeMessage::cleanHeader(self::interpolate($tpl, $vars));
        $intro = self::interpolate((string)($rule['intro'] ?? ''), $vars);
        $outro = self::interpolate((string)($rule['outro'] ?? ''), $vars);

        $columns = is_array($rule['columns'] ?? null) && $rule['columns'] !== []
            ? array_values(array_map('strval', $rule['columns']))
            : array_keys($rows[0] ?? []);
        $labels = is_array($rule['labels'] ?? null) ? $rule['labels'] : [];
        $label = static fn(string $c): string => isset($labels[$c]) ? (string)$labels[$c] : $c;

        $text = ($intro !== '' ? $intro . "\n\n" : '');
        $html = '<p>' . ($intro !== '' ? nl2br(self::h($intro)) : '') . '</p><table border="1" cellpadding="6" cellspacing="0" style="border-collapse:collapse"><tr>';
        foreach ($columns as $c) {
            $html .= '<th align="left">' . self::h($label($c)) . '</th>';
        }
        $html .= '</tr>';
        foreach ($rows as $row) {
            $cells = [];
            $html .= '<tr>';
            foreach ($columns as $c) {
                $v = self::cell($row[$c] ?? null);
                $cells[] = $v;
                $html .= '<td>' . self::h($v) . '</td>';
            }
            $html .= '</tr>';
            $text .= '- ' . implode(' | ', $cells) . "\n";
        }
        $html .= '</table>';
        if ($more > 0) {
            $text .= "… +{$more}\n";
            $html .= '<p>… +' . $more . '</p>';
        }
        if ($outro !== '') {
            $text .= "\n" . $outro . "\n";
            $html .= '<p>' . nl2br(self::h($outro)) . '</p>';
        }
        return ['subject' => $subject, 'text' => $text, 'html' => $html];
    }

    /** @param array<string, string> $vars */
    private static function interpolate(string $tpl, array $vars): string
    {
        return strtr($tpl, array_combine(array_map(static fn(string $k): string => '{' . $k . '}', array_keys($vars)), array_values($vars)));
    }

    private static function cell(mixed $v): string
    {
        if ($v === null) {
            return '';
        }
        return is_scalar($v) ? (string)$v : (string)json_encode($v, JSON_UNESCAPED_UNICODE);
    }

    private static function h(string $s): string
    {
        return htmlspecialchars($s, ENT_QUOTES | ENT_SUBSTITUTE, 'UTF-8');
    }

    /**
     * Stable fingerprint of "this list to this person": the same items again within `repeat_days` are not
     * re-sent, a changed list (new or removed item) is.
     *
     * @param array<string, mixed> $ruleCfg
     * @param list<array<string, mixed>> $rows
     */
    private function dedupeKey(string $rule, string $to, array $ruleCfg, array $rows, string $reason = ''): string
    {
        $key = (string)($ruleCfg['key'] ?? 'id');
        $ids = [];
        foreach ($rows as $row) {
            $ids[] = array_key_exists($key, $row) && is_scalar($row[$key]) ? (string)$row[$key] : hash('sha256', (string)json_encode($row));
        }
        sort($ids);
        return hash('sha256', $rule . '|' . strtolower($to) . '|' . implode(',', $ids) . ($reason !== '' ? '|' . $reason : ''));
    }

    private function recentlySent(string $rule, string $to, string $key, int $repeatDays): bool
    {
        if ($repeatDays <= 0) {
            return false;   // repeat_days = 0: no de-duplication (every event mails)
        }
        $t = $this->db->quoteIdentifier($this->outbox());
        $since = gmdate('Y-m-d H:i:s', $this->time() - max(0, $repeatDays) * 86400);
        $r = $this->db->run(
            "SELECT COUNT(*) FROM {$t} WHERE rule = :r AND recipient = :to AND dedupe_key = :k AND created_at >= :since",
            ['r' => $rule, 'to' => $to, 'k' => $key, 'since' => $since]
        );
        return (int)($r['rows'][0][0] ?? 0) > 0;
    }

    /**
     * @param array{subject:string, text:string, html:string} $mail
     * @param array{send_after:int, coalesce_key:string, rows:list<array<string, mixed>>}|null $ext
     */
    private function insertOutbox(string $rule, string $to, string $key, array $mail, ?array $ext = null): void
    {
        $t = $this->db->quoteIdentifier($this->outbox());
        $params = ['r' => $rule, 'to' => $to, 'k' => $key, 's' => mb_substr($mail['subject'], 0, 255), 't' => $mail['text'], 'h' => $mail['html'], 'now' => $this->now()];
        if ($ext === null) {
            $this->db->exec(
                "INSERT INTO {$t} (rule, recipient, dedupe_key, subject, body_text, body_html, status, attempts, created_at) VALUES (:r, :to, :k, :s, :t, :h, 'pending', 0, :now)",
                $params
            );
            return;
        }
        $params += [
            'sa' => gmdate('Y-m-d H:i:s', $ext['send_after']),
            'ck' => $ext['coalesce_key'],
            'j' => json_encode(array_slice($ext['rows'], 0, self::MAX_ROWS_CAP), JSON_UNESCAPED_UNICODE),
        ];
        $this->db->exec(
            "INSERT INTO {$t} (rule, recipient, dedupe_key, subject, body_text, body_html, status, attempts, created_at, send_after, coalesce_key, rows_json) VALUES (:r, :to, :k, :s, :t, :h, 'pending', 0, :now, :sa, :ck, :j)",
            $params
        );
    }

    private function outbox(): string
    {
        $t = (string)($this->config['outbox_table'] ?? self::DEFAULT_OUTBOX);
        if (preg_match('/^[A-Za-z_][A-Za-z0-9_]*$/', $t) !== 1) {
            throw new \InvalidArgumentException("Invalid outbox_table '{$t}'.");
        }
        return $t;
    }

    private function time(): int
    {
        return $this->clock !== null ? (int)($this->clock)() : time();
    }

    private function now(): string
    {
        return gmdate('Y-m-d H:i:s', $this->time());
    }
}
