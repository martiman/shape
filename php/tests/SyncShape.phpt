<?php

/**
 * Selective vendoring (docs/shape/MODULES.md): scripts/sync-shape.sh copies the core plus the selected modules only and
 * refuses a selection whose dependencies are missing. Needs bash, rsync and git (all present where the apps are synced).
 *
 *   vendor/bin/tester tests/SyncShape.phpt
 */

declare(strict_types=1);

use Tester\Assert;

require __DIR__ . '/../vendor/autoload.php';

Tester\Environment::setup();

if (trim((string)shell_exec('command -v rsync')) === '' || trim((string)shell_exec('command -v bash')) === '') {
    Tester\Environment::skip('rsync/bash not available');
}

$script = realpath(__DIR__ . '/../scripts/sync-shape.sh');
$shapePhp = realpath(__DIR__ . '/..');
$app = sys_get_temp_dir() . '/shape-sync-' . bin2hex(random_bytes(3));
mkdir($app . '/bin', 0777, true);
copy($script, $app . '/bin/sync-shape.sh');
chmod($app . '/bin/sync-shape.sh', 0755);

$run = static function (array $env = []) use ($app, $shapePhp): array {
    $cmd = 'cd ' . escapeshellarg($app) . ' && ' . ($env ? implode(' ', array_map(static fn($k, $v) => $k . '=' . escapeshellarg($v), array_keys($env), $env)) . ' ' : '')
        . 'SYNC_ALLOW_DIRTY=1 bash bin/sync-shape.sh ' . escapeshellarg($shapePhp) . ' 2>&1';
    exec($cmd, $out, $code);
    return [$code, implode("\n", $out)];
};
$has = static fn(string $rel): bool => is_dir($app . '/lib/shape/shape/src/Shape/' . $rel);

[$c, $o] = $run();                                                      // nothing selected = everything
Assert::same(0, $c, $o);
foreach (['Notify', 'Audit', 'Upload', 'Pdf'] as $m) {
    Assert::true($has($m), $m);
}
Assert::same("audit,notify,upload,pdf\n", file_get_contents($app . '/lib/shape/.shape-modules'));
Assert::true(is_dir($app . '/lib/shape/shaperuntime/src/ShapeRuntime/Core'));   // the core is always there

[$c, $o] = $run(['SHAPE_MODULES' => 'notify']);                         // env selection
Assert::same(0, $c, $o);
Assert::true($has('Notify'));
Assert::false($has('Pdf') || $has('Upload') || $has('Audit'));
Assert::true(is_file($app . '/lib/shape/shape/src/Shape/ShapeRouter.php'));
Assert::same("notify\n", file_get_contents($app . '/lib/shape/.shape-modules'));

file_put_contents($app . '/.shape-modules', "# which Shape modules this app uses\naudit upload\npdf\n");   // file selection
[$c, $o] = $run();
Assert::same(0, $c, $o);
Assert::true($has('Pdf') && $has('Upload') && $has('Audit'));
Assert::false($has('Notify'));
Assert::same("audit,upload,pdf\n", file_get_contents($app . '/lib/shape/.shape-modules'));

[$c, $o] = $run(['SHAPE_MODULES' => 'pdf']);                            // pdf needs upload
Assert::same(1, $c);
Assert::contains('requires upload', $o);
[$c, $o] = $run(['SHAPE_MODULES' => 'nope']);
Assert::same(1, $c);
Assert::contains('Unknown module', $o);

exec('rm -rf ' . escapeshellarg($app));
