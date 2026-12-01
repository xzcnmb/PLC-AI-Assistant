using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using PlcMcp.Contracts.Models;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Models;
using PlcMcp.Engineering.Projects;

namespace PlcMcp.Engineering.Backends.Mitsubishi.GxWorks3;

/// <summary>
/// Offline switch set of the GX Works3 backend. Every value is a CALLER DECLARATION, not a value read from a GX Works3
/// project: the device windows must be confirmed against the real "CPU parameter → Device" allocation before use.
/// <para>
/// Keys read from <see cref="EngineeringTarget.Options"/> (case-insensitive):
/// <c>InputDeviceStart</c>, <c>InputPoints</c>, <c>OutputDeviceStart</c>, <c>OutputPoints</c>,
/// <c>InternalBitDeviceStart</c>, <c>InternalBitPoints</c>, <c>WordDeviceStart</c>, <c>WordPoints</c>,
/// <c>TimerDeviceStart</c>, <c>TimerPoints</c>, <c>CounterDeviceStart</c>, <c>CounterPoints</c>,
/// <c>TimerBaseMs</c>, <c>MaxCommentLength</c>, <c>AlwaysOnDevice</c>. Unknown keys are reported and ignored.
/// </para>
/// </summary>
public sealed record GxWorks3BackendOptions
{
    public string InputDeviceStart { get; init; } = "X0";
    public int InputPoints { get; init; } = 1024;
    public string OutputDeviceStart { get; init; } = "Y0";
    public int OutputPoints { get; init; } = 1024;
    public string InternalBitDeviceStart { get; init; } = "M0";
    public int InternalBitPoints { get; init; } = 8192;
    public string WordDeviceStart { get; init; } = "D0";
    public int WordPoints { get; init; } = 8192;
    public string TimerDeviceStart { get; init; } = "T0";
    public int TimerPoints { get; init; } = 512;
    public string CounterDeviceStart { get; init; } = "C0";
    public int CounterPoints { get; init; } = 512;

    /// <summary>Timer time base in milliseconds used to convert an IR TIME preset into a K value (default 100 ms).</summary>
    public int TimerBaseMs { get; init; } = 100;

    /// <summary>Maximum length of a generated device comment; longer comments are shortened and reported.</summary>
    public int MaxCommentLength { get; init; } = 32;

    /// <summary>Device used for an unconditional (constant) condition. Availability on a real CPU is unverified.</summary>
    public string AlwaysOnDevice { get; init; } = "SM400";

    /// <summary>Fixed timestamp for reproducible manifests; null means "now (UTC)".</summary>
    public DateTime? TimestampUtc { get; init; }

    public static readonly IReadOnlyList<string> DocumentedTargetOptionKeys =
    [
        "InputDeviceStart", "InputPoints", "OutputDeviceStart", "OutputPoints",
        "InternalBitDeviceStart", "InternalBitPoints", "WordDeviceStart", "WordPoints",
        "TimerDeviceStart", "TimerPoints", "CounterDeviceStart", "CounterPoints",
        "TimerBaseMs", "MaxCommentLength", "AlwaysOnDevice"
    ];

    /// <summary>Applies <see cref="EngineeringTarget.Options"/> on top of these values and reports unusable/unknown keys.</summary>
    public GxWorks3BackendOptions WithTarget(EngineeringTarget target, ICollection<LadderDiagnostic> diagnostics)
    {
        if (target.Options.Count == 0) return this;
        var result = this;
        foreach (var pair in target.Options)
        {
            var key = pair.Key;
            var value = pair.Value;
            switch (key.ToUpperInvariant())
            {
                case "INPUTDEVICESTART": result = result with { InputDeviceStart = value }; break;
                case "INPUTPOINTS": result = result with { InputPoints = ParseInt(key, value, result.InputPoints, diagnostics) }; break;
                case "OUTPUTDEVICESTART": result = result with { OutputDeviceStart = value }; break;
                case "OUTPUTPOINTS": result = result with { OutputPoints = ParseInt(key, value, result.OutputPoints, diagnostics) }; break;
                case "INTERNALBITDEVICESTART": result = result with { InternalBitDeviceStart = value }; break;
                case "INTERNALBITPOINTS": result = result with { InternalBitPoints = ParseInt(key, value, result.InternalBitPoints, diagnostics) }; break;
                case "WORDDEVICESTART": result = result with { WordDeviceStart = value }; break;
                case "WORDPOINTS": result = result with { WordPoints = ParseInt(key, value, result.WordPoints, diagnostics) }; break;
                case "TIMERDEVICESTART": result = result with { TimerDeviceStart = value }; break;
                case "TIMERPOINTS": result = result with { TimerPoints = ParseInt(key, value, result.TimerPoints, diagnostics) }; break;
                case "COUNTERDEVICESTART": result = result with { CounterDeviceStart = value }; break;
                case "COUNTERPOINTS": result = result with { CounterPoints = ParseInt(key, value, result.CounterPoints, diagnostics) }; break;
                case "TIMERBASEMS": result = result with { TimerBaseMs = Math.Max(1, ParseInt(key, value, result.TimerBaseMs, diagnostics)) }; break;
                case "MAXCOMMENTLENGTH": result = result with { MaxCommentLength = Math.Max(0, ParseInt(key, value, result.MaxCommentLength, diagnostics)) }; break;
                case "ALWAYSONDEVICE": result = result with { AlwaysOnDevice = value }; break;
                default:
                    diagnostics.Add(GxWorks3DiagnosticCodes.Info(
                        GxWorks3DiagnosticCodes.IgnoredTargetOption,
                        $"Target option '{key}' is not read by the GX Works3 backend and was ignored. Documented keys: {string.Join(", ", DocumentedTargetOptionKeys)}."));
                    break;
            }
        }
        return result;
    }

    private static int ParseInt(string key, string? value, int fallback, ICollection<LadderDiagnostic> diagnostics)
    {
        if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)) return parsed;
        diagnostics.Add(GxWorks3DiagnosticCodes.Warning(
            GxWorks3DiagnosticCodes.InvalidTargetOption,
            $"Target option '{key}' has value '{value}', which is not an integer; the default '{fallback}' was used."));
        return fallback;
    }
}

