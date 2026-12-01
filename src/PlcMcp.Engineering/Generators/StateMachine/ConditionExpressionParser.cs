using System.Globalization;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Models;

namespace PlcMcp.Engineering.Generators.StateMachine;

/// <summary>
/// One structured error produced while tokenizing or parsing a condition expression.
/// <see cref="Position"/> is a 0-based character offset into the expression, <see cref="Length"/> the length of the
/// offending token (0 when the error points at the end of input).
/// </summary>
public sealed record ConditionParseError(int Position, int Length, string Message, string? TokenText = null)
{
    /// <summary>Renders the error as one human readable line, for example <c>Expected ')', found end of expression (position 6).</c></summary>
    public string Describe()
        => TokenText is { Length: > 0 }
            ? $"{Message} (position {Position}, near '{TokenText}')"
            : $"{Message} (position {Position})";
}

/// <summary>
/// Result of <see cref="ConditionExpressionParser.Parse"/>. On failure <see cref="Condition"/> is null and
/// <see cref="Errors"/> carries at least one structured <see cref="ConditionParseError"/>; <see cref="Diagnostics"/>
/// mirrors the same failures as <c>GEN-SM-005</c> ladder diagnostics so that generators can merge them into their report.
/// </summary>
public sealed record ConditionParseResult
{
    /// <summary>True when a complete condition tree was produced.</summary>
    public bool Success { get; init; }

    /// <summary>The parsed tree; a <see cref="ConstCondition"/> for constant expressions such as <c>true</c> or <c>0</c>.</summary>
    public LadderCondition? Condition { get; init; }

    /// <summary>Variable names referenced by the expression, in first-appearance order, literals excluded.</summary>
    public IReadOnlyList<string> Variables { get; init; } = [];

    /// <summary>Structured errors; empty when <see cref="Success"/> is true.</summary>
    public IReadOnlyList<ConditionParseError> Errors { get; init; } = [];

    /// <summary>The errors mapped to ladder diagnostics (code <c>GEN-SM-005</c>).</summary>
    public IReadOnlyList<LadderDiagnostic> Diagnostics { get; init; } = [];

    internal static ConditionParseResult Ok(LadderCondition condition, IReadOnlyList<string> variables)
        => new() { Success = true, Condition = condition, Variables = variables };

    internal static ConditionParseResult Failure(IReadOnlyList<ConditionParseError> errors)
        => new()
        {
            Success = false,
            Condition = null,
            Errors = errors,
            Diagnostics = errors
                .Select(e => new LadderDiagnostic(DiagnosticSeverity.Error, StateMachineDiagnosticCodes.ConditionParseFailed, e.Describe()))
                .ToList()
        };
}

/// <summary>
/// Parses the boolean condition language declared in <see cref="PlcMcp.Engineering.Projects.ConditionExpression.Grammar"/>:
/// <code>
/// or         := and ( ('OR' | '||') and )*
/// and        := unary ( ('AND' | '&&') unary )*
/// unary      := ('NOT' | '!') unary | primary
/// primary    := '(' or ')' | edge | comparison | operand
/// edge       := ('R_EDGE' | 'R_TRIG') '(' operand ')'  |  ('F_EDGE' | 'F_TRIG' | 'FAL') '(' operand ')'
/// comparison := operand ( ('=' | '==' | '!=' | '<>' | '<' | '<=' | '>' | '>=') operand )?
/// operand    := IDENTIFIER (dotted names allowed) | LITERAL (true/false, number, 'text', T#3s)
/// </code>
/// Output is a <see cref="LadderCondition"/> tree, the same tree shape that
/// <see cref="PlcMcp.Engineering.Ladder.LadderConditionGraph.Reduce"/> returns, so callers can compare, print
/// (<see cref="PlcMcp.Engineering.Ladder.LadderConditionText"/>) and reduce it without a second abstraction.
/// A bare BOOL operand becomes a normally-open <see cref="ContactCondition"/>; <c>!x</c> folds to a normally-closed contact;
/// a comparison becomes a <see cref="CompareCondition"/> with an IR operator (EQ, NE, GT, GE, LT, LE).
/// Case-insensitive keywords; <c>//</c> starts a line comment. Parsing is fail-fast: the first syntax error aborts and is
/// reported with its position.
/// </summary>
public static class ConditionExpressionParser
{
    /// <summary>Diagnostic code used for every parse failure (<c>GEN-SM-005</c>).</summary>
    public const string ParseErrorCode = StateMachineDiagnosticCodes.ConditionParseFailed;

