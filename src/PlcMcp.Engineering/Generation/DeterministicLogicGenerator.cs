using System.Globalization;
using System.Text;
using PlcMcp.Engineering.Domain;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Models;

namespace PlcMcp.Engineering.Generation;

public sealed record LogicRungSpecification(
    string Id,
    string Title,
    string Condition,
    string OutputVariable,
    LadderElementKind OutputKind,
    IReadOnlyList<string> SourceRequirementIds,
    string? Comment = null);

/// <summary>
/// A non-retained TON called on every scan, including when Condition is false. OutputVariable
/// is the declared Boolean Q image; TimerInstance is a separate ST function-block instance.
/// Only Boolean IN/Q and a literal millisecond preset are represented in the generated IR.
/// </summary>
public sealed record LogicTimerOnSpecification(
    string Id,
    string Title,
    string Condition,
    string TimerInstance,
    string OutputVariable,
    int PresetMs,
    IReadOnlyList<string> SourceRequirementIds,
    string? Comment = null);

public sealed record DeterministicGenerationRequest(
    string ProgramId,
    IReadOnlyList<LogicRungSpecification> Rungs)
{
    /// <summary>Timer and Boolean networks execute in their combined ordinal Id order.</summary>
    public IReadOnlyList<LogicTimerOnSpecification> Timers { get; init; } = Array.Empty<LogicTimerOnSpecification>();
}

public sealed record LadderGenerationResult(
    LadderProgram? Program,
    IReadOnlyList<EngineeringDiagnostic> Diagnostics)
{
    public bool Success => Program is not null && Diagnostics.All(d => d.Severity != DiagnosticSeverity.Error);
}

public sealed record StructuredTextGenerationResult(
    string? Source,
    IReadOnlyList<EngineeringDiagnostic> Diagnostics)
{
    public bool Success => Source is not null && Diagnostics.All(d => d.Severity != DiagnosticSeverity.Error);
}

/// <summary>
/// Deterministic generator for explicitly structured Boolean rungs and bounded TONs. It does not infer
/// logic from prose, allocate addresses, or claim vendor-specific compilation support.
/// </summary>
public static class DeterministicLogicGenerator
{
    public const int MaximumTimerPresetMs = 3_600_000;
    private const int MaxTimers = 16;
    private const int MaxNetworks = 100;
    private const int MaxNodesPerNetwork = 500;
    private const int MaxTotalNodes = 5000;
    private const int MaxExpressionChars = 2048;
    private const int MaxRungTextChars = 2048;
    private const int MaxIdentifierChars = 128;
    private const int MaxTraceIdsPerNetwork = 100;
    private const int MaxTotalTextChars = 262_144;
    private const int MaxParserDepth = 64;