/// <summary>One entry of the generated device/symbol table (also the input of <see cref="GxWorks3EngineeringBackend.ImportAsync"/>).</summary>
public sealed record GxWorks3Symbol(
    string Variable,
    string Device,
    string DeviceClass,
    string DataType,
    string Kind,
    int WordLength,
    string Source,
    string? Note);

public sealed record GxWorks3SymbolsFile(
    string SchemaVersion,
    string VendorId,
    string ProgramId,
    string Evidence,
    bool VendorToolUsed,
    IReadOnlyList<GxWorks3Symbol> Symbols)
{
    public const string CurrentSchemaVersion = "1.0";
}

public sealed record GxWorks3ManifestArtifact(string Kind, string RelativePath, long ByteLength, string Sha256);

public sealed record GxWorks3ManifestTotals(
    int Networks,
    int Rungs,
    int Instructions,
    int Variables,
    int VariablesWithDevice,
    int VariablesWithoutDevice,
    int CommentRows,
    int UnmappedElementDiagnostics);

/// <summary>
/// The honesty record of one generation run. <see cref="Evidence"/> can only ever be
/// <see cref="VerificationEvidence.Generated"/> or <see cref="VerificationEvidence.FormatChecked"/> on a machine without
/// GX Works3; the four <c>…IntoTool/…Tool</c> flags exist so a consumer can assert that nothing was imported, compiled or
/// run instead of trusting prose.
/// </summary>
public sealed record GxWorks3GenerationManifest(
    string ManifestSchemaVersion,
    string VendorId,
    string ProductLine,
    string? CpuType,
    string? Firmware,
    string ProjectName,
    string ProgramId,
    string IrSchemaVersion,
    string GeneratedAtUtc,
    string Status,
    string Evidence,
    bool VendorToolUsed,
    bool ImportedIntoTool,
    bool CompiledByVendorTool,
    bool VerifiedOnDevice,
    bool ManifestListsItself,
    string Disclaimer,
    IReadOnlyList<string> Notes,
    IReadOnlyList<GxWorks3ManifestArtifact> Artifacts,
    GxWorks3ManifestTotals Totals)
{
    public const string CurrentSchemaVersion = "1.0";
}

/// <summary>
/// Mitsubishi GX Works3 (iQ-R / FX5) engineering backend: device model (X/Y/M/L/B/S/T/ST/C/D/W/R/ZR/Z/SM/SD), device
/// assignment, device comment table (工程注释表) and MELSEC mnemonic instruction list (梯形图指令表文本).
/// <para>
/// Honest scope — this class produces offline GENERATED artifacts and never claims more:
/// </para>
/// <list type="bullet">
/// <item>No GX Works3 installation was available on the generating machine, so nothing is imported, compiled or
/// downloaded; <see cref="GenerationResult.Evidence"/> never exceeds
/// <see cref="VerificationEvidence.FormatChecked"/> (parsed back by PLCmcp's own reader) and
/// <see cref="LadderBackendCapabilityReport.VerifiedOn"/> stays EMPTY.</item>
/// <item>The device windows are caller declarations. MELSEC device RANGES, parameter settings and the accepted operand
/// forms of a given CPU are NOT verified here.</item>
/// <item>The CSV/JSON files are review artifacts with a layout defined by this backend; they are not a documented
/// GX Works3 import format.</item>
/// <item>Backend code reuses the Wave-0 layer instead of duplicating it: <see cref="ILadderEngineeringBackend"/>,
/// <see cref="LadderConditionGraph"/> (condition reduction), <see cref="LadderArtifactWriter"/> (UTF-8/LF + SHA-256),
/// <see cref="LadderValue"/> (TIME parsing) and <see cref="VendorIdentity.MitsubishiGxWorks3"/>.</item>
/// </list>
/// Diagnostic codes: <c>BD-GXW3-001</c> … <c>BD-GXW3-053</c>, see <see cref="GxWorks3DiagnosticCodes"/>.
/// </summary>
public sealed class GxWorks3EngineeringBackend : ILadderEngineeringBackend
{
    public const string DiagnosticPrefix = GxWorks3DiagnosticCodes.Prefix;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly GxWorks3BackendOptions _options;

    public GxWorks3EngineeringBackend(GxWorks3BackendOptions? options = null)
        => _options = options ?? new GxWorks3BackendOptions();

    public VendorIdentity Identity => VendorIdentity.MitsubishiGxWorks3;

    public GxWorks3BackendOptions Options => _options;

    public LadderBackendCapabilityReport GetCapabilities() => new(
        Identity,
        [
            new LadderBackendCapability(LadderBackendFeatures.Generate, CapabilityStatus.Supported,
                "Writes MELSEC mnemonic text, a device comment table and a device/symbol table for the modelled subset, offline."),
            new LadderBackendCapability(LadderBackendFeatures.DeviceComments, CapabilityStatus.Experimental,
                "工程注释表 as CSV/JSON review artifacts. The layout is PLCmcp's; it was never imported into GX Works3."),
            new LadderBackendCapability(LadderBackendFeatures.Symbols, CapabilityStatus.Supported,
                "Device assignment table (PLCmcp JSON layout) with the source of every assignment."),
            new LadderBackendCapability(LadderBackendFeatures.ProgramText, CapabilityStatus.Supported,
                "Mnemonic instruction list. Unmapped IR elements are reported (BD-GXW3-010), never guessed."),
            new LadderBackendCapability(LadderBackendFeatures.Import, CapabilityStatus.Experimental,
                "Reads PLCmcp's own GX Works3 bundle back into the IR. This is NOT a GX Works3 project/export reader."),
            new LadderBackendCapability(LadderBackendFeatures.Build, CapabilityStatus.Unsupported,
                "No offline GX Works3 compiler/CLI exists in this build; compiling requires the real IDE (not available here).")
        ],
        ["GX Works3 (iQ-R / FX5) for import, compile and download"],
        [],
        LadderBackendDisclaimers.Default);

