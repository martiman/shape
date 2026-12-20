# Module layer

Shape has a **core** (schema → API, masks, auth, manifest, MCP: `ShapeRuntime\*` plus the framework classes in `Shape\*`) and, on top of it, **business modules**: self-contained features that are configuration, not code, for the application.

| Module | PHP namespace | .NET namespace | Config block | Requires |
|---|---|---|---|---|
| `audit` | `Shape\Audit` | `Shape.Audit` | `audit` | – |
| `notify` | `Shape\Notify` | `Shape.Notify` | `notifications` | – |
| `upload` | `Shape\Upload` | `Shape.Upload` | `uploads`, `attachments` | – |
| `pdf` | `Shape\Pdf` | `Shape.Pdf` | `documents` | `upload` |

The machine-readable source of truth is [`modules.json`](../../modules.json); this page explains the rules.

## Rules

1. **One direction.** A module may use its own namespace, the namespaces of the modules listed in its `requires`, and the **core API** from `modules.json` (`coreApi`). The core never depends on a module's internals (it only wires the module's documented entry points, e.g. the event listener of Notify).
2. **No hidden module → module dependencies.** If `pdf` needs `upload`, that is written in `requires`; anything else is a violation.
3. **A module is opt-in configuration.** It does nothing without its config block; its tables are created by the application's migrations (the SQL is in the module's section of [DB-FIRST.md](DB-FIRST.md)) and optional columns keep older tables working until a feature that needs them is switched on (see Notify's extended outbox).
4. **Both stacks.** Every module exists in PHP and .NET with the same behaviour and a mirrored test (PHP `tests/*.phpt`, .NET `Shape.Tests`). The golden PDF fixture must stay byte-identical.
5. **Documented and indexed.** A module has a section in the deep docs, a row in the matrix of [STATUS.md](../../STATUS.md) and a row in *Built-in modules* of `php/AGENTS.md`.

The rules are enforced: `php/tests/Modules.phpt` (PHP, token based: comments and strings are ignored) and `ModulesTests` (.NET, `using` directives) fail when a module references anything outside its allowance, or when `modules.json` drifts from the source tree. Run them with the rest of the tests; `php php/scripts/check-modules.php` prints the violations.

## Vendoring only what an app uses

Apps copy the library into `lib/shape` with `bin/sync-shape.sh` (canonical copy: `php/scripts/sync-shape.sh`). The core is always copied; modules are selected with `SHAPE_MODULES=notify,upload` or a `.shape-modules` file next to `bin/` (comments with `#`; nothing selected = all). A module whose `requires` are not selected is refused, unknown names too. `lib/shape/.shape-modules` records what was copied. Core features that look for a module only act when its config block is present, so an app without Pdf simply has no `documents`. Covered by `php/tests/SyncShape.phpt`.

## Adding a module

1. Create `Shape\<Name>` / `Shape.<Name>` (own directory in both stacks) and add the entry to `modules.json` (`php`, `dotnet`, `config`, `requires`, `docs`).
2. Use only the core API. Missing something? Add it to the core API deliberately (`coreApi` in `modules.json`, with a test), do not reach into internals.
3. Add the config block handling in the application bootstrap (core only calls the module's documented entry point).
4. Write the tests for both stacks, the docs section, the STATUS.md row and the `php/AGENTS.md` row.
5. Run both test suites; `Modules.phpt` and `ModulesTests` must stay green.

Notify is the reference: pure module, optional extended schema, own CLI/runner, `push`/`render` extension points, tests in both stacks.

## Core API for modules

The list lives in `modules.json` → `coreApi` (PHP classes, .NET namespaces). Today it is `Database`, `BatchExecutor`, `MaskRegistry`, `ValidatorRegistry`, `ApiException`, `CommandContext`, `LoginService`, `JwtIssuer` and `Shape\ShapeRouter` (only for building an executor from a config; it is to be replaced by a narrower factory). Changes to this list are API decisions: they need a test and a mention in the changelog.
