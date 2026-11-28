using PlcMcp.Contracts.Models;
using PlcMcp.Engineering.Domain;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Models;

namespace PlcMcp.Engineering.Analyzers;

public enum EngineeringStaticRuleStatus
{
    Evaluated,
    NotEvaluated
}

/// <summary>Inputs available to deterministic, offline engineering rules.</summary>
public sealed record EngineeringStaticAnalysisRequest(
    EngineeringProject Project,
    LadderProgram? Program = null,
    IReadOnlyCollection<string>? TestedRequirementIds = null);

/// <summary>Reports whether a rule ran and how many diagnostics it produced.</summary>
public sealed record EngineeringStaticRuleAssessment(
    string Code,
    EngineeringStaticRuleStatus Status,
    int FindingCount,
    string Note);

public sealed record EngineeringStaticAnalysisResult(
    bool Passed,
    IReadOnlyList<EngineeringDiagnostic> Diagnostics,
    IReadOnlyList<EngineeringStaticRuleAssessment> Rules);

/// <summary>
/// Bounded structural analysis of engineering projects and Ladder IR. This analyzer does not
/// prove Boolean satisfiability, safety, or vendor behavior; rules requiring those capabilities
/// are explicitly marked NotEvaluated instead of being guessed from descriptive strings.
/// </summary>
public static class EngineeringStaticAnalyzer
{
    private const string RuleUndeclared = "STATIC001";
    private const string RuleTypeMismatch = "STATIC002";
    private const string RuleUnboundAddress = "STATIC003";
    private const string RuleDuplicateAddress = "STATIC004";
    private const string RuleMultipleWriters = "STATIC005";
    private const string RuleMutuallyExclusive = "STATIC006";
    private const string RuleTimer = "STATIC007";
    private const string RuleFaultState = "STATIC008";
    private const string RuleUnreachableState = "STATIC009";
    private const string RuleFaultOutputs = "STATIC010";
    private const string RuleManualAuto = "STATIC011";
    private const string RuleFeedbackTimeout = "STATIC012";
    private const string RuleFaultReset = "STATIC013";
    private const string RuleRequirementTests = "STATIC014";
    private const string RuleNetworkTrace = "STATIC015";

    public static EngineeringStaticAnalysisResult Analyze(EngineeringStaticAnalysisRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Project);

        var diagnostics = new List<EngineeringDiagnostic>();
        var assessments = new List<EngineeringStaticRuleAssessment>(15);

        IReadOnlyList<EngineeringDiagnostic> modelDiagnostics = EngineeringModelValidator.ValidateStrict(request.Project);
        diagnostics.AddRange(modelDiagnostics);

        IReadOnlyList<EngineeringVariable> variables = (request.Project.Variables ?? Array.Empty<EngineeringVariable>())
            .Where(variable => variable is not null)
            .ToArray();

