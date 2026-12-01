using System.Text;
using System.Text.Json;
using PlcMcp.Adapters;
using PlcMcp.Server.Governance;
using PlcMcp.Server.Mcp;

namespace PlcMcp.Tests;

/// <summary>
/// Meaningful offline coverage of the fourteen <c>plc_engineering_*</c> MCP tools: registration (default off / explicitly
/// on), descriptor honesty, the seven-vendor capability surface, the invalid-input error convention, a full
/// template -> IR JSON -> ST / SVG / simulation round trip, state-machine generation feeding the scenario runner, the
/// import path restriction, the scan budget and cancellation.
/// <para>
/// Nothing here touches a vendor IDE, a worker process, the network or a PLC: every tool under test is offline by
/// construction, so the assertions can be strict about that.
/// </para>
/// </summary>
public sealed class EngineeringMcpToolsTests
{
    // ================================================================= registration and surface

    [Fact]
    public void EngineeringTools_AreNotRegisteredByDefault()
    {
        using var scope = new TempRoot();
        var router = new McpToolRouter(DefaultPlcComposition.Create(), new ServerGovernanceServices(scope.Path));

        Assert.DoesNotContain(router.ToolDescriptors, d => d.Name.StartsWith("plc_engineering_", StringComparison.Ordinal));

        // The ordinary surface must be untouched by the conditional hook.
        Assert.Contains(router.ToolDescriptors, d => d.Name == "plc_list_targets");
        Assert.Contains(router.ToolDescriptors, d => d.Name == "plc_doctor");
    }

    [Fact]
    public void EngineeringTools_AreRegisteredOnlyWhenEnabled_WithHonestAnnotations()
    {
        using var scope = new TempRoot();
        var off = new McpToolRouter(DefaultPlcComposition.Create(), new ServerGovernanceServices(scope.Path));
        var on = new McpToolRouter(DefaultPlcComposition.Create(), new ServerGovernanceServices(scope.Path, enableEngineering: true));

        var engineering = on.ToolDescriptors.Where(d => d.Name.StartsWith("plc_engineering_", StringComparison.Ordinal)).ToList();
        Assert.Equal(EngineeringToolNames.All.Count, engineering.Count);
        Assert.Equal(EngineeringToolNames.All.OrderBy(n => n, StringComparer.Ordinal),
            engineering.Select(d => d.Name).OrderBy(n => n, StringComparer.Ordinal));

        // Enabling the layer adds tools and removes/changes nothing else.
        var offNames = off.ToolDescriptors.Select(d => d.Name).ToHashSet(StringComparer.Ordinal);
        var onNames = on.ToolDescriptors.Select(d => d.Name).ToHashSet(StringComparer.Ordinal);
        Assert.True(onNames.IsSupersetOf(offNames));
        Assert.DoesNotContain(offNames, n => n.StartsWith("plc_engineering_", StringComparison.Ordinal));

        var writers = new[] { EngineeringToolNames.GenerateProject, EngineeringToolNames.Build, EngineeringToolNames.Export };
        foreach (var descriptor in engineering)
        {
            Assert.False(string.IsNullOrWhiteSpace(descriptor.Description));
            Assert.False(descriptor.Destructive, $"{descriptor.Name} must not be marked destructive");
            Assert.False(descriptor.Annotations.DestructiveHint, $"{descriptor.Name} destructiveHint");
            Assert.False(descriptor.Annotations.OpenWorldHint, $"{descriptor.Name} must stay closed-world (offline)");
            Assert.Equal(descriptor.ReadOnly, descriptor.Annotations.ReadOnlyHint);
            Assert.Equal(writers.Contains(descriptor.Name), !descriptor.ReadOnly);

            var schema = JsonSerializer.SerializeToElement(descriptor.InputSchema);
            Assert.Equal("object", schema.GetProperty("type").GetString());
            Assert.True(schema.TryGetProperty("properties", out _), $"{descriptor.Name} needs a properties schema");
        }
    }

