using System.Globalization;
using System.Text.Json;
using System.Xml;
using PlcMcp.Contracts.Models;
using PlcMcp.Engineering.Domain;
using PlcMcp.Engineering.Ladder;

namespace PlcMcp.Engineering.Plcopen;

internal sealed class PlcopenLdValidation
{
    private static readonly HashSet<string> Reserved = new((
        "ACTION AND ARRAY AT BOOL BY BYTE CASE CONFIGURATION CONSTANT DATE DATE_AND_TIME DINT DO DWORD " +
        "ELSE ELSIF END_ACTION END_CASE END_CONFIGURATION END_FOR END_FUNCTION END_FUNCTION_BLOCK END_IF " +
        "END_PROGRAM END_REPEAT END_RESOURCE END_STEP END_STRUCT END_TRANSITION END_TYPE END_VAR END_WHILE " +
        "EN ENO EXIT FALSE F_EDGE FOR FROM FUNCTION FUNCTION_BLOCK IF INITIAL_STEP INT INTERVAL LINT LREAL " +
        "LWORD MOD NON_RETAIN NOT OF ON OR PROGRAM R_EDGE READ_ONLY READ_WRITE REAL REPEAT RESOURCE RETAIN " +
        "RETURN SINT STEP STRING STRUCT TASK THEN TIME TIME_OF_DAY TO TOD TON TOF TP TRANSITION TRUE TYPE " +
        "UDINT UINT ULINT UNTIL USINT VAR VAR_ACCESS VAR_CONFIG VAR_EXTERNAL VAR_GLOBAL VAR_INPUT " +
        "VAR_IN_OUT VAR_OUTPUT VAR_TEMP WHILE WITH WORD WSTRING XOR").Split(' ', StringSplitOptions.RemoveEmptyEntries), StringComparer.OrdinalIgnoreCase);
    private int _totalText;
    private int _totalExpandedConnections;
    public List<EngineeringDiagnostic> Diagnostics { get; } = new();
    public List<PlcopenNetworkGraph> Graphs { get; } = new();
    public Dictionary<string, EngineeringVariable> Variables { get; } = new(StringComparer.OrdinalIgnoreCase);
    public bool HasErrors => Diagnostics.Count != 0;

