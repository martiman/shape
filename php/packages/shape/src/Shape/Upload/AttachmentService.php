<?php

declare(strict_types=1);

namespace Shape\Upload;

use ShapeRuntime\Core\ApiException;
use ShapeRuntime\Core\BatchExecutor;

/**
 * Private attachments: files linked to a row of an ordinary table, readable
 * only through Shape so that the table's row scopes and roles decide who sees
 * them (a user who cannot read the case cannot read its documents).
 *
 * Config (on an `uploads` entry):
 *
 *   'case_files' => [
 *       'storage'     => ['driver' => 'local', 'path' => '/srv/app-files/case_files'],  // outside the webroot
 *       'roles'       => ['admin', 'user'],
 *       'max_size'    => 20 * 1024 * 1024,
 *       'mime_types'  => ['application/pdf', 'image/jpeg'],
 *       'attachments' => [
 *           'table'   => 'case_files',          // ordinary table, see below
 *           'fields'  => ['case_id'],           // form fields copied into the row
 *           'parents' => ['case_id' => 'cases'], // optional: caller must be able to read cases.get(case_id)
 *           'access'  => fn(string $action, array $parents, array $auth): bool => ...,   // optional, see below
 *           'columns'  => ['file_key' => 'storage_path', 'filename' => 'file_name'],   // optional: an existing table with other column names
 *           'defaults' => ['posted_at' => fn(array $auth, array $parents) => gmdate('Y-m-d H:i:s')],   // optional: values for other NOT NULL columns
 *           'on_attached' => fn(array $event): void => ...,   // optional hooks, see below
 *           'on_deleted'  => fn(array $event): void => ...,
 *       ],
 *   ],
 *
 * Table convention (columns the service fills; `columns` maps these names onto an existing table's column names, so files
 * already stored under their old keys stay readable; `defaults` fills further columns the table requires, value or callable; add scope/audit columns as usual):
 *
 *   id, file_key VARCHAR(64), filename VARCHAR(255), mime_type VARCHAR(100),
 *   size_bytes BIGINT, sha256 CHAR(64), <fields…>
 *
 * Parent access check (`access`): the parent's own `.get` mask decides who may READ the parent. When "who may attach to /
 * delete from it" is stricter (e.g. project role Member or higher, a viewer may only look), give `access` a callable
 * `(string $action, array $parents, array $authContext, ?array $attachment): bool`: `$action` is `read` (download), `write` (upload) or `delete`,
 * `$parents` maps each declared parent field to the parent row as the caller sees it, `$attachment` is the attachment row for read / delete (null for write; e.g. "the author may delete"). `false` = refused (403; for `read` 404,
 * so the file's existence is not revealed). It runs after the parent was found visible and BEFORE anything is stored.
 *
 * Hooks (`on_attached`, `on_deleted`): called AFTER the row (and file) was stored / removed, with
 * `['upload' => name, 'attachment' => ['id','filename','mime_type','size','sha256', <fields>], 'parents' => [field => row], 'auth' => authContext]`,
 * so the app can write its own history / audit entry. A hook that throws is logged (`error_log`) and does not undo or fail the operation.
 *
 * Every database step goes through BatchExecutor, so scopes, tenancy, access
 * roles, validators and the audit log apply exactly as for a normal mutation.
 *
 * Routes (wired by ShapeRouter):
 *   POST   /api.php/upload/<name>        multipart `file` + the declared fields -> attachment row
 *   GET    /api.php/files/<name>/<id>    stream the file (attachment, nosniff, no-store)
 *   DELETE /api.php/files/<name>/<id>    delete the row, then the file
 */
final class AttachmentService
{
    /** Logical column names the service fills (mapped onto the table by `columns`). */
    private const COLUMNS = ['file_key', 'filename', 'mime_type', 'size_bytes', 'sha256'];

    public function __construct(
        private readonly UploadManager $uploads,
        private readonly BatchExecutor $executor,
    ) {
    }

    /** Whether the upload entry stores private attachments. */
    public function isAttachmentEntry(string $name): bool
    {
        return is_array($this->uploads->entry($name)['attachments'] ?? null);
    }