    private static readonly HashSet<string> ReservedWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "AND", "ARRAY", "BOOL", "CASE", "CONSTANT", "DATE", "DINT", "DO", "ELSE", "ELSIF",
        "END_CASE", "END_IF", "END_PROGRAM", "END_VAR", "FALSE", "FUNCTION", "FUNCTION_BLOCK",
        "IF", "INT", "LREAL", "MOD", "NOT", "OR", "PROGRAM", "REAL", "RETAIN", "STRING",
        "THEN", "TIME", "TRUE", "UDINT", "UINT", "VAR", "VAR_INPUT", "VAR_IN_OUT", "VAR_OUTPUT"
    };

    public static LadderGenerationResult GenerateLadder(
        EngineeringProject project,
        DeterministicGenerationRequest request)
    {
        var diagnostics = new List<EngineeringDiagnostic>();
        PreparedRequest? prepared = Prepare(project, request, diagnostics);
        if (prepared is null)
            return new(null, diagnostics);

        var networks = new List<LadderNetwork>(prepared.Rungs.Count);
        for (int i = 0; i < prepared.Rungs.Count; i++)
        {
            PreparedRung rung = prepared.Rungs[i];
            string networkId = $"N{(i + 1).ToString("D3", CultureInfo.InvariantCulture)}";
            try
            {
                networks.Add(BuildNetwork(networkId, rung));
            }
            catch (GenerationLimitException ex)
            {
                diagnostics.Add(new("GEN_BUDGET", ex.Message, $"networks[{rung.Specification.Id}]"));
                return new(null, diagnostics);
            }
        }

        var program = new LadderProgram
        {
            SchemaVersion = "1.0",
            ProgramId = prepared.ProgramId,
            Networks = networks
        };
        LadderValidationResult validation = LadderValidator.Validate(program, project.Variables);
        diagnostics.AddRange(validation.Diagnostics);
        return validation.Passed
            ? new(program, diagnostics)
            : new(null, diagnostics);
    }

    public static StructuredTextGenerationResult GenerateStructuredText(
        EngineeringProject project,
        DeterministicGenerationRequest request)
    {
        var diagnostics = new List<EngineeringDiagnostic>();
        PreparedRequest? prepared = Prepare(project, request, diagnostics);
        if (prepared is null)
            return new(null, diagnostics);

        var source = new StringBuilder();
        source.Append("PROGRAM ").Append(prepared.ProgramId).Append('\n');

        foreach (var section in prepared.Variables
                     .Where(v => prepared.UsedSymbols.Contains(v.Symbol))
                     .GroupBy(VariableSection)
                     .OrderBy(g => SectionOrder(g.Key)))
        {
            source.Append(section.Key).Append('\n');
            foreach (EngineeringVariable variable in section.OrderBy(v => v.Symbol, StringComparer.Ordinal))
            {
                source.Append("    ").Append(variable.Symbol).Append(" : BOOL");
                if (variable.InitialValue is { } initialValue
                    && initialValue.ValueKind is not (System.Text.Json.JsonValueKind.Null or System.Text.Json.JsonValueKind.Undefined))
                {
                    if (initialValue.ValueKind is not (System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False))
                    {
                        diagnostics.Add(new(
                            "GEN_INITIAL_VALUE_UNSUPPORTED",
                            $"Boolean variable '{variable.Symbol}' has a non-Boolean initial value.",
                            $"variables[{variable.Symbol}].initialValue"));
                        continue;
                    }

                    source.Append(" := ").Append(initialValue.GetBoolean() ? "TRUE" : "FALSE");
                }
                source.Append(";\n");
            }

            source.Append("END_VAR\n");
        }

        if (diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error))
            return new(null, diagnostics);

        PreparedRung[] timers = prepared.Rungs.Where(r => r.Timer is not null).ToArray();
        if (timers.Length > 0)
        {
            source.Append("VAR\n");
            foreach (PreparedRung timer in timers.OrderBy(r => r.Timer!.TimerInstance, StringComparer.Ordinal))
                source.Append("    ").Append(timer.Timer!.TimerInstance).Append(" : TON;\n");
            source.Append("END_VAR\n");
        }

        source.Append('\n');
        for (int i = 0; i < prepared.Rungs.Count; i++)
        {
            PreparedRung rung = prepared.Rungs[i];
            string networkId = $"N{(i + 1).ToString("D3", CultureInfo.InvariantCulture)}";
            string comment = CleanComment(rung.Specification.Comment ?? rung.Specification.Title);
            source.Append("(* ").Append(networkId).Append(": ").Append(comment).Append(" *)\n");
            string condition = RenderExpression(rung.Expression);
            string output = rung.Specification.OutputVariable;
            if (rung.Timer is { } timer)
            {
                source.Append(timer.TimerInstance).Append("(IN := ").Append(condition)
                    .Append(", PT := T#").Append(timer.PresetMs.ToString(CultureInfo.InvariantCulture)).Append("ms);\n")
                    .Append(output).Append(" := ").Append(timer.TimerInstance).Append(".Q;\n");
                continue;
            }
            switch (rung.Specification.OutputKind)
            {
                case LadderElementKind.OutputCoil:
                    source.Append(output).Append(" := ").Append(condition).Append(";\n");
                    break;
                case LadderElementKind.NegatedCoil:
                    source.Append(output).Append(" := NOT (").Append(condition).Append(");\n");
                    break;
                case LadderElementKind.SetCoil:
                    source.Append("IF ").Append(condition).Append(" THEN\n")
                        .Append("    ").Append(output).Append(" := TRUE;\n")
                        .Append("END_IF;\n");
                    break;
                case LadderElementKind.ResetCoil:
                    source.Append("IF ").Append(condition).Append(" THEN\n")
                        .Append("    ").Append(output).Append(" := FALSE;\n")
                        .Append("END_IF;\n");
                    break;
                default:
                    diagnostics.Add(new(
                        "GEN_OUTPUT_UNSUPPORTED",
                        $"Output kind '{rung.Specification.OutputKind}' is outside the supported ST subset.",
                        $"networks[{rung.Specification.Id}].outputKind"));
                    break;
            }
        }

        if (diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error))
            return new(null, diagnostics);

        source.Append("END_PROGRAM\n");
        return new(source.ToString(), diagnostics);
    }

    private static PreparedRequest? Prepare(
        EngineeringProject project,
        DeterministicGenerationRequest request,
        ICollection<EngineeringDiagnostic> diagnostics)
    {
        if (project is null)
        {
            diagnostics.Add(new("GEN_PROJECT_REQUIRED", "Engineering project is required.", "project"));
            return null;
        }

        if (request is null)
        {
            diagnostics.Add(new("GEN_REQUEST_REQUIRED", "Generation request is required.", "request"));
            return null;
        }

        if (request.ProgramId?.Length > MaxIdentifierChars || !IsIdentifier(request.ProgramId))
            diagnostics.Add(new("GEN_PROGRAM_ID", "ProgramId must be a non-reserved IEC identifier.", "programId"));
        if (project.Variables is null || project.Requirements is null)
        {
            diagnostics.Add(new("GEN_PROJECT_SHAPE", "Project variables and requirements must be present.", "project"));
            return null;
        }

        if (project.Variables.Count > 5000)
        {
            diagnostics.Add(new("GEN_PROJECT_BUDGET", "Project contains more than 5000 variables.", "project.variables"));
            return null;
        }
        if (project.Requirements.Count > 5000)
        {
            diagnostics.Add(new("GEN_PROJECT_BUDGET", "Project contains more than 5000 requirements.", "project.requirements"));
            return null;
        }

        IReadOnlyList<EngineeringDiagnostic> projectDiagnostics = EngineeringModelValidator.Validate(project);
        foreach (EngineeringDiagnostic diagnostic in projectDiagnostics)
            diagnostics.Add(diagnostic);

        foreach (EngineeringVariable? variable in project.Variables)
            if (variable is not null && (string.IsNullOrWhiteSpace(variable.Symbol) || variable.Symbol.Length > MaxIdentifierChars))
                diagnostics.Add(new("GEN_SYMBOL_LENGTH", $"Variable symbols must contain 1..{MaxIdentifierChars} characters.", "project.variables"));
        foreach (EngineeringRequirement? requirement in project.Requirements)
            if (requirement is not null && (string.IsNullOrWhiteSpace(requirement.Id) || requirement.Id.Length > MaxIdentifierChars))
                diagnostics.Add(new("GEN_REQUIREMENT_ID", $"Requirement ids must contain 1..{MaxIdentifierChars} characters.", "project.requirements"));

        if (diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error))
            return null;

        if (request.Rungs is null)
        {
            diagnostics.Add(new("GEN_RUNG_REQUIRED", "Logic rungs collection must not be null.", "rungs"));
            return null;
        }
        if (request.Timers is null)
        {
            diagnostics.Add(new("GEN_TIMER_SHAPE", "Timers collection must not be null.", "timers"));
            return null;
        }
        if (request.Rungs.Count == 0 && request.Timers.Count == 0)
        {
            diagnostics.Add(new("GEN_RUNG_REQUIRED", "At least one logic rung is required.", "rungs"));
            return null;
        }

        if ((long)request.Rungs.Count + request.Timers.Count > MaxNetworks || request.Timers.Count > MaxTimers)
        {
            diagnostics.Add(new("GEN_NETWORK_BUDGET", $"At most {MaxNetworks} total networks, including at most {MaxTimers} timers, may be generated per request.", "rungs"));
            return null;
        }

        var variables = project.Variables
            .Where(v => v is not null)
            .ToDictionary(v => v!.Symbol, StringComparer.OrdinalIgnoreCase);
        var requirementIds = project.Requirements
            .Where(r => r is not null)
            .Select(r => r!.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var rungIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var outputVariables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var prepared = new List<PreparedRung>();
        int totalNodes = 0;
        int totalTextChars = request.ProgramId?.Length ?? 0;
        var specifications = new List<(LogicRungSpecification? Rung, LogicTimerOnSpecification? Timer)>();
        specifications.AddRange(request.Rungs.Select(rung => ((LogicRungSpecification?)rung, (LogicTimerOnSpecification?)null)));
        var timerInstances = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (LogicTimerOnSpecification? timer in request.Timers)
        {
            if (timer is null)
            {
                diagnostics.Add(new("GEN_TIMER_NULL", "A timer specification must not be null.", "timers"));
                continue;
            }
            if (timer.PresetMs is < 1 or > MaximumTimerPresetMs)
                diagnostics.Add(new("GEN_TIMER_PRESET", $"TON PresetMs must be in 1..{MaximumTimerPresetMs}.", "timers.presetMs"));
            if (timer.TimerInstance?.Length > MaxIdentifierChars || !IsIdentifier(timer.TimerInstance)
                || string.Equals(timer.TimerInstance, request.ProgramId, StringComparison.OrdinalIgnoreCase)
                || string.Equals(timer.TimerInstance, "TON", StringComparison.OrdinalIgnoreCase)
                || string.Equals(timer.TimerInstance, "TOF", StringComparison.OrdinalIgnoreCase)
                || string.Equals(timer.TimerInstance, "TP", StringComparison.OrdinalIgnoreCase)
                || variables.ContainsKey(timer.TimerInstance ?? string.Empty)
                || !timerInstances.Add(timer.TimerInstance ?? string.Empty))
                diagnostics.Add(new("GEN_TIMER_INSTANCE", "Each TON instance must have a unique non-reserved IEC name, distinct from the program and all project variables.", "timers.timerInstance"));
            totalTextChars += timer.TimerInstance?.Length ?? 0;
            specifications.Add((new LogicRungSpecification(timer.Id, timer.Title, timer.Condition, timer.OutputVariable,
                LadderElementKind.TimerOn, timer.SourceRequirementIds, timer.Comment), timer));
        }

        foreach (var specification in specifications)
        {
            LogicRungSpecification? rung = specification.Rung;
            if (rung is null)
            {
                diagnostics.Add(new("GEN_RUNG_NULL", "A rung specification must not be null.", "rungs"));
                continue;
            }

            string rungPath = string.IsNullOrWhiteSpace(rung.Id) || rung.Id.Length > MaxIdentifierChars
                ? "rungs[<invalid-id>]"
                : $"rungs[{rung.Id}]";
            if (string.IsNullOrWhiteSpace(rung.Id) || rung.Id.Length > MaxIdentifierChars)
                diagnostics.Add(new("GEN_RUNG_ID", $"Rung id must contain 1..{MaxIdentifierChars} characters.", rungPath + ".id"));
            else if (!rungIds.Add(rung.Id))
                diagnostics.Add(new("GEN_RUNG_DUPLICATE", $"Rung id '{rung.Id}' is duplicated.", rungPath + ".id"));

            if (string.IsNullOrWhiteSpace(rung.Title) || rung.Title.Length > MaxRungTextChars)
                diagnostics.Add(new("GEN_RUNG_TITLE", $"Rung title must contain 1..{MaxRungTextChars} characters.", rungPath + ".title"));
            if (rung.Comment?.Length > MaxRungTextChars)
                diagnostics.Add(new("GEN_RUNG_COMMENT", $"Rung comment must not exceed {MaxRungTextChars} characters.", rungPath + ".comment"));
            if (string.IsNullOrWhiteSpace(rung.Condition) || rung.Condition.Length > MaxExpressionChars)
            {
                diagnostics.Add(new("GEN_EXPRESSION_SIZE", $"Condition must contain 1..{MaxExpressionChars} characters.", rungPath + ".condition"));
                continue;
            }

            totalTextChars += (rung.Id?.Length ?? 0) + (rung.Title?.Length ?? 0) + (rung.Condition?.Length ?? 0)
                + (rung.Comment?.Length ?? 0) + (rung.OutputVariable?.Length ?? 0);

            if (!variables.TryGetValue(rung.OutputVariable ?? string.Empty, out EngineeringVariable? output))
                diagnostics.Add(new("GEN_OUTPUT_UNKNOWN", $"Output variable '{rung.OutputVariable}' is not declared.", rungPath + ".outputVariable"));
            else
            {
                if (output.DataType != PlcMcp.Contracts.Models.PlcDataType.Bool)
                    diagnostics.Add(new("GEN_OUTPUT_TYPE", $"Output variable '{output.Symbol}' must be Bool.", rungPath + ".outputVariable"));
                if (output.Direction is not (EngineeringVariableDirection.Output or EngineeringVariableDirection.Internal))
                    diagnostics.Add(new("GEN_OUTPUT_DIRECTION", $"Output variable '{output.Symbol}' must have Output or Internal direction.", rungPath + ".outputVariable"));
                if (!IsIdentifier(output.Symbol))
                    diagnostics.Add(new("GEN_SYMBOL_INVALID", $"Output variable '{output.Symbol}' is not a supported IEC identifier.", rungPath + ".outputVariable"));
                if (output.Retain && output.Direction is not EngineeringVariableDirection.Internal)
                    diagnostics.Add(new("GEN_RETAIN_UNSUPPORTED", "Retain is supported only for internal variables in this ST subset.", rungPath + ".outputVariable"));
                if (!outputVariables.Add(output.Symbol))
                    diagnostics.Add(new("GEN_MULTIPLE_WRITERS", $"Output variable '{output.Symbol}' is written by multiple networks.", rungPath + ".outputVariable"));
            }

            if (specification.Timer is null && rung.OutputKind is not (LadderElementKind.OutputCoil or LadderElementKind.NegatedCoil
                or LadderElementKind.SetCoil or LadderElementKind.ResetCoil))
                diagnostics.Add(new("GEN_OUTPUT_UNSUPPORTED", $"Output kind '{rung.OutputKind}' is not supported.", rungPath + ".outputKind"));

            if ((rung.SourceRequirementIds?.Count ?? 0) > MaxTraceIdsPerNetwork)
                diagnostics.Add(new("GEN_TRACE_BUDGET", $"At most {MaxTraceIdsPerNetwork} requirement ids may trace one network.", rungPath + ".sourceRequirementIds"));
            string[] sourceIds = (rung.SourceRequirementIds ?? Array.Empty<string>())
                .Take(MaxTraceIdsPerNetwork + 1)
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(id => id, StringComparer.Ordinal)
                .ToArray();
            if (sourceIds.Length == 0)
                diagnostics.Add(new("GEN_TRACE_REQUIRED", "Every generated network requires at least one source requirement id.", rungPath + ".sourceRequirementIds"));
            foreach (string sourceId in sourceIds)
            {
                totalTextChars += sourceId.Length;
                if (sourceId.Length > MaxIdentifierChars)
                    diagnostics.Add(new("GEN_REQUIREMENT_ID", $"Requirement ids must not exceed {MaxIdentifierChars} characters.", rungPath + ".sourceRequirementIds"));
                if (!requirementIds.Contains(sourceId))
                    diagnostics.Add(new("GEN_TRACE_UNKNOWN", $"Requirement '{sourceId}' is not present in the project.", rungPath + ".sourceRequirementIds"));
            }

            BooleanExpression expression;
            try
            {
                expression = new BooleanExpressionParser(rung.Condition ?? string.Empty).Parse();
            }
            catch (ExpressionParseException ex)
            {
                diagnostics.Add(new("GEN_EXPRESSION_UNSUPPORTED", ex.Message, rungPath + ".condition"));
                continue;
            }

            var referencedSymbols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            CollectSymbols(expression, referencedSymbols);
            foreach (string symbol in referencedSymbols)
            {
                if (!variables.TryGetValue(symbol, out EngineeringVariable? variable))
                {
                    diagnostics.Add(new("GEN_VARIABLE_UNKNOWN", $"Condition references undeclared variable '{symbol}'.", rungPath + ".condition"));
                    continue;
                }

                if (variable.DataType != PlcMcp.Contracts.Models.PlcDataType.Bool)
                    diagnostics.Add(new("GEN_VARIABLE_TYPE", $"Condition variable '{variable.Symbol}' must be Bool.", rungPath + ".condition"));
                if (!IsIdentifier(variable.Symbol))
                    diagnostics.Add(new("GEN_SYMBOL_INVALID", $"Condition variable '{variable.Symbol}' is not a supported IEC identifier.", rungPath + ".condition"));
            }

            int expressionNodes = CountExpressionNodes(expression);
            if (expressionNodes + 3 > MaxNodesPerNetwork)
                diagnostics.Add(new("GEN_NODE_BUDGET", $"Network '{rung.Id}' exceeds the {MaxNodesPerNetwork}-node budget.", rungPath));
            totalNodes += expressionNodes + 3;
            if (totalNodes > MaxTotalNodes)
                diagnostics.Add(new("GEN_TOTAL_NODE_BUDGET", $"Generation request exceeds the {MaxTotalNodes}-node total budget.", "rungs"));

            if (totalTextChars > MaxTotalTextChars)
                diagnostics.Add(new("GEN_TEXT_BUDGET", $"Generation request exceeds the {MaxTotalTextChars}-character text budget.", "rungs"));

            prepared.Add(new(rung, expression, sourceIds, specification.Timer));
        }

        if (diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error))
            return null;

        return new(
            request.ProgramId!,
            prepared.OrderBy(r => r.Specification.Id, StringComparer.Ordinal).ToArray(),
            variables.Values.ToArray());
    }

    private static LadderNetwork BuildNetwork(string networkId, PreparedRung rung)
    {
        var builder = new LadderNetworkBuilder(networkId, rung);
        return builder.Build();
    }

    private static string VariableSection(EngineeringVariable variable) => variable.Direction switch
    {
        EngineeringVariableDirection.Input => "VAR_INPUT",
        EngineeringVariableDirection.Output => "VAR_OUTPUT",
        EngineeringVariableDirection.InOut => "VAR_IN_OUT",
        _ when variable.Retain => "VAR RETAIN",
        _ => "VAR"
    };

    private static int SectionOrder(string section) => section switch
    {
        "VAR_INPUT" => 0,
        "VAR_OUTPUT" => 1,
        "VAR_IN_OUT" => 2,
        "VAR" => 3,
        "VAR RETAIN" => 4,
        _ => 5
    };

    private static string RenderExpression(BooleanExpression expression) => expression switch
    {
        VariableExpression variable => variable.Negated ? $"NOT {variable.Symbol}" : variable.Symbol,
        AndExpression and => RenderGroup(and.Operands, " AND ", 2),
        OrExpression or => RenderGroup(or.Operands, " OR ", 1),
        _ => throw new InvalidOperationException("Unknown Boolean expression node.")
    };

    private static string RenderGroup(IReadOnlyList<BooleanExpression> operands, string separator, int precedence)
        => string.Join(separator, operands.Select(operand =>
        {
            string rendered = RenderExpression(operand);
            return GetPrecedence(operand) < precedence ? $"({rendered})" : rendered;
        }));

    private static int GetPrecedence(BooleanExpression expression) => expression switch
    {
        OrExpression => 1,
        AndExpression => 2,
        _ => 3
    };

    private static void CollectSymbols(BooleanExpression expression, ISet<string> symbols)
    {
        switch (expression)
        {
            case VariableExpression variable:
                symbols.Add(variable.Symbol);
                break;
            case AndExpression and:
                foreach (BooleanExpression operand in and.Operands) CollectSymbols(operand, symbols);
                break;
            case OrExpression or:
                foreach (BooleanExpression operand in or.Operands) CollectSymbols(operand, symbols);
                break;
        }
    }

    private static int CountExpressionNodes(BooleanExpression expression) => expression switch
    {
        VariableExpression => 1,
        AndExpression and => 1 + and.Operands.Sum(CountExpressionNodes),
        OrExpression or => 2 + or.Operands.Sum(CountExpressionNodes),
        _ => 1
    };

    private static string CleanComment(string value)
    {
        string cleaned = new(value.Select(ch => char.IsControl(ch) ? ' ' : ch).ToArray());
        return cleaned.Replace("*)", "* )", StringComparison.Ordinal);
    }

    private static bool IsIdentifier(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || ReservedWords.Contains(value))
            return false;

        if (!IsIdentifierStart(value[0]))
            return false;

        return value.Skip(1).All(ch => IsIdentifierStart(ch) || ch is >= '0' and <= '9');
    }

    private static bool IsIdentifierStart(char ch)
        => ch == '_' || ch is >= 'A' and <= 'Z' || ch is >= 'a' and <= 'z';

    private sealed record PreparedRequest(
        string ProgramId,
        IReadOnlyList<PreparedRung> Rungs,
        IReadOnlyList<EngineeringVariable> Variables)
    {
        public HashSet<string> UsedSymbols => Rungs
            .SelectMany(r =>
            {
                var symbols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                CollectSymbols(r.Expression, symbols);
                symbols.Add(r.Specification.OutputVariable);
                return symbols;
            })
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private sealed record PreparedRung(
        LogicRungSpecification Specification,
        BooleanExpression Expression,
        IReadOnlyList<string> SourceRequirementIds,
        LogicTimerOnSpecification? Timer = null);

    private abstract record BooleanExpression;
    private sealed record VariableExpression(string Symbol, bool Negated = false) : BooleanExpression;
    private sealed record AndExpression(IReadOnlyList<BooleanExpression> Operands) : BooleanExpression;
    private sealed record OrExpression(IReadOnlyList<BooleanExpression> Operands) : BooleanExpression;

    private sealed class LadderNetworkBuilder
    {
        private readonly string _networkId;
        private readonly PreparedRung _rung;
        private readonly List<LadderNode> _nodes = new();
        private readonly List<LadderConnection> _connections = new();

        public LadderNetworkBuilder(string networkId, PreparedRung rung)
        {
            _networkId = networkId;
            _rung = rung;
        }

        public LadderNetwork Build()
        {
            string leftRail = AddNode(LadderElementKind.PowerRailLeft, null, new[] { Port("out", "out") });
            NodePort tail = Append(_rung.Expression, new(leftRail, "out"));
            string output = AddNode(
                _rung.Specification.OutputKind,
                _rung.Specification.OutputVariable,
                _rung.Timer is null ? new[] { Port("in", "in"), Port("out", "out") } : new[] { Port("IN", "in"), Port("Q", "out") },
                _rung.Specification.Comment,
                _rung.Timer is { } timer ? new Dictionary<string, string> { ["presetMs"] = timer.PresetMs.ToString(CultureInfo.InvariantCulture) } : null);
            Connect(tail, new(output, _rung.Timer is null ? "in" : "IN"));
            string rightRail = AddNode(LadderElementKind.PowerRailRight, null, new[] { Port("in", "in") });
            Connect(new(output, _rung.Timer is null ? "out" : "Q"), new(rightRail, "in"));

            return new LadderNetwork
            {
                Id = _networkId,
                Title = _rung.Specification.Title,
                Comment = _rung.Specification.Comment,
                Nodes = _nodes,
                Connections = _connections
            };
        }

        private NodePort Append(BooleanExpression expression, NodePort input)
        {
            switch (expression)
            {
                case VariableExpression variable:
                {
                    string contact = AddNode(
                        variable.Negated ? LadderElementKind.NormallyClosedContact : LadderElementKind.NormallyOpenContact,
                        variable.Symbol,
                        new[] { Port("in", "in"), Port("out", "out") });
                    Connect(input, new(contact, "in"));
                    return new(contact, "out");
                }
                case AndExpression and:
                {
                    NodePort tail = input;
                    foreach (BooleanExpression operand in and.Operands)
                        tail = Append(operand, tail);
                    return tail;
                }
                case OrExpression or:
                {
                    string[] branchOutputs = Enumerable.Range(0, or.Operands.Count).Select(i => $"out{i}").ToArray();
                    string branch = AddNode(
                        LadderElementKind.Branch,
                        null,
                        new[] { Port("in", "in") }.Concat(branchOutputs.Select(port => Port(port, "out"))).ToArray());
                    Connect(input, new(branch, "in"));

                    NodePort[] tails = new NodePort[or.Operands.Count];
                    for (int i = 0; i < or.Operands.Count; i++)
                        tails[i] = Append(or.Operands[i], new(branch, branchOutputs[i]));

                    string[] joinInputs = Enumerable.Range(0, or.Operands.Count).Select(i => $"in{i}").ToArray();
                    string join = AddNode(
                        LadderElementKind.BranchJoin,
                        null,
                        joinInputs.Select(port => Port(port, "in")).Append(Port("out", "out")).ToArray());
                    for (int i = 0; i < tails.Length; i++)
                        Connect(tails[i], new(join, joinInputs[i]));
                    return new(join, "out");
                }
                default:
                    throw new InvalidOperationException("Unknown Boolean expression node.");
            }
        }

        private string AddNode(
            LadderElementKind kind,
            string? variable,
            IReadOnlyList<LadderPort> ports,
            string? comment = null,
            IReadOnlyDictionary<string, string>? parameters = null)
        {
            if (_nodes.Count >= MaxNodesPerNetwork)
                throw new GenerationLimitException($"Network '{_rung.Specification.Id}' exceeds the {MaxNodesPerNetwork}-node budget.");

            string id = $"{_networkId}_X{(_nodes.Count + 1).ToString("D4", CultureInfo.InvariantCulture)}";
            _nodes.Add(new LadderNode
            {
                Id = id,
                Kind = kind,
                Variable = variable,
                Parameters = parameters ?? new Dictionary<string, string>(),
                Ports = ports,
                SourceRequirementIds = _rung.SourceRequirementIds,
                Comment = comment
            });
            return id;
        }

        private void Connect(NodePort source, NodePort target)
        {
            string id = $"{_networkId}_W{(_connections.Count + 1).ToString("D4", CultureInfo.InvariantCulture)}";
            _connections.Add(new(id, source.NodeId, source.PortId, target.NodeId, target.PortId));
        }

        private static LadderPort Port(string id, string direction) => new(id, direction);
    }

    private readonly record struct NodePort(string NodeId, string PortId);

    private sealed class BooleanExpressionParser
    {
        private readonly string _text;
        private int _position;
        private int _parenthesisDepth;
        private int _unaryDepth;
        private Token _current;

        public BooleanExpressionParser(string text)
        {
            _text = text;
            _current = ReadToken();
        }

        public BooleanExpression Parse()
        {
            BooleanExpression expression = ParseOr();
            if (_current.Kind != TokenKind.End)
                throw Error("Unexpected token after Boolean expression.");
            return expression;
        }

        private BooleanExpression ParseOr()
        {
            var operands = new List<BooleanExpression> { ParseAnd() };
            while (_current.Kind == TokenKind.Or)
            {
                Advance();
                operands.Add(ParseAnd());
            }
            return MakeOr(operands);
        }

        private BooleanExpression ParseAnd()
        {
            var operands = new List<BooleanExpression> { ParseUnary() };
            while (_current.Kind == TokenKind.And)
            {
                Advance();
                operands.Add(ParseUnary());
            }
            return MakeAnd(operands);
        }

        private BooleanExpression ParseUnary()
        {
            if (_current.Kind == TokenKind.Not)
            {
                if (++_unaryDepth > MaxParserDepth)
                    throw Error("Boolean expression exceeds the maximum NOT nesting depth.");
                Advance();
                BooleanExpression operand = ParseUnary();
                _unaryDepth--;
                return Negate(operand);
            }

            if (_current.Kind == TokenKind.Identifier)
            {
                string symbol = _current.Text;
                Advance();
                return new VariableExpression(symbol);
            }

            if (_current.Kind == TokenKind.LeftParen)
            {
                if (++_parenthesisDepth > MaxParserDepth)
                    throw Error("Boolean expression exceeds the maximum parenthesis depth.");
                Advance();
                BooleanExpression nested = ParseOr();
                Expect(TokenKind.RightParen, "Expected ')' after Boolean expression.");
                _parenthesisDepth--;
                return nested;
            }

            throw Error("Expected a variable, NOT, or parenthesized Boolean expression.");
        }

        private void Expect(TokenKind kind, string message)
        {
            if (_current.Kind != kind)
                throw Error(message);
            Advance();
        }

        private void Advance() => _current = ReadToken();

        private Token ReadToken()
        {
            while (_position < _text.Length && char.IsWhiteSpace(_text[_position]))
                _position++;
            if (_position >= _text.Length)
                return new(TokenKind.End, string.Empty);

            char current = _text[_position++];
            if (current == '(') return new(TokenKind.LeftParen, "(");
            if (current == ')') return new(TokenKind.RightParen, ")");
            if (!IsIdentifierStart(current))
                throw Error($"Unsupported character '{current}' at position {_position - 1}.");

            int start = _position - 1;
            while (_position < _text.Length)
            {
                char next = _text[_position];
                if (!IsIdentifierStart(next) && next is not (>= '0' and <= '9'))
                    break;
                _position++;
            }

            string word = _text[start.._position];
            if (ReservedWords.Contains(word)
                && !word.Equals("AND", StringComparison.OrdinalIgnoreCase)
                && !word.Equals("OR", StringComparison.OrdinalIgnoreCase)
                && !word.Equals("NOT", StringComparison.OrdinalIgnoreCase))
                throw Error($"Reserved word '{word}' is not a Boolean variable.");
            TokenKind kind = word.ToUpperInvariant() switch
            {
                "AND" => TokenKind.And,
                "OR" => TokenKind.Or,
                "NOT" => TokenKind.Not,
                _ => TokenKind.Identifier
            };
            return new(kind, word);
        }

        private ExpressionParseException Error(string message)
            => new($"{message} (position {_position}).");

        private static BooleanExpression Negate(BooleanExpression expression) => expression switch
        {
            VariableExpression variable => variable with { Negated = !variable.Negated },
            AndExpression and => MakeOr(and.Operands.Select(Negate)),
            OrExpression or => MakeAnd(or.Operands.Select(Negate)),
            _ => throw new InvalidOperationException("Unknown Boolean expression node.")
        };

        private static BooleanExpression MakeAnd(IEnumerable<BooleanExpression> operands)
        {
            BooleanExpression[] flattened = operands
                .SelectMany(x => x is AndExpression and ? and.Operands.AsEnumerable() : new[] { x })
                .ToArray();
            return flattened.Length == 1 ? flattened[0] : new AndExpression(flattened);
        }

        private static BooleanExpression MakeOr(IEnumerable<BooleanExpression> operands)
        {
            BooleanExpression[] flattened = operands
                .SelectMany(x => x is OrExpression or ? or.Operands.AsEnumerable() : new[] { x })
                .ToArray();
            return flattened.Length == 1 ? flattened[0] : new OrExpression(flattened);
        }

        private enum TokenKind { End, Identifier, And, Or, Not, LeftParen, RightParen }
        private readonly record struct Token(TokenKind Kind, string Text);
    }

    private sealed class ExpressionParseException : Exception
    {
        public ExpressionParseException(string message) : base(message) { }
    }

    private sealed class GenerationLimitException : Exception
    {
        public GenerationLimitException(string message) : base(message) { }
    }
}
