<?php

/**
 * Private attachments: files linked to a row, read/deleted only through Shape so the
 * attachment table's row scopes decide access. SQLite + a temp storage dir.
 *
 *   vendor/bin/tester tests/Attachments.phpt
 */

declare(strict_types=1);

use Shape\Metadata\DatabaseIntrospector;
use Shape\ShapeApp;
use Shape\Upload\AttachmentService;
use Shape\Upload\UploadManager;
use Shape\Pdf\DocumentService;
use ShapeRuntime\Core\ApiException;
use ShapeRuntime\Core\BatchExecutor;
use ShapeRuntime\Core\Database;
use ShapeRuntime\Core\MaskRegistry;
use ShapeRuntime\Core\ValidatorRegistry;
use Tester\Assert;

require __DIR__ . '/../vendor/autoload.php';

Tester\Environment::setup();

$buildFromEntities = new ReflectionMethod(ShapeApp::class, 'buildFromEntities');
$buildFromEntities->setAccessible(true);

$catch = static function (callable $fn): string {
    try {
        $fn();
    } catch (ApiException $e) {
        return $e->apiCode();
    }
    return '(none)';
};

$dir = sys_get_temp_dir() . '/shape-att-' . bin2hex(random_bytes(4));
mkdir($dir);

$db = new Database(['dsn' => 'sqlite::memory:']);
$db->exec('CREATE TABLE cases (id INTEGER PRIMARY KEY AUTOINCREMENT, owner_id INT NOT NULL, title VARCHAR(50) NOT NULL)', []);
$db->exec('CREATE TABLE case_files (id INTEGER PRIMARY KEY AUTOINCREMENT, case_id INT NOT NULL REFERENCES cases(id), owner_id INT NOT NULL,
    file_key VARCHAR(64) NOT NULL, filename VARCHAR(255) NOT NULL, mime_type VARCHAR(100) NOT NULL, size_bytes BIGINT NOT NULL, sha256 CHAR(64) NOT NULL)', []);
$db->exec("INSERT INTO cases (owner_id, title) VALUES (1, 'mine'), (2, 'theirs')", []);

$access = ['cases' => ['user', 'admin'], 'case_files' => ['user', 'admin']];
$entities = (new DatabaseIntrospector($db))->introspect($access, [], []);
$scopes = ['owner_id' => ['self' => true, 'unscoped_roles' => ['admin']]];
$config = $buildFromEntities->invoke(null, ['access' => $access, 'scopes' => $scopes], $entities, 'sqlite');
$executor = new BatchExecutor($db, new MaskRegistry($config['masks']), new ValidatorRegistry($config['validators'] ?? []));
$executor->setScoping($config['tenancy'] ?? [], $config['scopes']);

$uploads = new UploadManager(['case_files' => [
    'storage' => ['driver' => 'local', 'path' => $dir],
    'roles' => ['user', 'admin'],
    'max_size' => 1024 * 1024,
    'mime_types' => ['application/pdf'],
    'attachments' => ['table' => 'case_files', 'fields' => ['case_id'], 'parents' => ['case_id' => 'cases']],
]]);
$svc = new AttachmentService($uploads, $executor);

$u1 = ['id' => 1, 'role' => 'user', 'user_id' => 1, 'owner_id' => 1];
$u2 = ['id' => 2, 'role' => 'user', 'user_id' => 2, 'owner_id' => 2];
$admin = ['id' => 9, 'role' => 'admin', 'user_id' => null, 'owner_id' => null];

$pdf = "%PDF-1.4\n1 0 obj<<>>endobj\ntrailer<<>>\n%%EOF\n";
$file = static function (string $name, string $bytes) use ($dir): array {
    $tmp = $dir . '/in-' . bin2hex(random_bytes(3));
    file_put_contents($tmp, $bytes);
    return ['file' => ['name' => $name, 'type' => 'application/pdf', 'tmp_name' => $tmp, 'error' => UPLOAD_ERR_OK, 'size' => strlen($bytes)]];
};

