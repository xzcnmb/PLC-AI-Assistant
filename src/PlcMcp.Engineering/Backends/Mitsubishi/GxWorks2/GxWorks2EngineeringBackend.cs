using PlcMcp.Contracts.Models;
using PlcMcp.Engineering.Backends;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Models;
using PlcMcp.Engineering.Projects;

namespace PlcMcp.Engineering.Backends.Mitsubishi.GxWorks2;

/// <summary>
/// Mitsubishi GX Works2 backend: writes the two CSV tables a GX Works2 project can carry for a ladder program —
/// the device comment table (<c>Device,Comment</c>) and an instruction list (<c>Step,Instruction,Operands,Comment</c>,
/// LD/AND/OR/OUT/SET/RST/TIM/CNT family) — straight from the ladder IR.
/// <para>
/// <b>Evidence.</b> Everything here is offline generation. No GX Works2 installation and no Mitsubishi PLC exist on the
/// machine that produced the artifacts, so the strongest evidence this backend can reach is
/// <see cref="VerificationEvidence.FormatChecked"/>: the files are re-parsed by PLCmcp's own reader
/// (<see cref="GxWorks2DeviceComment.CheckFormat"/>, <see cref="GxWorks2InstructionList.CheckFormat"/>). It is NOT an
/// import, NOT a compile and NOT a device verification; <see cref="LadderBackendCapabilityReport.VerifiedOn"/> stays
/// empty and every report carries <see cref="LadderBackendDisclaimers.Default"/>.
/// </para>
/// <para>
/// <b>Unverified assumptions</b> (change them via <see cref="EngineeringTarget.Options"/> once a real installation is
/// available): the accepted CSV column set/header of the GX Works2 import dialogs, the accepted file encoding
/// (artifacts are UTF-8 without BOM; Shift-JIS/ANSI was not tested), the timer time base (100 ms), the always-ON relay
/// device (<c>M8000</c> on FX, <c>SM400</c> on Q/L) and the device ranges of the target CPU family.
/// </para>
/// <para>
/// Nothing in this class launches an IDE, opens a project, connects to a PLC or writes to a device.
/// Diagnostic codes: see <see cref="GxWorks2Diagnostics"/>. Option keys: see <see cref="GxWorks2Options"/>.
/// </para>
/// </summary>
public sealed class GxWorks2EngineeringBackend : ILadderEngineeringBackend
{
    public VendorIdentity Identity => VendorIdentity.MitsubishiGxWorks2;

    public LadderBackendCapabilityReport GetCapabilities() => new(
        Identity,
        [
            new LadderBackendCapability(LadderBackendFeatures.Generate, CapabilityStatus.Supported,
                "Device comment CSV and instruction list CSV, lowered from the vendor-neutral ladder IR."),
            new LadderBackendCapability(LadderBackendFeatures.DeviceComments, CapabilityStatus.Supported,
                "Two-column 'Device,Comment' CSV built only from device addresses the project declares."),
            new LadderBackendCapability(LadderBackendFeatures.ProgramText, CapabilityStatus.Supported,
                "MELSEC instruction list CSV (LD/AND/OR/OUT/SET/RST/TIM/CNT family, comparison contacts, MOV/arithmetic)."),
            new LadderBackendCapability(LadderBackendFeatures.Symbols, CapabilityStatus.Unsupported,
                "No symbol or device-assignment table is exported; variables must carry Mitsubishi device addresses already."),
            new LadderBackendCapability(LadderBackendFeatures.Import, CapabilityStatus.Unsupported,
                "Reading a GX Works2 project or CSV export back into the IR is not implemented; only PLCmcp readback validation exists."),
            new LadderBackendCapability(LadderBackendFeatures.Build, CapabilityStatus.Unsupported,
                "GX Works2 exposes no headless build entry point this backend can drive; nothing is compiled.")
        ],
        ["GX Works2 1.x — NOT installed and NOT used on this machine (offline generation only)"],
        []);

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
        ArgumentException.ThrowIfNullOrWhiteSpace(outputDirectory);
        cancellationToken.ThrowIfCancellationRequested();

        var diagnostics = new List<LadderDiagnostic>();
        var options = GxWorks2Options.FromTarget(target, diagnostics);

