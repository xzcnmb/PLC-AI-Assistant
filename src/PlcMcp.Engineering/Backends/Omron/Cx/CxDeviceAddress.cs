using System.Globalization;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Models;

namespace PlcMcp.Engineering.Backends.Omron.Cx;

/// <summary>
/// Memory areas of the Omron CS/CJ/CP device model that a CX-Programmer mnemonic operand can name.
/// This is the <em>address model only</em>; it makes no claim about which CPU supports which area size.
/// </summary>
public enum CxMemoryArea
{
    /// <summary>Core I/O relay area (<c>CIO</c>; bit-addressable, usually written bare as <c>0.00</c>).</summary>
    Cio,
    /// <summary>Work/internal relay area (<c>W</c>; bit-addressable).</summary>
    WorkRelay,
    /// <summary>Holding relay area (<c>H</c>; bit-addressable, retentive).</summary>
    HoldingRelay,
    /// <summary>Auxiliary relay area (<c>A</c>; bit-addressable, system flags).</summary>
    AuxiliaryRelay,
    /// <summary>Data memory (<c>D</c>; word only).</summary>
    DataMemory,
    /// <summary>Extended data memory (<c>E&lt;bank&gt;_&lt;word&gt;</c>; word only).</summary>
    ExtendedMemory,
    /// <summary>Timer area (<c>T</c>; one TC number per timer, no bit index).</summary>
    Timer,
    /// <summary>Counter area (<c>C</c>; one TC number per counter, no bit index).</summary>
    Counter
}

/// <summary>How <see cref="CxDeviceAddress.ToText"/> renders a CIO address.</summary>
public enum CxAddressStyle
{
    /// <summary>CIO is written bare (<c>0.00</c>, <c>100.01</c>) as in the CX-Programmer program list. Default.</summary>
    BareCio,
    /// <summary>CIO is written with its prefix (<c>CIO 0.00</c>), which the entry dialogs also accept.</summary>
    Prefixed
}

/// <summary>
/// Extent of each area and the prefix used to write it. The ceilings are the documented CS/CJ area extents;
/// they are deliberately NOT per-CPU limits (a CP1 has less CIO than a CJ2, and only CX-Programmer/PLC can tell).
/// </summary>
public static class CxMemoryAreas
{
    /// <summary>Highest CIO word accepted by the parser (CS/CJ extent).</summary>
    public const int MaxCioWord = 6143;
    /// <summary>Highest W word accepted by the parser.</summary>
    public const int MaxWorkWord = 511;
    /// <summary>Highest H word accepted by the parser.</summary>
    public const int MaxHoldingWord = 511;
    /// <summary>Highest A word accepted by the parser.</summary>
    public const int MaxAuxWord = 959;
    /// <summary>Highest D word accepted by the parser.</summary>
    public const int MaxDmWord = 32767;
    /// <summary>Highest EM word per bank accepted by the parser.</summary>
    public const int MaxEmWord = 32767;
    /// <summary>Highest EM bank accepted by the parser (the real maximum depends on the CPU model).</summary>
    public const int MaxEmBank = 12;
    /// <summary>Highest timer number accepted by the parser.</summary>
    public const int MaxTimerNumber = 4095;
    /// <summary>Highest counter number accepted by the parser.</summary>
    public const int MaxCounterNumber = 4095;
    /// <summary>Highest bit index inside a word.</summary>
    public const int MaxBit = 15;

    public static string PrefixOf(CxMemoryArea area) => area switch
    {
        CxMemoryArea.Cio => "CIO",
        CxMemoryArea.WorkRelay => "W",
        CxMemoryArea.HoldingRelay => "H",
        CxMemoryArea.AuxiliaryRelay => "A",
        CxMemoryArea.DataMemory => "D",
        CxMemoryArea.ExtendedMemory => "E",
        CxMemoryArea.Timer => "T",
        CxMemoryArea.Counter => "C",
        _ => "?"
    };

    /// <summary>D and E are word-only areas: a bit index there is a modelling error, not a formatting one.</summary>
    public static bool IsWordOnly(CxMemoryArea area) => area is CxMemoryArea.DataMemory or CxMemoryArea.ExtendedMemory;

    /// <summary>Timer/counter areas are numbered by TC number; they carry no bit index.</summary>
    public static bool IsTimerOrCounter(CxMemoryArea area) => area is CxMemoryArea.Timer or CxMemoryArea.Counter;

    public static int MaxNumber(CxMemoryArea area) => area switch
    {
        CxMemoryArea.Cio => MaxCioWord,
        CxMemoryArea.WorkRelay => MaxWorkWord,
        CxMemoryArea.HoldingRelay => MaxHoldingWord,
        CxMemoryArea.AuxiliaryRelay => MaxAuxWord,
        CxMemoryArea.DataMemory => MaxDmWord,
        CxMemoryArea.ExtendedMemory => MaxEmWord,
        CxMemoryArea.Timer => MaxTimerNumber,
        CxMemoryArea.Counter => MaxCounterNumber,
        _ => 0
    };
}

