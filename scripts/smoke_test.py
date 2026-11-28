"""Black-box stdio checks; optionally pass a published Server DLL as the only argument."""
import json
from pathlib import Path
import subprocess
import sys

root = Path(__file__).resolve().parents[1]
assert len(sys.argv) <= 2, "Usage: smoke_test.py [path-to-PlcMcp.Server.dll]"
dll = Path(sys.argv[1]).resolve() if len(sys.argv) == 2 else root / "src/PlcMcp.Server/bin/Release/net8.0/PlcMcp.Server.dll"
assert dll.exists(), "Build the Release configuration before running this script."

def request(identifier, method, params=None):
    message = {"jsonrpc": "2.0", "method": method}
    if identifier is not None:
        message["id"] = identifier
    if params is not None:
        message["params"] = params
    return message

def exchange(messages, *arguments):
    result = subprocess.run(
        ["dotnet", str(dll), *arguments],
        input="".join(json.dumps(m, ensure_ascii=False) + "\n" for m in messages),
        capture_output=True, text=True, encoding="utf-8", timeout=20,
    )
    assert result.returncode == 0, result.stderr
    responses = [json.loads(line.lstrip("\ufeff")) for line in result.stdout.splitlines() if line.strip()]
    assert all(r["jsonrpc"] == "2.0" for r in responses), "Unexpected stdout output"
    return responses

initialize = request(1, "initialize", {"protocolVersion": "2024-11-05", "capabilities": {}, "clientInfo": {"name": "smoke", "version": "1"}})
messages = [initialize, request(None, "notifications/initialized"), request(2, "tools/list"),
    request(3, "tools/call", {"name": "plc_read_tags", "arguments": {"targetId": "sim-siemens", "tags": ["目标压力"]}}),
    request(4, "tools/call", {"name": "plc_plan_write", "arguments": {"targetId": "sim-siemens", "changes": {"目标压力": "999999"}}}),
    request(None, "tools/call", {"name": "plc_list_targets", "arguments": {}}),
    request(5, "tools/call", {"name": "plc_engineering_validate", "arguments": {"schema": "project", "payload": json.dumps({"schemaVersion": "1.0", "projectId": "published-smoke", "name": "Published smoke"})}}),
    request(6, "tools/call", {"name": "plc_engineering_build", "arguments": {"payload": "{}"}})]
responses = exchange(messages)
assert [r["id"] for r in responses] == [1, 2, 3, 4, 5, 6], "Notification produced a response"
assert responses[0]["result"]["protocolVersion"] == "2024-11-05"
tool_names = {t["name"] for t in responses[1]["result"]["tools"]}
assert {"plc_list_targets", "plc_read_tags", "plc_doctor", "plc_lint_program", "plc_get_audit"} <= tool_names
assert {"plc_engineering_validate", "plc_engineering_render_ladder", "plc_engineering_run_tests", "plc_engineering_export", "plc_engineering_start_job"} <= tool_names
assert "plc_download_project" not in tool_names and "plc_force_io" not in tool_names
assert "plc_smart_validate" not in tool_names, "SMART worker must be explicitly configured"
assert responses[3]["result"]["isError"] is True, "Out-of-range value was accepted"
value = json.loads(responses[2]["result"]["content"][0]["text"])["values"][0]
assert value["value"] == 2.5 and value["quality"] == "simulated"
assert responses[4]["result"]["irValidated"] is True, "Published engineering schema validation failed"
assert responses[5]["result"]["status"] == "unsupported", "Default native build boundary changed"
assert responses[5]["result"]["vendorCompile"]["status"] == "not_run"

configured = exchange([initialize, request(None, "notifications/initialized"), request(2, "tools/list"),
    request(3, "tools/call", {"name": "plc_list_targets", "arguments": {}})],
    "--config", str(root / "profiles/readonly.example.json"))
names = {t["name"] for t in configured[1]["result"]["tools"]}
assert "plc_plan_write" not in names and "plc_apply_write" not in names
profiles = json.loads(configured[2]["result"]["content"][0]["text"])["targets"]
assert len(profiles) == 4 and all(not t["isSimulation"] for t in profiles)
print("PASS: Release stdio initialize, engineering schema/tools/native boundary, UTF-8 aliases, notifications, range rejection, read-only configuration (no device probes)")
