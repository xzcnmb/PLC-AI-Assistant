using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Models;

namespace PlcMcp.Engineering.Backends.Mitsubishi.GxWorks2;

/// <summary>
/// Stable diagnostic codes of the GX Works2 backend (<c>BD-GXW2-NNN</c>).
/// <para>
/// 001 target vendor id mismatch (error) · 002 product line not declared by the identity (warning) · 003 variable has no
/// resolvable Mitsubishi device address (warning, device comments) · 004 device address is not a plausible Mitsubishi
/// device token (warning) · 005 duplicate device address in the comment table (warning) · 006 element has no GX Works2
/// equivalent in this backend's supported instruction subset (error) · 007 reference has no resolvable device /
/// operand (error) · 008 condition shape is not expressible as an LD/AND/OR series chain (error) · 009 rung is not fed
/// by the left power rail or the condition reduction failed (error) · 010 time preset not convertible to whole timer
/// ticks, or REAL literal passed through unchanged (warning/info) · 011 import is not implemented (error) · 012
/// unknown or invalid option value (warning) · 013 rung comment folded into the CSV comment column (info) · 014
/// counter reset emitted as a separate RST rung (info) · 015 CSV readback/format check failed (error) · 016 constant
/// TRUE condition emitted with the always-ON relay (info) · 017 IR schema version differs from the writer (warning) ·
/// 018 constant FALSE condition, rung emits nothing (info) · 019 network without a terminal element (info) · 020 no
/// GX Works2 build engine available (info).
/// </para>
/// </summary>
public static class GxWorks2Diagnostics
{
    public const string Prefix = "BD-GXW2-";

    public const string VendorMismatch = Prefix + "001";
    public const string ProductLineUnknown = Prefix + "002";
    public const string VariableWithoutDevice = Prefix + "003";
    public const string ImplausibleDevice = Prefix + "004";
    public const string DuplicateDevice = Prefix + "005";
    public const string UnsupportedElement = Prefix + "006";
    public const string UnresolvedOperand = Prefix + "007";
    public const string UnsupportedCondition = Prefix + "008";
    public const string ConditionReductionFailed = Prefix + "009";
    public const string PresetConversion = Prefix + "010";
    public const string ImportNotImplemented = Prefix + "011";
    public const string InvalidOption = Prefix + "012";
    public const string CommentFolded = Prefix + "013";
    public const string CounterResetSynthesised = Prefix + "014";
    public const string FormatCheckFailed = Prefix + "015";
    public const string AlwaysOnRelay = Prefix + "016";
    public const string SchemaVersionMismatch = Prefix + "017";
    public const string ConstantFalseRung = Prefix + "018";
    public const string NoTerminal = Prefix + "019";
    public const string NoBuildEngine = Prefix + "020";

    public static LadderDiagnostic Error(string code, string message, string? networkId = null, string? elementId = null)
        => new(DiagnosticSeverity.Error, code, message, networkId, elementId);

    public static LadderDiagnostic Warning(string code, string message, string? networkId = null, string? elementId = null)
        => new(DiagnosticSeverity.Warning, code, message, networkId, elementId);

    public static LadderDiagnostic Info(string code, string message, string? networkId = null, string? elementId = null)
        => new(DiagnosticSeverity.Info, code, message, networkId, elementId);
}
