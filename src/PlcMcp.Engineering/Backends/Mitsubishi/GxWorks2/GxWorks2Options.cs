using PlcMcp.Engineering.Backends;
using PlcMcp.Engineering.Ladder;

namespace PlcMcp.Engineering.Backends.Mitsubishi.GxWorks2;

/// <summary>
/// Options of the GX Works2 CSV backend. Defaults are the dialect this backend emits and validates; nothing here was
/// confirmed against a real GX Works2 installation (see <see cref="GxWorks2Csv"/> and the backend class remarks).
/// <para>
/// Keys read from <see cref="EngineeringTarget.Options"/> (unknown keys are ignored, invalid values fall back to the
/// default and raise <c>BD-GXW2-012</c>):
/// <c>GxWorks2.DeviceCommentFile</c>, <c>GxWorks2.InstructionFile</c>, <c>GxWorks2.Delimiter</c> (one character),
/// <c>GxWorks2.IncludeHeaderRow</c> (bool), <c>GxWorks2.IncludeCommentColumn</c> (bool), <c>GxWorks2.FirstStep</c>
/// (int ≥ 0), <c>GxWorks2.TimerBaseMs</c> (int &gt; 0), <c>GxWorks2.AlwaysOnRelay</c> (device token).
/// </para>
/// </summary>
public sealed record GxWorks2Options
{
    public const string DeviceCommentFileKey = "GxWorks2.DeviceCommentFile";
    public const string InstructionFileKey = "GxWorks2.InstructionFile";
    public const string DelimiterKey = "GxWorks2.Delimiter";
    public const string IncludeHeaderRowKey = "GxWorks2.IncludeHeaderRow";
    public const string IncludeCommentColumnKey = "GxWorks2.IncludeCommentColumn";
    public const string FirstStepKey = "GxWorks2.FirstStep";
    public const string TimerBaseMsKey = "GxWorks2.TimerBaseMs";
    public const string AlwaysOnRelayKey = "GxWorks2.AlwaysOnRelay";

    public const string DefaultDeviceCommentFileName = "GXW2_DeviceComment.csv";
    public const string DefaultInstructionFileName = "GXW2_InstructionList.csv";

    /// <summary>Relative path (inside the output directory) of the device comment CSV.</summary>
    public string DeviceCommentFileName { get; init; } = DefaultDeviceCommentFileName;

    /// <summary>Relative path (inside the output directory) of the instruction list CSV.</summary>
    public string InstructionFileName { get; init; } = DefaultInstructionFileName;

    public char Delimiter { get; init; } = GxWorks2Csv.DefaultDelimiter;

    public bool IncludeHeaderRow { get; init; } = true;

    /// <summary>When false the <c>Comment</c> column is omitted from the instruction list (3 columns instead of 4).</summary>
    public bool IncludeCommentColumn { get; init; } = true;

    /// <summary>Step number of the first instruction row. Values are sequential logical row indices, NOT the step
    /// allocation GX Works2 performs on import (basic instructions take 1 step, applied instructions differ).</summary>
    public int FirstStep { get; init; }

    /// <summary>
    /// Timer resolution used to convert IR TIME presets into <c>K</c> setpoints. 100 ms matches the FX default range
    /// (T0–T199). Real ranges are CPU-family dependent and NOT verified here.
    /// </summary>
    public int TimerBaseMilliseconds { get; init; } = 100;

    /// <summary>Always-ON relay used to express a constant-TRUE condition. <c>M8000</c> on FX, <c>SM400</c> on Q/L.</summary>
    public string AlwaysOnRelay { get; init; } = "M8000";

    /// <summary>Column names of the device comment CSV.</summary>
    public static IReadOnlyList<string> DeviceCommentHeader { get; } = ["Device", "Comment"];

    /// <summary>Column names of the instruction list CSV without the optional comment column.</summary>
    public static IReadOnlyList<string> InstructionHeader { get; } = ["Step", "Instruction", "Operands"];

    /// <summary>Column names actually written (the comment column is a PLCmcp sidecar field, not a vendor field).</summary>
    public IReadOnlyList<string> InstructionColumns
        => IncludeCommentColumn ? ["Step", "Instruction", "Operands", "Comment"] : InstructionHeader;

    public int InstructionColumnCount => InstructionColumns.Count;

    public static GxWorks2Options FromTarget(EngineeringTarget? target)
        => FromTarget(target, new List<LadderDiagnostic>());

