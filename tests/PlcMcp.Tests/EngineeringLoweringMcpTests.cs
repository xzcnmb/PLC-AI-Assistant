using System.Text.Json;
using PlcMcp.Adapters;
using PlcMcp.Contracts.Models;
using PlcMcp.Engineering.Domain;
using PlcMcp.Engineering.Generation;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Server.Governance;
using PlcMcp.Server.Mcp;

namespace PlcMcp.Tests;

public sealed class EngineeringLoweringMcpTests
{
    [Theory]
    [InlineData("plc_engineering_generate_ladder")]
    [InlineData("plc_engineering_generate_st")]
    public async Task Lowering_returns_expanded_model_scope_and_typed_timer_without_claiming_native_generation(string tool)
    {
        await using var harness = new Harness();
        EngineeringProject project = Project();
        JsonElement response = await harness.CallAsync(tool, new { payload = Payload(project) });

        Assert.Equal("generated", response.GetProperty("status").GetString());
        Assert.Equal("lowering", response.GetProperty("generationMode").GetString());
        Assert.Equal("M1", response.GetProperty("compiledMachineId").GetString());
        Assert.False(response.GetProperty("persisted").GetBoolean());
        Assert.False(response.GetProperty("isVendorNativeArtifact").GetBoolean());
        Assert.Equal("not_run", response.GetProperty("vendorCompile").GetProperty("status").GetString());
        Assert.Equal(project.ProjectId, response.GetProperty("sourceProjectId").GetString());
        Assert.Equal(64, response.GetProperty("sourceProjectSha256").GetString()!.Length);
        Assert.Equal(1, response.GetProperty("uncompiledObjectCount").GetInt32());
        Assert.Contains("device:Motor", response.GetProperty("uncompiledObjectIds").EnumerateArray().Select(value => value.GetString()));
        Assert.Contains(response.GetProperty("diagnostics").EnumerateArray(), value => value.GetProperty("code").GetString() == "LOWER_PARTIAL_SCOPE");

        EngineeringProject expanded = EngineeringJson.Deserialize<EngineeringProject>(response.GetProperty("expandedProject").GetRawText())!;
        Assert.Equal(project.ProjectId, expanded.ProjectId);
        Assert.True(expanded.Variables.Count > project.Variables.Count);
        foreach (JsonProperty state in response.GetProperty("stateVariables").EnumerateObject())
            Assert.Contains(expanded.Variables, variable => variable.Symbol == state.Value.GetString());
        if (tool.EndsWith("ladder", StringComparison.Ordinal))
        {
            LadderProgram ladder = EngineeringJson.Deserialize<LadderProgram>(response.GetProperty("ladder").GetRawText())!;
            Assert.True(LadderValidator.Validate(ladder, expanded.Variables).Passed);
            Assert.False(LadderValidator.Validate(ladder, project.Variables).Passed); // generated memory is required
            Assert.Contains(ladder.Networks.SelectMany(network => network.Nodes), node => node.Kind == LadderElementKind.TimerOn);
        }
        else
        {
            Assert.Contains(" : TON", response.GetProperty("source").GetString(), StringComparison.Ordinal);
            Assert.Contains("T#20ms", response.GetProperty("source").GetString(), StringComparison.Ordinal);
        }
        Assert.Empty(harness.Governance.EngineeringProjects.GetArtifacts(project.ProjectId));
    }

    [Theory]
    [InlineData("neither")]
    [InlineData("both")]
    [InlineData("unknown-envelope")]
    [InlineData("unknown-lowering")]
    [InlineData("unknown-project")]
    public async Task Generation_modes_are_exclusive_and_unknown_payload_members_remain_rejected(string shape)
    {
        await using var harness = new Harness();
        EngineeringProject project = Project();
        var payload = new Dictionary<string, object?> { ["project"] = project };
        if (shape != "neither")
            payload["lowering"] = Lowering();
        if (shape == "both")
            payload["request"] = LegacyRequest();
        if (shape == "unknown-envelope")
            payload["unrecognized"] = true;
        if (shape == "unknown-lowering")
            payload["lowering"] = new { machineId = "M1", programId = "MAIN", sourceRequirementIds = new[] { "REQ-1" }, invented = true };
        if (shape == "unknown-project")
            payload["project"] = new { schemaVersion = "1.0", projectId = "source", name = "Source", invented = true };

        foreach (string tool in new[] { "plc_engineering_generate_ladder", "plc_engineering_generate_st" })
        {
            JsonElement response = await harness.CallAsync(tool, new { payload = EngineeringJson.Serialize(payload), persistArtifact = true });
            Assert.Equal("invalid", response.GetProperty("status").GetString());
            string expected = shape is "neither" or "both" ? "E_GENERATION_MODE" : "E_WORKFLOW_JSON";
            Assert.Contains(response.GetProperty("diagnostics").EnumerateArray(), value => value.GetProperty("code").GetString() == expected);
        }
        Assert.Empty(harness.Governance.EngineeringProjects.GetArtifacts(project.ProjectId));
    }

