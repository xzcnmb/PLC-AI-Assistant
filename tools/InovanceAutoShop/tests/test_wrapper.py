"""Integration tests for autoshop_worker.py.

Spawns the wrapper as a subprocess via `python -I -B autoshop_worker.py`,
feeds JSON on stdin, validates JSON on stdout.
Uses a synthetic project fixture (no vendor DLLs, no real PLC).
All tests are offline and use only the Python standard library.
"""
from __future__ import annotations

import hashlib
import json
import os
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

HERE = Path(__file__).resolve().parent
WORKER = HERE.parent / "autoshop_worker.py"
UPSTREAM_SRC = HERE.parent / "upstream" / "src"

# Use the same Python interpreter that runs the tests.
PYTHON = sys.executable


# ---------------------------------------------------------------------------
# Synthetic project fixture (mirrors upstream tests/fixtures.py)
# ---------------------------------------------------------------------------

def create_synthetic_project(root: Path):
    """Create a minimal H3U project directory with IL/LD/index files."""
    root.mkdir(parents=True, exist_ok=True)

    # --- HCP index ---
    # Build a .hcp file: encode UTF-16 XML with the known obfuscation.
    xml = (
        '<?xml version="1.0" encoding="UTF-16"?>'
        '<project>'
        '<GCMModal>H3U</GCMModal>'
        '<HardwareFile>H3U.dll</HardwareFile>'
        '<file id="0"><FileName>MAIN.LD</FileName><FileType>1</FileType>'
        '<ProgType>0</ProgType><Encrypted>0</Encrypted></file>'
        '<file id="1"><FileName>DEMO.IL</FileName><FileType>0</FileType>'
        '<ProgType>1</ProgType><Encrypted>0</Encrypted></file>'
        '</project>'
    )
    raw = xml.encode("utf-16")
    key = b"SclSoftware"
    encoded = bytes(
        ((v + key[(i + 1) % len(key)]) & 255) ^ (i & 255 if i % 2 == 0 else 0)
        for i, v in enumerate(raw)
    )
    (root / "demo.hcp").write_bytes(encoded)

    # --- DEMO.IL ---
    # Build a valid IL container: header(217) + 0xFF + uint16_len + GBK text + footer(8 bytes)
    header_size = 217
    magic = b"AutoShop"
    marker = b"CLVTItem"
    marker_offset = 143
    header = bytearray(header_size)
    header[:8] = magic
    header[marker_offset:marker_offset + 8] = marker
    il_text = "LD\t\t X0\nOUT\t\t Y1\nLD\t\t X1\nOUT\t\t Y3\n"
    gbk_payload = il_text.encode("gbk")
    payload_len = len(gbk_payload)
    container = bytearray(header)
    container.append(0xFF)
    container += payload_len.to_bytes(2, "little")
    container += gbk_payload
    container += b"\x00" * 8  # footer
    (root / "DEMO.IL").write_bytes(bytes(container))

    # --- MAIN.LD (opaque binary) ---
    (root / "MAIN.LD").write_bytes(b"synthetic opaque ladder placeholder")

    # --- Stale artifacts ---
    (root / "Output.prg").write_bytes(b"synthetic stale output")

    # --- Project content that must be preserved ---
    for name in ("MAIN.dat", "MAIN.mon", "CANLink.prg"):
        (root / name).write_bytes(("synthetic preserved " + name).encode())

    return root


# ---------------------------------------------------------------------------
# Test helpers
# ---------------------------------------------------------------------------

def invoke_worker(operation: str, arguments: dict = None, install_dir: str = None,
                  timeout: int = 30, stdin_override: bytes = None):
    """Spawn the worker subprocess and return parsed result + stderr."""
    if stdin_override is not None:
        input_data = stdin_override
    else:
        request = {"operation": operation, "arguments": arguments or {}}
        if install_dir:
            request["installDir"] = install_dir
        input_data = json.dumps(request, ensure_ascii=False).encode("utf-8")

    proc = subprocess.run(
        [PYTHON, "-I", "-B", str(WORKER)],
        input=input_data,
        capture_output=True,
        timeout=timeout,
        cwd=str(HERE.parent),
    )
    stdout_text = proc.stdout.decode("utf-8", errors="replace")
    stderr_text = proc.stderr.decode("utf-8", errors="replace")

    try:
        result = json.loads(stdout_text)
    except (json.JSONDecodeError, ValueError):
        result = None

    return result, stderr_text, proc.returncode


