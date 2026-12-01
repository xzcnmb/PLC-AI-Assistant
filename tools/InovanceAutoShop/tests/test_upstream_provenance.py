"""The fixed upstream manifest must survive a fresh Windows Git checkout."""
import hashlib
from pathlib import Path
import re
import unittest


class UpstreamProvenanceTests(unittest.TestCase):
    def test_imported_sources_match_recorded_bytes(self):
        tool_root = Path(__file__).resolve().parents[1]
        manifest = (tool_root / "UPSTREAM.md").read_text(encoding="utf-8")
        entries = re.findall(
            r"^\| ([^|]+?) \| (\d+) \| ([0-9a-f]{64}) \|$",
            manifest,
            flags=re.MULTILINE,
        )
        self.assertEqual(21, len(entries), "The reviewed upstream manifest changed")
        for relative_path, expected_size, expected_sha256 in entries:
            with self.subTest(path=relative_path):
                content = (tool_root / "upstream" / relative_path).read_bytes()
                self.assertEqual(int(expected_size), len(content))
                self.assertEqual(expected_sha256, hashlib.sha256(content).hexdigest())


if __name__ == "__main__":
    unittest.main()