    [Theory]
    [InlineData("plc_engineering_generate_ladder")]
    [InlineData("plc_engineering_generate_st")]
    public async Task Legacy_request_generation_retains_its_response_contract(string tool)
    {
        await using var harness = new Harness();
        JsonElement response = await harness.CallAsync(tool, new
        {
            payload = EngineeringJson.Serialize(new { project = Project(), request = LegacyRequest() })
        });
        Assert.Equal("generated", response.GetProperty("status").GetString());
        Assert.False(response.GetProperty("persisted").GetBoolean());
        Assert.False(response.TryGetProperty("generationMode", out _));
        Assert.False(response.TryGetProperty("expandedProject", out _));
        Assert.Equal("not_run", response.GetProperty("vendorCompile").GetProperty("status").GetString());
    }

    [Fact]
    public async Task Persisted_lowering_creates_one_immutable_revision_for_LD_and_ST_and_keeps_source_unchanged()
    {
        await using var harness = new Harness();
        EngineeringProject source = Project(new string('P', EngineeringProjectArtifactStore.MaxProjectIdChars));
        JsonElement created = await harness.CallAsync("plc_engineering_create_project", new { payload = EngineeringJson.Serialize(source) });
        Assert.True(created.GetProperty("workspacePersisted").GetBoolean());
        string originalHash = created.GetProperty("projectSha256").GetString()!;

        JsonElement ladderResponse = await harness.CallAsync("plc_engineering_generate_ladder", new { payload = Payload(source), persistArtifact = true });
        Assert.Equal("generated", ladderResponse.GetProperty("status").GetString());
        Assert.True(ladderResponse.GetProperty("persisted").GetBoolean());
        Assert.Equal(originalHash, ladderResponse.GetProperty("sourceProjectSha256").GetString());
        EngineeringProject expanded = EngineeringJson.Deserialize<EngineeringProject>(ladderResponse.GetProperty("expandedProject").GetRawText())!;
        string revisionId = expanded.ProjectId;
        Assert.NotEqual(source.ProjectId, revisionId);
        Assert.Equal(EngineeringProjectArtifactStore.MaxProjectIdChars, revisionId.Length);
        Assert.Contains("-lowered-", revisionId, StringComparison.Ordinal);
        Assert.Equal(source.ProjectId, expanded.VendorExtensions["plcmcp.loweredSourceProjectId"]);
        Assert.Equal(originalHash, expanded.VendorExtensions["plcmcp.loweredSourceProjectSha256"]);

        JsonElement stResponse = await harness.CallAsync("plc_engineering_generate_st", new { payload = Payload(source), persistArtifact = true });
        JsonElement repeated = await harness.CallAsync("plc_engineering_generate_ladder", new { payload = Payload(source), persistArtifact = true });
        Assert.Equal("generated", stResponse.GetProperty("status").GetString());
        Assert.Equal(revisionId, stResponse.GetProperty("expandedProject").GetProperty("projectId").GetString());
        Assert.Equal(ladderResponse.GetProperty("expandedProjectArtifact").GetRawText(), stResponse.GetProperty("expandedProjectArtifact").GetRawText());
        Assert.Equal(ladderResponse.GetProperty("artifact").GetRawText(), repeated.GetProperty("artifact").GetRawText());

        StoredEngineeringArtifact original = Assert.Single(harness.Governance.EngineeringProjects.GetArtifacts(source.ProjectId));
        Assert.Equal(originalHash, original.Sha256);
        IReadOnlyList<StoredEngineeringArtifact> artifacts = harness.Governance.EngineeringProjects.GetArtifacts(revisionId);
        Assert.Equal(3, artifacts.Count);
        StoredEngineeringArtifact revisionArtifact = Assert.Single(artifacts, artifact => artifact.Kind == "engineering-project-json");
        StoredEngineeringArtifact generated = Assert.Single(artifacts, artifact => artifact.Kind == "ladder-ir-json");
        EngineeringProject storedExpanded = EngineeringJson.Deserialize<EngineeringProject>(harness.ReadArtifact(revisionArtifact))!;
        LadderProgram storedLadder = EngineeringJson.Deserialize<LadderProgram>(harness.ReadArtifact(generated))!;
        Assert.Equal(revisionId, storedExpanded.ProjectId);
        Assert.True(LadderValidator.Validate(storedLadder, storedExpanded.Variables).Passed);
        Assert.Equal(EngineeringJson.Serialize(expanded), EngineeringJson.Serialize(storedExpanded));
    }