    /**
     * @param array<string, mixed> $files    $_FILES
     * @param array<string, mixed> $form     $_POST (only the declared fields are used)
     * @param array<string, mixed> $authContext
     * @return array<string, mixed>
     */
    public function upload(string $name, array $files, array $form, array $authContext): array
    {
        $cfg = $this->config($name);
        $this->uploads->authorize($name, $authContext);

        $data = [];
        foreach ($cfg['fields'] as $field) {
            if (!array_key_exists($field, $form)) {
                continue;
            }
            $v = $form[$field];
            $data[$field] = is_string($v) && ctype_digit($v) ? (int)$v : $v;
        }
        $parents = $this->assertParents($cfg, $data, $authContext);
        $this->assertAccess('write', $cfg, $parents, $authContext);

        return $this->persist($name, $cfg, $data, fn() => $this->uploads->handle($name, $files, $authContext), $authContext, $parents);
    }

    /**
     * Store generated content (a rendered PDF) as an attachment of the given upload entry, with the same
     * authorisation as an upload: role gate, parent visibility, row scopes, validators and audit.
     *
     * @param array<string, mixed> $fields   values of the declared attachment fields (e.g. ['invoice_id' => 5])
     * @param array<string, mixed> $authContext
     * @return array<string, mixed> the attachment descriptor, as returned by {@see upload()}
     */
    public function storeGenerated(string $name, string $bytes, string $filename, array $fields, array $authContext): array
    {
        $cfg = $this->config($name);
        $this->uploads->authorize($name, $authContext);
        $data = array_intersect_key($fields, array_flip($cfg['fields']));
        $parents = $this->assertParents($cfg, $data, $authContext);
        $this->assertAccess('write', $cfg, $parents, $authContext);
        return $this->persist($name, $cfg, $data, fn() => $this->uploads->storeBytes($name, $bytes, $filename, $authContext), $authContext, $parents);
    }

    /**
     * @param array{table:string, fields:list<string>, parents:array<string,string>} $cfg
     * @param array<string, mixed> $data
     * @param array<string, mixed> $authContext
     * @return array<string, mixed>
     */
    private function persist(string $name, array $cfg, array $data, \Closure $store, array $authContext, array $parents = []): array
    {
        $stored = $store();
        $storage = $this->uploads->storageFor($name);

        $c = $cfg['columns'];
        $row = $data + [
            $c['file_key']   => $stored['id'],
            $c['filename']   => self::cleanFilename((string)$stored['filename']),
            $c['mime_type']  => $stored['mime_type'],
            $c['size_bytes'] => $stored['size'],
            $c['sha256']     => $stored['sha256'],
        ];
        foreach ($cfg['defaults'] as $col => $v) {
            if (!array_key_exists($col, $row)) {
                $row[$col] = is_callable($v) ? $v($authContext, $parents) : $v;
            }
        }
        try {
            /** @var array<string, mixed> $res */
            $res = $this->executor->executeMutations(
                [['ref' => 'attachment', 'table' => $cfg['table'], 'action' => 'insert', 'data' => $row]],
                $authContext,
                true,
            )['results'][0] ?? [];
        } catch (\Throwable $e) {
            $storage->delete((string)$stored['id']);  // no orphan file when the row is refused
            throw $e;
        }

        $out = [
            'id'        => $res['new_id'] ?? $res['id'] ?? null,
            'filename'  => $row[$c['filename']],
            'size'      => $stored['size'],
            'mime_type' => $stored['mime_type'],
            'sha256'    => $stored['sha256'],
        ] + array_intersect_key($data, array_flip($cfg['fields']));
        $this->fire($cfg['on_attached'], $name, $out, $parents, $authContext);
        return $out;
    }

    /**
     * Resolve an attachment for download. A row the caller may not see is
     * reported as 404, the same as a missing one (no existence oracle).
     *
     * @param array<string, mixed> $authContext
     * @return array{stream:resource, filename:string, mime_type:string, size:int, sha256:string}
     */
    public function open(string $name, int|string $id, array $authContext): array
    {
        $cfg = $this->config($name);
        $this->uploads->authorize($name, $authContext);
        $row = $this->findRow($cfg['table'], $id, $authContext);
        $this->assertAccess('read', $cfg, $this->parentsOfRow($cfg, $row, $authContext), $authContext, $row);
        $c = $cfg['columns'];
        $key = (string)($row[$c['file_key']] ?? '');
        $stream = $key === '' ? null : $this->uploads->storageFor($name)->open($key);   // no key: row without content (e.g. imported metadata only)
        if ($stream === null) {
            throw new ApiException('NOT_FOUND', 'The attachment file is missing from storage.', 404);
        }
        return [
            'stream'    => $stream,
            'filename'  => (string)$row[$c['filename']],
            'mime_type' => (string)($row[$c['mime_type']] ?? 'application/octet-stream'),
            'size'      => (int)$row[$c['size_bytes']],
            'sha256'    => (string)($row[$c['sha256']] ?? ''),
        ];
    }

