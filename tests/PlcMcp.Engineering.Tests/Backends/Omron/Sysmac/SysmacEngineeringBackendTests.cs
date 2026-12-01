using System.Text;
using PlcMcp.Contracts.Models;
using PlcMcp.Engineering.Backends;
using PlcMcp.Engineering.Backends.Omron.Sysmac;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Models;
using PlcMcp.Engineering.Projects;
using PlcMcp.Engineering.Plcopen;
using Xunit;

namespace PlcMcp.Engineering.Tests.Backends.Omron.Sysmac;

/// <summary>
/// Contract tests for the Sysmac Studio backend: ST is the primary artifact, the external-tool import script is Experimental,
/// FormatCheck stays a text structure check and no result ever claims more than Generated/FormatChecked evidence.
/// </summary>
public class SysmacEngineeringBackendTests
{
    private const string StKind = "sysmac-st-primary";
    private const string ScriptKind = "sysmac-builder-import-script-experimental";

    // ---- fixtures ------------------------------------------------------------------------------------------------

    private static EngineeringTarget Target(string vendorId = "omron-sysmac") => new()
    {
        VendorId = vendorId,
        ProductLine = "Sysmac Studio 1.x",
        CpuType = "NJ101-1000",
        Firmware = "1.43",
        ProjectName = "PumpStation"
    };

    private static EngineeringProject Project() => new()
    {
        ProjectId = "PRJ-PUMP-001",
        Title = "Pump station",
        Variables =
        [
            new VariableDefinition { Name = "Start", DataType = "BOOL", Kind = VariableKind.Input, Address = "CIO 0.00", Comment = "Start push button" },
            new VariableDefinition { Name = "Stop", DataType = "BOOL", Kind = VariableKind.Input, Comment = "Stop push button" },
            new VariableDefinition { Name = "Run", DataType = "BOOL", Kind = VariableKind.Output },
            new VariableDefinition { Name = "PumpReady", DataType = "BOOL", Kind = VariableKind.Output },
            new VariableDefinition { Name = "StartSeen", DataType = "BOOL", Kind = VariableKind.Output },
            new VariableDefinition { Name = "StartDelay", DataType = "TON", Kind = VariableKind.Instance },
            new VariableDefinition { Name = "Count", DataType = "INT", Kind = VariableKind.Internal, InitialValue = "0" }
        ]
    };

    private static LadderNetwork Network(string id, string? title, IReadOnlyList<LadderElement> elements, params (string From, string To)[] wires)
        => new(
            id,
            title,
            null,
            elements,
            wires.Select(w => new LadderConnection(w.From, LadderElement.OutPort, w.To, LadderElement.InPort)).ToList(),
            []);

    /// <summary>Four networks: series contacts to a coil, a TON call, a read of <c>StartDelay.Q</c> and a rising-edge contact.</summary>
    private static LadderProgram Program() => new(
        ProgramId: "PRG_PumpStation",
        Title: "Pump station",
        Networks:
        [
            // N1: Start AND NOT Stop -> Run
            Network("N1", "Run request",
            [
                PowerRailLeft.Create(),
                new NormallyOpenContact { Id = "C1", Variable = "Start" },
                new NormallyClosedContact { Id = "C2", Variable = "Stop" },
                new OutputCoil { Id = "K1", Variable = "Run", Comment = "Run command" },
                PowerRailRight.Create()
            ],
            (LadderNetwork.LeftRailId, "C1"), ("C1", "C2"), ("C2", "K1")),

            // N2: Start -> TON StartDelay (PT = 3 s)
            Network("N2", "Start delay",
            [
                PowerRailLeft.Create(),
                new NormallyOpenContact { Id = "C3", Variable = "Start" },
                new TimerOn { Id = "T1", Instance = "StartDelay", Preset = "T#3s" },
                PowerRailRight.Create()
            ],
            (LadderNetwork.LeftRailId, "C3"), ("C3", "T1")),

            // N3: StartDelay.Q -> PumpReady
            Network("N3", "Pump ready",
            [
                PowerRailLeft.Create(),
                new NormallyOpenContact { Id = "C4", Variable = "StartDelay.Q" },
                new OutputCoil { Id = "K2", Variable = "PumpReady" },
                PowerRailRight.Create()
            ],
            (LadderNetwork.LeftRailId, "C4"), ("C4", "K2")),

            // N4: rising edge of Start -> StartSeen (needs an edge helper instance)
            Network("N4", "Start edge",
            [
                PowerRailLeft.Create(),
                new PositiveEdgeContact { Id = "C5", Variable = "Start" },
                new OutputCoil { Id = "K3", Variable = "StartSeen" },
                PowerRailRight.Create()
            ],
            (LadderNetwork.LeftRailId, "C5"), ("C5", "K3"))
        ]);