        if (!string.Equals(target.VendorId, Identity.VendorId, StringComparison.OrdinalIgnoreCase))
            diagnostics.Add(GxWorks2Diagnostics.Error(GxWorks2Diagnostics.VendorMismatch,
                $"Target vendor id '{target.VendorId}' does not match this backend's identity '{Identity.VendorId}'."));

        if (!Identity.ProductLines.Any(line => string.Equals(line, target.ProductLine, StringComparison.OrdinalIgnoreCase)))
            diagnostics.Add(GxWorks2Diagnostics.Warning(GxWorks2Diagnostics.ProductLineUnknown,
                $"Product line '{target.ProductLine}' is not one of the declared product lines ({string.Join(", ", Identity.ProductLines)})."));

        var comments = GxWorks2DeviceComment.Build(project);
        diagnostics.AddRange(comments.Diagnostics);
        var instructions = GxWorks2InstructionList.Compile(program, project, options);
        diagnostics.AddRange(instructions.Diagnostics);

        cancellationToken.ThrowIfCancellationRequested();
        Directory.CreateDirectory(outputDirectory);

        var commentCsv = GxWorks2DeviceComment.ToCsv(comments, options);
        var commentArtifact = LadderArtifactWriter.WriteUtf8(outputDirectory, options.DeviceCommentFileName, commentCsv,
            GxWorks2DeviceComment.ArtifactKind);

        cancellationToken.ThrowIfCancellationRequested();

        var instructionCsv = GxWorks2InstructionList.ToCsv(instructions, options);
        var instructionArtifact = LadderArtifactWriter.WriteUtf8(outputDirectory, options.InstructionFileName, instructionCsv,
            GxWorks2InstructionList.ArtifactKind);

        var formatChecks = new List<FormatCheckResult>
        {
            GxWorks2DeviceComment.CheckFormat(commentCsv, options),
            GxWorks2InstructionList.CheckFormat(instructionCsv, options)
        };
        foreach (var check in formatChecks)
            diagnostics.AddRange(check.Diagnostics);

        var hasErrors = diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error);
        var hasWarnings = diagnostics.Any(d => d.Severity == DiagnosticSeverity.Warning);
        var status = hasErrors ? GenerationStatus.Failed
            : hasWarnings ? GenerationStatus.SucceededWithWarnings
            : GenerationStatus.Succeeded;

        // Only PLCmcp's own readback stands behind the files; never claim more than that.
        var evidence = formatChecks.All(check => check.Passed)
            ? VerificationEvidence.FormatChecked
            : VerificationEvidence.Generated;

        var result = new GenerationResult(
            status,
            evidence,
            [commentArtifact, instructionArtifact],
            diagnostics,
            Path.GetFullPath(outputDirectory),
            formatChecks);
        return Task.FromResult(result);
    }

    /// <summary>Not implemented: a GX Works2 project or CSV export is not read back into the IR. Only the readback checks exist.</summary>
    public Task<LadderImportResult> ImportAsync(string path, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        cancellationToken.ThrowIfCancellationRequested();

        var result = new LadderImportResult(
            false,
            VerificationEvidence.None,
            [],
            [],
            [
                GxWorks2Diagnostics.Error(GxWorks2Diagnostics.ImportNotImplemented,
                    "The GX Works2 backend does not import projects or CSV exports into the ladder IR. "
                    + "Use GxWorks2DeviceComment.CheckFormat / GxWorks2InstructionList.CheckFormat to validate generated files instead.")
            ],
            path,
            "Import not implemented for GX Works2; nothing was read.");
        return Task.FromResult(result);
    }

    /// <summary>Always <see cref="BuildStatus.Unavailable"/>: no GX Works2 build engine is driven and nothing was compiled.</summary>
    public Task<BuildJobResult> BuildAsync(
        GenerationResult generation,
        EngineeringTarget target,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(generation);
        ArgumentNullException.ThrowIfNull(target);
        cancellationToken.ThrowIfCancellationRequested();

        var result = new BuildJobResult(
            BuildStatus.Unavailable,
            VerificationEvidence.Generated,
            0,
            0,
            [
                GxWorks2Diagnostics.Info(GxWorks2Diagnostics.NoBuildEngine,
                    "No GX Works2 build engine was invoked; the generated CSVs were not compiled and no error count is claimed.")
            ],
            null,
            "GX Works2 build unavailable (no headless vendor build was invoked). 未编译、未验证。");
        return Task.FromResult(result);
    }
}