# ---------------------------------------------------------------------------
# Test cases
# ---------------------------------------------------------------------------

class TestProtocol(unittest.TestCase):
    """Verify the stdin/stdout protocol."""

    def test_invalid_json(self):
        result, _, rc = invoke_worker("", {}, stdin_override=b"not json at all{{{")
        self.assertIsNotNone(result, "stdout must be valid JSON even on error")
        self.assertFalse(result["success"])
        self.assertEqual(result["code"], "invalid_json")
        self.assertEqual(rc, 1)

    def test_non_object_input(self):
        result, _, rc = invoke_worker("", {}, stdin_override=b"[1,2,3]")
        self.assertIsNotNone(result)
        self.assertFalse(result["success"])
        self.assertEqual(result["code"], "invalid_request")

    def test_missing_operation(self):
        result, _, rc = invoke_worker("", {}, stdin_override=b'{"arguments":{}}')
        self.assertIsNotNone(result)
        self.assertFalse(result["success"])
        self.assertEqual(result["code"], "invalid_request")

    def test_output_single_json(self):
        """stdout must contain exactly one JSON value, nothing else."""
        result, stderr_text, rc = invoke_worker("capabilities")
        self.assertIsNotNone(result)
        self.assertTrue(result["success"])
        # Verify stdout is parseable as single JSON (already done by invoke_worker).

    def test_native_compiled_false_in_capabilities(self):
        result, _, rc = invoke_worker("capabilities")
        self.assertIsNotNone(result)
        self.assertFalse(result["nativeCompiled"])
        self.assertTrue(result["success"])


class TestOperationWhitelist(unittest.TestCase):
    """Reject operations outside the whitelist."""

    def test_reject_serve(self):
        result, _, rc = invoke_worker("serve")
        self.assertIsNotNone(result)
        self.assertFalse(result["success"])
        self.assertEqual(result["code"], "operation_rejected")

    def test_reject_native_compile_probe(self):
        result, _, rc = invoke_worker("native_compile_probe")
        self.assertIsNotNone(result)
        self.assertFalse(result["success"])
        self.assertEqual(result["code"], "operation_rejected")

    def test_reject_unknown_operation(self):
        result, _, rc = invoke_worker("arbitrary_code_exec")
        self.assertIsNotNone(result)
        self.assertFalse(result["success"])
        self.assertEqual(result["code"], "operation_rejected")


class TestPathTraversal(unittest.TestCase):
    """Reject path traversal in file basename parameters."""

    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.project = create_synthetic_project(Path(self.tmp.name) / "proj")

    def tearDown(self):
        self.tmp.cleanup()

    def test_file_with_slash_rejected(self):
        result, _, rc = invoke_worker("il_read", {
            "project": str(self.project),
            "file": "../etc/passwd",
        })
        self.assertIsNotNone(result)
        self.assertFalse(result["success"])
        self.assertEqual(result["code"], "path_traversal_rejected")

    def test_file_with_backslash_rejected(self):
        result, _, rc = invoke_worker("il_read", {
            "project": str(self.project),
            "file": "..\\evil.il",
        })
        self.assertIsNotNone(result)
        self.assertFalse(result["success"])
        self.assertEqual(result["code"], "path_traversal_rejected")

    def test_file_dot_dot_only(self):
        result, _, rc = invoke_worker("il_read", {
            "project": str(self.project),
            "file": "..",
        })
        self.assertIsNotNone(result)
        self.assertFalse(result["success"])
        self.assertEqual(result["code"], "path_traversal_rejected")


class TestInputLimits(unittest.TestCase):
    """Reject oversized input."""

    def test_input_too_large(self):
        huge = b"x" * (5 * 1024 * 1024)  # 5 MB > 4 MB limit
        result, _, rc = invoke_worker("", {}, stdin_override=huge)
        self.assertIsNotNone(result)
        self.assertFalse(result["success"])
        self.assertEqual(result["code"], "input_too_large")