/// <summary>
/// One parsed CS/CJ device address: area + word (or TC number) + optional bit + optional EM bank.
/// <see cref="Number"/> is the word for bit/word areas and the TC number for <see cref="CxMemoryArea.Timer"/> /
/// <see cref="CxMemoryArea.Counter"/>.
/// </summary>
public sealed record CxDeviceAddress(CxMemoryArea Area, int Number, int? Bit = null, int? Bank = null)
{
    public bool IsBit => Bit.HasValue;

    /// <summary>Rendered address, for example <c>0.00</c>, <c>W10.03</c>, <c>A200.11</c>, <c>D100</c>, <c>E0_100</c>, <c>T0000</c>.</summary>
    public string ToText(CxAddressStyle style = CxAddressStyle.BareCio)
    {
        var joined = Bit is { } bit
            ? string.Create(CultureInfo.InvariantCulture, $"{Number}.{bit:D2}")
            : Number.ToString(CultureInfo.InvariantCulture);

        return Area switch
        {
            CxMemoryArea.Cio => style == CxAddressStyle.Prefixed ? "CIO " + joined : joined,
            CxMemoryArea.WorkRelay => "W" + joined,
            CxMemoryArea.HoldingRelay => "H" + joined,
            CxMemoryArea.AuxiliaryRelay => "A" + joined,
            CxMemoryArea.DataMemory => "D" + joined,
            CxMemoryArea.ExtendedMemory => string.Create(CultureInfo.InvariantCulture, $"E{Bank ?? 0}_{Number}"),
            CxMemoryArea.Timer => "T" + Number.ToString("0000", CultureInfo.InvariantCulture),
            CxMemoryArea.Counter => "C" + Number.ToString("0000", CultureInfo.InvariantCulture),
            _ => joined
        };
    }

    /// <summary>
    /// Operand form used by the <c>TIM</c>/<c>TIMX</c>/<c>CNT</c>/<c>CNTX</c> instructions, which take the TC
    /// <em>number</em> without the area letter (<c>TIM 0000 #30</c>). Non-TC addresses fall back to <see cref="ToText"/>.
    /// </summary>
    public string ToTcOperandText()
        => CxMemoryAreas.IsTimerOrCounter(Area)
            ? Number.ToString("0000", CultureInfo.InvariantCulture)
            : ToText();

    public override string ToString() => ToText(CxAddressStyle.Prefixed);

