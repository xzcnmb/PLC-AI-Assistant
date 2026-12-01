using System.Text.Json;
using PlcMcp.Engineering.Generators.StateMachine;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Models;
using PlcMcp.Engineering.Projects;
using PlcMcp.Engineering.Ladder.Validation;
using Xunit;

namespace PlcMcp.Engineering.Tests.Generators.StateMachine;

/// <summary>
/// Behaviour tests for <see cref="StateMachineLadderGenerator"/>: the emitted ladder is not only inspected structurally
/// (wiring, IR contract, JSON round-trip) but executed by a minimal scan interpreter built on
/// <see cref="LadderConditionGraph.ReduceAll"/>, so the state semantics (set before reset, priority arbitration,
/// initial state, state number mapping) are proven scan by scan.
/// </summary>
public class StateMachineLadderGeneratorTests
{
    // ---- machines under test ---------------------------------------------------------------

    private static StateDefinition State(string id, string name) => new() { Id = id, Name = name };

    private static StateTransition Transition(string id, string from, string to, string condition, int priority = 100)
        => new() { Id = id, FromStateId = from, ToStateId = to, Condition = condition, Priority = priority };

    /// <summary>Two states, start/stop latch: S1 --Start &amp;&amp; !Stop--> S2 --Stop--> S1.</summary>
    private static StateMachineDefinition MotorMachine() => new()
    {
        Id = "SM1",
        Name = "Motor start/stop",
        StateVariable = "MotorStep",
        InitialStateId = "S1",
        States = [State("S1", "Stopped"), State("S2", "Running")],
        Transitions =
        [
            Transition("T1", "S1", "S2", "Start && !Stop"),
            Transition("T2", "S2", "S1", "Stop")
        ],
        SourceRequirementIds = ["R-010"]
    };

    /// <summary>Three states in sequence plus a priority conflict out of S2 (T2 beats T3).</summary>
    private static StateMachineDefinition SequenceMachine() => new()
    {
        Id = "SM2",
        Name = "Sequential control",
        StateVariable = "SeqStep",
        InitialStateId = "S1",
        States = [State("S1", "Step1"), State("S2", "Step2"), State("S3", "Step3")],
        Transitions =
        [
            Transition("T1", "S1", "S2", "Start"),
            Transition("T2", "S2", "S3", "Sensor1", priority: 10),
            Transition("T3", "S2", "S1", "Sensor1 && Stop", priority: 20),
            Transition("T4", "S3", "S1", "Reset")
        ]
    };

    // ---- shape ------------------------------------------------------------------------------

    [Fact]
    public void GeneratesOneEntryAndOneResetNetworkPerStateWithCoil()
    {
        var result = StateMachineLadderGenerator.Generate(MotorMachine());

        Assert.False(result.HasErrors);
        Assert.Equal("SM1_LD", result.Program.ProgramId);
        Assert.Equal("Motor start/stop", result.Program.Title);
        Assert.Equal(LadderIrSchema.Version, result.Program.SchemaVersion);

        // Entry section first (state declaration order), reset section afterwards - the scan order is the contract.
        Assert.Equal(["NET_SET_001", "NET_SET_002", "NET_RST_001", "NET_RST_002"],
            result.Program.Networks.Select(n => n.Id));
        Assert.Equal(["SET Stopped", "SET Running", "RESET Stopped", "RESET Running"],
            result.Program.Networks.Select(n => n.Title));

        Assert.All(result.Program.Networks, n => Assert.Contains(n.Elements, e => e is SetCoil or ResetCoil));
        Assert.All(result.Program.Networks, AssertNetworkWellFormed);
    }

    [Fact]
    public void DeclaresOneBoolFlagPerStateAndOnlyTheInitialStateStartsTrue()
    {
        var result = StateMachineLadderGenerator.Generate(MotorMachine());

        var flags = result.Variables.Where(v => v.DataType == "BOOL").ToList();
        Assert.Equal(["MotorStep_Stopped", "MotorStep_Running"], flags.Select(v => v.Name));
        Assert.Equal("true", flags[0].InitialValue);
        Assert.Null(flags[1].InitialValue);
        Assert.All(flags, v => Assert.Equal(VariableKind.Internal, v.Kind));
        Assert.All(flags, v => Assert.Equal(["R-010"], v.SourceRequirementIds));
        // The INT state variable is only declared when the state number mapping is requested.
        Assert.DoesNotContain(result.Variables, v => v.Name == "MotorStep");
    }

    [Fact]
    public void EntryNetworkUsesSourceFlagAndResetNetworkUsesOwnFlag()
    {
        var result = StateMachineLadderGenerator.Generate(MotorMachine());

        var enter = result.Program.Networks.Single(n => n.Id == "NET_SET_002");
        Assert.Contains(enter.Elements, e => e is NormallyOpenContact { Variable: "MotorStep_Stopped" });
        Assert.Contains(enter.Elements, e => e is NormallyOpenContact { Variable: "Start" });
        Assert.Contains(enter.Elements, e => e is NormallyClosedContact { Variable: "Stop" });
        Assert.Contains(enter.Elements, e => e is SetCoil { Variable: "MotorStep_Running" });

        var leave = result.Program.Networks.Single(n => n.Id == "NET_RST_002");
        Assert.Contains(leave.Elements, e => e is NormallyOpenContact { Variable: "MotorStep_Running" });
        Assert.Contains(leave.Elements, e => e is NormallyOpenContact { Variable: "Stop" });
        Assert.Contains(leave.Elements, e => e is ResetCoil { Variable: "MotorStep_Running" });

        Assert.Contains("MotorStep_Stopped", enter.Comment);
        Assert.Contains("Start", enter.Comment);
    }

    [Fact]
    public void CommentTracesTheReducedBooleanCondition()
    {
        var result = StateMachineLadderGenerator.Generate(MotorMachine());

        var enter = result.Program.Networks.Single(n => n.Id == "NET_SET_002");
        Assert.Contains("MotorStep_Stopped AND Start AND NOT Stop", enter.Comment);
    }