    public void Validate(LadderProgram? program, IReadOnlyList<EngineeringVariable>? variables, PlcopenLdExportOptions options)
    {
        Identifier(options.PouName, "options.pouName");
        if (program is null) Error("REQUIRED", "Ladder program is required.", "program");
        if (variables is null) Error("REQUIRED", "An explicit variable table is required.", "variables");
        if (program is null || variables is null) return;
        Text(program.ProgramId, "programId", required: true, PlcopenLdExportLimits.MaxIdentifierLength);
        if (program.SchemaVersion != "1.0") Error("SCHEMA_VERSION", "Only Ladder IR schemaVersion 1.0 is supported.", "schemaVersion");
        if (program.Networks is null) { Error("NULL", "Networks must not be null.", "networks"); return; }
        if (program.Networks.Count is < 1 or > PlcopenLdExportLimits.MaxNetworks || variables.Count > PlcopenLdExportLimits.MaxVariables)
        { Error("LIMIT", "Program network count or variable count exceeds the documented limits.", "program"); return; }

        foreach (var variable in variables)
        {
            if (variable is null) { Error("NULL", "Variable entries must not be null.", "variables"); continue; }
            string path = "variables[" + variable.Symbol + "]";
            Identifier(variable.Symbol, path);
            if (string.IsNullOrEmpty(variable.Symbol)) continue;
            if (!Variables.TryAdd(variable.Symbol, variable)) Error("DUPLICATE_VARIABLE", "Variable names must be unique ignoring case.", path);
            if (string.Equals(variable.Symbol, options.PouName, StringComparison.OrdinalIgnoreCase)) Error("IDENTIFIER", "A variable must not share the POU name.", path);
            if (variable.DataType != PlcDataType.Bool) Error("VARIABLE_TYPE", "The supported variable declaration subset is BOOL only.", path);
            if (!Enum.IsDefined(variable.Direction)) Error("VARIABLE_DIRECTION", "Unknown variable direction.", path);
            if (variable.InitialValue is { } initial && initial.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                Error("INITIAL_VALUE", "BOOL initial values must be JSON true or false, without coercion.", path);
            if (!string.IsNullOrWhiteSpace(variable.Address) || variable.VendorMapping is { Count: > 0 })
                Error("VENDOR_MAPPING", "Physical addresses and vendor mappings require a vendor backend; neutral export does not discard or invent them.", path);
            if (variable.VendorMapping is null) Error("NULL", "VendorMapping must not be null.", path);
            Text(variable.DisplayName, path + ".displayName"); Text(variable.Description, path + ".description");
            Text(variable.Comment, path + ".comment"); Text(variable.DeviceId, path + ".deviceId");
            Text(variable.SafetyClassification, path + ".safetyClassification");
            Requirements(variable.SourceRequirementIds, path + ".sourceRequirementIds");
        }

        var networkIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int totalNodes = 0, totalConnections = 0;
        foreach (var network in program.Networks)
        {
            if (network is null) { Error("NULL", "Network entries must not be null.", "networks"); continue; }
            string path = "networks[" + network.Id + "]";
            Text(network.Id, path + ".id", required: true, PlcopenLdExportLimits.MaxIdentifierLength);
            if (!string.IsNullOrEmpty(network.Id) && !networkIds.Add(network.Id)) Error("DUPLICATE_ID", "Network IDs must be unique ignoring case.", path);
            Text(network.Title, path + ".title"); Text(network.Comment, path + ".comment");
            if (network.Nodes is null || network.Connections is null) { Error("NULL", "Node and connection collections must not be null.", path); continue; }
            if (network.Nodes.Count > PlcopenLdExportLimits.MaxNodesPerNetwork || network.Connections.Count > PlcopenLdExportLimits.MaxConnectionsPerNetwork)
            { Error("LIMIT", "Network node or connection count exceeds the documented limit.", path); continue; }
            totalNodes += network.Nodes.Count; totalConnections += network.Connections.Count;
            if (totalNodes > PlcopenLdExportLimits.MaxTotalNodes || totalConnections > PlcopenLdExportLimits.MaxTotalConnections)
            { Error("LIMIT", "Program node or connection count exceeds the documented limit.", path); return; }
            Graphs.Add(CheckNetwork(network, path));
        }
    }

    private PlcopenNetworkGraph CheckNetwork(LadderNetwork network, string path)
    {
        var graph = new PlcopenNetworkGraph(network);
        var ids = new Dictionary<string, PlcopenNode>(StringComparer.OrdinalIgnoreCase);
        foreach (var node in network.Nodes)
        {
            if (node is null) { Error("NULL", "Node entries must not be null.", path); continue; }
            string nodePath = path + ".nodes[" + node.Id + "]";
            Text(node.Id, nodePath + ".id", required: true, PlcopenLdExportLimits.MaxIdentifierLength);
            Text(node.Comment, nodePath + ".comment"); Requirements(node.SourceRequirementIds, nodePath + ".sourceRequirementIds");
            if (string.IsNullOrEmpty(node.Id)) continue;
            var item = new PlcopenNode(node, ids.Count);
            if (!ids.TryAdd(node.Id, item)) { Error("DUPLICATE_ID", "Node IDs must be unique ignoring case within a network.", nodePath); continue; }
            if (!Supported(node.Kind)) Error("UNSUPPORTED_NODE", $"Node kind '{node.Kind}' has no supported exact TC6 mapping.", nodePath);
            if (node.Kind == LadderElementKind.TimerOn)
            {
                if (node.Parameters is null || node.Parameters.Count != 1 || !node.Parameters.TryGetValue("presetMs", out string? text)
                    || !int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int preset)
                    || preset is < 0 or > PlcopenLdExportLimits.MaxTimerPresetMs)
                    Error("TON_PRESET", $"TON requires exactly one presetMs integer parameter in 0..{PlcopenLdExportLimits.MaxTimerPresetMs}.", nodePath);
                else item.PresetMs = preset;
            }
            else if (node.Parameters is null) Error("NULL", "Parameters must not be null.", nodePath);
            else if (node.Parameters.Count != 0) Error("PARAMETERS", "Extra instruction parameters are not silently discarded.", nodePath);
            if (IsOperand(node.Kind))
            {
                if (string.IsNullOrEmpty(node.Variable) || !Variables.TryGetValue(node.Variable, out var variable))
                    Error("UNKNOWN_VARIABLE", "Every contact, coil and TON Q must reference a declared BOOL symbol.", nodePath);
                else
                {
                    item.Variable = variable.Symbol;
                    if (IsWriter(node.Kind) && variable.Direction == EngineeringVariableDirection.Input)
                        Error("INPUT_WRITE", "A coil or TON Q cannot write a VAR_INPUT.", nodePath);
                }
            }
            else if (node.Variable is not null) Error("UNEXPECTED_VARIABLE", "Rails, branches and comments do not take variable operands.", nodePath);
            CheckDeclaredPorts(node, nodePath);
        }

        var wireIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var duplicateWires = new HashSet<(int Source, string SourcePort, int Target, string TargetPort)>();
        foreach (var wire in network.Connections.OrderBy(c => c?.Id, StringComparer.Ordinal))
        {
            if (wire is null) { Error("NULL", "Connection entries must not be null.", path); continue; }
            string wirePath = path + ".connections[" + wire.Id + "]";
            Text(wire.Id, wirePath + ".id", required: true, PlcopenLdExportLimits.MaxIdentifierLength);
            if (!string.IsNullOrEmpty(wire.Id) && !wireIds.Add(wire.Id)) Error("DUPLICATE_ID", "Connection IDs must be unique ignoring case.", wirePath);
            if (string.IsNullOrEmpty(wire.SourceNodeId) || string.IsNullOrEmpty(wire.TargetNodeId)
                || !ids.TryGetValue(wire.SourceNodeId, out var source) || !ids.TryGetValue(wire.TargetNodeId, out var target))
            { Error("UNKNOWN_NODE", "Connection endpoints must identify nodes in this network.", wirePath); continue; }
            CheckWirePort(source.Node, wire.SourcePortId, "out", wirePath);
            CheckWirePort(target.Node, wire.TargetPortId, "in", wirePath);
            if (!duplicateWires.Add((source.Index, (wire.SourcePortId ?? "").ToUpperInvariant(), target.Index, (wire.TargetPortId ?? "").ToUpperInvariant())))
                Error("DUPLICATE_WIRE", "Duplicate connections are rejected even when their IDs differ.", wirePath);
            if (source == target) Error("TOPOLOGY", "Self-connected nodes are not valid ladder wiring.", wirePath);
            var edge = new PlcopenEdge(wire, source, target);
            source.Outgoing.Add(edge); target.Incoming.Add(edge);
        }
        var nodes = ids.Values.ToArray();
        if (nodes.Count(n => n.Kind == LadderElementKind.PowerRailLeft) != 1 || nodes.Count(n => n.Kind == LadderElementKind.PowerRailRight) != 1)
            Error("TOPOLOGY", "Each network requires exactly one left rail and one right rail.", path);
        if (!nodes.Any(n => IsWriter(n.Kind))) Error("TOPOLOGY", "Each network requires at least one coil or terminal TON output.", path);
        foreach (var n in nodes)
        {
            int input = n.Incoming.Count, output = n.Outgoing.Count;
            bool valid = n.Kind switch
            {
                LadderElementKind.PowerRailLeft => input == 0 && output == 1,
                LadderElementKind.PowerRailRight => input >= 1 && output == 0 && n.Incoming.All(e => IsWriter(e.Source.Kind)),
                LadderElementKind.Branch => input == 1 && output >= 2,
                LadderElementKind.BranchJoin => input >= 2 && output == 1,
                LadderElementKind.RungComment => input == 0 && output == 0,
                _ => input == 1 && output == 1
            };
            if (!valid) Error("TOPOLOGY", "Invalid fan-in/fan-out, a connected comment, or a path bypassing terminal outputs.", path + ".nodes[" + n.Node.Id + "]");
            if (n.Kind == LadderElementKind.TimerOn && (output != 1 || n.Outgoing[0].Target.Kind != LadderElementKind.PowerRailRight))
                Error("TON_TOPOLOGY", "Only a terminal TON directly followed by the right rail is modeled; no downstream instruction is approximated.", path + ".nodes[" + n.Node.Id + "]");
            if (n.Kind is LadderElementKind.OutputCoil or LadderElementKind.SetCoil or LadderElementKind.ResetCoil
                && (output != 1 || n.Outgoing[0].Target.Kind != LadderElementKind.PowerRailRight))
                Error("TOPOLOGY", "Coils must be terminal outputs directly connected to the right rail.", path + ".nodes[" + n.Node.Id + "]");
            if (n.Node.Ports is { Count: > 0 } declared && declared.All(p => p is not null))
                foreach (var port in declared)
                {
                    int uses = port.Direction == "in"
                        ? n.Incoming.Count(e => string.Equals(e.Wire.TargetPortId, port.Id, StringComparison.OrdinalIgnoreCase))
                        : n.Outgoing.Count(e => string.Equals(e.Wire.SourcePortId, port.Id, StringComparison.OrdinalIgnoreCase));
                    if (uses != 1) Error("PORT", "Every explicitly declared pin must be connected exactly once; split or merge with explicit branch nodes.", path + ".nodes[" + n.Node.Id + "].ports");
                }
        }
        // Kahn order exactly matches the existing Level 1 evaluator: original node order breaks ties.
        var indegree = nodes.ToDictionary(n => n, n => n.Incoming.Count);
        var ready = new PriorityQueue<PlcopenNode, int>();
        foreach (var n in nodes.Where(n => indegree[n] == 0)) ready.Enqueue(n, n.Index);
        int lastLane = 0;
        while (ready.TryDequeue(out var n, out _))
        {
            graph.Order.Add(n);
            n.Depth = n.Incoming.Count == 0 ? 0 : n.Incoming.Max(e => e.Source.Depth) + (IsConductor(n.Kind) ? 0 : n.Kind == LadderElementKind.TimerOn ? 2 : 1);
            n.Lane = n.Incoming.Count == 0 ? 0 : n.Incoming.Min(e => e.Lane);
            var edges = n.Outgoing.OrderBy(e => e.Wire.SourcePortId, StringComparer.Ordinal).ThenBy(e => e.Target.Index).ThenBy(e => e.Wire.Id, StringComparer.Ordinal).ToArray();
            for (int i = 0; i < edges.Length; i++)
            {
                var edge = edges[i];
                edge.Lane = n.Kind == LadderElementKind.Branch && i != 0 ? ++lastLane : n.Lane;
                if (--indegree[edge.Target] == 0) ready.Enqueue(edge.Target, edge.Target.Index);
            }
            n.InputSources = n.Incoming.SelectMany(e => IsConductor(e.Source.Kind) ? e.Source.InputSources : new[] { e.Source }).Distinct().OrderBy(p => p.Index).ToArray();
            if (!IsConductor(n.Kind)) _totalExpandedConnections += n.InputSources.Length;
        }
        graph.LaneCount = lastLane + 1;
        if (graph.Order.Count != nodes.Length) Error("TOPOLOGY", "Cycles are rejected; ladder wiring must be an acyclic graph.", path);
        var left = nodes.SingleOrDefault(n => n.Kind == LadderElementKind.PowerRailLeft && nodes.Count(x => x.Kind == LadderElementKind.PowerRailLeft) == 1);
        var right = nodes.SingleOrDefault(n => n.Kind == LadderElementKind.PowerRailRight && nodes.Count(x => x.Kind == LadderElementKind.PowerRailRight) == 1);
        if (left is not null && right is not null)
        {
            var fromLeft = Reach(left, reverse: false); var toRight = Reach(right, reverse: true);
            if (nodes.Any(n => n.Kind != LadderElementKind.RungComment && (!fromLeft.Contains(n) || !toRight.Contains(n))))
                Error("TOPOLOGY", "Every executable or conductor node must lie on a complete left-to-right path.", path);
        }
        if (_totalExpandedConnections > PlcopenLdExportLimits.MaxExpandedConnections) Error("LIMIT", "Conductor expansion exceeds the connection budget.", path);
        return graph;
    }

