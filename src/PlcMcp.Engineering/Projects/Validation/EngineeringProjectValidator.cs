using System.Text.RegularExpressions;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Models;

namespace PlcMcp.Engineering.Projects.Validation;

public interface IEngineeringProjectValidator
{
    ProjectValidationResult Validate(EngineeringProject project);
}

/// <summary>
/// Static consistency checks over the vendor-neutral <see cref="EngineeringProject"/>: variable table, requirement
/// references, devices, state machines and verification scenarios. Pure analysis - nothing is generated, compiled,
/// downloaded or executed, and no vendor IDE / PLC / simulator is involved, so it is safe to run on production data.
/// <para>
/// Diagnostics reuse <see cref="LadderDiagnostic"/> (the pipeline-wide finding record) with codes documented on
/// <see cref="ProjectDiagnosticCodes"/>. <see cref="LadderDiagnostic.ElementId"/> is filled with a
/// <see cref="ProjectDiagnosticCodes.ElementKeys"/> key so the caller can point at the offending project element;
/// <see cref="LadderDiagnostic.RequirementId"/> is filled when the finding is about a requirement.
/// </para>
/// <para>
/// Variable names are compared case-insensitively (IEC 61131-3 identifiers are case-insensitive), so a duplicate
/// <c>Start</c>/<c>start</c> pair is reported once as PRJ-001 on the second declaration.
/// </para>
/// </summary>
public sealed class EngineeringProjectValidator : IEngineeringProjectValidator
{
    public static EngineeringProjectValidator Default { get; } = new();

    /// <summary>Maximum identifier length accepted by the common vendor compilers.</summary>
    public const int MaxIdentifierLength = 128;

    private static readonly Regex IdentifierRegex = new(@"^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.CultureInvariant);

    /// <summary>IEC 61131-3 keywords plus the standard function-block names reserved by <see cref="VariableDefinition.StandardInstanceTypes"/>.</summary>
    private static readonly HashSet<string> ReservedWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "AND", "OR", "XOR", "NOT", "MOD", "TRUE", "FALSE",
        "IF", "THEN", "ELSIF", "ELSE", "END_IF", "CASE", "OF", "END_CASE",
        "FOR", "TO", "BY", "DO", "END_FOR", "WHILE", "END_WHILE", "REPEAT", "UNTIL", "END_REPEAT",
        "EXIT", "RETURN", "JMP",
        "VAR", "VAR_INPUT", "VAR_OUTPUT", "VAR_IN_OUT", "VAR_GLOBAL", "VAR_TEMP", "END_VAR",
        "PROGRAM", "END_PROGRAM", "FUNCTION", "END_FUNCTION", "FUNCTION_BLOCK", "END_FUNCTION_BLOCK",
        "TYPE", "END_TYPE", "STRUCT", "END_STRUCT", "ARRAY", "AT",
        "TON", "TOF", "TP", "CTU", "CTD", "CTUD", "RS", "SR", "R_TRIG", "F_TRIG", "SEMA", "CTR"
    };

    /// <summary>
    /// Tokenizes a <see cref="ConditionExpression"/> style expression. Literals (string, time/date, numeric) are matched
    /// first so that things like <c>T#3s</c> never leak an <c>T</c> identifier.
    /// </summary>
    private static readonly Regex ConditionTokenRegex = new(
        @"'(?:[^']|'')*'|\b(?:[TtDd]\#[0-9A-Za-z_.:#+\-]+)|\b\d+(?:\.\d+)?(?:[eE][+\-]?\d+)?|[A-Za-z_][A-Za-z0-9_]*(?:\.[A-Za-z_][A-Za-z0-9_]*)*",
        RegexOptions.CultureInvariant);

