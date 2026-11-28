using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PlcMcp.Contracts.Models;
using PlcMcp.Engineering.Analyzers;
using PlcMcp.Engineering.Domain;
using PlcMcp.Engineering.Generation;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Ladder.Rendering;
using PlcMcp.Engineering.Models;
using PlcMcp.Engineering.Planning;
using PlcMcp.Engineering.Requirements;
using PlcMcp.Engineering.Testing.Reporting;
using PlcMcp.Engineering.Testing.Scenarios;
using PlcMcp.Engineering.Testing.Simulation;
using PlcMcp.Engineering.Vendors.Abstractions;

namespace PlcMcp.Engineering.Tests;

/// <summary>
/// Architecture §11's offline conveyor acceptance slice. Every successful replay executes the
/// actual requirement analyzer, planner/template, lowerer, and generated IR. Nothing in this
/// fixture constructs a successful control graph or substitutes native-IDE evidence.
/// </summary>
public sealed class ConveyorWorkflowEndToEndTests
{
    private const string Prefix = "Line";
    private const string SourceText =
        "开发一条单电机输送线。支持自动和手动模式。自动模式下，按启动按钮后电机运行；" +
        "按停止按钮后停止；急停输入动作时普通控制逻辑撤销运行命令；电机过载时停止并报警；" +
        "故障消除后需要人工复位。电机启动后2秒内必须检测到运行反馈，否则报启动超时故障。" +
        "故障未复位禁止再次启动。请生成I/O表、状态机、梯形图和仿真测试。";

    [Theory]
    [InlineData("normal-start")]
    [InlineData("normal-stop")]
    [InlineData("overload")]
    [InlineData("startup-feedback-timeout")]
    [InlineData("no-restart-without-reset")]
    [InlineData("manual-reset")]
    [InlineData("auto-manual-exclusion")]
    [InlineData("emergency-stop-status")]
    public async Task Architecture_eight_scenarios_execute_generated_conveyor_and_emit_honest_reports(string scenarioId)
    {
        Pipeline pipeline = await BuildPipelineAsync();
        AcceptanceCase acceptance = Cases(pipeline.Lowered).Single(value => value.Scenario.ScenarioId == scenarioId);

        SimulationResult result = LadderSimulator.Run(
            pipeline.Lowered.Program!, acceptance.Scenario, pipeline.Lowered.Project!.Variables);

        Assert.True(result.Passed, SimulationErrors(result));
        Assert.Equal(acceptance.Scenario.Assertions.Count, result.AssertionResults.Count);
        Assert.All(result.AssertionResults, outcome => Assert.True(outcome.Passed));
        Assert.True(result.ScanCount > 1);
        Assert.NotEmpty(result.Trace);
        Assert.NotNull(result.ProgramHash);
        Assert.NotNull(result.ScenarioHash);
        Assert.NotNull(result.TraceHash);

        // Each scenario declares only the behavior it exercises. Coverage is not obtained by
        // attaching every requirement to every replay.
        Assert.Single(acceptance.RequirementIds);
        Assert.Contains(acceptance.Scenario.Assertions,
            assertion => assertion.Comment?.Contains(acceptance.RequirementIds[0], StringComparison.Ordinal) == true);

        foreach (SimulationReportFormat format in Enum.GetValues<SimulationReportFormat>())
        {
            SimulationReportExportResult report = SimulationReportExporter.Export(result, format,
                new SimulationReportExportOptions(IncludeTrace: false));
            Assert.True(report.Success, report.ErrorMessage);
            Assert.NotEmpty(report.Content!);
            if (format != SimulationReportFormat.Json)
                continue;

            SimulationReportDocument document = EngineeringJson.Deserialize<SimulationReportDocument>(report.Content!)!;
            Assert.True(document.Summary.Passed);
            Assert.Equal(scenarioId, document.Summary.ScenarioId);
            Assert.Equal(1, document.SimulationLevel);
            Assert.False(document.IsVendorCompile);
            Assert.False(document.IsVendorBehaviorEquivalent);
            Assert.Equal(result.TraceHash, document.Summary.TraceHash);
        }
    }