    private void CheckDeclaredPorts(LadderNode node, string path)
    {
        if (node.Ports is null) { Error("NULL", "Port collections must not be null.", path); return; }
        if (node.Ports.Count > PlcopenLdExportLimits.MaxPortsPerNode) { Error("LIMIT", "Port count exceeds the limit.", path); return; }
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var port in node.Ports)
        {
            if (port is null) { Error("NULL", "Port entries must not be null.", path); continue; }
            if (string.IsNullOrEmpty(port.Id) || !ids.Add(port.Id) || port.Direction is not ("in" or "out") || !ValidPort(node.Kind, port.Id, port.Direction))
                Error("PORT", "Duplicate, unknown or wrong-direction pin declaration.", path + ".ports");
        }
        if (node.Kind == LadderElementKind.TimerOn && node.Ports.Count != 0
            && (node.Ports.Count != 2 || !node.Ports.Any(p => p?.Id == "IN" && p.Direction == "in") || !node.Ports.Any(p => p?.Id == "Q" && p.Direction == "out")))
            Error("PORT", "A declared TON pin set must be exactly IN:in and Q:out. PT is a literal parameter; numeric wiring is unsupported.", path);
    }

    private void CheckWirePort(LadderNode node, string? pin, string direction, string path)
    {
        if (string.IsNullOrEmpty(pin) || pin.Length > PlcopenLdExportLimits.MaxIdentifierLength || !ValidPort(node.Kind, pin, direction))
        { Error("PORT", "Unknown, unnamed, wrong-direction or numeric instruction pin; no implicit Boolean conversion is permitted.", path); return; }
        if (node.Ports is { Count: > 0 } && !node.Ports.Any(p => p is not null && string.Equals(p.Id, pin, StringComparison.OrdinalIgnoreCase) && p.Direction == direction))
            Error("PORT", "A connection references a pin not declared with the required direction.", path);
    }

    private static bool ValidPort(LadderElementKind kind, string pin, string direction)
    {
        if (kind == LadderElementKind.RungComment) return false;
        if (kind == LadderElementKind.PowerRailLeft && direction == "in" || kind == LadderElementKind.PowerRailRight && direction == "out") return false;
        if (kind == LadderElementKind.TimerOn)
            return direction == "in" ? pin.Equals("IN", StringComparison.OrdinalIgnoreCase) : pin.Equals("Q", StringComparison.OrdinalIgnoreCase) || pin.Equals("out", StringComparison.OrdinalIgnoreCase);
        string canonical = direction == "in" ? "in" : "out";
        if (pin.Equals(canonical, StringComparison.OrdinalIgnoreCase)) return true;
        bool numbered = kind == LadderElementKind.Branch && direction == "out" || kind == LadderElementKind.BranchJoin && direction == "in";
        return numbered && pin.StartsWith(canonical, StringComparison.OrdinalIgnoreCase) && pin.Length > canonical.Length && pin.Length <= canonical.Length + 3
            && pin.AsSpan(canonical.Length).IndexOfAnyExceptInRange('0', '9') < 0;
    }

    private static HashSet<PlcopenNode> Reach(PlcopenNode start, bool reverse)
    {
        var seen = new HashSet<PlcopenNode>(); var stack = new Stack<PlcopenNode>(); stack.Push(start);
        while (stack.TryPop(out var n))
            if (seen.Add(n)) foreach (var e in reverse ? n.Incoming : n.Outgoing) stack.Push(reverse ? e.Source : e.Target);
        return seen;
    }

    private void Identifier(string? value, string path)
    {
        Text(value, path, required: true, PlcopenLdExportLimits.MaxIdentifierLength);
        if (string.IsNullOrEmpty(value) || value.Length > PlcopenLdExportLimits.MaxIdentifierLength || Reserved.Contains(value)
            || !(IsLetter(value[0]) || value[0] == '_') || value[^1] == '_' || value.Contains("__", StringComparison.Ordinal)
            || value.Any(c => !IsLetter(c) && c != '_' && c is not (>= '0' and <= '9')))
            Error("IDENTIFIER", "Expected an ASCII IEC identifier of at most 128 characters, without consecutive/trailing underscores or IEC keywords.", path);
    }
    private static bool IsLetter(char c) => c is >= 'A' and <= 'Z' or >= 'a' and <= 'z';
    private void Text(string? text, string path, bool required = false, int maxLength = PlcopenLdExportLimits.MaxTextLength)
    {
        if (text is null) { if (required) Error("REQUIRED", "A non-empty value is required.", path); return; }
        if (required && string.IsNullOrWhiteSpace(text)) Error("REQUIRED", "A non-empty value is required.", path);
        if (text.Length > maxLength) { Error("LIMIT", "Text exceeds the documented per-field limit.", path); return; }
        _totalText += text.Length;
        if (_totalText > PlcopenLdExportLimits.MaxTotalTextLength) Error("LIMIT", "Aggregate text exceeds the documented limit.", path);
        try { XmlConvert.VerifyXmlChars(text); } catch (XmlException) { Error("TEXT", "Text contains a character not allowed in XML 1.0.", path); }
    }
    private void Requirements(IReadOnlyList<string>? ids, string path)
    {
        if (ids is null) { Error("NULL", "Requirement IDs must not be null.", path); return; }
        if (ids.Count > PlcopenLdExportLimits.MaxRequirementIdsPerItem) { Error("LIMIT", "Too many requirement IDs.", path); return; }
        foreach (var id in ids) Text(id, path, required: true, PlcopenLdExportLimits.MaxIdentifierLength);
    }
    private void Error(string code, string message, string path)
    {
        if (Diagnostics.Count < PlcopenLdExportLimits.MaxDiagnostics) Diagnostics.Add(new("E_PLCOPEN_" + code, message, path));
    }
    internal static bool IsConductor(LadderElementKind kind) => kind is LadderElementKind.Branch or LadderElementKind.BranchJoin;
    internal static bool IsWriter(LadderElementKind kind) => kind is LadderElementKind.OutputCoil or LadderElementKind.SetCoil or LadderElementKind.ResetCoil or LadderElementKind.TimerOn;
    private static bool IsOperand(LadderElementKind kind) => IsWriter(kind) || kind is LadderElementKind.NormallyOpenContact or LadderElementKind.NormallyClosedContact;
    private static bool Supported(LadderElementKind kind) => IsOperand(kind) || IsConductor(kind) || kind is LadderElementKind.PowerRailLeft or LadderElementKind.PowerRailRight or LadderElementKind.RungComment;
}

