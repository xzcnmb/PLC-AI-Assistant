using System.Text.RegularExpressions;
using PlcMcp.Contracts.Models;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Models;
using PlcMcp.Engineering.Projects;
using PlcMcp.Engineering.Workers.Siemens;

namespace PlcMcp.Engineering.Backends.Siemens.Smart;

/// <summary>
/// S7-200 SMART (STEP 7-Micro/WIN SMART) ladder engineering backend.
/// <para>
/// Generation writes three files into the caller's output directory and nothing else:
/// <list type="bullet">
/// <item><c>symbols.csv</c> — the project variable table resolved to S7-200 SMART devices (addresses produced by
/// <see cref="SmartAddressAllocator"/>, validated with the Wave-0 worker's symbol guard).</item>
/// <item><c>&lt;program&gt;.awl</c> — the statement-list (STL/AWL) listing, i.e. the "ladder instruction text".</item>
/// <item><c>&lt;program&gt;.st</c> — a structured-text <b>review</b> listing (explicitly not a vendor import format).</item>
/// </list>
/// </para>
/// <para>
/// Everything is offline: no IDE is launched, no PLC is contacted, nothing is downloaded. Evidence therefore tops out at
/// <see cref="VerificationEvidence.FormatChecked"/> (PLCmcp's own <see cref="SmartStlSyntaxChecker"/> + symbol-table round
/// trip), never <see cref="VerificationEvidence.Imported"/> or higher. A STEP 7-Micro/WIN SMART V2.8 installation on
/// this machine does not change that: the backend never invokes it, so <see cref="GetCapabilities"/> keeps
/// <c>VerifiedOn</c> empty.
/// </para>
/// <para>
/// Reuse instead of duplication: address/symbol-name gates come from <see cref="SiemensSmartEngineeringWorker"/>
/// (<c>IsValidSymbolName</c>/<c>IsValidSymbolAddress</c>/<c>IsValidBlockName</c>), boolean reduction from
/// <see cref="LadderConditionGraph"/>, IEC literals from <see cref="LadderValue"/>, artifact writing/hashing from
/// <see cref="LadderArtifactWriter"/>.
/// </para>
/// </summary>
public sealed class SmartLadderEngineeringBackend : ILadderEngineeringBackend
{
    public const string SymbolTableFileName = "symbols.csv";
    public const string SymbolRoundTripCheckerName = "PLCmcp.SmartSymbolTableRoundTrip";

    private static readonly Regex UnsafeStemChars = new("[^A-Za-z0-9_-]+", RegexOptions.Compiled);

    public VendorIdentity Identity => VendorIdentity.SiemensSmart;

    public LadderBackendCapabilityReport GetCapabilities() => new(
        Identity,
        [
            new(LadderBackendFeatures.Generate, CapabilityStatus.Supported,
                "Writes symbols.csv, <program>.awl (STL) and <program>.st (review text) into the output directory."),
            new(LadderBackendFeatures.Symbols, CapabilityStatus.Supported,
                "Symbol table with Symbol,Address,DataType,Kind,Comment; addresses are PLCmcp-allocated and worker-validated."),
            new(LadderBackendFeatures.ProgramText, CapabilityStatus.Supported,
                "STL/AWL listing per network plus an ST review listing; mnemonic set documented by PLCmcp, unverified against the vendor compiler."),
            new(LadderBackendFeatures.DeviceComments, CapabilityStatus.Experimental,
                "Device-signal comments are folded into the symbol table and the review text only."),
            new(LadderBackendFeatures.Import, CapabilityStatus.Experimental,
                "Only the backend's own symbols.csv can be read back; STL bodies are not re-imported into the IR."),
            new(LadderBackendFeatures.Build, CapabilityStatus.Unsupported,
                "Compiling requires STEP 7-Micro/WIN SMART; this backend never launches it.")
        ],
        RequiredTools:
        [
            "STEP 7-Micro/WIN SMART V2.x — only needed for import/compile verification, and it was NOT invoked by this backend"
        ],
        VerifiedOn: [],
        Disclaimer: LadderBackendDisclaimers.Default);

