namespace PlcMcp.Engineering.Ladder.Rendering;

/// <summary>
/// Deliberately simple, self-contained layout used by <see cref="LadderSvgRenderer"/> while the shared layout engine that
/// owns <see cref="LadderRenderModel"/> does not exist yet. It is a placeholder with a documented, stable contract:
/// <list type="bullet">
/// <item>Columns are the longest path length from the left power rail (the rail sits at column -1), so a series chain
/// advances one grid column per element and parallel branches share columns.</item>
/// <item>Rows are assigned by a depth-first walk from the left power rail: the first successor of an element stays on the
/// same row (series), every further successor starts a new row (parallel branch), every unconnected branch starts a new
/// row. Elements that are not reachable from the rail are still drawn, each on its own trailing row.</item>
/// <item>Element boxes are centred in a <see cref="LadderRenderModel.ColumnWidth"/> × <see cref="LadderRenderModel.RowHeight"/>
/// grid cell; the network reserves <see cref="HeaderHeight"/> pixels at the top for its title/comment.</item>
/// <item>Both power rails are always emitted, even when the network does not declare them, because the IR states that the
/// renderer draws them.</item>
/// <item>It never mutates the IR, never throws on ill-formed graphs (unknown ids, dangling connections, cycles are ignored
/// or clamped) and is fully deterministic.</item>
/// </list>
/// Consumers must not depend on exact coordinates; only on "same input, same model".
/// </summary>
public static class LadderSvgSimplifiedLayout
{
    /// <summary>Pixels reserved at the top of each network for its title and comment.</summary>
    public const double HeaderHeight = 44;

    public const double ContactWidth = 44;

    public const double ContactHeight = 24;

    public const double CoilWidth = 44;

    public const double CoilHeight = 24;

    public const double BlockWidth = 64;

    public const double BlockHeight = 40;

    public const double CommentWidth = 160;

    public const double CommentHeight = 18;

    /// <summary>Stroke width of the rail element boxes; the renderer draws a vertical line through their centre.</summary>
    public const double RailWidth = 4;

    /// <summary>Horizontal distance from the left rail line to the left edge of column 0.</summary>
    public const double RailLead = 40;

    /// <summary>Lays out a whole program. Networks keep their IR order.</summary>
    public static LadderRenderModel Layout(LadderProgram program)
    {
        ArgumentNullException.ThrowIfNull(program);

        var networks = new List<RenderedNetwork>();
        foreach (var network in program.Networks)
        {
            if (network is null) continue;
            networks.Add(LayoutNetwork(network));
        }

        return new LadderRenderModel(program.ProgramId ?? string.Empty, program.Title, networks);
    }

