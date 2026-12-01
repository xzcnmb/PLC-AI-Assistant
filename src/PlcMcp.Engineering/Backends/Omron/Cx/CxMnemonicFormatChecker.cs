using System.Globalization;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Models;

namespace PlcMcp.Engineering.Backends.Omron.Cx;

/// <summary>
/// Structural re-read of the text this backend wrote: every line must be either a <c>//</c> comment or a known instruction
/// with the right operand count and operand shapes. This is PLCmcp's own checker — it proves the text is internally
/// consistent and round-trip parseable, and proves <b>nothing</b> about CX-Programmer accepting it.
/// </summary>
public static class CxMnemonicFormatChecker
{
    public const string CheckerName = "PLCmcp.CxMnemonicFormatCheck v1 (structural re-read; NOT CX-Programmer)";

    public static FormatCheckResult Check(string text)
    {
        var diagnostics = new List<LadderDiagnostic>();
        var source = LadderArtifactWriter.NormalizeLineEndings(text ?? string.Empty).Split('\n');

        var instructionLines = 0;
        var commentLines = 0;
        var loadBlocks = 0;
        var blockCombines = 0;

        for (var index = 0; index < source.Length; index++)
        {
            var line = source[index].Trim();
            if (line.Length == 0) continue;
            if (line.StartsWith("//", StringComparison.Ordinal))
            {
                commentLines++;
                continue;
            }

            var where = $"line {index + 1}";
            if (!TrySplit(line, out var mnemonic, out var operands, out var splitError))
            {
                diagnostics.Add(Error($"{where}: {splitError}"));
                continue;
            }

            if (!CxMnemonicWriter.Instructions.TryGetValue(mnemonic, out var spec))
            {
                diagnostics.Add(Error($"{where}: '{mnemonic}' is not in this emitter's instruction table."));
                continue;
            }

            if (spec.Operands.Count != operands.Count)
            {
                diagnostics.Add(Error($"{where}: '{mnemonic}' takes {spec.Operands.Count} operand(s) but the line has {operands.Count}."));
                continue;
            }

            instructionLines++;
            if (mnemonic.StartsWith("LD", StringComparison.Ordinal)) loadBlocks++;
            if (mnemonic is "AND LD" or "OR LD") blockCombines++;

            for (var i = 0; i < operands.Count; i++)
            {
                var operand = operands[i];
                if (!Accept(spec.Operands[i], operand))
                {
                    diagnostics.Add(Error($"{where}: operand '{operand}' is not valid for role {spec.Operands[i]} of '{mnemonic}'."));
                }
            }
        }

        if (instructionLines == 0)
            diagnostics.Add(Error("The text contains no instruction lines."));

        // Cheap block-balance check: every AND LD / OR LD consumes two previously formed blocks.
        if (blockCombines > 0 && blockCombines >= loadBlocks)
        {
            diagnostics.Add(Error(
                $"{blockCombines} block-combine instruction(s) against {loadBlocks} LD block(s); the block stack cannot balance."));
        }

        var errors = diagnostics.Count(d => d.Severity == DiagnosticSeverity.Error);
        var passed = errors == 0;
        var summary = passed
            ? $"Re-read {instructionLines} instruction line(s) and {commentLines} comment line(s); all mnemonics, operand counts " +
              "and operand shapes match this emitter's table."
            : $"Re-read {instructionLines} instruction line(s); {errors} structural error(s).";

        return new FormatCheckResult(passed, CheckerName, diagnostics, summary);
    }

    private static LadderDiagnostic Error(string message)
        => new(DiagnosticSeverity.Error, CxMnemonicCodes.FormatCheckFailed, message);

    /// <summary>Splits a mnemonic line, honouring the two-word forms <c>AND LD</c>, <c>OR LD</c>, <c>LD NOT</c>, <c>OUT NOT</c>, …</summary>
    private static bool TrySplit(string line, out string mnemonic, out List<string> operands, out string error)
    {
        mnemonic = string.Empty;
        operands = [];
        error = string.Empty;

        var tokens = line.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        if (tokens.Count == 0)
        {
            error = "empty line";
            return false;
        }

        if (tokens.Count >= 2)
        {
            var first = tokens[0];
            var second = tokens[1];
            var isBlockCombine = second == "LD" && (first is "AND" or "OR");
            var isNegated = second == "NOT" && (first is "LD" or "AND" or "OR" or "OUT");
            if (isBlockCombine || isNegated)
            {
                mnemonic = first + " " + second;
                operands = tokens.Skip(2).ToList();
                return true;
            }
        }

        mnemonic = tokens[0];
        operands = tokens.Skip(1).ToList();
        return true;
    }

    private static bool Accept(CxOperandRole role, string operand) => role switch
    {
        CxOperandRole.Address => CxDeviceAddress.TryParse(operand, out _, out _),
        CxOperandRole.TcNumber => CxDeviceAddress.TryParse(operand, out var tc, out _) && CxMemoryAreas.IsTimerOrCounter(tc.Area)
                                  || operand.Length > 0 && operand.All(char.IsAsciiDigit),
        CxOperandRole.Constant => IsConstant(operand),
        CxOperandRole.AddressOrConstant => IsConstant(operand) || CxDeviceAddress.TryParse(operand, out _, out _),
        _ => false
    };

    private static bool IsConstant(string operand)
    {
        if (operand.Length == 0) return false;
        var body = operand[0] is '#' or '&' or '+' or '-' ? operand[1..] : operand;
        return body.Length > 0 && body.All(char.IsAsciiDigit)
               && long.TryParse(body, NumberStyles.Integer, CultureInfo.InvariantCulture, out _);
    }
}
