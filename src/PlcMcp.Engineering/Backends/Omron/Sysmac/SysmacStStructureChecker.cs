using System.Text.RegularExpressions;

namespace PlcMcp.Engineering.Backends.Omron.Sysmac;

/// <summary>One problem found by <see cref="SysmacStStructureChecker"/>; <see cref="Line"/> is 1-based (0 = whole file).</summary>
public sealed record SysmacStCheckFailure(int Line, string Message);

public sealed record SysmacStCheckResult(bool Passed, IReadOnlyList<SysmacStCheckFailure> Failures)
{
    public override string ToString() => Passed
        ? $"{SysmacStStructureChecker.CheckerName}: passed"
        : $"{SysmacStStructureChecker.CheckerName}: {Failures.Count} problem(s), first: {Failures[0].Message}";
}

/// <summary>
/// PLCmcp's own <b>text structure</b> check for generated Structured Text. It is deliberately shallow: it looks at the
/// generated text only and proves nothing about the vendor compiler.
/// <para>What it does check: exactly one <c>PROGRAM ... END_PROGRAM</c> block with <c>END_PROGRAM</c> last, balanced
/// <c>VAR</c>/<c>END_VAR</c>, balanced comment delimiters, balanced parentheses, terminated statements, at least one
/// declaration, no duplicate declarations, and every <c>inst.Q/.ET/.CV/.QU/.QD</c> member reference pointing at a declared
/// instance.</para>
/// <para>What it does NOT check: syntax validity for Sysmac Studio, type correctness, library availability, instruction
/// names, task configuration or I/O mapping. A passing result is <see cref="VerificationEvidence.FormatChecked"/>
/// - never <see cref="VerificationEvidence.Compiled"/>.</para>
/// </summary>
public static class SysmacStStructureChecker
{
    /// <summary>Identifier of this checker; stored in <see cref="FormatCheckResult.Checker"/>.</summary>
    public const string CheckerName = "plcmcp-sysmac-st-structure/1.0";

    /// <summary>Failures are reported in full up to this count, then truncated with a note.</summary>
    public const int MaxReportedFailures = 50;

