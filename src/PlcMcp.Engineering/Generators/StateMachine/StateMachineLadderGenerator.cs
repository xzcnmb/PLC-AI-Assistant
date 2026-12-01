using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Models;
using PlcMcp.Engineering.Projects;
using PlcMcp.Engineering.Projects.Validation;

namespace PlcMcp.Engineering.Generators.StateMachine;

/// <summary>Knobs of <see cref="StateMachineLadderGenerator"/>.</summary>
public sealed record StateMachineGenerationOptions
{
    /// <summary>Ladder program id; defaults to <c>{stateMachine.Id}_LD</c>.</summary>
    public string? ProgramId { get; init; }

    /// <summary>Program title; defaults to the state machine name (or id).</summary>
    public string? Title { get; init; }

    /// <summary>
    /// When true the generator also writes the 1-based state number into <see cref="StateMachineDefinition.StateVariable"/>
    /// (INT) with one MOVE network per state. Default false: the per-state BOOL flags are the single source of truth.
    /// </summary>
    public bool EmitStateNumberMapping { get; init; }
}

/// <summary>
/// Turns a <see cref="StateMachineDefinition"/> (states + transitions with condition expressions) into a vendor-neutral
/// <see cref="LadderProgram"/> (ladder IR 1.0).
/// <para><b>Ladder shape (one self-latching bit per state).</b> Every state owns one BOOL flag variable
/// <c>{StateVariable}_{StateName}</c>. The machine is emitted in these sections, in this exact scan order:</para>
/// <list type="number">
/// <item><b>Entry section</b> —one network per state that has incoming transitions:
/// <c>[flag(source)] -- [effective guard] ---- ( S flag )</c>, joined in parallel for several incoming transitions.
/// A SET coil holds the bit, so the latch needs no re-energized hold branch.</item>
/// <item><b>Entry-action section</b> —only for states that declare <see cref="StateDefinition.EntryActions"/>: one
/// network per action, <c>[flag(state)] -- [NOT {flag}_PREV] ---- ( MOVE / S / R )</c>. The action therefore runs on
/// exactly one scan per entry instead of on every scan the state stays active.</item>
/// <item><b>Reset section</b> —one network per state that has outgoing transitions:
/// <c>[flag(state)] -- [effective guard] ---- ( R flag )</c>, joined in parallel for several outgoing transitions.</item>
/// <item><b>Latch section</b> —only for states with entry actions:
/// <c>[flag(state)] ---- ( ) {flag}_PREV</c>, the previous-scan memory of the flag.</item>
/// <item><b>State number section</b> (only with <see cref="StateMachineGenerationOptions.EmitStateNumberMapping"/>):
/// <c>[flag(state)] ---- MOVE(stateNumber →StateVariable)</c>.</item>
/// <item><b>Active-output section</b> —only for states that declare <see cref="StateDefinition.ActiveOutputs"/>: one
/// network per distinct output, <c>[flag(a)] --+-- [flag(b)] ... ---- ( ) output</c> wired as a parallel OR.</item>
/// </list>
/// <para><b>State effects.</b> Every distinct <see cref="StateDefinition.ActiveOutputs"/> tag becomes exactly one
/// ordinary coil fed by the OR of the flags of all states that declare it, so the tag is TRUE while at least one of
/// them is active and FALSE while none is. One coil per tag means no later rung can clobber a shared output. Every
/// <see cref="StateDefinition.EntryActions"/> action becomes <c>Target := Source</c> (MOVE) or <c>Target := true|false</c>
/// (SET/RESET coil) gated by <c>flag(state) AND NOT {flag}_PREV</c>: the latch holds the end-of-scan flag value of the
/// previous scan, so the gate conducts on exactly one scan — the first scan of the initial state (the latch starts
/// FALSE) and every later entry, but never while the state simply stays active. The entry-action section sits between
/// the entry and the reset section, so a state that is entered and left again within the same scan still performs its
/// entry actions once. Targets are checked against the declared variable table (existence, BOOL type, writability) and a
/// write that another generated rung owns is an Error, never a silent double writer.</para>
/// <para><b>Why two sections.</b> All entry networks run before any reset network, so a transition target is set while the
/// source bit is still TRUE, independently of the order the states are declared in. A single "<c>hold OR enter</c>" network
/// per state would make the result depend on rung order, because a scan-based PLC writes each coil immediately.</para>
/// <para><b>Transition arbitration.</b> The state model says "among the enabled transitions of the active state the lowest
/// <see cref="StateTransition.Priority"/> wins". That is enforced inside the entry network: the effective guard of a
/// transition is its condition AND NOT(condition of every competing transition from the same state that beats it —lower
/// priority value, or equal priority and earlier in <see cref="StateMachineDefinition.Transitions"/>). Exactly one outgoing
/// transition of the active state can therefore be enabled, which keeps the machine single-token.</para>
/// <para><b>Initialization.</b> The flag of <see cref="StateMachineDefinition.InitialStateId"/> is declared with
/// <c>initialValue = "true"</c>; the machine starts on cold start. Retentive warm starts are the backend's/variable table's
/// business, not the generator's.</para>
/// <para><b>Documented behaviours</b>: guards are level conditions, so a chain of already-true guards may advance the
/// machine over several states within one scan; the last network of the scan wins when two flags were momentarily set.
/// Self transitions are ignored (<c>GEN-SM-006</c>). Edge contacts work in positive polarity only; a negated edge contact is
/// an Error (<c>GEN-SM-012</c>). Entry actions never disable the level behaviour of the guards: a state that is entered
/// and left again inside one scan still runs its entry actions exactly once. The generator never mutates the input model
/// and never throws for bad input —problems come back as <see cref="LadderDiagnostic"/>s, and
/// <see cref="LadderGenerationResult.HasErrors"/> tells the caller to reject the output. <c>ActiveOutputs</c> and
/// <c>EntryActions</c> are never dropped silently: an unusable declaration is an Error
/// (<c>GEN-SM-016</c>/<c>GEN-SM-017</c>) and a write that another generated rung owns is an Error
/// (<c>GEN-SM-018</c>).</para>
/// </summary>
public static class StateMachineLadderGenerator
{
    /// <summary>Separator between the state variable stem and the sanitized state name in generated flags.</summary>
    public const string FlagSeparator = "_";

    /// <summary>Generated BOOL flag name of a state: <c>{Sanitize(stateVariable)}_{Sanitize(stateName)}</c>.</summary>
    public static string StateFlagName(string? stateVariable, string? stateName)
        => $"{SanitizeIdentifier(stateVariable)}{FlagSeparator}{SanitizeIdentifier(stateName)}";