class TestProjectInspect(unittest.TestCase):
    """Test project_inspect operation against synthetic project."""

    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.project = create_synthetic_project(Path(self.tmp.name) / "proj")

    def tearDown(self):
        self.tmp.cleanup()

    def test_inspect_success(self):
        result, _, rc = invoke_worker("project_inspect", {"project": str(self.project)})
        self.assertIsNotNone(result, "stdout must be valid JSON")
        self.assertTrue(result["success"], "project_inspect should succeed: %s" % result.get("message"))
        self.assertFalse(result["nativeCompiled"])
        data = result["data"]
        self.assertTrue(data.get("ok"))
        project_info = data["project"]
        self.assertEqual(project_info["machine_model"], "H3U")
        # DEMO.IL should be listed as editable_il
        files = data["files"]
        demo = [f for f in files if f.get("name") == "DEMO.IL"]
        self.assertEqual(len(demo), 1)
        self.assertEqual(demo[0]["support"], "editable_il")


class TestIlRead(unittest.TestCase):
    """Test il_read on the synthetic IL file."""

    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.project = create_synthetic_project(Path(self.tmp.name) / "proj")

    def tearDown(self):
        self.tmp.cleanup()

    def test_read_il(self):
        result, _, rc = invoke_worker("il_read", {
            "project": str(self.project),
            "file": "DEMO.IL",
        })
        self.assertIsNotNone(result)
        self.assertTrue(result["success"])
        self.assertFalse(result["nativeCompiled"])
        text = result["data"]["text"]
        self.assertIn("LD", text)
        self.assertIn("OUT", text)

    def test_read_ld_rejected(self):
        result, _, rc = invoke_worker("il_read", {
            "project": str(self.project),
            "file": "MAIN.LD",
        })
        self.assertIsNotNone(result)
        self.assertFalse(result["success"])


class TestIlPatchCopy(unittest.TestCase):
    """Test il_patch_copy with hash validation."""

    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.project = create_synthetic_project(Path(self.tmp.name) / "proj")
        self.il_path = self.project / "DEMO.IL"
        self.il_sha = hashlib.sha256(self.il_path.read_bytes()).hexdigest()

    def tearDown(self):
        self.tmp.cleanup()

    def test_patch_hash_mismatch(self):
        result, _, rc = invoke_worker("il_patch_copy", {
            "project": str(self.project),
            "file": "DEMO.IL",
            "expected_sha256": "0" * 64,
            "old_text": "LD\t\t X0\nOUT\t\t Y1\n",
            "new_text": "LD\t\t X0\nOUT\t\t Y2\n",
            "dest": str(Path(self.tmp.name) / "new"),
        })
        self.assertIsNotNone(result)
        self.assertFalse(result["success"])
        self.assertEqual(result["code"], "hash_mismatch")

    def test_patch_success(self):
        dest = str(Path(self.tmp.name) / "patched")
        result, _, rc = invoke_worker("il_patch_copy", {
            "project": str(self.project),
            "file": "DEMO.IL",
            "expected_sha256": self.il_sha,
            "old_text": "OUT\t\t Y1\n",
            "new_text": "OUT\t\t Y2\n",
            "dest": dest,
        })
        self.assertIsNotNone(result)
        self.assertTrue(result["success"], "patch should succeed: %s" % result.get("message"))
        self.assertFalse(result["nativeCompiled"])
        # Verify dest directory was created
        self.assertTrue(Path(dest).is_dir())
        # Verify source unchanged
        self.assertEqual(hashlib.sha256(self.il_path.read_bytes()).hexdigest(), self.il_sha)

    def test_patch_dest_exists_rejected(self):
        result, _, rc = invoke_worker("il_patch_copy", {
            "project": str(self.project),
            "file": "DEMO.IL",
            "expected_sha256": self.il_sha,
            "old_text": "OUT\t\t Y1\n",
            "new_text": "OUT\t\t Y2\n",
            "dest": str(self.project),
        })
        self.assertIsNotNone(result)
        self.assertFalse(result["success"])

    def test_patch_ambiguous_old_text(self):
        # LD\t\t X appears twice in fixture
        result, _, rc = invoke_worker("il_patch_copy", {
            "project": str(self.project),
            "file": "DEMO.IL",
            "expected_sha256": self.il_sha,
            "old_text": "LD\t\t X",
            "new_text": "LD\t\t Z",
            "dest": str(Path(self.tmp.name) / "ambiguous"),
        })
        self.assertIsNotNone(result)
        self.assertFalse(result["success"])
        self.assertEqual(result["code"], "old_text_ambiguous")


