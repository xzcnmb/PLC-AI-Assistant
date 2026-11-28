using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using PlcMcp.Adapters;
using PlcMcp.Engineering.Domain;
using PlcMcp.Engineering.Generation;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Planning;
using PlcMcp.Engineering.Plcopen;
using PlcMcp.Engineering.Requirements;
using PlcMcp.Engineering.Testing.Scenarios;
using PlcMcp.Server.Governance;
using PlcMcp.Server.Mcp;

namespace PlcMcp.Tests;

/// <summary>
/// A real Router/MCP workflow using artifact references for the complete conveyor program.
/// All successful control IR comes from analyze -> plan -> lowering; the test never builds IR.
/// </summary>
public sealed class ConveyorArtifactWorkflowMcpTests
{
    private const string Prefix = "Line";
    private const string SourceText =
        "开发一条单电机输送线。支持自动和手动模式。自动模式下，按启动按钮后电机运行；" +
        "按停止按钮后停止；急停输入动作时普通控制逻辑撤销运行命令；电机过载时停止并报警；" +
        "故障消除后需要人工复位。电机启动后2秒内必须检测到运行反馈，否则报启动超时故障。" +
        "故障未复位禁止再次启动。请生成I/O表、状态机、梯形图和仿真测试。";

    [Fact]
    public async Task Structured_requirements_to_full_artifact_simulation_paged_preview_and_review_zip_preserve_evidence()
    {
        await using var harness = new Harness();
        JsonElement analyzed = await harness.CallAsync("plc_engineering_analyze_requirements", new
        {
            payload = Json(new
            {
                request = new RequirementAnalysisRequest(SourceText, ProjectId: "artifact-conveyor-source",
                    ProjectName: "Artifact conveyor", TaskCycleMs: 10),
                proposal = Proposal(),
                analysisMode = "structured"
            })
        });
        AssertStatus(analyzed, "draft");
        Assert.Equal("structured", analyzed.GetProperty("analysisMode").GetString());
        Assert.Equal("structured_proposal", analyzed.GetProperty("provider").GetString());
        Assert.False(analyzed.GetProperty("nativeVendorArtifactGenerated").GetBoolean());
        AssertVendorCompileNotRun(analyzed);
        EngineeringProject analyzedProject = Read<EngineeringProject>(analyzed.GetProperty("project"));
        Assert.Equal(8, analyzedProject.Requirements.Count);
        Assert.All(analyzedProject.Requirements, requirement => Assert.Contains(requirement.TraceLinks,
            link => link.StartsWith("request:sha256:", StringComparison.Ordinal)));

        JsonElement planned = await harness.CallAsync("plc_engineering_generate_logic", new
        {
            payload = Json(new ControlProjectPlanRequest(
                ProjectId: analyzedProject.ProjectId, ProjectName: analyzedProject.Name,
                TaskCycleMs: 10, Requirements: analyzedProject.Requirements,
                ConveyorMotorTemplates:
                [
                    new ConveyorMotorTemplateOptions(
                        DeviceId: "ConveyorMotor", DeviceName: "Artifact conveyor", SymbolPrefix: Prefix,
                        IncludeEmergencyStopStatusInput: true, EmitFaultIndicatorOutput: true,
                        PowerLossPolicy: "cold_start_idle", Executable: true,
                        RequirementTraces: new ConveyorMotorTraceMap(
                            StartStopRequirementIds: ["REQ-001", "REQ-002"], TimeoutRequirementIds: ["REQ-004"],
                            InterlockRequirementIds: ["REQ-003"], FaultResetRequirementIds: ["REQ-005", "REQ-006"],
                            ManualAutoRequirementIds: ["REQ-007"], EmergencyStopRequirementIds: ["REQ-008"]))
                ]))
        });
        AssertStatus(planned, "draft");
        AssertVendorCompileNotRun(planned);
        Assert.False(planned.GetProperty("nativeVendorArtifactGenerated").GetBoolean());
        Assert.NotEmpty(planned.GetProperty("clarificationQuestions").EnumerateArray());
        EngineeringProject source = Read<EngineeringProject>(planned.GetProperty("project"));
        Assert.Single(source.Devices);
        Assert.Equal("ConveyorMotor", source.Devices[0].Id);
        Assert.Single(source.StateMachines);
        Assert.Null(source.CpuModel);
        Assert.Null(source.EngineeringSoftware);
        Assert.All(source.Variables, variable => Assert.Null(variable.Address));
        Assert.NotEmpty(planned.GetProperty("unassignedIoSymbols").EnumerateArray());

        JsonElement created = await harness.CallAsync("plc_engineering_create_project", new { payload = Json(source) });
        AssertStatus(created, "draft");
        Assert.True(created.GetProperty("workspacePersisted").GetBoolean());
        string sourceHash = created.GetProperty("projectSha256").GetString()!;
        string generationPayload = Json(new
        {
            project = source,
            lowering = new StateMachineLoweringRequest(source.StateMachines[0].Id, "MAIN",
                source.Requirements.Select(requirement => requirement.Id).ToArray(), "control")
        });
        JsonElement generated = await harness.CallAsync("plc_engineering_generate_ladder", new { payload = generationPayload, persistArtifact = true });
        JsonElement generatedSt = await harness.CallAsync("plc_engineering_generate_st", new { payload = generationPayload, persistArtifact = true });
        foreach (JsonElement response in new[] { generated, generatedSt })
        {
            AssertStatus(response, "generated");
            Assert.Equal("lowering", response.GetProperty("generationMode").GetString());
            Assert.True(response.GetProperty("persisted").GetBoolean());
            Assert.False(response.GetProperty("isVendorNativeArtifact").GetBoolean());
            Assert.Equal(source.ProjectId, response.GetProperty("sourceProjectId").GetString());
            Assert.Equal(sourceHash, response.GetProperty("sourceProjectSha256").GetString());
            Assert.True(response.GetProperty("uncompiledObjectCount").GetInt32() > 0);
            Assert.Contains(response.GetProperty("diagnostics").EnumerateArray(), diagnostic => diagnostic.GetProperty("code").GetString() == "LOWER_PARTIAL_SCOPE");
            AssertVendorCompileNotRun(response);
        }
        EngineeringProject revision = Read<EngineeringProject>(generated.GetProperty("expandedProject"));
        LadderProgram program = Read<LadderProgram>(generated.GetProperty("ladder"));
        StoredEngineeringArtifact ladder = Read<StoredEngineeringArtifact>(generated.GetProperty("artifact"));
        StoredEngineeringArtifact st = Read<StoredEngineeringArtifact>(generatedSt.GetProperty("artifact"));
        StoredEngineeringArtifact expanded = Read<StoredEngineeringArtifact>(generated.GetProperty("expandedProjectArtifact"));
        Assert.NotEqual(source.ProjectId, revision.ProjectId);
        Assert.Equal(revision.ProjectId, generatedSt.GetProperty("expandedProject").GetProperty("projectId").GetString());
        Assert.Equal(expanded.Sha256, generatedSt.GetProperty("expandedProjectArtifact").GetProperty("sha256").GetString());
        Assert.Equal(source.ProjectId, revision.VendorExtensions["plcmcp.loweredSourceProjectId"]);
        Assert.Equal(sourceHash, revision.VendorExtensions["plcmcp.loweredSourceProjectSha256"]);
        Assert.All(revision.Variables, variable => Assert.Null(variable.Address));
        Assert.True(LadderValidator.Validate(program, revision.Variables).Passed);
        Assert.Equal(65, program.Networks.Count);
        Assert.Equal(Hash(Encoding.UTF8.GetBytes(EngineeringJson.Serialize(program))), ladder.Sha256);
        Assert.Contains("T#2000ms", generatedSt.GetProperty("source").GetString(), StringComparison.Ordinal);
        Assert.Contains(program.Networks.SelectMany(network => network.Nodes), node => node.Kind == LadderElementKind.TimerOn);

        var selectedArtifacts = new HashSet<string>(StringComparer.Ordinal) { ladder.ArtifactId, st.ArtifactId };
        var states = generated.GetProperty("stateVariables").EnumerateObject().ToDictionary(value => value.Name, value => value.Value.GetString()!, StringComparer.Ordinal);
        AcceptanceCase[] scenarios = Cases(states);
        Assert.Equal(8, scenarios.Length);
        Assert.Equal(source.Requirements.Select(requirement => requirement.Id).OrderBy(id => id, StringComparer.Ordinal),
            scenarios.Select(value => value.RequirementId).OrderBy(id => id, StringComparer.Ordinal));

        // These payloads carry a catalog reference; they never inline the 65-network program.
        foreach (AcceptanceCase acceptance in scenarios)
        {
            string payload = Json(new
            {
                projectId = revision.ProjectId,
                programArtifactId = ladder.ArtifactId,
                scenario = acceptance.Scenario,
                testedRequirementIds = new[] { acceptance.RequirementId }
            });
            Assert.True(payload.Length < 131072);
            JsonElement simulated = await harness.CallAsync("plc_engineering_run_tests", new
            {
                payload, level = 1, reportFormat = "json", persistReport = true, persistResult = true
            });
            AssertStatus(simulated, "passed");
            AssertSource(simulated, revision.ProjectId, ladder, expanded);
            AssertVendorCompileNotRun(simulated);
            Assert.False(simulated.GetProperty("isVendorBehaviorEquivalent").GetBoolean());
            JsonElement result = simulated.GetProperty("result");
            Assert.True(result.GetProperty("passed").GetBoolean());
            Assert.Equal(ladder.Sha256, result.GetProperty("programHash").GetString());
            Assert.Equal(acceptance.Scenario.Assertions.Count, result.GetProperty("assertionResults").GetArrayLength());
            Assert.All(result.GetProperty("assertionResults").EnumerateArray(), value => Assert.True(value.GetProperty("passed").GetBoolean()));
            if (acceptance.Scenario.ScenarioId == "startup-feedback-timeout")
            {
                Assert.Equal(2010, result.GetProperty("horizonMs").GetInt32());
                Assert.Equal(202, result.GetProperty("scanCount").GetInt32());
            }
            JsonElement resultPersistence = simulated.GetProperty("simulationResultPersistence");
            JsonElement report = simulated.GetProperty("simulationReport");
            Assert.True(resultPersistence.GetProperty("persisted").GetBoolean());
            Assert.True(report.GetProperty("persisted").GetBoolean());
            Assert.False(report.GetProperty("isVendorCompile").GetBoolean());
            selectedArtifacts.Add(resultPersistence.GetProperty("artifact").GetProperty("artifactId").GetString()!);
            selectedArtifacts.Add(report.GetProperty("artifact").GetProperty("artifactId").GetString()!);
        }

        JsonElement validated = await harness.CallAsync("plc_engineering_run_tests", new
        {
            payload = Json(new
            {
                projectId = revision.ProjectId, programArtifactId = ladder.ArtifactId,
                testedRequirementIds = scenarios.Select(value => value.RequirementId).ToArray()
            }),
            level = 0, persistResult = true
        });
        AssertStatus(validated, "validated");
        AssertSource(validated, revision.ProjectId, ladder, expanded);
        AssertVendorCompileNotRun(validated);
        Assert.Equal(0, validated.GetProperty("result").GetProperty("scanCount").GetInt32());
        Assert.Equal(ladder.Sha256, validated.GetProperty("result").GetProperty("programHash").GetString());
        Assert.True(validated.GetProperty("validation").GetProperty("notEvaluatedRuleCount").GetInt32() > 0);
        Assert.DoesNotContain(validated.GetProperty("result").GetProperty("diagnostics").EnumerateArray(),
            value => value.GetProperty("code").GetString() == "E_STATIC_REQUIREMENT_WITHOUT_TEST");
        selectedArtifacts.Add(validated.GetProperty("simulationResultPersistence").GetProperty("artifact").GetProperty("artifactId").GetString()!);

        var renderedNetworkIds = new List<string>();
        int pages = 0;
        for (int offset = 0; offset < program.Networks.Count; offset += 10)
        {
            JsonElement rendered = await harness.CallAsync("plc_engineering_render_ladder", new
            {
                schema = "ladder",
                payload = Json(new { projectId = revision.ProjectId, programArtifactId = ladder.ArtifactId, networkOffset = offset, networkLimit = 10, viewportWidth = 8192 }),
                persistPreview = true
            });
            Assert.True(rendered.GetProperty("irValidated").GetBoolean(), rendered.GetRawText());
            AssertSource(rendered, revision.ProjectId, ladder, expanded);
            AssertVendorCompileNotRun(rendered);
            JsonElement page = rendered.GetProperty("page");
            int expectedCount = Math.Min(10, program.Networks.Count - offset);
            Assert.Equal(program.Networks.Count, page.GetProperty("totalNetworks").GetInt32());
            Assert.Equal(offset, page.GetProperty("offset").GetInt32());
            Assert.Equal(expectedCount, page.GetProperty("count").GetInt32());
            Assert.Equal(offset + expectedCount < program.Networks.Count, page.GetProperty("hasMore").GetBoolean());
            Assert.Equal(ladder.Sha256, page.GetProperty("sourceArtifactSha256").GetString());
            JsonElement svg = rendered.GetProperty("svgPreview");
            Assert.Equal("generated", svg.GetProperty("status").GetString());
            Assert.True(svg.GetProperty("isPreview").GetBoolean());
            Assert.True(svg.GetProperty("isComplete").GetBoolean(), svg.GetRawText());
            Assert.True(svg.GetProperty("persisted").GetBoolean());
            string[] ids = svg.GetProperty("networkIds").EnumerateArray().Select(value => value.GetString()!).ToArray();
            Assert.Equal(program.Networks.Skip(offset).Take(expectedCount).Select(network => network.Id), ids);
            renderedNetworkIds.AddRange(ids);
            XDocument image = XDocument.Parse(svg.GetProperty("svg").GetString()!);
            Assert.Equal("false", image.Root!.Attribute("data-vendor-native")!.Value);
            Assert.Equal(expectedCount.ToString(System.Globalization.CultureInfo.InvariantCulture), image.Root.Attribute("data-drawn-network-count")!.Value);
            Assert.Equal(image.Root.Attribute("data-truncated")!.Value == "true", svg.GetProperty("isTruncated").GetBoolean());
            Assert.True(svg.GetProperty("textTruncated").ValueKind is JsonValueKind.True or JsonValueKind.False);
            XElement[] drawnNetworks = image.Descendants().Where(element => element.Attribute("data-network-id") is not null).ToArray();
            Assert.Equal(ids, drawnNetworks.Select(element => element.Attribute("data-network-id")!.Value));
            foreach (XElement drawnNetwork in drawnNetworks)
            {
                Assert.Equal("0", drawnNetwork.Attribute("data-omitted-node-count")!.Value);
                string networkId = drawnNetwork.Attribute("data-network-id")!.Value;
                LadderNetwork originalNetwork = program.Networks.Single(network => network.Id == networkId);
                XElement[] drawnNodes = drawnNetwork.Descendants().Where(element => element.Attribute("data-node-id") is not null).ToArray();
                Assert.Equal(originalNetwork.Nodes.Select(node => node.Id).OrderBy(id => id, StringComparer.Ordinal),
                    drawnNodes.Select(element => element.Attribute("data-node-id")!.Value).OrderBy(id => id, StringComparer.Ordinal));
                foreach (XElement node in drawnNodes)
                {
                    string title = Assert.Single(node.Elements(), element => element.Name.LocalName == "title").Value;
                    Assert.False(string.IsNullOrWhiteSpace(title));
                    LadderNode originalNode = originalNetwork.Nodes.Single(value => value.Id == node.Attribute("data-node-id")!.Value);
                    if (!string.IsNullOrWhiteSpace(originalNode.Variable))
                        Assert.Contains(originalNode.Variable, title, StringComparison.Ordinal);
                }
            }
            selectedArtifacts.Add(svg.GetProperty("artifact").GetProperty("artifactId").GetString()!);
            pages++;
        }
        Assert.Equal(7, pages);
        Assert.Equal(program.Networks.Select(network => network.Id), renderedNetworkIds);
        Assert.Equal(65, renderedNetworkIds.Distinct(StringComparer.Ordinal).Count());

        JsonElement plcopenExport = await harness.CallAsync("plc_engineering_export", new
        {
            payload = Json(new { packageKind = "plcopen_ld_xml", projectId = revision.ProjectId, programArtifactId = ladder.ArtifactId })
        });
        AssertStatus(plcopenExport, "exported");
        Assert.True(plcopenExport.GetProperty("schemaValidated").GetBoolean());
        Assert.False(plcopenExport.GetProperty("isVendorNativePackage").GetBoolean());
        AssertVendorCompileNotRun(plcopenExport);
        Assert.Equal("not_run", plcopenExport.GetProperty("vendorImport").GetProperty("status").GetString());
        AssertSource(plcopenExport, revision.ProjectId, ladder, expanded);
        StoredEngineeringArtifact plcopenArtifact = Read<StoredEngineeringArtifact>(plcopenExport.GetProperty("artifact"));
        byte[] plcopenBytes = harness.ReadArtifact(plcopenArtifact);
        Assert.Equal(plcopenArtifact.Sha256, Hash(plcopenBytes));
        string plcopenXml = Encoding.UTF8.GetString(plcopenBytes);
        Assert.Empty(PlcopenTc6Schema.Validate(plcopenXml));
        XNamespace tc6 = PlcopenTc6Schema.Namespace;
        XElement ld = Assert.Single(XDocument.Parse(plcopenXml).Descendants(tc6 + "LD"));
        Assert.NotEmpty(ld.Elements(tc6 + "contact"));
        Assert.NotEmpty(ld.Elements(tc6 + "coil"));
        Assert.Contains(ld.Elements(tc6 + "block"), element => (string?)element.Attribute("typeName") == "TON");
        selectedArtifacts.Add(plcopenArtifact.ArtifactId);

        // Every item in the review ZIP was produced by the MCP chain above.
        JsonElement catalog = await harness.CallAsync("plc_engineering_get_artifacts", new { projectId = revision.ProjectId });
        AssertStatus(catalog, "available");
        Assert.All(selectedArtifacts, id => Assert.Contains(catalog.GetProperty("artifacts").EnumerateArray(), artifact => artifact.GetProperty("artifactId").GetString() == id));
        JsonElement exported = await harness.CallAsync("plc_engineering_export", new
        {
            payload = Json(new { packageKind = "offline_review_bundle", projectId = revision.ProjectId, artifactIds = selectedArtifacts.OrderBy(id => id, StringComparer.Ordinal).ToArray() })
        });
        AssertStatus(exported, "exported");
        AssertVendorCompileNotRun(exported);
        Assert.False(exported.GetProperty("isVendorNativePackage").GetBoolean());
        Assert.Equal("pending", exported.GetProperty("reviewStatus").GetString());
        Assert.Equal("not_verified", exported.GetProperty("approvalStatus").GetString());
        StoredEngineeringArtifact archiveArtifact = Read<StoredEngineeringArtifact>(exported.GetProperty("artifact"));
        byte[] archiveBytes = harness.ReadArtifact(archiveArtifact);
        Assert.Equal(archiveArtifact.Size, archiveBytes.LongLength);
        Assert.Equal(archiveArtifact.Sha256, Hash(archiveBytes));
        using var archive = new ZipArchive(new MemoryStream(archiveBytes), ZipArchiveMode.Read);
        byte[] manifestBytes = ReadEntry(archive.GetEntry("manifest.json")!);
        Assert.Equal(exported.GetProperty("manifestSha256").GetString(), Hash(manifestBytes));
        using JsonDocument manifest = JsonDocument.Parse(manifestBytes);
        JsonElement evidence = manifest.RootElement;
        Assert.Equal(revision.ProjectId, evidence.GetProperty("projectId").GetString());
        Assert.Equal(expanded.Sha256, evidence.GetProperty("sourceSha256").GetString());
        Assert.False(evidence.GetProperty("isVendorNativePackage").GetBoolean());
        Assert.Equal("not_run", evidence.GetProperty("vendorCompile").GetString());
        Assert.Equal("pending", evidence.GetProperty("reviewStatus").GetString());
        Assert.Equal("not_verified", evidence.GetProperty("approvalStatus").GetString());
        Assert.NotEmpty(evidence.GetProperty("unconfirmedAddresses").EnumerateArray());
        Assert.Equal(source.Requirements.Count, evidence.GetProperty("requirementCoverage").GetArrayLength());
        Assert.Contains(evidence.GetProperty("testResults").EnumerateArray(), result => result.GetProperty("simulationLevel").GetInt32() == 0 && result.GetProperty("reportedStatus").GetString() == "passed");
        Assert.Equal(16, evidence.GetProperty("testResults").EnumerateArray().Count(result => result.GetProperty("simulationLevel").GetInt32() == 1 && result.GetProperty("reportedStatus").GetString() == "passed"));
        Assert.Equal(selectedArtifacts.Count + 1, evidence.GetProperty("artifacts").GetArrayLength()); // mandatory revision source
        foreach (JsonElement artifact in evidence.GetProperty("artifacts").EnumerateArray())
        {
            string entryName = artifact.GetProperty("entryName").GetString()!;
            byte[] content = ReadEntry(archive.GetEntry(entryName)!);
            Assert.Equal(artifact.GetProperty("size").GetInt64(), content.LongLength);
            Assert.Equal(artifact.GetProperty("sha256").GetString(), Hash(content));
        }
        EngineeringProject zippedProject = EngineeringJson.Deserialize<EngineeringProject>(Encoding.UTF8.GetString(ReadEntry(archive.GetEntry("project/project.json")!)))!;
        Assert.Equal(sourceHash, zippedProject.VendorExtensions["plcmcp.loweredSourceProjectSha256"]);
        Assert.Equal(source.ProjectId, zippedProject.VendorExtensions["plcmcp.loweredSourceProjectId"]);
        Assert.All(zippedProject.Variables, variable => Assert.Null(variable.Address));
        Assert.Equal(sourceHash, Assert.Single(harness.Governance.EngineeringProjects.GetArtifacts(source.ProjectId)).Sha256);
        Assert.True((await harness.Governance.Audit.VerifyChainAsync()).IsValid);
    }