    /// <summary>
    /// Maps arbitrary text to an ASCII IEC 61131-3 identifier: <c>[A-Za-z0-9_]</c> only, never starting with a digit.
    /// Every other character becomes <c>'_'</c>; empty input becomes <c>"V"</c>.
    /// </summary>
    public static string SanitizeIdentifier(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "V";
        var builder = new StringBuilder(text.Length);
        foreach (var ch in text.Trim())
        {
            var ok = (ch >= 'a' && ch <= 'z') || (ch >= 'A' && ch <= 'Z') || (ch >= '0' && ch <= '9') || ch == '_';
            builder.Append(ok ? ch : '_');
        }
        var result = builder.ToString();
        if (result.Length == 0) return "V";
        if (result[0] >= '0' && result[0] <= '9') result = "_" + result;
        return result;
    }

    /// <summary>Generates the ladder program, its generated variables and every diagnostic for one state machine.</summary>
    /// <param name="machine">The state machine to compile. Not modified.</param>
    /// <param name="options">Optional generation options.</param>
    /// <param name="knownVariables">Optional project variable table; when supplied, conditions referencing undeclared
    /// variables and name collisions with the generated flags are reported (<c>GEN-SM-007</c>, <c>GEN-SM-014</c>).</param>
    public static LadderGenerationResult Generate(
        StateMachineDefinition machine,
        StateMachineGenerationOptions? options = null,
        IReadOnlyList<VariableDefinition>? knownVariables = null)
    {
        ArgumentNullException.ThrowIfNull(machine);
        return new Runner(machine, options ?? new StateMachineGenerationOptions(), knownVariables).Run();
    }

    /// <summary>Generates the state machine with <paramref name="stateMachineId"/> from <paramref name="project"/>.</summary>
    public static LadderGenerationResult Generate(
        EngineeringProject project,
        string stateMachineId,
        StateMachineGenerationOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(project);
        var machine = project.StateMachines.FirstOrDefault(m => string.Equals(m.Id, stateMachineId, StringComparison.Ordinal));
        if (machine is not null) return Generate(machine, options, project.Variables);

        var diagnostic = new LadderDiagnostic(DiagnosticSeverity.Error, StateMachineDiagnosticCodes.UnknownStateMachine,
            $"Project '{project.ProjectId}' has no state machine with id '{stateMachineId}'.");
        var empty = new LadderProgram(options?.ProgramId ?? "SM_LD", options?.Title, [], LadderIrSchema.Version);
        return new LadderGenerationResult(empty, [], [diagnostic]);
    }

    // ---- implementation ---------------------------------------------------------------------

    private sealed class StateInfo(StateDefinition definition, int number, string flag, string name)
    {
        public StateDefinition Definition { get; } = definition;
        public int Number { get; } = number;
        public string Flag { get; } = flag;
        public string Name { get; } = name;
    }

    private sealed class TransitionInfo(
        StateTransition definition,
        int index,
        StateInfo from,
        StateInfo to,
        LadderCondition condition)
    {
        public StateTransition Definition { get; } = definition;
        public int Index { get; } = index;
        public StateInfo From { get; } = from;
        public StateInfo To { get; } = to;
        public LadderCondition Condition { get; } = condition;

        /// <summary>Condition AND NOT(competing higher-priority conditions of the same source state).</summary>
        public LadderCondition EffectiveGuard { get; set; } = condition;
    }
    /// <summary>One distinct <see cref="StateDefinition.ActiveOutputs"/> tag and every state that declares it.</summary>
    private sealed class ActiveOutputInfo(string variable, IReadOnlyList<string> requirementIds)
    {
        /// <summary>Tag name, spelled as the project variable table declares it.</summary>
        public string Variable { get; } = variable;

        /// <summary>Requirement ids the coil traces back to (machine plus the tag's own declarations).</summary>
        public IReadOnlyList<string> RequirementIds { get; } = requirementIds;

        /// <summary>States that declare the tag, in state declaration order.</summary>
        public List<StateInfo> States { get; } = [];
    }

    /// <summary>One emittable <see cref="StateDefinition.EntryActions"/> action, already reduced to its ladder terminal.</summary>
    private sealed record PlannedEntryAction(StateInfo State, int Index, string Text, LadderElement Terminal)
    {
        /// <summary>Variable the action writes (MOVE target or coil variable).</summary>
        public string Target => Terminal is Move move ? move.Target : Terminal.Variable ?? string.Empty;
    }

    /// <summary>Entry actions of one state plus the BOOL latch that turns them into a one-shot per entry.</summary>
    private sealed class EntryActionInfo(StateInfo state, string memoryVariable)
    {
        public StateInfo State { get; } = state;

        /// <summary><c>{flag}_PREV</c>: the end-of-scan flag value of the previous scan.</summary>
        public string MemoryVariable { get; } = memoryVariable;

        public List<PlannedEntryAction> Actions { get; } = [];
    }

    private sealed class Runner(
        StateMachineDefinition machine,
        StateMachineGenerationOptions options,
        IReadOnlyList<VariableDefinition>? knownVariables)
    {
        private const int MaxCommentLength = 400;
        private const string CoilId = "K1";
        private const string MoveId = "MV1";

        /// <summary>Suffix of the generated previous-scan latch of a state flag (<c>{flag}_PREV</c>).</summary>
        private const string EntryLatchSuffix = "_PREV";

        /// <summary>
        /// <c>Target := Source</c> with the same shape the project validator accepts (PRJ-008): an IEC identifier on the left,
        /// free text on the right that <c>ClassifySource</c> then classifies. Matching on the left alone is not enough, so a
        /// non-matching action is reported instead of being reinterpreted.
        /// </summary>
        private static readonly Regex EntryActionPattern = new(
            @"^\s*(?<target>[A-Za-z_][A-Za-z0-9_]*(?:\.[A-Za-z_][A-Za-z0-9_]*)?)\s*:=\s*(?<source>.+?)\s*$",
            RegexOptions.CultureInvariant);

        private readonly List<LadderDiagnostic> _diagnostics = [];
        private readonly List<VariableDefinition> _variables = [];
        private readonly List<LadderNetwork> _networks = [];
        private readonly List<StateInfo> _states = [];
        private readonly List<TransitionInfo> _transitions = [];
        private readonly List<ActiveOutputInfo> _activeOutputs = [];
        private readonly List<EntryActionInfo> _entryActions = [];

        private string _flagStem = "SM";
        private bool _stateVariableUsable = true;
        private StateInfo? _initialState;

        public LadderGenerationResult Run()
        {
            var programId = string.IsNullOrWhiteSpace(options.ProgramId)
                ? (string.IsNullOrWhiteSpace(machine.Id) ? "SM_LD" : $"{machine.Id}_LD")
                : options.ProgramId!;
            var title = options.Title ?? (string.IsNullOrWhiteSpace(machine.Name) ? machine.Id : machine.Name);

            if (machine.States is null || machine.States.Count == 0)
            {
                _diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Error, StateMachineDiagnosticCodes.NoStates,
                    $"State machine '{machine.Id}' declares no states; no ladder can be generated."));
                return Finish(programId, title);
            }

