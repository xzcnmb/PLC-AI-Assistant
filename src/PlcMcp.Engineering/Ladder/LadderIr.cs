using System.Text.Json.Serialization;
using PlcMcp.Contracts.Models;
using PlcMcp.Engineering.Domain;
using PlcMcp.Engineering.Models;

namespace PlcMcp.Engineering.Ladder;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum LadderElementKind
{
    PowerRailLeft, PowerRailRight, Branch, BranchJoin, RungComment,
    NormallyOpenContact, NormallyClosedContact, PositiveEdgeContact, NegativeEdgeContact,
    OutputCoil, SetCoil, ResetCoil, NegatedCoil,
    TimerOn, TimerOff, TimerPulse, CounterUp, CounterDown, CounterUpDown,
    Compare, Move, Arithmetic, FunctionBlockCall, VendorInstruction
}

public sealed record LadderPort(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("direction")] string Direction = "in");

public sealed class LadderNode
{
    [JsonPropertyName("id")] public string Id { get; init; } = string.Empty;
    [JsonPropertyName("kind")] public LadderElementKind Kind { get; init; }
    [JsonPropertyName("variable")] public string? Variable { get; init; }
    [JsonPropertyName("parameters")] public IReadOnlyDictionary<string, string> Parameters { get; init; } = new Dictionary<string, string>();
    [JsonPropertyName("ports")] public IReadOnlyList<LadderPort> Ports { get; init; } = Array.Empty<LadderPort>();
    [JsonPropertyName("sourceRequirementIds")] public IReadOnlyList<string> SourceRequirementIds { get; init; } = Array.Empty<string>();
    [JsonPropertyName("comment")] public string? Comment { get; init; }
}

public sealed record LadderConnection(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("sourceNodeId")] string SourceNodeId,
    [property: JsonPropertyName("sourcePortId")] string SourcePortId,
    [property: JsonPropertyName("targetNodeId")] string TargetNodeId,
    [property: JsonPropertyName("targetPortId")] string TargetPortId);

public sealed class LadderNetwork
{
    [JsonPropertyName("id")] public string Id { get; init; } = string.Empty;
    [JsonPropertyName("title")] public string? Title { get; init; }
    [JsonPropertyName("comment")] public string? Comment { get; init; }
    [JsonPropertyName("nodes")] public IReadOnlyList<LadderNode> Nodes { get; init; } = Array.Empty<LadderNode>();
    [JsonPropertyName("connections")] public IReadOnlyList<LadderConnection> Connections { get; init; } = Array.Empty<LadderConnection>();
}

public sealed class LadderProgram
{
    [JsonPropertyName("schemaVersion")] public string SchemaVersion { get; init; } = "1.0";
    [JsonPropertyName("programId")] public string ProgramId { get; init; } = string.Empty;
    [JsonPropertyName("networks")] public IReadOnlyList<LadderNetwork> Networks { get; init; } = Array.Empty<LadderNetwork>();
}

public sealed record LadderValidationResult(
    [property: JsonPropertyName("passed")] bool Passed,
    [property: JsonPropertyName("diagnostics")] IReadOnlyList<EngineeringDiagnostic> Diagnostics);

