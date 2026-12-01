using System.Globalization;
using PlcMcp.Engineering.Projects;

namespace PlcMcp.Engineering.Backends.Mitsubishi.GxWorks3;

/// <summary>
/// MELSEC device letters modelled by the GX Works3 backend. Only the classification this backend actually needs is
/// modelled: bit vs word, decimal vs hexadecimal numbering, writable vs read-only.
/// <para>
/// Honest scope: the LETTERS are MELSEC device letters, but this type makes NO claim about the usable RANGE of a
/// specific CPU/module. Windows come from <see cref="GxWorks3BackendOptions"/> and must be confirmed against the real
/// GX Works3 "CPU parameter → Device" allocation before an output is used. Nothing here was validated against a
/// running GX Works3 installation (none available on the generating machine).
/// </para>
/// </summary>
public enum GxWorks3DeviceClass
{
    /// <summary>Input bit (hexadecimal numbering). Modelled as read-only.</summary>
    X,
    /// <summary>Output bit (hexadecimal numbering).</summary>
    Y,
    /// <summary>Internal relay bit (decimal numbering).</summary>
    M,
    /// <summary>Latch relay bit (decimal numbering).</summary>
    L,
    /// <summary>Link relay bit (hexadecimal numbering).</summary>
    B,
    /// <summary>Step/sequence bit device (decimal numbering).</summary>
    S,
    /// <summary>Timer: contact/coil bit plus a current-value word of the same number.</summary>
    T,
    /// <summary>Step device letter ST (decimal numbering), modelled as a bit device.</summary>
    ST,
    /// <summary>Counter: contact/coil bit plus a current-value word of the same number.</summary>
    C,
    /// <summary>Data register word (decimal numbering).</summary>
    D,
    /// <summary>Link register word (hexadecimal numbering).</summary>
    W,
    /// <summary>File register word (decimal numbering).</summary>
    R,
    /// <summary>Extended file register / ZR word (decimal numbering).</summary>
    ZR,
    /// <summary>Index register word (decimal numbering).</summary>
    Z,
    /// <summary>Special relay bit (decimal numbering). Modelled as read-only.</summary>
    SM,
    /// <summary>Special register word (decimal numbering). Modelled as read-only.</summary>
    SD
}

/// <summary>Static classification of one device letter. See <see cref="GxWorks3DeviceClass"/> for the honest scope note.</summary>
public sealed record GxWorks3DeviceInfo(
    GxWorks3DeviceClass Class,
    string Letter,
    bool IsBitDevice,
    bool HasWordValue,
    bool IsHexadecimalNumbering,
    bool IsWritable,
    string Note);

/// <summary>Device letters understood by this backend, longest letter first so <see cref="TryParseLetter"/> is unambiguous.</summary>
public static class GxWorks3DeviceCatalog
{
    public static readonly IReadOnlyList<GxWorks3DeviceInfo> All =
    [
        new(GxWorks3DeviceClass.X, "X", true, false, true, false, "Input bit; modelled as read-only (driven by the input module)."),
        new(GxWorks3DeviceClass.Y, "Y", true, false, true, true, "Output bit."),
        new(GxWorks3DeviceClass.M, "M", true, false, false, true, "Internal relay bit."),
        new(GxWorks3DeviceClass.L, "L", true, false, false, true, "Latch relay bit."),
        new(GxWorks3DeviceClass.B, "B", true, false, true, true, "Link relay bit."),
        new(GxWorks3DeviceClass.S, "S", true, false, false, true, "Step/sequence bit device."),
        new(GxWorks3DeviceClass.T, "T", true, true, false, true, "Timer contact/coil bit + current-value word (same number)."),
        new(GxWorks3DeviceClass.ST, "ST", true, false, false, true, "Step device letter ST, modelled as a bit device."),
        new(GxWorks3DeviceClass.C, "C", true, true, false, true, "Counter contact/coil bit + current-value word (same number)."),
        new(GxWorks3DeviceClass.D, "D", false, true, false, true, "Data register word."),
        new(GxWorks3DeviceClass.W, "W", false, true, true, true, "Link register word."),
        new(GxWorks3DeviceClass.R, "R", false, true, false, true, "File register word."),
        new(GxWorks3DeviceClass.ZR, "ZR", false, true, false, true, "ZR word."),
        new(GxWorks3DeviceClass.Z, "Z", false, true, false, true, "Index register word."),
        new(GxWorks3DeviceClass.SM, "SM", true, false, false, false, "Special relay bit; modelled as read-only."),
        new(GxWorks3DeviceClass.SD, "SD", false, true, false, false, "Special register word; modelled as read-only.")
    ];

