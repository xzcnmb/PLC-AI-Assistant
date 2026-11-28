using System.Globalization;
using System.Security;
using System.Text;
using PlcMcp.Engineering.Ladder;

namespace PlcMcp.Engineering.Ladder.Rendering;

/// <summary>
/// Severity for deterministic ladder preview diagnostics. These diagnostics describe
/// the IR/preview only; they are not vendor compiler diagnostics.
/// </summary>
public enum LadderRenderDiagnosticSeverity
{
    Info,
    Warning,
    Error
}

public sealed record LadderRenderDiagnostic(
    LadderRenderDiagnosticSeverity Severity,
    string Code,
    string Message,
    string? NetworkId = null,
    string? NodeId = null);

/// <summary>
/// Geometry and resource budgets for the untrusted, preview-only SVG renderer.
///
/// Every budget is a hard ceiling that survives <see cref="Normalize"/>, so a caller cannot
/// disable a limit by passing a very large value. Programs above a ceiling are rejected before
/// layout: no SVG is ever built from an unbounded IR.
/// </summary>
public sealed record LadderSvgRenderOptions(
    int NodeWidth = 112,
    int NodeHeight = 48,
    int ColumnGap = 56,
    int RowGap = 30,
    int NetworkGap = 48,
    int Margin = 24,
    int MaxNodesPerNetwork = 500,
    int MaxNetworks = 100,
    int MaxTotalNodes = 5000,
    int MaxConnectionsPerNetwork = 2000,
    int MaxTotalConnections = 10000,
    int MaxTextLength = 2048,
    int MaxSvgChars = 4_000_000,
    int MaxWidth = 8192,
    int MaxHeight = 65536)
{
    /// <summary>Ceilings applied to the caller-supplied budgets themselves.</summary>
    public const int NodesPerNetworkCeiling = 5000;
    public const int NetworksCeiling = 500;
    public const int TotalNodesCeiling = 20000;
    public const int ConnectionsPerNetworkCeiling = 20000;
    public const int TotalConnectionsCeiling = 100000;
    public const int TextLengthCeiling = 8192;
    public const int SvgCharsCeiling = 8_000_000;
    public const int WidthCeiling = 32768;
    public const int HeightCeiling = 262144;

    /// <summary>Parameters drawn inside a function-block glyph. The rest are diagnosed.</summary>
    public const int MaxDrawnParameters = 3;

    /// <summary>Label lines drawn per node before the label is shortened with an ellipsis.</summary>
    public const int MaxLabelLines = 2;

    /// <summary>Identifiers quoted inside one diagnostic message.</summary>
    public const int MaxQuotedIds = 10;

    /// <summary>Column gaps examined when routing a wire around node bodies.</summary>
    public const int MaxRouteCandidates = 16;

    /// <summary>Minimum space needed for operand labels and routed row-gap wires.</summary>
    public const int MinimumRowGap = 40;

    /// <summary>Clamps every value into a safe range.</summary>
    public LadderSvgRenderOptions Normalize()
        => this with
        {
            NodeWidth = Math.Clamp(NodeWidth, 32, 512),
            NodeHeight = Math.Clamp(NodeHeight, 24, 256),
            ColumnGap = Math.Clamp(ColumnGap, 8, 256),
            RowGap = Math.Clamp(RowGap, MinimumRowGap, 256),
            NetworkGap = Math.Clamp(NetworkGap, 8, 256),
            Margin = Math.Clamp(Margin, 8, 256),
            MaxNodesPerNetwork = Math.Clamp(MaxNodesPerNetwork, 1, NodesPerNetworkCeiling),
            MaxNetworks = Math.Clamp(MaxNetworks, 1, NetworksCeiling),
            MaxTotalNodes = Math.Clamp(MaxTotalNodes, 1, TotalNodesCeiling),
            MaxConnectionsPerNetwork = Math.Clamp(MaxConnectionsPerNetwork, 1, ConnectionsPerNetworkCeiling),
            MaxTotalConnections = Math.Clamp(MaxTotalConnections, 1, TotalConnectionsCeiling),
            MaxTextLength = Math.Clamp(MaxTextLength, 16, TextLengthCeiling),
            MaxSvgChars = Math.Clamp(MaxSvgChars, 1024, SvgCharsCeiling),
            MaxWidth = Math.Clamp(MaxWidth, 256, WidthCeiling),
            MaxHeight = Math.Clamp(MaxHeight, 256, HeightCeiling)
        };
}

public sealed record LadderSvgRenderResult(
    bool Success,
    string Svg,
    IReadOnlyList<LadderRenderDiagnostic> Diagnostics,
    bool IsPreview = true,
    string PreviewDisclaimer = "Preview only; this SVG is not a vendor-native PLC ladder project.");

/// <summary>
/// Deterministically lays out and renders the public Ladder IR as a safe, preview-only SVG.
///
/// The renderer only consumes <see cref="LadderProgram"/>: it writes no IR, no artifact and no
/// vendor project. <c>Success</c> means the IR was drawable by this preview, never that a PLC IDE
/// can import or compile it.
/// </summary>
/// <remarks>
/// Layout is input-order independent. Nodes and connections are canonicalised by ordinal
/// identifier before geometry is computed, so the same graph always yields byte-identical SVG.
/// All numbers use the invariant culture and all user text is XML-escaped.
/// </remarks>
public sealed class LadderSvgRenderer
{
    // Integer coordinates only: no floating point and no culture-sensitive formatting.
    private const int TitleBand = 26;
    private const int CommentBand = 16;
    private const int FooterBand = 18;
    private const int TitleFontSize = 13;
    private const int CommentFontSize = 11;
    private const int LabelFontSize = 11;
    private const int NameFontSize = 12;
    private const int PinFontSize = 10;
    private const int LabelLineHeight = LabelFontSize + 2;
    private const int LabelBand = LadderSvgRenderOptions.MaxLabelLines * LabelLineHeight;
    private const int BlockHeaderBand = 20;
    private const int BlockOperandBand = 12;
    private const int BlockPinBand = 15;
    private const int BlockParamBand = 12;
    private const int BlockPadding = 10;
    private const int MinGlyphHeight = 40;
    private const int MinRailGutter = 14;
    private const int FeedbackLaneGap = 8;
    private const int FeedbackLaneBand = 10;
    private const int MinNodeGap = 4;
    private const int MaxDiagnosticIdChars = 128;
    private const string Ellipsis = "\u2026";
    private const string Watermark = "PREVIEW ONLY - not a vendor-native ladder project";

    /// <summary>Renders a deterministic preview of the IR. Never throws for malformed input.</summary>
    public LadderSvgRenderResult Render(
        LadderProgram? program,
        LadderSvgRenderOptions? options = null)
    {
        var settings = (options ?? new LadderSvgRenderOptions()).Normalize();
        var bag = new DiagnosticBag();

        try
        {
            return RenderCore(program, settings, bag);
        }
        catch (Exception ex)
        {
            // The preview is advisory output handed to an agent or a UI, so a fault anywhere in
            // layout or drawing has to arrive as a diagnostic with a small error document.
            // Letting it escape would fail the caller over a picture.
            bag.Add(Error("IR028",
                $"Preview rendering stopped on an unexpected {ex.GetType().Name}; nothing was drawn and no partial geometry was emitted."));
            return Failure(bag, settings, "The ladder preview could not be built from this IR");
        }
    }

    private static LadderSvgRenderResult RenderCore(
        LadderProgram? program,
        LadderSvgRenderOptions settings,
        DiagnosticBag bag)
    {
        if (program is null)
        {
            bag.Add(Error("IR001", "Ladder program is required."));
            return Failure(bag, settings, "Missing ladder program");
        }

        var networks = program.Networks ?? Array.Empty<LadderNetwork>();
        if (networks.Count == 0)
        {
            bag.Add(Warning("IR002", "Program contains no ladder networks."));
            return RenderDocument(program.ProgramId, Array.Empty<LadderNetwork>(), settings, bag);
        }

        if (networks.Count > settings.MaxNetworks)
        {
            bag.Add(Error("IR003",
                $"Program contains {Num(networks.Count)} networks; the preview limit is {Num(settings.MaxNetworks)}."));
            return Failure(bag, settings, "Network limit exceeded");
        }

        var budgetsPassed = CheckBudgets(program, networks, settings, bag, out var hasNullEntries);
        if (hasNullEntries)
        {
            bag.Add(Info("IR024",
                "The shared Ladder IR validator was skipped because the program contains null entries."));
        }

        if (!budgetsPassed)
        {
            return Failure(bag, settings, "Ladder IR exceeds the preview resource budget");
        }

        ValidateNetworks(networks, bag);

        if (!hasNullEntries)
        {
            MergeSharedValidator(program, bag);
        }

        if (bag.HasError)
        {
            return Failure(bag, settings, "Invalid ladder IR");
        }

        return RenderDocument(program.ProgramId, networks, settings, bag);
    }

    // ------------------------------------------------------------------ budgets

    /// <summary>
    /// One cheap pass that enforces every resource ceiling before layout. It short-circuits as soon
    /// as a ceiling is crossed, so an oversized IR never reaches geometry or string building.
    /// </summary>
    private static bool CheckBudgets(
        LadderProgram program,
        IReadOnlyList<LadderNetwork> networks,
        LadderSvgRenderOptions options,
        DiagnosticBag bag,
        out bool hasNullEntries)
    {
        hasNullEntries = false;
        if (!CheckText(program.ProgramId, "The program identifier", null, null, options, bag))
        {
            return false;
        }

        long totalNodes = 0;
        long totalConnections = 0;
        var estimate = 512L + (program.ProgramId?.Length ?? 0) * 6L;

        for (var i = 0; i < networks.Count; i++)
        {
            var network = networks[i];
            if (network is null)
            {
                hasNullEntries = true;
                bag.Add(Error("IR004", $"The network at index {Num(i)} is null."));
                continue;
            }

            var networkRef = DiagnosticReference(network.Id, $"index {Num(i)}");

            if (!CheckText(network.Id, "The network identifier", network.Id, null, options, bag)
                || !CheckText(network.Title, "The network title", network.Id, null, options, bag)
                || !CheckText(network.Comment, "The network comment", network.Id, null, options, bag))
            {
                return false;
            }

            var nodes = network.Nodes ?? Array.Empty<LadderNode>();
            var connections = network.Connections ?? Array.Empty<LadderConnection>();

            if (nodes.Count > options.MaxNodesPerNetwork)
            {
                bag.Add(Error("IR006",
                    $"Network {networkRef} contains {Num(nodes.Count)} nodes; the preview limit is {Num(options.MaxNodesPerNetwork)} per network.",
                    network.Id));
                return false;
            }

            if (connections.Count > options.MaxConnectionsPerNetwork)
            {
                bag.Add(Error("IR013",
                    $"Network {networkRef} contains {Num(connections.Count)} connections; the preview limit is {Num(options.MaxConnectionsPerNetwork)} per network.",
                    network.Id));
                return false;
            }

            totalNodes += nodes.Count;
            totalConnections += connections.Count;
            if (totalNodes > options.MaxTotalNodes)
            {
                bag.Add(Error("IR014",
                    $"The program reaches {Num(totalNodes)} nodes at network {networkRef}; the preview limit is {Num(options.MaxTotalNodes)} nodes in total.",
                    network.Id));
                return false;
            }

            if (totalConnections > options.MaxTotalConnections)
            {
                bag.Add(Error("IR015",
                    $"The program reaches {Num(totalConnections)} connections at network {networkRef}; the preview limit is {Num(options.MaxTotalConnections)} connections in total.",
                    network.Id));
                return false;
            }

            if (!CheckNodeBudgets(network.Id, networkRef, nodes, options, bag, ref estimate, ref hasNullEntries))
            {
                return false;
            }

            foreach (var connection in connections)
            {
                if (connection is null)
                {
                    hasNullEntries = true;
                    bag.Add(Error("IR010", $"Network {networkRef} contains a null connection.", network.Id));
                    continue;
                }

                if (!CheckText(connection.Id, "The connection identifier", network.Id, null, options, bag)
                    || !CheckText(connection.SourceNodeId, "The connection source identifier", network.Id, null, options, bag)
                    || !CheckText(connection.TargetNodeId, "The connection target identifier", network.Id, null, options, bag)
                    || !CheckText(connection.SourcePortId, "The connection source port identifier", network.Id, null, options, bag)
                    || !CheckText(connection.TargetPortId, "The connection target port identifier", network.Id, null, options, bag))
                {
                    return false;
                }

                estimate += 160 + (connection.Id?.Length ?? 0) * 6L;
                if (estimate > options.MaxSvgChars)
                {
                    bag.Add(Error("IR017",
                        $"Network {networkRef} pushes the estimated preview past {Num(options.MaxSvgChars)} characters; the IR is too large for one SVG preview.",
                        network.Id));
                    return false;
                }
            }

            estimate += 400
                        + (network.Id?.Length ?? 0) * 6L
                        + (network.Title?.Length ?? 0) * 6L
                        + (network.Comment?.Length ?? 0) * 6L;

            if (estimate > options.MaxSvgChars)
            {
                bag.Add(Error("IR017",
                    $"Network {networkRef} pushes the estimated preview past {Num(options.MaxSvgChars)} characters; the IR is too large for one SVG preview.",
                    network.Id));
                return false;
            }
        }

        return !bag.HasError;
    }

