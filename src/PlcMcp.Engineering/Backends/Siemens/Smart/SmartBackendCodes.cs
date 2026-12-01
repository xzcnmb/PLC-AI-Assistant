namespace PlcMcp.Engineering.Backends.Siemens.Smart;

/// <summary>
/// Stable diagnostic codes of the S7-200 SMART engineering backend. Convention from
/// <see cref="PlcMcp.Engineering.Ladder.LadderDiagnostic"/>: <c>BD-&lt;VENDOR&gt;-NNN</c>, one segment per vendor.
/// Codes are append-only — never renumber a published code.
/// </summary>
public static class SmartBackendCodes
{
    // ---- target / symbol table (0xx) -------------------------------------------------------------------------
    public const string TargetMismatch = "BD-SMART-001";
    public const string UndefinedVariable = "BD-SMART-002";
    public const string InvalidAddress = "BD-SMART-003";
    public const string AddressHintIgnored = "BD-SMART-004";
    public const string ImplicitSymbol = "BD-SMART-005";
    public const string DuplicateAddress = "BD-SMART-006";
    public const string InvalidSymbolName = "BD-SMART-007";
    public const string ConstantData = "BD-SMART-008";
    public const string DevicePoolExhausted = "BD-SMART-009";

    // ---- import (01x) ------------------------------------------------------------------------------------------
    public const string ImportUnsupportedFormat = "BD-SMART-011";
    public const string ImportSymbolsOk = "BD-SMART-012";
    public const string ImportBodyUnsupported = "BD-SMART-013";

    // ---- program text (02x/03x) --------------------------------------------------------------------------------
    public const string UnsupportedElement = "BD-SMART-021";
    public const string TimerPulseMapped = "BD-SMART-022";
    public const string UnsupportedArithmetic = "BD-SMART-023";
    public const string ExtraBlockInput = "BD-SMART-024";
    public const string ConditionReduction = "BD-SMART-025";
    public const string ForeignVendorInstruction = "BD-SMART-031";
    public const string VendorInstructionPassThrough = "BD-SMART-032";
    public const string FunctionBlockCallUnsupported = "BD-SMART-033";
    public const string MissingVariableReference = "BD-SMART-034";
    public const string EmptyProgram = "BD-SMART-035";

    // ---- format checks (05x/06x) -------------------------------------------------------------------------------
    public const string StlUnknownMnemonic = "BD-SMART-050";
    public const string StlInvalidOperand = "BD-SMART-051";
    public const string StlStackUnderflow = "BD-SMART-052";
    public const string StlNoNetworks = "BD-SMART-053";
    public const string SymbolRoundTripMismatch = "BD-SMART-060";
    public const string StlStructure = "BD-SMART-054";

    // ---- build (07x) -------------------------------------------------------------------------------------------
    public const string BuildUnavailable = "BD-SMART-070";
}