// Upload to my own case: a row is created, no URL leaks, the file is on disk under a random key.
$r = $svc->upload('case_files', $file('../../etc/passwd\".pdf', $pdf), ['case_id' => '1'], $u1);
Assert::true(is_int($r['id']) || ctype_digit((string)$r['id']));
Assert::same(hash('sha256', $pdf), $r['sha256']);
Assert::same('application/pdf', $r['mime_type']);
Assert::false(isset($r['url']));
Assert::false(str_contains($r['filename'], '/'));
Assert::false(str_contains($r['filename'], '"'));
$id = (int)$r['id'];
Assert::count(1, glob($dir . '/*.pdf'));

// Owner reads it back, byte for byte; admin sees everything.
$o = $svc->open('case_files', $id, $u1);
Assert::same($pdf, stream_get_contents($o['stream']));
fclose($o['stream']);
Assert::same(strlen($pdf), $o['size']);
$o = $svc->open('case_files', $id, $admin);
fclose($o['stream']);

// Another user gets 404 (same as missing), cannot delete either.
Assert::same('NOT_FOUND', $catch(fn() => $svc->open('case_files', $id, $u2)));
Assert::same('NOT_FOUND', $catch(fn() => $svc->delete('case_files', $id, $u2)));
Assert::same('NOT_FOUND', $catch(fn() => $svc->open('case_files', 9999, $u1)));

// Uploading to someone else's case is refused BEFORE anything is stored.
$before = count(glob($dir . '/*.pdf') ?: []);
Assert::same('NOT_FOUND', $catch(fn() => $svc->upload('case_files', $file('x.pdf', $pdf), ['case_id' => '2'], $u1)));
Assert::same($before, count(glob($dir . '/*.pdf') ?: []));

// Missing parent field, wrong mime and oversize are rejected; nothing remains on disk.
Assert::same('UPLOAD_VALIDATION_ERROR', $catch(fn() => $svc->upload('case_files', $file('x.pdf', $pdf), [], $u1)));
Assert::same('UPLOAD_VALIDATION_ERROR', $catch(fn() => $svc->upload('case_files', $file('x.pdf', "just text\n"), ['case_id' => '1'], $u1)));
Assert::same('UPLOAD_VALIDATION_ERROR', $catch(fn() => $svc->upload('case_files', $file('big.pdf', $pdf . str_repeat('a', 1024 * 1024)), ['case_id' => '1'], $u1)));
Assert::same($before, count(glob($dir . '/*.pdf') ?: []));

// Anonymous caller is rejected by the endpoint roles.
Assert::same('AUTH_FORBIDDEN', $catch(fn() => $svc->open('case_files', $id, [])));

// Delete removes the row and the file.
$svc->delete('case_files', $id, $u1);
Assert::same('NOT_FOUND', $catch(fn() => $svc->open('case_files', $id, $u1)));
Assert::count(0, glob($dir . '/*.pdf'));

// An entry without `attachments` is not served by the service.
$plain = new AttachmentService(new UploadManager(['covers' => ['storage' => ['driver' => 'local', 'path' => $dir]]]), $executor);
Assert::false($plain->isAttachmentEntry('covers'));