    [Theory]
    [InlineData("plc_engineering_generate_ladder")]
    [InlineData("plc_engineering_generate_st")]
    public async Task Unsupported_lowering_never_publishes_partial_project_or_generated_artifacts(string tool)
    {
        await using var harness = new Harness();
        EngineeringProject unsupported = Project(powerLossPolicy: "Resume previous state");
        await harness.CallAsync("plc_engineering_create_project", new { payload = EngineeringJson.Serialize(unsupported) });
        string[] before = harness.ProjectFiles();

        JsonElement response = await harness.CallAsync(tool, new { payload = Payload(unsupported), persistArtifact = true });
        Assert.Equal("not_generated", response.GetProperty("status").GetString());
        Assert.False(response.GetProperty("persisted").GetBoolean());
        Assert.Equal(JsonValueKind.Null, response.GetProperty("expandedProject").ValueKind);
        Assert.Contains(response.GetProperty("diagnostics").EnumerateArray(), value => value.GetProperty("code").GetString() == "LOWER_POWER_LOSS_POLICY_UNSUPPORTED");
        Assert.Equal(before, harness.ProjectFiles());
        Assert.Single(harness.Governance.EngineeringProjects.GetArtifacts(unsupported.ProjectId));
    }

    [Fact]
    public async Task Derived_revision_cannot_bypass_an_immutable_source_project_conflict()
    {
        await using var harness = new Harness();
        EngineeringProject original = Project();
        await harness.CallAsync("plc_engineering_create_project", new { payload = EngineeringJson.Serialize(original) });
        string[] before = harness.ProjectFiles();
        EngineeringProject changed = Project(powerLossPolicy: null); // same identifier, different canonical model
        JsonElement response = await harness.CallAsync("plc_engineering_generate_ladder", new { payload = Payload(changed), persistArtifact = true });
        Assert.Equal("conflict", response.GetProperty("status").GetString());
        Assert.Contains(response.GetProperty("diagnostics").EnumerateArray(), value => value.GetProperty("code").GetString() == "E_PROJECT_CONFLICT");
        Assert.Equal(before, harness.ProjectFiles());
    }

    [Fact]
    public async Task Durable_generation_job_reuses_lowering_and_persists_the_expanded_revision()
    {
        await using var harness = new Harness();
        EngineeringProject project = Project();
        await harness.CallAsync("plc_engineering_create_project", new { payload = EngineeringJson.Serialize(project) });
        JsonElement accepted = await harness.CallAsync("plc_engineering_start_job", new
        {
            workflowKind = "generate_ladder", projectId = project.ProjectId, payload = Payload(project), persistArtifact = true, timeoutMs = 20000
        });
        Assert.Equal("accepted", accepted.GetProperty("status").GetString());
        string jobId = accepted.GetProperty("job").GetProperty("jobId").GetString()!;
        JsonElement completed = await harness.WaitForCompletionAsync(jobId);
        Assert.Equal("succeeded", completed.GetProperty("status").GetString());
        Assert.Equal(completed.GetProperty("responseSha256").GetString(), completed.GetProperty("job").GetProperty("resultHash").GetString());
        JsonElement result = completed.GetProperty("result");
        Assert.Equal("generated", result.GetProperty("status").GetString());
        Assert.Equal("lowering", result.GetProperty("generationMode").GetString());
        Assert.True(result.GetProperty("persisted").GetBoolean());
        Assert.Equal("not_run", result.GetProperty("vendorCompile").GetProperty("status").GetString());
        string revisionId = result.GetProperty("expandedProject").GetProperty("projectId").GetString()!;
        Assert.NotEqual(project.ProjectId, revisionId);
        Assert.Equal(2, harness.Governance.EngineeringProjects.GetArtifacts(revisionId).Count);
        Assert.Single(harness.Governance.EngineeringProjects.GetArtifacts(project.ProjectId));
    }

