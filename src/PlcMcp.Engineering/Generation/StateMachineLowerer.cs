using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using PlcMcp.Contracts.Models;
using PlcMcp.Engineering.Domain;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Models;

namespace PlcMcp.Engineering.Generation;

/// <summary>
/// Explicitly selects one machine and its requirement trace. VariablePrefix reserves a caller-owned
/// IEC symbol namespace; no existing symbol in that namespace is reused or overwritten.
/// </summary>
public sealed record StateMachineLoweringRequest(
    string MachineId,
    string ProgramId,
    IReadOnlyList<string> SourceRequirementIds,
    string VariablePrefix = "sm");

public sealed record StateMachineLoweringResult(
    EngineeringProject? Project,
    DeterministicGenerationRequest? GenerationRequest,
    LadderProgram? Program,
    string? StructuredText,
    IReadOnlyDictionary<string, string> StateVariables,
    IReadOnlyList<EngineeringDiagnostic> Diagnostics)
{
    /// <summary>The single machine actually compiled. Success does not imply whole-project compilation.</summary>
    public string? CompiledMachineId { get; init; }
    /// <summary>
    /// Uncompiled control objects as kind:ID entries, in ordinal order. At most 100 IDs of 128
    /// characters each are listed; longer or excess IDs are omitted and explicitly counted below.
    /// </summary>
    public IReadOnlyList<string> UncompiledObjectIds { get; init; } = Array.Empty<string>();
    public int UncompiledObjectCount { get; init; }
    public bool UncompiledObjectListTruncated { get; init; }
    public bool Success => Project is not null && Program is not null && StructuredText is not null
        && Diagnostics.All(diagnostic => diagnostic.Severity != DiagnosticSeverity.Error);
}