    /**
     * Delete the row (scopes, roles and audit apply), then the file.
     *
     * @param array<string, mixed> $authContext
     */
    public function delete(string $name, int|string $id, array $authContext): void
    {
        $cfg = $this->config($name);
        $this->uploads->authorize($name, $authContext);
        $row = $this->findRow($cfg['table'], $id, $authContext);
        $parents = $this->parentsOfRow($cfg, $row, $authContext);
        $this->assertAccess('delete', $cfg, $parents, $authContext, $row);
        $res = $this->executor->executeMutations(
            [['ref' => 'attachment', 'table' => $cfg['table'], 'action' => 'delete', 'filter' => ['id' => $row['id']]]],
            $authContext,
            true,
        )['results'][0] ?? [];
        if ((int)($res['affected'] ?? 0) > 0) {
            $c = $cfg['columns'];
            if ((string)($row[$c['file_key']] ?? '') !== '') {
                $this->uploads->storageFor($name)->delete((string)$row[$c['file_key']]);
            }
            $desc = ['id' => $row['id'], 'filename' => (string)$row[$c['filename']], 'size' => (int)$row[$c['size_bytes']], 'mime_type' => (string)($row[$c['mime_type']] ?? ''), 'sha256' => (string)($row[$c['sha256']] ?? '')]
                + array_intersect_key($row, array_flip($cfg['fields']));
            $this->fire($cfg['on_deleted'], $name, $desc, $parents, $authContext);
        }
    }

    /**
     * @param ?callable $hook
     * @param array<string, mixed> $attachment
     * @param array<string, array<string, mixed>> $parents
     * @param array<string, mixed> $authContext
     */
    private function fire(?callable $hook, string $name, array $attachment, array $parents, array $authContext): void
    {
        if ($hook === null) {
            return;
        }
        try {
            $hook(['upload' => $name, 'attachment' => $attachment, 'parents' => $parents, 'auth' => $authContext]);
        } catch (\Throwable $e) {
            error_log("attachments '{$name}' hook failed: " . $e->getMessage());   // the file operation already succeeded
        }
    }

    // ── Internals ─────────────────────────────────────────────────────

    /** @return array{table:string, fields:list<string>, parents:array<string,string>, access:?callable, columns:array<string,string>, defaults:array<string,mixed>, on_attached:?callable, on_deleted:?callable} */
    private function config(string $name): array
    {
        $entry = $this->uploads->entry($name);
        $att = is_array($entry['attachments'] ?? null) ? $entry['attachments'] : null;
        if ($att === null) {
            throw new ApiException(
                'NOT_FOUND',
                "Upload endpoint '{$name}' does not store attachments.",
                404,
                null,
                ['hint' => "Declare config['uploads']['{$name}']['attachments'] = ['table' => ..., 'fields' => [...]]."]
            );
        }
        $table = (string)($att['table'] ?? '');
        if ($table === '' || preg_match('/^[A-Za-z_][A-Za-z0-9_]*$/', $table) !== 1) {
            throw new ApiException('UPLOAD_CONFIG_ERROR', "Attachments of '{$name}' need a valid 'table'.", 500);
        }
        $fields = array_values(array_map('strval', (array)($att['fields'] ?? [])));
        $parents = [];
        foreach ((array)($att['parents'] ?? []) as $field => $parentTable) {
            $parents[(string)$field] = (string)$parentTable;
            if (!in_array((string)$field, $fields, true)) {
                $fields[] = (string)$field;
            }
        }
        $columns = array_map('strval', array_intersect_key((array)($att['columns'] ?? []), array_flip(self::COLUMNS))) + array_combine(self::COLUMNS, self::COLUMNS);
        foreach ($columns as $col) {
            if (preg_match('/^[A-Za-z_][A-Za-z0-9_]*$/', $col) !== 1) {
                throw new ApiException('UPLOAD_CONFIG_ERROR', "Attachments of '{$name}': invalid column name '{$col}'.", 500);
            }
        }
        $defaults = is_array($att['defaults'] ?? null) ? $att['defaults'] : [];
        $access = isset($att['access']) && is_callable($att['access']) ? $att['access'] : null;
        $hook = static fn(string $k): ?callable => isset($att[$k]) && is_callable($att[$k]) ? $att[$k] : null;
        return ['table' => $table, 'fields' => $fields, 'parents' => $parents, 'access' => $access, 'columns' => $columns, 'defaults' => $defaults, 'on_attached' => $hook('on_attached'), 'on_deleted' => $hook('on_deleted')];
    }

