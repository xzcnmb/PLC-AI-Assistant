using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Projects;

namespace PlcMcp.Engineering.Tests.Ladder;

/// <summary>
/// Deterministic <see cref="ILadderSimulator"/> stub for scenario-runner tests. The level-1 simulation engine (W04) is not merged yet,
/// so scenario tests must not depend on it: this stub only implements the interface contract.
/// <list type="bullet">
/// <item>Values start from <c>initialValues</c>; only names listed in <c>inputs</c> accept writes (everything else, including composite names such as <c>T1.Q</c>, is read-only).</item>
/// <item>Each <see cref="StepScan"/> increments <see cref="ScanCount"/> by one, copies each <c>mirror</c> source BOOL into its target, and (when configured) writes the scan count into <c>scanCounterVariable</c>.</item>
/// <item><see cref="Reset"/> restores the initial values and clears the scan count, like the real engine.</item>
/// <item>No ladder logic is evaluated: only the plumbing the runner depends on.</item>
/// </list>
/// </summary>
internal sealed class StubLadderSimulator : ILadderSimulator
{
    private readonly Dictionary<string, LadderValue> _initialValues;
    private readonly Dictionary<string, LadderValue> _values;
    private readonly List<(string Target, string Source)> _mirror;
    private readonly List<string> _inputs = [];
    private readonly List<string> _outputs = [];
    private readonly string? _scanCounterVariable;
    private int _scanCount;

    public StubLadderSimulator(
        IReadOnlyDictionary<string, LadderValue> initialValues,
        IEnumerable<string>? inputs = null,
        IReadOnlyDictionary<string, string>? mirror = null,
        string? scanCounterVariable = null,
        int scanCycleMs = 10)
    {
        ArgumentNullException.ThrowIfNull(initialValues);

        var seed = new Dictionary<string, LadderValue>(initialValues, StringComparer.Ordinal);
        if (scanCounterVariable is not null && !seed.ContainsKey(scanCounterVariable))
            seed[scanCounterVariable] = LadderValue.Of(0L);

        _initialValues = new Dictionary<string, LadderValue>(seed, StringComparer.Ordinal);
        _values = new Dictionary<string, LadderValue>(seed, StringComparer.Ordinal);
        _scanCounterVariable = scanCounterVariable;
        ScanCycleMs = scanCycleMs;

        _mirror = mirror is null ? [] : mirror.Select(kv => (kv.Key, kv.Value)).ToList();
        if (inputs is not null) _inputs.AddRange(inputs);
        if (mirror is not null) _outputs.AddRange(mirror.Keys);

        Program = new LadderProgram("STUB", "Stub program (no elements)", []);
    }

    public LadderProgram Program { get; }

    public int ScanCycleMs { get; }

    public int ScanCount => _scanCount;

    public IReadOnlyList<string> Inputs => _inputs;

    public IReadOnlyList<string> Outputs => _outputs;

    public bool TrySetInput(string variable, string valueText)
    {
        if (!_inputs.Contains(variable, StringComparer.Ordinal)) return false;
        if (!LadderValue.TryParse(valueText, null, out var value)) return false;
        _values[variable] = value;
        return true;
    }

    public bool TrySetInput(string variable, LadderValue value)
    {
        if (string.IsNullOrEmpty(variable) || value.IsUnknown) return false;
        if (!_inputs.Contains(variable, StringComparer.Ordinal)) return false;
        _values[variable] = value;
        return true;
    }

    public LadderValue Read(string variable)
        => variable is not null && _values.TryGetValue(variable, out var value) ? value : LadderValue.Unknown;

    public IReadOnlyDictionary<string, LadderValue> Snapshot()
        => new Dictionary<string, LadderValue>(_values, StringComparer.Ordinal);

    public LadderScanResult StepScan()
    {
        _scanCount++;

        foreach (var (target, source) in _mirror)
        {
            var sourceValue = _values.TryGetValue(source, out var sv) && sv.IsTruthy();
            _values[target] = LadderValue.Of(sourceValue);
        }

        if (_scanCounterVariable is not null)
            _values[_scanCounterVariable] = LadderValue.Of((long)_scanCount);

        return new LadderScanResult(_scanCount, ScanCycleMs, []);
    }

    public void Reset()
    {
        _values.Clear();
        foreach (var (name, value) in _initialValues) _values[name] = value;
        _scanCount = 0;
    }
}
