using System.Globalization;
using System.Text.RegularExpressions;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Models;
using PlcMcp.Engineering.Projects;
using PlcMcp.Engineering.Workers.Siemens;

namespace PlcMcp.Engineering.Backends.Siemens.Smart;

/// <summary>
/// S7-200 SMART memory areas. One enum member per device class the backend can address; the single-letter
/// prefix used in STL/AWL text is produced by <see cref="SmartAddressMap.LetterOf"/>.
/// </summary>
public enum SmartArea
{
    /// <summary>Digital inputs <c>I</c> (bit/byte/word/dword).</summary>
    Input,
    /// <summary>Digital outputs <c>Q</c>.</summary>
    Output,
    /// <summary>Bit memory <c>M</c>.</summary>
    Memory,
    /// <summary>Variable memory <c>V</c> — the general data area of an S7-200 SMART CPU.</summary>
    Variable,
    /// <summary>Timer device <c>T</c> (the device number is both the timer bit and its current value word).</summary>
    Timer,
    /// <summary>Counter device <c>C</c>.</summary>
    Counter,
    /// <summary>Special memory <c>SM</c> (e.g. SM0.0 always ON, SM0.1 first scan).</summary>
    SpecialMemory,
    /// <summary>Analog input word <c>AIW</c>.</summary>
    AnalogInput,
    /// <summary>Analog output word <c>AQW</c>.</summary>
    AnalogOutput
}

/// <summary>
/// One parsed S7-200 SMART operand. <see cref="Text"/> is the canonical written form (<c>I0.0</c>, <c>VW10</c>,
/// <c>VD100</c>, <c>T37</c>, <c>AIW16</c>), i.e. what the emitters put into the STL listing.
/// </summary>
public sealed record SmartOperand(
    SmartArea Area,
    int Offset,
    int Bit,
    int Width,
    string Text,
    bool BitAccess)
{
    /// <summary>True for byte-device bit access such as <c>M0.1</c> — required for BOOL operands.</summary>
    public bool IsBoolOperand => BitAccess && Width == 1;
}

