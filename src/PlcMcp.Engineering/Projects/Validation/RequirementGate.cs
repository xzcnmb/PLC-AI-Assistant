using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Models;

namespace PlcMcp.Engineering.Projects.Validation;

public interface IRequirementGate
{
    RequirementGateResult Evaluate(EngineeringProject project);
}

/// <summary>
/// Variable profile a requirement category is expected to see in the project variable table.
/// </summary>
public static class RequirementGateProfiles
{
    /// <summary>FALSE for categories that cannot be expressed as a PLC tag (documentation, other).</summary>
    public static bool HasVariableExpectation(RequirementCategory category)
        => category is not (RequirementCategory.Documentation or RequirementCategory.Other);

    /// <summary>Human-readable description of the expected variable, used in diagnostics and gate entries.</summary>
    public static string Describe(RequirementCategory category) => category switch
    {
        RequirementCategory.Io => "an Input or Output variable",
        RequirementCategory.Safety => "a BOOL Input/Output/Internal variable",
        RequirementCategory.Interlock => "a BOOL Input/Output/Internal variable",
        RequirementCategory.Timing => "a timer instance variable (TON, TOF, TP)",
        RequirementCategory.Sequencing => "an integer Internal/Output/Instance variable holding the step number",
        RequirementCategory.Hmi => "a variable exposed to the HMI (BOOL/INT/REAL Input/Output/Internal)",
        RequirementCategory.Functional => "any variable",
        _ => "no variable expectation"
    };

    /// <summary>TRUE when the variable can carry the requirement's expectation.</summary>
    public static bool Matches(RequirementCategory category, VariableDefinition variable) => category switch
    {
        RequirementCategory.Io => variable.Kind is VariableKind.Input or VariableKind.Output,
        RequirementCategory.Safety or RequirementCategory.Interlock =>
            VariableTypeRules.IsBoolean(variable.DataType)
            && variable.Kind is VariableKind.Input or VariableKind.Output or VariableKind.Internal,
        RequirementCategory.Timing =>
            variable.Kind == VariableKind.Instance && VariableTypeRules.IsTimerInstance(variable.DataType),
        RequirementCategory.Sequencing =>
            VariableTypeRules.IsInteger(variable.DataType)
            && variable.Kind is VariableKind.Internal or VariableKind.Output or VariableKind.Instance,
        RequirementCategory.Hmi =>
            variable.Kind is VariableKind.Input or VariableKind.Output or VariableKind.Internal
            && (VariableTypeRules.IsBoolean(variable.DataType)
                || VariableTypeRules.IsInteger(variable.DataType)
                || string.Equals(variable.DataType.Trim(), "REAL", StringComparison.OrdinalIgnoreCase)),
        RequirementCategory.Functional => true,
        _ => false
    };
}

/// <summary>
/// Answers, per requirement, whether the project variable table can satisfy it. This is deliberately a
/// <em>variable-table</em> gate and nothing more: <see cref="RequirementDefinition"/> carries no explicit variable
/// references, so traceability comes from <see cref="VariableDefinition.SourceRequirementIds"/> and the expectation
/// profile comes from <see cref="RequirementDefinition.Category"/>. Requirements cited by device signals, state machines
/// or verification scenarios are reported as such, which is why a non-variable-only citation is a warning rather than a
/// hard error - except for <see cref="RequirementCategory.Io"/>, where an I/O point must exist as a tag.
/// Pure static analysis: nothing is simulated, generated or downloaded.
/// </summary>
public sealed class RequirementGate : IRequirementGate
{
    public static RequirementGate Default { get; } = new();

    public RequirementGateResult Evaluate(EngineeringProject project)
    {
        ArgumentNullException.ThrowIfNull(project);

        var diagnostics = new List<LadderDiagnostic>();
        var entries = new List<RequirementGateEntry>();
        var citations = CollectNonVariableCitations(project);

        foreach (var requirement in project.Requirements)
        {
            var id = requirement.Id;
            var category = requirement.Category;
            var traced = project.Variables
                .Where(v => v.SourceRequirementIds.Any(r => string.Equals(r, id, StringComparison.OrdinalIgnoreCase)))
                .ToList();
            var matched = traced.Where(v => RequirementGateProfiles.Matches(category, v)).ToList();
            var citedElsewhere = citations.TryGetValue(id, out var citers) ? citers : [];

            var status = DetermineStatus(category, traced.Count, matched.Count);
            AddDiagnostic(diagnostics, requirement, status, traced, matched, citedElsewhere);

            entries.Add(new RequirementGateEntry(
                RequirementId: id,
                Title: requirement.Title,
                Category: category,
                Status: status,
                Expectation: RequirementGateProfiles.Describe(category),
                TracedVariables: traced.Select(v => v.Name).ToList(),
                MatchedVariables: matched.Select(v => v.Name).ToList(),
                CitedElsewhere: citedElsewhere));
        }

        var errors = diagnostics.Count(d => d.Severity == DiagnosticSeverity.Error);
        var warnings = diagnostics.Count(d => d.Severity == DiagnosticSeverity.Warning);
        var satisfied = entries.Count(e => e.Status == RequirementGateStatus.Satisfied);
        var missing = entries.Count(e => e.Status == RequirementGateStatus.Missing);
        var mismatch = entries.Count(e => e.Status == RequirementGateStatus.KindMismatch);
        var notApplicable = entries.Count(e => e.Status == RequirementGateStatus.NotApplicable);

        var summary = $"Requirement gate on project '{project.ProjectId}': {entries.Count} requirement(s) - "
            + $"{satisfied} satisfied, {missing} missing, {mismatch} kind mismatch, {notApplicable} not applicable; "
            + $"{errors} error(s), {warnings} warning(s).";

        return new RequirementGateResult(
            IsSatisfied: errors == 0,
            Entries: entries,
            Diagnostics: diagnostics,
            ErrorCount: errors,
            WarningCount: warnings,
            Summary: summary);
    }

