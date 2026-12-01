# InoProShop offline single-shot driver

`offline_driver.py` is started by an explicitly configured InoProShop / CODESYS
ScriptEngine process, performs **one** request, writes **one** result and exits.
It never attaches to a running IDE session, never touches a device or the
network, and never evaluates caller-supplied text.

Provenance, licence and the exact list of reused upstream behaviour are in
[`NOTICE.md`](NOTICE.md); the upstream MIT text is in [`LICENSE`](LICENSE).

## Invocation

```text
InoProShop.exe --noUI --noConsole --profile=<exact profile> --runscript=<absolute path to offline_driver.py>
```

The launcher (C# side) must provide two environment variables:

| Variable | Meaning |
|---|---|
| `PLCMCP_INOPROSHOP_REQUEST` | absolute path of the UTF-8 JSON request file (read-only to the driver) |
| `PLCMCP_INOPROSHOP_RESULT` | absolute path of the JSON result file the driver publishes |

Optional: `PLCMCP_INOPROSHOP_DRIVER_IMPORT_ONLY=1` suppresses the self-start.
It exists so unit tests can import the module; the IDE launcher must never set it.

Exit codes: `0` success, `1` request executed but failed, `2` no result path
configured (nothing written), `3` result could not be published.

## Request

```json
{
  "operation": "inspect | read_pou | set_pou_code | compile | export",
  "projectPath": "<absolute working-copy .project or .library>",
  "arguments": { },
  "requestId": "<optional opaque string, echoed into data.requestId>"
}
```

Unknown request fields and unknown argument names are rejected (`BAD_REQUEST`).
`projectPath` is the **only** project the driver opens; the source project must
never be passed here — the caller copies it to a working copy first.

| operation | arguments | notes |
|---|---|---|
| `inspect` | *(none)* | read-only: project name/kind, application list, active application, archive API availability, version evidence |
| `read_pou` | `pouPath` | read-only; returns `declaration`, `implementation`, `hash`, `implementationKind`, `coverage` |
| `set_pou_code` | `pouPath`, `expectedHash` (required, 64 hex), `declaration` and/or `implementation` | optimistic lock, exact path, readback, save, rollback |
| `compile` | *(none)* | structured diagnostics; fails on fatal/error/unknown severity/missing diagnostics |
| `export` | `outputPath` (inside the working copy, must not exist), optional `comment` | project archive; returns length + SHA-256 |

`pouPath` uses `/` as the separator (`Application/PLC_PRG`). A leading
application name is optional. When the path has no `/`, the whole string is
tried as a single object name first and only then split on `.`. Matching is
exact: a case-only match, or a segment that matches more than one object, is an
error rather than a guess.

## Result

One UTF-8 JSON object, written atomically (temp file + rename, no BOM):

```json
{
  "success": false,
  "code": "COMPILE_FAILED",
  "message": "Compilation reported 1 error(s).",
  "data": { },
  "outcomeUnknown": false,
  "nativeCompiled": false
}
```

`data` always contains `operation`, `projectPath`, `versionEvidence`,
`projectFileBefore`, `projectFileAfter` and `warnings` for successful
operations. `nativeCompiled` is **always false**: the driver only reports
compiler diagnostics and never claims a native build.

### Compile data

```json
{
  "completionObserved": true,
  "diagnosticsComplete": true,
  "diagnostics": [
    {"severity": "error", "message": "C0032: ...", "file": "PLC_PRG",
     "line": 3, "rawDiagnostic": "[Build] C0032: ... @ PLC_PRG (line 3)",
     "category": "Build", "code": "C0032"}
  ],
  "errorCount": 1,
  "warningCount": 0,
  "severityHistogram": {"error": 1},
  "categoriesScanned": ["Build"],
  "categorySource": "dynamic",
  "collectionErrors": [],
  "artifacts": [{"relativePath": "result.json.compile-evidence.json",
                 "length": 1234, "sha256": "..."}],
  "nativeCompiledReason": "Diagnostics only. ..."
}
```

`artifacts` points at a compile-evidence JSON written next to the result file
(`<result path>.compile-evidence.json`). It is the reviewable verification
artifact; nothing is written inside the project.

## Failure codes

| code | meaning |
|---|---|
| `BAD_REQUEST` | malformed request, unknown field/argument, bad `expectedHash` |
| `NO_ENGINE` | `scriptengine` is not importable (driver not run by the IDE) |
| `SESSION_PRESENT` | a project was already open; the driver refuses to attach |
| `PROJECT_NOT_FOUND` / `PROJECT_OPEN_FAILED` / `PROJECT_PATH_MISMATCH` | working copy could not be opened as the requested identity |
| `POU_NOT_FOUND` / `AMBIGUOUS_POU_PATH` | exact `pouPath` did not resolve |
| `STALE_WRITE` | `expectedHash` no longer matches; nothing was written |
| `READBACK_MISMATCH` | the IDE did not store the requested text |
| `WRITE_FAILED_ROLLED_BACK` | write failed, original code restored and proven |
| `WRITE_FAILED_ROLLBACK_INCOMPLETE` | write failed and restoration is not provable |
| `UNSUPPORTED_API` | required ScriptEngine member is missing on this build |
| `COMPILE_TARGET_AMBIGUOUS` / `COMPILE_TARGET_MISSING` | compile target not determinable |
| `COMPILE_DIAGNOSTICS_INCOMPLETE` | categories unreadable, no Build category, unknown severity, or `clear_messages` unavailable |
| `COMPILE_FAILED` | diagnostics were complete and contained fatal/error entries |
| `EXPORT_PATH_REJECTED` | output path outside the working copy, linked, existing, or the project file itself |
| `EXPORT_FAILED` | archive call failed or produced no file |
| `INTERNAL_ERROR` | unexpected exception (with traceback in `data`) |

A timeout on the launcher side is **not** a cancellation: the outcome is unknown
and the request must not be replayed automatically.

## Tests

```powershell
py -3 -m unittest discover -s tools\InoProShopReuse\tests -p "test_*.py" -v
```

60 mock-only tests. They cover the read-only paths, the hash gate, both rollback
outcomes, every compile diagnostics failure mode, export path rejection, atomic
result publication and Python 2.7 syntax constraints. They do **not** exercise a
real InoProShop ScriptEngine, and the Python 2.7 / IronPython target has not been
executed on this machine.
