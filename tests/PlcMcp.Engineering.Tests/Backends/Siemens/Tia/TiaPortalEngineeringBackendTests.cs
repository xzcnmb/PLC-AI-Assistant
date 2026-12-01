using System.Security.Cryptography;
using System.Text;
using PlcMcp.Contracts.Models;
using PlcMcp.Engineering.Backends;
using PlcMcp.Engineering.Backends.Siemens.Tia;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Models;
using PlcMcp.Engineering.Plcopen;
using PlcMcp.Engineering.Projects;

namespace PlcMcp.Engineering.Tests.Backends.Siemens.Tia;

/// <summary>
/// Contract tests of <see cref="TiaPortalEngineeringBackend"/>. They lock the honest artifact set (PLCopen XML + SCL +
/// Openness script text), the PLCopen writer→reader import round-trip with its failure modes (missing, malformed,
/// TIA-native, cancelled), the format-check evidence ceiling (Generated/FormatChecked only — never Imported/Compiled/
/// VerifiedOnDevice) and the block skeleton of the generated SCL. No TIA Portal exists on the test machine, so nothing
/// here asserts vendor import or compilation.
/// </summary>
public class TiaPortalEngineeringBackendTests : IDisposable
{
    private static readonly string StableTimestamp = "2025-01-01T00:00:00Z";

