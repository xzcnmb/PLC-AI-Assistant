using PlcMcp.Engineering.Projects;

namespace PlcMcp.Engineering.Tests.Projects;

/// <summary>
/// Reference projects shared by <see cref="EngineeringProjectValidatorTests"/> and <see cref="RequirementGateTests"/>.
/// <see cref="Clean"/> is internally consistent: every requirement is traced to a variable that matches its category
/// profile, every device signal binds a variable with a compatible kind, and the state machine / scenario only use
/// declared variables. It must therefore produce zero diagnostics from both validators.
/// </summary>
public static class ProjectTestProjects
{
    public static VariableDefinition Variable(
        string name,
        string dataType,
        VariableKind kind = VariableKind.Internal,
        string? initialValue = null,
        params string[] requirementIds) => new()
    {
        Name = name,
        DataType = dataType,
        Kind = kind,
        InitialValue = initialValue,
        SourceRequirementIds = requirementIds
    };

    public static RequirementDefinition Requirement(
        string id,
        RequirementCategory category,
        string? title = null) => new()
    {
        Id = id,
        Title = title ?? $"Requirement {id}",
        Category = category,
        Priority = 50,
        AcceptanceCriteria = [$"{id} is observable from the PLC program"]
    };

    public static DeviceSignal Signal(
        string name,
        string variable,
        SignalDirection direction = SignalDirection.Input,
        string dataType = "BOOL") => new()
    {
        Name = name,
        Variable = variable,
        Direction = direction,
        DataType = dataType
    };

    /// <summary>A small conveyor station: one input pair, one run output, an interlock, a timer, a step number and an HMI word.</summary>
    public static EngineeringProject Clean() => new()
    {
        ProjectId = "P-CLEAN",
        Title = "Clean reference project",
        Description = "Used as the zero-diagnostic baseline by the project validator and requirement gate tests.",
        Requirements =
        [
            Requirement("R-IO-IN", RequirementCategory.Io, "Start push button"),
            Requirement("R-IO-OUT", RequirementCategory.Io, "Run output"),
            Requirement("R-SAFE", RequirementCategory.Safety, "Emergency stop drops the run output"),
            Requirement("R-INTLK", RequirementCategory.Interlock, "Guarding interlock"),
            Requirement("R-TIME", RequirementCategory.Timing, "Run-on delay"),
            Requirement("R-SEQ", RequirementCategory.Sequencing, "Idle to running sequence"),
            Requirement("R-HMI", RequirementCategory.Hmi, "Mode selection on the HMI"),
            Requirement("R-FUNC", RequirementCategory.Functional, "Mode selection is honoured"),
            Requirement("R-DOC", RequirementCategory.Documentation, "Operating manual section 3")
        ],
        Variables =
        [
            Variable("In_Start", "BOOL", VariableKind.Input, requirementIds: ["R-IO-IN"]),
            Variable("In_EStop", "BOOL", VariableKind.Input, requirementIds: ["R-SAFE"]),
            Variable("Out_Run", "BOOL", VariableKind.Output, requirementIds: ["R-IO-OUT"]),
            Variable("Intlk_Ready", "BOOL", VariableKind.Internal, requirementIds: ["R-INTLK"]),
            Variable("Ton1", "TON", VariableKind.Instance, requirementIds: ["R-TIME"]),
            Variable("StepNo", "INT", VariableKind.Internal, requirementIds: ["R-SEQ"]),
            Variable("Hmi_Mode", "INT", VariableKind.Internal, requirementIds: ["R-HMI"]),
            Variable("Mode_Select", "BOOL", VariableKind.Internal, requirementIds: ["R-FUNC"])
        ],
        Devices =
        [
            new DeviceDefinition
            {
                Id = "D_In",
                Name = "Operator panel",
                Kind = DeviceKind.Sensor,
                SourceRequirementIds = ["R-IO-IN"],
                Signals =
                [
                    Signal("Start", "In_Start"),
                    Signal("EStop", "In_EStop")
                ]
            },
            new DeviceDefinition
            {
                Id = "D_Out",
                Name = "Conveyor drive",
                Kind = DeviceKind.Motor,
                SourceRequirementIds = ["R-IO-OUT"],
                Signals = [Signal("Run", "Out_Run", SignalDirection.Output)]
            }
        ],
        StateMachines =
        [
            new StateMachineDefinition
            {
                Id = "SM1",
                Name = "Conveyor sequence",
                StateVariable = "StepNo",
                InitialStateId = "S0",
                SourceRequirementIds = ["R-SEQ"],
                States =
                [
                    new StateDefinition { Id = "S0", Name = "Idle" },
                    new StateDefinition
                    {
                        Id = "S1",
                        Name = "Running",
                        ActiveOutputs = ["Out_Run"],
                        EntryActions = ["Mode_Select := true"]
                    }
                ],
                Transitions =
                [
                    new StateTransition
                    {
                        Id = "T1",
                        FromStateId = "S0",
                        ToStateId = "S1",
                        Condition = "In_Start AND NOT In_EStop",
                        SourceRequirementIds = ["R-SEQ"]
                    }
                ]
            }
        ],
        Scenarios =
        [
            new VerificationScenario
            {
                Id = "SC1",
                Title = "Start and stop",
                SourceRequirementIds = ["R-DOC", "R-IO-OUT"],
                InitialInputs = new Dictionary<string, string> { ["In_EStop"] = "false" },
                Steps =
                [
                    new ScenarioStep
                    {
                        Comment = "press start",
                        SetInputs = new Dictionary<string, string> { ["In_Start"] = "true" },
                        SettleScans = 3,
                        Assertions =
                        [
                            new ScenarioAssertion
                            {
                                Variable = "Out_Run",
                                Operator = AssertionOperator.IsTrue,
                                SourceRequirementIds = ["R-IO-OUT"]
                            }
                        ]
                    }
                ]
            }
        ]
    };
}
