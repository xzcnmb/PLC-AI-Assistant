using System.Text.Json;
using PlcMcp.Adapters;
using PlcMcp.Contracts.Models;
using PlcMcp.Engineering.Domain;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Testing.Scenarios;
using PlcMcp.Server.Governance;
using PlcMcp.Server.Mcp;

namespace PlcMcp.Tests;

public sealed class EngineeringArtifactInputMcpTests
{
    [Fact]
    public async Task Reference_executes_complete_large_program_and_reports_the_exact_stored_sources()
    {
        await using var harness = new Harness();
        var fixture = harness.Seed(large: true);
        Assert.True(EngineeringJson.Serialize(fixture.Program).Length > 131_072);
        string payload = Reference(fixture);
        Assert.True(payload.Length < 4096);

        JsonElement response = await harness.RunAsync(new { payload });

        Assert.Equal("passed", response.GetProperty("status").GetString());
        Assert.True(response.GetProperty("result").GetProperty("passed").GetBoolean());
        Assert.Equal(2, response.GetProperty("result").GetProperty("scanCount").GetInt32());
        JsonElement values = response.GetProperty("result").GetProperty("finalValues");
        Assert.True(values.GetProperty("Run").GetBoolean());
        Assert.True(values.GetProperty("Tail").GetBoolean());
        JsonElement source = response.GetProperty("source");
        Assert.Equal("artifact_reference", source.GetProperty("kind").GetString());
        Assert.Equal(fixture.Project.ProjectId, source.GetProperty("projectId").GetString());
        Assert.Equal(fixture.Artifact.ArtifactId, source.GetProperty("programArtifactId").GetString());
        Assert.Equal(fixture.ProjectArtifact.Sha256, source.GetProperty("projectSha256").GetString());
        Assert.Equal(fixture.Artifact.Sha256, source.GetProperty("programArtifactSha256").GetString());
        Assert.False(source.GetProperty("isVendorNative").GetBoolean());
        Assert.Equal("complete_program", source.GetProperty("validatedScope").GetString());
        Assert.Equal(15, response.GetProperty("validation").GetProperty("rules").GetArrayLength());
        Assert.Equal("not_run", response.GetProperty("vendorCompile").GetProperty("status").GetString());
        Assert.False(response.GetProperty("isVendorBehaviorEquivalent").GetBoolean());
    }

    [Fact]
    public async Task The_same_large_program_inline_still_exceeds_the_unchanged_client_payload_budget()
    {
        await using var harness = new Harness();
        var fixture = harness.Seed(large: true);
        string payload = EngineeringJson.Serialize(new { program = fixture.Program, scenario = Scenario(), variables = fixture.Project.Variables });
        Assert.True(payload.Length > 131_072);

        JsonElement response = await harness.RunAsync(new { payload });

        // Workflow validation returns diagnostics inside a successful MCP tool response.
        Assert.False(response.GetProperty("isError").GetBoolean());
        Assert.Equal("invalid", response.GetProperty("status").GetString());
        AssertCode(response, "E_WORKFLOW_PAYLOAD_SIZE");
        Assert.False(response.TryGetProperty("result", out _));
        Assert.Equal("not_run", response.GetProperty("vendorCompile").GetProperty("status").GetString());
        Assert.Equal(2, harness.Governance.EngineeringProjects.GetArtifacts(fixture.Project.ProjectId).Count);
    }

    [Fact]
    public async Task Level_zero_loads_the_complete_artifact_without_a_scenario_or_scans()
    {
        await using var harness = new Harness();
        var fixture = harness.Seed(large: true);
        string payload = EngineeringJson.Serialize(new
        {
            projectId = fixture.Project.ProjectId, programArtifactId = fixture.Artifact.ArtifactId,
            testedRequirementIds = new[] { "R1" }
        });

        JsonElement response = await harness.RunAsync(new { payload, level = 0 });

        Assert.Equal("validated", response.GetProperty("status").GetString());
        Assert.Equal(0, response.GetProperty("result").GetProperty("scanCount").GetInt32());
        Assert.Equal("MAIN", response.GetProperty("result").GetProperty("programId").GetString());
        Assert.Equal(15, response.GetProperty("validation").GetProperty("rules").GetArrayLength());
        Assert.Equal("complete_program", response.GetProperty("source").GetProperty("validatedScope").GetString());
    }

