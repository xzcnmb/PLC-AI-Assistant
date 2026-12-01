using PlcMcp.Engineering.Models;

namespace PlcMcp.Engineering.Ladder;

/// <summary>
/// Boolean condition tree produced by <see cref="LadderConditionGraph.Reduce"/> for the contact/compare subgraph
/// that feeds one terminal element (coil, timer, counter, …). Text exporters (ST, SCL, mnemonics) walk this tree
/// instead of re-implementing graph logic; the SVG renderer may use it for tooltips.
/// </summary>
public abstract record LadderCondition;

public sealed record ConstCondition(bool Value) : LadderCondition;

public enum ContactForm { NormallyOpen, NormallyClosed, RisingEdge, FallingEdge }

/// <summary>A contact condition. Edge forms need the previous-scan value of <see cref="Variable"/> (emitters add helper snapshots).</summary>
public sealed record ContactCondition(string Variable, ContactForm Form) : LadderCondition;

/// <summary><c>OperandA Operator OperandB</c> with Operator ∈ EQ, NE, GT, GE, LT, LE.</summary>
public sealed record CompareCondition(string Operator, string OperandA, string OperandB) : LadderCondition;

public sealed record NotCondition(LadderCondition Inner) : LadderCondition;
public sealed record AndCondition(IReadOnlyList<LadderCondition> Terms) : LadderCondition;
public sealed record OrCondition(IReadOnlyList<LadderCondition> Alternatives) : LadderCondition;

public enum ConditionReductionMethod { SeriesParallel, PathEnumeration }

public sealed record LadderConditionReduction(
    LadderCondition Condition,
    ConditionReductionMethod Method,
    IReadOnlyList<LadderDiagnostic> Diagnostics);

/// <summary>
/// Reduces the conducting subgraph (contacts + compares) between <see cref="LadderNetwork.LeftRailId"/> and the In port of a
/// terminal element into a <see cref="LadderCondition"/>. Series-parallel reduction yields a minimal formula; bridge-shaped
/// graphs fall back to OR-over-simple-paths, which is still exact for contact networks (power flows iff some path conducts).
/// </summary>
public static class LadderConditionGraph
{
    public const int MaxPaths = 64;

    private readonly record struct CondEdge(string From, string To, LadderCondition Cond);

