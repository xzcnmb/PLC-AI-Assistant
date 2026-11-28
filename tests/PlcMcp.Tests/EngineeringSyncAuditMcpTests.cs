using System.Text.Json;
using PlcMcp.Adapters;
using PlcMcp.Engineering.Domain;
using PlcMcp.Server.Governance;
using PlcMcp.Server.Mcp;

namespace PlcMcp.Tests;

public sealed class EngineeringSyncAuditMcpTests
{
    [Fact]
    public async Task Immutable_project_conflict_is_a_failed_audited_operation()
    {
        await using var harness = new Harness();
        await harness.Call("plc_engineering_create_project", new { payload = "{\"schemaVersion\":\"1.0\",\"projectId\":\"same\",\"name\":\"Original\"}" });
        var response = await harness.Call("plc_engineering_create_project", new { payload = "{\"schemaVersion\":\"1.0\",\"projectId\":\"same\",\"name\":\"Changed\"}" });
        Assert.Equal("conflict", response.GetProperty("status").GetString());
        await harness.AssertFailed("plc_engineering_create_project");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Invalid_preview_and_preview_persistence_failure_are_failed_audited_operations(bool persistenceFailure)
    {
        await using var harness = new Harness();
        object arguments = persistenceFailure
            ? new { schema = "ladder", payload = "{\"schemaVersion\":\"1.0\",\"programId\":\"MAIN\",\"networks\":[]}", persistPreview = true, projectId = "missing" }
            : new { schema = "ladder", payload = "{" };
        var response = await harness.Call("plc_engineering_render_ladder", arguments);
        if (persistenceFailure)
        {
            Assert.True(response.GetProperty("irValidated").GetBoolean());
            Assert.Equal("failed", response.GetProperty("svgPreview").GetProperty("persistenceStatus").GetString());
        }
        else Assert.False(response.GetProperty("irValidated").GetBoolean());
        await harness.AssertFailed("plc_engineering_render_ladder");
    }

    [Fact]
    public async Task Passed_simulation_with_failed_result_publication_is_a_failed_audited_operation()
    {
        await using var harness = new Harness();
        harness.FillArtifactBudget();
        var response = await harness.Call("plc_engineering_run_tests", new
        {
            payload = """
            {"program":{"schemaVersion":"1.0","programId":"MAIN","networks":[{"id":"N1","nodes":[{"id":"r","kind":"PowerRailLeft"},{"id":"c","kind":"OutputCoil","variable":"Run"}],"connections":[{"id":"w","sourceNodeId":"r","sourcePortId":"out","targetNodeId":"c","targetPortId":"in"}]}]},"scenario":{"schemaVersion":"1.0","scenarioId":"passed","cycleMs":10,"durationMs":10,"assertions":[{"atMs":0,"variable":"Run","expected":true}]},"variables":[{"symbol":"Run","dataType":"Bool","direction":"Output"}]}
            """,
            projectId = "full", persistResult = true
        });
        Assert.True(response.GetProperty("result").GetProperty("passed").GetBoolean());
        Assert.Contains(response.GetProperty("diagnostics").EnumerateArray(), d => d.GetProperty("severity").GetString()!.Equals("Error", StringComparison.OrdinalIgnoreCase));
        await harness.AssertFailed("plc_engineering_run_tests");
    }

    private sealed class Harness : IAsyncDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "plcmcp_sync_audit_" + Guid.NewGuid().ToString("N"));
        private readonly ServerGovernanceServices _governance;
        private readonly McpToolRouter _router;
        private readonly McpServer _server;
        public Harness()
        {
            _governance = new(_root);
            _router = new(DefaultPlcComposition.Create(), _governance);
            _server = new(_router);
        }
        public async Task<JsonElement> Call(string tool, object arguments)
        {
            using var output = new StringWriter();
            using var error = new StringWriter();
            await _server.ProcessLineAsync(JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0", id = 1, method = "tools/call", @params = new { name = tool, arguments }
            }), output, error);
            using var response = JsonDocument.Parse(output.ToString());
            return response.RootElement.GetProperty("result").Clone();
        }
        public async Task AssertFailed(string operation)
        {
            var records = await _governance.Audit.ReadAllAsync();
            Assert.Equal("engineering_operation_failed", records[^1].EventType);
            using var details = JsonDocument.Parse(records[^1].DetailsJson);
            Assert.Equal(operation, details.RootElement.GetProperty("operation").GetString());
            Assert.Equal(64, details.RootElement.GetProperty("outputSha256").GetString()!.Length);
            Assert.True((await _governance.Audit.VerifyChainAsync()).IsValid);
        }
        public void FillArtifactBudget()
        {
            _governance.EngineeringProjects.SaveProject(new EngineeringProject { ProjectId = "full", Name = "Full catalog" });
            for (int i = 0; i < EngineeringProjectArtifactStore.MaxStoredArtifactsPerProject - 1; i++)
                _governance.EngineeringProjects.SaveSimulationReport("full", "json", JsonSerializer.Serialize(new { i }));
        }
        public async ValueTask DisposeAsync()
        {
            await _router.DisposeAsync();
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
    }
}
