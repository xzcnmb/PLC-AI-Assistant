using System.Globalization;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Models;

namespace PlcMcp.Engineering.Backends.Mitsubishi.GxWorks3;

/// <summary>One mnemonic line read back from an instruction list file.</summary>
public sealed record GxWorks3ParsedInstruction(int LineNumber, string Mnemonic, IReadOnlyList<string> Operands);

/// <summary>One <c>;@rung</c> group read back from an instruction list file.</summary>
public sealed record GxWorks3ParsedRung(
    int Index,
    string? NetworkId,
    string? TerminalElementId,
    string? TerminalVariable,
    string? Title,
    bool Synthesised,
    IReadOnlyList<GxWorks3ParsedInstruction> Instructions);

/// <summary>A parsed instruction list document, including the values the program directive declared.</summary>
public sealed record GxWorks3IlDocument(
    string? ProgramId,
    string? SchemaVersion,
    int? DeclaredNetworks,
    int? DeclaredRungs,
    IReadOnlyList<GxWorks3ParsedRung> Rungs,
    bool HasEnd,
    int InstructionCount)
{
    public IEnumerable<GxWorks3ParsedInstruction> AllInstructions => Rungs.SelectMany(r => r.Instructions);
}

public sealed record GxWorks3IlReadResult(
    bool Success,
    GxWorks3IlDocument? Document,
    IReadOnlyList<LadderDiagnostic> Diagnostics,
    string Summary)
{
    public bool HasErrors => Diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error);
}

/// <summary>
/// Reads the MELSEC mnemonic text produced by <see cref="GxWorks3InstructionListWriter"/>. This is a reader for
/// PLCmcp's OWN review artifact — it is NOT a GX Works3 project/export reader and it makes no attempt to interpret
/// GX Works3 proprietary files.
/// <para>
/// The reader is deliberately strict: unknown mnemonics, wrong operand counts, operands that are neither a modelled
/// device nor a K/H/E constant, instructions outside a rung directive and a missing <c>END</c> are all Errors. That
/// strictness is what makes the round-trip check in the backend meaningful.
/// </para>
/// </summary>
public static class GxWorks3InstructionListReader
{
    public static GxWorks3IlReadResult Parse(string? text)
    {
        var diagnostics = new List<LadderDiagnostic>();
        if (string.IsNullOrWhiteSpace(text))
        {
            diagnostics.Add(GxWorks3DiagnosticCodes.Error(
                GxWorks3DiagnosticCodes.ImportUnsupportedConstruct,
                "The instruction list is empty; there is nothing to read."));
            return new GxWorks3IlReadResult(false, null, diagnostics, "Empty instruction list.");
        }

        string? programId = null;
        string? schemaVersion = null;
        int? declaredNetworks = null;
        int? declaredRungs = null;
        var rungs = new List<GxWorks3ParsedRung>();
        var current = new List<GxWorks3ParsedInstruction>();
        GxWorks3ParsedRung? open = null;
        var hasEnd = false;
        var instructionCount = 0;
        var ok = true;

        void CloseOpen()
        {
            if (open is null) return;
            rungs.Add(open with { Instructions = current.ToList() });
            current.Clear();
            open = null;
        }

        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var lineNumber = i + 1;
            var line = lines[i].Trim();
            if (line.Length == 0) continue;

            if (line.StartsWith(GxWorks3InstructionListWriter.ProgramDirective, StringComparison.Ordinal))
            {
                var fields = ParseDirective(line, GxWorks3InstructionListWriter.ProgramDirective);
                programId = fields.TryGetValue("id", out var id) ? id : null;
                schemaVersion = fields.TryGetValue("schema", out var schema) ? schema : null;
                if (fields.TryGetValue("networks", out var networks)) declaredNetworks = ParseInt(networks);
                if (fields.TryGetValue("rungs", out var rungCount)) declaredRungs = ParseInt(rungCount);
                continue;
            }

            if (line.StartsWith(GxWorks3InstructionListWriter.RungDirective, StringComparison.Ordinal))
            {
                CloseOpen();
                var fields = ParseDirective(line, GxWorks3InstructionListWriter.RungDirective);
                if (!fields.TryGetValue("index", out var indexText) || ParseInt(indexText) is not { } index)
                {
                    diagnostics.Add(GxWorks3DiagnosticCodes.Error(
                        GxWorks3DiagnosticCodes.ImportUnsupportedConstruct,
                        $"Line {lineNumber}: the rung directive has no usable index."));
                    ok = false;
                    open = new GxWorks3ParsedRung(rungs.Count, null, null, null, null, false, []);
                    continue;
                }
                open = new GxWorks3ParsedRung(
                    index,
                    fields.TryGetValue("network", out var network) ? network : null,
                    fields.TryGetValue("terminal", out var terminal) ? terminal : null,
                    fields.TryGetValue("variable", out var variable) ? variable : null,
                    fields.TryGetValue("title", out var title) ? title : null,
                    fields.TryGetValue("synthesised", out var synthesised) && string.Equals(synthesised, "true", StringComparison.OrdinalIgnoreCase),
                    []);
                continue;
            }

            if (line.StartsWith(GxWorks3InstructionListWriter.CommentPrefix, StringComparison.Ordinal))
            {
                continue; // free comment line
            }

            var tokens = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length == 0) continue;

