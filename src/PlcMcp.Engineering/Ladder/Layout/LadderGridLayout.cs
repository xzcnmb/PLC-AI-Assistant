namespace PlcMcp.Engineering.Ladder.Layout;

/// <summary>
/// Deterministic grid layout: turns the vendor-neutral <see cref="LadderProgram"/> into the geometry contract
/// <see cref="LadderRenderModel"/> that the SVG renderer consumes. Pure function of the IR plus
/// <see cref="LadderLayoutOptions"/> — it never reads the clock, GUIDs, hashes or any random source, and it never
/// enumerates a <see cref="Dictionary{TKey,TValue}"/> to make an ordering decision, so the same input always yields
/// byte-identical output.
/// <para><b>Algorithm</b></para>
/// <list type="number">
/// <item><b>Columns (BFS / longest series depth).</b> Only Out→In power-flow edges count. The left rail sits in
/// column 0 and every other element starts in column 1; a bounded Bellman-Ford relaxation then pushes each element to
/// <c>max(predColumns) + 1</c>, so series elements advance one column and a merge point lands right of every branch
/// that feeds it. Depth is capped by <see cref="LadderLayoutOptions.MaxColumns"/> so a cyclic/invalid graph cannot
/// make the layout loop. The right rail is placed one column right of the deepest element.</item>
/// <item><b>Rows (parallel branches get auxiliary rows).</b> Columns are filled left to right; inside a column the
/// elements are ordered by the row their first predecessor asked for, then by IR element order. Each element takes the
/// lowest row at or below that preference that is still free <i>in its column</i>, and passes its own row down as the
/// preference of its successors. Parallel alternatives therefore stack on separate rows, branches that re-converge
/// keep the row of their first alternative, and no two elements ever share a cell.</item>
/// <item><b>Comment band.</b> <see cref="RungComment"/> elements carry no ports, so each one gets its own row in a band
/// above the rung and spans the full content width; the electrically meaningful rows start below that band.</item>
/// <item><b>Header band.</b> A network that carries a <see cref="LadderNetwork.Title"/> or
/// <see cref="LadderNetwork.Comment"/> reserves <see cref="HeaderHeight"/> pixels above the grid, because the renderer
/// paints those two baselines at y = 18 / y = 34 network-locally. The band is additive: grid rows, columns and element
/// positions relative to each other are unchanged, and a network without text gets no band.</item>
/// <item><b>Wires.</b> One orthogonal polyline per power-flow edge: two points for a straight connection, four points
/// (horizontal, vertical, horizontal, with the elbow halfway) otherwise. Wires to a rail leave/enter it at the row of
/// the partner element, which keeps rail connections straight.</item>
/// </list>
/// <para><b>Renderer contract</b> (labels are rendering hints, not semantics — the IR stays the source of truth):</para>
/// <list type="bullet">
/// <item><see cref="RenderedElement.Kind"/> is the IR discriminator (<see cref="LadderIrSchema.KindOf"/>).</item>
/// <item>Contacts/coils: <see cref="RenderedElement.Label"/> = variable, sub-label empty. Compare: label =
/// <c>A op B</c>, sub-label = operator. Timers/counters: label = instance, sub-label = preset. Move/Arithmetic:
/// label = target, sub-label = source or <c>A op B</c>. FunctionBlockCall: label = instance, sub-label = block type.
/// VendorInstruction: label = instruction code, sub-label = operands. RungComment: label = text.</item>
/// <item><see cref="RenderedElement.SourceRequirementIds"/> and <see cref="RenderedNetwork.SourceRequirementIds"/> are
/// copied from the IR unchanged (traceability).</item>
/// <item>Rails are emitted last so renderers can paint them over wires; rail rectangles span the rung (content rows).</item>
/// </list>
/// <para>Degenerate inputs are laid out instead of dropped: an element that no connection reaches is placed at its own
/// column/row like any other, a network without elements yields an empty model with valid dimensions, and a missing
/// rail is synthesised (rails always exist per <see cref="LadderIrSchema"/>).</para>
/// </summary>
public sealed class LadderGridLayout
{
    /// <summary>Column index of the left power rail; every rung starts here.</summary>
    public const int LeftRailColumn = 0;

    /// <summary>
    /// Vertical band reserved at the top of a network that carries a <see cref="LadderNetwork.Title"/> or a
    /// <see cref="LadderNetwork.Comment"/>. The SVG renderer paints those two baselines network-locally at y = 18 and
    /// y = 34, so rung content has to start below them; a network without text keeps the full height for its grid.
    /// </summary>
    public const double HeaderHeight = 44;