    private static void AssertSource(JsonElement response, string revisionId, StoredEngineeringArtifact ladder, StoredEngineeringArtifact expanded)
    {
        JsonElement source = response.GetProperty("source");
        Assert.Equal("artifact_reference", source.GetProperty("kind").GetString());
        Assert.Equal(revisionId, source.GetProperty("projectId").GetString());
        Assert.Equal(ladder.ArtifactId, source.GetProperty("programArtifactId").GetString());
        Assert.Equal(expanded.Sha256, source.GetProperty("projectSha256").GetString());
        Assert.Equal(ladder.Sha256, source.GetProperty("programArtifactSha256").GetString());
        Assert.False(source.GetProperty("isVendorNative").GetBoolean());
        Assert.Equal("complete_program", source.GetProperty("validatedScope").GetString());
    }

    private static void AssertStatus(JsonElement response, string expected) => Assert.Equal(expected, response.GetProperty("status").GetString());
    private static void AssertVendorCompileNotRun(JsonElement response) => Assert.Equal("not_run", response.GetProperty("vendorCompile").GetProperty("status").GetString());
    private static string Json(object value) => JsonSerializer.Serialize(value, new JsonSerializerOptions(EngineeringJson.Options) { WriteIndented = false });
    private static T Read<T>(JsonElement value) => EngineeringJson.Deserialize<T>(value.GetRawText())!;
    private static string Hash(byte[] value) => Convert.ToHexString(SHA256.HashData(value)).ToLowerInvariant();
    private static byte[] ReadEntry(ZipArchiveEntry entry) { using Stream stream = entry.Open(); using var bytes = new MemoryStream(); stream.CopyTo(bytes); return bytes.ToArray(); }