    private sealed class TempDirectory : IDisposable
    {
        public TempDirectory()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "plcmcp-sysmac-tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Path)) Directory.Delete(Path, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A leftover temp directory is harmless for the test outcome.
            }
        }
    }

    private static async Task<GenerationResult> GenerateAsync(string outputDirectory, EngineeringTarget? target = null)
        => await new SysmacStudioEngineeringBackend()
            .GenerateProjectAsync(Project(), Program(), target ?? Target(), outputDirectory)
            .ConfigureAwait(false);

    private static string ReadArtifact(GenerationResult generation, string kind)
    {
        var artifact = Assert.Single(generation.Artifacts, a => a.Kind == kind);
        var full = System.IO.Path.Combine(generation.OutputDirectory, artifact.RelativePath.Replace('/', System.IO.Path.DirectorySeparatorChar));
        Assert.True(File.Exists(full), $"artifact '{artifact.RelativePath}' should exist at '{full}'");
        return File.ReadAllText(full);
    }

    // ---- generation ----------------------------------------------------------------------------------------------

    [Fact]
    public async Task Generate_WritesStAndExperimentalScript_AtFormatCheckedLevel()
    {
        using var temp = new TempDirectory();

        var generation = await GenerateAsync(temp.Path);

        Assert.Equal(GenerationStatus.Succeeded, generation.Status);
        Assert.Equal(VerificationEvidence.FormatChecked, generation.Evidence);
        Assert.Equal(2, generation.Artifacts.Count);
        Assert.Equal(new[] { StKind, ScriptKind }, generation.Artifacts.Select(a => a.Kind));
        Assert.All(generation.Artifacts, a => Assert.Equal(64, a.Sha256.Length));
        Assert.Single(generation.FormatChecks);
        Assert.True(generation.FormatChecks[0].Passed, generation.FormatChecks[0].Summary);
        Assert.Equal(SysmacStStructureChecker.CheckerName, generation.FormatChecks[0].Checker);
        Assert.False(generation.HasErrors);
    }

    [Fact]
    public async Task StArtifact_ContainsProgramStructureAndDeclarations()
    {
        using var temp = new TempDirectory();

        var generation = await GenerateAsync(temp.Path);
        var st = ReadArtifact(generation, StKind);

        Assert.Contains("PROGRAM PRG_PumpStation", st, StringComparison.Ordinal);
        Assert.Contains("END_PROGRAM", st, StringComparison.Ordinal);
        Assert.Contains("VAR", st, StringComparison.Ordinal);
        Assert.Contains("END_VAR", st, StringComparison.Ordinal);

        // declaration block: project variables, the TON instance and the edge helper
        Assert.Contains("Start : BOOL;", st, StringComparison.Ordinal);
        Assert.Contains("Count : INT := 0;", st, StringComparison.Ordinal);
        Assert.Contains("StartDelay : TON;", st, StringComparison.Ordinal);
        Assert.Contains("PlcmcpEdgeRising1 : R_TRIG;", st, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StArtifact_MapsNetworkConditionsToAssignmentsAndBlockCalls()
    {
        using var temp = new TempDirectory();

        var generation = await GenerateAsync(temp.Path);
        var st = ReadArtifact(generation, StKind);

        Assert.Contains("Run := Start AND NOT Stop;", st, StringComparison.Ordinal);
        Assert.Contains("StartDelay(IN := Start, PT := T#3s);", st, StringComparison.Ordinal);
        Assert.Contains("PumpReady := StartDelay.Q;", st, StringComparison.Ordinal);
        Assert.Contains("PlcmcpEdgeRising1(CLK := Start);", st, StringComparison.Ordinal);
        Assert.Contains("StartSeen := PlcmcpEdgeRising1.Q;", st, StringComparison.Ordinal);

        // address hints are comments only: no I/O map was invented
        Assert.Contains("address hint CIO 0.00 (not mapped)", st, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StArtifact_CarriesTheNotVerifiedStatement()
    {
        using var temp = new TempDirectory();

        var generation = await GenerateAsync(temp.Path);
        var st = ReadArtifact(generation, StKind);

        Assert.Contains("NOT imported into Sysmac Studio", st, StringComparison.Ordinal);
        Assert.Contains("未验证", st, StringComparison.Ordinal);
        Assert.DoesNotContain("Compiled by Sysmac", st, StringComparison.Ordinal);
        Assert.Contains(generation.Diagnostics, d => d.Code == SysmacBackendCodes.NotVerified);
    }

    [Fact]
    public async Task ImportScriptArtifact_IsMarkedExperimentalAndSaysItWasNeverExecuted()
    {
        using var temp = new TempDirectory();

        var generation = await GenerateAsync(temp.Path);
        var script = ReadArtifact(generation, ScriptKind);

        Assert.Contains(SysmacStudioNotices.ExperimentalMarker, script, StringComparison.Ordinal);
        Assert.Contains("never executed by PLCmcp", script, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("PLCMCP_SYSMAC_EXPERIMENTAL", script, StringComparison.Ordinal);
        Assert.Contains("expectedSteps", script, StringComparison.Ordinal);
        Assert.Contains("PRG_PumpStation", script, StringComparison.Ordinal);
        Assert.Contains(generation.Diagnostics, d => d.Code == SysmacBackendCodes.ExperimentalArtifact);

        // Windows PowerShell 5.1 decodes a BOM-less script with the ANSI code page, so the generated script must stay ASCII.
        Assert.All(script, ch => Assert.True(ch < 128, $"the import script must be ASCII-only but contains '{ch}' (U+{(int)ch:X4})"));
    }

    [Fact]
    public async Task Generation_IsDeterministic()
    {
        using var first = new TempDirectory();
        using var second = new TempDirectory();

        var a = await GenerateAsync(first.Path);
        var b = await GenerateAsync(second.Path);

        Assert.Equal(a.Artifacts.Select(x => (x.Kind, x.RelativePath, x.Sha256)), b.Artifacts.Select(x => (x.Kind, x.RelativePath, x.Sha256)));
    }

    [Fact]
    public async Task Generate_WithForeignVendorId_FailsWithoutWriting()
    {
        using var temp = new TempDirectory();

        var generation = await GenerateAsync(temp.Path, Target("mitsubishi-gxworks3"));

        Assert.Equal(GenerationStatus.Failed, generation.Status);
        Assert.Empty(generation.Artifacts);
        Assert.Contains(generation.Diagnostics, d => d.Code == SysmacBackendCodes.TargetMismatch && d.Severity == DiagnosticSeverity.Error);
        Assert.Empty(Directory.GetFileSystemEntries(temp.Path));
    }

    // ---- contract ------------------------------------------------------------------------------------------------

    [Fact]
    public void Capabilities_ClaimNoVendorVerification()
    {
        var backend = new SysmacStudioEngineeringBackend();

        var report = backend.GetCapabilities();

        Assert.Equal("omron-sysmac", backend.Identity.VendorId);
        Assert.Equal(backend.Identity, report.Identity);
        Assert.Empty(report.VerifiedOn);
        Assert.False(report.HasRealVerification);
        Assert.False(string.IsNullOrWhiteSpace(report.Disclaimer));
        Assert.Equal(CapabilityStatus.Supported, report.StatusOf(LadderBackendFeatures.Generate));
        Assert.Equal(CapabilityStatus.Unsupported, report.StatusOf(LadderBackendFeatures.Build));
        Assert.Equal(CapabilityStatus.Experimental, report.StatusOf(LadderBackendFeatures.Import));
        var importNote = report.Capabilities.Single(c => c.Feature == LadderBackendFeatures.Import).Note ?? string.Empty;
        Assert.Contains("PLCopen", importNote, StringComparison.Ordinal);
        Assert.Contains(".smc2", importNote, StringComparison.Ordinal);
        Assert.Contains("FormatChecked", importNote, StringComparison.Ordinal);
        Assert.Equal(CapabilityStatus.Experimental, report.StatusOf(LadderBackendFeatures.Symbols));
        Assert.NotEmpty(report.RequiredTools);
    }

    [Fact]
    public async Task Build_ReportsUnavailable_NotCompiled()
    {
        using var temp = new TempDirectory();
        var generation = await GenerateAsync(temp.Path);

        var build = await new SysmacStudioEngineeringBackend().BuildAsync(generation, Target());

        Assert.Equal(BuildStatus.Unavailable, build.Status);
        Assert.Equal(VerificationEvidence.Generated, build.Evidence);
        Assert.Equal(0, build.ErrorCount);
        Assert.Contains(build.Diagnostics, d => d.Code == SysmacBackendCodes.BuildUnavailable);
        Assert.Null(build.LogPath);
        Assert.Contains("NOT compiled", build.Summary, StringComparison.Ordinal);
    }

    // ---- import ---------------------------------------------------------------------------------------------------

    /// <summary>A PLCopen TC6_0201 LD document produced by the shared writer — the format this backend reads back.</summary>
    private static string PlcopenFixture(LadderProgram? program = null)
        => new PlcopenLdWriter().Write(
            program ?? Program(),
            Project().Variables,
            new PlcopenWriteOptions
            {
                Profile = PlcopenProfile.Sysmac,
                PouName = "PRG_PumpStation",
                ProjectName = "PRG_PumpStation",
                CreationDateTime = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc)
            }).Xml;

    private static string WriteTempFile(TempDirectory temp, string name, string content)
    {
        var path = System.IO.Path.Combine(temp.Path, name);
        File.WriteAllText(path, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return path;
    }

    [Fact]
    public async Task Import_ReadsPlcopenLdXml_AtFormatCheckedLevel()
    {
        using var temp = new TempDirectory();
        var path = WriteTempFile(temp, "pump.plcopen.xml", PlcopenFixture());

        var import = await new SysmacStudioEngineeringBackend().ImportAsync(path);

        Assert.True(import.Success, string.Join(" | ", import.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        Assert.Equal(VerificationEvidence.FormatChecked, import.Evidence);
        Assert.Equal(path, import.SourcePath);

        var program = Assert.Single(import.Programs);
        Assert.Equal("PRG_PumpStation", program.ProgramId);
        Assert.True(program.Networks.Count >= 4, $"the four fixture networks should be recovered, got {program.Networks.Count}");
        Assert.All(program.Networks, n => Assert.NotEmpty(n.Elements));

        Assert.NotEmpty(import.Variables);
        Assert.Contains(import.Variables, v => v.Name == "Start" && v.Kind == VariableKind.Input);
        Assert.Contains(import.Variables, v => v.Name == "StartDelay" && v.DataType == "TON");
        Assert.DoesNotContain(import.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        Assert.Contains(import.Diagnostics, d => d.Code == SysmacBackendCodes.ImportPlcopenOnly);

        // Import can never claim more than "PLCmcp's own reader looked at it": no Sysmac Studio took part.
        Assert.True(import.Evidence <= VerificationEvidence.FormatChecked);
        Assert.Contains("FormatChecked", import.Summary, StringComparison.Ordinal);
        Assert.Contains("not a Sysmac Studio project", import.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Import_MalformedXml_FailsAndImportsNothing()
    {
        using var temp = new TempDirectory();
        var path = WriteTempFile(temp, "broken.plcopen.xml", "<project><types><pous>");

        var import = await new SysmacStudioEngineeringBackend().ImportAsync(path);

        Assert.False(import.Success);
        Assert.Equal(VerificationEvidence.None, import.Evidence);
        Assert.Empty(import.Programs);
        Assert.Empty(import.Variables);
        Assert.Equal(path, import.SourcePath);
        // The reader's own code is passed through, plus the Sysmac-level verdict.
        Assert.Contains(import.Diagnostics, d => d.Code == PlcopenLdReader.CodeMalformedDocument);
        Assert.Contains(import.Diagnostics,
            d => d.Code == SysmacBackendCodes.ImportNotPlcopen && d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public async Task Import_MissingFile_ReportsTheMissingPath()
    {
        using var temp = new TempDirectory();
        var path = System.IO.Path.Combine(temp.Path, "absent.plcopen.xml");

        var import = await new SysmacStudioEngineeringBackend().ImportAsync(path);

        Assert.False(import.Success);
        Assert.Equal(VerificationEvidence.None, import.Evidence);
        Assert.Empty(import.Programs);
        Assert.Equal(path, import.SourcePath);
        Assert.Contains(import.Diagnostics,
            d => d.Code == SysmacBackendCodes.ImportFileMissing && d.Severity == DiagnosticSeverity.Error);
        Assert.Contains("does not exist", import.Summary, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("demo.smc2")]
    [InlineData("demo.oem")]
    public async Task Import_NativeSysmacContainer_IsUnsupported(string fileName)
    {
        using var temp = new TempDirectory();
        // Deliberately not XML: the native container must be rejected before anything is parsed.
        var path = WriteTempFile(temp, fileName, "SMC2-not-xml");

        var import = await new SysmacStudioEngineeringBackend().ImportAsync(path);

        Assert.False(import.Success);
        Assert.Equal(VerificationEvidence.None, import.Evidence);
        Assert.Empty(import.Programs);
        Assert.Empty(import.Variables);
        Assert.Contains(import.Diagnostics,
            d => d.Code == SysmacBackendCodes.ImportUnsupported && d.Severity == DiagnosticSeverity.Error);
        Assert.DoesNotContain(import.Diagnostics, d => d.Code.StartsWith(PlcopenLdReader.DiagnosticPrefix, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Import_StructuredText_IsUnsupported()
    {
        using var temp = new TempDirectory();
        var path = WriteTempFile(temp, "pump.st", "PROGRAM PRG_PumpStation\nRun := Start AND NOT Stop;\nEND_PROGRAM\n");

        var import = await new SysmacStudioEngineeringBackend().ImportAsync(path);

        Assert.False(import.Success);
        Assert.Equal(VerificationEvidence.None, import.Evidence);
        Assert.Empty(import.Programs);
        Assert.Contains(import.Diagnostics, d => d.Code == SysmacBackendCodes.ImportUnsupported
                                                && d.Message.Contains("Structured Text", StringComparison.Ordinal)
                                                && d.Message.Contains("reverse", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Import_DocumentWithoutLadderNetwork_FailsAsEmpty()
    {
        using var temp = new TempDirectory();
        var path = WriteTempFile(temp, "no-ladder.plcopen.xml", """
            <?xml version="1.0" encoding="utf-8"?>
            <project xmlns="http://www.plcopen.org/xml/tc6_0201">
              <contentHeader name="NoLadder"/>
              <types>
                <pous>
                  <pou name="Main">
                    <body>
                      <LD>
                        <leftPowerRail localId="1"/>
                      </LD>
                    </body>
                  </pou>
                </pous>
              </types>
            </project>
            """);

        var import = await new SysmacStudioEngineeringBackend().ImportAsync(path);

        Assert.False(import.Success);
        Assert.Equal(VerificationEvidence.None, import.Evidence);
        Assert.Empty(import.Programs);
        Assert.Contains(import.Diagnostics,
            d => d.Code == SysmacBackendCodes.ImportEmpty && d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public async Task Import_Utf16Document_IsDecoded()
    {
        using var temp = new TempDirectory();
        var path = System.IO.Path.Combine(temp.Path, "utf16.plcopen.xml");
        await File.WriteAllTextAsync(path, PlcopenFixture(), Encoding.Unicode);

        var import = await new SysmacStudioEngineeringBackend().ImportAsync(path);

        Assert.True(import.Success, string.Join(" | ", import.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        Assert.Equal(VerificationEvidence.FormatChecked, import.Evidence);
        Assert.Single(import.Programs);
    }

    [Fact]
    public async Task Import_CancelledToken_Throws()
    {
        using var temp = new TempDirectory();
        var path = WriteTempFile(temp, "pump.plcopen.xml", PlcopenFixture());
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => new SysmacStudioEngineeringBackend().ImportAsync(path, cts.Token));
    }

    [Fact]
    public async Task Import_BlankPath_Throws()
    {
        await Assert.ThrowsAnyAsync<ArgumentException>(
            () => new SysmacStudioEngineeringBackend().ImportAsync("   "));
    }

    // ---- format check --------------------------------------------------------------------------------------------

    [Fact]
    public void StructureChecker_AcceptsGeneratedText_AndRejectsBrokenText()
    {
        var valid = """
            (* header *)
            PROGRAM Demo
            VAR
                A : BOOL;
                T1 : TON;
            END_VAR
            T1(IN := A, PT := T#1s);
            A := T1.Q;
            END_PROGRAM
            """;

        var ok = SysmacStStructureChecker.Check(valid);
        Assert.True(ok.Passed, ok.ToString());

        var missingEndProgram = valid.Replace("END_PROGRAM", string.Empty, StringComparison.Ordinal);
        Assert.False(SysmacStStructureChecker.Check(missingEndProgram).Passed);

        var undeclaredInstance = valid.Replace("T1 : TON;", string.Empty, StringComparison.Ordinal);
        Assert.Contains(
            SysmacStStructureChecker.Check(undeclaredInstance).Failures,
            f => f.Message.Contains("T1.Q", StringComparison.Ordinal));

        var unterminatedStatement = valid.Replace("A := T1.Q;", "A := T1.Q", StringComparison.Ordinal);
        Assert.Contains(
            SysmacStStructureChecker.Check(unterminatedStatement).Failures,
            f => f.Message.Contains("not terminated", StringComparison.Ordinal));

        Assert.False(SysmacStStructureChecker.Check(string.Empty).Passed);
    }

    [Fact]
    public async Task StArtifact_RendersSetResetMoveCompareAndArithmetic()
    {
        using var temp = new TempDirectory();

        var project = new EngineeringProject
        {
            ProjectId = "PRJ-LATCH-001",
            Variables =
            [
                new VariableDefinition { Name = "Start", DataType = "BOOL", Kind = VariableKind.Input },
                new VariableDefinition { Name = "Stop", DataType = "BOOL", Kind = VariableKind.Input },
                new VariableDefinition { Name = "Latched", DataType = "BOOL", Kind = VariableKind.Internal },
                new VariableDefinition { Name = "Count", DataType = "INT", Kind = VariableKind.Internal },
                new VariableDefinition { Name = "CountSet", DataType = "INT", Kind = VariableKind.Internal },
                new VariableDefinition { Name = "Value", DataType = "INT", Kind = VariableKind.Internal }
            ]
        };

        var program = new LadderProgram("PRG_Latch", null,
        [
            Network("N1", "latch",
            [
                PowerRailLeft.Create(),
                new NormallyOpenContact { Id = "C1", Variable = "Start" },
                new SetCoil { Id = "S1", Variable = "Latched" },
                PowerRailRight.Create()
            ], (LadderNetwork.LeftRailId, "C1"), ("C1", "S1")),

            Network("N2", "reset",
            [
                PowerRailLeft.Create(),
                new NormallyOpenContact { Id = "C2", Variable = "Stop" },
                new ResetCoil { Id = "R1", Variable = "Latched" },
                PowerRailRight.Create()
            ], (LadderNetwork.LeftRailId, "C2"), ("C2", "R1")),

            Network("N3", "compare then move",
            [
                PowerRailLeft.Create(),
                new Compare { Id = "P1", Operator = "GE", OperandA = "Count", OperandB = "CountSet" },
                new Move { Id = "M1", Source = "Value", Target = "Count" },
                PowerRailRight.Create()
            ], (LadderNetwork.LeftRailId, "P1"), ("P1", "M1")),

            Network("N4", "add one",
            [
                PowerRailLeft.Create(),
                new NormallyOpenContact { Id = "C3", Variable = "Start" },
                new Arithmetic { Id = "A1", Operator = "ADD", OperandA = "Count", OperandB = "1", Target = "Count" },
                PowerRailRight.Create()
            ], (LadderNetwork.LeftRailId, "C3"), ("C3", "A1"))
        ]);

        var generation = await new SysmacStudioEngineeringBackend().GenerateProjectAsync(project, program, Target(), temp.Path);
        var st = ReadArtifact(generation, StKind);

        Assert.Contains("IF Start THEN Latched := TRUE; END_IF;", st, StringComparison.Ordinal);
        Assert.Contains("IF Stop THEN Latched := FALSE; END_IF;", st, StringComparison.Ordinal);
        Assert.Contains("IF Count >= CountSet THEN Count := Value; END_IF;", st, StringComparison.Ordinal);
        Assert.Contains("IF Start THEN Count := Count + 1; END_IF;", st, StringComparison.Ordinal);
        Assert.True(generation.FormatChecks[0].Passed, generation.FormatChecks[0].Summary);
    }
}