    /// <summary>Two coordinates closer than this are treated as equal when choosing between a straight and an elbow wire.</summary>
    public const double Tolerance = 0.001;

    private readonly LadderLayoutOptions _options;

    /// <summary>Creates a layout engine with <see cref="LadderLayoutOptions"/> defaults (80 × 40 cells, 8 px margins).</summary>
    public LadderGridLayout()
        : this(new LadderLayoutOptions())
    {
    }

    /// <summary>Creates a layout engine with explicit options. Options are validated once, here.</summary>
    public LadderGridLayout(LadderLayoutOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        _options = options;
    }

    /// <summary>The options in force; exposed so callers can assert the geometry they configured.</summary>
    public LadderLayoutOptions Options => _options;

    /// <summary>Layouts <paramref name="program"/> with the default options.</summary>
    public static LadderRenderModel Layout(LadderProgram program) => new LadderGridLayout().Build(program);

    /// <summary>Layouts <paramref name="program"/> with explicit options.</summary>
    public static LadderRenderModel Layout(LadderProgram program, LadderLayoutOptions options)
        => new LadderGridLayout(options).Build(program);

    /// <summary>Layouts every network of <paramref name="program"/>; network order is preserved.</summary>
    public LadderRenderModel Build(LadderProgram program)
    {
        ArgumentNullException.ThrowIfNull(program);
        IReadOnlyList<LadderNetwork>? declared = program.Networks;
        var networks = new List<RenderedNetwork>();
        if (declared is not null)
        {
            foreach (var network in declared)
            {
                if (network is null) continue;
                networks.Add(BuildNetwork(network));
            }
        }
        return new LadderRenderModel(program.ProgramId, program.Title, networks);
    }

    /// <summary>Layouts one network. Never throws for structurally odd IR (dangling ids, cycles, orphans).</summary>
    public RenderedNetwork BuildNetwork(LadderNetwork network)
    {
        ArgumentNullException.ThrowIfNull(network);
        return new NetworkLayout(network, _options).Run();
    }

    /// <summary>Half-open rectangle in pixels, used for placement and wire anchoring.</summary>
    private readonly record struct Box(double X, double Y, double Width, double Height)
    {
        public double Right => X + Width;
        public double CenterY => Y + Height / 2;
    }

    /// <summary>A power-flow edge of the laid-out network (<see cref="LadderElement.OutPort"/> → <see cref="LadderElement.InPort"/>).</summary>
    private readonly record struct Edge(string From, string To);

    /// <summary>Per-network layout state. One instance per <see cref="BuildNetwork"/> call, never shared.</summary>
    private sealed class NetworkLayout
    {
        private readonly LadderNetwork _network;
        private readonly LadderLayoutOptions _o;

        private readonly List<LadderElement> _content = new();
        private readonly Dictionary<string, int> _contentIndex = new(StringComparer.Ordinal);
        private readonly List<LadderElement> _comments = new();
        private readonly List<Edge> _edges = new();
        private readonly Dictionary<string, LadderElement> _byId = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<string>> _successors = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _column = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _row = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _preferredRow = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Box> _boxes = new(StringComparer.Ordinal);

        private PowerRailLeft _leftRail = PowerRailLeft.Create();
        private PowerRailRight _rightRail = PowerRailRight.Create();
        private int _commentRows;
        private int _contentRows;
        private int _maxContentColumn;
        private int _rightRailColumn;
        private int _rowCount;
        private int _columnCount;
        private double _headerHeight;

        internal NetworkLayout(LadderNetwork network, LadderLayoutOptions options)
        {
            _network = network;
            _o = options;
        }

        internal RenderedNetwork Run()
        {
            Index();
            SplitElements();
            CollectEdges();
            BuildSuccessors();
            AssignColumns();
            AssignRows();
            return Emit();
        }

        // ---- 1. index -------------------------------------------------------------------------------

        private void Index()
        {
            IReadOnlyList<LadderElement>? elements = _network.Elements;
            if (elements is null) return;

            PowerRailLeft? left = null;
            PowerRailRight? right = null;
            foreach (var element in elements)
            {
                if (element is null) continue;
                _byId.TryAdd(element.Id, element);
                left ??= element as PowerRailLeft;
                right ??= element as PowerRailRight;
            }

            // Rails are part of the IR contract; synthesise them rather than failing on a malformed network.
            _leftRail = left ?? PowerRailLeft.Create();
            _rightRail = right ?? PowerRailRight.Create();
            _byId.TryAdd(_leftRail.Id, _leftRail);
            _byId.TryAdd(_rightRail.Id, _rightRail);
        }