    private static RequirementAnalysisProposal Proposal()
    {
        (string Phrase, string Title, RequirementCategory Category)[] requirements =
        [
            ("按启动按钮后电机运行", "Normal automatic start", RequirementCategory.Sequence),
            ("按停止按钮后停止", "Normal stop", RequirementCategory.Sequence),
            ("电机过载时停止并报警", "Overload alarm", RequirementCategory.Interlock),
            ("电机启动后2秒内必须检测到运行反馈，否则报启动超时故障", "Startup feedback timeout", RequirementCategory.Timing),
            ("故障未复位禁止再次启动", "No restart without reset", RequirementCategory.Interlock),
            ("故障消除后需要人工复位", "Validated manual reset", RequirementCategory.Alarm),
            ("支持自动和手动模式", "Exclusive modes", RequirementCategory.Manual),
            ("急停输入动作时普通控制逻辑撤销运行命令", "Ordinary emergency-stop status withdrawal", RequirementCategory.SafetyRelated)
        ];
        return new(requirements.Select((value, index) => new EngineeringRequirement
        {
            Id = "proposal-" + (index + 1), Title = value.Title, Category = value.Category,
            SourceText = value.Phrase, Description = value.Phrase, ExpectedBehavior = value.Title,
            AcceptanceCriteria = [value.Title + " is verified by its corresponding scenario."]
        }).ToArray(), [], [], [], [], [], ["Confirm physical I/O addresses and exact CPU/IDE."]);
    }