    private readonly string _outputDirectory = Path.Combine(
        Path.GetTempPath(), "plcmcp-tia-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_outputDirectory)) Directory.Delete(_outputDirectory, recursive: true);
        }
        catch (IOException)
        {
            // Temp cleanup must never fail a test run.
        }
        GC.SuppressFinalize(this);
    }

    // ---- sample engineering project + ladder program ----------------------------------------------------------

    private static EngineeringProject Project() => new()
    {
        ProjectId = "Proj_TiaDemo",
        Title = "PLCmcp TIA sample",
        Variables =
        [
            V("Start", "BOOL", VariableKind.Input, comment: "Cycle start button"),
            V("Stop", "BOOL", VariableKind.Input),
            V("Motor", "BOOL", VariableKind.Output),
            V("Fan", "BOOL", VariableKind.Output),
            V("Count", "INT", VariableKind.Internal, initial: "0"),
            V("Limit", "INT", VariableKind.Internal, initial: "10"),
            V("T1", "TON", VariableKind.Instance),
            V("C1", "CTU", VariableKind.Instance)
        ]
    };

    private static VariableDefinition V(string name, string dataType, VariableKind kind,
        string? initial = null, string? comment = null) => new()
    {
        Name = name,
        DataType = dataType,
        Kind = kind,
        InitialValue = initial,
        Comment = comment
    };

    private static EngineeringTarget Target() => new()
    {
        VendorId = VendorIdentity.SiemensTiaPortal.VendorId,
        ProductLine = "TIA Portal V19",
        CpuType = "CPU 1214C DC/DC/DC",
        Firmware = "V4.4",
        ProjectName = "PlcTiaDemo",
        Options = new Dictionary<string, string>
        {
            ["PouName"] = "PlcDemo",
            ["TaskInterval"] = "T#20ms",
            ["CreationDateTime"] = StableTimestamp
        }
    };

    private static LadderProgram SampleProgram()
    {
        var n1 = new LadderNetwork("N1", "Start / stop with seal-in", null,
        [
            PowerRailLeft.Create(), PowerRailRight.Create(),
            new NormallyOpenContact { Id = "c1", Variable = "Start" },
            new NormallyClosedContact { Id = "c2", Variable = "Stop" },
            new OutputCoil { Id = "m", Variable = "Motor" }
        ],
        [
            Edge(LadderNetwork.LeftRailId, "c1"), Edge("c1", "m"), Edge(LadderNetwork.LeftRailId, "c2"), Edge("c2", "m")
        ], []);

        var n2 = new LadderNetwork("N2", "Fan after 3 s", null,
        [
            PowerRailLeft.Create(), PowerRailRight.Create(),
            new NormallyOpenContact { Id = "c3", Variable = "Motor" },
            new TimerOn { Id = "t1", Instance = "T1", Preset = "T#3s" }
        ],
        [Edge(LadderNetwork.LeftRailId, "c3"), Edge("c3", "t1")], []);

        var n3 = new LadderNetwork("N3", "Count rising edges of Start", null,
        [
            PowerRailLeft.Create(), PowerRailRight.Create(),
            new PositiveEdgeContact { Id = "edge", Variable = "Start" },
            new CounterUp { Id = "cnt", Instance = "C1", Preset = "3", Reset = "Stop" }
        ],
        [Edge(LadderNetwork.LeftRailId, "edge"), Edge("edge", "cnt")], []);

        var n4 = new LadderNetwork("N4", "Reset counter when limit reached", null,
        [
            PowerRailLeft.Create(), PowerRailRight.Create(),
            new Compare { Id = "cmp", Operator = "GE", OperandA = "Count", OperandB = "Limit" },
            new Move { Id = "mv", Source = "0", Target = "Count" }
        ],
        [Edge(LadderNetwork.LeftRailId, "cmp"), Edge("cmp", "mv")], []);

        return new LadderProgram("PlcDemo", "PLCmcp sample", [n1, n2, n3, n4]);
    }

    private static LadderConnection Edge(string from, string to) => new(from, LadderElement.OutPort, to, LadderElement.InPort);

    private async Task<GenerationResult> GenerateAsync(LadderProgram? program = null, string? outputDirectory = null)
    {
        var backend = new TiaPortalEngineeringBackend();
        return await backend.GenerateProjectAsync(
            Project(),
            program ?? SampleProgram(),
            Target(),
            outputDirectory ?? _outputDirectory);
    }

    private static string ReadArtifact(string outputDirectory, GenerationResult result, string kind)
    {
        var artifact = result.Artifacts.Single(a => a.Kind == kind);
        var fullPath = Path.Combine(outputDirectory, artifact.RelativePath.Replace('/', Path.DirectorySeparatorChar));
        Assert.True(File.Exists(fullPath), $"artifact '{artifact.RelativePath}' was not written to disk");
        return File.ReadAllText(fullPath);
    }

    // ---- 1) the three artifacts exist -------------------------------------------------------------------------

    [Fact]
    public async Task Generate_writes_plcopen_scl_and_openness_script_artifacts()
    {
        var result = await GenerateAsync();

        var kinds = result.Artifacts.Select(a => a.Kind).ToList();
        Assert.Equal(3, result.Artifacts.Count);
        Assert.Contains(PlcopenLdWriter.ArtifactKind, kinds);
        Assert.Contains(TiaArtifactKinds.SclSource, kinds);
        Assert.Contains(TiaArtifactKinds.OpennessScript, kinds);

        Assert.All(result.Artifacts, artifact =>
        {
            var fullPath = Path.Combine(_outputDirectory, artifact.RelativePath.Replace('/', Path.DirectorySeparatorChar));
            Assert.True(File.Exists(fullPath), $"artifact '{artifact.RelativePath}' missing");
            var bytes = File.ReadAllBytes(fullPath);
            Assert.Equal(artifact.ByteLength, bytes.Length);
            Assert.Equal(artifact.Sha256, Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
        });

        Assert.NotEqual(GenerationStatus.Failed, result.Status);
    }

    // ---- 2) PLCopen XML passes PLCmcp's own reader ------------------------------------------------------------

    [Fact]
    public async Task Plcopen_artifact_passes_internal_format_check()
    {
        var result = await GenerateAsync();

        var check = result.FormatChecks.Single(c => c.Checker.Contains("PlcopenXmlParser", StringComparison.Ordinal));
        Assert.True(check.Passed, check.Summary);
        Assert.DoesNotContain(check.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);

        // The XML on disk must be the document that was checked, i.e. it is well-formed and carries the POU name.
        var xml = ReadArtifact(_outputDirectory, result, PlcopenLdWriter.ArtifactKind);
        var document = System.Xml.Linq.XDocument.Parse(xml);
        Assert.Equal("http://www.plcopen.org/xml/tc6_0201", document.Root!.Name.NamespaceName);
        Assert.Contains("PlcDemo", xml, StringComparison.Ordinal);

        // Evidence ceiling: offline generation can never claim more than FormatChecked.
        Assert.Equal(VerificationEvidence.FormatChecked, result.Evidence);
    }

    // ---- 3) SCL contains the PROGRAM/END_PROGRAM skeleton -----------------------------------------------------

    [Fact]
    public async Task Scl_artifact_contains_program_and_end_program()
    {
        var result = await GenerateAsync();
        var scl = ReadArtifact(_outputDirectory, result, TiaArtifactKinds.SclSource);
        var lines = scl.Replace("\r\n", "\n").Split('\n').Select(l => l.TrimEnd()).ToList();

        Assert.Contains(lines, l => l == "PROGRAM \"PlcDemo\"");
        Assert.Contains(lines, l => l == "END_PROGRAM");
        Assert.Contains(lines, l => l == "BEGIN");
        Assert.Contains(lines, l => l.StartsWith("VAR_INPUT", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.StartsWith("VAR_OUTPUT", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.Contains("Motor :=", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.Contains("T1(IN :=", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.Contains("C1(CU :=", StringComparison.Ordinal));

        var check = result.FormatChecks.Single(c => c.Checker.Contains("TiaSclStructureChecker", StringComparison.Ordinal));
        Assert.True(check.Passed, check.Summary);
    }

    [Fact]
    public async Task Scl_lowers_edge_contact_through_synthesised_trigger_instance()
    {
        var result = await GenerateAsync();
        var scl = ReadArtifact(_outputDirectory, result, TiaArtifactKinds.SclSource);

        Assert.Contains("Rt_Start : R_TRIG;", scl, StringComparison.Ordinal);
        Assert.Contains("Rt_Start(CLK := Start).Q", scl, StringComparison.Ordinal);
        Assert.Contains(result.Diagnostics, d => d.Code == TiaDiagnostics.EdgeHelperSynthesised);
    }

    // ---- 4) Openness script has an import entry point and is marked experimental -------------------------------

    [Fact]
    public async Task Openness_script_artifact_has_import_entry_point()
    {
        var result = await GenerateAsync();
        var script = ReadArtifact(_outputDirectory, result, TiaArtifactKinds.OpennessScript);

        Assert.Contains("EXPERIMENTAL", script, StringComparison.Ordinal);
        Assert.Contains("public static int Main(string[] args)", script, StringComparison.Ordinal);
        Assert.Contains("TiaPortal.GetProcesses()", script, StringComparison.Ordinal);
        Assert.Contains("ExternalSources.CreateFromFile", script, StringComparison.Ordinal);
        Assert.Contains("GenerateBlocksFromSource", script, StringComparison.Ordinal);
        Assert.Contains("PlcDemo.scl", script, StringComparison.Ordinal);

        var check = result.FormatChecks.Single(c => c.Checker.Contains("TiaOpennessScriptChecker", StringComparison.Ordinal));
        Assert.True(check.Passed, check.Summary);
    }

    // ---- 5) disclaimer / evidence honesty ---------------------------------------------------------------------

    [Fact]
    public async Task Capability_report_has_disclaimer_and_no_vendor_verification()
    {
        var backend = new TiaPortalEngineeringBackend();
        var report = backend.GetCapabilities();

        Assert.False(string.IsNullOrWhiteSpace(report.Disclaimer));
        Assert.Equal(LadderBackendDisclaimers.Default, report.Disclaimer);
        Assert.Empty(report.VerifiedOn);
        Assert.False(report.HasRealVerification);
        Assert.Equal(VendorIdentity.SiemensTiaPortal.VendorId, report.Identity.VendorId);
        Assert.Equal(CapabilityStatus.Supported, report.StatusOf(LadderBackendFeatures.Generate));
        Assert.Equal(CapabilityStatus.Experimental, report.StatusOf(LadderBackendFeatures.Import));
        // The import note must stay confined to PLCopen read-back and must name what is NOT read.
        var importNote = report.Capabilities.Single(c => c.Feature == LadderBackendFeatures.Import).Note!;
        Assert.Contains("PLCopen", importNote, StringComparison.Ordinal);
        Assert.Contains("SimaticML", importNote, StringComparison.Ordinal);
        Assert.Contains("NOT read", importNote, StringComparison.Ordinal);
        Assert.Equal(CapabilityStatus.Unsupported, report.StatusOf(LadderBackendFeatures.Build));

        var result = await GenerateAsync();
        Assert.NotEqual(VerificationEvidence.Imported, result.Evidence);
        Assert.NotEqual(VerificationEvidence.Compiled, result.Evidence);
        Assert.NotEqual(VerificationEvidence.VerifiedOnDevice, result.Evidence);
        Assert.All(result.FormatChecks, check => Assert.DoesNotContain("compiled", check.Checker, StringComparison.OrdinalIgnoreCase));

        // Both non-format-check results must stay honest about the missing vendor tool.
        var build = await backend.BuildAsync(result, Target());
        Assert.Equal(BuildStatus.Unavailable, build.Status);
        Assert.Equal(VerificationEvidence.Generated, build.Evidence);
        Assert.Equal(0, build.ErrorCount);

        // Importing the backend's own PLCopen artifact is a format-level read-back, never a TIA Portal import.
        var plcopenPath = Path.Combine(_outputDirectory,
            result.Artifacts.Single(a => a.Kind == PlcopenLdWriter.ArtifactKind).RelativePath.Replace('/', Path.DirectorySeparatorChar));
        var import = await backend.ImportAsync(plcopenPath);
        Assert.True(import.Success, import.Summary);
        Assert.Equal(VerificationEvidence.FormatChecked, import.Evidence);
        Assert.NotEqual(VerificationEvidence.Imported, import.Evidence);
        Assert.DoesNotContain(import.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
    }

    // ---- 6) unsupported instructions are rejected loudly -----------------------------------------------------

    [Fact]
    public async Task VendorInstruction_is_rejected_with_error_and_fails_generation()
    {
        var program = new LadderProgram("PlcDemo", "reject sample",
        [
            new LadderNetwork("N1", "vendor instruction", null,
            [
                PowerRailLeft.Create(), PowerRailRight.Create(),
                new NormallyOpenContact { Id = "c1", Variable = "Start" },
                new VendorInstruction { Id = "vi", Vendor = "Siemens", InstructionCode = "S7-1200 specific op" }
            ],
            [Edge(LadderNetwork.LeftRailId, "c1"), Edge("c1", "vi")], [])
        ]);

        var result = await GenerateAsync(program);

        Assert.Equal(GenerationStatus.Failed, result.Status);
        Assert.Contains(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error &&
                                                d.Code.StartsWith(TiaDiagnostics.Prefix, StringComparison.Ordinal));
        Assert.Contains(result.Diagnostics, d => d.Code == TiaDiagnostics.NoSclRepresentation);
    }

    // ---- 7) import: writer -> reader round-trip ---------------------------------------------------------------

    /// <summary>
    /// The strongest claim this backend may make about import: the PLCopen XML it wrote is read back by PLCmcp's own
    /// reader into a ladder program that carries the same rungs and the same interface variables. Evidence stays at
    /// <see cref="VerificationEvidence.FormatChecked"/> because no TIA Portal was involved.
    /// </summary>
    [Fact]
    public async Task Import_reads_the_generated_plcopen_artifact_back_into_the_ir()
    {
        var backend = new TiaPortalEngineeringBackend();
        var generated = await GenerateAsync();
        var plcopenPath = PlcopenArtifactPath(generated);

        var import = await backend.ImportAsync(plcopenPath);

        Assert.True(import.Success, import.Summary);
        Assert.Equal(VerificationEvidence.FormatChecked, import.Evidence);
        Assert.NotEqual(VerificationEvidence.Imported, import.Evidence);
        Assert.Equal(plcopenPath, import.SourcePath);
        Assert.Contains(import.Diagnostics, d => d.Code == TiaDiagnostics.ImportPlcopenReadBack);
        Assert.DoesNotContain(import.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);

        var program = Assert.Single(import.Programs);
        Assert.Equal("PlcDemo", program.ProgramId);
        Assert.Equal(LadderIrSchema.Version, program.SchemaVersion);

        // The writer's flat LD body is cut back into one IR network per weakly connected rung group; the sample has four
        // independent rungs, so four networks must come back with the same element shapes as the source program.
        Assert.Equal(new[]
        {
            "Coil Motor, NC Stop, NO Start",
            "NO Motor, TON T1 T#3s",
            "CTU C1 3 reset=Stop, P Start",
            "CMP GE Count Limit, MOVE 0 -> Count"
        }, NetworkShape(program));

        // Both rails are re-materialised in every reconstructed network and nothing else is lost.
        Assert.All(program.Networks, network =>
        {
            Assert.Contains(network.Elements, e => e is PowerRailLeft);
            Assert.Contains(network.Elements, e => e is PowerRailRight);
        });

        // The Compare flag the writer had to synthesise is folded back and must NOT leak into the variable list.
        Assert.Equal(8, import.Variables.Count);
        var byName = import.Variables.ToDictionary(v => v.Name, StringComparer.Ordinal);
        Assert.DoesNotContain(import.Variables, v => v.Name.StartsWith("PLCmcp_Cmp_", StringComparison.Ordinal));
        Assert.Equal((VariableKind.Input, "BOOL"), (byName["Start"].Kind, byName["Start"].DataType));
        Assert.Equal((VariableKind.Output, "BOOL"), (byName["Motor"].Kind, byName["Motor"].DataType));
        Assert.Equal((VariableKind.Internal, "INT", "0"), (byName["Count"].Kind, byName["Count"].DataType, byName["Count"].InitialValue));
        Assert.Equal((VariableKind.Instance, "TON"), (byName["T1"].Kind, byName["T1"].DataType));
        Assert.Equal((VariableKind.Instance, "CTU"), (byName["C1"].Kind, byName["C1"].DataType));
    }

    // ---- 8) import: missing / bad / native / cancellation ------------------------------------------------------

    [Fact]
    public async Task Import_reports_a_missing_file_as_an_error()
    {
        var missing = Path.Combine(_outputDirectory, "no-such-document.plcopen.xml");

        var import = await new TiaPortalEngineeringBackend().ImportAsync(missing);

        Assert.False(import.Success);
        Assert.Equal(VerificationEvidence.None, import.Evidence);
        Assert.Empty(import.Programs);
        Assert.Empty(import.Variables);
        var diagnostic = Assert.Single(import.Diagnostics);
        Assert.Equal(TiaDiagnostics.ImportFileMissing, diagnostic.Code);
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Contains("does not exist", import.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Import_rejects_a_tia_native_project_archive_without_reading_it()
    {
        // A .ap19 project is a binary archive; the content below is deliberately not XML so a reader would throw on it.
        var path = WriteImportFile("project.ap19", "\u0000binary TIA project\u0000");

        var import = await new TiaPortalEngineeringBackend().ImportAsync(path);

        Assert.False(import.Success);
        Assert.Equal(VerificationEvidence.None, import.Evidence);
        Assert.Empty(import.Programs);
        var diagnostic = Assert.Single(import.Diagnostics);
        Assert.Equal(TiaDiagnostics.ImportNativeFormat, diagnostic.Code);
        Assert.Contains("Openness", diagnostic.Message, StringComparison.Ordinal);
        Assert.Contains("not read offline", import.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Import_rejects_a_simaticml_export_as_native()
    {
        var path = WriteImportFile("PlcDemo.xml",
            "<Document xmlns=\"http://www.siemens.com/automation/Openness/SW/Interface/v5\"><SW.Blocks.FB/></Document>");

        var import = await new TiaPortalEngineeringBackend().ImportAsync(path);

        Assert.False(import.Success);
        Assert.Equal(VerificationEvidence.None, import.Evidence);
        Assert.Empty(import.Programs);
        var diagnostic = Assert.Single(import.Diagnostics);
        Assert.Equal(TiaDiagnostics.ImportNativeFormat, diagnostic.Code);
        Assert.Contains("SimaticML", diagnostic.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Import_reports_a_plcopen_document_the_reader_rejects()
    {
        // Well-formed TC6_0201 XML, but no <types><pous> section: the reader answers BD-PLCOPEN-101 instead of throwing.
        var path = WriteImportFile("empty.plcopen.xml", "<project xmlns=\"http://www.plcopen.org/xml/tc6_0201\"/>");

        var import = await new TiaPortalEngineeringBackend().ImportAsync(path);

        Assert.False(import.Success);
        Assert.Equal(VerificationEvidence.None, import.Evidence);
        Assert.Empty(import.Programs);
        Assert.Contains(import.Diagnostics, d => d.Code == PlcopenLdReader.CodeMalformedDocument);
        Assert.Contains(import.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public async Task Import_reports_truncated_plcopen_xml_without_throwing()
    {
        // The root element is readable, so the document is recognised as PLCopen; the LD reader then reports the truncation
        // as BD-PLCOPEN-101 instead of throwing out of ImportAsync.
        var path = WriteImportFile("broken.plcopen.xml", "<project xmlns=\"http://www.plcopen.org/xml/tc6_0201\"><types>");

        var import = await new TiaPortalEngineeringBackend().ImportAsync(path);

        Assert.False(import.Success);
        Assert.Equal(VerificationEvidence.None, import.Evidence);
        Assert.Contains(import.Diagnostics, d => d.Code == PlcopenLdReader.CodeMalformedDocument
                                               && d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public async Task Import_reports_non_xml_content_as_an_unsupported_format()
    {
        var path = WriteImportFile("notes.xml", "this file is not XML at all");

        var import = await new TiaPortalEngineeringBackend().ImportAsync(path);

        Assert.False(import.Success);
        Assert.Equal(VerificationEvidence.None, import.Evidence);
        var diagnostic = Assert.Single(import.Diagnostics);
        Assert.Equal(TiaDiagnostics.ImportUnsupportedFormat, diagnostic.Code);
        Assert.Contains("not well-formed XML", diagnostic.Message, StringComparison.Ordinal);
    }


    [Fact]
    public async Task Import_warns_when_the_ld_body_holds_no_logic()
    {
        var path = WriteImportFile("empty-body.plcopen.xml",
            "<project xmlns=\"http://www.plcopen.org/xml/tc6_0201\">" +
            "<types><pous><pou name=\"Empty\" pouType=\"program\"><body><LD/></body></pou></pous></types></project>");

        var import = await new TiaPortalEngineeringBackend().ImportAsync(path);

        Assert.True(import.Success, import.Summary);
        Assert.Empty(Assert.Single(import.Programs).Networks);
        Assert.Contains(import.Diagnostics, d => d.Code == TiaDiagnostics.ImportNotReversible
                                               && d.Severity == DiagnosticSeverity.Warning);
    }
    [Fact]
    public async Task Import_rejects_an_unrelated_xml_document()
    {
        var path = WriteImportFile("page.xml", "<html xmlns=\"http://www.w3.org/1999/xhtml\"><body/></html>");

        var import = await new TiaPortalEngineeringBackend().ImportAsync(path);

        Assert.False(import.Success);
        Assert.Equal(VerificationEvidence.None, import.Evidence);
        var diagnostic = Assert.Single(import.Diagnostics);
        Assert.Equal(TiaDiagnostics.ImportUnsupportedFormat, diagnostic.Code);
        Assert.Contains("<html>", diagnostic.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Import_honours_a_cancelled_token()
    {
        var generated = await GenerateAsync();
        var plcopenPath = PlcopenArtifactPath(generated);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => new TiaPortalEngineeringBackend().ImportAsync(plcopenPath, cancelled.Token));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Import_rejects_a_blank_path(string path)
        => await Assert.ThrowsAnyAsync<ArgumentException>(
            () => new TiaPortalEngineeringBackend().ImportAsync(path));

    // ---- import helpers ---------------------------------------------------------------------------------------

    private string PlcopenArtifactPath(GenerationResult result) => Path.Combine(_outputDirectory,
        result.Artifacts.Single(a => a.Kind == PlcopenLdWriter.ArtifactKind).RelativePath.Replace('/', Path.DirectorySeparatorChar));

    private string WriteImportFile(string fileName, string content)
    {
        Directory.CreateDirectory(_outputDirectory);
        var path = Path.Combine(_outputDirectory, fileName);
        File.WriteAllText(path, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return path;
    }

    /// <summary>Per-network description of the read-back program, sorted so the assertion does not depend on element order.</summary>
    private static List<string> NetworkShape(LadderProgram program) => program.Networks
        .Select(network => string.Join(", ", network.Elements
            .Where(element => element is not (PowerRailLeft or PowerRailRight))
            .Select(Describe)
            .OrderBy(text => text, StringComparer.Ordinal)))
        .ToList();

    private static string Describe(LadderElement element) => element switch
    {
        NormallyOpenContact c => $"NO {c.Variable}",
        NormallyClosedContact c => $"NC {c.Variable}",
        PositiveEdgeContact c => $"P {c.Variable}",
        NegativeEdgeContact c => $"N {c.Variable}",
        OutputCoil c => $"Coil {c.Variable}",
        SetCoil c => $"Set {c.Variable}",
        ResetCoil c => $"Reset {c.Variable}",
        NegatedCoil c => $"Negated {c.Variable}",
        TimerOn t => $"TON {t.Instance} {t.Preset}",
        TimerOff t => $"TOF {t.Instance} {t.Preset}",
        TimerPulse t => $"TP {t.Instance} {t.Preset}",
        CounterUp c => $"CTU {c.Instance} {c.Preset} reset={c.Reset ?? "-"}",
        CounterDown c => $"CTD {c.Instance} {c.Preset} load={c.Load ?? "-"}",
        CounterUpDown c => $"CTUD {c.Instance} {c.Preset} cd={c.CountDown ?? "-"} reset={c.Reset ?? "-"} load={c.Load ?? "-"}",
        Compare c => $"CMP {c.Operator} {c.OperandA} {c.OperandB}",
        Move m => $"MOVE {m.Source} -> {m.Target}",
        Arithmetic a => $"ARI {a.Operator} {a.OperandA} {a.OperandB} -> {a.Target}",
        FunctionBlockCall f => $"FB {f.BlockType} {f.Instance}",
        RungComment r => $"NOTE {r.Text}",
        _ => element.GetType().Name
    };
}
