using PlcMcp.Engineering.Models;
using PlcMcp.Engineering.Projects;
using PlcMcp.Engineering.Projects.Validation;
using Xunit;

namespace PlcMcp.Engineering.Tests.Projects;

/// <summary>
/// Locks the PRJ-* rule set of <see cref="EngineeringProjectValidator"/>: one test per diagnostic code plus the
/// zero-diagnostic baseline. The rules are pure static analysis, so the tests never touch a device or a vendor IDE.
/// </summary>
public class EngineeringProjectValidatorTests
{
    private static ProjectValidationResult Validate(EngineeringProject project)
        => EngineeringProjectValidator.Default.Validate(project);

    private static EngineeringProject WithVariables(EngineeringProject project, params VariableDefinition[] extra)
        => project with { Variables = [.. project.Variables, .. extra] };

    private static EngineeringProject WithDevices(EngineeringProject project, params DeviceDefinition[] extra)
        => project with { Devices = [.. project.Devices, .. extra] };

    private static EngineeringProject WithRequirements(EngineeringProject project, params RequirementDefinition[] extra)
        => project with { Requirements = [.. project.Requirements, .. extra] };

    private static EngineeringProject WithMachine(EngineeringProject project, StateMachineDefinition machine)
        => project with { StateMachines = [machine] };

    private static StateMachineDefinition CleanMachine() => ProjectTestProjects.Clean().StateMachines[0];

