using System.Text.Json;
using PlcMcp.Adapters;
using PlcMcp.Contracts.Models;
using PlcMcp.Engineering.Domain;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Server.Governance;
using PlcMcp.Server.Mcp;

namespace PlcMcp.Tests;

public sealed class EngineeringArtifactPreviewMcpTests
{
    [Fact]
    public async Task Reference_PaginatesAProgramLargerThanInlineLimit_AndPreservesCompleteSourceHashes()
    {
        using var fixture = new Fixture();
        LadderProgram program = Program(35, commentLength: 1800);
        string content = EngineeringJson.Serialize(program);
        Assert.True(content.Length > 65_536);
        StoredEngineeringArtifact stored = fixture.Store.SaveGeneratedArtifact(fixture.Project, "ladder", content);
        StoredEngineeringArtifact project = Assert.Single(fixture.Store.GetArtifacts("preview-project"), artifact => artifact.Kind == "engineering-project-json");
        var covered = new List<string>();
        for (int offset = 0; offset < 35; offset += 10)
        {
            JsonElement result = await fixture.Preview(new { projectId = "preview-project", programArtifactId = stored.ArtifactId, networkOffset = offset });
            Assert.False(result.GetProperty("isError").GetBoolean());
            Assert.True(result.GetProperty("irValidated").GetBoolean());
            JsonElement page = result.GetProperty("page");
            Assert.Equal(35, page.GetProperty("totalNetworks").GetInt32());
            Assert.Equal(offset, page.GetProperty("offset").GetInt32());
            Assert.Equal(Math.Min(10, 35 - offset), page.GetProperty("count").GetInt32());
            Assert.Equal(offset + 10 < 35, page.GetProperty("hasMore").GetBoolean());
            Assert.Equal(stored.Sha256, page.GetProperty("sourceArtifactSha256").GetString());
            JsonElement source = result.GetProperty("source");
            Assert.Equal("artifact_reference", source.GetProperty("kind").GetString());
            Assert.Equal("complete_program", source.GetProperty("validatedScope").GetString());
            Assert.Equal(project.Sha256, source.GetProperty("projectSha256").GetString());
            Assert.Equal(stored.Sha256, source.GetProperty("programArtifactSha256").GetString());
            Assert.False(source.GetProperty("isVendorNative").GetBoolean());
            Assert.Equal("generated", result.GetProperty("svgPreview").GetProperty("status").GetString());
            covered.AddRange(result.GetProperty("svgPreview").GetProperty("networkIds").EnumerateArray().Select(value => value.GetString()!));
        }
        Assert.Equal(program.Networks.Select(network => network.Id), covered);

        JsonElement inline = await fixture.Call(new { schema = "ladder", payload = content });
        Assert.Contains(inline.GetProperty("diagnostics").EnumerateArray(), diagnostic => diagnostic.GetProperty("code").GetString() == "E_PAYLOAD_SIZE");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reference_PersistsUsingItsProjectAndNeverClaimsNativeCompilation(bool serializedReference)
    {
        using var fixture = new Fixture();
        StoredEngineeringArtifact stored = fixture.Save(Program(2));
        object reference = new { projectId = "preview-project", programArtifactId = stored.ArtifactId };
        JsonElement result = await fixture.Preview(serializedReference ? JsonSerializer.Serialize(reference) : reference, persist: true);
        Assert.False(result.GetProperty("isError").GetBoolean());
        JsonElement preview = result.GetProperty("svgPreview");
        Assert.Equal("persisted", preview.GetProperty("persistenceStatus").GetString());
        Assert.True(preview.GetProperty("persisted").GetBoolean());
        Assert.True(preview.GetProperty("isComplete").GetBoolean());
        Assert.Equal(4096, preview.GetProperty("viewportWidth").GetInt32());
        Assert.False(preview.GetProperty("isTruncated").GetBoolean());
        Assert.False(preview.GetProperty("textTruncated").GetBoolean());
        Assert.False(preview.GetProperty("isVendorNative").GetBoolean());
        Assert.Equal("simulation-preview-svg", preview.GetProperty("artifact").GetProperty("kind").GetString());
        Assert.Equal("not_run", result.GetProperty("vendorCompile").GetProperty("status").GetString());
    }

    [Theory]
    [InlineData(-1, 10)]
    [InlineData(2, 10)]
    [InlineData(3, 10)]
    [InlineData(0, 0)]
    [InlineData(0, 21)]
    [InlineData(0, int.MaxValue)]
    public async Task Reference_RejectsOutOfRangePages(int offset, int limit)
    {
        using var fixture = new Fixture();
        StoredEngineeringArtifact stored = fixture.Save(Program(2));
        JsonElement result = await fixture.Preview(new { projectId = "preview-project", programArtifactId = stored.ArtifactId, networkOffset = offset, networkLimit = limit });
        Assert.False(result.GetProperty("irValidated").GetBoolean());
        Assert.Equal("not_generated", result.GetProperty("svgPreview").GetProperty("status").GetString());
        Assert.Contains(result.GetProperty("diagnostics").EnumerateArray(), diagnostic => diagnostic.GetProperty("code").GetString() == "E_PREVIEW_PAGE_RANGE");
    }

    [Fact]
    public async Task Reference_ValidatesUnknownVariablesOutsideTheSelectedPage()
    {
        using var fixture = new Fixture();
        LadderProgram complete = Program(2);
        var invalid = new LadderProgram
        {
            ProgramId = complete.ProgramId,
            Networks = [complete.Networks[0], new LadderNetwork
            {
                Id = "off-page-invalid", Nodes = [new LadderNode { Id = "bad", Kind = LadderElementKind.OutputCoil, Variable = "Undeclared" }]
            }]
        };
        StoredEngineeringArtifact stored = fixture.Save(invalid);
        JsonElement result = await fixture.Preview(new { projectId = "preview-project", programArtifactId = stored.ArtifactId, networkLimit = 1 });
        Assert.False(result.GetProperty("irValidated").GetBoolean());
        Assert.Equal(JsonValueKind.Null, result.GetProperty("svgPreview").GetProperty("svg").ValueKind);
        Assert.Contains(result.GetProperty("diagnostics").EnumerateArray(), diagnostic => diagnostic.GetProperty("code").GetString() == "E_UNKNOWN_VARIABLE");
        Assert.Equal("complete_program", result.GetProperty("source").GetProperty("validatedScope").GetString());
    }

    [Fact]
    public async Task Reference_ValidatesSchemaOutsideTheSelectedPage()
    {
        using var fixture = new Fixture();
        string json = EngineeringJson.Serialize(Program(2)).Replace("\"id\": \"N001\",", "\"id\": \"N001\", \"unexpected\":true,", StringComparison.Ordinal);
        Assert.Contains("\"unexpected\"", json);
        StoredEngineeringArtifact stored = fixture.Store.SaveGeneratedArtifact(fixture.Project, "ladder", json);
        JsonElement result = await fixture.Preview(new { projectId = "preview-project", programArtifactId = stored.ArtifactId, networkLimit = 1 });
        Assert.False(result.GetProperty("irValidated").GetBoolean());
        Assert.Contains(result.GetProperty("diagnostics").EnumerateArray(), diagnostic => diagnostic.GetProperty("code").GetString() == "E_SCHEMA_INVALID");
    }

    [Fact]
    public async Task Reference_RejectsWrongArtifactKindAndContentTampering()
    {
        using var fixture = new Fixture();
        StoredEngineeringArtifact text = fixture.Store.SaveGeneratedArtifact(fixture.Project, "st", "PROGRAM MAIN\nEND_PROGRAM");
        JsonElement wrongKind = await fixture.Preview(new { projectId = "preview-project", programArtifactId = text.ArtifactId });
        Assert.False(wrongKind.GetProperty("irValidated").GetBoolean());
        Assert.Equal("not_generated", wrongKind.GetProperty("svgPreview").GetProperty("status").GetString());

        StoredEngineeringArtifact stored = fixture.Save(Program(1));
        File.AppendAllText(Path.Combine(fixture.StoreRoot, stored.RelativePath.Replace('/', Path.DirectorySeparatorChar)), " ");
        JsonElement tampered = await fixture.Preview(new { projectId = "preview-project", programArtifactId = stored.ArtifactId });
        Assert.False(tampered.GetProperty("irValidated").GetBoolean());
        Assert.Contains(tampered.GetProperty("diagnostics").EnumerateArray(), diagnostic => diagnostic.GetProperty("code").GetString() == "E_ARTIFACT_CORRUPT");
    }

    [Fact]
    public async Task Reference_RejectsMixedSourcesTraversalAndMismatchedPersistenceProject()
    {
        using var fixture = new Fixture();
        StoredEngineeringArtifact stored = fixture.Save(Program(1));
        JsonElement mixed = await fixture.Preview(new { projectId = "preview-project", programArtifactId = stored.ArtifactId, networks = Array.Empty<object>() });
        Assert.True(mixed.GetProperty("isError").GetBoolean());
        JsonElement path = await fixture.Preview(new { projectId = "preview-project", programArtifactId = "../project.json" });
        Assert.False(path.GetProperty("irValidated").GetBoolean());
        Assert.Equal("not_generated", path.GetProperty("svgPreview").GetProperty("status").GetString());
        JsonElement mismatch = await fixture.Call(new
        {
            schema = "ladder", payload = new { projectId = "preview-project", programArtifactId = stored.ArtifactId },
            persistPreview = true, projectId = "another-project"
        });
        Assert.False(mismatch.GetProperty("irValidated").GetBoolean());
        Assert.Contains(mismatch.GetProperty("diagnostics").EnumerateArray(), diagnostic => diagnostic.GetProperty("code").GetString() == "E_ARTIFACT_PROJECT_MISMATCH");
        Assert.Single(fixture.Store.GetArtifacts("preview-project"), artifact => artifact.Kind == "ladder-ir-json");
        Assert.DoesNotContain(fixture.Store.GetArtifacts("preview-project"), artifact => artifact.Kind == "simulation-preview-svg");
    }

    [Theory]
    [InlineData(512, false)]
    [InlineData(4096, false)]
    [InlineData(8192, true)]
    public async Task Reference_ViewportIsExplicitAndReportsGeometryTruncation(int viewportWidth, bool complete)
    {
        using var fixture = new Fixture();
        var nodes = new List<LadderNode>();
        var edges = new List<LadderConnection>();
        for (int index = 0; index < 40; index++)
        {
            nodes.Add(new LadderNode
            {
                Id = "x" + index, Kind = index == 39 ? LadderElementKind.OutputCoil : LadderElementKind.NormallyOpenContact,
                Variable = index == 39 ? "Run000" : "Ready", Ports = [new("in"), new("out", "out")]
            });
            if (index > 0) edges.Add(new("c" + index, "x" + (index - 1), "out", "x" + index, "in"));
        }
        StoredEngineeringArtifact stored = fixture.Save(new LadderProgram
        {
            ProgramId = "MAIN", Networks = [new LadderNetwork { Id = "wide", Nodes = nodes, Connections = edges }]
        });
        JsonElement result = await fixture.Preview(new { projectId = "preview-project", programArtifactId = stored.ArtifactId, viewportWidth });
        Assert.True(result.GetProperty("irValidated").GetBoolean());
        JsonElement preview = result.GetProperty("svgPreview");
        Assert.Equal(viewportWidth, preview.GetProperty("viewportWidth").GetInt32());
        Assert.Equal(complete, preview.GetProperty("isComplete").GetBoolean());
        if (complete)
        {
            Assert.DoesNotContain(preview.GetProperty("diagnostics").EnumerateArray(), diagnostic => diagnostic.GetProperty("code").GetString() is "LAY001" or "LAY008");
            Assert.Contains("data-omitted-node-count=\"0\"", preview.GetProperty("svg").GetString());
        }
        else
        {
            Assert.True(preview.GetProperty("isTruncated").GetBoolean());
            Assert.Contains(preview.GetProperty("diagnostics").EnumerateArray(), diagnostic => diagnostic.GetProperty("code").GetString() is "LAY001" or "LAY008");
        }
    }

    [Theory]
    [InlineData(511)]
    [InlineData(8193)]
    [InlineData(int.MinValue)]
    [InlineData(int.MaxValue)]
    public async Task Reference_RejectsViewportOutsideTheExplicitHardRange(int viewportWidth)
    {
        using var fixture = new Fixture();
        StoredEngineeringArtifact stored = fixture.Save(Program(1));
        JsonElement result = await fixture.Preview(new { projectId = "preview-project", programArtifactId = stored.ArtifactId, viewportWidth });
        Assert.False(result.GetProperty("irValidated").GetBoolean());
        Assert.Contains(result.GetProperty("diagnostics").EnumerateArray(), diagnostic => diagnostic.GetProperty("code").GetString() == "E_PREVIEW_VIEWPORT_RANGE");
        Assert.Equal(JsonValueKind.Null, result.GetProperty("svgPreview").GetProperty("svg").ValueKind);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("1")]
    [InlineData("true")]
    public async Task Preview_NonObjectJsonProducesStructuredRootDiagnostic(string json)
    {
        using var fixture = new Fixture();
        JsonElement result = await fixture.Call(new { schema = "ladder", payload = json });
        Assert.False(result.GetProperty("isError").GetBoolean());
        Assert.False(result.GetProperty("irValidated").GetBoolean());
        Assert.Contains(result.GetProperty("diagnostics").EnumerateArray(), diagnostic => diagnostic.GetProperty("code").GetString() == "E_JSON_ROOT");
    }

    [Fact]
    public async Task Reference_TextShorteningDoesNotHideItsDiagnosticOrImplyMissingGeometry()
    {
        using var fixture = new Fixture(longReadySymbol: true);
        LadderNetwork network = Assert.Single(Program(1).Networks);
        var program = new LadderProgram
        {
            ProgramId = "MAIN", Networks = [new LadderNetwork
            {
                Id = network.Id, Title = network.Title, Connections = network.Connections,
                Nodes = network.Nodes.Select(node => node.Kind == LadderElementKind.NormallyOpenContact
                    ? new LadderNode { Id = node.Id, Kind = node.Kind, Variable = fixture.ReadySymbol, Ports = node.Ports }
                    : node).ToArray()
            }]
        };
        StoredEngineeringArtifact stored = fixture.Save(program);
        JsonElement result = await fixture.Preview(new { projectId = "preview-project", programArtifactId = stored.ArtifactId, viewportWidth = 8192 });
        JsonElement preview = result.GetProperty("svgPreview");
        Assert.True(preview.GetProperty("isComplete").GetBoolean());
        Assert.True(preview.GetProperty("textTruncated").GetBoolean());
        Assert.True(preview.GetProperty("isTruncated").GetBoolean());
        Assert.Contains(preview.GetProperty("diagnostics").EnumerateArray(), diagnostic => diagnostic.GetProperty("code").GetString() == "LAY004");
        Assert.Contains(fixture.ReadySymbol, preview.GetProperty("svg").GetString());
    }

    [Fact]
    public async Task Reference_ObjectPayloadDoesNotBypassTheTransportSizeLimit()
    {
        using var fixture = new Fixture();
        JsonElement result = await fixture.Preview(new { projectId = new string('x', 65_537), programArtifactId = "irrelevant" });
        Assert.False(result.GetProperty("irValidated").GetBoolean());
        Assert.Contains(result.GetProperty("diagnostics").EnumerateArray(), diagnostic => diagnostic.GetProperty("code").GetString() == "E_PAYLOAD_SIZE");
    }

    private static LadderProgram Program(int count, int commentLength = 0) => new()
    {
        ProgramId = "MAIN",
        Networks = Enumerable.Range(0, count).Select(index =>
        {
            string id = "N" + index.ToString("D3", System.Globalization.CultureInfo.InvariantCulture);
            return new LadderNetwork
            {
                Id = id, Title = id, Comment = commentLength > 0 ? new string('c', commentLength) : null,
                Nodes =
                [
                    new LadderNode { Id = id + "_left", Kind = LadderElementKind.PowerRailLeft, Ports = [new("out", "out")] },
                    new LadderNode { Id = id + "_contact", Kind = LadderElementKind.NormallyOpenContact, Variable = "Ready", Ports = [new("in"), new("out", "out")] },
                    new LadderNode { Id = id + "_coil", Kind = LadderElementKind.OutputCoil, Variable = "Run" + index.ToString("D3", System.Globalization.CultureInfo.InvariantCulture), Ports = [new("in"), new("out", "out")] },
                    new LadderNode { Id = id + "_right", Kind = LadderElementKind.PowerRailRight, Ports = [new("in")] }
                ],
                Connections =
                [new(id + "_c1", id + "_left", "out", id + "_contact", "in"),
                    new(id + "_c2", id + "_contact", "out", id + "_coil", "in"),
                    new(id + "_c3", id + "_coil", "out", id + "_right", "in")]
            };
        }).ToArray()
    };

    private sealed class Fixture : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "plcmcp-artifact-preview-" + Guid.NewGuid().ToString("N"));
        public string StoreRoot => Path.Combine(Root, "engineering-projects");
        public EngineeringProjectArtifactStore Store { get; }
        public EngineeringProject Project { get; }
        public string ReadySymbol { get; }
        private McpServer Server { get; }

