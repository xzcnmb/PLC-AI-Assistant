using System.Text;
using PlcMcp.Contracts.Models;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Models;
using PlcMcp.Engineering.Projects;

namespace PlcMcp.Engineering.Backends.Omron.Cx;

/// <summary>
/// Omron CX-Programmer backend (CP/CJ/CS, CX-Programmer 9.x) that emits the <b>mnemonic view</b> of a
/// <see cref="LadderProgram"/>: CS/CJ device addresses (CIO/W/H/A/D/E/T/C), the LD/AND/OR/OUT instruction block scheme and
/// an address→symbol/comment table.
/// <para>
/// Evidence levels this backend can reach without a vendor tool:
/// <see cref="VerificationEvidence.Generated"/> (files written) and <see cref="VerificationEvidence.FormatChecked"/>
/// (the text was re-read by <see cref="CxMnemonicFormatChecker"/>). <b>Nothing here has been pasted into, imported by or
/// compiled with CX-Programmer</b> — see <see cref="LadderBackendDisclaimers.Default"/>.
/// </para>
/// <para>
/// Diagnostics use the <c>CX-MN-NNN</c> codes listed in <see cref="CxMnemonicCodes"/>; IR constructs that the mnemonic
/// dialect cannot express faithfully are reported as errors and their rung is omitted rather than mistranslated.
/// </para>
/// </summary>
public sealed class CxMnemonicBackend : ILadderEngineeringBackend
{
    /// <summary>Prefix of every artifact this backend writes.</summary>
    public const string ArtifactSuffix = ".cxmn";

    public VendorIdentity Identity => VendorIdentity.OmronCxProgrammer;