            ResolveFlagStem();
            BuildStates();
            _initialState = ResolveInitialState();
            BuildTransitions();
            ApplyArbitration();
            WarnAboutUnreachableAndDeadEnds();
            PlanStateEffects();
            EmitEntryNetworks();
            EmitEntryActionNetworks();
            EmitResetNetworks();
            EmitEntryLatchNetworks();
            if (options.EmitStateNumberMapping) EmitStateNumberNetworks();
            EmitActiveOutputNetworks();
            EmitVariables();

            return Finish(programId, title);
        }

        private LadderGenerationResult Finish(string programId, string? title)
            => new(new LadderProgram(programId, string.IsNullOrWhiteSpace(title) ? null : title, _networks, LadderIrSchema.Version),
                _variables, _diagnostics);

        private void ResolveFlagStem()
        {
            var raw = string.IsNullOrWhiteSpace(machine.StateVariable) ? machine.Id : machine.StateVariable;
            if (string.IsNullOrWhiteSpace(raw))
            {
                _stateVariableUsable = false;
                _flagStem = "SM";
                _diagnostics.Add(Error(StateMachineDiagnosticCodes.InvalidVariableName,
                    $"State machine '{machine.Id}' has no state variable name; generated flags use the stem '{_flagStem}'."));
                return;
            }

            if (LadderConditionGraph.IsIdentifier(raw))
            {
                _flagStem = raw;
                return;
            }

            _stateVariableUsable = false;
            _flagStem = SanitizeIdentifier(raw);
            _diagnostics.Add(Error(StateMachineDiagnosticCodes.InvalidVariableName,
                $"State variable name '{raw}' is not an IEC identifier; generated flags use the stem '{_flagStem}' " +
                "and the state number mapping is disabled."));
        }

        private void BuildStates()
        {
            var ids = new HashSet<string>(StringComparer.Ordinal);
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var flags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            for (var index = 0; index < machine.States.Count; index++)
            {
                var state = machine.States[index];
                var number = _states.Count + 1;

                if (string.IsNullOrWhiteSpace(state.Id))
                {
                    _diagnostics.Add(Error(StateMachineDiagnosticCodes.DuplicateState,
                        $"State #{index + 1} of state machine '{machine.Id}' has an empty id and is skipped."));
                    continue;
                }

                var id = state.Id.Trim();
                if (!ids.Add(id))
                {
                    _diagnostics.Add(Error(StateMachineDiagnosticCodes.DuplicateState,
                        $"Duplicate state id '{id}' at index {index}; only the first definition is generated."));
                    continue;
                }

                var name = string.IsNullOrWhiteSpace(state.Name) ? id : state.Name.Trim();
                if (!names.Add(name))
                    _diagnostics.Add(Error(StateMachineDiagnosticCodes.DuplicateState,
                        $"Duplicate state name '{name}'; state names must be unique because they become variable names."));

                var flag = ComposeFlag(name, number);
                if (!flags.Add(flag))
                {
                    _diagnostics.Add(Error(StateMachineDiagnosticCodes.DuplicateState,
                        $"State '{name}' maps to the flag '{flag}', which another state already uses; the state is skipped. " +
                        "Rename the state so it keeps distinctive ASCII characters."));
                    continue;
                }

                if (knownVariables is not null && FindKnown(flag) is { } clash)
                {
                    _diagnostics.Add(Error(StateMachineDiagnosticCodes.InvalidVariableName,
                        $"Generated flag '{flag}' collides with the declared variable of type '{clash.DataType}'; the state is skipped."));
                    continue;
                }

                _states.Add(new StateInfo(state, number, flag, name));
            }

            // A state that declared state effects but was skipped above would lose them silently: report that loss with
            // the skip diagnostic family instead of emitting a program that quietly lacks the declared outputs/actions.
            foreach (var state in machine.States)
            {
                if (_states.Any(generated => ReferenceEquals(generated.Definition, state))) continue;
                var outputs = StateEffects(state.ActiveOutputs).Count;
                var actions = StateEffects(state.EntryActions).Count;
                if (outputs == 0 && actions == 0) continue;
                _diagnostics.Add(Error(StateMachineDiagnosticCodes.DuplicateState,
                    $"State '{state.Id}' of state machine '{machine.Id}' is not generated (see the previous diagnostics), so its " +
                    $"{outputs} active output(s) and {actions} entry action(s) are not generated either; fix the state first."));
            }

            if (_states.Count == 0)
                _diagnostics.Add(Error(StateMachineDiagnosticCodes.NoStates,
                    $"State machine '{machine.Id}' has no usable state (see the previous diagnostics)."));
        }

        private VariableDefinition? FindKnown(string name)
            => knownVariables?.FirstOrDefault(v => string.Equals(v.Name, name, StringComparison.OrdinalIgnoreCase));

        private string ComposeFlag(string stateName, int number)
        {
            var suffix = SanitizeIdentifier(stateName);
            if (suffix.All(ch => ch == '_')) suffix = $"S{number.ToString(CultureInfo.InvariantCulture)}";
            return $"{_flagStem}{FlagSeparator}{suffix}";
        }

        /// <summary>Defensive access to the optional state-effect lists (they default to empty).</summary>
        private static IReadOnlyList<string> StateEffects(IReadOnlyList<string>? declared) => declared ?? [];

        private StateInfo? ResolveInitialState()
        {
            var initialId = machine.InitialStateId?.Trim();
            if (string.IsNullOrEmpty(initialId))
            {
                _diagnostics.Add(Error(StateMachineDiagnosticCodes.InvalidInitialState,
                    $"State machine '{machine.Id}' declares no initial state; the flags start FALSE."));
                return null;
            }

            var initial = _states.FirstOrDefault(s => string.Equals(s.Definition.Id.Trim(), initialId, StringComparison.Ordinal));
            if (initial is null)
                _diagnostics.Add(Error(StateMachineDiagnosticCodes.InvalidInitialState,
                    $"Initial state '{initialId}' is not a generated state of state machine '{machine.Id}'; the flags start FALSE."));
            return initial;
        }

        private void BuildTransitions()
        {
            var byId = _states.ToDictionary(s => s.Definition.Id.Trim(), StringComparer.Ordinal);

            for (var index = 0; index < machine.Transitions.Count; index++)
            {
                var transition = machine.Transitions[index];
                var requirementId = transition.SourceRequirementIds.Count > 0 ? transition.SourceRequirementIds[0] : null;

                var hasFrom = byId.TryGetValue(transition.FromStateId?.Trim() ?? string.Empty, out var from);
                var hasTo = byId.TryGetValue(transition.ToStateId?.Trim() ?? string.Empty, out var to);
                if (!hasFrom || !hasTo)
                {
                    _diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Error, StateMachineDiagnosticCodes.UnknownState,
                        $"Transition '{transition.Id}' references unknown state(s): from '{transition.FromStateId}', " +
                        $"to '{transition.ToStateId}'; the transition is skipped.",
                        RequirementId: requirementId));
                    continue;
                }

                if (ReferenceEquals(from, to))
                {
                    _diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Warning, StateMachineDiagnosticCodes.SelfTransition,
                        $"Transition '{transition.Id}' starts and ends in state '{from!.Name}' and is ignored: a set/reset latch " +
                        "cannot express a self transition.",
                        RequirementId: requirementId));
                    continue;
                }

                var parsed = ConditionExpressionParser.Parse(transition.Condition);
                var condition = parsed.Condition;
                if (!parsed.Success || condition is null)
                {
                    foreach (var parseError in parsed.Errors)
                        _diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Error, StateMachineDiagnosticCodes.ConditionParseFailed,
                            $"Transition '{transition.Id}' ({from!.Name} → {to!.Name}) condition '{transition.Condition}': {parseError.Describe()}",
                            RequirementId: requirementId));
                    continue;
                }

                ReportUndeclaredVariables(parsed.Variables, transition);
                _transitions.Add(new TransitionInfo(transition, index, from!, to!, condition));
            }
        }

        private void ReportUndeclaredVariables(IReadOnlyList<string> variables, StateTransition transition)
        {
            if (knownVariables is null) return;
            foreach (var variable in variables)
            {
                if (FindKnown(variable) is not null) continue;
                _diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Warning, StateMachineDiagnosticCodes.UndeclaredVariable,
                    $"Transition '{transition.Id}' references '{variable}', which the variable table does not declare.",
                    RequirementId: transition.SourceRequirementIds.Count > 0 ? transition.SourceRequirementIds[0] : null));
            }
        }

        private void ApplyArbitration()
        {
            foreach (var group in _transitions.GroupBy(t => t.From))
            {
                var siblings = group.ToList();
                foreach (var tie in siblings.GroupBy(t => t.Definition.Priority).Where(g => g.Count() > 1))
                {
                    _diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Warning, StateMachineDiagnosticCodes.DuplicatePriority,
                        $"State '{group.Key.Name}' has {tie.Count()} transitions with priority {tie.Key}; " +
                        "the earlier declaration wins."));
                }

                foreach (var transition in siblings)
                {
                    var guard = transition.Condition;
                    foreach (var blocker in siblings)
                    {
                        if (ReferenceEquals(blocker, transition)) continue;
                        var beats = blocker.Definition.Priority < transition.Definition.Priority
                                    || (blocker.Definition.Priority == transition.Definition.Priority && blocker.Index < transition.Index);
                        if (!beats) continue;
                        guard = LadderConditionSimplify.And(guard, new NotCondition(blocker.Condition));
                    }
                    transition.EffectiveGuard = guard;
                }
            }
        }

        private void WarnAboutUnreachableAndDeadEnds()
        {
            foreach (var state in _states)
            {
                var isInitial = ReferenceEquals(state, _initialState);
                if (!isInitial && !_transitions.Any(t => ReferenceEquals(t.To, state)))
                {
                    _diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Warning, StateMachineDiagnosticCodes.UnreachableState,
                        $"State '{state.Name}' has no incoming transition and is not the initial state; it can never become active.",
                        RequirementId: FirstRequirement(state.Definition.Id)));
                }

                if (_states.Count > 1 && !_transitions.Any(t => ReferenceEquals(t.From, state)))
                {
                    _diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Warning, StateMachineDiagnosticCodes.DeadEndState,
                        $"State '{state.Name}' has no outgoing transition; the machine stops there."));
                }
            }
        }

        private string? FirstRequirement(string _) => machine.SourceRequirementIds.Count > 0 ? machine.SourceRequirementIds[0] : null;

        private void EmitEntryNetworks()
        {
            foreach (var state in _states)
            {
                var incoming = _transitions.Where(t => ReferenceEquals(t.To, state)).ToList();
                if (incoming.Count == 0) continue;

                var terms = incoming
                    .Select(t => LadderConditionSimplify.And(FlagContact(t.From), t.EffectiveGuard))
                    .ToList();
                var condition = LadderConditionSimplify.Or(terms);
                var coil = new SetCoil
                {
                    Id = CoilId,
                    Variable = state.Flag,
                    Comment = $"Enter state '{state.Name}'",
                    SourceRequirementIds = Requirements(incoming)
                };

                var network = BuildNetwork($"NET_SET_{state.Number:000}", $"SET {state.Name}",
                    $"Enter '{state.Name}' (#{state.Number}) from {string.Join(", ", incoming.Select(t => $"'{t.From.Name}'"))}. " +
                    $"Condition: {Describe(condition)}", condition, coil);
                if (network is not null) _networks.Add(network);
            }
        }

        private void EmitResetNetworks()
        {
            foreach (var state in _states)
            {
                var outgoing = _transitions.Where(t => ReferenceEquals(t.From, state)).ToList();
                if (outgoing.Count == 0) continue;

                var terms = outgoing
                    .Select(t => LadderConditionSimplify.And(FlagContact(state), t.EffectiveGuard))
                    .ToList();
                var condition = LadderConditionSimplify.Or(terms);
                var coil = new ResetCoil
                {
                    Id = CoilId,
                    Variable = state.Flag,
                    Comment = $"Leave state '{state.Name}'",
                    SourceRequirementIds = Requirements(outgoing)
                };

                var network = BuildNetwork($"NET_RST_{state.Number:000}", $"RESET {state.Name}",
                    $"Leave '{state.Name}' (#{state.Number}) towards {string.Join(", ", outgoing.Select(t => $"'{t.To.Name}'"))}. " +
                    $"Condition: {Describe(condition)}", condition, coil);
                if (network is not null) _networks.Add(network);
            }
        }
        // ---- state effects: ActiveOutputs / EntryActions -----------------------------------------

        /// <summary>
        /// Resolves <see cref="StateDefinition.ActiveOutputs"/> and <see cref="StateDefinition.EntryActions"/> into ladder
        /// plans. Everything that cannot be honoured is reported as an Error here; nothing is dropped silently and no
        /// address is invented.
        /// </summary>
        private void PlanStateEffects()
        {
            PlanActiveOutputs();
            PlanEntryActions();
        }

        private void PlanActiveOutputs()
        {
            foreach (var state in _states)
            {
                foreach (var declared in StateEffects(state.Definition.ActiveOutputs))
                {
                    var raw = declared?.Trim();
                    if (string.IsNullOrEmpty(raw))
                    {
                        _diagnostics.Add(Error(StateMachineDiagnosticCodes.InvalidActiveOutput,
                            $"State '{state.Name}' of state machine '{machine.Id}' declares an empty active output; the entry is ignored."));
                        continue;
                    }

                    if (!IsPlainIdentifier(raw))
                    {
                        _diagnostics.Add(Error(StateMachineDiagnosticCodes.InvalidActiveOutput,
                            $"State '{state.Name}' lists '{raw}' as an active output, which is not a plain IEC identifier; the entry is ignored."));
                        continue;
                    }

                    var known = knownVariables is null ? null : FindKnown(raw);
                    if (knownVariables is not null && known is null)
                    {
                        _diagnostics.Add(Error(StateMachineDiagnosticCodes.InvalidActiveOutput,
                            $"State '{state.Name}' lists '{raw}' as an active output, but the variable table does not declare it; " +
                            "the entry is ignored."));
                        continue;
                    }

                    if (known is not null && !VariableTypeRules.IsBoolean(known.DataType))
                    {
                        _diagnostics.Add(Error(StateMachineDiagnosticCodes.InvalidActiveOutput,
                            $"State '{state.Name}' lists '{known.Name}' as an active output, but it is declared as '{known.DataType}'; " +
                            "an active output must be BOOL."));
                        continue;
                    }

                    if (known is not null && !VariableTypeRules.IsWritable(known.Kind))
                    {
                        _diagnostics.Add(Error(StateMachineDiagnosticCodes.InvalidActiveOutput,
                            $"State '{state.Name}' lists '{known.Name}' as an active output, but it is Kind={known.Kind} and cannot be " +
                            "written by the program."));
                        continue;
                    }

                    var variable = known?.Name ?? raw;
                    if (_states.Any(candidate => string.Equals(candidate.Flag, variable, StringComparison.OrdinalIgnoreCase)))
                    {
                        _diagnostics.Add(Error(StateMachineDiagnosticCodes.ConflictingStateWriter,
                            $"State '{state.Name}' lists '{variable}' as an active output, but that is a generated state flag: the latch " +
                            "and the output coil would write the same bit every scan. Rename the tag or the state."));
                        continue;
                    }

                    var output = FindActiveOutput(variable);
                    if (output is null)
                    {
                        output = new ActiveOutputInfo(variable, ActiveOutputRequirements(known));
                        _activeOutputs.Add(output);
                    }

                    if (!output.States.Contains(state)) output.States.Add(state);
                }
            }
        }
        private void PlanEntryActions()
        {
            // The one-shot latch of every state with entry actions is named up front, so no action can claim a name that
            // another generated rung already owns.
            var latches = _states
                .Where(state => StateEffects(state.Definition.EntryActions).Count > 0)
                .ToDictionary(state => state, state => $"{state.Flag}{EntryLatchSuffix}");
            var latchNames = latches.Values.ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (var state in _states)
            {
                var declared = StateEffects(state.Definition.EntryActions);
                if (declared.Count == 0) continue;

                var latch = latches[state];
                if (knownVariables is not null && FindKnown(latch) is { } clash)
                {
                    _diagnostics.Add(Error(StateMachineDiagnosticCodes.InvalidVariableName,
                        $"The generated entry latch '{latch}' of state '{state.Name}' collides with the declared variable of type " +
                        $"'{clash.DataType}'; the {declared.Count} entry action(s) of that state are not generated."));
                    continue;
                }

                if (_states.Any(candidate => string.Equals(candidate.Flag, latch, StringComparison.OrdinalIgnoreCase))
                    || _activeOutputs.Any(output => string.Equals(output.Variable, latch, StringComparison.OrdinalIgnoreCase)))
                {
                    _diagnostics.Add(Error(StateMachineDiagnosticCodes.InvalidVariableName,
                        $"The generated entry latch '{latch}' of state '{state.Name}' collides with a generated state flag or an active " +
                        "output; the entry actions of that state are not generated. Rename the state or the tag."));
                    continue;
                }

                var info = new EntryActionInfo(state, latch);
                for (var index = 0; index < declared.Count; index++)
                {
                    var text = declared[index]?.Trim();
                    if (string.IsNullOrEmpty(text))
                    {
                        _diagnostics.Add(Error(StateMachineDiagnosticCodes.InvalidEntryAction,
                            $"State '{state.Name}' declares an empty entry action (#{index + 1}); the action is not generated."));
                        continue;
                    }

                    if (!TryBuildEntryAction(state, index, text, latch, latchNames, out var action)) continue;

                    if (info.Actions.FirstOrDefault(earlier =>
                            string.Equals(earlier.Target, action!.Target, StringComparison.OrdinalIgnoreCase)) is { } duplicate)
                    {
                        _diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Warning,
                            StateMachineDiagnosticCodes.EntryActionOverwritten,
                            $"Entry action '{text}' of state '{state.Name}' writes '{action!.Target}', which its earlier entry action " +
                            $"'{duplicate.Text}' already writes; both run on the same scan and the later declaration wins.",
                            RequirementId: FirstRequirement(state.Definition.Id)));
                    }

                    info.Actions.Add(action!);
                }

                if (info.Actions.Count > 0) _entryActions.Add(info);
            }
        }
        /// <summary>
        /// Parses one <c>Target := Source</c> entry action into its ladder terminal: a MOVE for a variable or literal source,
        /// a SET/RESET coil for <c>true</c>/<c>false</c>. Returns false (after reporting an Error) when the action cannot be
        /// honoured, so an unusable declaration is never dropped silently.
        /// </summary>
        private bool TryBuildEntryAction(
            StateInfo state,
            int index,
            string text,
            string latch,
            IReadOnlySet<string> latchNames,
            out PlannedEntryAction? action)
        {
            action = null;
            var match = EntryActionPattern.Match(text);
            if (!match.Success)
            {
                _diagnostics.Add(Error(StateMachineDiagnosticCodes.InvalidEntryAction,
                    $"Entry action '{text}' of state '{state.Name}' is not of the form 'Target := Source'; the action is not " +
                    "generated. Supported forms: 'Tag := TagOrLiteral' and 'Tag := TRUE|FALSE'."));
                return false;
            }

            var target = match.Groups["target"].Value.Trim();
            var source = match.Groups["source"].Value.Trim();

            if (target.Contains('.'))
            {
                _diagnostics.Add(Error(StateMachineDiagnosticCodes.InvalidEntryAction,
                    $"Entry action '{text}' of state '{state.Name}' writes the instance member '{target}'; the state generator writes " +
                    "plain tags only, so the action is not generated."));
                return false;
            }

            // Conflict checks run on the raw target, before the variable table is consulted: a generated flag or latch is not
            // a declared project variable, and "the latch and the action write the same bit" is the honest reason to reject it.
            if (_states.Any(candidate => string.Equals(candidate.Flag, target, StringComparison.OrdinalIgnoreCase))
                || latchNames.Contains(target)
                || string.Equals(target, latch, StringComparison.OrdinalIgnoreCase))
            {
                _diagnostics.Add(Error(StateMachineDiagnosticCodes.ConflictingStateWriter,
                    $"Entry action '{text}' of state '{state.Name}' writes '{target}', which is a generated state flag or entry latch; " +
                    "the latch and the action would write the same bit. The action is not generated."));
                return false;
            }

            if (FindActiveOutput(target) is { } shared)
            {
                _diagnostics.Add(Error(StateMachineDiagnosticCodes.ConflictingStateWriter,
                    $"Entry action '{text}' of state '{state.Name}' writes '{shared.Variable}', which a state of this machine also " +
                    "declares as an active output; the output coil rewrites that tag every scan, so the entry value could never " +
                    "persist. Move the write out of the entry action or drop the active output."));
                return false;
            }

            VariableDefinition? targetVariable = null;
            if (knownVariables is not null)
            {
                targetVariable = FindKnown(target);
                if (targetVariable is null)
                {
                    _diagnostics.Add(Error(StateMachineDiagnosticCodes.InvalidEntryAction,
                        $"Entry action '{text}' of state '{state.Name}' writes '{target}', which the variable table does not declare; " +
                        "the action is not generated."));
                    return false;
                }

                if (!VariableTypeRules.IsWritable(targetVariable.Kind))
                {
                    _diagnostics.Add(Error(StateMachineDiagnosticCodes.InvalidEntryAction,
                        $"Entry action '{text}' of state '{state.Name}' writes '{targetVariable.Name}', which is " +
                        $"Kind={targetVariable.Kind} and cannot be written by the program; the action is not generated."));
                    return false;
                }

                target = targetVariable.Name;
            }

            var classified = ClassifySource(source);
            if (classified.Kind == EntrySourceKind.Unsupported)
            {
                _diagnostics.Add(Error(StateMachineDiagnosticCodes.InvalidEntryAction,
                    $"Entry action '{text}' of state '{state.Name}' uses the source expression '{source}'; only a single literal or " +
                    "variable reference is supported (no operators, calls or comparisons), so the action is not generated."));
                return false;
            }

            VariableDefinition? sourceVariable = null;
            if (classified.Kind == EntrySourceKind.Identifier && knownVariables is not null)
            {
                sourceVariable = FindKnown(classified.Root!);
                if (sourceVariable is null)
                {
                    _diagnostics.Add(Error(StateMachineDiagnosticCodes.InvalidEntryAction,
                        $"Entry action '{text}' of state '{state.Name}' reads '{classified.Root}', which the variable table does not " +
                        "declare; the action is not generated."));
                    return false;
                }
            }

            if (targetVariable is not null
                && ExplainTypeMismatch(state, text, targetVariable, source, classified, sourceVariable) is { } problem)
            {
                _diagnostics.Add(Error(StateMachineDiagnosticCodes.InvalidEntryAction, problem));
                return false;
            }

            var requirements = CombineRequirements(machine.SourceRequirementIds, targetVariable?.SourceRequirementIds);
            var comment = $"Entry action of '{state.Name}': {Truncate(text)}";
            LadderElement terminal;
            if (classified.Kind == EntrySourceKind.BooleanLiteral)
            {
                terminal = classified.BooleanValue
                    ? new SetCoil { Id = CoilId, Variable = target, Comment = comment, SourceRequirementIds = requirements }
                    : new ResetCoil { Id = CoilId, Variable = target, Comment = comment, SourceRequirementIds = requirements };
            }
            else
            {
                terminal = new Move
                {
                    Id = MoveId,
                    Source = source,
                    Target = target,
                    Comment = comment,
                    SourceRequirementIds = requirements
                };
            }

            if (options.EmitStateNumberMapping && _stateVariableUsable
                && string.Equals(target, machine.StateVariable, StringComparison.OrdinalIgnoreCase))
            {
                _diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Warning,
                    StateMachineDiagnosticCodes.EntryActionOverwritten,
                    $"Entry action '{text}' of state '{state.Name}' writes '{target}', which the enabled state number mapping also " +
                    "writes on every scan while the state is active; only the entry itself observes the assigned value.",
                    RequirementId: FirstRequirement(state.Definition.Id)));
            }

            action = new PlannedEntryAction(state, index, text, terminal);
            return true;
        }
        private void EmitEntryActionNetworks()
        {
            foreach (var info in _entryActions)
            {
                var state = info.State;
                // The latch holds the flag value of the previous scan, so the gate conducts on exactly one scan per entry.
                var condition = LadderConditionSimplify.And(
                    FlagContact(state),
                    new NotCondition(new ContactCondition(info.MemoryVariable, ContactForm.NormallyOpen)));

                foreach (var action in info.Actions)
                {
                    var network = BuildNetwork($"NET_EA_{state.Number:000}_{action.Index + 1:000}",
                        $"ENTRY ACTION {state.Name}",
                        $"'{state.Name}' was entered in this scan: its flag is TRUE while '{info.MemoryVariable}' still holds the " +
                        $"previous scan. Runs '{Truncate(action.Text)}' once per entry (the first scan of the initial state included) " +
                        $"and never again while the state stays active. Condition: {Describe(condition)}",
                        condition, action.Terminal);
                    if (network is not null) _networks.Add(network);
                }
            }
        }

        private void EmitEntryLatchNetworks()
        {
            foreach (var info in _entryActions)
            {
                var state = info.State;
                var coil = new OutputCoil
                {
                    Id = CoilId,
                    Variable = info.MemoryVariable,
                    Comment = $"Previous-scan value of '{state.Flag}'",
                    SourceRequirementIds = machine.SourceRequirementIds
                };

                var network = BuildNetwork($"NET_PREV_{state.Number:000}", $"LATCH {state.Name}",
                    $"Remember that '{state.Name}' is active. Emitted after the reset section, so '{info.MemoryVariable}' mirrors the " +
                    "flag that is still active at the end of this scan and the entry-action section of the next scan compares against it.",
                    FlagContact(state), coil);
                if (network is not null) _networks.Add(network);
            }
        }

        private void EmitActiveOutputNetworks()
        {
            for (var index = 0; index < _activeOutputs.Count; index++)
            {
                var output = _activeOutputs[index];
                // One ordinary coil per distinct tag, fed by the OR of every declaring flag: no second rung writes the same tag,
                // so the last-wins order of a scan-based PLC cannot clobber a shared output.
                var condition = LadderConditionSimplify.Or(output.States.Select(FlagContact).ToList());
                var coil = new OutputCoil
                {
                    Id = CoilId,
                    Variable = output.Variable,
                    Comment = $"Active output '{output.Variable}' of {string.Join(", ", output.States.Select(s => $"'{s.Name}'"))}",
                    SourceRequirementIds = output.RequirementIds
                };

                var owners = string.Join(" or ", output.States.Select(state => $"'{state.Name}'"));
                var network = BuildNetwork($"NET_OUT_{index + 1:000}", $"OUTPUT {output.Variable}",
                    $"'{output.Variable}' is TRUE while {owners} is active and FALSE while none of them is; exactly one ordinary coil " +
                    $"writes the tag. Condition: {Describe(condition)}",
                    condition, coil);
                if (network is not null) _networks.Add(network);
            }
        }

        private ActiveOutputInfo? FindActiveOutput(string variable)
            => _activeOutputs.FirstOrDefault(output => string.Equals(output.Variable, variable, StringComparison.OrdinalIgnoreCase));

        private IReadOnlyList<string> ActiveOutputRequirements(VariableDefinition? declared)
            => CombineRequirements(machine.SourceRequirementIds, declared?.SourceRequirementIds);

        private static IReadOnlyList<string> CombineRequirements(params IReadOnlyList<string>?[] sources)
        {
            var ids = new List<string>();
            foreach (var source in sources)
            {
                if (source is null) continue;
                foreach (var id in source)
                    if (!ids.Contains(id, StringComparer.Ordinal)) ids.Add(id);
            }

            return ids;
        }

        private static bool IsPlainIdentifier(string text)
            => !text.Contains('.') && LadderConditionGraph.IsIdentifier(text);

        private enum EntrySourceKind { BooleanLiteral, NumericLiteral, StringLiteral, TimeLiteral, Identifier, Unsupported }

        private enum TypeFamily { Unknown, Boolean, Numeric, Text, Time }

        private readonly record struct EntrySource(EntrySourceKind Kind, bool BooleanValue = false, string? Root = null);

        /// <summary>
        /// Classifies an entry-action source: boolean, numeric, text and TIME literals, or a single (possibly dotted) variable
        /// reference. Anything else is <see cref="EntrySourceKind.Unsupported"/>; no operator is guessed at.
        /// </summary>
        private static EntrySource ClassifySource(string text)
        {
            var value = text.Trim();
            if (value.Length == 0) return new EntrySource(EntrySourceKind.Unsupported);
            if (value.Equals("true", StringComparison.OrdinalIgnoreCase)) return new EntrySource(EntrySourceKind.BooleanLiteral, true);
            if (value.Equals("false", StringComparison.OrdinalIgnoreCase)) return new EntrySource(EntrySourceKind.BooleanLiteral, false);
            if (IsNumericLiteral(value)) return new EntrySource(EntrySourceKind.NumericLiteral);
            if (value.Length >= 2 && value[0] == '\'' && value[^1] == '\'') return new EntrySource(EntrySourceKind.StringLiteral);
            if (IsTimeLiteral(value)) return new EntrySource(EntrySourceKind.TimeLiteral);
            if (LadderConditionGraph.IsIdentifier(value))
            {
                var dot = value.IndexOf('.');
                return new EntrySource(EntrySourceKind.Identifier, Root: (dot < 0 ? value : value[..dot]).Trim());
            }

            return new EntrySource(EntrySourceKind.Unsupported);
        }

        private static bool IsNumericLiteral(string value)
        {
            var digits = value.StartsWith('-') || value.StartsWith('+') ? value[1..] : value;
            if (digits.Length == 0) return false;
            var seenDot = false;
            foreach (var ch in digits)
            {
                if (ch == '.')
                {
                    if (seenDot) return false;
                    seenDot = true;
                    continue;
                }

                if (ch < '0' || ch > '9') return false;
            }

            return digits[0] != '.' && digits[^1] != '.';
        }

        private static bool IsTimeLiteral(string value)
        {
            var hash = value.IndexOf('#');
            return hash > 0 && char.ToUpperInvariant(value[0]) is 'T' or 'D';
        }

        private static TypeFamily TypeFamilyOf(string? dataType)
        {
            if (string.IsNullOrWhiteSpace(dataType)) return TypeFamily.Unknown;
            if (VariableTypeRules.IsBoolean(dataType)) return TypeFamily.Boolean;
            if (VariableTypeRules.IsInteger(dataType)) return TypeFamily.Numeric;
            var name = dataType.Trim();
            if (name.Equals("REAL", StringComparison.OrdinalIgnoreCase) || name.Equals("LREAL", StringComparison.OrdinalIgnoreCase))
                return TypeFamily.Numeric;
            if (name.Equals("STRING", StringComparison.OrdinalIgnoreCase) || name.Equals("WSTRING", StringComparison.OrdinalIgnoreCase))
                return TypeFamily.Text;
            if (name.Equals("TIME", StringComparison.OrdinalIgnoreCase) || name.Equals("LTIME", StringComparison.OrdinalIgnoreCase))
                return TypeFamily.Time;
            return TypeFamily.Unknown;
        }

        /// <summary>
        /// Type check against the declared variable table: BOOL stays with BOOL, numbers with numbers, text with text and TIME
        /// with TIME. Unknown types (custom block or instance types) are not judged, so no rule is invented.
        /// </summary>
        private static string? ExplainTypeMismatch(
            StateInfo state,
            string text,
            VariableDefinition target,
            string source,
            EntrySource classified,
            VariableDefinition? sourceVariable)
        {
            var targetFamily = TypeFamilyOf(target.DataType);
            var sourceFamily = classified.Kind switch
            {
                EntrySourceKind.BooleanLiteral => TypeFamily.Boolean,
                EntrySourceKind.NumericLiteral => TypeFamily.Numeric,
                EntrySourceKind.StringLiteral => TypeFamily.Text,
                EntrySourceKind.TimeLiteral => TypeFamily.Time,
                _ => sourceVariable is null ? TypeFamily.Unknown : TypeFamilyOf(sourceVariable.DataType)
            };

            if (targetFamily == TypeFamily.Unknown || sourceFamily == TypeFamily.Unknown || targetFamily == sourceFamily) return null;

            return $"Entry action '{text}' of state '{state.Name}' writes '{target.Name}' ({target.DataType}) from '{source}', which is " +
                   $"{DescribeFamily(sourceFamily)}; the types do not match, so the action is not generated.";
        }

        private static string DescribeFamily(TypeFamily family) => family switch
        {
            TypeFamily.Boolean => "BOOL",
            TypeFamily.Numeric => "a numeric value",
            TypeFamily.Text => "text",
            TypeFamily.Time => "a TIME value",
            _ => "an unknown type"
        };

        private void EmitStateNumberNetworks()
        {
            if (!_stateVariableUsable)
            {
                _diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Error, StateMachineDiagnosticCodes.InvalidVariableName,
                    $"State number mapping is disabled because '{machine.StateVariable}' is not a usable IEC identifier."));
                return;
            }

            foreach (var state in _states)
            {
                var move = new Move
                {
                    Id = MoveId,
                    Source = state.Number.ToString(CultureInfo.InvariantCulture),
                    Target = machine.StateVariable,
                    Comment = $"Active state number of '{state.Name}'",
                    SourceRequirementIds = machine.SourceRequirementIds
                };

                var network = BuildNetwork($"NET_NUM_{state.Number:000}", $"NUMBER {state.Name}",
                    $"While '{state.Name}' is active, {machine.StateVariable} := {state.Number}.",
                    FlagContact(state), move);
                if (network is not null) _networks.Add(network);
            }
        }

        private void EmitVariables()
        {
            foreach (var state in _states)
            {
                _variables.Add(new VariableDefinition
                {
                    Name = state.Flag,
                    DataType = "BOOL",
                    Kind = VariableKind.Internal,
                    InitialValue = ReferenceEquals(state, _initialState) ? "true" : null,
                    Comment = $"State '{state.Name}' (#{state.Number}) of state machine '{machine.Id}'.",
                    SourceRequirementIds = machine.SourceRequirementIds
                });
            }

            // One BOOL latch per state with entry actions: the previous-scan value of its flag, so the entry-action gate
            // conducts exactly once per entry. It starts FALSE (no initialValue), which is why the first scan of the
            // initial state still counts as an entry.
            foreach (var info in _entryActions)
            {
                _variables.Add(new VariableDefinition
                {
                    Name = info.MemoryVariable,
                    DataType = "BOOL",
                    Kind = VariableKind.Internal,
                    InitialValue = null,
                    Comment = $"Previous-scan value of the flag of state '{info.State.Name}' (#{info.State.Number}) of state " +
                              $"machine '{machine.Id}'; makes its entry actions run once per entry.",
                    SourceRequirementIds = machine.SourceRequirementIds
                });
            }

            if (options.EmitStateNumberMapping && _stateVariableUsable && _initialState is not null && FindKnown(machine.StateVariable!) is null)
            {
                _variables.Add(new VariableDefinition
                {
                    Name = machine.StateVariable,
                    DataType = "INT",
                    Kind = VariableKind.Internal,
                    InitialValue = _initialState.Number.ToString(CultureInfo.InvariantCulture),
                    Comment = $"Active state number of state machine '{machine.Id}'.",
                    SourceRequirementIds = machine.SourceRequirementIds
                });
            }
        }

        private LadderNetwork? BuildNetwork(string networkId, string title, string? comment, LadderCondition condition, LadderElement terminal)
        {
            var terminalVariable = terminal is Move move ? move.Target : terminal.Variable ?? string.Empty;

            if (condition is ConstCondition { Value: true })
                _diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Warning, StateMachineDiagnosticCodes.ConstantCondition,
                    $"Network '{networkId}' of '{terminalVariable}' is always energized: its condition is constant TRUE.",
                    networkId, terminal.Id));

            var builder = new LadderConditionGraphBuilder();
            var wired = builder.Wire(LadderNetwork.LeftRailId, condition, terminal.Id);

            // Copy the emitter diagnostics first: they must survive even when the network is skipped.
            foreach (var diagnostic in builder.Diagnostics)
                _diagnostics.Add(diagnostic with { NetworkId = networkId, ElementId = terminal.Id });

            if (!wired)
            {
                _diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Warning, StateMachineDiagnosticCodes.ConstantCondition,
                    $"Network '{networkId}' was not generated: the condition of '{terminalVariable}' is constant FALSE.",
                    networkId, terminal.Id));
                return null;
            }

            var elements = new List<LadderElement> { PowerRailLeft.Create() };
            elements.AddRange(builder.Elements);
            elements.Add(terminal);
            elements.Add(PowerRailRight.Create());

            return new LadderNetwork(networkId, title, comment, elements, builder.Connections, terminal.SourceRequirementIds);
        }

        private IReadOnlyList<string> Requirements(IEnumerable<TransitionInfo> transitions)
        {
            var ids = new List<string>();
            void Add(IEnumerable<string> source)
            {
                foreach (var id in source)
                    if (!ids.Contains(id, StringComparer.Ordinal)) ids.Add(id);
            }

            Add(machine.SourceRequirementIds);
            foreach (var transition in transitions) Add(transition.Definition.SourceRequirementIds);
            return ids;
        }

        private static LadderCondition FlagContact(StateInfo state)
            => new ContactCondition(state.Flag, ContactForm.NormallyOpen);

        private static string Describe(LadderCondition condition) => Truncate(LadderConditionText.ToText(condition));

        private static string Truncate(string text)
            => text.Length <= MaxCommentLength ? text : text[..MaxCommentLength] + " …";

        private LadderDiagnostic Error(string code, string message)
            => new(DiagnosticSeverity.Error, code, message);
    }
}