    /// <summary>Reads the documented keys from <paramref name="target"/>; every rejected value is reported on <paramref name="diagnostics"/>.</summary>
    public static GxWorks2Options FromTarget(EngineeringTarget? target, ICollection<LadderDiagnostic> diagnostics)
    {
        ArgumentNullException.ThrowIfNull(diagnostics);
        var options = new GxWorks2Options();
        var bag = target?.Options;
        if (bag is null || bag.Count == 0) return options;

        if (TryGet(bag, DeviceCommentFileKey, out var commentFile))
            options = options with { DeviceCommentFileName = SafeFileName(commentFile, DefaultDeviceCommentFileName, DeviceCommentFileKey, diagnostics) };
        if (TryGet(bag, InstructionFileKey, out var instructionFile))
            options = options with { InstructionFileName = SafeFileName(instructionFile, DefaultInstructionFileName, InstructionFileKey, diagnostics) };
        if (TryGet(bag, DelimiterKey, out var delimiter))
        {
            var text = delimiter.Replace("\\t", "\t");
            if (text.Length == 1 && text[0] != '"' && text[0] != '\r' && text[0] != '\n')
                options = options with { Delimiter = text[0] };
            else
                diagnostics.Add(GxWorks2Diagnostics.Warning(GxWorks2Diagnostics.InvalidOption,
                    $"Option '{DelimiterKey}' = '{delimiter}' is not a single delimiter character; using ','."));
        }
        if (TryGet(bag, IncludeHeaderRowKey, out var header))
            options = options with { IncludeHeaderRow = ParseBool(header, true, IncludeHeaderRowKey, diagnostics) };
        if (TryGet(bag, IncludeCommentColumnKey, out var commentColumn))
            options = options with { IncludeCommentColumn = ParseBool(commentColumn, true, IncludeCommentColumnKey, diagnostics) };
        if (TryGet(bag, FirstStepKey, out var firstStep))
            options = options with { FirstStep = ParseInt(firstStep, 0, 0, FirstStepKey, diagnostics) };
        if (TryGet(bag, TimerBaseMsKey, out var timerBase))
            options = options with { TimerBaseMilliseconds = ParseInt(timerBase, 100, 1, TimerBaseMsKey, diagnostics) };
        if (TryGet(bag, AlwaysOnRelayKey, out var relay) && !string.IsNullOrWhiteSpace(relay))
            options = options with { AlwaysOnRelay = relay.Trim() };

        return options;
    }

    private static bool TryGet(IReadOnlyDictionary<string, string> bag, string key, out string value)
    {
        foreach (var pair in bag)
        {
            if (!string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase)) continue;
            value = pair.Value ?? string.Empty;
            return true;
        }
        value = string.Empty;
        return false;
    }

    private static bool ParseBool(string text, bool fallback, string key, ICollection<LadderDiagnostic> diagnostics)
    {
        if (bool.TryParse(text?.Trim(), out var parsed)) return parsed;
        diagnostics.Add(GxWorks2Diagnostics.Warning(GxWorks2Diagnostics.InvalidOption,
            $"Option '{key}' = '{text}' is not a boolean; using '{fallback}'."));
        return fallback;
    }

    private static int ParseInt(string text, int fallback, int minimum, string key, ICollection<LadderDiagnostic> diagnostics)
    {
        if (int.TryParse(text?.Trim(), out var parsed) && parsed >= minimum) return parsed;
        diagnostics.Add(GxWorks2Diagnostics.Warning(GxWorks2Diagnostics.InvalidOption,
            $"Option '{key}' = '{text}' is not an integer >= {minimum}; using {fallback}."));
        return fallback;
    }

    private static string SafeFileName(string candidate, string fallback, string key, ICollection<LadderDiagnostic> diagnostics)
    {
        var trimmed = candidate?.Trim() ?? string.Empty;
        var invalid = trimmed.Length == 0
                      || Path.IsPathRooted(trimmed)
                      || trimmed.Contains("..", StringComparison.Ordinal)
                      || trimmed.IndexOfAny([':', '*', '?', '"', '<', '>', '|']) >= 0;
        if (!invalid) return trimmed.Replace('\\', '/');
        diagnostics.Add(GxWorks2Diagnostics.Warning(GxWorks2Diagnostics.InvalidOption,
            $"Option '{key}' = '{candidate}' is not a relative file name inside the output directory; using '{fallback}'."));
        return fallback;
    }
}