    [Fact]
    public async Task Architecture_nine_assertions_preserve_addresses_trace_all_requirements_and_block_unsupported_backend_nodes()
    {
        Pipeline pipeline = await BuildPipelineAsync();
        StateMachineLoweringResult lowered = pipeline.Lowered;
        AcceptanceCase[] cases = Cases(lowered);

        // §11.3: no address supplied by the user may be guessed by analyzer or planner.
        Assert.All(pipeline.Analysis.Project.Variables, variable => Assert.Null(variable.Address));
        Assert.All(pipeline.Plan.IoSuggestions, item => Assert.Null(item.Address));
        Assert.All(lowered.Project!.Variables, variable => Assert.Null(variable.Address));
        Assert.NotEmpty(pipeline.Plan.UnassignedIoSymbols);
        Assert.NotEmpty(pipeline.Plan.ClarificationQuestions);
        Assert.Null(lowered.Project.CpuModel);
        Assert.Null(lowered.Project.EngineeringSoftware);
        Assert.False(pipeline.Analysis.NativeVendorArtifactGenerated);
        Assert.False(pipeline.Plan.NativeVendorArtifactGenerated);

        // All eight behavior requirements have a distinct scenario with actual post-scan
        // assertions, including faults/reset/modes. Repeat every replay before counting coverage.
        string[] testedIds = cases.SelectMany(value => value.RequirementIds).OrderBy(value => value, StringComparer.Ordinal).ToArray();
        Assert.Equal(pipeline.Plan.Project.Requirements.Select(value => value.Id).OrderBy(value => value, StringComparer.Ordinal), testedIds);
        Assert.Equal(8, testedIds.Distinct(StringComparer.Ordinal).Count());
        foreach (AcceptanceCase acceptance in cases)
        {
            SimulationResult result = LadderSimulator.Run(lowered.Program!, acceptance.Scenario, lowered.Project.Variables);
            Assert.True(result.Passed, acceptance.Scenario.ScenarioId + ": " + SimulationErrors(result));
        }

        EngineeringStaticAnalysisResult analysis = EngineeringStaticAnalyzer.Analyze(
            new EngineeringStaticAnalysisRequest(lowered.Project, lowered.Program, testedIds));
        Assert.True(analysis.Passed, Errors(analysis.Diagnostics));
        Assert.Contains(analysis.Rules, rule => rule.Code == "STATIC014"
            && rule.Status == EngineeringStaticRuleStatus.Evaluated && rule.FindingCount == 0);
        Assert.Contains(analysis.Rules, rule => rule.Code == "STATIC006" && rule.Status == EngineeringStaticRuleStatus.NotEvaluated);
        Assert.Contains(analysis.Rules, rule => rule.Code == "STATIC011" && rule.Status == EngineeringStaticRuleStatus.NotEvaluated);
        Assert.DoesNotContain(analysis.Diagnostics, diagnostic => diagnostic.Code == "E_STATIC_REQUIREMENT_WITHOUT_TEST");

        // §11.3: one writing rung per output, even though either mode can request the motor.
        LadderNode[] writers = lowered.Program!.Networks.SelectMany(network => network.Nodes)
            .Where(node => node.Kind is LadderElementKind.OutputCoil or LadderElementKind.NegatedCoil
                or LadderElementKind.SetCoil or LadderElementKind.ResetCoil).ToArray();
        Assert.Single(writers, node => node.Variable == Symbol("RunCommand"));
        Assert.All(writers.GroupBy(node => node.Variable, StringComparer.OrdinalIgnoreCase), group => Assert.Single(group));
        Assert.True(LadderValidator.Validate(lowered.Program, lowered.Project.Variables).Passed);

        // Negative mutation only: keep the real generated program and append one instruction
        // that this target explicitly cannot map. Rejection must precede workspace creation.
        var target = new EngineeringTarget(PlcVendor.Generic, "offline-mock", "mock-cpu", "Mock IDE", "1.0", "1.0");
        var backend = new MockLadderEngineeringBackend(target);
        BackendCapabilityReport capabilities = await backend.GetCapabilitiesAsync(target);
        Assert.DoesNotContain(LadderElementKind.VendorInstruction, capabilities.SupportedNodeKinds);
        var unsupported = new LadderProgram
        {
            ProgramId = lowered.Program.ProgramId,
            Networks = lowered.Program.Networks.Concat(new[]
            {
                new LadderNetwork
                {
                    Id = "UNSUPPORTED_VENDOR_NODE",
                    Nodes = [new LadderNode { Id = "vendor-only", Kind = LadderElementKind.VendorInstruction }]
                }
            }).ToArray()
        };
        BackendArtifactResult rejected = await backend.GenerateProjectAsync(
            new LadderBackendProjectRequest(target, lowered.Project, unsupported, "rejected-conveyor-copy"));
        Assert.False(rejected.Success);
        Assert.Empty(rejected.Artifacts);
        Assert.False(rejected.IsVendorNativePackage);
        Assert.Contains(rejected.Diagnostics, diagnostic => diagnostic.Code == "E_BACKEND_UNSUPPORTED_NODE"
            && diagnostic.Path == "networks[UNSUPPORTED_VENDOR_NODE].nodes[vendor-only]");
        BackendBuildResult build = await backend.BuildAsync("rejected-conveyor-copy");
        Assert.False(build.Compilation.Succeeded);
        Assert.False(build.VendorCompileExecuted);
        Assert.Contains(build.Compilation.Diagnostics, diagnostic => diagnostic.Code == "E_BACKEND_WORKSPACE_NOT_FOUND");
    }

