using System.Globalization;
using PlcMcp.Contracts.Models;
using PlcMcp.Engineering.Backends;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Models;
using PlcMcp.Engineering.Plcopen;
using PlcMcp.Engineering.Projects;

namespace PlcMcp.Engineering.Backends.Siemens.Tia;

/// <summary>
/// Siemens TIA Portal (S7-1200 / S7-1500) engineering backend. Writes three offline artifacts per run:
/// <list type="number">
/// <item>a PLCopen XML (TC6_0201) LD document produced by <see cref="PlcopenLdWriter"/> — vendor-neutral interchange; TIA
/// Portal does NOT import this format directly, so it is archival/hand-over material only;</item>
/// <item>SCL source text produced by <see cref="TiaSclWriter"/> — the file a TIA Portal user would import as an external
/// source;</item>
/// <item>a TIA Openness (C#) import script produced by <see cref="TiaOpennessScriptWriter"/> — TEXT ONLY, never executed,
/// marked <see cref="CapabilityStatus.Experimental"/>.</item>
/// </list>
/// <para><b>Read back</b> (<see cref="ImportAsync"/>): the PLCopen TC6_0201 LD document — this backend's own or any other
/// such document — is read into the ladder IR by <see cref="PlcopenLdReader"/>. TIA Portal native inputs (SimaticML
/// exports, <c>.ap1x</c>/<c>.zap1x</c> archives) are rejected with <see cref="TiaDiagnostics.ImportNativeFormat"/>: no
/// SimaticML reader exists and the generated Openness script is never executed.</para>
/// <para><b>Honesty contract</b>: no TIA Portal installation, Openness assembly or PLC exists on the generating machine, so
/// the strongest evidence this backend can report is <see cref="VerificationEvidence.FormatChecked"/> (PLCmcp's own
/// reader accepted the PLCopen XML). <see cref="VerificationEvidence.Imported"/>, <see cref="VerificationEvidence.Compiled"/>
/// and <see cref="VerificationEvidence.VerifiedOnDevice"/> are unreachable here and never claimed;
/// <see cref="LadderBackendCapabilityReport.VerifiedOn"/> stays empty.</para>
/// <para><b>Target options</b> read from <see cref="EngineeringTarget.Options"/> (case-insensitive): <c>PouName</c>,
/// <c>TaskInterval</c> (PLCopen task interval, default <c>T#20ms</c>), <c>SclTitle</c>, <c>Author</c>,
/// <c>CreationDateTime</c> (ISO-8601, makes artifacts byte-reproducible), <c>RelativeDirectory</c> (default
/// <c>tia-portal</c>).</para>
/// <para>Diagnostic codes: <c>BD-SIEMENS-TIA-NNN</c> (see <see cref="TiaDiagnostics"/>); PLCopen writer codes
/// <para>Diagnostic codes: <c>BD-SIEMENS-TIA-NNN</c> (see <see cref="TiaDiagnostics"/>); PLCopen writer/reader codes
/// (<c>BD-PLCOPEN-NNN</c>) and IR condition codes (<c>LDR-2NN</c>) are passed through unchanged.</para>
/// </summary>
public sealed class TiaPortalEngineeringBackend : ILadderEngineeringBackend
{
    public const string PlcopenFileExtension = ".plcopen.xml";
    public const string OpennessScriptFileExtension = TiaOpennessScriptWriter.FileExtension;

    private readonly PlcopenLdWriter _plcopenWriter = new();
    private readonly PlcopenXmlParser _plcopenReader = new();
    private readonly TiaSclWriter _sclWriter = new();
    private readonly TiaOpennessScriptWriter _opennessWriter = new();
    private readonly PlcopenLdReader _plcopenLdReader = new();

    /// <summary>Hardened reader settings shared by every XML sniff/parse of this backend: no DTD, no resolver, no entity expansion.</summary>
    private static readonly System.Xml.XmlReaderSettings SafeXmlSettings = new()
    {
        DtdProcessing = System.Xml.DtdProcessing.Prohibit,
        XmlResolver = null,
        MaxCharactersFromEntities = 0
    };

    public VendorIdentity Identity => VendorIdentity.SiemensTiaPortal;

