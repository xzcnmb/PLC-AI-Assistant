namespace PlcMcp.Engineering.Ladder.Simulation;

/// <summary>
/// Stable machine-readable diagnostic codes produced by the Level-1 ladder simulator (<c>SIM-</c> family,
/// see <see cref="LadderDiagnostic"/>). Codes never change meaning; new findings get a new number.
/// </summary>
public static class LadderSimulationCodes
{
    /// <summary>A referenced variable is not in the project variable table and could not be inferred from usage. Error.</summary>
    public const string UnknownVariable = "SIM-001";

    /// <summary>Element kind (FunctionBlockCall, VendorInstruction, …) has no Level-1 simulation semantics. Error; the element is never executed.</summary>
    public const string UnsupportedElement = "SIM-002";

    /// <summary>A network threw while being evaluated; that network is skipped for the scan and the scan continues. Error.</summary>
    public const string NetworkEvaluationError = "SIM-003";

    /// <summary>Timer/counter preset is neither a valid literal nor a usable variable. Error; the block runs with preset 0.</summary>
    public const string InvalidPreset = "SIM-004";

    /// <summary>A write target is missing, unknown, or a function-block instance rather than a scalar. Error; the write is rejected.</summary>
    public const string WriteRejected = "SIM-005";

    /// <summary>Division or modulo by zero. Error; the target keeps its previous value.</summary>
    public const string DivisionByZero = "SIM-006";

    /// <summary>Operand or operator is malformed (missing variable name, unknown operator, unusable literal). Error.</summary>
    public const string InvalidOperand = "SIM-007";

    /// <summary>Two or more elements drive the same timer/counter instance; scan order decides the winner. Warning.</summary>
    public const string SharedInstance = "SIM-008";
}
