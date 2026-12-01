using PlcMcp.Engineering.Projects;

namespace PlcMcp.Engineering.Ladder.Simulation;

/// <summary>
/// One scalar name known to the simulator. <see cref="ValueKind"/> drives coercion on every read and write;
/// <see cref="DataType"/> is kept for text parsing of initial values and scenario input.
/// </summary>
internal sealed record LadderSimulatedVariable(
    string Name,
    string DataType,
    VariableKind Kind,
    LadderValueKind ValueKind,
    string? InitialValue)
{
    /// <summary>True for a function-block instance root such as <c>T1</c>; it has no scalar value, read <c>T1.Q</c> instead.</summary>
    public bool IsInstanceRoot => Kind == VariableKind.Instance;

    /// <summary>True for a composite member such as <c>T1.Q</c>.</summary>
    public bool IsInstanceMember => Name.IndexOf('.', StringComparison.Ordinal) >= 0;
}

/// <summary>
/// Name index of a simulation: declared project variables first, then names inferred from IR usage.
/// A declared entry always wins over an inferred one, so a project type is never overwritten by inference.
/// The index also records which names any element writes, which is what separates inputs from outputs.
/// </summary>
internal sealed class LadderVariableIndex
{
    private readonly Dictionary<string, LadderSimulatedVariable> _byName = new(StringComparer.Ordinal);
    private readonly List<LadderSimulatedVariable> _ordered = [];
    private readonly HashSet<string> _written = new(StringComparer.Ordinal);
    private readonly List<string> _writeOrder = [];

    /// <summary>Every name in declaration-then-inference order.</summary>
    public IReadOnlyList<LadderSimulatedVariable> Ordered => _ordered;

    /// <summary>Names written by any element, in first-write order (coils, Move/Arithmetic targets, instance members).</summary>
    public IReadOnlyList<string> WriteOrder => _writeOrder;

    public bool Contains(string name) => _byName.ContainsKey(name);

    public LadderSimulatedVariable? Find(string? name)
        => !string.IsNullOrWhiteSpace(name) && _byName.TryGetValue(name, out var found) ? found : null;

    /// <summary>Adds a name when it is absent. Returns false when the name already existed or is blank.</summary>
    public bool Ensure(string? name, string dataType, VariableKind kind, LadderValueKind valueKind, string? initialValue = null)
    {
        if (string.IsNullOrWhiteSpace(name) || _byName.ContainsKey(name)) return false;
        var variable = new LadderSimulatedVariable(name, dataType, kind, valueKind, initialValue);
        _byName[name] = variable;
        _ordered.Add(variable);
        return true;
    }

    /// <summary>Infers a BOOL tag (contacts and coils).</summary>
    public void EnsureBool(string? name) => Ensure(name, "BOOL", VariableKind.Internal, LadderValueKind.Bool);

    /// <summary>Infers a writable target whose type follows the values it will receive.</summary>
    public void EnsureInferred(string? name, LadderValueKind kind)
    {
        if (kind == LadderValueKind.Unknown) kind = LadderValueKind.Int;
        Ensure(name, LadderValueOperations.DataTypeFor(kind), VariableKind.Internal, kind);
    }

    /// <summary>
    /// Registers a function-block instance root plus the members the IR schema exposes for its block type
    /// (<see cref="LadderIrSchema.InstanceMembers"/> is the single source of truth).
    /// </summary>
    public void EnsureInstance(string? instance, string? blockType, bool driven = true)
    {
        if (string.IsNullOrWhiteSpace(instance)) return;
        Ensure(instance, blockType ?? "FB", VariableKind.Instance, LadderValueKind.Unknown);
        if (string.IsNullOrWhiteSpace(blockType) || !LadderIrSchema.InstanceMembers.TryGetValue(blockType, out var members)) return;
        foreach (var member in members)
        {
            var name = $"{instance}.{member}";
            // Members are ordinary scalars (Output kind): only the instance root itself has no value.
            Ensure(name, MemberDataType(member), VariableKind.Output, MemberKind(member));
            if (driven) MarkWritten(name);
        }
    }

    /// <summary>Records that an element assigns <paramref name="name"/>.</summary>
    public void MarkWritten(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return;
        if (_written.Add(name)) _writeOrder.Add(name);
    }

    public bool IsWritten(string name) => _written.Contains(name);

    public static LadderValueKind MemberKind(string member) => member switch
    {
        "Q" or "QU" or "QD" => LadderValueKind.Bool,
        "ET" => LadderValueKind.Time,
        "CV" => LadderValueKind.Int,
        _ => LadderValueKind.Unknown
    };

    public static string MemberDataType(string member) => member switch
    {
        "Q" or "QU" or "QD" => "BOOL",
        "ET" => "TIME",
        "CV" => "INT",
        _ => "INT"
    };

    /// <summary>Maps an IEC function-block data type name (<c>TON</c>, <c>CTU</c>, …) to the IR element kind that owns the same members.</summary>
    public static string? BlockTypeOf(string? dataType) => string.IsNullOrWhiteSpace(dataType)
        ? null
        : dataType.Trim().ToUpperInvariant() switch
        {
            "TON" => nameof(TimerOn),
            "TOF" => nameof(TimerOff),
            "TP" => nameof(TimerPulse),
            "CTU" => nameof(CounterUp),
            "CTD" => nameof(CounterDown),
            "CTUD" => nameof(CounterUpDown),
            _ => null
        };
}