    public LadderBackendCapabilityReport GetCapabilities() => new(
        Identity: Identity,
        Capabilities:
        [
            new(LadderBackendFeatures.Generate, CapabilityStatus.Supported,
                "PLCopen TC6_0201 LD XML, SCL source text and a TIA Openness import script are written offline."),
            new(LadderBackendFeatures.ProgramText, CapabilityStatus.Supported,
                "SCL text is lowered from the IR; it was never compiled by TIA Portal."),
            new(LadderBackendFeatures.Symbols, CapabilityStatus.Supported,
                "The project variable table is exported as the SCL interface and the PLCopen POU interface."),
            new(LadderBackendFeatures.DeviceComments, CapabilityStatus.Experimental,
                "Comments are written into SCL declarations; TIA tag-comment import is unverified."),
            new(LadderBackendFeatures.Import, CapabilityStatus.Experimental,
                "PLCopen TC6_0201 LD XML (this backend's own artifact or any other TC6_0201 LD document) is read back into " +
                "the ladder IR by PLCmcp's own reader — format-level evidence only (FormatChecked). TIA-native SimaticML " +
                "exports, .ap1x/.zap1x project archives and the generated Openness script are NOT read or executed."),
            new(LadderBackendFeatures.Build, CapabilityStatus.Unsupported,
                "No TIA Portal / Openness on this machine: nothing can be imported, generated into a project or compiled.")
        ],
        RequiredTools:
        [
            "TIA Portal V16-V19 (S7-1200/1500) for import and compilation",
            "Openness assemblies (Siemens.Engineering.dll) with Openness enabled for scripted import"
        ],
        VerifiedOn: [],
        Disclaimer: LadderBackendDisclaimers.Default);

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

