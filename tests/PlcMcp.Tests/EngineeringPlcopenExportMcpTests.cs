using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Xml.Linq;
using PlcMcp.Adapters;
using PlcMcp.Contracts.Models;
using PlcMcp.Engineering.Domain;
using PlcMcp.Engineering.Generation;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Plcopen;
using PlcMcp.Server.Governance;
using PlcMcp.Server.Mcp;

namespace PlcMcp.Tests;

public sealed class EngineeringPlcopenExportMcpTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Export_persists_real_xsd_validated_boolean_or_ton_ld_with_exact_source_evidence(bool includeTon)
    {
        await using var harness = new Harness();
        Fixture fixture = harness.Seed(includeTon);

        JsonElement response = await harness.ExportAsync(Request(fixture, pouName: "TEST_MAIN"));

        Assert.Equal("exported", response.GetProperty("status").GetString());
        Assert.Equal("plcopen_ld_xml", response.GetProperty("packageKind").GetString());
        Assert.True(response.GetProperty("schemaValidated").GetBoolean());
        Assert.Equal(PlcopenTc6Schema.SchemaSha256, response.GetProperty("schemaSha256").GetString());
        Assert.False(response.GetProperty("isVendorNativePackage").GetBoolean());
        Assert.False(response.GetProperty("isVendorNativeArtifact").GetBoolean());
        Assert.Equal("not_run", response.GetProperty("vendorImport").GetProperty("status").GetString());
        Assert.Equal("not_run", response.GetProperty("vendorCompile").GetProperty("status").GetString());
        Assert.True(response.GetProperty("requiresEngineerReview").GetBoolean());
        JsonElement source = response.GetProperty("source");
        Assert.Equal("artifact_reference", source.GetProperty("kind").GetString());
        Assert.Equal(fixture.Project.ProjectId, source.GetProperty("projectId").GetString());
        Assert.Equal(fixture.Ir.ArtifactId, source.GetProperty("programArtifactId").GetString());
        Assert.Equal(fixture.Source.Sha256, source.GetProperty("projectSha256").GetString());
        Assert.Equal(fixture.Ir.Sha256, source.GetProperty("programArtifactSha256").GetString());
        Assert.False(source.GetProperty("isVendorNative").GetBoolean());
        Assert.Equal("complete_program", source.GetProperty("validatedScope").GetString());

        JsonElement artifact = response.GetProperty("artifact");
        Assert.Equal("plcopen-ld-xml", artifact.GetProperty("kind").GetString());
        byte[] bytes = File.ReadAllBytes(harness.ArtifactPath(artifact));
        string sha256 = Hash(bytes);
        Assert.Equal(sha256, artifact.GetProperty("sha256").GetString());
        Assert.Equal("generated-plcopen-" + sha256, artifact.GetProperty("artifactId").GetString());
        string xml = System.Text.Encoding.UTF8.GetString(bytes);
        Assert.Empty(PlcopenTc6Schema.Validate(xml));
        XNamespace ns = PlcopenTc6Schema.Namespace;
        XDocument document = XDocument.Parse(xml);
        XElement pou = Assert.Single(document.Descendants(ns + "pou"));
        Assert.Equal("TEST_MAIN", (string?)pou.Attribute("name"));
        Assert.NotEmpty(document.Descendants(ns + "LD"));
        Assert.NotEmpty(document.Descendants(ns + "contact"));
        Assert.NotEmpty(document.Descendants(ns + "coil"));
        if (includeTon)
        {
            XElement block = Assert.Single(document.Descendants(ns + "block"));
            Assert.Equal("TON", (string?)block.Attribute("typeName"));
            Assert.Contains(document.Descendants(ns + "expression"), expression => expression.Value == "T#25ms");
            Assert.Contains(document.Descendants(ns + "derived"), type => (string?)type.Attribute("name") == "TON");
        }
        else
            Assert.Empty(document.Descendants(ns + "block"));

        JsonElement repeated = await harness.ExportAsync(Request(fixture, pouName: "TEST_MAIN"));
        Assert.Equal(artifact.GetProperty("artifactId").GetString(), repeated.GetProperty("artifact").GetProperty("artifactId").GetString());
        JsonElement catalog = await harness.CallAsync("plc_engineering_get_artifacts", new { projectId = fixture.Project.ProjectId });
        Assert.Single(catalog.GetProperty("artifacts").EnumerateArray(), value => value.GetProperty("kind").GetString() == "plcopen-ld-xml");
    }

    [Fact]
    public async Task Review_bundle_manifest_and_xml_entry_include_the_new_kind_with_matching_bytes_and_hash()
    {
        await using var harness = new Harness();
        Fixture fixture = harness.Seed(includeTon: true);
        JsonElement exported = await harness.ExportAsync(Request(fixture));
        Assert.Equal("exported", exported.GetProperty("status").GetString());
        JsonElement xmlArtifact = exported.GetProperty("artifact");
        string xmlId = xmlArtifact.GetProperty("artifactId").GetString()!;

        JsonElement bundled = await harness.ExportAsync(new
        {
            packageKind = "offline_review_bundle", projectId = fixture.Project.ProjectId,
            artifactIds = new[] { fixture.Ir.ArtifactId, xmlId }
        });

        Assert.Equal("exported", bundled.GetProperty("status").GetString());
        byte[] zipBytes = File.ReadAllBytes(harness.ArtifactPath(bundled.GetProperty("artifact")));
        using var zip = new ZipArchive(new MemoryStream(zipBytes), ZipArchiveMode.Read);
        using Stream manifestStream = zip.GetEntry("manifest.json")!.Open();
        using JsonDocument manifest = JsonDocument.Parse(manifestStream);
        Assert.False(manifest.RootElement.GetProperty("isVendorNativePackage").GetBoolean());
        Assert.Equal("not_run", manifest.RootElement.GetProperty("vendorCompile").GetString());
        JsonElement item = Assert.Single(manifest.RootElement.GetProperty("artifacts").EnumerateArray(),
            value => value.GetProperty("kind").GetString() == "plcopen-ld-xml");
        Assert.Equal(xmlId, item.GetProperty("artifactId").GetString());
        string entryName = item.GetProperty("entryName").GetString()!;
        Assert.Equal("artifacts/" + xmlId + ".xml", entryName);
        using var content = new MemoryStream();
        using Stream xmlStream = zip.GetEntry(entryName)!.Open();
        await xmlStream.CopyToAsync(content);
        Assert.Equal(File.ReadAllBytes(harness.ArtifactPath(xmlArtifact)), content.ToArray());
        Assert.Equal(Hash(content.ToArray()), item.GetProperty("sha256").GetString());
        Assert.Equal(xmlArtifact.GetProperty("sha256").GetString(), item.GetProperty("sha256").GetString());
        Assert.Equal(4, zip.Entries.Count); // manifest, mandatory source, selected IR and XML
    }

    [Theory]
    [InlineData("path", "E_ARTIFACT_ID_INVALID")]
    [InlineData("kind", "E_ARTIFACT_KIND")]
    [InlineData("cross-project", "E_ARTIFACT_NOT_FOUND")]
    [InlineData("tamper", "E_ARTIFACT_CORRUPT")]
    public async Task Invalid_references_fail_closed_without_publishing_any_output(string failure, string expectedCode)
    {
        await using var harness = new Harness();
        Fixture fixture = harness.Seed();
        string projectId = fixture.Project.ProjectId;
        string artifactId = fixture.Ir.ArtifactId;
        switch (failure)
        {
            case "path": artifactId = "../project.json"; break;
            case "kind":
                artifactId = harness.Governance.EngineeringProjects.SaveGeneratedArtifact(fixture.Project, "st", "PROGRAM MAIN\nEND_PROGRAM").ArtifactId;
                break;
            case "cross-project":
                projectId = "other-project";
                harness.Governance.EngineeringProjects.SaveProject(Project(projectId));
                break;
            case "tamper": File.AppendAllText(harness.ArtifactPath(fixture.Ir), " "); break;
        }
        string[] before = harness.ProjectFiles();

        JsonElement response = await harness.ExportAsync(new { packageKind = "plcopen_ld_xml", projectId, programArtifactId = artifactId });

        AssertNotExported(response, expectedCode);
        Assert.Equal(before, harness.ProjectFiles());
    }

    [Fact]
    public async Task Native_package_mode_remains_explicitly_unsupported_without_publishing()
    {
        await using var harness = new Harness();
        Fixture fixture = harness.Seed();
        string[] before = harness.ProjectFiles();

        JsonElement response = await harness.ExportAsync(new
        {
            packageKind = "vendor_native", projectId = fixture.Project.ProjectId, programArtifactId = fixture.Ir.ArtifactId
        });

        Assert.Equal("unsupported", response.GetProperty("status").GetString());
        Assert.Contains(response.GetProperty("diagnostics").EnumerateArray(), diagnostic => diagnostic.GetProperty("code").GetString() == "E_VENDOR_BACKEND_UNAVAILABLE");
        Assert.Equal("not_run", response.GetProperty("vendorCompile").GetProperty("status").GetString());
        Assert.Equal(before, harness.ProjectFiles());
    }

    [Theory]
    [InlineData("path")]
    [InlineData("program")]
    public async Task Unknown_path_or_inline_program_fields_cannot_override_the_controlled_reference(string field)
    {
        await using var harness = new Harness();
        Fixture fixture = harness.Seed();
        string[] before = harness.ProjectFiles();
        var request = new Dictionary<string, object?>
        {
            ["packageKind"] = "plcopen_ld_xml", ["projectId"] = fixture.Project.ProjectId,
            ["programArtifactId"] = fixture.Ir.ArtifactId, [field] = "C:/outside-project/program.json"
        };

        JsonElement response = await harness.ExportAsync(request);

        AssertNotExported(response, "E_PLCOPEN_REQUEST");
        Assert.Equal(before, harness.ProjectFiles());
    }

    [Fact]
    public async Task Unsupported_ir_instruction_produces_no_partial_xml_artifact()
    {
        await using var harness = new Harness();
        Fixture fixture = harness.Seed(unsupportedContact: true);
        string[] before = harness.ProjectFiles();

        JsonElement response = await harness.ExportAsync(Request(fixture));

        AssertNotExported(response, "E_PLCOPEN_UNSUPPORTED_NODE");
        Assert.Equal(before, harness.ProjectFiles());
    }

    [Fact]
    public async Task Invalid_pou_name_is_diagnosed_and_publishes_nothing()
    {
        await using var harness = new Harness();
        Fixture fixture = harness.Seed();
        string[] before = harness.ProjectFiles();

        JsonElement response = await harness.ExportAsync(Request(fixture, pouName: "9_invalid"));

        AssertNotExported(response, "E_PLCOPEN_IDENTIFIER");
        Assert.Equal(before, harness.ProjectFiles());
    }

    [Fact]
    public async Task Undecodable_stored_ladder_ir_json_is_reported_as_a_corrupt_artifact_not_a_bad_request()
    {
        await using var harness = new Harness();
        Fixture fixture = harness.Seed();

        // Content-addressed on purpose: ReadArtifact's SHA-256 check passes because the ID was derived from
        // these very bytes, so the only thing that can fail here is decoding the stored program.
        string corruptArtifactId = harness.Governance.EngineeringProjects
            .SaveGeneratedArtifact(fixture.Project, "ladder", "{ \"schemaVersion\": \"1.0\", \"programId\": ").ArtifactId;
        string[] before = harness.ProjectFiles();

        JsonElement response = await harness.ExportAsync(new
        {
            packageKind = "plcopen_ld_xml", projectId = fixture.Project.ProjectId, programArtifactId = corruptArtifactId
        });

        AssertNotExported(response, "E_ARTIFACT_CORRUPT");
        Assert.Contains(response.GetProperty("diagnostics").EnumerateArray(),
            diagnostic => diagnostic.GetProperty("path").GetString() == "programArtifactId");
        // The distinction is the point: a store fault must not be attributed to the caller.
        Assert.DoesNotContain(response.GetProperty("diagnostics").EnumerateArray(),
            diagnostic => diagnostic.GetProperty("code").GetString() == "E_PLCOPEN_REQUEST");
        Assert.Equal(before, harness.ProjectFiles());
    }

    [Fact]
    public async Task Malformed_request_field_is_still_reported_as_a_request_error()
    {
        await using var harness = new Harness();
        Fixture fixture = harness.Seed();
        string[] before = harness.ProjectFiles();

        // A number where a string belongs throws JsonException inside the request binding, which keeps its
        // own code. Only the stored-program decode was reassigned.
        JsonElement response = await harness.ExportAsync(new
        {
            packageKind = "plcopen_ld_xml", projectId = fixture.Project.ProjectId, programArtifactId = 123456
        });

        AssertNotExported(response, "E_PLCOPEN_REQUEST");
        Assert.DoesNotContain(response.GetProperty("diagnostics").EnumerateArray(),
            diagnostic => diagnostic.GetProperty("code").GetString() == "E_ARTIFACT_CORRUPT");
        Assert.Equal(before, harness.ProjectFiles());
    }

    private static object Request(Fixture fixture, string? pouName = null) => new
    {
        packageKind = "plcopen_ld_xml", projectId = fixture.Project.ProjectId,
        programArtifactId = fixture.Ir.ArtifactId, pouName
    };

    private static void AssertNotExported(JsonElement response, string code)
    {
        Assert.Equal("not_exported", response.GetProperty("status").GetString());
        Assert.False(response.GetProperty("isVendorNativePackage").GetBoolean());
        Assert.Equal("not_run", response.GetProperty("vendorCompile").GetProperty("status").GetString());
        Assert.Contains(response.GetProperty("diagnostics").EnumerateArray(), diagnostic => diagnostic.GetProperty("code").GetString() == code);
        Assert.False(response.TryGetProperty("artifact", out JsonElement artifact) && artifact.ValueKind != JsonValueKind.Null);
    }

    private static string Hash(byte[] content) => Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();

    private static EngineeringProject Project(string id = "plcopen-mcp") => new()
    {
        ProjectId = id, Name = "PLCopen MCP export", TaskCycleMs = 10,
        Requirements = [new EngineeringRequirement { Id = "R1", Title = "Run enable", SourceText = "Enable runs unless inhibited.", ExpectedBehavior = "Run follows enable, TON reaches Q after 25ms." }],
        Variables =
        [
            new EngineeringVariable { Symbol = "Enable", DataType = PlcDataType.Bool, Direction = EngineeringVariableDirection.Input, SourceRequirementIds = ["R1"] },
            new EngineeringVariable { Symbol = "Inhibit", DataType = PlcDataType.Bool, Direction = EngineeringVariableDirection.Input, SourceRequirementIds = ["R1"] },
            new EngineeringVariable { Symbol = "Run", DataType = PlcDataType.Bool, Direction = EngineeringVariableDirection.Output, SourceRequirementIds = ["R1"] },
            new EngineeringVariable { Symbol = "Elapsed", DataType = PlcDataType.Bool, Direction = EngineeringVariableDirection.Internal, SourceRequirementIds = ["R1"] }
        ]
    };

    private sealed record Fixture(EngineeringProject Project, StoredEngineeringArtifact Source, StoredEngineeringArtifact Ir);

    private sealed class Harness : IAsyncDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "plcmcp_plcopen_mcp_" + Guid.NewGuid().ToString("N"));
        private readonly McpToolRouter _router;
        private readonly McpServer _server;
        public ServerGovernanceServices Governance { get; }

        public Harness()
        {
            Governance = new ServerGovernanceServices(_root);
            _router = new McpToolRouter(DefaultPlcComposition.Create(), Governance);
            _server = new McpServer(_router);
        }

        public Fixture Seed(bool includeTon = false, bool unsupportedContact = false)
        {
            EngineeringProject project = Project();
            var request = new DeterministicGenerationRequest("MAIN",
                [new LogicRungSpecification("RUNG1", "Enable", "Enable AND NOT Inhibit", "Run", LadderElementKind.OutputCoil, ["R1"])])
            {
                Timers = includeTon ? [new LogicTimerOnSpecification("TIMER1", "Delay", "Enable", "DelayTimer", "Elapsed", 25, ["R1"])] : []
            };
            LadderGenerationResult generated = DeterministicLogicGenerator.GenerateLadder(project, request);
            Assert.True(generated.Success, EngineeringJson.Serialize(generated.Diagnostics));
            LadderProgram program = generated.Program!;
            if (unsupportedContact)
                program = new LadderProgram
                {
                    ProgramId = program.ProgramId,
                    Networks = program.Networks.Select(network => new LadderNetwork
                    {
                        Id = network.Id, Title = network.Title, Comment = network.Comment, Connections = network.Connections,
                        Nodes = network.Nodes.Select(node => node.Kind != LadderElementKind.NormallyOpenContact ? node : new LadderNode
                        {
                            Id = node.Id, Kind = LadderElementKind.PositiveEdgeContact, Variable = node.Variable,
                            Ports = node.Ports, Parameters = node.Parameters, Comment = node.Comment, SourceRequirementIds = node.SourceRequirementIds
                        }).ToArray()
                    }).ToArray()
                };
            StoredEngineeringArtifact source = Governance.EngineeringProjects.SaveProject(project).Artifact;
            StoredEngineeringArtifact ir = Governance.EngineeringProjects.SaveGeneratedArtifact(project, "ladder", EngineeringJson.Serialize(program));
            return new(project, source, ir);
        }

        public string ArtifactPath(StoredEngineeringArtifact artifact) => Path.Combine(_root, "engineering-projects", artifact.RelativePath);
        public string ArtifactPath(JsonElement artifact) => Path.Combine(_root, "engineering-projects", artifact.GetProperty("relativePath").GetString()!);
        public string[] ProjectFiles() => Directory.GetFiles(Path.Combine(_root, "engineering-projects"), "*", SearchOption.AllDirectories).OrderBy(path => path, StringComparer.Ordinal).ToArray();
        public Task<JsonElement> ExportAsync(object payload) => CallAsync("plc_engineering_export", new { payload = JsonSerializer.Serialize(payload) });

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

        public async ValueTask DisposeAsync()
        {
            await _router.DisposeAsync();
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
    }
}
