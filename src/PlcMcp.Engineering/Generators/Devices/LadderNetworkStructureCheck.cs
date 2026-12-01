using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Models;

namespace PlcMcp.Engineering.Generators.Devices;

/// <summary>
/// Structural self-check of generated ladder networks, expressed in the generator's own
/// <c>GEN-DEV-1xx</c> code range so that generator diagnostics and IR-validation diagnostics
/// (<c>LDR-xxx</c>, owned by the ladder validator) never collide.
/// The check answers one question: can this rung be rendered and simulated at all?
/// <list type="bullet">
/// <item>one <c>RAIL_L</c> and one <c>RAIL_R</c>, unique element ids;</item>
/// <item>every connection is a real Out → In edge between existing elements that own those ports;</item>
/// <item>every element with an In port (right rail excluded) is driven, every Out port feeds something;</item>
/// <item>every terminal element has a conducting path from the left rail (<see cref="LadderConditionGraph"/>).</item>
/// </list>
/// It deliberately does not judge electrical/safety intent — that is the archetype template's job.
/// </summary>
public static class LadderNetworkStructureCheck
{
    public static IReadOnlyList<LadderDiagnostic> Validate(LadderProgram program)
    {
        ArgumentNullException.ThrowIfNull(program);
        var diagnostics = new List<LadderDiagnostic>();
        var networkIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var network in program.Networks)
        {
            if (!networkIds.Add(network.Id))
                diagnostics.Add(new LadderDiagnostic(
                    DiagnosticSeverity.Error,
                    DeviceDiagnosticCodes.DuplicateNetworkId,
                    $"Network id '{network.Id}' is used more than once in program '{program.ProgramId}'.",
                    network.Id));
            diagnostics.AddRange(Validate(network));
        }
        return diagnostics;
    }

    public static IReadOnlyList<LadderDiagnostic> Validate(LadderNetwork network)
    {
        ArgumentNullException.ThrowIfNull(network);
        var diagnostics = new List<LadderDiagnostic>();

        // ---- Element ids ---------------------------------------------------------------------
        var byId = new Dictionary<string, LadderElement>(StringComparer.Ordinal);
        foreach (var element in network.Elements)
        {
            if (string.IsNullOrWhiteSpace(element.Id))
            {
                diagnostics.Add(Error(DeviceDiagnosticCodes.DuplicateElementId, network,
                    $"Network '{network.Id}' contains a {LadderIrSchema.KindOf(element)} without an id."));
                continue;
            }
            if (!byId.TryAdd(element.Id, element))
                diagnostics.Add(Error(DeviceDiagnosticCodes.DuplicateElementId, network,
                    $"Element id '{element.Id}' appears more than once in network '{network.Id}'.", element.Id));
        }

        // ---- Rails ---------------------------------------------------------------------------
        var leftRails = network.Elements.OfType<PowerRailLeft>().ToList();
        var rightRails = network.Elements.OfType<PowerRailRight>().ToList();
        if (leftRails.Count != 1)
            diagnostics.Add(Error(DeviceDiagnosticCodes.MissingPowerRail, network,
                $"Network '{network.Id}' must contain exactly one {nameof(PowerRailLeft)}; found {leftRails.Count}."));
        else if (leftRails[0].Id != LadderNetwork.LeftRailId)
            diagnostics.Add(Error(DeviceDiagnosticCodes.MissingPowerRail, network,
                $"Network '{network.Id}' left rail id must be '{LadderNetwork.LeftRailId}' but is '{leftRails[0].Id}'.", leftRails[0].Id));
        if (rightRails.Count != 1)
            diagnostics.Add(Error(DeviceDiagnosticCodes.MissingPowerRail, network,
                $"Network '{network.Id}' must contain exactly one {nameof(PowerRailRight)}; found {rightRails.Count}."));
        else if (rightRails[0].Id != LadderNetwork.RightRailId)
            diagnostics.Add(Error(DeviceDiagnosticCodes.MissingPowerRail, network,
                $"Network '{network.Id}' right rail id must be '{LadderNetwork.RightRailId}' but is '{rightRails[0].Id}'.", rightRails[0].Id));

        // ---- Connections ---------------------------------------------------------------------
        var edges = new HashSet<(string From, string To)>();
        var fedIds = new HashSet<string>(StringComparer.Ordinal);
        var sourcedIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var connection in network.Connections)
        {
            if (!byId.TryGetValue(connection.FromElementId, out var from) || !byId.TryGetValue(connection.ToElementId, out var to))
            {
                diagnostics.Add(Error(DeviceDiagnosticCodes.UnknownConnectionEndpoint, network,
                    $"Connection {connection.FromElementId}.{connection.FromPort} → {connection.ToElementId}.{connection.ToPort} references an element that is not part of network '{network.Id}'."));
                continue;
            }
            if (connection.FromPort != LadderElement.OutPort || connection.ToPort != LadderElement.InPort)
            {
                diagnostics.Add(Error(DeviceDiagnosticCodes.InvalidConnectionPort, network,
                    $"Connection {from.Id} → {to.Id} must go {LadderElement.OutPort} → {LadderElement.InPort} but is {connection.FromPort} → {connection.ToPort}.",
                    from.Id));
                continue;
            }
            if (!LadderIrSchema.HasOutPort(from))
            {
                diagnostics.Add(Error(DeviceDiagnosticCodes.InvalidConnectionPort, network,
                    $"{LadderIrSchema.KindOf(from)} '{from.Id}' has no {LadderElement.OutPort} port but is used as a source.", from.Id));
                continue;
            }
            if (!LadderIrSchema.HasInPort(to))
            {
                diagnostics.Add(Error(DeviceDiagnosticCodes.InvalidConnectionPort, network,
                    $"{LadderIrSchema.KindOf(to)} '{to.Id}' has no {LadderElement.InPort} port but is used as a target.", to.Id));
                continue;
            }
            if (!edges.Add((from.Id, to.Id)))
                diagnostics.Add(Error(DeviceDiagnosticCodes.DuplicateConnection, network,
                    $"Connection {from.Id} → {to.Id} appears more than once in network '{network.Id}'.", from.Id));
            fedIds.Add(to.Id);
            sourcedIds.Add(from.Id);
        }

        // ---- Driven inputs / consumed outputs ------------------------------------------------
        foreach (var element in network.Elements)
        {
            // The right rail is the power sink: the renderer draws it, nothing connects to it.
            if (LadderIrSchema.HasInPort(element) && element is not PowerRailRight && !fedIds.Contains(element.Id))
                diagnostics.Add(Error(DeviceDiagnosticCodes.UndrivenInput, network,
                    $"{LadderIrSchema.KindOf(element)} '{element.Id}' has no incoming connection.", element.Id));
            if (LadderIrSchema.HasOutPort(element) && !sourcedIds.Contains(element.Id))
                diagnostics.Add(Error(DeviceDiagnosticCodes.UnconsumedOutput, network,
                    $"{LadderIrSchema.KindOf(element)} '{element.Id}' feeds nothing.", element.Id));
        }

        // ---- Reachability of every rung terminal ---------------------------------------------
        foreach (var element in network.Elements)
        {
            if (element is PowerRailRight || !LadderIrSchema.IsTerminal(element)) continue;
            var reduction = LadderConditionGraph.Reduce(network, element);
            var error = reduction.Diagnostics.FirstOrDefault(d => d.Severity == DiagnosticSeverity.Error);
            if (error is not null || reduction.Condition is ConstCondition { Value: false })
                diagnostics.Add(Error(DeviceDiagnosticCodes.UnreachableTerminal, network,
                    $"Terminal {LadderIrSchema.KindOf(element)} '{element.Id}' has no conducting path from the left rail"
                    + (error is null ? "." : $": {error.Code} {error.Message}"),
                    element.Id));
        }

        return diagnostics;
    }

    private static LadderDiagnostic Error(string code, LadderNetwork network, string message, string? elementId = null)
        => new(DiagnosticSeverity.Error, code, message, network.Id, elementId);
}