    private static bool CheckNodeBudgets(
        string? networkId,
        string networkRef,
        IReadOnlyList<LadderNode> nodes,
        LadderSvgRenderOptions options,
        DiagnosticBag bag,
        ref long estimate,
        ref bool hasNullEntries)
    {
        foreach (var node in nodes)
        {
            if (node is null)
            {
                hasNullEntries = true;
                bag.Add(Error("IR007", $"Network {networkRef} contains a null node.", networkId));
                continue;
            }

            var nodeRef = DiagnosticReference(node.Id, "with no id");
            if (!CheckText(node.Id, "The node identifier", networkId, node.Id, options, bag)
                || !CheckText(node.Variable, $"The variable reference of node {nodeRef}", networkId, node.Id, options, bag)
                || !CheckText(node.Comment, $"The comment of node {nodeRef}", networkId, node.Id, options, bag))
            {
                return false;
            }

            foreach (var port in node.Ports ?? Array.Empty<LadderPort>())
            {
                if (port is null)
                {
                    bag.Add(Warning("IR026", $"Node {nodeRef} contains a null port.", networkId, node.Id));
                    continue;
                }

                if (!CheckText(port.Id, $"A port identifier of node {nodeRef}", networkId, node.Id, options, bag)
                    || !CheckText(port.Direction, $"A port direction of node {nodeRef}", networkId, node.Id, options, bag))
                {
                    return false;
                }

                estimate += 24 + (port.Id?.Length ?? 0) * 2L;
                if (estimate > options.MaxSvgChars)
                {
                    bag.Add(Error("IR017",
                        $"Node {nodeRef} in network {networkRef} pushes the estimated preview past {Num(options.MaxSvgChars)} characters.",
                        networkId,
                        node.Id));
                    return false;
                }
            }

            foreach (var reqId in node.SourceRequirementIds ?? Array.Empty<string>())
            {
                if (!CheckText(reqId, $"A requirement reference of node {nodeRef}", networkId, node.Id, options, bag))
                {
                    return false;
                }

                estimate += 16 + (reqId?.Length ?? 0) * 2L;
                if (estimate > options.MaxSvgChars)
                {
                    bag.Add(Error("IR017",
                        $"Node {nodeRef} in network {networkRef} pushes the estimated preview past {Num(options.MaxSvgChars)} characters.",
                        networkId,
                        node.Id));
                    return false;
                }
            }

            var parameters = node.Parameters;
            if (parameters is not null)
            {
                foreach (var parameter in parameters)
                {
                    if (!CheckText(parameter.Key, $"A parameter name of node {nodeRef}", networkId, node.Id, options, bag)
                        || !CheckText(parameter.Value, $"A parameter value of node {nodeRef}", networkId, node.Id, options, bag))
                    {
                        return false;
                    }

                    estimate += 24 + (parameter.Key?.Length ?? 0) * 6L + (parameter.Value?.Length ?? 0) * 6L;
                    if (estimate > options.MaxSvgChars)
                    {
                        bag.Add(Error("IR017",
                            $"Node {nodeRef} in network {networkRef} pushes the estimated preview past {Num(options.MaxSvgChars)} characters.",
                            networkId,
                            node.Id));
                        return false;
                    }
                }
            }

            estimate += 360
                        + (node.Id?.Length ?? 0) * 6L
                        + (node.Variable?.Length ?? 0) * 6L
                        + (node.Comment?.Length ?? 0) * 6L
                        + node.Kind.ToString().Length * 6L;
        }

        return true;
    }

    private static bool CheckText(
        string? value,
        string field,
        string? networkId,
        string? nodeId,
        LadderSvgRenderOptions options,
        DiagnosticBag bag)
    {
        if (value is null || value.Length <= options.MaxTextLength)
        {
            return true;
        }

        bag.Add(Error("IR016",
            $"{field} is {Num(value.Length)} characters; the preview limit for one text field is {Num(options.MaxTextLength)}.",
            networkId,
            nodeId));
        return false;
    }

    // ------------------------------------------------------- network structure

    /// <summary>
    /// Structural checks the preview needs in order to draw safely: identifiers, duplicates,
    /// dangling references, self loops and graph-shape warnings. Reference errors block rendering.
    /// </summary>
    private static void ValidateNetworks(IReadOnlyList<LadderNetwork> networks, DiagnosticBag bag)
    {
        var networkIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var unmodelledKinds = new Dictionary<LadderElementKind, int>();

        foreach (var network in networks)
        {
            if (network is null)
            {
                continue;
            }

            var networkRef = DiagnosticReference(network.Id, "index unknown");
            if (string.IsNullOrWhiteSpace(network.Id))
            {
                bag.Add(Error("IR005", "Network id is required.", network.Id));
            }
            else if (!networkIds.Add(network.Id))
            {
                bag.Add(Error("IR003", $"Network id {DiagnosticReference(network.Id, "unknown")} is duplicated.", network.Id));
            }

            var nodes = (network.Nodes ?? Array.Empty<LadderNode>())
                .Where(n => n is not null)
                .OrderBy(n => n.Id, StringComparer.OrdinalIgnoreCase)
                .ThenBy(n => n.Id, StringComparer.Ordinal)
                .ToArray();
            var connections = (network.Connections ?? Array.Empty<LadderConnection>())
                .Where(c => c is not null)
                .OrderBy(c => c.Id, StringComparer.OrdinalIgnoreCase)
                .ThenBy(c => c.Id, StringComparer.Ordinal)
                .ToArray();

            var nodeIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var nodesById = new Dictionary<string, LadderNode>(StringComparer.OrdinalIgnoreCase);
            var connectionIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var inCount = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var outCount = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            foreach (var node in nodes)
            {
                if (string.IsNullOrWhiteSpace(node.Id))
                {
                    bag.Add(Error("IR008", "Node id is required.", network.Id));
                    continue;
                }

                if (!nodeIds.Add(node.Id))
                {
                    bag.Add(Error("IR009", $"Duplicate node id {DiagnosticReference(node.Id, "unknown") }.", network.Id, node.Id));
                }
                else
                {
                    nodesById.Add(node.Id, node);
                }

                if (RequiresVariable(node.Kind) && string.IsNullOrWhiteSpace(node.Variable))
                {
                    bag.Add(Warning("IR020",
                        $"{node.Kind} '{node.Id}' has no variable reference; the preview draws an unresolved operand.",
                        network.Id,
                        node.Id));
                }

                if (IsUnmodelled(node.Kind))
                {
                    unmodelledKinds[node.Kind] = unmodelledKinds.GetValueOrDefault(node.Kind) + 1;
                }

                foreach (var port in node.Ports ?? Array.Empty<LadderPort>())
                {
                    if (port is not null && string.IsNullOrWhiteSpace(port.Id))
                    {
                        bag.Add(Warning("IR026",
                            $"Node '{node.Id}' declares a port without an identifier.",
                            network.Id,
                            node.Id));
                    }
                }
            }

            foreach (var connection in connections)
            {
                if (string.IsNullOrWhiteSpace(connection.Id))
                {
                    bag.Add(Error("IR018", "Connection id is required.", network.Id));
                }
                else if (!connectionIds.Add(connection.Id))
                {
                    bag.Add(Error("IR018", $"Connection id {DiagnosticReference(connection.Id, "unknown")} is duplicated.", network.Id));
                }

                if (!string.IsNullOrWhiteSpace(connection.SourceNodeId)
                    && string.Equals(connection.SourceNodeId, connection.TargetNodeId, StringComparison.OrdinalIgnoreCase))
                {
                    bag.Add(Error("IR019",
                        $"Connection '{connection.Id}' connects node '{connection.SourceNodeId}' to itself.",
                        network.Id));
                    continue;
                }

                var knownSource = HasRef(connection.SourceNodeId) && nodeIds.Contains(connection.SourceNodeId);
                var knownTarget = HasRef(connection.TargetNodeId) && nodeIds.Contains(connection.TargetNodeId);

                if (!knownSource)
                {
                    bag.Add(Error("IR011",
                        $"Connection '{connection.Id}' references an unknown source node.",
                        network.Id));
                }
                else
                {
                    outCount[connection.SourceNodeId] = outCount.GetValueOrDefault(connection.SourceNodeId) + 1;
                }

                if (!knownTarget)
                {
                    bag.Add(Error("IR012",
                        $"Connection '{connection.Id}' references an unknown target node.",
                        network.Id));
                }
                else
                {
                    inCount[connection.TargetNodeId] = inCount.GetValueOrDefault(connection.TargetNodeId) + 1;
                }

                CheckPort(network, nodesById, connection.SourceNodeId, connection.SourcePortId, "out", connection.Id, bag);
                CheckPort(network, nodesById, connection.TargetNodeId, connection.TargetPortId, "in", connection.Id, bag);
            }

            foreach (var node in nodes)
            {
                if (string.IsNullOrWhiteSpace(node.Id) || !nodeIds.Contains(node.Id))
                {
                    continue;
                }

                var hasIn = inCount.TryGetValue(node.Id, out var incoming) && incoming > 0;
                var hasOut = outCount.TryGetValue(node.Id, out var outgoing) && outgoing > 0;

                if (nodes.Length > 1 && !hasIn && !hasOut)
                {
                    bag.Add(Warning("IR022",
                        $"Node '{node.Id}' has no connections; it is drawn isolated in column 0.",
                        network.Id,
                        node.Id));
                }

                if (IsCoilKind(node.Kind) && hasOut)
                {
                    bag.Add(Warning("IR023",
                        $"Coil '{node.Id}' drives {Num(outgoing)} connection(s); a coil normally ends a rung, so it is drawn as a branch source.",
                        network.Id,
                        node.Id));
                }
            }
        }

        foreach (var pair in unmodelledKinds.OrderBy(p => p.Key))
        {
            bag.Add(Info("LAY007",
                $"{Num(pair.Value)} node(s) have kind {pair.Key}; the preview draws a generic block and models no vendor semantics."));
        }
    }

