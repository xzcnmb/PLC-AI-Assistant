using System.Text.Json;
using PlcMcp.Contracts.Models;
using PlcMcp.Engineering.Application;
using PlcMcp.Engineering.Domain;
using PlcMcp.Engineering.Generation;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Models;
using PlcMcp.Engineering.Planning;
using PlcMcp.Engineering.Requirements;
using PlcMcp.Engineering.Testing.Scenarios;
using PlcMcp.Engineering.Testing.Simulation;

namespace PlcMcp.Engineering.Tests;

public sealed class EngineeringOrchestratorTests
{
    [Fact]
    public async Task AnalyzeAsync_DelegatesToRequirementAnalyzer_AndPreservesReviewAndNonNativeFlags()
    {
        var orchestrator = new EngineeringOrchestrator();
        var provider = new StubRequirementProvider(new RequirementAnalysisProposal(
            Requirements:
            [
                new EngineeringRequirement
                {
                    Id = "r1",
                    Title = "Start conveyor",
                    SourceText = "Press Start to run.",
                    Category = RequirementCategory.Sequence,
                    ExpectedBehavior = "Run conveyor motor."
                }
            ],
            Variables:
            [
                new EngineeringVariable
                {
                    Symbol = "Start",
                    DataType = PlcDataType.Bool,
                    Direction = EngineeringVariableDirection.Input,
                    Address = "X99",
                    SourceRequirementIds = ["r1"]
                }
            ],
            Devices: Array.Empty<EngineeringDevice>(),
            StateMachines: Array.Empty<StateMachine>(),
            Interlocks: Array.Empty<InterlockDefinition>(),
            Alarms: Array.Empty<AlarmDefinition>(),
            ClarificationQuestions: Array.Empty<string>()));

        RequirementAnalysisResult result = await orchestrator.AnalyzeAsync(
            new RequirementAnalysisRequest(
                "Press Start to run.",
                ConfirmedAddresses: new Dictionary<string, string> { ["Start"] = "X0" }),
            provider);

        Assert.True(result.RequiresEngineerReview);
        Assert.False(result.NativeVendorArtifactGenerated);
        Assert.Equal("X0", Assert.Single(result.Project.Variables).Address);
        Assert.Equal("REQ-001", Assert.Single(result.Project.Requirements).Id);
    }

    [Fact]
    public void Plan_Lower_And_DirectGenerators_DelegateWithExistingBoundsAndFlags()
    {
        var orchestrator = new EngineeringOrchestrator();

        ControlProjectPlanResult plan = orchestrator.Plan(new ControlProjectPlanRequest(
            ProjectId: "orch-plan",
            ProjectName: "Orchestrator Plan",
            Requirements:
            [
                new EngineeringRequirement
                {
                    Id = "REQ-1",
                    Title = "Run motor",
                    SourceText = "Start runs motor",
                    Category = RequirementCategory.Sequence,
                    ExpectedBehavior = "Run motor"
                }
            ],
            AdditionalIoSignals:
            [
                new IoSignalSpec("Start", PlcDataType.Bool, EngineeringVariableDirection.Input, SourceRequirementIds: ["REQ-1"]),
                new IoSignalSpec("Run", PlcDataType.Bool, EngineeringVariableDirection.Output, SourceRequirementIds: ["REQ-1"])
            ]));

        Assert.False(plan.HasErrors);
        Assert.True(plan.RequiresEngineerReview);
        Assert.False(plan.NativeVendorArtifactGenerated);

        var request = new DeterministicGenerationRequest(
            "MAIN",
            [new LogicRungSpecification("R1", "Run", "Start", "Run", LadderElementKind.OutputCoil, ["REQ-1"])]);

        LadderGenerationResult ladder = orchestrator.GenerateLadder(plan.Project, request);
        StructuredTextGenerationResult st = orchestrator.GenerateStructuredText(plan.Project, request);
        Assert.True(ladder.Success);
        Assert.True(st.Success);
        Assert.Contains("Run := Start;", st.Source, StringComparison.Ordinal);

        EngineeringProject loweredSource = BuildTimedLoweringProject();
        StateMachineLoweringResult lowered = orchestrator.Lower(loweredSource, new StateMachineLoweringRequest("M1", "MAIN", ["REQ-1"], "sm"));
        Assert.True(lowered.Success);
        Assert.Equal("M1", lowered.CompiledMachineId);
    }

