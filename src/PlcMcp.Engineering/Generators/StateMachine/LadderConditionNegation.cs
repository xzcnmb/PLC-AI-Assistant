using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Models;

namespace PlcMcp.Engineering.Generators.StateMachine;

/// <summary>
/// Rewrites a <see cref="LadderCondition"/> tree so that negations only ever sit on leaves (negation normal form, NNF).
/// Ladder IR can express those directly: a negated normally-open contact is a normally-closed contact and a negated
/// comparison is the comparison with the inverted operator, while there is no ladder element for "NOT of a sub-network".
/// De Morgan rewriting is exact, so no semantics are lost.
/// <list type="bullet">
/// <item>NOT(R_EDGE(x)) / NOT(F_EDGE(x)) has no ladder equivalent: an Error <c>GEN-SM-012</c> is reported and the term
/// collapses to <see cref="ConstCondition"/>(false), which removes it from the surrounding OR / adds a FALSE term to the
/// surrounding AND. Callers must reject programs whose diagnostics contain that code.</item>
/// <item>An operator outside EQ/NE/GT/GE/LT/LE is reported as Error <c>GEN-SM-013</c> and the negated comparison collapses to TRUE.</item>
/// </list>
/// </summary>
public static class LadderConditionNegation
{
    /// <summary>Returns the logical negation of <paramref name="condition"/> in negation normal form.</summary>
    public static LadderCondition Negate(LadderCondition condition, List<LadderDiagnostic>? diagnostics = null)
        => Push(condition, true, diagnostics);

    /// <summary>Returns <paramref name="condition"/> with every negation pushed down to the leaves.</summary>
    public static LadderCondition ToNegationNormalForm(LadderCondition condition, List<LadderDiagnostic>? diagnostics = null)
        => Push(condition, false, diagnostics);

    /// <summary>Inverts a comparison operator (EQ↔NE, GT↔LE, GE↔LT); unknown operators are reported and left unchanged.</summary>
    public static string InvertOperator(string? op, List<LadderDiagnostic>? diagnostics = null) => (op ?? string.Empty).ToUpperInvariant() switch
    {
        "EQ" => "NE",
        "NE" => "EQ",
        "GT" => "LE",
        "GE" => "LT",
        "LT" => "GE",
        "LE" => "GT",
        var other => ReportUnknownOperator(other, diagnostics)
    };

    private static string ReportUnknownOperator(string op, List<LadderDiagnostic>? diagnostics)
    {
        diagnostics?.Add(new LadderDiagnostic(DiagnosticSeverity.Error, StateMachineDiagnosticCodes.UnknownCompareOperator,
            $"Comparison operator '{op}' is not one of EQ, NE, GT, GE, LT, LE and cannot be negated."));
        return op;
    }

    private static LadderCondition Push(LadderCondition condition, bool negate, List<LadderDiagnostic>? diagnostics)
    {
        switch (condition)
        {
            case ConstCondition constant:
                return new ConstCondition(negate ? !constant.Value : constant.Value);

            case ContactCondition contact:
                if (!negate) return contact;
                return contact.Form switch
                {
                    ContactForm.NormallyOpen => contact with { Form = ContactForm.NormallyClosed },
                    ContactForm.NormallyClosed => contact with { Form = ContactForm.NormallyOpen },
                    _ => ReportNegatedEdge(contact, diagnostics)
                };

            case CompareCondition compare:
                return negate
                    ? new CompareCondition(InvertOperator(compare.Operator, diagnostics), compare.OperandA, compare.OperandB)
                    : compare;

            case NotCondition negation:
                return Push(negation.Inner, !negate, diagnostics);

            case AndCondition conjunction:
            {
                var terms = conjunction.Terms.Select(t => Push(t, negate, diagnostics)).ToList();
                return negate ? LadderConditionSimplify.Or(terms) : LadderConditionSimplify.AndAll(terms);
            }

            case OrCondition disjunction:
            {
                var alternatives = disjunction.Alternatives.Select(t => Push(t, negate, diagnostics)).ToList();
                return negate ? LadderConditionSimplify.AndAll(alternatives) : LadderConditionSimplify.Or(alternatives);
            }

            default:
                return new ConstCondition(!negate);
        }
    }

    private static LadderCondition ReportNegatedEdge(ContactCondition contact, List<LadderDiagnostic>? diagnostics)
    {
        diagnostics?.Add(new LadderDiagnostic(DiagnosticSeverity.Error, StateMachineDiagnosticCodes.NegatedEdgeContact,
            $"'{contact.Form}' contact on '{contact.Variable}' would have to be negated; ladder IR has no negated edge contact. " +
            "Use a level condition or an explicit helper variable, or give the competing transition a lower priority."));
        return new ConstCondition(false);
    }
}