    /// <summary>Lays out a single network.</summary>
    public static RenderedNetwork LayoutNetwork(LadderNetwork network)
    {
        ArgumentNullException.ThrowIfNull(network);

        var elements = network.Elements ?? [];
        var connections = network.Connections ?? [];

        // Ids are the only graph identity; a duplicate id keeps its first declaration so that the drawing stays stable.
        var byId = new Dictionary<string, LadderElement>(StringComparer.Ordinal);
        foreach (var element in elements)
        {
            if (element is null || string.IsNullOrEmpty(element.Id)) continue;
            byId.TryAdd(element.Id, element);
        }

        // Only edges that actually carry power flow are drawn: Out -> In between two known, port-capable elements.
        var edges = new List<(string From, string To)>();
        var successors = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var seenEdges = new HashSet<string>(StringComparer.Ordinal);
        foreach (var connection in connections)
        {
            if (connection is null) continue;
            if (connection.FromPort != LadderElement.OutPort || connection.ToPort != LadderElement.InPort) continue;
            if (!byId.TryGetValue(connection.FromElementId, out var from)) continue;
            if (!byId.TryGetValue(connection.ToElementId, out var to)) continue;
            if (!LadderIrSchema.HasOutPort(from) || !LadderIrSchema.HasInPort(to)) continue;
            if (to is PowerRailRight) continue; // the right rail is a drawing, not a graph node
            if (!seenEdges.Add(from.Id + "\u0000" + to.Id)) continue;

            edges.Add((from.Id, to.Id));
            if (!successors.TryGetValue(from.Id, out var targets))
            {
                targets = new List<string>();
                successors[from.Id] = targets;
            }
            targets.Add(to.Id);
        }

        var depth = ComputeColumns(elements.Count, edges);
        var (rows, rowOf) = AssignRows(elements, edges, successors);

        var rowStride = LadderRenderModel.RowHeight;
        var columnStride = LadderRenderModel.ColumnWidth;
        var contentTop = HeaderHeight + LadderRenderModel.TopMargin;
        var contentHeight = rows * rowStride;
        var railLeftX = LadderRenderModel.LeftMargin;
        var columnStartX = railLeftX + RailLead;

        var maxColumn = 0;
        foreach (var id in rowOf.Keys)
        {
            var column = ColumnOf(depth, id);
            if (column > maxColumn) maxColumn = column;
        }

        var railRightX = columnStartX + (maxColumn + 1) * columnStride;
        var width = railRightX + LadderRenderModel.LeftMargin;
        var height = contentTop + contentHeight + LadderRenderModel.TopMargin;

        var rendered = new List<RenderedElement>(rowOf.Count + 2);
        foreach (var element in elements)
        {
            if (element is null || IsRail(element)) continue;
            if (!rowOf.TryGetValue(element.Id, out var row)) continue;

            var kind = LadderIrSchema.KindOf(element);
            var (elementWidth, elementHeight) = SizeOf(kind);
            var centerY = contentTop + row * rowStride + rowStride / 2;

            double x;
            double y;
            if (LadderSvgKinds.IsComment(kind))
            {
                // Comments are left-aligned text, not a centred symbol.
                x = columnStartX;
                y = centerY - elementHeight / 2;
            }
            else
            {
                var centerX = columnStartX + ColumnOf(depth, element.Id) * columnStride + columnStride / 2;
                x = centerX - elementWidth / 2;
                y = centerY - elementHeight / 2;
            }

            rendered.Add(new RenderedElement(
                element.Id,
                kind,
                x,
                y,
                elementWidth,
                elementHeight,
                LabelOf(element),
                SubLabelOf(element),
                element.SourceRequirementIds ?? []));
        }

        // Rails are always drawn: the IR says the renderer owns the right rail, and every ladder has both.
        rendered.Insert(0, new RenderedElement(
            LadderNetwork.LeftRailId,
            nameof(PowerRailLeft),
            railLeftX - RailWidth / 2,
            contentTop,
            RailWidth,
            contentHeight,
            "L",
            null,
            []));
        rendered.Add(new RenderedElement(
            LadderNetwork.RightRailId,
            nameof(PowerRailRight),
            railRightX - RailWidth / 2,
            contentTop,
            RailWidth,
            contentHeight,
            "R",
            null,
            []));

        var placed = new Dictionary<string, RenderedElement>(StringComparer.Ordinal);
        foreach (var element in rendered) placed.TryAdd(element.Id, element);

        var wires = new List<RenderedWire>(edges.Count + rendered.Count);
        foreach (var (from, to) in edges)
        {
            if (!placed.TryGetValue(from, out var fromElement)) continue;
            if (!placed.TryGetValue(to, out var toElement)) continue;
            wires.Add(WireBetween(fromElement, toElement));
        }

        // Conventional ladder drawing: a terminal element is followed by a stub into the right rail.
        if (placed.TryGetValue(LadderNetwork.RightRailId, out var rightRail))
        {
            var railLineX = rightRail.X + rightRail.Width / 2;
            foreach (var element in rendered)
            {
                if (!LadderSvgKinds.IsTerminal(element.Kind)) continue;
                var y = element.Y + element.Height / 2;
                wires.Add(new RenderedWire(
                    [new RenderPoint(element.X + element.Width, y), new RenderPoint(railLineX, y)],
                    null));
            }
        }

        return new RenderedNetwork(
            network.Id,
            network.Title,
            network.Comment,
            rows,
            maxColumn + 1,
            width,
            height,
            rendered,
            wires,
            network.SourceRequirementIds ?? []);
    }

