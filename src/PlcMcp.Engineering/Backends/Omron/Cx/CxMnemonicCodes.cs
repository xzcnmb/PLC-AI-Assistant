namespace PlcMcp.Engineering.Backends.Omron.Cx;

/// <summary>
/// Stable diagnostic codes of the CX-Programmer mnemonic backend (<c>CX-MN-NNN</c>).
/// One segment per backend, as required by <see cref="PlcMcp.Engineering.Backends.ILadderEngineeringBackend"/>.
/// Codes are part of the contract: never renumber, only append.
/// </summary>
public static class CxMnemonicCodes
{
    // ---- Address model -------------------------------------------------------------------
    /// <summary>Empty / whitespace address text where an address was required.</summary>
    public const string EmptyAddress = "CX-MN-001";
    /// <summary>Unknown memory-area prefix (supported: CIO, W, H, A, D, E&lt;bank&gt;_&lt;word&gt;, T, C).</summary>
    public const string UnknownArea = "CX-MN-002";
    /// <summary>Recognised area but malformed body (non-digits, too many separators).</summary>
    public const string MalformedAddress = "CX-MN-003";
    /// <summary>Word/number above the documented ceiling of the area (CS/CJ extent; not CPU-specific).</summary>
    public const string NumberOutOfRange = "CX-MN-004";
    /// <summary>Bit index outside 00–15.</summary>
    public const string BitOutOfRange = "CX-MN-005";
    /// <summary>Bit index used on a word-only area (D, E).</summary>
    public const string BitNotAllowed = "CX-MN-006";
    /// <summary>Bit index used on a timer/counter number (T, C).</summary>
    public const string TimerCounterNoBit = "CX-MN-007";
    /// <summary>EM bank outside the documented range 0–12.</summary>
    public const string EmBankOutOfRange = "CX-MN-008";
    /// <summary>EM address written without a bank (<c>E100</c> instead of <c>E0_100</c>).</summary>
    public const string EmBankRequired = "CX-MN-009";

    // ---- Symbol table --------------------------------------------------------------------
    /// <summary>Variable referenced by the program but absent from the project variable table (auto-declared BOOL).</summary>
    public const string UndeclaredVariable = "CX-MN-101";
    /// <summary>Variable had no address hint and was auto-allocated.</summary>
    public const string AutoAllocated = "CX-MN-102";
    /// <summary>Declared address hint could not be parsed; the variable was auto-allocated instead.</summary>
    public const string InvalidDeclaredAddress = "CX-MN-103";
    /// <summary>Operand references a variable that has no symbol-table entry.</summary>
    public const string UnresolvedVariable = "CX-MN-104";
    /// <summary>Two variables claim the same explicit address.</summary>
    public const string DuplicateAddress = "CX-MN-105";
    /// <summary>Symbol name is not <c>[A-Za-z_][A-Za-z0-9_]*</c>; kept in the CSV only, never emitted into mnemonic text.</summary>
    public const string SymbolNameCharacters = "CX-MN-106";

    /// <summary>A parsed address does not fit the operand it is used in (for example a timer instance in a word area).</summary>
    public const string WrongArea = "CX-MN-107";

    // ---- IR coverage ---------------------------------------------------------------------
    /// <summary><c>TimerOff</c> (IEC TOF) has no single CS/CJ mnemonic; it is built from TIM plus auxiliary logic.</summary>
    public const string TimerOffNotRepresentable = "CX-MN-110";
    /// <summary><c>TimerPulse</c> (IEC TP) has no single CS/CJ mnemonic.</summary>
    public const string TimerPulseNotRepresentable = "CX-MN-111";
    /// <summary><c>CounterDown</c> (IEC CTD) has no faithful CS/CJ mnemonic.</summary>
    public const string CounterDownNotRepresentable = "CX-MN-112";
    /// <summary><c>CounterUpDown</c> (IEC CTUD) has no faithful CS/CJ mnemonic.</summary>
    public const string CounterUpDownNotRepresentable = "CX-MN-113";
    /// <summary><c>Compare</c> used as a contact needs the symbol-comparison contact syntax this emitter does not verify.</summary>
    public const string CompareNotRepresentable = "CX-MN-114";
    /// <summary><c>Arithmetic</c> needs a BCD-vs-binary instruction choice the IR does not state.</summary>
    public const string ArithmeticNotRepresentable = "CX-MN-115";
    /// <summary><c>FunctionBlockCall</c> needs CX-Programmer FB instance syntax; not emitted.</summary>
    public const string FunctionBlockNotRepresentable = "CX-MN-116";
    /// <summary>Edge contact (<c>|P|</c>/<c>|N|</c>) differentiation cannot be expressed by plain LD/AND/OR operands.</summary>
    public const string EdgeContactNotRepresentable = "CX-MN-117";
    /// <summary>A NOT over a composite condition cannot be emitted (no block-inversion instruction is modelled).</summary>
    public const string BlockNotRepresentable = "CX-MN-118";
    /// <summary>Rung has no condition at all; set option <c>Cx.AlwaysOnAddress</c> to emit an always-ON flag.</summary>
    public const string UnconditionalRung = "CX-MN-119";

