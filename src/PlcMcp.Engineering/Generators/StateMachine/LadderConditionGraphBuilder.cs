using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Models;

namespace PlcMcp.Engineering.Generators.StateMachine;

/// <summary>
/// A condition sub-graph. <see cref="EntryIds"/> are elements whose <see cref="LadderElement.InPort"/> must be fed by the
/// upstream element; <see cref="ExitIds"/> are elements whose <see cref="LadderElement.OutPort"/> feeds downstream.
/// A segment with <see cref="Constant"/> set carries no elements: TRUE means "always conducting" (wire the upstream
/// element straight to the terminal), FALSE means "never conducting" (wire nothing and report a diagnostic).
/// </summary>
public sealed record ConditionGraphSegment(
    IReadOnlyList<string> EntryIds,
    IReadOnlyList<string> ExitIds,
    bool? Constant = null)
{
    /// <summary>True for the two constant segments.</summary>
    public bool IsConstant => Constant.HasValue;

    /// <summary>Always-conducting segment (no elements).</summary>
    public static ConditionGraphSegment True { get; } = new([], [], true);

    /// <summary>Never-conducting segment (no elements).</summary>
    public static ConditionGraphSegment False { get; } = new([], [], false);
}

/// <summary>
/// Emits the ladder IR for a <see cref="LadderCondition"/> tree: series = AND, parallel = OR, contacts and compares = leaves.
/// <para>
/// Element order carries no meaning in the IR, so the builder only produces elements plus the fork/join connections that
/// express the tree: an AND chains the exit ports of one term into the entry ports of the next, an OR unions entries and
/// exits and the caller feeds every entry from the same upstream port. Wiring is explicit
/// (<see cref="Wire"/>), so callers can splice the segment between a power rail and a coil, or between two rungs of a
/// larger graph.
/// </para>
/// <para>
/// Every <see cref="LadderCondition"/> shape is accepted: negations are pushed to the leaves with
/// <see cref="LadderConditionNegation"/> (a negated NO contact becomes an NC contact, a negated comparison gets the
/// inverted operator). Shapes that cannot be expressed in ladder IR are reported in <see cref="Diagnostics"/>.
/// </para>
/// </summary>
public sealed class LadderConditionGraphBuilder
{
    private readonly List<LadderElement> _elements = [];
    private readonly List<LadderConnection> _connections = [];
    private readonly List<LadderDiagnostic> _diagnostics = [];
    private readonly HashSet<(string From, string To)> _wired = [];
    private int _elementCounter;

    /// <summary>Prefix of the generated contact/compare element ids (<c>X1</c>, <c>X2</c>, …). Ids are unique per builder.</summary>
    public string ElementIdPrefix { get; init; } = "X";

    /// <summary>Contacts and compares created so far, in creation order.</summary>
    public IReadOnlyList<LadderElement> Elements => _elements;

    /// <summary>Connections created so far; all of them go from an <c>Out</c> port to an <c>In</c> port.</summary>
    public IReadOnlyList<LadderConnection> Connections => _connections;

    /// <summary>Problems found while emitting (for example a negated edge contact, <c>GEN-SM-012</c>).</summary>
    public IReadOnlyList<LadderDiagnostic> Diagnostics => _diagnostics;

    /// <summary>Adds the elements and connections for <paramref name="condition"/> and returns the segment to wire up.</summary>
    public ConditionGraphSegment Add(LadderCondition condition)
    {
        ArgumentNullException.ThrowIfNull(condition);
        return Emit(condition);
    }

    /// <summary>
    /// Splices <paramref name="condition"/> between <paramref name="sourceElementId"/> (its Out port) and
    /// <paramref name="terminalElementId"/> (its In port). Returns false when the condition is constant FALSE, in which
    /// case nothing is connected and the caller must not emit the terminal.
    /// </summary>
    public bool Wire(string sourceElementId, LadderCondition condition, string terminalElementId)
    {
        var segment = Add(condition);
        if (segment.Constant == false) return false;

        if (segment.Constant == true)
        {
            Connect(sourceElementId, [terminalElementId]);
            return true;
        }

        Connect(sourceElementId, segment.EntryIds);
        foreach (var exit in segment.ExitIds) Connect(exit, [terminalElementId]);
        return true;
    }

