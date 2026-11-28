using System.Text.Json;
using System.Reflection;
using PlcMcp.Adapters;
using PlcMcp.Engineering.Domain;
using PlcMcp.Server.Governance;
using PlcMcp.Server.Mcp;

namespace PlcMcp.Tests;

public sealed class EngineeringArtifactJobBoundaryTests
{
    private static readonly Func<EngineeringWorkflowJobExecutionContext, CancellationToken, EngineeringProjectArtifactStore, Task<string>> Replay =
        typeof(McpToolRouter).Assembly.GetType("PlcMcp.Server.Mcp.EngineeringWorkflowJobMcpHandlers", throwOnError: true)!
            .GetMethod("ExecuteOperationAsync", BindingFlags.Public | BindingFlags.Static)!
            .CreateDelegate<Func<EngineeringWorkflowJobExecutionContext, CancellationToken, EngineeringProjectArtifactStore, Task<string>>>();

    [Fact]
    public async Task JobReferenceWithoutPersistence_CannotUseDifferentProject()
    {
        string root = Path.Combine(Path.GetTempPath(), "plcmcp-artifact-job-" + Guid.NewGuid().ToString("N"));
        try
        {
            var services = new ServerGovernanceServices(root);
            services.EngineeringProjects.SaveProject(new EngineeringProject { ProjectId = "source", Name = "Source" });
            services.EngineeringProjects.SaveProject(new EngineeringProject { ProjectId = "other", Name = "Other" });
            await using var router = new McpToolRouter(DefaultPlcComposition.Create(), services);
            await using var server = new TestServer(router);
            JsonElement result = await server.CallAsync("plc_engineering_start_job", new
            {
                workflowKind = "run_tests", projectId = "source", level = 0,
                payload = JsonSerializer.Serialize(new { projectId = "other", programArtifactId = "generated-ladder-" + new string('0', 64) })
            });
            Assert.True(result.GetProperty("isError").GetBoolean());
            Assert.Contains("referenced projectId must match", result.GetRawText(), StringComparison.OrdinalIgnoreCase);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task JobReferenceWithoutPersistence_RetainsSourceBinding()
    {
        string root = Path.Combine(Path.GetTempPath(), "plcmcp-artifact-context-" + Guid.NewGuid().ToString("N"));
        try
        {
            var services = new ServerGovernanceServices(root);
            var project = new EngineeringProject { ProjectId = "source", Name = "Source" };
            services.EngineeringProjects.SaveProject(project);
            StoredEngineeringArtifact program = services.EngineeringProjects.SaveGeneratedArtifact(project, "ladder",
                "{\"schemaVersion\":\"1.0\",\"programId\":\"Main\",\"networks\":[]}");
            await using var router = new McpToolRouter(DefaultPlcComposition.Create(), services);
            await using var server = new TestServer(router);
            JsonElement accepted = await server.CallAsync("plc_engineering_start_job", new
            {
                workflowKind = "run_tests", projectId = "source", level = 0,
                payload = JsonSerializer.Serialize(new { projectId = "source", programArtifactId = program.ArtifactId })
            });
            string jobId = accepted.GetProperty("job").GetProperty("jobId").GetString()!;
            JsonElement completed = default;
            for (int i = 0; i < 200; i++)
            {
                completed = await server.CallAsync("plc_engineering_get_job_status", new { jobId });
                if (completed.GetProperty("status").GetString() is "succeeded" or "failed") break;
                await Task.Delay(20);
            }
            Assert.Equal("succeeded", completed.GetProperty("status").GetString());
            JsonElement source = completed.GetProperty("result").GetProperty("source");
            Assert.Equal("source", source.GetProperty("projectId").GetString());
            Assert.Equal(program.Sha256, source.GetProperty("programArtifactSha256").GetString());
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData("run_tests", "{\"secret-source\":", "E_JOB_PAYLOAD_JSON")]
    [InlineData("generate_ladder", "{\"secret-source\":", "E_JOB_PAYLOAD_JSON")]
    [InlineData("generate_st", "{\"secret-source\":", "E_JOB_PAYLOAD_JSON")]
    [InlineData("run_tests", "[]", "E_JOB_PAYLOAD_SCHEMA")]
    [InlineData("generate_ladder", "null", "E_JOB_PAYLOAD_SCHEMA")]
    [InlineData("run_tests", "{\"projectId\":\"other\"}", "E_JOB_PROJECT_MISMATCH")]
    [InlineData("run_tests", "{\"projectId\":\"source\"}", "E_JOB_REFERENCE")]
    [InlineData("run_tests", "{\"programArtifactId\":\"generated-ladder-example\"}", "E_JOB_PROJECT_MISMATCH")]
    [InlineData("run_tests", "{\"projectId\":\"source\",\"programArtifactId\":null}", "E_JOB_REFERENCE")]
    [InlineData("run_tests", "{\"projectId\":\"source\",\"programArtifactId\":123}", "E_JOB_REFERENCE")]
    [InlineData("run_tests", "{\"projectId\":\"source\",\"programArtifactId\":\"../project.json\"}", "E_JOB_REFERENCE")]
    [InlineData("run_tests", "{\"projectId\":\"source\",\"programArtifactId\":\"generated-ladder-example\",\"program\":null}", "E_JOB_REFERENCE")]
    [InlineData("run_tests", "{\"projectId\":\"other\",\"projectId\":\"source\",\"programArtifactId\":\"generated-ladder-example\"}", "E_JOB_REFERENCE")]
    public async Task Invalid_payload_fails_before_enqueue_and_again_during_stored_request_replay(string workflowKind, string payload, string code)
    {
        string root = Path.Combine(Path.GetTempPath(), "plcmcp-job-boundary-input-" + Guid.NewGuid().ToString("N"));
        try
        {
            var services = new ServerGovernanceServices(root);
            var project = new EngineeringProject { ProjectId = "source", Name = "Source" };
            services.EngineeringProjects.SaveProject(project);
            await using var router = new McpToolRouter(DefaultPlcComposition.Create(), services);
            await using var server = new TestServer(router);
            object request = new { workflowKind, projectId = "source", payload, level = workflowKind == "run_tests" ? (int?)0 : null };
            // Generation requests must not acquire an unrelated level argument.
            if (workflowKind != "run_tests") request = new { workflowKind, projectId = "source", payload };

            JsonElement response = await server.CallAsync("plc_engineering_start_job", request);

            Assert.True(response.GetProperty("isError").GetBoolean());
            Assert.Equal("invalid", response.GetProperty("status").GetString());
            Assert.Contains(response.GetProperty("diagnostics").EnumerateArray(), diagnostic => diagnostic.GetProperty("code").GetString() == code);
            Assert.DoesNotContain("secret-source", response.GetRawText(), StringComparison.Ordinal);
            Assert.Empty(services.EngineeringWorkflowJobs.GetAllJobs());
            Assert.Single(services.EngineeringProjects.GetArtifacts(project.ProjectId));
            var context = new EngineeringWorkflowJobExecutionContext("replay", workflowKind, project.ProjectId,
                JsonSerializer.Serialize(request), (_, _) => { });
            EngineeringWorkflowJobStoreException error = await Assert.ThrowsAsync<EngineeringWorkflowJobStoreException>(
                () => Replay(context, CancellationToken.None, services.EngineeringProjects));
            Assert.Equal(code, error.Code);
            Assert.DoesNotContain("secret-source", error.Message, StringComparison.Ordinal);
            Assert.Single(services.EngineeringProjects.GetArtifacts(project.ProjectId));
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData("run_tests")]
    [InlineData("generate_ladder")]
    [InlineData("generate_st")]
    public async Task Json_nesting_over_64_has_the_same_structured_error_at_enqueue_and_replay(string workflowKind)
    {
        string root = Path.Combine(Path.GetTempPath(), "plcmcp-job-boundary-depth-" + Guid.NewGuid().ToString("N"));
        try
        {
            var services = new ServerGovernanceServices(root);
            services.EngineeringProjects.SaveProject(new EngineeringProject { ProjectId = "source", Name = "Source" });
            await using var router = new McpToolRouter(DefaultPlcComposition.Create(), services);
            await using var server = new TestServer(router);
            string payload = "{\"nested\":" + new string('[', 65) + "0" + new string(']', 65) + "}";
            object request = new { workflowKind, projectId = "source", payload };

            JsonElement response = await server.CallAsync("plc_engineering_start_job", request);

            Assert.True(response.GetProperty("isError").GetBoolean());
            Assert.Contains(response.GetProperty("diagnostics").EnumerateArray(), diagnostic => diagnostic.GetProperty("code").GetString() == "E_JOB_PAYLOAD_JSON");
            Assert.Empty(services.EngineeringWorkflowJobs.GetAllJobs());
            var context = new EngineeringWorkflowJobExecutionContext("replay", workflowKind, "source", JsonSerializer.Serialize(request), (_, _) => { });
            var error = await Assert.ThrowsAsync<EngineeringWorkflowJobStoreException>(() => Replay(context, CancellationToken.None, services.EngineeringProjects));
            Assert.Equal("E_JOB_PAYLOAD_JSON", error.Code);
            Assert.Equal("payload", error.Path);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Malformed_stored_outer_request_is_also_converted_to_a_stable_job_error()
    {
        string root = Path.Combine(Path.GetTempPath(), "plcmcp-job-boundary-replay-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new EngineeringProjectArtifactStore(root);
            var context = new EngineeringWorkflowJobExecutionContext("replay", "run_tests", "source", "{\"private-stored-input\":", (_, _) => { });
            var error = await Assert.ThrowsAsync<EngineeringWorkflowJobStoreException>(() => Replay(context, CancellationToken.None, store));
            Assert.Equal("E_JOB_PAYLOAD_JSON", error.Code);
            Assert.Equal("request", error.Path);
            Assert.DoesNotContain("private-stored-input", error.Message, StringComparison.Ordinal);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Legal_inline_level_zero_job_keeps_its_existing_contract_and_runs_successfully()
    {
        string root = Path.Combine(Path.GetTempPath(), "plcmcp-job-inline-level0-" + Guid.NewGuid().ToString("N"));
        try
        {
            var services = new ServerGovernanceServices(root);
            var project = new EngineeringProject { ProjectId = "source", Name = "Source" };
            services.EngineeringProjects.SaveProject(project);
            await using var router = new McpToolRouter(DefaultPlcComposition.Create(), services);
            await using var server = new TestServer(router);
            string payload = EngineeringJson.Serialize(new
            {
                project, program = new { schemaVersion = "1.0", programId = "MAIN", networks = Array.Empty<object>() }
            });
            JsonElement accepted = await server.CallAsync("plc_engineering_start_job", new
            {
                workflowKind = "run_tests", projectId = "source", payload, level = 0
            });
            Assert.False(accepted.GetProperty("isError").GetBoolean());
            Assert.Equal("accepted", accepted.GetProperty("status").GetString());
            string jobId = accepted.GetProperty("job").GetProperty("jobId").GetString()!;
            JsonElement completed = default;
            for (int attempt = 0; attempt < 200; attempt++)
            {
                completed = await server.CallAsync("plc_engineering_get_job_status", new { jobId });
                if (completed.GetProperty("status").GetString() is "succeeded" or "failed") break;
                await Task.Delay(20);
            }
            Assert.Equal("succeeded", completed.GetProperty("status").GetString());
            Assert.Equal("validated", completed.GetProperty("result").GetProperty("status").GetString());
            Assert.Equal(0, completed.GetProperty("result").GetProperty("result").GetProperty("scanCount").GetInt32());
            Assert.Single(services.EngineeringWorkflowJobs.GetAllJobs());
            Assert.Single(services.EngineeringProjects.GetArtifacts(project.ProjectId));
        }
        finally { Directory.Delete(root, true); }
    }

    private sealed class TestServer(McpToolRouter router) : IAsyncDisposable
    {
        private readonly McpServer _server = new(router);
        public async Task<JsonElement> CallAsync(string tool, object arguments)
        {
            using var output = new StringWriter();
            using var error = new StringWriter();
            string request = JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0", id = 1, method = "tools/call", @params = new { name = tool, arguments }
            });
            await _server.ProcessLineAsync(request, output, error);
            using JsonDocument document = JsonDocument.Parse(output.ToString());
            return document.RootElement.GetProperty("result").Clone();
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