    [Fact]
    public void Compile_RequestMode_ProducesDeterministicLadderAndStructuredText_WithNonNativeFlags()
    {
        var orchestrator = new EngineeringOrchestrator();
        EngineeringProject project = BuildRequestProject();
        var request = new DeterministicGenerationRequest(
            "MAIN",
            [
                new LogicRungSpecification("R2", "Output", "Start AND NOT Stop", "Run", LadderElementKind.OutputCoil, ["REQ-1"]),
                new LogicRungSpecification("R1", "Aux", "Start", "Aux", LadderElementKind.OutputCoil, ["REQ-1"])
            ]);

        EngineeringCompileResult first = orchestrator.Compile(project, request: request);
        EngineeringCompileResult second = orchestrator.Compile(project, request: request);

        Assert.True(first.Success, FormatDiagnostics(first));
        Assert.True(second.Success, FormatDiagnostics(second));
        Assert.Equal(EngineeringCompilationMode.Request, first.Mode);
        Assert.Same(project, first.Project);
        Assert.Same(request, first.GenerationRequest);
        Assert.Equal(EngineeringJson.Serialize(first.Program), EngineeringJson.Serialize(second.Program));
        Assert.Equal(first.StructuredText, second.StructuredText);
        Assert.True(LadderValidator.Validate(first.Program!, first.Project!.Variables).Passed);
        Assert.Contains("Aux := Start;", first.StructuredText, StringComparison.Ordinal);
        Assert.Contains("Run := Start AND NOT Stop;", first.StructuredText, StringComparison.Ordinal);

        Assert.Null(first.CompiledMachineId);
        Assert.Empty(first.StateVariables);
        Assert.Empty(first.UncompiledObjectIds);
        Assert.Equal(0, first.UncompiledObjectCount);
        Assert.False(first.UncompiledObjectListTruncated);
        Assert.True(first.RequiresEngineerReview);
        Assert.False(first.RequiresSafetyReview);
        Assert.False(first.NativeVendorArtifactGenerated);
        Assert.False(first.VendorCompileExecuted);
        Assert.Equal(CapabilityStatus.Experimental, first.CapabilityStatus);
    }

    [Fact]
    public void Compile_LoweringMode_ProducesDeterministicArtifacts_RegardlessOfInputOrdering()
    {
        var orchestrator = new EngineeringOrchestrator();
        EngineeringProject original = BuildTimedLoweringProject();
        StateMachine originalMachine = original.StateMachines[0];
        var reordered = new EngineeringProject
        {
            ProjectId = original.ProjectId,
            Name = original.Name,
            TaskCycleMs = original.TaskCycleMs,
            Requirements = original.Requirements,
            Variables = original.Variables,
            Devices = original.Devices,
            Interlocks = original.Interlocks,
            Alarms = original.Alarms,
            StateMachines =
            [
                new StateMachine
                {
                    Id = originalMachine.Id,
                    Name = originalMachine.Name,
                    InitialStateId = originalMachine.InitialStateId,
                    PowerLossPolicy = originalMachine.PowerLossPolicy,
                    States = originalMachine.States.Reverse().ToArray(),
                    Transitions = originalMachine.Transitions.Reverse().ToArray()
                },
                original.StateMachines[1]
            ]
        };

        var lowering = new StateMachineLoweringRequest("M1", "MAIN", ["REQ-1"], "sm");

        EngineeringCompileResult first = orchestrator.Compile(original, lowering: lowering);
        EngineeringCompileResult repeated = orchestrator.Compile(original, lowering: lowering);
        EngineeringCompileResult reorderedResult = orchestrator.Compile(reordered, lowering: lowering);

        Assert.True(first.Success, FormatDiagnostics(first));
        Assert.True(repeated.Success, FormatDiagnostics(repeated));
        Assert.True(reorderedResult.Success, FormatDiagnostics(reorderedResult));
        Assert.Equal(EngineeringCompilationMode.Lowering, first.Mode);
        Assert.Equal(EngineeringJson.Serialize(first.Project), EngineeringJson.Serialize(repeated.Project));
        Assert.Equal(EngineeringJson.Serialize(first.Program), EngineeringJson.Serialize(repeated.Program));
        Assert.Equal(first.StructuredText, repeated.StructuredText);
        Assert.Equal(EngineeringJson.Serialize(first.Program), EngineeringJson.Serialize(reorderedResult.Program));
        Assert.Equal(first.StructuredText, reorderedResult.StructuredText);
        Assert.Equal(first.StateVariables, reorderedResult.StateVariables);
        Assert.True(LadderValidator.Validate(first.Program!, first.Project!.Variables).Passed);
        Assert.True(first.RequiresEngineerReview);
        Assert.False(first.NativeVendorArtifactGenerated);
        Assert.False(first.VendorCompileExecuted);
        Assert.Equal(CapabilityStatus.Experimental, first.CapabilityStatus);
    }