    private static void CheckPort(
        LadderNetwork network,
        IReadOnlyDictionary<string, LadderNode> nodesById,
        string? nodeId,
        string? portId,
        string expectedDirection,
        string connectionId,
        DiagnosticBag bag)
    {
        if (!HasRef(nodeId) || !HasRef(portId))
        {
            return;
        }

        if (!nodesById.TryGetValue(nodeId!, out var node))
        {
            return;
        }

        var ports = node?.Ports;
        if (node is null || ports is null || ports.Count == 0)
        {
            return;
        }

        var declared = ports.FirstOrDefault(p => p is not null && string.Equals(p.Id, portId, StringComparison.OrdinalIgnoreCase));
        if (declared is not null)
        {
            if (string.IsNullOrWhiteSpace(declared.Direction)
                || string.Equals(declared.Direction, expectedDirection, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            bag.Add(Warning("IR021",
                $"Connection '{connectionId}' uses port '{portId}' of node '{nodeId}' with direction '{declared.Direction}'; a '{expectedDirection}' port was expected. The wire is still drawn node to node.",
                network.Id,
                nodeId));
            return;
        }

        bag.Add(Warning("IR021",
            $"Connection '{connectionId}' names port '{portId}' on node '{nodeId}', which the node does not declare (expected direction '{expectedDirection}'). The wire is still drawn node to node.",
            network.Id,
            nodeId));
    }

    /// <summary>
    /// Runs the shared Domain/IR validator so the preview agrees with it, then surfaces only the
    /// findings the renderer does not report itself (`E_REQUIRED`, `E_PORT_DIRECTION`). Semantic
    /// findings remain warnings here: a preview may still draw an IR that the validator rejects.
    /// </summary>
    private static void MergeSharedValidator(LadderProgram program, DiagnosticBag bag)
    {
        LadderValidationResult shared;
        try
        {
            shared = LadderValidator.Validate(program);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or NullReferenceException)
        {
            bag.Add(Info("IR024", $"The shared Ladder IR validator could not run: {ex.GetType().Name}."));
            return;
        }

        foreach (var diagnostic in shared.Diagnostics)
        {
            // E_UNKNOWN_PORT and the id/reference codes are already covered by IR005/IR008/IR009/
            // IR011/IR012/IR018/IR019/IR021; merging only the rest keeps one message per problem.
            if (diagnostic.Code != "E_REQUIRED")
            {
                continue;
            }

            bag.Add(Warning("IR025",
                $"Shared IR validator: {diagnostic.Message} (path '{diagnostic.Path}')",
                networkId: null));
        }
    }

    // ----------------------------------------------------------------- document

    private static LadderSvgRenderResult RenderDocument(
        string? programId,
        IReadOnlyList<LadderNetwork> networks,
        LadderSvgRenderOptions options,
        DiagnosticBag bag)
    {
        var layouts = new List<NetworkLayout>();
        var naturalWidth = MinRailGutter * 2 + options.Margin * 2;
        var stackedHeight = 0;

        foreach (var network in networks)
        {
            if (network is null)
            {
                continue;
            }

            var layout = LayoutNetwork(network, options, bag);
            layouts.Add(layout);
            naturalWidth = Math.Max(naturalWidth, layout.Width);
            stackedHeight += layout.Height;
        }

        var gapHeight = Math.Max(0, layouts.Count - 1) * options.NetworkGap;
        var naturalHeight = options.Margin * 2 + stackedHeight + gapHeight + FooterBand;

        var width = Math.Min(naturalWidth, options.MaxWidth);
        var widthClamped = width < naturalWidth;
        var height = Math.Min(naturalHeight, options.MaxHeight);
        var heightClamped = height < naturalHeight;

        if (widthClamped)
        {
            bag.Add(Warning("LAY001",
                $"The preview width was capped at {Num(options.MaxWidth)} of {Num(naturalWidth)} required pixels; content past the cap is omitted and reported, never hidden."));
        }

        if (heightClamped)
        {
            bag.Add(Warning("LAY002",
                $"The preview height was capped at {Num(options.MaxHeight)} of {Num(naturalHeight)} required pixels; trailing networks are omitted and reported, never hidden."));
        }

        var rightEdge = width - options.Margin / 2;
        var drawable = new List<NetworkLayout>();
        var droppedNetworks = new List<string>();
        var cursorY = options.Margin;

        for (var layoutIndex = 0; layoutIndex < layouts.Count; layoutIndex++)
        {
            var layout = layouts[layoutIndex];
            var outside = CountPast(layout, rightEdge);
            if (outside > 0)
            {
                bag.Add(Warning("LAY008",
                    $"Network '{layout.Network.Id}': {Num(outside)} of {Num(layout.Nodes.Count)} node(s) sit past the {Num(width)}px preview width and are omitted.",
                    layout.Network.Id));
            }

            if (cursorY + layout.Height > height - options.Margin - FooterBand)
            {
                droppedNetworks.AddRange(layouts.Skip(layoutIndex).Select(l => l.Network.Id));
                break;
            }

            drawable.Add(layout);
            cursorY += layout.Height + options.NetworkGap;
        }

        if (droppedNetworks.Count > 0)
        {
            bag.Add(Warning("LAY009",
                $"{Num(droppedNetworks.Count)} network(s) do not fit the {Num(height)}px preview height and are omitted ({IdList(droppedNetworks)})."));
        }

        var truncated = widthClamped || heightClamped || droppedNetworks.Count > 0
                        || layouts.Any(l => l.Truncated)
                        || drawable.Any(l => CountPast(l, rightEdge) > 0);

        var svg = new StringBuilder(1024);
        svg.Append("<svg xmlns=\"http://www.w3.org/2000/svg\" version=\"1.1\"");
        svg.Append(" width=\"").Append(Num(width)).Append('"');
        svg.Append(" height=\"").Append(Num(height)).Append('"');
        svg.Append(" viewBox=\"0 0 ").Append(Num(width)).Append(' ').Append(Num(height)).Append('"');
        svg.Append(" data-preview=\"true\" data-vendor-native=\"false\"");
        svg.Append(" data-truncated=\"").Append(truncated ? "true" : "false").Append('"');
        svg.Append(" data-program-id=\"").Append(Xml(programId)).Append('"');
        svg.Append(" data-network-count=\"").Append(Num(layouts.Count)).Append('"');
        svg.Append(" data-drawn-network-count=\"").Append(Num(drawable.Count)).Append("\"");
        svg.Append("><title>PLC ladder preview (not vendor native)</title>");
        svg.Append("<desc>Deterministic preview drawn from Ladder IR. It is not an editable vendor project,");
        svg.Append(" carries no vendor instruction semantics, and is not evidence that a PLC IDE");
        svg.Append(" can import or compile the program.</desc>");

        var offsetY = options.Margin;
        foreach (var layout in drawable)
        {
            if (svg.Length > options.MaxSvgChars)
            {
                bag.Add(Error("IR017",
                    $"The preview passed {Num(options.MaxSvgChars)} characters at network '{layout.Network.Id}'; drawing stopped."));
                break;
            }

            RenderNetwork(svg, layout, options, offsetY, rightEdge);
            offsetY += layout.Height + options.NetworkGap;
        }

        svg.Append("<text x=\"").Append(Num(options.Margin))
            .Append("\" y=\"").Append(Num(height - 6))
            .Append("\" font-family=\"sans-serif\" font-size=\"10\" fill=\"#8a6d3b\">")
            .Append(Xml(Watermark)).Append("</text>");
        svg.Append("</svg>");

        var document = svg.ToString();
        if (document.Length > options.MaxSvgChars)
        {
            bag.Add(Error("IR017",
                $"The preview is {Num(document.Length)} characters, past the {Num(options.MaxSvgChars)} character budget."));
            return Failure(bag, options, "Rendered preview exceeded the output budget");
        }

        return new LadderSvgRenderResult(!bag.HasError, document, bag.Items);
    }

    private static int CountPast(NetworkLayout layout, int rightEdge)
    {
        var count = 0;
        foreach (var node in layout.Nodes)
        {
            if (node.X + node.Width > rightEdge)
            {
                count++;
            }
        }

        return count;
    }

    private static void RenderNetwork(
        StringBuilder svg,
        NetworkLayout layout,
        LadderSvgRenderOptions options,
        int offsetY,
        int rightEdge)
    {
        var network = layout.Network;
        var title = string.IsNullOrWhiteSpace(network.Title) ? network.Id : network.Title;
        var railTop = layout.ContentTop - LabelBand;
        var railBottom = layout.ContentBottom;
        var omittedNodes = CountPast(layout, rightEdge);

        svg.Append("<g data-network-id=\"").Append(Xml(network.Id))
            .Append("\" transform=\"translate(0, ").Append(Num(offsetY)).Append(")\"")
            .Append(" data-preview=\"true\" data-vendor-native=\"false\"");
        if (layout.Truncated || omittedNodes > 0)
        {
            svg.Append(" data-truncated=\"true\"");
        }

        svg.Append(" data-column-count=\"").Append(Num(layout.Columns)).Append('"');
        svg.Append(" data-row-count=\"").Append(Num(layout.Rows)).Append('"');
        svg.Append(" data-node-count=\"").Append(Num(layout.Nodes.Count)).Append('"');
        svg.Append(" data-connection-count=\"").Append(Num(layout.Wires.Count)).Append('"');
        svg.Append(" data-omitted-node-count=\"").Append(Num(omittedNodes)).Append('"');
        svg.Append("><title>").Append(Xml(title)).Append("</title>");

        svg.Append("<text x=\"").Append(Num(options.Margin)).Append("\" y=\"").Append(Num(TitleFontSize))
            .Append("\" font-family=\"sans-serif\" font-size=\"").Append(Num(TitleFontSize))
            .Append("\" font-weight=\"bold\" fill=\"#222\">").Append(Xml(title)).Append("</text>");

        if (!string.IsNullOrWhiteSpace(network.Comment))
        {
            svg.Append("<text x=\"").Append(Num(options.Margin))
                .Append("\" y=\"").Append(Num(TitleBand + CommentFontSize))
                .Append("\" font-family=\"sans-serif\" font-size=\"").Append(Num(CommentFontSize))
                .Append("\" fill=\"#555\">")
                .Append(Xml(Ellipsize(network.Comment, Math.Max(16, rightEdge - options.Margin * 2), CommentFontSize)))
                .Append("</text>");
        }

        var railX2 = Math.Min(layout.RightRailX, rightEdge);
        svg.Append("<path data-role=\"rails\" d=\"M ").Append(Num(layout.LeftRailX)).Append(' ').Append(Num(railTop))
            .Append(" V ").Append(Num(railBottom)).Append(" M ").Append(Num(railX2)).Append(' ').Append(Num(railTop))
            .Append(" V ").Append(Num(railBottom)).Append("\" stroke=\"#555\" fill=\"none\" stroke-width=\"2\"/>");

        svg.Append("<g data-role=\"stubs\">");
        foreach (var stub in layout.RailStubs)
        {
            if (stub.X1 > rightEdge)
            {
                continue;
            }

            var stubX2 = Math.Min(stub.X2, railX2);
            if (stubX2 <= stub.X1)
            {
                continue;
            }

            svg.Append("<path data-role=\"rail-stub\" data-side=\"").Append(Xml(stub.Side))
                .Append("\" data-stub-node-id=\"").Append(Xml(stub.NodeId)).Append("\" d=\"M ")
                .Append(Num(stub.X1)).Append(' ').Append(Num(stub.Y)).Append(" H ").Append(Num(stubX2))
                .Append("\" stroke=\"#555\" fill=\"none\" stroke-width=\"2\"/>");
        }

        svg.Append("</g><g data-role=\"wires\">");
        var culled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var placement in layout.Nodes)
        {
            if (placement.X + placement.Width > rightEdge)
            {
                culled.Add(placement.Node.Id);
            }
        }

        var drawnJunctions = new HashSet<Point>();
        foreach (var wire in layout.Wires)
        {
            if (culled.Contains(wire.SourceNodeId) || culled.Contains(wire.TargetNodeId))
            {
                continue;
            }

            svg.Append("<path data-connection-id=\"").Append(Xml(wire.ConnectionId))
                .Append("\" data-source-node-id=\"").Append(Xml(wire.SourceNodeId))
                .Append("\" data-target-node-id=\"").Append(Xml(wire.TargetNodeId)).Append('"');
            if (wire.Feedback)
            {
                svg.Append(" data-feedback=\"true\"");
            }

            if (wire.RoutedAround)
            {
                svg.Append(" data-routed-around=\"true\"");
            }

            if (wire.OverlapsNode)
            {
                svg.Append(" data-overlaps-node=\"true\"");
            }

            svg.Append(" d=\"").Append(wire.Path).Append("\" stroke=\"#222\" fill=\"none\" stroke-width=\"2\"/>");

            foreach (var dot in wire.Junctions)
            {
                if (dot.X <= rightEdge && drawnJunctions.Add(dot))
                {
                    svg.Append("<circle cx=\"").Append(Num(dot.X)).Append("\" cy=\"").Append(Num(dot.Y))
                        .Append("\" r=\"3\" fill=\"#222\"/>");
                }
            }
        }

        svg.Append("</g><g data-role=\"nodes\">");
        foreach (var node in layout.Nodes)
        {
            if (node.X + node.Width > rightEdge)
            {
                continue;
            }

            RenderNode(svg, node);
        }

        svg.Append("</g></g>");
    }

    private static void RenderNode(StringBuilder svg, NodePlacement node)
    {
        var x = node.X;
        var y = node.Y;
        var w = node.Width;
        var h = node.Height;
        var centerY = y + h / 2;

        svg.Append("<g data-node-id=\"").Append(Xml(node.Node.Id))
            .Append("\" data-kind=\"").Append(Xml(node.Node.Kind.ToString()))
            .Append("\" data-symbol=\"").Append(Xml(node.Symbol))
            .Append("\" data-column=\"").Append(Num(node.Column))
            .Append("\" data-row=\"").Append(Num(node.Row)).Append('"');
        if (node.LabelTruncated)
        {
            svg.Append(" data-label-truncated=\"true\"");
        }

        if (node.ParametersHidden > 0)
        {
            svg.Append(" data-parameters-hidden=\"").Append(Num(node.ParametersHidden)).Append('"');
        }

        if (node.MissingVariable)
        {
            svg.Append(" data-missing-variable=\"true\"");
        }

        svg.Append("><title>").Append(Xml(node.AccessibleName)).Append("</title>");

        switch (node.Symbol)
        {
            case "rail-left":
            case "rail-right":
                svg.Append("<path d=\"M ").Append(Num(x + w / 2)).Append(' ').Append(Num(y))
                    .Append(" V ").Append(Num(y + h)).Append("\" stroke=\"#555\" stroke-width=\"4\" fill=\"none\"/>");
                break;

            case "branch":
            case "branch-join":
                svg.Append("<path d=\"M ").Append(Num(x)).Append(' ').Append(Num(centerY))
                    .Append(" H ").Append(Num(x + w)).Append("\" stroke=\"#222\" stroke-width=\"2\" fill=\"none\"/>");
                svg.Append("<circle cx=\"").Append(Num(x + w / 2)).Append("\" cy=\"").Append(Num(centerY))
                    .Append("\" r=\"4\" fill=\"#222\"/>");
                break;

            case "rung-comment":
                svg.Append("<rect x=\"").Append(Num(x)).Append("\" y=\"").Append(Num(y))
                    .Append("\" width=\"").Append(Num(w)).Append("\" height=\"").Append(Num(h))
                    .Append("\" rx=\"4\" fill=\"#ffffe0\" stroke=\"#8a8a3b\"/>");
                svg.Append("<text x=\"").Append(Num(x + 8)).Append("\" y=\"").Append(Num(centerY + LabelFontSize / 2))
                    .Append("\" font-family=\"sans-serif\" font-size=\"").Append(Num(LabelFontSize))
                    .Append("\" fill=\"#444\">").Append(Xml(node.Label)).Append("</text>");
                break;

            case "contact-no":
            case "contact-nc":
            case "contact-edge-rising":
            case "contact-edge-falling":
                DrawContact(svg, x, y, w, h, node.Symbol);
                break;

            case "coil":
            case "coil-negated":
            case "coil-set":
            case "coil-reset":
                DrawCoil(svg, x, y, w, h, node.Symbol);
                break;

            default:
                DrawBlock(svg, x, y, w, h, node);
                break;
        }

        if (!node.GlyphHasOwnLabel)
        {
            DrawOperandLabel(svg, x, y, w, node);
        }

        svg.Append("</g>");
    }

    private static void DrawContact(StringBuilder svg, int x, int y, int w, int h, string symbol)
    {
        var centerY = y + h / 2;
        var barTop = y + h / 4;
        var barBottom = y + 3 * h / 4;
        var left = x + 3 * w / 10;
        var right = x + 7 * w / 10;

        svg.Append("<rect x=\"").Append(Num(x)).Append("\" y=\"").Append(Num(y))
            .Append("\" width=\"").Append(Num(w)).Append("\" height=\"").Append(Num(h))
            .Append("\" rx=\"4\" fill=\"#fdfdfd\" stroke=\"#d8d8d8\"/>");

        svg.Append("<path d=\"M ").Append(Num(x)).Append(' ').Append(Num(centerY))
            .Append(" H ").Append(Num(left)).Append(" M ").Append(Num(right)).Append(' ').Append(Num(centerY))
            .Append(" H ").Append(Num(x + w)).Append("\" stroke=\"#222\" stroke-width=\"2\" fill=\"none\"/>");

        svg.Append("<path d=\"M ").Append(Num(left)).Append(' ').Append(Num(barTop))
            .Append(" V ").Append(Num(barBottom)).Append(" M ").Append(Num(right)).Append(' ').Append(Num(barTop))
            .Append(" V ").Append(Num(barBottom)).Append("\" stroke=\"#222\" stroke-width=\"3\" fill=\"none\"/>");

        if (symbol == "contact-nc")
        {
            svg.Append("<path d=\"M ").Append(Num(left - 4)).Append(' ').Append(Num(barBottom))
                .Append(" L ").Append(Num(right + 4)).Append(' ').Append(Num(barTop))
                .Append("\" stroke=\"#222\" stroke-width=\"2\" fill=\"none\"/>");
        }

        if (symbol is "contact-edge-rising" or "contact-edge-falling")
        {
            var tip = symbol == "contact-edge-rising" ? barTop + 2 : barBottom - 2;
            var foot = symbol == "contact-edge-rising" ? barTop + 11 : barBottom - 11;
            svg.Append("<path d=\"M ").Append(Num(left + 6)).Append(' ').Append(Num(foot))
                .Append(" L ").Append(Num(left + 12)).Append(' ').Append(Num(tip))
                .Append(" L ").Append(Num(left + 18)).Append(' ').Append(Num(foot))
                .Append(" Z\" fill=\"#222\"/>");
        }
    }

    private static void DrawCoil(StringBuilder svg, int x, int y, int w, int h, string symbol)
    {
        var centerY = y + h / 2;
        var top = y + h / 4;
        var bottom = y + 3 * h / 4;
        var left = x + 3 * w / 10;
        var right = x + 7 * w / 10;
        var bulge = Math.Max(6, w / 8);

        svg.Append("<rect x=\"").Append(Num(x)).Append("\" y=\"").Append(Num(y))
            .Append("\" width=\"").Append(Num(w)).Append("\" height=\"").Append(Num(h))
            .Append("\" rx=\"4\" fill=\"#f4faff\" stroke=\"#d8d8d8\"/>");

        svg.Append("<path d=\"M ").Append(Num(x)).Append(' ').Append(Num(centerY))
            .Append(" H ").Append(Num(left)).Append(" M ").Append(Num(right)).Append(' ').Append(Num(centerY))
            .Append(" H ").Append(Num(x + w)).Append("\" stroke=\"#222\" stroke-width=\"2\" fill=\"none\"/>");

        svg.Append("<path d=\"M ").Append(Num(left)).Append(' ').Append(Num(top))
            .Append(" Q ").Append(Num(left + bulge)).Append(' ').Append(Num(centerY)).Append(' ').Append(Num(left)).Append(' ').Append(Num(bottom))
            .Append(" M ").Append(Num(right)).Append(' ').Append(Num(top))
            .Append(" Q ").Append(Num(right - bulge)).Append(' ').Append(Num(centerY)).Append(' ').Append(Num(right)).Append(' ').Append(Num(bottom))
            .Append("\" stroke=\"#222\" stroke-width=\"2\" fill=\"none\"/>");

        if (symbol == "coil-negated")
        {
            svg.Append("<path d=\"M ").Append(Num(left)).Append(' ').Append(Num(bottom))
                .Append(" L ").Append(Num(right)).Append(' ').Append(Num(top))
                .Append("\" stroke=\"#222\" stroke-width=\"2\" fill=\"none\"/>");
        }
        else if (symbol is "coil-set" or "coil-reset")
        {
            svg.Append("<text x=\"").Append(Num(x + w / 2)).Append("\" y=\"").Append(Num(bottom - 2))
                .Append("\" text-anchor=\"middle\" font-family=\"sans-serif\" font-size=\"").Append(Num(PinFontSize))
                .Append("\" fill=\"#222\">").Append(symbol == "coil-set" ? "S" : "R").Append("</text>");
        }
    }

    private static void DrawBlock(StringBuilder svg, int x, int y, int w, int h, NodePlacement node)
    {
        svg.Append("<rect x=\"").Append(Num(x)).Append("\" y=\"").Append(Num(y))
            .Append("\" width=\"").Append(Num(w)).Append("\" height=\"").Append(Num(h))
            .Append("\" rx=\"4\" fill=\"").Append(BlockFill(node.Node.Kind)).Append("\" stroke=\"#222\"");
        if (node.Symbol == "vendor")
        {
            svg.Append(" stroke-dasharray=\"5 3\"");
        }

        svg.Append("/>");

        svg.Append("<text x=\"").Append(Num(x + w / 2)).Append("\" y=\"").Append(Num(y + NameFontSize))
            .Append("\" text-anchor=\"middle\" font-family=\"sans-serif\" font-size=\"").Append(Num(NameFontSize))
            .Append("\" font-weight=\"bold\" fill=\"#222\">").Append(Xml(node.Label)).Append("</text>");

        var band = y + BlockHeaderBand;
        if (!string.IsNullOrWhiteSpace(node.Operand))
        {
            svg.Append("<text x=\"").Append(Num(x + w / 2)).Append("\" y=\"").Append(Num(band + PinFontSize - 2))
                .Append("\" text-anchor=\"middle\" font-family=\"sans-serif\" font-size=\"").Append(Num(PinFontSize))
                .Append("\" fill=\"#222\">").Append(Xml(node.Operand)).Append("</text>");
            band += BlockOperandBand;
        }

        var firstPinY = band + BlockPinBand - 3;
        var pinCount = Math.Max(node.LeftPins.Count, node.RightPins.Count);
        for (var i = 0; i < pinCount; i++)
        {
            var pinY = Num(firstPinY + i * BlockPinBand);
            if (i < node.LeftPins.Count)
            {
                svg.Append("<text x=\"").Append(Num(x + 4)).Append("\" y=\"").Append(pinY)
                    .Append("\" font-family=\"sans-serif\" font-size=\"").Append(Num(PinFontSize))
                    .Append("\" fill=\"#222\">").Append(Xml(node.LeftPins[i])).Append("</text>");
            }

            if (i < node.RightPins.Count)
            {
                svg.Append("<text x=\"").Append(Num(x + w - 4)).Append("\" y=\"").Append(pinY)
                    .Append("\" text-anchor=\"end\" font-family=\"sans-serif\" font-size=\"").Append(Num(PinFontSize))
                    .Append("\" fill=\"#222\">").Append(Xml(node.RightPins[i])).Append("</text>");
            }
        }

        var parameterY = firstPinY + BlockPinBand * pinCount + BlockParamBand - 4;
        for (var i = 0; i < node.ParameterLines.Count; i++)
        {
            svg.Append("<text x=\"").Append(Num(x + w / 2)).Append("\" y=\"")
                .Append(Num(parameterY + i * BlockParamBand))
                .Append("\" text-anchor=\"middle\" font-family=\"sans-serif\" font-size=\"").Append(Num(PinFontSize))
                .Append("\" fill=\"#444\">").Append(Xml(node.ParameterLines[i])).Append("</text>");
        }
    }

    /// <summary>Operand text sits above the glyph so it never collides with the wire centreline.</summary>
    private static void DrawOperandLabel(StringBuilder svg, int x, int y, int w, NodePlacement node)
    {
        var lines = node.LabelLines;
        if (lines.Count == 0)
        {
            return;
        }

        var baseline = y - (lines.Count - 1) * LabelLineHeight - 3;
        for (var i = 0; i < lines.Count; i++)
        {
            svg.Append("<text x=\"").Append(Num(x + w / 2)).Append("\" y=\"").Append(Num(baseline + i * LabelLineHeight))
                .Append("\" text-anchor=\"middle\" font-family=\"sans-serif\" font-size=\"").Append(Num(LabelFontSize))
                .Append("\" fill=\"#222\">").Append(Xml(lines[i])).Append("</text>");
        }
    }

    private static LadderSvgRenderResult Failure(
        DiagnosticBag bag,
        LadderSvgRenderOptions options,
        string message)
    {
        LadderRenderDiagnostic? firstError = null;
        foreach (var item in bag.Items)
        {
            if (item.Severity == LadderRenderDiagnosticSeverity.Error)
            {
                firstError = item;
                break;
            }
        }

        var detail = firstError is null ? string.Empty : $"[{firstError.Code}]";

        var width = Math.Min(options.MaxWidth, 720);
        var svg = new StringBuilder(512);
        svg.Append("<svg xmlns=\"http://www.w3.org/2000/svg\" version=\"1.1\" width=\"")
            .Append(Num(width)).Append("\" height=\"96\" viewBox=\"0 0 ")
            .Append(Num(width)).Append(" 96\" data-preview=\"true\" data-vendor-native=\"false\" data-truncated=\"false\" data-error=\"true\">");
        svg.Append("<title>PLC ladder preview unavailable</title>");
        svg.Append("<desc>Invalid IR was not rendered. Preview only; this SVG is not a vendor-native ladder project.</desc>");
        svg.Append("<text x=\"16\" y=\"32\" font-family=\"sans-serif\">").Append(Xml(message)).Append("</text>");
        svg.Append("<text x=\"16\" y=\"60\" font-family=\"sans-serif\" font-size=\"11\">").Append(Xml(detail)).Append("</text>");
        svg.Append("<text x=\"16\" y=\"82\" font-family=\"sans-serif\" font-size=\"10\" fill=\"#8a6d3b\">")
            .Append(Xml(Watermark)).Append("</text></svg>");

        return new LadderSvgRenderResult(false, svg.ToString(), bag.Items);
    }

    // ------------------------------------------------------------------- layout

    private static NetworkLayout LayoutNetwork(
        LadderNetwork network,
        LadderSvgRenderOptions options,
        DiagnosticBag bag)
    {
        var nodes = new List<LadderNode>();
        var indexOf = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var node in (network.Nodes ?? Array.Empty<LadderNode>())
                 .Where(n => n is not null && !string.IsNullOrWhiteSpace(n.Id))
                 .OrderBy(n => n.Id, StringComparer.OrdinalIgnoreCase)
                 .ThenBy(n => n.Id, StringComparer.Ordinal))
        {
            if (indexOf.ContainsKey(node.Id))
            {
                continue;
            }

            indexOf[node.Id] = nodes.Count;
            nodes.Add(node);
        }

        var count = nodes.Count;
        var adjacency = new List<(int Target, int Edge)>[Math.Max(count, 1)];
        for (var i = 0; i < adjacency.Length; i++)
        {
            adjacency[i] = new List<(int, int)>();
        }

        var edges = new List<Edge>();
        foreach (var connection in (network.Connections ?? Array.Empty<LadderConnection>())
                 .Where(c => c is not null && HasRef(c.Id) && HasRef(c.SourceNodeId) && HasRef(c.TargetNodeId))
                 .OrderBy(c => c.Id, StringComparer.OrdinalIgnoreCase)
                 .ThenBy(c => c.Id, StringComparer.Ordinal))
        {
            if (!indexOf.TryGetValue(connection.SourceNodeId, out var source)
                || !indexOf.TryGetValue(connection.TargetNodeId, out var target)
                || source == target)
            {
                continue;
            }

            edges.Add(new Edge(connection, source, target));
            adjacency[source].Add((target, edges.Count - 1));
        }

        var feedback = FindBackEdges(adjacency, count, edges.Count);
        var columns = LongestPathColumns(count, adjacency, edges, feedback);
        var columnCount = count == 0 ? 1 : columns.Max() + 1;
        var rows = AssignRows(count, columns, columnCount, adjacency, edges, feedback);
        var rowCount = Math.Max(1, count == 0 ? 1 : rows.Max() + 1);

        var glyphs = new GlyphInfo[count];
        var texts = new NodeText[count];
        var rowHeights = new int[rowCount];
        for (var i = 0; i < count; i++)
        {
            glyphs[i] = DescribeGlyph(nodes[i], options);
            texts[i] = BuildNodeText(network.Id, nodes[i], glyphs[i], options, bag);
            var row = ClampRow(rows[i], rowCount);
            rowHeights[row] = Math.Max(rowHeights[row], glyphs[i].Height);
        }

        for (var r = 0; r < rowHeights.Length; r++)
        {
            if (rowHeights[r] == 0)
            {
                rowHeights[r] = options.NodeHeight;
            }
        }

        var commentBand = string.IsNullOrWhiteSpace(network.Comment) ? 0 : CommentBand;
        var contentTop = TitleBand + commentBand + LabelBand;
        var rowCenters = new int[rowCount];
        var cursor = contentTop;
        for (var r = 0; r < rowCount; r++)
        {
            rowCenters[r] = cursor + rowHeights[r] / 2;
            cursor += rowHeights[r] + options.RowGap;
        }

        var rowBottoms = new int[rowCount];
        for (var r = 0; r < rowCount; r++)
        {
            rowBottoms[r] = rowCenters[r] + rowHeights[r] / 2;
        }

        var contentBottom = rowCount == 0 ? contentTop : rowBottoms[^1];
        var feedbackLanes = 0;
        var feedbackLaneOf = new int[edges.Count];
        for (var e = 0; e < edges.Count; e++)
        {
            if (feedback[e])
            {
                feedbackLaneOf[e] = feedbackLanes++;
            }
        }

        var feedbackBand = feedbackLanes > 0 ? FeedbackLaneGap + feedbackLanes * FeedbackLaneBand : 0;

        var railGutter = Math.Max(MinRailGutter, options.Margin);
        var leftRailX = options.Margin / 2;
        var contentLeft = options.Margin + railGutter;
        var naturalWidth = contentLeft
                           + columnCount * options.NodeWidth
                           + Math.Max(0, columnCount - 1) * options.ColumnGap
                           + railGutter
                           + options.Margin;
        var rightRailX = naturalWidth - options.Margin / 2;
        var gap = Math.Max(MinNodeGap, options.ColumnGap / 2);

        var placements = new NodePlacement[count];
        for (var i = 0; i < count; i++)
        {
            var row = ClampRow(rows[i], rowCount);
            var glyph = glyphs[i];
            var text = texts[i];
            placements[i] = new NodePlacement(
                nodes[i],
                glyph.Symbol,
                columns[i],
                row,
                contentLeft + columns[i] * (options.NodeWidth + options.ColumnGap),
                rowCenters[row] - glyph.Height / 2,
                options.NodeWidth,
                glyph.Height,
                text.Primary,
                text.Operand,
                text.Lines,
                text.Truncated,
                text.Parameters,
                text.HiddenParameters,
                text.AccessibleName,
                text.MissingVariable,
                glyph.IsBlock || glyph.Symbol == "rung-comment",
                glyph.LeftPins,
                glyph.RightPins);
        }

        var wires = new List<WirePlacement>(edges.Count);
        var rerouted = 0;
        var overlapping = 0;
        var outDegree = new int[count];
        var inDegree = new int[count];
        for (var e = 0; e < edges.Count; e++)
        {
            if (feedback[e])
            {
                continue;
            }

            outDegree[edges[e].Source]++;
            inDegree[edges[e].Target]++;
        }

        for (var e = 0; e < edges.Count; e++)
        {
            var edge = edges[e];
            var route = Route(
                placements[edge.Source],
                placements[edge.Target],
                edge.Source,
                edge.Target,
                outDegree,
                inDegree,
                placements,
                rowCenters,
                rowBottoms,
                contentBottom,
                leftRailX,
                rightRailX,
                feedbackLaneOf[e],
                feedback[e],
                gap,
                options);

            if (route.RoutedAround)
            {
                rerouted++;
            }

            if (route.OverlapsNode)
            {
                overlapping++;
            }

            wires.Add(new WirePlacement(
                edge.Connection.Id,
                edge.Connection.SourceNodeId,
                edge.Connection.TargetNodeId,
                route.Path,
                feedback[e],
                route.RoutedAround,
                route.OverlapsNode,
                route.Junctions));
        }

        if (rerouted > 0)
        {
            bag.Add(Warning("LAY005",
                $"{Num(rerouted)} wire(s) in network '{network.Id}' that would cross a node body were routed through a column, row or feedback gap.",
                network.Id));
        }

        if (overlapping > 0)
        {
            bag.Add(Warning("LAY005",
                $"{Num(overlapping)} cross-row wire(s) in network '{network.Id}' still intersect a node body after checking the bounded route candidates; affected wires carry data-overlaps-node=\"true\".",
                network.Id));
        }

        if (feedbackLanes > 0)
        {
            var ids = new List<string>();
            for (var e = 0; e < edges.Count; e++)
            {
                if (feedback[e])
                {
                    ids.Add(edges[e].Connection.Id);
                }
            }

            bag.Add(Warning("LAY003",
                $"{Num(feedbackLanes)} connection(s) in network '{network.Id}' close a cycle; they are drawn as feedback lanes below the rungs in stable order ({IdList(ids)}).",
                network.Id));
        }

        var stubs = BuildRailStubs(placements, rowCenters, leftRailX, rightRailX, edges, count, feedback);
        if (stubs.Count > 0)
        {
            var fed = stubs.Count(s => s.Side == "left");
            var sunk = stubs.Count - fed;
            bag.Add(Info("LAY011",
                $"Network '{network.Id}': {Num(fed)} row start(s) are tied to the left rail and {Num(sunk)} row end(s) to the right rail because those nodes have no IR connection on that side.",
                network.Id));
        }

        var truncated = placements.Any(p => p.LabelTruncated)
                        || placements.Any(p => p.ParametersHidden > 0)
                        || rerouted > 0
                        || overlapping > 0
                        || feedbackLanes > 0;

        var height = Math.Max(contentBottom + feedbackBand + options.Margin, contentTop + MinGlyphHeight + options.Margin);

        return new NetworkLayout(
            network,
            Math.Max(naturalWidth, options.NodeWidth + railGutter * 2 + options.Margin * 2),
            height,
            contentTop,
            contentBottom,
            leftRailX,
            rightRailX,
            columnCount,
            rowCount,
            placements,
            wires,
            stubs,
            truncated);
    }

