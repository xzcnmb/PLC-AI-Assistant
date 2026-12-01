using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Models;

namespace PlcMcp.Engineering.Backends.Mitsubishi.GxWorks3;

/// <summary>
/// Stable diagnostic codes of the GX Works3 backend (<c>BD-GXW3-NNN</c>, the vendor segment required by
/// <see cref="ILadderEngineeringBackend"/>). Codes are appended, never renumbered.
/// </summary>
public static class GxWorks3DiagnosticCodes
{
    public const string Prefix = "BD-GXW3-";

    // Device allocation -------------------------------------------------------------------------------------------
    /// <summary>A device address given by the project (variable or device signal) cannot be parsed.</summary>
    public const string InvalidDeviceAddress = Prefix + "001";
    /// <summary>The declared device window is exhausted (allocation would leave the configured range).</summary>
    public const string DeviceWindowExhausted = Prefix + "002";
    /// <summary>The variable data type has no device representation in this offline model.</summary>
    public const string UnsupportedDataType = Prefix + "003";
    /// <summary>A function-block instance type has no device pool (only TON/TOF/TP and CTU/CTD/CTUD are mapped).</summary>
    public const string NoInstanceDevicePool = Prefix + "004";
    /// <summary>Two variables resolve to the same device (would alias on the PLC).</summary>
    public const string DuplicateDevice = Prefix + "005";
    /// <summary>A multi-word variable occupies several consecutive words.</summary>
    public const string MultiWordVariable = Prefix + "006";
    /// <summary>A CONSTANT variable has no device and is not part of the comment table.</summary>
    public const string ConstantVariableSkipped = Prefix + "007";

    // Instruction list emission ------------------------------------------------------------------------------------
    /// <summary>An IR element has no MELSEC mnemonic representation in this backend and was NOT emitted.</summary>
    public const string UnmappedElement = Prefix + "010";
    /// <summary>A Mitsubishi-tagged <c>VendorInstruction</c> was emitted verbatim (code not validated).</summary>
    public const string VendorInstructionPassedThrough = Prefix + "011";
    /// <summary>A <c>VendorInstruction</c> targets another vendor and was rejected.</summary>
    public const string ForeignVendorInstruction = Prefix + "012";
    /// <summary>A negated coil over edge contacts cannot be expressed by contact inversion.</summary>
    public const string UninvertibleCondition = Prefix + "013";
    /// <summary>An unconditional rung was emitted through the always-ON device.</summary>
    public const string AlwaysOnDeviceUsed = Prefix + "014";
    /// <summary>A timer/counter preset could not be resolved to a constant or a word device.</summary>
    public const string UnresolvedPreset = Prefix + "015";
    /// <summary>A word operation operand is neither a word device nor a numeric constant.</summary>
    public const string UnresolvedOperand = Prefix + "016";
    /// <summary>A bit operation operand does not resolve to a bit device.</summary>
    public const string UnresolvedBitOperand = Prefix + "017";
    /// <summary>An additional rung was synthesised (for example the reset rung of a counter).</summary>
    public const string SynthesisedRung = Prefix + "018";

    // Target / project --------------------------------------------------------------------------------------------
    /// <summary>The requested target vendor id does not belong to this backend.</summary>
    public const string TargetVendorMismatch = Prefix + "020";
    /// <summary>The ladder program IR schema version differs from <see cref="LadderIrSchema.Version"/>.</summary>
    public const string SchemaVersionMismatch = Prefix + "021";
    /// <summary>A backend option supplied through <c>EngineeringTarget.Options</c> was ignored.</summary>
    public const string IgnoredTargetOption = Prefix + "022";
    /// <summary>A backend option supplied through <c>EngineeringTarget.Options</c> had an unusable value.</summary>
    public const string InvalidTargetOption = Prefix + "023";

    // Build -------------------------------------------------------------------------------------------------------
    /// <summary>No vendor IDE/compiler is available, so no build was attempted.</summary>
    public const string BuildUnavailable = Prefix + "030";

    // Import ------------------------------------------------------------------------------------------------------
    /// <summary>The path is not a PLCmcp GX Works3 bundle (this backend is not a GX Works3 project reader).</summary>
    public const string ImportNotABundle = Prefix + "040";
    /// <summary>The bundle has no symbols file, so devices cannot be mapped back to variables.</summary>
    public const string ImportMissingSymbols = Prefix + "041";
    /// <summary>An instruction list construct cannot be reconstructed into the ladder IR.</summary>
    public const string ImportUnsupportedConstruct = Prefix + "042";
    /// <summary>A device in the instruction list has no symbol and was named after the device.</summary>
    public const string ImportUnknownDevice = Prefix + "043";

    // Format checks -----------------------------------------------------------------------------------------------
    /// <summary>The device comment CSV read back does not match the generated table.</summary>
    public const string CheckCommentTableMismatch = Prefix + "050";
    /// <summary>The instruction list read back does not match the generated document.</summary>
    public const string CheckInstructionListMismatch = Prefix + "051";
    /// <summary>The manifest JSON is not readable or its honesty flags are wrong.</summary>
    public const string CheckManifestMismatch = Prefix + "052";
    /// <summary>A device comment was shortened to the configured maximum length.</summary>
    public const string CommentTruncated = Prefix + "053";

    public static LadderDiagnostic Info(string code, string message, string? networkId = null, string? elementId = null)
        => new(DiagnosticSeverity.Info, code, message, networkId, elementId);

    public static LadderDiagnostic Warning(string code, string message, string? networkId = null, string? elementId = null)
        => new(DiagnosticSeverity.Warning, code, message, networkId, elementId);

    public static LadderDiagnostic Error(string code, string message, string? networkId = null, string? elementId = null)
        => new(DiagnosticSeverity.Error, code, message, networkId, elementId);
}