        if (request.Program is null)
        {
            AddNotEvaluated(assessments, RuleUndeclared, "No LadderProgram was supplied.");
            AddNotEvaluated(assessments, RuleTypeMismatch, "No LadderProgram was supplied.");
            AddNotEvaluated(assessments, RuleUnboundAddress, "EngineeringVariable has no explicit deployment-target flag; input/output direction alone is insufficient to infer deployment intent.");
            AddEvaluated(assessments, RuleDuplicateAddress, diagnostics, () => CheckDuplicateAddresses(variables, diagnostics));
            AddNotEvaluated(assessments, RuleMultipleWriters, "No LadderProgram was supplied.");
            AddNotEvaluated(assessments, RuleMutuallyExclusive, "Boolean condition satisfiability is not modeled.");
            AddNotEvaluated(assessments, RuleTimer, "No LadderProgram was supplied.");
            AddEvaluated(assessments, RuleFaultState, diagnostics, () => CheckFaultStates(request.Project, diagnostics));
            AddEvaluated(assessments, RuleUnreachableState, diagnostics, () => CheckUnreachableStates(request.Project, diagnostics));
            AddNotEvaluated(assessments, RuleFaultOutputs, "State action strings are descriptive and do not provide typed output assignments.");
            AddNotEvaluated(assessments, RuleManualAuto, "The project does not encode typed mode ownership and simultaneous-execution constraints.");
            AddEvaluated(assessments, RuleFeedbackTimeout, diagnostics, () => CheckFeedbackTimeouts(request.Project, diagnostics));
            AddEvaluated(assessments, RuleFaultReset, diagnostics, () => CheckFaultResets(request.Project, diagnostics));
            AddRequirementCoverage(assessments, diagnostics, request.Project, request.TestedRequirementIds);
            AddNotEvaluated(assessments, RuleNetworkTrace, "No LadderProgram was supplied.");
        }
        else
        {
            LadderValidationResult validation = LadderValidator.Validate(request.Program, variables);
            diagnostics.AddRange(validation.Diagnostics);
            AddLadderVariableRule(assessments, RuleUndeclared, validation.Diagnostics, "E_UNKNOWN_VARIABLE");
            AddLadderVariableRule(assessments, RuleTypeMismatch, validation.Diagnostics, "E_TYPE_MISMATCH");
            AddNotEvaluated(assessments, RuleUnboundAddress, "EngineeringVariable has no explicit deployment-target flag; input/output direction alone is insufficient to infer deployment intent.");
            AddEvaluated(assessments, RuleDuplicateAddress, diagnostics, () => CheckDuplicateAddresses(variables, diagnostics));
            AddEvaluated(assessments, RuleMultipleWriters, diagnostics, () => CheckMultipleWriters(request.Program, diagnostics));
            AddNotEvaluated(assessments, RuleMutuallyExclusive, "Boolean condition satisfiability is not modeled.");
            AddTimerAssessment(assessments, request.Program, diagnostics);
            AddEvaluated(assessments, RuleFaultState, diagnostics, () => CheckFaultStates(request.Project, diagnostics));
            AddEvaluated(assessments, RuleUnreachableState, diagnostics, () => CheckUnreachableStates(request.Project, diagnostics));
            AddNotEvaluated(assessments, RuleFaultOutputs, "State action strings are descriptive and do not provide typed output assignments.");
            AddNotEvaluated(assessments, RuleManualAuto, "The project does not encode typed mode ownership and simultaneous-execution constraints.");
            AddEvaluated(assessments, RuleFeedbackTimeout, diagnostics, () => CheckFeedbackTimeouts(request.Project, diagnostics));
            AddEvaluated(assessments, RuleFaultReset, diagnostics, () => CheckFaultResets(request.Project, diagnostics));
            AddRequirementCoverage(assessments, diagnostics, request.Project, request.TestedRequirementIds);
            AddEvaluated(assessments, RuleNetworkTrace, diagnostics, () => CheckNetworkTrace(request.Project, request.Program, diagnostics));
        }

