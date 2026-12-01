using System.Globalization;
using System.Text.RegularExpressions;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Models;

namespace PlcMcp.Engineering.Backends.Siemens.Smart;

/// <summary>One parsed STL instruction line.</summary>
public sealed record SmartStlInstruction(string Mnemonic, IReadOnlyList<string> Operands, int LineNumber);

/// <summary>One parsed STL network.</summary>
public sealed record SmartStlNetwork(int Number, string? Title, IReadOnlyList<SmartStlInstruction> Instructions, int LineNumber);

/// <summary>A parsed STL listing (structure only — no semantics, no IR reconstruction).</summary>
public sealed record SmartStlListing(IReadOnlyList<SmartStlNetwork> Networks, int InstructionCount);

/// <summary>
/// PLCmcp's own reader for the STL/AWL listing produced by <see cref="SmartStlEmitter"/>. It checks syntax and
/// logic-string structure (a junction or box instruction needs an accumulator loaded by <c>LD</c> first) and validates
/// every operand against <see cref="SmartAddressMap"/>.
/// <para>
/// This is a <b>format check</b> — <see cref="VerificationEvidence.FormatChecked"/> at best. It is NOT
/// STEP 7-Micro/WIN SMART and proves nothing about vendor acceptance. It also cannot rebuild the ladder IR.
/// </para>
/// </summary>
public static class SmartStlSyntaxChecker
{
    public const string CheckerName = "PLCmcp.SmartStlSyntaxChecker";

    private static readonly Regex CompareMnemonic = new("^(LD|A|O)([BWDR])(<>|>=|<=|=|>|<)$", RegexOptions.Compiled);

    private static readonly HashSet<string> FixedMnemonics = new(StringComparer.Ordinal)
    {
        "LD", "LDN", "A", "AN", "O", "ON",
        "=", "S", "R", "NOT", "EU", "ED",
        "TON", "TOF", "CTU", "CTD", "CTUD",
        "MOVB", "MOVW", "MOVD", "MOVR",
        "+I", "-I", "*I", "/I",
        "+D", "-D", "*D", "/D",
        "+R", "-R", "*R", "/R"
    };

    /// <summary>Instructions that start a new logic string (they set the accumulator).</summary>
    private static readonly HashSet<string> LoadMnemonics = new(StringComparer.Ordinal) { "LD", "LDN" };

    /// <summary>Instructions that consume (and end) the current logic string.</summary>
    private static readonly HashSet<string> TerminalMnemonics = new(StringComparer.Ordinal)
    {
        "=", "S", "R", "TON", "TOF", "CTU", "CTD", "CTUD",
        "MOVB", "MOVW", "MOVD", "MOVR",
        "+I", "-I", "*I", "/I",
        "+D", "-D", "*D", "/D",
        "+R", "-R", "*R", "/R"
    };

    /// <summary>Parses and checks a listing; diagnostics carry the source line number in their message.</summary>
    public static FormatCheckResult Check(string? awlText)
    {
        var diagnostics = new List<LadderDiagnostic>();
        var listing = Parse(awlText, diagnostics);

        var errorCount = diagnostics.Count(d => d.Severity == DiagnosticSeverity.Error);
        var passed = errorCount == 0 && listing.Networks.Count > 0;
        var summary = passed
            ? $"STL syntax OK: {listing.Networks.Count} network(s), {listing.InstructionCount} instruction(s), 0 error(s)."
            : $"STL syntax check failed: {listing.Networks.Count} network(s), {listing.InstructionCount} instruction(s), {errorCount} error(s).";

        return new FormatCheckResult(passed, CheckerName, diagnostics, summary);
    }