    // ---- generate ----------------------------------------------------------------------------------------------------

    public Task<GenerationResult> GenerateProjectAsync(
        EngineeringProject project,
        LadderProgram program,
        EngineeringTarget target,
        string outputDirectory,
        CancellationToken cancellationToken = default)
    {
        if (project is null) throw new ArgumentNullException(nameof(project));
        if (program is null) throw new ArgumentNullException(nameof(program));
        if (target is null) throw new ArgumentNullException(nameof(target));
        if (string.IsNullOrWhiteSpace(outputDirectory)) throw new ArgumentException("outputDirectory is required.", nameof(outputDirectory));
        cancellationToken.ThrowIfCancellationRequested();

        var diagnostics = new List<LadderDiagnostic>();
        if (!string.Equals(target.VendorId, Identity.VendorId, StringComparison.OrdinalIgnoreCase))
        {
            diagnostics.Add(GxWorks3DiagnosticCodes.Error(
                GxWorks3DiagnosticCodes.TargetVendorMismatch,
                $"Target vendor id '{target.VendorId}' does not belong to this backend ('{Identity.VendorId}'); nothing was generated."));
            return Task.FromResult(new GenerationResult(GenerationStatus.Failed, VerificationEvidence.None, [], diagnostics, outputDirectory, []));
        }

        if (!string.Equals(program.SchemaVersion, LadderIrSchema.Version, StringComparison.Ordinal))
        {
            diagnostics.Add(GxWorks3DiagnosticCodes.Warning(
                GxWorks3DiagnosticCodes.SchemaVersionMismatch,
                $"Ladder program schema '{program.SchemaVersion}' differs from the supported '{LadderIrSchema.Version}'; the program was lowered anyway."));
        }

        var options = _options.WithTarget(target, diagnostics);
        var map = new GxWorks3DeviceAllocator(options).Build(project);
        diagnostics.AddRange(map.Diagnostics);

        var comments = GxWorks3DeviceCommentTable.Build(map.Map, project.Variables, options);
        diagnostics.AddRange(comments.Diagnostics);

        var instructions = new GxWorks3InstructionListWriter(options).Write(program, map.Map);
        diagnostics.AddRange(instructions.Diagnostics);

        Directory.CreateDirectory(outputDirectory);
        var stem = FileStem(program.ProgramId);
        var evidenceSoFar = VerificationEvidence.Generated;
        var generatedAt = (options.TimestampUtc ?? DateTime.UtcNow).ToString("O", CultureInfo.InvariantCulture);

        var artifacts = new List<ArtifactResult>
        {
            LadderArtifactWriter.WriteUtf8(outputDirectory, stem + GxWorks3InstructionListWriter.FileNameSuffix,
                instructions.Text, GxWorks3InstructionListWriter.ArtifactKind),
            LadderArtifactWriter.WriteUtf8(outputDirectory, stem + GxWorks3DeviceCommentTable.FileNameSuffix,
                GxWorks3DeviceCommentTable.ToCsv(comments.Rows), GxWorks3DeviceCommentTable.ArtifactKind),
            LadderArtifactWriter.WriteUtf8(outputDirectory, stem + ".symbols.json",
                JsonSerializer.Serialize(BuildSymbols(program, map.Map, evidenceSoFar), JsonOptions), "melsec-symbols")
        };

        // Format checks read back the bytes that were actually written, not the in-memory strings.
        var formatChecks = new List<FormatCheckResult>
        {
            CheckInstructionList(Path.Combine(outputDirectory, artifacts[0].RelativePath), instructions),
            CheckCommentTable(Path.Combine(outputDirectory, artifacts[1].RelativePath), comments.Rows)
        };

        var evidence = formatChecks.All(c => c.Passed) ? VerificationEvidence.FormatChecked : VerificationEvidence.Generated;
        var status = diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error)
            ? GenerationStatus.Failed
            : diagnostics.Any(d => d.Severity == DiagnosticSeverity.Warning)
                ? GenerationStatus.SucceededWithWarnings
                : GenerationStatus.Succeeded;

        var manifest = new GxWorks3GenerationManifest(
            GxWorks3GenerationManifest.CurrentSchemaVersion,
            Identity.VendorId,
            target.ProductLine,
            target.CpuType,
            target.Firmware,
            target.ProjectName,
            program.ProgramId,
            program.SchemaVersion,
            generatedAt,
            status.ToString(),
            evidence.ToString(),
            VendorToolUsed: false,
            ImportedIntoTool: false,
            CompiledByVendorTool: false,
            VerifiedOnDevice: false,
            ManifestListsItself: false,
            LadderBackendDisclaimers.Default,
            [
                "Generated offline by PLCmcp; GX Works3 was not available on the generating machine.",
                "Device windows, timer time base and comment length are caller declarations, not GX Works3 CPU parameter values.",
                "The instruction list carries a sequential rung id, never a MELSEC step count.",
                "No device comment, symbol or instruction list was imported into a GX Works3 project."
            ],
            artifacts.Select(a => new GxWorks3ManifestArtifact(a.Kind, a.RelativePath, a.ByteLength, a.Sha256)).ToList(),
            new GxWorks3ManifestTotals(
                program.Networks.Count,
                instructions.Rungs.Count,
                instructions.Rungs.Sum(r => r.Instructions.Count),
                project.Variables.Count,
                map.Map.WithDevice.Count(),
                project.Variables.Count - map.Map.WithDevice.Count(),
                comments.Rows.Count,
                diagnostics.Count(d => d.Code == GxWorks3DiagnosticCodes.UnmappedElement)));

        var manifestArtifact = LadderArtifactWriter.WriteUtf8(
            outputDirectory,
            stem + ".manifest.json",
            JsonSerializer.Serialize(manifest, JsonOptions),
            "generation-manifest");
        formatChecks.Add(CheckManifest(Path.Combine(outputDirectory, manifestArtifact.RelativePath), manifest, artifacts));
        artifacts.Add(manifestArtifact);

        if (!formatChecks.All(c => c.Passed)) evidence = VerificationEvidence.Generated;