            var mnemonic = tokens[0].ToUpperInvariant();
            var operands = tokens.Skip(1).ToArray();

            if (!GxWorks3Mnemonics.IsKnown(mnemonic))
            {
                diagnostics.Add(GxWorks3DiagnosticCodes.Error(
                    GxWorks3DiagnosticCodes.ImportUnsupportedConstruct,
                    $"Line {lineNumber}: '{mnemonic}' is not a mnemonic of the modelled MELSEC subset."));
                ok = false;
                continue;
            }

            if (!GxWorks3Mnemonics.AcceptsOperandCount(mnemonic, operands.Length))
            {
                diagnostics.Add(GxWorks3DiagnosticCodes.Error(
                    GxWorks3DiagnosticCodes.ImportUnsupportedConstruct,
                    $"Line {lineNumber}: '{mnemonic}' does not accept {operands.Length} operand(s)."));
                ok = false;
                continue;
            }

            foreach (var operand in operands)
            {
                if (IsDeviceOrConstant(operand)) continue;
                diagnostics.Add(GxWorks3DiagnosticCodes.Error(
                    GxWorks3DiagnosticCodes.ImportUnsupportedConstruct,
                    $"Line {lineNumber}: operand '{operand}' of '{mnemonic}' is neither a modelled MELSEC device nor a K/H/E constant."));
                ok = false;
            }

            if (mnemonic == GxWorks3Mnemonics.End)
            {
                hasEnd = true;
                continue;
            }

            instructionCount++;
            if (open is null)
            {
                diagnostics.Add(GxWorks3DiagnosticCodes.Error(
                    GxWorks3DiagnosticCodes.ImportUnsupportedConstruct,
                    $"Line {lineNumber}: instruction '{mnemonic}' appears outside any rung directive."));
                ok = false;
                continue;
            }
            current.Add(new GxWorks3ParsedInstruction(lineNumber, mnemonic, operands));
        }

        CloseOpen();

        if (!hasEnd)
        {
            diagnostics.Add(GxWorks3DiagnosticCodes.Error(
                GxWorks3DiagnosticCodes.ImportUnsupportedConstruct,
                $"The instruction list has no '{GxWorks3Mnemonics.End}' terminator."));
            ok = false;
        }

        var document = new GxWorks3IlDocument(programId, schemaVersion, declaredNetworks, declaredRungs, rungs, hasEnd, instructionCount);
        var summary = ok
            ? $"Read {rungs.Count} rung(s) / {instructionCount} instruction(s) of program '{programId ?? "?"}' (schema {schemaVersion ?? "?"})."
            : $"Instruction list could not be read: {diagnostics.Count(d => d.Severity == DiagnosticSeverity.Error)} error(s).";
        return new GxWorks3IlReadResult(ok, document, diagnostics, summary);
    }

    /// <summary>True for a modelled MELSEC device or a K/H/E constant (the only operand forms the writer emits).</summary>
    public static bool IsDeviceOrConstant(string operand)
    {
        if (GxWorks3Device.TryParse(operand, out _)) return true;
        if (operand.Length < 2) return false;
        var prefix = char.ToUpperInvariant(operand[0]);
        var body = operand[1..];
        return prefix switch
        {
            'K' => long.TryParse(body, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _),
            'H' => int.TryParse(body, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out _),
            'E' => double.TryParse(body, NumberStyles.Float, CultureInfo.InvariantCulture, out _),
            _ => false
        };
    }

    private static Dictionary<string, string> ParseDirective(string line, string prefix)
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        var body = line[prefix.Length..].Trim();
        foreach (var token in body.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            var equals = token.IndexOf('=');
            if (equals <= 0) continue;
            fields[token[..equals]] = token[(equals + 1)..];
        }
        return fields;
    }

    private static int? ParseInt(string? text)
        => int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : null;
}