    public LadderBackendCapabilityReport GetCapabilities() => new(
        Identity,
        [
            new(LadderBackendFeatures.Generate,
                CapabilityStatus.Supported,
                $"Writes <program>{ArtifactSuffix}.txt, <program>{ArtifactSuffix}.symbols.csv and a README; the text is re-read by " +
                "PLCmcp's own format checker, not by CX-Programmer."),
            new(LadderBackendFeatures.ProgramText, CapabilityStatus.Supported,
                "CX-Programmer mnemonic list text: LD/LD NOT, AND/AND NOT, OR/OR NOT, AND LD/OR LD, OUT/OUT NOT, SET, RSET, " +
                "TIM, CNT, MOV, END. Edge contacts, comparison contacts, arithmetic and FB calls are rejected with a diagnostic."),
            new(LadderBackendFeatures.Symbols, CapabilityStatus.Supported,
                "Address → variable/comment table (CSV). Loading it into CX-Programmer is a manual step."),
            new(LadderBackendFeatures.DeviceComments, CapabilityStatus.Experimental,
                "Comments are carried in the symbol CSV; writing CX-Programmer device comments is not implemented."),
            new(LadderBackendFeatures.Import, CapabilityStatus.Unsupported,
                "Reading CX-Programmer project files (.cxp/.cxt/.cxp) into the IR is not implemented."),
            new(LadderBackendFeatures.Build, CapabilityStatus.Unsupported,
                "No CX-Programmer compiler or PLC is available to this process.")
        ],
        ["CX-Programmer 9.x (only for the human paste-in / compile / download steps)"],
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
        if (!string.Equals(target.VendorId, Identity.VendorId, StringComparison.OrdinalIgnoreCase))
        {
            diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Error, CxMnemonicCodes.TargetMismatch,
                $"Target vendor '{target.VendorId}' does not match this backend '{Identity.VendorId}'."));
            return Task.FromResult(new GenerationResult(
                GenerationStatus.Failed, VerificationEvidence.None, [], diagnostics, outputDirectory, []));
        }

        var symbols = CxSymbolTableBuilder.Build(project, program);
        diagnostics.AddRange(symbols.Diagnostics);

        var options = CxMnemonicOptions.FromTarget(target);
        var mnemonic = CxMnemonicWriter.Build(program, symbols.Table, options);
        diagnostics.AddRange(mnemonic.Diagnostics);

        var errorCount = diagnostics.Count(d => d.Severity == DiagnosticSeverity.Error);
        var warningCount = diagnostics.Count(d => d.Severity == DiagnosticSeverity.Warning);
        var status = errorCount > 0
            ? GenerationStatus.Failed
            : warningCount > 0 ? GenerationStatus.SucceededWithWarnings : GenerationStatus.Succeeded;

        var text = ComposeMnemonicText(project, program, target, mnemonic, status, errorCount, warningCount);
        var csv = symbols.Table.ToCsv();
        var readme = ComposeReadme(project, program, target, mnemonic, symbols.Table, status, errorCount, warningCount);

        var baseName = SafeFileName(program.ProgramId);
        var artifacts = new List<ArtifactResult>
        {
            LadderArtifactWriter.WriteUtf8(outputDirectory, $"{baseName}{ArtifactSuffix}.txt", text, "cx-mnemonic"),
            LadderArtifactWriter.WriteUtf8(outputDirectory, $"{baseName}{ArtifactSuffix}.symbols.csv", csv, "cx-symbols"),
            LadderArtifactWriter.WriteUtf8(outputDirectory, $"{baseName}{ArtifactSuffix}.README.md", readme, "doc")
        };

        var formatCheck = CxMnemonicFormatChecker.Check(text);
        if (!formatCheck.Passed)
        {
            diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Error, CxMnemonicCodes.FormatCheckFailed,
                $"The structural re-read of {baseName}{ArtifactSuffix}.txt failed: {formatCheck.Summary}"));
            status = GenerationStatus.Failed;
        }

        var evidence = formatCheck.Passed ? VerificationEvidence.FormatChecked : VerificationEvidence.Generated;
        return Task.FromResult(new GenerationResult(status, evidence, artifacts, diagnostics, outputDirectory, [formatCheck]));
    }

    public Task<LadderImportResult> ImportAsync(string path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var diagnostics = new List<LadderDiagnostic>
        {
            new(DiagnosticSeverity.Error, CxMnemonicCodes.ImportUnsupported,
                "Reading CX-Programmer projects or mnemonic listings back into the IR is not implemented by this backend.")
        };

        return Task.FromResult(new LadderImportResult(
            Success: false,
            Evidence: VerificationEvidence.Generated,
            Programs: [],
            Variables: [],
            Diagnostics: diagnostics,
            SourcePath: path ?? string.Empty,
            Summary: "Import is not implemented; nothing was read."));
    }

    public Task<BuildJobResult> BuildAsync(
        GenerationResult generation,
        EngineeringTarget target,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(generation);
        cancellationToken.ThrowIfCancellationRequested();

        var diagnostics = new List<LadderDiagnostic>
        {
            new(DiagnosticSeverity.Info, CxMnemonicCodes.BuildUnavailable,
                "CX-Programmer is not available to this process, so no compile was attempted.")
        };

        return Task.FromResult(new BuildJobResult(
            BuildStatus.Unavailable,
            VerificationEvidence.Generated,
            ErrorCount: 0,
            WarningCount: 0,
            Diagnostics: diagnostics,
            LogPath: null,
            Summary: "No vendor compiler on this machine. " + LadderBackendDisclaimers.Default));
    }

    private string ComposeMnemonicText(
        EngineeringProject project,
        LadderProgram program,
        EngineeringTarget target,
        CxMnemonicProgram mnemonic,
        GenerationStatus status,
        int errorCount,
        int warningCount)
    {
        var header = new List<string>
        {
            "// PLCmcp → CX-Programmer mnemonic list (CS/CJ/CP instruction names)",
            $"// Program   : {program.ProgramId}{(string.IsNullOrWhiteSpace(program.Title) ? string.Empty : " — " + program.Title)}",
            $"// Project   : {project.ProjectId}{(string.IsNullOrWhiteSpace(project.Title) ? string.Empty : " — " + project.Title)}",
            $"// Target    : {Identity.VendorId} / {target.ProductLine}" +
            (string.IsNullOrWhiteSpace(target.CpuType) ? string.Empty : $" / CPU {target.CpuType}"),
            "// Dialect   : LD, LD NOT, AND, AND NOT, OR, OR NOT, AND LD, OR LD, OUT, OUT NOT, SET, RSET, TIM, CNT, MOV, END",
            "// Comments  : every line starting with '//' is a comment and is not part of the instruction list",
            $"// Status    : {status} ({errorCount} error(s), {warningCount} warning(s))",
            $"// Symbols   : {SafeFileName(program.ProgramId)}{ArtifactSuffix}.symbols.csv",
            $"// Disclaimer: {LadderBackendDisclaimers.Default}"
        };

        var body = new List<string>(header) { string.Empty };
        body.AddRange(mnemonic.Lines);
        body.Add(string.Empty);
        body.Add($"// {mnemonic.RungCount} rung(s), {mnemonic.InstructionCount} instruction(s).");
        return string.Join('\n', body) + "\n";
    }

    private string ComposeReadme(
        EngineeringProject project,
        LadderProgram program,
        EngineeringTarget target,
        CxMnemonicProgram mnemonic,
        CxSymbolTable symbols,
        GenerationStatus status,
        int errorCount,
        int warningCount)
    {
        var sb = new StringBuilder();
        sb.Append("# CX-Programmer mnemonic export — ").Append(program.ProgramId).Append('\n').Append('\n');
        sb.Append("- Project: `").Append(project.ProjectId).Append("`\n");
        sb.Append("- Target: `").Append(Identity.VendorId).Append("` / `").Append(target.ProductLine).Append("`");
        if (!string.IsNullOrWhiteSpace(target.CpuType)) sb.Append(" / CPU `").Append(target.CpuType).Append('`');
        sb.Append('\n');
        sb.Append("- Status: **").Append(status).Append("** — ").Append(errorCount).Append(" error(s), ")
          .Append(warningCount).Append(" warning(s)\n");
        sb.Append("- Rungs: ").Append(mnemonic.RungCount).Append(", instructions: ").Append(mnemonic.InstructionCount).Append('\n');
        sb.Append("- Verification: `Generated` + `FormatChecked` (PLCmcp's own structural re-read). ")
          .Append("**Not imported, not compiled, not run.**\n\n");

        sb.Append("## Honest status\n\n");
        sb.Append(LadderBackendDisclaimers.Default).Append('\n').Append('\n');
        sb.Append("The instruction names, area prefixes and operand order used here follow the documented CS/CJ mnemonic ")
          .Append("instruction set. The exact text has **never been pasted into CX-Programmer** on this machine, so treat ")
          .Append("the operand layout (especially constant prefixes and comment lines) as unverified until a human compares ")
          .Append("it with CX-Programmer's own program list.\n\n");

        sb.Append("## Artifacts\n\n");
        sb.Append("- `").Append(SafeFileName(program.ProgramId)).Append(ArtifactSuffix).Append(".txt` — mnemonic listing ")
          .Append("(instruction lines plus `//` comments).\n");
        sb.Append("- `").Append(SafeFileName(program.ProgramId)).Append(ArtifactSuffix)
          .Append(".symbols.csv` — address → symbol/data type/comment table.\n\n");

        sb.Append("## Address model\n\n");
        sb.Append("| Area | Form | Bit addressable | Accepted range |\n|---|---|---|---|\n");
        sb.Append("| CIO | `0.00` (option `Cx.AddressStyle=prefixed` writes `CIO 0.00`) | yes | 0–6143 |\n");
        sb.Append("| W | `W10.03` | yes | 0–511 |\n");
        sb.Append("| H | `H0.05` | yes | 0–511 |\n");
        sb.Append("| A | `A200.11` | yes | 0–959 |\n");
        sb.Append("| D | `D100` | no | 0–32767 |\n");
        sb.Append("| E | `E0_100` | no | bank 0–12, word 0–32767 |\n");
        sb.Append("| T | `T0000` | no (TC number) | 0–4095 |\n");
        sb.Append("| C | `C0000` | no (TC number) | 0–4095 |\n\n");
        sb.Append("These ceilings are the documented CS/CJ area extents, **not** per-CPU limits: a CP1 has less CIO than a ")
          .Append("CJ2 and only CX-Programmer or the PLC itself can tell. Nothing here checks the actual CPU model.\n\n");

        sb.Append("## Option keys read from the target\n\n");
        sb.Append("| Key | Values | Default | Meaning |\n|---|---|---|---|\n");
        sb.Append("| `").Append(CxMnemonicOptions.OptionAddressStyle).Append("` | `bare` \\| `prefixed` | `bare` | CIO rendered as `0.00` or `CIO 0.00` |\n");
        sb.Append("| `").Append(CxMnemonicOptions.OptionPresetForm).Append("` | `bcd` \\| `decimal` | `bcd` | `#` or `&` prefix on the timer/counter PV |\n");
        sb.Append("| `").Append(CxMnemonicOptions.OptionEmitRungComments).Append("` | `true` \\| `false` | `true` | write `//` comment lines |\n");
        sb.Append("| `").Append(CxMnemonicOptions.OptionEmitEnd).Append("` | `true` \\| `false` | `true` | append `END` |\n");
        sb.Append("| `").Append(CxMnemonicOptions.OptionAlwaysOnAddress).Append("` | device address | unset | always-ON flag used for unconditional rungs |\n\n");

        sb.Append("## Auto-allocation pools\n\n");
        sb.Append("Variables without an address hint are allocated deterministically:\n\n");
        sb.Append("- BOOL inputs → CIO bits from `0.00`\n");
        sb.Append("- BOOL outputs → CIO bits from `100.00`\n");
        sb.Append("- other BOOL → W bits from `W0.00`\n");
        sb.Append("- INT/other words → D words from `D0` (one word per variable; no data-type sizing claim)\n");
        sb.Append("- timer instances → T numbers from `T0000`\n");
        sb.Append("- counter instances → C numbers from `C0000`\n\n");
        sb.Append("Declared addresses always win; a clash or an unparsable hint is reported as `CX-MN-103` / `CX-MN-105`.\n\n");

        sb.Append("## Symbols\n\n");
        sb.Append(symbols.Entries.Count).Append(" symbol(s): ").Append(symbols.Entries.Count(e => e.AddressWasDeclared))
          .Append(" from declared addresses, ").Append(symbols.Entries.Count(e => !e.AddressWasDeclared)).Append(" auto-allocated.\n\n");

        sb.Append("## Diagnostics of this run\n\n");
        if (mnemonic.Diagnostics.Count == 0) sb.Append("None.\n");
        else
        {
            sb.Append("| Severity | Code | Message |\n|---|---|---|\n");
            foreach (var diagnostic in mnemonic.Diagnostics)
                sb.Append("| ").Append(diagnostic.Severity).Append(" | `").Append(diagnostic.Code).Append("` | ")
                  .Append(Escape(diagnostic.Message)).Append(" |\n");
        }

        return sb.ToString();
    }

    private static string Escape(string text) => text.Replace('|', '/').Replace('\n', ' ').Replace('\r', ' ');

    /// <summary>Program id reduced to characters that are safe in an artifact file name.</summary>
    private static string SafeFileName(string? programId)
    {
        if (string.IsNullOrWhiteSpace(programId)) return "program";
        var builder = new StringBuilder(programId.Length);
        foreach (var ch in programId)
            builder.Append(char.IsLetterOrDigit(ch) || ch is '_' or '-' or '.' ? ch : '_');
        return builder.ToString();
    }
}
