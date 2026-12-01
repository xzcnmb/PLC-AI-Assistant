using System.Globalization;
using System.Text.RegularExpressions;
using PlcMcp.Engineering.Backends;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Models;
using PlcMcp.Engineering.Projects;

namespace PlcMcp.Engineering.Generators.Text;

/// <summary>
/// Options of <see cref="LadderToStGenerator.Generate"/>. Defaults produce one CODESYS-compatible
/// <c>PROGRAM</c> POU named <c>Main</c> with a <c>VAR</c> block, LF line endings and 4-space indentation.
/// </summary>
public sealed record LadderToStOptions
{
    /// <summary>Name of the generated program POU (must be an IEC 61131-3 identifier).</summary>
    public string PouName { get; init; } = "Main";

    /// <summary>Title written into the header comment. Defaults to <see cref="LadderProgram.Title"/>.</summary>
    public string? Title { get; init; }

    /// <summary>Emit the leading block comment (generator, program id, IR version, honesty note).</summary>
    public bool EmitHeader { get; init; } = true;

    /// <summary>Emit <c>VAR</c>/<c>VAR_INPUT</c>/<c>VAR_OUTPUT</c>/<c>VAR CONSTANT</c> declarations.</summary>
    public bool EmitVariableDeclarations { get; init; } = true;

    /// <summary>Emit one block comment per network (id, title, comment) and the <see cref="RungComment"/> texts.</summary>
    public bool EmitNetworkComments { get; init; } = true;

    /// <summary>One indentation level. Must be spaces or tabs only.</summary>
    public string IndentUnit { get; init; } = "    ";
}

/// <summary>Result of one <see cref="LadderToStGenerator.Generate"/> call. <see cref="Text"/> is LF-terminated ST source.</summary>
public sealed record LadderToStResult(
    string Text,
    string PouName,
    IReadOnlyList<LadderDiagnostic> Diagnostics)
{
    public bool HasErrors => Diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error);

    /// <summary>Lowercase hex SHA-256 of <see cref="Text"/> (same convention as every other generated artifact).</summary>
    public string Sha256 => LadderArtifactWriter.Sha256Hex(Text);
}