    private static string Payload(EngineeringProject project) => EngineeringJson.Serialize(new { project, lowering = Lowering() });
    private static StateMachineLoweringRequest Lowering() => new("M1", "MAIN", ["REQ-1"], "test");
    private static DeterministicGenerationRequest LegacyRequest() => new("MAIN",
        [new LogicRungSpecification("R1", "Start motor", "Start", "Run", LadderElementKind.OutputCoil, ["REQ-1"])]);

    private static EngineeringProject Project(string id = "lowering-source", string? powerLossPolicy = "cold_start_idle") => new()
    {
        ProjectId = id, Name = "MCP lowering source", TaskCycleMs = 10,
        Requirements = [new EngineeringRequirement { Id = "REQ-1", Title = "Motor start and timeout", SourceText = "Start motor.", ExpectedBehavior = "Start motor; reject missing feedback after 20ms." }],
        Variables =
        [
            new EngineeringVariable { Symbol = "Start", DataType = PlcDataType.Bool, Direction = EngineeringVariableDirection.Input },
            new EngineeringVariable { Symbol = "Feedback", DataType = PlcDataType.Bool, Direction = EngineeringVariableDirection.Input },
            new EngineeringVariable { Symbol = "Reset", DataType = PlcDataType.Bool, Direction = EngineeringVariableDirection.Input },
            new EngineeringVariable { Symbol = "Run", DataType = PlcDataType.Bool, Direction = EngineeringVariableDirection.Output }
        ],
        Devices = [new EngineeringDevice { Id = "Motor", Name = "Motor", CommandVariables = ["Run"], FeedbackVariables = ["Feedback"], TimeoutMs = 20 }],
        StateMachines =
        [
            new StateMachine
            {
                Id = "M1", Name = "Motor controller", InitialStateId = "Idle", PowerLossPolicy = powerLossPolicy,
                States =
                [
                    new StateDefinition { Id = "Idle", Name = "Idle", EntryActions = ["Run := FALSE"] },
                    new StateDefinition { Id = "Starting", Name = "Starting", DuringActions = ["Run := TRUE"] },
                    new StateDefinition { Id = "Running", Name = "Running", DuringActions = ["Run := TRUE"] },
                    new StateDefinition { Id = "Fault", Name = "Fault", DuringActions = ["Run := FALSE"], IsFault = true }
                ],
                Transitions =
                [
                    new StateTransition { Id = "start", FromStateId = "Idle", ToStateId = "Starting", Condition = "Start", Priority = 1 },
                    new StateTransition { Id = "ready", FromStateId = "Starting", ToStateId = "Running", Condition = "Feedback", Priority = 1 },
                    new StateTransition { Id = "timeout", FromStateId = "Starting", ToStateId = "Fault", Condition = "NOT Feedback", TimeoutMs = 20, Priority = 2 },
                    new StateTransition { Id = "reset", FromStateId = "Fault", ToStateId = "Idle", Condition = "Reset AND NOT Start", Priority = 1 }
                ]
            }
        ]
    };

    private sealed class Harness : IAsyncDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "plcmcp_lowering_mcp_" + Guid.NewGuid().ToString("N"));
        private readonly McpToolRouter _router;
        private readonly McpServer _server;
        public ServerGovernanceServices Governance { get; }

        public Harness()
        {
            Governance = new ServerGovernanceServices(_root);
            _router = new McpToolRouter(DefaultPlcComposition.Create(), Governance);
            _server = new McpServer(_router);
        }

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

        public async Task<JsonElement> WaitForCompletionAsync(string jobId)
        {
            for (int attempt = 0; attempt < 400; attempt++)
            {
                JsonElement response = await CallAsync("plc_engineering_get_job_status", new { jobId });
                if (response.GetProperty("status").GetString() is "succeeded" or "failed" or "cancelled" or "timed_out")
                    return response;
                await Task.Delay(25);
            }
            throw new TimeoutException("Lowering job did not complete within the test deadline.");
        }

        public string ReadArtifact(StoredEngineeringArtifact artifact) => File.ReadAllText(Path.Combine(_root, "engineering-projects", artifact.RelativePath));
        public string[] ProjectFiles() => Directory.GetFiles(Path.Combine(_root, "engineering-projects"), "*", SearchOption.AllDirectories).OrderBy(value => value, StringComparer.Ordinal).ToArray();

        public async ValueTask DisposeAsync()
        {
            await _router.DisposeAsync();
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
    }
}