/// <summary>
/// Address parsing/formatting helpers plus the deterministic device allocator used when a project variable has no
/// vendor address hint. Conventions (documented here, not a Siemens document):
/// <list type="bullet">
/// <item>BOOL: <see cref="VariableKind.Input"/> → <c>I</c>, <see cref="VariableKind.Output"/> → <c>Q</c>,
/// everything else → <c>M</c>, allocated bit-sequentially from 0.0 upwards.</item>
/// <item>16-bit values → <c>VW</c> (2-byte aligned), 32-bit/REAL/TIME → <c>VD</c> (4-byte aligned), STRING → <c>VB</c> block.</item>
/// <item>Analog inputs → <c>AIW</c>, analog outputs → <c>AQW</c> (word aligned) for 16-bit I/O variables.</item>
/// <item>TON/TOF/TP instance → <c>T37</c>…<c>T255</c> (the 100 ms time-base range of an S7-200 SMART CPU);
/// CTU/CTD/CTUD instance → <c>C0</c>…<c>C255</c>. Timer/counter presets are expressed in time-base counts.</item>
/// <item>Other function-block instances get a 2-byte block in <c>VB</c> memory.</item>
/// </list>
/// The allocator never reads or writes a device; it only produces text.
/// </summary>
public static class SmartAddressMap
{
    private static readonly Regex AddressPattern = new(
        "^(?<area>AI|AQ|SM|I|Q|M|V|T|C)(?<size>[BWD])?(?<offset>\\d{1,5})(?:\\.(?<bit>[0-7]))?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>First timer device of the 100 ms time-base range (T37–T255) used for TON/TOF allocation.</summary>
    public const int TimerFirstDevice = 37;

    public const int TimerLastDevice = 255;

    public const int CounterLastDevice = 255;

    /// <summary>Always-ON special memory bit — the STL idiom for a condition that is constantly TRUE.</summary>
    public const string AlwaysOnBit = "SM0.0";

    public static string LetterOf(SmartArea area) => area switch
    {
        SmartArea.Input => "I",
        SmartArea.Output => "Q",
        SmartArea.Memory => "M",
        SmartArea.Variable => "V",
        SmartArea.Timer => "T",
        SmartArea.Counter => "C",
        SmartArea.SpecialMemory => "SM",
        SmartArea.AnalogInput => "AI",
        SmartArea.AnalogOutput => "AQ",
        _ => throw new ArgumentOutOfRangeException(nameof(area), area, "Unknown S7-200 SMART area.")
    };

    /// <summary>
    /// Parses <c>I0.0</c>, <c>%I0.0</c> (IEC style hint), <c>IB0</c>, <c>QW0</c>, <c>M0.1</c>, <c>VW10</c>, <c>VD100</c>,
    /// <c>T37</c>, <c>C0</c>, <c>SM0.0</c>, <c>AIW16</c>, <c>AQW0</c>. Case-insensitive; surrounding whitespace and a
    /// leading <c>%</c> are tolerated.
    /// </summary>
    public static bool TryParse(string? text, out SmartOperand operand)
    {
        operand = null!;
        if (string.IsNullOrWhiteSpace(text)) return false;

        var s = text.Trim();
        if (s.StartsWith('%')) s = s[1..];
        s = s.Replace(" ", string.Empty).Replace("\t", string.Empty);

        var match = AddressPattern.Match(s);
        if (!match.Success) return false;

        var areaText = match.Groups["area"].Value.ToUpperInvariant();
        var size = match.Groups["size"].Value.ToUpperInvariant();
        if (!int.TryParse(match.Groups["offset"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var offset))
            return false;

        var bitGroup = match.Groups["bit"];
        var bitAccess = bitGroup.Success;
        var bit = bitAccess ? int.Parse(bitGroup.Value, CultureInfo.InvariantCulture) : 0;

        var area = areaText switch
        {
            "I" => SmartArea.Input,
            "Q" => SmartArea.Output,
            "M" => SmartArea.Memory,
            "V" => SmartArea.Variable,
            "T" => SmartArea.Timer,
            "C" => SmartArea.Counter,
            "SM" => SmartArea.SpecialMemory,
            "AI" => SmartArea.AnalogInput,
            _ => SmartArea.AnalogOutput
        };

        int width;
        switch (area)
        {
            case SmartArea.Timer:
            case SmartArea.Counter:
                // T/C take a plain device number; the device is both the bit and the value word.
                if (size.Length > 0 || bitAccess) return false;
                width = 2;
                break;
            case SmartArea.AnalogInput:
            case SmartArea.AnalogOutput:
                if (bitAccess || (size.Length > 0 && size != "W")) return false;
                width = 2;
                break;
            default:
                if (size.Length > 0)
                {
                    if (bitAccess) return false;
                    width = size switch { "B" => 1, "W" => 2, _ => 4 };
                }
                else
                {
                    // Bare "I0" is read as bit 0 — the S7 convention when no size suffix is given.
                    bitAccess = true;
                    bit = bitAccess ? bit : 0;
                    width = 1;
                }

                break;
        }

        var canonical = Canonical(area, offset, bit, size, bitAccess);
        operand = new SmartOperand(area, offset, bit, width, canonical, bitAccess);
        return true;
    }

    private static string Canonical(SmartArea area, int offset, int bit, string size, bool bitAccess)
    {
        var letter = LetterOf(area);
        return area switch
        {
            SmartArea.Timer or SmartArea.Counter => letter + offset.ToString(CultureInfo.InvariantCulture),
            SmartArea.AnalogInput or SmartArea.AnalogOutput => letter + "W" + offset.ToString(CultureInfo.InvariantCulture),
            _ when bitAccess => $"{letter}{offset.ToString(CultureInfo.InvariantCulture)}.{bit.ToString(CultureInfo.InvariantCulture)}",
            _ => letter + size + offset.ToString(CultureInfo.InvariantCulture)
        };
    }

    /// <summary>
    /// A canonical operand is valid when it parses here AND passes the Wave-0 worker's symbol-address guard
    /// (<see cref="SiemensSmartEngineeringWorker.IsValidSymbolAddress"/>), so backend output cannot drift away from
    /// the addresses the worker and its bridge already accept.
    /// </summary>
    public static bool IsValidVendorAddress(string? address)
        => SiemensSmartEngineeringWorker.IsValidSymbolAddress(address) && TryParse(address, out _);

    /// <summary>Maps an IR/IEC data type onto the S7-200 SMART type name used in the symbol table.</summary>
    public static string ToSmartDataType(string? dataType)
    {
        if (string.IsNullOrWhiteSpace(dataType)) return "BOOL";
        var t = dataType.Trim().ToUpperInvariant();
        return t switch
        {
            "BOOL" or "TON" or "TOF" or "TP" or "CTU" or "CTD" or "CTUD" or "RS" or "SR" or "R_TRIG" or "F_TRIG" => t == "BOOL" ? "BOOL" : t,
            "SINT" or "USINT" or "BYTE" or "INT" or "UINT" or "WORD" => "INT",
            "DINT" or "UDINT" or "DWORD" or "TIME" => "DINT",
            "REAL" or "LREAL" => t == "LREAL" ? "REAL" : t,
            "STRING" or "WSTRING" => "STRING",
            "LINT" or "ULINT" or "LWORD" => "DINT",
            _ => t
        };
    }

    /// <summary>Word width in bytes a variable of <paramref name="dataType"/> occupies in V memory (BOOL → 1).</summary>
    public static int WidthOf(string? dataType) => ToSmartDataType(dataType) switch
    {
        "BOOL" => 1,
        "INT" => 2,
        "DINT" or "REAL" => 4,
        "STRING" => 82,
        _ => 2
    };

    public static bool IsTimerInstance(string? dataType)
        => dataType is not null && dataType.Trim().ToUpperInvariant() is "TON" or "TOF" or "TP";

    public static bool IsCounterInstance(string? dataType)
        => dataType is not null && dataType.Trim().ToUpperInvariant() is "CTU" or "CTD" or "CTUD";
}

/// <summary>Result of allocating one address for one project variable.</summary>
public sealed record SmartAddressAllocation(string Variable, string Address, string DataType, string Note, bool FromHint, bool IsConstant = false);

/// <summary>
/// Deterministic device allocator. Instances are single-use per generation run so allocation order (and therefore the
/// emitted text) is reproducible for the same project.
/// </summary>
public sealed class SmartAddressAllocator
{
    private readonly int _timerTimeBaseMs;
    private readonly int _stringBytesOverride;
    private readonly HashSet<string> _used = new(StringComparer.OrdinalIgnoreCase);

    private int _inputByte;
    private int _inputBit;
    private int _outputByte;
    private int _outputBit;
    private int _memoryByte;
    private int _memoryBit;
    private int _vNext;
    private int _analogInputOffset;
    private int _analogOutputOffset;
    private int _timerDevice = SmartAddressMap.TimerFirstDevice;
    private int _counterDevice;

    public SmartAddressAllocator(int timerTimeBaseMs = 100, int stringBytes = 82)
    {
        _timerTimeBaseMs = timerTimeBaseMs <= 0 ? 100 : timerTimeBaseMs;
        _stringBytesOverride = stringBytes is > 0 and <= 254 ? stringBytes : 82;
    }

    /// <summary>Time base of the allocated timer devices, in milliseconds (PT counts = ceil(ms / base)).</summary>
    public int TimerTimeBaseMs => _timerTimeBaseMs;

    /// <summary>Highest M byte touched by allocation, or -1 when no M memory was used.</summary>
    public int HighestMemoryByte { get; private set; } = -1;

    /// <summary>Allocates (or honours the hint of) one variable. Never throws; problems are reported by the caller via <see cref="Validate"/>.</summary>
    public SmartAddressAllocation Allocate(VariableDefinition variable)
    {
        var smartType = SmartAddressMap.ToSmartDataType(variable.DataType);

        if (variable.Kind == VariableKind.Constant)
        {
            var constantText = variable.InitialValue ?? string.Empty;
            return new SmartAddressAllocation(variable.Name, constantText, smartType, "constant (no device allocated)", FromHint: false, IsConstant: true);
        }

        if (!string.IsNullOrWhiteSpace(variable.Address))
        {
            if (SmartAddressMap.TryParse(variable.Address, out var hinted))
            {
                _used.Add(hinted.Text);
                TrackHighestMemory(hinted.Area, hinted.Offset);
                return new SmartAddressAllocation(variable.Name, hinted.Text, smartType,
                    $"address hint '{variable.Address!.Trim()}' kept", FromHint: true);
            }

            // Unparsable hint: fall through to allocation, the caller raises a warning.
            var fallback = AllocateFresh(variable, smartType);
            return fallback with { Note = fallback.Note + $" (unparsable hint '{variable.Address!.Trim()}' ignored)" };
        }

        return AllocateFresh(variable, smartType);
    }

    private SmartAddressAllocation AllocateFresh(VariableDefinition variable, string smartType)
    {
        if (SmartAddressMap.IsTimerInstance(variable.DataType))
        {
            if (_timerDevice > SmartAddressMap.TimerLastDevice)
                return new SmartAddressAllocation(variable.Name, string.Empty, smartType, "timer device pool exhausted (T37–T255)", FromHint: false);

            var timerText = "T" + _timerDevice++.ToString(CultureInfo.InvariantCulture);
            _used.Add(timerText);
            return new SmartAddressAllocation(variable.Name, timerText, smartType,
                $"allocated TON/TOF device, {_timerTimeBaseMs} ms time base", FromHint: false);
        }

        if (SmartAddressMap.IsCounterInstance(variable.DataType))
        {
            if (_counterDevice > SmartAddressMap.CounterLastDevice)
                return new SmartAddressAllocation(variable.Name, string.Empty, smartType, "counter device pool exhausted (C0–C255)", FromHint: false);

            var counterText = "C" + _counterDevice++.ToString(CultureInfo.InvariantCulture);
            _used.Add(counterText);
            return new SmartAddressAllocation(variable.Name, counterText, smartType, "allocated counter device", FromHint: false);
        }

        if (variable.IsStandardInstanceType)
        {
            // RS/SR/R_TRIG/F_TRIG/… have no device of their own on this CPU: reserve a 2-byte V block.
            var blockStart = NextV(2);
            var blockText = "VB" + blockStart.ToString(CultureInfo.InvariantCulture);
            _used.Add(blockText);
            return new SmartAddressAllocation(variable.Name, blockText, smartType,
                "instance memory reserved in V memory (2 bytes)", FromHint: false);
        }

        switch (smartType)
        {
            case "BOOL":
                {
                    string boolText;
                    SmartArea boolArea;
                    int boolOffset;
                    switch (variable.Kind)
                    {
                        case VariableKind.Input:
                            (boolOffset, boolText) = NextBit("I", ref _inputByte, ref _inputBit);
                            boolArea = SmartArea.Input;
                            break;
                        case VariableKind.Output:
                            (boolOffset, boolText) = NextBit("Q", ref _outputByte, ref _outputBit);
                            boolArea = SmartArea.Output;
                            break;
                        default:
                            (boolOffset, boolText) = NextBit("M", ref _memoryByte, ref _memoryBit);
                            boolArea = SmartArea.Memory;
                            break;
                    }

                    _used.Add(boolText);
                    TrackHighestMemory(boolArea, boolOffset);
                    return new SmartAddressAllocation(variable.Name, boolText, smartType, $"allocated {smartType} bit {variable.Kind}", FromHint: false);
                }
            case "INT":
                {
                    if (variable.Kind == VariableKind.Input)
                    {
                        var text = "AIW" + _analogInputOffset.ToString(CultureInfo.InvariantCulture);
                        _analogInputOffset += 2;
                        _used.Add(text);
                        return new SmartAddressAllocation(variable.Name, text, smartType, "allocated analog input word", FromHint: false);
                    }

                    if (variable.Kind == VariableKind.Output)
                    {
                        var text = "AQW" + _analogOutputOffset.ToString(CultureInfo.InvariantCulture);
                        _analogOutputOffset += 2;
                        _used.Add(text);
                        return new SmartAddressAllocation(variable.Name, text, smartType, "allocated analog output word", FromHint: false);
                    }

                    var wordAddress = NextV(2);
                    var wordText = "VW" + wordAddress.ToString(CultureInfo.InvariantCulture);
                    _used.Add(wordText);
                    return new SmartAddressAllocation(variable.Name, wordText, smartType, "allocated V-memory word", FromHint: false);
                }
            case "DINT":
            case "REAL":
                {
                    var dwordAddress = NextV(4);
                    var dwordText = "VD" + dwordAddress.ToString(CultureInfo.InvariantCulture);
                    _used.Add(dwordText);
                    return new SmartAddressAllocation(variable.Name, dwordText, smartType, "allocated V-memory double word", FromHint: false);
                }
            case "STRING":
                {
                    var stringAddress = NextV(_stringBytesOverride);
                    var stringText = "VB" + stringAddress.ToString(CultureInfo.InvariantCulture);
                    _used.Add(stringText);
                    return new SmartAddressAllocation(variable.Name, stringText, smartType,
                        $"allocated V-memory string block ({_stringBytesOverride} bytes)", FromHint: false);
                }
            default:
                {
                    var fallbackAddress = NextV(2);
                    var fallbackText = "VW" + fallbackAddress.ToString(CultureInfo.InvariantCulture);
                    _used.Add(fallbackText);
                    return new SmartAddressAllocation(variable.Name, fallbackText, smartType,
                        $"unknown data type '{variable.DataType}' mapped to a V-memory word", FromHint: false);
                }
        }
    }

    private static (int ByteOffset, string Text) NextBit(string letter, ref int byteIndex, ref int bitIndex)
    {
        var byteAt = byteIndex;
        var bitAt = bitIndex;
        bitIndex++;
        if (bitIndex > 7)
        {
            bitIndex = 0;
            byteIndex++;
        }

        return (byteAt, $"{letter}{byteAt.ToString(CultureInfo.InvariantCulture)}.{bitAt.ToString(CultureInfo.InvariantCulture)}");
    }

    private int NextV(int width)
    {
        // Keep 2-byte alignment for words and 4-byte alignment for double words.
        if (width >= 4) _vNext = (_vNext + 3) / 4 * 4;
        else if (width == 2) _vNext = (_vNext + 1) / 2 * 2;
        var start = _vNext;
        _vNext += width;
        return start;
    }

    private void TrackHighestMemory(SmartArea area, int offset)
    {
        if (area == SmartArea.Memory)
            HighestMemoryByte = Math.Max(HighestMemoryByte, offset);
    }

    /// <summary>Read-only view of every address text handed out so far (used for duplicate detection).</summary>
    public bool IsUsed(string address) => _used.Contains(address);

    /// <summary>
    /// Producer-side guard: verifies the produced address is one the Wave-0 worker would also accept, and reports a
    /// diagnostic when it is not. Returns a list of diagnostics (empty when everything is consistent).
    /// </summary>
    public IReadOnlyList<LadderDiagnostic> Validate(IReadOnlyList<SmartAddressAllocation> allocations)
    {
        var diagnostics = new List<LadderDiagnostic>();
        var seen = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var allocation in allocations)
        {
            if (allocation.IsConstant) continue;
            if (string.IsNullOrEmpty(allocation.Address)) continue;

            if (!SmartAddressMap.IsValidVendorAddress(allocation.Address))
            {
                diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Error, SmartBackendCodes.InvalidAddress,
                    $"Variable '{allocation.Variable}' produced address '{allocation.Address}', which is not a valid S7-200 SMART operand for this backend.",
                    RequirementId: null));
                continue;
            }

            if (seen.TryGetValue(allocation.Address, out var owner))
            {
                diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Warning, SmartBackendCodes.DuplicateAddress,
                    $"Variables '{owner}' and '{allocation.Variable}' share device '{allocation.Address}'."));
            }
            else
            {
                seen[allocation.Address] = allocation.Variable;
            }
        }

        return diagnostics;
    }
}
