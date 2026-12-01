using PlcMcp.Engineering.Models;

namespace PlcMcp.Engineering.Ladder.Simulation;

/// <summary>
/// Collects the diagnostics of one scan. Identical findings (same code, network, element and message) are reported once,
/// so a fault inside a per-scan loop never floods the result; distinct elements are still reported separately.
/// </summary>
internal sealed class LadderDiagnosticSink
{
    private readonly List<LadderDiagnostic> _items = [];
    private readonly HashSet<string> _seen = new(StringComparer.Ordinal);

    public IReadOnlyList<LadderDiagnostic> Items => _items;

    public void Error(string code, string message, string? networkId = null, string? elementId = null)
        => Add(DiagnosticSeverity.Error, code, message, networkId, elementId);

    public void Warning(string code, string message, string? networkId = null, string? elementId = null)
        => Add(DiagnosticSeverity.Warning, code, message, networkId, elementId);

    private void Add(DiagnosticSeverity severity, string code, string message, string? networkId, string? elementId)
    {
        if (!_seen.Add($"{code}|{networkId}|{elementId}|{message}")) return;
        _items.Add(new LadderDiagnostic(severity, code, message, networkId, elementId));
    }
}
