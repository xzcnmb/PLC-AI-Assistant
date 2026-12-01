using PlcMcp.Engineering.Projects;

namespace PlcMcp.Engineering.Ladder.Simulation;

/// <summary>
/// Builds the simulator's name index from the project variable table plus the IR itself.
/// Declared variables are registered first (declaration wins); anything the IR references but the table does not
/// declare is inferred from usage — BOOL for contacts/coils, BOOL/TIME/INT members for timer and counter instances,
/// and a type following the source value for MOVE/arithmetic targets. Compare operands, block presets and Move sources are
/// never inferred: an unknown name there is a modelling error the scan reports as SIM-001/SIM-004.
/// </summary>
internal static class LadderVariableIndexBuilder
{
    public static LadderVariableIndex Build(LadderProgram program, IReadOnlyList<VariableDefinition>? definitions)
    {
        var index = new LadderVariableIndex();

        if (definitions is not null)
        {
            foreach (var definition in definitions)
            {
                if (definition is null || string.IsNullOrWhiteSpace(definition.Name)) continue;
                var blockType = LadderVariableIndex.BlockTypeOf(definition.DataType);
                var isInstance = definition.Kind == VariableKind.Instance || blockType is not null;
                index.Ensure(
                    definition.Name,
                    definition.DataType,
                    isInstance ? VariableKind.Instance : definition.Kind,
                    LadderValue.KindForDataType(definition.DataType),
                    definition.InitialValue);
                // A declared instance exposes its members, but nothing writes them until an element drives it.
                if (isInstance) index.EnsureInstance(definition.Name, blockType, driven: false);
            }
        }

        foreach (var network in program.Networks)
        {
            if (network?.Elements is null) continue;
            foreach (var element in network.Elements)
                if (element is not null) Register(index, element);
        }

        return index;
    }

    private static void Register(LadderVariableIndex index, LadderElement element)
    {
        switch (element)
        {
            case NormallyOpenContact or NormallyClosedContact or PositiveEdgeContact or NegativeEdgeContact:
                index.EnsureBool(element.Variable);
                break;

            case OutputCoil or SetCoil or ResetCoil or NegatedCoil:
                index.EnsureBool(element.Variable);
                index.MarkWritten(element.Variable);
                break;

            // Timer/counter results are read in other rungs through {Instance}.Q/.ET/.QU/.QD/.CV,
            // so the members are outputs of the element even though they are not its "Variable".
            case TimerOn timer:
                index.EnsureInstance(timer.Instance, nameof(TimerOn));
                break;
            case TimerOff timer:
                index.EnsureInstance(timer.Instance, nameof(TimerOff));
                break;
            case TimerPulse timer:
                index.EnsureInstance(timer.Instance, nameof(TimerPulse));
                break;

            case CounterUp counter:
                index.EnsureInstance(counter.Instance, nameof(CounterUp));
                index.EnsureBool(counter.Reset);
                break;
            case CounterDown counter:
                index.EnsureInstance(counter.Instance, nameof(CounterDown));
                index.EnsureBool(counter.Load);
                break;
            case CounterUpDown counter:
                index.EnsureInstance(counter.Instance, nameof(CounterUpDown));
                index.EnsureBool(counter.CountDown);
                index.EnsureBool(counter.Reset);
                index.EnsureBool(counter.Load);
                break;

            case Move move:
                index.EnsureInferred(move.Target, InferKind(index, move.Source));
                index.MarkWritten(move.Target);
                break;

            case Arithmetic arithmetic:
                index.EnsureInferred(arithmetic.Target, InferKind(index, arithmetic.OperandA, arithmetic.OperandB));
                index.MarkWritten(arithmetic.Target);
                break;

            // Compare operands, presets, FunctionBlockCall and VendorInstruction are deliberately not inferred:
            // unknown names there are reported by the scan instead of being silently materialised.
            default:
                break;
        }
    }

    /// <summary>Type for an inferred target: the first known variable among the sources, else the first parsable literal, else INT.</summary>
    private static LadderValueKind InferKind(LadderVariableIndex index, params string?[] operands)
    {
        foreach (var operand in operands)
        {
            var info = index.Find(operand?.Trim());
            if (info is not null && !info.IsInstanceRoot && info.ValueKind != LadderValueKind.Unknown) return info.ValueKind;
        }
        foreach (var operand in operands)
        {
            if (string.IsNullOrWhiteSpace(operand)) continue;
            if (LadderConditionGraph.IsIdentifier(operand.Trim()) && index.Find(operand.Trim()) is null) continue;
            if (LadderValue.TryParse(operand.Trim(), null, out var parsed) && !parsed.IsUnknown) return parsed.Kind;
        }
        return LadderValueKind.Int;
    }
}