    private static int ClampRow(int row, int rowCount) => row < 0 ? 0 : Math.Min(row, Math.Max(0, rowCount - 1));

    /// <summary>
    /// Iterative depth-first search marking every edge that points back into the active path.
    /// Removing those edges makes the column pass a DAG without dropping a node or a wire; the
    /// marked wires are drawn as feedback lanes instead.
    /// </summary>
    private static bool[] FindBackEdges(List<(int Target, int Edge)>[] adjacency, int count, int edgeCount)
    {
        var feedback = new bool[Math.Max(edgeCount, 0)];
        if (count == 0)
        {
            return feedback;
        }

        var state = new int[count];
        var next = new int[count];
        var stack = new Stack<int>();

        for (var root = 0; root < count; root++)
        {
            if (state[root] != 0)
            {
                continue;
            }

            state[root] = 1;
            stack.Push(root);
            while (stack.Count > 0)
            {
                var node = stack.Peek();
                var neighbours = adjacency[node];
                var descended = false;
                while (next[node] < neighbours.Count)
                {
                    var (target, edge) = neighbours[next[node]++];
                    if (state[target] == 1)
                    {
                        feedback[edge] = true;
                        continue;
                    }

                    if (state[target] == 0)
                    {
                        state[target] = 1;
                        stack.Push(target);
                        descended = true;
                        break;
                    }
                }

                if (!descended)
                {
                    state[node] = 2;
                    stack.Pop();
                }
            }
        }

        return feedback;
    }

