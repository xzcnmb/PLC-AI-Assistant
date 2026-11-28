using System.Text.Json;
using PlcMcp.Adapters;
using PlcMcp.Server.Governance;
using PlcMcp.Server.Mcp;

namespace PlcMcp.Tests;

public sealed class EngineeringWorkflowJobMcpTests
{
    private const string SimulationPayload = """
{"program":{"schemaVersion":"1.0","programId":"MAIN","networks":[{"id":"N001","nodes":[{"id":"railL","kind":"PowerRailLeft","ports":[{"id":"out","direction":"out"}]},{"id":"contact","kind":"NormallyOpenContact","variable":"Start","ports":[{"id":"in","direction":"in"},{"id":"out","direction":"out"}]},{"id":"coil","kind":"OutputCoil","variable":"Run","ports":[{"id":"in","direction":"in"},{"id":"out","direction":"out"}]},{"id":"railR","kind":"PowerRailRight","ports":[{"id":"in","direction":"in"}]}],"connections":[{"id":"w1","sourceNodeId":"railL","sourcePortId":"out","targetNodeId":"contact","targetPortId":"in"},{"id":"w2","sourceNodeId":"contact","sourcePortId":"out","targetNodeId":"coil","targetPortId":"in"},{"id":"w3","sourceNodeId":"coil","sourcePortId":"out","targetNodeId":"railR","targetPortId":"in"}]}]},"scenario":{"schemaVersion":"1.0","scenarioId":"job-pass","cycleMs":10,"durationMs":10,"initialValues":{"Start":true},"assertions":[{"atMs":0,"variable":"Run","operator":"Equals","expected":true}]},"variables":[{"symbol":"Start","dataType":"Bool","direction":"Input"},{"symbol":"Run","dataType":"Bool","direction":"Output"}]}
""";