    public static LadderConditionReduction Reduce(LadderNetwork network, LadderElement terminal)
    {
        var byId = network.Elements.ToDictionary(e => e.Id, StringComparer.Ordinal);
        var diagnostics = new List<LadderDiagnostic>();

        var edges = new List<CondEdge>();
        foreach (var c in network.Connections)
        {
            if (!byId.TryGetValue(c.FromElementId, out var from) || !byId.TryGetValue(c.ToElementId, out var to)) continue;
            if (c.FromPort != LadderElement.OutPort || c.ToPort != LadderElement.InPort) continue;
            if (to.Id != terminal.Id && !LadderIrSchema.ConductsPower(to)) continue;
            if (from.Id != LadderNetwork.LeftRailId && !LadderIrSchema.ConductsPower(from)) continue;
            edges.Add(new CondEdge(from.Id, to.Id, ConditionOf(from)));
        }

        var hasInEdge = network.Connections.Any(c => c.ToElementId == terminal.Id && c.ToPort == LadderElement.InPort);
        if (!hasInEdge)
        {
            diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Error, "LDR-210", $"Element '{terminal.Id}' is not fed by the left power rail.", network.Id, terminal.Id));
            return new LadderConditionReduction(new ConstCondition(false), ConditionReductionMethod.SeriesParallel, diagnostics);
        }

        // Series-parallel reduction over a copy; keep the original for the fallback.
        var work = new List<CondEdge>(edges);
        var nodes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var e in work) { nodes.Add(e.From); nodes.Add(e.To); }

        var changed = true;
        while (changed)
        {
            changed = false;

            // Parallel: merge duplicate (from,to) edges with OR.
            foreach (var g in work.GroupBy(e => (e.From, e.To)).Where(g => g.Count() > 1).ToList())
            {
                var merged = LadderConditionSimplify.Or(g.Select(x => x.Cond).ToList());
                work.RemoveAll(e => e.From == g.Key.From && e.To == g.Key.To);
                work.Add(new CondEdge(g.Key.From, g.Key.To, merged));
                changed = true;
            }
            if (changed) continue;

            // Series: a middle node with exactly one in and one out edge collapses into AND.
            var middle = nodes.FirstOrDefault(n => n != LadderNetwork.LeftRailId && n != terminal.Id
                                                   && work.Count(e => e.To == n) == 1 && work.Count(e => e.From == n) == 1);
            if (middle != null)
            {
                var inE = work.First(e => e.To == middle);
                var outE = work.First(e => e.From == middle);
                work.Remove(inE);
                work.Remove(outE);
                work.Add(new CondEdge(inE.From, outE.To, LadderConditionSimplify.And(inE.Cond, outE.Cond)));
                nodes.Remove(middle);
                changed = true;
            }
        }

        if (work.Count == 1 && work[0].From == LadderNetwork.LeftRailId && work[0].To == terminal.Id)
        {
            return new LadderConditionReduction(work[0].Cond, ConditionReductionMethod.SeriesParallel, diagnostics);
        }

        // Fallback: OR over simple paths (exact for contact networks; formula may be non-minimal).
        var paths = EnumeratePaths(edges, LadderNetwork.LeftRailId, terminal.Id, MaxPaths);
        if (paths.Count == 0)
        {
            diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Error, "LDR-211", $"Element '{terminal.Id}' has no conducting path from the left power rail.", network.Id, terminal.Id));
            return new LadderConditionReduction(new ConstCondition(false), ConditionReductionMethod.PathEnumeration, diagnostics);
        }
        if (paths.Count >= MaxPaths)
        {
            diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Warning, "LDR-212", $"More than {MaxPaths} paths feed '{terminal.Id}'; the condition was truncated.", network.Id, terminal.Id));
        }
        var alternatives = paths.Select(p => LadderConditionSimplify.AndAll(p.Select(e => e.Cond).ToList())).ToList();
        return new LadderConditionReduction(LadderConditionSimplify.Or(alternatives), ConditionReductionMethod.PathEnumeration, diagnostics);
    }

    /// <summary>Reduction for every terminal element of a network, in element order.</summary>
    public static IReadOnlyList<(LadderElement Terminal, LadderConditionReduction Reduction)> ReduceAll(LadderNetwork network)
        => network.Elements.Where(e => e is not PowerRailRight && LadderIrSchema.IsTerminal(e))
            .Select(t => (t, Reduce(network, t)))
            .ToList();

    public static LadderCondition ConditionOf(LadderElement element) => element switch
    {
        NormallyOpenContact n => new ContactCondition(n.Variable ?? string.Empty, ContactForm.NormallyOpen),
        NormallyClosedContact n => new ContactCondition(n.Variable ?? string.Empty, ContactForm.NormallyClosed),
        PositiveEdgeContact n => new ContactCondition(n.Variable ?? string.Empty, ContactForm.RisingEdge),
        NegativeEdgeContact n => new ContactCondition(n.Variable ?? string.Empty, ContactForm.FallingEdge),
        Compare c => new CompareCondition(c.Operator, c.OperandA, c.OperandB),
        _ => new ConstCondition(true)
    };

    private static List<List<CondEdge>> EnumeratePaths(List<CondEdge> edges, string from, string to, int max)
    {
        var result = new List<List<CondEdge>>();
        var visited = new HashSet<string>(StringComparer.Ordinal) { from };
        var path = new List<CondEdge>();

        void Dfs(string node)
        {
            if (result.Count >= max) return;
            if (node == to)
            {
                result.Add(new List<CondEdge>(path));
                return;
            }
            foreach (var e in edges)
            {
                if (e.From != node || visited.Contains(e.To)) continue;
                visited.Add(e.To);
                path.Add(e);
                Dfs(e.To);
                path.RemoveAt(path.Count - 1);
                visited.Remove(e.To);
            }
        }

        Dfs(from);
        return result;
    }

    /// <summary>Every variable referenced by the tree (contacts, compare operands that look like identifiers).</summary>
    public static IReadOnlyList<string> ReferencedVariables(LadderCondition condition)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        void Walk(LadderCondition c)
        {
            switch (c)
            {
                case ContactCondition n: set.Add(n.Variable); break;
                case CompareCondition cmp:
                    if (IsIdentifier(cmp.OperandA)) set.Add(cmp.OperandA);
                    if (IsIdentifier(cmp.OperandB)) set.Add(cmp.OperandB);
                    break;
                case NotCondition n: Walk(n.Inner); break;
                case AndCondition a: foreach (var t in a.Terms) Walk(t); break;
                case OrCondition o: foreach (var t in o.Alternatives) Walk(t); break;
            }
        }
        Walk(condition);
        return set.ToList();
    }

    /// <summary>True for operand strings that are variable names rather than literals (letters/digits/underscore/dot, not starting with a digit).</summary>
    public static bool IsIdentifier(string operand)
    {
        if (string.IsNullOrWhiteSpace(operand)) return false;
        foreach (var part in operand.Split('.'))
        {
            if (part.Length == 0 || !(char.IsLetter(part[0]) || part[0] == '_')) return false;
            foreach (var ch in part)
                if (!char.IsLetterOrDigit(ch) && ch != '_') return false;
        }
        return true;
    }
}