class TestProjectSearch(unittest.TestCase):
    """Test project_search operation."""

    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.project = create_synthetic_project(Path(self.tmp.name) / "proj")

    def tearDown(self):
        self.tmp.cleanup()

    def test_search_finds_il_content(self):
        result, _, rc = invoke_worker("project_search", {
            "project": str(self.project),
            "query": "OUT",
        })
        self.assertIsNotNone(result)
        self.assertTrue(result["success"])
        self.assertFalse(result["nativeCompiled"])
        matches = result["data"].get("matches", [])
        self.assertGreater(len(matches), 0)

    def test_search_no_match(self):
        result, _, rc = invoke_worker("project_search", {
            "project": str(self.project),
            "query": "ZZZZ_NOT_A_REAL_INSTRUCTION",
        })
        self.assertIsNotNone(result)
        self.assertTrue(result["success"])
        matches = result["data"].get("matches", [])
        self.assertEqual(len(matches), 0)


class TestProjectXref(unittest.TestCase):
    """Test project_xref operation."""

    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.project = create_synthetic_project(Path(self.tmp.name) / "proj")

    def tearDown(self):
        self.tmp.cleanup()

    def test_xref_y1(self):
        result, _, rc = invoke_worker("project_xref", {
            "project": str(self.project),
            "device": "Y1",
        })
        self.assertIsNotNone(result)
        self.assertTrue(result["success"])
        self.assertFalse(result["nativeCompiled"])


class TestProjectAudit(unittest.TestCase):
    """Test project_audit operation."""

    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.project = create_synthetic_project(Path(self.tmp.name) / "proj")

    def tearDown(self):
        self.tmp.cleanup()

    def test_audit_runs(self):
        result, _, rc = invoke_worker("project_audit", {"project": str(self.project)})
        self.assertIsNotNone(result)
        self.assertTrue(result["success"])
        self.assertFalse(result["nativeCompiled"])


class TestProjectExport(unittest.TestCase):
    """Test project_export operation."""

    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.project = create_synthetic_project(Path(self.tmp.name) / "proj")

    def tearDown(self):
        self.tmp.cleanup()

    def test_export(self):
        dest = str(Path(self.tmp.name) / "exported")
        result, _, rc = invoke_worker("project_export", {
            "project": str(self.project),
            "dest": dest,
        })
        self.assertIsNotNone(result)
        self.assertTrue(result["success"], "export should succeed: %s" % result.get("message"))
        self.assertFalse(result["nativeCompiled"])
        self.assertTrue(Path(dest).is_dir())


class TestPackageProject(unittest.TestCase):
    """Test package_project operation."""

    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.project = create_synthetic_project(Path(self.tmp.name) / "proj")

    def tearDown(self):
        self.tmp.cleanup()

    def test_package(self):
        out_zip = str(Path(self.tmp.name) / "pkg.zip")
        result, _, rc = invoke_worker("package_project", {
            "project": str(self.project),
            "out_zip": out_zip,
        })
        self.assertIsNotNone(result)
        self.assertTrue(result["success"], "package should succeed: %s" % result.get("message"))
        self.assertFalse(result["nativeCompiled"])
        self.assertTrue(Path(out_zip).is_file())

    def test_package_out_exists_rejected(self):
        out_zip = str(Path(self.tmp.name) / "existing.zip")
        Path(out_zip).write_bytes(b"placeholder")
        result, _, rc = invoke_worker("package_project", {
            "project": str(self.project),
            "out_zip": out_zip,
        })
        self.assertIsNotNone(result)
        self.assertFalse(result["success"])


