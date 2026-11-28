using PlcMcp.Contracts.Models;
using PlcMcp.Engineering.Analyzers;
using PlcMcp.Engineering.Domain;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Models;

namespace PlcMcp.Engineering.Tests;

public sealed class EngineeringStaticAnalyzerTests
{
    [Fact]
    public void ReportsAllRulesAndExplicitlyMarksRulesThatCannotBeProven()
    {
        var result = EngineeringStaticAnalyzer.Analyze(new EngineeringStaticAnalysisRequest(Project()));

        Assert.True(result.Passed);
        Assert.Equal(15, result.Rules.Count);
        Assert.Equal(EngineeringStaticRuleStatus.NotEvaluated, Rule(result, "STATIC003").Status);
        Assert.Equal(EngineeringStaticRuleStatus.NotEvaluated, Rule(result, "STATIC006").Status);
        Assert.Equal(EngineeringStaticRuleStatus.NotEvaluated, Rule(result, "STATIC010").Status);
        Assert.Equal(EngineeringStaticRuleStatus.NotEvaluated, Rule(result, "STATIC011").Status);
        Assert.Equal(EngineeringStaticRuleStatus.NotEvaluated, Rule(result, "STATIC014").Status);
        Assert.Equal(EngineeringStaticRuleStatus.NotEvaluated, Rule(result, "STATIC015").Status);
    }

