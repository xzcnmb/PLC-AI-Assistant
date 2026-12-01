using PlcMcp.Engineering.Generators.Devices;
using PlcMcp.Engineering.Generators.StateMachine;
using PlcMcp.Engineering.Generators.Text;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Ladder.Scenarios;
using PlcMcp.Engineering.Ladder.Simulation;
using PlcMcp.Engineering.Ladder.Validation;
using PlcMcp.Engineering.Models;
using PlcMcp.Engineering.Projects;
using PlcMcp.Engineering.Projects.Validation;

namespace PlcMcp.Engineering.Tests.Integration;

/// <summary>
/// Cross-module integration tests of the vendor-neutral engineering pipeline:
/// <c>EngineeringProjectValidator</c> / <c>RequirementGate</c> → <c>StateMachineLadderGenerator</c> or
/// <c>DeviceLadderGenerator</c> → <c>LadderValidator</c> → <c>LadderToStGenerator</c> → Level-1
/// <c>LadderSimulator</c> + <c>LadderScenarioRunner</c>.
/// <para>
/// Scope rules for this file:
/// </para>
/// <list type="bullet">
/// <item>Every test crosses at least two real stages and feeds the actual artifact of one stage into the next one; no
/// stage is stubbed and no stage output is rebuilt by hand except where a mutation is the point of the test.</item>
/// <item>Stage-internal behaviour (IR reduction, timer/counter scan semantics, <c>GEN-*</c> diagnostics of one
/// generator, <c>LDR-1xx</c> rules, PLCopen round-trip) is already covered by the per-stage suites and is deliberately
/// not repeated here.</item>
/// <item>Two pipeline properties are asserted throughout: requirement traceability must survive every stage
/// (nothing that a requirement asked for may silently vanish) and a construct a downstream stage cannot honour must
/// produce a diagnostic, never a silent drop.</item>
/// </list>
/// </summary>
public class EngineeringPipelineIntegrationTests
{
    private const int ScanCycleMs = 100;

    /// <summary>State-number mapping is the only way a generated program writes <c>StepNo</c>, so the scenarios below assert on it.</summary>
    private static StateMachineGenerationOptions Mapping => new() { EmitStateNumberMapping = true };

    // ---------------------------------------------------------------------------------------------------------------
    // Stage 1 + 2: project validation / requirement gate → state machine generator → shared ladder validator
    // ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public void CleanProject_PassesValidatorAndRequirementGate_AndGeneratesAProgramTheSharedLadderValidatorAccepts()
    {
        var project = ConveyorProject();

        var validation = EngineeringProjectValidator.Default.Validate(project);
        Assert.True(validation.IsValid, Describe(validation.Diagnostics));
        Assert.Empty(validation.Diagnostics);

        var gate = RequirementGate.Default.Evaluate(project);
        Assert.True(gate.IsSatisfied, Describe(gate.Diagnostics));
        Assert.Empty(gate.Diagnostics);
        Assert.All(gate.Entries, entry => Assert.True(
            entry.Status is RequirementGateStatus.Satisfied or RequirementGateStatus.NotApplicable,
            $"{entry.RequirementId} is {entry.Status}"));

        var generation = StateMachineLadderGenerator.Generate(project, "SM_Conv", Mapping);
        Assert.False(generation.HasErrors, Describe(generation.Diagnostics));
        Assert.Empty(generation.Diagnostics);
        Assert.NotEmpty(generation.Program.Networks);

        // The generator output must satisfy the *shared* structural validator, not only its own emitter wiring.
        var structural = new LadderValidator().Validate(generation.Program);
        Assert.Empty(structural);
    }