    /// <summary>Parses <paramref name="expression"/>; never throws for malformed input.</summary>
    public static ConditionParseResult Parse(string? expression)
    {
        var errors = new List<ConditionParseError>();
        if (string.IsNullOrWhiteSpace(expression))
        {
            errors.Add(new ConditionParseError(0, 0, "The condition expression is empty."));
            return ConditionParseResult.Failure(errors);
        }

        var tokens = Tokenize(expression, errors);
        if (errors.Count > 0) return ConditionParseResult.Failure(errors);

        var parser = new Parser(tokens, errors);
        var condition = parser.ParseAll();
        return condition is null
            ? ConditionParseResult.Failure(errors)
            : ConditionParseResult.Ok(condition, parser.Variables);
    }

    /// <summary>Convenience wrapper: true when the expression parsed, in which case <paramref name="condition"/> is set.</summary>
    public static bool TryParse(string? expression, out LadderCondition? condition)
    {
        var result = Parse(expression);
        condition = result.Condition;
        return result.Success;
    }

    // ---- Tokenizer -------------------------------------------------------------------------

    private enum TokenKind
    {
        End,
        Identifier,
        Literal,
        AndAlso,
        OrElse,
        Not,
        OpenParen,
        CloseParen,
        Comparison,
        RisingEdge,
        FallingEdge
    }

    private readonly record struct Token(TokenKind Kind, string Text, int Position);

    private static readonly string[] TimeUnitPrefixes = ["T", "TIME", "LT", "LTIME"];

    private static List<Token> Tokenize(string text, List<ConditionParseError> errors)
    {
        var tokens = new List<Token>();
        var i = 0;
        while (i < text.Length)
        {
            var ch = text[i];

            if (char.IsWhiteSpace(ch)) { i++; continue; }

            if (ch == '/' && i + 1 < text.Length && text[i + 1] == '/')
            {
                while (i < text.Length && text[i] != '\n') i++;
                continue;
            }

            if (ch == '(') { tokens.Add(new Token(TokenKind.OpenParen, "(", i)); i++; continue; }
            if (ch == ')') { tokens.Add(new Token(TokenKind.CloseParen, ")", i)); i++; continue; }

            if (ch == '&')
            {
                if (i + 1 < text.Length && text[i + 1] == '&') { tokens.Add(new Token(TokenKind.AndAlso, "&&", i)); i += 2; }
                else { errors.Add(new ConditionParseError(i, 1, "Unexpected character '&'; use '&&' or AND.", "&")); i++; }
                continue;
            }

            if (ch == '|')
            {
                if (i + 1 < text.Length && text[i + 1] == '|') { tokens.Add(new Token(TokenKind.OrElse, "||", i)); i += 2; }
                else { errors.Add(new ConditionParseError(i, 1, "Unexpected character '|'; use '||' or OR.", "|")); i++; }
                continue;
            }

            if (ch == '!')
            {
                if (i + 1 < text.Length && text[i + 1] == '=') { tokens.Add(new Token(TokenKind.Comparison, "!=", i)); i += 2; }
                else { tokens.Add(new Token(TokenKind.Not, "!", i)); i++; }
                continue;
            }

            if (ch == '=')
            {
                if (i + 1 < text.Length && text[i + 1] == '=') { tokens.Add(new Token(TokenKind.Comparison, "==", i)); i += 2; }
                else { tokens.Add(new Token(TokenKind.Comparison, "=", i)); i++; }
                continue;
            }

            if (ch == '<')
            {
                if (i + 1 < text.Length && text[i + 1] == '=') { tokens.Add(new Token(TokenKind.Comparison, "<=", i)); i += 2; }
                else if (i + 1 < text.Length && text[i + 1] == '>') { tokens.Add(new Token(TokenKind.Comparison, "<>", i)); i += 2; }
                else { tokens.Add(new Token(TokenKind.Comparison, "<", i)); i++; }
                continue;
            }

            if (ch == '>')
            {
                if (i + 1 < text.Length && text[i + 1] == '=') { tokens.Add(new Token(TokenKind.Comparison, ">=", i)); i += 2; }
                else { tokens.Add(new Token(TokenKind.Comparison, ">", i)); i++; }
                continue;
            }

            if (ch == '\'')
            {
                var start = i;
                i++;
                while (i < text.Length && text[i] != '\'') i++;
                if (i >= text.Length)
                {
                    errors.Add(new ConditionParseError(start, 1, "Unterminated text literal; a closing quote is missing.", "'"));
                    return tokens;
                }
                i++; // closing quote
                tokens.Add(new Token(TokenKind.Literal, text[start..i], start));
                continue;
            }

            if (char.IsDigit(ch))
            {
                var start = i;
                while (i < text.Length && char.IsDigit(text[i])) i++;
                if (i + 1 < text.Length && text[i] == '.' && char.IsDigit(text[i + 1]))
                {
                    i++;
                    while (i < text.Length && char.IsDigit(text[i])) i++;
                }
                if (i < text.Length && (text[i] == 'e' || text[i] == 'E'))
                {
                    var save = i;
                    i++;
                    if (i < text.Length && (text[i] == '+' || text[i] == '-')) i++;
                    if (i < text.Length && char.IsDigit(text[i])) { while (i < text.Length && char.IsDigit(text[i])) i++; }
                    else i = save;
                }
                tokens.Add(new Token(TokenKind.Literal, text[start..i], start));
                continue;
            }

            if (char.IsLetter(ch) || ch == '_')
            {
                var start = i;
                while (i < text.Length && (char.IsLetterOrDigit(text[i]) || text[i] == '_')) i++;
                // Dotted instance members (T1.Q, Motor.Start) stay one identifier.
                while (i + 1 < text.Length && text[i] == '.' && (char.IsLetter(text[i + 1]) || text[i + 1] == '_'))
                {
                    i++;
                    while (i < text.Length && (char.IsLetterOrDigit(text[i]) || text[i] == '_')) i++;
                }

                var word = text[start..i];

                // TIME literal: T#3s / TIME#500ms / LT#1m30s.
                if (i < text.Length && text[i] == '#' && TimeUnitPrefixes.Contains(word, StringComparer.OrdinalIgnoreCase))
                {
                    i++;
                    while (i < text.Length && (char.IsLetterOrDigit(text[i]) || text[i] == '.' || text[i] == '+' || text[i] == '-')) i++;
                    tokens.Add(new Token(TokenKind.Literal, text[start..i], start));
                    continue;
                }

                var kind = word.ToUpperInvariant() switch
                {
                    "AND" => TokenKind.AndAlso,
                    "OR" => TokenKind.OrElse,
                    "NOT" => TokenKind.Not,
                    "TRUE" or "FALSE" => TokenKind.Literal,
                    "R_EDGE" or "R_TRIG" => TokenKind.RisingEdge,
                    "F_EDGE" or "F_TRIG" or "FAL" => TokenKind.FallingEdge,
                    _ => TokenKind.Identifier
                };
                tokens.Add(new Token(kind, word, start));
                continue;
            }

            errors.Add(new ConditionParseError(i, 1, $"Unexpected character '{ch}'.", ch.ToString()));
            i++;
        }

        tokens.Add(new Token(TokenKind.End, string.Empty, text.Length));
        return tokens;
    }

