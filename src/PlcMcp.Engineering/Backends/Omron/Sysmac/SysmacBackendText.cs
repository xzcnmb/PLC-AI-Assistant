namespace PlcMcp.Engineering.Backends.Omron.Sysmac;

/// <summary>
/// Stable diagnostic codes of the Sysmac Studio backend (<c>BD-SYSMAC-NNN</c>, one segment per vendor per the
/// <see cref="ILadderEngineeringBackend"/> contract). Codes are part of the backend contract: never renumber,
/// add new ones at the end of a class of problems.
/// </summary>
public static class SysmacBackendCodes
{
    /// <summary>The <see cref="EngineeringTarget.VendorId"/> does not match <c>omron-sysmac</c>.</summary>
    public const string TargetMismatch = "BD-SYSMAC-001";
    /// <summary>A project variable name is not a legal Sysmac Studio ST identifier (letter first, letters/digits/underscore, not a keyword).</summary>
    public const string InvalidIdentifier = "BD-SYSMAC-002";
    /// <summary>Two project variables share a name (Sysmac identifiers are case-insensitive).</summary>
    public const string DuplicateVariable = "BD-SYSMAC-003";
    /// <summary>An address hint was written as an ST comment only; no Sysmac I/O map assignment was performed.</summary>
    public const string AddressHintNotMapped = "BD-SYSMAC-004";
    /// <summary>A <see cref="Ladder.VendorInstruction"/> is tagged for another vendor and was rejected instead of being emitted.</summary>
    public const string ForeignVendorInstruction = "BD-SYSMAC-005";
    /// <summary>An Omron-tagged vendor instruction was emitted verbatim; the Sysmac instruction set was not verified.</summary>
    public const string VendorInstructionVerbatim = "BD-SYSMAC-006";
    /// <summary>The ladder program has no network to convert.</summary>
    public const string EmptyProgram = "BD-SYSMAC-007";
    /// <summary>A coil, contact, block or instruction is missing the variable it needs.</summary>
    public const string MissingVariable = "BD-SYSMAC-008";
    /// <summary>A timer/counter/FB instance name collides with a declared variable of a different type.</summary>
    public const string InstanceConflict = "BD-SYSMAC-009";
    /// <summary>A failure reported by PLCmcp's own ST text structure check (not a vendor compile).</summary>
    public const string FormatCheckFailed = "BD-SYSMAC-010";
    /// <summary>Writing an artifact failed.</summary>
    public const string WriteFailed = "BD-SYSMAC-011";
    /// <summary>A variable has no data type; BOOL was assumed.</summary>
    public const string MissingDataType = "BD-SYSMAC-012";
    /// <summary>A network contains no terminal element, so nothing was emitted for it.</summary>
    public const string NetworkWithoutTerminal = "BD-SYSMAC-013";
    /// <summary>An IR compare/arithmetic operator is unknown; it was emitted unchanged and must be checked by hand.</summary>
    public const string UnknownOperator = "BD-SYSMAC-014";
    /// <summary>
    /// The file kind itself cannot be read back: a native Sysmac Studio project/export container (<c>.smc2</c>/<c>.oem</c>)
    /// or a Structured Text source, for which no verified offline reader and no reverse conversion exist.
    /// </summary>
    public const string ImportUnsupported = "BD-SYSMAC-020";
    /// <summary>The import path does not exist.</summary>
    public const string ImportFileMissing = "BD-SYSMAC-021";
    /// <summary>The file is not a usable PLCopen TC6_0201 LD document (see the passed-through <c>BD-PLCOPEN-1xx</c> codes).</summary>
    public const string ImportNotPlcopen = "BD-SYSMAC-022";
    /// <summary>The document was parsed but contains no ladder network, so there is nothing to import.</summary>
    public const string ImportEmpty = "BD-SYSMAC-023";
    /// <summary>The file could not be read (I/O error, no permission, or larger than the import limit).</summary>
    public const string ImportReadFailed = "BD-SYSMAC-024";
    /// <summary>Info: what the import actually did, and that it was a PLCopen interchange file, not a Sysmac project.</summary>
    public const string ImportPlcopenOnly = "BD-SYSMAC-025";
    /// <summary>The Sysmac Studio compile step needs the vendor IDE, which is unavailable.</summary>
    public const string BuildUnavailable = "BD-SYSMAC-030";
    /// <summary>The secondary artifact (external-tool import script) is Experimental and was only generated.</summary>
    public const string ExperimentalArtifact = "BD-SYSMAC-040";
    /// <summary>Global honesty stamp attached when no vendor tool took part in the run.</summary>
    public const string NotVerified = "BD-SYSMAC-041";
}

/// <summary>
/// Text stamped into every artifact by the Sysmac Studio backend. The wording is deliberately blunt: on a machine without
/// Sysmac Studio nothing beyond Generated/FormatChecked is provable, and the backend must never imply otherwise.
/// </summary>
public static class SysmacStudioNotices
{
    /// <summary>Evidence sentence used in artifact headers and in <see cref="FormatCheckResult.Summary"/>.</summary>
    public const string EvidenceStatement =
        "Evidence: Generated + FormatChecked by PLCmcp's own ST text structure check only. " +
        "NOT imported into Sysmac Studio, NOT compiled by the Sysmac compiler, NOT downloaded to a controller. " +
        "未验证：未导入 Sysmac Studio、未编译、未实机验证。";

    /// <summary>Marker that must appear in every Experimental artifact produced by this backend.</summary>
    public const string ExperimentalMarker = "EXPERIMENTAL";

    /// <summary>Explanation stamped into the external-tool import script.</summary>
    public const string ExperimentalArtifactNotice =
        "EXPERIMENTAL artifact. Sysmac Studio 1.x exposes no verified scripting engine, COM API or documented CLI, so this " +
        "file is a generated description of intended import steps for an EXTERNAL helper tool. PLCmcp only writes it as " +
        "text; it is never executed by PLCmcp and none of its steps has been verified against a real Sysmac Studio " +
        "installation. 未验证：未导入、未编译、未实机验证。";

    /// <summary>
    /// ASCII-only variant of <see cref="ExperimentalArtifactNotice"/>, stamped into the generated PowerShell import script.
    /// Reason: Windows PowerShell 5.1 decodes a BOM-less script with the ANSI code page, so any non-ASCII character in a
    /// generated .ps1 can corrupt quoting and break parsing. The Chinese honesty sentence stays in the ST artifact only.
    /// </summary>
    public const string ExperimentalArtifactNoticeAscii =
        "EXPERIMENTAL artifact. Sysmac Studio 1.x exposes no verified scripting engine, COM API or documented CLI, so this " +
        "file is a generated description of intended import steps for an EXTERNAL helper tool. PLCmcp only writes it as " +
        "text; it is never executed by PLCmcp and none of its steps has been verified against a real Sysmac Studio " +
        "installation. Not verified: not imported, not compiled, not run on a real machine.";
}