    [Fact]
    public void Compile_RejectsBothNullModes_AndBothNonNullModes_WithoutPartialArtifacts()
    {
        var orchestrator = new EngineeringOrchestrator();
        EngineeringProject project = BuildTimedLoweringProject();
        var request = new DeterministicGenerationRequest(
            "MAIN",
            [new LogicRungSpecification("R1", "Run", "Start", "Run", LadderElementKind.OutputCoil, ["REQ-1"])]);
        var lowering = new StateMachineLoweringRequest("M1", "MAIN", ["REQ-1"], "sm");

        EngineeringCompileResult neither = orchestrator.Compile(project, request: null, lowering: null);
        Assert.False(neither.Success);
        Assert.Null(neither.Mode);
        Assert.Null(neither.Project);
        Assert.Null(neither.Program);
        Assert.Null(neither.StructuredText);
        Assert.Null(neither.GenerationRequest);
        Assert.Empty(neither.StateVariables);
        Assert.Null(neither.CompiledMachineId);
        Assert.Contains(neither.Diagnostics, d => d.Code == "E_GENERATION_MODE" && d.Severity == DiagnosticSeverity.Error);
        Assert.True(neither.RequiresEngineerReview);
        Assert.False(neither.NativeVendorArtifactGenerated);
        Assert.False(neither.VendorCompileExecuted);
        Assert.Equal(CapabilityStatus.Experimental, neither.CapabilityStatus);

        EngineeringCompileResult both = orchestrator.Compile(project, request: request, lowering: lowering);
        Assert.False(both.Success);
        Assert.Null(both.Mode);
        Assert.Null(both.Project);
        Assert.Null(both.Program);
        Assert.Null(both.StructuredText);
        Assert.Null(both.GenerationRequest);
        Assert.Empty(both.StateVariables);
        Assert.Null(both.CompiledMachineId);
        Assert.Contains(both.Diagnostics, d => d.Code == "E_GENERATION_MODE" && d.Severity == DiagnosticSeverity.Error);
        Assert.True(both.RequiresEngineerReview);
        Assert.False(both.NativeVendorArtifactGenerated);
    }