    /**
     * Read one attachment row through the table's scoped `.get` mask.
     *
     * @param array<string, mixed> $authContext
     * @return array<string, mixed>
     */
    private function findRow(string $table, int|string $id, array $authContext): array
    {
        $row = $this->getOne($table, $id, $authContext);
        if ($row === null) {
            throw new ApiException('NOT_FOUND', 'Attachment not found.', 404);
        }
        return $row;
    }

    /**
     * Authorise the parent rows BEFORE storing anything.
     *
     * @param array{table:string, fields:list<string>, parents:array<string,string>, access:?callable, columns:array<string,string>, defaults:array<string,mixed>, on_attached:?callable, on_deleted:?callable} $cfg
     * @param array<string, mixed> $data
     * @param array<string, mixed> $authContext
     * @return array<string, array<string, mixed>> parent rows by form field
     */
    private function assertParents(array $cfg, array $data, array $authContext): array
    {
        $rows = [];
        foreach ($cfg['parents'] as $field => $table) {
            if (!isset($data[$field])) {
                throw new ApiException(
                    'UPLOAD_VALIDATION_ERROR',
                    "Form field '{$field}' is required.",
                    400,
                    null,
                    ['expected' => ['form' => $field], 'hint' => "Send '{$field}' next to the file in the multipart body."]
                );
            }
            $rows[$field] = $this->assertParentVisible($table, $data[$field], $authContext);
        }
        return $rows;
    }

    /**
     * @param array{table:string, fields:list<string>, parents:array<string,string>, access:?callable, columns:array<string,string>, defaults:array<string,mixed>, on_attached:?callable, on_deleted:?callable} $cfg
     * @param array<string, mixed> $row attachment row
     * @param array<string, mixed> $authContext
     * @return array<string, array<string, mixed>>
     */
    private function parentsOfRow(array $cfg, array $row, array $authContext): array
    {
        $out = [];
        foreach ($cfg['parents'] as $field => $table) {
            $parent = isset($row[$field]) ? $this->getOne($table, $row[$field], $authContext) : null;
            if ($parent === null) {
                throw new ApiException('NOT_FOUND', 'Attachment not found.', 404);   // the parent is not visible: same as missing
            }
            $out[$field] = $parent;
        }
        return $out;
    }

    /**
     * @param array{table:string, fields:list<string>, parents:array<string,string>, access:?callable, columns:array<string,string>, defaults:array<string,mixed>, on_attached:?callable, on_deleted:?callable} $cfg
     * @param array<string, array<string, mixed>> $parents
     * @param array<string, mixed> $authContext
     */
    private function assertAccess(string $action, array $cfg, array $parents, array $authContext, ?array $attachment = null): void
    {
        if ($cfg['access'] === null || ($cfg['access'])($action, $parents, $authContext, $attachment) === true) {
            return;
        }
        if ($action === 'read') {
            throw new ApiException('NOT_FOUND', 'Attachment not found.', 404);
        }
        throw new ApiException('AUTH_FORBIDDEN', $action === 'write' ? 'You are not allowed to add attachments here.' : 'You are not allowed to delete this attachment.', 403);
    }

    /**
     * @param array<string, mixed> $authContext
     * @return array<string, mixed>
     */
    private function assertParentVisible(string $table, mixed $id, array $authContext): array
    {
        $row = $this->getOne($table, $id, $authContext);
        if ($row === null) {
            throw new ApiException(
                'NOT_FOUND',
                "The referenced {$table} row was not found.",
                404,
                null,
                ['hint' => 'Either it does not exist or you are not allowed to see it.']
            );
        }
        return $row;
    }

    /**
     * @param array<string, mixed> $authContext
     * @return array<string, mixed>|null
     */
    private function getOne(string $table, mixed $id, array $authContext): ?array
    {
        $r = $this->executor->execute(
            [['ref' => 'one', 'sql' => $table . '.get', 'params' => ['id' => $id]]],
            $authContext
        )['results'][0] ?? [];
        $cols = $r['meta']['columns'] ?? [];
        $first = $r['rows'][0] ?? null;
        return $first === null ? null : array_combine($cols, $first);
    }

    /** Keep a readable name but strip path parts and control characters. */
    private static function cleanFilename(string $name): string
    {
        $name = basename(str_replace('\\', '/', $name));
        $name = (string)preg_replace('/[\x00-\x1F\x7F"]+/u', '', $name);
        $name = trim($name);
        if ($name === '' || $name === '.' || $name === '..') {
            return 'file';
        }
        return mb_substr($name, 0, 200);
    }
}