    [Fact]
    public async Task Capabilities_ReportSevenOfflineVendors_AndTheExactToolList()
    {
        using var scope = new TempRoot();
        var server = CreateServer(scope.Path);

        var result = await CallAsync(server, EngineeringToolNames.Capabilities, new { });
        Assert.False(result.GetProperty("isError").GetBoolean());

        var data = result.GetProperty("data");
        Assert.Equal(EngineeringToolNames.All.Count, data.GetProperty("tools").GetArrayLength());
        Assert.Equal(7, data.GetProperty("vendorCount").GetInt32());

        var ids = data.GetProperty("registeredVendorIds").EnumerateArray().Select(e => e.GetString()).ToArray();
        Assert.Equal(
            new[] { "codesys", "mitsubishi-gxworks2", "mitsubishi-gxworks3", "omron-cx-programmer", "omron-sysmac", "siemens-smart", "siemens-tia-portal" },
            ids.OrderBy(i => i, StringComparer.Ordinal));
        Assert.DoesNotContain(ids, id => id!.Contains("inovance", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(ids, id => id!.Contains("keyence", StringComparison.OrdinalIgnoreCase));

        foreach (var vendor in data.GetProperty("vendors").EnumerateArray())
        {
            Assert.False(vendor.GetProperty("hasRealVerification").GetBoolean(),
                $"{vendor.GetProperty("vendorId").GetString()} must not claim real vendor verification offline");
            Assert.Equal(0, vendor.GetProperty("verifiedOn").GetArrayLength());
            Assert.Equal("FormatChecked", vendor.GetProperty("evidenceCeiling").GetString());
        }

        Assert.Equal("FormatChecked", data.GetProperty("evidenceCeiling").GetString());
        Assert.Equal(scope.EngineeringRoot, data.GetProperty("engineeringRoot").GetString());

        // A narrowed report still resolves the frozen registry key case-insensitively.
        var single = await CallAsync(server, EngineeringToolNames.Capabilities, new { vendorId = "CODESYS" });
        Assert.False(single.GetProperty("isError").GetBoolean());
        Assert.Equal(1, single.GetProperty("data").GetProperty("vendorCount").GetInt32());

        var unknown = await CallAsync(server, EngineeringToolNames.Capabilities, new { vendorId = "inovance" });
        Assert.True(unknown.GetProperty("isError").GetBoolean());
        Assert.Contains("No ladder engineering backend is registered", ErrorText(unknown));
    }

    // ================================================================= invalid input convention

    [Fact]
    public async Task Validate_RejectsMissingAndMalformedProject()
    {
        using var scope = new TempRoot();
        var server = CreateServer(scope.Path);

        var missing = await CallAsync(server, EngineeringToolNames.Validate, new { });
        Assert.True(missing.GetProperty("isError").GetBoolean());
        Assert.Contains("'project' is required", ErrorText(missing));

        var notAnObject = await CallAsync(server, EngineeringToolNames.Validate, new { project = "not a project" });
        Assert.True(notAnObject.GetProperty("isError").GetBoolean());
        Assert.Contains("must be a JSON object", ErrorText(notAnObject));

        var badJson = await CallAsync(server, EngineeringToolNames.Validate, new { project = new { variables = "nope" } });
        Assert.True(badJson.GetProperty("isError").GetBoolean());
        Assert.Contains("not a valid EngineeringProject", ErrorText(badJson));
    }

    [Fact]
    public async Task Validate_ReportsFindingsAsASuccessfulAnalysis_NotAsAnErrorEnvelope()
    {
        using var scope = new TempRoot();
        var server = CreateServer(scope.Path);

        // Duplicate variable name -> PRJ-001 error, but the analysis itself succeeded.
        var project = new
        {
            projectId = "PRJ_DUP",
            variables = new object[]
            {
                new { name = "Start", dataType = "BOOL", kind = "Input" },
                new { name = "start", dataType = "BOOL", kind = "Input" }
            }
        };

        var result = await CallAsync(server, EngineeringToolNames.Validate, new { project });
        Assert.False(result.GetProperty("isError").GetBoolean());

        var data = result.GetProperty("data");
        Assert.False(data.GetProperty("isValid").GetBoolean());
        Assert.True(data.GetProperty("project").GetProperty("hasErrors").GetBoolean());
        Assert.Contains(data.GetProperty("project").GetProperty("diagnostics").EnumerateArray(),
            d => d.GetProperty("code").GetString() == "PRJ-001");
    }

    [Fact]
    public async Task Validate_RejectsProgramsAboveTheNetworkBudget()
    {
        using var scope = new TempRoot();
        var server = CreateServer(scope.Path);

        using var program = JsonDocument.Parse(BuildEmptyProgram("BIG", EngineeringToolApplication.MaxProgramNetworks + 20));
        var result = await CallAsync(server, EngineeringToolNames.Validate,
            new { project = new { projectId = "PRJ" }, program = program.RootElement });

        Assert.True(result.GetProperty("isError").GetBoolean());
        Assert.Contains("above the limit", ErrorText(result));
    }

    [Fact]
    public async Task Simulate_RejectsOutOfRangeScanCount()
    {
        using var scope = new TempRoot();
        var server = CreateServer(scope.Path);

        var template = await CallAsync(server, EngineeringToolNames.Templates,
            new { action = "build", templateId = "TPL_START_STOP_LATCH" });
        Assert.False(template.GetProperty("isError").GetBoolean());
        var program = template.GetProperty("data").GetProperty("program");

        var tooMany = await CallAsync(server, EngineeringToolNames.Simulate,
            new { program, scans = EngineeringToolApplication.MaxTotalScans + 1 });
        Assert.True(tooMany.GetProperty("isError").GetBoolean());
        Assert.Contains("'scans' must be an integer from 1 to", ErrorText(tooMany));

        var unknownInput = await CallAsync(server, EngineeringToolNames.Simulate,
            new { program, inputs = new Dictionary<string, string> { ["NoSuchTag"] = "true" } });
        Assert.True(unknownInput.GetProperty("isError").GetBoolean());
        Assert.Contains("the simulator cannot set", ErrorText(unknownInput));
    }

    // ================================================================= template round trip

    [Fact]
    public async Task TemplateBuild_RoundtripsThroughValidateStRenderAndSimulate()
    {
        using var scope = new TempRoot();
        var server = CreateServer(scope.Path);

        var listing = await CallAsync(server, EngineeringToolNames.Templates, new { action = "list" });
        Assert.False(listing.GetProperty("isError").GetBoolean());
        Assert.Equal(3, listing.GetProperty("data").GetProperty("templates").GetArrayLength());

        var built = await CallAsync(server, EngineeringToolNames.Templates, new
        {
            action = "build",
            templateId = "TPL_START_STOP_LATCH",
            variables = new Dictionary<string, string> { ["start"] = "StartButton", ["run"] = "RunLamp" }
        });
        Assert.False(built.GetProperty("isError").GetBoolean());
        var payload = built.GetProperty("data");
        var program = payload.GetProperty("program");
        var variables = payload.GetProperty("variables");

        // The emitted IR must carry the real polymorphic discriminator so it can be fed back in unchanged.
        var firstElementKind = program.GetProperty("networks")[0].GetProperty("elements")[1].GetProperty("kind").GetString();
        Assert.Equal("NormallyOpenContact", firstElementKind);
        Assert.Equal("StartButton", program.GetProperty("networks")[0].GetProperty("elements")[1].GetProperty("variable").GetString());

        var validation = await CallAsync(server, EngineeringToolNames.Validate,
            new { project = payload.GetProperty("project"), program });
        Assert.False(validation.GetProperty("isError").GetBoolean());
        Assert.True(validation.GetProperty("data").GetProperty("isValid").GetBoolean());
        Assert.Equal(0, validation.GetProperty("data").GetProperty("program").GetProperty("errorCount").GetInt32());

        var st = await CallAsync(server, EngineeringToolNames.GenerateSt, new { program, variables, pouName = "Main" });
        Assert.False(st.GetProperty("isError").GetBoolean());
        var stText = st.GetProperty("data").GetProperty("text").GetString()!;
        Assert.Contains("PROGRAM Main", stText);
        Assert.Contains("RunLamp", stText);
        Assert.Equal(64, st.GetProperty("data").GetProperty("sha256").GetString()!.Length);

        var rendered = await CallAsync(server, EngineeringToolNames.RenderLadder, new { program });
        Assert.False(rendered.GetProperty("isError").GetBoolean());
        var svg = rendered.GetProperty("data");
        // The renderer emits an XML declaration first, then the SVG root.
        var svgText = svg.GetProperty("svg").GetString()!;
        Assert.Contains("<svg", svgText, StringComparison.Ordinal);
        Assert.Contains("http://www.w3.org/2000/svg", svgText, StringComparison.Ordinal);
        Assert.False(svg.GetProperty("preview").GetProperty("native").GetBoolean());
        Assert.Equal("non-native-preview", svg.GetProperty("preview").GetProperty("kind").GetString());
        Assert.True(svg.GetProperty("elementCount").GetInt32() > 0);

        var simulation = await CallAsync(server, EngineeringToolNames.Simulate, new
        {
            program,
            variables,
            inputs = new Dictionary<string, string> { ["StartButton"] = "true" },
            scans = 3,
            scanCycleMs = 10,
            watch = new[] { "RunLamp" }
        });
        Assert.False(simulation.GetProperty("isError").GetBoolean());
        var sim = simulation.GetProperty("data");
        Assert.Equal(3, sim.GetProperty("scans").GetInt32());
        Assert.Equal(0, sim.GetProperty("errorCount").GetInt32());
        Assert.Equal("true", sim.GetProperty("watched").GetProperty("RunLamp").GetString());
        Assert.Equal(1, sim.GetProperty("evidenceLevel").GetInt32());
    }

    // ================================================================= generation feeding the scenario runner

    [Fact]
    public async Task GenerateLadderFromStateMachine_MergedProjectPassesItsScenarios()
    {
        using var scope = new TempRoot();
        var server = CreateServer(scope.Path);

        var project = new
        {
            projectId = "PRJ_SM",
            requirements = new object[]
            {
                new { id = "REQ-1", title = "Start advances the machine", category = "Sequencing" }
            },
            variables = new object[]
            {
                new { name = "Start", dataType = "BOOL", kind = "Input" },
                new { name = "Step", dataType = "INT", kind = "Internal" },
                new { name = "StepNumber", dataType = "INT", kind = "Internal", sourceRequirementIds = new[] { "REQ-1" } }
            },
            stateMachines = new object[]
            {
                new
                {
                    id = "SM1",
                    name = "Main sequence",
                    stateVariable = "Step",
                    initialStateId = "S0",
                    states = new object[]
                    {
                        new { id = "S0", name = "Idle" },
                        new { id = "S1", name = "Running" }
                    },
                    transitions = new object[]
                    {
                        new { id = "T1", fromStateId = "S0", toStateId = "S1", condition = "Start", sourceRequirementIds = new[] { "REQ-1" } }
                    },
                    sourceRequirementIds = new[] { "REQ-1" }
                }
            },
            scenarios = new object[]
            {
                new
                {
                    id = "SCN-1",
                    title = "Start drives the Running flag",
                    steps = new object[]
                    {
                        new
                        {
                            setInputs = new Dictionary<string, string> { ["Start"] = "true" },
                            settleScans = 3,
                            assertions = new object[]
                            {
                                new { variable = "Step_Running", @operator = "IsTrue", message = "S1 must be latched" }
                            }
                        }
                    }
                }
            }
        };

        var generated = await CallAsync(server, EngineeringToolNames.GenerateLadder,
            new { project, stateMachineId = "SM1", emitStateNumberMapping = true });
        Assert.False(generated.GetProperty("isError").GetBoolean(), $"generate_ladder reported an error: {generated}");

        var data = generated.GetProperty("data");
        Assert.True(data.GetProperty("networkCount").GetInt32() > 0);
        var merged = data.GetProperty("project");
        var program = data.GetProperty("program");

        // The generated per-state flags are merged into the project variable table.
        var mergedNames = merged.GetProperty("variables").EnumerateArray().Select(v => v.GetProperty("name").GetString()).ToArray();
        Assert.Contains("Step_Idle", mergedNames);
        Assert.Contains("Step_Running", mergedNames);
        Assert.Equal(1, merged.GetProperty("programs").GetArrayLength());

        // The merged project is self-consistent enough to validate and to run its own scenarios.
        var validation = await CallAsync(server, EngineeringToolNames.Validate,
            new { project = merged, program });
        Assert.False(validation.GetProperty("isError").GetBoolean());
        Assert.True(validation.GetProperty("data").GetProperty("project").GetProperty("isValid").GetBoolean());

        var tests = await CallAsync(server, EngineeringToolNames.RunTests, new { project = merged });
        Assert.False(tests.GetProperty("isError").GetBoolean());
        var run = tests.GetProperty("data");
        Assert.Equal(1, run.GetProperty("scenarioCount").GetInt32());
        Assert.Equal(1, run.GetProperty("passedCount").GetInt32());
        Assert.Equal(1, run.GetProperty("evidenceLevel").GetInt32());
    }

    [Fact]
    public async Task GenerateLadder_RequiresExactlyOneSource()
    {
        using var scope = new TempRoot();
        var server = CreateServer(scope.Path);

        var project = new { projectId = "PRJ", variables = new object[] { new { name = "Start", dataType = "BOOL", kind = "Input" } } };

        var none = await CallAsync(server, EngineeringToolNames.GenerateLadder, new { project });
        Assert.True(none.GetProperty("isError").GetBoolean());
        Assert.Contains("exactly one of", ErrorText(none));

        var both = await CallAsync(server, EngineeringToolNames.GenerateLadder, new
        {
            project,
            stateMachineId = "SM1",
            deviceRequest = new { deviceId = "M1", archetype = "ForwardReverseMotor" }
        });
        Assert.True(both.GetProperty("isError").GetBoolean());
        Assert.Contains("exactly one of", ErrorText(both));
    }

    // ================================================================= import containment

    [Fact]
    public async Task Import_RefusesEveryPathOutsideTheEngineeringRoot()
    {
        using var scope = new TempRoot();
        var server = CreateServer(scope.Path);

        // A real file that exists but sits OUTSIDE the engineering root.
        var outside = Path.Combine(scope.Path, "outside.csexport");
        await File.WriteAllTextAsync(outside, "<project/>");

        var absolute = await CallAsync(server, EngineeringToolNames.Import, new { vendorId = "codesys", path = outside });
        Assert.True(absolute.GetProperty("isError").GetBoolean());
        Assert.Contains("outside the engineering root", ErrorText(absolute));

        var traversal = await CallAsync(server, EngineeringToolNames.Import,
            new { vendorId = "codesys", path = Path.Combine("..", "outside.csexport") });
        Assert.True(traversal.GetProperty("isError").GetBoolean());
        Assert.Contains("outside the engineering root", ErrorText(traversal));

        var missing = await CallAsync(server, EngineeringToolNames.Import,
            new { vendorId = "codesys", path = Path.Combine("engineering", "nope.csexport") });
        Assert.True(missing.GetProperty("isError").GetBoolean());
        Assert.Contains("does not exist", ErrorText(missing));

        // Relative paths resolve against the engineering root, so a directory inside it is refused.
        Directory.CreateDirectory(Path.Combine(scope.EngineeringRoot, "sub"));
        var directory = await CallAsync(server, EngineeringToolNames.Import,
            new { vendorId = "codesys", path = "sub" });
        Assert.True(directory.GetProperty("isError").GetBoolean());
        Assert.Contains("is a directory", ErrorText(directory));

        // A path that resolves to the root itself is refused as well.
        var rootItself = await CallAsync(server, EngineeringToolNames.Import,
            new { vendorId = "codesys", path = "." });
        Assert.True(rootItself.GetProperty("isError").GetBoolean());
        Assert.Contains("must not address the engineering root itself", ErrorText(rootItself));
    }

    [Fact]
    public async Task Import_ReadsInsideTheEngineeringRoot_AndKeepsTheEvidenceHonest()
    {
        using var scope = new TempRoot();
        var server = CreateServer(scope.Path);

        var inside = Path.Combine(scope.EngineeringRoot, "export.plcopen.xml");
        await File.WriteAllTextAsync(inside, """
            <?xml version="1.0" encoding="utf-8"?>
            <project xmlns="http://www.plcopen.org/xml/tc6_0201">
              <fileHeader companyName="test" productName="test" productVersion="1" creationDateTime="2024-01-01T00:00:00"/>
              <contentHeader name="Imported"/>
              <types/>
              <instances><configurations/></instances>
            </project>
            """);

        var result = await CallAsync(server, EngineeringToolNames.Import,
            new { vendorId = "codesys", path = "export.plcopen.xml" });

        // Whether the importer accepts the payload is the backend's business; the tool must have READ it safely.
        Assert.True(result.TryGetProperty("data", out var data), $"import returned no data: {result}");
        Assert.Equal(inside, data.GetProperty("sourcePath").GetString());
        Assert.True(data.GetProperty("byteLength").GetInt64() > 0);
        AssertEvidenceCeiling(data);
        Assert.False(data.GetProperty("evidenceClamped").GetBoolean());
        Assert.True(data.TryGetProperty("project", out _));

        // The CODESYS importer is not merged into this build yet; the tool must report that capability gap instead of
        // pretending to have parsed the file.
        Assert.Equal(0, data.GetProperty("programCount").GetInt32());
        Assert.Contains(data.GetProperty("diagnostics").EnumerateArray(),
            d => d.GetProperty("code").GetString() == "BD-CODESYS-010");
    }

    // ================================================================= writers stay inside the root

    [Fact]
    public async Task GenerateProjectGetArtifactsAndExport_AllStayInsideTheEngineeringRoot()
    {
        using var scope = new TempRoot();
        var server = CreateServer(scope.Path);

        var generated = await CallAsync(server, EngineeringToolNames.GenerateProject,
            new
            {
                vendorId = "codesys",
                program = SmallProgram(),
                variables = new object[]
                {
                    new { name = "Start", dataType = "BOOL", kind = "Input" },
                    new { name = "Run", dataType = "BOOL", kind = "Output" }
                },
                target = new { productLine = "CODESYS V3.5 SP19", projectName = "Line1" }
            });

        Assert.True(generated.TryGetProperty("data", out var data), $"generate_project returned no data: {generated}");
        var runId = data.GetProperty("runId").GetString()!;
        var outputDirectory = data.GetProperty("outputDirectory").GetString()!;
        Assert.Equal(32, runId.Length);
        Assert.StartsWith(scope.EngineeringRoot, outputDirectory, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith(runId, outputDirectory, StringComparison.Ordinal);
        Assert.True(Directory.Exists(outputDirectory));

        // Evidence must never be more than FormatChecked, whatever the backend claimed.
        AssertEvidenceCeiling(data);

        if (!generated.GetProperty("isError").GetBoolean())
        {
            var artifacts = await CallAsync(server, EngineeringToolNames.GetArtifacts, new { runId });
            Assert.False(artifacts.GetProperty("isError").GetBoolean());
            var listed = artifacts.GetProperty("data");
            Assert.True(listed.GetProperty("artifactCount").GetInt32() > 0);
            foreach (var artifact in listed.GetProperty("artifacts").EnumerateArray())
            {
                var relative = artifact.GetProperty("relativePath").GetString()!;
                Assert.DoesNotContain("..", relative, StringComparison.Ordinal);
                Assert.False(Path.IsPathRooted(relative));
                Assert.Equal(64, artifact.GetProperty("sha256").GetString()!.Length);
            }

            var export = await CallAsync(server, EngineeringToolNames.Export, new { runId });
            Assert.False(export.GetProperty("isError").GetBoolean());
            var exported = export.GetProperty("data");
            var archivePath = exported.GetProperty("archivePath").GetString()!;
            Assert.True(File.Exists(archivePath));
            Assert.StartsWith(scope.EngineeringRoot, archivePath, StringComparison.OrdinalIgnoreCase);
            Assert.True(new FileInfo(archivePath).Length > 0);
            Assert.Equal(64, exported.GetProperty("archiveSha256").GetString()!.Length);
            Assert.True(exported.GetProperty("memberCount").GetInt32() > 0);
            Assert.NotEqual(runId, exported.GetProperty("exportRunId").GetString());
        }

        // A run id can never address an arbitrary directory.
        var bogus = await CallAsync(server, EngineeringToolNames.GetArtifacts, new { runId = "..\\..\\Windows" });
        Assert.True(bogus.GetProperty("isError").GetBoolean());
        Assert.Contains("32 hexadecimal", ErrorText(bogus));
    }

    [Fact]
    public async Task Build_NeverClaimsASuccessWhenTheBackendIsUnavailable()
    {
        using var scope = new TempRoot();
        var server = CreateServer(scope.Path);

        var built = await CallAsync(server, EngineeringToolNames.Build,
            new
            {
                vendorId = "codesys",
                program = SmallProgram(),
                target = new { productLine = "CODESYS V3.5 SP19" }
            });

        Assert.True(built.TryGetProperty("data", out var data), $"build returned no data: {built}");
        Assert.Equal("Unavailable", data.GetProperty("buildStatus").GetString(), ignoreCase: true);
        Assert.True(built.GetProperty("isError").GetBoolean());
        Assert.Contains("No build was performed", ErrorText(built));
        Assert.StartsWith(scope.EngineeringRoot, data.GetProperty("outputDirectory").GetString()!, StringComparison.OrdinalIgnoreCase);

        // The attempt is recorded in the shared governance job store and ends Failed, never Succeeded.
        var jobId = data.GetProperty("jobId").GetString()!;
        var job = await CallAsync(server, EngineeringToolNames.GetJob, new { jobId });
        Assert.False(job.GetProperty("isError").GetBoolean());
        Assert.Equal("Failed", job.GetProperty("data").GetProperty("state").GetString(), ignoreCase: true);
        Assert.Equal("Compile", job.GetProperty("data").GetProperty("action").GetString(), ignoreCase: true);
    }

    // ================================================================= cancellation

    [Fact]
    public async Task Cancellation_PropagatesOutOfTheScanLoop()
    {
        using var scope = new TempRoot();
        var router = new McpToolRouter(DefaultPlcComposition.Create(),
            new ServerGovernanceServices(scope.Path, enableEngineering: true));

        var template = new ServerGovernanceServices(scope.Path, enableEngineering: true);
        var program = JsonSerializer.SerializeToElement(
            PlcMcp.Engineering.Ladder.Builder.LadderTemplates.StartStopLatch(), PlcMcp.Engineering.Ladder.LadderIrSchema.JsonOptions);

        using var args = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            program,
            inputs = new Dictionary<string, string> { ["Start"] = "true" },
            scans = 500
        }));

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => router.CallToolAsync(EngineeringToolNames.Simulate, args.RootElement, cts.Token));

