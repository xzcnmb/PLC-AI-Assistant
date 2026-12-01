namespace PlcMcp.Engineering.Generators.StateMachine;

/// <summary>
/// Stable diagnostic codes emitted by the state machine generator family
/// (<see cref="StateMachineLadderGenerator"/>, <see cref="ConditionExpressionParser"/>,
/// <see cref="LadderConditionGraphBuilder"/>). Prefix <c>GEN-SM</c> = GENerator / State Machine.
/// The same table is documented in <c>docs/state-machine-ladder-generator.md</c>;
/// codes are part of the public contract and must never be renumbered.
/// </summary>
public static class StateMachineDiagnosticCodes
{
    /// <summary>Error: the state machine declares no states, so nothing can be generated.</summary>
    public const string NoStates = "GEN-SM-001";

    /// <summary>Error: a state id or state name is empty, duplicated, or collides after name sanitizing.</summary>
    public const string DuplicateState = "GEN-SM-002";

    /// <summary>Error: a transition references a from/to state that is not declared. The transition is ignored.</summary>
    public const string UnknownState = "GEN-SM-003";

    /// <summary>Error: the initial state is missing or not declared. Generation continues without a start value.</summary>
    public const string InvalidInitialState = "GEN-SM-004";

    /// <summary>Error: a transition condition expression could not be parsed. The transition is ignored.</summary>
    public const string ConditionParseFailed = "GEN-SM-005";

    /// <summary>Warning: a transition whose source and target are the same state is ignored (no ladder can express it).</summary>
    public const string SelfTransition = "GEN-SM-006";

    /// <summary>Warning: a condition references a variable that the supplied variable table does not declare.</summary>
    public const string UndeclaredVariable = "GEN-SM-007";

    /// <summary>Warning: a state has no incoming transition and is not the initial state, so it can never become active.</summary>
    public const string UnreachableState = "GEN-SM-008";

    /// <summary>Warning: a state has no outgoing transition (trap/dead end) while the machine has several states.</summary>
    public const string DeadEndState = "GEN-SM-009";

    /// <summary>Warning: a coil condition reduced to a constant, so no network was generated (FALSE) or the coil is always on (TRUE).</summary>
    public const string ConstantCondition = "GEN-SM-010";

    /// <summary>Warning: two transitions leave the same state with the same priority; the declaration order breaks the tie.</summary>
    public const string DuplicatePriority = "GEN-SM-011";

    /// <summary>Error: a negated edge contact (R_EDGE/F_EDGE) cannot be expressed in ladder IR; restructure the transitions.</summary>
    public const string NegatedEdgeContact = "GEN-SM-012";

    /// <summary>Error: a comparison carries an operator outside EQ/NE/GT/GE/LT/LE (defensive; the parser never produces it).</summary>
    public const string UnknownCompareOperator = "GEN-SM-013";

    /// <summary>Error: a generated or referenced variable name is not a valid IEC identifier or collides with the variable table.</summary>
    public const string InvalidVariableName = "GEN-SM-014";

    /// <summary>Error: the project does not contain the requested state machine.</summary>
    public const string UnknownStateMachine = "GEN-SM-015";

    /// <summary>
    /// Error: a <c>StateDefinition.ActiveOutputs</c> entry is not a plain IEC identifier, is not declared by the supplied
    /// variable table, is not BOOL, or is read-only. The offending entry is ignored and the program must be rejected.
    /// </summary>
    public const string InvalidActiveOutput = "GEN-SM-016";

    /// <summary>
    /// Error: a <c>StateDefinition.EntryActions</c> entry is not <c>Target := Source</c>, uses a source expression the
    /// generator cannot express (operators, calls, comparisons), or writes a target that is undeclared, read-only, an
    /// instance member or type-incompatible. The offending action is ignored and the program must be rejected.
    /// </summary>
    public const string InvalidEntryAction = "GEN-SM-017";

    /// <summary>
    /// Error: a state effect would share a variable with another generated writer of the same machine (a state flag or its
    /// entry latch, or an active output whose ordinary coil rewrites the tag every scan). The action/output is not generated.
    /// </summary>
    public const string ConflictingStateWriter = "GEN-SM-018";

    /// <summary>
    /// Warning: an entry action's value is overwritten by another writer of the same scan — a second entry action of the
    /// same state with the same target, or the enabled state-number mapping that rewrites the state variable every scan.
    /// </summary>
    public const string EntryActionOverwritten = "GEN-SM-019";
}
