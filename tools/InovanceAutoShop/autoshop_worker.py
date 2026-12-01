"""Constrained CLI wrapper for AutoShop H3U offline project tools.

Protocol:
  - Invoked by C# via: python -I -B <this_file>
  - stdin:  one UTF-8 JSON: {"operation":"...","arguments":{...},"installDir":"..."}
  - stdout: one JSON ReuseResult: {"success","code","message","data","outcomeUnknown","nativeCompiled"}
  - stderr: diagnostic/log output only

Security:
  - Whitelist of allowed operations; rejects serve/native_probe/arbitrary code.
  - Validates arguments against fixed upstream TOOL_SPECS.
  - Rejects path traversal in file parameters; validates project/dest paths.
  - Input size limit; output size limit.
  - Non-compile operations always report nativeCompiled=false.
"""
from __future__ import annotations

import io
import json
import os
import re
import sys
import traceback
from pathlib import Path, PurePosixPath, PureWindowsPath

# ---------------------------------------------------------------------------
# Configuration constants
# ---------------------------------------------------------------------------

MAX_INPUT_BYTES = 4 * 1024 * 1024  # 4 MB stdin limit
MAX_OUTPUT_BYTES = 4 * 1024 * 1024  # 4 MB stdout limit

ALLOWED_OPERATIONS = frozenset([
    "capabilities",
    "project_inspect",
    "il_read",
    "project_search",
    "project_xref",
    "project_audit",
    "project_export",
    "project_diff",
    "il_patch_copy",
    "il_batch_patch_copy",
    "package_project",
    "native_compile_copy",
    "ld_to_il_copy",
    "il_to_ld_copy",
    "symbols_read",
    "symbols_patch_copy",
    "project_build_copy",
    "project_convert_all_copy",
])

# Operations that invoke vendor DLL and can legitimately report nativeCompiled=true.
NATIVE_OPERATIONS = frozenset([
    "native_compile_copy",
    "ld_to_il_copy",
    "il_to_ld_copy",
    "symbols_read",
    "symbols_patch_copy",
    "project_build_copy",
    "project_convert_all_copy",
])

# Parameters that represent file basenames within a project (no path separators allowed).
BASENAME_PARAMS = frozenset(["file"])

# Parameters that represent project/path inputs needing traversal checks.
PATH_PARAMS = frozenset(["project", "dest", "out_zip", "before", "after", "install_dir", "evidence"])

# Path patterns that indicate traversal or absolute path injection.
_TRAVERSAL_RE = re.compile(r"(?:^|[\\/])\.\.(?:[\\/]|$)")


# ---------------------------------------------------------------------------
# Upstream import (from pinned local copy)
# ---------------------------------------------------------------------------

def _setup_upstream_path():
    """Add the pinned upstream src to sys.path for import."""
    here = Path(__file__).resolve().parent
    upstream_src = here / "upstream" / "src"
    if upstream_src.is_dir() and str(upstream_src) not in sys.path:
        sys.path.insert(0, str(upstream_src))


_setup_upstream_path()

# Import upstream core; must succeed or wrapper is non-functional.
try:
    from autoshop_mcp.core import TOOLS_BY_NAME, run_tool
except ImportError as exc:
    # Cannot proceed; emit error JSON and exit.
    error_out = json.dumps({
        "success": False,
        "code": "import_failure",
        "message": "Cannot import upstream: %s" % exc,
        "data": None,
        "outcomeUnknown": False,
        "nativeCompiled": False,
    }, ensure_ascii=False)
    sys.stdout.write(error_out)
    sys.stdout.flush()
    sys.exit(1)


# ---------------------------------------------------------------------------
# Validation helpers
# ---------------------------------------------------------------------------

def _emit(result: dict) -> None:
    """Write exactly one JSON to stdout."""
    text = json.dumps(result, ensure_ascii=False, separators=(",", ":"))
    encoded = text.encode("utf-8")
    if len(encoded) > MAX_OUTPUT_BYTES:
        # The operation may already have changed its new working copy. Do not publish
        # a success after discarding evidence, and never ask the host to replay it.
        result = {
            "success": False,
            "code": "output_limit_exceeded",
            "message": "Worker output exceeds %d bytes; outcome unknown; not retried." % MAX_OUTPUT_BYTES,
            "data": None,
            "outcomeUnknown": True,
            "nativeCompiled": False,
        }
        text = json.dumps(result, ensure_ascii=False, separators=(",", ":"))
        encoded = text.encode("utf-8")
    sys.stdout.buffer.write(encoded)
    sys.stdout.buffer.flush()


def _fail(code: str, message: str, *, outcome_unknown: bool = False) -> None:
    _emit({
        "success": False,
        "code": code,
        "message": message,
        "data": None,
        "outcomeUnknown": outcome_unknown,
        "nativeCompiled": False,
    })
    sys.exit(1)


