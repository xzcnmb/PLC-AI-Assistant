using System.Text;
using PlcMcp.Contracts.Models;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Models;
using PlcMcp.Engineering.Plcopen;
using PlcMcp.Engineering.Projects;

namespace PlcMcp.Engineering.Backends.Omron.Sysmac;

/// <summary>
/// Omron Sysmac Studio (NJ/NX) engineering backend. <b>Primary artifact: Structured Text.</b> Each ladder network's terminal
/// element is reduced to its boolean condition and written as an ST assignment or a function-block call; the secondary artifact
/// is an <b>Experimental</b> import script for an external "Sysmac Builder" style helper tool.
/// <para>
/// <b>Import</b> reads one thing only: a PLCopen TC6_0201 Ladder Diagram XML document, through
/// <see cref="PlcopenLdReader"/> (the interchange format this backend's own writer emits and Sysmac Studio consumes).
/// Native Sysmac project/export containers (<c>.smc2</c>/<c>.oem</c>) are OMRON-proprietary and have no verified offline
/// reader, and no Structured Text → ladder reverse conversion exists, so both stay <see cref="CapabilityStatus.Unsupported"/>.
/// </para>
/// <para>
/// Honest limits (see <see cref="GetCapabilities"/> and <see cref="SysmacStudioNotices"/>): no ladder grid, no task
/// configuration, no I/O map, no Sysmac project container (.smc2/.oem), no vendor compile and no controller download. Evidence
/// never exceeds <see cref="VerificationEvidence.FormatChecked"/> because PLCmcp's own text structure check (generation) or
/// PLCmcp's own PLCopen reader (import) is the only thing that ever looks at the data.
/// </para>
/// <para>
/// Contract: side-effect free beyond writing into the caller's output directory (generation) and reading the file it is
/// pointed at (import); the backend never launches Sysmac Studio, never connects to a PLC and never imports anything.
/// </para>
/// </summary>
public sealed class SysmacStudioEngineeringBackend : ILadderEngineeringBackend
{
    /// <summary>Vendor id this backend answers to (<see cref="VendorIdentity.OmronSysmac"/>).</summary>
    public const string VendorId = "omron-sysmac";

    public VendorIdentity Identity => VendorIdentity.OmronSysmac;

    /// <summary>Upper bound of an imported document; larger files are refused instead of being loaded into memory.</summary>
    public const long MaxImportBytes = 32L * 1024 * 1024;

