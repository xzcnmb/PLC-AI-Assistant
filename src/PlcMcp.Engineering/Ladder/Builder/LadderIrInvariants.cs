using PlcMcp.Engineering.Models;

namespace PlcMcp.Engineering.Ladder.Builder;

/// <summary>
/// Structural validation of a <see cref="LadderProgram"/> against the ladder IR invariants (schema
/// <see cref="LadderIrSchema.Version"/>). Used by the builder tests and by any producer that wants to prove its output is
/// well-formed before handing it to a renderer or vendor backend.
/// <para>
/// The checks are purely structural: variable types, symbol resolution and vendor-specific instructions are out of scope
/// here (backends own those). Every finding uses the codes documented on <see cref="LadderBuilderDiagnosticCodes"/>
/// (<c>LDRB-02x</c>…<c>LDRB-03x</c>).
/// </para>
/// </summary>
public static class LadderIrInvariants
{
    /// <summary>Returns every invariant violation of <paramref name="program"/> in a deterministic order (program, then networks in order).</summary>
    public static IReadOnlyList<LadderDiagnostic> Validate(LadderProgram program)
    {
        ArgumentNullException.ThrowIfNull(program);

        var diagnostics = new List<LadderDiagnostic>();

        if (string.IsNullOrWhiteSpace(program.ProgramId))
            diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Error, LadderBuilderDiagnosticCodes.MissingRequiredText,
                "The program has no programId."));

        if (program.Networks is null || program.Networks.Count == 0)
        {
            diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Error, LadderBuilderDiagnosticCodes.EmptyProgram,
                $"Program '{program.ProgramId}' has no networks; a program needs at least one rung."));
            return diagnostics;
        }

        var networkIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var network in program.Networks)
        {
            if (network is null) continue;
            if (!networkIds.Add(network.Id ?? string.Empty))
                diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Error, LadderBuilderDiagnosticCodes.DuplicateNetworkId,
                    $"Duplicate network id '{network.Id}'.", network.Id));
            ValidateNetwork(network, diagnostics);
        }

        return diagnostics;
    }

    /// <summary>True when <see cref="Validate(LadderProgram)"/> reports no Error.</summary>
    public static bool IsValid(LadderProgram program) => !Validate(program).Any(d => d.Severity == DiagnosticSeverity.Error);

    private static void ValidateNetwork(LadderNetwork network, List<LadderDiagnostic> diagnostics)
    {
        var elements = network.Elements ?? [];
        var connections = network.Connections ?? [];

        // ---- element ids and required properties ------------------------------------------------
        var byId = new Dictionary<string, LadderElement>(StringComparer.Ordinal);
        foreach (var element in elements)
        {
            if (element is null) continue;
            if (string.IsNullOrWhiteSpace(element.Id))
            {
                diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Error, LadderBuilderDiagnosticCodes.MissingRequiredText,
                    $"A {LadderIrSchema.KindOf(element)} has no id.", network.Id));
                continue;
            }
            if (!byId.TryAdd(element.Id, element))
                diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Error, LadderBuilderDiagnosticCodes.DuplicateElementId,
                    $"Duplicate element id '{element.Id}'.", network.Id, element.Id));

            CheckRequiredText(element, network.Id, diagnostics);
        }

        // ---- rails ------------------------------------------------------------------------------
        ValidateRail(elements.OfType<PowerRailLeft>().ToList(), LadderNetwork.LeftRailId, nameof(PowerRailLeft), network, diagnostics);
        ValidateRail(elements.OfType<PowerRailRight>().ToList(), LadderNetwork.RightRailId, nameof(PowerRailRight), network, diagnostics);

        // ---- connections ------------------------------------------------------------------------
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var connection in connections)
        {
            if (connection is null) continue;

            var hasFrom = byId.TryGetValue(connection.FromElementId ?? string.Empty, out var maybeFrom);
            var hasTo = byId.TryGetValue(connection.ToElementId ?? string.Empty, out var maybeTo);
            if (!hasFrom || !hasTo)
            {
                var missing = hasFrom ? connection.ToElementId : connection.FromElementId;
                diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Error, LadderBuilderDiagnosticCodes.ConnectionEndpointMissing,
                    $"Connection '{connection.FromElementId}.{connection.FromPort}' -> '{connection.ToElementId}.{connection.ToPort}' references missing element '{missing}'.", network.Id, missing));
                continue;
            }

            var from = maybeFrom!;
            var to = maybeTo!;

            if (!string.Equals(connection.FromPort, LadderElement.OutPort, StringComparison.Ordinal) ||
                !string.Equals(connection.ToPort, LadderElement.InPort, StringComparison.Ordinal) ||
                !LadderIrSchema.HasOutPort(from) ||
                !LadderIrSchema.HasInPort(to))
            {
                var fromHasOut = LadderIrSchema.HasOutPort(from);
                var toHasIn = LadderIrSchema.HasInPort(to);
                var offending = fromHasOut ? to.Id : from.Id;
                diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Error, LadderBuilderDiagnosticCodes.ConnectionPortNotOwned,
                    $"Connection '{from.Id}.{connection.FromPort}' -> '{to.Id}.{connection.ToPort}' violates the port rules: '{LadderIrSchema.KindOf(from)}' has {(fromHasOut ? "an" : "no")} Out port, '{LadderIrSchema.KindOf(to)}' has {(toHasIn ? "an" : "no")} In port, and the only legal edge is Out -> In.",
                    network.Id, offending));
                continue;
            }

            if (string.Equals(to.Id, LadderNetwork.RightRailId, StringComparison.Ordinal))
                diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Warning, LadderBuilderDiagnosticCodes.RightRailConnected,
                    $"Connection '{from.Id}.{connection.FromPort}' targets the right power rail; the IR never wires '{LadderNetwork.RightRailId}' (the renderer draws it).", network.Id, to.Id));

            var key = $"{from.Id}\u001f{connection.FromPort}\u001f{to.Id}\u001f{connection.ToPort}";
            if (!seen.Add(key))
                diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Error, LadderBuilderDiagnosticCodes.DuplicateConnection,
                    $"Duplicate connection '{from.Id}.{connection.FromPort}' -> '{to.Id}.{connection.ToPort}'.", network.Id, to.Id));
        }

        // ---- power flow: every terminal is fed, no output dangles -------------------------------
        foreach (var element in elements)
        {
            if (element is null) continue;

            if (element is not PowerRailRight && LadderIrSchema.IsTerminal(element) &&
                !connections.Any(c => string.Equals(c.ToElementId, element.Id, StringComparison.Ordinal)))
            {
                diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Error, LadderBuilderDiagnosticCodes.TerminalNotFed,
                    $"Terminal '{element.Id}' ({LadderIrSchema.KindOf(element)}) is not fed by any In connection.", network.Id, element.Id));
            }

            if (LadderIrSchema.HasOutPort(element) &&
                !connections.Any(c => string.Equals(c.FromElementId, element.Id, StringComparison.Ordinal)))
            {
                diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Warning, LadderBuilderDiagnosticCodes.DanglingOutPort,
                    $"Element '{element.Id}' ({LadderIrSchema.KindOf(element)}) has an Out port but feeds nothing.", network.Id, element.Id));
            }
        }
    }

    private static void ValidateRail(
        IReadOnlyList<LadderElement> rails,
        string expectedId,
        string kind,
        LadderNetwork network,
        List<LadderDiagnostic> diagnostics)
    {
        if (rails.Count != 1)
        {
            diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Error, LadderBuilderDiagnosticCodes.RailMissingOrInvalid,
                $"Network '{network.Id}' must contain exactly one {kind}; found {rails.Count}.", network.Id));
            return;
        }

        if (!string.Equals(rails[0].Id, expectedId, StringComparison.Ordinal))
            diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Error, LadderBuilderDiagnosticCodes.RailMissingOrInvalid,
                $"{kind} must use the stable id '{expectedId}' but is '{rails[0].Id}'.", network.Id, rails[0].Id));
    }

    private static void CheckRequiredText(LadderElement element, string networkId, List<LadderDiagnostic> diagnostics)
    {
        void Require(string? value, string property)
        {
            if (string.IsNullOrWhiteSpace(value))
                diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Error, LadderBuilderDiagnosticCodes.MissingRequiredText,
                    $"Element '{element.Id}' ({LadderIrSchema.KindOf(element)}) has no '{property}'.", networkId, element.Id));
        }

        void Operator(string? value, string[] allowed)
        {
            if (value is null || !allowed.Contains(value, StringComparer.Ordinal))
                diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Error, LadderBuilderDiagnosticCodes.UnknownOperator,
                    $"Element '{element.Id}' ({LadderIrSchema.KindOf(element)}) has operator '{value}', which is not one of {string.Join(", ", allowed)}.", networkId, element.Id));
        }

        switch (element)
        {
            case NormallyOpenContact or NormallyClosedContact or PositiveEdgeContact or NegativeEdgeContact
                or OutputCoil or SetCoil or ResetCoil or NegatedCoil:
                Require(element.Variable, "variable");
                break;
            case TimerOn ton:
                Require(ton.Instance, "instance");
                Require(ton.Preset, "preset");
                break;
            case TimerOff tof:
                Require(tof.Instance, "instance");
                Require(tof.Preset, "preset");
                break;
            case TimerPulse tp:
                Require(tp.Instance, "instance");
                Require(tp.Preset, "preset");
                break;
            case CounterUp ctu:
                Require(ctu.Instance, "instance");
                Require(ctu.Preset, "preset");
                break;
            case CounterDown ctd:
                Require(ctd.Instance, "instance");
                Require(ctd.Preset, "preset");
                break;
            case CounterUpDown ctud:
                Require(ctud.Instance, "instance");
                Require(ctud.Preset, "preset");
                break;
            case Compare compare:
                Operator(compare.Operator, Compare.Operators);
                Require(compare.OperandA, "operandA");
                Require(compare.OperandB, "operandB");
                break;
            case Move move:
                Require(move.Source, "source");
                Require(move.Target, "target");
                break;
            case Arithmetic arithmetic:
                Operator(arithmetic.Operator, Arithmetic.Operators);
                Require(arithmetic.OperandA, "operandA");
                Require(arithmetic.OperandB, "operandB");
                Require(arithmetic.Target, "target");
                break;
            case FunctionBlockCall call:
                Require(call.BlockType, "blockType");
                Require(call.Instance, "instance");
                break;
            case VendorInstruction instruction:
                Require(instruction.Vendor, "vendor");
                Require(instruction.InstructionCode, "instructionCode");
                break;
            case RungComment comment:
                Require(comment.Text, "text");
                break;
        }
    }
}
