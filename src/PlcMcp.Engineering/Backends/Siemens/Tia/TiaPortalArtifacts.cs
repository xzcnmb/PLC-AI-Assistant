using System.Globalization;
using PlcMcp.Engineering.Backends;
using PlcMcp.Engineering.Ladder;

namespace PlcMcp.Engineering.Backends.Siemens.Tia;

/// <summary>
/// Artifact kinds written by <see cref="TiaPortalEngineeringBackend"/>. The PLCopen kind reuses
/// <see cref="PlcMcp.Engineering.Plcopen.PlcopenLdWriter.ArtifactKind"/> so every backend reports the same value.
/// </summary>
public static class TiaArtifactKinds
{
    public const string PlcopenXml = PlcMcp.Engineering.Plcopen.PlcopenLdWriter.ArtifactKind;
    /// <summary>SCL (Structured Control Language) source text; TIA Portal imports it as an external source.</summary>
    public const string SclSource = "scl";
    /// <summary>TIA Openness C# import script — TEXT ONLY, generated and never executed by PLCmcp.</summary>
    public const string OpennessScript = "tia-openness-script";
}

/// <summary>
/// Diagnostic codes of this backend. The contract form is <c>BD-&lt;VENDOR&gt;-NNN</c>; the Siemens vendor segment is
/// qualified with <c>TIA</c> because the Siemens family also contains the S7-200 SMART backend
/// (<see cref="VendorIdentity.SiemensSmart"/>), which must not share a code space with TIA Portal.
/// </summary>
public static class TiaDiagnostics
{
    public const string Prefix = "BD-SIEMENS-TIA-";

    /// <summary>IR element has no SCL lowering (error).</summary>
    public const string NoSclRepresentation = Prefix + "001";
    /// <summary>Target vendor id / product line mismatch (warning).</summary>
    public const string TargetMismatch = Prefix + "002";
    /// <summary>TIA Portal does not import TC6_0201 PLCopen XML directly: the XML is interchange/archival only (info).</summary>
    public const string PlcopenNotNativeImport = Prefix + "003";
    /// <summary>SCL interface sections assume a function-block style interface; OB/program semantics are unverified (info).</summary>
    public const string SclInterfaceSemantics = Prefix + "004";
    /// <summary>Openness script generated as text but never executed (warning).</summary>
    public const string OpennessScriptNotExecuted = Prefix + "005";
    /// <summary>Network has no terminal element, so no SCL assignment was emitted (info).</summary>
    public const string NetworkWithoutTerminal = Prefix + "006";
    /// <summary>Edge contact lowerd through a synthesised R_TRIG/F_TRIG instance (info).</summary>
    public const string EdgeHelperSynthesised = Prefix + "007";
    /// <summary>PLCopen XML failed PLCmcp's own reader check (error).</summary>
    public const string PlcopenFormatCheckFailed = Prefix + "008";
    /// <summary>No TIA Portal / Openness available for a build (warning).</summary>
    public const string BuildUnavailable = Prefix + "009";
    /// <summary>Import target does not exist (error).</summary>
    public const string ImportFileMissing = Prefix + "010";
    /// <summary>Import file was recognised but nothing in it maps into the ladder IR (warning).</summary>
    public const string ImportNotReversible = Prefix + "011";
    /// <summary>Import file is not a TIA Portal or PLCopen document this backend understands (error).</summary>
    public const string ImportUnsupportedFormat = Prefix + "012";
    /// <summary>Target option could not be parsed and the default was used (warning).</summary>
    public const string TargetOptionIgnored = Prefix + "013";
    /// <summary>A PLCopen TC6_0201 LD document was read back into the IR by PLCmcp's own reader; NOT a TIA Portal import (info).</summary>
    public const string ImportPlcopenReadBack = Prefix + "014";
    /// <summary>Import source is a TIA Portal native container/export (SimaticML, .ap1x/.zap1x) that is not read offline (error).</summary>
    public const string ImportNativeFormat = Prefix + "015";
    /// <summary>Generated SCL misses the PROGRAM/END_PROGRAM skeleton (error).</summary>
    public const string SclMissingProgram = Prefix + "040";
    /// <summary>Generated SCL has unbalanced VAR/END_VAR sections (error).</summary>
    public const string SclUnbalancedSections = Prefix + "041";
    /// <summary>Generated SCL body is empty (warning).</summary>
    public const string SclEmptyBody = Prefix + "042";
    /// <summary>Generated Openness script misses its import entry point (error).</summary>
    public const string OpennessMissingEntry = Prefix + "043";
}

/// <summary>
/// Options of one TIA Portal generation run. Populated from <see cref="EngineeringTarget.Options"/>; documented keys:
/// <c>PouName</c>, <c>TaskInterval</c>, <c>SclTitle</c>, <c>Author</c>, <c>CreationDateTime</c> (ISO-8601 UTC, which
/// makes artifacts byte-reproducible).
/// </summary>
public sealed record TiaPortalWriteOptions
{
    /// <summary>IEC identifier of the generated POU; defaults to a sanitised <see cref="LadderProgram.ProgramId"/>.</summary>
    public string? PouName { get; init; }
    /// <summary>Cyclic task interval written into the PLCopen <c>task</c> element.</summary>
    public string TaskInterval { get; init; } = "T#20ms";
    public string? SclTitle { get; init; }
    public string Author { get; init; } = "PLCmcp";
    /// <summary>Timestamp stamped into the PLCopen header and the Openness script comment block.</summary>
    public DateTime CreationDateTime { get; init; } = DateTime.UtcNow;
    /// <summary>Relative directory inside the output directory that receives the three artifacts.</summary>
    public string RelativeDirectory { get; init; } = "tia-portal";

