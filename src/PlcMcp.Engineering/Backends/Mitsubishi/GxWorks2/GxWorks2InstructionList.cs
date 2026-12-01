using System.Globalization;
using System.Text;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Models;
using PlcMcp.Engineering.Projects;

namespace PlcMcp.Engineering.Backends.Mitsubishi.GxWorks2;

/// <summary>One instruction list record. <see cref="Step"/> is a sequential logical row index, not the vendor step allocation.</summary>
public sealed record GxWorks2InstructionRow(int Step, string Instruction, string Operands, string? Comment)
{
    public IReadOnlyList<string> OperandTokens
        => string.IsNullOrEmpty(Operands) ? [] : Operands.Split(' ', StringSplitOptions.RemoveEmptyEntries);
}

public sealed record GxWorks2InstructionProgram(IReadOnlyList<GxWorks2InstructionRow> Rows, IReadOnlyList<LadderDiagnostic> Diagnostics)
{
    public bool HasErrors => Diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error);


}

/// <summary>
/// Lowers a vendor-neutral <see cref="LadderProgram"/> to a MELSEC instruction list (LD/AND/OR/OUT/SET/RST/TIM/CNT
/// family) and renders it as a CSV table.
/// <para>
/// <b>Honest scope.</b> No GX Works2 installation exists on this machine, so neither the CSV column set accepted by the
/// real list/instruction import, nor the file encoding, nor the vendor step allocation was verified. What this backend
/// does guarantee is that every emitted row is a real MELSEC basic/applied instruction built from a device address the
/// project declares, and that anything it cannot express is reported as an error instead of being emitted wrongly.
/// </para>
/// <para>
/// <b>Conversion rules</b> (each rung is reduced by <see cref="LadderConditionGraph"/> first):
/// </para>
/// <list type="bullet">
/// <item>Series contacts/compares become <c>LD</c> then <c>AND</c>; a parallel group of simple terms becomes
/// <c>LD a / OR b …</c>, and when that group is not the first term in the chain it is closed with <c>ANB</c>.</item>
/// <item>Contact forms map to the instruction suffix: NO → none, NC → <c>I</c>, rising edge → <c>P</c>, falling edge →
/// <c>F</c>; <see cref="Compare"/> becomes a comparison contact (<c>LD=</c>, <c>AND&gt;=</c>, …).</item>
/// <item><see cref="OutputCoil"/> → <c>OUT</c>, <see cref="SetCoil"/> → <c>SET</c>, <see cref="ResetCoil"/> →
/// <c>RST</c>, <see cref="NegatedCoil"/> → <c>INV</c> + <c>OUT</c> (INV inverts the accumulated result).</item>
/// <item><see cref="TimerOn"/> → <c>TIM Tn Kticks</c>; the TIME preset is converted with
/// <see cref="GxWorks2Options.TimerBaseMilliseconds"/> (100 ms default, CPU-range dependent and NOT verified).
/// <c>TOF</c>/<c>TP</c> have no direct MELSEC equivalent here and are rejected.</item>
/// <item><see cref="CounterUp"/> → <c>CNT Cn Kpv</c>; a declared <see cref="CounterUp.Reset"/> variable becomes a
/// separate <c>LD … / RST Cn</c> pair (reported by <c>BD-GXW2-014</c>). <c>CTD</c>/<c>CTUD</c> are rejected.</item>
/// <item><see cref="Move"/> → <c>MOV s d</c>, <see cref="Arithmetic"/> → <c>ADD/SUB/MUL/DIV</c>; <c>MOD</c> is
/// rejected. <see cref="FunctionBlockCall"/> is rejected (no FB type declaration is exported).</item>
/// <item><see cref="VendorInstruction"/> is passed through verbatim when it is tagged for Mitsubishi (operands are the
/// vendor expert's responsibility) and rejected for any other vendor.</item>
/// <item>Numeric literals become <c>K</c> constants; a constant-TRUE condition uses the always-ON relay
/// (<see cref="GxWorks2Options.AlwaysOnRelay"/>), a constant-FALSE rung emits nothing.</item>
/// <item><see cref="RungComment"/> has no instruction row; its text (like the network title/comment) is carried in the
/// CSV comment column of the first row of the network (<c>BD-GXW2-013</c>). That column is a PLCmcp sidecar field.</item>
/// </list>
/// </summary>
public static class GxWorks2InstructionList
{
    public const string ArtifactKind = "gxworks2-instruction-list-csv";
    public const string Checker = "plcmcp-gxworks2-instruction-readback";