    /// <summary>
    /// Generates the symbol table, the STL listing and the ST review text. Honours <c>target.Options</c> through
    /// <see cref="SmartBackendOptions"/> (<c>TimerTimeBaseMs</c>, <c>StringBytes</c>).
    /// </summary>
    public Task<GenerationResult> GenerateProjectAsync(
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
        var artifacts = new List<ArtifactResult>();
        var formatChecks = new List<FormatCheckResult>();

        if (!string.Equals(target.VendorId, Identity.VendorId, StringComparison.OrdinalIgnoreCase))
        {
            diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Error, SmartBackendCodes.TargetMismatch,
                $"Target vendor '{target.VendorId}' does not match this backend ('{Identity.VendorId}')."));
            return Task.FromResult(new GenerationResult(GenerationStatus.Failed, VerificationEvidence.None,
                artifacts, diagnostics, outputDirectory, formatChecks));
        }

        var options = SmartBackendOptions.FromTarget(target);
        var symbols = SmartSymbolMap.Create(project, program, options);
        diagnostics.AddRange(symbols.Diagnostics);

        Directory.CreateDirectory(outputDirectory);

        var stem = SafeFileStem(program.ProgramId);
        var symbolCsv = symbols.ToCsv();
        artifacts.Add(LadderArtifactWriter.WriteUtf8(outputDirectory, SymbolTableFileName, symbolCsv, "symbol-table"));
        formatChecks.Add(CheckSymbolRoundTrip(symbols, symbolCsv, diagnostics));

        cancellationToken.ThrowIfCancellationRequested();

        var awl = SmartStlEmitter.Emit(project, program, symbols, target);
        diagnostics.AddRange(awl.Diagnostics);
        artifacts.Add(LadderArtifactWriter.WriteUtf8(outputDirectory, stem + ".awl", awl.Text, "stl-listing"));
        formatChecks.Add(SmartStlSyntaxChecker.Check(awl.Text));

        var st = SmartStEmitter.Emit(project, program, symbols, target);
        diagnostics.AddRange(st.Diagnostics);
        artifacts.Add(LadderArtifactWriter.WriteUtf8(outputDirectory, stem + ".st", st.Text, "st-review-text"));

        cancellationToken.ThrowIfCancellationRequested();

        var hasErrors = diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error);
        var hasWarnings = diagnostics.Any(d => d.Severity == DiagnosticSeverity.Warning);
        var status = hasErrors
            ? GenerationStatus.Failed
            : hasWarnings ? GenerationStatus.SucceededWithWarnings : GenerationStatus.Succeeded;

        // FormatChecked is only claimed when PLCmcp's own readers accepted every produced file and nothing failed.
        var evidence = !hasErrors && formatChecks.Count > 0 && formatChecks.All(c => c.Passed)
            ? VerificationEvidence.FormatChecked
            : VerificationEvidence.Generated;

        return Task.FromResult(new GenerationResult(status, evidence, artifacts, diagnostics, outputDirectory, formatChecks));
    }

    /// <summary>
    /// Reads back what this backend writes. Framework-conformant for unsupported input: <c>Success = false</c> plus an
    /// error diagnostic — no vendor project (V2 <c>.smart</c>/V3 <c>.smartV3</c>) is parsed here.
    /// </summary>
    public Task<LadderImportResult> ImportAsync(string path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(path))
        {
            return Task.FromResult(FailedImport(path ?? string.Empty, SmartBackendCodes.ImportUnsupportedFormat, "Import path is required."));
        }

        if (!File.Exists(path))
        {
            return Task.FromResult(FailedImport(path, SmartBackendCodes.ImportUnsupportedFormat, $"File not found: {path}"));
        }

        var extension = Path.GetExtension(path).ToLowerInvariant();
        if (extension is ".awl" or ".st")
        {
            return Task.FromResult(FailedImport(path, SmartBackendCodes.ImportBodyUnsupported,
                "STL/ST bodies are not reconstructed into the ladder IR by this offline backend; import symbols.csv instead."));
        }

        if (extension != ".csv")
        {
            return Task.FromResult(FailedImport(path, SmartBackendCodes.ImportUnsupportedFormat,
                $"'{extension}' is not an S7-200 SMART import format for this backend; only symbols.csv is supported."));
        }

        string text;
        try
        {
            text = File.ReadAllText(path);
        }
        catch (IOException ex)
        {
            return Task.FromResult(FailedImport(path, SmartBackendCodes.ImportUnsupportedFormat, $"Cannot read '{path}': {ex.Message}"));
        }

        if (!SmartSymbolMap.TryParseCsv(text, out var entries, out var error))
        {
            return Task.FromResult(FailedImport(path, SmartBackendCodes.ImportUnsupportedFormat, $"Symbol table rejected: {error}"));
        }

        var variables = entries.Select(entry => new VariableDefinition
        {
            Name = entry.Name,
            DataType = entry.DataType,
            Kind = entry.Kind,
            Address = entry.Address,
            Comment = entry.Comment
        }).ToList();

        var diagnostics = new List<LadderDiagnostic>
        {
            new(DiagnosticSeverity.Info, SmartBackendCodes.ImportSymbolsOk,
                $"Imported {variables.Count} symbol(s) from '{Path.GetFileName(path)}'. Logic bodies are not imported.")
        };

        return Task.FromResult(new LadderImportResult(
            Success: true,
            Evidence: VerificationEvidence.FormatChecked,
            Programs: [],
            Variables: variables,
            Diagnostics: diagnostics,
            SourcePath: path,
            Summary: $"Symbol table imported: {variables.Count} variable(s); no program body was read back."));
    }

    /// <summary>Vendor compile is never attempted; the result says so instead of guessing.</summary>
    public Task<BuildJobResult> BuildAsync(GenerationResult generation, EngineeringTarget target, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(generation);
        cancellationToken.ThrowIfCancellationRequested();

        var diagnostics = new List<LadderDiagnostic>
        {
            new(DiagnosticSeverity.Info, SmartBackendCodes.BuildUnavailable,
                "No vendor build was attempted: STEP 7-Micro/WIN SMART is not driven by this backend. " +
                "Import the STL listing into the IDE and compile there to reach Imported/Compiled evidence.")
        };

        var errorCount = generation.Diagnostics.Count(d => d.Severity == DiagnosticSeverity.Error);

        return Task.FromResult(new BuildJobResult(
            Status: BuildStatus.Unavailable,
            Evidence: VerificationEvidence.Generated,
            ErrorCount: errorCount,
            WarningCount: generation.Diagnostics.Count(d => d.Severity == DiagnosticSeverity.Warning),
            Diagnostics: diagnostics,
            LogPath: null,
            Summary: $"Vendor build unavailable ({BuildStatus.Unavailable}). {LadderBackendDisclaimers.Default}"));
    }

    private static LadderImportResult FailedImport(string path, string code, string message) => new(
        Success: false,
        Evidence: VerificationEvidence.None,
        Programs: [],
        Variables: [],
        Diagnostics: [new LadderDiagnostic(DiagnosticSeverity.Error, code, message)],
        SourcePath: path,
        Summary: message);

    /// <summary>
    /// Round-trips the emitted symbol table through <see cref="SmartSymbolMap.TryParseCsv"/> and compares it row by row
    /// with the in-memory map — the format check for the symbol artifact.
    /// </summary>
    private static FormatCheckResult CheckSymbolRoundTrip(
        SmartSymbolMap symbols,
        string csv,
        List<LadderDiagnostic> diagnostics)
    {
        if (!SmartSymbolMap.TryParseCsv(csv, out var rows, out var error))
        {
            diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Error, SmartBackendCodes.SymbolRoundTripMismatch,
                $"Emitted symbol table cannot be parsed back: {error}"));
            return new FormatCheckResult(false, SymbolRoundTripCheckerName,
                [new LadderDiagnostic(DiagnosticSeverity.Error, SmartBackendCodes.SymbolRoundTripMismatch, error)],
                $"Symbol table round trip failed: {error}");
        }

        var problems = new List<LadderDiagnostic>();
        if (rows.Count != symbols.Entries.Count)
        {
            problems.Add(new LadderDiagnostic(DiagnosticSeverity.Error, SmartBackendCodes.SymbolRoundTripMismatch,
                $"Round trip returned {rows.Count} row(s) but {symbols.Entries.Count} were emitted."));
        }

        var count = Math.Min(rows.Count, symbols.Entries.Count);
        for (var i = 0; i < count; i++)
        {
            var expected = symbols.Entries[i];
            var actual = rows[i];
            if (!string.Equals(expected.Name, actual.Name, StringComparison.Ordinal)
                || !string.Equals(expected.Address, actual.Address, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(expected.DataType, actual.DataType, StringComparison.OrdinalIgnoreCase)
                || expected.Kind != actual.Kind)
            {
                problems.Add(new LadderDiagnostic(DiagnosticSeverity.Error, SmartBackendCodes.SymbolRoundTripMismatch,
                    $"Row {i + 1} changed in the round trip: emitted '{expected.Name}|{expected.Address}|{expected.DataType}|{expected.Kind}', " +
                    $"read back '{actual.Name}|{actual.Address}|{actual.DataType}|{actual.Kind}'."));
            }
        }

        diagnostics.AddRange(problems);

        return new FormatCheckResult(
            problems.Count == 0,
            SymbolRoundTripCheckerName,
            problems,
            problems.Count == 0
                ? $"Symbol table round trip OK: {rows.Count} symbol(s), addresses and types unchanged."
                : $"Symbol table round trip failed with {problems.Count} difference(s).");
    }

    /// <summary>File stem for the artifacts: the program id, reduced to characters a Siemens block name allows.</summary>
    internal static string SafeFileStem(string? programId)
    {
        var raw = string.IsNullOrWhiteSpace(programId) ? "Program" : programId.Trim();
        var stem = UnsafeStemChars.Replace(raw, "_").Trim('_', '-');
        if (stem.Length == 0) stem = "Program";
        if (stem.Length > 64) stem = stem[..64];

        // A stem that still fails the worker's block-name guard (e.g. leading digit) gets a safe prefix.
        return SiemensSmartEngineeringWorker.IsValidBlockName(stem) ? stem : "OB_" + stem;
    }

    /// <summary>Renders the capability report as a one-line-per-item text block for logs and CLI output.</summary>
    public static string DescribeCapabilities(LadderBackendCapabilityReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        var lines = new List<string>
        {
            $"{report.Identity.DisplayName} [{report.Identity.VendorId}]",
            $"Product lines: {string.Join("; ", report.Identity.ProductLines)}",
            $"Verified on: {(report.HasRealVerification ? string.Join("; ", report.VerifiedOn) : "(none — offline generation only)")}"
        };

        lines.AddRange(report.Capabilities.Select(c => $"  {c.Feature,-24} {c.Status,-12} {c.Note}".TrimEnd()));
        lines.AddRange(report.RequiredTools.Select(t => $"  requires: {t}"));
        lines.Add($"  disclaimer: {report.Disclaimer}");
        return string.Join(Environment.NewLine, lines);
    }
}