    [Fact]
    public void BrokenProjectIsRejectedBeforeGeneration_AndTheGateReportsTheUntracedIoRequirement()
    {
        // Same project, but In_Start no longer declares which requirement it implements. The device still cites
        // R-START, so the requirement table stays consistent (PRJ-010 is not what catches this).
        var baseline = ConveyorProject();
        var project = baseline with
        {
            Variables = baseline.Variables
                .Select(v => v.Name == "In_Start" ? v with { SourceRequirementIds = [] } : v)
                .ToList()
        };

        var validation = EngineeringProjectValidator.Default.Validate(project);
        Assert.True(validation.IsValid, Describe(validation.Diagnostics));

        var gate = RequirementGate.Default.Evaluate(project);
        Assert.False(gate.IsSatisfied, "an I/O requirement without a tag must fail the gate");
        var entry = gate.FindEntry("R-START")!;
        Assert.Equal(RequirementGateStatus.Missing, entry.Status);
        Assert.Contains(gate.Diagnostics, d => d.Code == ProjectDiagnosticCodes.RequirementNotInVariableTable
                                               && d.RequirementId == "R-START"
                                               && d.Severity == DiagnosticSeverity.Error);

        // Downstream stages are structural only and stay green, which is exactly why the gate result must be treated
        // as fatal by the orchestration: nothing else reports the missing I/O tag.
        var generation = StateMachineLadderGenerator.Generate(project, "SM_Conv", Mapping);
        Assert.False(generation.HasErrors, Describe(generation.Diagnostics));
        Assert.DoesNotContain("R-START", RequirementIdsOf(generation.Program));
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Stage 2 + 3 + 4 + 5: generator → validator → ST text → simulator → verification scenario
    // ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public void GeneratedStateMachineProgram_IsDrivenByTheProjectScenarioToCompletion()
    {
        var project = ConveyorProject();
        var generation = StateMachineLadderGenerator.Generate(project, "SM_Conv", Mapping);
        Assert.False(generation.HasErrors, Describe(generation.Diagnostics));

        var simulator = SimulatorFor(project, generation);
        var run = new LadderScenarioRunner(simulator, project).Run(project.Scenarios[0]);

        Assert.True(run.Passed, Describe(run.Diagnostics));
        Assert.Empty(run.FailedAssertions);
        Assert.Equal(3, run.Steps.Count);
        Assert.Equal(1 + 2 + 2, run.TotalScans);

        // The assertions observe the generation *result*: cold start on state number 1, Start → 2, E-stop → 1.
        Assert.Equal("1", Assert.Single(run.Steps[0].Assertions).Actual);
        Assert.Equal("2", Assert.Single(run.Steps[1].Assertions).Actual);
        Assert.Equal("1", Assert.Single(run.Steps[2].Assertions).Actual);
        Assert.All(run.Steps.SelectMany(step => step.AppliedInputs), applied => Assert.Contains('=', applied));
    }

    [Fact]
    public void RequirementTraceability_SurvivesEveryStageOfThePipeline()
    {
        var project = ConveyorProject();
        var generation = StateMachineLadderGenerator.Generate(project, "SM_Conv", Mapping);
        Assert.False(generation.HasErrors, Describe(generation.Diagnostics));

        // 1. The IR only cites requirement ids that the project actually declares: nothing is invented.
        var irIds = RequirementIdsOf(generation.Program);
        var declared = project.Requirements.Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
        Assert.All(irIds, id => Assert.Contains(id, declared));

        // 2. The state machine requirement and both transition requirements are still present in the IR.
        Assert.Contains("R-SEQ", irIds);
        Assert.Contains("R-ESTOP", irIds);

        // 3. Each emitted network carries the requirement of the transition it implements.
        Assert.Contains("R-SEQ", Network(generation.Program, "NET_SET_002").SourceRequirementIds);
        Assert.Contains("R-SEQ", Network(generation.Program, "NET_RST_001").SourceRequirementIds);
        Assert.Contains("R-ESTOP", Network(generation.Program, "NET_RST_002").SourceRequirementIds);

        // 4. Generated variables trace back to the machine that produced them.
        Assert.All(generation.Variables, variable => Assert.Contains("R-SEQ", variable.SourceRequirementIds));

        // 5. The scenario stage returns the traceability it was given, so a report can attribute a failure.
        var simulator = SimulatorFor(project, generation);
        var run = new LadderScenarioRunner(simulator, project).Run(project.Scenarios[0]);
        Assert.True(run.Passed, Describe(run.Diagnostics));
        Assert.All(run.Steps.SelectMany(step => step.Assertions), assertion => Assert.NotEmpty(assertion.SourceRequirementIds));
        Assert.Equal("R-SEQ", Assert.Single(run.Steps[1].Assertions[0].SourceRequirementIds));

        // 6. The one requirement that carries no variable expectation is explicitly classified, not dropped.
        var docEntry = RequirementGate.Default.Evaluate(project).FindEntry("R-DOC")!;
        Assert.Equal(RequirementGateStatus.NotApplicable, docEntry.Status);
        Assert.Contains("scenario 'SC_StartStop'", docEntry.CitedElsewhere);
    }

    [Fact]
    public void UndeclaredConditionVariable_IsReportedByTheValidatorAndTheGenerator_AndMakesTheScenarioFail()
    {
        var baseline = ConveyorProject();
        var machine = baseline.StateMachines[0];
        var project = baseline with
        {
            StateMachines =
            [
                machine with
                {
                    Transitions = machine.Transitions
                        .Select(t => t.Id == "T_Stop" ? t with { Condition = "In_Door_Closed" } : t)
                        .ToList()
                }
            ]
        };

        // Stage 1 reports it as an error.
        var validation = EngineeringProjectValidator.Default.Validate(project);
        Assert.Contains(validation.Diagnostics, d => d.Code == ProjectDiagnosticCodes.UnresolvedStateMachineVariable
                                                    && d.Severity == DiagnosticSeverity.Error
                                                    && d.Message.Contains("In_Door_Closed"));

        // Stage 2 reports it as a warning and keeps the transition wired: the reference is never silently removed.
        var generation = StateMachineLadderGenerator.Generate(project, "SM_Conv", Mapping);
        Assert.False(generation.HasErrors, Describe(generation.Diagnostics));
        var undeclared = Assert.Single(generation.Diagnostics, d => d.Code == StateMachineDiagnosticCodes.UndeclaredVariable);
        Assert.Contains("In_Door_Closed", undeclared.Message);
        Assert.Contains(
            generation.Program.Networks.SelectMany(network => network.Elements),
            element => element.Variable == "In_Door_Closed");

        // Stage 3+4 tolerate the name (the Level-1 index infers BOOL for contact tags, documented) and the machine can
        // no longer leave Running on E-stop; the scenario stage is what turns that into a hard failure.
        var simulator = SimulatorFor(project, generation);
        var run = new LadderScenarioRunner(simulator, project).Run(project.Scenarios[0]);
        Assert.False(run.Passed);
        var failed = Assert.Single(run.FailedAssertions);
        Assert.Equal("StepNo", failed.Variable);
        Assert.Equal("2", failed.Actual);
        Assert.Contains(run.Diagnostics, d => d.Code == "SCN-004");
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Unsupported nodes must be reported by every stage that cannot honour them
    // ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public void ProgramWithUnsupportedNodes_IsRejectedByTheStGeneratorAndReportedByTheSimulator()
    {
        var program = ProgramWithUnsupportedNodes();

        var st = new LadderToStGenerator().Generate(program);
        Assert.True(st.HasErrors);
        var vendorError = Assert.Single(st.Diagnostics, d => d.Code == "GEN-ST-001");
        Assert.Equal("V_VENDOR", vendorError.ElementId);

        // Not emitted, but not deleted either: the omission stays visible in the text.
        Assert.Contains("MOVE_BLK", st.Text);
        Assert.Contains("GEN-ST-001", st.Text);
        // The function-block call has an ST form and must survive as a statement.
        Assert.Contains("IF In_Start THEN", st.Text);
        Assert.Contains("Rs1(SET := In_Start);", st.Text);

        var simulator = LadderSimulatorFactory.Instance.Create(program, [], ScanCycleMs);
        Assert.True(simulator.TrySetInput("In_Start", "true"));
        var scan = simulator.StepScan();

        var unsupported = scan.Diagnostics.Where(d => d.Code == LadderSimulationCodes.UnsupportedElement).ToList();
        Assert.Equal(2, unsupported.Count);
        Assert.Contains(unsupported, d => d.ElementId == "V_VENDOR");
        Assert.Contains(unsupported, d => d.ElementId == "FB_RS");
        Assert.All(unsupported, d => Assert.Equal(DiagnosticSeverity.Error, d.Severity));
    }

    [Fact]
    public void BrokenRungIsReportedByTheValidator_AndTheStGeneratorNeverInventsAStatementForIt()
    {
        var project = StarDeltaProject();
        var program = DeviceLadderGenerator.Generate(StarDeltaRequest(), project).Program;
        var coilId = "D_SD_MAIN_COIL";

        var main = Network(program, "D_SD.MAIN");
        Assert.Contains(main.Elements, element => element.Id == coilId);
        var broken = main with { Connections = main.Connections.Where(c => c.ToElementId != coilId).ToList() };
        var brokenProgram = program with
        {
            Networks = program.Networks.Select(network => network.Id == main.Id ? broken : network).ToList()
        };

        var findings = new LadderValidator().Validate(brokenProgram);
        Assert.Contains(findings, d => d.Code == LadderValidator.DanglingInPort && d.ElementId == coilId);
        Assert.Contains(findings, d => d.Code == LadderValidator.DanglingOutPort);

        var st = new LadderToStGenerator().Generate(brokenProgram, project.Variables);
        Assert.True(st.HasErrors);
        Assert.Contains(st.Diagnostics, d => d.Code == "LDR-210");
        Assert.DoesNotContain("Out_Main := TRUE", st.Text);
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Device generator → validator → ST → simulator
    // ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public void StarDeltaDeviceProgram_PassesTheSharedValidator_AndKeepsItsInterlockAndTimingInTheSimulator()
    {
        var project = StarDeltaProject();
        var validation = EngineeringProjectValidator.Default.Validate(project);
        Assert.True(validation.IsValid, Describe(validation.Diagnostics));

        var generation = DeviceLadderGenerator.Generate(StarDeltaRequest(), project);
        Assert.False(generation.HasErrors, Describe(generation.Diagnostics));
        Assert.Equal(4, generation.Program.Networks.Count);

        var structural = new LadderValidator().Validate(generation.Program);
        Assert.Empty(structural);

        // The device template stamps the requirement of the device on every network it emits.
        Assert.All(generation.Program.Networks, network => Assert.Contains("R-SD", network.SourceRequirementIds));

        var simulator = SimulatorFor(project, generation);
        Assert.True(simulator.TrySetInput("In_Start", "true"));
        simulator.StepScan();
        Assert.True(Truthy(simulator, "Out_Main"));
        Assert.True(Truthy(simulator, "Out_Star"));
        Assert.False(Truthy(simulator, "Out_Delta"));

        var bothEnergised = 0;
        var scans = 0;
        while (!Truthy(simulator, "Out_Delta") && scans < 60)
        {
            simulator.StepScan();
            scans++;
            if (Truthy(simulator, "Out_Star") && Truthy(simulator, "Out_Delta")) bothEnergised++;
        }

        Assert.Equal(0, bothEnergised);
        Assert.InRange(scans, 1, 40);
        Assert.True(Truthy(simulator, "Out_Delta"));
        Assert.False(Truthy(simulator, "Out_Star"));

        // Overload drops every contactor, and the seal-in cannot restart the starter afterwards.
        Assert.True(simulator.TrySetInput("In_Overload", "true"));
        simulator.StepScan();
        Assert.False(Truthy(simulator, "Out_Main"));
        Assert.False(Truthy(simulator, "Out_Star"));
        Assert.False(Truthy(simulator, "Out_Delta"));

        Assert.True(simulator.TrySetInput("In_Overload", "false"));
        Assert.True(simulator.TrySetInput("In_Start", "false"));
        simulator.StepScan();
        Assert.False(Truthy(simulator, "Out_Main"));
    }

    [Fact]
    public void DeviceProgramIsFullyCoveredByTheStText_WithNoNetworkSilentlyMissing()
    {
        var project = StarDeltaProject();
        var generation = DeviceLadderGenerator.Generate(StarDeltaRequest(), project);
        Assert.False(generation.HasErrors, Describe(generation.Diagnostics));

        var st = new LadderToStGenerator().Generate(generation.Program, project.Variables);
        Assert.False(st.HasErrors, Describe(st.Diagnostics));

        // Every network of the IR shows up in the text, in scan order, so the exporter cannot drop a rung.
        var positions = generation.Program.Networks
            .Select(network => st.Text.IndexOf(network.Id, StringComparison.Ordinal))
            .ToList();
        Assert.All(positions, position => Assert.True(position >= 0, "network id missing from the ST text"));
        Assert.Equal(positions.OrderBy(p => p), positions);

        // Declarations follow the project variable table, and the block is called unconditionally.
        Assert.Contains("Ton_SD : TON;", st.Text);
        Assert.Contains("Ton_SD(IN :=", st.Text);
        foreach (var network in generation.Program.Networks)
        foreach (var coil in network.Elements.OfType<OutputCoil>())
        {
            var condition = LadderConditionGraph.Reduce(network, coil).Condition;
            Assert.Contains($"{coil.Variable} := {LadderToStGenerator.ConditionText(condition)};", st.Text);
        }
    }

    // ---------------------------------------------------------------------------------------------------------------
    // PIPE-01: declared state output / entry-action fields reach the generated program (reported gap, now fixed)
    // ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public void StateActiveOutputsAndEntryActions_AreNotSilentlyDroppedByTheGenerator()
    {
        var project = ConveyorProject();
        var machine = project.StateMachines[0];
        var projectWithOutputs = project with
        {
            StateMachines =
            [
                machine with
                {
                    States = machine.States
                        .Select(state => state.Id == "S1"
                            ? state with { ActiveOutputs = ["Out_Run"], EntryActions = ["StepNo := 2"] }
                            : state)
                        .ToList()
                }
            ]
        };

        var validation = EngineeringProjectValidator.Default.Validate(projectWithOutputs);
        Assert.True(validation.IsValid, Describe(validation.Diagnostics));

        var generation = StateMachineLadderGenerator.Generate(projectWithOutputs, "SM_Conv", Mapping);
        Assert.False(generation.HasErrors, Describe(generation.Diagnostics));

        // The declared active output reaches the IR as exactly one ordinary coil: no later rung can clobber the tag, and
        // the tag keeps the requirement of its own declaration.
        var output = Network(generation.Program, "NET_OUT_001");
        Assert.Equal("Out_Run", Assert.Single(output.Elements.OfType<OutputCoil>()).Variable);
        Assert.Equal(1, generation.Program.Networks
            .SelectMany(network => network.Elements)
            .Count(element => LadderValidator.IsCoil(element) && element.Variable == "Out_Run"));
        Assert.Contains("R-RUN", output.SourceRequirementIds);

        // The entry action reaches the IR as a MOVE to the declared state variable from the declared source, and the
        // generated one-shot latch makes it run once per entry (it starts FALSE, so the initial state's first scan counts).
        var entry = Network(generation.Program, "NET_EA_002_001");
        var move = Assert.Single(entry.Elements.OfType<Move>());
        Assert.Equal("StepNo", move.Target);
        Assert.Equal("2", move.Source);
        Assert.Contains(entry.Elements, element => element is NormallyOpenContact { Variable: "StepNo_Running" });
        Assert.Contains(entry.Elements, element => element is NormallyClosedContact { Variable: "StepNo_Running_PREV" });

        var latch = Assert.Single(generation.Variables, variable => variable.Name == "StepNo_Running_PREV");
        Assert.Null(latch.InitialValue);
        Assert.Equal(VariableKind.Internal, latch.Kind);
        Network(generation.Program, "NET_PREV_002");

        // The enabled state-number mapping writes StepNo as well, so that overlap is reported instead of staying silent.
        Assert.Contains(generation.Diagnostics, d => d.Code == StateMachineDiagnosticCodes.EntryActionOverwritten
                                                    && d.Severity == DiagnosticSeverity.Warning);

        // Behaviour, not just structure: the simulator drives both effects through the generated program.
        var simulator = SimulatorFor(projectWithOutputs, generation);
        simulator.StepScan();
        Assert.False(Truthy(simulator, "Out_Run")); // Idle does not declare the output
        Assert.Equal(1L, simulator.Read("StepNo").AsInt());

        Assert.True(simulator.TrySetInput("In_Start", "true"));
        simulator.StepScan();
        Assert.True(Truthy(simulator, "StepNo_Running"));
        Assert.True(Truthy(simulator, "Out_Run")); // Running declares the output
        Assert.Equal(2L, simulator.Read("StepNo").AsInt());

        // Entering is a one-shot: the latch keeps the action from re-running while Running stays active.
        Assert.True(Truthy(simulator, "StepNo_Running_PREV"));
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Fixtures
    // ---------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Conveyor station used by every state-machine test: two inputs, one run output, an INT step number, two devices
    /// bound to the tags, a two-state machine and one verification scenario that asserts the step number.
    /// Deliberately free of <see cref="StateDefinition.ActiveOutputs"/> / <see cref="StateDefinition.EntryActions"/> so that
    /// the zero-diagnostic baseline stays honest; the PIPE-01 test mutates the project to cover those declarations.
    /// </summary>
    private static EngineeringProject ConveyorProject() => new()
    {
        ProjectId = "PRJ-PIPE-SM",
        Title = "Pipeline integration conveyor",
        Description = "Vendor-neutral project used to drive the whole offline engineering pipeline.",
        Requirements =
        [
            Requirement("R-START", RequirementCategory.Io, "Start push button"),
            Requirement("R-ESTOP", RequirementCategory.Safety, "Emergency stop returns the sequence to Idle"),
            Requirement("R-RUN", RequirementCategory.Io, "Run output"),
            Requirement("R-SEQ", RequirementCategory.Sequencing, "Idle to Running sequence"),
            Requirement("R-DOC", RequirementCategory.Documentation, "Commissioning note")
        ],
        Variables =
        [
            Variable("In_Start", "BOOL", VariableKind.Input, requirementIds: ["R-START"]),
            Variable("In_EStop", "BOOL", VariableKind.Input, requirementIds: ["R-ESTOP"]),
            Variable("Out_Run", "BOOL", VariableKind.Output, requirementIds: ["R-RUN"]),
            Variable("StepNo", "INT", VariableKind.Internal, requirementIds: ["R-SEQ"])
        ],
        Devices =
        [
            new DeviceDefinition
            {
                Id = "D_Panel",
                Name = "Operator panel",
                Kind = DeviceKind.Sensor,
                SourceRequirementIds = ["R-START"],
                Signals = [Signal("Start", "In_Start"), Signal("EStop", "In_EStop")]
            },
            new DeviceDefinition
            {
                Id = "D_Drive",
                Name = "Conveyor drive",
                Kind = DeviceKind.Motor,
                SourceRequirementIds = ["R-RUN"],
                Signals = [Signal("Run", "Out_Run", SignalDirection.Output)]
            }
        ],
        StateMachines =
        [
            new StateMachineDefinition
            {
                Id = "SM_Conv",
                Name = "Conveyor sequence",
                StateVariable = "StepNo",
                InitialStateId = "S0",
                SourceRequirementIds = ["R-SEQ"],
                States =
                [
                    new StateDefinition { Id = "S0", Name = "Idle" },
                    new StateDefinition { Id = "S1", Name = "Running" }
                ],
                Transitions =
                [
                    new StateTransition
                    {
                        Id = "T_Start",
                        FromStateId = "S0",
                        ToStateId = "S1",
                        Condition = "In_Start AND NOT In_EStop",
                        SourceRequirementIds = ["R-SEQ"]
                    },
                    new StateTransition
                    {
                        Id = "T_Stop",
                        FromStateId = "S1",
                        ToStateId = "S0",
                        Condition = "In_EStop",
                        SourceRequirementIds = ["R-ESTOP"]
                    }
                ]
            }
        ],
        Scenarios =
        [
            new VerificationScenario
            {
                Id = "SC_StartStop",
                Title = "Sequence starts on Start and returns to Idle on E-stop",
                SourceRequirementIds = ["R-DOC", "R-RUN"],
                InitialInputs = new Dictionary<string, string> { ["In_Start"] = "false", ["In_EStop"] = "false" },
                Steps =
                [
                    new ScenarioStep
                    {
                        Comment = "cold start: Idle is the active state",
                        SettleScans = 1,
                        Assertions =
                        [
                            new ScenarioAssertion
                            {
                                Variable = "StepNo",
                                Operator = AssertionOperator.Equals,
                                Expected = "1",
                                SourceRequirementIds = ["R-SEQ"]
                            }
                        ]
                    },
                    new ScenarioStep
                    {
                        Comment = "press Start",
                        SetInputs = new Dictionary<string, string> { ["In_Start"] = "true" },
                        SettleScans = 2,
                        Assertions =
                        [
                            new ScenarioAssertion
                            {
                                Variable = "StepNo",
                                Operator = AssertionOperator.Equals,
                                Expected = "2",
                                SourceRequirementIds = ["R-SEQ"]
                            }
                        ]
                    },
                    new ScenarioStep
                    {
                        Comment = "E-stop returns to Idle",
                        SetInputs = new Dictionary<string, string> { ["In_Start"] = "false", ["In_EStop"] = "true" },
                        SettleScans = 2,
                        Assertions =
                        [
                            new ScenarioAssertion
                            {
                                Variable = "StepNo",
                                Operator = AssertionOperator.Equals,
                                Expected = "1",
                                SourceRequirementIds = ["R-ESTOP"]
                            }
                        ]
                    }
                ]
            }
        ]
    };

    /// <summary>Star-delta starter: three contactors, a TON instance and the six field tags the archetype requires.</summary>
    private static EngineeringProject StarDeltaProject() => new()
    {
        ProjectId = "PRJ-PIPE-DEV",
        Title = "Pipeline integration star-delta starter",
        Requirements =
        [
            Requirement("R-SD", RequirementCategory.Functional, "Star-delta starter with timed transition")
        ],
        Variables =
        [
            Variable("In_Start", "BOOL", VariableKind.Input, requirementIds: ["R-SD"]),
            Variable("In_Stop", "BOOL", VariableKind.Input, requirementIds: ["R-SD"]),
            Variable("In_Overload", "BOOL", VariableKind.Input, requirementIds: ["R-SD"]),
            Variable("Out_Main", "BOOL", VariableKind.Output, requirementIds: ["R-SD"]),
            Variable("Out_Star", "BOOL", VariableKind.Output, requirementIds: ["R-SD"]),
            Variable("Out_Delta", "BOOL", VariableKind.Output, requirementIds: ["R-SD"]),
            Variable("Ton_SD", "TON", VariableKind.Instance, requirementIds: ["R-SD"])
        ],
        Devices =
        [
            new DeviceDefinition
            {
                Id = "D_SD",
                Name = "Star-delta starter",
                Kind = DeviceKind.Motor,
                SourceRequirementIds = ["R-SD"],
                Signals =
                [
                    Signal("Start", "In_Start"),
                    Signal("Stop", "In_Stop"),
                    Signal("Overload", "In_Overload"),
                    Signal("Main", "Out_Main", SignalDirection.Output),
                    Signal("Star", "Out_Star", SignalDirection.Output),
                    Signal("Delta", "Out_Delta", SignalDirection.Output)
                ]
            }
        ]
    };

    /// <summary>Request without <see cref="DeviceLadderRequest.SourceRequirementIds"/>, so the device's own ids are used.</summary>
    private static DeviceLadderRequest StarDeltaRequest() => new()
    {
        DeviceId = "D_SD",
        Archetype = DeviceArchetype.StarDeltaStarter,
        Variables = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [DeviceRole.Start] = "In_Start",
            [DeviceRole.Stop] = "In_Stop",
            [DeviceRole.Overload] = "In_Overload",
            [DeviceRole.MainContactor] = "Out_Main",
            [DeviceRole.StarContactor] = "Out_Star",
            [DeviceRole.DeltaContactor] = "Out_Delta",
            [DeviceRole.StarDeltaTimer] = "Ton_SD"
        },
        Presets = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [DeviceRole.StarDeltaTransition] = "T#3s"
        }
    };

    /// <summary>One network per unsupported node, each fed from the rail through a real contact.</summary>
    private static LadderProgram ProgramWithUnsupportedNodes() => new(
        "PGM_UNSUPPORTED",
        "Nodes that the Level-1 stages cannot execute",
        [
            new LadderNetwork(
                "NET_VENDOR",
                "Vendor instruction",
                "Vendor instruction has no IR or ST equivalent.",
                [
                    PowerRailLeft.Create(),
                    new NormallyOpenContact { Id = "C_VENDOR", Variable = "In_Start" },
                    new VendorInstruction
                    {
                        Id = "V_VENDOR",
                        Vendor = "Siemens",
                        InstructionCode = "MOVE_BLK",
                        Operands = ["In_Start"]
                    },
                    PowerRailRight.Create()
                ],
                [
                    new LadderConnection(LadderNetwork.LeftRailId, LadderElement.OutPort, "C_VENDOR", LadderElement.InPort),
                    new LadderConnection("C_VENDOR", LadderElement.OutPort, "V_VENDOR", LadderElement.InPort)
                ],
                ["R-START"]),
            new LadderNetwork(
                "NET_FB",
                "Function block call",
                "Function block call has an ST form but no Level-1 semantics.",
                [
                    PowerRailLeft.Create(),
                    new NormallyOpenContact { Id = "C_FB", Variable = "In_Start" },
                    new FunctionBlockCall
                    {
                        Id = "FB_RS",
                        BlockType = "RS",
                        Instance = "Rs1",
                        Arguments = new Dictionary<string, string>(StringComparer.Ordinal) { ["SET"] = "In_Start" }
                    },
                    PowerRailRight.Create()
                ],
                [
                    new LadderConnection(LadderNetwork.LeftRailId, LadderElement.OutPort, "C_FB", LadderElement.InPort),
                    new LadderConnection("C_FB", LadderElement.OutPort, "FB_RS", LadderElement.InPort)
                ],
                ["R-START"])
        ],
        LadderIrSchema.Version);

    // ---------------------------------------------------------------------------------------------------------------
    // Helpers
    // ---------------------------------------------------------------------------------------------------------------

    private static VariableDefinition Variable(
        string name,
        string dataType,
        VariableKind kind,
        string? initialValue = null,
        params string[] requirementIds) => new()
    {
        Name = name,
        DataType = dataType,
        Kind = kind,
        InitialValue = initialValue,
        SourceRequirementIds = requirementIds
    };

    private static RequirementDefinition Requirement(string id, RequirementCategory category, string title) => new()
    {
        Id = id,
        Title = title,
        Category = category,
        Priority = 50,
        AcceptanceCriteria = [$"{id} is observable on the generated program"]
    };

    private static DeviceSignal Signal(string name, string variable, SignalDirection direction = SignalDirection.Input) => new()
    {
        Name = name,
        Variable = variable,
        Direction = direction
    };

    /// <summary>Project variable table plus the variables a generator added, project declarations winning on a clash.</summary>
    private static IReadOnlyList<VariableDefinition> Merged(EngineeringProject project, LadderGenerationResult generation)
        => project.Variables
            .Concat(generation.Variables)
            .DistinctBy(variable => variable.Name, StringComparer.Ordinal)
            .ToList();

    /// <summary>Level-1 simulator over the *generated* program and the merged variable table.</summary>
    private static ILadderSimulator SimulatorFor(EngineeringProject project, LadderGenerationResult generation)
        => LadderSimulatorFactory.Instance.Create(generation.Program, Merged(project, generation), ScanCycleMs);

    private static bool Truthy(ILadderSimulator simulator, string variable) => simulator.Read(variable).IsTruthy();

    private static LadderNetwork Network(LadderProgram program, string networkId)
        => Assert.Single(program.Networks, network => network.Id == networkId);

    /// <summary>Every requirement id cited by the IR: networks, elements and generated variables.</summary>
    private static HashSet<string> RequirementIdsOf(LadderProgram program)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var network in program.Networks)
        {
            ids.UnionWith(network.SourceRequirementIds);
            foreach (var element in network.Elements) ids.UnionWith(element.SourceRequirementIds);
        }
        return ids;
    }

    private static string Describe(IEnumerable<LadderDiagnostic> diagnostics)
        => string.Join(
            Environment.NewLine,
            diagnostics.Select(d => $"{d.Severity} {d.Code} [{d.NetworkId}/{d.ElementId}] {d.Message}"));
}
