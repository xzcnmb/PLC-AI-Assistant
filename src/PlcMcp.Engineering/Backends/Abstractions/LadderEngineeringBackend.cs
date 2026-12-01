using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using PlcMcp.Contracts.Models;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Models;
using PlcMcp.Engineering.Projects;

namespace PlcMcp.Engineering.Backends;

/// <summary>
/// What was ACTUALLY done to an artifact, strongest evidence wins. Every backend result carries exactly one level and
/// must never claim more than the machine it ran on allowed. Without a vendor IDE/PLC only <see cref="Generated"/> and
/// <see cref="FormatChecked"/> are reachable.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum VerificationEvidence
{
    /// <summary>Nothing produced.</summary>
    None,
    /// <summary>Files were written; nothing parsed them.</summary>
    Generated,
    /// <summary>Output was parsed back by PLCmcp's own reader/schema check (e.g. PLCopen LD reader). NOT a vendor tool.</summary>
    FormatChecked,
    /// <summary>A vendor IDE/engine accepted the import (requires the real tool on this machine).</summary>
    Imported,
    /// <summary>The vendor compiler reported 0 errors (requires the real tool).</summary>
    Compiled,
    /// <summary>Downloaded to a real PLC and behaviour observed.</summary>
    VerifiedOnDevice
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum GenerationStatus { Succeeded, SucceededWithWarnings, Failed }

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum BuildStatus { Succeeded, Failed, Unavailable, NotAttempted }

/// <summary>Stable feature names used in <see cref="LadderBackendCapabilityReport.Capabilities"/>.</summary>
public static class LadderBackendFeatures
{
    public const string Generate = "ladder.generate";
    public const string Import = "ladder.import";
    public const string Build = "ladder.build";
    public const string Symbols = "symbols.export";
    public const string ProgramText = "program.text";
    public const string DeviceComments = "deviceComments.export";
}

/// <summary>Who the backend targets. <see cref="VendorId"/> is the registry key; <see cref="Vendor"/> is the shared protocol enum (CODESYS → Generic).</summary>
public sealed record VendorIdentity(
    string VendorId,
    PlcVendor Vendor,
    string DisplayName,
    IReadOnlyList<string> ProductLines)
{
    public static VendorIdentity Codesys { get; } = new("codesys", PlcVendor.Generic, "CODESYS V3 (ScriptEngine)", ["CODESYS V3.5 SP15+"]);
    public static VendorIdentity OmronSysmac { get; } = new("omron-sysmac", PlcVendor.Omron, "Omron Sysmac Studio (NJ/NX)", ["Sysmac Studio 1.x"]);
    public static VendorIdentity OmronCxProgrammer { get; } = new("omron-cx-programmer", PlcVendor.Omron, "Omron CX-Programmer (CP/CJ/CS)", ["CX-Programmer 9.x"]);
    public static VendorIdentity MitsubishiGxWorks3 { get; } = new("mitsubishi-gxworks3", PlcVendor.Mitsubishi, "Mitsubishi GX Works3 (iQ-R/FX5)", ["GX Works3 1.x"]);
    public static VendorIdentity MitsubishiGxWorks2 { get; } = new("mitsubishi-gxworks2", PlcVendor.Mitsubishi, "Mitsubishi GX Works2 (FX/Q/L)", ["GX Works2 1.x"]);
    public static VendorIdentity SiemensTiaPortal { get; } = new("siemens-tia-portal", PlcVendor.Siemens, "Siemens TIA Portal (S7-1200/1500)", ["TIA Portal V16–V19"]);
    public static VendorIdentity SiemensSmart { get; } = new("siemens-smart", PlcVendor.Siemens, "Siemens STEP 7-Micro/WIN SMART (S7-200 SMART)", ["STEP 7-Micro/WIN SMART V2.x"]);
}

/// <summary>Concrete target of one generation run.</summary>
public sealed record EngineeringTarget
{
    /// <summary>Must equal <see cref="VendorIdentity.VendorId"/> of the backend.</summary>
    public required string VendorId { get; init; }
    /// <summary>One of <see cref="VendorIdentity.ProductLines"/>, optionally with a version, e.g. <c>CODESYS V3.5 SP19</c>.</summary>
    public required string ProductLine { get; init; }
    /// <summary>CPU model, e.g. <c>CPU 1214C DC/DC/DC</c>, <c>NJ101-1000</c>, <c>R08CPU</c>, <c>FX5U-32MT/ES</c>, <c>SR20</c>.</summary>
    public string? CpuType { get; init; }
    public string? Firmware { get; init; }
    public string ProjectName { get; init; } = "PLCmcpProject";
    /// <summary>Backend-specific switches (e.g. <c>UseSymbolicAddressing</c>, <c>TaskInterval</c>). Backends document the keys they read.</summary>
    public IReadOnlyDictionary<string, string> Options { get; init; } = new Dictionary<string, string>();
}

public sealed record LadderBackendCapability(string Feature, CapabilityStatus Status, string? Note = null);

/// <summary>
/// Honest capability declaration. <see cref="VerifiedOn"/> stays EMPTY unless a real vendor tool/PLC produced evidence on the
/// machine the report describes; everything else is offline generation and is marked by <see cref="LadderBackendDisclaimers.Default"/>.
/// </summary>
public static class LadderBackendDisclaimers
{
    /// <summary>Stamped on every report produced without a vendor IDE/PLC on the generating machine.</summary>
    public const string Default =
        "Offline generation only. No vendor IDE or PLC was available on the machine that produced this report; " +
        "output has not been imported, compiled or run. 未验证：未导入、未编译、未实机验证。";
}

public sealed record LadderBackendCapabilityReport(
    VendorIdentity Identity,
    IReadOnlyList<LadderBackendCapability> Capabilities,
    IReadOnlyList<string> RequiredTools,
    IReadOnlyList<string> VerifiedOn,
    string Disclaimer = LadderBackendDisclaimers.Default)
{

    public bool HasRealVerification => VerifiedOn.Count > 0;

    public CapabilityStatus? StatusOf(string feature)
        => Capabilities.FirstOrDefault(c => c.Feature == feature)?.Status;
}

/// <summary>A file written under <see cref="GenerationResult.OutputDirectory"/>; <see cref="Sha256"/> is lowercase hex.</summary>
public sealed record ArtifactResult(string Kind, string RelativePath, long ByteLength, string Sha256);

public sealed record FormatCheckResult(bool Passed, string Checker, IReadOnlyList<LadderDiagnostic> Diagnostics, string Summary);

public sealed record GenerationResult(
    GenerationStatus Status,
    VerificationEvidence Evidence,
    IReadOnlyList<ArtifactResult> Artifacts,
    IReadOnlyList<LadderDiagnostic> Diagnostics,
    string OutputDirectory,
    IReadOnlyList<FormatCheckResult> FormatChecks)
{
    public bool HasErrors => Diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error);

    public string Summary
        => $"{Status} ({Evidence}): {Artifacts.Count} file(s) in '{OutputDirectory}', {Diagnostics.Count(d => d.Severity == DiagnosticSeverity.Error)} error(s), " +
           $"{Diagnostics.Count(d => d.Severity == DiagnosticSeverity.Warning)} warning(s).";
}