    [Fact]
    public void ReportsDuplicatePhysicalAddressesAndDoesNotInferUnboundDeploymentIntent()
    {
        var project = WithVariables(Project(),
            new EngineeringVariable { Symbol = "InputA", DataType = PlcDataType.Bool, Direction = EngineeringVariableDirection.Input },
            new EngineeringVariable { Symbol = "OutputA", DataType = PlcDataType.Bool, Direction = EngineeringVariableDirection.Output, Address = "Y0" },
            new EngineeringVariable { Symbol = "OutputB", DataType = PlcDataType.Bool, Direction = EngineeringVariableDirection.Output, Address = " y0 " });

        var result = EngineeringStaticAnalyzer.Analyze(new EngineeringStaticAnalysisRequest(project));

        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == "E_STATIC_DUPLICATE_ADDRESS");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Code == "E_STATIC_UNBOUND_IO_ADDRESS");
        Assert.Equal(EngineeringStaticRuleStatus.NotEvaluated, Rule(result, "STATIC003").Status);
    }

    [Fact]
    public void UsesLadderValidatorForUndeclaredOperandsAndTypeMismatch()
    {
        EngineeringProject project = WithVariables(Project(),
            new EngineeringVariable { Symbol = "Numeric", DataType = PlcDataType.Int16 });
        LadderProgram program = Program(Network("N1",
            new LadderNode { Id = "unknown", Kind = LadderElementKind.OutputCoil, Variable = "Missing" },
            new LadderNode { Id = "wrong-type", Kind = LadderElementKind.NormallyOpenContact, Variable = "Numeric" }));

        EngineeringStaticAnalysisResult result = EngineeringStaticAnalyzer.Analyze(new EngineeringStaticAnalysisRequest(project, program));

        Assert.False(result.Passed);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == "E_UNKNOWN_VARIABLE");
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == "E_TYPE_MISMATCH");
        Assert.Equal(1, Rule(result, "STATIC001").FindingCount);
        Assert.Equal(1, Rule(result, "STATIC002").FindingCount);
    }

    [Fact]
    public void WarnsWhenOutputHasWritersInMultipleNetworks()
    {
        EngineeringProject project = WithVariables(Project(),
            new EngineeringVariable { Symbol = "Run", DataType = PlcDataType.Bool, Direction = EngineeringVariableDirection.Output });
        LadderProgram program = Program(
            Network("N1", new LadderNode { Id = "coil1", Kind = LadderElementKind.OutputCoil, Variable = "Run" }),
            Network("N2", new LadderNode { Id = "coil2", Kind = LadderElementKind.OutputCoil, Variable = "Run" }));

        EngineeringStaticAnalysisResult result = EngineeringStaticAnalyzer.Analyze(new EngineeringStaticAnalysisRequest(project, program));

        Assert.True(result.Passed);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == "E_STATIC_MULTIPLE_NETWORK_WRITERS" && diagnostic.Severity == DiagnosticSeverity.Warning);
        Assert.Equal(1, Rule(result, "STATIC005").FindingCount);
    }

    [Fact]
    public void ChecksTimerPresetAndMarksInstanceReuseAsUnverifiable()
    {
        EngineeringProject project = WithVariables(Project(), new EngineeringVariable { Symbol = "TimerDone", DataType = PlcDataType.Bool });
        LadderProgram program = Program(Network("N1",
            new LadderNode { Id = "ton1", Kind = LadderElementKind.TimerOn, Variable = "TimerDone" },
            new LadderNode
            {
                Id = "ton2",
                Kind = LadderElementKind.TimerOn,
                Variable = "TimerDone",
                Parameters = new Dictionary<string, string> { ["presetMs"] = "250" }
            }));

        EngineeringStaticAnalysisResult result = EngineeringStaticAnalyzer.Analyze(new EngineeringStaticAnalysisRequest(project, program));

        Assert.False(result.Passed);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == "E_STATIC_TIMER_PRESET_REQUIRED");
        Assert.Equal(EngineeringStaticRuleStatus.NotEvaluated, Rule(result, "STATIC007").Status);
        Assert.Equal(1, Rule(result, "STATIC007").FindingCount);
        Assert.Contains("instance identifier", Rule(result, "STATIC007").Note, StringComparison.Ordinal);
    }

    [Fact]
    public void DetectsMissingFaultStateAndUnreachableStateFromTransitionGraph()
    {
        EngineeringProject project = WithStateMachines(Project(), new StateMachine
        {
            Id = "sequence",
            InitialStateId = "Idle",
            States = new[]
            {
                new StateDefinition { Id = "Idle" },
                new StateDefinition { Id = "Running" },
                new StateDefinition { Id = "Orphan" }
            },
            Transitions = new[] { new StateTransition { Id = "start", FromStateId = "Idle", ToStateId = "Running", Condition = "start" } }
        });

        EngineeringStaticAnalysisResult result = EngineeringStaticAnalyzer.Analyze(new EngineeringStaticAnalysisRequest(project));

        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == "E_STATIC_FAULT_STATE_MISSING");
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == "E_STATIC_STATE_UNREACHABLE" && diagnostic.Path.EndsWith("[Orphan]", StringComparison.Ordinal));
    }

    [Fact]
    public void DetectsMissingDeviceFeedbackTimeoutAndAlarmResetCondition()
    {
        EngineeringProject project = WithAlarms(WithDevices(Project(), new EngineeringDevice
        {
            Id = "motor",
            CommandVariables = new[] { "Run" },
            FeedbackVariables = new[] { "Running" }
        }), new AlarmDefinition { Id = "overload", Trigger = "Overload", RequiresReset = true });

        EngineeringStaticAnalysisResult result = EngineeringStaticAnalyzer.Analyze(new EngineeringStaticAnalysisRequest(project));

        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == "E_STATIC_FEEDBACK_TIMEOUT_MISSING" && diagnostic.Severity == DiagnosticSeverity.Warning);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == "E_STATIC_FAULT_RESET_UNCLEAR");
    }

    [Fact]
    public void EvaluatesRequirementCoverageOnlyWhenTestLinksAreProvided()
    {
        EngineeringProject project = WithRequirements(Project(), new EngineeringRequirement { Id = "REQ-1", Title = "Start" });

        EngineeringStaticAnalysisResult unspecified = EngineeringStaticAnalyzer.Analyze(new EngineeringStaticAnalysisRequest(project));
        EngineeringStaticAnalysisResult tested = EngineeringStaticAnalyzer.Analyze(new EngineeringStaticAnalysisRequest(project, TestedRequirementIds: Array.Empty<string>()));
        EngineeringStaticAnalysisResult covered = EngineeringStaticAnalyzer.Analyze(new EngineeringStaticAnalysisRequest(project, TestedRequirementIds: new[] { "REQ-1" }));

        Assert.Equal(EngineeringStaticRuleStatus.NotEvaluated, Rule(unspecified, "STATIC014").Status);
        Assert.Contains(tested.Diagnostics, diagnostic => diagnostic.Code == "E_STATIC_REQUIREMENT_WITHOUT_TEST");
        Assert.DoesNotContain(covered.Diagnostics, diagnostic => diagnostic.Code == "E_STATIC_REQUIREMENT_WITHOUT_TEST");
        Assert.Equal(EngineeringStaticRuleStatus.Evaluated, Rule(covered, "STATIC014").Status);
    }

    [Fact]
    public void ChecksNetworkRequirementTraceAndRejectsUnknownTraceIds()
    {
        EngineeringProject project = WithRequirements(Project(), new EngineeringRequirement { Id = "REQ-1", Title = "Start" });
        LadderProgram missing = Program(Network("N1", new LadderNode { Id = "coil", Kind = LadderElementKind.RungComment }));
        LadderProgram unknown = Program(Network("N1", new LadderNode
        {
            Id = "coil",
            Kind = LadderElementKind.RungComment,
            SourceRequirementIds = new[] { "REQ-404" }
        }));

        var missingResult = EngineeringStaticAnalyzer.Analyze(new EngineeringStaticAnalysisRequest(project, missing));
        var unknownResult = EngineeringStaticAnalyzer.Analyze(new EngineeringStaticAnalysisRequest(project, unknown));

        Assert.Contains(missingResult.Diagnostics, diagnostic => diagnostic.Code == "E_STATIC_NETWORK_TRACE_MISSING");
        Assert.Contains(unknownResult.Diagnostics, diagnostic => diagnostic.Code == "E_STATIC_NETWORK_TRACE_UNKNOWN_REQUIREMENT");
    }

    [Fact]
    public void ProducesDeterministicDiagnosticsAndRuleOrder()
    {
        LadderProgram program = Program(
            Network("N2", new LadderNode { Id = "b", Kind = LadderElementKind.OutputCoil, Variable = "Run" }),
            Network("N1", new LadderNode { Id = "a", Kind = LadderElementKind.OutputCoil, Variable = "Run" }));

        EngineeringStaticAnalysisResult first = EngineeringStaticAnalyzer.Analyze(new EngineeringStaticAnalysisRequest(Project(), program));
        EngineeringStaticAnalysisResult second = EngineeringStaticAnalyzer.Analyze(new EngineeringStaticAnalysisRequest(Project(), program));

        Assert.Equal(first.Diagnostics, second.Diagnostics);
        Assert.Equal(first.Rules, second.Rules);
        Assert.Equal(Enumerable.Range(1, 15).Select(index => $"STATIC{index:000}"), first.Rules.Select(rule => rule.Code));
    }

    private static EngineeringStaticRuleAssessment Rule(EngineeringStaticAnalysisResult result, string code)
        => Assert.Single(result.Rules, rule => rule.Code == code);

    private static EngineeringProject Project() => new()
    {
        ProjectId = "project",
        Name = "Project"
    };

    private static EngineeringProject WithVariables(EngineeringProject project, params EngineeringVariable[] variables)
        => new()
        {
            ProjectId = project.ProjectId,
            Name = project.Name,
            Requirements = project.Requirements,
            Variables = variables,
            Devices = project.Devices,
            StateMachines = project.StateMachines,
            Interlocks = project.Interlocks,
            Alarms = project.Alarms
        };

    private static EngineeringProject WithRequirements(EngineeringProject project, params EngineeringRequirement[] requirements)
        => new()
        {
            ProjectId = project.ProjectId,
            Name = project.Name,
            Requirements = requirements,
            Variables = project.Variables,
            Devices = project.Devices,
            StateMachines = project.StateMachines,
            Interlocks = project.Interlocks,
            Alarms = project.Alarms
        };

    private static EngineeringProject WithDevices(EngineeringProject project, params EngineeringDevice[] devices)
        => new()
        {
            ProjectId = project.ProjectId,
            Name = project.Name,
            Requirements = project.Requirements,
            Variables = project.Variables.Select(variable => variable.Symbol)
                .Concat(devices.SelectMany(device => device.CommandVariables.Concat(device.FeedbackVariables)))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(symbol => new EngineeringVariable { Symbol = symbol, DataType = PlcDataType.Bool }).ToArray(),
            Devices = devices,
            StateMachines = project.StateMachines,
            Interlocks = project.Interlocks,
            Alarms = project.Alarms
        };

    private static EngineeringProject WithStateMachines(EngineeringProject project, params StateMachine[] machines)
        => new()
        {
            ProjectId = project.ProjectId,
            Name = project.Name,
            Requirements = project.Requirements,
            Variables = project.Variables,
            Devices = project.Devices,
            StateMachines = machines,
            Interlocks = project.Interlocks,
            Alarms = project.Alarms
        };

    private static EngineeringProject WithAlarms(EngineeringProject project, params AlarmDefinition[] alarms)
        => new()
        {
            ProjectId = project.ProjectId,
            Name = project.Name,
            Requirements = project.Requirements,
            Variables = project.Variables,
            Devices = project.Devices,
            StateMachines = project.StateMachines,
            Interlocks = project.Interlocks,
            Alarms = alarms
        };

    private static LadderProgram Program(params LadderNetwork[] networks)
        => new() { ProgramId = "MAIN", Networks = networks };

    private static LadderNetwork Network(string id, params LadderNode[] nodes)
        => new() { Id = id, Nodes = nodes };
}