    private static readonly Dictionary<GxWorks3DeviceClass, GxWorks3DeviceInfo> ByClass =
        All.ToDictionary(i => i.Class);

    private static readonly List<GxWorks3DeviceInfo> LongestLetterFirst =
        All.OrderByDescending(i => i.Letter.Length).ThenBy(i => i.Letter, StringComparer.Ordinal).ToList();

    public static GxWorks3DeviceInfo Get(GxWorks3DeviceClass deviceClass)
        => ByClass.TryGetValue(deviceClass, out var info) ? info : throw new ArgumentOutOfRangeException(nameof(deviceClass), deviceClass, "Unknown MELSEC device class.");

    /// <summary>Splits a device text into letter + number part. The letter match is case-sensitive (MELSEC letters are upper case).</summary>
    public static bool TryParseLetter(string? deviceText, out GxWorks3DeviceInfo info, out string numberPart)
    {
        info = null!;
        numberPart = string.Empty;
        if (string.IsNullOrWhiteSpace(deviceText)) return false;
        var text = deviceText.Trim();
        foreach (var candidate in LongestLetterFirst)
        {
            if (!text.StartsWith(candidate.Letter, StringComparison.Ordinal)) continue;
            info = candidate;
            numberPart = text[candidate.Letter.Length..].Trim();
            return numberPart.Length > 0;
        }
        return false;
    }
}

/// <summary>
/// One MELSEC device reference (letter + number). Values are immutable and compare by class+number, so a binding can be
/// used as a dictionary key and duplicate detection is a plain equality test.
/// </summary>
public readonly record struct GxWorks3Device
{
    public GxWorks3Device(GxWorks3DeviceClass deviceClass, int number)
    {
        DeviceClass = deviceClass;
        Number = number;
    }

    public GxWorks3DeviceClass DeviceClass { get; }

    /// <summary>Device number in the class' own numbering base (already decoded: <c>X10</c> hexadecimal → 16).</summary>
    public int Number { get; }

    public GxWorks3DeviceInfo Info => GxWorks3DeviceCatalog.Get(DeviceClass);

    /// <summary>True when the device can be used as a contact / coil operand.</summary>
    public bool IsBitDevice => Info.IsBitDevice;

    /// <summary>True when the device has a word value (data registers, timer/counter current value).</summary>
    public bool HasWordValue => Info.HasWordValue;

    public bool IsWritable => Info.IsWritable;

    /// <summary>Textual form used in the generated instruction list, e.g. <c>X0</c>, <c>XF</c>, <c>D100</c>, <c>ZR512</c>.</summary>
    public string Text => Info.Letter + FormatNumber(Number, Info.IsHexadecimalNumbering);

    /// <summary>Same device class, number shifted by <paramref name="delta"/> (used by multi-word variables).</summary>
    public GxWorks3Device Offset(int delta) => new(DeviceClass, checked(Number + delta));

    public static bool TryParse(string? text, out GxWorks3Device device) => TryParse(text, out device, out _);

    /// <summary>Strict parse: unknown letters, empty numbers and digits outside the numbering base are rejected with a reason.</summary>
    public static bool TryParse(string? text, out GxWorks3Device device, out string? error)
    {
        device = default;
        error = null;
        if (!GxWorks3DeviceCatalog.TryParseLetter(text, out var info, out var numberPart))
        {
            error = $"'{text}' is not a MELSEC device reference (unknown device letter or empty number).";
            return false;
        }
        var numberText = numberPart.Replace(",", string.Empty);
        int number;
        if (info.IsHexadecimalNumbering)
        {
            if (!int.TryParse(numberText, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out number))
            {
                error = $"'{text}' has a non-hexadecimal device number for device class {info.Letter}.";
                return false;
            }
        }
        else if (!int.TryParse(numberText, NumberStyles.None, CultureInfo.InvariantCulture, out number))
        {
            error = $"'{text}' has a non-decimal device number for device class {info.Letter}.";
            return false;
        }
        device = new GxWorks3Device(info.Class, number);
        return true;
    }

    public static GxWorks3Device Parse(string text)
        => TryParse(text, out var device, out var error) ? device : throw new FormatException(error);

    /// <summary>Renders a device number in the class' numbering base (hexadecimal upper case for X/Y/B/W).</summary>
    public static string FormatNumber(int number, bool hexadecimal)
        => hexadecimal ? number.ToString("X", CultureInfo.InvariantCulture) : number.ToString(CultureInfo.InvariantCulture);

    public override string ToString() => Text;
}