public static class LadderConditionSimplify
{
    public static LadderCondition And(LadderCondition a, LadderCondition b)
    {
        if (a is ConstCondition { Value: true }) return b;
        if (b is ConstCondition { Value: true }) return a;
        if (a is ConstCondition { Value: false } || b is ConstCondition { Value: false }) return new ConstCondition(false);
        var terms = new List<LadderCondition>();
        Flatten(terms, a, and: true);
        Flatten(terms, b, and: true);
        return new AndCondition(terms);
    }

    public static LadderCondition AndAll(IReadOnlyList<LadderCondition> items)
    {
        if (items.Count == 0) return new ConstCondition(true);
        var acc = items[0];
        for (var i = 1; i < items.Count; i++) acc = And(acc, items[i]);
        return acc;
    }

    public static LadderCondition Or(IReadOnlyList<LadderCondition> alternatives)
    {
        var list = new List<LadderCondition>();
        foreach (var a in alternatives) Flatten(list, a, and: false);
        if (list.Any(x => x is ConstCondition { Value: true })) return new ConstCondition(true);
        list = list.Where(x => x is not ConstCondition { Value: false }).ToList();
        return list.Count switch
        {
            0 => new ConstCondition(false),
            1 => list[0],
            _ => new OrCondition(list)
        };
    }

    private static void Flatten(List<LadderCondition> into, LadderCondition c, bool and)
    {
        if (and && c is AndCondition a) into.AddRange(a.Terms);
        else if (!and && c is OrCondition o) into.AddRange(o.Alternatives);
        else into.Add(c);
    }
}

/// <summary>Neutral textual form of a condition tree, used by tests, tooltips and documentation.</summary>
public static class LadderConditionText
{
    public static string ToText(LadderCondition c) => c switch
    {
        ConstCondition k => k.Value ? "TRUE" : "FALSE",
        ContactCondition n => n.Form switch
        {
            ContactForm.NormallyOpen => n.Variable,
            ContactForm.NormallyClosed => $"NOT {n.Variable}",
            ContactForm.RisingEdge => $"R_EDGE({n.Variable})",
            ContactForm.FallingEdge => $"F_EDGE({n.Variable})",
            _ => n.Variable
        },
        CompareCondition cmp => $"{cmp.OperandA} {cmp.Operator} {cmp.OperandB}",
        NotCondition n => $"NOT ({ToText(n.Inner)})",
        AndCondition a => string.Join(" AND ", a.Terms.Select(t => t is OrCondition ? $"({ToText(t)})" : ToText(t))),
        OrCondition o => string.Join(" OR ", o.Alternatives.Select(t => t is AndCondition ? $"({ToText(t)})" : ToText(t))),
        _ => "?"
    };
}