        var diagnostics = new List<LadderDiagnostic>();
        var artifacts = new List<ArtifactResult>();
        var formatChecks = new List<FormatCheckResult>();
        var options = ResolveOptions(target, diagnostics);
        CheckTarget(target, diagnostics);
        cancellationToken.ThrowIfCancellationRequested();
        if (diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error))
            return new GenerationResult(GenerationStatus.Failed, VerificationEvidence.None, [], diagnostics, outputDirectory, []);

        var pouName = options.ResolvePouName(program.ProgramId);
        var plcopenFile = TiaArtifactWriter.Relative(options.RelativeDirectory, pouName + PlcopenFileExtension);
        var sclFile = TiaArtifactWriter.Relative(options.RelativeDirectory, pouName + TiaSclWriter.FileExtension);
        var scriptFile = TiaArtifactWriter.Relative(options.RelativeDirectory, pouName + OpennessScriptFileExtension);

        // 1) PLCopen XML — reuse the shared TC6_0201 writer (the CODESYS profile keeps the neutral fileHeader; the only
        // alternative profiles in that writer are CODESYS and Sysmac, neither of which is "Siemens").
        var plcopen = _plcopenWriter.Write(program, project.Variables, new PlcopenWriteOptions
        {
            Profile = PlcopenProfile.Codesys,
            PouName = pouName,
            ProjectName = pouName,
            TaskInterval = options.TaskInterval,
            CreationDateTime = options.CreationDateTime
        });
        diagnostics.AddRange(plcopen.Diagnostics);
        diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Info, TiaDiagnostics.PlcopenNotNativeImport,
            "The PLCopen TC6_0201 XML artifact is interchange/archival material only: TIA Portal does not import this format " +
            "directly. Import the generated SCL source (manually or through the generated Openness script) instead."));
        artifacts.Add(await TiaArtifactWriter.WriteUtf8Async(outputDirectory, plcopenFile, plcopen.Xml,
            PlcopenLdWriter.ArtifactKind, cancellationToken).ConfigureAwait(false));

        // 2) SCL source text.
        var scl = _sclWriter.Write(project, program, options);
        diagnostics.AddRange(scl.Diagnostics);
        diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Info, TiaDiagnostics.SclInterfaceSemantics,
            "SCL VAR_INPUT/VAR_OUTPUT sections describe a function-block style interface; importing the text as a PROGRAM (OB) " +
            "requires PLC tags, a DB or a FUNCTION_BLOCK instead. Not validated against TIA Portal."));
        artifacts.Add(await TiaArtifactWriter.WriteUtf8Async(outputDirectory, sclFile, scl.Scl,
            TiaArtifactKinds.SclSource, cancellationToken).ConfigureAwait(false));

        // 3) TIA Openness import script — generated text only, never executed.
        var script = _opennessWriter.Write(project, program, target, sclFile, pouName, options);
        diagnostics.AddRange(script.Diagnostics);
        artifacts.Add(await TiaArtifactWriter.WriteUtf8Async(outputDirectory, scriptFile, script.Script,
            TiaArtifactKinds.OpennessScript, cancellationToken).ConfigureAwait(false));

        // Format checks: PLCmcp's own readers, never a vendor tool.
        var plcopenCheck = CheckPlcopenXml(plcopen.Xml, pouName);
        formatChecks.Add(plcopenCheck);
        var sclCheck = TiaSclStructureChecker.Check(scl.Scl, pouName);
        formatChecks.Add(sclCheck);
        var scriptCheck = TiaOpennessScriptChecker.Check(script.Script, Path.GetFileName(sclFile.Replace('\\', '/')));
        formatChecks.Add(scriptCheck);
        foreach (var failed in formatChecks.Where(c => !c.Passed))
            diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Error, TiaDiagnostics.PlcopenFormatCheckFailed,
                $"Format check '{failed.Checker}' failed: {failed.Summary}"));

        var hasErrors = diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error);
        var status = hasErrors
            ? GenerationStatus.Failed
            : diagnostics.Any(d => d.Severity == DiagnosticSeverity.Warning)
                ? GenerationStatus.SucceededWithWarnings
                : GenerationStatus.Succeeded;
        var evidence = plcopenCheck.Passed ? VerificationEvidence.FormatChecked : VerificationEvidence.Generated;

        return new GenerationResult(status, evidence, artifacts, diagnostics, outputDirectory, formatChecks);
    }

    /// <summary>
    /// Offline import. A PLCopen XML (TC6_0201) Ladder Diagram document — this backend's own PLCopen artifact, or any
    /// other TC6_0201 LD document — is read back into the ladder IR by PLCmcp's own <see cref="PlcopenLdReader"/>.
    /// <para>TIA Portal native inputs are deliberately NOT read: SimaticML exports and <c>.ap1x</c>/<c>.zap1x</c> project
    /// archives need TIA Portal Openness, and the generated Openness script is never executed. Those inputs are rejected
    /// with <see cref="TiaDiagnostics.ImportNativeFormat"/> instead of being guessed at.</para>
    /// <para><b>Evidence ceiling</b>: a successful read is <see cref="VerificationEvidence.FormatChecked"/> — a
    /// format-level round-trip through PLCmcp's own reader. <see cref="VerificationEvidence.Imported"/> is never claimed:
    /// no TIA Portal process was opened and no block was created in a project.</para>
    /// </summary>
    public async Task<LadderImportResult> ImportAsync(string path, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        cancellationToken.ThrowIfCancellationRequested();

        if (!File.Exists(path))
        {
            return ImportFailure(path, TiaDiagnostics.ImportFileMissing, DiagnosticSeverity.Error,
                $"Import file not found: '{path}'.",
                $"Import failed: '{path}' does not exist.");
        }

        // A TIA Portal project container is a binary archive: never read it as XML and never guess at its contents.
        if (IsTiaNativeProjectFile(path))
        {
            return ImportFailure(path, TiaDiagnostics.ImportNativeFormat, DiagnosticSeverity.Error,
                $"'{Path.GetFileName(path)}' is a TIA Portal native project archive; reading it requires TIA Portal Openness, " +
                "which is not available on this machine. Nothing was opened or imported.",
                $"Import not performed: TIA Portal native project archives ({Path.GetExtension(path)}) are not read offline.");
        }

        var text = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);

        // Root sniffing separates the three answers a caller needs: PLCopen (readable), SimaticML (native, not readable),
        // and "some other XML" (wrong file). This runs before the LD reader so native exports get an honest native message.
        var root = ReadRootElement(text);
        if (root is null)
        {
            return ImportFailure(path, TiaDiagnostics.ImportUnsupportedFormat, DiagnosticSeverity.Error,
                $"'{Path.GetFileName(path)}' is not well-formed XML, so it is neither a PLCopen TC6_0201 document nor a " +
                "SimaticML export this backend understands. Nothing was imported.",
                $"Import failed: '{Path.GetFileName(path)}' is not readable XML.");
        }

        if (!string.Equals(root.Value.LocalName, "project", StringComparison.Ordinal))
        {
            if (IsSimaticMl(root.Value))
            {
                return ImportFailure(path, TiaDiagnostics.ImportNativeFormat, DiagnosticSeverity.Error,
                    $"'{Path.GetFileName(path)}' is a TIA Portal SimaticML export (<{root.Value.LocalName}> in " +
                    $"'{root.Value.Namespace}'). Reading it requires TIA Portal Openness and no SimaticML reader exists in " +
                    "PLCmcp; nothing was imported. Export the POU as PLCopen XML TC6_0201 instead.",
                    "Import not performed: TIA native SimaticML exports are not read offline.");
            }

            return ImportFailure(path, TiaDiagnostics.ImportUnsupportedFormat, DiagnosticSeverity.Error,
                $"'{Path.GetFileName(path)}' has the root element <{root.Value.LocalName}>, not a PLCopen <project> element: " +
                "it is not a document this backend reads. Nothing was imported.",
                $"Import failed: '{Path.GetFileName(path)}' is not a PLCopen TC6_0201 document.");
        }

        var read = _plcopenLdReader.Read(text);
        var diagnostics = PlcopenImportGuard.Check(read);

        if (diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error))
        {
            return new LadderImportResult(false, VerificationEvidence.None, [], [], diagnostics, path,
                $"Import failed: PLCmcp's own PLCopen LD reader rejected '{Path.GetFileName(path)}' with " +
                $"{diagnostics.Count(d => d.Severity == DiagnosticSeverity.Error)} error(s); nothing was imported.");
        }

        if (read.Program.Networks.Count == 0)
        {
            diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Warning, TiaDiagnostics.ImportNotReversible,
                $"'{Path.GetFileName(path)}' is a valid PLCopen document (POU '{read.PouName}') but its LD body contains no " +
                "contact, coil or block, so there is no network to reconstruct into the ladder IR."));
        }

        diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Info, TiaDiagnostics.ImportPlcopenReadBack,
            $"'{Path.GetFileName(path)}' was read back into the ladder IR by PLCmcp's own PLCopen LD reader " +
            $"(POU '{read.PouName}', {read.Program.Networks.Count} network(s), {read.InterfaceVariables.Count} variable(s)). " +
            "This is a format-level read-back (FormatChecked): no TIA Portal project was opened and no block was imported there."));

        return new LadderImportResult(true, VerificationEvidence.FormatChecked,
            [read.Program], read.InterfaceVariables, diagnostics, path,
            $"Read {read.Program.Networks.Count} network(s) and {read.InterfaceVariables.Count} variable(s) from " +
            $"PLCopen XML (POU '{read.PouName}'); format-level read-back only, not a TIA Portal import.");
    }

    private static LadderImportResult ImportFailure(
        string path, string code, DiagnosticSeverity severity, string message, string summary)
        => new(false, VerificationEvidence.None, [], [],
            [new LadderDiagnostic(severity, code, message)], path, summary);

    /// <summary>TIA Portal project containers are binary archives (<c>.ap16</c>/<c>.ap17</c>/<c>.ap18</c>/<c>.ap19</c>, <c>.zap1x</c>, …).</summary>
    private static bool IsTiaNativeProjectFile(string path)
    {
        var extension = Path.GetExtension(path).ToLowerInvariant();
        var digits = extension.StartsWith(".zap", StringComparison.Ordinal) ? extension[4..]
            : extension.StartsWith(".ap", StringComparison.Ordinal) ? extension[3..]
            : null;
        return digits is { Length: > 0 } && digits.All(char.IsAsciiDigit);
    }

    /// <summary>SimaticML exports are <c>&lt;Document&gt;</c> elements in a <c>…automation/Openness…</c> namespace.</summary>
    private static bool IsSimaticMl((string LocalName, string Namespace) root)
        => root.LocalName is "Document" or "DocumentList"
           && (root.Namespace.Contains("Openness", StringComparison.OrdinalIgnoreCase)
               || root.Namespace.Contains("siemens.com", StringComparison.OrdinalIgnoreCase));

    /// <summary>Root element of <paramref name="text"/> via a safe streaming reader; <c>null</c> when the XML is malformed.</summary>
    private static (string LocalName, string Namespace)? ReadRootElement(string text)
    {
        try
        {
            using var stringReader = new StringReader(text);
            using var reader = System.Xml.XmlReader.Create(stringReader, SafeXmlSettings);
            if (reader.MoveToContent() != System.Xml.XmlNodeType.Element) return null;
            return (reader.LocalName, reader.NamespaceURI);
        }
        catch (System.Xml.XmlException)
        {
            return null;
        }
    }

    /// <summary>TIA Portal cannot be driven from this machine, so a build is honestly reported as unavailable.</summary>
    public Task<BuildJobResult> BuildAsync(GenerationResult generation, EngineeringTarget target,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(generation);
        var diagnostics = new List<LadderDiagnostic>
        {
            new(DiagnosticSeverity.Warning, TiaDiagnostics.BuildUnavailable,
                "TIA Portal (Openness / SIMATIC SDK) is not available on this machine: the generated SCL source was not imported, " +
                "not compiled and not downloaded. 未验证：未导入、未编译、未实机验证。")
        };
        return Task.FromResult(new BuildJobResult(
            BuildStatus.Unavailable,
            VerificationEvidence.Generated,
            0,
            0,
            diagnostics,
            null,
            $"Build unavailable: {generation.Artifacts.Count} artifact(s) were generated offline only; 0 vendor compile steps ran."));
    }

    // ---- helpers -------------------------------------------------------------------------------------------------

    private FormatCheckResult CheckPlcopenXml(string xml, string expectedPouName)
    {
        var diagnostics = new List<LadderDiagnostic>();
        try
        {
            var parsed = _plcopenReader.Parse(xml);
            if (!parsed.Pous.Any(p => string.Equals(p.Name, expectedPouName, StringComparison.Ordinal)))
                diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Error, TiaDiagnostics.PlcopenFormatCheckFailed,
                    $"The generated PLCopen XML does not contain a POU named '{expectedPouName}'."));
            if (parsed.Pous.Count == 0)
                diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Error, TiaDiagnostics.PlcopenFormatCheckFailed,
                    "The generated PLCopen XML contains no POU."));
            var passed = diagnostics.All(d => d.Severity != DiagnosticSeverity.Error);
            return new FormatCheckResult(passed,
                "PlcopenXmlParser (PLCmcp internal reader; format check only, NOT a vendor import)",
                diagnostics,
                passed
                    ? $"PLCopen XML parsed by PLCmcp's own reader: project '{parsed.ProjectName}', {parsed.Pous.Count} POU(s), {parsed.Symbols.Count} symbol(s). Vendor import NOT attempted."
                    : $"PLCopen XML reader check failed for '{expectedPouName}'.");
        }
        catch (Exception exception) when (exception is System.Xml.XmlException or InvalidOperationException or ArgumentException)
        {
            diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Error, TiaDiagnostics.PlcopenFormatCheckFailed,
                $"The generated PLCopen XML could not be parsed back: {exception.Message}"));
            return new FormatCheckResult(false,
                "PlcopenXmlParser (PLCmcp internal reader; format check only, NOT a vendor import)",
                diagnostics,
                "PLCopen XML reader check failed: the document did not parse.");
        }
    }

    private static TiaPortalWriteOptions ResolveOptions(EngineeringTarget target, List<LadderDiagnostic> diagnostics)
    {
        var defaults = new TiaPortalWriteOptions();
        var pouName = Read(target, "PouName");
        var taskInterval = Read(target, "TaskInterval");
        var sclTitle = Read(target, "SclTitle");
        var author = Read(target, "Author");
        var directory = Read(target, "RelativeDirectory");

        var creation = defaults.CreationDateTime;
        var rawCreation = Read(target, "CreationDateTime");
        if (rawCreation is not null &&
            !DateTime.TryParse(rawCreation, CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out creation))
        {
            creation = defaults.CreationDateTime;
            diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Warning, TiaDiagnostics.TargetOptionIgnored,
                $"Target option 'CreationDateTime' value '{rawCreation}' is not an ISO-8601 date/time; the current UTC time was used instead."));
        }

        return defaults with
        {
            PouName = pouName,
            TaskInterval = taskInterval ?? defaults.TaskInterval,
            SclTitle = sclTitle,
            Author = author ?? defaults.Author,
            CreationDateTime = creation,
            RelativeDirectory = directory ?? defaults.RelativeDirectory
        };
    }

    private static string? Read(EngineeringTarget target, string key)
        => target.Options
            .Where(kv => string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase))
            .Select(kv => kv.Value?.Trim())
            .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));

    private static void CheckTarget(EngineeringTarget target, List<LadderDiagnostic> diagnostics)
    {
        var identity = VendorIdentity.SiemensTiaPortal;
        if (!string.Equals(target.VendorId, identity.VendorId, StringComparison.OrdinalIgnoreCase))
            diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Error, TiaDiagnostics.TargetMismatch,
                $"Target vendor id '{target.VendorId}' does not match this backend's '{identity.VendorId}'; no artifacts were generated."));

        var productLine = target.ProductLine ?? string.Empty;
        if (productLine.Contains("SMART", StringComparison.OrdinalIgnoreCase))
            diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Error, TiaDiagnostics.TargetMismatch,
                $"Product line '{productLine}' looks like an S7-200 SMART target, which is served by the siemens-smart backend, not by TIA Portal."));
        else if (!productLine.Contains("TIA", StringComparison.OrdinalIgnoreCase))
            diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Warning, TiaDiagnostics.TargetMismatch,
                $"Product line '{productLine}' is not one of this backend's product lines ({string.Join(", ", identity.ProductLines)}); generated anyway."));
    }
}