/// <summary>
/// Writes a vendor-neutral <see cref="LadderProgram"/> as IEC 61131-3 Structured Text (ST), in the dialect CODESYS V3
/// accepts. Offline text generation only: nothing here claims the text was imported, compiled or verified by a vendor tool.
/// <para>
/// <b>Shape of the output:</b> one <c>PROGRAM … END_PROGRAM</c> POU; an optional header comment; optional variable
/// declarations; then one block per network, top to bottom (network order and, inside a network, element order — network
/// order is the PLC scan order, so it is preserved exactly).
/// </para>
/// <para>
/// <b>Network body:</b> the condition comes from <see cref="LadderConditionGraph.ReduceAll"/> — the same reduction the
/// renderer and the other exporters use. Ordinary coils assign <c>Variable := condition;</c> on every scan,
/// including FALSE; set/reset coils and guarded actions use <c>IF condition THEN action; END_IF;</c>.
/// </para>
/// <list type="bullet">
/// <item><see cref="NegatedCoil"/> (<c>(/)</c>) is emitted as <c>Variable := NOT (…);</c>. The negated coil holds the
/// INVERSE of the rung, so it cannot be expressed as an <c>IF</c> that only writes on a conducting rung.</item>
/// <item>Timers (<see cref="TimerOn"/>/<see cref="TimerOff"/>/<see cref="TimerPulse"/>) and counters
/// (<see cref="CounterUp"/>/<see cref="CounterDown"/>/<see cref="CounterUpDown"/>) are called UNCONDITIONALLY with the rung
/// condition wired to their BOOL input (<c>IN</c>, <c>CU</c>, <c>CD</c>). Wrapping such a call in <c>IF … THEN</c> would
/// latch the input TRUE and stop <c>ET</c> from resetting / stop edge counting between scans — a behavioural bug, not a
/// style choice. Instance/member names are the standard IEC ones (<c>Q</c>, <c>ET</c>, <c>CV</c>, <c>QU</c>, <c>QD</c>)
/// taken from <see cref="LadderIrSchema.InstanceMembers"/>.</item>
/// <item><see cref="Move"/>, <see cref="Arithmetic"/> and <see cref="FunctionBlockCall"/> are "execute when In is TRUE",
/// so they stay inside <c>IF … THEN</c>.</item>
/// <item><see cref="VendorInstruction"/> has no ST equivalent: it is rejected with an Error diagnostic and replaced by a
/// comment, never silently dropped.</item>
/// </list>
/// <para>
/// <b>Conditions:</b> <see cref="ConditionText"/> is the ST counterpart of <see cref="LadderConditionText.ToText"/> and
/// formats identically, with one deliberate difference: IR comparison tokens (<c>EQ</c>, <c>NE</c>, <c>GT</c>,
/// <c>GE</c>, <c>LT</c>, <c>LE</c>) are translated to the ST operators (<c>=</c>, <c>&lt;&gt;</c>, <c>&gt;</c>,
/// <c>&gt;=</c>, <c>&lt;</c>, <c>&lt;=</c>) because the IR tokens do not compile. Operators that already are ST operators
/// pass through unchanged, so the two functions agree verbatim on such conditions.
/// </para>
/// <para>
/// <b>Edge contacts:</b> <see cref="PositiveEdgeContact"/>/<see cref="NegativeEdgeContact"/> are emitted as
/// <c>R_EDGE(x)</c>/<c>F_EDGE(x)</c> (same text as <see cref="LadderConditionText.ToText"/>). These helpers are NOT
/// generated here: the target project must supply them (<c>R_TRIG</c>/<c>F_TRIG</c> based functions or vendor crossing
/// functions). An Info diagnostic (GEN-ST-004) is reported when a program uses edge contacts.
/// </para>
/// Diagnostic codes: <c>GEN-ST-001</c> element kind without ST form (error), <c>-002</c> element missing a required field
/// or a broken condition (error), <c>-003</c> unknown compare/arithmetic operator emitted verbatim (warning), <c>-004</c>
/// edge helper required (info), <c>-005</c> IR schema version mismatch (warning), <c>-006</c> POU name not an IEC
/// identifier, sanitised (error), <c>-007</c> variable-table entry not an IEC identifier, not declared (warning).
/// Diagnostics raised by the condition reduction (<c>LDR-210</c>, <c>LDR-211</c>, <c>LDR-212</c>) are passed through
/// unchanged, and a terminal whose rung has no conducting path is skipped instead of emitting a bogus statement.
/// </summary>
public sealed class LadderToStGenerator
{
    public const string DiagnosticPrefix = "GEN-ST-";

    /// <summary>Artifact kind reported by <see cref="WriteFile"/>.</summary>
    public const string ArtifactKind = "structured-text";

    /// <summary>Default file name of <see cref="WriteFile"/> (CODESYS stores ST POUs in <c>.st</c> exports).</summary>
    public const string DefaultFileName = "Main.st";