    /// <summary>
    /// Parses <c>0</c>, <c>0.00</c>, <c>CIO 0.00</c>, <c>CIO0</c>, <c>W10.3</c>, <c>h0.5</c>, <c>A200.11</c>, <c>D100</c>,
    /// <c>E0_100</c>, <c>T10</c>, <c>C20</c>. Case-insensitive; whitespace around the prefix is ignored.
    /// On failure a <c>CX-MN-00x</c> error diagnostic names the exact problem.
    /// </summary>
    public static bool TryParse(string? text, out CxDeviceAddress address, out LadderDiagnostic? diagnostic)
    {
        address = null!;
        diagnostic = null;

        var raw = (text ?? string.Empty).Trim();
        if (raw.Length == 0)
        {
            diagnostic = Error(CxMnemonicCodes.EmptyAddress, "Address text is empty.");
            return false;
        }

        // Extended memory is the only area with a bank: E<bank>_<word>.
        if (raw[0] is 'E' or 'e')
        {
            var rest = raw[1..].Trim();
            if (rest.Contains('_'))
            {
                var parts = rest.Split('_');
                if (parts.Length != 2)
                {
                    diagnostic = Error(CxMnemonicCodes.MalformedAddress, $"'{raw}' has more than one '_' bank separator.");
                    return false;
                }
                // A bit index is a modelling error on the word-only EM area, so report it as such, not as a syntax error.
                if (parts[1].Contains('.'))
                {
                    diagnostic = Error(CxMnemonicCodes.BitNotAllowed,
                        $"'{raw}': the E area is word-only and takes no bit index.");
                    return false;
                }
                if (!TryDigits(parts[0], out var bank) || !TryDigits(parts[1], out var word))
                {
                    diagnostic = Error(CxMnemonicCodes.MalformedAddress, $"'{raw}' must be E<bank>_<word> with decimal digits only.");
                    return false;
                }
                if (bank > CxMemoryAreas.MaxEmBank)
                {
                    diagnostic = Error(CxMnemonicCodes.EmBankOutOfRange, $"EM bank {bank} in '{raw}' is outside 0–{CxMemoryAreas.MaxEmBank}.");
                    return false;
                }
                if (word > CxMemoryAreas.MaxEmWord)
                {
                    diagnostic = Error(CxMnemonicCodes.NumberOutOfRange, $"EM word {word} in '{raw}' is outside 0–{CxMemoryAreas.MaxEmWord}.");
                    return false;
                }
                address = new CxDeviceAddress(CxMemoryArea.ExtendedMemory, word, null, bank);
                return true;
            }
            if (LooksNumeric(rest))
            {
                diagnostic = Error(CxMnemonicCodes.EmBankRequired, $"'{raw}' is missing its EM bank; write E0_{rest.TrimStart('.')} (E<bank>_<word>).");
                return false;
            }
            diagnostic = Error(CxMnemonicCodes.MalformedAddress, $"'{raw}' is not a valid extended-memory address.");
            return false;
        }

        CxMemoryArea area;
        string body;
        if (char.IsDigit(raw[0]))
        {
            area = CxMemoryArea.Cio;   // bare word/bit is CIO, as the CX-Programmer program list writes it
            body = raw;
        }
        else if (raw.Length >= 3 && raw.StartsWith("CIO", StringComparison.OrdinalIgnoreCase))
        {
            area = CxMemoryArea.Cio;
            body = raw[3..].Trim();
        }
        else
        {
            var prefix = char.ToUpperInvariant(raw[0]);
            CxMemoryArea? mapped = prefix switch
            {
                'W' => CxMemoryArea.WorkRelay,
                'H' => CxMemoryArea.HoldingRelay,
                'A' => CxMemoryArea.AuxiliaryRelay,
                'D' => CxMemoryArea.DataMemory,
                'T' => CxMemoryArea.Timer,
                'C' => CxMemoryArea.Counter,
                _ => null
            };
            if (mapped is null)
            {
                diagnostic = Error(CxMnemonicCodes.UnknownArea,
                    $"'{raw}' does not start with a supported memory area (CIO, W, H, A, D, E<bank>_<word>, T, C).");
                return false;
            }
            area = mapped.Value;
            body = raw[1..].Trim();
        }

        if (!TryParseWordAndBit(body, out var number, out var bitText, out var bodyError))
        {
            diagnostic = bodyError == BodyError.TooManyDots
                ? Error(CxMnemonicCodes.MalformedAddress, $"'{raw}' has more than one '.' separator.")
                : Error(CxMnemonicCodes.MalformedAddress, $"'{raw}' must be <word> or <word>.<bit> with decimal digits only.");
            return false;
        }

        int? bit = null;
        if (bitText is not null)
        {
            if (!int.TryParse(bitText, NumberStyles.None, CultureInfo.InvariantCulture, out var b))
            {
                diagnostic = Error(CxMnemonicCodes.MalformedAddress, $"Bit index of '{raw}' is not a decimal number.");
                return false;
            }
            if (CxMemoryAreas.IsWordOnly(area))
            {
                diagnostic = Error(CxMnemonicCodes.BitNotAllowed,
                    $"'{raw}': the {CxMemoryAreas.PrefixOf(area)} area is word-only and takes no bit index.");
                return false;
            }
            if (CxMemoryAreas.IsTimerOrCounter(area))
            {
                diagnostic = Error(CxMnemonicCodes.TimerCounterNoBit,
                    $"'{raw}': timer/counter numbers take no bit index (use the TC number, e.g. {(area == CxMemoryArea.Timer ? "T10" : "C20")}).");
                return false;
            }
            if (b > CxMemoryAreas.MaxBit)
            {
                diagnostic = Error(CxMnemonicCodes.BitOutOfRange, $"Bit {b} in '{raw}' is outside 00–{CxMemoryAreas.MaxBit}.");
                return false;
            }
            bit = b;
        }

        var max = CxMemoryAreas.MaxNumber(area);
        if (number > max)
        {
            diagnostic = Error(CxMnemonicCodes.NumberOutOfRange,
                $"{CxMemoryAreas.PrefixOf(area)} {number} in '{raw}' is outside 0–{max}.");
            return false;
        }

        address = new CxDeviceAddress(area, number, bit);
        return true;
    }

    private enum BodyError { None, NotNumeric, TooManyDots }

    private static bool TryParseWordAndBit(string body, out int number, out string? bitText, out BodyError error)
    {
        number = 0;
        bitText = null;
        error = BodyError.None;
        if (body.Length == 0)
        {
            error = BodyError.NotNumeric;
            return false;
        }

        var dot = body.IndexOf('.');
        string wordText;
        if (dot < 0)
        {
            wordText = body;
        }
        else
        {
            if (body.IndexOf('.', dot + 1) >= 0)
            {
                error = BodyError.TooManyDots;
                return false;
            }
            wordText = body[..dot];
            bitText = body[(dot + 1)..];
            if (bitText.Length == 0)
            {
                error = BodyError.NotNumeric;
                return false;
            }
        }

        if (!TryDigits(wordText, out number))
        {
            error = BodyError.NotNumeric;
            return false;
        }
        return true;
    }

    private static bool TryDigits(string text, out int value)
        => int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value) && text.Length > 0 && text.All(char.IsAsciiDigit);

    /// <summary>True when the text (optionally <c>word.bit</c>) is numeric, used to give the EM bank its own diagnostic.</summary>
    private static bool LooksNumeric(string text)
    {
        if (text.Length == 0) return false;
        foreach (var ch in text)
            if (!char.IsAsciiDigit(ch) && ch != '.') return false;
        return true;
    }

    private static LadderDiagnostic Error(string code, string message)
        => new(DiagnosticSeverity.Error, code, message);
}
