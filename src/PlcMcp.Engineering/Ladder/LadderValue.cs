using System.Globalization;
using System.Text.RegularExpressions;

namespace PlcMcp.Engineering.Ladder;

public enum LadderValueKind { Unknown, Bool, Int, Real, Time, Text }

/// <summary>
/// A typed scalar used by the simulator, scenario steps, literal operands and text generators.
/// <see cref="Parse(string, string?)"/> converts text ("true", "1", "1.5", "T#2s") against an IEC data type name.
/// </summary>
public readonly record struct LadderValue
{
    public LadderValueKind Kind { get; }
    public bool BoolValue { get; }
    public long IntValue { get; }
    public double RealValue { get; }
    public TimeSpan TimeValue { get; }
    public string? TextValue { get; }

    private LadderValue(LadderValueKind kind, bool b = false, long i = 0, double r = 0, TimeSpan t = default, string? s = null)
    {
        Kind = kind; BoolValue = b; IntValue = i; RealValue = r; TimeValue = t; TextValue = s;
    }

    public static LadderValue Unknown => default;
    public static LadderValue Of(bool value) => new(LadderValueKind.Bool, b: value);
    public static LadderValue Of(long value) => new(LadderValueKind.Int, i: value);
    public static LadderValue Of(double value) => new(LadderValueKind.Real, r: value);
    public static LadderValue Of(TimeSpan value) => new(LadderValueKind.Time, t: value);
    public static LadderValue Of(string value) => new(LadderValueKind.Text, s: value);

    public bool IsUnknown => Kind == LadderValueKind.Unknown;

    public bool IsTruthy() => Kind switch
    {
        LadderValueKind.Bool => BoolValue,
        LadderValueKind.Int => IntValue != 0,
        LadderValueKind.Real => Math.Abs(RealValue) > double.Epsilon,
        LadderValueKind.Time => TimeValue != TimeSpan.Zero,
        LadderValueKind.Text => !string.IsNullOrEmpty(TextValue),
        _ => false
    };

    public long AsInt() => Kind switch
    {
        LadderValueKind.Bool => BoolValue ? 1 : 0,
        LadderValueKind.Int => IntValue,
        LadderValueKind.Real => (long)Math.Round(RealValue),
        LadderValueKind.Time => (long)TimeValue.TotalMilliseconds,
        _ => 0
    };

    public double AsReal() => Kind switch
    {
        LadderValueKind.Bool => BoolValue ? 1 : 0,
        LadderValueKind.Int => IntValue,
        LadderValueKind.Real => RealValue,
        LadderValueKind.Time => TimeValue.TotalMilliseconds,
        _ => 0
    };

    public TimeSpan AsTime() => Kind switch
    {
        LadderValueKind.Time => TimeValue,
        LadderValueKind.Int => TimeSpan.FromMilliseconds(IntValue),
        LadderValueKind.Real => TimeSpan.FromMilliseconds(RealValue),
        LadderValueKind.Bool => BoolValue ? TimeSpan.FromMilliseconds(1) : TimeSpan.Zero,
        _ => TimeSpan.Zero
    };

    /// <summary>Canonical text: "true"/"false", invariant number, "T#1.5s", or raw text.</summary>
    public string ToText() => Kind switch
    {
        LadderValueKind.Bool => BoolValue ? "true" : "false",
        LadderValueKind.Int => IntValue.ToString(CultureInfo.InvariantCulture),
        LadderValueKind.Real => RealValue.ToString("R", CultureInfo.InvariantCulture),
        LadderValueKind.Time => FormatTime(TimeValue),
        LadderValueKind.Text => TextValue ?? string.Empty,
        _ => string.Empty
    };

    /// <summary>IEC-style time text with the largest whole unit: <c>T#90m</c>, <c>T#3s</c>, <c>T#1.5s</c>, <c>T#250ms</c>, <c>T#0ms</c>.</summary>
    public static string FormatTime(TimeSpan t)
    {
        if (t == TimeSpan.Zero) return "T#0ms";
        var ms = t.TotalMilliseconds;
        if (ms % 86_400_000 == 0) return $"T#{ms / 86_400_000:0.###}d";
        if (ms % 3_600_000 == 0) return $"T#{ms / 3_600_000:0.###}h";
        if (ms % 60_000 == 0) return $"T#{ms / 60_000:0.###}m";
        if (ms % 1_000 == 0) return $"T#{ms / 1_000:0.###}s";
        return $"T#{ms.ToString("0.###", CultureInfo.InvariantCulture)}ms";
    }

    /// <summary>Maps an IEC 61131-3 data type name to a <see cref="LadderValueKind"/>. Unknown names yield <see cref="LadderValueKind.Unknown"/> (callers may then infer from the text).</summary>
    public static LadderValueKind KindForDataType(string? dataType)
    {
        if (string.IsNullOrWhiteSpace(dataType)) return LadderValueKind.Unknown;
        switch (dataType.Trim().ToUpperInvariant())
        {
            case "BOOL": return LadderValueKind.Bool;
            case "SINT": case "INT": case "DINT": case "LINT":
            case "USINT": case "UINT": case "UDINT": case "ULINT":
            case "BYTE": case "WORD": case "DWORD": case "LWORD": return LadderValueKind.Int;
            case "REAL": case "LREAL": return LadderValueKind.Real;
            case "TIME": case "LTIME": return LadderValueKind.Time;
            case "STRING": case "WSTRING": return LadderValueKind.Text;
            default: return LadderValueKind.Unknown;
        }
    }

    public static LadderValue Parse(string? text, string? dataType)
        => TryParse(text, dataType, out var value) ? value : throw new FormatException($"Cannot parse '{text}' as '{dataType ?? "auto"}'.");

    /// <summary>
    /// Parses text against a data type. When the data type is unknown, the text is inferred:
    /// true/false → Bool, integer → Int, real → Real, TIME literal → Time, otherwise Text. Null/empty yields <see cref="Unknown"/>.
    /// </summary>
    public static bool TryParse(string? text, string? dataType, out LadderValue value)
    {
        value = Unknown;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var s = text.Trim();
        if (s.Length >= 2 && s[0] == '\'' && s[^1] == '\'') s = s[1..^1];

        var kind = KindForDataType(dataType);
        switch (kind)
        {
            case LadderValueKind.Bool:
                if (s.Equals("true", StringComparison.OrdinalIgnoreCase) || s == "1") { value = Of(true); return true; }
                if (s.Equals("false", StringComparison.OrdinalIgnoreCase) || s == "0") { value = Of(false); return true; }
                return false;
            case LadderValueKind.Int:
                if (long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l)) { value = Of(l); return true; }
                if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var dl)) { value = Of((long)Math.Round(dl)); return true; }
                return false;
            case LadderValueKind.Real:
                if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) { value = Of(d); return true; }
                return false;
            case LadderValueKind.Time:
                if (TryParseTime(s, out var t)) { value = Of(t); return true; }
                return false;
            case LadderValueKind.Text:
                value = Of(s); return true;
        }

        // Infer.
        if (s.Equals("true", StringComparison.OrdinalIgnoreCase)) { value = Of(true); return true; }
        if (s.Equals("false", StringComparison.OrdinalIgnoreCase)) { value = Of(false); return true; }
        if (long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var li)) { value = Of(li); return true; }
        if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var dr)) { value = Of(dr); return true; }
        if (TryParseTime(s, out var tv)) { value = Of(tv); return true; }
        value = Of(s);
        return true;
    }

    private static readonly Regex TimeToken = new(@"(\d+(?:\.\d+)?)\s*(ms|d|h|m|s)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex TimePrefix = new(@"^(?:T#|TIME#|LT#|LTIME#)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Parses an IEC TIME literal: optional <c>T#</c>/<c>TIME#</c> prefix, then one or more <c>number+unit</c> tokens (d, h, m, s, ms); a bare number means milliseconds.</summary>
    public static bool TryParseTime(string? text, out TimeSpan value)
    {
        value = TimeSpan.Zero;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var s = text.Trim();
        var hadPrefix = TimePrefix.IsMatch(s);
        s = TimePrefix.Replace(s, string.Empty);
        if (s.Length == 0) return false;

        if (!hadPrefix && long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var bareMs))
        {
            value = TimeSpan.FromMilliseconds(bareMs);
            return true;
        }

        double totalMs = 0;
        var consumed = 0;
        foreach (Match m in TimeToken.Matches(s))
        {
            if (m.Index != consumed) return false; // gap → not a pure token sequence
            var amount = double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            var unit = m.Groups[2].Value.ToLowerInvariant();
            totalMs += unit switch
            {
                "d" => amount * 86_400_000,
                "h" => amount * 3_600_000,
                "m" => amount * 60_000,
                "s" => amount * 1_000,
                _ => amount
            };
            consumed = m.Index + m.Length;
        }
        if (consumed != s.Length || totalMs < 0) return false;
        value = TimeSpan.FromMilliseconds(totalMs);
        return true;
    }
}