        private void SplitElements()
        {
            IReadOnlyList<LadderElement>? elements = _network.Elements;
            if (elements is null) return;

            // Duplicate ids are an IR contract violation (reported by the validator); the first occurrence wins so the
            // layout stays total instead of throwing.
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var element in elements)
            {
                if (element is null) continue;
                if (!seen.Add(element.Id)) continue;
                switch (element)
                {
                    case PowerRailLeft or PowerRailRight:
                        break;
                    case RungComment:
                        _comments.Add(element);
                        break;
                    default:
                        _contentIndex[element.Id] = _content.Count;
                        _content.Add(element);
                        break;
                }
            }
        }

        // ---- 2. edges -------------------------------------------------------------------------------

        private void CollectEdges()
        {
            IReadOnlyList<LadderConnection>? connections = _network.Connections;
            if (connections is null) return;

            var keys = new HashSet<(string, string)>();
            foreach (var connection in connections)
            {
                if (connection is null) continue;
                if (connection.FromElementId is not { Length: > 0 } fromId) continue;
                if (connection.ToElementId is not { Length: > 0 } toId) continue;
                if (!_byId.TryGetValue(fromId, out var from)) continue;
                if (!_byId.TryGetValue(toId, out var to)) continue;
                if (string.Equals(from.Id, to.Id, StringComparison.Ordinal)) continue;
                if (!string.Equals(connection.FromPort, LadderElement.OutPort, StringComparison.Ordinal)) continue;
                if (!string.Equals(connection.ToPort, LadderElement.InPort, StringComparison.Ordinal)) continue;
                if (!LadderIrSchema.HasOutPort(from)) continue;
                if (!LadderIrSchema.HasInPort(to)) continue;
                if (!keys.Add((from.Id, to.Id))) continue; // parallel duplicates are one wire
                _edges.Add(new Edge(from.Id, to.Id));
            }
        }

        private void BuildSuccessors()
        {
            foreach (var element in _content) _successors[element.Id] = new List<string>();
            foreach (var edge in _edges)
            {
                // Rails are the ends of the visual rung, not series links: only content → content edges move columns.
                if (!_successors.TryGetValue(edge.From, out var targets)) continue;
                if (!_contentIndex.ContainsKey(edge.To)) continue;
                if (!targets.Contains(edge.To, StringComparer.Ordinal)) targets.Add(edge.To);
            }
        }

        // ---- 3. columns -----------------------------------------------------------------------------

        private void AssignColumns()
        {
            foreach (var element in _content) _column[element.Id] = 1;
            if (_content.Count == 0)
            {
                _maxContentColumn = 0;
                _rightRailColumn = LeftRailColumn + 1;
                _columnCount = 2;
                return;
            }

            var seriesEdges = new List<Edge>();
            foreach (var edge in _edges)
                if (_contentIndex.ContainsKey(edge.From) && _contentIndex.ContainsKey(edge.To))
                    seriesEdges.Add(edge);

            // Bounded relaxation = longest path from the rail. The pass count is bounded by the element count, so a
            // cycle (which the IR validator rejects) degrades to a deterministic partial assignment instead of hanging.
            var limit = Math.Min(_o.MaxColumns, Math.Max(1, _content.Count + 1));
            for (var pass = 0; pass <= limit; pass++)
            {
                var changed = false;
                foreach (var edge in seriesEdges)
                {
                    var candidate = _column[edge.From] + 1;
                    if (candidate > _o.MaxColumns) continue;
                    if (candidate <= _column[edge.To]) continue;
                    _column[edge.To] = candidate;
                    changed = true;
                }
                if (!changed) break;
            }

            _maxContentColumn = 1;
            foreach (var element in _content)
                _maxContentColumn = Math.Max(_maxContentColumn, _column[element.Id]);
            _rightRailColumn = _maxContentColumn + 1;
            _columnCount = _rightRailColumn + 1;
        }

        // ---- 4. rows --------------------------------------------------------------------------------