public sealed record BuildJobResult(
    BuildStatus Status,
    VerificationEvidence Evidence,
    int ErrorCount,
    int WarningCount,
    IReadOnlyList<LadderDiagnostic> Diagnostics,
    string? LogPath,
    string Summary);

/// <summary>Result of reading a vendor project/export back into the IR.</summary>
public sealed record LadderImportResult(
    bool Success,
    VerificationEvidence Evidence,
    IReadOnlyList<LadderProgram> Programs,
    IReadOnlyList<VariableDefinition> Variables,
    IReadOnlyList<LadderDiagnostic> Diagnostics,
    string SourcePath,
    string Summary)
{
    public bool HasErrors => Diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error);
}

/// <summary>
/// Contract every vendor engineering backend implements. Implementations are side-effect free beyond writing into
/// <c>outputDirectory</c>; they never launch IDEs, never connect to PLCs and never download. Build/import that need a vendor
/// tool return <see cref="BuildStatus.Unavailable"/> or <see cref="VerificationEvidence.Generated"/> honestly.
/// Diagnostic codes: <c>BD-&lt;VENDOR&gt;-NNN</c> (one segment per vendor, e.g. <c>BD-CODESYS-001</c>).
/// </summary>
public interface ILadderEngineeringBackend
{
    VendorIdentity Identity { get; }

    LadderBackendCapabilityReport GetCapabilities();

    /// <summary>Writes vendor files for <paramref name="program"/> (plus the variable table of <paramref name="project"/>) into <paramref name="outputDirectory"/>.</summary>
    Task<GenerationResult> GenerateProjectAsync(
        EngineeringProject project,
        LadderProgram program,
        EngineeringTarget target,
        string outputDirectory,
        CancellationToken cancellationToken = default);

    /// <summary>Reads a vendor export/project file into the IR. Unsupported → <see cref="LadderImportResult.Success"/> = false with a diagnostic.</summary>
    Task<LadderImportResult> ImportAsync(string path, CancellationToken cancellationToken = default);

    /// <summary>Vendor compile. Without the vendor tool: <see cref="BuildStatus.Unavailable"/>, <see cref="VerificationEvidence.Generated"/>.</summary>
    Task<BuildJobResult> BuildAsync(GenerationResult generation, EngineeringTarget target, CancellationToken cancellationToken = default);
}

/// <summary>Shared UTF-8 (no BOM) artifact writer with SHA-256, used by every backend so artifacts are reproducible and traceable.</summary>
public static class LadderArtifactWriter
{
    public static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static string Sha256Hex(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    public static string Sha256Hex(string text) => Sha256Hex(Utf8NoBom.GetBytes(text));

    /// <summary>Writes text; line endings are normalised to LF so hashes are stable across machines. <paramref name="relativePath"/> must stay inside the output directory.</summary>
    public static ArtifactResult WriteUtf8(string outputDirectory, string relativePath, string content, string kind = "text")
        => WriteBytes(outputDirectory, relativePath, Utf8NoBom.GetBytes(NormalizeLineEndings(content)), kind);

    public static ArtifactResult WriteBytes(string outputDirectory, string relativePath, byte[] bytes, string kind = "binary")
    {
        var safe = MakeSafeRelativePath(relativePath);
        var fullPath = Path.Combine(outputDirectory, safe);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        File.WriteAllBytes(fullPath, bytes);
        return new ArtifactResult(kind, safe.Replace('\\', '/'), bytes.Length, Sha256Hex(bytes));
    }

    public static string NormalizeLineEndings(string text) => text.Replace("\r\n", "\n").Replace('\r', '\n');

    private static string MakeSafeRelativePath(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath)) throw new ArgumentException("relativePath is required.", nameof(relativePath));
        var unified = relativePath.Replace('\\', '/');
        if (Path.IsPathRooted(unified)) throw new ArgumentException($"'{relativePath}' must be relative.", nameof(relativePath));
        var parts = unified.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || parts.Any(p => p == "..")) throw new ArgumentException($"'{relativePath}' escapes the output directory.", nameof(relativePath));
        return Path.Combine(parts);
    }
}