        public Fixture(bool longReadySymbol = false)
        {
            var governance = new ServerGovernanceServices(Root);
            Store = governance.EngineeringProjects;
            ReadySymbol = longReadySymbol ? "CONVEYOR_2_OVERLOAD_FEEDBACK_DIGITAL_INPUT_WORD_WITH_LONG_IEC_VARIABLE_REQUIRING_TRUNCATION" : "Ready";
            Project = new EngineeringProject
            {
                ProjectId = "preview-project", Name = "Preview project",
                Variables = new[] { new EngineeringVariable { Symbol = "Ready", DataType = PlcDataType.Bool, Direction = EngineeringVariableDirection.Input } }
                    .Concat(longReadySymbol ? new[] { new EngineeringVariable { Symbol = ReadySymbol, DataType = PlcDataType.Bool, Direction = EngineeringVariableDirection.Input } } : Array.Empty<EngineeringVariable>())
                    .Concat(Enumerable.Range(0, 40).Select(index => new EngineeringVariable
                    {
                        Symbol = "Run" + index.ToString("D3", System.Globalization.CultureInfo.InvariantCulture),
                        DataType = PlcDataType.Bool, Direction = EngineeringVariableDirection.Output
                    })).ToArray()
            };
            Store.SaveProject(Project);
            Server = new McpServer(new McpToolRouter(DefaultPlcComposition.Create(), governance));
        }

        public StoredEngineeringArtifact Save(LadderProgram program) => Store.SaveGeneratedArtifact(Project, "ladder", EngineeringJson.Serialize(program));
        public Task<JsonElement> Preview(object reference, bool persist = false) => Call(new { schema = "ladder", payload = reference, persistPreview = persist });
        public async Task<JsonElement> Call(object arguments)
        {
            using var output = new StringWriter();
            using var error = new StringWriter();
            string request = JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 1, method = "tools/call", @params = new { name = "plc_engineering_render_ladder", arguments } });
            await Server.ProcessLineAsync(request, output, error);
            using var response = JsonDocument.Parse(output.ToString());
            return response.RootElement.GetProperty("result").Clone();
        }
        public void Dispose() { if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true); }
    }
}