        // Keep the unused local meaningful for the reader: the governance object is what enables the layer.
        Assert.True(template.EngineeringEnabled);
    }

    // ================================================================= fixtures

    private static McpServer CreateServer(string root)
        => new(new McpToolRouter(DefaultPlcComposition.Create(),
            new ServerGovernanceServices(root, enableEngineering: true)));

    private static async Task<JsonElement> CallAsync(McpServer server, string tool, object arguments)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var request = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 1,
            method = "tools/call",
            @params = new { name = tool, arguments }
        });
        await server.ProcessLineAsync(request, output, error);
        using var document = JsonDocument.Parse(output.ToString());
        return document.RootElement.GetProperty("result").Clone();
    }

    private static string ErrorText(JsonElement result)
        => result.TryGetProperty("error", out var error) ? error.GetString() ?? string.Empty : result.ToString();

    /// <summary>
    /// Asserts the reported evidence never exceeds FormatChecked. The value is read case-insensitively because the MCP
    /// envelope serialises enums with a camelCase naming policy.
    /// </summary>
    private static void AssertEvidenceCeiling(JsonElement data)
    {
        var evidence = data.GetProperty("evidence").GetString();
        Assert.True(
            evidence is not null
            && (evidence.Equals("None", StringComparison.OrdinalIgnoreCase)
                || evidence.Equals("Generated", StringComparison.OrdinalIgnoreCase)
                || evidence.Equals("FormatChecked", StringComparison.OrdinalIgnoreCase)),
            $"evidence '{evidence}' must never exceed FormatChecked: {data}");
    }

    /// <summary>The small one-network program as a JSON value the tools can consume.</summary>
    private static JsonElement SmallProgram() => JsonDocument.Parse(NewSmallProgram()).RootElement.Clone();

    private static string NewSmallProgram()
        => """
           {
             "programId": "PGM_SMALL",
             "title": "Small",
             "networks": [
               {
                 "id": "N1",
                 "title": "Run follows Start",
                 "comment": null,
                 "elements": [
                   { "kind": "PowerRailLeft", "id": "RAIL_L" },
                   { "kind": "NormallyOpenContact", "id": "S1", "variable": "Start" },
                   { "kind": "OutputCoil", "id": "K1", "variable": "Run" },
                   { "kind": "PowerRailRight", "id": "RAIL_R" }
                 ],
                 "connections": [
                   { "from": "RAIL_L", "fromPort": "Out", "to": "S1", "toPort": "In" },
                   { "from": "S1", "fromPort": "Out", "to": "K1", "toPort": "In" }
                 ],
                 "sourceRequirementIds": []
               }
             ],
             "schemaVersion": "1.0"
           }
           """;

    private static string BuildEmptyProgram(string programId, int networks)
    {
        var builder = new StringBuilder();
        builder.Append("{\"programId\":\"").Append(programId).Append("\",\"networks\":[");
        for (var i = 0; i < networks; i++)
        {
            if (i > 0)
            {
                builder.Append(',');
            }

            builder.Append("{\"id\":\"N").Append(i)
                .Append("\",\"title\":null,\"comment\":null,\"elements\":[")
                .Append("{\"kind\":\"PowerRailLeft\",\"id\":\"RAIL_L\"},")
                .Append("{\"kind\":\"PowerRailRight\",\"id\":\"RAIL_R\"}")
                .Append("],\"connections\":[],\"sourceRequirementIds\":[]}");
        }

        builder.Append("],\"schemaVersion\":\"1.0\"}");
        return builder.ToString();
    }

    private sealed class TempRoot : IDisposable
    {
        public TempRoot()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "plcmcp_eng_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public string EngineeringRoot => System.IO.Path.Combine(Path, "engineering");

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Path))
                {
                    Directory.Delete(Path, recursive: true);
                }
            }
            catch
            {
                // best effort temp cleanup
            }
        }
    }
}