        return new EngineeringStaticAnalysisResult(
            diagnostics.All(diagnostic => diagnostic.Severity != DiagnosticSeverity.Error),
            diagnostics,
            assessments);
    }

    private static void AddLadderVariableRule(
        ICollection<EngineeringStaticRuleAssessment> assessments,
        string code,
        IReadOnlyList<EngineeringDiagnostic> validatorDiagnostics,
        string validatorCode)
    {
        int count = validatorDiagnostics.Count(diagnostic => diagnostic.Code == validatorCode);
        assessments.Add(new(code, EngineeringStaticRuleStatus.Evaluated, count, "Checked through LadderValidator."));
    }

    private static void AddEvaluated(
        ICollection<EngineeringStaticRuleAssessment> assessments,
        string code,
        ICollection<EngineeringDiagnostic> diagnostics,
        Action check)
    {
        int before = diagnostics.Count;
        check();
        assessments.Add(new(code, EngineeringStaticRuleStatus.Evaluated, diagnostics.Count - before, "Rule evaluated from structured project/IR fields."));
    }

    private static void AddNotEvaluated(ICollection<EngineeringStaticRuleAssessment> assessments, string code, string note)
        => assessments.Add(new(code, EngineeringStaticRuleStatus.NotEvaluated, 0, note));

    private static void AddTimerAssessment(
        ICollection<EngineeringStaticRuleAssessment> assessments,
        LadderProgram program,
        ICollection<EngineeringDiagnostic> diagnostics)
    {
        int before = diagnostics.Count;
        bool hasTimer = CheckTimers(program, diagnostics);
        int findings = diagnostics.Count - before;
        assessments.Add(new(
            RuleTimer,
            hasTimer ? EngineeringStaticRuleStatus.NotEvaluated : EngineeringStaticRuleStatus.Evaluated,
            findings,
            hasTimer
                ? "Timer parameter checks ran; vendor timer instance reuse cannot be verified because LadderNode has no typed instance identifier."
                : "No timer nodes were present."));
    }

    private static void CheckDuplicateAddresses(IReadOnlyList<EngineeringVariable> variables, ICollection<EngineeringDiagnostic> diagnostics)
    {
        foreach (var group in variables
            .Where(variable => !string.IsNullOrWhiteSpace(variable.Address))
            .GroupBy(variable => variable.Address!.Trim(), StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1)
            .OrderBy(group => group.Key, StringComparer.OrdinalIgnoreCase))
        {
            string symbols = string.Join(", ", group.Select(variable => variable.Symbol).OrderBy(symbol => symbol, StringComparer.OrdinalIgnoreCase));
            diagnostics.Add(new("E_STATIC_DUPLICATE_ADDRESS", $"Physical address '{group.Key}' is assigned to multiple variables: {symbols}.", "variables.address"));
        }
    }

    private static void CheckMultipleWriters(LadderProgram program, ICollection<EngineeringDiagnostic> diagnostics)
    {
        var writes = (program.Networks ?? Array.Empty<LadderNetwork>())
            .Where(network => network is not null)
            .SelectMany(network => (network.Nodes ?? Array.Empty<LadderNode>())
                .Where(node => node is not null && node.Kind is LadderElementKind.OutputCoil or LadderElementKind.SetCoil or LadderElementKind.ResetCoil or LadderElementKind.NegatedCoil)
                .Where(node => !string.IsNullOrWhiteSpace(node.Variable))
                .Select(node => (network.Id, Node: node)))
            .GroupBy(item => item.Node.Variable!, StringComparer.OrdinalIgnoreCase);

        foreach (var group in writes.OrderBy(group => group.Key, StringComparer.OrdinalIgnoreCase))
        {
            string[] networkIds = group.Select(item => item.Id).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(id => id, StringComparer.OrdinalIgnoreCase).ToArray();
            if (networkIds.Length > 1)
            {
                diagnostics.Add(new(
                    "E_STATIC_MULTIPLE_NETWORK_WRITERS",
                    $"Output '{group.Key}' is written in multiple networks; execution order or mutual exclusion is not proven.",
                    $"program.variables[{group.Key}]",
                    DiagnosticSeverity.Warning));
            }
        }
    }

    private static bool CheckTimers(LadderProgram program, ICollection<EngineeringDiagnostic> diagnostics)
    {
        var timers = (program.Networks ?? Array.Empty<LadderNetwork>())
            .Where(network => network is not null)
            .SelectMany(network => (network.Nodes ?? Array.Empty<LadderNode>())
                .Where(node => node is not null && node.Kind is LadderElementKind.TimerOn or LadderElementKind.TimerOff or LadderElementKind.TimerPulse)
                .Select(node => (Network: network, Node: node)))
            .ToArray();

        foreach (var item in timers)
        {
            string path = $"networks[{item.Network.Id}].nodes[{item.Node.Id}]";
            if (string.IsNullOrWhiteSpace(item.Node.Variable))
            {
                diagnostics.Add(new("E_STATIC_TIMER_VARIABLE_REQUIRED", "Timer node requires a Boolean output variable.", path + ".variable"));
            }

            string? rawPreset = null;
            int presetCount = 0;
            if (item.Node.Parameters is not null)
            {
                foreach (var parameter in item.Node.Parameters)
                {
                    if (string.Equals(parameter.Key, "presetMs", StringComparison.OrdinalIgnoreCase))
                    {
                        rawPreset = parameter.Value;
                        presetCount++;
                    }
                    else
                    {
                        diagnostics.Add(new("E_STATIC_TIMER_PARAMETER_UNSUPPORTED", $"Timer parameter '{parameter.Key}' is outside the supported static subset.", path + $".parameters[{parameter.Key}]"));
                    }
                }
            }

            if (presetCount != 1
                || !int.TryParse(rawPreset, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int presetMs)
                || presetMs < 0)
            {
                diagnostics.Add(new("E_STATIC_TIMER_PRESET_REQUIRED", "Timer requires a non-negative integer presetMs parameter.", path + ".parameters.presetMs"));
            }
        }

        return timers.Length > 0;
    }

    private static void CheckFaultStates(EngineeringProject project, ICollection<EngineeringDiagnostic> diagnostics)
    {
        foreach (StateMachine machine in (project.StateMachines ?? Array.Empty<StateMachine>()).Where(machine => machine is not null))
        {
            if (!(machine.States ?? Array.Empty<StateDefinition>()).Any(state => state is not null && state.IsFault))
            {
                diagnostics.Add(new(
                    "E_STATIC_FAULT_STATE_MISSING",
                    $"State machine '{machine.Id}' has no explicitly marked fault state.",
                    $"stateMachines[{machine.Id}].states",
                    DiagnosticSeverity.Warning));
            }
        }
    }

    private static void CheckUnreachableStates(EngineeringProject project, ICollection<EngineeringDiagnostic> diagnostics)
    {
        foreach (StateMachine machine in (project.StateMachines ?? Array.Empty<StateMachine>()).Where(machine => machine is not null))
        {
            StateDefinition[] states = (machine.States ?? Array.Empty<StateDefinition>()).Where(state => state is not null).ToArray();
            if (!states.Any(state => string.Equals(state.Id, machine.InitialStateId, StringComparison.OrdinalIgnoreCase)))
                continue;

            var reachable = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { machine.InitialStateId };
            var pending = new Queue<string>();
            pending.Enqueue(machine.InitialStateId);
            while (pending.Count > 0)
            {
                string current = pending.Dequeue();
                foreach (StateTransition transition in (machine.Transitions ?? Array.Empty<StateTransition>())
                    .Where(transition => transition is not null && string.Equals(transition.FromStateId, current, StringComparison.OrdinalIgnoreCase)))
                {
                    if (states.Any(state => string.Equals(state.Id, transition.ToStateId, StringComparison.OrdinalIgnoreCase))
                        && reachable.Add(transition.ToStateId))
                        pending.Enqueue(transition.ToStateId);
                }
            }

            foreach (StateDefinition state in states.Where(state => !reachable.Contains(state.Id)).OrderBy(state => state.Id, StringComparer.OrdinalIgnoreCase))
            {
                diagnostics.Add(new(
                    "E_STATIC_STATE_UNREACHABLE",
                    $"State '{state.Id}' is not reachable from initial state '{machine.InitialStateId}' in the declared transition graph.",
                    $"stateMachines[{machine.Id}].states[{state.Id}]"));
            }
        }
    }

    private static void CheckFeedbackTimeouts(EngineeringProject project, ICollection<EngineeringDiagnostic> diagnostics)
    {
        foreach (EngineeringDevice device in (project.Devices ?? Array.Empty<EngineeringDevice>()).Where(device => device is not null))
        {
            if ((device.CommandVariables?.Count ?? 0) > 0
                && (device.FeedbackVariables?.Count ?? 0) > 0
                && device.TimeoutMs is null or <= 0)
            {
                diagnostics.Add(new(
                    "E_STATIC_FEEDBACK_TIMEOUT_MISSING",
                    $"Device '{device.Id}' has command and feedback variables but no positive feedback timeout.",
                    $"devices[{device.Id}].timeoutMs",
                    DiagnosticSeverity.Warning));
            }
        }
    }

    private static void CheckFaultResets(EngineeringProject project, ICollection<EngineeringDiagnostic> diagnostics)
    {
        foreach (AlarmDefinition alarm in (project.Alarms ?? Array.Empty<AlarmDefinition>()).Where(alarm => alarm is not null && alarm.RequiresReset))
        {
            if (string.IsNullOrWhiteSpace(alarm.ResetCondition))
            {
                diagnostics.Add(new(
                    "E_STATIC_FAULT_RESET_UNCLEAR",
                    $"Alarm '{alarm.Id}' requires reset but has no resetCondition.",
                    $"alarms[{alarm.Id}].resetCondition"));
            }
        }
    }

    private static void AddRequirementCoverage(
        ICollection<EngineeringStaticRuleAssessment> assessments,
        ICollection<EngineeringDiagnostic> diagnostics,
        EngineeringProject project,
        IReadOnlyCollection<string>? testedRequirementIds)
    {
        if (testedRequirementIds is null)
        {
            AddNotEvaluated(assessments, RuleRequirementTests, "No scenario/test requirement trace links were supplied.");
            return;
        }

        var tested = testedRequirementIds.Where(id => !string.IsNullOrWhiteSpace(id)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        int findingsBefore = diagnostics.Count(diagnostic => diagnostic.Code == "E_STATIC_REQUIREMENT_WITHOUT_TEST");
        foreach (EngineeringRequirement requirement in (project.Requirements ?? Array.Empty<EngineeringRequirement>()).Where(requirement => requirement is not null))
        {
            if (!tested.Contains(requirement.Id))
            {
                diagnostics.Add(new(
                    "E_STATIC_REQUIREMENT_WITHOUT_TEST",
                    $"Requirement '{requirement.Id}' has no linked verification scenario/test.",
                    $"requirements[{requirement.Id}].tests",
                    DiagnosticSeverity.Warning));
            }
        }

        int findingCount = diagnostics.Count(diagnostic => diagnostic.Code == "E_STATIC_REQUIREMENT_WITHOUT_TEST") - findingsBefore;
        assessments.Add(new(RuleRequirementTests, EngineeringStaticRuleStatus.Evaluated, findingCount, "Requirement coverage checked against supplied test trace links."));
    }

    private static void CheckNetworkTrace(EngineeringProject project, LadderProgram program, ICollection<EngineeringDiagnostic> diagnostics)
    {
        var requirementIds = (project.Requirements ?? Array.Empty<EngineeringRequirement>())
            .Where(requirement => requirement is not null)
            .Select(requirement => requirement.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (LadderNetwork network in (program.Networks ?? Array.Empty<LadderNetwork>()).Where(network => network is not null))
        {
            var traceIds = (network.Nodes ?? Array.Empty<LadderNode>())
                .Where(node => node is not null)
                .SelectMany(node => node.SourceRequirementIds ?? Array.Empty<string>())
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            if (traceIds.Count == 0)
            {
                diagnostics.Add(new(
                    "E_STATIC_NETWORK_TRACE_MISSING",
                    $"Network '{network.Id}' has no source requirement trace on its nodes.",
                    $"networks[{network.Id}].sourceRequirementIds",
                    DiagnosticSeverity.Warning));
                continue;
            }

            foreach (string unknown in traceIds.Where(id => !requirementIds.Contains(id)).OrderBy(id => id, StringComparer.OrdinalIgnoreCase))
            {
                diagnostics.Add(new(
                    "E_STATIC_NETWORK_TRACE_UNKNOWN_REQUIREMENT",
                    $"Network '{network.Id}' references unknown requirement '{unknown}'.",
                    $"networks[{network.Id}].sourceRequirementIds"));
            }
        }
    }
}
