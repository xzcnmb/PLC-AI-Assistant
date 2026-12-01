# Third-party notices

## Upstream work reused by this directory

`tools/InoProShopReuse/offline_driver.py` is a behavioural reuse of the
MIT-licensed project:

- Repository: `x2124824695-stack/inoproshop-mcp`
  (public title "InoProShop MCP Improved 1.1"; `package.json` version `1.1.2`)
- Pinned revision: `78a8f0caaabd63c4a73e3820f7c9006bffb61b8b`
- License: MIT, retained verbatim in `LICENSE` in this directory
- Upstream `NOTICE.md` (retained below, verbatim)

The upstream NOTICE states that the upstream work is itself derived from a
source package supplied by the user as `inoproshop-mcp` (package metadata
`codesys-mcp-persistent` 0.6.3, author `luke-harriman`, repository metadata
`luke-harriman/Codesys-MCP`) and incorporates behaviour reviewed from
`LIMIT-LMT/InoProShop_LIMIT_MCP`. That derivation notice is preserved here
because the MIT condition requires retaining the copyright and permission
notice of the work this driver derives from.

### Verbatim upstream NOTICE.md

```text
# Third-party notices

This work is derived from the source package supplied by the user as `inoproshop-mcp` (package metadata: `codesys-mcp-persistent` 0.6.3, author `luke-harriman`, repository metadata `luke-harriman/Codesys-MCP`) and incorporates behavior reviewed from `LIMIT-LMT/InoProShop_LIMIT_MCP`.

The supplied source package included an MIT License. This distribution retains that license. The improved implementation substantially changes session ownership, IPC reconciliation, path policy, code update verification, compiler handling, online semantics, tool registration and tests.

Source artifacts reviewed during development:

- RAR SHA-256: `17C8270C2A259EA6C80E0C8B6C4ABECA92054446DFEA4ACC038CCA1044EBB411`
- GitHub `bundle.min.js` SHA-256: `B62FE17C9F7BD50B45D4F8B8FA0674AEC5B1730375C9FC28AD8F35ECF2EE7054`

Names and trademarks belong to their respective owners. No claim of validation or endorsement by Inovance or CODESYS is made.
```

## What this project actually reused

Behaviour only, reimplemented in a single self-contained file. No upstream file
is copied verbatim, and no upstream test, fixture, bundle or build output is
included.

| Upstream file (same revision) | Reused behaviour in `offline_driver.py` |
|---|---|
| `src/scripts/_text_utils.py` | defensive unicode coercion (`to_text`), JSON default for .NET numerics (`_json_default`), UTF-8 emission without double encoding |
| `src/scripts/find_object_by_path.py` | object path traversal with slash/dot normalisation; **made stricter**: exact segment match, ambiguity and case-only mismatch are errors instead of first-match wins |
| `src/scripts/set_pou_code.py` | declaration+implementation hash gate, readback comparison with newline normalisation, `save()`, reverse-order rollback on failure |
| `src/scripts/compile_project.py` | dynamic message-category discovery via `system.get_message_categories()`, hardcoded Build/Additional-code-checks/Precompile GUID fallback, `clear_messages` before build, `clean`/`build`/`generate_code` dispatch, library pool-object path, category refresh after build, fail-closed diagnostics |
| `src/scripts/get_compile_messages.py` | multi-name field extraction fallbacks for `text`/`object_name`/`line_number`/`position_text` |
| `src/scripts/create_project_archive.py` | `save_archive` family probing with signature fallback, post-write existence check |
| `src/scripts/_source_reader.py` | hash + coverage vocabulary (`sourceScope`, `coverage.complete`, `implementationKind`) |
| `src/ipc.ts` | atomic file publication (temp file + flush/fsync + rename) and the "timeout is not cancellation, do not replay" rule |

## What was deliberately NOT reused

- Online/device tools (`ensure_online_connection`, `monitor_variables`,
  `read_variable`, `write_variable`, `connect_to_device`,
  `disconnect_from_device`, `download_to_device`, `start_stop_application`,
  `set_simulation_mode`, `set_credentials`).
- Session attach / persistent watcher (`watcher.py`, `attach_session.py`,
  `require_project_open` attach semantics, the Node/stdio IPC bridge).
- Arbitrary script submission of any kind. This driver never evaluates caller
  supplied text.
- The `LIMIT-LMT/InoProShop_LIMIT_MCP` `bundle.min.js`. That repository exposes
  no open-source licence, so nothing from it is copied. Only its *behaviour* is
  referenced second-hand through the upstream NOTICE above.
- Upstream `VALIDATION.md` claims. No upstream result is treated as reproduced
  here.

## Status of the code in this directory

`offline_driver.py` has **not** been executed inside a real InoProShop /
CODESYS ScriptEngine, and no InoProShop installation exists on the machine where
it was written. Its `scriptengine` interaction is written from the upstream
source and from the documented ScriptEngine API shape; every such call is
wrapped and every unverified value is reported as `null` rather than guessed.
The Python 2.7 / IronPython 2.7 target has **not** been executed either — only
static compatibility constraints are asserted by the tests.

Names and trademarks belong to their respective owners. No claim of validation
or endorsement by Inovance or CODESYS is made.