/// <summary>
/// Lowers ONE explicitly selected state machine to the existing Boolean LD/ST generator. Devices,
/// interlocks, alarms and other machines are not compiled by this API. Conditions accept the
/// generator's AND/OR/NOT grammar, also spelling those operators as &amp;&amp;/||/!. Actions must be
/// assignments of TRUE/FALSE to declared Bool Output/Internal variables. Positive TimeoutMs values
/// lower to explicit TON instances; arbitrary calls, policy prose and failure prose are rejected.
///
/// All generated memory is non-retained and initialized FALSE. Scan 0 (or a corrupt zero/multi-hot
/// state image) selects the initial state, executes its entry and during actions, and takes no
/// transition. Subsequent scans snapshot the old state and select at most one transition, using the
/// smallest numeric priority; equal outgoing priorities are rejected. Transition conditions are
/// evaluated before any action/output writes. Source exit actions, selected transition actions,
/// destination entry actions, then destination during actions execute; list order resolves repeated assignments. Unassigned action
/// targets retain their previous image value. Self-transitions execute exit and entry again.
/// Each generated variable has exactly one writing rung. Lexically ordered, zero-padded rung IDs
/// preserve the required phases through DeterministicLogicGenerator's sorting. The Boolean Level 1
/// simulator does not import Project.InitialValue; it starts unspecified values FALSE, matching the
/// generated private memory. Callers must explicitly seed scenario initial values for user variables
/// whose declared ST initial values differ from FALSE.
///
/// TON IN is the transition condition while its source state is active OR is selected by an untimed
/// transition in this scan. Thus an entering state's output action
/// and timer start share a scan. To make that entry selection definitive, a state with timed outgoing
/// transitions cannot be entered from another state with timed outgoing transitions (including
/// itself), nor by a timed transition. Such dependency shapes are rejected. IN FALSE resets the TON
/// each scan; expiry is observed at the first scan boundary at/after the preset. Timed transitions
/// still obey the final single-transition priority decision, and cannot cascade from their entry scan.
/// Every untimed exit from a timed source must have higher priority than its timed exits, allowing
/// the TON to reset in the actual exit scan, including immediate reentry on the following scan.
/// The initial state cannot have timed outgoing transitions, so invalid-state recovery always
/// provides a scan with timer IN FALSE. A timed exit cannot have a direct untimed return to its
/// source; at least one intervening scan must deactivate the TON before reentering that source.
/// The sole explicit power-loss policy is cold_start_idle, requiring a non-fault initial state and
/// initial actions that clear every selected-machine output target. Other policies remain unsupported.
/// This is a deterministic, vendor-neutral subset, not native IDE or IEC statechart validation.
/// </summary>
public static class StateMachineLowerer
{
    public const int MaximumStates = 8;
    public const int MaximumTransitions = 16;
    public const int MaximumActions = 64;
    public const int MaximumTimeoutMs = DeterministicLogicGenerator.MaximumTimerPresetMs;
    private const int MaximumExpressionChars = 2048;
    private static readonly Regex Assignment = new(
        @"^\s*([A-Za-z_][A-Za-z0-9_]*)\s*:=\s*(TRUE|FALSE)\s*;?\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex Identifier = new(
        @"^[A-Za-z_][A-Za-z0-9_]*$",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly IReadOnlyDictionary<string, string> NoStates =
        new ReadOnlyDictionary<string, string>(new Dictionary<string, string>());

    public static StateMachineLoweringResult Lower(EngineeringProject project, StateMachineLoweringRequest request)
    {
        var diagnostics = new List<EngineeringDiagnostic>();
        StateMachineLoweringResult Failed() => new(null, null, null, null, NoStates, diagnostics);
        void Error(string code, string message, string path) => diagnostics.Add(new(code, message, path));

        if (project is null || request is null)
        {
            Error("LOWER_REQUIRED", "Project and lowering request are required.", "request");
            return Failed();
        }
        if (project.Variables is null || project.Requirements is null || project.StateMachines is null
            || project.Devices is null || project.Interlocks is null || project.Alarms is null)
        {
            Error("LOWER_SHAPE", "Project variables, requirements, stateMachines, devices, interlocks and alarms must not be null.", "project");
            return Failed();
        }
        if (project.Variables.Count > 5000 || project.Requirements.Count > 5000 || project.StateMachines.Count > 32
            || project.Devices.Count > 5000 || project.Interlocks.Count > 5000 || project.Alarms.Count > 5000
            || project.StateMachines.Any(value => value?.States?.Count > 5000 || value?.Transitions?.Count > 5000))
        {
            Error("LOWER_BUDGET", "Project exceeds the lowering input collection budgets.", "project");
            return Failed();
        }
        if (string.IsNullOrWhiteSpace(request.VariablePrefix) || request.VariablePrefix.Length > 24
            || !Identifier.IsMatch(request.VariablePrefix))
            Error("LOWER_PREFIX", "VariablePrefix must be an IEC identifier of 1..24 ASCII characters.", "variablePrefix");
        if (string.IsNullOrWhiteSpace(request.MachineId) || request.MachineId.Length > 128)
            Error("LOWER_MACHINE_ID", "MachineId must contain 1..128 characters.", "machineId");
        IReadOnlyList<string>? sourceRequirementIds = request.SourceRequirementIds;
        if (sourceRequirementIds is null || sourceRequirementIds.Count is 0 or > 100)
        {
            Error("LOWER_TRACE_REQUIRED", "Provide 1..100 known source requirement IDs.", "sourceRequirementIds");
            return Failed();
        }
        if (diagnostics.Count > 0)
            return Failed();

        StateMachine? machine = project.StateMachines.FirstOrDefault(value => value is not null
            && string.Equals(value.Id, request.MachineId, StringComparison.OrdinalIgnoreCase));
        if (machine is null)
        {
            Error("LOWER_MACHINE_UNKNOWN", "The selected state machine does not exist in the project.", "machineId");
            return Failed();
        }
        string machinePath = $"stateMachines[{machine.Id}]";
        if (machine.States is null || machine.Transitions is null)
        {
            Error("LOWER_SHAPE", "States, transitions and all action collections/items must not be null.", machinePath);
            return Failed();
        }
        if (machine.States.Count is 0 or > MaximumStates || machine.Transitions.Count > MaximumTransitions)
        {
            Error("LOWER_BUDGET", $"Lowering allows 1..{MaximumStates} states, {MaximumTransitions} transitions and {MaximumActions} actions.", machinePath);
            return Failed();
        }
        if (machine.States.Any(state => state is null || state.EntryActions is null || state.DuringActions is null || state.ExitActions is null)
            || machine.Transitions.Any(transition => transition is null || transition.Actions is null))
        {
            Error("LOWER_SHAPE", "States, transitions and all action collections/items must not be null.", machinePath);
            return Failed();
        }
        if (machine.States.Sum(state => (long)state.EntryActions.Count + state.DuringActions.Count + state.ExitActions.Count)
            + machine.Transitions.Sum(transition => (long)transition.Actions.Count) > MaximumActions)
        {
            Error("LOWER_BUDGET", $"Lowering allows at most {MaximumActions} actions.", machinePath);
            return Failed();
        }
        diagnostics.AddRange(EngineeringModelValidator.ValidateStrict(project));
        if (diagnostics.Any(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error))
            return Failed();

        var knownRequirements = project.Requirements.ToDictionary(value => value.Id, StringComparer.OrdinalIgnoreCase);
        var traceIds = new List<string>();
        foreach (string id in sourceRequirementIds)
        {
            if (string.IsNullOrWhiteSpace(id) || id.Length > 128 || !knownRequirements.TryGetValue(id, out var requirement))
                Error("LOWER_TRACE_UNKNOWN", "Every lowering trace must reference a known requirement ID of 1..128 characters.", "sourceRequirementIds");
            else if (!traceIds.Contains(requirement.Id, StringComparer.OrdinalIgnoreCase))
                traceIds.Add(requirement.Id);
        }
        traceIds.Sort(StringComparer.Ordinal);
        bool explicitColdStart = string.Equals(machine.PowerLossPolicy, "cold_start_idle", StringComparison.Ordinal);
        if (!string.IsNullOrWhiteSpace(machine.PowerLossPolicy) && !explicitColdStart)
            Error("LOWER_POWER_LOSS_POLICY_UNSUPPORTED", "Only the explicit cold_start_idle policy is supported.", machinePath + ".powerLossPolicy");
        if (!string.IsNullOrWhiteSpace(machine.ManualAutoConstraint))
            Error("LOWER_MODE_CONSTRAINT_UNSUPPORTED", "Manual/auto prose is not executable; encode the constraint in Boolean transitions or compose a separate validated controller.", machinePath + ".manualAutoConstraint");

        StateDefinition[] states = machine.States.OrderBy(state => state.Id, StringComparer.Ordinal).ToArray();
        StateTransition[] transitions = machine.Transitions
            .OrderBy(transition => transition.FromStateId, StringComparer.OrdinalIgnoreCase)
            .ThenBy(transition => transition.Priority).ThenBy(transition => transition.Id, StringComparer.Ordinal).ToArray();
        foreach (var group in transitions.GroupBy(value => value.FromStateId, StringComparer.OrdinalIgnoreCase))
            if (group.GroupBy(value => value.Priority).Any(priority => priority.Count() > 1))
                Error("LOWER_AMBIGUOUS_PRIORITY", "Outgoing transitions from the same state must have distinct numeric priorities.", machinePath + ".transitions");
        var variables = project.Variables.ToDictionary(variable => variable.Symbol, StringComparer.OrdinalIgnoreCase);
        foreach (StateTransition transition in transitions)
        {
            if (transition.TimeoutMs is <= 0)
                Error("LOWER_TIMEOUT_INVALID", "TimeoutMs must be positive when provided.", machinePath + $".transitions[{transition.Id}].timeoutMs");
            else if (transition.TimeoutMs > MaximumTimeoutMs)
                Error("LOWER_TIMEOUT_BUDGET", $"TimeoutMs exceeds the {MaximumTimeoutMs}-millisecond budget.", machinePath + $".transitions[{transition.Id}].timeoutMs");
            if (!string.IsNullOrWhiteSpace(transition.FailureBehavior))
                Error("LOWER_FAILURE_BEHAVIOR_UNSUPPORTED", "FailureBehavior prose cannot be silently dropped; encode executable effects as explicit state actions.", machinePath + $".transitions[{transition.Id}].failureBehavior");
            if (string.IsNullOrWhiteSpace(transition.Condition) || transition.Condition.Length > 1024)
                Error("LOWER_CONDITION_SIZE", "Transition condition must contain 1..1024 characters.", machinePath + $".transitions[{transition.Id}].condition");
            else
            {
                // Only original declared operands may appear in caller conditions. The synthetic
                // image is private and must not make previously undeclared user operands valid.
                foreach (Match token in Regex.Matches(transition.Condition, @"[A-Za-z_][A-Za-z0-9_]*", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking))
                {
                    string name = token.Value;
                    if (name.Equals("AND", StringComparison.OrdinalIgnoreCase) || name.Equals("OR", StringComparison.OrdinalIgnoreCase)
                        || name.Equals("NOT", StringComparison.OrdinalIgnoreCase) || name.Equals("TRUE", StringComparison.OrdinalIgnoreCase)
                        || name.Equals("FALSE", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (!variables.ContainsKey(name))
                        Error("LOWER_CONDITION_VARIABLE", "Transition operands must reference original project variables; generated memory is private.", machinePath + $".transitions[{transition.Id}].condition");
                }
            }
        }

        var timedSources = transitions.Where(transition => transition.TimeoutMs.HasValue)
            .Select(transition => transition.FromStateId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (timedSources.Contains(machine.InitialStateId))
            Error("LOWER_TIMED_INITIAL_STATE", "The initial state cannot have timed outgoing transitions; it must provide a timer reset scan during state-image recovery.", machinePath + ".initialStateId");
        foreach (StateTransition transition in transitions)
            if (timedSources.Contains(transition.ToStateId)
                && (transition.TimeoutMs.HasValue || timedSources.Contains(transition.FromStateId)))
                Error("LOWER_TIMED_ENTRY_DEPENDENCY", "A timed source state may only be entered by untimed transitions from states without timed outgoing transitions; timed entry chains and timed-source self-entry are unsupported.", machinePath + $".transitions[{transition.Id}]");
        foreach (StateTransition timed in transitions.Where(transition => transition.TimeoutMs.HasValue))
        {
            if (transitions.Any(transition => !transition.TimeoutMs.HasValue
                && string.Equals(transition.FromStateId, timed.FromStateId, StringComparison.OrdinalIgnoreCase)
                && transition.Priority > timed.Priority))
                Error("LOWER_TIMED_EXIT_PRIORITY", "Every untimed exit from a timed source must have a smaller priority than all timed exits, so the timer can reset in the definitive exit scan.", machinePath + $".transitions[{timed.Id}]");
            if (transitions.Any(transition => !transition.TimeoutMs.HasValue
                && string.Equals(transition.FromStateId, timed.ToStateId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(transition.ToStateId, timed.FromStateId, StringComparison.OrdinalIgnoreCase)))
                Error("LOWER_TIMED_REENTRY_DEPENDENCY", "A timed exit cannot have a direct untimed return to its source; an intervening inactive scan is required to reset the TON.", machinePath + $".transitions[{timed.Id}]");
        }

        var actions = new Dictionary<string, StateActions>(StringComparer.OrdinalIgnoreCase);
        List<BooleanAssignment> ParseActions(IReadOnlyList<string> source, string basePath)
        {
            var parsed = new List<BooleanAssignment>();
            for (int index = 0; index < source.Count; index++)
            {
                string path = basePath + $"[{index}]";
                string? action = source[index];
                if (action is null || action.Length > 256 || !Assignment.IsMatch(action))
                {
                    Error("LOWER_ACTION_UNSUPPORTED", "Only a single declared Bool assignment ':= TRUE' or ':= FALSE' is supported; calls and expressions are rejected.", path);
                    continue;
                }
                Match match = Assignment.Match(action);
                if (!variables.TryGetValue(match.Groups[1].Value, out EngineeringVariable? variable))
                    Error("LOWER_ACTION_VARIABLE", "Action target is not declared in the project.", path);
                else if (variable.DataType != PlcDataType.Bool)
                    Error("LOWER_ACTION_TYPE", "Action target must have Bool data type.", path);
                else if (variable.Direction is not (EngineeringVariableDirection.Output or EngineeringVariableDirection.Internal))
                    Error("LOWER_ACTION_DIRECTION", "Actions may write only Output or Internal variables.", path);
                else
                    parsed.Add(new(variable.Symbol, string.Equals(match.Groups[2].Value, "TRUE", StringComparison.OrdinalIgnoreCase)));
            }
            return parsed;
        }
        foreach (StateDefinition state in states)
        {
            string statePath = machinePath + $".states[{state.Id}]";
            actions.Add(state.Id, new(ParseActions(state.EntryActions, statePath + ".entryActions"),
                ParseActions(state.DuringActions, statePath + ".duringActions"), ParseActions(state.ExitActions, statePath + ".exitActions")));
        }
        var transitionActions = transitions.ToDictionary(transition => transition.Id,
            transition => ParseActions(transition.Actions, machinePath + $".transitions[{transition.Id}].actions"), StringComparer.OrdinalIgnoreCase);
        if (explicitColdStart)
        {
            StateDefinition initialState = states.Single(state => string.Equals(state.Id, machine.InitialStateId, StringComparison.OrdinalIgnoreCase));
            var initialWrites = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            foreach (BooleanAssignment assignment in actions[initialState.Id].Entry.Concat(actions[initialState.Id].During))
                initialWrites[assignment.Symbol] = assignment.Value;
            IEnumerable<string> outputTargets = actions.Values.SelectMany(value => value.Entry.Concat(value.During).Concat(value.Exit))
                .Concat(transitionActions.Values.SelectMany(value => value)).Select(value => value.Symbol)
                .Where(symbol => variables[symbol].Direction == EngineeringVariableDirection.Output).Distinct(StringComparer.OrdinalIgnoreCase);
            if (initialState.IsFault || outputTargets.Any(symbol => !initialWrites.TryGetValue(symbol, out bool value) || value))
                Error("LOWER_COLD_START_OUTPUTS", "cold_start_idle requires a non-fault initial state whose entry/during actions clear every output targeted by this machine.", machinePath + ".powerLossPolicy");
        }
        if (diagnostics.Any(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error))
            return Failed();

        string prefix = request.VariablePrefix;
        string initialized = prefix + "_Initialized";
        string valid = prefix + "_Valid";
        string Truth() => $"({initialized} OR NOT {initialized})";
        string Falsehood() => $"({initialized} AND NOT {initialized})";
        string Or(IEnumerable<string> terms)
        {
            string[] items = terms.ToArray();
            return items.Length == 0 ? Falsehood() : "(" + string.Join(" OR ", items) + ")";
        }
        var addedVariables = new List<EngineeringVariable>();
        var reservedSymbols = variables.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        void Declare(string symbol)
        {
            if (!reservedSymbols.Add(symbol))
                Error("LOWER_SYMBOL_COLLISION", "A generated state-machine symbol already exists; choose a different VariablePrefix.", "variables");
            else
            {
                var variable = new EngineeringVariable
                {
                    Symbol = symbol, DataType = PlcDataType.Bool, Direction = EngineeringVariableDirection.Internal,
                    InitialValue = JsonSerializer.SerializeToElement(false), Retain = false,
                    SourceRequirementIds = traceIds.ToArray(), Comment = "Generated non-retained Boolean state-machine memory."
                };
                variables.Add(symbol, variable);
                addedVariables.Add(variable);
            }
        }
        Declare(initialized);
        Declare(valid);
        var stateSymbols = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var snapshots = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var nextSymbols = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int index = 0; index < states.Length; index++)
        {
            string ordinal = index.ToString("D2", CultureInfo.InvariantCulture);
            stateSymbols.Add(states[index].Id, prefix + "_State" + ordinal);
            snapshots.Add(states[index].Id, prefix + "_Snapshot" + ordinal);
            nextSymbols.Add(states[index].Id, prefix + "_Next" + ordinal);
            Declare(stateSymbols[states[index].Id]);
            Declare(snapshots[states[index].Id]);
            Declare(nextSymbols[states[index].Id]);
        }
        var events = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        bool hasTimers = timedSources.Count > 0;
        var untimedCandidates = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var timerOutputs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var timerInstances = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int index = 0; index < transitions.Length; index++)
        {
            string ordinal = index.ToString("D2", CultureInfo.InvariantCulture);
            string symbol = prefix + "_Event" + ordinal;
            events.Add(transitions[index].Id, symbol);
            Declare(symbol);
            if (transitions[index].TimeoutMs.HasValue)
            {
                timerOutputs.Add(transitions[index].Id, prefix + "_TimerQ" + ordinal);
                timerInstances.Add(transitions[index].Id, prefix + "_Timer" + ordinal);
                Declare(timerOutputs[transitions[index].Id]);
                if (!reservedSymbols.Add(timerInstances[transitions[index].Id]))
                    Error("LOWER_SYMBOL_COLLISION", "A generated TON instance collides with a project symbol; choose a different VariablePrefix.", "variables");
            }
            else if (hasTimers)
            {
                untimedCandidates.Add(transitions[index].Id, prefix + "_Untimed" + ordinal);
                Declare(untimedCandidates[transitions[index].Id]);
            }
        }
        var entered = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var exited = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (hasTimers)
            for (int index = 0; index < states.Length; index++)
            {
                string ordinal = index.ToString("D2", CultureInfo.InvariantCulture);
                entered.Add(states[index].Id, prefix + "_Entered" + ordinal);
                exited.Add(states[index].Id, prefix + "_Exited" + ordinal);
                Declare(entered[states[index].Id]);
                Declare(exited[states[index].Id]);
            }
        if (diagnostics.Any(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error))
            return Failed();

        var rungs = new List<LogicRungSpecification>();
        var timers = new List<LogicTimerOnSpecification>();
        void Rung(string output, string condition, string title)
        {
            if (condition.Length > MaximumExpressionChars || rungs.Count + timers.Count >= 100)
            {
                Error("LOWER_BUDGET", "Generated expression/network budget exceeded; no partial program is returned.", "generationRequest");
                return;
            }
            rungs.Add(new("SM" + (rungs.Count + timers.Count).ToString("D3", CultureInfo.InvariantCulture), title,
                condition, output, LadderElementKind.OutputCoil, traceIds.ToArray()));
        }
        var conflicts = new List<string>();
        for (int left = 0; left < states.Length; left++)
            for (int right = left + 1; right < states.Length; right++)
                conflicts.Add($"({stateSymbols[states[left].Id]} AND {stateSymbols[states[right].Id]})");
        Rung(valid, $"{Or(stateSymbols.Values)} AND NOT {Or(conflicts)}", "Check one-hot state image");
        string boot = $"(NOT {initialized} OR NOT {valid})";
        foreach (StateDefinition state in states)
        {
            string old = $"({initialized} AND {valid} AND {stateSymbols[state.Id]})";
            Rung(snapshots[state.Id], string.Equals(state.Id, machine.InitialStateId, StringComparison.OrdinalIgnoreCase)
                ? $"{boot} OR {old}" : old, "Snapshot state " + state.Id);
        }

        if (hasTimers)
        {
            // Candidates entering a timed source are final decisions because dependency validation
            // above forbids their own source state from having a timed competing transition.
            foreach (StateTransition transition in transitions.Where(value => !value.TimeoutMs.HasValue))
            {
                string condition = NormalizeCondition(transition.Condition, Truth(), Falsehood());
                string higherUntimed = Or(transitions.Where(other => !other.TimeoutMs.HasValue
                        && string.Equals(other.FromStateId, transition.FromStateId, StringComparison.OrdinalIgnoreCase)
                        && other.Priority < transition.Priority).Select(other => untimedCandidates[other.Id]));
                Rung(untimedCandidates[transition.Id], $"{initialized} AND {valid} AND {snapshots[transition.FromStateId]} AND ({condition}) AND NOT {higherUntimed}",
                    "Select untimed candidate " + transition.Id);
            }
            foreach (StateTransition transition in transitions.Where(value => value.TimeoutMs.HasValue))
            {
                string entering = Or(transitions.Where(other => !other.TimeoutMs.HasValue
                        && string.Equals(other.ToStateId, transition.FromStateId, StringComparison.OrdinalIgnoreCase))
                    .Select(other => untimedCandidates[other.Id]));
                string leaving = Or(transitions.Where(other => !other.TimeoutMs.HasValue
                        && string.Equals(other.FromStateId, transition.FromStateId, StringComparison.OrdinalIgnoreCase))
                    .Select(other => untimedCandidates[other.Id]));
                string active = $"(({initialized} AND {valid} AND {snapshots[transition.FromStateId]} AND NOT {leaving}) OR {entering})";
                string condition = $"{active} AND ({NormalizeCondition(transition.Condition, Truth(), Falsehood())})";
                if (condition.Length > MaximumExpressionChars || rungs.Count + timers.Count >= 100)
                {
                    Error("LOWER_BUDGET", "Generated timer expression/network budget exceeded; no partial program is returned.", "generationRequest.timers");
                    continue;
                }
                timers.Add(new("SM" + (rungs.Count + timers.Count).ToString("D3", CultureInfo.InvariantCulture),
                    "Time transition " + transition.Id, condition, timerInstances[transition.Id], timerOutputs[transition.Id],
                    transition.TimeoutMs.GetValueOrDefault(), traceIds.ToArray()));
            }
        }
        foreach (StateTransition transition in transitions)
        {
            string condition = transition.TimeoutMs.HasValue ? timerOutputs[transition.Id]
                : hasTimers ? untimedCandidates[transition.Id] : NormalizeCondition(transition.Condition, Truth(), Falsehood());
            string higherPriority = Or(transitions.Where(other =>
                    string.Equals(other.FromStateId, transition.FromStateId, StringComparison.OrdinalIgnoreCase)
                    && other.Priority < transition.Priority).Select(other => events[other.Id]));
            Rung(events[transition.Id], $"{initialized} AND {valid} AND {snapshots[transition.FromStateId]} AND ({condition}) AND NOT {higherPriority}",
                "Select transition " + transition.Id);
        }
        foreach (StateDefinition state in states)
        {
            string leaving = Or(transitions.Where(transition => string.Equals(transition.FromStateId, state.Id, StringComparison.OrdinalIgnoreCase))
                .Select(transition => events[transition.Id]));
            string entering = Or(transitions.Where(transition => string.Equals(transition.ToStateId, state.Id, StringComparison.OrdinalIgnoreCase))
                .Select(transition => events[transition.Id]));
            if (hasTimers)
            {
                Rung(exited[state.Id], leaving, "Capture exit event " + state.Id);
                Rung(entered[state.Id], entering, "Capture entry event " + state.Id);
            }
            Rung(nextSymbols[state.Id], $"({snapshots[state.Id]} AND NOT {leaving}) OR {entering}", "Compute next state " + state.Id);
        }

        var effects = new Dictionary<string, List<(string Event, bool Value)>>(StringComparer.OrdinalIgnoreCase);
        void Effect(IEnumerable<BooleanAssignment> assignments, string condition)
        {
            foreach (BooleanAssignment assignment in assignments)
            {
                if (!effects.TryGetValue(assignment.Symbol, out var list))
                    effects.Add(assignment.Symbol, list = new());
                list.Add((condition, assignment.Value));
            }
        }
        Effect(actions[machine.InitialStateId].Entry, boot);
        foreach (StateDefinition state in states)
            Effect(actions[state.Id].Exit, hasTimers ? exited[state.Id] : Or(transitions.Where(transition => string.Equals(transition.FromStateId, state.Id, StringComparison.OrdinalIgnoreCase))
                .Select(transition => events[transition.Id])));
        foreach (StateTransition transition in transitions)
            Effect(transitionActions[transition.Id], events[transition.Id]);
        foreach (StateDefinition state in states)
            Effect(actions[state.Id].Entry, hasTimers ? entered[state.Id] : Or(transitions.Where(transition => string.Equals(transition.ToStateId, state.Id, StringComparison.OrdinalIgnoreCase))
                .Select(transition => events[transition.Id])));
        foreach (StateDefinition state in states)
            Effect(actions[state.Id].During, nextSymbols[state.Id]);
        foreach (var target in effects.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            string expression = target.Key;
            foreach ((string condition, bool value) in target.Value)
            {
                expression = value ? $"({condition} OR (NOT ({condition}) AND ({expression})))"
                    : $"(NOT ({condition}) AND ({expression}))";
                if (expression.Length > MaximumExpressionChars)
                    break;
            }
            Rung(target.Key, expression, "Apply actions for " + target.Key);
        }
        foreach (StateDefinition state in states)
            Rung(stateSymbols[state.Id], nextSymbols[state.Id], "Commit state " + state.Id);
        Rung(initialized, Truth(), "Finish non-retained state initialization");
        if (diagnostics.Any(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error))
            return Failed();

        var derivedProject = CopyWithVariables(project, project.Variables.Concat(addedVariables).ToArray());
        var generationRequest = new DeterministicGenerationRequest(request.ProgramId, rungs) { Timers = timers };
        LadderGenerationResult ladder = DeterministicLogicGenerator.GenerateLadder(derivedProject, generationRequest);
        diagnostics.AddRange(ladder.Diagnostics);
        if (!ladder.Success)
            return Failed();
        StructuredTextGenerationResult text = DeterministicLogicGenerator.GenerateStructuredText(derivedProject, generationRequest);
        diagnostics.AddRange(text.Diagnostics);
        if (!text.Success)
            return Failed();

        (string Kind, string Id)[] uncompiled = project.Devices.Select(value => ("device", value.Id))
            .Concat(project.Interlocks.Select(value => ("interlock", value.Id)))
            .Concat(project.Alarms.Select(value => ("alarm", value.Id)))
            .Concat(project.StateMachines.Where(value => !string.Equals(value.Id, machine.Id, StringComparison.OrdinalIgnoreCase))
                .Select(value => ("stateMachine", value.Id)))
            .OrderBy(value => value.Item1, StringComparer.Ordinal).ThenBy(value => value.Id, StringComparer.Ordinal).ToArray();
        string[] uncompiledIds = uncompiled.Where(value => value.Id.Length <= 128).Take(100)
            .Select(value => value.Kind + ":" + value.Id).ToArray();
        if (uncompiled.Length > 0)
            diagnostics.Add(new("LOWER_PARTIAL_SCOPE",
                $"Only the selected state machine was compiled. {uncompiled.Length.ToString(CultureInfo.InvariantCulture)} device/interlock/alarm/other-machine objects remain uncompiled; external interlocks and alarms are not executed. The scope manifest explicitly reports any omitted IDs.",
                "compilationScope", DiagnosticSeverity.Warning));
        return new(derivedProject, generationRequest, ladder.Program, text.Source,
            new ReadOnlyDictionary<string, string>(stateSymbols), diagnostics)
        {
            CompiledMachineId = machine.Id,
            UncompiledObjectIds = Array.AsReadOnly(uncompiledIds),
            UncompiledObjectCount = uncompiled.Length,
            UncompiledObjectListTruncated = uncompiledIds.Length < uncompiled.Length
        };
    }

    private static string NormalizeCondition(string expression, string truth, string falsehood)
    {
        string normalized = expression.Replace("&&", " AND ", StringComparison.Ordinal)
            .Replace("||", " OR ", StringComparison.Ordinal).Replace("!", " NOT ", StringComparison.Ordinal);
        return Regex.Replace(normalized, @"\b(TRUE|FALSE)\b", match =>
            match.Value.Equals("TRUE", StringComparison.OrdinalIgnoreCase) ? truth : falsehood,
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    }

    private static EngineeringProject CopyWithVariables(EngineeringProject source, IReadOnlyList<EngineeringVariable> variables) => new()
    {
        SchemaVersion = source.SchemaVersion, ProjectId = source.ProjectId, Name = source.Name,
        Description = source.Description, Vendor = source.Vendor, ProductLine = source.ProductLine,
        CpuModel = source.CpuModel, EngineeringSoftware = source.EngineeringSoftware,
        TaskCycleMs = source.TaskCycleMs, LanguagePreference = source.LanguagePreference,
        Variables = variables, Devices = source.Devices, Requirements = source.Requirements,
        StateMachines = source.StateMachines, Interlocks = source.Interlocks, Alarms = source.Alarms,
        VendorExtensions = source.VendorExtensions
    };

    private sealed record BooleanAssignment(string Symbol, bool Value);
    private sealed record StateActions(IReadOnlyList<BooleanAssignment> Entry,
        IReadOnlyList<BooleanAssignment> During, IReadOnlyList<BooleanAssignment> Exit);
}