    /// <summary>Connects the Out port of <paramref name="fromElementId"/> to the In ports of <paramref name="toElementIds"/>.</summary>
    public void Connect(string fromElementId, IEnumerable<string> toElementIds)
    {
        ArgumentNullException.ThrowIfNull(toElementIds);
        foreach (var to in toElementIds)
        {
            if (!_wired.Add((fromElementId, to))) continue;
            _connections.Add(new LadderConnection(fromElementId, LadderElement.OutPort, to, LadderElement.InPort));
        }
    }

    private void ConnectAll(IEnumerable<string> fromIds, IEnumerable<string> toIds)
    {
        foreach (var from in fromIds) Connect(from, toIds);
    }

    private ConditionGraphSegment Emit(LadderCondition condition)
    {
        switch (condition)
        {
            case ConstCondition constant:
                return constant.Value ? ConditionGraphSegment.True : ConditionGraphSegment.False;

            case NotCondition negation:
                // Emitting "NOT x" means emitting the negation of x (not the negation of "NOT x").
                return Emit(LadderConditionNegation.Negate(negation.Inner, _diagnostics));

            case ContactCondition contact:
                return Leaf(ContactElement(contact));

            case CompareCondition compare:
                return Leaf(new Compare
                {
                    Id = NextId(),
                    Operator = compare.Operator,
                    OperandA = compare.OperandA,
                    OperandB = compare.OperandB,
                    Comment = $"{compare.OperandA} {compare.Operator} {compare.OperandB}"
                });

            case AndCondition conjunction:
                return EmitAnd(conjunction);

            case OrCondition disjunction:
                return EmitOr(disjunction);

            default:
                return ConditionGraphSegment.False;
        }
    }

    private LadderElement ContactElement(ContactCondition contact)
    {
        var id = NextId();
        return contact.Form switch
        {
            ContactForm.NormallyOpen => new NormallyOpenContact { Id = id, Variable = contact.Variable },
            ContactForm.NormallyClosed => new NormallyClosedContact { Id = id, Variable = contact.Variable },
            ContactForm.RisingEdge => new PositiveEdgeContact { Id = id, Variable = contact.Variable },
            ContactForm.FallingEdge => new NegativeEdgeContact { Id = id, Variable = contact.Variable },
            _ => new NormallyOpenContact { Id = id, Variable = contact.Variable }
        };
    }

    private ConditionGraphSegment Leaf(LadderElement element)
    {
        _elements.Add(element);
        return new ConditionGraphSegment([element.Id], [element.Id]);
    }

    private ConditionGraphSegment EmitAnd(AndCondition conjunction)
    {
        ConditionGraphSegment? accumulated = null;
        foreach (var term in conjunction.Terms)
        {
            var segment = Emit(term);
            if (segment.Constant == false) return ConditionGraphSegment.False;
            if (segment.Constant == true) continue;

            if (accumulated is null)
            {
                accumulated = segment;
                continue;
            }

            ConnectAll(accumulated.ExitIds, segment.EntryIds);
            // The chain keeps the first term's entries (fed by the upstream element) and adopts the last term's exits.
            accumulated = new ConditionGraphSegment(accumulated.EntryIds, segment.ExitIds);
        }

        return accumulated ?? ConditionGraphSegment.True;
    }

    private ConditionGraphSegment EmitOr(OrCondition disjunction)
    {
        var entries = new List<string>();
        var exits = new List<string>();
        foreach (var alternative in disjunction.Alternatives)
        {
            var segment = Emit(alternative);
            if (segment.Constant == true) return ConditionGraphSegment.True;
            if (segment.Constant == false) continue;

            entries.AddRange(segment.EntryIds);
            exits.AddRange(segment.ExitIds);
        }

        return entries.Count == 0 ? ConditionGraphSegment.False : new ConditionGraphSegment(entries, exits);
    }

    private string NextId() => $"{ElementIdPrefix}{++_elementCounter}";
}