public static class LadderValidator
{
    public static LadderValidationResult Validate(LadderProgram program, IEnumerable<EngineeringVariable>? variables = null)
    {
        ArgumentNullException.ThrowIfNull(program);
        var diagnostics = new List<EngineeringDiagnostic>();
        if (string.IsNullOrWhiteSpace(program.ProgramId)) diagnostics.Add(new("E_REQUIRED", "ProgramId is required.", "programId"));
        var checkVariables = variables is not null;
        var variableTypes = new Dictionary<string, PlcDataType>(StringComparer.OrdinalIgnoreCase);
        foreach (var variable in variables ?? Array.Empty<EngineeringVariable>())
        {
            if (variable is null)
            {
                diagnostics.Add(new("E_NULL_ENTRY", "A variable entry must not be null.", "variables"));
                continue;
            }

            if (!string.IsNullOrWhiteSpace(variable.Symbol))
                variableTypes.TryAdd(variable.Symbol, variable.DataType);
        }
        var networkIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var network in program.Networks ?? Array.Empty<LadderNetwork>())
        {
            if (network is null)
            {
                diagnostics.Add(new("E_NULL_ENTRY", "A network entry must not be null.", "networks"));
                continue;
            }

            if (string.IsNullOrWhiteSpace(network.Id)) diagnostics.Add(new("E_REQUIRED_ID", "Network id is required.", "networks"));
            else if (!networkIds.Add(network.Id)) diagnostics.Add(new("E_DUPLICATE_NETWORK", $"Network '{network.Id}' is duplicated.", "networks"));
            var nodeIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var nodes = (network.Nodes ?? Array.Empty<LadderNode>())
                .Where(x => x is not null && !string.IsNullOrWhiteSpace(x.Id))
                .GroupBy(x => x.Id!, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(x => x.Key, x => x.First(), StringComparer.OrdinalIgnoreCase);
            foreach (var node in network.Nodes ?? Array.Empty<LadderNode>())
            {
                if (node is null)
                {
                    diagnostics.Add(new("E_NULL_ENTRY", "A node entry must not be null.", $"networks[{network.Id}].nodes"));
                    continue;
                }

                if (string.IsNullOrWhiteSpace(node.Id)) diagnostics.Add(new("E_REQUIRED_ID", "Node id is required.", $"networks[{network.Id}].nodes"));
                else if (!nodeIds.Add(node.Id)) diagnostics.Add(new("E_DUPLICATE_NODE", $"Node '{node.Id}' is duplicated.", $"networks[{network.Id}]"));
                if (checkVariables && !string.IsNullOrWhiteSpace(node.Variable) && !variableTypes.ContainsKey(node.Variable))
                    diagnostics.Add(new("E_UNKNOWN_VARIABLE", $"Node references unknown variable '{node.Variable}'.", $"networks[{network.Id}].nodes[{node.Id}]"));
                if (IsBoolOperandKind(node.Kind))
                {
                    if (string.IsNullOrWhiteSpace(node.Variable)) diagnostics.Add(new("E_VARIABLE_REQUIRED", $"{node.Kind} requires a variable reference.", $"networks[{network.Id}].nodes[{node.Id}]"));
                    else if (variableTypes.TryGetValue(node.Variable, out var dataType) && dataType != PlcDataType.Bool)
                        diagnostics.Add(new("E_TYPE_MISMATCH", $"{node.Kind} node '{node.Id}' references variable '{node.Variable}' of type '{dataType}'; contact and coil operands must be Bool.", $"networks[{network.Id}].nodes[{node.Id}]"));
                }
            }
            var connectionIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var connection in network.Connections ?? Array.Empty<LadderConnection>())
            {
                if (connection is null)
                {
                    diagnostics.Add(new("E_NULL_ENTRY", "A connection entry must not be null.", $"networks[{network.Id}].connections"));
                    continue;
                }

                if (string.IsNullOrWhiteSpace(connection.Id)) diagnostics.Add(new("E_REQUIRED_ID", "Connection id is required.", $"networks[{network.Id}].connections"));
                else if (!connectionIds.Add(connection.Id)) diagnostics.Add(new("E_DUPLICATE_CONNECTION", $"Connection '{connection.Id}' is duplicated.", $"networks[{network.Id}].connections"));
                if (!nodes.ContainsKey(connection.SourceNodeId) || !nodes.ContainsKey(connection.TargetNodeId))
                    diagnostics.Add(new("E_UNKNOWN_NODE", $"Connection '{connection.Id}' references an unknown node.", $"networks[{network.Id}].connections"));
                if (!string.IsNullOrWhiteSpace(connection.SourceNodeId)
                    && !string.IsNullOrWhiteSpace(connection.TargetNodeId)
                    && string.Equals(connection.SourceNodeId, connection.TargetNodeId, StringComparison.OrdinalIgnoreCase))
                    diagnostics.Add(new("E_SELF_CONNECTION", "A ladder node cannot connect to itself.", $"networks[{network.Id}].connections[{connection.Id}]"));
                CheckConnectionPort(nodes, connection.SourceNodeId, connection.SourcePortId, "out", connection, network.Id, diagnostics);
                CheckConnectionPort(nodes, connection.TargetNodeId, connection.TargetPortId, "in", connection, network.Id, diagnostics);
            }
        }
        return new LadderValidationResult(diagnostics.All(x => x.Severity != DiagnosticSeverity.Error), diagnostics);
    }

    /// <summary>Contact and coil kinds are bit logic: their operand must reference a Bool variable.</summary>
    private static bool IsBoolOperandKind(LadderElementKind kind)
        => kind is LadderElementKind.NormallyOpenContact or LadderElementKind.NormallyClosedContact
            or LadderElementKind.PositiveEdgeContact or LadderElementKind.NegativeEdgeContact
            or LadderElementKind.OutputCoil or LadderElementKind.SetCoil
            or LadderElementKind.ResetCoil or LadderElementKind.NegatedCoil;

    /// <summary>
    /// Mirrors the preview renderer's port tolerance (IR021): a node that declares no ports is
    /// not checked, and an undeclared or wrong-direction port is a warning, because the wire is
    /// still drawn node to node. Declared-but-missing or wrong-direction ports are therefore
    /// reported with <see cref="DiagnosticSeverity.Warning"/> and never fail validation.
    /// </summary>
    private static void CheckConnectionPort(
        Dictionary<string, LadderNode> nodes,
        string? nodeId,
        string? portId,
        string expectedDirection,
        LadderConnection connection,
        string? networkId,
        ICollection<EngineeringDiagnostic> diagnostics)
    {
        if (string.IsNullOrWhiteSpace(nodeId) || string.IsNullOrWhiteSpace(portId) || !nodes.TryGetValue(nodeId, out var node))
            return;

        var ports = node.Ports;
        if (ports is null || ports.Count == 0)
            return;

        var declared = ports.FirstOrDefault(p => p is not null && string.Equals(p.Id, portId, StringComparison.OrdinalIgnoreCase));
        var path = $"networks[{networkId}].connections[{connection.Id}]";
        if (declared is null)
        {
            diagnostics.Add(new("E_UNKNOWN_PORT", $"Connection '{connection.Id}' references port '{portId}' on node '{nodeId}', which the node does not declare.", path, DiagnosticSeverity.Warning));
            return;
        }

        if (!string.IsNullOrWhiteSpace(declared.Direction)
            && !string.Equals(declared.Direction, expectedDirection, StringComparison.OrdinalIgnoreCase))
            diagnostics.Add(new("E_PORT_DIRECTION", $"Connection '{connection.Id}' uses port '{portId}' of node '{nodeId}' with direction '{declared.Direction}'; a '{expectedDirection}' port was expected.", path, DiagnosticSeverity.Warning));
    }
}