// ── Archiving a generated PDF as an attachment (documents + attachments) ───────────────────────────
$docs = new DocumentService($executor, [
    'case_sheet' => [
        'mask' => 'cases.get', 'params' => ['id'], 'filename' => 'case-{id}.pdf',
        'blocks' => [['type' => 'heading', 'text' => 'Case {title}']],
        'archive' => ['upload' => 'case_files', 'fields' => ['case_id' => '{id}']],
    ],
    'plain_sheet' => ['mask' => 'cases.get', 'params' => ['id'], 'blocks' => [['type' => 'heading', 'text' => 'x']]],
]);
$beforeArchive = count(glob($dir . '/*.pdf') ?: []);
$a = $docs->archive('case_sheet', ['id' => '1'], $u1, $svc, '20261126120000Z');
Assert::same('case-1.pdf', $a['filename']);
Assert::same('application/pdf', $a['mime_type']);
Assert::same(1, (int)$a['case_id']);
$o = $svc->open('case_files', (int)$a['id'], $u1);
$stored = stream_get_contents($o['stream']);
fclose($o['stream']);
Assert::same('%PDF-1.4', substr($stored, 0, 8));
Assert::same(hash('sha256', $stored), $a['sha256']);
Assert::same(strlen($stored), $a['size']);
Assert::same('NOT_FOUND', $catch(fn() => $svc->open('case_files', (int)$a['id'], $u2)));   // archived copy follows the case's scope
// the caller must see the document's data: someone else's case is "not found" and nothing is stored
Assert::same('NOT_FOUND', $catch(fn() => $docs->archive('case_sheet', ['id' => '2'], $u1, $svc)));
Assert::same($beforeArchive + 1, count(glob($dir . '/*.pdf') ?: []));
Assert::same('NOT_FOUND', $catch(fn() => $docs->archive('plain_sheet', ['id' => '1'], $u1, $svc)));   // no `archive` block
Assert::same('NOT_FOUND', $catch(fn() => $docs->archive('nope', ['id' => '1'], $u1, $svc)));
Assert::notSame('(none)', $catch(fn() => $docs->archive('case_sheet', ['id' => '1'], [], $svc)));      // anonymous
// every call stores a NEW copy (a UNIQUE index on case_id would turn this into "archive once")
$a2 = $docs->archive('case_sheet', ['id' => '1'], $u1, $svc, '20261126130000Z');
Assert::notSame($a['id'], $a2['id']);
$svc->delete('case_files', (int)$a['id'], $u1);
$svc->delete('case_files', (int)$a2['id'], $u1);
Assert::count(0, glob($dir . '/*.pdf'));

// ── parent access callback: "may attach / delete" stricter than "may see the parent" ──────────────────
$db->exec("INSERT INTO cases (owner_id, title) VALUES (1, 'viewonly'), (1, 'hidden')", []);   // ids 3, 4
$calls = [];
$guarded = new AttachmentService(new UploadManager(['case_files' => [
    'storage' => ['driver' => 'local', 'path' => $dir], 'roles' => ['user', 'admin'], 'max_size' => 1024 * 1024, 'mime_types' => ['application/pdf'],
    'attachments' => ['table' => 'case_files', 'fields' => ['case_id'], 'parents' => ['case_id' => 'cases'],
        'access' => static function (string $action, array $parents, array $auth, ?array $attachment) use (&$calls): bool {
            $calls[] = $action . ':' . $parents['case_id']['title'] . ($attachment === null ? '' : '#' . $attachment['filename']);
            return !(($parents['case_id']['title'] === 'viewonly' && $action !== 'read') || ($parents['case_id']['title'] === 'hidden' && $action === 'read'));
        }],
]]), $executor);
$files = count(glob($dir . '/*.pdf') ?: []);
Assert::same('AUTH_FORBIDDEN', $catch(fn() => $guarded->upload('case_files', $file('x.pdf', $pdf), ['case_id' => '3'], $u1)));   // visible, but read-only
Assert::same($files, count(glob($dir . '/*.pdf') ?: []));                                                                     // nothing stored
$ok = $guarded->upload('case_files', $file('x.pdf', $pdf), ['case_id' => '1'], $u1);                                           // allowed parent
Assert::same(['write:viewonly', 'write:mine'], $calls);   // write: no attachment row yet
// rows that exist on a read-only / hidden parent (created without the callback)
$ro = $svc->upload('case_files', $file('ro.pdf', $pdf), ['case_id' => '3'], $u1);
$hid = $svc->upload('case_files', $file('hid.pdf', $pdf), ['case_id' => '4'], $u1);
$o = $guarded->open('case_files', (int)$ro['id'], $u1);                                                                         // read is allowed
fclose($o['stream']);
Assert::same('AUTH_FORBIDDEN', $catch(fn() => $guarded->delete('case_files', (int)$ro['id'], $u1)));                          // delete is not
Assert::same('NOT_FOUND', $catch(fn() => $guarded->open('case_files', (int)$hid['id'], $u1)));                                // refused read looks like a missing file
Assert::same('NOT_FOUND', $catch(fn() => $guarded->upload('case_files', $file('x.pdf', $pdf), ['case_id' => '2'], $u1)));     // invisible parent still wins (callback not reached)
$guarded->delete('case_files', (int)$ok['id'], $u1);
$svc->delete('case_files', (int)$ro['id'], $u1);
$svc->delete('case_files', (int)$hid['id'], $u1);
Assert::count(0, glob($dir . '/*.pdf'));