    // ---- Recursive descent -----------------------------------------------------------------

    private sealed class Parser
    {
        private readonly List<Token> _tokens;
        private readonly List<ConditionParseError> _errors;
        private readonly List<string> _variables = [];
        private int _index;

        public Parser(List<Token> tokens, List<ConditionParseError> errors)
        {
            _tokens = tokens;
            _errors = errors;
        }

        public IReadOnlyList<string> Variables => _variables;

        private Token Peek => _tokens[_index];

        private Token Advance() => _tokens[_index++];

        /// <summary>Returns null when the expression is malformed; the error was appended to <c>_errors</c>.</summary>
        public LadderCondition? ParseAll()
        {
            try
            {
                var condition = ParseOr();
                if (Peek.Kind != TokenKind.End)
                    Fail($"Unexpected token '{Peek.Text}' after the end of the expression.", Peek);
                return condition;
            }
            catch (ParseAbort)
            {
                return null;
            }
        }

        private LadderCondition ParseOr()
        {
            var terms = new List<LadderCondition> { ParseAnd() };
            while (Peek.Kind == TokenKind.OrElse)
            {
                Advance();
                terms.Add(ParseAnd());
            }
            return terms.Count == 1 ? terms[0] : LadderConditionSimplify.Or(terms);
        }

        private LadderCondition ParseAnd()
        {
            var terms = new List<LadderCondition> { ParseUnary() };
            while (Peek.Kind == TokenKind.AndAlso)
            {
                Advance();
                terms.Add(ParseUnary());
            }
            return terms.Count == 1 ? terms[0] : LadderConditionSimplify.AndAll(terms);
        }