    private static RequirementGateStatus DetermineStatus(
        RequirementCategory category,
        int tracedCount,
        int matchedCount)
    {
        if (!RequirementGateProfiles.HasVariableExpectation(category))
        {
            return RequirementGateStatus.NotApplicable;
        }

        if (matchedCount > 0)
        {
            return RequirementGateStatus.Satisfied;
        }

        if (tracedCount > 0)
        {
            return RequirementGateStatus.KindMismatch;
        }
        return RequirementGateStatus.Missing;
    }

    private static void AddDiagnostic(
        List<LadderDiagnostic> diagnostics,
        RequirementDefinition requirement,
        RequirementGateStatus status,
        IReadOnlyList<VariableDefinition> traced,
        IReadOnlyList<VariableDefinition> matched,
        IReadOnlyList<string> citedElsewhere)
    {
        var elementId = ProjectDiagnosticCodes.ElementKeys.Requirement(requirement.Id);

        if (traced.Count == 0 && citedElsewhere.Count == 0)
        {
            diagnostics.Add(ProjectDiagnosticFactory.Create(
                DiagnosticSeverity.Warning,
                ProjectDiagnosticCodes.RequirementNotReferenced,
                $"Requirement '{requirement.Id}' ({requirement.Category}) is not referenced by any variable, device, "
                + "state machine or scenario; nothing in the project proves it is implemented.",
                elementId,
                requirement.Id));
            return;
        }

        switch (status)
        {
            case RequirementGateStatus.Missing:
                // An I/O point must exist as a tag, therefore the gate is hard for Io and advisory for everything else.
                var severity = requirement.Category == RequirementCategory.Io
                    ? DiagnosticSeverity.Error
                    : DiagnosticSeverity.Warning;
                diagnostics.Add(ProjectDiagnosticFactory.Create(
                    severity,
                    ProjectDiagnosticCodes.RequirementNotInVariableTable,
                    $"Requirement '{requirement.Id}' ({requirement.Category}) expects "
                    + $"{RequirementGateProfiles.Describe(requirement.Category)} but no variable declares it in "
                    + $"sourceRequirementIds; cited by: {string.Join("; ", citedElsewhere)}.",
                    elementId,
                    requirement.Id));
                break;

            case RequirementGateStatus.KindMismatch:
                diagnostics.Add(ProjectDiagnosticFactory.Create(
                    DiagnosticSeverity.Error,
                    ProjectDiagnosticCodes.RequirementKindMismatch,
                    $"Requirement '{requirement.Id}' ({requirement.Category}) expects "
                    + $"{RequirementGateProfiles.Describe(requirement.Category)}, but the variable(s) traced to it do not "
                    + $"match: {string.Join("; ", traced.Select(DescribeVariable))}.",
                    elementId,
                    requirement.Id));
                break;
        }
    }

    private static string DescribeVariable(VariableDefinition variable)
        => $"'{variable.Name}' ({variable.Kind}/{variable.DataType})";

    /// <summary>
    /// Requirement ids cited by elements other than <see cref="VariableDefinition"/> (device, device signal, state
    /// machine, transition, scenario, scenario assertion), mapped to readable element descriptions.
    /// </summary>
    private static Dictionary<string, IReadOnlyList<string>> CollectNonVariableCitations(EngineeringProject project)
    {
        var citations = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        void Cite(IReadOnlyList<string> ids, string owner)
        {
            foreach (var id in ids)
            {
                if (string.IsNullOrWhiteSpace(id))
                {
                    continue;
                }

                if (!citations.TryGetValue(id, out var owners))
                {
                    owners = [];
                    citations[id] = owners;
                }

                if (!owners.Contains(owner, StringComparer.Ordinal))
                {
                    owners.Add(owner);
                }
            }
        }

        foreach (var device in project.Devices)
        {
            Cite(device.SourceRequirementIds, $"device '{device.Id}'");
        }

        foreach (var machine in project.StateMachines)
        {
            Cite(machine.SourceRequirementIds, $"state machine '{machine.Id}'");

            foreach (var transition in machine.Transitions)
            {
                Cite(transition.SourceRequirementIds, $"transition '{transition.Id}' of state machine '{machine.Id}'");
            }
        }

        foreach (var scenario in project.Scenarios)
        {
            Cite(scenario.SourceRequirementIds, $"scenario '{scenario.Id}'");

            for (var stepIndex = 0; stepIndex < scenario.Steps.Count; stepIndex++)
            {
                for (var assertionIndex = 0; assertionIndex < scenario.Steps[stepIndex].Assertions.Count; assertionIndex++)
                {
                    Cite(scenario.Steps[stepIndex].Assertions[assertionIndex].SourceRequirementIds,
                        $"assertion {assertionIndex} of scenario '{scenario.Id}' step {stepIndex}");
                }
            }
        }

        return citations.ToDictionary(
            pair => pair.Key,
            pair => (IReadOnlyList<string>)pair.Value,
            StringComparer.OrdinalIgnoreCase);
    }
}