    [Fact]
    public void Compile_RejectsNullProject_WithoutPartialArtifacts()
    {
        var orchestrator = new EngineeringOrchestrator();
        var request = new DeterministicGenerationRequest(
            "MAIN",
            [new LogicRungSpecification("R1", "Run", "Start", "Run", LadderElementKind.OutputCoil, ["REQ-1"])]);

        EngineeringCompileResult result = orchestrator.Compile(null!, request: request);

        Assert.False(result.Success);
        Assert.Equal(EngineeringCompilationMode.Request, result.Mode);
        Assert.Null(result.Project);
        Assert.Null(result.Program);
        Assert.Null(result.StructuredText);
        Assert.Contains(result.Diagnostics, d => d.Code == "GEN_PROJECT_REQUIRED" && d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public async Task OrchestratorMethods_RespectCancellationBetweenStages()
    {
        var orchestrator = new EngineeringOrchestrator();
        using var preCancelled = new CancellationTokenSource();
        preCancelled.Cancel();

        var analysisRequest = new RequirementAnalysisRequest("Start conveyor on button press.");
        var stubProvider = new StubRequirementProvider(RequirementAnalysisProposal.Empty);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            orchestrator.AnalyzeAsync(analysisRequest, stubProvider, preCancelled.Token));

        using var midStageCts = new CancellationTokenSource();
        var cancellingProvider = new CancellingRequirementProvider(midStageCts);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            orchestrator.AnalyzeAsync(analysisRequest, cancellingProvider, midStageCts.Token));

        var planRequest = new ControlProjectPlanRequest("p1", "Plan 1");
        Assert.ThrowsAny<OperationCanceledException>(() =>
            orchestrator.Plan(planRequest, preCancelled.Token));

        EngineeringProject project = BuildTimedLoweringProject();
        var genRequest = new DeterministicGenerationRequest(
            "MAIN",
            [new LogicRungSpecification("R1", "Run", "Start", "Run", LadderElementKind.OutputCoil, ["REQ-1"])]);
        var loweringRequest = new StateMachineLoweringRequest("M1", "MAIN", ["REQ-1"], "sm");

        Assert.ThrowsAny<OperationCanceledException>(() =>
            orchestrator.Lower(project, loweringRequest, preCancelled.Token));
        Assert.ThrowsAny<OperationCanceledException>(() =>
            orchestrator.GenerateLadder(project, genRequest, preCancelled.Token));
        Assert.ThrowsAny<OperationCanceledException>(() =>
            orchestrator.GenerateStructuredText(project, genRequest, preCancelled.Token));
        Assert.ThrowsAny<OperationCanceledException>(() =>
            orchestrator.Compile(project, request: genRequest, cancellationToken: preCancelled.Token));
        Assert.ThrowsAny<OperationCanceledException>(() =>
            orchestrator.Compile(project, lowering: loweringRequest, cancellationToken: preCancelled.Token));
    }