    private static AcceptanceCase[] Cases(IReadOnlyDictionary<string, string> states)
    {
        AcceptanceCase Case(string id, string requirement, IReadOnlyList<ScenarioStep> steps, IReadOnlyList<ScenarioAssertion> assertions,
            IReadOnlyDictionary<string, bool>? initial = null) => new(requirement, new VerificationScenario
        {
            // Assertions still inspect each requested 10ms boundary; a 50ms trace sample
            // period keeps persisted JSON reports below the unchanged report byte budget.
            ScenarioId = id, Title = requirement + ": " + id, CycleMs = 10, TraceEveryMs = 50,
            InitialValues = initial ?? new Dictionary<string, bool> { [Symbol("AutoMode")] = true }, Steps = steps,
            Assertions = assertions.Select(value => new ScenarioAssertion { AtMs = value.AtMs, Variable = value.Variable, Expected = value.Expected, Comment = requirement }).ToArray()
        });
        return
        [
            Case("normal-start", "REQ-001", [Step(20, ("StartButton", false), ("RunFeedback", true))],
                [At(0, "RunCommand", false), Is(0, states["Idle"], true), At(10, "RunCommand", true), Is(10, states["Starting"], true), Is(20, states["Running"], true), At(100, "RunCommand", true)],
                new Dictionary<string, bool> { [Symbol("AutoMode")] = true, [Symbol("StartButton")] = true }),
            Case("normal-stop", "REQ-002",
                [Step(10, ("StartButton", true)), Step(20, ("StartButton", false), ("RunFeedback", true)), Step(100, ("StopButton", true), ("RunFeedback", false)), Step(110, ("StopButton", false))],
                [At(20, "RunCommand", true), At(100, "RunCommand", false), Is(100, states["Stopping"], true), Is(110, states["Idle"], true), At(150, "FaultLatched", false)]),
            Case("overload", "REQ-003",
                [Step(10, ("StartButton", true)), Step(20, ("StartButton", false), ("RunFeedback", true)), Step(100, ("OverloadTripped", true), ("StopButton", true)), Step(110, ("OverloadTripped", false), ("StopButton", false), ("RunFeedback", false))],
                [At(100, "RunCommand", false), Is(100, states["Fault"], true), At(100, "FaultIndicator", true), At(100, "OverloadFault", true), At(100, "StartTimeoutFault", false), At(200, "OverloadFault", true)]),
            Case("startup-feedback-timeout", "REQ-004", [Step(10, ("StartButton", true)), Step(20, ("StartButton", false))],
                [At(10, "RunCommand", true), At(2000, "RunCommand", true), At(2000, "FaultLatched", false), At(2010, "RunCommand", false), Is(2010, states["Fault"], true), At(2010, "StartTimeoutFault", true), At(2010, "OverloadFault", false)]),
            Case("no-restart-without-reset", "REQ-005",
                [Step(10, ("StartButton", true)), Step(20, ("StartButton", false), ("RunFeedback", true)), Step(100, ("OverloadTripped", true)), Step(110, ("OverloadTripped", false), ("RunFeedback", false)), Step(120, ("StartButton", true)), Step(130, ("StartButton", false))],
                [Is(120, states["Fault"], true), At(120, "RunCommand", false), At(500, "FaultLatched", true), At(500, "RunCommand", false)]),
            Case("manual-reset", "REQ-006",
                [Step(10, ("StartButton", true)), Step(20, ("StartButton", false), ("RunFeedback", true)), Step(100, ("OverloadTripped", true)), Step(110, ("FaultReset", true), ("RunFeedback", false)), Step(120, ("OverloadTripped", false), ("StartButton", true)), Step(130, ("StartButton", false), ("FaultReset", false)), Step(140, ("FaultReset", true)), Step(150, ("FaultReset", false), ("StartButton", true)), Step(160, ("StartButton", false), ("RunFeedback", true))],
                [Is(110, states["Fault"], true), Is(120, states["Fault"], true), Is(140, states["Idle"], true), At(140, "RunCommand", false), At(140, "FaultLatched", false), At(140, "OverloadFault", false), At(150, "RunCommand", true), Is(160, states["Running"], true)]),
            Case("auto-manual-exclusion", "REQ-007",
                [Step(20, ("ManualMode", false), ("ManualJogCommand", false)), Step(30, ("StartButton", false), ("RunFeedback", true)), Step(100, ("ManualMode", true)), Step(110, ("AutoMode", false), ("ManualJogCommand", false), ("RunFeedback", false)), Step(120, ("ManualJogCommand", true)), Step(130, ("RunFeedback", true)), Step(200, ("ManualJogCommand", false))],
                [At(0, "RunCommand", false), At(10, "RunCommand", false), At(20, "RunCommand", true), Is(30, states["Running"], true), At(100, "RunCommand", false), Is(110, states["Idle"], true), At(120, "RunCommand", true), Is(130, states["Running"], true), At(200, "RunCommand", false)],
                new Dictionary<string, bool> { [Symbol("AutoMode")] = true, [Symbol("ManualMode")] = true, [Symbol("StartButton")] = true, [Symbol("ManualJogCommand")] = true }),
            Case("emergency-stop-status", "REQ-008",
                [Step(10, ("StartButton", true)), Step(20, ("StartButton", false), ("RunFeedback", true)), Step(100, ("EmergencyStopActive", true)), Step(110, ("EmergencyStopActive", false), ("RunFeedback", false), ("StartButton", true))],
                [At(20, "RunCommand", true), At(100, "RunCommand", false), Is(100, states["Fault"], true), At(100, "FaultIndicator", true), At(100, "OverloadFault", false), At(100, "StartTimeoutFault", false), At(110, "RunCommand", false)])
        ];
    }

