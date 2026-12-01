"""Exercise the real offline engineering MCP server over stdio (Python 3.9+ stdlib).

Build Release first. --output-root must be outside the repository; the script
copies the build into a fresh child directory there and retains logs/artifacts.
No vendor IDE, network target, or PLC is used.
"""
from __future__ import annotations

import argparse
import copy
import hashlib
import json
import os
from pathlib import Path
import queue
import shutil
import subprocess
import tempfile
import threading


class Client:
    def __init__(self, bundle: Path, enabled: bool, log: Path):
        self.sequence = 0
        self.lines: queue.Queue = queue.Queue()
        self.requests = []
        self.log = log.open("w", encoding="utf-8")
        env = dict(os.environ)
        env.setdefault("DOTNET_ROLL_FORWARD", "Major")
        command = ["dotnet", str(bundle / "PlcMcp.Server.dll")]
        if enabled:
            command.append("--engineering-enable")
        self.process = subprocess.Popen(
            command, cwd=bundle, env=env, stdin=subprocess.PIPE,
            stdout=subprocess.PIPE, stderr=self.log, text=True, encoding="utf-8",
        )
        def read_stdout():
            for line in self.process.stdout:
                self.lines.put(line)
            self.lines.put(None)
        self.reader = threading.Thread(target=read_stdout, daemon=True)
        self.reader.start()

    def send(self, value):
        self.process.stdin.write(json.dumps(value, ensure_ascii=False) + "\n")
        self.process.stdin.flush()

    def request(self, method, params=None):
        self.sequence += 1
        request_id = self.sequence
        self.send({"jsonrpc": "2.0", "id": request_id, "method": method, "params": params or {}})
        line = self.lines.get(timeout=30)
        assert line is not None, f"Server exited during {method}; see stderr log"
        response = json.loads(line)
        assert response.get("id") == request_id, response
        assert "error" not in response, response
        self.requests.append({"id": request_id, "method": method})
        return response["result"]

    def initialize(self):
        result = self.request("initialize", {"protocolVersion": "2024-11-05", "capabilities": {},
                                               "clientInfo": {"name": "engineering-smoke", "version": "1"}})
        assert result["serverInfo"]["name"]
        self.send({"jsonrpc": "2.0", "method": "notifications/initialized"})
        self.request("ping")  # Also proves the notification emitted no response.

    def tool(self, suffix, arguments=None, error=False):
        name = "plc_engineering_" + suffix
        result = self.request("tools/call", {"name": name, "arguments": arguments or {}})
        assert result.get("isError", False) == error, {"tool": name, "result": result}
        return result.get("data", result)

    def close(self):
        self.process.stdin.close()
        try:
            code = self.process.wait(timeout=10)
        except subprocess.TimeoutExpired:
            self.process.kill()
            self.process.wait(timeout=10)
            raise AssertionError("Server did not stop after stdin EOF")
        finally:
            self.reader.join(timeout=2)
            self.process.stdout.close()
            self.log.close()
        assert code == 0, f"Server exit code {code}"
        assert self.lines.get(timeout=2) is None, "Unexpected stdout after last response"