internal sealed class PlcopenNetworkGraph(LadderNetwork network)
{
    public LadderNetwork Network { get; } = network;
    public List<PlcopenNode> Order { get; } = new();
    public int LaneCount { get; set; }
}

internal sealed class PlcopenNode(LadderNode node, int index)
{
    public LadderNode Node { get; } = node;
    public LadderElementKind Kind => Node.Kind;
    public int Index { get; } = index;
    public List<PlcopenEdge> Incoming { get; } = new();
    public List<PlcopenEdge> Outgoing { get; } = new();
    public PlcopenNode[] InputSources { get; set; } = Array.Empty<PlcopenNode>();
    public string? Variable { get; set; }
    public int PresetMs { get; set; }
    public int Depth { get; set; }
    public int Lane { get; set; }
    public int Id { get; set; }
    public int LiteralId { get; set; }
    public int OutputId { get; set; }
    public string? InstanceName { get; set; }
    public int X { get; set; }
    public int Y { get; set; }
    public int OutputLocalId => Kind == LadderElementKind.TimerOn ? OutputId : Id;
    public int OutputX => X + (Kind == LadderElementKind.TimerOn ? 216 : Kind == LadderElementKind.PowerRailLeft ? 0 : 56);
    public int OutputY => Y + (Kind == LadderElementKind.TimerOn ? 20 : 14);
}

internal sealed class PlcopenEdge(LadderConnection wire, PlcopenNode source, PlcopenNode target)
{
    public LadderConnection Wire { get; } = wire;
    public PlcopenNode Source { get; } = source;
    public PlcopenNode Target { get; } = target;
    public int Lane { get; set; }
}