        private LadderCondition ParseUnary()
        {
            if (Peek.Kind == TokenKind.Not)
            {
                Advance();
                return FoldNot(ParseUnary());
            }
            return ParsePrimary();
        }

        /// <summary>Folds <c>!x</c> into a normally-closed contact and drops double negation so the tree stays ladder-shaped.</summary>
        private static LadderCondition FoldNot(LadderCondition inner) => inner switch
        {
            ContactCondition { Form: ContactForm.NormallyOpen } c => c with { Form = ContactForm.NormallyClosed },
            ContactCondition { Form: ContactForm.NormallyClosed } c => c with { Form = ContactForm.NormallyOpen },
            NotCondition n => n.Inner,
            ConstCondition k => new ConstCondition(!k.Value),
            _ => new NotCondition(inner)
        };

        private LadderCondition ParsePrimary()
        {
            switch (Peek.Kind)
            {
                case TokenKind.OpenParen:
                {
                    Advance();
                    var inner = ParseOr();
                    if (Peek.Kind != TokenKind.CloseParen)
                        Fail($"Expected ')', found {Describe(Peek)}.", Peek);
                    Advance();
                    return inner;
                }
                case TokenKind.RisingEdge:
                case TokenKind.FallingEdge:
                {
                    var token = Advance();
                    var form = token.Kind == TokenKind.RisingEdge ? ContactForm.RisingEdge : ContactForm.FallingEdge;
                    if (Peek.Kind != TokenKind.OpenParen)
                        Fail($"Expected '(' after '{token.Text}', found {Describe(Peek)}.", Peek);
                    Advance();
                    var operand = ParseOperand();
                    if (Peek.Kind != TokenKind.CloseParen)
                        Fail($"Expected ')' after the '{token.Text}' operand, found {Describe(Peek)}.", Peek);
                    Advance();
                    if (!LadderConditionGraph.IsIdentifier(operand))
                        Fail($"'{token.Text}' needs a BOOL variable name, found '{operand}'.", token);
                    return new ContactCondition(operand, form);
                }
                default:
                    return ParseComparison();
            }
        }

        private LadderCondition ParseComparison()
        {
            var operandToken = Peek;
            var left = ParseOperand();
            if (Peek.Kind != TokenKind.Comparison)
                return OperandCondition(left, operandToken);

            var op = Advance();
            var right = ParseOperand();
            return new CompareCondition(MapOperator(op), left, right);
        }

        private string ParseOperand()
        {
            var token = Peek;
            if (token.Kind is not (TokenKind.Identifier or TokenKind.Literal))
                Fail($"Expected a variable name or literal, found {Describe(token)}.", token);

            Advance();
            if (token.Kind == TokenKind.Identifier && !_variables.Contains(token.Text, StringComparer.Ordinal))
                _variables.Add(token.Text);
            return token.Text;
        }

        /// <summary>A bare operand used as a whole condition: identifier → NO contact, true/false/0/number → constant.</summary>
        private LadderCondition OperandCondition(string operand, Token token)
        {
            switch (operand.ToUpperInvariant())
            {
                case "TRUE": return new ConstCondition(true);
                case "FALSE": return new ConstCondition(false);
            }

            if (LadderConditionGraph.IsIdentifier(operand))
                return new ContactCondition(operand, ContactForm.NormallyOpen);

            if (operand.Length > 0 && operand[0] == '\'')
                Fail($"A text literal {operand} is not a boolean condition; compare it against a variable.", token);

            if (double.TryParse(operand, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
                return new ConstCondition(number != 0);

            if (LadderValue.TryParseTime(operand, out _))
                Fail($"A TIME literal '{operand}' is not a boolean condition; compare it against a variable.", token);

            Fail($"'{operand}' cannot be used as a condition.", token);
            return new ConstCondition(false); // unreachable: Fail always throws
        }

        private static string MapOperator(Token token) => token.Text switch
        {
            "=" or "==" => "EQ",
            "!=" or "<>" => "NE",
            ">" => "GT",
            ">=" or "=>" => "GE",
            "<" => "LT",
            "<=" or "=<" => "LE",
            _ => "EQ"
        };

        private static string Describe(Token token) => token.Kind switch
        {
            TokenKind.End => "end of expression",
            TokenKind.Literal => $"literal '{token.Text}'",
            _ => $"'{token.Text}'"
        };

        private void Fail(string message, Token token)
        {
            _errors.Add(new ConditionParseError(token.Position, token.Text.Length, message, token.Text));
            throw new ParseAbort();
        }
    }

    private sealed class ParseAbort : Exception
    {
    }
}