        private void AssignRows()
        {
            _commentRows = _comments.Count;

            for (var column = 1; column <= _maxContentColumn; column++)
            {
                var inColumn = new List<LadderElement>();
                foreach (var element in _content)
                    if (_column[element.Id] == column)
                        inColumn.Add(element);

                // Deterministic order: the row the predecessors asked for, then IR element order.
                inColumn.Sort((a, b) =>
                {
                    var cmp = Preferred(a.Id).CompareTo(Preferred(b.Id));
                    return cmp != 0 ? cmp : _contentIndex[a.Id].CompareTo(_contentIndex[b.Id]);
                });

                var taken = new HashSet<int>();
                foreach (var element in inColumn)
                {
                    var row = Preferred(element.Id);
                    while (taken.Contains(row)) row++;
                    taken.Add(row);
                    _row[element.Id] = row;
                    if (!_successors.TryGetValue(element.Id, out var targets)) continue;
                    foreach (var target in targets)
                        _preferredRow[target] = _preferredRow.TryGetValue(target, out var known) ? Math.Min(known, row) : row;
                }
            }

            // The rails always span the rung, so the content band is at least one row high even when the network only
            // carries comments; otherwise the rail rectangles would fall outside the viewBox.
            _contentRows = 1;
            foreach (var element in _content) _contentRows = Math.Max(_contentRows, _row[element.Id] + 1);
            _rowCount = _commentRows + _contentRows;
        }

        private int Preferred(string id) => _preferredRow.TryGetValue(id, out var row) ? row : 0;

        // ---- 5. geometry ----------------------------------------------------------------------------

        private RenderedNetwork Emit()
        {
            var renderElements = new List<RenderedElement>(_content.Count + _comments.Count + 2);

            var elementWidth = Math.Clamp(_o.ElementWidth, 1, _o.CellWidth);
            var elementHeight = Math.Clamp(_o.ElementHeight, 1, _o.CellHeight);
            var railWidth = Math.Clamp(_o.RailWidth, 1, _o.CellWidth);

            // Title/comment text is painted in a fixed header band above the grid; reserve it so text cannot overlap
            // the rung (see <see cref="HeaderHeight"/>).
            _headerHeight = string.IsNullOrWhiteSpace(_network.Title) && string.IsNullOrWhiteSpace(_network.Comment)
                ? 0d
                : HeaderHeight;

            double CellX(int column) => _o.MarginX + column * _o.CellWidth;
            double CellY(int row) => _o.MarginY + _headerHeight + row * _o.CellHeight;

            // Content, ordered left to right then top to bottom (independent of IR element order in the output).
            var placed = new List<LadderElement>(_content);
            placed.Sort((a, b) =>
            {
                var cmp = _column[a.Id].CompareTo(_column[b.Id]);
                if (cmp != 0) return cmp;
                cmp = _row[a.Id].CompareTo(_row[b.Id]);
                return cmp != 0 ? cmp : _contentIndex[a.Id].CompareTo(_contentIndex[b.Id]);
            });

            foreach (var element in placed)
            {
                var x = CellX(_column[element.Id]) + (_o.CellWidth - elementWidth) / 2;
                var y = CellY(_commentRows + _row[element.Id]) + (_o.CellHeight - elementHeight) / 2;
                var box = new Box(x, y, elementWidth, elementHeight);
                _boxes[element.Id] = box;
                renderElements.Add(new RenderedElement(
                    element.Id,
                    LadderIrSchema.KindOf(element),
                    box.X,
                    box.Y,
                    box.Width,
                    box.Height,
                    LabelOf(element),
                    SubLabelOf(element),
                    RequirementIds(element.SourceRequirementIds)));
            }

            // Comment band: one row per comment, spanning the whole content width.
            var span = Math.Max(1, _maxContentColumn);
            var commentWidth = Math.Max(elementWidth, span * _o.CellWidth);
            for (var i = 0; i < _comments.Count; i++)
            {
                var comment = _comments[i];
                var y = CellY(i) + (_o.CellHeight - elementHeight) / 2;
                var box = new Box(CellX(1), y, commentWidth, elementHeight);
                _boxes[comment.Id] = box;
                renderElements.Add(new RenderedElement(
                    comment.Id,
                    LadderIrSchema.KindOf(comment),
                    box.X,
                    box.Y,
                    box.Width,
                    box.Height,
                    LabelOf(comment),
                    SubLabelOf(comment),
                    RequirementIds(comment.SourceRequirementIds)));
            }

            // Rails last: they span the rung and renderers paint them over the wires.
            var railRows = Math.Max(1, _contentRows);
            var railY = CellY(_commentRows);
            var railHeight = railRows * _o.CellHeight;
            var leftRailX = CellX(LeftRailColumn) + (_o.CellWidth - railWidth) / 2;
            var rightRailX = CellX(_rightRailColumn) + (_o.CellWidth - railWidth) / 2;
            var leftRailBox = new Box(leftRailX, railY, railWidth, railHeight);
            var rightRailBox = new Box(rightRailX, railY, railWidth, railHeight);
            _boxes[_leftRail.Id] = leftRailBox;
            _boxes[_rightRail.Id] = rightRailBox;

            if (_o.IncludeRails)
            {
                renderElements.Add(new RenderedElement(
                    _leftRail.Id,
                    nameof(PowerRailLeft),
                    leftRailBox.X,
                    leftRailBox.Y,
                    leftRailBox.Width,
                    leftRailBox.Height,
                    string.Empty,
                    null,
                    RequirementIds(_leftRail.SourceRequirementIds)));
                renderElements.Add(new RenderedElement(
                    _rightRail.Id,
                    nameof(PowerRailRight),
                    rightRailBox.X,
                    rightRailBox.Y,
                    rightRailBox.Width,
                    rightRailBox.Height,
                    string.Empty,
                    null,
                    RequirementIds(_rightRail.SourceRequirementIds)));
            }

            var width = _o.MarginX * 2 + _columnCount * _o.CellWidth;
            // The header band is additive: it never changes the grid dimensions, only where the grid sits.
            var height = _o.MarginY * 2 + _rowCount * _o.CellHeight + _headerHeight;

            return new RenderedNetwork(
                _network.Id,
                _network.Title,
                _network.Comment,
                _rowCount,
                _columnCount,
                width,
                height,
                renderElements,
                BuildWires(),
                RequirementIds(_network.SourceRequirementIds));
        }

