"""Offline stdio integration checks. No vendor IDE, simulator or PLC is started."""
import argparse
import hashlib
import json
from pathlib import Path
import queue
import shutil
import subprocess
import sys
import tempfile
import threading
import time


class McpProcess:
    def __init__(self, dll, arguments):
        self.process = subprocess.Popen(
            ["dotnet", str(dll), *arguments], stdin=subprocess.PIPE,
            stdout=subprocess.PIPE, stderr=subprocess.PIPE,
            text=True, encoding="utf-8", bufsize=1,
        )
        self.responses = queue.Queue()
        self.errors = []
        self.next_id = 0
        threading.Thread(target=self._read_stdout, daemon=True).start()
        threading.Thread(target=self._read_stderr, daemon=True).start()
        self.call("initialize", {"protocolVersion": "2024-11-05", "capabilities": {},
                                 "clientInfo": {"name": "global-handoff-smoke", "version": "1"}})
        self._send({"jsonrpc": "2.0", "method": "notifications/initialized"})

    def _read_stdout(self):
        for line in self.process.stdout:
            self.responses.put(line)

    def _read_stderr(self):
        for line in self.process.stderr:
            if len(self.errors) < 100:
                self.errors.append(line.rstrip())

    def _send(self, message):
        self.process.stdin.write(json.dumps(message, ensure_ascii=False) + "\n")
        self.process.stdin.flush()

    def call(self, method, params):
        self.next_id += 1
        self._send({"jsonrpc": "2.0", "id": self.next_id, "method": method, "params": params})
        line = self.responses.get(timeout=20)
        response = json.loads(line.lstrip("\ufeff"))
        assert response.get("id") == self.next_id, response
        assert "error" not in response, response
        return response["result"]

    def tool(self, name, arguments):
        return self.call("tools/call", {"name": name, "arguments": arguments})

    def close(self):
        try:
            self.process.stdin.close()
            code = self.process.wait(timeout=15)
        except subprocess.TimeoutExpired:
            self.process.kill()
            self.process.wait(timeout=5)
            raise AssertionError("Server did not exit after stdin EOF")
        assert code == 0, self.errors


def payload(result):
    text = next((c["text"] for c in result.get("content", []) if c.get("type") == "text"), None)
    return json.loads(text) if text is not None else result


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--server", type=Path)
    parser.add_argument("--output-root", type=Path, default=Path(tempfile.gettempdir()))
    options = parser.parse_args()
    repo = Path(__file__).resolve().parents[1]
    source = options.server or repo / "src/PlcMcp.Server/bin/Release/net8.0/PlcMcp.Server.dll"
    assert source.is_file(), "Build the Release server first"
    output = Path(tempfile.mkdtemp(prefix="plcmcp-global-smoke-", dir=options.output_root))
    shutil.copytree(source.parent, output / "server", ignore=shutil.ignore_patterns("data"))
    dll = output / "server" / source.name
    reuse_names = {"plc_inovance_submit", "plc_inovance_get_job", "plc_inovance_cancel_job", "plc_inovance_list_jobs"}
    server = McpProcess(dll, [])
    try:
        default_names = {t["name"] for t in server.call("tools/list", {})["tools"]}
        assert not default_names.intersection(reuse_names)
        assert "plc_keyence_deploy_program" not in default_names
        assert "plc_engineering_start_job" in default_names
        build = payload(server.tool("plc_engineering_build", {"payload": "{}"}))
        assert build["status"] == "unsupported", build
        assert build["vendorCompile"]["status"] == "not_run", build
    finally:
        server.close()
    empty_install = output / "empty-install"
    empty_install.mkdir()
    config = {
        "workspaceRoot": str(output / "workspace"), "stateRoot": str(output / "state"),
        "pythonExecutablePath": sys.executable,
        "autoShopWorkerPath": str(repo / "tools/InovanceAutoShop/autoshop_worker.py"),
        "autoShopProfilePath": str(repo / "tools/InovanceAutoShop/upstream/src/autoshop_mcp/native/profile.json"),
        "autoShopInstallDirectory": str(empty_install), "enableOfflineBuild": False,
        "timeoutSeconds": 10, "maxOutputBytes": 4194304,
    }
    config_path = output / "reuse.json"
    config_path.write_text(json.dumps(config), encoding="utf-8")
    server = McpProcess(dll, ["--keyence-deploy", "--inovance-reuse-config", str(config_path)])
    try:
        configured_names = {t["name"] for t in server.call("tools/list", {})["tools"]}
        assert reuse_names <= configured_names
        assert default_names <= configured_names
        assert "plc_keyence_deploy_program" in configured_names
        forbidden = server.tool("plc_inovance_submit", {"backend": "autoshop-h3u", "operation": "run"})
        assert forbidden.get("isError") is True, forbidden
        submitted = payload(server.tool("plc_inovance_submit", {"backend": "autoshop-h3u", "operation": "doctor"}))
        job_id = submitted["jobId"]
        deadline = time.monotonic() + 20
        while True:
            job = payload(server.tool("plc_inovance_get_job", {"jobId": job_id}))
            if job["state"] not in ("queued", "running"):
                break
            assert time.monotonic() < deadline, "Doctor job did not finish"
            time.sleep(0.05)
        assert job["result"]["success"] is False, job
        assert job["result"]["code"] == "native_runtime_unavailable", job
        assert job["result"]["nativeCompiled"] is False, job
        listing = payload(server.tool("plc_inovance_list_jobs", {}))
        assert listing["count"] == 1, listing
    finally:
        server.close()
    summary = {
        "passed": True, "defaultToolCount": len(default_names), "configuredToolCount": len(configured_names),
        "engineeringToolCount": len([n for n in default_names if n.startswith("plc_engineering_")]),
        "profileSha256": hashlib.sha256(Path(config["autoShopProfilePath"]).read_bytes()).hexdigest(),
        "doctor": job, "outputDirectory": str(output),
        "scope": "Offline stdio and static doctor only; no vendor IDE, simulator or physical PLC operation.",
    }
    (output / "summary.json").write_text(json.dumps(summary, ensure_ascii=False, indent=2), encoding="utf-8")
    print(json.dumps(summary, ensure_ascii=False, indent=2))


if __name__ == "__main__":
    main()
