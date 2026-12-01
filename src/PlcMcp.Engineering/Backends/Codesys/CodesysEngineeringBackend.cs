using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using PlcMcp.Contracts.Models;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Models;
using PlcMcp.Engineering.Plcopen;
using PlcMcp.Engineering.Projects;

namespace PlcMcp.Engineering.Backends.Codesys;

/// <summary>
/// CODESYS V3 engineering backend (<see cref="VendorIdentity.Codesys"/>). Offline only: it writes a PLCopen XML
/// (TC6_0201) LD export through <see cref="PlcopenLdWriter"/> with the CODESYS <c>fileHeader</c> profile, parses that
/// artifact back with PLCmcp's own reader (<see cref="PlcopenWriteResult.LoadXml"/>) and asserts its structure.
/// Nothing here launches the CODESYS IDE/ScriptEngine, imports, compiles or downloads, so the only reachable
/// evidence levels are <see cref="VerificationEvidence.Generated"/> and <see cref="VerificationEvidence.FormatChecked"/>.
/// <para>
/// <b>Import</b> reverses the generation path with the shared <see cref="PlcopenLdReader"/>: a PLCopen XML (TC6_0201) LD
/// export is read into a <see cref="LadderProgram"/> plus its interface variables, and the reader's own
/// <c>BD-PLCOPEN-1xx</c> diagnostics are forwarded verbatim. CODESYS V3 NATIVE containers (<c>.project</c>,
/// <c>.projectarchive</c>, <c>.library</c>, <c>.compiled-library</c>, and ZIP/binary content renamed to <c>.xml</c>) are
/// NOT read — no documented offline reader exists — so they fail with <c>BD-CODESYS-010</c> instead of a guessed parse.
/// A successful import claims <see cref="VerificationEvidence.FormatChecked"/> at most: PLCmcp's own reader, never a
/// CODESYS import.
/// </para>
/// <para>
/// <b>Target options</b> read from <see cref="EngineeringTarget.Options"/> (all optional, defaults in brackets):
/// <c>OutputFileName</c> [PLCmcpExport.xml], <c>PouName</c> [Main], <c>TaskName</c> [MainTask],
/// <c>TaskInterval</c> [T#20ms], <c>TaskPriority</c> [0], <c>ConfigurationName</c> [Config0],
/// <c>ResourceName</c> [Res0], <c>ProjectName</c> [target.ProjectName], <c>CreationDateTime</c> [UTC now, ISO 8601;
/// set it to make artifact hashes reproducible].
/// </para>
/// <para>
/// Diagnostic codes (<c>BD-CODESYS-NNN</c>): <c>-001</c> target vendor mismatch, nothing generated (error);
/// <c>-002</c> unsafe/invalid <c>OutputFileName</c> option (error); <c>-003</c> artifact is not well-formed XML (error);
/// <c>-004</c> root element is not TC6_0201 <c>project</c> (error); <c>-005</c> POU count/name/body mismatch (error);
/// <c>-006</c> emitted contact/coil/block/rail count differs from the IR (error); <c>-007</c> structure check passed
/// (info); <c>-008</c> network boundaries are not recoverable from the flat LD body (info); <c>-009</c> artifact write
/// failed or timed out (error); <c>-010</c> import source is not a readable PLCopen XML export — native CODESYS V3
/// container, ZIP/binary content or a non-PLCopen document (error); <c>-011</c> import source file missing (error);
/// <c>-012</c> compile unavailable offline, no ScriptEngine launched (warning); <c>-013</c> the PLCopen writer reported
/// errors, artifact written for inspection only (warning); <c>-014</c> invalid option value, default used (warning);
/// <c>-015</c> import succeeded, POU/networks/elements/variables read back (info); <c>-016</c> import source could not be
/// read (I/O error or access denied, error); <c>-017</c> import source exceeds <see cref="MaxImportBytes"/> (error);
/// <c>-018</c> document read but it contains no ladder element (warning); <c>-019</c> the PLCopen reader reported errors,
/// nothing was imported (error). Reader-level findings keep their own <c>BD-PLCOPEN-1xx</c> codes and are forwarded as-is.
/// </para>
/// </summary>
public sealed class CodesysEngineeringBackend : ILadderEngineeringBackend
{
    public const string DiagnosticPrefix = "BD-CODESYS-";