    [Fact]
    public async Task Requirement_to_report_replay_is_deterministic_including_timer_boundary()
    {
        Pipeline first = await BuildPipelineAsync();
        Pipeline second = await BuildPipelineAsync();
        Assert.Equal(EngineeringJson.Serialize(first.Analysis.Project), EngineeringJson.Serialize(second.Analysis.Project));
        Assert.Equal(EngineeringJson.Serialize(first.Plan.Project), EngineeringJson.Serialize(second.Plan.Project));
        Assert.Equal(EngineeringJson.Serialize(first.Lowered.Program), EngineeringJson.Serialize(second.Lowered.Program));
        Assert.Equal(first.Lowered.StructuredText, second.Lowered.StructuredText);
        Assert.Equal(first.Svg, second.Svg);

        AcceptanceCase scenario = Cases(first.Lowered).Single(value => value.Scenario.ScenarioId == "startup-feedback-timeout");
        SimulationResult one = LadderSimulator.Run(first.Lowered.Program!, scenario.Scenario, first.Lowered.Project!.Variables);
        SimulationResult two = LadderSimulator.Run(second.Lowered.Program!, scenario.Scenario, second.Lowered.Project!.Variables);
        Assert.True(one.Passed, SimulationErrors(one));
        Assert.True(two.Passed, SimulationErrors(two));
        Assert.Equal(202, one.ScanCount); // inclusive boundaries 0..2010, cycle 10ms
        Assert.Equal(2010, one.HorizonMs);
        Assert.True(one.Trace.Single(sample => sample.TimeMs == 2000).Values[Symbol("RunCommand")]);
        Assert.False(one.Trace.Single(sample => sample.TimeMs == 2010).Values[Symbol("RunCommand")]);
        Assert.Equal(one.TraceHash, two.TraceHash);
        Assert.Equal(EngineeringJson.Serialize(one), EngineeringJson.Serialize(two));
        Assert.Equal(SimulationReportExporter.Export(one, SimulationReportFormat.Json).Content,
            SimulationReportExporter.Export(two, SimulationReportFormat.Json).Content);
    }

    [Fact]
    public async Task Manual_reset_after_startup_timeout_clears_its_alarm_and_restarts_a_full_timer_window()
    {
        Pipeline pipeline = await BuildPipelineAsync();
        var scenario = new VerificationScenario
        {
            ScenarioId = "timeout-reset-restart",
            CycleMs = 10,
            InitialValues = new Dictionary<string, bool> { [Symbol("AutoMode")] = true },
            Steps =
            [
                Step(10, ("StartButton", true)), Step(20, ("StartButton", false)),
                Step(2020, ("FaultReset", true)), Step(2030, ("FaultReset", false), ("StartButton", true)),
                Step(2040, ("StartButton", false))
            ],
            Assertions =
            [
                At(2010, "RunCommand", false), At(2010, "StartTimeoutFault", true),
                At(2020, "StartTimeoutFault", false), At(2020, "FaultLatched", false), At(2020, "RunCommand", false),
                At(2030, "RunCommand", true), At(4020, "RunCommand", true), At(4020, "StartTimeoutFault", false),
                At(4030, "RunCommand", false), At(4030, "StartTimeoutFault", true)
            ]
        };

        SimulationResult result = LadderSimulator.Run(pipeline.Lowered.Program!, scenario, pipeline.Lowered.Project!.Variables);
        Assert.True(result.Passed, SimulationErrors(result));
    }