def _validate_basename(name: str, field: str) -> None:
    """Reject path separators and traversal in basename parameters."""
    if not isinstance(name, str):
        return  # type check handled elsewhere
    if "/" in name or "\\" in name or "\x00" in name:
        _fail("path_traversal_rejected",
              "Parameter '%s' must be a basename without path separators: %r" % (field, name))
    if name in (".", "..") or _TRAVERSAL_RE.search(name):
        _fail("path_traversal_rejected",
              "Parameter '%s' contains path traversal: %r" % (field, name))


def _validate_path_arg(value, field: str) -> None:
    """Reject obviously malicious path values (null bytes, etc.)."""
    if not isinstance(value, str):
        return
    if "\x00" in value:
        _fail("invalid_arguments", "Parameter '%s' contains null byte." % field)


def _validate_arguments(operation: str, arguments: dict) -> dict:
    """Validate arguments against upstream TOOL_SPECS for the given operation."""
    spec = TOOLS_BY_NAME.get(operation)
    if spec is None:
        _fail("unknown_operation", "Operation not in upstream registry: %r" % operation)

    known_params = set(spec["params"])
    provided = set(arguments.keys())

    # Reject unknown parameters (upstream run_tool also does this, but we pre-check).
    unexpected = provided - known_params
    if unexpected:
        _fail("invalid_arguments",
              "Unknown parameters for %s: %s" % (operation, ", ".join(sorted(unexpected))))

    # Check required params.
    for pname, pdesc in spec["params"].items():
        if pdesc.get("required") and (pname not in arguments or arguments[pname] in (None, "")):
            _fail("invalid_arguments", "Missing required parameter '%s' for operation '%s'." % (pname, operation))

    # Validate basename fields.
    for pname in provided & BASENAME_PARAMS:
        _validate_basename(arguments[pname], pname)

    # Validate path fields for null bytes.
    for pname in provided & PATH_PARAMS:
        _validate_path_arg(arguments.get(pname), pname)

    return arguments


# ---------------------------------------------------------------------------
# Result mapping
# ---------------------------------------------------------------------------

def _map_result(operation: str, upstream_result: dict) -> dict:
    """Map upstream {ok:bool, error:{...}, ...} to ReuseResult JSON."""
    if upstream_result.get("ok"):
        success = True
        code = "ok"
        message = ""
        data = upstream_result
        # nativeCompiled: only true for NATIVE operations that succeeded.
        # Upstream compile_copy / ld_to_il_copy / etc. set native_compiled in result if truly compiled.
        if operation in NATIVE_OPERATIONS and data.get("native_compiled") is True:
            native_compiled = True
        else:
            native_compiled = False
    else:
        success = False
        error = upstream_result.get("error", {})
        code = error.get("code", "unknown_error")
        message = error.get("message", "")
        data = upstream_result  # preserve full result for diagnostics
        native_compiled = False

    return {
        "success": success,
        "code": code,
        "message": message,
        "data": data,
        "outcomeUnknown": False,
        "nativeCompiled": native_compiled,
    }


# ---------------------------------------------------------------------------
# Main entry point
# ---------------------------------------------------------------------------

def main() -> int:
    # Read stdin with size limit.
    raw = sys.stdin.buffer.read(MAX_INPUT_BYTES + 1)
    if len(raw) > MAX_INPUT_BYTES:
        _fail("input_too_large", "stdin exceeds %d byte limit." % MAX_INPUT_BYTES)

    # Parse JSON.
    try:
        request = json.loads(raw.decode("utf-8-sig"))
    except (json.JSONDecodeError, UnicodeDecodeError) as exc:
        _fail("invalid_json", "Cannot parse stdin as UTF-8 JSON: %s" % exc)

    if not isinstance(request, dict):
        _fail("invalid_request", "stdin must be a JSON object.")

    operation = request.get("operation")
    arguments = request.get("arguments", {})
    install_dir = request.get("installDir")

    if not isinstance(operation, str) or not operation.strip():
        _fail("invalid_request", "Missing or empty 'operation' field.")

    if not isinstance(arguments, dict):
        _fail("invalid_request", "'arguments' must be a JSON object.")

    # Whitelist check.
    if operation not in ALLOWED_OPERATIONS:
        _fail("operation_rejected",
              "Operation '%s' is not in the allowed whitelist. Rejected operations include: serve, native_compile_probe, arbitrary code." % operation)

    # Set install dir environment if provided.
    if install_dir and isinstance(install_dir, str):
        os.environ["AUTOSHOP_INSTALL_DIR"] = install_dir

    # Validate arguments against upstream specs.
    _validate_arguments(operation, arguments)

    # Execute upstream tool.
    try:
        result = run_tool(operation, arguments)
    except Exception as exc:
        # Unexpected crash: map to failure with outcome unknown for native ops.
        traceback.print_exc(file=sys.stderr)
        unknown = operation in NATIVE_OPERATIONS
        _emit({
            "success": False,
            "code": "internal_error",
            "message": "Unhandled exception: %s: %s" % (type(exc).__name__, exc),
            "data": None,
            "outcomeUnknown": unknown,
            "nativeCompiled": False,
        })
        return 1

    # Map and emit.
    mapped = _map_result(operation, result)
    _emit(mapped)
    return 0 if mapped["success"] else 1


if __name__ == "__main__":
    sys.exit(main())
