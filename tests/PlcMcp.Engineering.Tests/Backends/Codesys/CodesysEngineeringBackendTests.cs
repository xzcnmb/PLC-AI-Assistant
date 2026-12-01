using System.Xml.Linq;
using PlcMcp.Contracts.Models;
using PlcMcp.Engineering.Backends;
using PlcMcp.Engineering.Backends.Codesys;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Models;
using PlcMcp.Engineering.Plcopen;
using PlcMcp.Engineering.Projects;

namespace PlcMcp.Engineering.Tests.Backends.Codesys;

/// <summary>
/// Tests of the CODESYS V3 ladder backend. Every assertion here is OFFLINE: no CODESYS IDE/ScriptEngine exists on this
/// machine, so the highest reachable evidence is <see cref="VerificationEvidence.FormatChecked"/> (PLCmcp parsed its own
/// artifact back). Nothing in this file proves an import, a compile or a real-machine run, and the tests assert exactly
/// that honesty (disclaimer present, VerifiedOn empty, import = PLCopen XML readback at FormatChecked with native
/// project containers rejected, build reports Unavailable).
/// </summary>
public class CodesysEngineeringBackendTests : IDisposable
{
    private static readonly XNamespace Ns = PlcopenLdWriter.TargetNamespace;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "plcmcp-w11-codesys-" + Guid.NewGuid().ToString("N"));

    public CodesysEngineeringBackendTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // Best effort: a leftover temp directory must never fail a test run.
        }
    }

    // ---- fixtures ------------------------------------------------------------------------------------------------

    private static CodesysEngineeringBackend Backend() => new();

    private static EngineeringTarget Target(params (string Key, string Value)[] options) => new()
    {
        VendorId = "codesys",
        ProductLine = "CODESYS V3.5 SP19",
        CpuType = "CODESYS Control Win V3 x64",
        ProjectName = "W11Project",
        Options = options.ToDictionary(o => o.Key, o => o.Value, StringComparer.Ordinal)
    };

    private static EngineeringProject Project() => new()
    {
        ProjectId = "PrjW11",
        Title = "W11 CODESYS backend fixture",
        Variables =
        [
            new VariableDefinition { Name = "Start", DataType = "BOOL", Kind = VariableKind.Input },
            new VariableDefinition { Name = "Stop", DataType = "BOOL", Kind = VariableKind.Input },
            new VariableDefinition { Name = "Motor", DataType = "BOOL", Kind = VariableKind.Output },
            new VariableDefinition { Name = "Fan", DataType = "BOOL", Kind = VariableKind.Output },
            new VariableDefinition { Name = "T1", DataType = "TON", Kind = VariableKind.Instance }
        ]
    };

    private static LadderConnection Edge(string from, string to) =>
        new(from, LadderElement.OutPort, to, LadderElement.InPort);

    /// <summary>
    /// Three networks: 4 contacts, 2 coils and 1 block (TON). IR rules honoured: timers/counters have no Out port, so the
    /// timer is a rung terminal and its result is read as the composite variable <c>T1.Q</c> in the next network.
    /// </summary>
    private static LadderProgram SampleProgram() => new("PlcW11", "W11 sample", [SealInNetwork(), TimerNetwork(), FanNetwork()]);

    private static LadderNetwork SealInNetwork() => new(
        "N1", "Start / stop with seal-in", null,
        [
            PowerRailLeft.Create(), PowerRailRight.Create(),
            new NormallyOpenContact { Id = "c1", Variable = "Start" },
            new NormallyClosedContact { Id = "c2", Variable = "Stop" },
            new OutputCoil { Id = "m1", Variable = "Motor" }
        ],
        [
            Edge(LadderNetwork.LeftRailId, "c1"), Edge(LadderNetwork.LeftRailId, "c2"),
            Edge("c1", "m1"), Edge("c2", "m1")
        ],
        []);

    /// <summary>Timer rung: the TON block is a terminal (In only).</summary>
    private static LadderNetwork TimerNetwork() => new(
        "N2", "Start delayed by 3 s", null,
        [
            PowerRailLeft.Create(), PowerRailRight.Create(),
            new NormallyOpenContact { Id = "c3", Variable = "Start" },
            new TimerOn { Id = "t1", Instance = "T1", Preset = "T#3s" }
        ],
        [Edge(LadderNetwork.LeftRailId, "c3"), Edge("c3", "t1")],
        []);

    /// <summary>Fan driven by the timer result <c>T1.Q</c>.</summary>
    private static LadderNetwork FanNetwork() => new(
        "N3", "Fan after 3 s", null,
        [
            PowerRailLeft.Create(), PowerRailRight.Create(),
            new NormallyOpenContact { Id = "c4", Variable = "T1.Q" },
            new OutputCoil { Id = "fan", Variable = "Fan" }
        ],
        [Edge(LadderNetwork.LeftRailId, "c4"), Edge("c4", "fan")],
        []);

    // ---- import fixtures -----------------------------------------------------------------------------------------

    /// <summary>
    /// One rung of a handcrafted TC6_0201 LD body: rail -> NO contact <c>Start</c> -> coil <c>Run</c>. Deliberately NOT the
    /// writer's output, so the import tests exercise the shared reader on a document this backend never produced.
    /// </summary>
    private const string OneRungLd = """
              <leftPowerRail localId="1" />
              <contact localId="2">
                <connectionPointIn><connection refLocalId="1" /></connectionPointIn>
                <variable>Start</variable>
              </contact>
              <coil localId="3">
                <connectionPointIn><connection refLocalId="2" /></connectionPointIn>
                <variable>Run</variable>
              </coil>
              <rightPowerRail localId="4" />
        """;

    /// <summary>Minimal PLCopen TC6_0201 program document around <paramref name="ldBody"/>.</summary>
    private static string PlcopenDocument(string ldBody, string pouName = "Main") => $"""
        <?xml version="1.0" encoding="utf-8"?>
        <project xmlns="{Ns.NamespaceName}" xmlns:xhtml="{PlcopenLdWriter.XhtmlNamespace}">
          <contentHeader name="ImportedPrj" />
          <types>
            <pous>
              <pou name="{pouName}" pouType="program">
                <interface>
                  <inputVars>
                    <variable name="Start"><type><BOOL /></type></variable>
                  </inputVars>
                  <outputVars>
                    <variable name="Run"><type><BOOL /></type></variable>
                  </outputVars>
                </interface>
                <body>
                  <LD>
        {ldBody}
                  </LD>
                </body>
              </pou>
            </pous>
          </types>
        </project>
        """;

    private async Task<(GenerationResult Result, string Xml)> GenerateAsync(EngineeringTarget? target = null, string? directory = null)
    {
        var outputDirectory = directory ?? Path.Combine(_root, Guid.NewGuid().ToString("N"));
        var result = await Backend().GenerateProjectAsync(Project(), SampleProgram(), target ?? Target(), outputDirectory);
        var file = Path.Combine(outputDirectory, CodesysEngineeringBackend.DefaultOutputFileName);
        return (result, File.Exists(file) ? await File.ReadAllTextAsync(file) : string.Empty);
    }

    // ---- identity / capabilities ---------------------------------------------------------------------------------

    [Fact]
    public void Identity_IsTheCodesysV3Preset()
    {
        var backend = Backend();

        Assert.Equal("codesys", backend.Identity.VendorId);
        Assert.Equal(VendorIdentity.Codesys, backend.Identity);
        Assert.Equal(PlcVendor.Generic, backend.Identity.Vendor);
        Assert.Contains(backend.Identity.ProductLines, line => line.Contains("CODESYS", StringComparison.Ordinal));
    }

    [Fact]
    public void Capabilities_ClaimOnlyOfflineEvidence()
    {
        var report = Backend().GetCapabilities();

        Assert.Equal(LadderBackendDisclaimers.Default, report.Disclaimer);
        Assert.Empty(report.VerifiedOn);
        Assert.False(report.HasRealVerification);
        Assert.Equal(CapabilityStatus.Supported, report.StatusOf(LadderBackendFeatures.Generate));
        Assert.NotEqual(CapabilityStatus.Supported, report.StatusOf(LadderBackendFeatures.Import));
        Assert.NotEqual(CapabilityStatus.Supported, report.StatusOf(LadderBackendFeatures.Build));
        Assert.NotEmpty(report.RequiredTools);
    }

    /// <summary>
    /// The import capability note must describe what this build really does: PLCopen XML readback, native containers NOT
    /// read. The stale "reader pending / not wired yet" wording must be gone.
    /// </summary>
    [Fact]
    public void Capabilities_DescribeImportAsPlcopenReadbackOnly()
    {
        var import = Assert.Single(Backend().GetCapabilities().Capabilities,
            c => c.Feature == LadderBackendFeatures.Import);

        Assert.Equal(CapabilityStatus.Experimental, import.Status);
        Assert.NotNull(import.Note);
        Assert.Contains("PlcopenLdReader", import.Note!, StringComparison.Ordinal);
        Assert.Contains(".project", import.Note!, StringComparison.Ordinal);
        Assert.Contains(".projectarchive", import.Note!, StringComparison.Ordinal);
        Assert.Contains("BD-CODESYS-010", import.Note!, StringComparison.Ordinal);
        Assert.DoesNotContain("W12", import.Note!, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("not wired", import.Note!, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("pending", import.Note!, StringComparison.OrdinalIgnoreCase);
    }
    [Fact]
    public void Disclaimer_IsNonEmptyAndSaysUnverified()
    {
        Assert.False(string.IsNullOrWhiteSpace(CodesysEngineeringBackend.Disclaimer));
        Assert.Equal(LadderBackendDisclaimers.Default, CodesysEngineeringBackend.Disclaimer);
        Assert.Contains("未验证", CodesysEngineeringBackend.Disclaimer);
        Assert.Contains("imported", CodesysEngineeringBackend.Disclaimer, StringComparison.OrdinalIgnoreCase);
    }

    // ---- generate -------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Generate_WritesNonEmptyPlcopenXmlWithProjectRoot()
    {
        var (result, xml) = await GenerateAsync();

        Assert.Equal(GenerationStatus.Succeeded, result.Status);
        Assert.False(result.HasErrors);
        var artifact = Assert.Single(result.Artifacts);
        Assert.Equal(PlcopenLdWriter.ArtifactKind, artifact.Kind);
        Assert.Equal(CodesysEngineeringBackend.DefaultOutputFileName, artifact.RelativePath);
        Assert.True(artifact.ByteLength > 0);
        Assert.False(string.IsNullOrWhiteSpace(xml));
        Assert.Equal(64, artifact.Sha256.Length);

        var document = XDocument.Parse(xml);
        Assert.NotNull(document.Root);
        Assert.Equal(Ns + "project", document.Root!.Name);
        Assert.Single(document.Descendants(Ns + "pou"));
        Assert.NotEmpty(document.Descendants(Ns + "leftPowerRail"));
        Assert.NotEmpty(document.Descendants(Ns + "rightPowerRail"));
    }

    [Fact]
    public async Task Generate_ReportsFormatCheckedNotImported()
    {
        var (result, _) = await GenerateAsync();

        // FormatChecked is the strongest level reachable offline: PLCmcp parsed its own artifact. Never higher.
        Assert.Equal(VerificationEvidence.FormatChecked, result.Evidence);
        Assert.True(result.Evidence < VerificationEvidence.Imported);
        var check = Assert.Single(result.FormatChecks);
        Assert.True(check.Passed);
        Assert.Equal(CodesysEngineeringBackend.CheckerName, check.Checker);
        Assert.Contains(result.Diagnostics, d => d.Code == "BD-CODESYS-007" && d.Severity == DiagnosticSeverity.Info);
        Assert.DoesNotContain(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public async Task Generate_IsReproducibleWithPinnedCreationDateTime()
    {
        var target = Target((CodesysEngineeringBackend.OptionCreationDateTime, "2025-01-01T00:00:00"));

        var (first, _) = await GenerateAsync(target);
        var (second, _) = await GenerateAsync(target);

        Assert.Equal(first.Artifacts[0].Sha256, second.Artifacts[0].Sha256);
        Assert.Equal(first.Artifacts[0].ByteLength, second.Artifacts[0].ByteLength);
    }

    [Fact]
    public async Task Generate_AppliesTargetOptions()
    {
        var target = Target(
            (CodesysEngineeringBackend.OptionOutputFileName, "CodesysProject.xml"),
            (CodesysEngineeringBackend.OptionPouName, "MainProgram"),
            (CodesysEngineeringBackend.OptionProjectName, "W11OptionsProject"));

        var dir = Path.Combine(_root, "options");
        var result = await Backend().GenerateProjectAsync(Project(), SampleProgram(), target, dir);

        Assert.Equal(GenerationStatus.Succeeded, result.Status);
        Assert.Equal("CodesysProject.xml", Assert.Single(result.Artifacts).RelativePath);
        var document = XDocument.Load(Path.Combine(dir, "CodesysProject.xml"));
        Assert.Equal("MainProgram", Assert.Single(document.Descendants(Ns + "pou")).Attribute("name")!.Value);
        Assert.Equal("W11OptionsProject", document.Root!.Element(Ns + "contentHeader")!.Attribute("name")!.Value);
    }

    [Fact]
    public async Task Generate_RejectsTargetOfAnotherVendor()
    {
        var target = new EngineeringTarget { VendorId = "siemens-tia-portal", ProductLine = "TIA Portal V19" };
        var dir = Path.Combine(_root, "foreign");

        var result = await Backend().GenerateProjectAsync(Project(), SampleProgram(), target, dir);

        Assert.Equal(GenerationStatus.Failed, result.Status);
        Assert.Equal(VerificationEvidence.None, result.Evidence);
        Assert.Empty(result.Artifacts);
        Assert.Empty(result.FormatChecks);
        Assert.Contains(result.Diagnostics, d => d.Code == "BD-CODESYS-001" && d.Severity == DiagnosticSeverity.Error);
        Assert.False(Directory.Exists(dir));
    }

    [Fact]
    public async Task Generate_RejectsOutputFileNameThatEscapesTheOutputDirectory()
    {
        var dir = Path.Combine(_root, "escape");
        var target = Target((CodesysEngineeringBackend.OptionOutputFileName, "../escaped.xml"));

        var result = await Backend().GenerateProjectAsync(Project(), SampleProgram(), target, dir);

        Assert.Equal(GenerationStatus.Failed, result.Status);
        Assert.Empty(result.Artifacts);
        Assert.Contains(result.Diagnostics, d => d.Code == "BD-CODESYS-002" && d.Severity == DiagnosticSeverity.Error);
        Assert.False(File.Exists(Path.Combine(_root, "escaped.xml")));
    }

    // ---- format check ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task FormatCheck_PassesOnGeneratedArtifact()
    {
        var backend = Backend();
        var (_, xml) = await GenerateAsync();

        var check = await backend.FormatCheckAsync(SampleProgram(), xml);

        Assert.True(check.Passed);
        Assert.Equal(CodesysEngineeringBackend.CheckerName, check.Checker);
        Assert.DoesNotContain(check.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        // 4 contacts, 2 coils, 1 block, 1+1 rails in the fixture.
        Assert.Contains("4 contact", check.Summary, StringComparison.Ordinal);
        Assert.Contains("2 coil", check.Summary, StringComparison.Ordinal);
        Assert.Contains("1 block", check.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FormatCheck_DetectsRungTerminatorMismatch()
    {
        var backend = Backend();
        var (_, xml) = await GenerateAsync();

        var sample = SampleProgram();
        var sealIn = sample.Networks[0];
        var extraCoil = new LadderNetwork(
            sealIn.Id, sealIn.Title, sealIn.Comment,
            [.. sealIn.Elements, new OutputCoil { Id = "lamp", Variable = "Lamp" }],
            sealIn.Connections, []);
        var programWithExtraCoil = new LadderProgram("PlcW11", "W11 sample",
            [extraCoil, sample.Networks[1], sample.Networks[2]]);

        var check = backend.FormatCheck(programWithExtraCoil, xml);

        Assert.False(check.Passed);
        Assert.Contains(check.Diagnostics, d => d.Code == "BD-CODESYS-006" && d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void FormatCheck_RejectsMalformedXml()
    {
        var check = Backend().FormatCheck(SampleProgram(), "<project>");

        Assert.False(check.Passed);
        Assert.Contains(check.Diagnostics, d => d.Code == "BD-CODESYS-003" && d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void FormatCheck_RejectsForeignKeyRootElement()
    {
        var xml = $"<?xml version=\"1.0\" encoding=\"utf-8\"?><foo xmlns=\"{PlcopenLdWriter.TargetNamespace}\" />";

        var check = Backend().FormatCheck(SampleProgram(), xml);

        Assert.False(check.Passed);
        Assert.Contains(check.Diagnostics, d => d.Code == "BD-CODESYS-004" && d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public async Task FormatCheck_DetectsMissingPou()
    {
        var xml = $"<?xml version=\"1.0\" encoding=\"utf-8\"?><project xmlns=\"{PlcopenLdWriter.TargetNamespace}\" />";

        var check = await Backend().FormatCheckAsync(SampleProgram(), xml);

        Assert.False(check.Passed);
        Assert.Contains(check.Diagnostics, d => d.Code == "BD-CODESYS-005" && d.Severity == DiagnosticSeverity.Error);
    }

    // ---- import --------------------------------------------------------------------------------------------------

    /// <summary>
    /// Round trip through the real backend: what <see cref="CodesysEngineeringBackend.GenerateProjectAsync"/> wrote is read
    /// back by <see cref="CodesysEngineeringBackend.ImportAsync"/> with the shared <see cref="PlcopenLdReader"/> — this
    /// backend owns no XML parser of its own.
    /// </summary>
    [Fact]
    public async Task Import_ReadsBackWhatGenerateWrote()
    {
        var (generation, _) = await GenerateAsync();
        Assert.Equal(GenerationStatus.Succeeded, generation.Status);
        var file = Path.Combine(generation.OutputDirectory, CodesysEngineeringBackend.DefaultOutputFileName);
        var before = await File.ReadAllTextAsync(file);

        var result = await Backend().ImportAsync(file);

        Assert.True(result.Success);
        Assert.False(result.HasErrors);
        Assert.Equal(VerificationEvidence.FormatChecked, result.Evidence);
        Assert.True(result.Evidence < VerificationEvidence.Imported);
        Assert.Equal(file, result.SourcePath);
        Assert.Equal(before, await File.ReadAllTextAsync(file)); // import is read-only

        var program = Assert.Single(result.Programs);
        Assert.Equal("W11Project", program.ProgramId);
        Assert.Equal(3, program.Networks.Count);
        var elements = program.Networks.SelectMany(n => n.Elements).ToList();
        Assert.Equal(4, elements.Count(e => e is NormallyOpenContact or NormallyClosedContact));
        Assert.Equal(2, elements.Count(e => e is OutputCoil));
        Assert.Single(elements.OfType<TimerOn>());
        Assert.Contains(elements, e => e is NormallyOpenContact { Variable: "T1.Q" });
        Assert.All(program.Networks, n => Assert.Equal(2, n.Elements.Count(e => e is PowerRailLeft or PowerRailRight)));

        Assert.Equal(5, result.Variables.Count);
        Assert.Contains(result.Variables, v => v.Name == "Start" && v.Kind == VariableKind.Input);
        Assert.Contains(result.Variables, v => v.Name == "Motor" && v.Kind == VariableKind.Output);
        Assert.Contains(result.Variables, v => v.Name == "T1" && v.Kind == VariableKind.Instance);
        Assert.Contains(result.Diagnostics, d => d.Code == "BD-CODESYS-015" && d.Severity == DiagnosticSeverity.Info);
        Assert.DoesNotContain(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
    }

    /// <summary>
    /// Handcrafted TC6_0201 document (never produced by <see cref="PlcopenLdWriter"/>), so this proves the import path parses
    /// arbitrary PLCopen LD exports and not only the backend's own output.
    /// </summary>
    [Fact]
    public async Task Import_ReadsHandcraftedPlcopenDocument()
    {
        var file = Path.Combine(_root, "handcrafted.xml");
        await File.WriteAllTextAsync(file, PlcopenDocument(OneRungLd));

        var result = await Backend().ImportAsync(file);

        Assert.True(result.Success);
        Assert.False(result.HasErrors);
        Assert.Equal(VerificationEvidence.FormatChecked, result.Evidence);
        var program = Assert.Single(result.Programs);
        Assert.Equal("ImportedPrj", program.ProgramId);
        var network = Assert.Single(program.Networks);
        Assert.Contains(network.Elements, e => e is NormallyOpenContact { Variable: "Start" });
        Assert.Contains(network.Elements, e => e is OutputCoil { Variable: "Run" });
        Assert.Equal(2, result.Variables.Count);
        Assert.Contains(result.Variables, v => v.Name == "Start" && v.Kind == VariableKind.Input);
        Assert.Contains(result.Variables, v => v.Name == "Run" && v.Kind == VariableKind.Output);
        Assert.Contains(result.Diagnostics, d => d.Code == "BD-CODESYS-015");
    }

    /// <summary>A recovered preview may carry warnings, but imports must reject dropped control nodes.</summary>
    [Fact]
    public async Task Import_ForwardsReaderWarningsAndRejectsPartialLogic()
    {
        var file = Path.Combine(_root, "with-warning.xml");
        await File.WriteAllTextAsync(file,
            PlcopenDocument(OneRungLd + Environment.NewLine + "      <vendorSpecificThing localId=\"9\" />"));

        var result = await Backend().ImportAsync(file);

        Assert.False(result.Success);
        Assert.True(result.HasErrors);
        Assert.Equal(VerificationEvidence.None, result.Evidence);
        Assert.Contains(result.Diagnostics, d => d.Code == "BD-PLCOPEN-103" && d.Severity == DiagnosticSeverity.Warning);
        Assert.Empty(result.Programs);
    }

    /// <summary>A readable but empty LD body is a warning, not a silent "useful import".</summary>
    [Fact]
    public async Task Import_WarnsWhenTheDocumentHasNoLadderElement()
    {
        var file = Path.Combine(_root, "empty-body.xml");
        await File.WriteAllTextAsync(file, PlcopenDocument(string.Empty));

        var result = await Backend().ImportAsync(file);

        Assert.True(result.Success);
        Assert.Empty(Assert.Single(result.Programs).Networks);
        Assert.Contains(result.Diagnostics, d => d.Code == "BD-CODESYS-018" && d.Severity == DiagnosticSeverity.Warning);
        Assert.DoesNotContain(result.Diagnostics, d => d.Code == "BD-CODESYS-015");
    }

    [Fact]
    public async Task Import_ReportsMalformedXmlAndHintsAtNativeProjects()
    {
        var file = Path.Combine(_root, "broken.xml");
        await File.WriteAllTextAsync(file, "<project>");

        var result = await Backend().ImportAsync(file);

        Assert.False(result.Success);
        Assert.Equal(VerificationEvidence.None, result.Evidence);
        Assert.Empty(result.Programs);
        Assert.Contains(result.Diagnostics, d => d.Code == "BD-PLCOPEN-101" && d.Severity == DiagnosticSeverity.Error);
        var hint = Assert.Single(result.Diagnostics, d => d.Code == "BD-CODESYS-010");
        Assert.Equal(DiagnosticSeverity.Error, hint.Severity);
        Assert.Contains(".project", hint.Message, StringComparison.Ordinal);
        Assert.Contains("PLCopen", hint.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Import_ReportsPlcopenDocumentWithoutLdBody()
    {
        var file = Path.Combine(_root, "no-ld-body.xml");
        await File.WriteAllTextAsync(file, $"""
            <?xml version="1.0" encoding="utf-8"?>
            <project xmlns="{Ns.NamespaceName}">
              <contentHeader name="NoBody" />
              <types><pous><pou name="Main" pouType="program" /></pous></types>
            </project>
            """);

        var result = await Backend().ImportAsync(file);

        Assert.False(result.Success);
        Assert.Equal(VerificationEvidence.None, result.Evidence);
        Assert.Contains(result.Diagnostics, d => d.Code == "BD-PLCOPEN-102" && d.Severity == DiagnosticSeverity.Error);
        Assert.Contains(result.Diagnostics, d => d.Code == "BD-CODESYS-019" && d.Severity == DiagnosticSeverity.Error);
    }

    /// <summary>Native CODESYS V3 containers are rejected explicitly instead of being guessed at.</summary>
    [Theory]
    [InlineData("NativeProject.project")]
    [InlineData("NativeProject.projectarchive")]
    [InlineData("ReusedLibrary.library")]
    [InlineData("CompiledLibrary.compiled-library")]
    public async Task Import_RejectsNativeCodesysContainersExplicitly(string fileName)
    {
        var file = Path.Combine(_root, fileName);
        await File.WriteAllTextAsync(file, "<not-a-real-codesys-project />");

        var result = await Backend().ImportAsync(file);

        Assert.False(result.Success);
        Assert.Equal(VerificationEvidence.None, result.Evidence);
        Assert.Empty(result.Programs);
        Assert.Empty(result.Variables);
        Assert.Equal(file, result.SourcePath);
        var error = Assert.Single(result.Diagnostics, d => d.Code == "BD-CODESYS-010");
        Assert.Equal(DiagnosticSeverity.Error, error.Severity);
        Assert.Contains("native container", error.Message, StringComparison.Ordinal);
        Assert.Contains("PLCopen XML", error.Message, StringComparison.Ordinal);
        Assert.Contains("native CODESYS", result.Summary, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>A <c>.project</c> renamed to <c>.xml</c> is caught by its ZIP magic, never parsed as text.</summary>
    [Fact]
    public async Task Import_RejectsZipContentRenamedToXml()
    {
        var file = Path.Combine(_root, "renamed.xml");
        await File.WriteAllBytesAsync(file, [0x50, 0x4B, 0x03, 0x04, 0x14, 0x00, 0x00, 0x00, 0x08, 0x00]);

        var result = await Backend().ImportAsync(file);

        Assert.False(result.Success);
        Assert.Equal(VerificationEvidence.None, result.Evidence);
        var error = Assert.Single(result.Diagnostics, d => d.Code == "BD-CODESYS-010");
        Assert.Contains("ZIP", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Import_ReportsMissingFile()
    {
        var result = await Backend().ImportAsync(Path.Combine(_root, "does-not-exist.project"));

        Assert.False(result.Success);
        Assert.Equal(VerificationEvidence.None, result.Evidence);
        Assert.Empty(result.Diagnostics.Where(d => d.Code == "BD-CODESYS-010"));
        Assert.Contains(result.Diagnostics, d => d.Code == "BD-CODESYS-011" && d.Severity == DiagnosticSeverity.Error);
        Assert.Contains("not found", result.Summary, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Import_RequiresAPath()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => Backend().ImportAsync("   "));
    }

    /// <summary>Cancellation is returned AS cancellation, and wins over the softer missing-file diagnostic.</summary>
    [Fact]
    public async Task Import_ThrowsOperationCanceledWhenTheTokenIsAlreadyCancelled()
    {
        var file = Path.Combine(_root, "cancel-me.xml");
        await File.WriteAllTextAsync(file, PlcopenDocument(OneRungLd));
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Backend().ImportAsync(file, cancelled.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Backend().ImportAsync(Path.Combine(_root, "never-read.xml"), cancelled.Token));
    }


    // ---- build ---------------------------------------------------------------------------------------------------
    [Fact]
    public async Task Build_IsUnavailableOffline()
    {
        var (generation, _) = await GenerateAsync();

        var build = await Backend().BuildAsync(generation, Target());

        Assert.Equal(BuildStatus.Unavailable, build.Status);
        Assert.Equal(VerificationEvidence.Generated, build.Evidence);
        Assert.Equal(0, build.ErrorCount);
        Assert.Null(build.LogPath);
        Assert.Contains(build.Diagnostics, d => d.Code == "BD-CODESYS-012" && d.Severity == DiagnosticSeverity.Warning);
        Assert.Contains("NOT attempted", build.Summary, StringComparison.Ordinal);
    }
}