    /// <summary>Name reported by <see cref="FormatCheckResult.Checker"/> — PLCmcp's own check, never a vendor tool.</summary>
    public const string CheckerName = "codesys-plcopen-structure";

    /// <summary>Artifact kind of the generated file (shared with the PLCopen writer).</summary>
    public const string ArtifactKind = PlcopenLdWriter.ArtifactKind;

    /// <summary>Stamped on every report this backend produces: offline generation, nothing imported/compiled/run.</summary>
    public const string Disclaimer = LadderBackendDisclaimers.Default;

    /// <summary>Default artifact file name inside the output directory.</summary>
    public const string DefaultOutputFileName = PlcopenLdWriter.DefaultFileName;

    /// <summary>Bound on the artifact write so a stalled volume cannot hang a generation request.</summary>
    public const int ArtifactWriteTimeoutMilliseconds = 30_000;

    public const string OptionOutputFileName = "OutputFileName";
    public const string OptionPouName = "PouName";
    public const string OptionTaskName = "TaskName";
    public const string OptionTaskInterval = "TaskInterval";
    public const string OptionTaskPriority = "TaskPriority";
    public const string OptionConfigurationName = "ConfigurationName";
    public const string OptionResourceName = "ResourceName";
    public const string OptionProjectName = "ProjectName";
    public const string OptionCreationDateTime = "CreationDateTime";

    /// <summary>A <see cref="LadderProgram"/> is emitted as exactly one PLCopen <c>pou</c>.</summary>
    private const int ExpectedPouCount = 1;

    /// <summary>The writer shares one left/right power rail across the whole (flat) POU body.</summary>
    private const int ExpectedRailCount = 1;

    private readonly PlcopenLdWriter _writer;
    private readonly PlcopenLdReader _reader;

    /// <summary>Writer/reader are injectable so a caller can substitute them; both default to the shared PLCopen pair.</summary>
    public CodesysEngineeringBackend(PlcopenLdWriter? writer = null, PlcopenLdReader? reader = null)
    {
        _writer = writer ?? new PlcopenLdWriter();
        _reader = reader ?? new PlcopenLdReader();
    }

    public VendorIdentity Identity => VendorIdentity.Codesys;

    public LadderBackendCapabilityReport GetCapabilities() => new(
        Identity,
        [
            new LadderBackendCapability(LadderBackendFeatures.Generate, CapabilityStatus.Supported,
                "PLCopen XML (TC6_0201) LD export via PlcopenLdWriter with the CODESYS fileHeader profile, then parsed back by PLCmcp."),
            new LadderBackendCapability(LadderBackendFeatures.Import, CapabilityStatus.Experimental,
                "Reads a PLCopen XML (TC6_0201) LD export back into the IR with PLCmcp's own PlcopenLdReader. " +
                "Native CODESYS V3 .project/.projectarchive containers are NOT read (BD-CODESYS-010); this is a reader round-trip, not a CODESYS import."),
            new LadderBackendCapability(LadderBackendFeatures.Build, CapabilityStatus.Unsupported,
                "Compilation needs the CODESYS ScriptEngine/IDE; offline this backend never launches it and returns BuildStatus.Unavailable."),
            new LadderBackendCapability(LadderBackendFeatures.Symbols, CapabilityStatus.Experimental,
                "Only the POU interface variable table is emitted; no CODESYS symbol configuration or device IO mapping is produced."),
            new LadderBackendCapability(LadderBackendFeatures.DeviceComments, CapabilityStatus.Experimental,
                "Network titles/rung comments become PLCopen comment boxes; no device comment table is produced."),
            new LadderBackendCapability(LadderBackendFeatures.ProgramText, CapabilityStatus.Unsupported,
                "LD body only; no ST/IL program text is generated.")
        ],
        ["CODESYS V3.5 SP15+ (ScriptEngine) — required for any real import/compile, not for offline generation"],
        []);

    // ---- generate ------------------------------------------------------------------------------------------------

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
        if (string.IsNullOrWhiteSpace(outputDirectory))
            throw new ArgumentException("outputDirectory is required.", nameof(outputDirectory));
        cancellationToken.ThrowIfCancellationRequested();

        var diagnostics = new List<LadderDiagnostic>();
        if (!string.Equals(target.VendorId, Identity.VendorId, StringComparison.Ordinal))
        {
            diagnostics.Add(Error("001",
                $"EngineeringTarget.VendorId '{target.VendorId}' is not '{Identity.VendorId}'; this backend generated nothing."));
            return new GenerationResult(GenerationStatus.Failed, VerificationEvidence.None, [], diagnostics, outputDirectory, []);
        }