    private static int[] LongestPathColumns(
        int count,
        List<(int Target, int Edge)>[] adjacency,
        List<Edge> edges,
        bool[] feedback)
    {
        var columns = new int[count];
        if (count == 0)
        {
            return columns;
        }

        var remaining = new int[count];
        for (var e = 0; e < edges.Count; e++)
        {
            if (!feedback[e])
            {
                remaining[edges[e].Target]++;
            }
        }

        // The priority key is the canonical index, so the walk never depends on input order.
        var queue = new PriorityQueue<int, int>();
        for (var i = 0; i < count; i++)
        {
            if (remaining[i] == 0)
            {
                queue.Enqueue(i, i);
            }
        }

        var processed = 0;
        while (queue.Count > 0)
        {
            var node = queue.Dequeue();
            processed++;
            foreach (var (target, edge) in adjacency[node])
            {
                if (feedback[edge])
                {
                    continue;
                }

                columns[target] = Math.Max(columns[target], columns[node] + 1);
                if (--remaining[target] == 0)
                {
                    queue.Enqueue(target, target);
                }
            }
        }

        if (processed < count)
        {
            var max = columns.Max();
            for (var i = 0; i < count; i++)
            {
                if (remaining[i] > 0)
                {
                    columns[i] = max + 1;
                }
            }
        }

        return columns;
    }