    [Fact]
    public async Task Architecture_evidence_bundle_contains_actual_eight_scenario_results_and_hash_manifest()
    {
        Pipeline pipeline = await BuildPipelineAsync();
        AcceptanceCase[] cases = Cases(pipeline.Lowered);
        Assert.Equal(8, cases.Length);
        var payloads = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        void AddText(string path, string value) => payloads.Add(path, Encoding.UTF8.GetBytes(value));
        void AddJson(string path, object value) => AddText(path, EngineeringJson.Serialize(value));

        var scope = new
        {
            compiledMachineId = pipeline.Lowered.CompiledMachineId,
            isPartialCompilation = pipeline.Lowered.UncompiledObjectCount != 0,
            uncompiledObjectIds = pipeline.Lowered.UncompiledObjectIds,
            uncompiledObjectCount = pipeline.Lowered.UncompiledObjectCount,
            uncompiledObjectListTruncated = pipeline.Lowered.UncompiledObjectListTruncated,
            isVendorNativeArtifact = false,
            isVendorNativePackage = false,
            vendorCompile = new { status = "not_run" },
            reviewStatus = "pending",
            approvalStatus = "not_verified"
        };
        var timing = new
        {
            cycleMs = 10,
            startFeedbackPresetMs = 2000,
            timeoutScenarioId = "startup-feedback-timeout",
            startCommandAtMs = 10,
            lastBoundaryBeforeTimeoutMs = 2000,
            firstFaultBoundaryMs = 2010,
            semantics = "TON starts in the scan that issues RunCommand. Assertions inspect the post-scan image. At 2000ms the elapsed time is 1990ms; at 2010ms it is 2000ms. This is the bounded Level 1 clock, not vendor CPU timing."
        };
        var testedIds = cases.SelectMany(value => value.RequirementIds).OrderBy(value => value, StringComparer.Ordinal).ToArray();
        var compactJson = new JsonSerializerOptions(EngineeringJson.Options) { WriteIndented = false };
        int maximumLevel1PayloadChars = cases.Max(value => JsonSerializer.Serialize(new
        {
            program = pipeline.Lowered.Program,
            variables = pipeline.Lowered.Project!.Variables,
            scenario = value.Scenario
        }, compactJson).Length);
        int level0PayloadChars = JsonSerializer.Serialize(new
        {
            project = pipeline.Lowered.Project,
            program = pipeline.Lowered.Program
        }, compactJson).Length;
        var inlinePayloadLimits = new
        {
            currentWorkflowPayloadLimitChars = 131072,
            maximumLevel1PayloadChars,
            level0PayloadChars,
            exceedsCurrentWorkflowInputLimit = maximumLevel1PayloadChars > 131072 || level0PayloadChars > 131072
        };
        EngineeringStaticAnalysisResult staticAnalysis = EngineeringStaticAnalyzer.Analyze(
            new EngineeringStaticAnalysisRequest(pipeline.Lowered.Project!, pipeline.Lowered.Program!, testedIds));
        Assert.True(staticAnalysis.Passed, Errors(staticAnalysis.Diagnostics));
        Assert.Equal(pipeline.Plan.Project.Requirements.Select(value => value.Id).OrderBy(value => value, StringComparer.Ordinal), testedIds);
        Assert.Contains(staticAnalysis.Rules, rule => rule.Status == EngineeringStaticRuleStatus.NotEvaluated);

        AddText("source-request.txt", SourceText);
        AddJson("analysis.json", pipeline.Analysis);
        AddJson("plan.json", pipeline.Plan);
        AddJson("source-project.json", pipeline.Plan.Project);
        AddJson("expanded-project.json", pipeline.Lowered.Project!);
        AddJson("ladder-ir.json", pipeline.Lowered.Program!);
        AddText("structured-text.st", pipeline.Lowered.StructuredText!);
        AddText("preview.svg", pipeline.Svg);
        AddJson("static-analysis.json", staticAnalysis);
        AddJson("scope.json", scope);
        AddJson("timing.json", timing);
        AddJson("requirements-to-tests.json", cases.Select(value => new
        {
            scenarioId = value.Scenario.ScenarioId,
            requirementIds = value.RequirementIds,
            assertions = value.Scenario.Assertions
        }).ToArray());

        var actualResults = new List<object>();
        foreach (AcceptanceCase acceptance in cases)
        {
            VerificationScenario scenario = acceptance.Scenario;
            SimulationResult result = LadderSimulator.Run(pipeline.Lowered.Program!, scenario, pipeline.Lowered.Project!.Variables);
            Assert.True(result.Passed, scenario.ScenarioId + ": " + SimulationErrors(result));
            Assert.Equal(scenario.Assertions.Count, result.AssertionResults.Count);
            Assert.All(result.AssertionResults, outcome => Assert.True(outcome.Passed));
            AddJson("scenarios/" + scenario.ScenarioId + ".json", scenario);
            AddJson("results/" + scenario.ScenarioId + ".json", result);
            foreach (SimulationReportFormat format in Enum.GetValues<SimulationReportFormat>())
            {
                SimulationReportExportResult report = SimulationReportExporter.Export(result, format,
                    new SimulationReportExportOptions(IncludeTrace: false));
                Assert.True(report.Success, report.ErrorMessage);
                string extension = format switch
                {
                    SimulationReportFormat.Json => "json",
                    SimulationReportFormat.Markdown => "md",
                    SimulationReportFormat.Html => "html",
                    _ => throw new InvalidOperationException("Unexpected report format.")
                };
                AddText("reports/" + scenario.ScenarioId + "." + extension, report.Content!);
            }
            actualResults.Add(new
            {
                scenarioId = scenario.ScenarioId,
                requirementIds = acceptance.RequirementIds,
                passed = result.Passed,
                scanCount = result.ScanCount,
                assertionCount = result.AssertionResults.Count,
                passedAssertions = result.AssertionResults.Count(value => value.Passed),
                programHash = result.ProgramHash,
                scenarioHash = result.ScenarioHash,
                traceHash = result.TraceHash
            });
        }

        var manifest = new
        {
            schemaVersion = "1.0",
            evidenceKind = "offline-conveyor-acceptance-evidence",
            provider = "deterministic_mock_structured_requirement_provider",
            simulationLevel = 1,
            isVendorNativePackage = false,
            vendorCompile = new { status = "not_run" },
            scope,
            timing,
            inlinePayloadLimits,
            sourceProjectId = pipeline.Plan.Project.ProjectId,
            expandedProjectId = pipeline.Lowered.Project!.ProjectId,
            scenarios = actualResults,
            artifactHashAlgorithm = "SHA-256",
            manifestHashFile = "manifest.sha256",
            artifacts = payloads.OrderBy(value => value.Key, StringComparer.Ordinal).Select(value => new
            {
                path = value.Key,
                bytes = value.Value.Length,
                sha256 = EvidenceHash(value.Value),
                isVendorNativeArtifact = false,
                vendorCompile = new { status = "not_run" },
                isPartialCompilation = scope.isPartialCompilation,
                timing
            }).ToArray(),
            limitations = new[]
            {
                "The selected state machine is executed through generated Ladder IR. Descriptive device, interlock and alarm objects remain in the lowerer's uncompiled scope manifest.",
                "NotEvaluated static rules retain that status. Boolean scenario results do not certify safety or vendor runtime equivalence.",
                inlinePayloadLimits.exceedsCurrentWorkflowInputLimit
                    ? "The measured complete conveyor payload exceeds current MCP inline input budgets; this library test is not a complete MCP orchestrator or a native vendor project."
                    : "The measured payload fits the current workflow input budget, but this library test is not a complete MCP orchestrator or a native vendor project."
            }
        };
        byte[] manifestBytes = Encoding.UTF8.GetBytes(EngineeringJson.Serialize(manifest));
        using (JsonDocument document = JsonDocument.Parse(manifestBytes))
        {
            Assert.Equal(8, document.RootElement.GetProperty("scenarios").GetArrayLength());
            Assert.All(document.RootElement.GetProperty("scenarios").EnumerateArray(), value => Assert.True(value.GetProperty("passed").GetBoolean()));
            foreach (JsonElement artifact in document.RootElement.GetProperty("artifacts").EnumerateArray())
            {
                byte[] content = payloads[artifact.GetProperty("path").GetString()!];
                Assert.Equal(content.Length, artifact.GetProperty("bytes").GetInt32());
                Assert.Equal(EvidenceHash(content), artifact.GetProperty("sha256").GetString());
            }
        }

        string? outputRoot = Environment.GetEnvironmentVariable("PLC_MCP_CONVEYOR_EVIDENCE_DIR");
        if (string.IsNullOrWhiteSpace(outputRoot))
            return; // The normal test suite has no filesystem side effect.

        string root = Path.GetFullPath(outputRoot);
        Directory.CreateDirectory(root);
        string directory = Path.Combine(root, "conveyor-" + Guid.NewGuid().ToString("N"));
        Assert.False(Directory.Exists(directory));
        Directory.CreateDirectory(directory);
        foreach (KeyValuePair<string, byte[]> payload in payloads.OrderBy(value => value.Key, StringComparer.Ordinal))
            WriteEvidenceFile(directory, payload.Key, payload.Value);
        WriteEvidenceFile(directory, "manifest.json", manifestBytes);
        WriteEvidenceFile(directory, "manifest.sha256", Encoding.ASCII.GetBytes(EvidenceHash(manifestBytes) + "  manifest.json\n"));
        Assert.Equal(payloads.Count + 2, Directory.GetFiles(directory, "*", SearchOption.AllDirectories).Length);
        foreach (KeyValuePair<string, byte[]> payload in payloads)
            Assert.Equal(EvidenceHash(payload.Value), EvidenceHash(File.ReadAllBytes(Path.Combine(directory, payload.Key))));
        Assert.Equal(EvidenceHash(manifestBytes), EvidenceHash(File.ReadAllBytes(Path.Combine(directory, "manifest.json"))));
    }