    public string ResolvePouName(string programId) => TiaIdentifiers.Sanitize(PouName ?? programId, "Main");
}

/// <summary>IEC 61131-3 identifier helpers shared by the SCL and Openness script writers.</summary>
public static class TiaIdentifiers
{
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "IF", "THEN", "ELSE", "ELSIF", "END_IF", "FOR", "TO", "BY", "DO", "END_FOR", "WHILE", "END_WHILE", "REPEAT",
        "UNTIL", "END_REPEAT", "CASE", "OF", "END_CASE", "BEGIN", "END", "VAR", "END_VAR", "VAR_INPUT", "VAR_OUTPUT",
        "VAR_IN_OUT", "VAR_TEMP", "VAR_STAT", "FUNCTION", "END_FUNCTION", "FUNCTION_BLOCK", "END_FUNCTION_BLOCK",
        "PROGRAM", "END_PROGRAM", "TRUE", "FALSE", "AND", "OR", "XOR", "NOT", "MOD", "RETURN", "EXIT", "CONTINUE",
        "REGION", "END_REGION", "TITLE", "VERSION", "AUTHOR", "CONSTANT", "STRUCT", "END_STRUCT", "ARRAY", "REF_TO"
    };

    public static bool IsIec(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        if (!(char.IsLetter(text[0]) || text[0] == '_')) return false;
        foreach (var ch in text)
            if (!char.IsLetterOrDigit(ch) && ch != '_') return false;
        return true;
    }

    /// <summary>Turns arbitrary text into an IEC identifier (invalid characters become '_', digits are prefixed).</summary>
    public static string Sanitize(string? text, string fallback = "PLCmcp")
    {
        if (string.IsNullOrWhiteSpace(text)) return fallback;
        var builder = new System.Text.StringBuilder(text.Length + 1);
        foreach (var ch in text.Trim())
            builder.Append(char.IsLetterOrDigit(ch) || ch == '_' ? ch : '_');
        var clean = builder.ToString().Trim('_');
        if (clean.Length == 0) return fallback;
        return char.IsDigit(clean[0]) ? "_" + clean : clean;
    }

    /// <summary>SCL reference to a (possibly composite, dot separated) name; parts are quoted when they need it.</summary>
    public static string Reference(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "\"\"";
        var parts = name.Split('.');
        for (var i = 0; i < parts.Length; i++) parts[i] = Quote(parts[i].Trim());
        return string.Join(".", parts);
    }

    public static string Quote(string part)
    {
        if (part.Length == 0) return "\"\"";
        return IsIec(part) && !Reserved.Contains(part) ? part : "\"" + part.Replace('"', '\'') + "\"";
    }

    /// <summary>Collapses text to a single safe line (comments, titles, script literals).</summary>
    public static string SingleLine(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        var collapsed = text.Replace("\r", " ").Replace("\n", " ").Replace("\t", " ");
        while (collapsed.Contains("  ", StringComparison.Ordinal)) collapsed = collapsed.Replace("  ", " ");
        return collapsed.Trim();
    }

    /// <summary>Escapes text for use inside a C# regular/verbatim string literal in the generated script.</summary>
    public static string CsString(string? text)
    {
        var single = SingleLine(text);
        return single.Replace("\\", "\\\\").Replace("\"", "\\\"");
    }
}

/// <summary>
/// Async artifact writer for this backend. The shared <see cref="LadderArtifactWriter"/> is synchronous; I/O here must be
/// asynchronous, so the same normalisation (UTF-8 without BOM, LF endings, lowercase SHA-256 hex, relative-path guard) is
/// applied here and the shared helpers are reused for hashing and normalisation so artifact records stay identical.
/// </summary>
public static class TiaArtifactWriter
{
    public static async Task<ArtifactResult> WriteUtf8Async(
        string outputDirectory,
        string relativePath,
        string content,
        string kind,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputDirectory);
        var safe = SafeRelativePath(relativePath);
        var bytes = LadderArtifactWriter.Utf8NoBom.GetBytes(LadderArtifactWriter.NormalizeLineEndings(content));
        var fullPath = Path.Combine(outputDirectory, safe);
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        await File.WriteAllBytesAsync(fullPath, bytes, cancellationToken).ConfigureAwait(false);
        return new ArtifactResult(kind, safe.Replace('\\', '/'), bytes.Length, LadderArtifactWriter.Sha256Hex(bytes));
    }

    private static string SafeRelativePath(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath)) throw new ArgumentException("relativePath is required.", nameof(relativePath));
        var unified = relativePath.Replace('\\', '/');
        if (Path.IsPathRooted(unified)) throw new ArgumentException($"'{relativePath}' must be relative.", nameof(relativePath));
        var parts = unified.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || parts.Any(p => p == ".."))
            throw new ArgumentException($"'{relativePath}' escapes the output directory.", nameof(relativePath));
        return Path.Combine(parts);
    }

    /// <summary>Combines the artifact directory with a file name, always using '/' separators.</summary>
    public static string Relative(string directory, string fileName)
        => string.IsNullOrWhiteSpace(directory) ? fileName : directory.Replace('\\', '/').Trim('/') + "/" + fileName;

    internal static string Timestamp(DateTime value) =>
        value.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture);
}