    [Fact]
    public async Task JobTools_ForwardsLevelZeroAndPersistsDeadlineAndHashes()
    {
        string root = CreateTempRoot();
        McpToolRouter? router = null;
        try
        {
            router = new McpToolRouter(DefaultPlcComposition.Create(), new ServerGovernanceServices(root));
            await using var server = new TestServer(router);
            const string project = """{"schemaVersion":"1.0","projectId":"level0-job","name":"Level 0 Job"}""";
            await server.CallAsync("plc_engineering_create_project", new { payload = project });
            string payload = "{\"project\":" + project + ",\"program\":{\"schemaVersion\":\"1.0\",\"programId\":\"MAIN\",\"networks\":[]}}";

            JsonElement accepted = await server.CallAsync("plc_engineering_start_job", new
            {
                workflowKind = "run_tests",
                projectId = "level0-job",
                payload,
                level = 0,
                timeoutMs = 10000
            });
            Assert.Equal("accepted", accepted.GetProperty("status").GetString());
            string jobId = accepted.GetProperty("job").GetProperty("jobId").GetString()!;
            JsonElement completed = await WaitForStatusAsync(server, jobId, "succeeded");
            Assert.Equal("validated", completed.GetProperty("result").GetProperty("status").GetString());
            Assert.Equal(0, completed.GetProperty("result").GetProperty("level").GetInt32());
            Assert.Equal(0, completed.GetProperty("result").GetProperty("result").GetProperty("scanCount").GetInt32());
            JsonElement job = completed.GetProperty("job");
            Assert.Equal(10000, job.GetProperty("timeoutMs").GetInt32());
            Assert.Equal(64, job.GetProperty("sourceHash").GetString()!.Length);
            Assert.Equal(completed.GetProperty("responseSha256").GetString(), job.GetProperty("resultHash").GetString());

            JsonElement invalid = await server.CallAsync("plc_engineering_start_job", new
            {
                workflowKind = "run_tests", projectId = "level0-job", payload, timeoutMs = 0
            });
            Assert.True(invalid.GetProperty("isError").GetBoolean());
            Assert.Contains("timeoutMs", GetErrorMessage(invalid));
        }
        finally
        {
            if (router is not null) await router.DisposeAsync();
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public async Task JobTools_ExposeSchema_StartAndReturnHashValidatedResult()
    {
        string root = CreateTempRoot();
        McpToolRouter? router = null;
        try
        {
            var governance = new ServerGovernanceServices(root);
            router = new McpToolRouter(DefaultPlcComposition.Create(), governance);
            Assert.Contains(router.ToolDescriptors, descriptor => descriptor.Name == "plc_engineering_start_job");
            Assert.Contains(router.ToolDescriptors, descriptor => descriptor.Name == "plc_engineering_get_job_status");
            Assert.Contains(router.ToolDescriptors, descriptor => descriptor.Name == "plc_engineering_cancel_job");

            await using var server = new TestServer(router);
            JsonElement created = await server.CallAsync("plc_engineering_create_project", new
            {
                payload = "{\"schemaVersion\":\"1.0\",\"projectId\":\"job-project\",\"name\":\"Job Project\"}"
            });
            Assert.Equal("draft", created.GetProperty("status").GetString());

            JsonElement accepted = await server.CallAsync("plc_engineering_start_job", new
            {
                workflowKind = "run_tests",
                projectId = "job-project",
                payload = SimulationPayload
            });
            Assert.Equal("accepted", accepted.GetProperty("status").GetString());
            string jobId = accepted.GetProperty("job").GetProperty("jobId").GetString()!;

            JsonElement completed = await WaitForStatusAsync(server, jobId, "succeeded");
            Assert.Equal("succeeded", completed.GetProperty("status").GetString());
            Assert.True(completed.GetProperty("job").GetProperty("events").GetArrayLength() >= 3);
            Assert.Equal(100, completed.GetProperty("job").GetProperty("progressPercent").GetInt32());
            Assert.Equal(JsonValueKind.Object, completed.GetProperty("result").ValueKind);
            Assert.Equal(64, completed.GetProperty("responseSha256").GetString()!.Length);
        }
        finally
        {
            if (router is not null) await router.DisposeAsync();
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public async Task JobTools_RejectUnknownArgumentsAndMissingProjects()
    {
        string root = CreateTempRoot();
        McpToolRouter? router = null;
        try
        {
            router = new McpToolRouter(DefaultPlcComposition.Create(), new ServerGovernanceServices(root));
            await using var server = new TestServer(router);

            JsonElement missingProject = await server.CallAsync("plc_engineering_start_job", new
            {
                workflowKind = "run_tests",
                projectId = "missing",
                payload = SimulationPayload
            });
            Assert.True(missingProject.GetProperty("isError").GetBoolean());
            Assert.Contains("Project 'missing'", GetErrorMessage(missingProject));

            JsonElement unknown = await server.CallAsync("plc_engineering_start_job", new
            {
                workflowKind = "run_tests",
                projectId = "missing",
                payload = SimulationPayload,
                typo = true
            });
            Assert.True(unknown.GetProperty("isError").GetBoolean());
            Assert.Contains("Unknown job start argument", GetErrorMessage(unknown));
        }
        finally
        {
            if (router is not null) await router.DisposeAsync();
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public async Task JobTools_StatusAndCancelHandleUnknownAndTerminalJobs()
    {
        string root = CreateTempRoot();
        McpToolRouter? router = null;
        try
        {
            router = new McpToolRouter(DefaultPlcComposition.Create(), new ServerGovernanceServices(root));
            await using var server = new TestServer(router);
            JsonElement unknown = await server.CallAsync("plc_engineering_get_job_status", new { jobId = "engjob_00000000000000000000000000000000" });
            Assert.Equal("not_found", unknown.GetProperty("status").GetString());

            JsonElement cancelled = await server.CallAsync("plc_engineering_cancel_job", new { jobId = "engjob_00000000000000000000000000000000" });
            Assert.Equal("not_found", cancelled.GetProperty("status").GetString());
        }
        finally
        {
            if (router is not null) await router.DisposeAsync();
            DeleteTempRoot(root);
        }
    }

    private static async Task<JsonElement> WaitForStatusAsync(TestServer server, string jobId, string status)
    {
        for (int i = 0; i < 100; i++)
        {
            JsonElement response = await server.CallAsync("plc_engineering_get_job_status", new { jobId });
            if (response.GetProperty("status").GetString() == status)
                return response;
            await Task.Delay(20);
        }

        throw new TimeoutException($"Job '{jobId}' did not reach '{status}'.");
    }

    private sealed class TestServer : IAsyncDisposable
    {
        private readonly McpServer _server;

        public TestServer(McpToolRouter router) => _server = new(router);

        public async Task<JsonElement> CallAsync(string tool, object arguments)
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
            await _server.ProcessLineAsync(request, output, error);
            using JsonDocument document = JsonDocument.Parse(output.ToString());
            return document.RootElement.GetProperty("result").Clone();
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static string CreateTempRoot()
    {
        string root = Path.Combine(Path.GetTempPath(), "plcmcp_job_mcp_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    private static void DeleteTempRoot(string root)
    {
        if (Directory.Exists(root))
            Directory.Delete(root, recursive: true);
    }

    private static string GetErrorMessage(JsonElement response)
    {
        JsonElement error = response.GetProperty("error");
        return error.ValueKind == JsonValueKind.String
            ? error.GetString()!
            : error.GetProperty("message").GetString()!;
    }
}
