using System.Globalization;
using System.Text;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Models;
using PlcMcp.Engineering.Projects;

namespace PlcMcp.Engineering.Backends.Omron.Sysmac;

/// <summary>Where a declaration came from; used to group the VAR block and to keep the ST readable.</summary>
public static class SysmacStSections
{
    public const string Project = "project";
    public const string Instance = "instance";
    public const string Edge = "edge";

    public static readonly IReadOnlyList<string> Order = [Project, Instance, Edge];

    public static string TitleOf(string section) => section switch
    {
        Project => "project variables",
        Instance => "function block / timer / counter instances",
        Edge => "edge detection helpers",
        _ => section
    };
}

/// <summary>One line of the <c>VAR ... END_VAR</c> block.</summary>
public sealed record SysmacStDeclaration(
    string Name,
    string DataType,
    string Section,
    string? Comment = null,
    string? AddressHint = null,
    string? InitialValue = null);

/// <summary>Result of <see cref="SysmacStEmitter.Emit"/>: the ST text plus everything the caller has to report.</summary>
public sealed record SysmacStProgram(
    string Text,
    string ProgramName,
    IReadOnlyList<SysmacStDeclaration> Declarations,
    IReadOnlyList<LadderDiagnostic> Diagnostics,
    IReadOnlyList<string> NetworkHeadings,
    int EdgeHelperCount,
    int NetworkCount,
    int StatementCount);

/// <summary>
/// Emits Omron Sysmac Studio (NJ/NX) <b>Structured Text</b> from the vendor-neutral ladder IR. ST is the primary artifact of
/// this backend: the ladder grid, task configuration, I/O map and Sysmac project container are NOT produced.
/// <para>
/// Mapping (one ST statement group per network, networks in IR order = one scan top to bottom):
/// each terminal element is reduced to its boolean condition by <see cref="LadderConditionGraph"/> and written as an ST
/// assignment (<c>coil := condition;</c>) or a function-block call (<c>inst(IN := condition, PT := preset);</c>).
/// </para>
/// <para>
/// Text is deterministic: no timestamps, no machine-dependent ordering, so artifact SHA-256 hashes are reproducible.
/// </para>
/// </summary>
public static class SysmacStEmitter
{
    /// <summary><see cref="ArtifactResult.Kind"/> of the ST artifact.</summary>
    public const string FileKind = "sysmac-st-primary";

    private const string RisingPrefix = "PlcmcpEdgeRising";
    private const string FallingPrefix = "PlcmcpEdgeFalling";