    /// <summary>
    /// Rows keep a series chain on one row and stack parallel branches on neighbouring rows.
    /// Two barycentre sweeps with ordinal tie-breaks make the placement stable and input-order free.
    /// </summary>
    private static int[] AssignRows(
        int count,
        int[] columns,
        int columnCount,
        List<(int Target, int Edge)>[] adjacency,
        List<Edge> edges,
        bool[] feedback)
    {
        var rows = new int[count];
        if (count == 0)
        {
            return rows;
        }

        var members = new List<int>[columnCount];
        for (var c = 0; c < columnCount; c++)
        {
            members[c] = new List<int>();
        }

        for (var i = 0; i < count; i++)
        {
            members[columns[i]].Add(i);
        }

        for (var c = 0; c < columnCount; c++)
        {
            var r = 0;
            foreach (var node in members[c])
            {
                rows[node] = r++;
            }
        }

        var predecessors = new List<int>[count];
        for (var i = 0; i < count; i++)
        {
            predecessors[i] = new List<int>();
        }

        for (var e = 0; e < edges.Count; e++)
        {
            if (!feedback[e])
            {
                predecessors[edges[e].Target].Add(edges[e].Source);
            }
        }

        for (var pass = 0; pass < 2; pass++)
        {
            for (var step = 0; step < columnCount; step++)
            {
                var column = pass == 0 ? step : columnCount - 1 - step;
                var nodes = members[column];
                if (nodes.Count <= 1)
                {
                    continue;
                }

                var wanted = new List<(int Row, int Node)>(nodes.Count);
                foreach (var node in nodes)
                {
                    wanted.Add((PreferredRow(node, pass, predecessors, adjacency, feedback, rows), node));
                }

                wanted.Sort(static (a, b) =>
                {
                    var byRow = a.Row.CompareTo(b.Row);
                    return byRow != 0 ? byRow : a.Node.CompareTo(b.Node);
                });

                var used = new HashSet<int>();
                foreach (var (preferred, node) in wanted)
                {
                    rows[node] = FindFreeRow(preferred, used);
                }
            }
        }

        // Rows must be contiguous: a gap would reserve an empty band in the network height.
        var distinct = rows.Distinct().OrderBy(r => r).ToList();
        var compact = new Dictionary<int, int>(distinct.Count);
        for (var i = 0; i < distinct.Count; i++)
        {
            compact[distinct[i]] = i;
        }

        for (var i = 0; i < count; i++)
        {
            rows[i] = compact[rows[i]];
        }

        return rows;
    }

    private static int PreferredRow(
        int node,
        int pass,
        List<int>[] predecessors,
        List<(int Target, int Edge)>[] adjacency,
        bool[] feedback,
        int[] rows)
    {
        var sum = 0L;
        var taken = 0;

        if (pass == 0)
        {
            foreach (var neighbour in predecessors[node])
            {
                sum += rows[neighbour];
                taken++;
            }
        }
        else
        {
            foreach (var (target, edge) in adjacency[node])
            {
                if (feedback[edge])
                {
                    continue;
                }

                sum += rows[target];
                taken++;
            }
        }

        return taken == 0 ? rows[node] : (int)((sum + taken / 2) / taken);
    }

    /// <summary>Nearest free row, preferring the row below the wanted one and then above it.</summary>
    private static int FindFreeRow(int preferred, HashSet<int> used)
    {
        var start = Math.Max(0, preferred);
        if (!used.Contains(start))
        {
            used.Add(start);
            return start;
        }

        for (var offset = 1; offset <= used.Count + 1; offset++)
        {
            var below = start + offset;
            if (!used.Contains(below))
            {
                used.Add(below);
                return below;
            }

            var above = start - offset;
            if (above >= 0 && !used.Contains(above))
            {
                used.Add(above);
                return above;
            }
        }

        var last = start + used.Count + 1;
        used.Add(last);
        return last;
    }

    private static List<RailStub> BuildRailStubs(
        NodePlacement[] placements,
        int[] rowCenters,
        int leftRailX,
        int rightRailX,
        List<Edge> edges,
        int count,
        bool[] feedback)
    {
        var stubs = new List<RailStub>();
        if (count == 0 || rowCenters.Length == 0)
        {
            return stubs;
        }

        var hasIn = new bool[count];
        var hasOut = new bool[count];
        for (var e = 0; e < edges.Count; e++)
        {
            if (feedback[e])
            {
                continue;
            }

            hasOut[edges[e].Source] = true;
            hasIn[edges[e].Target] = true;
        }

        for (var r = 0; r < rowCenters.Length; r++)
        {
            var firstIndex = -1;
            var lastIndex = -1;
            for (var i = 0; i < placements.Length; i++)
            {
                if (placements[i].Row != r)
                {
                    continue;
                }

                if (firstIndex < 0 || placements[i].X < placements[firstIndex].X)
                {
                    firstIndex = i;
                }

                if (lastIndex < 0 || Right(placements[i]) > Right(placements[lastIndex]))
                {
                    lastIndex = i;
                }
            }

            if (firstIndex < 0)
            {
                continue;
            }

            var y = rowCenters[r];
            if (!hasIn[firstIndex] && placements[firstIndex].X > leftRailX)
            {
                stubs.Add(new RailStub("left", placements[firstIndex].Node.Id, leftRailX, y, placements[firstIndex].X));
            }

            if (!hasOut[lastIndex] && Right(placements[lastIndex]) < rightRailX)
            {
                stubs.Add(new RailStub("right", placements[lastIndex].Node.Id, Right(placements[lastIndex]), y, rightRailX));
            }
        }

        return stubs;
    }

    private static int Right(NodePlacement placement) => placement.X + placement.Width;

    /// <summary>
    /// Orthogonal wire routing. Series pairs on one row draw a straight line, a branch turns in
    /// the column gap right after its source, a join turns in the gap right before its target, and
    /// cycles run in feedback lanes below the rungs. Every candidate is checked against node bodies.
    /// </summary>
    private static (string Path, bool RoutedAround, bool OverlapsNode, IReadOnlyList<Point> Junctions) Route(
        NodePlacement source,
        NodePlacement target,
        int sourceIndex,
        int targetIndex,
        int[] outDegree,
        int[] inDegree,
        NodePlacement[] placements,
        int[] rowCenters,
        int[] rowBottoms,
        int contentBottom,
        int leftRailX,
        int rightRailX,
        int feedbackLane,
        bool isFeedback,
        int gap,
        LadderSvgRenderOptions options)
    {
        var x1 = Right(source);
        var x2 = target.X;
        var y1 = rowCenters[ClampRow(source.Row, rowCenters.Length)];
        var y2 = rowCenters[ClampRow(target.Row, rowCenters.Length)];
        var junctions = new List<Point>();

        if (isFeedback || x2 <= x1)
        {
            var lane = contentBottom + FeedbackLaneGap + feedbackLane * FeedbackLaneBand;
            var outX = Math.Min(x1 + gap, rightRailX - MinNodeGap);
            var inX = Math.Max(leftRailX + MinNodeGap, x2 - gap);
            junctions.Add(new Point(x1, y1));
            return ($"M {Num(x1)} {Num(y1)} H {Num(outX)} V {Num(lane)} H {Num(inX)} V {Num(y2)} H {Num(x2)}", true, false, junctions);
        }

        var branches = outDegree[sourceIndex] > 1;
        var joins = inDegree[targetIndex] > 1;
        if (branches)
        {
            junctions.Add(new Point(x1, y1));
        }

        if (joins)
        {
            junctions.Add(new Point(x2, y2));
        }

        if (y1 == y2)
        {
            if (!CrossesBody(placements, x1, x2, source.Row, sourceIndex, targetIndex))
            {
                return ($"M {Num(x1)} {Num(y1)} H {Num(x2)}", false, false, junctions);
            }

            // Another node body sits between them on the same row: dip into the row gap and return.
            var lane = rowBottoms[ClampRow(source.Row, rowBottoms.Length)] + Math.Max(MinNodeGap, options.RowGap / 4);
            var before = x1 + gap;
            var after = Math.Max(before + gap, x2 - gap);
            return ($"M {Num(x1)} {Num(y1)} H {Num(before)} V {Num(lane)} H {Num(after)} V {Num(y1)} H {Num(x2)}", true, false, junctions);
        }

        var candidates = CollectRouteCandidates(source, target, x1, x2, gap, joins && !branches, options);
        var best = candidates[0];
        var crossings = int.MaxValue;
        foreach (var candidate in candidates)
        {
            var candidateCrossings = CountCrossings(placements, x1, candidate, source.Row, sourceIndex, targetIndex)
                                     + CountCrossings(placements, candidate, x2, target.Row, sourceIndex, targetIndex)
                                     + CountVerticalCrossings(placements, candidate, y1, y2, sourceIndex, targetIndex);
            if (candidateCrossings < crossings)
            {
                crossings = candidateCrossings;
                best = candidate;
                if (crossings == 0)
                {
                    break;
                }
            }
        }

        best = Math.Max(x1 + MinNodeGap, Math.Min(best, x2 - MinNodeGap));
        return ($"M {Num(x1)} {Num(y1)} H {Num(best)} V {Num(y2)} H {Num(x2)}", false, crossings > 0, junctions);
    }

    private static List<int> CollectRouteCandidates(
        NodePlacement source,
        NodePlacement target,
        int x1,
        int x2,
        int gap,
        bool preferTarget,
        LadderSvgRenderOptions options)
    {
        var nearSource = Math.Max(x1 + MinNodeGap, Math.Min(x1 + gap, x2 - MinNodeGap));
        var nearTarget = Math.Max(x1 + MinNodeGap, Math.Min(x2 - gap, x2 - MinNodeGap));
        var candidates = new List<int>(LadderSvgRenderOptions.MaxRouteCandidates);
        var seen = new HashSet<int>();

        void AddCandidate(int x)
        {
            if (candidates.Count < LadderSvgRenderOptions.MaxRouteCandidates && seen.Add(x))
            {
                candidates.Add(x);
            }
        }

        if (target.Column <= source.Column + 1)
        {
            AddCandidate(nearSource);
            AddCandidate(nearTarget);
            return candidates;
        }

        // Branch-only prefers turning near source; join-only prefers turning near target.
        // Intermediate column gaps are sampled deterministically up to MaxRouteCandidates.
        var step = options.NodeWidth + options.ColumnGap;
        var span = target.Column - source.Column;
        var stride = Math.Max(1, (span + LadderSvgRenderOptions.MaxRouteCandidates - 1) / LadderSvgRenderOptions.MaxRouteCandidates);

        if (nearTarget != nearSource)
        {
            // A tie-break follows ladder convention: a branch turns next to its source, a merge
            // turns next to its target.
            if (preferTarget)
            {
                AddCandidate(nearTarget);
                AddCandidate(nearSource);
            }
            else
            {
                AddCandidate(nearSource);
                AddCandidate(nearTarget);
            }
        }
        else
        {
            AddCandidate(nearSource);
        }

        for (var c = source.Column + 1; c < target.Column && candidates.Count < LadderSvgRenderOptions.MaxRouteCandidates; c += stride)
        {
            var gapX = source.X + (c - source.Column) * step - options.ColumnGap + gap;
            if (gapX > x1 + MinNodeGap && gapX < x2 - MinNodeGap)
            {
                AddCandidate(gapX);
            }
        }

        return candidates;
    }

    private static int CountCrossings(NodePlacement[] placements, int fromX, int toX, int row, int sourceIndex, int targetIndex)
    {
        var low = Math.Min(fromX, toX);
        var high = Math.Max(fromX, toX);
        var count = 0;
        for (var i = 0; i < placements.Length; i++)
        {
            if (i == sourceIndex || i == targetIndex)
            {
                continue;
            }

            var placement = placements[i];
            if (placement.Row == row && placement.X < high && placement.X + placement.Width > low)
            {
                count++;
            }
        }

        return count;
    }

    private static int CountVerticalCrossings(
        NodePlacement[] placements,
        int x,
        int fromY,
        int toY,
        int sourceIndex,
        int targetIndex)
    {
        var low = Math.Min(fromY, toY);
        var high = Math.Max(fromY, toY);
        var count = 0;
        for (var i = 0; i < placements.Length; i++)
        {
            if (i == sourceIndex || i == targetIndex)
            {
                continue;
            }

            var placement = placements[i];
            if (placement.X < x && placement.X + placement.Width > x
                && placement.Y < high && placement.Y + placement.Height > low)
            {
                count++;
            }
        }

        return count;
    }

    private static bool CrossesBody(NodePlacement[] placements, int fromX, int toX, int row, int sourceIndex, int targetIndex)
        => CountCrossings(placements, fromX, toX, row, sourceIndex, targetIndex) > 0;

