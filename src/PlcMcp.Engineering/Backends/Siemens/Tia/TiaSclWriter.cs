using System.Text;
using PlcMcp.Engineering.Backends;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Models;
using PlcMcp.Engineering.Projects;

namespace PlcMcp.Engineering.Backends.Siemens.Tia;

/// <summary>Result of one <see cref="TiaSclWriter.Write"/> call. <see cref="Scl"/> is UTF-8 text with LF line endings.</summary>
public sealed record TiaSclWriteResult(
    string Scl,
    string Sha256,
    string PouName,
    IReadOnlyList<LadderDiagnostic> Diagnostics)
{
    public bool HasErrors => Diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error);
}

/// <summary>
/// Lowers a vendor-neutral <see cref="LadderProgram"/> to SCL (Structured Control Language) text for TIA Portal.
/// Offline only: nothing here launches TIA Portal and nothing claims the source was imported or compiled
/// (see <see cref="VerificationEvidence"/>).
/// <para><b>Lowering rules</b> (all derived from the IR contract, none verified against a real TIA Portal):</para>
/// <list type="bullet">
/// <item>The condition feeding one terminal element is taken from <see cref="LadderConditionGraph.Reduce"/>, never
/// re-derived here, so series/parallel/bridge graphs lower exactly like the other IR consumers.</item>
/// <item><see cref="OutputCoil"/> → <c>X := cond;</c>, <see cref="NegatedCoil"/> → <c>X := NOT (cond);</c>,
/// <see cref="SetCoil"/>/<see cref="ResetCoil"/> → <c>IF cond THEN X := TRUE|FALSE; END_IF;</c>.</item>
/// <item>Timers/counters keep TIA parameter names (<c>IN/PT</c>, <c>CU/CD/PV</c>, <c>R</c>, <c>LD</c>) — the IR's
/// <c>Reset</c>/<c>Load</c> member names are PLCopen/CODESYS pin names and map to TIA's <c>R</c>/<c>LD</c>.</item>
/// <item>Edge contacts have no direct SCL operator, so one <c>R_TRIG</c>/<c>F_TRIG</c> instance per (variable, edge) is
/// synthesised (<c>Rt_*</c>/<c>Ft_*</c>) and called as <c>Rt_X(CLK := "X").Q</c>; the call is reported as an Info
/// diagnostic because it adds instances the project variable table did not declare.</item>
/// <item><see cref="Compare"/> is inlined as a comparison expression (<c>EQ/NE/GT/GE/LT/LE</c> →
/// <c>= &lt;&gt; &gt; &gt;= &lt; &lt;=</c>) instead of the synthetic BOOL flag the PLCopen writer needs.</item>
/// <item><see cref="Move"/>, <see cref="Arithmetic"/> and <see cref="FunctionBlockCall"/> are wrapped in
/// <c>IF cond THEN … END_IF;</c> to preserve the IR's "execute when In is TRUE" semantics.</item>
/// <item><see cref="VendorInstruction"/> has no SCL lowering and is rejected with an Error, never dropped silently.</item>
/// </list>
/// <para><b>Unverified:</b> whether TIA Portal accepts these sections as written. <c>PROGRAM</c> blocks (OBs) cannot
/// carry the <c>VAR_INPUT</c>/<c>VAR_OUTPUT</c> sections emitted for input/output tags; importing this text as a
/// PROGRAM requires converting them to PLC tags / a DB, or changing the block type to a FUNCTION_BLOCK. The text is
/// generated, formatted and structurally self-checked only.</para>
/// </summary>
public sealed class TiaSclWriter
{
    public const string FileExtension = ".scl";