        return Task.FromResult(new GenerationResult(status, evidence, artifacts, diagnostics, outputDirectory, formatChecks));
    }

    // ---- build -------------------------------------------------------------------------------------------------------

    public Task<BuildJobResult> BuildAsync(GenerationResult generation, EngineeringTarget target, CancellationToken cancellationToken = default)
    {
        if (generation is null) throw new ArgumentNullException(nameof(generation));
        if (target is null) throw new ArgumentNullException(nameof(target));
        cancellationToken.ThrowIfCancellationRequested();

        var diagnostics = new List<LadderDiagnostic>
        {
            GxWorks3DiagnosticCodes.Warning(
                GxWorks3DiagnosticCodes.BuildUnavailable,
                "GX Works3 exposes no headless offline compiler in this build and no GX Works3 is installed; no build was attempted " +
                "(BuildStatus.Unavailable, evidence stays Generated). 未编译：未使用厂商编译器验证。")
        };
        diagnostics.AddRange(generation.FormatChecks.SelectMany(c => c.Diagnostics));

        return Task.FromResult(new BuildJobResult(
            BuildStatus.Unavailable,
            VerificationEvidence.Generated,
            0,
            0,
            diagnostics,
            null,
            "No vendor compiler available: GX Works3 must compile the project on a machine with the IDE installed (unverified)."));
    }

    // ---- import ------------------------------------------------------------------------------------------------------

    public Task<LadderImportResult> ImportAsync(string path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var diagnostics = new List<LadderDiagnostic>();

        if (!TryResolveBundle(path, out var ilPath, out var symbolsPath, out var resolveError))
        {
            diagnostics.Add(GxWorks3DiagnosticCodes.Error(GxWorks3DiagnosticCodes.ImportNotABundle, resolveError!));
            return Task.FromResult(new LadderImportResult(false, VerificationEvidence.None, [], [], diagnostics, path ?? string.Empty,
                "The path is not a PLCmcp GX Works3 bundle. This backend is not a GX Works3 project reader."));
        }

        var read = GxWorks3InstructionListReader.Parse(File.ReadAllText(ilPath!));
        diagnostics.AddRange(read.Diagnostics);
        if (!read.Success || read.Document is null)
        {
            return Task.FromResult(new LadderImportResult(false, VerificationEvidence.None, [], [], diagnostics, ilPath!,
                $"The instruction list could not be read: {read.Summary}"));
        }

        if (!File.Exists(symbolsPath))
        {
            diagnostics.Add(GxWorks3DiagnosticCodes.Error(
                GxWorks3DiagnosticCodes.ImportMissingSymbols,
                $"No symbols file was found next to '{Path.GetFileName(ilPath)}' (expected '{Path.GetFileName(symbolsPath)}'); devices cannot be mapped back to variables."));
            return Task.FromResult(new LadderImportResult(false, VerificationEvidence.None, [], [], diagnostics, ilPath!,
                "The bundle has no symbols file."));
        }

        GxWorks3SymbolsFile? symbols;
        try
        {
            symbols = JsonSerializer.Deserialize<GxWorks3SymbolsFile>(File.ReadAllText(symbolsPath!), JsonOptions);
        }
        catch (JsonException ex)
        {
            diagnostics.Add(GxWorks3DiagnosticCodes.Error(GxWorks3DiagnosticCodes.ImportMissingSymbols,
                $"The symbols file '{Path.GetFileName(symbolsPath)}' is not readable JSON: {ex.Message}"));
            symbols = null;
        }
        if (symbols is null || symbols.Symbols.Count == 0)
        {
            diagnostics.Add(GxWorks3DiagnosticCodes.Error(GxWorks3DiagnosticCodes.ImportMissingSymbols,
                "The symbols file contains no symbol entries; devices cannot be mapped back to variables."));
            return Task.FromResult(new LadderImportResult(false, VerificationEvidence.None, [], [], diagnostics, ilPath!,
                "The symbols file is unusable."));
        }

        var reconstruction = Reconstruct(read.Document, symbols, diagnostics);
        diagnostics.Add(GxWorks3DiagnosticCodes.Info(
            GxWorks3DiagnosticCodes.ImportNotABundle,
            "Import read PLCmcp's own GX Works3 bundle format; no GX Works3 project file was involved."));
        var success = !diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error);
        return Task.FromResult(new LadderImportResult(
            success,
            success ? VerificationEvidence.FormatChecked : VerificationEvidence.None,
            reconstruction.Programs,
            reconstruction.Variables,
            diagnostics,
            ilPath!,
            success
                ? $"Read {reconstruction.Programs.Sum(p => p.Networks.Count)} network(s) and {reconstruction.Variables.Count} variable(s) from PLCmcp's own instruction list."
                : "The bundle could not be reconstructed into the ladder IR."));
    }

    private static bool TryResolveBundle(string? path, out string? ilPath, out string symbolsPath, out string? error)
    {
        ilPath = null;
        symbolsPath = string.Empty;
        error = null;
        if (string.IsNullOrWhiteSpace(path))
        {
            error = "No path was given.";
            return false;
        }

        if (Directory.Exists(path))
        {
            var candidates = Directory.GetFiles(path, "*" + GxWorks3InstructionListWriter.FileNameSuffix);
            if (candidates.Length != 1)
            {
                error = $"Directory '{path}' contains {candidates.Length} '*{GxWorks3InstructionListWriter.FileNameSuffix}' file(s); exactly one is required.";
                return false;
            }
            ilPath = candidates[0];
        }
        else if (File.Exists(path))
        {
            if (!path.EndsWith(GxWorks3InstructionListWriter.FileNameSuffix, StringComparison.OrdinalIgnoreCase)
                && !path.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
            {
                error = $"File '{Path.GetFileName(path)}' is not a '*{GxWorks3InstructionListWriter.FileNameSuffix}' file.";
                return false;
            }
            ilPath = path;
        }
        else
        {
            error = $"Path '{path}' does not exist.";
            return false;
        }

        var fileName = Path.GetFileName(ilPath);
        var stem = fileName.EndsWith(GxWorks3InstructionListWriter.FileNameSuffix, StringComparison.OrdinalIgnoreCase)
            ? fileName[..^GxWorks3InstructionListWriter.FileNameSuffix.Length]
            : Path.GetFileNameWithoutExtension(fileName);
        symbolsPath = Path.Combine(Path.GetDirectoryName(ilPath) ?? ".", stem + ".symbols.json");
        return true;
    }

    private sealed record ReconstructionResult(IReadOnlyList<LadderProgram> Programs, IReadOnlyList<VariableDefinition> Variables);

    /// <summary>
    /// Rebuilds a minimal IR from the mnemonic list: series contacts / comparison contacts + one terminal per rung.
    /// Parallel branches (<c>OR…</c>, <c>ANB</c>, <c>ORB</c>) cannot be expressed as a flat series chain, so they are
    /// reported as Errors instead of being flattened into something electrically different.
    /// </summary>
    private ReconstructionResult Reconstruct(GxWorks3IlDocument document, GxWorks3SymbolsFile symbols, List<LadderDiagnostic> diagnostics)
    {
        var OperandText = OperandTextFactory(symbols);
        var deviceToVariable = new Dictionary<string, GxWorks3Symbol>(StringComparer.OrdinalIgnoreCase);
        foreach (var symbol in symbols.Symbols)
        {
            if (!string.IsNullOrWhiteSpace(symbol.Device)) deviceToVariable[symbol.Device] = symbol;
        }

        var variables = new List<VariableDefinition>();
        foreach (var symbol in symbols.Symbols)
        {
            variables.Add(new VariableDefinition
            {
                Name = symbol.Variable,
                DataType = string.IsNullOrWhiteSpace(symbol.DataType) ? "BOOL" : symbol.DataType,
                Kind = Enum.TryParse<VariableKind>(symbol.Kind, ignoreCase: true, out var kind) ? kind : VariableKind.Internal,
                Address = symbol.Device,
                Comment = symbol.Note
            });
        }

        string VariableNameOf(string device)
        {
            if (deviceToVariable.TryGetValue(device, out var symbol)) return symbol.Variable;
            diagnostics.Add(GxWorks3DiagnosticCodes.Warning(
                GxWorks3DiagnosticCodes.ImportUnknownDevice,
                $"Device '{device}' has no symbol in the bundle; it was imported as a variable named after the device."));
            variables.Add(new VariableDefinition
            {
                Name = device,
                DataType = DeviceDataType(device),
                Kind = DeviceKindOf(device),
                Address = device
            });
            return device;
        }

        var networks = new List<LadderNetwork>();
        foreach (var rung in document.Rungs)
        {
            var elements = new List<LadderElement> { PowerRailLeft.Create(), PowerRailRight.Create() };
            var connections = new List<LadderConnection>();
            string? previous = null;
            var counter = 0;
            var failed = false;

            void Connect(string toId)
            {
                connections.Add(new LadderConnection(previous ?? LadderNetwork.LeftRailId, LadderElement.OutPort, toId, LadderElement.InPort));
            }

            foreach (var instruction in rung.Instructions)
            {
                var mnemonic = instruction.Mnemonic;
                var id = $"{rung.Index}_{counter++}";

                if ((mnemonic is GxWorks3Mnemonics.Or or GxWorks3Mnemonics.OrInverse or GxWorks3Mnemonics.OrRising or GxWorks3Mnemonics.OrFalling
                        or GxWorks3Mnemonics.AndBlock or GxWorks3Mnemonics.OrBlock)
                    || (mnemonic.StartsWith(GxWorks3Mnemonics.Or, StringComparison.Ordinal) && mnemonic.Length > 2))
                {
                    diagnostics.Add(GxWorks3DiagnosticCodes.Error(
                        GxWorks3DiagnosticCodes.ImportUnsupportedConstruct,
                        $"Rung {rung.Index}, line {instruction.LineNumber}: '{mnemonic}' (parallel branch / block combination) cannot be reconstructed into the ladder IR by this importer."));
                    failed = true;
                    break;
                }

                if (GxWorks3Mnemonics.IsBlockStart(mnemonic) && GxWorks3Mnemonics.IsComparisonContact(mnemonic))
                {
                    var compare = new Compare
                    {
                        Id = id,
                        Operator = GxWorks3Mnemonics.ComparisonOperatorOf(mnemonic) ?? "EQ",
                        OperandA = OperandText(instruction.Operands[0]),
                        OperandB = OperandText(instruction.Operands[1])
                    };
                    elements.Add(compare);
                    Connect(id);
                    previous = id;
                    continue;
                }

                if (GxWorks3Mnemonics.IsBlockStart(mnemonic))
                {
                    elements.Add(Contact(instruction.Mnemonic, id, VariableNameOf(instruction.Operands[0])));
                    Connect(id);
                    previous = id;
                    continue;
                }

                if (mnemonic is GxWorks3Mnemonics.And or GxWorks3Mnemonics.AndInverse or GxWorks3Mnemonics.AndRising or GxWorks3Mnemonics.AndFalling)
                {
                    elements.Add(Contact(mnemonic, id, VariableNameOf(instruction.Operands[0])));
                    Connect(id);
                    previous = id;
                    continue;
                }

                if (mnemonic.StartsWith(GxWorks3Mnemonics.And, StringComparison.Ordinal) && GxWorks3Mnemonics.IsComparisonContact(mnemonic))
                {
                    elements.Add(new Compare
                    {
                        Id = id,
                        Operator = GxWorks3Mnemonics.ComparisonOperatorOf(mnemonic) ?? "EQ",
                        OperandA = OperandText(instruction.Operands[0]),
                        OperandB = OperandText(instruction.Operands[1])
                    });
                    Connect(id);
                    previous = id;
                    continue;
                }

                if (GxWorks3Mnemonics.IsCoil(mnemonic) || GxWorks3Mnemonics.IsDataInstruction(mnemonic))
                {
                    var terminal = Terminal(instruction, id, VariableNameOf, OperandText, diagnostics, rung.Index);
                    if (terminal is null)
                    {
                        failed = true;
                        break;
                    }
                    elements.Add(terminal);
                    Connect(id);
                    previous = id;
                    continue;
                }

                diagnostics.Add(GxWorks3DiagnosticCodes.Error(
                    GxWorks3DiagnosticCodes.ImportUnsupportedConstruct,
                    $"Rung {rung.Index}, line {instruction.LineNumber}: '{mnemonic}' cannot be reconstructed into the ladder IR."));
                failed = true;
                break;
            }

            if (failed) continue;

            networks.Add(new LadderNetwork(
                $"NET_{rung.Index}",
                rung.Title,
                null,
                elements,
                connections,
                []));
        }

        var program = new LadderProgram(
            document.ProgramId ?? "ImportedProgram",
            "Imported from a PLCmcp GX Works3 bundle",
            networks);
        return new ReconstructionResult([program], variables);
    }

    private static LadderElement Contact(string mnemonic, string id, string variable) => mnemonic switch
    {
        GxWorks3Mnemonics.LoadInverse => new NormallyClosedContact { Id = id, Variable = variable },
        GxWorks3Mnemonics.LoadRising => new PositiveEdgeContact { Id = id, Variable = variable },
        GxWorks3Mnemonics.LoadFalling => new NegativeEdgeContact { Id = id, Variable = variable },
        GxWorks3Mnemonics.AndInverse => new NormallyClosedContact { Id = id, Variable = variable },
        GxWorks3Mnemonics.AndRising => new PositiveEdgeContact { Id = id, Variable = variable },
        GxWorks3Mnemonics.AndFalling => new NegativeEdgeContact { Id = id, Variable = variable },
        _ => new NormallyOpenContact { Id = id, Variable = variable }
    };

    private LadderElement? Terminal(
        GxWorks3ParsedInstruction instruction,
        string id,
        Func<string, string> variableNameOf,
        Func<string, string> operandText,
        ICollection<LadderDiagnostic> diagnostics,
        int rungIndex)
    {
        var mnemonic = instruction.Mnemonic;
        switch (mnemonic)
        {
            case GxWorks3Mnemonics.Set:
                return new SetCoil { Id = id, Variable = variableNameOf(instruction.Operands[0]) };
            case GxWorks3Mnemonics.Reset:
                return new ResetCoil { Id = id, Variable = variableNameOf(instruction.Operands[0]) };
            case GxWorks3Mnemonics.Out:
                if (instruction.Operands.Count == 2 && GxWorks3Device.TryParse(instruction.Operands[0], out var device))
                {
                    if (device.DeviceClass == GxWorks3DeviceClass.T)
                    {
                        return new TimerOn
                        {
                            Id = id,
                            Instance = variableNameOf(device.Text),
                            Preset = PresetText("T#", instruction.Operands[1], operandText)
                        };
                    }
                    if (device.DeviceClass == GxWorks3DeviceClass.C)
                    {
                        return new CounterUp
                        {
                            Id = id,
                            Instance = variableNameOf(device.Text),
                            Preset = PresetText(string.Empty, instruction.Operands[1], operandText)
                        };
                    }
                }
                return new OutputCoil { Id = id, Variable = variableNameOf(instruction.Operands[0]) };
            case GxWorks3Mnemonics.Move:
            case GxWorks3Mnemonics.DoubleMove:
                return new Move { Id = id, Source = operandText(instruction.Operands[0]), Target = variableNameOf(instruction.Operands[1]) };
            case GxWorks3Mnemonics.Add:
            case GxWorks3Mnemonics.DoubleAdd:
            case GxWorks3Mnemonics.Sub:
            case GxWorks3Mnemonics.DoubleSub:
            case GxWorks3Mnemonics.Mul:
            case GxWorks3Mnemonics.DoubleMul:
            case GxWorks3Mnemonics.Div:
            case GxWorks3Mnemonics.DoubleDiv:
                return new Arithmetic
                {
                    Id = id,
                    Operator = mnemonic.TrimStart('D'),
                    OperandA = operandText(instruction.Operands[0]),
                    OperandB = operandText(instruction.Operands[1]),
                    Target = variableNameOf(instruction.Operands[2])
                };
            default:
                diagnostics.Add(GxWorks3DiagnosticCodes.Error(
                    GxWorks3DiagnosticCodes.ImportUnsupportedConstruct,
                    $"Rung {rungIndex}: mnemonic '{mnemonic}' has no IR counterpart in this importer."));
                return null;
        }
    }

    /// <summary>Preset text of a timer/counter: <c>K</c> values are converted back to the IR form using the configured timer base.</summary>
    private string PresetText(string timePrefix, string operand, Func<string, string> operandText)
    {
        if (operand.Length > 1 && char.ToUpperInvariant(operand[0]) == 'K'
            && long.TryParse(operand[1..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value))
        {
            if (timePrefix.Length == 0) return value.ToString(CultureInfo.InvariantCulture);
            return LadderValue.FormatTime(TimeSpan.FromMilliseconds(value * Math.Max(1, _options.TimerBaseMs)));
        }
        return operand;
    }

    private static Func<string, string> OperandTextFactory(GxWorks3SymbolsFile symbols)
    {
        var deviceToVariable = symbols.Symbols
            .Where(s => !string.IsNullOrWhiteSpace(s.Device))
            .GroupBy(s => s.Device, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Variable, StringComparer.OrdinalIgnoreCase);

        return operand =>
        {
            if (operand.Length > 1)
            {
                var prefix = char.ToUpperInvariant(operand[0]);
                var body = operand[1..];
                if (prefix == 'K' && long.TryParse(body, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var k)) return k.ToString(CultureInfo.InvariantCulture);
                if (prefix == 'H' && int.TryParse(body, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var h)) return "16#" + h.ToString("X", CultureInfo.InvariantCulture);
                if (prefix == 'E' && double.TryParse(body, NumberStyles.Float, CultureInfo.InvariantCulture, out var e)) return e.ToString("0.0###############", CultureInfo.InvariantCulture);
            }
            return deviceToVariable.TryGetValue(operand, out var variable) ? variable : operand;
        };
    }

    private static string DeviceDataType(string device)
        => GxWorks3Device.TryParse(device, out var parsed) && parsed.DeviceClass switch
        {
            GxWorks3DeviceClass.T => true,
            _ => false
        }
            ? "TON"
            : GxWorks3Device.TryParse(device, out var p2) && p2.DeviceClass == GxWorks3DeviceClass.C
                ? "CTU"
                : GxWorks3Device.TryParse(device, out var p3) && p3.IsBitDevice ? "BOOL" : "INT";

    private static VariableKind DeviceKindOf(string device)
    {
        if (!GxWorks3Device.TryParse(device, out var parsed)) return VariableKind.Internal;
        return parsed.DeviceClass switch
        {
            GxWorks3DeviceClass.X => VariableKind.Input,
            GxWorks3DeviceClass.Y => VariableKind.Output,
            GxWorks3DeviceClass.T or GxWorks3DeviceClass.C => VariableKind.Instance,
            _ => VariableKind.Internal
        };
    }

    // ---- format checks -----------------------------------------------------------------------------------------------

    private static FormatCheckResult CheckInstructionList(string path, GxWorks3InstructionListResult expected)
    {
        var diagnostics = new List<LadderDiagnostic>();
        if (!File.Exists(path))
        {
            diagnostics.Add(GxWorks3DiagnosticCodes.Error(GxWorks3DiagnosticCodes.CheckInstructionListMismatch,
                $"The instruction list '{Path.GetFileName(path)}' was not written."));
            return new FormatCheckResult(false, "PLCmcp MELSEC instruction list reader", diagnostics, "Instruction list missing.");
        }

        var read = GxWorks3InstructionListReader.Parse(File.ReadAllText(path));
        diagnostics.AddRange(read.Diagnostics);
        if (!read.Success || read.Document is null)
        {
            return new FormatCheckResult(false, "PLCmcp MELSEC instruction list reader", diagnostics, read.Summary);
        }

        var document = read.Document;
        if (document.ProgramId is not null && document.DeclaredRungs is { } declared && declared != expected.Rungs.Count)
        {
            diagnostics.Add(GxWorks3DiagnosticCodes.Error(GxWorks3DiagnosticCodes.CheckInstructionListMismatch,
                $"The program directive declares {declared} rung(s) but the file contains {expected.Rungs.Count}."));
        }
        if (document.Rungs.Count != expected.Rungs.Count)
        {
            diagnostics.Add(GxWorks3DiagnosticCodes.Error(GxWorks3DiagnosticCodes.CheckInstructionListMismatch,
                $"Read back {document.Rungs.Count} rung(s) but {expected.Rungs.Count} were generated."));
        }

        var shared = Math.Min(document.Rungs.Count, expected.Rungs.Count);
        for (var i = 0; i < shared; i++)
        {
            var actual = document.Rungs[i];
            var wanted = expected.Rungs[i];
            if (actual.Index != wanted.Index)
            {
                diagnostics.Add(GxWorks3DiagnosticCodes.Error(GxWorks3DiagnosticCodes.CheckInstructionListMismatch,
                    $"Rung {i}: read back index {actual.Index} but {wanted.Index} was generated.", wanted.NetworkId, wanted.TerminalElementId));
                continue;
            }
            if (actual.Instructions.Count != wanted.Instructions.Count)
            {
                diagnostics.Add(GxWorks3DiagnosticCodes.Error(GxWorks3DiagnosticCodes.CheckInstructionListMismatch,
                    $"Rung {i}: read back {actual.Instructions.Count} instruction(s) but {wanted.Instructions.Count} were generated.", wanted.NetworkId, wanted.TerminalElementId));
                continue;
            }
            for (var j = 0; j < actual.Instructions.Count; j++)
            {
                var actualInstruction = actual.Instructions[j];
                var wantedInstruction = wanted.Instructions[j];
                if (actualInstruction.Mnemonic != wantedInstruction.Mnemonic
                    || !actualInstruction.Operands.SequenceEqual(wantedInstruction.Operands, StringComparer.Ordinal))
                {
                    diagnostics.Add(GxWorks3DiagnosticCodes.Error(GxWorks3DiagnosticCodes.CheckInstructionListMismatch,
                        $"Rung {i}, instruction {j}: read back '{actualInstruction.Mnemonic} {string.Join(' ', actualInstruction.Operands)}' " +
                        $"but '{wantedInstruction.Mnemonic} {string.Join(' ', wantedInstruction.Operands)}' was generated.",
                        wanted.NetworkId, wanted.TerminalElementId));
                }
            }
        }

        var passed = diagnostics.All(d => d.Severity != DiagnosticSeverity.Error);
        return new FormatCheckResult(passed, "PLCmcp MELSEC instruction list reader", diagnostics,
            passed
                ? $"Instruction list read back cleanly: {document.Rungs.Count} rung(s), {document.InstructionCount} instruction(s), END present."
                : $"Instruction list read back with {diagnostics.Count(d => d.Severity == DiagnosticSeverity.Error)} mismatch(es).");
    }

    private static FormatCheckResult CheckCommentTable(string path, IReadOnlyList<GxWorks3DeviceCommentRow> expected)
    {
        var diagnostics = new List<LadderDiagnostic>();
        if (!File.Exists(path))
        {
            diagnostics.Add(GxWorks3DiagnosticCodes.Error(GxWorks3DiagnosticCodes.CheckCommentTableMismatch,
                $"The device comment table '{Path.GetFileName(path)}' was not written."));
            return new FormatCheckResult(false, "PLCmcp device comment table reader", diagnostics, "Device comment table missing.");
        }

        var read = GxWorks3DeviceCommentTable.Parse(File.ReadAllText(path));
        diagnostics.AddRange(read.Diagnostics);
        if (!read.Success)
        {
            return new FormatCheckResult(false, "PLCmcp device comment table reader", diagnostics, read.Summary);
        }

        if (read.Rows.Count != expected.Count)
        {
            diagnostics.Add(GxWorks3DiagnosticCodes.Error(GxWorks3DiagnosticCodes.CheckCommentTableMismatch,
                $"Read back {read.Rows.Count} comment row(s) but {expected.Count} were generated."));
        }

        var shared = Math.Min(read.Rows.Count, expected.Count);
        for (var i = 0; i < shared; i++)
        {
            var actual = read.Rows[i];
            var wanted = expected[i];
            if (actual != wanted)
            {
                diagnostics.Add(GxWorks3DiagnosticCodes.Error(GxWorks3DiagnosticCodes.CheckCommentTableMismatch,
                    $"Comment row {i + 1}: read back '{actual.Device}/{actual.Variable}/{actual.Comment}' but '{wanted.Device}/{wanted.Variable}/{wanted.Comment}' was generated."));
            }
        }

        var devices = read.Rows.Select(r => r.Device).ToList();
        if (devices.Count != devices.Distinct(StringComparer.OrdinalIgnoreCase).Count())
        {
            diagnostics.Add(GxWorks3DiagnosticCodes.Error(GxWorks3DiagnosticCodes.CheckCommentTableMismatch,
                "The device comment table contains duplicate devices."));
        }

        var passed = diagnostics.All(d => d.Severity != DiagnosticSeverity.Error);
        return new FormatCheckResult(passed, "PLCmcp device comment table reader", diagnostics,
            passed
                ? $"Device comment table read back cleanly: {read.Rows.Count} row(s), no duplicate device."
                : $"Device comment table read back with {diagnostics.Count(d => d.Severity == DiagnosticSeverity.Error)} mismatch(es).");
    }

    private static FormatCheckResult CheckManifest(string path, GxWorks3GenerationManifest expected, IReadOnlyList<ArtifactResult> artifacts)
    {
        var diagnostics = new List<LadderDiagnostic>();
        if (!File.Exists(path))
        {
            diagnostics.Add(GxWorks3DiagnosticCodes.Error(GxWorks3DiagnosticCodes.CheckManifestMismatch,
                $"The manifest '{Path.GetFileName(path)}' was not written."));
            return new FormatCheckResult(false, "PLCmcp generation manifest reader", diagnostics, "Manifest missing.");
        }

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            var root = document.RootElement;

            void CheckString(string property, string expectedValue)
            {
                if (!root.TryGetProperty(property, out var value) || value.GetString() != expectedValue)
                {
                    diagnostics.Add(GxWorks3DiagnosticCodes.Error(GxWorks3DiagnosticCodes.CheckManifestMismatch,
                        $"Manifest property '{property}' does not equal the declared '{expectedValue}'."));
                }
            }

            void CheckFalse(string property)
            {
                if (!root.TryGetProperty(property, out var value) || value.ValueKind != JsonValueKind.False)
                {
                    diagnostics.Add(GxWorks3DiagnosticCodes.Error(GxWorks3DiagnosticCodes.CheckManifestMismatch,
                        $"Manifest property '{property}' must be false: this backend never imports, compiles or runs anything."));
                }
            }

            CheckString("vendorId", expected.VendorId);
            CheckString("status", expected.Status);
            CheckString("evidence", expected.Evidence);
            CheckFalse("vendorToolUsed");
            CheckFalse("importedIntoTool");
            CheckFalse("compiledByVendorTool");
            CheckFalse("verifiedOnDevice");
            CheckFalse("manifestListsItself");

            if (!root.TryGetProperty("disclaimer", out var disclaimer) || string.IsNullOrWhiteSpace(disclaimer.GetString()))
            {
                diagnostics.Add(GxWorks3DiagnosticCodes.Error(GxWorks3DiagnosticCodes.CheckManifestMismatch,
                    "Manifest 'disclaimer' is missing or empty."));
            }

            if (!root.TryGetProperty("artifacts", out var list) || list.ValueKind != JsonValueKind.Array)
            {
                diagnostics.Add(GxWorks3DiagnosticCodes.Error(GxWorks3DiagnosticCodes.CheckManifestMismatch,
                    "Manifest 'artifacts' is missing or not an array."));
            }
            else if (list.GetArrayLength() != artifacts.Count)
            {
                diagnostics.Add(GxWorks3DiagnosticCodes.Error(GxWorks3DiagnosticCodes.CheckManifestMismatch,
                    $"Manifest lists {list.GetArrayLength()} artifact(s) but {artifacts.Count} were written before it."));
            }
        }
        catch (JsonException ex)
        {
            diagnostics.Add(GxWorks3DiagnosticCodes.Error(GxWorks3DiagnosticCodes.CheckManifestMismatch,
                $"The manifest is not readable JSON: {ex.Message}"));
        }

        var passed = diagnostics.All(d => d.Severity != DiagnosticSeverity.Error);
        return new FormatCheckResult(passed, "PLCmcp generation manifest reader", diagnostics,
            passed
                ? "Manifest read back cleanly; honesty flags are all false and the artifact list matches."
                : "Manifest read back with mismatches.");
    }

    // ---- helpers -----------------------------------------------------------------------------------------------------

    private static GxWorks3SymbolsFile BuildSymbols(LadderProgram program, GxWorks3DeviceMap map, VerificationEvidence evidence) => new(
        GxWorks3SymbolsFile.CurrentSchemaVersion,
        VendorIdentity.MitsubishiGxWorks3.VendorId,
        program.ProgramId,
        evidence.ToString(),
        false,
        map.Bindings.Select(b => new GxWorks3Symbol(
            b.Variable,
            b.DeviceText,
            b.Device?.DeviceClass.ToString() ?? string.Empty,
            b.DataType,
            b.Kind.ToString(),
            b.WordLength,
            b.Source?.ToString() ?? "None",
            b.Note)).ToList());

    /// <summary>File stem of an artifact: ASCII letters/digits/-/_ only, bounded length, never empty.</summary>
    public static string FileStem(string? programId)
    {
        var sb = new StringBuilder();
        foreach (var ch in (programId ?? string.Empty).Trim())
        {
            if (sb.Length >= 40) break;
            sb.Append(char.IsLetterOrDigit(ch) && ch < 128 || ch is '-' or '_' ? ch : '_');
        }
        var stem = sb.ToString().Trim('_');
        return stem.Length == 0 ? "program" : stem;
    }
}