    /// <summary>Longest path length from the left rail; the rail is depth -1 so the first element sits in column 0.</summary>
    private static Dictionary<string, int> ComputeColumns(int elementCount, List<(string From, string To)> edges)
    {
        var depth = new Dictionary<string, int>(StringComparer.Ordinal) { [LadderNetwork.LeftRailId] = -1 };
        var ceiling = elementCount + 1;

        for (var pass = 0; pass < ceiling; pass++)
        {
            var changed = false;
            foreach (var (from, to) in edges)
            {
                if (!depth.TryGetValue(from, out var fromDepth)) continue;
                var candidate = fromDepth + 1;
                // Clamp so that a cyclic graph cannot produce an absurd number of columns.
                if (candidate > ceiling) continue;
                if (depth.TryGetValue(to, out var current) && current >= candidate) continue;
                depth[to] = candidate;
                changed = true;
            }
            if (!changed) break;
        }

        return depth;
    }

    /// <summary>
    /// Rows: first successor of an element continues on the same row, every other successor opens a new row, so a plain
    /// series chain stays on one row and each parallel branch gets its own.
    /// </summary>
    private static (int RowCount, Dictionary<string, int> RowOf) AssignRows(
        IReadOnlyList<LadderElement> elements,
        List<(string From, string To)> edges,
        Dictionary<string, List<string>> successors)
    {
        var rowOf = new Dictionary<string, int>(StringComparer.Ordinal);
        var nextRow = 0;
        var work = new Stack<(string Id, int Row)>();

        var seeds = new List<(string Id, int Row)>();
        if (successors.TryGetValue(LadderNetwork.LeftRailId, out var railTargets))
        {
            foreach (var target in railTargets) seeds.Add((target, nextRow++));
        }
        else
        {
            // No (or an unconnected) left rail: every element that nothing feeds starts its own rung row.
            foreach (var element in elements)
            {
                if (element is null || IsRail(element)) continue;
                if (edges.Any(edge => edge.To == element.Id)) continue;
                seeds.Add((element.Id, nextRow++));
            }
        }

        for (var i = seeds.Count - 1; i >= 0; i--) work.Push(seeds[i]);

        while (work.Count > 0)
        {
            var (id, row) = work.Pop();
            if (!rowOf.TryAdd(id, row)) continue;
            if (!successors.TryGetValue(id, out var targets) || targets.Count == 0) continue;

            var planned = new List<(string Id, int Row)>(targets.Count);
            for (var i = 0; i < targets.Count; i++)
            {
                planned.Add((targets[i], i == 0 ? row : nextRow++));
            }
            // Reverse push so that the same-row continuation is popped (and therefore walked) first.
            for (var i = planned.Count - 1; i >= 0; i--) work.Push(planned[i]);
        }

        foreach (var element in elements)
        {
            if (element is null || IsRail(element)) continue;
            if (rowOf.ContainsKey(element.Id)) continue;
            rowOf[element.Id] = nextRow++; // unreachable elements stay visible, each on its own trailing row
        }

        return (Math.Max(1, nextRow), rowOf);
    }

    private static int ColumnOf(Dictionary<string, int> depth, string id)
        => depth.TryGetValue(id, out var value) ? Math.Max(0, value) : 0;

    private static bool IsRail(LadderElement element) => element is PowerRailLeft or PowerRailRight;

    private static (double Width, double Height) SizeOf(string kind)
    {
        if (LadderSvgKinds.IsContact(kind)) return (ContactWidth, ContactHeight);
        if (LadderSvgKinds.IsCoil(kind)) return (CoilWidth, CoilHeight);
        if (LadderSvgKinds.IsComment(kind)) return (CommentWidth, CommentHeight);
        if (LadderSvgKinds.IsRail(kind)) return (RailWidth, ContactHeight);
        return (BlockWidth, BlockHeight);
    }