    private static readonly Dictionary<string, string> TypeNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["BOOL"] = "Bool", ["BYTE"] = "Byte", ["WORD"] = "Word", ["DWORD"] = "DWord", ["LWORD"] = "LWord",
        ["SINT"] = "SInt", ["INT"] = "Int", ["DINT"] = "DInt", ["LINT"] = "LInt",
        ["USINT"] = "USInt", ["UINT"] = "UInt", ["UDINT"] = "UDInt", ["ULINT"] = "ULInt",
        ["REAL"] = "Real", ["LREAL"] = "LReal", ["TIME"] = "Time", ["LTIME"] = "LTime",
        ["DATE"] = "Date", ["TOD"] = "Time_Of_Day", ["TIME_OF_DAY"] = "Time_Of_Day",
        ["DT"] = "Date_And_Time", ["DATE_AND_TIME"] = "Date_And_Time",
        ["STRING"] = "String", ["WSTRING"] = "WString", ["CHAR"] = "Char", ["WCHAR"] = "WChar",
        ["BIT"] = "Bool"
    };

    private static readonly Dictionary<string, string> Comparators = new(StringComparer.OrdinalIgnoreCase)
    {
        ["EQ"] = "=", ["NE"] = "<>", ["GT"] = ">", ["GE"] = ">=", ["LT"] = "<", ["LE"] = "<="
    };

    private static readonly Dictionary<string, string> Arithmetic = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ADD"] = "+", ["SUB"] = "-", ["MUL"] = "*", ["DIV"] = "/", ["MOD"] = "MOD"
    };

    public TiaSclWriteResult Write(EngineeringProject project, LadderProgram program, TiaPortalWriteOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(program);
        options ??= new TiaPortalWriteOptions();

        var diagnostics = new List<LadderDiagnostic>();
        var pouName = options.ResolvePouName(program.ProgramId);
        var edges = EdgeHelpers.Collect(program, project.Variables, diagnostics);
        var lines = new List<string>();

        WriteHeader(lines, program, options);
        WriteInterface(lines, project.Variables, edges);
        lines.Add("BEGIN");
        foreach (var network in program.Networks) WriteNetwork(lines, network, edges, diagnostics);
        lines.Add("END_PROGRAM");
        lines.Add("");

        var text = string.Join("\n", lines);
        return new TiaSclWriteResult(text, LadderArtifactWriter.Sha256Hex(text), pouName, diagnostics);
    }

    // ---- sections ------------------------------------------------------------------------------------------------

    private static void WriteHeader(List<string> lines, LadderProgram program, TiaPortalWriteOptions options)
    {
        lines.Add("(*");
        lines.Add("  PLCmcp generated SCL source for Siemens TIA Portal (S7-1200 / S7-1500).");
        lines.Add($"  Program id : {TiaIdentifiers.SingleLine(program.ProgramId)}");
        lines.Add($"  Author     : {TiaIdentifiers.SingleLine(options.Author)}");
        lines.Add("  Status     : GENERATED and structurally self-checked only - NOT imported into TIA Portal,");
        lines.Add("               NOT compiled by TIA Portal, NOT verified on a device. Unverified offline artifact.");
        lines.Add("  Sections   : VAR_INPUT / VAR_OUTPUT assume a function-block style interface; importing this text");
        lines.Add("               as a PROGRAM (OB) requires converting them to PLC tags / a DB. Not validated.");
        lines.Add("*)");
        lines.Add($"PROGRAM \"{options.ResolvePouName(program.ProgramId)}\"");
        var title = TiaIdentifiers.SingleLine(options.SclTitle ?? program.Title);
        if (title.Length > 0) lines.Add($"TITLE = '{title.Replace('\'', '\u2019')}'");
        lines.Add("VERSION : 0.1");
        lines.Add("");
    }

    private static void WriteInterface(List<string> lines, IReadOnlyList<VariableDefinition> variables,
        EdgeHelpers edges)
    {
        AddSection("VAR_INPUT", variables.Where(v => v.Kind == VariableKind.Input), constant: false);
        AddSection("VAR_OUTPUT", variables.Where(v => v.Kind == VariableKind.Output), constant: false);
        AddSection("VAR", variables.Where(v => v.Kind is VariableKind.Internal or VariableKind.Instance), constant: false);
        AddSection("VAR", variables.Where(v => v.Kind == VariableKind.Constant), constant: true);
        if (edges.Declarations.Count > 0)
        {
            lines.Add("VAR");
            foreach (var (name, type) in edges.Declarations)
                lines.Add($"    {TiaIdentifiers.Quote(name)} : {type};   // PLCmcp: synthesised edge detection instance");
            lines.Add("END_VAR");
            lines.Add("");
        }

        void AddSection(string header, IEnumerable<VariableDefinition> members, bool constant)
        {
            var list = members.ToList();
            if (list.Count == 0) return;
            lines.Add(constant ? header + " CONSTANT" : header);
            foreach (var variable in list)
            {
                var initial = string.IsNullOrWhiteSpace(variable.InitialValue) ? string.Empty : $" := {variable.InitialValue!.Trim()}";
                var comment = TiaIdentifiers.SingleLine(variable.Comment);
                var suffix = comment.Length == 0 ? string.Empty : "   // " + comment;
                lines.Add($"    {TiaIdentifiers.Quote(variable.Name)} : {MapType(variable.DataType)}{initial};{suffix}");
            }
            lines.Add("END_VAR");
            lines.Add("");
        }
    }

    private void WriteNetwork(List<string> lines, LadderNetwork network, EdgeHelpers edges, List<LadderDiagnostic> diagnostics)
    {
        var header = TiaIdentifiers.SingleLine(network.Title);
        lines.Add($"    // ---- {network.Id}{(header.Length == 0 ? string.Empty : ": " + header)}");
        var comment = TiaIdentifiers.SingleLine(network.Comment);
        if (comment.Length > 0) lines.Add($"    // {comment}");
        foreach (var rungComment in network.Elements.OfType<RungComment>())
        {
            var text = TiaIdentifiers.SingleLine(rungComment.Text);
            if (text.Length > 0) lines.Add($"    // {text}");
        }

        var terminals = network.Elements
            .Where(e => e is not PowerRailRight && LadderIrSchema.IsTerminal(e))
            .ToList();
        if (terminals.Count == 0)
        {
            diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Info, TiaDiagnostics.NetworkWithoutTerminal,
                $"Network '{network.Id}' has no terminal element (coil/block), so no SCL statement was emitted for it.",
                network.Id));
            lines.Add("    // (no terminal element in this network: nothing to assign)");
            return;
        }

        foreach (var terminal in terminals)
        {
            var reduction = LadderConditionGraph.Reduce(network, terminal);
            diagnostics.AddRange(reduction.Diagnostics);
            WriteStatement(lines, terminal, reduction.Condition, network, edges, diagnostics);
        }
    }

    private void WriteStatement(List<string> lines, LadderElement element, LadderCondition condition,
        LadderNetwork network, EdgeHelpers edges, List<LadderDiagnostic> diagnostics)
    {
        var conditionText = Render(condition, edges, network, diagnostics);

        switch (element)
        {
            case OutputCoil coil:
                Add(1, $"{TiaIdentifiers.Reference(coil.Variable ?? string.Empty)} := {conditionText};");
                break;
            case NegatedCoil coil:
                Add(1, $"{TiaIdentifiers.Reference(coil.Variable ?? string.Empty)} := NOT ({conditionText});");
                break;
            case SetCoil coil:
                AddIf(coil.Variable, "TRUE");
                break;
            case ResetCoil coil:
                AddIf(coil.Variable, "FALSE");
                break;
            case TimerOn timer:
                Add(1, $"{Instance(timer.Instance)}(IN := {conditionText}, PT := {Value(timer.Preset)});");
                break;
            case TimerOff timer:
                Add(1, $"{Instance(timer.Instance)}(IN := {conditionText}, PT := {Value(timer.Preset)});");
                break;
            case TimerPulse timer:
                Add(1, $"{Instance(timer.Instance)}(IN := {conditionText}, PT := {Value(timer.Preset)});");
                break;
            case CounterUp counter:
                Add(1, $"{Instance(counter.Instance)}(CU := {conditionText}{(counter.Reset is null ? string.Empty : $", R := {Value(counter.Reset)}")}, PV := {Value(counter.Preset)});");
                break;
            case CounterDown counter:
                Add(1, $"{Instance(counter.Instance)}(CD := {conditionText}{(counter.Load is null ? string.Empty : $", LD := {Value(counter.Load)}")}, PV := {Value(counter.Preset)});");
                break;
            case CounterUpDown counter:
                var extras = new StringBuilder();
                if (counter.CountDown is not null) extras.Append($", CD := {Value(counter.CountDown)}");
                if (counter.Reset is not null) extras.Append($", R := {Value(counter.Reset)}");
                if (counter.Load is not null) extras.Append($", LD := {Value(counter.Load)}");
                Add(1, $"{Instance(counter.Instance)}(CU := {conditionText}{extras}, PV := {Value(counter.Preset)});");
                break;
            case Move move:
                AddIfExpression($"{TiaIdentifiers.Reference(move.Target)} := {Value(move.Source)};");
                break;
            case Arithmetic arithmetic:
                AddIfExpression($"{TiaIdentifiers.Reference(arithmetic.Target)} := {Value(arithmetic.OperandA)} {BinaryOperator(arithmetic.Operator)} {Value(arithmetic.OperandB)};");
                break;
            case FunctionBlockCall call:
                var arguments = string.Join(", ", call.Arguments
                    .OrderBy(a => a.Key, StringComparer.Ordinal)
                    .Select(a => $"{TiaIdentifiers.Quote(a.Key)} := {Value(a.Value)}"));
                AddIfExpression($"{Instance(call.Instance)}({arguments});");
                break;
            case VendorInstruction vendor:
                diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Error, TiaDiagnostics.NoSclRepresentation,
                    $"VendorInstruction '{vendor.InstructionCode}' (vendor '{vendor.Vendor}') has no SCL lowering and was not emitted.",
                    network.Id, vendor.Id));
                Add(1, $"// REJECTED: VendorInstruction {TiaIdentifiers.SingleLine(vendor.InstructionCode)} (vendor {TiaIdentifiers.SingleLine(vendor.Vendor)}) has no SCL representation.");
                break;
            default:
                diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Error, TiaDiagnostics.NoSclRepresentation,
                    $"Element kind '{LadderIrSchema.KindOf(element)}' has no SCL lowering and was not emitted.",
                    network.Id, element.Id));
                Add(1, $"// REJECTED: element kind {LadderIrSchema.KindOf(element)} has no SCL representation.");
                break;
        }

        return;

        void Add(int depth, string statement) => lines.Add(new string(' ', depth * 4) + statement);

        // A condition that reduced to a constant needs no IF: emitting "IF TRUE THEN" would be noise and
        // emitting "IF FALSE THEN ... END_IF;" would be dead code the reader has to decode.
        void AddIf(string? target, string value)
            => AddConditional($"{TiaIdentifiers.Reference(target ?? string.Empty)} := {value};");

        void AddIfExpression(string assignment) => AddConditional(assignment);

        void AddConditional(string assignment)
        {
            switch (conditionText)
            {
                case "TRUE":
                    Add(1, assignment);
                    return;
                case "FALSE":
                    Add(1, "// condition is constant FALSE: no statement emitted.");
                    return;
                default:
                    Add(1, $"IF {conditionText} THEN");
                    Add(2, assignment);
                    Add(1, "END_IF;");
                    return;
            }
        }
    }

    // ---- expressions ---------------------------------------------------------------------------------------------

    private string Render(LadderCondition condition, EdgeHelpers edges, LadderNetwork network,
        List<LadderDiagnostic> diagnostics)
    {
        switch (condition)
        {
            case ConstCondition constant:
                return constant.Value ? "TRUE" : "FALSE";
            case ContactCondition contact:
                if (string.IsNullOrWhiteSpace(contact.Variable))
                {
                    diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Error, TiaDiagnostics.NoSclRepresentation,
                        "A contact without a variable has no SCL lowering; rendered as FALSE.", network.Id));
                    return "FALSE";
                }
                return contact.Form switch
                {
                    ContactForm.NormallyOpen => TiaIdentifiers.Reference(contact.Variable),
                    ContactForm.NormallyClosed => "NOT " + TiaIdentifiers.Reference(contact.Variable),
                    ContactForm.RisingEdge => edges.Rising(contact.Variable),
                    ContactForm.FallingEdge => edges.Falling(contact.Variable),
                    _ => TiaIdentifiers.Reference(contact.Variable)
                };
            case CompareCondition compare:
                return $"{Value(compare.OperandA)} {Comparator(compare.Operator)} {Value(compare.OperandB)}";
            case NotCondition not:
                return "NOT (" + Render(not.Inner, edges, network, diagnostics) + ")";
            case AndCondition and:
                return string.Join(" AND ", and.Terms.Select(t => t is OrCondition
                    ? "(" + Render(t, edges, network, diagnostics) + ")"
                    : Render(t, edges, network, diagnostics)));
            case OrCondition or:
                return string.Join(" OR ", or.Alternatives.Select(t => t is AndCondition
                    ? "(" + Render(t, edges, network, diagnostics) + ")"
                    : Render(t, edges, network, diagnostics)));
            default:
                return "FALSE";
        }
    }

    /// <summary>Operand rendering: literals stay literal, everything else becomes a (quoted when needed) SCL reference.</summary>
    private static string Value(string? operand)
    {
        var text = (operand ?? string.Empty).Trim();
        if (text.Length == 0) return "\"\"";
        if (text.Contains('#', StringComparison.Ordinal)) return text;                       // T#3s, 16#FF, D#2024-01-01
        if (char.IsDigit(text[0]) || text[0] is '-' or '+' or '\'' or '"') return text;     // 42, 1.5, 'text', "quoted"
        if (text.Equals("TRUE", StringComparison.OrdinalIgnoreCase) || text.Equals("FALSE", StringComparison.OrdinalIgnoreCase))
            return text.ToUpperInvariant();
        return TiaIdentifiers.Reference(text);
    }

    private static string Comparator(string @operator) => Comparators.GetValueOrDefault(@operator, @operator);

    private static string BinaryOperator(string @operator) => Arithmetic.GetValueOrDefault(@operator, @operator);

    /// <summary>Instance name of an FB call. Quoted only when it is not a valid identifier, so FB wiring stays readable.</summary>
    private static string Instance(string name) => TiaIdentifiers.Reference(name);

    public static string MapType(string dataType)
    {
        var text = (dataType ?? string.Empty).Trim();
        if (text.Length == 0) return "Bool";
        var open = text.IndexOf('[');
        if (open > 0)
        {
            var head = text[..open];
            var tail = text[open..];
            return TypeNames.TryGetValue(head, out var sized) ? sized + tail : head + tail;
        }
        return TypeNames.TryGetValue(text, out var mapped) ? mapped : text;
    }

    // ---- edge helpers --------------------------------------------------------------------------------------------

    /// <summary>Synthesised R_TRIG/F_TRIG instances, one per (variable, edge) pair, keyed by variable name.</summary>
    private sealed class EdgeHelpers
    {
        private readonly Dictionary<string, string> _rising;
        private readonly Dictionary<string, string> _falling;

        private EdgeHelpers(Dictionary<string, string> rising, Dictionary<string, string> falling,
            IReadOnlyList<(string Name, string Type)> declarations)
        {
            _rising = rising;
            _falling = falling;
            Declarations = declarations;
        }

        public IReadOnlyList<(string Name, string Type)> Declarations { get; }

        public string Rising(string variable)
            => _rising.TryGetValue(variable, out var name)
                ? $"{TiaIdentifiers.Quote(name)}(CLK := {TiaIdentifiers.Reference(variable)}).Q"
                : TiaIdentifiers.Reference(variable);

        public string Falling(string variable)
            => _falling.TryGetValue(variable, out var name)
                ? $"{TiaIdentifiers.Quote(name)}(CLK := {TiaIdentifiers.Reference(variable)}).Q"
                : TiaIdentifiers.Reference(variable);

        public static EdgeHelpers Collect(LadderProgram program, IReadOnlyList<VariableDefinition> variables,
            List<LadderDiagnostic> diagnostics)
        {
            var rising = new Dictionary<string, string>(StringComparer.Ordinal);
            var falling = new Dictionary<string, string>(StringComparer.Ordinal);
            var declarations = new List<(string Name, string Type)>();
            var used = new HashSet<string>(variables.Select(v => v.Name), StringComparer.Ordinal);

            foreach (var element in program.Networks.SelectMany(n => n.Elements))
            {
                var isRising = element is PositiveEdgeContact;
                var isFalling = element is NegativeEdgeContact;
                if (!isRising && !isFalling) continue;
                var variable = element.Variable;
                if (string.IsNullOrWhiteSpace(variable)) continue;

                var map = isRising ? rising : falling;
                if (map.ContainsKey(variable)) continue;

                var baseName = (isRising ? "Rt_" : "Ft_") + TiaIdentifiers.Sanitize(variable, "Var");
                var name = baseName;
                var counter = 2;
                while (!used.Add(name)) name = baseName + "_" + counter++;

                map[variable] = name;
                declarations.Add((name, isRising ? "R_TRIG" : "F_TRIG"));
                diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Info, TiaDiagnostics.EdgeHelperSynthesised,
                    $"Edge contact on '{variable}' needs a previous-scan value; synthesised instance '{name}' ({(isRising ? "R_TRIG" : "F_TRIG")}) was added to the VAR section.",
                    null, element.Id));
            }

            return new EdgeHelpers(rising, falling, declarations);
        }
    }
}