    private static string EvidenceHash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static void WriteEvidenceFile(string directory, string relativePath, byte[] bytes)
    {
        string prefix = Path.GetFullPath(directory) + Path.DirectorySeparatorChar;
        string target = Path.GetFullPath(Path.Combine(directory, relativePath));
        if (!target.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Evidence file escaped its newly created output directory.");
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        using var file = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        file.Write(bytes);
    }

    private static async Task<Pipeline> BuildPipelineAsync()
    {
        var provider = new MockConveyorRequirementProvider();
        RequirementAnalysisResult analysis = await new RequirementAnalyzer(provider).AnalyzeAsync(
            new RequirementAnalysisRequest(SourceText, ProjectId: "conveyor-architecture-11",
                ProjectName: "Single motor conveyor", TaskCycleMs: 10));
        Assert.Equal(1, provider.CallCount);
        Assert.Equal(SourceText, provider.LastSourceText);
        Assert.DoesNotContain(analysis.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Equal(8, analysis.Project.Requirements.Count);
        Assert.All(analysis.Project.Requirements,
            requirement => Assert.Contains(requirement.TraceLinks, trace => trace.StartsWith("request:sha256:", StringComparison.Ordinal)));

        ControlProjectPlanResult plan = new ControlProjectPlanner().Plan(new ControlProjectPlanRequest(
            ProjectId: analysis.Project.ProjectId,
            ProjectName: analysis.Project.Name,
            TaskCycleMs: 10,
            Requirements: analysis.Project.Requirements,
            ConveyorMotorTemplates:
            [
                new ConveyorMotorTemplateOptions(
                    DeviceId: "ConveyorMotor", DeviceName: "Single motor conveyor", SymbolPrefix: Prefix,
                    IncludeEmergencyStopStatusInput: true, EmitFaultIndicatorOutput: true,
                    PowerLossPolicy: "cold_start_idle", Executable: true,
                    RequirementTraces: new ConveyorMotorTraceMap(
                        StartStopRequirementIds: ["REQ-001", "REQ-002"],
                        TimeoutRequirementIds: ["REQ-004"],
                        InterlockRequirementIds: ["REQ-003"],
                        FaultResetRequirementIds: ["REQ-005", "REQ-006"],
                        ManualAutoRequirementIds: ["REQ-007"],
                        EmergencyStopRequirementIds: ["REQ-008"]))
            ]));
        Assert.False(plan.HasErrors, Errors(plan.Diagnostics));
        Assert.Single(plan.Project.Devices);
        Assert.Equal("ConveyorMotor", plan.Project.Devices[0].Id);
        StateMachine machine = Assert.Single(plan.Project.StateMachines);
        Assert.Equal(new[] { "Fault", "Idle", "Running", "Starting", "Stopping" },
            machine.States.Select(state => state.Id).OrderBy(id => id, StringComparer.Ordinal));
        Assert.Contains(plan.Project.Alarms, alarm => alarm.Id.EndsWith("-OVERLOAD", StringComparison.Ordinal));
        Assert.Contains(plan.Project.Alarms, alarm => alarm.Id.EndsWith("-START-TIMEOUT", StringComparison.Ordinal));

        StateMachineLoweringResult lowered = StateMachineLowerer.Lower(plan.Project,
            new StateMachineLoweringRequest(machine.Id, "MAIN", plan.Project.Requirements.Select(value => value.Id).ToArray(), "control"));
        Assert.True(lowered.Success, Errors(lowered.Diagnostics));
        Assert.Equal(machine.Id, lowered.CompiledMachineId);
        // Retain the API's explicit partial-scope disclosure. The selected machine contains
        // the executable guards; descriptive device/alarm/interlock objects aren't separately compiled.
        Assert.True(lowered.UncompiledObjectCount > 0);
        Assert.Contains(lowered.Diagnostics, diagnostic => diagnostic.Code == "LOWER_PARTIAL_SCOPE");
        Assert.Contains(lowered.Program!.Networks.SelectMany(network => network.Nodes), node => node.Kind == LadderElementKind.TimerOn);
        Assert.Contains(" : TON", lowered.StructuredText!, StringComparison.Ordinal);
        Assert.Contains("T#2000ms", lowered.StructuredText!, StringComparison.Ordinal);

        Assert.True(EngineeringModelValidator.ValidateStrict(lowered.Project!).All(diagnostic => diagnostic.Severity != DiagnosticSeverity.Error));
        LadderValidationResult validation = LadderValidator.Validate(lowered.Program, lowered.Project!.Variables);
        Assert.True(validation.Passed, Errors(validation.Diagnostics));
        EngineeringSchemaValidationResult projectSchema = EngineeringJsonSchemaValidator.Validate(
            EngineeringSchemaKind.Project, EngineeringJson.Serialize(lowered.Project));
        EngineeringSchemaValidationResult ladderSchema = EngineeringJsonSchemaValidator.Validate(
            EngineeringSchemaKind.Ladder, EngineeringJson.Serialize(lowered.Program));
        Assert.True(projectSchema.Passed, string.Join("; ", projectSchema.Diagnostics.Select(value => value.Message)));
        Assert.True(ladderSchema.Passed, string.Join("; ", ladderSchema.Diagnostics.Select(value => value.Message)));

        LadderSvgRenderResult preview = new LadderSvgRenderer().Render(lowered.Program);
        Assert.True(preview.Success, string.Join("; ", preview.Diagnostics.Select(value => value.Code + ": " + value.Message)));
        Assert.True(preview.IsPreview);
        Assert.Contains("data-vendor-native=\"false\"", preview.Svg, StringComparison.Ordinal);
        Assert.Contains("data-symbol=\"ton\"", preview.Svg, StringComparison.Ordinal);
        Assert.DoesNotContain("data-error=\"true\"", preview.Svg, StringComparison.Ordinal);
        return new(analysis, plan, lowered, preview.Svg);
    }

    private static AcceptanceCase[] Cases(StateMachineLoweringResult lowered)
    {
        string State(string state) => lowered.StateVariables[state];
        AcceptanceCase Case(string id, string requirement, IReadOnlyList<ScenarioStep> steps,
            IReadOnlyList<ScenarioAssertion> assertions, IReadOnlyDictionary<string, bool>? initial = null) => new(
            [requirement], new VerificationScenario
            {
                ScenarioId = id,
                Title = requirement + ": " + id,
                CycleMs = 10,
                InitialValues = initial ?? new Dictionary<string, bool> { [Symbol("AutoMode")] = true },
                Steps = steps,
                Assertions = assertions.Select(assertion => new ScenarioAssertion
                {
                    AtMs = assertion.AtMs, Variable = assertion.Variable, Expected = assertion.Expected,
                    Comment = requirement + ": " + (assertion.Comment ?? "post-scan acceptance")
                }).ToArray()
            });

        return
        [
            Case("normal-start", "REQ-001",
                [Step(20, ("StartButton", false), ("RunFeedback", true))],
                [At(0, "RunCommand", false), Is(0, State("Idle"), true), At(10, "RunCommand", true),
                    Is(10, State("Starting"), true), Is(20, State("Running"), true), At(100, "RunCommand", true),
                    At(100, "FaultLatched", false)],
                new Dictionary<string, bool> { [Symbol("AutoMode")] = true, [Symbol("StartButton")] = true }),
            Case("normal-stop", "REQ-002",
                [Step(10, ("StartButton", true)), Step(20, ("StartButton", false), ("RunFeedback", true)),
                    Step(100, ("StopButton", true), ("RunFeedback", false)), Step(110, ("StopButton", false))],
                [At(20, "RunCommand", true), At(100, "RunCommand", false), Is(100, State("Stopping"), true),
                    Is(110, State("Idle"), true), At(150, "RunCommand", false), At(150, "FaultLatched", false)]),
            Case("overload", "REQ-003",
                [Step(10, ("StartButton", true)), Step(20, ("StartButton", false), ("RunFeedback", true)),
                    Step(100, ("OverloadTripped", true), ("StopButton", true)),
                    Step(110, ("OverloadTripped", false), ("StopButton", false), ("RunFeedback", false))],
                [At(20, "RunCommand", true), At(100, "RunCommand", false), Is(100, State("Fault"), true),
                    At(100, "FaultLatched", true), At(100, "FaultIndicator", true), At(100, "OverloadFault", true),
                    At(100, "StartTimeoutFault", false), At(200, "OverloadFault", true)]),
            Case("startup-feedback-timeout", "REQ-004",
                [Step(10, ("StartButton", true)), Step(20, ("StartButton", false))],
                [At(10, "RunCommand", true), At(2000, "RunCommand", true), At(2000, "FaultLatched", false),
                    At(2010, "RunCommand", false), Is(2010, State("Fault"), true), At(2010, "FaultLatched", true),
                    At(2010, "StartTimeoutFault", true), At(2010, "OverloadFault", false)]),
            Case("no-restart-without-reset", "REQ-005",
                [Step(10, ("StartButton", true)), Step(20, ("StartButton", false), ("RunFeedback", true)),
                    Step(100, ("OverloadTripped", true)), Step(110, ("OverloadTripped", false), ("RunFeedback", false)),
                    Step(120, ("StartButton", true)), Step(130, ("StartButton", false))],
                [At(100, "RunCommand", false), Is(120, State("Fault"), true), At(120, "RunCommand", false),
                    At(500, "FaultLatched", true), At(500, "RunCommand", false), At(500, "OverloadFault", true)]),
            Case("manual-reset", "REQ-006",
                [Step(10, ("StartButton", true)), Step(20, ("StartButton", false), ("RunFeedback", true)),
                    Step(100, ("OverloadTripped", true)), Step(110, ("FaultReset", true), ("RunFeedback", false)),
                    Step(120, ("OverloadTripped", false), ("StartButton", true)),
                    Step(130, ("StartButton", false), ("FaultReset", false)), Step(140, ("FaultReset", true)),
                    Step(150, ("FaultReset", false), ("StartButton", true)), Step(160, ("StartButton", false), ("RunFeedback", true))],
                [Is(110, State("Fault"), true), At(110, "RunCommand", false), Is(120, State("Fault"), true),
                    At(120, "FaultLatched", true), Is(140, State("Idle"), true), At(140, "RunCommand", false),
                    At(140, "FaultLatched", false), At(140, "OverloadFault", false), At(140, "StartTimeoutFault", false),
                    At(150, "RunCommand", true), Is(160, State("Running"), true)]),
            Case("auto-manual-exclusion", "REQ-007",
                [Step(20, ("ManualMode", false), ("ManualJogCommand", false)), Step(30, ("StartButton", false), ("RunFeedback", true)),
                    Step(100, ("ManualMode", true)), Step(110, ("AutoMode", false), ("ManualJogCommand", false), ("RunFeedback", false)),
                    Step(120, ("ManualJogCommand", true)), Step(130, ("RunFeedback", true)), Step(200, ("ManualJogCommand", false))],
                [At(0, "RunCommand", false), At(10, "RunCommand", false), Is(10, State("Idle"), true),
                    At(20, "RunCommand", true), Is(30, State("Running"), true), At(100, "RunCommand", false),
                    Is(110, State("Idle"), true), At(120, "RunCommand", true), Is(130, State("Running"), true),
                    At(200, "RunCommand", false)],
                new Dictionary<string, bool>
                {
                    [Symbol("AutoMode")] = true, [Symbol("ManualMode")] = true,
                    [Symbol("StartButton")] = true, [Symbol("ManualJogCommand")] = true
                }),
            Case("emergency-stop-status", "REQ-008",
                [Step(10, ("StartButton", true)), Step(20, ("StartButton", false), ("RunFeedback", true)),
                    Step(100, ("EmergencyStopActive", true)),
                    Step(110, ("EmergencyStopActive", false), ("RunFeedback", false), ("StartButton", true))],
                [At(20, "RunCommand", true), At(100, "RunCommand", false), Is(100, State("Fault"), true),
                    At(100, "FaultIndicator", true), At(100, "OverloadFault", false), At(100, "StartTimeoutFault", false),
                    At(110, "RunCommand", false), Is(110, State("Fault"), true)])
        ];
    }

    private static ScenarioStep Step(int atMs, params (string Name, bool Value)[] values) => new()
    {
        AtMs = atMs, SetInputs = values.ToDictionary(value => Symbol(value.Name), value => value.Value, StringComparer.Ordinal)
    };

    private static ScenarioAssertion At(int atMs, string name, bool value) => Is(atMs, Symbol(name), value);
    private static ScenarioAssertion Is(int atMs, string symbol, bool value) => new() { AtMs = atMs, Variable = symbol, Expected = value };
    private static string Symbol(string name) => Prefix + "_" + name;
    private static string Errors(IEnumerable<EngineeringDiagnostic> diagnostics) => string.Join("; ", diagnostics.Select(value => value.Code + ": " + value.Message));
    private static string SimulationErrors(SimulationResult result) => Errors(result.Diagnostics) + "; " +
        string.Join("; ", result.AssertionResults.Where(value => !value.Passed).Select(value => JsonSerializer.Serialize(value)));

    private sealed record Pipeline(RequirementAnalysisResult Analysis, ControlProjectPlanResult Plan, StateMachineLoweringResult Lowered, string Svg);
    private sealed record AcceptanceCase(IReadOnlyList<string> RequirementIds, VerificationScenario Scenario);

    private sealed class MockConveyorRequirementProvider : IRequirementAnalysisProvider
    {
        public int CallCount { get; private set; }
        public string? LastSourceText { get; private set; }

        public Task<RequirementAnalysisProposal> ProposeAsync(RequirementAnalysisRequest request, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CallCount++;
            LastSourceText = request.SourceText;
            (string Phrase, string Title, RequirementCategory Category)[] behaviors =
            [
                ("按启动按钮后电机运行", "Normal automatic start", RequirementCategory.Sequence),
                ("按停止按钮后停止", "Normal stop", RequirementCategory.Sequence),
                ("电机过载时停止并报警", "Overload withdrawal and alarm", RequirementCategory.Interlock),
                ("电机启动后2秒内必须检测到运行反馈，否则报启动超时故障", "Startup feedback timeout", RequirementCategory.Timing),
                ("故障未复位禁止再次启动", "No restart without reset", RequirementCategory.Interlock),
                ("故障消除后需要人工复位", "Validated manual reset", RequirementCategory.Alarm),
                ("支持自动和手动模式", "Exclusive automatic/manual operation", RequirementCategory.Manual),
                ("急停输入动作时普通控制逻辑撤销运行命令", "Ordinary emergency-stop status withdrawal", RequirementCategory.SafetyRelated)
            ];
            return Task.FromResult(new RequirementAnalysisProposal(
                behaviors.Select((behavior, index) => new EngineeringRequirement
                {
                    Id = "provider-" + (index + 1), Title = behavior.Title, Category = behavior.Category,
                    SourceText = behavior.Phrase, Description = behavior.Phrase, ExpectedBehavior = behavior.Title,
                    AcceptanceCriteria = [behavior.Title + " must be verified by its named scenario."]
                }).ToArray(), [], [], [], [], [], ["Confirm physical I/O addresses and exact target IDE/CPU before deployment."]));
        }
    }
}