    private static string Symbol(string name) => Prefix + "_" + name;
    private static ScenarioStep Step(int time, params (string Name, bool Value)[] values) => new() { AtMs = time, SetInputs = values.ToDictionary(value => Symbol(value.Name), value => value.Value, StringComparer.Ordinal) };
    private static ScenarioAssertion At(int time, string name, bool value) => Is(time, Symbol(name), value);
    private static ScenarioAssertion Is(int time, string symbol, bool value) => new() { AtMs = time, Variable = symbol, Expected = value };
    private sealed record AcceptanceCase(string RequirementId, VerificationScenario Scenario);

    private sealed class Harness : IAsyncDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "plcmcp_conveyor_artifact_mcp_" + Guid.NewGuid().ToString("N"));
        private readonly McpToolRouter _router;
        private readonly McpServer _server;
        public ServerGovernanceServices Governance { get; }
        public Harness() { Governance = new(_root); _router = new(DefaultPlcComposition.Create(), Governance); _server = new(_router); }
        public async Task<JsonElement> CallAsync(string tool, object arguments)
        {
            using var output = new StringWriter();
            using var error = new StringWriter();
            await _server.ProcessLineAsync(JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 1, method = "tools/call", @params = new { name = tool, arguments } }), output, error);
            using JsonDocument document = JsonDocument.Parse(output.ToString());
            Assert.False(document.RootElement.TryGetProperty("error", out _), output.ToString());
            JsonElement result = document.RootElement.GetProperty("result");
            Assert.False(result.TryGetProperty("isError", out JsonElement isError) && isError.GetBoolean(), output.ToString());
            return result.Clone();
        }
        public byte[] ReadArtifact(StoredEngineeringArtifact artifact) => File.ReadAllBytes(Path.Combine(_root, "engineering-projects", artifact.RelativePath.Replace('/', Path.DirectorySeparatorChar)));
        public async ValueTask DisposeAsync() { await _router.DisposeAsync(); if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
    }
}
