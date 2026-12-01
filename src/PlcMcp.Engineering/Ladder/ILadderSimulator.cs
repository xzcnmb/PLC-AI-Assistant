using PlcMcp.Engineering.Projects;

namespace PlcMcp.Engineering.Ladder;

/// <summary>Result of one PLC scan.</summary>
public sealed record LadderScanResult(
    int ScanIndex,
    double ElapsedMs,
    IReadOnlyList<LadderDiagnostic> Diagnostics);

/// <summary>
/// Level-1 offline ladder interpreter: scan-based power flow over the IR graph.
/// <list type="bullet">
/// <item><see cref="StepScan"/> evaluates every network in order once, using the inputs set before the call and the previous scan's state for edge contacts.</item>
/// <item>Timers advance by <see cref="ScanCycleMs"/> per scan; counters count FALSE→TRUE edges of their In power.</item>
/// <item>Variables not written by any element are inputs (<see cref="Inputs"/>); <see cref="TrySetInput"/> writes them by name (composite names such as <c>T1.Q</c> are read-only).</item>
/// <item>Unknown/unsupported elements (FunctionBlockCall, VendorInstruction, unknown variables) are reported as diagnostics, never silently executed.</item>
/// </list>
/// </summary>
public interface ILadderSimulator
{
    LadderProgram Program { get; }
    int ScanCycleMs { get; }
    int ScanCount { get; }

    /// <summary>Variables that no element writes (candidates for <see cref="TrySetInput(string, string)"/>).</summary>
    IReadOnlyList<string> Inputs { get; }

    /// <summary>Variables written by coils, Move, Arithmetic or timer/counter instances.</summary>
    IReadOnlyList<string> Outputs { get; }

    bool TrySetInput(string variable, string valueText);
    bool TrySetInput(string variable, LadderValue value);

    LadderValue Read(string variable);

    /// <summary>Snapshot of every known variable (composite instance members included, for example <c>T1.Q</c>).</summary>
    IReadOnlyDictionary<string, LadderValue> Snapshot();

    LadderScanResult StepScan();

    /// <summary>Restores initial values (from the variable table) and clears scan count, edge memory and instance state.</summary>
    void Reset();
}

public interface ILadderSimulatorFactory
{
    /// <summary>Creates a simulator for <paramref name="program"/>. Variables missing from <paramref name="variables"/> are inferred from usage (BOOL for contacts/coils).</summary>
    ILadderSimulator Create(LadderProgram program, IReadOnlyList<VariableDefinition> variables, int scanCycleMs);
}