    [Fact]
    public async Task Reference_defaults_result_and_report_persistence_to_its_source_project()
    {
        await using var harness = new Harness();
        var fixture = harness.Seed();

        JsonElement response = await harness.RunAsync(new
        {
            payload = Reference(fixture), persistResult = true, persistReport = true, reportFormat = "json"
        });

        Assert.Equal("passed", response.GetProperty("status").GetString());
        Assert.Equal("persisted", response.GetProperty("simulationResultPersistence").GetProperty("status").GetString());
        Assert.Equal("persisted", response.GetProperty("simulationReport").GetProperty("persistenceStatus").GetString());
        Assert.Equal(15, response.GetProperty("validation").GetProperty("rules").GetArrayLength());
        var artifacts = harness.Governance.EngineeringProjects.GetArtifacts(fixture.Project.ProjectId);
        Assert.Equal(4, artifacts.Count);
        Assert.Contains(artifacts, artifact => artifact.Kind == "simulation-result-json");
        Assert.Contains(artifacts, artifact => artifact.Kind == "simulation-report-json");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_different_top_level_project_cannot_run_or_receive_referenced_results(bool persistResult)
    {
        await using var harness = new Harness();
        var fixture = harness.Seed();
        var other = harness.Seed(id: "other-project");

        JsonElement response = await harness.RunAsync(new
        {
            payload = Reference(fixture), projectId = other.Project.ProjectId, persistResult
        });

        Assert.Equal("invalid", response.GetProperty("status").GetString());
        AssertCode(response, "E_SIM_PROJECT_MISMATCH");
        Assert.Equal(2, harness.Governance.EngineeringProjects.GetArtifacts(other.Project.ProjectId).Count);
        Assert.Equal(2, harness.Governance.EngineeringProjects.GetArtifacts(fixture.Project.ProjectId).Count);
    }

    [Theory]
    [InlineData("program")]
    [InlineData("project")]
    [InlineData("variables")]
    public async Task Reference_rejects_every_inline_override_even_when_null(string field)
    {
        await using var harness = new Harness();
        var fixture = harness.Seed();
        var envelope = new Dictionary<string, object?>
        {
            ["projectId"] = fixture.Project.ProjectId, ["programArtifactId"] = fixture.Artifact.ArtifactId,
            ["scenario"] = Scenario(), [field] = null
        };
        JsonElement response = await harness.RunAsync(new { payload = JsonSerializer.Serialize(envelope) });
        AssertCode(response, "E_SIM_INPUT_MODE");
    }

    [Theory]
    [InlineData("{\"projectId\":\"\"}", "E_PROJECT_ID_REQUIRED")]
    [InlineData("{\"programArtifactId\":\"x\"}", "E_PROJECT_ID_REQUIRED")]
    [InlineData("{\"projectId\":\"p\"}", "E_ARTIFACT_ID_INVALID")]
    [InlineData("{\"projectId\":\"p\",\"programArtifactId\":\"x\",\"unexpected\":true}", "E_WORKFLOW_JSON")]
    public async Task Reference_envelope_is_required_bounded_and_strict(string payload, string expectedCode)
    {
        await using var harness = new Harness();
        JsonElement response = await harness.RunAsync(new { payload });
        Assert.Equal("invalid", response.GetProperty("status").GetString());
        AssertCode(response, expectedCode);
    }

    [Fact]
    public async Task Level_one_reference_still_requires_a_scenario()
    {
        await using var harness = new Harness();
        var fixture = harness.Seed();
        string payload = EngineeringJson.Serialize(new { projectId = fixture.Project.ProjectId, programArtifactId = fixture.Artifact.ArtifactId });
        JsonElement response = await harness.RunAsync(new { payload });
        AssertCode(response, "E_SIM_SCENARIO_REQUIRED");
    }

    [Fact]
    public async Task A_structured_text_artifact_cannot_be_used_as_ladder_ir()
    {
        await using var harness = new Harness();
        var fixture = harness.Seed();
        StoredEngineeringArtifact st = harness.Governance.EngineeringProjects.SaveGeneratedArtifact(fixture.Project, "st", "PROGRAM MAIN\nEND_PROGRAM");
        JsonElement response = await harness.RunAsync(new { payload = Reference(fixture, artifactId: st.ArtifactId) });
        AssertCode(response, "E_ARTIFACT_KIND");
    }

    [Fact]
    public async Task An_artifact_is_resolved_only_inside_its_declared_project()
    {
        await using var harness = new Harness();
        var fixture = harness.Seed();
        EngineeringProject other = Project("empty-other");
        harness.Governance.EngineeringProjects.SaveProject(other);
        string payload = EngineeringJson.Serialize(new { projectId = other.ProjectId, programArtifactId = fixture.Artifact.ArtifactId, scenario = Scenario() });
        JsonElement response = await harness.RunAsync(new { payload });
        AssertCode(response, "E_ARTIFACT_NOT_FOUND");
    }

    [Fact]
    public async Task Traversal_cannot_be_used_as_an_artifact_id()
    {
        await using var harness = new Harness();
        var fixture = harness.Seed();
        JsonElement response = await harness.RunAsync(new { payload = Reference(fixture, artifactId: "../project.json") });
        AssertCode(response, "E_ARTIFACT_ID_INVALID");
    }

    [Fact]
    public async Task Tampering_with_stored_ladder_is_reported_as_a_structured_store_error()
    {
        await using var harness = new Harness();
        var fixture = harness.Seed();
        File.AppendAllText(harness.ArtifactPath(fixture.Artifact), " ");
        JsonElement response = await harness.RunAsync(new { payload = Reference(fixture) });
        Assert.Equal("invalid", response.GetProperty("status").GetString());
        AssertCode(response, "E_ARTIFACT_CORRUPT");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task Invalid_stored_schema_is_diagnosed_before_deserialization_or_any_scan(int level)
    {
        await using var harness = new Harness();
        var fixture = harness.Seed();
        const string invalidIr = """
            {"schemaVersion":"1.0","programId":"INVALID","networks":[{"id":"N1","nodes":[{"id":"missing-kind"}],"connections":[]}]}
            """;
        StoredEngineeringArtifact invalid = harness.Governance.EngineeringProjects.SaveGeneratedArtifact(fixture.Project, "ladder", invalidIr);
        JsonElement response = await harness.RunAsync(new { payload = Reference(fixture, artifactId: invalid.ArtifactId), level });

        Assert.Equal(level == 0 ? "invalid" : "failed", response.GetProperty("status").GetString());
        Assert.Equal(0, response.GetProperty("result").GetProperty("scanCount").GetInt32());
        Assert.Contains(response.GetProperty("result").GetProperty("diagnostics").EnumerateArray(), diagnostic =>
            diagnostic.GetProperty("code").GetString()!.StartsWith("E_SCHEMA_", StringComparison.Ordinal)
            && diagnostic.GetProperty("path").GetString()!.Contains("program", StringComparison.Ordinal));
        Assert.Equal("INVALID", response.GetProperty("result").GetProperty("programId").GetString());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task An_undeclared_variable_after_large_padding_blocks_the_complete_program(int level)
    {
        await using var harness = new Harness();
        var fixture = harness.Seed(large: true, tailInput: "UndeclaredTailInput");
        Assert.True(EngineeringJson.Serialize(fixture.Program).Length > 131_072);

        JsonElement response = await harness.RunAsync(new { payload = Reference(fixture), level });

        Assert.Equal(level == 0 ? "invalid" : "failed", response.GetProperty("status").GetString());
        Assert.Equal(0, response.GetProperty("result").GetProperty("scanCount").GetInt32());
        Assert.Contains(response.GetProperty("result").GetProperty("diagnostics").EnumerateArray(), diagnostic =>
            diagnostic.GetProperty("code").GetString() == "E_UNKNOWN_VARIABLE"
            && diagnostic.GetProperty("path").GetString()!.Contains("N2", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Artifact_reference_preserves_the_simulator_scan_budget()
    {
        await using var harness = new Harness();
        var fixture = harness.Seed();
        var scenario = new VerificationScenario { ScenarioId = "budget", CycleMs = 10, DurationMs = 10, MaxScans = 1 };
        JsonElement response = await harness.RunAsync(new { payload = Reference(fixture, scenario) });
        Assert.Equal("failed", response.GetProperty("status").GetString());
        Assert.Equal(0, response.GetProperty("result").GetProperty("scanCount").GetInt32());
        Assert.Contains(response.GetProperty("result").GetProperty("diagnostics").EnumerateArray(), diagnostic =>
            diagnostic.GetProperty("code").GetString() == "E_SIM_SCAN_BUDGET");
    }

    [Fact]
    public async Task Existing_small_inline_requests_continue_to_execute()
    {
        await using var harness = new Harness();
        EngineeringProject project = Project("inline-only");
        string payload = EngineeringJson.Serialize(new { program = Program(), scenario = Scenario(), variables = project.Variables });
        JsonElement response = await harness.RunAsync(new { payload });
        Assert.Equal("passed", response.GetProperty("status").GetString());
        Assert.True(response.GetProperty("result").GetProperty("finalValues").GetProperty("Tail").GetBoolean());
        Assert.Equal(JsonValueKind.Null, response.GetProperty("source").ValueKind);
    }

    private static string Reference(Fixture fixture, VerificationScenario? scenario = null, string? artifactId = null)
        => EngineeringJson.Serialize(new
        {
            projectId = fixture.Project.ProjectId, programArtifactId = artifactId ?? fixture.Artifact.ArtifactId,
            scenario = scenario ?? Scenario(), testedRequirementIds = new[] { "R1" }
        });

    private static VerificationScenario Scenario() => new()
    {
        ScenarioId = "complete-tail", CycleMs = 10, DurationMs = 10,
        InitialValues = new Dictionary<string, bool> { ["Enable"] = true },
        Assertions =
        [
            new ScenarioAssertion { AtMs = 0, Variable = "Run", Expected = true },
            new ScenarioAssertion { AtMs = 0, Variable = "Tail", Expected = true }
        ]
    };

    private static EngineeringProject Project(string id) => new()
    {
        ProjectId = id, Name = "Artifact simulation input", TaskCycleMs = 10,
        Requirements = [new EngineeringRequirement { Id = "R1", Title = "Enable outputs", SourceText = "Enable drives Run and Tail.", Description = "Both outputs follow Enable.", ExpectedBehavior = "Run and Tail follow Enable." }],
        Variables =
        [
            new EngineeringVariable { Symbol = "Enable", DataType = PlcDataType.Bool, Direction = EngineeringVariableDirection.Input, SourceRequirementIds = ["R1"] },
            new EngineeringVariable { Symbol = "Run", DataType = PlcDataType.Bool, Direction = EngineeringVariableDirection.Output, SourceRequirementIds = ["R1"] },
            new EngineeringVariable { Symbol = "Tail", DataType = PlcDataType.Bool, Direction = EngineeringVariableDirection.Output, SourceRequirementIds = ["R1"] }
        ]
    };

    private static LadderProgram Program(bool large = false, string tailInput = "Enable")
    {
        LadderNetwork first = Network("N1", "Enable", "Run");
        if (large)
        {
            first = new LadderNetwork
            {
                Id = first.Id, Connections = first.Connections,
                Nodes = first.Nodes.Concat(Enumerable.Range(0, 96).Select(index => new LadderNode
                {
                    Id = "padding_" + index, Kind = LadderElementKind.RungComment,
                    Comment = new string('x', 2048), SourceRequirementIds = ["R1"]
                })).ToArray()
            };
        }
        return new LadderProgram { ProgramId = "MAIN", Networks = [first, Network("N2", tailInput, "Tail")] };
    }

    private static LadderNetwork Network(string id, string input, string output) => new()
    {
        Id = id,
        Nodes =
        [
            new LadderNode { Id = "left", Kind = LadderElementKind.PowerRailLeft, SourceRequirementIds = ["R1"] },
            new LadderNode { Id = "contact", Kind = LadderElementKind.NormallyOpenContact, Variable = input, SourceRequirementIds = ["R1"] },
            new LadderNode { Id = "coil", Kind = LadderElementKind.OutputCoil, Variable = output, SourceRequirementIds = ["R1"] },
            new LadderNode { Id = "right", Kind = LadderElementKind.PowerRailRight, SourceRequirementIds = ["R1"] }
        ],
        Connections =
        [
            new LadderConnection("c1", "left", "out", "contact", "in"),
            new LadderConnection("c2", "contact", "out", "coil", "in"),
            new LadderConnection("c3", "coil", "out", "right", "in")
        ]
    };

    private static void AssertCode(JsonElement response, string code)
        => Assert.Contains(response.GetProperty("diagnostics").EnumerateArray(), diagnostic => diagnostic.GetProperty("code").GetString() == code);

    private sealed record Fixture(EngineeringProject Project, LadderProgram Program, StoredEngineeringArtifact ProjectArtifact, StoredEngineeringArtifact Artifact);

    private sealed class Harness : IAsyncDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "plcmcp_artifact_input_" + Guid.NewGuid().ToString("N"));
        private readonly McpToolRouter _router;
        private readonly McpServer _server;
        public ServerGovernanceServices Governance { get; }

        public Harness()
        {
            Governance = new ServerGovernanceServices(_root);
            _router = new McpToolRouter(DefaultPlcComposition.Create(), Governance);
            _server = new McpServer(_router);
        }

        public Fixture Seed(bool large = false, string id = "artifact-input", string tailInput = "Enable")
        {
            EngineeringProject project = Project(id);
            LadderProgram program = Program(large, tailInput);
            StoredEngineeringArtifact projectArtifact = Governance.EngineeringProjects.SaveProject(project).Artifact;
            StoredEngineeringArtifact artifact = Governance.EngineeringProjects.SaveGeneratedArtifact(project, "ladder", EngineeringJson.Serialize(program));
            return new Fixture(project, program, projectArtifact, artifact);
        }

        public string ArtifactPath(StoredEngineeringArtifact artifact) => Path.Combine(_root, "engineering-projects", artifact.RelativePath);

        public async Task<JsonElement> RunAsync(object arguments)
        {
            using var output = new StringWriter();
            using var error = new StringWriter();
            string request = JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0", id = 1, method = "tools/call",
                @params = new { name = "plc_engineering_run_tests", arguments }
            });
            await _server.ProcessLineAsync(request, output, error);
            using JsonDocument document = JsonDocument.Parse(output.ToString());
            return document.RootElement.GetProperty("result").Clone();
        }

        public async ValueTask DisposeAsync()
        {
            await _router.DisposeAsync();
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
    }
}