    private static RenderedWire WireBetween(RenderedElement from, RenderedElement to)
    {
        var fromIsRail = LadderSvgKinds.IsRail(from.Kind);
        var toIsRail = LadderSvgKinds.IsRail(to.Kind);

        // A rail spans every row, so a wire touching one takes its vertical position from the other end.
        var toY = toIsRail ? CenterY(from) : CenterY(to);
        var fromY = fromIsRail ? toY : CenterY(from);
        var fromX = fromIsRail ? CenterX(from) : from.X + from.Width;
        var toX = toIsRail ? CenterX(to) : to.X;

        if (Math.Abs(fromY - toY) < 0.001d)
        {
            return new RenderedWire([new RenderPoint(fromX, fromY), new RenderPoint(toX, toY)], null);
        }

        var midX = Math.Round((fromX + toX) / 2, 2, MidpointRounding.AwayFromZero);
        return new RenderedWire(
            [
                new RenderPoint(fromX, fromY),
                new RenderPoint(midX, fromY),
                new RenderPoint(midX, toY),
                new RenderPoint(toX, toY)
            ],
            null);
    }

    private static double CenterX(RenderedElement element) => element.X + element.Width / 2;

    private static double CenterY(RenderedElement element) => element.Y + element.Height / 2;

    // ---- Text carried by the render model ----------------------------------------------------

    private static string LabelOf(LadderElement element) => element switch
    {
        TimerOn timer => timer.Instance,
        TimerOff timer => timer.Instance,
        TimerPulse timer => timer.Instance,
        CounterUp counter => counter.Instance,
        CounterDown counter => counter.Instance,
        CounterUpDown counter => counter.Instance,
        Compare compare => compare.OperandA + " " + CompareOperatorText(compare.Operator) + " " + compare.OperandB,
        Move => "MOVE",
        Arithmetic arithmetic => arithmetic.Operator,
        FunctionBlockCall call => call.BlockType,
        VendorInstruction vendor => vendor.InstructionCode,
        RungComment comment => comment.Text,
        _ => element.Variable ?? element.Id
    };

    private static string? SubLabelOf(LadderElement element) => element switch
    {
        TimerOn timer => Join("TON", timer.Preset),
        TimerOff timer => Join("TOF", timer.Preset),
        TimerPulse timer => Join("TP", timer.Preset),
        CounterUp counter => Join("CTU", "PV=" + counter.Preset, Prefix("R=", counter.Reset)),
        CounterDown counter => Join("CTD", "PV=" + counter.Preset, Prefix("LD=", counter.Load)),
        CounterUpDown counter => Join("CTUD", "PV=" + counter.Preset,
            Prefix("CD=", counter.CountDown), Prefix("R=", counter.Reset), Prefix("LD=", counter.Load)),
        Move move => move.Source + " -> " + move.Target,
        Arithmetic arithmetic => arithmetic.Target + " := " + arithmetic.OperandA + " " +
                                 ArithmeticOperatorText(arithmetic.Operator) + " " + arithmetic.OperandB,
        FunctionBlockCall call => call.Instance,
        VendorInstruction vendor => Join(vendor.Vendor, vendor.Operands is { Count: > 0 } ? string.Join(" ", vendor.Operands) : null),
        _ => element.Comment
    };

    private static string? Prefix(string prefix, string? value) => string.IsNullOrEmpty(value) ? null : prefix + value;

    private static string Join(params string?[] parts)
        => string.Join(" ", parts.Where(part => !string.IsNullOrWhiteSpace(part)));

    private static string CompareOperatorText(string? op) => op switch
    {
        "EQ" => "=",
        "NE" => "<>",
        "GT" => ">",
        "GE" => ">=",
        "LT" => "<",
        "LE" => "<=",
        _ => op ?? "?"
    };

    private static string ArithmeticOperatorText(string? op) => op switch
    {
        "ADD" => "+",
        "SUB" => "-",
        "MUL" => "*",
        "DIV" => "/",
        "MOD" => "MOD",
        _ => op ?? "?"
    };
}
