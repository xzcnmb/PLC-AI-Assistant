using PlcMcp.Engineering.Ladder;

namespace PlcMcp.Engineering.Generators.Devices;

/// <summary>
/// Small deterministic builder for exactly one <see cref="LadderNetwork"/>.
/// Element ids are derived from a caller-supplied key, so the same archetype template always yields the same ids.
/// The builder only creates elements and Out → In edges; correctness of the resulting graph is verified by
/// <see cref="LadderNetworkStructureCheck"/> after generation.
/// </summary>
internal sealed class DeviceNetworkDraft
{
    private readonly string _idPrefix;
    private readonly IReadOnlyList<string> _requirementIds;
    private readonly List<LadderElement> _wiredElements = [];
    private readonly List<LadderConnection> _connections = [];
    private readonly HashSet<string> _usedIds = new(StringComparer.Ordinal);
    private readonly PowerRailLeft _leftRail = PowerRailLeft.Create();

    public DeviceNetworkDraft(string idPrefix, IReadOnlyList<string> requirementIds)
    {
        _idPrefix = idPrefix;
        _requirementIds = requirementIds;
        _usedIds.Add(_leftRail.Id);
    }

    /// <summary>The left power rail of this rung; every rung starts here.</summary>
    public LadderElement LeftRail => _leftRail;

    // ---- Element factories (In → Out conducting) -------------------------------------------

    public NormallyOpenContact No(string key, string variable, string? comment = null)
        => Register(new NormallyOpenContact { Id = NextId(key), Variable = variable, Comment = comment, SourceRequirementIds = _requirementIds });

    public NormallyClosedContact Nc(string key, string variable, string? comment = null)
        => Register(new NormallyClosedContact { Id = NextId(key), Variable = variable, Comment = comment, SourceRequirementIds = _requirementIds });

    public Compare Compare(string key, string op, string operandA, string operandB, string? comment = null)
        => Register(new Compare
        {
            Id = NextId(key),
            Operator = op,
            OperandA = operandA,
            OperandB = operandB,
            Comment = comment,
            SourceRequirementIds = _requirementIds
        });

    // ---- Element factories (In only terminals) ---------------------------------------------

    public OutputCoil Coil(string key, string variable, string? comment = null)
        => Register(new OutputCoil { Id = NextId(key), Variable = variable, Comment = comment, SourceRequirementIds = _requirementIds });

    public SetCoil Set(string key, string variable, string? comment = null)
        => Register(new SetCoil { Id = NextId(key), Variable = variable, Comment = comment, SourceRequirementIds = _requirementIds });

    public ResetCoil Reset(string key, string variable, string? comment = null)
        => Register(new ResetCoil { Id = NextId(key), Variable = variable, Comment = comment, SourceRequirementIds = _requirementIds });

    public TimerOn Ton(string key, string instance, string preset, string? comment = null)
        => Register(new TimerOn { Id = NextId(key), Instance = instance, Preset = preset, Comment = comment, SourceRequirementIds = _requirementIds });

    /// <summary>Free-text rung note; unconnected by definition.</summary>
    public RungComment Note(string key, string text)
        => Register(new RungComment { Id = NextId(key), Text = text, SourceRequirementIds = _requirementIds });

    // ---- Wiring ------------------------------------------------------------------------------

    /// <summary>Fan-out (parallel branch): one Out feeding several Ins.</summary>
    public void Feed(LadderElement from, params LadderElement[] targets)
    {
        foreach (var target in targets)
            _connections.Add(new LadderConnection(from.Id, LadderElement.OutPort, target.Id, LadderElement.InPort));
    }

    /// <summary>Series chain: <c>chain[0].Out → chain[1].In</c>, <c>chain[1].Out → chain[2].In</c>, …</summary>
    public void Series(params LadderElement[] chain)
    {
        for (var i = 1; i < chain.Length; i++)
            _connections.Add(new LadderConnection(chain[i - 1].Id, LadderElement.OutPort, chain[i].Id, LadderElement.InPort));
    }

    // ---- Build -------------------------------------------------------------------------------

    public LadderNetwork Build(string networkId, string title, string? comment = null)
    {
        var elements = new List<LadderElement>(_wiredElements.Count + 2) { _leftRail };
        elements.AddRange(_wiredElements);
        elements.Add(PowerRailRight.Create());
        return new LadderNetwork(networkId, title, comment, elements, _connections.ToArray(), _requirementIds);
    }

    private T Register<T>(T element) where T : LadderElement
    {
        _wiredElements.Add(element);
        return element;
    }

    private string NextId(string key)
    {
        var safe = SanitizeKey(key);
        var candidate = $"{_idPrefix}_{safe}";
        var suffix = 2;
        while (!_usedIds.Add(candidate))
            candidate = $"{_idPrefix}_{safe}_{suffix++}";
        return candidate;
    }

    private static string SanitizeKey(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return "E";
        var buffer = new System.Text.StringBuilder(key.Length);
        foreach (var ch in key.Trim())
            buffer.Append(char.IsLetterOrDigit(ch) || ch == '_' ? ch : '_');
        return buffer.ToString();
    }
}
