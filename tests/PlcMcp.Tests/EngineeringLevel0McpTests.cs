using System.Text.Json;
using PlcMcp.Adapters;
using PlcMcp.Server.Governance;
using PlcMcp.Server.Mcp;

namespace PlcMcp.Tests;

public sealed class EngineeringLevel0McpTests
{
    private static async Task<JsonElement> CallAsync(McpServer server, string tool, object arguments)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        string request = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 1,
            method = "tools/call",
            @params = new { name = tool, arguments }
        });
        await server.ProcessLineAsync(request, output, error);
        using var doc = JsonDocument.Parse(output.ToString());
        return doc.RootElement.GetProperty("result").Clone();
    }

    [Fact]
    public async Task LevelZero_ValidatesProjectAndLadderWithoutRequiringScenarioOrExecutingScans()
    {
        string root = Path.Combine(Path.GetTempPath(), "plcmcp_level0_" + Guid.NewGuid().ToString("N"));
        try
        {
            var server = new McpServer(new McpToolRouter(DefaultPlcComposition.Create(), new ServerGovernanceServices(root)));
            const string payload = """
                {"project":{"schemaVersion":"1.0","projectId":"level0-demo","name":"Level 0"},"program":{"schemaVersion":"1.0","programId":"MAIN","networks":[]}}
                """;

            JsonElement response = await CallAsync(server, "plc_engineering_run_tests", new { payload, level = 0 });

            Assert.False(response.GetProperty("isError").GetBoolean());
            Assert.Equal("validated", response.GetProperty("status").GetString());
            Assert.Equal("Experimental", response.GetProperty("capabilityStatus").GetString());
            Assert.Equal(0, response.GetProperty("level").GetInt32());
            JsonElement result = response.GetProperty("result");
            Assert.True(result.GetProperty("passed").GetBoolean());
            Assert.Equal(0, result.GetProperty("scanCount").GetInt32());
            Assert.Equal("MAIN", result.GetProperty("programId").GetString());
            Assert.Equal(64, result.GetProperty("programHash").GetString()!.Length);
            Assert.Equal("not_run", response.GetProperty("vendorCompile").GetProperty("status").GetString());
            Assert.True(response.GetProperty("validation").GetProperty("notEvaluatedRuleCount").GetInt32() > 0);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task LevelZero_RejectsUnsupportedLevels()
    {
        string root = Path.Combine(Path.GetTempPath(), "plcmcp_level0_level_" + Guid.NewGuid().ToString("N"));
        try
        {
            var server = new McpServer(new McpToolRouter(DefaultPlcComposition.Create(), new ServerGovernanceServices(root)));
            JsonElement response = await CallAsync(server, "plc_engineering_run_tests", new { payload = "{}", level = 2 });
            Assert.Equal("invalid", response.GetProperty("status").GetString());
            Assert.Contains(response.GetProperty("diagnostics").EnumerateArray(), diagnostic =>
                diagnostic.GetProperty("code").GetString() == "E_SIM_LEVEL_UNSUPPORTED");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task LevelZero_ReportsJsonSchemaPathsBeforeStrictModelDeserialization()
    {
        string root = Path.Combine(Path.GetTempPath(), "plcmcp_level0_schema_" + Guid.NewGuid().ToString("N"));
        try
        {
            var server = new McpServer(new McpToolRouter(DefaultPlcComposition.Create(), new ServerGovernanceServices(root)));
            const string payload = """
                {"project":{"schemaVersion":"1.0","projectId":"level0-demo","name":"Level 0","unexpected":true},"program":{"schemaVersion":"1.0","programId":"MAIN","networks":[]}}
                """;

            JsonElement response = await CallAsync(server, "plc_engineering_run_tests", new { payload, level = 0 });

            Assert.Equal("invalid", response.GetProperty("status").GetString());
            Assert.Contains(response.GetProperty("result").GetProperty("diagnostics").EnumerateArray(), diagnostic =>
                diagnostic.GetProperty("path").GetString()!.Contains("project", StringComparison.Ordinal)
                && diagnostic.GetProperty("code").GetString() == "E_SCHEMA_ADDITIONAL_PROPERTY");
            Assert.Equal(0, response.GetProperty("result").GetProperty("scanCount").GetInt32());
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }
}