class TestProjectDiff(unittest.TestCase):
    """Test project_diff operation."""

    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.project_a = create_synthetic_project(Path(self.tmp.name) / "proj_a")
        self.project_b = create_synthetic_project(Path(self.tmp.name) / "proj_b")
        # Modify one file in project_b
        il_path = self.project_b / "DEMO.IL"
        data = bytearray(il_path.read_bytes())
        # Change 'Y1' to 'Y2' in the GBK payload area
        idx = data.find(b"Y1")
        if idx >= 0:
            data[idx + 1] = ord("2")
        il_path.write_bytes(bytes(data))

    def tearDown(self):
        self.tmp.cleanup()

    def test_diff(self):
        result, _, rc = invoke_worker("project_diff", {
            "before": str(self.project_a),
            "after": str(self.project_b),
        })
        self.assertIsNotNone(result)
        self.assertTrue(result["success"])
        self.assertFalse(result["nativeCompiled"])


class TestNativeCompiledSemantics(unittest.TestCase):
    """Non-compile operations must always report nativeCompiled=false."""

    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.project = create_synthetic_project(Path(self.tmp.name) / "proj")

    def tearDown(self):
        self.tmp.cleanup()

    def test_inspect_native_compiled_false(self):
        result, _, _ = invoke_worker("project_inspect", {"project": str(self.project)})
        self.assertFalse(result["nativeCompiled"])

    def test_read_native_compiled_false(self):
        result, _, _ = invoke_worker("il_read", {"project": str(self.project), "file": "DEMO.IL"})
        self.assertFalse(result["nativeCompiled"])

    def test_search_native_compiled_false(self):
        result, _, _ = invoke_worker("project_search", {"project": str(self.project), "query": "LD"})
        self.assertFalse(result["nativeCompiled"])

    def test_audit_native_compiled_false(self):
        result, _, _ = invoke_worker("project_audit", {"project": str(self.project)})
        self.assertFalse(result["nativeCompiled"])


class TestUnknownParams(unittest.TestCase):
    """Wrapper must reject unknown parameters before reaching upstream."""

    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.project = create_synthetic_project(Path(self.tmp.name) / "proj")

    def tearDown(self):
        self.tmp.cleanup()

    def test_extra_param_rejected(self):
        result, _, rc = invoke_worker("project_inspect", {
            "project": str(self.project),
            "malicious_extra": "should not be here",
        })
        self.assertIsNotNone(result)
        self.assertFalse(result["success"])
        self.assertEqual(result["code"], "invalid_arguments")


class TestUpstreamIntegrity(unittest.TestCase):
    """Verify upstream source files match UPSTREAM.md manifest."""

    def test_core_py_hash(self):
        path = UPSTREAM_SRC / "autoshop_mcp" / "core.py"
        self.assertTrue(path.is_file(), "upstream core.py must exist")
        actual = hashlib.sha256(path.read_bytes()).hexdigest()
        expected = "cb8850245c966ba9ed073db480619343675929ac48bec57bc85eb4188e4474bd"
        self.assertEqual(actual, expected, "upstream core.py hash mismatch")

    def test_no_binary_files(self):
        """No .exe or .dll files in upstream directory."""
        for f in UPSTREAM_SRC.rglob("*"):
            if f.is_file():
                self.assertNotIn(f.suffix.lower(), (".exe", ".dll"),
                                 "binary file should not be present: %s" % f)


class TestOutputLimit(unittest.TestCase):
    def test_discarded_evidence_cannot_report_success(self):
        script = (
            "import runpy,sys; w=runpy.run_path(sys.argv[1]); "
            "w['_emit'].__globals__['MAX_OUTPUT_BYTES']=1024; "
            "w['_emit']({'success':True,'code':'ok','message':'',"
            "'data':'x'*4096,'outcomeUnknown':False,'nativeCompiled':True})"
        )
        process = subprocess.run([PYTHON, '-I', '-B', '-c', script, str(WORKER)],
                                 capture_output=True, timeout=30)
        result = json.loads(process.stdout)
        self.assertFalse(result['success'])
        self.assertEqual('output_limit_exceeded', result['code'])
        self.assertTrue(result['outcomeUnknown'])
        self.assertFalse(result['nativeCompiled'])
        self.assertIsNone(result['data'])
        self.assertLessEqual(len(process.stdout), 1024)


if __name__ == "__main__":
    unittest.main()