    private static readonly Regex ProgramRegex = new(@"\bPROGRAM\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex EndProgramRegex = new(@"\bEND_PROGRAM\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex VarRegex = new(@"\bVAR\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex EndVarRegex = new(@"\bEND_VAR\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex IfRegex = new(@"\bIF\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex EndIfRegex = new(@"\bEND_IF\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex StructuralLineRegex = new(
        @"^(?:PROGRAM\s+[A-Za-z][A-Za-z0-9_]*|END_PROGRAM|VAR|END_VAR)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex DeclarationRegex = new(
        @"^\s*(?<name>[A-Za-z][A-Za-z0-9_]*)\s*:\s*(?<type>[A-Za-z][A-Za-z0-9_]*)\s*(?::=.*)?;$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex InstanceMemberRegex = new(
        @"(?<name>[A-Za-z][A-Za-z0-9_]*)\s*\.\s*(?<member>Q|ET|CV|QU|QD)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>Runs the structure check. <paramref name="stText"/> may use any line ending; it is never modified.</summary>
    public static SysmacStCheckResult Check(string? stText)
    {
        var failures = new List<SysmacStCheckFailure>();

        if (string.IsNullOrWhiteSpace(stText))
        {
            failures.Add(new SysmacStCheckFailure(0, "the ST text is empty; nothing was generated."));
            return new SysmacStCheckResult(false, failures);
        }

        var code = MaskCommentsAndStrings(stText, failures);
        var lines = code.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');

        // --- block structure -------------------------------------------------------------------------------------
        var programCount = ProgramRegex.Matches(code).Count;
        var endProgramCount = EndProgramRegex.Matches(code).Count;
        var varCount = VarRegex.Matches(code).Count;
        var endVarCount = EndVarRegex.Matches(code).Count;

        if (programCount != 1) Add(failures, 0, $"expected exactly one 'PROGRAM' declaration, found {programCount}.");
        if (endProgramCount != 1) Add(failures, 0, $"expected exactly one 'END_PROGRAM', found {endProgramCount}.");
        if (varCount == 0) Add(failures, 0, "no 'VAR' section was found.");
        if (varCount != endVarCount) Add(failures, 0, $"'VAR' ({varCount}) and 'END_VAR' ({endVarCount}) are unbalanced.");

        var lastLineIndex = -1;
        for (var i = lines.Length - 1; i >= 0; i--)
        {
            if (lines[i].Trim().Length == 0) continue;
            lastLineIndex = i;
            break;
        }
        if (lastLineIndex >= 0 && !string.Equals(lines[lastLineIndex].Trim(), "END_PROGRAM", StringComparison.OrdinalIgnoreCase))
        {
            Add(failures, lastLineIndex + 1, $"'END_PROGRAM' must be the last statement, found '{lines[lastLineIndex].Trim()}'.");
        }

        // --- parentheses and IF/END_IF ---------------------------------------------------------------------------
        var openParens = code.Count(c => c == '(');
        var closeParens = code.Count(c => c == ')');
        if (openParens != closeParens) Add(failures, 0, $"parentheses are unbalanced: {openParens} '(' vs {closeParens} ')'.");

        var ifCount = IfRegex.Matches(code).Count;
        var endIfCount = EndIfRegex.Matches(code).Count;
        if (ifCount != endIfCount) Add(failures, 0, $"'IF' ({ifCount}) and 'END_IF' ({endIfCount}) are unbalanced.");

        // --- statement termination -------------------------------------------------------------------------------
        for (var i = 0; i < lines.Length; i++)
        {
            var text = lines[i].Trim();
            if (text.Length == 0) continue;
            if (StructuralLineRegex.IsMatch(text)) continue;
            if (text.EndsWith(';')) continue;
            Add(failures, i + 1, $"statement is not terminated by ';': '{Shorten(text)}'.");
        }

        // --- declarations and instance member references ----------------------------------------------------------
        var declarations = CheckDeclarations(lines, failures);
        for (var i = 0; i < lines.Length; i++)
        {
            foreach (Match match in InstanceMemberRegex.Matches(lines[i]))
            {
                var instance = match.Groups["name"].Value;
                if (declarations.Contains(instance)) continue;
                Add(failures, i + 1, $"'{instance}.{match.Groups["member"].Value}' is read but '{instance}' is not declared in the VAR section.");
            }
        }

        if (failures.Count > MaxReportedFailures)
        {
            var extra = failures.Count - MaxReportedFailures;
            failures.RemoveRange(MaxReportedFailures, extra);
            failures.Add(new SysmacStCheckFailure(0, $"{extra} further problem(s) were not listed."));
        }

        return new SysmacStCheckResult(failures.Count == 0, failures);
    }

    /// <summary>Human readable one-paragraph summary for <see cref="FormatCheckResult.Summary"/>.</summary>
    public static string Summarize(SysmacStCheckResult result)
        => result.Passed
            ? $"{CheckerName}: passed. Checked single PROGRAM/END_PROGRAM block, VAR/END_VAR and comment balance, terminated " +
              "statements, declared instance members. Text structure only - NOT a Sysmac Studio compile and NOT a type check."
            : $"{CheckerName}: failed with {result.Failures.Count} problem(s). Text structure only - NOT a Sysmac Studio compile. " +
              $"First problem: {result.Failures[0].Message}";

    private static HashSet<string> CheckDeclarations(string[] lines, List<SysmacStCheckFailure> failures)
    {
        var declared = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var insideVar = false;
        var firstVarLine = -1;
        var declarationCount = 0;

        for (var i = 0; i < lines.Length; i++)
        {
            var text = lines[i].Trim();
            if (text.Length == 0) continue;

            if (!insideVar)
            {
                if (string.Equals(text, "VAR", StringComparison.OrdinalIgnoreCase))
                {
                    insideVar = true;
                    firstVarLine = i;
                }
                continue;
            }

            if (string.Equals(text, "END_VAR", StringComparison.OrdinalIgnoreCase))
            {
                insideVar = false;
                break;
            }

            var match = DeclarationRegex.Match(text);
            if (!match.Success)
            {
                Add(failures, i + 1, $"line inside the VAR section is not a declaration: '{Shorten(text)}'.");
                continue;
            }

            declarationCount++;
            var name = match.Groups["name"].Value;
            if (!declared.Add(name)) Add(failures, i + 1, $"'{name}' is declared twice inside the same VAR section.");
        }

        if (insideVar) Add(failures, firstVarLine + 1, "the VAR section is not closed by 'END_VAR'.");
        if (firstVarLine >= 0 && declarationCount == 0) Add(failures, firstVarLine + 1, "the VAR section declares no variable.");

        return declared;
    }

    /// <summary>
    /// Replaces comments (<c>(* ... *)</c> with nesting and <c>//</c>) and string literals with spaces so the remaining checks
    /// see code only, while line and column positions are preserved.
    /// </summary>
    private static string MaskCommentsAndStrings(string text, List<SysmacStCheckFailure> failures)
    {
        var buffer = text.ToCharArray();
        var depth = 0;
        var inString = false;
        var inLineComment = false;
        var commentStartLine = 0;
        var line = 1;

        for (var i = 0; i < buffer.Length; i++)
        {
            var c = buffer[i];
            if (c == '\n')
            {
                line++;
                inLineComment = false;
                if (depth == 0 && !inString) continue;
            }

            if (inLineComment)
            {
                if (c != '\n') buffer[i] = ' ';
                continue;
            }

            if (depth > 0)
            {
                if (c == '(' && i + 1 < buffer.Length && buffer[i + 1] == '*')
                {
                    depth++;
                    commentStartLine = commentStartLine == 0 ? line : commentStartLine;
                    buffer[i] = ' ';
                    buffer[i + 1] = ' ';
                    i++;
                    continue;
                }
                if (c == '*' && i + 1 < buffer.Length && buffer[i + 1] == ')')
                {
                    depth--;
                    buffer[i] = ' ';
                    buffer[i + 1] = ' ';
                    i++;
                    if (depth == 0) commentStartLine = 0;
                    continue;
                }
                if (c != '\n') buffer[i] = ' ';
                continue;
            }

            if (inString)
            {
                if (c == '\'')
                {
                    inString = false;
                    buffer[i] = ' ';
                    continue;
                }
                if (c != '\n') buffer[i] = ' ';
                continue;
            }

            if (c == '(' && i + 1 < buffer.Length && buffer[i + 1] == '*')
            {
                depth = 1;
                commentStartLine = line;
                buffer[i] = ' ';
                buffer[i + 1] = ' ';
                i++;
                continue;
            }
            if (c == '/' && i + 1 < buffer.Length && buffer[i + 1] == '/')
            {
                inLineComment = true;
                buffer[i] = ' ';
                buffer[i + 1] = ' ';
                i++;
                continue;
            }
            if (c == '\'')
            {
                inString = true;
                buffer[i] = ' ';
            }
        }

        if (depth > 0) Add(failures, commentStartLine, "a '(*' comment is never closed by '*)'.");
        if (inString) Add(failures, 0, "a ' string literal is never closed by '.");

        return new string(buffer);
    }

    private static void Add(List<SysmacStCheckFailure> failures, int line, string message) => failures.Add(new SysmacStCheckFailure(line, message));

    private static string Shorten(string text) => text.Length <= 60 ? text : text[..60] + "...";
}