/// <summary>
/// Inclusive allocation window of one device class. The window is caller-declared (defaults in
/// <see cref="GxWorks3BackendOptions"/>); it is NOT read from a GX Works3 CPU parameter file.
/// </summary>
public sealed record GxWorks3DeviceWindow(GxWorks3DeviceClass DeviceClass, int First, int Last)
{
    public int Capacity => Last - First + 1;

    public bool Contains(int number) => number >= First && number <= Last;

    public bool Fits(int number, int length) => number >= First && number + Math.Max(1, length) - 1 <= Last;

    public static GxWorks3DeviceWindow FromStart(string startText, int points)
    {
        if (!GxWorks3Device.TryParse(startText, out var start, out var error))
            throw new ArgumentException(error ?? $"Invalid device start '{startText}'.", nameof(startText));
        if (points <= 0) throw new ArgumentOutOfRangeException(nameof(points), points, "Point count must be positive.");
        return new GxWorks3DeviceWindow(start.DeviceClass, start.Number, start.Number + points - 1);
    }
}

/// <summary>
/// Data-type → device-shape knowledge used by <see cref="GxWorks3DeviceAllocator"/>. Sizes are the word counts of the
/// offline model, not a CPU memory-layout statement.
/// </summary>
public static class GxWorks3TypeMap
{
    /// <summary>Word count a variable of <paramref name="dataType"/> occupies; 0 means "not modelled".</summary>
    public static int WordLengthOf(string? dataType) => (dataType ?? string.Empty).Trim().ToUpperInvariant() switch
    {
        "BOOL" => 1,
        "SINT" or "USINT" or "BYTE" or "WORD" or "INT" or "UINT" => 1,
        "DINT" or "UDINT" or "DWORD" or "REAL" => 2,
        "TIME" or "LTIME" => 2,
        _ => 0
    };

    public static bool IsBool(string? dataType) => string.Equals((dataType ?? string.Empty).Trim(), "BOOL", StringComparison.OrdinalIgnoreCase);

    /// <summary>Timer instance types that the backend maps onto a <see cref="GxWorks3DeviceClass.T"/> device.</summary>
    public static bool IsTimerInstanceType(string? dataType) => (dataType ?? string.Empty).Trim().ToUpperInvariant() switch
    {
        "TON" or "TOF" or "TP" => true,
        _ => false
    };

    /// <summary>Counter instance types that the backend maps onto a <see cref="GxWorks3DeviceClass.C"/> device.</summary>
    public static bool IsCounterInstanceType(string? dataType) => (dataType ?? string.Empty).Trim().ToUpperInvariant() switch
    {
        "CTU" or "CTD" or "CTUD" => true,
        _ => false
    };

    /// <summary>Member names that a timer instance exposes as composite variables (<c>T1.Q</c>, <c>T1.ET</c>).</summary>
    public static bool IsTimerMember(string member) => member is "Q" or "ET";

    /// <summary>Member names that a counter instance exposes as composite variables (<c>C1.Q</c>, <c>C1.CV</c>).</summary>
    public static bool IsCounterMember(string member) => member is "Q" or "CV";

    /// <summary>Members this offline backend cannot express with a single MELSEC device reference (CTUD QU/QD).</summary>
    public static bool IsUnmappedMember(string member) => member is "QU" or "QD";
}