    /// <summary>
    /// IEC 61131-3 ST function-block type name of every timer/counter element kind. The keys are exactly the kinds that
    /// expose instance members in <see cref="LadderIrSchema.InstanceMembers"/>, so member reads (<c>.Q</c>, <c>.ET</c>,
    /// <c>.CV</c>, <c>.QU</c>, <c>.QD</c>) stay consistent with the declarations emitted here.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string> BlockTypes = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [nameof(TimerOn)] = "TON",
        [nameof(TimerOff)] = "TOF",
        [nameof(TimerPulse)] = "TP",
        [nameof(CounterUp)] = "CTU",
        [nameof(CounterDown)] = "CTD",
        [nameof(CounterUpDown)] = "CTUD"
    };

    /// <summary>See <see cref="BlockTypes"/>; exposed so callers can declare the same types outside the generated POU.</summary>
    public static IReadOnlyDictionary<string, string> FunctionBlockTypeNames => BlockTypes;

    /// <summary>IR comparison token → IEC 61131-3 ST operator. Tokens that already are ST operators map to themselves.</summary>
    private static readonly IReadOnlyDictionary<string, string> ComparisonOperators = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["EQ"] = "=", ["NE"] = "<>", ["GT"] = ">", ["GE"] = ">=", ["LT"] = "<", ["LE"] = "<=",
        ["="] = "=", ["<>"] = "<>", [">"] = ">", [">="] = ">=", ["<"] = "<", ["<="] = "<="
    };

    /// <summary>IR arithmetic operator → IEC 61131-3 ST operator.</summary>
    private static readonly IReadOnlyDictionary<string, string> ArithmeticOperators = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["ADD"] = "+", ["SUB"] = "-", ["MUL"] = "*", ["DIV"] = "/", ["MOD"] = "MOD"
    };

    private static readonly Regex IdentifierChars = new("[^A-Za-z0-9_]", RegexOptions.Compiled);

    private enum VariableSection { Input, Output, Local, Constant }

    private sealed record DeclaredVariable(string Name, string DataType, VariableSection Section, string? InitialValue);

    /// <summary>Generates the ST POU for <paramref name="program"/>.</summary>
    /// <param name="program">Ladder IR to translate. Networks are emitted in list order.</param>
    /// <param name="variables">Optional project variable table; when supplied it drives the declarations (names, types,
    /// directions, initial values). When null/empty the declarations are synthesised from the IR: <c>BOOL</c> for
    /// contacts/coils and the standard FB type for timer/counter instances.</param>
    /// <param name="options">Naming/style options; defaults are CODESYS-compatible.</param>
    public LadderToStResult Generate(
        LadderProgram program,
        IReadOnlyList<VariableDefinition>? variables = null,
        LadderToStOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(program);
        options ??= new LadderToStOptions();

        var diagnostics = new List<LadderDiagnostic>();

        if (!string.Equals(program.SchemaVersion, LadderIrSchema.Version, StringComparison.Ordinal))
            diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Warning, DiagnosticPrefix + "005",
                $"IR schema version '{program.SchemaVersion}' differs from '{LadderIrSchema.Version}' the ST generator was built against; emitted anyway."));

        if (program.Networks.SelectMany(n => n.Elements).Any(e => e is PositiveEdgeContact or NegativeEdgeContact))
            diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Info, DiagnosticPrefix + "004",
                "Edge contacts are emitted as R_EDGE()/F_EDGE() calls; the target project must supply these helper functions (R_TRIG/F_TRIG based) for the text to compile."));

        var pouName = IdentifierOrFallback(options.PouName, "POU name", diagnostics);

        var lines = new List<string>();
        if (options.EmitHeader) AddHeader(lines, program, options, pouName);
        lines.Add($"PROGRAM {pouName}");
        if (options.EmitVariableDeclarations) AddDeclarations(lines, program, variables, options, diagnostics);

        var body = BuildBody(program, options, diagnostics);
        if (body.Count > 0)
        {
            lines.Add(string.Empty);
            lines.AddRange(body);
        }

        lines.Add(string.Empty);
        lines.Add("END_PROGRAM");

        var text = LadderArtifactWriter.NormalizeLineEndings(string.Join("\n", lines)) + "\n";
        return new LadderToStResult(text, pouName, diagnostics);
    }

    /// <summary>Generates the ST text and writes it with the shared UTF-8-no-BOM/LF artifact writer.</summary>
    public ArtifactResult WriteFile(
        LadderProgram program,
        string outputDirectory,
        string? relativePath = null,
        IReadOnlyList<VariableDefinition>? variables = null,
        LadderToStOptions? options = null)
    {
        var result = Generate(program, variables, options);
        // Default file name follows the POU that was actually emitted (the name may have been sanitised).
        return LadderArtifactWriter.WriteUtf8(outputDirectory, relativePath ?? result.PouName + ".st", result.Text, ArtifactKind);
    }

    /// <summary>
    /// ST text of a condition tree produced by <see cref="LadderConditionGraph.ReduceAll"/>. Formatting rules are identical
    /// to <see cref="LadderConditionText.ToText"/> (same precedence/parenthesis policy, same <c>R_EDGE</c>/<c>F_EDGE</c>
    /// spelling); comparison tokens are the only difference — see the class remarks.
    /// </summary>
    public static string ConditionText(LadderCondition condition) => condition switch
    {
        ConstCondition constant => constant.Value ? "TRUE" : "FALSE",
        ContactCondition contact => contact.Form switch
        {
            ContactForm.NormallyOpen => contact.Variable,
            ContactForm.NormallyClosed => $"NOT {contact.Variable}",
            ContactForm.RisingEdge => $"R_EDGE({contact.Variable})",
            ContactForm.FallingEdge => $"F_EDGE({contact.Variable})",
            _ => contact.Variable
        },
        CompareCondition compare => $"{compare.OperandA} {ComparisonOperatorText(compare.Operator)} {compare.OperandB}",
        NotCondition not => $"NOT ({ConditionText(not.Inner)})",
        AndCondition and => string.Join(" AND ", and.Terms.Select(t => t is OrCondition ? $"({ConditionText(t)})" : ConditionText(t))),
        OrCondition or => string.Join(" OR ", or.Alternatives.Select(t => t is AndCondition ? $"({ConditionText(t)})" : ConditionText(t))),
        _ => "?"
    };

    /// <summary>ST operator of an IR comparison token; unknown tokens are returned unchanged.</summary>
    public static string ComparisonOperatorText(string? @operator)
        => !string.IsNullOrWhiteSpace(@operator) && ComparisonOperators.TryGetValue(@operator.Trim(), out var st) ? st : (@operator ?? string.Empty).Trim();

    // ---- header / declarations -----------------------------------------------------------------------------------

    private static void AddHeader(List<string> lines, LadderProgram program, LadderToStOptions options, string pouName)
    {
        lines.Add("(*");
        lines.Add("Ladder IR -> Structured Text (ST)");
        lines.Add($"POU      : {pouName}");
        if (!string.IsNullOrWhiteSpace(program.ProgramId)) lines.Add($"Program  : {Comment(program.ProgramId)}");
        var title = options.Title ?? program.Title;
        if (!string.IsNullOrWhiteSpace(title)) lines.Add($"Title    : {Comment(title)}");
        lines.Add($"Source   : ladder IR {program.SchemaVersion}, {program.Networks.Count} network(s)");
        lines.Add("Generated by PlcMcp LadderToStGenerator. Offline text generation only: the output was NOT compiled or verified against a vendor tool.");
        lines.Add("*)");
    }

    private static void AddDeclarations(
        List<string> lines,
        LadderProgram program,
        IReadOnlyList<VariableDefinition>? variables,
        LadderToStOptions options,
        List<LadderDiagnostic> diagnostics)
    {
        var declared = variables is { Count: > 0 }
            ? FromVariableTable(variables, diagnostics)
            : FromIr(program);

        foreach (var section in new[] { VariableSection.Input, VariableSection.Output, VariableSection.Local, VariableSection.Constant })
        {
            var members = declared.Where(d => d.Section == section).ToList();
            if (members.Count == 0) continue;
            lines.Add(section switch
            {
                VariableSection.Input => "VAR_INPUT",
                VariableSection.Output => "VAR_OUTPUT",
                VariableSection.Constant => "VAR CONSTANT",
                _ => "VAR"
            });
            foreach (var member in members)
            {
                var initial = string.IsNullOrEmpty(member.InitialValue) ? string.Empty : $" := {member.InitialValue}";
                lines.Add($"{options.IndentUnit}{member.Name} : {member.DataType}{initial};");
            }
            lines.Add("END_VAR");
        }
    }

    private static List<DeclaredVariable> FromVariableTable(IReadOnlyList<VariableDefinition> variables, List<LadderDiagnostic> diagnostics)
    {
        var result = new List<DeclaredVariable>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var variable in variables)
        {
            if (string.IsNullOrWhiteSpace(variable.Name) || string.IsNullOrWhiteSpace(variable.DataType)) continue;
            if (!LadderConditionGraph.IsIdentifier(variable.Name))
            {
                diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Warning, DiagnosticPrefix + "007",
                    $"Variable '{variable.Name}' is not a valid IEC 61131-3 identifier and was not declared."));
                continue;
            }
            if (!seen.Add(variable.Name)) continue;
            var section = variable.Kind switch
            {
                VariableKind.Input => VariableSection.Input,
                VariableKind.Output => VariableSection.Output,
                VariableKind.Constant => VariableSection.Constant,
                _ => VariableSection.Local
            };
            result.Add(new DeclaredVariable(variable.Name, variable.DataType.Trim(), section, InitialValueText(variable)));
        }
        return result;
    }

    /// <summary>Typed initial value as ST literal text; unparseable values are dropped rather than guessed.</summary>
    private static string? InitialValueText(VariableDefinition variable)
    {
        if (string.IsNullOrWhiteSpace(variable.InitialValue)) return null;
        if (!LadderValue.TryParse(variable.InitialValue, variable.DataType, out var value)) return null;
        return value.Kind switch
        {
            LadderValueKind.Bool => value.BoolValue ? "TRUE" : "FALSE",
            LadderValueKind.Int => value.IntValue.ToString(CultureInfo.InvariantCulture),
            LadderValueKind.Real => value.RealValue.ToString("R", CultureInfo.InvariantCulture),
            LadderValueKind.Time => value.ToText(),
            LadderValueKind.Text => $"'{value.TextValue}'",
            _ => null
        };
    }

    /// <summary>Declarations synthesised from the IR: BOOL tags for contacts/coils, the standard FB type for instances.</summary>
    private static List<DeclaredVariable> FromIr(LadderProgram program)
    {
        var result = new List<DeclaredVariable>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void Add(string? name, string dataType)
        {
            if (string.IsNullOrWhiteSpace(name)) return;
            var trimmed = name.Trim();
            if (trimmed.Contains('.') || !LadderConditionGraph.IsIdentifier(trimmed)) return;
            if (!seen.Add(trimmed)) return;
            result.Add(new DeclaredVariable(trimmed, dataType, VariableSection.Local, null));
        }

        foreach (var element in program.Networks.SelectMany(n => n.Elements))
        {
            switch (element)
            {
                case NormallyOpenContact or NormallyClosedContact or PositiveEdgeContact or NegativeEdgeContact:
                    Add(element.Variable, "BOOL");
                    break;
                case OutputCoil or SetCoil or ResetCoil or NegatedCoil:
                    Add(element.Variable, "BOOL");
                    break;
                case TimerOn or TimerOff or TimerPulse or CounterUp or CounterDown or CounterUpDown:
                    Add(InstanceOf(element), BlockTypes[LadderIrSchema.KindOf(element)]);
                    break;
            }
        }
        return result;
    }

    // ---- body ------------------------------------------------------------------------------------------------------

    private static List<string> BuildBody(LadderProgram program, LadderToStOptions options, List<LadderDiagnostic> diagnostics)
    {
        var blocks = new List<List<string>>();
        foreach (var network in program.Networks)
        {
            var block = BuildNetwork(network, options, diagnostics);
            if (block.Count > 0) blocks.Add(block);
        }

        var lines = new List<string>();
        foreach (var block in blocks)
        {
            if (lines.Count > 0) lines.Add(string.Empty);
            lines.AddRange(block);
        }
        return lines;
    }

    private static List<string> BuildNetwork(LadderNetwork network, LadderToStOptions options, List<LadderDiagnostic> diagnostics)
    {
        var block = new List<string>();

        if (options.EmitNetworkComments)
        {
            block.Add(string.IsNullOrWhiteSpace(network.Title)
                ? $"(* {Comment(network.Id)} *)"
                : $"(* {Comment(network.Id)}: {Comment(network.Title)} *)");
            if (!string.IsNullOrWhiteSpace(network.Comment)) block.Add($"(* {Comment(network.Comment)} *)");
        }

        foreach (var rungComment in network.Elements.OfType<RungComment>())
            if (!string.IsNullOrWhiteSpace(rungComment.Text)) block.Add($"(* {Comment(rungComment.Text)} *)");

        foreach (var compare in network.Elements.OfType<Compare>())
            if (!ComparisonOperators.ContainsKey((compare.Operator ?? string.Empty).Trim()))
                diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Warning, DiagnosticPrefix + "003",
                    $"Comparison operator '{compare.Operator}' is not an IEC 61131-3 ST operator; it is emitted verbatim and probably will not compile.",
                    network.Id, compare.Id));

        foreach (var (terminal, reduction) in LadderConditionGraph.ReduceAll(network))
        {
            diagnostics.AddRange(reduction.Diagnostics);

            // A rung without a conducting path (LDR-210/211) has no honest ST form: skip it rather than emit "IF FALSE".
            if (reduction.Diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error)) continue;

            var problem = ConditionProblem(reduction.Condition);
            if (problem != null)
            {
                diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Error, DiagnosticPrefix + "002",
                    $"Element '{terminal.Id}' ({LadderIrSchema.KindOf(terminal)}) cannot be emitted: {problem}.",
                    network.Id, terminal.Id));
                continue;
            }

            var statement = BuildStatement(network, terminal, reduction.Condition, options, diagnostics);
            if (statement == null) continue;
            foreach (var line in statement) block.Add(options.IndentUnit + line);
        }

        return block;
    }

    private static List<string>? BuildStatement(
        LadderNetwork network,
        LadderElement terminal,
        LadderCondition condition,
        LadderToStOptions options,
        List<LadderDiagnostic> diagnostics)
    {
        var ind = options.IndentUnit;
        var text = ConditionText(condition);

        List<string> IfThen(string action) => [$"IF {text} THEN", ind + action, "END_IF;"];

        switch (terminal)
        {
            case OutputCoil coil:
            {
                var variable = Required(coil.Variable, coil, "variable", network, diagnostics);
                return variable == null ? null : [$"{variable} := {text};"];
            }
            case SetCoil coil:
            {
                var variable = Required(coil.Variable, coil, "variable", network, diagnostics);
                return variable == null ? null : IfThen($"{variable} := TRUE;");
            }
            case ResetCoil coil:
            {
                var variable = Required(coil.Variable, coil, "variable", network, diagnostics);
                return variable == null ? null : IfThen($"{variable} := FALSE;");
            }
            case NegatedCoil coil:
            {
                // (/) holds the INVERSE of the rung, so an IF that only writes on a conducting rung cannot express it.
                var variable = Required(coil.Variable, coil, "variable", network, diagnostics);
                if (variable == null) return null;
                var operand = IsAtomic(condition) ? text : $"({text})";
                return [$"{variable} := NOT {operand};"];
            }
            case TimerOn timer:
                return TimerCall(network, timer, timer.Instance, timer.Preset, text, diagnostics);
            case TimerOff timer:
                return TimerCall(network, timer, timer.Instance, timer.Preset, text, diagnostics);
            case TimerPulse timer:
                return TimerCall(network, timer, timer.Instance, timer.Preset, text, diagnostics);
            case CounterUp counter:
            {
                var instance = Required(counter.Instance, counter, "instance", network, diagnostics);
                var preset = Required(counter.Preset, counter, "preset", network, diagnostics);
                return instance == null || preset == null
                    ? null
                    : [$"{instance}(CU := {text}, RESET := {Inline(counter.Reset)}, PV := {preset});"];
            }
            case CounterDown counter:
            {
                var instance = Required(counter.Instance, counter, "instance", network, diagnostics);
                var preset = Required(counter.Preset, counter, "preset", network, diagnostics);
                return instance == null || preset == null
                    ? null
                    : [$"{instance}(CD := {text}, LOAD := {Inline(counter.Load)}, PV := {preset});"];
            }
            case CounterUpDown counter:
            {
                var instance = Required(counter.Instance, counter, "instance", network, diagnostics);
                var preset = Required(counter.Preset, counter, "preset", network, diagnostics);
                return instance == null || preset == null
                    ? null
                    : [$"{instance}(CU := {text}, CD := {Inline(counter.CountDown)}, RESET := {Inline(counter.Reset)}, " +
                       $"LOAD := {Inline(counter.Load)}, PV := {preset});"];
            }
            case Move move:
            {
                var target = Required(move.Target, move, "target", network, diagnostics);
                var source = Required(move.Source, move, "source", network, diagnostics);
                return target == null || source == null ? null : IfThen($"{target} := {source};");
            }
            case Arithmetic arithmetic:
            {
                var target = Required(arithmetic.Target, arithmetic, "target", network, diagnostics);
                var operandA = Required(arithmetic.OperandA, arithmetic, "operandA", network, diagnostics);
                var operandB = Required(arithmetic.OperandB, arithmetic, "operandB", network, diagnostics);
                if (target == null || operandA == null || operandB == null) return null;
                if (!ArithmeticOperators.TryGetValue((arithmetic.Operator ?? string.Empty).Trim(), out var op))
                {
                    diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Warning, DiagnosticPrefix + "003",
                        $"Arithmetic operator '{arithmetic.Operator}' is not ADD/SUB/MUL/DIV/MOD; it is emitted verbatim and probably will not compile.",
                        network.Id, arithmetic.Id));
                    op = (arithmetic.Operator ?? string.Empty).Trim();
                }
                return IfThen($"{target} := {operandA} {op} {operandB};");
            }
            case FunctionBlockCall call:
            {
                var instance = Required(call.Instance, call, "instance", network, diagnostics);
                if (instance == null) return null;
                // Sorted so the output is byte-stable regardless of dictionary insertion order.
                var arguments = call.Arguments
                    .OrderBy(kv => kv.Key, StringComparer.Ordinal)
                    .Select(kv => $"{kv.Key} := {kv.Value}")
                    .ToList();
                return IfThen(arguments.Count == 0 ? $"{instance}();" : $"{instance}({string.Join(", ", arguments)});");
            }
            case VendorInstruction vendor:
                diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Error, DiagnosticPrefix + "001",
                    $"Vendor instruction '{vendor.InstructionCode}' ({vendor.Vendor}) has no Structured Text equivalent; the rung was not emitted.",
                    network.Id, vendor.Id));
                return [$"(* {DiagnosticPrefix}001: vendor instruction '{Comment(vendor.InstructionCode)}' ({Comment(vendor.Vendor)}) omitted *)"];
            default:
                return null;
        }
    }

    private static List<string>? TimerCall(
        LadderNetwork network,
        LadderElement element,
        string? instance,
        string? preset,
        string conditionText,
        List<LadderDiagnostic> diagnostics)
    {
        var resolvedInstance = Required(instance, element, "instance", network, diagnostics);
        var resolvedPreset = Required(preset, element, "preset", network, diagnostics);
        // Called unconditionally: IN must be able to go FALSE so ET resets between scans.
        return resolvedInstance == null || resolvedPreset == null
            ? null
            : [$"{resolvedInstance}(IN := {conditionText}, PT := {resolvedPreset});"];
    }

    // ---- helpers ---------------------------------------------------------------------------------------------------

    private static string? InstanceOf(LadderElement element) => element switch
    {
        TimerOn timer => timer.Instance,
        TimerOff timer => timer.Instance,
        TimerPulse timer => timer.Instance,
        CounterUp counter => counter.Instance,
        CounterDown counter => counter.Instance,
        CounterUpDown counter => counter.Instance,
        FunctionBlockCall call => call.Instance,
        _ => null
    };

    /// <summary>A single token that can stand to the right of <c>NOT</c> without extra parentheses.</summary>
    private static bool IsAtomic(LadderCondition condition)
        => condition is ConstCondition || condition is ContactCondition { Form: ContactForm.NormallyOpen };

    private static string Inline(string? value) => string.IsNullOrWhiteSpace(value) ? "FALSE" : value.Trim();

    private static string? Required(
        string? value,
        LadderElement element,
        string field,
        LadderNetwork network,
        List<LadderDiagnostic> diagnostics)
    {
        if (!string.IsNullOrWhiteSpace(value)) return value.Trim();
        diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Error, DiagnosticPrefix + "002",
            $"Element '{element.Id}' ({LadderIrSchema.KindOf(element)}) requires a non-empty '{field}'; no statement was emitted for it.",
            network.Id, element.Id));
        return null;
    }

    /// <summary>First structural problem of a condition tree that makes an honest ST statement impossible.</summary>
    private static string? ConditionProblem(LadderCondition condition) => condition switch
    {
        ContactCondition contact when string.IsNullOrWhiteSpace(contact.Variable) => "a contact has no variable",
        CompareCondition compare when string.IsNullOrWhiteSpace(compare.OperandA) || string.IsNullOrWhiteSpace(compare.OperandB)
            => "a compare block has an empty operand",
        NotCondition not => ConditionProblem(not.Inner),
        AndCondition and => and.Terms.Select(ConditionProblem).FirstOrDefault(problem => problem != null),
        OrCondition or => or.Alternatives.Select(ConditionProblem).FirstOrDefault(problem => problem != null),
        _ => null
    };

    private static string IdentifierOrFallback(string? name, string label, List<LadderDiagnostic> diagnostics)
    {
        var candidate = (name ?? string.Empty).Trim();
        if (LadderConditionGraph.IsIdentifier(candidate)) return candidate;

        var sanitized = IdentifierChars.Replace(candidate, "_");
        if (sanitized.Length == 0 || char.IsDigit(sanitized[0])) sanitized = "_" + sanitized;
        if (sanitized.Trim('_').Length == 0) sanitized = "Main";
        diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Error, DiagnosticPrefix + "006",
            $"{label} '{candidate}' is not a valid IEC 61131-3 identifier; '{sanitized}' was used instead."));
        return sanitized;
    }

    /// <summary>Makes text safe inside an ST block comment: single line, no nested <c>(*</c>/<c>*)</c> delimiters.</summary>
    private static string Comment(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        var singleLine = text.Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' ');
        return singleLine.Replace("(*", "( ").Replace("*)", " )").Trim();
    }
}