    /// <summary>Native Sysmac Studio project/export containers: proprietary, no verified offline reader (see <see cref="ImportAsync"/>).</summary>
    public static readonly IReadOnlySet<string> SysmacNativeExtensions =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".smc2", ".smc", ".oem" };

    /// <summary>Structured Text sources: one-way output for this backend, no text → ladder reverse conversion exists.</summary>
    public static readonly IReadOnlySet<string> StructuredTextExtensions =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".st", ".scl", ".stx" };

    private readonly PlcopenLdReader _plcopenReader = new();

    /// <inheritdoc />
    public LadderBackendCapabilityReport GetCapabilities() => new(
        Identity,
        Capabilities:
        [
            new LadderBackendCapability(
                LadderBackendFeatures.Generate,
                CapabilityStatus.Supported,
                "Structured Text for NJ/NX is generated and passes PLCmcp's own text structure check. Ladder grid, tasks and I/O map are not generated."),
            new LadderBackendCapability(
                LadderBackendFeatures.ProgramText,
                CapabilityStatus.Supported,
                "The ST program text is the primary artifact; it is honest only to FormatChecked level."),
            new LadderBackendCapability(
                LadderBackendFeatures.Symbols,
                CapabilityStatus.Experimental,
                "Variable declarations are embedded in the ST VAR block only; no Sysmac global variable table or device variable export is produced."),
            new LadderBackendCapability(
                LadderBackendFeatures.DeviceComments,
                CapabilityStatus.Experimental,
                "Network, element and variable comments are emitted as ST comments only."),
            new LadderBackendCapability(
                LadderBackendFeatures.Import,
                CapabilityStatus.Experimental,
                "Reads a PLCopen TC6_0201 LD XML document back into the IR with PLCmcp's own PlcopenLdReader (that is the " +
                "interchange format the Sysmac profile of the PLCopen writer targets). Native Sysmac project/export containers " +
                "(.smc2/.oem) and Structured Text -> ladder reverse conversion are NOT read: they fail with BD-SYSMAC-020. " +
                "Evidence stops at FormatChecked; no Sysmac Studio took part."),
            new LadderBackendCapability(
                LadderBackendFeatures.Build,
                CapabilityStatus.Unsupported,
                "The Sysmac Studio compiler is a vendor IDE component; BuildAsync reports Unavailable.")
        ],
        RequiredTools:
        [
            "Sysmac Studio 1.x (manual import of the PLCopen LD XML / of the generated artifacts, plus build and download; not scriptable in a verified way)",
            "NJ/NX controller (only for evidence beyond FormatChecked)"
        ],
        VerifiedOn: []);

    /// <inheritdoc />
    public async Task<GenerationResult> GenerateProjectAsync(
        EngineeringProject project,
        LadderProgram program,
        EngineeringTarget target,
        string outputDirectory,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(program);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputDirectory);

        cancellationToken.ThrowIfCancellationRequested();

        if (!string.Equals(target.VendorId?.Trim(), VendorId, StringComparison.OrdinalIgnoreCase))
        {
            var mismatch = new List<LadderDiagnostic>
            {
                new(DiagnosticSeverity.Error, SysmacBackendCodes.TargetMismatch,
                    $"EngineeringTarget.VendorId is '{target.VendorId}' but this backend generates '{VendorId}' output; nothing was written.")
            };
            return new GenerationResult(GenerationStatus.Failed, VerificationEvidence.None, [], mismatch, outputDirectory, []);
        }

        if (program.Networks.Count == 0)
        {
            var empty = new List<LadderDiagnostic>
            {
                new(DiagnosticSeverity.Error, SysmacBackendCodes.EmptyProgram,
                    $"Program '{program.ProgramId}' has no network, so no ST text can be generated.")
            };
            return new GenerationResult(GenerationStatus.Failed, VerificationEvidence.None, [], empty, outputDirectory, []);
        }

        var emitted = SysmacStEmitter.Emit(project, program, target);
        var diagnostics = new List<LadderDiagnostic>(emitted.Diagnostics);
        var artifacts = new List<ArtifactResult>();

        var stRelativePath = SysmacBuilderImportScript.StRelativePath(emitted.ProgramName);
        try
        {
            artifacts.Add(await WriteArtifactAsync(outputDirectory, stRelativePath, emitted.Text, SysmacStEmitter.FileKind, cancellationToken).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Error, SysmacBackendCodes.WriteFailed,
                $"Writing the ST artifact '{stRelativePath}' failed: {ex.Message}"));
        }

        var scriptRelativePath = SysmacBuilderImportScript.RelativePath(emitted.ProgramName);
        var script = SysmacBuilderImportScript.Create(emitted.ProgramName, stRelativePath, project, target, emitted.Declarations, emitted.NetworkHeadings);
        try
        {
            artifacts.Add(await WriteArtifactAsync(outputDirectory, scriptRelativePath, script, SysmacBuilderImportScript.FileKind, cancellationToken).ConfigureAwait(false));
            diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Info, SysmacBackendCodes.ExperimentalArtifact,
                $"'{scriptRelativePath}' is {SysmacStudioNotices.ExperimentalMarker}: an external-tool import description only. It was generated, never executed, and proves nothing about Sysmac Studio."));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Error, SysmacBackendCodes.WriteFailed,
                $"Writing the Experimental import script '{scriptRelativePath}' failed: {ex.Message}"));
        }

        var check = SysmacStStructureChecker.Check(emitted.Text);
        if (!check.Passed)
        {
            foreach (var failure in check.Failures)
            {
                diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Error, SysmacBackendCodes.FormatCheckFailed,
                    $"{(failure.Line > 0 ? $"line {failure.Line}: " : string.Empty)}{failure.Message}", null, null,
                    null));
            }
        }

        var formatCheck = new FormatCheckResult(
            check.Passed,
            SysmacStStructureChecker.CheckerName,
            check.Failures.Select(f => new LadderDiagnostic(DiagnosticSeverity.Error, SysmacBackendCodes.FormatCheckFailed,
                $"{(f.Line > 0 ? $"line {f.Line}: " : string.Empty)}{f.Message}")).ToList(),
            SysmacStStructureChecker.Summarize(check));

        diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Info, SysmacBackendCodes.NotVerified,
            SysmacStudioNotices.EvidenceStatement));

        var evidence = check.Passed ? VerificationEvidence.FormatChecked : VerificationEvidence.Generated;
        var status = diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error)
            ? GenerationStatus.Failed
            : diagnostics.Any(d => d.Severity == DiagnosticSeverity.Warning)
                ? GenerationStatus.SucceededWithWarnings
                : GenerationStatus.Succeeded;

        return new GenerationResult(status, evidence, artifacts, diagnostics, outputDirectory, [formatCheck]);
    }

    /// <summary>
    /// Offline import. Exactly one file kind is read: a <b>PLCopen TC6_0201 Ladder Diagram XML</b> document, through
    /// <see cref="PlcopenLdReader"/> — the interchange format this backend's PLCopen writer targets for the Sysmac profile.
    /// Native Sysmac containers (<c>.smc2</c>/<c>.oem</c>) and Structured Text sources are OMRON-proprietary or one-way and are
    /// rejected with <see cref="SysmacBackendCodes.ImportUnsupported"/> instead of being guessed at.
    /// <para>
    /// Evidence never exceeds <see cref="VerificationEvidence.FormatChecked"/>: PLCmcp's own reader is the only parser involved
    /// and no Sysmac Studio took part, so <see cref="VerificationEvidence.Imported"/> is unreachable here.
    /// </para>
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="path"/> is null, empty or whitespace.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public async Task<LadderImportResult> ImportAsync(string path, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        cancellationToken.ThrowIfCancellationRequested();

        var extension = Path.GetExtension(path);
        if (SysmacNativeExtensions.Contains(extension))
        {
            return ImportFailed(SysmacBackendCodes.ImportUnsupported, path,
                $"'{Path.GetFileName(path)}' is a native Sysmac Studio project/export container ({extension}), which is proprietary " +
                "and undocumented offline: PLCmcp has no verified reader for it and refuses to guess at the logic inside. " +
                "Nothing was read. Export the program to a PLCopen TC6_0201 LD XML document instead.",
                "Native Sysmac project/export import is unsupported; nothing was read.");
        }

        if (StructuredTextExtensions.Contains(extension))
        {
            return ImportFailed(SysmacBackendCodes.ImportUnsupported, path,
                $"'{Path.GetFileName(path)}' is Structured Text source ({extension}). This backend generates ST but has no ST -> ladder " +
                "reverse conversion, and reverse-translating text back into networks would invent structure the text does not carry. " +
                "Nothing was read. Import a PLCopen TC6_0201 LD XML document instead.",
                "Structured Text import is unsupported; nothing was read.");
        }

        if (!File.Exists(path))
        {
            return ImportFailed(SysmacBackendCodes.ImportFileMissing, path,
                $"Import file not found: '{path}'.",
                $"Import failed: '{path}' does not exist.");
        }

        byte[] bytes;
        try
        {
            var length = new FileInfo(path).Length;
            if (length > MaxImportBytes)
            {
                return ImportFailed(SysmacBackendCodes.ImportReadFailed, path,
                    $"'{Path.GetFileName(path)}' is {length} bytes; the import limit is {MaxImportBytes} bytes. Nothing was read, " +
                    "because parsing a document this large in memory could exhaust the process.",
                    "Import refused: the file exceeds the import size limit.");
            }

            bytes = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return ImportFailed(SysmacBackendCodes.ImportReadFailed, path,
                $"Reading '{path}' failed: {ex.Message}",
                $"Import failed: '{Path.GetFileName(path)}' could not be read.");
        }

        var read = _plcopenReader.Read(DecodeXml(bytes));
        var diagnostics = PlcopenImportGuard.Check(read);

        if (diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error))
        {
            diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Error, SysmacBackendCodes.ImportNotPlcopen,
                $"'{Path.GetFileName(path)}' is not a usable PLCopen TC6_0201 LD document; nothing was imported. " +
                "The PLCmcp reader's own BD-PLCOPEN-1xx diagnostics above say why."));
            return new LadderImportResult(false, VerificationEvidence.None, [], [], diagnostics, path,
                "Import failed: the file is not a readable PLCopen ladder document.");
        }

        if (read.Program.Networks.Count == 0)
        {
            diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Error, SysmacBackendCodes.ImportEmpty,
                $"'{Path.GetFileName(path)}' parsed as PLCopen XML but contains no ladder network (POU '{read.PouName ?? "?"}'), " +
                "so there is nothing to import into the IR."));
            return new LadderImportResult(false, VerificationEvidence.None, [], [], diagnostics, path,
                "Import failed: the document contains no ladder network.");
        }

        diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Info, SysmacBackendCodes.ImportPlcopenOnly,
            $"'{Path.GetFileName(path)}' was read as a PLCopen TC6_0201 LD document (POU '{read.PouName ?? "?"}', " +
            $"{read.Program.Networks.Count} network(s), {read.InterfaceVariables.Count} interface variable(s)) by PLCmcp's own reader. " +
            "This is an interchange file, NOT a Sysmac Studio project: task configuration, I/O map, device variables and the " +
            "Sysmac global variable table are not part of this format. Nothing was imported into Sysmac Studio and no Sysmac " +
            "compiler or controller was involved, so the evidence stops at FormatChecked. 未验证：未导入 Sysmac Studio。"));

        return new LadderImportResult(
            Success: true,
            Evidence: VerificationEvidence.FormatChecked,
            Programs: [read.Program],
            Variables: read.InterfaceVariables,
            Diagnostics: diagnostics,
            SourcePath: path,
            Summary: $"Read {read.Program.Networks.Count} network(s) and {read.InterfaceVariables.Count} variable(s) from " +
                     $"'{Path.GetFileName(path)}' (PLCopen TC6_0201 LD XML). Evidence: FormatChecked by PLCmcp's own reader only; " +
                     "not a Sysmac Studio project and not imported into Sysmac Studio.");
    }

    /// <summary>One failed <see cref="LadderImportResult"/>: no program, no variables, <see cref="VerificationEvidence.None"/>.</summary>
    private static LadderImportResult ImportFailed(string code, string path, string message, string summary)
        => new(
            Success: false,
            Evidence: VerificationEvidence.None,
            Programs: [],
            Variables: [],
            Diagnostics: [new LadderDiagnostic(DiagnosticSeverity.Error, code, message)],
            SourcePath: path ?? string.Empty,
            Summary: summary);

    /// <summary>
    /// Decodes the raw import bytes to text. XML is BOM- or declaration-encoded, so UTF-8 (with or without BOM) and UTF-16 LE/BE
    /// (BOM, or the <c>&lt;?</c> byte pattern of a BOM-less document) are honoured; anything else is read as UTF-8. A declared
    /// non-UTF encoding is NOT honoured, which surfaces as an unreadable document instead of silent mojibake in imported logic.
    /// </summary>
    private static string DecodeXml(byte[] bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return new UTF8Encoding(false).GetString(bytes, 3, bytes.Length - 3);
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes.Length >= 2 && bytes[0] == (byte)'<' && bytes[1] == 0x00)
            return Encoding.Unicode.GetString(bytes);
        if (bytes.Length >= 2 && bytes[0] == 0x00 && bytes[1] == (byte)'<')
            return Encoding.BigEndianUnicode.GetString(bytes);

        return new UTF8Encoding(false).GetString(bytes);
    }

    /// <summary>
    /// Building requires the Sysmac Studio compiler. The backend never launches vendor IDEs, so this always reports
    /// <see cref="BuildStatus.Unavailable"/> with <see cref="VerificationEvidence.Generated"/>.
    /// </summary>
    public Task<BuildJobResult> BuildAsync(GenerationResult generation, EngineeringTarget target, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(generation);
        cancellationToken.ThrowIfCancellationRequested();

        var diagnostics = new List<LadderDiagnostic>
        {
            new(DiagnosticSeverity.Warning, SysmacBackendCodes.BuildUnavailable,
                "Sysmac Studio build was not attempted: the vendor IDE provides the only Sysmac compiler, PLCmcp does not launch it and no CLI/script interface is verified."),
            new(DiagnosticSeverity.Info, SysmacBackendCodes.NotVerified, SysmacStudioNotices.EvidenceStatement)
        };

        return Task.FromResult(new BuildJobResult(
            Status: BuildStatus.Unavailable,
            Evidence: VerificationEvidence.Generated,
            ErrorCount: 0,
            WarningCount: 1,
            Diagnostics: diagnostics,
            LogPath: null,
            Summary: $"Sysmac Studio build unavailable for '{target?.ProductLine ?? "(no target)"}': no vendor compiler on this machine; {generation.Artifacts.Count} artifact(s) stay at Generated/FormatChecked. NOT compiled."));
    }

    /// <summary>
    /// Writes one artifact below <paramref name="outputDirectory"/> using the shared UTF-8 (no BOM) + LF normalisation and
    /// SHA-256 conventions of <see cref="LadderArtifactWriter"/>, but asynchronously because the artefact can be large.
    /// </summary>
    private static async Task<ArtifactResult> WriteArtifactAsync(
        string outputDirectory,
        string relativePath,
        string content,
        string kind,
        CancellationToken cancellationToken)
    {
        var safe = MakeSafeRelativePath(relativePath);
        var fullPath = Path.Combine(outputDirectory, safe);
        var bytes = LadderArtifactWriter.Utf8NoBom.GetBytes(LadderArtifactWriter.NormalizeLineEndings(content));

        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        await File.WriteAllBytesAsync(fullPath, bytes, cancellationToken).ConfigureAwait(false);

        return new ArtifactResult(kind, safe.Replace('\\', '/'), bytes.Length, LadderArtifactWriter.Sha256Hex(bytes));
    }

    /// <summary>Same containment rule as <see cref="LadderArtifactWriter"/>: relative only, never escaping the output directory.</summary>
    private static string MakeSafeRelativePath(string relativePath)
    {
        var unified = relativePath.Replace('\\', '/');
        if (Path.IsPathRooted(unified)) throw new ArgumentException($"'{relativePath}' must be relative.", nameof(relativePath));

        var parts = unified.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || parts.Any(p => p == ".."))
        {
            throw new ArgumentException($"'{relativePath}' escapes the output directory.", nameof(relativePath));
        }

        return Path.Combine(parts);
    }
}