    [Fact]
    public void ProgramSurvivesTheIrJsonContract()
    {
        var program = StateMachineLadderGenerator.Generate(MotorMachine()).Program;

        var json = JsonSerializer.Serialize(program, LadderIrSchema.JsonOptions);
        var back = JsonSerializer.Deserialize<LadderProgram>(json, LadderIrSchema.JsonOptions);

        Assert.NotNull(back);
        Assert.Equal(json, JsonSerializer.Serialize(back, LadderIrSchema.JsonOptions));
        Assert.Equal(program.Networks.Count, back!.Networks.Count);
    }

    // ---- simulated semantics ----------------------------------------------------------------

    [Fact]
    public void MotorMachineLatchFollowsStartAndStopOverScans()
    {
        var result = StateMachineLadderGenerator.Generate(MotorMachine());
        Assert.False(result.HasErrors);
        var sim = new ScanSim(result);

        sim.Scan();
        Assert.True(sim.Bool("MotorStep_Stopped"));
        Assert.False(sim.Bool("MotorStep_Running"));

        sim.Set("Start", "true");
        sim.Scan();
        Assert.True(sim.Bool("MotorStep_Running"));
        Assert.False(sim.Bool("MotorStep_Stopped"));

        sim.Scan(); // holds without any input change
        Assert.True(sim.Bool("MotorStep_Running"));
        Assert.False(sim.Bool("MotorStep_Stopped"));

        sim.Set("Stop", "true");
        sim.Scan();
        Assert.True(sim.Bool("MotorStep_Stopped"));
        Assert.False(sim.Bool("MotorStep_Running"));

        sim.Set("Start", "false");
        sim.Set("Stop", "false");
        sim.Scan();
        Assert.True(sim.Bool("MotorStep_Stopped")); // stays stopped without a start command
        Assert.False(sim.Bool("MotorStep_Running"));
    }

    [Fact]
    public void ThreeStateSequenceRunsThroughEveryStep()
    {
        var result = StateMachineLadderGenerator.Generate(SequenceMachine());
        Assert.False(result.HasErrors);
        Assert.Equal(["NET_SET_001", "NET_SET_002", "NET_SET_003", "NET_RST_001", "NET_RST_002", "NET_RST_003"],
            result.Program.Networks.Select(n => n.Id));
        var sim = new ScanSim(result);

        sim.Scan();
        AssertStep(sim, 1);

        sim.Set("Start", "true");
        sim.Scan();
        AssertStep(sim, 2);

        sim.Set("Start", "false");
        sim.Set("Sensor1", "true");
        sim.Scan();
        AssertStep(sim, 3);

        sim.Set("Sensor1", "false");
        sim.Set("Reset", "true");
        sim.Scan();
        AssertStep(sim, 1);
    }

    [Fact]
    public void LowerPriorityTransitionLosesWhenBothGuardsAreTrue()
    {
        var result = StateMachineLadderGenerator.Generate(SequenceMachine());
        var sim = new ScanSim(result);

        sim.Set("Start", "true");
        sim.Scan();
        AssertStep(sim, 2);

        // Sensor1 is true, so T2 (priority 10 -> Step3) must win over T3 (priority 20 -> Step1).
        sim.Set("Start", "false");
        sim.Set("Sensor1", "true");
        sim.Set("Stop", "true");
        sim.Scan();
        AssertStep(sim, 3);

        // The losing transition carries NOT(winner condition) in its entry network.
        var enterStep1 = result.Program.Networks.Single(n => n.Id == "NET_SET_001");
        Assert.Contains("NOT (Sensor1)", enterStep1.Comment);
    }

    [Fact]
    public void StateNumberMappingWritesTheOneBasedStateIndex()
    {
        var result = StateMachineLadderGenerator.Generate(SequenceMachine(),
            new StateMachineGenerationOptions { EmitStateNumberMapping = true });
        Assert.False(result.HasErrors);

        Assert.Equal(["NET_SET_001", "NET_SET_002", "NET_SET_003", "NET_RST_001", "NET_RST_002", "NET_RST_003",
            "NET_NUM_001", "NET_NUM_002", "NET_NUM_003"], result.Program.Networks.Select(n => n.Id));

        var intVariable = Assert.Single(result.Variables, v => v.DataType == "INT");
        Assert.Equal("SeqStep", intVariable.Name);
        Assert.Equal("1", intVariable.InitialValue);

        var sim = new ScanSim(result);
        sim.Scan();
        Assert.Equal(1, sim.Int("SeqStep"));

        sim.Set("Start", "true");
        sim.Scan();
        Assert.Equal(2, sim.Int("SeqStep"));
        AssertStep(sim, 2);
    }

    [Fact]
    public void CustomProgramIdAndTitleAreHonoured()
    {
        var result = StateMachineLadderGenerator.Generate(MotorMachine(),
            new StateMachineGenerationOptions { ProgramId = "PRG_MOTOR", Title = "Motor" });

        Assert.Equal("PRG_MOTOR", result.Program.ProgramId);
        Assert.Equal("Motor", result.Program.Title);
    }

    // ---- diagnostics ------------------------------------------------------------------------