    // ------------------------------------------------------------- glyph model

    private static GlyphInfo DescribeGlyph(LadderNode node, LadderSvgRenderOptions options)
    {
        var symbol = SymbolFor(node.Kind);
        var baseHeight = Math.Max(MinGlyphHeight, options.NodeHeight);
        if (!IsBlockSymbol(symbol))
        {
            var height = symbol is "branch" or "branch-join" ? Math.Max(24, baseHeight - 16) : baseHeight;
            return new GlyphInfo(symbol, height, false, Array.Empty<string>(), Array.Empty<string>());
        }

        var left = LeftPinsFor(node.Kind);
        var right = RightPinsFor(node.Kind);
        if (left.Length == 0 && right.Length == 0 && node.Ports is { Count: > 0 })
        {
            left = node.Ports
                .Where(p => p is not null && !string.IsNullOrWhiteSpace(p.Id)
                            && !string.Equals(p.Direction, "out", StringComparison.OrdinalIgnoreCase))
                .Select(p => p.Id)
                .Take(4)
                .ToArray();
            right = node.Ports
                .Where(p => p is not null && !string.IsNullOrWhiteSpace(p.Id)
                            && string.Equals(p.Direction, "out", StringComparison.OrdinalIgnoreCase))
                .Select(p => p.Id)
                .Take(4)
                .ToArray();
        }

        var drawnParameters = Math.Min(node.Parameters?.Count ?? 0, LadderSvgRenderOptions.MaxDrawnParameters);
        var blockHeight = BlockHeaderBand
                          + (HasRef(node.Variable) ? BlockOperandBand : 0)
                          + BlockPinBand * Math.Max(left.Length, right.Length)
                          + BlockParamBand * drawnParameters
                          + BlockPadding;

        return new GlyphInfo(symbol, Math.Max(baseHeight, blockHeight), true, left, right);
    }

    private static string SymbolFor(LadderElementKind kind) => kind switch
    {
        LadderElementKind.PowerRailLeft => "rail-left",
        LadderElementKind.PowerRailRight => "rail-right",
        LadderElementKind.Branch => "branch",
        LadderElementKind.BranchJoin => "branch-join",
        LadderElementKind.RungComment => "rung-comment",
        LadderElementKind.NormallyOpenContact => "contact-no",
        LadderElementKind.NormallyClosedContact => "contact-nc",
        LadderElementKind.PositiveEdgeContact => "contact-edge-rising",
        LadderElementKind.NegativeEdgeContact => "contact-edge-falling",
        LadderElementKind.OutputCoil => "coil",
        LadderElementKind.NegatedCoil => "coil-negated",
        LadderElementKind.SetCoil => "coil-set",
        LadderElementKind.ResetCoil => "coil-reset",
        LadderElementKind.TimerOn => "ton",
        LadderElementKind.TimerOff => "tof",
        LadderElementKind.TimerPulse => "tp",
        LadderElementKind.CounterUp => "ctu",
        LadderElementKind.CounterDown => "ctd",
        LadderElementKind.CounterUpDown => "ctud",
        LadderElementKind.Compare => "compare",
        LadderElementKind.Move => "move",
        LadderElementKind.Arithmetic => "arithmetic",
        LadderElementKind.FunctionBlockCall => "function-block",
        LadderElementKind.VendorInstruction => "vendor",
        _ => "block"
    };

    private static bool IsBlockSymbol(string symbol) => symbol switch
    {
        "ton" or "tof" or "tp" or "ctu" or "ctd" or "ctud" or "compare" or "move"
            or "arithmetic" or "function-block" or "vendor" or "block" => true,
        _ => false
    };

    private static string[] LeftPinsFor(LadderElementKind kind) => kind switch
    {
        LadderElementKind.TimerOn or LadderElementKind.TimerOff or LadderElementKind.TimerPulse => new[] { "IN" },
        LadderElementKind.CounterUp => new[] { "CU", "R" },
        LadderElementKind.CounterDown => new[] { "CD", "LD" },
        LadderElementKind.CounterUpDown => new[] { "CU", "CD", "R" },
        LadderElementKind.Compare => new[] { "IN1", "IN2" },
        LadderElementKind.Move => new[] { "IN" },
        LadderElementKind.Arithmetic => new[] { "IN1", "IN2" },
        _ => Array.Empty<string>()
    };

    private static string[] RightPinsFor(LadderElementKind kind) => kind switch
    {
        LadderElementKind.TimerOn or LadderElementKind.TimerOff or LadderElementKind.TimerPulse => new[] { "Q", "ET" },
        LadderElementKind.CounterUp or LadderElementKind.CounterDown => new[] { "Q", "CV" },
        LadderElementKind.CounterUpDown => new[] { "QU", "QD", "CV" },
        LadderElementKind.Compare => new[] { "Q" },
        LadderElementKind.Move => new[] { "OUT" },
        LadderElementKind.Arithmetic => new[] { "OUT" },
        _ => Array.Empty<string>()
    };

    private static string BlockNameFor(LadderNode node) => node.Kind switch
    {
        LadderElementKind.Compare => CompareOperator(node),
        LadderElementKind.Arithmetic => ArithmeticOperator(node),
        LadderElementKind.Move => "MOV",
        LadderElementKind.VendorInstruction => "VENDOR",
        LadderElementKind.FunctionBlockCall when HasRef(node.Variable) => node.Variable!.ToUpperInvariant(),
        _ => SymbolFor(node.Kind).ToUpperInvariant()
    };

    private static string CompareOperator(LadderNode node)
        => FindParameter(node, "op", "operator", "cmp", "comparison", "comparator") switch
        {
            "=" or "==" or "EQ" or "Equal" => "=",
            "<>" or "!=" or "NE" or "NotEqual" => "<>",
            "<" or "LT" => "<",
            ">" or "GT" => ">",
            "<=" or "LE" or "LessThanOrEqual" => "<=",
            ">=" or "GE" or "GreaterThanOrEqual" => ">=",
            _ => "CMP"
        };

    private static string ArithmeticOperator(LadderNode node)
        => FindParameter(node, "op", "operator") switch
        {
            "+" or "ADD" => "ADD",
            "-" or "SUB" => "SUB",
            "*" or "MUL" => "MUL",
            "/" or "DIV" => "DIV",
            _ => "CALC"
        };

    private static string? FindParameter(LadderNode node, params string[] names)
    {
        var parameters = node.Parameters;
        if (parameters is null || parameters.Count == 0)
        {
            return null;
        }

        foreach (var name in names)
        {
            foreach (var pair in parameters.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                if (string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase))
                {
                    return pair.Value;
                }
            }
        }