    [Fact]
    public void Compile_LoweringMode_PreservesCompiledMachineId_UncompiledScopeManifest_AndSafetyGate()
    {
        var orchestrator = new EngineeringOrchestrator();
        EngineeringProject source = BuildTimedLoweringProject();
        var projectWithSafety = new EngineeringProject
        {
            ProjectId = source.ProjectId,
            Name = source.Name,
            TaskCycleMs = source.TaskCycleMs,
            Requirements =
            [
                new EngineeringRequirement
                {
                    Id = "REQ-1",
                    Title = "Safe motor control",
                    Category = RequirementCategory.SafetyRelated,
                    SourceText = "Stop safely.",
                    ExpectedBehavior = "Stop motor."
                }
            ],
            Variables = source.Variables,
            Devices = source.Devices,
            Interlocks = source.Interlocks,
            Alarms = source.Alarms,
            StateMachines = source.StateMachines
        };

        EngineeringCompileResult compiled = orchestrator.Compile(
            projectWithSafety,
            lowering: new StateMachineLoweringRequest("M1", "MAIN", ["REQ-1"], "sm"));

        Assert.True(compiled.Success, FormatDiagnostics(compiled));
        Assert.Equal("M1", compiled.CompiledMachineId);
        Assert.Equal(
            ["alarm:ALM-1", "device:Motor", "interlock:ILK-1", "stateMachine:M2"],
            compiled.UncompiledObjectIds);
        Assert.Equal(4, compiled.UncompiledObjectCount);
        Assert.False(compiled.UncompiledObjectListTruncated);
        Assert.Contains(compiled.Diagnostics, d => d.Code == "LOWER_PARTIAL_SCOPE" && d.Severity == DiagnosticSeverity.Warning);
        Assert.NotEmpty(compiled.StateVariables);
        Assert.True(compiled.RequiresEngineerReview);
        Assert.True(compiled.RequiresSafetyReview);
        Assert.False(compiled.NativeVendorArtifactGenerated);
        Assert.False(compiled.VendorCompileExecuted);
        Assert.Equal(CapabilityStatus.Experimental, compiled.CapabilityStatus);

        foreach (string propertyName in new[]
        {
            nameof(EngineeringCompileResult.RequiresEngineerReview),
            nameof(EngineeringCompileResult.NativeVendorArtifactGenerated),
            nameof(EngineeringCompileResult.VendorCompileExecuted),
            nameof(EngineeringCompileResult.CapabilityStatus)
        })
        {
            var property = typeof(EngineeringCompileResult).GetProperty(propertyName);
            Assert.NotNull(property);
            Assert.False(property!.CanWrite);
            Assert.Null(property.SetMethod);
        }

        var baseProject = BuildRequestProject();
        var overflowInterlocks = Enumerable.Range(0, 101)
            .Select(i => new InterlockDefinition { Id = $"I{i:D3}", Name = "Interlock", Condition = "Stop" })
            .ToArray();
        var boundedProject = new EngineeringProject
        {
            ProjectId = baseProject.ProjectId,
            Name = baseProject.Name,
            TaskCycleMs = baseProject.TaskCycleMs,
            Requirements = baseProject.Requirements,
            Variables = baseProject.Variables,
            Interlocks = overflowInterlocks,
            StateMachines =
            [
                new StateMachine
                {
                    Id = "M1",
                    Name = "M1",
                    InitialStateId = "Idle",
                    States = [new StateDefinition { Id = "Idle", Name = "Idle" }]
                }
            ]
        };

        EngineeringCompileResult truncated = orchestrator.Compile(
            boundedProject,
            lowering: new StateMachineLoweringRequest("M1", "MAIN", ["REQ-1"], "sm"));

        Assert.True(truncated.Success, FormatDiagnostics(truncated));
        Assert.Equal(101, truncated.UncompiledObjectCount);
        Assert.Equal(100, truncated.UncompiledObjectIds.Count);
        Assert.True(truncated.UncompiledObjectListTruncated);
        Assert.Contains(truncated.Diagnostics, d => d.Code == "LOWER_PARTIAL_SCOPE");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(20)]
    [InlineData(DeterministicLogicGenerator.MaximumTimerPresetMs)]
    public void Compile_RequestMode_AcceptsTonPresetBoundaries_AndSimulatesExactExpiry(int presetMs)
    {
        var orchestrator = new EngineeringOrchestrator();
        EngineeringProject project = BuildRequestProject();
        var request = new DeterministicGenerationRequest("MAIN", Array.Empty<LogicRungSpecification>())
        {
            Timers =
            [
                new LogicTimerOnSpecification("T1", "Start delay", "Start", "TonDelay", "Aux", presetMs, ["REQ-1"])
            ]
        };

        EngineeringCompileResult compiled = orchestrator.Compile(project, request: request);

        Assert.True(compiled.Success, FormatDiagnostics(compiled));
        Assert.NotNull(compiled.Program);
        Assert.NotNull(compiled.StructuredText);
        Assert.Contains($"TonDelay : TON;", compiled.StructuredText, StringComparison.Ordinal);
        Assert.Contains($"T#{presetMs}ms", compiled.StructuredText, StringComparison.Ordinal);

        var timerNode = Assert.Single(compiled.Program!.Networks.SelectMany(n => n.Nodes), n => n.Kind == LadderElementKind.TimerOn);
        Assert.Equal(presetMs.ToString(System.Globalization.CultureInfo.InvariantCulture), timerNode.Parameters["presetMs"]);

        if (presetMs <= 20)
        {
            SimulationResult sim = LadderSimulator.Run(compiled.Program, new VerificationScenario
            {
                ScenarioId = $"ton-boundary-{presetMs}",
                CycleMs = 10,
                DurationMs = 40,
                Steps = [new ScenarioStep { AtMs = 10, SetInputs = new Dictionary<string, bool> { ["Start"] = true } }],
                Assertions = presetMs == 1
                    ? [new ScenarioAssertion { AtMs = 10, Variable = "Aux", Expected = false }, new ScenarioAssertion { AtMs = 20, Variable = "Aux", Expected = true }]
                    : [new ScenarioAssertion { AtMs = 20, Variable = "Aux", Expected = false }, new ScenarioAssertion { AtMs = 30, Variable = "Aux", Expected = true }]
            }, compiled.Project!.Variables);

            Assert.True(sim.Passed, string.Join("; ", sim.Diagnostics.Select(d => d.Message)));
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(DeterministicLogicGenerator.MaximumTimerPresetMs + 1)]
    public void Compile_RequestMode_RejectsOutOfRangeTonPreset_WithoutPartialSuccess(int presetMs)
    {
        var orchestrator = new EngineeringOrchestrator();
        EngineeringProject project = BuildRequestProject();
        var request = new DeterministicGenerationRequest(
            "MAIN",
            [new LogicRungSpecification("R1", "Valid rung", "Start", "Run", LadderElementKind.OutputCoil, ["REQ-1"])])
        {
            Timers =
            [
                new LogicTimerOnSpecification("T1", "Bad timer", "Start", "TonDelay", "Aux", presetMs, ["REQ-1"])
            ]
        };

        EngineeringCompileResult compiled = orchestrator.Compile(project, request: request);

        Assert.False(compiled.Success);
        Assert.Null(compiled.Project);
        Assert.Null(compiled.Program);
        Assert.Null(compiled.StructuredText);
        Assert.Null(compiled.GenerationRequest);
        Assert.Contains(compiled.Diagnostics, d => d.Code == "GEN_TIMER_PRESET" && d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void Compile_RequestMode_WhenStructuredTextFailsAfterLadderSucceeds_ReturnsNoPartialSuccess()
    {
        var orchestrator = new EngineeringOrchestrator();
        var project = new EngineeringProject
        {
            ProjectId = "st-fail-no-partial",
            Name = "ST Failure No Partial",
            Requirements = [new EngineeringRequirement { Id = "REQ-1", Title = "Run", Category = RequirementCategory.Sequence }],
            Variables =
            [
                new EngineeringVariable { Symbol = "Start", DataType = PlcDataType.Bool, Direction = EngineeringVariableDirection.Input },
                new EngineeringVariable
                {
                    Symbol = "Run",
                    DataType = PlcDataType.Bool,
                    Direction = EngineeringVariableDirection.Output,
                    InitialValue = JsonSerializer.SerializeToElement(42)
                }
            ]
        };
        var request = new DeterministicGenerationRequest(
            "MAIN",
            [new LogicRungSpecification("R1", "Run", "Start", "Run", LadderElementKind.OutputCoil, ["REQ-1"])]);

        // Prove baseline asymmetry: standalone Ladder succeeds while ST rejects non-Boolean initial value.
        LadderGenerationResult standaloneLadder = orchestrator.GenerateLadder(project, request);
        StructuredTextGenerationResult standaloneSt = orchestrator.GenerateStructuredText(project, request);
        Assert.True(standaloneLadder.Success);
        Assert.False(standaloneSt.Success);

        EngineeringCompileResult compiled = orchestrator.Compile(project, request: request);

        Assert.False(compiled.Success);
        Assert.Equal(EngineeringCompilationMode.Request, compiled.Mode);
        Assert.Null(compiled.Project);
        Assert.Null(compiled.Program);
        Assert.Null(compiled.StructuredText);
        Assert.Null(compiled.GenerationRequest);
        Assert.Contains(compiled.Diagnostics, d => d.Code == "GEN_INITIAL_VALUE_UNSUPPORTED" && d.Severity == DiagnosticSeverity.Error);
    }

    [Theory]
    [InlineData(20)]
    [InlineData(StateMachineLowerer.MaximumTimeoutMs)]
    public void Compile_LoweringMode_AcceptsTonBoundaries_AndSimulatesExactExpiry(int timeoutMs)
    {
        var orchestrator = new EngineeringOrchestrator();
        EngineeringProject project = BuildTimedLoweringProject(timeoutMs);

        EngineeringCompileResult compiled = orchestrator.Compile(
            project,
            lowering: new StateMachineLoweringRequest("M1", "MAIN", ["REQ-1"], "sm"));

        Assert.True(compiled.Success, FormatDiagnostics(compiled));
        Assert.NotNull(compiled.Project);
        Assert.NotNull(compiled.Program);
        Assert.NotNull(compiled.StructuredText);
        Assert.Contains($"T#{timeoutMs}ms", compiled.StructuredText, StringComparison.Ordinal);

        if (timeoutMs == 20)
        {
            SimulationResult sim = LadderSimulator.Run(compiled.Program!, new VerificationScenario
            {
                ScenarioId = "lowering-ton-boundary",
                CycleMs = 10,
                DurationMs = 40,
                Steps = [new ScenarioStep { AtMs = 10, SetInputs = new Dictionary<string, bool> { ["Start"] = true } }],
                Assertions =
                [
                    new ScenarioAssertion { AtMs = 20, Variable = compiled.StateVariables["Starting"], Expected = true },
                    new ScenarioAssertion { AtMs = 20, Variable = compiled.StateVariables["Fault"], Expected = false },
                    new ScenarioAssertion { AtMs = 30, Variable = compiled.StateVariables["Fault"], Expected = true },
                    new ScenarioAssertion { AtMs = 30, Variable = "Run", Expected = false }
                ]
            }, compiled.Project!.Variables);

            Assert.True(sim.Passed, string.Join("; ", sim.Diagnostics.Select(d => d.Message)));
        }
    }

    [Theory]
    [InlineData(0, "LOWER_TIMEOUT_INVALID")]
    [InlineData(-1, "LOWER_TIMEOUT_INVALID")]
    [InlineData(StateMachineLowerer.MaximumTimeoutMs + 1, "LOWER_TIMEOUT_BUDGET")]
    public void Compile_LoweringMode_RejectsOutOfRangeTonTimeout_WithoutPartialSuccess(int timeoutMs, string expectedCode)
    {
        var orchestrator = new EngineeringOrchestrator();
        EngineeringProject project = BuildTimedLoweringProject(timeoutMs);

        EngineeringCompileResult compiled = orchestrator.Compile(
            project,
            lowering: new StateMachineLoweringRequest("M1", "MAIN", ["REQ-1"], "sm"));

        Assert.False(compiled.Success);
        Assert.Equal(EngineeringCompilationMode.Lowering, compiled.Mode);
        Assert.Null(compiled.Project);
        Assert.Null(compiled.Program);
        Assert.Null(compiled.StructuredText);
        Assert.Null(compiled.GenerationRequest);
        Assert.Empty(compiled.StateVariables);
        Assert.Null(compiled.CompiledMachineId);
        Assert.Empty(compiled.UncompiledObjectIds);
        Assert.Equal(0, compiled.UncompiledObjectCount);
        Assert.False(compiled.UncompiledObjectListTruncated);
        Assert.Contains(compiled.Diagnostics, d => d.Code == expectedCode && d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void Compile_LoweringMode_RejectsTimedInitialState_WithoutPartialSuccess()
    {
        var orchestrator = new EngineeringOrchestrator();
        var project = new EngineeringProject
        {
            ProjectId = "timed-initial",
            Name = "Timed Initial State",
            TaskCycleMs = 10,
            Requirements = [new EngineeringRequirement { Id = "REQ-1", Title = "Timeout", Category = RequirementCategory.Timing }],
            Variables =
            [
                new EngineeringVariable { Symbol = "Start", DataType = PlcDataType.Bool, Direction = EngineeringVariableDirection.Input },
                new EngineeringVariable { Symbol = "Run", DataType = PlcDataType.Bool, Direction = EngineeringVariableDirection.Output }
            ],
            StateMachines =
            [
                new StateMachine
                {
                    Id = "M1",
                    Name = "M1",
                    InitialStateId = "Idle",
                    States =
                    [
                        new StateDefinition { Id = "Idle", Name = "Idle", DuringActions = ["Run := TRUE"] },
                        new StateDefinition { Id = "Fault", Name = "Fault", DuringActions = ["Run := FALSE"], IsFault = true }
                    ],
                    Transitions =
                    [
                        new StateTransition { Id = "t1", FromStateId = "Idle", ToStateId = "Fault", Condition = "Start", TimeoutMs = 20, Priority = 1 }
                    ]
                }
            ]
        };

        EngineeringCompileResult compiled = orchestrator.Compile(
            project,
            lowering: new StateMachineLoweringRequest("M1", "MAIN", ["REQ-1"], "sm"));

        Assert.False(compiled.Success);
        Assert.Null(compiled.Project);
        Assert.Null(compiled.Program);
        Assert.Null(compiled.StructuredText);
        Assert.Contains(compiled.Diagnostics, d => d.Code == "LOWER_TIMED_INITIAL_STATE" && d.Severity == DiagnosticSeverity.Error);
    }

    private static EngineeringProject BuildRequestProject() => new()
    {
        ProjectId = "orch-req",
        Name = "Orchestrator Request Project",
        TaskCycleMs = 10,
        Requirements =
        [
            new EngineeringRequirement
            {
                Id = "REQ-1",
                Title = "Run motor",
                SourceText = "Start runs motor",
                Category = RequirementCategory.Sequence,
                ExpectedBehavior = "Run motor"
            }
        ],
        Variables =
        [
            new EngineeringVariable { Symbol = "Start", DataType = PlcDataType.Bool, Direction = EngineeringVariableDirection.Input },
            new EngineeringVariable { Symbol = "Stop", DataType = PlcDataType.Bool, Direction = EngineeringVariableDirection.Input },
            new EngineeringVariable { Symbol = "Run", DataType = PlcDataType.Bool, Direction = EngineeringVariableDirection.Output },
            new EngineeringVariable { Symbol = "Aux", DataType = PlcDataType.Bool, Direction = EngineeringVariableDirection.Internal }
        ]
    };

    private static EngineeringProject BuildTimedLoweringProject(int timeoutMs = 20) => new()
    {
        ProjectId = "orch-lowering",
        Name = "Orchestrator Lowering Project",
        TaskCycleMs = 10,
        Requirements =
        [
            new EngineeringRequirement
            {
                Id = "REQ-1",
                Title = "Motor start with timeout",
                SourceText = "Start motor with feedback timeout.",
                Category = RequirementCategory.Timing,
                ExpectedBehavior = "Fault if feedback missing."
            }
        ],
        Variables =
        [
            new EngineeringVariable { Symbol = "Start", DataType = PlcDataType.Bool, Direction = EngineeringVariableDirection.Input },
            new EngineeringVariable { Symbol = "Feedback", DataType = PlcDataType.Bool, Direction = EngineeringVariableDirection.Input },
            new EngineeringVariable { Symbol = "Reset", DataType = PlcDataType.Bool, Direction = EngineeringVariableDirection.Input },
            new EngineeringVariable { Symbol = "Stop", DataType = PlcDataType.Bool, Direction = EngineeringVariableDirection.Input },
            new EngineeringVariable { Symbol = "Run", DataType = PlcDataType.Bool, Direction = EngineeringVariableDirection.Output }
        ],
        Devices =
        [
            new EngineeringDevice { Id = "Motor", Name = "Motor", CommandVariables = ["Run"], FeedbackVariables = ["Feedback"], TimeoutMs = 20 }
        ],
        Interlocks =
        [
            new InterlockDefinition { Id = "ILK-1", Name = "External stop", Condition = "Stop" }
        ],
        Alarms =
        [
            new AlarmDefinition { Id = "ALM-1", Name = "External fault", Trigger = "Stop" }
        ],
        StateMachines =
        [
            new StateMachine
            {
                Id = "M1",
                Name = "Motor controller",
                InitialStateId = "Idle",
                PowerLossPolicy = "cold_start_idle",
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
                    new StateTransition { Id = "timeout", FromStateId = "Starting", ToStateId = "Fault", Condition = "NOT Feedback", TimeoutMs = timeoutMs, Priority = 2 },
                    new StateTransition { Id = "reset", FromStateId = "Fault", ToStateId = "Idle", Condition = "Reset AND NOT Start", Priority = 1 }
                ]
            },
            new StateMachine
            {
                Id = "M2",
                Name = "Secondary controller",
                InitialStateId = "Idle",
                States = [new StateDefinition { Id = "Idle", Name = "Idle" }]
            }
        ]
    };

    private static string FormatDiagnostics(EngineeringCompileResult result)
        => string.Join("; ", result.Diagnostics.Select(d => $"{d.Code}: {d.Message}"));

    private sealed class StubRequirementProvider(RequirementAnalysisProposal proposal) : IRequirementAnalysisProvider
    {
        public Task<RequirementAnalysisProposal> ProposeAsync(
            RequirementAnalysisRequest request,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(proposal);
        }
    }

    private sealed class CancellingRequirementProvider(CancellationTokenSource cts) : IRequirementAnalysisProvider
    {
        public Task<RequirementAnalysisProposal> ProposeAsync(
            RequirementAnalysisRequest request,
            CancellationToken cancellationToken = default)
        {
            cts.Cancel();
            return Task.FromResult(RequirementAnalysisProposal.Empty);
        }
    }
}