    /// <summary>Instructions this backend itself emits, plus the stack helpers a reader may encounter.</summary>
    private static readonly HashSet<string> KnownInstructions = new(StringComparer.Ordinal)
    {
        "LD", "LDI", "LDP", "LDF", "AND", "ANI", "ANDP", "ANDF", "OR", "ORI", "ORP", "ORF",
        "ANB", "ORB", "MPS", "MRD", "MPP", "INV", "OUT", "SET", "RST", "TIM", "CNT",
        "MOV", "ADD", "SUB", "MUL", "DIV", "PLS", "PLF"
    };

    /// <summary>Comparison-contact operators, longest first so <c>&gt;=</c> is not read as <c>&gt;</c>.</summary>
    private static readonly string[] ComparisonOperators = ["<>", ">=", "<=", "=", ">", "<"];

    private static readonly Dictionary<string, string> CompareOperators = new(StringComparer.OrdinalIgnoreCase)
    {
        ["EQ"] = "=",
        ["NE"] = "<>",
        ["GT"] = ">",
        ["GE"] = ">=",
        ["LT"] = "<",
        ["LE"] = "<="
    };

    private static readonly Dictionary<string, string> ArithmeticInstructions = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ADD"] = "ADD",
        ["SUB"] = "SUB",
        ["MUL"] = "MUL",
        ["DIV"] = "DIV"
    };

    /// <summary>True for instruction mnemonics this backend emits or a reader of its output should understand.</summary>
    public static bool IsKnownInstruction(string? instruction)
    {
        if (string.IsNullOrWhiteSpace(instruction)) return false;
        var text = instruction.Trim().ToUpperInvariant();
        if (KnownInstructions.Contains(text)) return true;
        foreach (var prefix in new[] { "LD", "AND", "OR" })
        {
            if (!text.StartsWith(prefix, StringComparison.Ordinal)) continue;
            if (ComparisonOperators.Contains(text[prefix.Length..], StringComparer.Ordinal)) return true;
        }
        return false;
    }

    /// <summary>Lowers the whole program. Row steps are assigned sequentially in emission order.</summary>
    public static GxWorks2InstructionProgram Compile(LadderProgram program, EngineeringProject project, GxWorks2Options? options = null)
    {
        ArgumentNullException.ThrowIfNull(program);
        ArgumentNullException.ThrowIfNull(project);
        options ??= new GxWorks2Options();

        var diagnostics = new List<LadderDiagnostic>();
        var rows = new List<GxWorks2InstructionRow>();
        var map = GxWorks2DeviceMap.Build(project);

        if (!string.Equals(program.SchemaVersion, LadderIrSchema.Version, StringComparison.Ordinal))
            diagnostics.Add(GxWorks2Diagnostics.Warning(GxWorks2Diagnostics.SchemaVersionMismatch,
                $"IR schema version '{program.SchemaVersion}' differs from '{LadderIrSchema.Version}'; lowered anyway."));

        foreach (var network in program.Networks)
            CompileNetwork(network, map, options, rows, diagnostics);

        for (var index = 0; index < rows.Count; index++)
            rows[index] = rows[index] with { Step = options.FirstStep + index };

        return new GxWorks2InstructionProgram(rows, diagnostics);
    }

    public static string ToCsv(GxWorks2InstructionProgram program, GxWorks2Options? options = null)
    {
        ArgumentNullException.ThrowIfNull(program);
        options ??= new GxWorks2Options();

        var builder = new StringBuilder();
        if (options.IncludeHeaderRow)
            builder.Append(GxWorks2Csv.FormatRow(options.InstructionColumns, options.Delimiter)).Append('\n');
        foreach (var row in program.Rows)
            builder.Append(GxWorks2Csv.FormatRow(Fields(row, options), options.Delimiter)).Append('\n');
        return builder.ToString();
    }

    /// <summary>Reads an instruction list CSV back. Structural problems are reported, never silently dropped.</summary>
    public static IReadOnlyList<GxWorks2InstructionRow> Read(
        string csv, GxWorks2Options? options, out IReadOnlyList<LadderDiagnostic> diagnostics)
    {
        ArgumentNullException.ThrowIfNull(csv);
        options ??= new GxWorks2Options();
        var found = new List<LadderDiagnostic>();
        var rows = new List<GxWorks2InstructionRow>();
        IReadOnlyList<IReadOnlyList<string>> parsed;
        try
        {
            parsed = GxWorks2Csv.Parse(csv, options.Delimiter);
        }
        catch (FormatException ex)
        {
            found.Add(GxWorks2Diagnostics.Error(GxWorks2Diagnostics.FormatCheckFailed, $"Instruction CSV is not parseable: {ex.Message}"));
            diagnostics = found;
            return rows;
        }

        var expected = options.InstructionColumnCount;
        var index = 0;
        if (parsed.Count > 0 && string.Equals(parsed[0][0].Trim(), "Step", StringComparison.OrdinalIgnoreCase))
        {
            if (parsed[0].Count != expected)
                found.Add(GxWorks2Diagnostics.Error(GxWorks2Diagnostics.FormatCheckFailed,
                    $"Instruction header has {parsed[0].Count} column(s), expected {expected} ({string.Join(", ", options.InstructionColumns)})."));
            index = 1;
        }
        else if (options.IncludeHeaderRow)
        {
            found.Add(GxWorks2Diagnostics.Error(GxWorks2Diagnostics.FormatCheckFailed,
                $"Instruction CSV is missing the header row '{string.Join(", ", options.InstructionColumns)}' the backend writes."));
        }

        for (; index < parsed.Count; index++)
        {
            var fields = parsed[index];
            if (fields.Count != expected)
            {
                found.Add(GxWorks2Diagnostics.Error(GxWorks2Diagnostics.FormatCheckFailed,
                    $"Instruction row {index + 1} has {fields.Count} column(s), expected {expected}."));
                continue;
            }
            // Step order is re-checked by CheckFormat; here the raw text is preserved through a best-effort parse.
            _ = int.TryParse(fields[0].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var step);
            var comment = options.IncludeCommentColumn ? fields[3] : null;
            rows.Add(new GxWorks2InstructionRow(step, fields[1], fields[2], string.IsNullOrEmpty(comment) ? null : comment));
        }

        diagnostics = found;
        return rows;
    }

    /// <summary>
    /// Re-parses the emitted instruction CSV with PLCmcp's own reader (schema, column count, step monotonicity, operand
    /// count, known mnemonics). This is <see cref="VerificationEvidence.FormatChecked"/> — NOT a GX Works2 import.
    /// </summary>
    public static FormatCheckResult CheckFormat(string csv, GxWorks2Options? options = null)
    {
        ArgumentNullException.ThrowIfNull(csv);
        options ??= new GxWorks2Options();
        var rows = Read(csv, options, out var diagnostics);
        var issues = new List<LadderDiagnostic>(diagnostics);

        for (var index = 0; index < rows.Count; index++)
        {
            var row = rows[index];
            if (string.IsNullOrWhiteSpace(row.Instruction))
                issues.Add(GxWorks2Diagnostics.Error(GxWorks2Diagnostics.FormatCheckFailed,
                    $"Instruction row {index + 1} has no mnemonic."));
            else if (!IsKnownInstruction(row.Instruction))
                issues.Add(GxWorks2Diagnostics.Warning(GxWorks2Diagnostics.FormatCheckFailed,
                    $"Instruction row {index + 1} uses the mnemonic '{row.Instruction}', which is outside the set this backend emits "
                    + "(expected for pass-through vendor instructions)."));

            if (row.OperandTokens.Count > 3)
                issues.Add(GxWorks2Diagnostics.Error(GxWorks2Diagnostics.FormatCheckFailed,
                    $"Instruction row {index + 1} has {row.OperandTokens.Count} operand(s); this backend never emits more than 3."));

            if (index > 0 && row.Step != rows[index - 1].Step + 1)
                issues.Add(GxWorks2Diagnostics.Error(GxWorks2Diagnostics.FormatCheckFailed,
                    $"Instruction row {index + 1} has step {row.Step}; expected {rows[index - 1].Step + 1} (steps must increase by one)."));
        }

        var passed = issues.All(d => d.Severity != DiagnosticSeverity.Error);
        var summary = passed
            ? $"Instruction CSV re-read: {rows.Count} row(s), columns '{string.Join(", ", options.InstructionColumns)}', monotonic steps, "
              + "≤3 operands per row. PLCmcp readback only — GX Works2 import/compile NOT verified."
            : $"Instruction CSV re-read FAILED: {issues.Count(d => d.Severity == DiagnosticSeverity.Error)} error(s) in {rows.Count} readable row(s).";
        return new FormatCheckResult(passed, Checker, issues, summary);
    }

    // ---- lowering ------------------------------------------------------------------------------------------------

    private static void CompileNetwork(
        LadderNetwork network,
        GxWorks2DeviceMap map,
        GxWorks2Options options,
        List<GxWorks2InstructionRow> rows,
        List<LadderDiagnostic> diagnostics)
    {
        var reductions = LadderConditionGraph.ReduceAll(network);
        if (reductions.Count == 0)
        {
            diagnostics.Add(GxWorks2Diagnostics.Info(GxWorks2Diagnostics.NoTerminal,
                $"Network '{network.Id}' has no terminal element (coil or block); nothing emitted.", network.Id));
            return;
        }

        var comment = NetworkComment(network, diagnostics);
        var commentAttached = false;

        foreach (var (terminal, reduction) in reductions)
        {
            diagnostics.AddRange(reduction.Diagnostics);
            if (reduction.Diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error)) continue;

            var rung = new List<GxWorks2InstructionRow>();
            if (!EmitCondition(reduction.Condition, network, terminal, map, options, rung, diagnostics)) continue;
            if (!EmitTerminal(terminal, network, map, options, rung, diagnostics)) continue;

            if (!commentAttached && comment.Length > 0 && rung.Count > 0)
            {
                rung[0] = rung[0] with { Comment = comment };
                commentAttached = true;
            }
            rows.AddRange(rung);
        }
    }

    private static bool EmitCondition(
        LadderCondition condition,
        LadderNetwork network,
        LadderElement terminal,
        GxWorks2DeviceMap map,
        GxWorks2Options options,
        List<GxWorks2InstructionRow> rung,
        List<LadderDiagnostic> diagnostics)
    {
        IReadOnlyList<LadderCondition> terms = condition is AndCondition conjunction ? conjunction.Terms : [condition];
        var first = true;

        foreach (var raw in terms)
        {
            if (raw is ConstCondition constant)
            {
                if (!constant.Value)
                {
                    diagnostics.Add(GxWorks2Diagnostics.Info(GxWorks2Diagnostics.ConstantFalseRung,
                        $"The condition feeding '{terminal.Id}' is constant FALSE; the rung emits nothing.", network.Id, terminal.Id));
                    return false;
                }
                continue; // constant TRUE contributes no term
            }

            if (raw is OrCondition disjunction && disjunction.Alternatives.Count > 1)
            {
                var alternatives = new List<SimpleTerm>();
                foreach (var alternative in disjunction.Alternatives)
                {
                    if (!TrySimpleTerm(alternative, network, terminal, map, out var simple, diagnostics)) return false;
                    alternatives.Add(simple);
                }

                for (var index = 0; index < alternatives.Count; index++)
                {
                    var instruction = InstructionFor(index == 0 ? "LD" : "OR", alternatives[index].Suffix);
                    rung.Add(Row(instruction, alternatives[index].Operands));
                }
                if (!first) rung.Add(Row("ANB", string.Empty));
                first = false;
                continue;
            }

            if (!TrySimpleTerm(raw, network, terminal, map, out var term, diagnostics)) return false;
            rung.Add(Row(InstructionFor(first ? "LD" : "AND", term.Suffix), term.Operands));
            first = false;
        }

        if (first)
        {
            rung.Add(Row("LD", options.AlwaysOnRelay));
            diagnostics.Add(GxWorks2Diagnostics.Info(GxWorks2Diagnostics.AlwaysOnRelay,
                $"The condition feeding '{terminal.Id}' is constant TRUE; emitted 'LD {options.AlwaysOnRelay}' (always-ON relay).",
                network.Id, terminal.Id));
        }
        return true;
    }

    /// <summary>A condition term expressible as one instruction: <c>Suffix</c> extends LD/AND/OR, <c>Operands</c> is the operand text.</summary>
    private readonly record struct SimpleTerm(string Suffix, string Operands);

    private static bool TrySimpleTerm(
        LadderCondition condition,
        LadderNetwork network,
        LadderElement terminal,
        GxWorks2DeviceMap map,
        out SimpleTerm term,
        List<LadderDiagnostic> diagnostics)
    {
        term = default;
        switch (condition)
        {
            case ContactCondition contact:
            {
                if (!map.TryResolve(contact.Variable, out var device, out var problem))
                {
                    diagnostics.Add(GxWorks2Diagnostics.Error(GxWorks2Diagnostics.UnresolvedOperand,
                        $"Contact '{terminal.Id}' in network '{network.Id}' cannot address a device: {problem}.", network.Id, terminal.Id));
                    return false;
                }
                var suffix = contact.Form switch
                {
                    ContactForm.NormallyOpen => string.Empty,
                    ContactForm.NormallyClosed => "I",
                    ContactForm.RisingEdge => "P",
                    ContactForm.FallingEdge => "F",
                    _ => string.Empty
                };
                term = new SimpleTerm(suffix, device);
                return true;
            }

            case CompareCondition compare:
            {
                if (!CompareOperators.TryGetValue(compare.Operator ?? string.Empty, out var mnemonic))
                {
                    diagnostics.Add(GxWorks2Diagnostics.Error(GxWorks2Diagnostics.UnsupportedCondition,
                        $"Comparison operator '{compare.Operator}' has no MELSEC comparison contact; element '{terminal.Id}' skipped.",
                        network.Id, terminal.Id));
                    return false;
                }
                return TryCompareTerm(mnemonic, compare.OperandA, compare.OperandB, network, terminal, map, diagnostics, out term);
            }

            case NotCondition { Inner: ContactCondition inner }:
            {
                var suffix = inner.Form switch
                {
                    ContactForm.NormallyOpen => "I",
                    ContactForm.NormallyClosed => string.Empty,
                    _ => null
                };
                if (suffix is null)
                {
                    diagnostics.Add(GxWorks2Diagnostics.Error(GxWorks2Diagnostics.UnsupportedCondition,
                        $"A negated edge contact feeding '{terminal.Id}' has no MELSEC form; rung skipped.", network.Id, terminal.Id));
                    return false;
                }
                if (!map.TryResolve(inner.Variable, out var device, out var problem))
                {
                    diagnostics.Add(GxWorks2Diagnostics.Error(GxWorks2Diagnostics.UnresolvedOperand,
                        $"Contact '{terminal.Id}' in network '{network.Id}' cannot address a device: {problem}.", network.Id, terminal.Id));
                    return false;
                }
                term = new SimpleTerm(suffix, device);
                return true;
            }

            case NotCondition { Inner: CompareCondition inner }:
            {
                if (!CompareOperators.TryGetValue(inner.Operator ?? string.Empty, out var mnemonic))
                {
                    diagnostics.Add(GxWorks2Diagnostics.Error(GxWorks2Diagnostics.UnsupportedCondition,
                        $"Comparison operator '{inner.Operator}' has no MELSEC comparison contact; element '{terminal.Id}' skipped.",
                        network.Id, terminal.Id));
                    return false;
                }
                var inverted = InvertOperator(mnemonic);
                return TryCompareTerm(inverted, inner.OperandA, inner.OperandB, network, terminal, map, diagnostics, out term);
            }

            case NotCondition { Inner: NotCondition inner }:
                return TrySimpleTerm(inner.Inner, network, terminal, map, out term, diagnostics);

            default:
                diagnostics.Add(GxWorks2Diagnostics.Error(GxWorks2Diagnostics.UnsupportedCondition,
                    $"Condition '{LadderConditionText.ToText(condition)}' feeding '{terminal.Id}' is not expressible as an "
                    + "LD/AND/OR series chain in this backend; the rung is skipped rather than emitted wrongly.",
                    network.Id, terminal.Id));
                return false;
        }
    }

    private static bool TryCompareTerm(
        string mnemonic,
        string? operandA,
        string? operandB,
        LadderNetwork network,
        LadderElement terminal,
        GxWorks2DeviceMap map,
        List<LadderDiagnostic> diagnostics,
        out SimpleTerm term)
    {
        term = default;
        if (!map.TryResolveOperand(operandA, out var left, out var leftProblem))
        {
            diagnostics.Add(Annotate(leftProblem, network, terminal));
            return false;
        }
        if (!map.TryResolveOperand(operandB, out var right, out var rightProblem))
        {
            diagnostics.Add(Annotate(rightProblem, network, terminal));
            return false;
        }
        term = new SimpleTerm(mnemonic, $"{left} {right}");
        return true;
    }

    private static LadderDiagnostic Annotate(LadderDiagnostic? diagnostic, LadderNetwork network, LadderElement terminal)
        => diagnostic is null
            ? GxWorks2Diagnostics.Error(GxWorks2Diagnostics.UnresolvedOperand,
                $"A comparison operand of '{terminal.Id}' could not be resolved.", network.Id, terminal.Id)
            : diagnostic with { NetworkId = network.Id, ElementId = terminal.Id };

    private static bool EmitTerminal(
        LadderElement terminal,
        LadderNetwork network,
        GxWorks2DeviceMap map,
        GxWorks2Options options,
        List<GxWorks2InstructionRow> rung,
        List<LadderDiagnostic> diagnostics)
    {
        switch (terminal)
        {
            case OutputCoil coil:
                return EmitCoilInstruction(coil.Variable, "OUT", network, terminal, map, rung, diagnostics);
            case SetCoil coil:
                return EmitCoilInstruction(coil.Variable, "SET", network, terminal, map, rung, diagnostics);
            case ResetCoil coil:
                return EmitCoilInstruction(coil.Variable, "RST", network, terminal, map, rung, diagnostics);
            case NegatedCoil coil:
                if (EmitCoilInstruction(coil.Variable, "OUT", network, terminal, map, rung, diagnostics))
                {
                    // INV inverts the accumulated operation result, which is exactly "coil := NOT In".
                    rung.Insert(rung.Count - 1, Row("INV", string.Empty));
                    return true;
                }
                return false;

            case TimerOn timer:
                return EmitTimer(timer, network, terminal, map, options, rung, diagnostics);

            case CounterUp counter:
                return EmitCounter(counter, network, terminal, map, rung, diagnostics);

            case Move move:
                return EmitMove(move, network, terminal, map, rung, diagnostics);

            case Arithmetic arithmetic:
                return EmitArithmetic(arithmetic, network, terminal, map, rung, diagnostics);

            case VendorInstruction vendor:
            {
                if (!string.Equals(vendor.Vendor, "Mitsubishi", StringComparison.OrdinalIgnoreCase))
                {
                    diagnostics.Add(GxWorks2Diagnostics.Error(GxWorks2Diagnostics.UnsupportedElement,
                        $"Vendor instruction '{vendor.InstructionCode}' of '{terminal.Id}' is tagged for '{vendor.Vendor}', not Mitsubishi.",
                        network.Id, terminal.Id));
                    return false;
                }
                if (string.IsNullOrWhiteSpace(vendor.InstructionCode))
                {
                    diagnostics.Add(GxWorks2Diagnostics.Error(GxWorks2Diagnostics.UnsupportedElement,
                        $"Vendor instruction '{terminal.Id}' has no instruction code.", network.Id, terminal.Id));
                    return false;
                }
                // Operands of a vendor instruction are passed through verbatim: only the vendor expert knows their syntax.
                rung.Add(Row(vendor.InstructionCode.Trim().ToUpperInvariant(), string.Join(' ', vendor.Operands)));
                return true;
            }

            default:
                diagnostics.Add(GxWorks2Diagnostics.Error(GxWorks2Diagnostics.UnsupportedElement,
                    $"'{LadderIrSchema.KindOf(terminal)}' (element '{terminal.Id}') has no representation in this backend's "
                    + "GX Works2 instruction subset; the rung is skipped rather than emitted wrongly.",
                    network.Id, terminal.Id));
                return false;
        }
    }

    private static bool EmitCoilInstruction(
        string? variable,
        string instruction,
        LadderNetwork network,
        LadderElement terminal,
        GxWorks2DeviceMap map,
        List<GxWorks2InstructionRow> rung,
        List<LadderDiagnostic> diagnostics)
    {
        if (!map.TryResolve(variable, out var device, out var problem))
        {
            diagnostics.Add(GxWorks2Diagnostics.Error(GxWorks2Diagnostics.UnresolvedOperand,
                $"{LadderIrSchema.KindOf(terminal)} '{terminal.Id}' in network '{network.Id}' has no device: {problem}.",
                network.Id, terminal.Id));
            return false;
        }
        rung.Add(Row(instruction, device));
        return true;
    }

    private static bool EmitTimer(
        TimerOn timer,
        LadderNetwork network,
        LadderElement terminal,
        GxWorks2DeviceMap map,
        GxWorks2Options options,
        List<GxWorks2InstructionRow> rung,
        List<LadderDiagnostic> diagnostics)
    {
        if (!map.TryResolve(timer.Instance, out var device, out var problem))
        {
            diagnostics.Add(GxWorks2Diagnostics.Error(GxWorks2Diagnostics.UnresolvedOperand,
                $"Timer instance '{timer.Instance}' of '{terminal.Id}' has no device: {problem}.", network.Id, terminal.Id));
            return false;
        }
        if (!TryTimerSetpoint(timer.Preset, options, map, network, terminal, out var setpoint, diagnostics)) return false;
        rung.Add(Row("TIM", $"{device} {setpoint}"));
        return true;
    }

    private static bool EmitCounter(
        CounterUp counter,
        LadderNetwork network,
        LadderElement terminal,
        GxWorks2DeviceMap map,
        List<GxWorks2InstructionRow> rung,
        List<LadderDiagnostic> diagnostics)
    {
        if (!map.TryResolve(counter.Instance, out var device, out var problem))
        {
            diagnostics.Add(GxWorks2Diagnostics.Error(GxWorks2Diagnostics.UnresolvedOperand,
                $"Counter instance '{counter.Instance}' of '{terminal.Id}' has no device: {problem}.", network.Id, terminal.Id));
            return false;
        }
        if (!map.TryResolveOperand(counter.Preset, out var preset, out var presetProblem))
        {
            diagnostics.Add(Annotate(presetProblem, network, terminal));
            return false;
        }
        rung.Add(Row("CNT", $"{device} {preset}"));

        if (!string.IsNullOrWhiteSpace(counter.Reset))
        {
            if (!map.TryResolve(counter.Reset, out var resetDevice, out var resetProblem))
            {
                diagnostics.Add(GxWorks2Diagnostics.Error(GxWorks2Diagnostics.UnresolvedOperand,
                    $"Reset input '{counter.Reset}' of '{terminal.Id}' has no device: {resetProblem}.", network.Id, terminal.Id));
                return false;
            }
            rung.Add(Row("LD", resetDevice));
            rung.Add(Row("RST", device));
            diagnostics.Add(GxWorks2Diagnostics.Info(GxWorks2Diagnostics.CounterResetSynthesised,
                $"Reset input '{counter.Reset}' of '{terminal.Id}' was emitted as a separate 'LD {resetDevice} / RST {device}' pair.",
                network.Id, terminal.Id));
        }
        return true;
    }

    private static bool EmitMove(
        Move move,
        LadderNetwork network,
        LadderElement terminal,
        GxWorks2DeviceMap map,
        List<GxWorks2InstructionRow> rung,
        List<LadderDiagnostic> diagnostics)
    {
        if (!map.TryResolveOperand(move.Source, out var source, out var sourceProblem))
        {
            diagnostics.Add(Annotate(sourceProblem, network, terminal));
            return false;
        }
        if (!map.TryResolve(move.Target, out var target, out var targetProblem))
        {
            diagnostics.Add(GxWorks2Diagnostics.Error(GxWorks2Diagnostics.UnresolvedOperand,
                $"Move target '{move.Target}' of '{terminal.Id}' has no device: {targetProblem}.", network.Id, terminal.Id));
            return false;
        }
        rung.Add(Row("MOV", $"{source} {target}"));
        return true;
    }

    private static bool EmitArithmetic(
        Arithmetic arithmetic,
        LadderNetwork network,
        LadderElement terminal,
        GxWorks2DeviceMap map,
        List<GxWorks2InstructionRow> rung,
        List<LadderDiagnostic> diagnostics)
    {
        if (!ArithmeticInstructions.TryGetValue(arithmetic.Operator ?? string.Empty, out var instruction))
        {
            diagnostics.Add(GxWorks2Diagnostics.Error(GxWorks2Diagnostics.UnsupportedElement,
                $"Arithmetic operator '{arithmetic.Operator}' of '{terminal.Id}' has no MELSEC applied instruction in this backend.",
                network.Id, terminal.Id));
            return false;
        }
        if (!map.TryResolveOperand(arithmetic.OperandA, out var left, out var leftProblem))
        {
            diagnostics.Add(Annotate(leftProblem, network, terminal));
            return false;
        }
        if (!map.TryResolveOperand(arithmetic.OperandB, out var right, out var rightProblem))
        {
            diagnostics.Add(Annotate(rightProblem, network, terminal));
            return false;
        }
        if (!map.TryResolve(arithmetic.Target, out var target, out var targetProblem))
        {
            diagnostics.Add(GxWorks2Diagnostics.Error(GxWorks2Diagnostics.UnresolvedOperand,
                $"Arithmetic target '{arithmetic.Target}' of '{terminal.Id}' has no device: {targetProblem}.", network.Id, terminal.Id));
            return false;
        }
        rung.Add(Row(instruction, $"{left} {right} {target}"));
        return true;
    }

    /// <summary>Converts an IR TIME preset into <c>K</c> timer ticks (or a data-register device).</summary>
    private static bool TryTimerSetpoint(
        string? preset,
        GxWorks2Options options,
        GxWorks2DeviceMap map,
        LadderNetwork network,
        LadderElement terminal,
        out string setpoint,
        List<LadderDiagnostic> diagnostics)
    {
        setpoint = string.Empty;
        if (string.IsNullOrWhiteSpace(preset))
        {
            diagnostics.Add(GxWorks2Diagnostics.Error(GxWorks2Diagnostics.PresetConversion,
                $"Timer '{terminal.Id}' has no preset.", network.Id, terminal.Id));
            return false;
        }

        var text = preset.Trim();
        if (TryParseTimeLiteral(text, out var milliseconds))
        {
            var baseMs = Math.Max(1, options.TimerBaseMilliseconds);
            var ticks = (long)Math.Ceiling(milliseconds / baseMs);
            if (ticks <= 0)
            {
                diagnostics.Add(GxWorks2Diagnostics.Error(GxWorks2Diagnostics.PresetConversion,
                    $"Timer '{terminal.Id}' preset '{text}' is shorter than one {baseMs} ms tick.", network.Id, terminal.Id));
                return false;
            }
            var remainder = milliseconds % baseMs;
            if (remainder > 0)
            {
                diagnostics.Add(GxWorks2Diagnostics.Warning(GxWorks2Diagnostics.PresetConversion,
                    $"Timer '{terminal.Id}' preset '{text}' is not a whole number of {baseMs} ms ticks; rounded up to K{ticks}.",
                    network.Id, terminal.Id));
            }
            setpoint = "K" + ticks.ToString(CultureInfo.InvariantCulture);
            return true;
        }

        if (map.TryResolveOperand(text, out var operand, out var problem))
        {
            setpoint = operand;
            return true;
        }

        diagnostics.Add(GxWorks2Diagnostics.Error(GxWorks2Diagnostics.PresetConversion,
            $"Timer '{terminal.Id}' preset '{text}' is neither a TIME literal nor a resolvable setpoint operand: {problem}.",
            network.Id, terminal.Id));
        return false;
    }

    /// <summary>Parses IEC-style <c>T#1m30s250ms</c> / <c>T#500ms</c> / <c>T#3s</c> into milliseconds. False for anything else.</summary>
    public static bool TryParseTimeLiteral(string text, out double milliseconds)
    {
        milliseconds = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var body = text.Trim();
        var hash = body.IndexOf('#');
        if (hash < 0) return false;
        var prefix = body[..hash].Trim();
        if (!string.Equals(prefix, "T", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(prefix, "TIME", StringComparison.OrdinalIgnoreCase)) return false;
        body = body[(hash + 1)..].Replace(" ", string.Empty);
        if (body.Length == 0) return false;

        var total = 0d;
        var index = 0;
        var sawComponent = false;
        while (index < body.Length)
        {
            var start = index;
            while (index < body.Length && (char.IsDigit(body[index]) || body[index] == '.')) index++;
            if (index == start) return false;
            if (!double.TryParse(body[start..index], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value))
                return false;

            var unitStart = index;
            while (index < body.Length && char.IsLetter(body[index])) index++;
            var unit = body[unitStart..index].ToLowerInvariant();
            total += unit switch
            {
                "d" => value * 86_400_000d,
                "h" => value * 3_600_000d,
                "m" => value * 60_000d,
                "s" => value * 1_000d,
                "ms" => value,
                "" => value,     // bare number: treated as milliseconds
                _ => double.NaN
            };
            if (double.IsNaN(total)) return false;
            sawComponent = true;
        }

        if (!sawComponent) return false;
        milliseconds = total;
        return true;
    }

    private static string InvertOperator(string mnemonic) => mnemonic switch
    {
        "=" => "<>",
        "<>" => "=",
        ">" => "<=",
        ">=" => "<",
        "<" => ">=",
        "<=" => ">",
        _ => mnemonic
    };

    /// <summary>
    /// Builds the MELSEC mnemonic for a contact form. The inverted forms are NOT "LDI/ANDI/ORI" for AND: MELSEC spells
    /// them <c>LDI</c>, <c>ANI</c> and <c>ORI</c>, while the edge forms simply append <c>P</c>/<c>F</c>.
    /// </summary>
    private static string InstructionFor(string baseMnemonic, string suffix) => (baseMnemonic, suffix) switch
    {
        ("LD", "I") => "LDI",
        ("AND", "I") => "ANI",
        ("OR", "I") => "ORI",
        _ => baseMnemonic + suffix
    };

    private static string NetworkComment(LadderNetwork network, List<LadderDiagnostic> diagnostics)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(network.Title)) parts.Add(network.Title!.Trim());
        if (!string.IsNullOrWhiteSpace(network.Comment)) parts.Add(network.Comment!.Trim());

        var rungComments = network.Elements.OfType<RungComment>()
            .Select(c => c.Text?.Trim())
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Select(t => t!)
            .ToList();
        if (rungComments.Count > 0)
        {
            parts.AddRange(rungComments);
            diagnostics.Add(GxWorks2Diagnostics.Info(GxWorks2Diagnostics.CommentFolded,
                $"{rungComments.Count} rung comment(s) of network '{network.Id}' were folded into the CSV comment column "
                + "(GX Works2 has no instruction row for them).", network.Id));
        }

        return string.Join(" / ", parts);
    }

    private static IReadOnlyList<string?> Fields(GxWorks2InstructionRow row, GxWorks2Options options)
    {
        var fields = new List<string?>
        {
            row.Step.ToString(CultureInfo.InvariantCulture),
            row.Instruction,
            row.Operands
        };
        if (options.IncludeCommentColumn) fields.Add(row.Comment ?? string.Empty);
        return fields;
    }

    private static GxWorks2InstructionRow Row(string instruction, string operands) => new(0, instruction, operands, null);
}
