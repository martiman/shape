<?php

/**
 * Module layer (docs/shape/MODULES.md): modules use only their own namespace, the modules they require and the core API
 * from modules.json.
 *
 *   vendor/bin/tester tests/Modules.phpt
 */

declare(strict_types=1);

use Tester\Assert;

require __DIR__ . '/../vendor/autoload.php';
require __DIR__ . '/../scripts/check-modules.php';

Tester\Environment::setup();

$root = dirname(__DIR__, 2);
Assert::same([], shape_check_modules($root));                                  // the real tree is clean

// every module in modules.json has a directory, a config key, valid requires and no cycles
$cfg = json_decode((string)file_get_contents($root . '/modules.json'), true, 512, JSON_THROW_ON_ERROR);
foreach ($cfg['modules'] as $name => $m) {
    Assert::true(is_dir($root . '/php/packages/shape/src/Shape/' . substr($m['php'], 6)), $name);
    Assert::true(is_dir($root . '/dotnet/src/' . str_replace('.', '/', $m['dotnet'])), $name);
    Assert::true($m['config'] !== '');
    foreach ($m['requires'] as $r) {
        Assert::true(isset($cfg['modules'][$r]), "{$name} requires {$r}");
        Assert::false(in_array($name, $cfg['modules'][$r]['requires'], true), "cycle {$name} <-> {$r}");
    }
}

// a violation is found: a fake module that reaches into core internals and into a module it does not require
$tmp = sys_get_temp_dir() . '/shape-modcheck-' . bin2hex(random_bytes(3));
mkdir($tmp . '/php/packages/shape/src/Shape/Audit', 0777, true);
foreach (['Notify', 'Upload', 'Pdf'] as $d) {
    mkdir($tmp . '/php/packages/shape/src/Shape/' . $d, 0777, true);
}
copy($root . '/modules.json', $tmp . '/modules.json');
file_put_contents($tmp . '/php/packages/shape/src/Shape/Audit/Bad.php', "<?php\nnamespace Shape\\Audit;\n/** Shape\\Pdf\\Mentioned in a comment is fine */\nfinal class Bad { public function f(): void { new \\ShapeRuntime\\Http\\QueryHandler(); new \\Shape\\Pdf\\PdfWriter(); new \\ShapeRuntime\\Core\\Database([]); } }\n");
$v = shape_check_modules($tmp, $tmp . '/php/packages/shape/src/Shape');
Assert::count(2, $v);
Assert::contains('ShapeRuntime\\Http\\QueryHandler', implode("\n", $v));
Assert::contains('Shape\\Pdf\\PdfWriter', implode("\n", $v));
foreach (glob($tmp . '/php/packages/shape/src/Shape/*/*') ?: [] as $f) { @unlink($f); }