// ── file-name rules (allowed / denied extensions, double extension, extension vs content, size per type) + hooks ──
$events = [];
$strict = new AttachmentService(new UploadManager(['case_files' => [
    'storage' => ['driver' => 'local', 'path' => $dir], 'roles' => ['user', 'admin'], 'max_size' => 1024 * 1024,
    'allowed_extensions' => ['pdf', 'png', 'ZIP'], 'denied_extensions' => ['svg'], 'max_size_by_extension' => ['png' => 20],
    'attachments' => ['table' => 'case_files', 'fields' => ['case_id'], 'parents' => ['case_id' => 'cases'],
        'on_attached' => static function (array $e) use (&$events): void { $events[] = ['attached', $e['attachment']['filename'], $e['attachment']['case_id'], $e['parents']['case_id']['title'], $e['auth']['id']]; },
        'on_deleted' => static function (array $e) use (&$events): void { $events[] = ['deleted', $e['attachment']['filename'], $e['attachment']['id'], $e['upload']]; throw new RuntimeException('hook failure is not fatal'); }],
]]), $executor);
$storedCount = static fn(): int => count(array_filter(glob($dir . '/*') ?: [], static fn($f) => !str_starts_with(basename($f), 'in-')));
$stored = $storedCount();
$bad = static fn(string $name, ?string $bytes = null) => $catch(fn() => $strict->upload('case_files', $file($name, $bytes ?? $pdf), ['case_id' => '1'], $u1));
Assert::same('UPLOAD_VALIDATION_ERROR', $bad('run.exe'));                 // not in the allowlist
Assert::same('UPLOAD_VALIDATION_ERROR', $bad('noextension'));
Assert::same('UPLOAD_VALIDATION_ERROR', $bad('x.php.pdf'));               // double extension: php in the middle
Assert::same('UPLOAD_VALIDATION_ERROR', $bad('x.pdf.php'));
Assert::same('UPLOAD_VALIDATION_ERROR', $bad('x.svg.pdf'));               // denied_extensions work in any position
Assert::same('UPLOAD_VALIDATION_ERROR', $bad('x.PHP.PDF'));               // case-insensitive
Assert::same('UPLOAD_VALIDATION_ERROR', $bad('x.png'));                   // PDF content, .png name; (also over the 20-byte png limit)
Assert::same('UPLOAD_VALIDATION_ERROR', $bad('picture.pdf', "just text\n"));   // name says pdf, content is not
Assert::same($stored, $storedCount());                                    // every refusal left nothing behind
Assert::same([], $events);
$okFile = $strict->upload('case_files', $file('Report.v2.FINAL.PDF', $pdf), ['case_id' => '1'], $u1);   // dots in the name are fine, extension case-insensitive
Assert::same([['attached', 'Report.v2.FINAL.PDF', 1, 'mine', 1]], $events);
$strict->delete('case_files', (int)$okFile['id'], $u1);                   // the failing hook is logged, the delete stands
Assert::same(['deleted', 'Report.v2.FINAL.PDF', (int)$okFile['id'], 'case_files'], $events[1]);
Assert::same('NOT_FOUND', $catch(fn() => $strict->open('case_files', (int)$okFile['id'], $u1)));
Assert::count(0, glob($dir . '/*.pdf'));
// without any extension option nothing changes for existing apps (x.php.pdf is accepted: the stored key never uses the client name)
$legacyOk = $svc->upload('case_files', $file('x.php.pdf', $pdf), ['case_id' => '1'], $u1);
$svc->delete('case_files', (int)$legacyOk['id'], $u1);

// ── an existing table with other column names + files stored under old keys (columns / defaults) ─────────────
$ldir = sys_get_temp_dir() . '/shape-att-legacy-' . bin2hex(random_bytes(4));
mkdir($ldir);
$ldb = new Database(['dsn' => 'sqlite::memory:']);
$ldb->exec('CREATE TABLE issues (id INTEGER PRIMARY KEY AUTOINCREMENT, owner_id INT NOT NULL, title VARCHAR(50) NOT NULL)', []);
$ldb->exec('CREATE TABLE issue_attachments (id INTEGER PRIMARY KEY AUTOINCREMENT, issue_id INT NOT NULL REFERENCES issues(id), owner_id INT NOT NULL,
    file_name VARCHAR(255) NOT NULL, mime_type VARCHAR(100) NULL, size_bytes BIGINT NOT NULL DEFAULT 0, posted_at TEXT NOT NULL, storage_path VARCHAR(500) NULL, sha256 CHAR(64) NULL)', []);