    [Fact]
    public void CleanProject_HasNoDiagnostics()
    {
        var result = Validate(ProjectTestProjects.Clean());

        Assert.Empty(result.Diagnostics);
        Assert.True(result.IsValid);
        Assert.False(result.HasErrors);
        Assert.Equal(0, result.ErrorCount);
        Assert.Equal(0, result.WarningCount);
        Assert.Equal(8, result.VariableCount);
        Assert.Equal(9, result.RequirementCount);
        Assert.Contains("passed all project checks", result.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public void DuplicateVariableName_ReportsPrj001()
    {
        var project = WithVariables(ProjectTestProjects.Clean(),
            ProjectTestProjects.Variable("in_start", "BOOL", VariableKind.Input));

        var result = Validate(project);

        var diagnostic = Assert.Single(result.OfCode(ProjectDiagnosticCodes.DuplicateVariable));
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Equal("variable:in_start", diagnostic.ElementId);
        Assert.Contains("case-insensitively", diagnostic.Message, StringComparison.Ordinal);
        Assert.False(result.IsValid);
    }

    [Theory]
    [InlineData("1Start")]     // starts with a digit
    [InlineData("In-Start")]   // illegal character
    [InlineData("MY VAR")]     // whitespace
    [InlineData("TON")]        // reserved standard function block
    [InlineData("END_IF")]     // reserved keyword
    public void InvalidVariableName_ReportsPrj002(string name)
    {
        var project = WithVariables(ProjectTestProjects.Clean(),
            ProjectTestProjects.Variable(name, "BOOL"));

        var result = Validate(project);

        var diagnostic = Assert.Single(result.OfCode(ProjectDiagnosticCodes.InvalidVariableName));
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Contains(name, diagnostic.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void OverlongVariableName_ReportsPrj002()
    {
        var name = new string('A', EngineeringProjectValidator.MaxIdentifierLength + 1);
        var project = WithVariables(ProjectTestProjects.Clean(), ProjectTestProjects.Variable(name, "BOOL"));

        var result = Validate(project);

        var diagnostic = Assert.Single(result.OfCode(ProjectDiagnosticCodes.InvalidVariableName));
        Assert.Contains("longer than", diagnostic.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void MissingDataType_ReportsPrj003()
    {
        var project = WithVariables(ProjectTestProjects.Clean(),
            ProjectTestProjects.Variable("NoType", "  "));

        var result = Validate(project);

        var diagnostic = Assert.Single(result.OfCode(ProjectDiagnosticCodes.MissingDataType));
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Equal("variable:NoType", diagnostic.ElementId);
    }

    [Fact]
    public void InstanceKindWithNonInstanceDataType_ReportsPrj004()
    {
        var project = WithVariables(ProjectTestProjects.Clean(),
            ProjectTestProjects.Variable("Timer_Bad", "BOOL", VariableKind.Instance));

        var result = Validate(project);

        var diagnostic = Assert.Single(result.OfCode(ProjectDiagnosticCodes.KindUsageMismatch));
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Contains("Kind=Instance", diagnostic.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void NonInstanceKindWithInstanceDataType_ReportsPrj004()
    {
        var project = WithVariables(ProjectTestProjects.Clean(),
            ProjectTestProjects.Variable("Timer_Input", "TON", VariableKind.Input));

        var result = Validate(project);

        var diagnostic = Assert.Single(result.OfCode(ProjectDiagnosticCodes.KindUsageMismatch));
        Assert.Contains("Kind=Instance", diagnostic.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ConstantWithoutInitialValue_ReportsPrj004()
    {
        var project = WithVariables(ProjectTestProjects.Clean(),
            ProjectTestProjects.Variable("K_NoValue", "INT", VariableKind.Constant));

        var result = Validate(project);

        var diagnostic = Assert.Single(result.OfCode(ProjectDiagnosticCodes.KindUsageMismatch));
        Assert.Contains("initialValue", diagnostic.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DeviceSignalBindingUnknownVariable_ReportsPrj005()
    {
        var project = WithDevices(ProjectTestProjects.Clean(), new DeviceDefinition
        {
            Id = "D_Ghost",
            Name = "Ghost device",
            Signals = [ProjectTestProjects.Signal("Field", "Not_In_Table")]
        });

        var result = Validate(project);

        var diagnostic = Assert.Single(result.OfCode(ProjectDiagnosticCodes.UnresolvedDeviceVariable));
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Equal("device:D_Ghost/signal:Field", diagnostic.ElementId);
        Assert.Contains("Not_In_Table", diagnostic.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void InputSignalBoundToOutputVariable_ReportsPrj006()
    {
        var project = WithDevices(ProjectTestProjects.Clean(), new DeviceDefinition
        {
            Id = "D_Backfeed",
            Name = "Backfeed",
            Signals = [ProjectTestProjects.Signal("RunSense", "Out_Run")]
        });

        var result = Validate(project);

        var diagnostic = Assert.Single(result.OfCode(ProjectDiagnosticCodes.SignalDirectionConflict));
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Contains("Input signal", diagnostic.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void OutputSignalBoundToInputVariable_ReportsPrj006()
    {
        var project = WithDevices(ProjectTestProjects.Clean(), new DeviceDefinition
        {
            Id = "D_Drive",
            Name = "Drive",
            Signals = [ProjectTestProjects.Signal("Fault", "In_Start", SignalDirection.Output)]
        });

        var result = Validate(project);

        var diagnostic = Assert.Single(result.OfCode(ProjectDiagnosticCodes.SignalDirectionConflict));
        Assert.Contains("Output signal", diagnostic.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void StateVariableOutsideVariableTable_ReportsPrj007()
    {
        var machine = CleanMachine() with { StateVariable = "No_Such_Step" };
        var result = Validate(WithMachine(ProjectTestProjects.Clean(), machine));

        var diagnostic = Assert.Single(result.OfCode(ProjectDiagnosticCodes.UnresolvedStateVariable));
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Equal("stateMachine:SM1", diagnostic.ElementId);
        Assert.Contains("No_Such_Step", diagnostic.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void StateVariableNotInteger_ReportsPrj007()
    {
        var machine = CleanMachine() with { StateVariable = "Mode_Select" };
        var result = Validate(WithMachine(ProjectTestProjects.Clean(), machine));

        var diagnostic = Assert.Single(result.OfCode(ProjectDiagnosticCodes.UnresolvedStateVariable));
        Assert.Contains("integer type", diagnostic.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TransitionConditionUsingUnknownVariable_ReportsPrj008()
    {
        var machine = CleanMachine();
        var broken = machine with
        {
            Transitions = [machine.Transitions[0] with { Condition = "Start_Signal AND NOT In_EStop" }]
        };

        var result = Validate(WithMachine(ProjectTestProjects.Clean(), broken));

        var diagnostic = Assert.Single(result.OfCode(ProjectDiagnosticCodes.UnresolvedStateMachineVariable));
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Equal("stateMachine:SM1/transition:T1", diagnostic.ElementId);
        Assert.Contains("Start_Signal", diagnostic.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void EntryActionWritingReadOnlyVariable_ReportsPrj008()
    {
        var machine = CleanMachine();
        var running = machine.States[1] with { EntryActions = ["In_Start := true"] };
        var broken = machine with { States = [machine.States[0], running] };

        var result = Validate(WithMachine(ProjectTestProjects.Clean(), broken));

        var diagnostic = Assert.Single(result.OfCode(ProjectDiagnosticCodes.UnresolvedStateMachineVariable));
        Assert.Contains("cannot be written", diagnostic.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ScenarioAssertingUnknownVariable_ReportsPrj009()
    {
        var clean = ProjectTestProjects.Clean();
        var scenario = clean.Scenarios[0] with
        {
            Steps =
            [
                new ScenarioStep
                {
                    Assertions = [new ScenarioAssertion { Variable = "Ghost_Output", Operator = AssertionOperator.IsTrue }]
                }
            ]
        };
        var project = clean with { Scenarios = [scenario] };

        var result = Validate(project);

        var diagnostic = Assert.Single(result.OfCode(ProjectDiagnosticCodes.UnresolvedScenarioVariable));
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Equal("scenario:SC1/step:0/assertion:0", diagnostic.ElementId);
    }

    [Fact]
    public void ScenarioDrivingOutputVariable_ReportsPrj009()
    {
        var clean = ProjectTestProjects.Clean();
        var scenario = clean.Scenarios[0] with
        {
            InitialInputs = new Dictionary<string, string> { ["Out_Run"] = "true" }
        };

        var result = Validate(clean with { Scenarios = [scenario] });

        var diagnostic = Assert.Single(result.OfCode(ProjectDiagnosticCodes.UnresolvedScenarioVariable));
        Assert.Contains("may only drive Input or Internal", diagnostic.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void UnknownRequirementReference_ReportsPrj010AsWarning()
    {
        var project = WithVariables(ProjectTestProjects.Clean(),
            ProjectTestProjects.Variable("Untraced", "BOOL", requirementIds: ["R-GHOST"]));

        var result = Validate(project);

        var diagnostic = Assert.Single(result.OfCode(ProjectDiagnosticCodes.UnknownRequirementReference));
        Assert.Equal(DiagnosticSeverity.Warning, diagnostic.Severity);
        Assert.Equal("R-GHOST", diagnostic.RequirementId);
        Assert.True(result.IsValid); // a traceability warning does not invalidate the project
        Assert.Equal(1, result.WarningCount);
    }

    [Fact]
    public void DuplicateRequirementId_ReportsPrj011()
    {
        var project = WithRequirements(ProjectTestProjects.Clean(),
            ProjectTestProjects.Requirement("R-SEQ", RequirementCategory.Sequencing, "Duplicate"));

        var result = Validate(project);

        var diagnostic = Assert.Single(result.OfCode(ProjectDiagnosticCodes.DuplicateId));
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Equal("R-SEQ", diagnostic.RequirementId);
        Assert.Equal("requirement:R-SEQ", diagnostic.ElementId);
    }

    [Fact]
    public void DuplicateDeviceId_ReportsPrj011()
    {
        var project = WithDevices(ProjectTestProjects.Clean(), new DeviceDefinition
        {
            Id = "D_In",
            Name = "Second operator panel",
            Signals = [ProjectTestProjects.Signal("Start2", "In_Start")]
        });

        var result = Validate(project);

        var diagnostic = Assert.Single(result.OfCode(ProjectDiagnosticCodes.DuplicateId));
        Assert.Equal("device:D_In", diagnostic.ElementId);
    }

    [Fact]
    public void TransitionToUnknownState_ReportsPrj012()
    {
        var machine = CleanMachine();
        var broken = machine with
        {
            Transitions = [machine.Transitions[0] with { ToStateId = "S9" }]
        };

        var result = Validate(WithMachine(ProjectTestProjects.Clean(), broken));

        var diagnostic = Assert.Single(result.OfCode(ProjectDiagnosticCodes.BrokenStateMachineTopology));
        Assert.Contains("S9", diagnostic.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void UnknownInitialState_ReportsPrj012()
    {
        var machine = CleanMachine() with { InitialStateId = "S7" };
        var result = Validate(WithMachine(ProjectTestProjects.Clean(), machine));

        var diagnostic = Assert.Single(result.OfCode(ProjectDiagnosticCodes.BrokenStateMachineTopology));
        Assert.Contains("initialStateId", diagnostic.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void EveryDocumentedCode_IsStable()
    {
        // Codes are part of the tool contract; renaming one silently would break every consumer.
        Assert.Equal("PRJ-001", ProjectDiagnosticCodes.DuplicateVariable);
        Assert.Equal("PRJ-002", ProjectDiagnosticCodes.InvalidVariableName);
        Assert.Equal("PRJ-003", ProjectDiagnosticCodes.MissingDataType);
        Assert.Equal("PRJ-004", ProjectDiagnosticCodes.KindUsageMismatch);
        Assert.Equal("PRJ-005", ProjectDiagnosticCodes.UnresolvedDeviceVariable);
        Assert.Equal("PRJ-006", ProjectDiagnosticCodes.SignalDirectionConflict);
        Assert.Equal("PRJ-007", ProjectDiagnosticCodes.UnresolvedStateVariable);
        Assert.Equal("PRJ-008", ProjectDiagnosticCodes.UnresolvedStateMachineVariable);
        Assert.Equal("PRJ-009", ProjectDiagnosticCodes.UnresolvedScenarioVariable);
        Assert.Equal("PRJ-010", ProjectDiagnosticCodes.UnknownRequirementReference);
        Assert.Equal("PRJ-011", ProjectDiagnosticCodes.DuplicateId);
        Assert.Equal("PRJ-012", ProjectDiagnosticCodes.BrokenStateMachineTopology);
    }

    [Fact]
    public void Validate_RejectsNullProject()
    {
        Assert.Throws<ArgumentNullException>(() => Validate(null!));
    }
}