        var options = BuildOptions(project, program, target, diagnostics, out var fileName);
        if (fileName is null)
            return new GenerationResult(GenerationStatus.Failed, VerificationEvidence.None, [], diagnostics, outputDirectory, []);

        var write = _writer.Write(program, project.Variables, options);
        diagnostics.AddRange(write.Diagnostics);
        var writerErrors = write.Diagnostics.Count(d => d.Severity == DiagnosticSeverity.Error);
        if (writerErrors > 0)
        {
            diagnostics.Add(Warning("013",
                $"The PLCopen writer reported {writerErrors} error diagnostic(s); the artifact was still written for inspection and MUST NOT be treated as a valid program."));
        }

        var artifacts = new List<ArtifactResult>();
        var bytes = LadderArtifactWriter.Utf8NoBom.GetBytes(LadderArtifactWriter.NormalizeLineEndings(write.Xml));
        var written = false;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromMilliseconds(ArtifactWriteTimeoutMilliseconds));
            var fullPath = Path.Combine(outputDirectory, fileName);
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
            await File.WriteAllBytesAsync(fullPath, bytes, timeout.Token).ConfigureAwait(false);
            written = true;
            artifacts.Add(new ArtifactResult(ArtifactKind, fileName, bytes.Length, LadderArtifactWriter.Sha256Hex(bytes)));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            diagnostics.Add(Error("009",
                $"Writing '{fileName}' did not complete within {ArtifactWriteTimeoutMilliseconds} ms; no artifact was produced."));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (IOException ex)
        {
            diagnostics.Add(Error("009", $"Writing '{fileName}' failed: {ex.Message}"));
        }
        catch (UnauthorizedAccessException ex)
        {
            diagnostics.Add(Error("009", $"Writing '{fileName}' was denied: {ex.Message}"));
        }

        var formatChecks = new List<FormatCheckResult>();
        if (written)
        {
            var check = FormatCheck(program, write.Xml);
            formatChecks.Add(check);
            // Surface the check's own findings (pass info and any error) in the generation result as well.
            diagnostics.AddRange(check.Diagnostics);
        }

        var status = diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error)
            ? GenerationStatus.Failed
            : diagnostics.Any(d => d.Severity == DiagnosticSeverity.Warning)
                ? GenerationStatus.SucceededWithWarnings
                : GenerationStatus.Succeeded;

        // Generated = bytes on disk; FormatChecked = PLCmcp parsed them back. Both are offline levels only.
        var evidence = formatChecks.Count > 0 && formatChecks[0].Passed
            ? VerificationEvidence.FormatChecked
            : VerificationEvidence.Generated;

        return new GenerationResult(status, evidence, artifacts, diagnostics, outputDirectory, formatChecks);
    }

    /// <summary>
    /// Parses <paramref name="xml"/> back with <see cref="PlcopenWriteResult.LoadXml"/> and asserts the TC6_0201 structure
    /// against <paramref name="program"/>: one <c>project</c> root, one POU with an LD body, and the number of emitted
    /// contacts/coils/blocks/rails equal to what the writer must lower the IR to. This is PLCmcp's own check, not a
    /// CODESYS import.
    /// </summary>
    public FormatCheckResult FormatCheck(LadderProgram program, string xml)
    {
        ArgumentNullException.ThrowIfNull(program);
        ArgumentNullException.ThrowIfNull(xml);

        var diagnostics = new List<LadderDiagnostic>();
        XDocument document;
        try
        {
            // Reuse the writer's own loader so reader and writer agree on well-formedness.
            document = new PlcopenWriteResult(xml, LadderArtifactWriter.Sha256Hex(xml), [], []).LoadXml();
        }
        catch (XmlException ex)
        {
            diagnostics.Add(Error("003",
                $"Artifact is not well-formed XML (line {ex.LineNumber}, position {ex.LinePosition}): {ex.Message}"));
            return Fail("Structure check FAILED: the artifact is not well-formed XML.");
        }

        var ns = XNamespace.Get(PlcopenLdWriter.TargetNamespace);
        var root = document.Root;
        if (root is null || root.Name != ns + "project")
        {
            diagnostics.Add(Error("004",
                $"Root element is '{root?.Name}' but TC6_0201 '{ns}project' is required for a CODESYS PLCopen import."));
            return Fail("Structure check FAILED: wrong root element.");
        }

        var pous = document.Descendants(ns + "pou").ToList();
        if (pous.Count != ExpectedPouCount)
        {
            diagnostics.Add(Error("005",
                $"Document contains {pous.Count} POU(s) but the IR maps to exactly {ExpectedPouCount} (one LadderProgram = one POU)."));
        }

        var bodies = pous.Select(p => (Pou: p, Body: p.Element(ns + "body")?.Element(ns + "LD"))).ToList();
        foreach (var entry in bodies.Where(b => b.Body is null))
        {
            diagnostics.Add(Error("005",
                $"POU '{entry.Pou.Attribute("name")?.Value}' has no body/LD; a CODESYS LD POU requires one."));
        }

        if (diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error) || bodies.Count == 0)
            return Fail("Structure check FAILED: POU structure does not match the IR.");

        var ld = bodies[0].Body!;

        var elements = program.Networks.SelectMany(n => n.Elements).Where(e => !IsRejectedByWriter(e)).ToList();
        var expectedContacts = elements.Count(e => e is NormallyOpenContact or NormallyClosedContact
            or PositiveEdgeContact or NegativeEdgeContact or Compare);
        var expectedCoils = elements.Count(e => e is OutputCoil or SetCoil or ResetCoil or NegatedCoil);
        var expectedBlocks = elements.Count(e => e is TimerOn or TimerOff or TimerPulse
            or CounterUp or CounterDown or CounterUpDown or Move or Arithmetic or FunctionBlockCall or Compare);

        // Direct children of the (flat) LD body: the writer nests nothing of these kinds.
        var contacts = ld.Elements(ns + "contact").Count();
        var coils = ld.Elements(ns + "coil").Count();
        var blocks = ld.Elements(ns + "block").Count();
        var leftRails = ld.Elements(ns + "leftPowerRail").Count();
        var rightRails = ld.Elements(ns + "rightPowerRail").Count();

        Expect("contact", expectedContacts, contacts);
        Expect("coil", expectedCoils, coils);
        Expect("block", expectedBlocks, blocks);
        Expect("leftPowerRail", ExpectedRailCount, leftRails);
        Expect("rightPowerRail", ExpectedRailCount, rightRails);

        if (diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error))
            return Fail("Structure check FAILED: emitted element counts do not match the IR.");

        diagnostics.Add(Info("007",
            $"PLCopen structure check passed: {pous.Count} POU, {contacts} contact(s), {coils} coil(s), {blocks} block(s), rails {leftRails}/{rightRails}."));
        diagnostics.Add(Info("008",
            $"The LD body is flat (evidence: TwinCAT/CODESYS layout), so the {program.Networks.Count} IR network(s) are not recoverable from the artifact; " +
            "network coverage was validated through rung-terminator counts only."));

        return new FormatCheckResult(true, CheckerName, diagnostics,
            $"CODESYS V3 PLCopen structure OK (PLCmcp check, not a CODESYS import): {pous.Count} POU, {contacts} contact(s), " +
            $"{coils} coil(s), {blocks} block(s), rails {leftRails}/{rightRails}.");

        void Expect(string what, int expected, int actual)
        {
            if (expected == actual) return;
            diagnostics.Add(Error("006",
                $"Emitted {actual} '{what}' element(s) but the IR lowers to {expected}; the artifact does not match the program."));
        }

        FormatCheckResult Fail(string summary) => new(false, CheckerName, diagnostics, summary);
    }

    /// <summary>Async shape of <see cref="FormatCheck"/> for callers that await every stage; the work itself is CPU-only.</summary>
    public Task<FormatCheckResult> FormatCheckAsync(LadderProgram program, string xml, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(FormatCheck(program, xml));
    }

    // ---- import ---------------------------------------------------------------------------------------------------

    /// <summary>
    /// Reads a PLCopen XML (TC6_0201) LD export back into the IR with the shared <see cref="PlcopenLdReader"/> — the inverse
    /// of what <see cref="GenerateProjectAsync"/> writes. CODESYS V3 NATIVE project containers are NOT parsed: no documented
    /// offline reader exists, so they fail with <c>BD-CODESYS-010</c> instead of a guessed parse.
    /// <para>
    /// Honest result mapping: reader errors → <see cref="LadderImportResult.Success"/> = <c>false</c>,
    /// <see cref="VerificationEvidence.None"/>, every <c>BD-PLCOPEN-1xx</c> diagnostic forwarded verbatim; reader warnings →
    /// success with the warnings forwarded; a successful read never claims more than
    /// <see cref="VerificationEvidence.FormatChecked"/> (PLCmcp's own reader, never a CODESYS import). Cancellation is real:
    /// the token is checked before the file is touched, honoured while it is read, and
    /// <see cref="OperationCanceledException"/> propagates instead of being flattened into a diagnostic.
    /// </para>
    /// </summary>
    public async Task<LadderImportResult> ImportAsync(string path, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("path is required.", nameof(path));
        cancellationToken.ThrowIfCancellationRequested();

        var diagnostics = new List<LadderDiagnostic>();

        if (!File.Exists(path))
        {
            diagnostics.Add(Error("011", $"Import source '{path}' does not exist; nothing was imported."));
            return FailedImport(path, diagnostics, "Import FAILED: source file not found.");
        }

        var extension = Path.GetExtension(path).ToLowerInvariant();
        if (Array.IndexOf(NativeContainerExtensions, extension) >= 0)
        {
            diagnostics.Add(Error("010",
                $"'{Path.GetFileName(path)}' is a CODESYS V3 native container ('{extension}'), which this offline backend " +
                "cannot read: no documented project reader is available and nothing was imported. Export the POU as " +
                "PLCopen XML (TC6_0201) and import that file instead."));
            return FailedImport(path, diagnostics,
                "Import FAILED: native CODESYS project containers are not read; export PLCopen XML instead.");
        }

        var bytes = await ReadSourceAsync(path, diagnostics, cancellationToken).ConfigureAwait(false);
        if (bytes is null)
            return FailedImport(path, diagnostics,
                $"Import FAILED: '{Path.GetFileName(path)}' could not be read; nothing was imported.");

        if (LooksLikeBinaryContainer(bytes))
        {
            diagnostics.Add(Error("010",
                $"'{Path.GetFileName(path)}' carries ZIP/binary content (a CODESYS V3 .project/.projectarchive is a binary " +
                "container), not a PLCopen XML document: nothing was imported. Export the POU as PLCopen XML and import that file."));
            return FailedImport(path, diagnostics,
                "Import FAILED: the source is a binary/ZIP container, not a PLCopen XML export; nothing was imported.");
        }

        var read = _reader.Read(DecodeSource(bytes));
        diagnostics.AddRange(PlcopenImportGuard.Check(read));

        if (diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error))
        {
            var malformed = read.Diagnostics.FirstOrDefault(d => d.Code == PlcopenLdReader.CodeMalformedDocument);
            if (malformed is not null)
            {
                diagnostics.Add(Error("010",
                    $"'{Path.GetFileName(path)}' is not a PLCopen XML (TC6_0201) export: {malformed.Message} CODESYS V3 native " +
                    ".project/.projectarchive containers need the CODESYS IDE and are not read offline."));
            }
            else
            {
                var errors = diagnostics.Count(d => d.Severity == DiagnosticSeverity.Error);
                diagnostics.Add(Error("019",
                    $"PLCmcp's PLCopen reader reported {errors} error(s) while reading '{Path.GetFileName(path)}'; " +
                    "nothing usable was imported."));
            }

            return FailedImport(path, diagnostics,
                $"Import FAILED: '{Path.GetFileName(path)}' was not read into the ladder IR (see the BD-PLCOPEN-1xx diagnostics).");
        }

        var networks = read.Program.Networks.Count;
        var elements = read.Program.Networks.Sum(n => n.Elements.Count(e => e is not (PowerRailLeft or PowerRailRight)));
        var pouName = string.IsNullOrWhiteSpace(read.PouName) ? "(unnamed POU)" : read.PouName!;

        if (elements == 0)
        {
            diagnostics.Add(Warning("018",
                $"POU '{pouName}' was read but contains no ladder element ({networks} network(s) without logic); " +
                "the imported program carries no program body."));
        }
        else
        {
            diagnostics.Add(Info("015",
                $"Read POU '{pouName}' from '{Path.GetFileName(path)}': {networks} network(s), {elements} ladder element(s), " +
                $"{read.InterfaceVariables.Count} interface variable(s). FormatChecked = PLCmcp's own PLCopen reader, NOT a CODESYS import."));
        }

        return new LadderImportResult(
            Success: true,
            Evidence: VerificationEvidence.FormatChecked,
            Programs: [read.Program],
            Variables: read.InterfaceVariables,
            Diagnostics: diagnostics,
            SourcePath: path,
            Summary: $"Import OK (FormatChecked, PLCmcp reader only): {networks} network(s), {elements} ladder element(s), " +
                     $"{read.InterfaceVariables.Count} variable(s) from POU '{pouName}'. No CODESYS import, compile or download happened.");
    }

    /// <summary>Bound on the imported source so a runaway/huge file cannot exhaust memory.</summary>
    public const int MaxImportBytes = 32 * 1024 * 1024;

    /// <summary>CODESYS V3 native containers (binary/zip): never parsed offline, always reported as <c>BD-CODESYS-010</c>.</summary>
    private static readonly string[] NativeContainerExtensions =
        [".project", ".projectarchive", ".library", ".compiled-library"];

    /// <summary>
    /// Reads the source in bounded chunks with the caller's token (real cancellation, never swallowed). I/O problems become
    /// <c>BD-CODESYS-016</c>/<c>-017</c> and <c>null</c>; cancellation propagates as <see cref="OperationCanceledException"/>.
    /// </summary>
    private static async Task<byte[]?> ReadSourceAsync(
        string path,
        List<LadderDiagnostic> diagnostics,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                bufferSize: 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            using var content = new MemoryStream();
            var chunk = new byte[64 * 1024];
            int read;
            while ((read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
            {
                if (content.Length + read > MaxImportBytes)
                {
                    diagnostics.Add(Error("017",
                        $"Import source '{Path.GetFileName(path)}' exceeds the {MaxImportBytes} byte bound and was not read; " +
                        "an exported LD document is far smaller."));
                    return null;
                }

                content.Write(chunk, 0, read);
            }

            return content.ToArray();
        }
        catch (OperationCanceledException)
        {
            throw; // cancellation is reported as cancellation, never as a parse verdict
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            diagnostics.Add(Error("016", $"Import source '{path}' could not be read: {ex.Message}"));
            return null;
        }
    }

    /// <summary>
    /// ZIP magic (<c>PK\x03\x04</c>/<c>PK\x05\x06</c>/<c>PK\x07\x08</c>, the shape of a CODESYS V3 <c>.project</c>) or NUL bytes
    /// in the header: never a PLCopen XML text document.
    /// </summary>
    private static bool LooksLikeBinaryContainer(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length >= 4 && bytes[0] == 0x50 && bytes[1] == 0x4B
            && ((bytes[2] == 0x03 && bytes[3] == 0x04)
                || (bytes[2] == 0x05 && bytes[3] == 0x06)
                || (bytes[2] == 0x07 && bytes[3] == 0x08)))
        {
            return true;
        }

        return bytes[..Math.Min(bytes.Length, 1024)].IndexOf((byte)0) >= 0;
    }

    /// <summary>Decodes the source as UTF-8 (BOM-less is what the writer emits) or UTF-16 when a BOM says so.</summary>
    private static string DecodeSource(byte[] bytes)
    {
        using var reader = new StreamReader(new MemoryStream(bytes, writable: false), Encoding.UTF8,
            detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    /// <summary>Uniform failure shape: <see cref="LadderImportResult.Success"/> = false, <see cref="VerificationEvidence.None"/>.</summary>
    private static LadderImportResult FailedImport(
        string sourcePath,
        List<LadderDiagnostic> diagnostics,
        string summary)
        => new(false, VerificationEvidence.None, [], [], diagnostics, sourcePath, summary);

    // ---- build ----------------------------------------------------------------------------------------------------

    /// <summary>No CODESYS ScriptEngine is launched offline: the result is <see cref="BuildStatus.Unavailable"/>, never a compile verdict.</summary>
    public Task<BuildJobResult> BuildAsync(GenerationResult generation, EngineeringTarget target, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(generation);
        ArgumentNullException.ThrowIfNull(target);
        cancellationToken.ThrowIfCancellationRequested();

        var diagnostics = new List<LadderDiagnostic>
        {
            Warning("012",
                "CODESYS compilation requires the CODESYS ScriptEngine/IDE, which was not launched (offline build). " +
                "BuildStatus=Unavailable: no compile result is claimed and none was observed.")
        };
        return Task.FromResult(new BuildJobResult(
            BuildStatus.Unavailable,
            VerificationEvidence.Generated,
            0,
            diagnostics.Count,
            diagnostics,
            null,
            "Compile NOT attempted (offline): no CODESYS ScriptEngine/IDE was launched on this machine."));
    }

    // ---- options --------------------------------------------------------------------------------------------------

    private PlcopenWriteOptions BuildOptions(
        EngineeringProject project,
        LadderProgram program,
        EngineeringTarget target,
        List<LadderDiagnostic> diagnostics,
        out string? fileName)
    {
        fileName = Option(target, OptionOutputFileName) ?? DefaultOutputFileName;
        if (!IsSafeFileName(fileName))
        {
            diagnostics.Add(Error("002",
                $"Option '{OptionOutputFileName}' value '{fileName}' must be a bare *.xml file name (no directory separators, no '..', no rooted path)."));
            fileName = null;
            return new PlcopenWriteOptions();
        }

        var priority = 0;
        if (Option(target, OptionTaskPriority) is { } priorityText
            && !int.TryParse(priorityText, NumberStyles.Integer, CultureInfo.InvariantCulture, out priority))
        {
            priority = 0;
            diagnostics.Add(Warning("014",
                $"Option '{OptionTaskPriority}' value '{priorityText}' is not an integer; the default 0 was used."));
        }

        var creation = DateTime.UtcNow;
        if (Option(target, OptionCreationDateTime) is { } creationText
            && !DateTime.TryParse(creationText, CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out creation))
        {
            creation = DateTime.UtcNow;
            diagnostics.Add(Warning("014",
                $"Option '{OptionCreationDateTime}' value '{creationText}' is not an ISO 8601 date/time; UTC now was used (the artifact hash will not be reproducible)."));
        }

        var projectName = Option(target, OptionProjectName)
            ?? (string.IsNullOrWhiteSpace(target.ProjectName) ? null : target.ProjectName.Trim());

        return new PlcopenWriteOptions
        {
            Profile = PlcopenProfile.Codesys,
            PouName = Option(target, OptionPouName) ?? "Main",
            TaskName = Option(target, OptionTaskName) ?? "MainTask",
            TaskInterval = Option(target, OptionTaskInterval) ?? "T#20ms",
            TaskPriority = priority,
            ConfigurationName = Option(target, OptionConfigurationName) ?? "Config0",
            ResourceName = Option(target, OptionResourceName) ?? "Res0",
            ProjectName = projectName ?? (string.IsNullOrWhiteSpace(project.ProjectId) ? program.ProgramId : project.ProjectId),
            CreationDateTime = creation
        };
    }

    private static string? Option(EngineeringTarget target, string key)
        => target.Options.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) ? value.Trim() : null;

    /// <summary>Only a bare <c>*.xml</c> name is accepted, so nothing can be written outside the output directory.</summary>
    private static bool IsSafeFileName(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return false;
        if (!fileName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)) return false;
        if (fileName.Contains('/') || fileName.Contains('\\') || fileName.Contains(':')) return false;
        if (fileName.Contains("..", StringComparison.Ordinal)) return false;
        return fileName.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;
    }

    /// <summary>
    /// Mirrors <see cref="PlcopenLdWriter"/>'s rejection rules so the expected element counts match what it emits:
    /// <see cref="VendorInstruction"/> has no PLCopen form, and a contact/coil without a variable is dropped (both with
    /// an Error diagnostic).
    /// </summary>
    private static bool IsRejectedByWriter(LadderElement element) => element switch
    {
        VendorInstruction => true,
        NormallyOpenContact or NormallyClosedContact or PositiveEdgeContact or NegativeEdgeContact
            or OutputCoil or SetCoil or ResetCoil or NegatedCoil => string.IsNullOrEmpty(element.Variable),
        _ => false
    };

    // ---- diagnostics ----------------------------------------------------------------------------------------------

    private static LadderDiagnostic Error(string suffix, string message)
        => new(DiagnosticSeverity.Error, DiagnosticPrefix + suffix, message);

    private static LadderDiagnostic Warning(string suffix, string message)
        => new(DiagnosticSeverity.Warning, DiagnosticPrefix + suffix, message);

    private static LadderDiagnostic Info(string suffix, string message)
        => new(DiagnosticSeverity.Info, DiagnosticPrefix + suffix, message);
}