    /// <summary>Words that can never be used as an ST identifier; kept small and IEC 61131-3 oriented (Sysmac is case-insensitive).</summary>
    public static readonly IReadOnlySet<string> Keywords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "PROGRAM", "END_PROGRAM", "FUNCTION", "END_FUNCTION", "FUNCTION_BLOCK", "END_FUNCTION_BLOCK",
        "VAR", "VAR_INPUT", "VAR_OUTPUT", "VAR_IN_OUT", "VAR_GLOBAL", "VAR_TEMP", "VAR_EXTERNAL", "END_VAR",
        "IF", "THEN", "ELSIF", "ELSE", "END_IF", "CASE", "OF", "END_CASE", "FOR", "TO", "BY", "DO", "END_FOR",
        "WHILE", "END_WHILE", "REPEAT", "UNTIL", "END_REPEAT", "RETURN", "EXIT", "CONTINUE",
        "AND", "OR", "XOR", "NOT", "MOD", "TRUE", "FALSE", "AT", "RETAIN", "CONSTANT", "NON_RETAIN",
        "TYPE", "END_TYPE", "STRUCT", "END_STRUCT", "ARRAY", "TASK", "CONFIGURATION", "RESOURCE"
    };

    /// <summary>True when <paramref name="name"/> is a legal Sysmac Studio ST identifier (letter first; letters, digits, underscore; not a keyword).</summary>
    public static bool IsStIdentifier(string? name)
    {
        if (string.IsNullOrEmpty(name)) return false;
        if (!char.IsLetter(name[0])) return false;
        foreach (var ch in name)
        {
            if (!char.IsLetterOrDigit(ch) && ch != '_') return false;
        }
        return !Keywords.Contains(name);
    }

    /// <summary>Turns free text into a legal identifier: invalid characters become '_', a digit first becomes 'P'+text, keywords get a prefix.</summary>
    public static string MakeIdentifier(string? raw, string fallback)
    {
        var text = raw?.Trim();
        if (string.IsNullOrEmpty(text)) return fallback;

        var sb = new StringBuilder(text.Length + 2);
        foreach (var ch in text)
        {
            sb.Append(char.IsLetterOrDigit(ch) || ch == '_' ? ch : '_');
        }
        var candidate = sb.ToString();
        if (candidate.Length == 0) return fallback;
        if (!char.IsLetter(candidate[0])) candidate = "P" + candidate;
        if (Keywords.Contains(candidate)) candidate = "Plcmcp_" + candidate;
        return candidate;
    }

    /// <summary>Removes anything that would terminate an ST comment early, keeping generated comments harmless.</summary>
    public static string EscapeComment(string? text)
        => string.IsNullOrEmpty(text) ? string.Empty : text.Replace("*)", "* )", StringComparison.Ordinal).Replace("\r", " ", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal);

    /// <summary>Emits the complete ST program for <paramref name="program"/> using the variable table of <paramref name="project"/>.</summary>
    public static SysmacStProgram Emit(EngineeringProject project, LadderProgram program, EngineeringTarget target)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(program);
        ArgumentNullException.ThrowIfNull(target);

        var diagnostics = new List<LadderDiagnostic>();
        var declarations = new List<SysmacStDeclaration>();
        var declared = new Dictionary<string, SysmacStDeclaration>(StringComparer.OrdinalIgnoreCase);

        DeclareProjectVariables(project, declarations, declared, diagnostics);
        DeclareProgramInstances(program, declarations, declared, diagnostics);

        var edgeHelperCounter = 0;
        var (edgeMap, edgeCalls) = DeclareEdgeHelpers(program, declarations, declared, diagnostics, ref edgeHelperCounter);

        var programName = MakeIdentifier(program.ProgramId, "PlcmcpProgram");
        var networkHeadings = new List<string>();
        var statementCounter = 0;

        var sb = new StringBuilder(8192);
        WriteHeader(sb, project, program, target, programName);
        WriteVarBlock(sb, programName, declarations);
        WriteEdgeCalls(sb, edgeCalls);

        foreach (var network in program.Networks)
        {
            statementCounter += WriteNetwork(sb, network, edgeMap, diagnostics, networkHeadings);
        }

        sb.AppendLine();
        sb.AppendLine("END_PROGRAM");
        sb.AppendLine();
        sb.AppendLine($"(* {SysmacStudioNotices.EvidenceStatement} *)");

        return new SysmacStProgram(
            Text: sb.ToString(),
            ProgramName: programName,
            Declarations: declarations,
            Diagnostics: diagnostics,
            NetworkHeadings: networkHeadings,
            EdgeHelperCount: edgeCalls.Count,
            NetworkCount: program.Networks.Count,
            StatementCount: statementCounter);
    }

    // ---- declarations ------------------------------------------------------------------------------------------

    private static void DeclareProjectVariables(
        EngineeringProject project,
        List<SysmacStDeclaration> declarations,
        Dictionary<string, SysmacStDeclaration> declared,
        List<LadderDiagnostic> diagnostics)
    {
        var unmappedAddresses = 0;

        foreach (var variable in project.Variables)
        {
            var name = variable.Name?.Trim() ?? string.Empty;
            var requirement = variable.SourceRequirementIds.FirstOrDefault();

            if (!IsStIdentifier(name))
            {
                diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Error, SysmacBackendCodes.InvalidIdentifier,
                    $"Variable '{name}' is not a legal Sysmac Studio ST identifier (letter first, then letters/digits/underscore, not a keyword); it was not declared.",
                    null, null, requirement));
                continue;
            }

            if (!declared.TryAdd(name, new SysmacStDeclaration(name, string.Empty, SysmacStSections.Project)))
            {
                diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Warning, SysmacBackendCodes.DuplicateVariable,
                    $"Variable '{name}' is declared more than once (Sysmac identifiers are case-insensitive); the first declaration was kept.",
                    null, null, requirement));
                continue;
            }

            var dataType = (variable.DataType ?? string.Empty).Trim();
            if (dataType.Length == 0)
            {
                dataType = "BOOL";
                diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Warning, SysmacBackendCodes.MissingDataType,
                    $"Variable '{name}' has no data type; BOOL was assumed.", null, null, requirement));
            }

            if (variable.Address is { Length: > 0 }) unmappedAddresses++;

            var declaration = new SysmacStDeclaration(
                name,
                dataType,
                SysmacStSections.Project,
                DescribeVariable(variable),
                variable.Address,
                NormalizeInitialValue(variable.InitialValue));

            declared[name] = declaration;
            declarations.Add(declaration);
        }

        if (unmappedAddresses > 0)
        {
            diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Info, SysmacBackendCodes.AddressHintNotMapped,
                $"{unmappedAddresses} variable address hint(s) were written as ST comments only; no Sysmac I/O map assignment was generated or verified."));
        }
    }

    private static string DescribeVariable(VariableDefinition variable)
    {
        var parts = new List<string> { variable.Kind.ToString().ToLowerInvariant() };
        if (!string.IsNullOrWhiteSpace(variable.Comment)) parts.Add(variable.Comment!.Trim());
        if (variable.SourceRequirementIds.Count > 0) parts.Add("req " + string.Join(",", variable.SourceRequirementIds));
        return string.Join("; ", parts);
    }

    private static string? NormalizeInitialValue(string? initialValue)
    {
        var text = initialValue?.Trim();
        if (string.IsNullOrEmpty(text)) return null;
        if (string.Equals(text, "true", StringComparison.OrdinalIgnoreCase)) return "TRUE";
        if (string.Equals(text, "false", StringComparison.OrdinalIgnoreCase)) return "FALSE";
        return text;
    }

    private static void DeclareProgramInstances(
        LadderProgram program,
        List<SysmacStDeclaration> declarations,
        Dictionary<string, SysmacStDeclaration> declared,
        List<LadderDiagnostic> diagnostics)
    {
        foreach (var network in program.Networks)
        {
            foreach (var element in network.Elements)
            {
                switch (element)
                {
                    case TimerOn timer:
                        EnsureInstance(timer.Instance, "TON", network.Id, element.Id, declarations, declared, diagnostics);
                        break;
                    case TimerOff timer:
                        EnsureInstance(timer.Instance, "TOF", network.Id, element.Id, declarations, declared, diagnostics);
                        break;
                    case TimerPulse timer:
                        EnsureInstance(timer.Instance, "TP", network.Id, element.Id, declarations, declared, diagnostics);
                        break;
                    case CounterUp counter:
                        EnsureInstance(counter.Instance, "CTU", network.Id, element.Id, declarations, declared, diagnostics);
                        break;
                    case CounterDown counter:
                        EnsureInstance(counter.Instance, "CTD", network.Id, element.Id, declarations, declared, diagnostics);
                        break;
                    case CounterUpDown counter:
                        EnsureInstance(counter.Instance, "CTUD", network.Id, element.Id, declarations, declared, diagnostics);
                        break;
                    case FunctionBlockCall call:
                        EnsureInstance(call.Instance, call.BlockType, network.Id, element.Id, declarations, declared, diagnostics);
                        break;
                }
            }
        }
    }

    private static void EnsureInstance(
        string? instance,
        string? blockType,
        string networkId,
        string elementId,
        List<SysmacStDeclaration> declarations,
        Dictionary<string, SysmacStDeclaration> declared,
        List<LadderDiagnostic> diagnostics)
    {
        var name = instance?.Trim() ?? string.Empty;
        if (!IsStIdentifier(name))
        {
            diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Error, SysmacBackendCodes.MissingVariable,
                $"Block at '{elementId}' has no legal instance name ('{name}'); the call cannot be declared or emitted.", networkId, elementId));
            return;
        }

        var type = string.IsNullOrWhiteSpace(blockType) ? "BOOL" : blockType!.Trim();

        if (declared.TryGetValue(name, out var existing))
        {
            if (!string.Equals(existing.DataType, type, StringComparison.OrdinalIgnoreCase))
            {
                diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Warning, SysmacBackendCodes.InstanceConflict,
                    $"Instance '{name}' is used as '{type}' but already declared as '{existing.DataType}'; the existing declaration was kept.",
                    networkId, elementId));
            }
            return;
        }

        var declaration = new SysmacStDeclaration(name, type, SysmacStSections.Instance, $"instance for {type} call");
        declared[name] = declaration;
        declarations.Add(declaration);
    }

    private static (Dictionary<string, string> Map, List<(string Instance, string Variable)> Calls) DeclareEdgeHelpers(
        LadderProgram program,
        List<SysmacStDeclaration> declarations,
        Dictionary<string, SysmacStDeclaration> declared,
        List<LadderDiagnostic> diagnostics,
        ref int counter)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var calls = new List<(string Instance, string Variable)>();

        foreach (var network in program.Networks)
        {
            foreach (var element in network.Elements)
            {
                ContactForm form;
                switch (element)
                {
                    case PositiveEdgeContact:
                        form = ContactForm.RisingEdge;
                        break;
                    case NegativeEdgeContact:
                        form = ContactForm.FallingEdge;
                        break;
                    default:
                        continue;
                }

                var variable = element.Variable?.Trim() ?? string.Empty;
                if (variable.Length == 0)
                {
                    diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Error, SysmacBackendCodes.MissingVariable,
                        $"Edge contact '{element.Id}' has no variable, so its edge cannot be detected.", network.Id, element.Id));
                    continue;
                }

                var key = $"{form}|{variable}";
                if (map.ContainsKey(key)) continue;

                var prefix = form == ContactForm.RisingEdge ? RisingPrefix : FallingPrefix;
                string instance;
                do
                {
                    counter++;
                    instance = prefix + counter.ToString(CultureInfo.InvariantCulture);
                }
                while (declared.ContainsKey(instance));

                var blockType = form == ContactForm.RisingEdge ? "R_TRIG" : "F_TRIG";
                map[key] = instance;
                calls.Add((instance, variable));

                var declaration = new SysmacStDeclaration(instance, blockType, SysmacStSections.Edge,
                    $"{blockType} helper for edge of {variable}; ST has no inline edge operator");
                declared[instance] = declaration;
                declarations.Add(declaration);
            }
        }

        return (map, calls);
    }

    // ---- text ---------------------------------------------------------------------------------------------------

    private static void WriteHeader(StringBuilder sb, EngineeringProject project, LadderProgram program, EngineeringTarget target, string programName)
    {
        sb.AppendLine("(* ===================================================================================");
        sb.AppendLine("   PLCmcp generated ST export - Omron Sysmac Studio (NJ/NX series)");
        sb.AppendLine($"   Project      : {EscapeComment(project.ProjectId)}{(string.IsNullOrWhiteSpace(project.Title) ? string.Empty : " - " + EscapeComment(project.Title))}");
        sb.AppendLine($"   POU          : PROGRAM {programName}{(string.IsNullOrWhiteSpace(program.Title) ? string.Empty : " - " + EscapeComment(program.Title))}");
        sb.AppendLine($"   Source IR    : program '{EscapeComment(program.ProgramId)}', schema {EscapeComment(program.SchemaVersion)}, {program.Networks.Count} network(s)");
        sb.AppendLine($"   Target       : {EscapeComment(target.ProductLine)}; CPU {EscapeComment(target.CpuType ?? "(not specified)")}; firmware {EscapeComment(target.Firmware ?? "(not specified)")}");
        sb.AppendLine("   Not produced : ladder grid, task configuration, I/O map, Sysmac project container (.smc2/.oem).");
        sb.AppendLine($"   {SysmacStudioNotices.EvidenceStatement}");
        sb.AppendLine("   =================================================================================== *)");
    }

    private static void WriteVarBlock(StringBuilder sb, string programName, IReadOnlyList<SysmacStDeclaration> declarations)
    {
        sb.AppendLine();
        sb.AppendLine($"PROGRAM {programName}");
        sb.AppendLine("VAR");

        var wroteAny = false;
        foreach (var section in SysmacStSections.Order)
        {
            var items = declarations.Where(d => d.Section == section).ToList();
            if (items.Count == 0) continue;
            wroteAny = true;
            sb.AppendLine($"    (* --- {SysmacStSections.TitleOf(section)} ({items.Count}) --- *)");
            foreach (var item in items)
            {
                sb.AppendLine("    " + DeclarationLine(item));
            }
        }

        if (!wroteAny)
        {
            sb.AppendLine("    (* no variables declared: the project variable table was empty *)");
        }

        sb.AppendLine("END_VAR");
    }

    private static string DeclarationLine(SysmacStDeclaration declaration)
    {
        var text = declaration.Name + " : " + declaration.DataType;
        if (!string.IsNullOrWhiteSpace(declaration.InitialValue)) text += " := " + declaration.InitialValue;
        text += ";";

        var note = declaration.Comment;
        if (!string.IsNullOrWhiteSpace(declaration.AddressHint))
        {
            note = string.IsNullOrWhiteSpace(note)
                ? $"address hint {declaration.AddressHint} (not mapped)"
                : $"{note}; address hint {declaration.AddressHint} (not mapped)";
        }

        return string.IsNullOrWhiteSpace(note) ? text : $"{text} (* {EscapeComment(note)} *)";
    }

    private static void WriteEdgeCalls(StringBuilder sb, IReadOnlyList<(string Instance, string Variable)> calls)
    {
        if (calls.Count == 0) return;

        sb.AppendLine();
        sb.AppendLine($"(* --- edge detection ({calls.Count}): one call per scan, before any network reads them --- *)");
        foreach (var (instance, variable) in calls)
        {
            sb.AppendLine($"{instance}(CLK := {variable});");
        }
    }

    private static int WriteNetwork(
        StringBuilder sb,
        LadderNetwork network,
        IReadOnlyDictionary<string, string> edgeMap,
        List<LadderDiagnostic> diagnostics,
        List<string> headings)
    {
        var title = string.IsNullOrWhiteSpace(network.Title) ? string.Empty : ": " + network.Title!.Trim();
        headings.Add($"{network.Id}{title}");

        sb.AppendLine();
        sb.AppendLine($"(* ---------- {EscapeComment(network.Id)}{EscapeComment(title)} ---------- *)");
        if (!string.IsNullOrWhiteSpace(network.Comment))
        {
            sb.AppendLine($"(* {EscapeComment(network.Comment)} *)");
        }
        if (network.SourceRequirementIds.Count > 0)
        {
            sb.AppendLine($"(* requirements: {EscapeComment(string.Join(", ", network.SourceRequirementIds))} *)");
        }
        foreach (var comment in network.Elements.OfType<RungComment>())
        {
            sb.AppendLine($"(* {EscapeComment(comment.Text)} *)");
        }

        // PowerRailRight also satisfies LadderIrSchema.IsTerminal (it has no Out port); it is drawn, never emitted.
        var terminals = network.Elements.Where(e => e is not PowerRailRight && LadderIrSchema.IsTerminal(e)).ToList();
        if (terminals.Count == 0)
        {
            diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Info, SysmacBackendCodes.NetworkWithoutTerminal,
                $"Network '{network.Id}' has no coil, block or instruction; only its comments were emitted.", network.Id));
            sb.AppendLine("(* no coil, block or instruction in this network: nothing to emit *)");
            return 0;
        }

        var statements = 0;
        foreach (var terminal in terminals)
        {
            var reduction = LadderConditionGraph.Reduce(network, terminal);
            diagnostics.AddRange(reduction.Diagnostics);

            var condition = RenderCondition(reduction.Condition, edgeMap, network.Id, terminal.Id, diagnostics);
            statements += EmitTerminal(sb, network, terminal, condition, diagnostics);
        }

        return statements;
    }

    private static int EmitTerminal(StringBuilder sb, LadderNetwork network, LadderElement terminal, string condition, List<LadderDiagnostic> diagnostics)
    {
        var emitted = 0;

        void Line(string statement)
        {
            var note = string.IsNullOrWhiteSpace(terminal.Comment) ? string.Empty : $" (* {EscapeComment(terminal.Comment)} *)";
            sb.AppendLine(statement + note);
            emitted++;
        }

        string? Variable()
        {
            var variable = terminal.Variable?.Trim();
            if (!string.IsNullOrEmpty(variable)) return variable;
            diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Error, SysmacBackendCodes.MissingVariable,
                $"Element '{terminal.Id}' ({LadderIrSchema.KindOf(terminal)}) has no variable; it was skipped.", network.Id, terminal.Id));
            return null;
        }

        switch (terminal)
        {
            case OutputCoil:
                if (Variable() is { } coil) Line($"{coil} := {condition};");
                break;

            case NegatedCoil:
                if (Variable() is { } negated) Line($"{negated} := NOT ({condition});");
                break;

            case SetCoil:
                if (Variable() is { } latched) Line(Guarded(condition, $"{latched} := TRUE;"));
                break;

            case ResetCoil:
                if (Variable() is { } reset) Line(Guarded(condition, $"{reset} := FALSE;"));
                break;

            case TimerOn timer:
                Line($"{timer.Instance}(IN := {condition}, PT := {timer.Preset.Trim()});");
                break;

            case TimerOff timer:
                Line($"{timer.Instance}(IN := {condition}, PT := {timer.Preset.Trim()});");
                break;

            case TimerPulse timer:
                Line($"{timer.Instance}(IN := {condition}, PT := {timer.Preset.Trim()});");
                break;

            case CounterUp counter:
                Line($"{counter.Instance}({ArgumentList(("CU", condition), ("RESET", counter.Reset), ("PV", counter.Preset))});");
                break;

            case CounterDown counter:
                Line($"{counter.Instance}({ArgumentList(("CD", condition), ("LOAD", counter.Load), ("PV", counter.Preset))});");
                break;

            case CounterUpDown counter:
                Line($"{counter.Instance}({ArgumentList(("CU", condition), ("CD", counter.CountDown), ("RESET", counter.Reset), ("LOAD", counter.Load), ("PV", counter.Preset))});");
                break;

            case Move move:
                Line(Guarded(condition, $"{move.Target.Trim()} := {move.Source.Trim()};"));
                break;

            case Arithmetic arithmetic:
                Line(Guarded(condition, $"{arithmetic.Target.Trim()} := {arithmetic.OperandA.Trim()} {ArithmeticOperator(arithmetic.Operator, network, terminal, diagnostics)} {arithmetic.OperandB.Trim()};"));
                break;

            case FunctionBlockCall call:
                var arguments = call.Arguments.Count == 0
                    ? string.Empty
                    : string.Join(", ", call.Arguments.Select(kv => $"{kv.Key.Trim()} := {kv.Value.Trim()}"));
                Line(Guarded(condition, $"{call.Instance.Trim()}({arguments});"));
                break;

            case VendorInstruction instruction:
                emitted += EmitVendorInstruction(sb, network, terminal, instruction, condition, diagnostics);
                break;
        }

        return emitted;
    }

    private static int EmitVendorInstruction(
        StringBuilder sb,
        LadderNetwork network,
        LadderElement terminal,
        VendorInstruction instruction,
        string condition,
        List<LadderDiagnostic> diagnostics)
    {
        var isOmron = string.Equals(instruction.Vendor?.Trim(), "Omron", StringComparison.OrdinalIgnoreCase);
        var operands = string.Join(", ", instruction.Operands.Select(o => o.Trim()));

        if (!isOmron)
        {
            diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Error, SysmacBackendCodes.ForeignVendorInstruction,
                $"Vendor instruction '{instruction.InstructionCode}' is tagged for '{instruction.Vendor}', not Omron; it was rejected instead of being emitted (silently dropping it would lose logic).",
                network.Id, terminal.Id));
            sb.AppendLine($"(* REJECTED vendor instruction '{EscapeComment(instruction.InstructionCode)}' of vendor '{EscapeComment(instruction.Vendor)}' - not an Omron instruction *)");
            return 0;
        }

        diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Warning, SysmacBackendCodes.VendorInstructionVerbatim,
            $"Omron vendor instruction '{instruction.InstructionCode}' was emitted verbatim; its name, operand order and availability in the Sysmac instruction set were NOT verified.",
            network.Id, terminal.Id));
        sb.AppendLine(Guarded(condition, $"{instruction.InstructionCode.Trim()}({operands});"));
        return 1;
    }

    private static string ArgumentList(params (string Formal, string? Value)[] arguments)
        => string.Join(", ", arguments
            .Where(a => !string.IsNullOrWhiteSpace(a.Value))
            .Select(a => $"{a.Formal} := {a.Value!.Trim()}"));

    /// <summary>EN-style execution: with a constant TRUE condition the IF wrapper is unnecessary noise, everything else is guarded.</summary>
    private static string Guarded(string condition, string statement)
        => string.Equals(condition, "TRUE", StringComparison.Ordinal) ? statement : $"IF {condition} THEN {statement} END_IF;";

    private static string ArithmeticOperator(string operatorName, LadderNetwork network, LadderElement terminal, List<LadderDiagnostic> diagnostics)
        => (operatorName ?? string.Empty).Trim().ToUpperInvariant() switch
        {
            "ADD" => "+",
            "SUB" => "-",
            "MUL" => "*",
            "DIV" => "/",
            "MOD" => "MOD",
            _ => UnknownOperator(operatorName, network, terminal, diagnostics)
        };

    private static string UnknownOperator(string? operatorName, LadderNetwork network, LadderElement terminal, List<LadderDiagnostic> diagnostics)
    {
        diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Error, SysmacBackendCodes.UnknownOperator,
            $"Operator '{operatorName}' is not an IR arithmetic operator (ADD, SUB, MUL, DIV, MOD); the expression was not emitted.",
            network.Id, terminal.Id));
        return "??";
    }

    // ---- conditions -----------------------------------------------------------------------------------------------

    private static string RenderCondition(
        LadderCondition condition,
        IReadOnlyDictionary<string, string> edgeMap,
        string networkId,
        string elementId,
        List<LadderDiagnostic> diagnostics)
        => condition switch
        {
            ConstCondition constant => constant.Value ? "TRUE" : "FALSE",
            ContactCondition contact => RenderContact(contact, edgeMap, networkId, elementId, diagnostics),
            CompareCondition compare => $"{compare.OperandA.Trim()} {CompareOperator(compare.Operator, networkId, elementId, diagnostics)} {compare.OperandB.Trim()}",
            NotCondition not => $"NOT ({RenderCondition(not.Inner, edgeMap, networkId, elementId, diagnostics)})",
            AndCondition and => string.Join(" AND ", and.Terms.Select(t => Wrap(t, t is OrCondition, edgeMap, networkId, elementId, diagnostics))),
            OrCondition or => string.Join(" OR ", or.Alternatives.Select(t => Wrap(t, t is AndCondition, edgeMap, networkId, elementId, diagnostics))),
            _ => "FALSE"
        };

    private static string Wrap(
        LadderCondition inner,
        bool parenthesize,
        IReadOnlyDictionary<string, string> edgeMap,
        string networkId,
        string elementId,
        List<LadderDiagnostic> diagnostics)
    {
        var text = RenderCondition(inner, edgeMap, networkId, elementId, diagnostics);
        return parenthesize ? $"({text})" : text;
    }

    private static string RenderContact(
        ContactCondition contact,
        IReadOnlyDictionary<string, string> edgeMap,
        string networkId,
        string elementId,
        List<LadderDiagnostic> diagnostics)
    {
        var variable = contact.Variable?.Trim() ?? string.Empty;
        switch (contact.Form)
        {
            case ContactForm.NormallyOpen:
                return variable;
            case ContactForm.NormallyClosed:
                return $"NOT {variable}";
            default:
                var key = $"{contact.Form}|{variable}";
                if (edgeMap.TryGetValue(key, out var instance)) return $"{instance}.Q";
                diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Error, SysmacBackendCodes.MissingVariable,
                    $"Edge condition on '{variable}' has no edge helper instance; the contact was rendered as FALSE.", networkId, elementId));
                return "FALSE";
        }
    }

    private static string CompareOperator(string operatorName, string networkId, string elementId, List<LadderDiagnostic> diagnostics)
        => (operatorName ?? string.Empty).Trim().ToUpperInvariant() switch
        {
            "EQ" => "=",
            "NE" => "<>",
            "GT" => ">",
            "GE" => ">=",
            "LT" => "<",
            "LE" => "<=",
            _ => UnknownCompareOperator(operatorName, networkId, elementId, diagnostics)
        };

    private static string UnknownCompareOperator(string? operatorName, string networkId, string elementId, List<LadderDiagnostic> diagnostics)
    {
        diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Error, SysmacBackendCodes.UnknownOperator,
            $"Operator '{operatorName}' is not an IR compare operator (EQ, NE, GT, GE, LT, LE); the comparison could not be emitted.",
            networkId, elementId));
        return "?=";
    }
}