    private static readonly HashSet<string> ConditionKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "AND", "OR", "NOT", "XOR", "TRUE", "FALSE",
        "R_EDGE", "R_TRIG", "F_EDGE", "F_TRIG", "FAL"
    };

    private static readonly Regex EntryActionRegex = new(
        @"^\s*(?<target>[A-Za-z_][A-Za-z0-9_]*(?:\.[A-Za-z_][A-Za-z0-9_]*)?)\s*:=\s*(?<source>.+?)\s*$",
        RegexOptions.CultureInvariant);

    public ProjectValidationResult Validate(EngineeringProject project)
    {
        ArgumentNullException.ThrowIfNull(project);

        var diagnostics = new List<LadderDiagnostic>();
        var variables = BuildVariableIndex(project.Variables, diagnostics);

        ValidateRequirementTable(project, diagnostics);
        ValidateDevices(project, variables, diagnostics);
        ValidateStateMachines(project, variables, diagnostics);
        ValidateScenarios(project, variables, diagnostics);
        ValidateRequirementReferences(project, diagnostics);

        var ordered = diagnostics
            .OrderBy(d => d.Code, StringComparer.Ordinal)
            .ThenBy(d => d.ElementId ?? string.Empty, StringComparer.Ordinal)
            .ThenBy(d => d.Message, StringComparer.Ordinal)
            .ToList();

        var errors = ordered.Count(d => d.Severity == DiagnosticSeverity.Error);
        var warnings = ordered.Count(d => d.Severity == DiagnosticSeverity.Warning);
        var isValid = errors == 0;

        var summary = ordered.Count == 0
            ? $"Project '{project.ProjectId}' passed all project checks ({project.Variables.Count} variable(s), "
              + $"{project.Requirements.Count} requirement(s), {project.Devices.Count} device(s), "
              + $"{project.StateMachines.Count} state machine(s), {project.Scenarios.Count} scenario(s))."
            : $"Project '{project.ProjectId}' produced {errors} error(s) and {warnings} warning(s) from "
              + $"{project.Variables.Count} variable(s), {project.Requirements.Count} requirement(s), "
              + $"{project.Devices.Count} device(s), {project.StateMachines.Count} state machine(s), "
              + $"{project.Scenarios.Count} scenario(s).";

        return new ProjectValidationResult(
            IsValid: isValid,
            HasErrors: errors > 0,
            Diagnostics: ordered,
            VariableCount: project.Variables.Count,
            RequirementCount: project.Requirements.Count,
            DeviceCount: project.Devices.Count,
            StateMachineCount: project.StateMachines.Count,
            ScenarioCount: project.Scenarios.Count,
            ErrorCount: errors,
            WarningCount: warnings,
            Summary: summary);
    }

    // ---------------------------------------------------------------- variable table (PRJ-001 .. PRJ-004)

    private static IReadOnlyDictionary<string, VariableDefinition> BuildVariableIndex(
        IReadOnlyList<VariableDefinition> variables,
        List<LadderDiagnostic> diagnostics)
    {
        var index = new Dictionary<string, VariableDefinition>(StringComparer.OrdinalIgnoreCase);

        foreach (var variable in variables)
        {
            var elementId = ProjectDiagnosticCodes.ElementKeys.Variable(variable.Name);

            if (string.IsNullOrWhiteSpace(variable.Name))
            {
                Add(diagnostics, DiagnosticSeverity.Error, ProjectDiagnosticCodes.InvalidVariableName,
                    $"A variable is declared without a name; give the tag an IEC 61131-3 identifier.", elementId);
            }
            else
            {
                if (!IsValidIdentifier(variable.Name, out var reason))
                {
                    Add(diagnostics, DiagnosticSeverity.Error, ProjectDiagnosticCodes.InvalidVariableName,
                        $"Variable name '{variable.Name}' {reason}.", elementId);
                }

                if (!index.TryAdd(variable.Name, variable))
                {
                    Add(diagnostics, DiagnosticSeverity.Error, ProjectDiagnosticCodes.DuplicateVariable,
                        $"Variable '{variable.Name}' is declared more than once in the variable table "
                        + "(names are compared case-insensitively).", elementId);
                }
            }

            if (string.IsNullOrWhiteSpace(variable.DataType))
            {
                Add(diagnostics, DiagnosticSeverity.Error, ProjectDiagnosticCodes.MissingDataType,
                    $"Variable '{variable.Name}' has no dataType.", elementId);
            }
            else
            {
                var isInstanceType = VariableDefinition.StandardInstanceTypes.Contains(variable.DataType.Trim());
                if (variable.Kind == VariableKind.Instance && !isInstanceType)
                {
                    Add(diagnostics, DiagnosticSeverity.Error, ProjectDiagnosticCodes.KindUsageMismatch,
                        $"Variable '{variable.Name}' is Kind=Instance but dataType '{variable.DataType}' is not a function-block "
                        + $"instance type ({string.Join(", ", VariableDefinition.StandardInstanceTypes.OrderBy(t => t, StringComparer.Ordinal))}).",
                        elementId);
                }
                else if (variable.Kind != VariableKind.Instance && isInstanceType)
                {
                    Add(diagnostics, DiagnosticSeverity.Error, ProjectDiagnosticCodes.KindUsageMismatch,
                        $"Variable '{variable.Name}' uses function-block instance dataType '{variable.DataType}' but Kind={variable.Kind}; "
                        + "declare it with Kind=Instance.",
                        elementId);
                }
            }

            if (variable.Kind == VariableKind.Constant && string.IsNullOrWhiteSpace(variable.InitialValue))
            {
                Add(diagnostics, DiagnosticSeverity.Error, ProjectDiagnosticCodes.KindUsageMismatch,
                    $"Variable '{variable.Name}' is Kind=Constant but declares no initialValue, so it has no usable value.",
                    elementId);
            }
        }

        return index;
    }

    private static bool IsValidIdentifier(string name, out string reason)
    {
        if (name.Length > MaxIdentifierLength)
        {
            reason = $"is longer than {MaxIdentifierLength} characters";
            return false;
        }

        if (!IdentifierRegex.IsMatch(name))
        {
            reason = "is not an IEC 61131-3 identifier (ASCII letters, digits and '_', not starting with a digit)";
            return false;
        }

        if (ReservedWords.Contains(name))
        {
            reason = "is a reserved IEC 61131-3 word or a standard function-block name";
            return false;
        }

        reason = string.Empty;
        return true;
    }

    // ---------------------------------------------------------------- requirement table (PRJ-011)

    private static void ValidateRequirementTable(EngineeringProject project, List<LadderDiagnostic> diagnostics)
    {
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var requirement in project.Requirements)
        {
            if (!seenIds.Add(requirement.Id))
            {
                Add(diagnostics, DiagnosticSeverity.Error, ProjectDiagnosticCodes.DuplicateId,
                    $"Requirement id '{requirement.Id}' is declared more than once; ids must be unique because every "
                    + "generated element traces back to one.",
                    ProjectDiagnosticCodes.ElementKeys.Requirement(requirement.Id), requirement.Id);
            }
        }
    }

    // ---------------------------------------------------------------- devices (PRJ-005, PRJ-006, PRJ-011)

    private static void ValidateDevices(
        EngineeringProject project,
        IReadOnlyDictionary<string, VariableDefinition> variables,
        List<LadderDiagnostic> diagnostics)
    {
        var seenDeviceIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var device in project.Devices)
        {
            if (!seenDeviceIds.Add(device.Id))
            {
                Add(diagnostics, DiagnosticSeverity.Error, ProjectDiagnosticCodes.DuplicateId,
                    $"Device id '{device.Id}' is declared more than once.",
                    ProjectDiagnosticCodes.ElementKeys.Device(device.Id));
            }

            foreach (var signal in device.Signals)
            {
                var elementId = ProjectDiagnosticCodes.ElementKeys.DeviceSignal(device.Id, signal.Name);

                if (string.IsNullOrWhiteSpace(signal.Variable))
                {
                    Add(diagnostics, DiagnosticSeverity.Error, ProjectDiagnosticCodes.UnresolvedDeviceVariable,
                        $"Signal '{signal.Name}' of device '{device.Id}' binds no variable.", elementId);
                    continue;
                }

                if (!variables.TryGetValue(signal.Variable, out var variable))
                {
                    Add(diagnostics, DiagnosticSeverity.Error, ProjectDiagnosticCodes.UnresolvedDeviceVariable,
                        $"Signal '{signal.Name}' of device '{device.Id}' binds variable '{signal.Variable}', which is not in the "
                        + "project variable table.",
                        elementId);
                    continue;
                }

                var conflict = DescribeDirectionConflict(signal.Direction, variable.Kind);
                if (conflict is not null)
                {
                    Add(diagnostics, DiagnosticSeverity.Error, ProjectDiagnosticCodes.SignalDirectionConflict,
                        $"Signal '{signal.Name}' of device '{device.Id}': {conflict} (variable '{variable.Name}' is Kind={variable.Kind}).",
                        elementId);
                }
            }
        }
    }

    private static string? DescribeDirectionConflict(SignalDirection direction, VariableKind kind) => (direction, kind) switch
    {
        (SignalDirection.Input, VariableKind.Output) =>
            "an Input signal cannot be bound to an Output variable; use Kind=Input or Kind=Internal",
        (SignalDirection.Output, VariableKind.Input) =>
            "an Output signal cannot be bound to an Input variable; use Kind=Output or Kind=Internal",
        (SignalDirection.InOut, VariableKind.Input) =>
            "an InOut signal cannot be bound to an Input variable; use Kind=Internal or Kind=Output",
        (SignalDirection.InOut, VariableKind.Output) =>
            "an InOut signal cannot be bound to an Output variable; use Kind=Internal",
        (_, VariableKind.Constant) =>
            "a device signal cannot be bound to a Constant",
        _ => null
    };

    // ---------------------------------------------------------------- state machines (PRJ-007, PRJ-008, PRJ-011, PRJ-012)

    private static void ValidateStateMachines(
        EngineeringProject project,
        IReadOnlyDictionary<string, VariableDefinition> variables,
        List<LadderDiagnostic> diagnostics)
    {
        var seenMachineIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var machine in project.StateMachines)
        {
            var machineKey = ProjectDiagnosticCodes.ElementKeys.StateMachine(machine.Id);
            if (!seenMachineIds.Add(machine.Id))
            {
                Add(diagnostics, DiagnosticSeverity.Error, ProjectDiagnosticCodes.DuplicateId,
                    $"State machine id '{machine.Id}' is declared more than once.", machineKey);
            }

            ValidateStateVariable(machine, variables, machineKey, diagnostics);

            var stateIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var state in machine.States)
            {
                var stateKey = ProjectDiagnosticCodes.ElementKeys.State(machine.Id, state.Id);

                if (!stateIds.Add(state.Id))
                {
                    Add(diagnostics, DiagnosticSeverity.Error, ProjectDiagnosticCodes.DuplicateId,
                        $"State id '{state.Id}' appears more than once in state machine '{machine.Id}'.", stateKey);
                }

                foreach (var output in state.ActiveOutputs)
                {
                    RequireVariable(variables, output,
                        $"State '{state.Id}' of state machine '{machine.Id}' lists '{output}' as an active output",
                        stateKey, ProjectDiagnosticCodes.UnresolvedStateMachineVariable, diagnostics);
                }

                foreach (var entryAction in state.EntryActions)
                {
                    ValidateEntryAction(machine, state, entryAction, variables, stateKey, diagnostics);
                }
            }

            if (machine.States.Count == 0)
            {
                Add(diagnostics, DiagnosticSeverity.Error, ProjectDiagnosticCodes.BrokenStateMachineTopology,
                    $"State machine '{machine.Id}' declares no states.", machineKey);
            }
            else if (!stateIds.Contains(machine.InitialStateId))
            {
                Add(diagnostics, DiagnosticSeverity.Error, ProjectDiagnosticCodes.BrokenStateMachineTopology,
                    $"State machine '{machine.Id}' declares initialStateId '{machine.InitialStateId}', which is not one of its states.",
                    machineKey);
            }

            var transitionIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var transition in machine.Transitions)
            {
                var transitionKey = ProjectDiagnosticCodes.ElementKeys.Transition(machine.Id, transition.Id);

                if (!transitionIds.Add(transition.Id))
                {
                    Add(diagnostics, DiagnosticSeverity.Error, ProjectDiagnosticCodes.DuplicateId,
                        $"Transition id '{transition.Id}' appears more than once in state machine '{machine.Id}'.", transitionKey);
                }

                if (machine.States.Count > 0 && !stateIds.Contains(transition.FromStateId))
                {
                    Add(diagnostics, DiagnosticSeverity.Error, ProjectDiagnosticCodes.BrokenStateMachineTopology,
                        $"Transition '{transition.Id}' of state machine '{machine.Id}' starts at unknown state '{transition.FromStateId}'.",
                        transitionKey);
                }

                if (machine.States.Count > 0 && !stateIds.Contains(transition.ToStateId))
                {
                    Add(diagnostics, DiagnosticSeverity.Error, ProjectDiagnosticCodes.BrokenStateMachineTopology,
                        $"Transition '{transition.Id}' of state machine '{machine.Id}' targets unknown state '{transition.ToStateId}'.",
                        transitionKey);
                }

                if (string.IsNullOrWhiteSpace(transition.Condition))
                {
                    Add(diagnostics, DiagnosticSeverity.Error, ProjectDiagnosticCodes.BrokenStateMachineTopology,
                        $"Transition '{transition.Id}' of state machine '{machine.Id}' has no condition.", transitionKey);
                    continue;
                }

                foreach (var identifier in ExtractIdentifiers(transition.Condition))
                {
                    RequireVariable(variables, identifier,
                        $"Transition '{transition.Id}' of state machine '{machine.Id}' evaluates '{identifier}' in condition "
                        + $"'{transition.Condition}'",
                        transitionKey, ProjectDiagnosticCodes.UnresolvedStateMachineVariable, diagnostics);
                }
            }
        }
    }

    private static void ValidateStateVariable(
        StateMachineDefinition machine,
        IReadOnlyDictionary<string, VariableDefinition> variables,
        string machineKey,
        List<LadderDiagnostic> diagnostics)
    {
        if (string.IsNullOrWhiteSpace(machine.StateVariable))
        {
            Add(diagnostics, DiagnosticSeverity.Error, ProjectDiagnosticCodes.UnresolvedStateVariable,
                $"State machine '{machine.Id}' declares no stateVariable.", machineKey);
            return;
        }

        if (!variables.TryGetValue(machine.StateVariable, out var stateVariable))
        {
            Add(diagnostics, DiagnosticSeverity.Error, ProjectDiagnosticCodes.UnresolvedStateVariable,
                $"State machine '{machine.Id}' stateVariable '{machine.StateVariable}' is not in the project variable table.",
                machineKey);
            return;
        }

        if (!VariableTypeRules.IsInteger(stateVariable.DataType))
        {
            Add(diagnostics, DiagnosticSeverity.Error, ProjectDiagnosticCodes.UnresolvedStateVariable,
                $"State machine '{machine.Id}' stateVariable '{machine.StateVariable}' has dataType "
                + $"'{stateVariable.DataType}'; an integer type (INT/DINT/...) is required.",
                machineKey);
        }

        if (!VariableTypeRules.IsWritable(stateVariable.Kind))
        {
            Add(diagnostics, DiagnosticSeverity.Error, ProjectDiagnosticCodes.UnresolvedStateVariable,
                $"State machine '{machine.Id}' stateVariable '{machine.StateVariable}' is Kind={stateVariable.Kind} but the "
                + "generated logic writes it every scan; use Kind=Internal.",
                machineKey);
        }
    }

    private static void ValidateEntryAction(
        StateMachineDefinition machine,
        StateDefinition state,
        string entryAction,
        IReadOnlyDictionary<string, VariableDefinition> variables,
        string stateKey,
        List<LadderDiagnostic> diagnostics)
    {
        var match = EntryActionRegex.Match(entryAction);
        if (!match.Success)
        {
            Add(diagnostics, DiagnosticSeverity.Warning, ProjectDiagnosticCodes.UnresolvedStateMachineVariable,
                $"Entry action '{entryAction}' of state '{state.Id}' in state machine '{machine.Id}' is not of the form "
                + "'Target := Value' and its variable references were not checked.",
                stateKey);
            return;
        }

        var target = match.Groups["target"].Value;
        var root = RootIdentifier(target);
        if (!variables.TryGetValue(root, out var targetVariable))
        {
            Add(diagnostics, DiagnosticSeverity.Error, ProjectDiagnosticCodes.UnresolvedStateMachineVariable,
                $"Entry action '{entryAction}' of state '{state.Id}' in state machine '{machine.Id}' writes '{root}', which is "
                + "not in the project variable table.",
                stateKey);
        }
        else if (!VariableTypeRules.IsWritable(targetVariable.Kind))
        {
            Add(diagnostics, DiagnosticSeverity.Error, ProjectDiagnosticCodes.UnresolvedStateMachineVariable,
                $"Entry action '{entryAction}' of state '{state.Id}' in state machine '{machine.Id}' writes "
                + $"'{targetVariable.Name}', which is Kind={targetVariable.Kind} and cannot be written by the program.",
                stateKey);
        }

        foreach (var identifier in ExtractIdentifiers(match.Groups["source"].Value))
        {
            RequireVariable(variables, identifier,
                $"Entry action '{entryAction}' of state '{state.Id}' in state machine '{machine.Id}' reads '{identifier}'",
                stateKey, ProjectDiagnosticCodes.UnresolvedStateMachineVariable, diagnostics);
        }
    }

    // ---------------------------------------------------------------- scenarios (PRJ-009, PRJ-011)

    private static void ValidateScenarios(
        EngineeringProject project,
        IReadOnlyDictionary<string, VariableDefinition> variables,
        List<LadderDiagnostic> diagnostics)
    {
        var seenScenarioIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var scenario in project.Scenarios)
        {
            var scenarioKey = ProjectDiagnosticCodes.ElementKeys.Scenario(scenario.Id);

            if (!seenScenarioIds.Add(scenario.Id))
            {
                Add(diagnostics, DiagnosticSeverity.Error, ProjectDiagnosticCodes.DuplicateId,
                    $"Scenario id '{scenario.Id}' is declared more than once.", scenarioKey);
            }

            foreach (var initial in scenario.InitialInputs)
            {
                RequireDrivable(variables, initial.Key,
                    $"Scenario '{scenario.Id}' initialInputs", scenarioKey, diagnostics);
            }

            for (var stepIndex = 0; stepIndex < scenario.Steps.Count; stepIndex++)
            {
                var step = scenario.Steps[stepIndex];
                var stepKey = ProjectDiagnosticCodes.ElementKeys.ScenarioStep(scenario.Id, stepIndex);

                foreach (var setInput in step.SetInputs)
                {
                    RequireDrivable(variables, setInput.Key,
                        $"Scenario '{scenario.Id}' step {stepIndex} setInputs", stepKey, diagnostics);
                }

                for (var assertionIndex = 0; assertionIndex < step.Assertions.Count; assertionIndex++)
                {
                    var assertion = step.Assertions[assertionIndex];
                    var assertionKey = ProjectDiagnosticCodes.ElementKeys.ScenarioAssertion(scenario.Id, stepIndex, assertionIndex);
                    RequireVariable(variables, assertion.Variable,
                        $"Scenario '{scenario.Id}' step {stepIndex} assertion {assertionIndex} checks '{assertion.Variable}'",
                        assertionKey, ProjectDiagnosticCodes.UnresolvedScenarioVariable, diagnostics);
                }
            }
        }
    }

    private static void RequireDrivable(
        IReadOnlyDictionary<string, VariableDefinition> variables,
        string name,
        string owner,
        string elementId,
        List<LadderDiagnostic> diagnostics)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            Add(diagnostics, DiagnosticSeverity.Error, ProjectDiagnosticCodes.UnresolvedScenarioVariable,
                $"{owner} drives a variable without a name.", elementId);
            return;
        }

        if (!variables.TryGetValue(name, out var variable))
        {
            Add(diagnostics, DiagnosticSeverity.Error, ProjectDiagnosticCodes.UnresolvedScenarioVariable,
                $"{owner} drives variable '{name}', which is not in the project variable table.", elementId);
            return;
        }

        if (!VariableTypeRules.IsDrivable(variable.Kind))
        {
            Add(diagnostics, DiagnosticSeverity.Error, ProjectDiagnosticCodes.UnresolvedScenarioVariable,
                $"{owner} drives '{variable.Name}', which is Kind={variable.Kind}; a scenario may only drive Input or "
                + "Internal variables.",
                elementId);
        }
    }

    // ---------------------------------------------------------------- requirement traceability (PRJ-010)

    private static void ValidateRequirementReferences(EngineeringProject project, List<LadderDiagnostic> diagnostics)
    {
        var knownIds = new HashSet<string>(
            project.Requirements.Select(r => r.Id),
            StringComparer.OrdinalIgnoreCase);

        void Check(IReadOnlyList<string> references, string elementId, string owner)
        {
            foreach (var reference in references)
            {
                if (string.IsNullOrWhiteSpace(reference))
                {
                    Add(diagnostics, DiagnosticSeverity.Warning, ProjectDiagnosticCodes.UnknownRequirementReference,
                        $"{owner} declares an empty sourceRequirementIds entry.", elementId);
                }
                else if (!knownIds.Contains(reference))
                {
                    Add(diagnostics, DiagnosticSeverity.Warning, ProjectDiagnosticCodes.UnknownRequirementReference,
                        $"{owner} cites requirement '{reference}', which is not in the project requirement table.",
                        elementId, reference);
                }
            }
        }

        foreach (var variable in project.Variables)
        {
            Check(variable.SourceRequirementIds, ProjectDiagnosticCodes.ElementKeys.Variable(variable.Name),
                $"Variable '{variable.Name}'");
        }

        foreach (var device in project.Devices)
        {
            Check(device.SourceRequirementIds, ProjectDiagnosticCodes.ElementKeys.Device(device.Id), $"Device '{device.Id}'");
        }

        foreach (var machine in project.StateMachines)
        {
            var machineKey = ProjectDiagnosticCodes.ElementKeys.StateMachine(machine.Id);
            Check(machine.SourceRequirementIds, machineKey, $"State machine '{machine.Id}'");

            foreach (var transition in machine.Transitions)
            {
                Check(transition.SourceRequirementIds,
                    ProjectDiagnosticCodes.ElementKeys.Transition(machine.Id, transition.Id),
                    $"Transition '{transition.Id}' of state machine '{machine.Id}'");
            }
        }

        foreach (var scenario in project.Scenarios)
        {
            var scenarioKey = ProjectDiagnosticCodes.ElementKeys.Scenario(scenario.Id);
            Check(scenario.SourceRequirementIds, scenarioKey, $"Scenario '{scenario.Id}'");

            for (var stepIndex = 0; stepIndex < scenario.Steps.Count; stepIndex++)
            {
                for (var assertionIndex = 0; assertionIndex < scenario.Steps[stepIndex].Assertions.Count; assertionIndex++)
                {
                    Check(scenario.Steps[stepIndex].Assertions[assertionIndex].SourceRequirementIds,
                        ProjectDiagnosticCodes.ElementKeys.ScenarioAssertion(scenario.Id, stepIndex, assertionIndex),
                        $"Assertion {assertionIndex} of scenario '{scenario.Id}' step {stepIndex}");
                }
            }
        }
    }

    // ---------------------------------------------------------------- shared helpers

    private static void RequireVariable(
        IReadOnlyDictionary<string, VariableDefinition> variables,
        string name,
        string owner,
        string elementId,
        string code,
        List<LadderDiagnostic> diagnostics)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            Add(diagnostics, DiagnosticSeverity.Error, code, $"{owner} references a variable without a name.", elementId);
            return;
        }

        if (!variables.ContainsKey(RootIdentifier(name)))
        {
            Add(diagnostics, DiagnosticSeverity.Error, code,
                $"{owner}, but that variable is not in the project variable table.", elementId);
        }
    }

    /// <summary>Strips an instance member suffix (<c>Ton1.Q</c> → <c>Ton1</c>) so the base tag can be resolved.</summary>
    private static string RootIdentifier(string name)
    {
        var dot = name.IndexOf('.');
        return dot < 0 ? name.Trim() : name[..dot].Trim();
    }

    /// <summary>
    /// Heuristic identifier scan of a <see cref="ConditionExpression"/> / entry-action source text: string, time/date and
    /// numeric literals are skipped, keywords are skipped, and dotted instance members are reduced to their base tag.
    /// </summary>
    private static IReadOnlyList<string> ExtractIdentifiers(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return [];
        }

        var found = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (Match match in ConditionTokenRegex.Matches(text))
        {
            var token = match.Value;
            var first = token[0];

            if (first == '\'' || char.IsDigit(first))
            {
                continue;
            }

            if (token.Contains('#') && char.ToUpperInvariant(first) is 'T' or 'D')
            {
                continue;
            }

            var root = RootIdentifier(token);
            if (root.Length == 0 || ConditionKeywords.Contains(root))
            {
                continue;
            }

            if (seen.Add(root))
            {
                found.Add(root);
            }
        }

        return found;
    }

    private static void Add(
        List<LadderDiagnostic> diagnostics,
        DiagnosticSeverity severity,
        string code,
        string message,
        string? elementId = null,
        string? requirementId = null)
        => diagnostics.Add(ProjectDiagnosticFactory.Create(severity, code, message, elementId, requirementId));
}