def sha256(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    project_root = Path(__file__).resolve().parents[1]
    parser.add_argument("--build-dir", type=Path, default=project_root / "src/PlcMcp.Server/bin/Release/net8.0")
    parser.add_argument("--output-root", type=Path, required=True)
    args = parser.parse_args()
    build = args.build_dir.resolve()
    assert (build / "PlcMcp.Server.dll").is_file(), "Build the Release server first"
    output_root = args.output_root.resolve()
    assert not output_root.is_relative_to(project_root), "Use a scratch/output root outside this checkout"
    output_root.mkdir(parents=True, exist_ok=True)
    run = Path(tempfile.mkdtemp(prefix="engineering-stdio-", dir=output_root))
    bundle = run / "server"
    shutil.copytree(build, bundle, ignore=shutil.ignore_patterns("data", "*.pdb"))
    sample = project_root / "samples/engineering/motor-start-stop"
    project = json.loads((sample / "project.json").read_text(encoding="utf-8-sig"))
    program = json.loads((sample / "ladder.json").read_text(encoding="utf-8-sig"))
    variables = project["variables"]
    checks = []

    off = Client(bundle, False, run / "disabled.stderr.log")
    try:
        off.initialize()
        names = [t["name"] for t in off.request("tools/list")["tools"]]
        assert not any(n.startswith("plc_engineering_") for n in names)
        off.tool("capabilities", error=True)
        checks.append("default-off registration and rejection")
    finally:
        off.close()

    on = Client(bundle, True, run / "enabled.stderr.log")
    try:
        on.initialize()
        names = [t["name"] for t in on.request("tools/list")["tools"]]
        engineering = sorted(n for n in names if n.startswith("plc_engineering_"))
        assert len(engineering) == 14, engineering
        capabilities = on.tool("capabilities")
        assert capabilities["vendorCount"] == 7
        assert capabilities["evidenceCeiling"] == "FormatChecked"
        assert sorted(capabilities["tools"]) == engineering
        checks.append("14 tools, seven backends and evidence ceiling")
        validation = on.tool("validate", {"project": project, "program": program})
        assert validation["isValid"], validation
        checks.append("sample requirement, topology and binding validation")
        template_list = on.tool("templates", {"action": "list"})
        assert len(template_list["templates"]) == 3
        template = on.tool("templates", {"action": "build", "templateId": "TPL_START_STOP_LATCH"})
        assert template["program"] and template["variables"]
        checks.append("template listing and build")
        st = on.tool("generate_st", {"program": program, "variables": variables})
        assert "PROGRAM" in st["text"]
        assert "Run := (Start OR Run) AND NOT Stop;" in st["text"]
        assert hashlib.sha256(st["text"].encode()).hexdigest() == st["sha256"]
        svg = on.tool("render_ladder", {"program": program})
        assert "<svg" in svg["svg"]
        assert hashlib.sha256(svg["svg"].encode()).hexdigest() == svg["sha256"]
        checks.append("ST/SVG generation and text hashes")
        simulation = on.tool("simulate", {"program": program, "variables": variables,
                                          "inputs": {"Start": "true", "Stop": "false"},
                                          "scans": 2, "watch": ["Run"]})
        assert simulation["evidenceLevel"] == 1
        assert simulation["watched"]["Run"] == "true" and simulation["errorCount"] == 0
        scenarios = on.tool("run_tests", {"project": project})
        assert scenarios["passedCount"] == 1 and scenarios["failedCount"] == 0
        assert scenarios["totalScans"] == 4
        clamped = copy.deepcopy(project)
        clamped["scenarios"][0]["steps"][0]["settleScans"] = 500
        truncated = on.tool("run_tests", {"project": clamped, "settleScansLimit": 5})
        assert truncated["truncated"] is True
        checks.append("Level-1 simulation, four-step replay and truncation report")
        malformed = copy.deepcopy(program)
        contact = next(e for n in malformed["networks"] for e in n["elements"]
                       if e["kind"] == "NormallyOpenContact")
        contact["variable"] = "UndeclaredInput"
        invalid = on.tool("validate", {"project": project, "program": malformed})
        assert invalid["isValid"] is False
        checks.append("undeclared contact rejected by project/program validation")
        target = {"productLine": "CODESYS V3.5 SP19", "projectName": "SmokeMotor"}
        generation_args = {"vendorId": "codesys", "program": program, "project": project, "target": target}
        generated = on.tool("generate_project", generation_args)
        run_id = generated["runId"]
        root = Path(capabilities["engineeringRoot"]).resolve()
        generated_dir = Path(generated["outputDirectory"]).resolve()
        assert generated_dir.is_relative_to(root)
        artifacts = on.tool("get_artifacts", {"runId": run_id})
        assert artifacts["artifactCount"] > 0
        xml_path = None
        for artifact in artifacts["artifacts"]:
            path = (generated_dir / artifact["relativePath"]).resolve()
            assert path.is_relative_to(root)
            assert sha256(path).lower() == artifact["sha256"].lower()
            if path.suffix.lower() == ".xml":
                xml_path = path
        assert xml_path is not None
        imported = on.tool("import", {"vendorId": "codesys", "path": str(xml_path)})
        assert imported["programCount"] == 1, imported
        exported = on.tool("export", {"runId": run_id})
        archive = Path(exported["archivePath"]).resolve()
        assert archive.is_relative_to(root)
        assert sha256(archive).lower() == exported["archiveSha256"].lower()
        checks.append("fresh bounded generation, artifact hashes, XML readback and ZIP export")
        on.tool("import", {"vendorId": "codesys", "path": str(sample / "project.json")}, error=True)
        on.tool("get_artifacts", {"runId": "../../outside"}, error=True)
        checks.append("outside-root import and invalid run id refused")
        built = on.tool("build", generation_args, error=True)
        assert built["buildStatus"].casefold() == "unavailable", built
        job = on.tool("get_job", {"jobId": built["jobId"]})
        assert job["state"].casefold() == "failed", job
        checks.append("unavailable vendor build returns isError and failed job")
    finally:
        on.close()
    summary = {"status": "passed", "checkCount": len(checks), "checks": checks,
               "enabledRequestCount": len(on.requests), "disabledRequestCount": len(off.requests),
               "outputDirectory": str(run), "engineeringTools": engineering,
               "vendorVerification": "Not performed; offline evidence only"}
    (run / "summary.json").write_text(json.dumps(summary, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")
    print(json.dumps(summary, ensure_ascii=False, indent=2))


if __name__ == "__main__":
    main()