    [Fact]
    public void NoStatesIsAnError()
    {
        var machine = new StateMachineDefinition
        {
            Id = "SM_EMPTY", Name = "Empty", StateVariable = "Step", InitialStateId = "S1"
        };

        var result = StateMachineLadderGenerator.Generate(machine);

        Assert.True(result.HasErrors);
        Assert.Empty(result.Program.Networks);
        Assert.Empty(result.Variables);
        Assert.Contains(result.Diagnostics, d => d.Code == StateMachineDiagnosticCodes.NoStates && d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void DuplicateStateNameIsAnError()
    {
        var machine = MotorMachine();
        machine = machine with { States = [State("S1", "Same"), State("S2", "Same")] };

        var result = StateMachineLadderGenerator.Generate(machine);

        Assert.True(result.HasErrors);
        Assert.Contains(result.Diagnostics, d => d.Code == StateMachineDiagnosticCodes.DuplicateState);
    }

    [Fact]
    public void TransitionToUnknownStateIsReportedAndSkipped()
    {
        var machine = MotorMachine();
        machine = machine with
        {
            Transitions =
            [
                Transition("T1", "S1", "S2", "Start"),
                Transition("T2", "S2", "S9", "Stop")
            ]
        };

        var result = StateMachineLadderGenerator.Generate(machine);

        Assert.True(result.HasErrors);
        Assert.Contains(result.Diagnostics, d => d.Code == StateMachineDiagnosticCodes.UnknownState && d.Message.Contains("T2"));
        Assert.DoesNotContain(result.Program.Networks, n => n.Id == "NET_SET_003");
        Assert.DoesNotContain(result.Program.Networks, n => n.Id == "NET_RST_002"); // T2 was the only exit of S2
    }

    [Fact]
    public void MissingInitialStateIsAnErrorAndNoFlagStartsTrue()
    {
        var machine = MotorMachine() with { InitialStateId = "S9" };

        var result = StateMachineLadderGenerator.Generate(machine);

        Assert.True(result.HasErrors);
        Assert.Contains(result.Diagnostics, d => d.Code == StateMachineDiagnosticCodes.InvalidInitialState);
        Assert.All(result.Variables, v => Assert.Null(v.InitialValue));
    }

    [Fact]
    public void MalformedConditionIsReportedWithPositionAndSkipsOnlyThatTransition()
    {
        var machine = MotorMachine();
        machine = machine with
        {
            Transitions =
            [
                Transition("T1", "S1", "S2", "Start &&"),
                Transition("T2", "S2", "S1", "Stop")
            ]
        };

        var result = StateMachineLadderGenerator.Generate(machine);

        Assert.True(result.HasErrors);
        var parseError = Assert.Single(result.Diagnostics, d => d.Code == StateMachineDiagnosticCodes.ConditionParseFailed);
        Assert.Equal(DiagnosticSeverity.Error, parseError.Severity);
        Assert.Contains("T1", parseError.Message);
        Assert.Contains("position", parseError.Message);
        Assert.DoesNotContain(result.Program.Networks, n => n.Id == "NET_SET_002");
        Assert.DoesNotContain(result.Program.Networks, n => n.Id == "NET_RST_001");
        Assert.Contains(result.Program.Networks, n => n.Id == "NET_RST_002"); // T2 is still valid
    }

    [Fact]
    public void SelfTransitionOnlyWarnsAndDoesNotChangeTheNetworks()
    {
        var machine = MotorMachine();
        machine = machine with
        {
            Transitions =
            [
                Transition("T1", "S1", "S2", "Start && !Stop"),
                Transition("T2", "S2", "S1", "Stop"),
                Transition("T3", "S1", "S1", "Start && Stop")
            ]
        };

        var result = StateMachineLadderGenerator.Generate(machine);

        Assert.False(result.HasErrors);
        Assert.Contains(result.Diagnostics, d => d.Code == StateMachineDiagnosticCodes.SelfTransition && d.Message.Contains("T3"));
        Assert.Equal(4, result.Program.Networks.Count);
    }

    [Fact]
    public void UndeclaredConditionVariableWarnsWhenAVariableTableIsSupplied()
    {
        var variables = new[]
        {
            new VariableDefinition { Name = "Start", DataType = "BOOL", Kind = VariableKind.Input },
            new VariableDefinition { Name = "Stop", DataType = "BOOL", Kind = VariableKind.Input }
        };
        var machine = MotorMachine() with
        {
            Transitions = [Transition("T1", "S1", "S2", "Start && !Stop && Footprint"), Transition("T2", "S2", "S1", "Stop")]
        };

        var result = StateMachineLadderGenerator.Generate(machine, null, variables);

        Assert.False(result.HasErrors);
        var warning = Assert.Single(result.Diagnostics, d => d.Code == StateMachineDiagnosticCodes.UndeclaredVariable);
        Assert.Equal(DiagnosticSeverity.Warning, warning.Severity);
        Assert.Contains("Footprint", warning.Message);
    }

    [Fact]
    public void FlagNameCollisionWithTheVariableTableIsAnError()
    {
        var variables = new[]
        {
            new VariableDefinition { Name = "MotorStep_Stopped", DataType = "BOOL", Kind = VariableKind.Output }
        };

        var result = StateMachineLadderGenerator.Generate(MotorMachine(), null, variables);

        Assert.True(result.HasErrors);
        Assert.Contains(result.Diagnostics, d => d.Code == StateMachineDiagnosticCodes.InvalidVariableName);
    }

    [Fact]
    public void NegatedEdgeContactIsReportedAsError()
    {
        // T2 wins (priority 10) and uses an edge contact, so T3 needs NOT(R_EDGE(Go)) - impossible in ladder IR.
        var machine = new StateMachineDefinition
        {
            Id = "SM_EDGE",
            Name = "Edge conflict",
            StateVariable = "EdgeStep",
            InitialStateId = "S1",
            States = [State("S1", "Idle"), State("S2", "Left"), State("S3", "Right")],
            Transitions =
            [
                Transition("T1", "S1", "S2", "R_EDGE(Go)", priority: 10),
                Transition("T2", "S1", "S3", "Siding", priority: 20)
            ]
        };

        var result = StateMachineLadderGenerator.Generate(machine);

        Assert.True(result.HasErrors);
        // The same unrepresentable negation appears in the entry network of S3 and in the reset network of S1.
        var diagnoses = result.Diagnostics.Where(d => d.Code == StateMachineDiagnosticCodes.NegatedEdgeContact).ToList();
        Assert.NotEmpty(diagnoses);
        Assert.All(diagnoses, d => Assert.Equal(DiagnosticSeverity.Error, d.Severity));
        Assert.All(diagnoses, d => Assert.Contains("RisingEdge", d.Message));
    }

    [Fact]
    public void ConstantFalseConditionSkipsTheNetworkWithAWarning()
    {
        var machine = new StateMachineDefinition
        {
            Id = "SM_CONST",
            Name = "Constant",
            StateVariable = "ConstStep",
            InitialStateId = "S1",
            States = [State("S1", "Only"), State("S2", "Never")],
            Transitions = [Transition("T1", "S1", "S2", "false")]
        };

        var result = StateMachineLadderGenerator.Generate(machine);

        Assert.False(result.HasErrors);
        Assert.Empty(result.Program.Networks);
        Assert.Contains(result.Diagnostics, d => d.Code == StateMachineDiagnosticCodes.ConstantCondition);
    }

    [Fact]
    public void EqualPrioritiesWarnAboutTheTieBreak()
    {
        var machine = new StateMachineDefinition
        {
            Id = "SM_TIE",
            Name = "Tie",
            StateVariable = "TieStep",
            InitialStateId = "S1",
            States = [State("S1", "Idle"), State("S2", "A"), State("S3", "B")],
            Transitions =
            [
                Transition("T1", "S1", "S2", "Go", priority: 10),
                Transition("T2", "S1", "S3", "Go", priority: 10)
            ]
        };

        var result = StateMachineLadderGenerator.Generate(machine);

        Assert.False(result.HasErrors);
        Assert.Contains(result.Diagnostics, d => d.Code == StateMachineDiagnosticCodes.DuplicatePriority);

        // The earlier declaration wins the tie.
        var sim = new ScanSim(result);
        sim.Set("Go", "true");
        sim.Scan();
        Assert.True(sim.Bool("TieStep_A"));
        Assert.False(sim.Bool("TieStep_B"));
    }

    [Fact]
    public void UnreachableAndDeadEndStatesAreWarned()
    {
        var machine = new StateMachineDefinition
        {
            Id = "SM_WARN",
            Name = "Warnings",
            StateVariable = "WarnStep",
            InitialStateId = "S1",
            States = [State("S1", "Start"), State("S2", "Orphan"), State("S3", "End")],
            Transitions = [Transition("T1", "S1", "S3", "Go")]
        };

        var result = StateMachineLadderGenerator.Generate(machine);

        Assert.False(result.HasErrors);
        Assert.Contains(result.Diagnostics, d => d.Code == StateMachineDiagnosticCodes.UnreachableState && d.Message.Contains("Orphan"));
        Assert.Contains(result.Diagnostics, d => d.Code == StateMachineDiagnosticCodes.DeadEndState && d.Message.Contains("End"));
    }

    [Fact]
    public void InvalidStateVariableNameIsReportedAndSanitized()
    {
        var machine = MotorMachine() with { StateVariable = "Motor Step" };

        var result = StateMachineLadderGenerator.Generate(machine, new StateMachineGenerationOptions { EmitStateNumberMapping = true });

        Assert.True(result.HasErrors);
        Assert.Contains(result.Diagnostics, d => d.Code == StateMachineDiagnosticCodes.InvalidVariableName);
        Assert.Contains(result.Variables, v => v.Name == "Motor_Step_Stopped");
        Assert.DoesNotContain(result.Program.Networks, n => n.Id.StartsWith("NET_NUM", StringComparison.Ordinal));
    }

    // ---- project overload and naming helpers ------------------------------------------------

    [Fact]
    public void GeneratesFromAnEngineeringProject()
    {
        var project = new EngineeringProject
        {
            ProjectId = "P1",
            Title = "Demo",
            Variables =
            [
                new VariableDefinition { Name = "Start", DataType = "BOOL", Kind = VariableKind.Input },
                new VariableDefinition { Name = "Stop", DataType = "BOOL", Kind = VariableKind.Input }
            ],
            StateMachines = [MotorMachine()]
        };

        var result = StateMachineLadderGenerator.Generate(project, "SM1");

        Assert.False(result.HasErrors); // Start/Stop are declared, so no GEN-SM-007 either
        Assert.Equal(4, result.Program.Networks.Count);
    }

    [Fact]
    public void UnknownStateMachineInProjectIsAnError()
    {
        var project = new EngineeringProject { ProjectId = "P1", StateMachines = [MotorMachine()] };

        var result = StateMachineLadderGenerator.Generate(project, "NOPE");

        Assert.True(result.HasErrors);
        Assert.Empty(result.Program.Networks);
        Assert.Contains(result.Diagnostics, d => d.Code == StateMachineDiagnosticCodes.UnknownStateMachine);
    }

    [Fact]
    public void SanitizesIdentifiersForPlcUse()
    {
        Assert.Equal("MotorStep_Running", StateMachineLadderGenerator.StateFlagName("MotorStep", "Running"));
        Assert.Equal("MotorStep_Motor_Run", StateMachineLadderGenerator.StateFlagName("MotorStep", "Motor Run"));
        Assert.Equal("_1", StateMachineLadderGenerator.SanitizeIdentifier("1"));
        Assert.Equal("V", StateMachineLadderGenerator.SanitizeIdentifier("  "));
        Assert.Equal("__", StateMachineLadderGenerator.SanitizeIdentifier("停止"));
    }

    [Fact]
    public void NonAsciiStateNamesFallBackToTheStateNumber()
    {
        var machine = new StateMachineDefinition
        {
            Id = "SM_CN",
            Name = "中文状态机",
            StateVariable = "Step",
            InitialStateId = "S1",
            States = [State("S1", "停止"), State("S2", "运行")],
            Transitions = [Transition("T1", "S1", "S2", "Start"), Transition("T2", "S2", "S1", "Stop")]
        };

        var result = StateMachineLadderGenerator.Generate(machine);

        Assert.False(result.HasErrors);
        Assert.Equal(["Step_S1", "Step_S2"], result.Variables.Select(v => v.Name));
    }

    // ---- state effects: ActiveOutputs / EntryActions -----------------------------------------

    /// <summary>Variable table of the state-effect tests: two inputs, one writable BOOL output and two INT markers.</summary>
    private static IReadOnlyList<VariableDefinition> EffectVariables() =>
    [
        new VariableDefinition { Name = "Start", DataType = "BOOL", Kind = VariableKind.Input },
        new VariableDefinition { Name = "Stop", DataType = "BOOL", Kind = VariableKind.Input },
        new VariableDefinition
        {
            Name = "Out_Run",
            DataType = "BOOL",
            Kind = VariableKind.Output,
            SourceRequirementIds = ["R-RUN"]
        },
        new VariableDefinition { Name = "Marker", DataType = "INT", Kind = VariableKind.Internal },
        new VariableDefinition { Name = "Seen", DataType = "INT", Kind = VariableKind.Internal }
    ];

    private static StateDefinition EffectState(string id, string name, string[]? outputs = null, string[]? actions = null)
        => new() { Id = id, Name = name, ActiveOutputs = outputs ?? [], EntryActions = actions ?? [] };

    /// <summary>S1 (initial, "Idle") and S2 ("Running") with Start/Stop transitions; state effects injected per state.</summary>
    private static StateMachineDefinition EffectMachine(
        string[]? idleOutputs = null,
        string[]? idleActions = null,
        string[]? runningOutputs = null,
        string[]? runningActions = null) => new()
    {
        Id = "SME",
        Name = "Effect machine",
        StateVariable = "Step",
        InitialStateId = "S1",
        States =
        [
            EffectState("S1", "Idle", idleOutputs, idleActions),
            EffectState("S2", "Running", runningOutputs, runningActions)
        ],
        Transitions = [Transition("T1", "S1", "S2", "Start"), Transition("T2", "S2", "S1", "Stop")],
        SourceRequirementIds = ["R-SM"]
    };

    [Fact]
    public void StateEffectsAreOnlyEmittedWhenTheStateDeclaresThem()
    {
        var result = StateMachineLadderGenerator.Generate(EffectMachine(), null, EffectVariables());

        Assert.False(result.HasErrors, Describe(result.Diagnostics));
        Assert.Empty(result.Diagnostics);
        Assert.Equal(["NET_SET_001", "NET_SET_002", "NET_RST_001", "NET_RST_002"], result.Program.Networks.Select(n => n.Id));
        Assert.DoesNotContain(result.Variables, v => v.Name.EndsWith("_PREV", StringComparison.Ordinal));
    }

    [Fact]
    public void ActiveOutputIsOneOrdinaryCoilThatFollowsTheDeclaringState()
    {
        var result = StateMachineLadderGenerator.Generate(EffectMachine(idleOutputs: ["Out_Run"]), null, EffectVariables());

        Assert.False(result.HasErrors, Describe(result.Diagnostics));

        // Exactly one network and one coil write the tag, so no later rung can clobber the shared output.
        var output = Assert.Single(result.Program.Networks, n => n.Id == "NET_OUT_001");
        Assert.Equal("Out_Run", Assert.Single(output.Elements.OfType<OutputCoil>()).Variable);
        Assert.Equal(1, result.Program.Networks
            .SelectMany(n => n.Elements)
            .Count(e => LadderValidator.IsCoil(e) && e.Variable == "Out_Run"));
        Assert.Contains("R-RUN", output.SourceRequirementIds);
        AssertNetworkWellFormed(output);
        // The whole program (not only the new network) still satisfies the shared structural validator.
        Assert.Empty(new LadderValidator().Validate(result.Program));

        var sim = new ScanSim(result);
        sim.Scan();
        Assert.True(sim.Bool("Out_Run")); // Idle is active and declares it

        sim.Set("Start", "true");
        sim.Scan();
        Assert.True(sim.Bool("Step_Running"));
        Assert.False(sim.Bool("Out_Run")); // Running does not declare it

        sim.Set("Start", "false");
        sim.Set("Stop", "true");
        sim.Scan();
        Assert.True(sim.Bool("Step_Idle"));
        Assert.True(sim.Bool("Out_Run"));
    }

    [Fact]
    public void AnOutputSharedByTwoStatesStaysOneCoilAndIsTrueWhileEitherIsActive()
    {
        var result = StateMachineLadderGenerator.Generate(
            EffectMachine(idleOutputs: ["Out_Run"], runningOutputs: ["Out_Run"]), null, EffectVariables());

        Assert.False(result.HasErrors, Describe(result.Diagnostics));

        var output = Assert.Single(result.Program.Networks, n => n.Id == "NET_OUT_001");
        Assert.Contains(output.Elements, e => e is NormallyOpenContact { Variable: "Step_Idle" });
        Assert.Contains(output.Elements, e => e is NormallyOpenContact { Variable: "Step_Running" });
        Assert.Single(result.Program.Networks.SelectMany(n => n.Elements).OfType<OutputCoil>());

        // The shared output does not produce a duplicate-coil finding in the shared validator.
        Assert.DoesNotContain(new LadderValidator().Validate(result.Program),
            d => d.Code == LadderValidator.DuplicateCoilAcrossNetworks);

        var sim = new ScanSim(result);
        sim.Scan();
        Assert.True(sim.Bool("Out_Run"));
        sim.Set("Start", "true");
        sim.Scan();
        Assert.True(sim.Bool("Step_Running"));
        Assert.True(sim.Bool("Out_Run")); // still TRUE: the coil ORs both declaring flags
    }

    [Fact]
    public void EntryActionRunsOnTheFirstScanOfTheInitialStateAndOnlyOncePerEntry()
    {
        var result = StateMachineLadderGenerator.Generate(EffectMachine(idleActions: ["Marker := 7"]), null, EffectVariables());

        Assert.False(result.HasErrors, Describe(result.Diagnostics));

        var action = Assert.Single(result.Program.Networks, n => n.Id == "NET_EA_001_001");
        var move = Assert.Single(action.Elements.OfType<Move>());
        Assert.Equal("Marker", move.Target);
        Assert.Equal("7", move.Source);
        Assert.Contains(action.Elements, e => e is NormallyOpenContact { Variable: "Step_Idle" });
        Assert.Contains(action.Elements, e => e is NormallyClosedContact { Variable: "Step_Idle_PREV" });
        AssertNetworkWellFormed(action);
        Assert.Empty(new LadderValidator().Validate(result.Program));

        var latch = Assert.Single(result.Program.Networks, n => n.Id == "NET_PREV_001");
        Assert.Equal("Step_Idle_PREV", Assert.Single(latch.Elements.OfType<OutputCoil>()).Variable);

        // The latch starts FALSE, which is what makes the first scan of the initial state an entry.
        var latchVariable = Assert.Single(result.Variables, v => v.Name == "Step_Idle_PREV");
        Assert.Null(latchVariable.InitialValue);
        Assert.Equal(VariableKind.Internal, latchVariable.Kind);
        Assert.Equal("true", Assert.Single(result.Variables, v => v.Name == "Step_Idle").InitialValue);

        var sim = new ScanSim(result);
        sim.Scan();
        Assert.Equal(7, sim.Int("Marker"));

        // Overwrite the target: while the state simply stays active the action must not run again.
        sim.Set("Marker", "0");
        sim.Scan();
        sim.Scan();
        Assert.True(sim.Bool("Step_Idle"));
        Assert.Equal(0, sim.Int("Marker"));
    }

    [Fact]
    public void EntryActionRunsAgainAfterTheStateIsReentered()
    {
        var result = StateMachineLadderGenerator.Generate(EffectMachine(idleActions: ["Marker := 7"]), null, EffectVariables());
        var sim = new ScanSim(result);

        sim.Scan(); // initial scan: Idle is entered
        Assert.Equal(7, sim.Int("Marker"));

        sim.Set("Start", "true");
        sim.Scan(); // Idle -> Running
        Assert.True(sim.Bool("Step_Running"));

        sim.Set("Marker", "0");
        sim.Scan(); // still Running: Idle's entry action must not fire
        Assert.Equal(0, sim.Int("Marker"));

        sim.Set("Start", "false");
        sim.Set("Stop", "true");
        sim.Scan(); // Running -> Idle: re-entry
        Assert.True(sim.Bool("Step_Idle"));
        Assert.Equal(7, sim.Int("Marker"));

        sim.Set("Marker", "1");
        sim.Scan(); // stays Idle
        Assert.Equal(1, sim.Int("Marker"));
    }

    [Fact]
    public void EntryActionsOfAStateThatIsLeftAgainWithinTheSameScanStillRun()
    {
        // Level guards let the machine pass S2 inside one scan: Start stays TRUE, so S2 -> S3 is enabled as soon as S2 is
        // set. S2's entry action must still run even though S2 is already inactive when the scan ends.
        var machine = new StateMachineDefinition
        {
            Id = "SMT",
            Name = "Transient machine",
            StateVariable = "Step",
            InitialStateId = "S1",
            States =
            [
                EffectState("S1", "Idle"),
                EffectState("S2", "Blink", actions: ["Seen := 1"]),
                EffectState("S3", "Done")
            ],
            Transitions =
            [
                Transition("T1", "S1", "S2", "Start"),
                Transition("T2", "S2", "S3", "Start"),
                Transition("T3", "S3", "S1", "Stop")
            ]
        };

        var result = StateMachineLadderGenerator.Generate(machine, null, EffectVariables());
        Assert.False(result.HasErrors, Describe(result.Diagnostics));

        var sim = new ScanSim(result);
        sim.Set("Start", "true");
        sim.Scan();

        Assert.False(sim.Bool("Step_Blink")); // already reset in the same scan
        Assert.True(sim.Bool("Step_Done"));
        Assert.Equal(1, sim.Int("Seen")); // ... but its entry action did run, exactly once
    }

    [Fact]
    public void BooleanEntryActionBecomesASetOrResetCoil()
    {
        var result = StateMachineLadderGenerator.Generate(
            EffectMachine(idleActions: ["Out_Run := TRUE"], runningActions: ["Out_Run := FALSE"]), null, EffectVariables());

        Assert.False(result.HasErrors, Describe(result.Diagnostics));

        var set = Assert.Single(result.Program.Networks, n => n.Id == "NET_EA_001_001");
        Assert.Equal("Out_Run", Assert.Single(set.Elements.OfType<SetCoil>()).Variable);

        var reset = Assert.Single(result.Program.Networks, n => n.Id == "NET_EA_002_001");
        Assert.Equal("Out_Run", Assert.Single(reset.Elements.OfType<ResetCoil>()).Variable);

        var sim = new ScanSim(result);
        sim.Scan();
        Assert.True(sim.Bool("Out_Run")); // SET on the first scan of Idle
        sim.Set("Start", "true");
        sim.Scan();
        Assert.False(sim.Bool("Out_Run")); // RESET on the entry of Running
    }

    [Fact]
    public void ActiveOutputDeclarationThatCannotBeHonouredIsAnError()
    {
        var notBoolean = StateMachineLadderGenerator.Generate(EffectMachine(idleOutputs: ["Marker"]), null, EffectVariables());
        Assert.True(notBoolean.HasErrors);
        Assert.Contains(notBoolean.Diagnostics, d => d.Code == StateMachineDiagnosticCodes.InvalidActiveOutput
                                                    && d.Message.Contains("Marker", StringComparison.Ordinal));
        Assert.DoesNotContain(notBoolean.Program.Networks, n => n.Id == "NET_OUT_001");

        var undeclared = StateMachineLadderGenerator.Generate(EffectMachine(idleOutputs: ["Out_Ghost"]), null, EffectVariables());
        Assert.True(undeclared.HasErrors);
        Assert.Contains(undeclared.Diagnostics, d => d.Code == StateMachineDiagnosticCodes.InvalidActiveOutput
                                                    && d.Message.Contains("Out_Ghost", StringComparison.Ordinal));
        Assert.DoesNotContain(undeclared.Program.Networks.SelectMany(n => n.Elements), e => e.Variable == "Out_Ghost");

        var readOnly = StateMachineLadderGenerator.Generate(EffectMachine(idleOutputs: ["Start"]), null, EffectVariables());
        Assert.True(readOnly.HasErrors);
        Assert.Contains(readOnly.Diagnostics, d => d.Code == StateMachineDiagnosticCodes.InvalidActiveOutput
                                                   && d.Message.Contains("Kind=Input", StringComparison.Ordinal));
    }

    [Fact]
    public void UnusableEntryActionIsAnErrorAndTheActionIsNotGenerated()
    {
        var expression = StateMachineLadderGenerator.Generate(
            EffectMachine(idleActions: ["Marker := Marker + 1"]), null, EffectVariables());
        Assert.True(expression.HasErrors);
        Assert.Contains(expression.Diagnostics, d => d.Code == StateMachineDiagnosticCodes.InvalidEntryAction
                                                    && d.Message.Contains("source expression", StringComparison.Ordinal));
        Assert.DoesNotContain(expression.Program.Networks, n => n.Id.StartsWith("NET_EA_", StringComparison.Ordinal));

        var wrongForm = StateMachineLadderGenerator.Generate(EffectMachine(idleActions: ["Marker"]), null, EffectVariables());
        Assert.True(wrongForm.HasErrors);
        Assert.Contains(wrongForm.Diagnostics, d => d.Code == StateMachineDiagnosticCodes.InvalidEntryAction
                                                    && d.Message.Contains("Target := Source", StringComparison.Ordinal));

        var readOnlyTarget = StateMachineLadderGenerator.Generate(
            EffectMachine(idleActions: ["Start := TRUE"]), null, EffectVariables());
        Assert.True(readOnlyTarget.HasErrors);
        Assert.Contains(readOnlyTarget.Diagnostics, d => d.Code == StateMachineDiagnosticCodes.InvalidEntryAction
                                                        && d.Message.Contains("Kind=Input", StringComparison.Ordinal));

        var typeMismatch = StateMachineLadderGenerator.Generate(
            EffectMachine(idleActions: ["Marker := Start"]), null, EffectVariables());
        Assert.True(typeMismatch.HasErrors);
        Assert.Contains(typeMismatch.Diagnostics, d => d.Code == StateMachineDiagnosticCodes.InvalidEntryAction
                                                       && d.Message.Contains("types do not match", StringComparison.Ordinal));

        var undeclaredSource = StateMachineLadderGenerator.Generate(
            EffectMachine(idleActions: ["Marker := MissingValue"]), null, EffectVariables());
        Assert.True(undeclaredSource.HasErrors);
        Assert.Contains(undeclaredSource.Diagnostics, d => d.Code == StateMachineDiagnosticCodes.InvalidEntryAction
                                                          && d.Message.Contains("MissingValue", StringComparison.Ordinal));
        Assert.DoesNotContain(undeclaredSource.Program.Networks, n => n.Id.StartsWith("NET_EA_", StringComparison.Ordinal));

        var instanceMember = StateMachineLadderGenerator.Generate(
            EffectMachine(idleActions: ["Marker.Q := TRUE"]), null, EffectVariables());
        Assert.True(instanceMember.HasErrors);
        Assert.Contains(instanceMember.Diagnostics, d => d.Code == StateMachineDiagnosticCodes.InvalidEntryAction
                                                         && d.Message.Contains("instance member", StringComparison.Ordinal));
    }

    [Fact]
    public void EntryActionThatWouldFightAnotherGeneratedWriterIsAnError()
    {
        // The active-output coil rewrites the tag every scan, so an entry write of the same tag could never persist.
        var againstOutput = StateMachineLadderGenerator.Generate(
            EffectMachine(idleOutputs: ["Out_Run"], idleActions: ["Out_Run := TRUE"]), null, EffectVariables());
        Assert.True(againstOutput.HasErrors);
        Assert.Contains(againstOutput.Diagnostics, d => d.Code == StateMachineDiagnosticCodes.ConflictingStateWriter
                                                        && d.Message.Contains("active output", StringComparison.Ordinal));
        // Only the conflicting action is dropped: the declared active output is still generated.
        Assert.Contains(againstOutput.Program.Networks, n => n.Id == "NET_OUT_001");
        Assert.DoesNotContain(againstOutput.Program.Networks, n => n.Id.StartsWith("NET_EA_", StringComparison.Ordinal));

        // Writing a generated state flag would fight the latch itself.
        var againstFlag = StateMachineLadderGenerator.Generate(
            EffectMachine(idleActions: ["Step_Idle := FALSE"]), null, EffectVariables());
        Assert.True(againstFlag.HasErrors);
        Assert.Contains(againstFlag.Diagnostics, d => d.Code == StateMachineDiagnosticCodes.ConflictingStateWriter
                                                      && d.Message.Contains("state flag or entry latch", StringComparison.Ordinal));

        // Writing the generated one-shot latch would fight the entry logic.
        var againstLatch = StateMachineLadderGenerator.Generate(
            EffectMachine(idleActions: ["Step_Idle_PREV := TRUE"]), null, EffectVariables());
        Assert.True(againstLatch.HasErrors);
        Assert.Contains(againstLatch.Diagnostics, d => d.Code == StateMachineDiagnosticCodes.ConflictingStateWriter);
    }

    [Fact]
    public void RepeatedEntryActionTargetOnOneStateWarnsThatTheLaterOneWins()
    {
        var result = StateMachineLadderGenerator.Generate(
            EffectMachine(idleActions: ["Marker := 1", "Marker := 2"]), null, EffectVariables());

        Assert.False(result.HasErrors, Describe(result.Diagnostics));
        var warning = Assert.Single(result.Diagnostics, d => d.Code == StateMachineDiagnosticCodes.EntryActionOverwritten);
        Assert.Equal(DiagnosticSeverity.Warning, warning.Severity);
        Assert.Equal(["NET_EA_001_001", "NET_EA_001_002"],
            result.Program.Networks.Where(n => n.Id.StartsWith("NET_EA_", StringComparison.Ordinal)).Select(n => n.Id));

        // Both networks run in declaration order, so the later action is the value the scan keeps.
        var sim = new ScanSim(result);
        sim.Scan();
        Assert.Equal(2, sim.Int("Marker"));
    }

    [Fact]
    public void EntryActionOnTheMappedStateVariableWarnsThatTheMappingRewritesIt()
    {
        var variables = EffectVariables()
            .Concat([new VariableDefinition { Name = "Step", DataType = "INT", Kind = VariableKind.Internal }])
            .ToList();
        var result = StateMachineLadderGenerator.Generate(
            EffectMachine(idleActions: ["Step := 1"]),
            new StateMachineGenerationOptions { EmitStateNumberMapping = true },
            variables);

        Assert.False(result.HasErrors, Describe(result.Diagnostics));
        var warning = Assert.Single(result.Diagnostics, d => d.Code == StateMachineDiagnosticCodes.EntryActionOverwritten);
        Assert.Equal(DiagnosticSeverity.Warning, warning.Severity);
        Assert.Contains("state number mapping", warning.Message, StringComparison.Ordinal);
    }

    private static string Describe(IEnumerable<LadderDiagnostic> diagnostics)
        => string.Join(Environment.NewLine,
            diagnostics.Select(d => $"{d.Severity} {d.Code} [{d.NetworkId}/{d.ElementId}] {d.Message}"));

    // ---- assertions and the scan interpreter ------------------------------------------------

    private static void AssertStep(ScanSim sim, int activeStep)
    {
        for (var step = 1; step <= 3; step++)
            Assert.Equal(step == activeStep, sim.Bool($"SeqStep_Step{step}"));
    }

    private static void AssertNetworkWellFormed(LadderNetwork network)
    {
        var ids = network.Elements.Select(e => e.Id).ToList();
        Assert.Equal(ids.Count, ids.Distinct(StringComparer.Ordinal).Count());
        Assert.Single(network.Elements, e => e is PowerRailLeft);
        Assert.Single(network.Elements, e => e is PowerRailRight);
        Assert.Contains(LadderNetwork.LeftRailId, ids);

        var byId = network.Elements.ToDictionary(e => e.Id, StringComparer.Ordinal);
        foreach (var connection in network.Connections)
        {
            Assert.Equal(LadderElement.OutPort, connection.FromPort);
            Assert.Equal(LadderElement.InPort, connection.ToPort);
            Assert.True(LadderIrSchema.HasOutPort(byId[connection.FromElementId]));
            Assert.True(LadderIrSchema.HasInPort(byId[connection.ToElementId]));
        }

        var terminal = Assert.Single(network.Elements.Where(e => e is not PowerRailRight && LadderIrSchema.IsTerminal(e)));
        Assert.Equal(1, network.Connections.Count(c => c.ToElementId == terminal.Id));

        foreach (var element in network.Elements)
        {
            // Both rails are special: the left rail only sources power, the right rail is drawn and never connected.
            if (element is PowerRailLeft or PowerRailRight) continue;
            if (LadderIrSchema.HasInPort(element))
                Assert.Equal(1, network.Connections.Count(c => c.ToElementId == element.Id));
            if (LadderIrSchema.HasOutPort(element))
                Assert.NotEmpty(network.Connections.Where(c => c.FromElementId == element.Id));
        }

        var reductions = LadderConditionGraph.ReduceAll(network);
        var reduction = Assert.Single(reductions);
        Assert.Empty(reduction.Reduction.Diagnostics); // fully fed from the left rail
        Assert.Equal(ConditionReductionMethod.SeriesParallel, reduction.Reduction.Method);
    }

    /// <summary>
    /// Minimal level-1 scan interpreter for the generated programs: per network, reduce the contact graph with
    /// <see cref="LadderConditionGraph.ReduceAll"/> and apply the coil semantics in element order. Set/Reset coils only
    /// change their bit when energized, exactly like the real coil contract.
    /// </summary>
    private sealed class ScanSim
    {
        private readonly LadderProgram _program;
        private readonly Dictionary<string, LadderValue> _values = new(StringComparer.Ordinal);

        public ScanSim(LadderGenerationResult result)
        {
            _program = result.Program;
            foreach (var variable in result.Variables)
                _values[variable.Name] = LadderValue.TryParse(variable.InitialValue, variable.DataType, out var value)
                    ? value
                    : LadderValue.Unknown;
        }

        public void Set(string name, string text)
            => _values[name] = LadderValue.TryParse(text, null, out var value) ? value : LadderValue.Of(text);

        public bool Bool(string name) => Read(name).IsTruthy();

        public long Int(string name) => Read(name).AsInt();

        public void Scan()
        {
            foreach (var network in _program.Networks)
                foreach (var (terminal, reduction) in LadderConditionGraph.ReduceAll(network))
                    Apply(terminal, Evaluate(reduction.Condition));
        }

        private LadderValue Read(string name) => _values.TryGetValue(name, out var value) ? value : LadderValue.Unknown;

        private void Apply(LadderElement terminal, bool power)
        {
            switch (terminal)
            {
                case OutputCoil coil:
                    _values[coil.Variable!] = LadderValue.Of(power);
                    break;
                case SetCoil set:
                    if (power) _values[set.Variable!] = LadderValue.Of(true);
                    break;
                case ResetCoil reset:
                    if (power) _values[reset.Variable!] = LadderValue.Of(false);
                    break;
                case NegatedCoil negated:
                    _values[negated.Variable!] = LadderValue.Of(!power);
                    break;
                case Move move:
                    if (power) _values[move.Target] = Operand(move.Source);
                    break;
                default:
                    throw new NotSupportedException($"The test simulator does not support terminal '{terminal.GetType().Name}'.");
            }
        }

        private bool Evaluate(LadderCondition condition) => condition switch
        {
            ConstCondition constant => constant.Value,
            ContactCondition { Form: ContactForm.NormallyOpen } contact => Read(contact.Variable).IsTruthy(),
            ContactCondition { Form: ContactForm.NormallyClosed } contact => !Read(contact.Variable).IsTruthy(),
            ContactCondition contact => throw new NotSupportedException($"Edge contact '{contact.Form}' is not simulated."),
            CompareCondition compare => Compare(compare),
            NotCondition negation => !Evaluate(negation.Inner),
            AndCondition conjunction => conjunction.Terms.All(Evaluate),
            OrCondition disjunction => disjunction.Alternatives.Any(Evaluate),
            _ => throw new NotSupportedException($"Unsupported condition '{condition.GetType().Name}'.")
        };

        private bool Compare(CompareCondition compare)
        {
            var left = Operand(compare.OperandA);
            var right = Operand(compare.OperandB);

            if (left.Kind == LadderValueKind.Text || right.Kind == LadderValueKind.Text)
            {
                var a = left.ToText();
                var b = right.ToText();
                return compare.Operator switch
                {
                    "EQ" => string.Equals(a, b, StringComparison.Ordinal),
                    "NE" => !string.Equals(a, b, StringComparison.Ordinal),
                    _ => false
                };
            }

            var x = left.AsReal();
            var y = right.AsReal();
            return compare.Operator switch
            {
                "EQ" => x == y,
                "NE" => x != y,
                "GT" => x > y,
                "GE" => x >= y,
                "LT" => x < y,
                "LE" => x <= y,
                _ => false
            };
        }

        private LadderValue Operand(string operand)
            => LadderConditionGraph.IsIdentifier(operand) ? Read(operand) : LadderValue.Parse(operand, null);
    }
}
