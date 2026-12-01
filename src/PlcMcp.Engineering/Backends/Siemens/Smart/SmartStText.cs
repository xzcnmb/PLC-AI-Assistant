using System.Text;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Models;
using PlcMcp.Engineering.Projects;

namespace PlcMcp.Engineering.Backends.Siemens.Smart;

/// <summary>Emitted structured-text review document plus its diagnostics.</summary>
public sealed record SmartStDocument(string Text, IReadOnlyList<LadderDiagnostic> Diagnostics)
{
    public bool HasErrors => Diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error);
}

/// <summary>
/// Emits a structured-text <b>review</b> listing of the same program: IEC-style statements on symbolic names, with the
/// resolved S7-200 SMART device of every destination in a trailing comment.
/// <para>
/// This file is deliberately NOT presented as a vendor artifact: STEP 7-Micro/WIN SMART edits LAD/FBD/STL, so the ST
/// text is for review, diffing and design review only. It carries no verification beyond
/// <see cref="VerificationEvidence.Generated"/>.
/// </para>
/// </summary>
public static class SmartStEmitter
{
    public static SmartStDocument Emit(
        EngineeringProject project,
        LadderProgram program,
        SmartSymbolMap symbols,
        EngineeringTarget? target = null)
    {
        var lines = new List<string>();
        var diagnostics = new List<LadderDiagnostic>();

        lines.Add("// " + new string('=', 76));
        lines.Add("// PLCmcp  S7-200 SMART  structured-text REVIEW listing");
        lines.Add("// NOT a STEP 7-Micro/WIN SMART import format: the vendor IDE edits LAD/FBD/STL.");
        lines.Add("// This file exists for review, diffing and design sign-off only.");
        lines.Add($"// Project      : {project.ProjectId}{(string.IsNullOrWhiteSpace(project.Title) ? string.Empty : " — " + project.Title)}");
        lines.Add($"// Program      : {program.ProgramId}{(string.IsNullOrWhiteSpace(program.Title) ? string.Empty : " — " + program.Title)}");
        lines.Add($"// Target       : {VendorIdentity.SiemensSmart.ProductLines[0]}");
        lines.Add($"// Hardware     : {(string.IsNullOrWhiteSpace(target?.CpuType) ? "(CPU unspecified)" : target!.CpuType)}");
        lines.Add("// Evidence     : Generated only. Not imported, not compiled, not downloaded.");
        lines.Add("// " + LadderBackendDisclaimers.Default);
        lines.Add("// " + new string('=', 76));
        lines.Add(string.Empty);

        lines.Add("VAR_GLOBAL");
        foreach (var entry in symbols.Entries)
        {
            var comment = string.IsNullOrWhiteSpace(entry.Address)
                ? $"// {entry.Kind} — no device"
                : $"// {entry.Address} — {entry.Kind}{(string.IsNullOrWhiteSpace(entry.Comment) ? string.Empty : "; " + entry.Comment)}";
            lines.Add($"  {entry.Name} : {entry.DataType};  {comment}");
        }

        lines.Add("END_VAR");
        lines.Add(string.Empty);

        var networkNumber = 0;
        foreach (var network in program.Networks)
        {
            networkNumber++;
            lines.Add($"(* ---- Network {networkNumber}: {network.Title ?? network.Id}{((string.IsNullOrWhiteSpace(network.Comment) ? string.Empty : " — " + network.Comment))} ---- *)");

            foreach (var comment in network.Elements.OfType<RungComment>())
            {
                if (!string.IsNullOrWhiteSpace(comment.Text)) lines.Add($"(* {comment.Text.Trim()} *)");
            }

            foreach (var terminal in network.Elements.Where(e => e is not PowerRailRight && LadderIrSchema.IsTerminal(e)))
            {
                EmitTerminal(network, terminal, symbols, lines, diagnostics);
            }

            lines.Add(string.Empty);
        }

        if (networkNumber == 0)
        {
            lines.Add("(* no network in the program *)");
            diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Error, SmartBackendCodes.EmptyProgram,
                $"Program '{program.ProgramId}' has no networks."));
        }

        return new SmartStDocument(string.Join('\n', lines) + "\n", diagnostics);
    }

    private static void EmitTerminal(
        LadderNetwork network,
        LadderElement terminal,
        SmartSymbolMap symbols,
        List<string> lines,
        List<LadderDiagnostic> diagnostics)
    {
        var reduction = LadderConditionGraph.Reduce(network, terminal);
        var condition = ConditionText(reduction.Condition);

        string Device(string? variable)
            => symbols.TryResolveOperand(variable ?? string.Empty, out var operand, out _) ? operand : "?";

        string Symbol(string? variable) => string.IsNullOrWhiteSpace(variable) ? "?" : variable!.Trim();

        switch (terminal)
        {
            case OutputCoil coil:
                lines.Add($"  {Symbol(coil.Variable)} := {condition};  // {Device(coil.Variable)} := (network {network.Id})");
                break;

            case SetCoil coil:
                lines.Add($"  IF {condition} THEN {Symbol(coil.Variable)} := TRUE; END_IF;  // S {Device(coil.Variable)}");
                break;

            case ResetCoil coil:
                lines.Add($"  IF {condition} THEN {Symbol(coil.Variable)} := FALSE; END_IF;  // R {Device(coil.Variable)}");
                break;

            case NegatedCoil coil:
                lines.Add($"  {Symbol(coil.Variable)} := NOT ({condition});  // {Device(coil.Variable)}");
                break;

            case TimerOn timer:
                lines.Add($"  {timer.Instance}(IN := {condition}, PT := {timer.Preset});  // TON {Device(timer.Instance)}");
                break;

            case TimerOff timer:
                lines.Add($"  {timer.Instance}(IN := {condition}, PT := {timer.Preset});  // TOF {Device(timer.Instance)}");
                break;

            case TimerPulse timer:
                lines.Add($"  {timer.Instance}(IN := {condition}, PT := {timer.Preset});  // TP {Device(timer.Instance)}");
                diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Warning, SmartBackendCodes.TimerPulseMapped,
                    $"Network '{network.Id}': TP instance '{timer.Instance}' is emitted with TP semantics in review text but as TON in the STL listing.",
                    network.Id, timer.Id));
                break;

            case CounterUp counter:
                lines.Add($"  {counter.Instance}(CU := {condition}, PV := {counter.Preset}" +
                          $"{(string.IsNullOrWhiteSpace(counter.Reset) ? string.Empty : ", R := " + Symbol(counter.Reset))});" +
                          $"  // CTU {Device(counter.Instance)}");
                break;

            case CounterDown counter:
                lines.Add($"  {counter.Instance}(CD := {condition}, PV := {counter.Preset}" +
                          $"{(string.IsNullOrWhiteSpace(counter.Load) ? string.Empty : ", LOAD := " + Symbol(counter.Load))});" +
                          $"  // CTD {Device(counter.Instance)}");
                break;

            case CounterUpDown counter:
                var extras = new StringBuilder();
                if (!string.IsNullOrWhiteSpace(counter.CountDown)) extras.Append(", CD := ").Append(Symbol(counter.CountDown));
                if (!string.IsNullOrWhiteSpace(counter.Reset)) extras.Append(", R := ").Append(Symbol(counter.Reset));
                if (!string.IsNullOrWhiteSpace(counter.Load)) extras.Append(", LD := ").Append(Symbol(counter.Load));
                lines.Add($"  {counter.Instance}(CU := {condition}, PV := {counter.Preset}{extras});  // CTUD {Device(counter.Instance)}");
                break;

            case Move move:
                lines.Add($"  IF {condition} THEN {Symbol(move.Target)} := {OperandText(move.Source, symbols)}; END_IF;  // MOV → {Device(move.Target)}");
                break;

            case Arithmetic arithmetic:
                {
                    var opText = (arithmetic.Operator ?? string.Empty).Trim().ToUpperInvariant() switch
                    {
                        "ADD" => "+",
                        "SUB" => "-",
                        "MUL" => "*",
                        "DIV" => "/",
                        "MOD" => "MOD",
                        var other => other
                    };
                    lines.Add($"  IF {condition} THEN {Symbol(arithmetic.Target)} := {OperandText(arithmetic.OperandA, symbols)} {opText} {OperandText(arithmetic.OperandB, symbols)}; END_IF;" +
                              $"  // → {Device(arithmetic.Target)}");
                    break;
                }

            case FunctionBlockCall call:
                lines.Add($"  (* {call.BlockType} instance '{call.Instance}': {string.Join(", ", call.Arguments.Select(a => a.Key + " := " + OperandText(a.Value, symbols)))} *)");
                diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Warning, SmartBackendCodes.FunctionBlockCallUnsupported,
                    $"Network '{network.Id}': function block call '{call.BlockType}' is only documented in the review text, not emitted as code or STL.",
                    network.Id, call.Id));
                break;

            case VendorInstruction instruction:
                lines.Add($"  (* vendor {instruction.Vendor}: {instruction.InstructionCode} {string.Join(", ", instruction.Operands)} *)");
                break;

            default:
                lines.Add($"  (* element {terminal.Id} ({LadderIrSchema.KindOf(terminal)}) has no ST review form *)");
                diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Warning, SmartBackendCodes.UnsupportedElement,
                    $"Network '{network.Id}': element '{terminal.Id}' has no ST review form.", network.Id, terminal.Id));
                break;
        }
    }

    private static string OperandText(string? operand, SmartSymbolMap symbols)
    {
        if (string.IsNullOrWhiteSpace(operand)) return "?";
        var text = operand.Trim();
        if (symbols.TryResolveOperand(text, out var resolved, out _)) return text + $"@({resolved})";
        if (symbols.TryResolveConstant(text, out var constant)) return constant;
        return text;
    }

    /// <summary>Renders a reduced condition as IEC-ish structured text on symbolic names.</summary>
    public static string ConditionText(LadderCondition condition) => condition switch
    {
        ConstCondition constant => constant.Value ? "TRUE" : "FALSE",
        ContactCondition contact => contact.Form switch
        {
            ContactForm.NormallyOpen => contact.Variable,
            ContactForm.NormallyClosed => "NOT " + contact.Variable,
            ContactForm.RisingEdge => $"R_TRIG({contact.Variable})",
            ContactForm.FallingEdge => $"F_TRIG({contact.Variable})",
            _ => contact.Variable
        },
        CompareCondition compare => $"{compare.OperandA} {SymbolOf(compare.Operator)} {compare.OperandB}",
        NotCondition not => $"NOT ({ConditionText(not.Inner)})",
        AndCondition and => string.Join(" AND ", and.Terms.Select(t => t is OrCondition ? "(" + ConditionText(t) + ")" : ConditionText(t))),
        OrCondition or => string.Join(" OR ", or.Alternatives.Select(t => t is AndCondition ? "(" + ConditionText(t) + ")" : ConditionText(t))),
        _ => "?"
    };

    private static string SymbolOf(string? op) => (op ?? "EQ").Trim().ToUpperInvariant() switch
    {
        "EQ" or "=" => "=",
        "NE" or "<>" or "!=" => "<>",
        "GT" or ">" => ">",
        "GE" or ">=" => ">=",
        "LT" or "<" => "<",
        "LE" or "<=" => "<=",
        _ => "="
    };
}