    /// <summary>Parses a listing without judging it (structure + operand syntax still raise diagnostics).</summary>
    public static SmartStlListing Parse(string? awlText, List<LadderDiagnostic> diagnostics)
    {
        if (string.IsNullOrWhiteSpace(awlText))
        {
            diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Error, SmartBackendCodes.StlNoNetworks,
                "STL listing is empty."));
            return new SmartStlListing([], 0);
        }

        var lines = LadderArtifactWriter.NormalizeLineEndings(awlText).Split('\n');
        var networks = new List<SmartStlNetwork>();
        var currentNumber = 0;
        string? currentTitle = null;
        var currentInstructions = new List<SmartStlInstruction>();
        var currentStartLine = 0;
        var accumulatorLoaded = false;
        var instructionCount = 0;

        void CloseNetwork()
        {
            if (currentNumber == 0) return;
            networks.Add(new SmartStlNetwork(currentNumber, currentTitle, currentInstructions, currentStartLine));
            currentInstructions = new List<SmartStlInstruction>();
            currentNumber = 0;
            currentTitle = null;
        }

        for (var index = 0; index < lines.Length; index++)
        {
            var lineNumber = index + 1;
            var raw = lines[index];
            var line = raw.Trim();
            if (line.Length == 0) continue;
            if (line.StartsWith("//", StringComparison.Ordinal)) continue;

            if (line.StartsWith("NETWORK", StringComparison.OrdinalIgnoreCase))
            {
                CloseNetwork();
                accumulatorLoaded = false;

                var rest = line["NETWORK".Length..].Trim();
                var commentAt = rest.IndexOf("//", StringComparison.Ordinal);
                if (commentAt >= 0)
                {
                    currentTitle = rest[(commentAt + 2)..].Trim();
                    rest = rest[..commentAt].Trim();
                }

                if (!int.TryParse(rest, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) || number <= 0)
                {
                    diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Error, SmartBackendCodes.StlStructure,
                        $"Line {lineNumber}: 'NETWORK' is not followed by a positive network number."));
                    number = networks.Count + 1;
                }

                currentNumber = number;
                currentStartLine = lineNumber;
                if (number != networks.Count + 1)
                {
                    diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Warning, SmartBackendCodes.StlStructure,
                        $"Line {lineNumber}: network {number} is not in sequence (expected {networks.Count + 1})."));
                }

                continue;
            }

            if (currentNumber == 0)
            {
                diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Error, SmartBackendCodes.StlStructure,
                    $"Line {lineNumber}: instruction '{line}' appears before the first NETWORK header."));
                continue;
            }

            var instruction = ParseInstruction(line, lineNumber, diagnostics);
            if (instruction is null) continue;

            instructionCount++;
            currentInstructions.Add(instruction);
            CheckStructure(instruction, lineNumber, ref accumulatorLoaded, diagnostics);
        }

        CloseNetwork();

        if (networks.Count == 0)
        {
            diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Error, SmartBackendCodes.StlNoNetworks,
                "STL listing contains no NETWORK block."));
        }

        return new SmartStlListing(networks, instructionCount);
    }

    private static SmartStlInstruction? ParseInstruction(string line, int lineNumber, List<LadderDiagnostic> diagnostics)
    {
        var commentAt = line.IndexOf("//", StringComparison.Ordinal);
        if (commentAt >= 0) line = line[..commentAt].Trim();
        if (line.Length == 0) return null;

        var split = line.IndexOfAny([' ', '\t']);
        var mnemonic = (split < 0 ? line : line[..split]).ToUpperInvariant();
        var operandText = split < 0 ? string.Empty : line[(split + 1)..].Trim();

        var operands = operandText.Length == 0
            ? []
            : operandText.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToList();

        var isCompare = CompareMnemonic.IsMatch(mnemonic);
        if (!isCompare && !FixedMnemonics.Contains(mnemonic))
        {
            diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Error, SmartBackendCodes.StlUnknownMnemonic,
                $"Line {lineNumber}: unknown mnemonic '{mnemonic}' — it is not part of the documented PLCmcp STL subset."));
            return null;
        }

        var expectedOperands = ExpectedOperandCount(mnemonic, isCompare);
        if (operands.Count != expectedOperands)
        {
            diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Error, SmartBackendCodes.StlInvalidOperand,
                $"Line {lineNumber}: '{mnemonic}' expects {expectedOperands} operand(s), found {operands.Count}."));
        }

        for (var i = 0; i < operands.Count; i++)
        {
            var operand = operands[i];
            if (SmartAddressMap.TryParse(operand, out _)) continue;
            if (IsLiteral(operand)) continue;

            diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Error, SmartBackendCodes.StlInvalidOperand,
                $"Line {lineNumber}: '{mnemonic}' operand {i + 1} '{operand}' is neither an S7-200 SMART address nor a literal."));
        }

        return new SmartStlInstruction(mnemonic, operands, lineNumber);
    }

    private static int ExpectedOperandCount(string mnemonic, bool isCompare)
    {
        if (isCompare) return 2;
        switch (mnemonic)
        {
            case "NOT":
            case "EU":
            case "ED":
                return 0;
            case "LD":
            case "LDN":
            case "A":
            case "AN":
            case "O":
            case "ON":
            case "=":
            case "S":
            case "R":
                return 1;
            default:
                return 2; // boxes: TON/TOF/CTU/CTD/CTUD/MOV*/arithmetic
        }
    }

    private static void CheckStructure(
        SmartStlInstruction instruction,
        int lineNumber,
        ref bool accumulatorLoaded,
        List<LadderDiagnostic> diagnostics)
    {
        var mnemonic = instruction.Mnemonic;
        var isCompare = CompareMnemonic.IsMatch(mnemonic);
        var loadPrefix = isCompare ? mnemonic[..2] : mnemonic;

        if (LoadMnemonics.Contains(mnemonic) || (isCompare && loadPrefix == "LD"))
        {
            accumulatorLoaded = true;
            return;
        }

        if (!accumulatorLoaded)
        {
            diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Error, SmartBackendCodes.StlStackUnderflow,
                $"Line {lineNumber}: '{mnemonic}' consumes a logic result but no LD/LDN opened this logic string in the network."));
        }

        if (TerminalMnemonics.Contains(mnemonic))
        {
            accumulatorLoaded = false;
        }
    }

    private static bool IsLiteral(string operand)
    {
        if (operand.Length == 0) return false;
        var text = operand.Trim();
        if (text.StartsWith('+') || text.StartsWith('-')) text = text[1..];
        if (text.Length == 0) return false;

        // Decimal/real literals plus IEC TIME literals and quoted strings are accepted verbatim.
        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out _)
               || LadderValue.TryParseTime(operand, out _)
               || (operand.StartsWith('\'') && operand.EndsWith('\''));
    }
}