        return null;
    }

    private static string BlockFill(LadderElementKind kind) => kind switch
    {
        LadderElementKind.TimerOn or LadderElementKind.TimerOff or LadderElementKind.TimerPulse
            or LadderElementKind.CounterUp or LadderElementKind.CounterDown or LadderElementKind.CounterUpDown => "#e5f7e5",
        LadderElementKind.Compare => "#f0e5ff",
        LadderElementKind.Move or LadderElementKind.Arithmetic or LadderElementKind.FunctionBlockCall => "#eef6ff",
        LadderElementKind.VendorInstruction => "#f3f3f3",
        _ => "#f7f7f7"
    };

    private static NodeText BuildNodeText(
        string networkId,
        LadderNode node,
        GlyphInfo glyph,
        LadderSvgRenderOptions options,
        DiagnosticBag bag)
    {
        var lines = new List<string>();
        var truncated = false;
        string primary;
        var operand = string.Empty;

        if (glyph.IsBlock)
        {
            primary = BlockNameFor(node);
            var inner = Math.Max(16, options.NodeWidth - 10);
            var blockName = Ellipsize(primary, inner, NameFontSize);
            truncated |= !string.Equals(primary, blockName, StringComparison.Ordinal);
            primary = blockName;
            operand = HasRef(node.Variable) ? Ellipsize(node.Variable!, inner, PinFontSize) : string.Empty;
            truncated |= HasRef(node.Variable) && !string.Equals(operand, node.Variable, StringComparison.Ordinal);
        }
        else if (glyph.Symbol == "rung-comment")
        {
            primary = FirstText(node.Comment, node.Variable, node.Kind.ToString());
        }
        else if (glyph.Symbol is "rail-left" or "rail-right" or "branch" or "branch-join")
        {
            primary = FirstText(node.Variable, node.Comment, string.Empty);
        }
        else
        {
            primary = HasRef(node.Variable) ? node.Variable! : "?";
        }

        if (!glyph.IsBlock)
        {
            var labelWidth = Math.Max(16, options.NodeWidth - 6);
            lines = Wrap(primary, labelWidth, LabelFontSize, out var labelTruncated);
            truncated |= labelTruncated;
        }

        var parameters = new List<string>();
        var hidden = 0;
        if (node.Parameters is { Count: > 0 })
        {
            var ordered = node.Parameters.OrderBy(p => p.Key, StringComparer.Ordinal).ToList();
            hidden = Math.Max(0, ordered.Count - LadderSvgRenderOptions.MaxDrawnParameters);
            foreach (var pair in ordered.Take(LadderSvgRenderOptions.MaxDrawnParameters))
            {
                var parameter = $"{pair.Key}={pair.Value}";
                var shortened = Ellipsize(parameter, Math.Max(16, options.NodeWidth - 10), PinFontSize);
                parameters.Add(shortened);
                truncated |= !string.Equals(parameter, shortened, StringComparison.Ordinal);
            }

            if (hidden > 0)
            {
                bag.Add(Warning("LAY006",
                    $"Node '{node.Id}' carries {Num(ordered.Count)} parameters; the preview draws the first {Num(LadderSvgRenderOptions.MaxDrawnParameters)} in ordinal order and omits {Num(hidden)}.",
                    networkId,
                    node.Id));
            }
        }

        if (truncated)
        {
            bag.Add(Warning("LAY004",
                $"Text for node '{node.Id}' was shortened to fit the preview cell.",
                networkId,
                node.Id));
        }

        var accessible = new StringBuilder()
            .Append(node.Kind).Append(' ').Append(node.Id);
        if (HasRef(node.Variable))
        {
            accessible.Append(" operand=").Append(node.Variable);
        }

        if (node.Parameters is { Count: > 0 })
        {
            accessible.Append(" parameters=")
                .Append(string.Join(", ", node.Parameters.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{p.Key}={p.Value}")));
        }

        if (HasRef(node.Comment))
        {
            accessible.Append(" comment=").Append(node.Comment);
        }

        return new NodeText(
            primary,
            operand,
            lines,
            truncated,
            parameters,
            hidden,
            accessible.ToString(),
            RequiresVariable(node.Kind) && string.IsNullOrWhiteSpace(node.Variable));
    }

    private static string FirstText(string? first, string? second, string fallback)
        => !string.IsNullOrWhiteSpace(first) ? first!
           : !string.IsNullOrWhiteSpace(second) ? second!
           : fallback;

    private static string DiagnosticReference(string? id, string fallback)
        => string.IsNullOrWhiteSpace(id) ? fallback : $"'{BoundedDiagnosticId(id)}'";

    private static string? BoundedDiagnosticId(string? id)
        => id is { Length: > MaxDiagnosticIdChars } ? Cap(id, MaxDiagnosticIdChars - Ellipsis.Length) : id;

    private static List<string> Wrap(string value, int maxWidthPx, int fontSize, out bool truncated)
    {
        truncated = false;
        var lines = new List<string>();
        if (string.IsNullOrEmpty(value))
        {
            return lines;
        }

        var remaining = value;
        while (lines.Count < LadderSvgRenderOptions.MaxLabelLines && remaining.Length > 0)
        {
            if (TextWidth(remaining, fontSize) <= maxWidthPx)
            {
                lines.Add(remaining);
                return lines;
            }

            var budget = Math.Max(0, maxWidthPx - TextWidth(Ellipsis, fontSize));
            var used = 0;
            var cut = 0;
            var lastBreak = 0;
            for (var i = 0; i < remaining.Length; i += UnitLength(remaining, i))
            {
                var unit = UnitLength(remaining, i);
                if (used + UnitWidth(remaining, i, fontSize) > budget)
                {
                    break;
                }

                used += UnitWidth(remaining, i, fontSize);
                cut = i + unit;
                if (unit == 1 && IsBreakable(remaining[i]))
                {
                    lastBreak = cut;
                }
            }

            if (lastBreak > 0 && lastBreak < cut)
            {
                cut = lastBreak;
            }

            if (cut <= 0)
            {
                break;
            }

            lines.Add(remaining[..cut]);
            remaining = remaining[cut..];
            truncated = true;
        }

        if (remaining.Length > 0)
        {
            // The band above a glyph reserves exactly MaxLabelLines lines. A third line would be
            // drawn into the network title and comment rows, so the last line carries the ellipsis.
            var tail = Ellipsize(remaining, maxWidthPx, fontSize);
            if (lines.Count < LadderSvgRenderOptions.MaxLabelLines)
            {
                lines.Add(tail);
            }
            else
            {
                lines[^1] = tail;
            }

            truncated = true;
        }

        return lines;
    }

    private static bool IsBreakable(char ch)
        => ch is '_' or '-' or '.' or '/' or ':' or ' ' or '\\' or '+' or '=' or '<' or '>' or '(' or ')' or '[' or ']' or ',';

    private static string Ellipsize(string value, int maxWidthPx, int fontSize)
    {
        if (string.IsNullOrEmpty(value) || TextWidth(value, fontSize) <= maxWidthPx)
        {
            return value ?? string.Empty;
        }

        var budget = Math.Max(0, maxWidthPx - TextWidth(Ellipsis, fontSize));
        var sb = new StringBuilder();
        var used = 0;
        for (var i = 0; i < value.Length; i += UnitLength(value, i))
        {
            var unit = UnitLength(value, i);
            var width = UnitWidth(value, i, fontSize);
            if (used + width > budget)
            {
                break;
            }

            used += width;
            sb.Append(value, i, unit);
        }

        return sb.Append(Ellipsis).ToString();
    }

    /// <summary>
    /// Font-free width estimate: CJK and full-width glyphs count as one em, other glyphs as
    /// 0.55 em. It is deliberately an estimate, and every shortened string is diagnosed.
    /// </summary>
    private static int TextWidth(string value, int fontSize)
    {
        var total = 0;
        for (var i = 0; i < value.Length; i += UnitLength(value, i))
        {
            total += UnitWidth(value, i, fontSize);
        }

        return total;
    }

    /// <summary>
    /// UTF-16 units occupied by the text unit starting at <paramref name="index"/>: two for one
    /// astral glyph, otherwise one. Shortening and wrapping move in whole units so a surrogate
    /// pair is never cut in half, which would drop the glyph as <c>U+FFFD</c>.
    /// </summary>
    private static int UnitLength(string value, int index)
        => char.IsHighSurrogate(value[index])
           && index + 1 < value.Length
           && char.IsLowSurrogate(value[index + 1])
            ? 2
            : 1;

    /// <summary>An astral glyph occupies one full em; the BMP estimate is <see cref="CharWidth"/>.</summary>
    private static int UnitWidth(string value, int index, int fontSize)
        => UnitLength(value, index) == 2 ? fontSize : CharWidth(value[index], fontSize);

    private static int CharWidth(char ch, int fontSize)
        => IsWideChar(ch) ? fontSize : (fontSize * 55 + 50) / 100;

    /// <summary>
    /// Unicode blocks that render as one full em in a sans-serif font. Source escapes keep this
    /// file ASCII so an ANSI default codepage cannot misread it.
    /// </summary>
    private static bool IsWideChar(char ch)
        => ch is >= '\u1100' and <= '\u115F'
           || ch is >= '\u2E80' and <= '\u303E'
           || ch is >= '\u3041' and <= '\u33FF'
           || ch is >= '\u3400' and <= '\u4DBF'
           || ch is >= '\u4E00' and <= '\u9FFF'
           || ch is >= '\uA960' and <= '\uD7FF'
           || ch is >= '\uF900' and <= '\uFAFF'
           || ch is >= '\uFE30' and <= '\uFE4F'
           || ch is >= '\uFF00' and <= '\uFF60'
           || ch is >= '\uFFE0' and <= '\uFFE6';

    // ----------------------------------------------------------- shared helpers

    private static bool RequiresVariable(LadderElementKind kind) => kind switch
    {
        LadderElementKind.NormallyOpenContact
            or LadderElementKind.NormallyClosedContact
            or LadderElementKind.PositiveEdgeContact
            or LadderElementKind.NegativeEdgeContact
            or LadderElementKind.OutputCoil
            or LadderElementKind.SetCoil
            or LadderElementKind.ResetCoil
            or LadderElementKind.NegatedCoil => true,
        _ => false
    };

    private static bool IsCoilKind(LadderElementKind kind) => kind switch
    {
        LadderElementKind.OutputCoil
            or LadderElementKind.SetCoil
            or LadderElementKind.ResetCoil
            or LadderElementKind.NegatedCoil => true,
        _ => false
    };

    private static bool IsUnmodelled(LadderElementKind kind) => kind switch
    {
        LadderElementKind.Move
            or LadderElementKind.Arithmetic
            or LadderElementKind.FunctionBlockCall
            or LadderElementKind.VendorInstruction => true,
        _ => false
    };

    private static bool HasRef(string? value) => !string.IsNullOrEmpty(value);

    private static string IdList(IEnumerable<string> ids)
    {
        var list = ids.Where(id => !string.IsNullOrWhiteSpace(id))
            .Take(LadderSvgRenderOptions.MaxQuotedIds)
            .Select(id => $"'{id}'")
            .ToList();
        return list.Count == 0 ? "none" : string.Join(", ", list);
    }

    private static string Cap(string value, int max)
    {
        if (string.IsNullOrEmpty(value) || value.Length <= max)
        {
            return value ?? string.Empty;
        }

        return value[..CutBeforeSurrogate(value, max)] + Ellipsis;
    }

    /// <summary>Moves a cut back by one unit so it never lands inside a surrogate pair.</summary>
    private static int CutBeforeSurrogate(string value, int index)
        => index > 0 && index < value.Length && char.IsHighSurrogate(value[index - 1]) ? index - 1 : index;

    private static string Num(int value) => value.ToString(CultureInfo.InvariantCulture);

    private static string Num(long value) => value.ToString(CultureInfo.InvariantCulture);

    private static LadderRenderDiagnostic Error(string code, string message, string? networkId = null, string? nodeId = null)
        => new(LadderRenderDiagnosticSeverity.Error, code, message, BoundedDiagnosticId(networkId), BoundedDiagnosticId(nodeId));

    private static LadderRenderDiagnostic Warning(string code, string message, string? networkId = null, string? nodeId = null)
        => new(LadderRenderDiagnosticSeverity.Warning, code, message, BoundedDiagnosticId(networkId), BoundedDiagnosticId(nodeId));

    private static LadderRenderDiagnostic Info(string code, string message, string? networkId = null, string? nodeId = null)
        => new(LadderRenderDiagnosticSeverity.Info, code, message, BoundedDiagnosticId(networkId), BoundedDiagnosticId(nodeId));

    /// <summary>
    /// Escapes text for XML/SVG and replaces characters that are illegal in XML, so a user supplied
    /// identifier can never produce an unparsable document or break out of an attribute.
    /// </summary>
    private static string Xml(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        if (IsValidXml(value))
        {
            return SecurityElement.Escape(value) ?? string.Empty;
        }

        var sb = new StringBuilder(value.Length);
        for (var i = 0; i < value.Length; i++)
        {
            var ch = value[i];
            if (IsSurrogatePairStart(value, i))
            {
                sb.Append(ch);
                sb.Append(value[i + 1]);
                i++;
                continue;
            }

            sb.Append(IsValidXmlChar(ch) ? ch : '\uFFFD');
        }

        return SecurityElement.Escape(sb.ToString()) ?? string.Empty;
    }

    private static bool IsValidXml(string value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            if (IsSurrogatePairStart(value, i))
            {
                // A complete pair is one astral character, which XML 1.0 permits.
                i++;
                continue;
            }

            if (!IsValidXmlChar(value[i]))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>True when <paramref name="index"/> starts a high/low surrogate pair.</summary>
    private static bool IsSurrogatePairStart(string value, int index)
        => char.IsHighSurrogate(value[index])
           && index + 1 < value.Length
           && char.IsLowSurrogate(value[index + 1]);

    /// <summary>
    /// XML 1.0 valid BMP characters: tab, LF, CR and the permitted ranges. <c>U+FFFE</c> and
    /// <c>U+FFFF</c> are illegal, and so is any surrogate that is not part of a pair, which is why
    /// surrogates are excluded here and handled by <see cref="IsSurrogatePairStart"/> instead.
    /// </summary>
    private static bool IsValidXmlChar(char ch)
        => ch is '\t' or '\n' or '\r'
           || ch is >= '\u0020' and <= '\uD7FF'
           || ch is >= '\uE000' and <= '\uFFFD';

    // -------------------------------------------------------------------- types

    private readonly record struct Point(int X, int Y);

    private readonly record struct RailStub(string Side, string NodeId, int X1, int Y, int X2);

    private sealed record Edge(LadderConnection Connection, int Source, int Target);

    private sealed record GlyphInfo(
        string Symbol,
        int Height,
        bool IsBlock,
        IReadOnlyList<string> LeftPins,
        IReadOnlyList<string> RightPins);

    private sealed record NodeText(
        string Primary,
        string Operand,
        IReadOnlyList<string> Lines,
        bool Truncated,
        IReadOnlyList<string> Parameters,
        int HiddenParameters,
        string AccessibleName,
        bool MissingVariable);

    private sealed record NodePlacement(
        LadderNode Node,
        string Symbol,
        int Column,
        int Row,
        int X,
        int Y,
        int Width,
        int Height,
        string Label,
        string Operand,
        IReadOnlyList<string> LabelLines,
        bool LabelTruncated,
        IReadOnlyList<string> ParameterLines,
        int ParametersHidden,
        string AccessibleName,
        bool MissingVariable,
        bool GlyphHasOwnLabel,
        IReadOnlyList<string> LeftPins,
        IReadOnlyList<string> RightPins);

    private sealed record WirePlacement(
        string ConnectionId,
        string SourceNodeId,
        string TargetNodeId,
        string Path,
        bool Feedback,
        bool RoutedAround,
        bool OverlapsNode,
        IReadOnlyList<Point> Junctions);

    private sealed record NetworkLayout(
        LadderNetwork Network,
        int Width,
        int Height,
        int ContentTop,
        int ContentBottom,
        int LeftRailX,
        int RightRailX,
        int Columns,
        int Rows,
        IReadOnlyList<NodePlacement> Nodes,
        IReadOnlyList<WirePlacement> Wires,
        IReadOnlyList<RailStub> RailStubs,
        bool Truncated);

    /// <summary>
    /// Collects diagnostics and refuses to grow without bound: an oversized IR can also produce an
    /// oversized diagnostic list, which would defeat the output budget.
    /// </summary>
    private sealed class DiagnosticBag
    {
        private const int SoftLimit = 200;
        private readonly List<LadderRenderDiagnostic> _items = new();
        private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
        private int _suppressed;
        private bool _hasError;

        public void Add(LadderRenderDiagnostic diagnostic)
        {
            if (diagnostic.Severity == LadderRenderDiagnosticSeverity.Error)
            {
                _hasError = true;
            }

            var key = string.Concat(
                diagnostic.Severity, "\n", diagnostic.Code, "\n",
                diagnostic.NetworkId, "\n", diagnostic.NodeId, "\n", diagnostic.Message);
            if (!_seen.Add(key))
            {
                return;
            }

            if (_items.Count < SoftLimit)
            {
                _items.Add(diagnostic);
                return;
            }

            _suppressed++;
            if (diagnostic.Severity == LadderRenderDiagnosticSeverity.Error)
            {
                var warningIndex = _items.FindLastIndex(item => item.Severity != LadderRenderDiagnosticSeverity.Error);
                if (warningIndex >= 0)
                {
                    _items[warningIndex] = diagnostic;
                }
            }
        }

        public bool HasError => _hasError;

        public IReadOnlyList<LadderRenderDiagnostic> Items
        {
            get
            {
                if (_suppressed > 0)
                {
                    _items.Add(new LadderRenderDiagnostic(
                        LadderRenderDiagnosticSeverity.Warning,
                        "DIAG001",
                        $"{_suppressed.ToString(CultureInfo.InvariantCulture)} further preview diagnostics are suppressed after the first {SoftLimit.ToString(CultureInfo.InvariantCulture)}."));
                    _suppressed = 0;
                }

                return _items;
            }
        }
    }
}