$ldb->exec("INSERT INTO issues (owner_id, title) VALUES (1, 'mine')", []);
$oldKey = bin2hex(random_bytes(16));                                         // 32 hex, no extension: the tracker's historical format
file_put_contents($ldir . '/' . $oldKey, 'legacy bytes');
$ldb->exec("INSERT INTO issue_attachments (issue_id, owner_id, file_name, mime_type, size_bytes, posted_at, storage_path, sha256) VALUES (1, 1, 'old.txt', 'text/plain', 12, '2025-01-01 00:00:00', :k, :h), (1, 1, 'imported.doc', NULL, 5, '2025-01-01 00:00:00', NULL, NULL)", ['k' => $oldKey, 'h' => hash('sha256', 'legacy bytes')]);
$lAccess = ['issues' => ['user', 'admin'], 'issue_attachments' => ['user', 'admin']];
$lEntities = (new DatabaseIntrospector($ldb))->introspect($lAccess, [], []);
$lConfig = $buildFromEntities->invoke(null, ['access' => $lAccess, 'scopes' => $scopes], $lEntities, 'sqlite');
$lExec = new BatchExecutor($ldb, new MaskRegistry($lConfig['masks']), new ValidatorRegistry($lConfig['validators'] ?? []));
$lExec->setScoping($lConfig['tenancy'] ?? [], $lConfig['scopes']);
$legacy = new AttachmentService(new UploadManager(['issue_files' => [
    'storage' => ['driver' => 'local', 'path' => $ldir], 'roles' => ['user', 'admin'], 'max_size' => 1024 * 1024,
    'attachments' => [
        'table' => 'issue_attachments', 'fields' => ['issue_id'], 'parents' => ['issue_id' => 'issues'],
        'columns' => ['file_key' => 'storage_path', 'filename' => 'file_name'],
        'defaults' => ['posted_at' => static fn(array $auth, array $parents): string => '2026-12-20 10:00:00'],
    ],
]]), $lExec);
$o = $legacy->open('issue_files', 1, $u1);                                   // an old file under its old key is served
Assert::same('legacy bytes', stream_get_contents($o['stream']));
fclose($o['stream']);
Assert::same('old.txt', $o['filename']);
Assert::same('NOT_FOUND', $catch(fn() => $legacy->open('issue_files', 2, $u1)));   // metadata-only row (no content): 404, not an error
Assert::same('NOT_FOUND', $catch(fn() => $legacy->open('issue_files', 1, $u2)));   // scopes still apply
$n = $legacy->upload('issue_files', $file('new.pdf', $pdf), ['issue_id' => '1'], $u1);   // a new upload lands in the mapped columns
$row = $ldb->run('SELECT file_name, storage_path, posted_at, size_bytes, sha256 FROM issue_attachments WHERE id = :id', ['id' => $n['id']])['rows'][0];
Assert::same('new.pdf', $row[0]);
Assert::true(is_file($ldir . '/' . $row[1]));
Assert::same('2026-12-20 10:00:00', $row[2]);
Assert::same(strlen($pdf), (int)$row[3]);
$legacy->delete('issue_files', (int)$n['id'], $u1);
$legacy->delete('issue_files', 2, $u1);                                      // deleting a row without a file works
Assert::true(is_file($ldir . '/' . $oldKey));                                // the old file is untouched
Assert::same('UPLOAD_CONFIG_ERROR', $catch(fn() => (new AttachmentService(new UploadManager(['x' => ['storage' => ['driver' => 'local', 'path' => $ldir], 'attachments' => ['table' => 'issue_attachments', 'columns' => ['sha256' => 'a;b']]]]), $lExec))->delete('x', 1, $u1)));   // column names are validated
array_map('unlink', glob($ldir . '/*') ?: []);
@rmdir($ldir);

array_map('unlink', glob($dir . '/*') ?: []);
@rmdir($dir);
echo "OK\n";