/// <summary>
/// Structural self-check of generated SCL text. Works on the text PLCmcp just produced — it is NOT a TIA Portal parser
/// and NOT a compiler; it only proves the block skeleton (PROGRAM/END_PROGRAM, balanced VAR/END_VAR) is present.
/// </summary>
public static class TiaSclStructureChecker
{
    public const string CheckerName = "TiaSclStructureChecker (PLCmcp internal text scan; NOT a TIA Portal compiler)";

    public static FormatCheckResult Check(string scl, string? expectedPouName = null)
    {
        var diagnostics = new List<LadderDiagnostic>();
        var lines = (scl ?? string.Empty)
            .Replace("\r\n", "\n")
            .Split('\n')
            .Select(l => l.TrimEnd())
            .ToList();

        var programLine = lines.FirstOrDefault(l => l.StartsWith("PROGRAM ", StringComparison.Ordinal));
        if (programLine is null)
            diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Error, TiaDiagnostics.SclMissingProgram,
                "Generated SCL contains no 'PROGRAM ...' header line."));
        else if (expectedPouName is not null && !programLine.Contains(expectedPouName, StringComparison.Ordinal))
            diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Error, TiaDiagnostics.SclMissingProgram,
                $"Generated SCL declares '{programLine}' but the expected POU name was '{expectedPouName}'."));

        if (!lines.Any(l => l.StartsWith("END_PROGRAM", StringComparison.Ordinal)))
            diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Error, TiaDiagnostics.SclMissingProgram,
                "Generated SCL contains no 'END_PROGRAM' line."));
        if (!lines.Any(l => l == "BEGIN"))
            diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Error, TiaDiagnostics.SclMissingProgram,
                "Generated SCL contains no 'BEGIN' keyword."));

        var sectionHeaders = lines.Count(l => l.StartsWith("VAR", StringComparison.Ordinal) && l != "END_VAR");
        var sectionEnds = lines.Count(l => l.StartsWith("END_VAR", StringComparison.Ordinal));
        if (sectionHeaders != sectionEnds)
            diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Error, TiaDiagnostics.SclUnbalancedSections,
                $"Generated SCL has {sectionHeaders} VAR section header(s) but {sectionEnds} END_VAR terminator(s)."));

        var beginIndex = lines.IndexOf("BEGIN");
        var endIndex = lines.FindIndex(l => l.StartsWith("END_PROGRAM", StringComparison.Ordinal));
        var bodyStatements = beginIndex >= 0 && endIndex > beginIndex
            ? lines.Skip(beginIndex + 1).Take(endIndex - beginIndex - 1)
                .Count(l => l.Trim().Length > 0 && !l.TrimStart().StartsWith("//", StringComparison.Ordinal))
            : 0;
        if (bodyStatements == 0)
            diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Warning, TiaDiagnostics.SclEmptyBody,
                "Generated SCL has no statement between BEGIN and END_PROGRAM."));

        var passed = diagnostics.All(d => d.Severity != DiagnosticSeverity.Error);
        var summary = passed
            ? $"SCL skeleton OK: PROGRAM \"{expectedPouName ?? "?"}\" … END_PROGRAM, {sectionHeaders} VAR section(s) balanced, {bodyStatements} body statement(s). Vendor compilation NOT performed."
            : $"SCL skeleton check failed with {diagnostics.Count(d => d.Severity == DiagnosticSeverity.Error)} error(s).";
        return new FormatCheckResult(passed, CheckerName, diagnostics, summary);
    }
}