        private List<RenderedWire> BuildWires()
        {
            var wires = new List<RenderedWire>(_edges.Count);
            foreach (var edge in _edges)
            {
                if (!_boxes.TryGetValue(edge.From, out var from)) continue;
                if (!_boxes.TryGetValue(edge.To, out var to)) continue;

                var fromIsRail = string.Equals(edge.From, _leftRail.Id, StringComparison.Ordinal);
                var toIsRail = string.Equals(edge.To, _rightRail.Id, StringComparison.Ordinal);

                // Rails are vertical bars: attach at the partner's row so rail connections stay straight.
                var startY = fromIsRail ? to.CenterY : from.CenterY;
                var endY = toIsRail || fromIsRail ? startY : to.CenterY;
                var start = new RenderPoint(from.Right, startY);
                var end = new RenderPoint(to.X, endY);
                wires.Add(new RenderedWire(Orthogonal(start, end), null));
            }
            return wires;
        }

        private static IReadOnlyList<RenderPoint> Orthogonal(RenderPoint start, RenderPoint end)
        {
            if (Math.Abs(start.Y - end.Y) <= Tolerance)
                return [start, new RenderPoint(end.X, end.Y)];
            var mid = (start.X + end.X) / 2;
            return [start, new RenderPoint(mid, start.Y), new RenderPoint(mid, end.Y), new RenderPoint(end.X, end.Y)];
        }

        private static IReadOnlyList<string> RequirementIds(IReadOnlyList<string>? ids) => ids ?? Array.Empty<string>();

        private static string LabelOf(LadderElement element) => element switch
        {
            PowerRailLeft or PowerRailRight => string.Empty,
            RungComment comment => comment.Text,
            Compare compare => $"{compare.OperandA} {compare.Operator} {compare.OperandB}",
            TimerOn timer => timer.Instance,
            TimerOff timer => timer.Instance,
            TimerPulse timer => timer.Instance,
            CounterUp counter => counter.Instance,
            CounterDown counter => counter.Instance,
            CounterUpDown counter => counter.Instance,
            Move move => move.Target,
            Arithmetic arithmetic => arithmetic.Target,
            FunctionBlockCall call => call.Instance,
            VendorInstruction instruction => instruction.InstructionCode,
            _ => element.Variable ?? element.Id
        };

        private static string? SubLabelOf(LadderElement element) => element switch
        {
            Compare compare => compare.Operator,
            TimerOn timer => timer.Preset,
            TimerOff timer => timer.Preset,
            TimerPulse timer => timer.Preset,
            CounterUp counter => counter.Preset,
            CounterDown counter => counter.Preset,
            CounterUpDown counter => counter.Preset,
            Move move => move.Source,
            Arithmetic arithmetic => $"{arithmetic.OperandA} {arithmetic.Operator} {arithmetic.OperandB}",
            FunctionBlockCall call => call.BlockType,
            VendorInstruction instruction => instruction.Operands is { Count: > 0 } operands ? string.Join(" ", operands) : null,
            _ => null
        };
    }
}