    // ---- Vendor instructions -------------------------------------------------------------
    /// <summary><c>VendorInstruction</c> code is not in this emitter's Omron passthrough table.</summary>
    public const string UnsupportedInstructionCode = "CX-MN-120";
    /// <summary><c>VendorInstruction</c> is tagged for another vendor (Siemens/Mitsubishi/CODESYS/Inovance).</summary>
    public const string VendorMismatch = "CX-MN-121";
    /// <summary>Operand of a vendor instruction is neither an address nor an accepted constant.</summary>
    public const string InvalidInstructionOperand = "CX-MN-122";

    // ---- Timer / counter presets ---------------------------------------------------------
    /// <summary>Preset is neither a TIME literal (<c>T#3s</c>) nor an integer.</summary>
    public const string PresetNotANumber = "CX-MN-123";
    /// <summary>Preset exceeds the representable range (#9999 BCD, &amp;65535 binary).</summary>
    public const string PresetOutOfRange = "CX-MN-124";
    /// <summary>Preset was rounded up to the 0.1 s timer resolution.</summary>
    public const string PresetRounded = "CX-MN-125";
    /// <summary>Preset is a variable; this emitter only accepts constants for TIM/CNT.</summary>
    public const string VariablePresetUnsupported = "CX-MN-126";

    // ---- Pipeline ------------------------------------------------------------------------
    /// <summary>Rung contributed no mnemonic because it has no terminal element.</summary>
    public const string RungWithoutTerminal = "CX-MN-127";
    /// <summary>Program has no networks to emit.</summary>
    public const string NoNetworks = "CX-MN-128";
    /// <summary>The structural re-read of the produced text failed.</summary>
    public const string FormatCheckFailed = "CX-MN-130";
    /// <summary><c>EngineeringTarget.VendorId</c> does not match <c>omron-cx-programmer</c>.</summary>
    public const string TargetMismatch = "CX-MN-131";
    /// <summary>Import of CX-Programmer project/export files is not implemented.</summary>
    public const string ImportUnsupported = "CX-MN-141";
    /// <summary>Vendor compile is unavailable on this machine.</summary>
    public const string BuildUnavailable = "CX-MN-142";

    /// <summary>Every code this backend can emit, in numeric order.</summary>
    public static readonly IReadOnlyList<string> All =
    [
        EmptyAddress, UnknownArea, MalformedAddress, NumberOutOfRange, BitOutOfRange, BitNotAllowed,
        TimerCounterNoBit, EmBankOutOfRange, EmBankRequired,
        UndeclaredVariable, AutoAllocated, InvalidDeclaredAddress, UnresolvedVariable, DuplicateAddress,
        SymbolNameCharacters, WrongArea,
        TimerOffNotRepresentable, TimerPulseNotRepresentable, CounterDownNotRepresentable,
        CounterUpDownNotRepresentable, CompareNotRepresentable, ArithmeticNotRepresentable,
        FunctionBlockNotRepresentable, EdgeContactNotRepresentable, BlockNotRepresentable, UnconditionalRung,
        UnsupportedInstructionCode, VendorMismatch, InvalidInstructionOperand,
        PresetNotANumber, PresetOutOfRange, PresetRounded, VariablePresetUnsupported,
        RungWithoutTerminal, NoNetworks, FormatCheckFailed, TargetMismatch, ImportUnsupported, BuildUnavailable
    ];
}
