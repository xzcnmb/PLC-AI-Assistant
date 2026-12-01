using PlcMcp.Contracts.Models;
using PlcMcp.Engineering.Backends;
using PlcMcp.Engineering.Backends.Omron.Cx;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Models;
using PlcMcp.Engineering.Projects;
using Xunit;

namespace PlcMcp.Engineering.Tests.Backends;

/// <summary>
/// CX-Programmer mnemonic backend: CS/CJ address model, LD/AND/OR/OUT linearisation, TIM/CNT rows, symbol table and the
/// diagnostics of everything the dialect cannot express. All evidence here is PLCmcp-local (Generated + FormatChecked);
/// nothing in this file was produced by or compared against CX-Programmer.
/// </summary>
public class CxMnemonicBackendTests
{
    // ---- address model -------------------------------------------------------------------

    [Theory]
    [InlineData("CIO 0", CxMemoryArea.Cio, 0, null, null, "0")]
    [InlineData("0", CxMemoryArea.Cio, 0, null, null, "0")]
    [InlineData("cio 0.00", CxMemoryArea.Cio, 0, 0, null, "0.00")]
    [InlineData("0.01", CxMemoryArea.Cio, 0, 1, null, "0.01")]
    [InlineData("W10.3", CxMemoryArea.WorkRelay, 10, 3, null, "W10.03")]
    [InlineData("H0.5", CxMemoryArea.HoldingRelay, 0, 5, null, "H0.05")]
    [InlineData("A200.11", CxMemoryArea.AuxiliaryRelay, 200, 11, null, "A200.11")]
    [InlineData("D100", CxMemoryArea.DataMemory, 100, null, null, "D100")]
    [InlineData("E0_100", CxMemoryArea.ExtendedMemory, 100, null, 0, "E0_100")]
    [InlineData("E3_7", CxMemoryArea.ExtendedMemory, 7, null, 3, "E3_7")]
    [InlineData("T10", CxMemoryArea.Timer, 10, null, null, "T0010")]
    [InlineData("C20", CxMemoryArea.Counter, 20, null, null, "C0020")]
    public void ParsesDeviceAddresses(string text, CxMemoryArea area, int number, int? bit, int? bank, string rendered)
    {
        Assert.True(CxDeviceAddress.TryParse(text, out var address, out var diagnostic), diagnostic?.Message);
        Assert.Null(diagnostic);
        Assert.Equal(area, address.Area);
        Assert.Equal(number, address.Number);
        Assert.Equal(bit, address.Bit);
        Assert.Equal(bank, address.Bank);
        Assert.Equal(rendered, address.ToText());
    }

    [Fact]
    public void ParsesCioWithPrefixedStyle()
    {
        Assert.True(CxDeviceAddress.TryParse("CIO 0.05", out var address, out _));
        Assert.Equal("CIO 0.05", address.ToText(CxAddressStyle.Prefixed));
        Assert.Equal("0.05", address.ToText(CxAddressStyle.BareCio));
    }

    [Theory]
    [InlineData("", "CX-MN-001")]
    [InlineData("   ", "CX-MN-001")]
    [InlineData("Q10", "CX-MN-002")]
    [InlineData("W10.x", "CX-MN-003")]
    [InlineData("W10.1.2", "CX-MN-003")]
    [InlineData("W512", "CX-MN-004")]
    [InlineData("D40000", "CX-MN-004")]
    [InlineData("A200.16", "CX-MN-005")]
    [InlineData("D100.1", "CX-MN-006")]
    [InlineData("E0_100.1", "CX-MN-006")]
    [InlineData("T10.1", "CX-MN-007")]
    [InlineData("C20.0", "CX-MN-007")]
    [InlineData("E13_100", "CX-MN-008")]
    [InlineData("E100", "CX-MN-009")]
    public void RejectsInvalidAddressesWithStableCodes(string text, string expectedCode)
    {
        Assert.False(CxDeviceAddress.TryParse(text, out _, out var diagnostic));
        Assert.NotNull(diagnostic);
        Assert.Equal(expectedCode, diagnostic!.Code);
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
    }

    // ---- seal-in (start/stop) rung -------------------------------------------------------

    [Fact]
    public async Task SealInRung_BecomesLdAndOrOutSequence()
    {
        var project = Project(
            Input("Start", "0.00"),
            Input("Stop", "1.01"),
            Output("Run", "100.00"));

        // RUN := (Start AND NOT Stop) OR (Run AND NOT Stop) �?the classic seal-in circuit with a shared stop contact.
        var program = Program(new LadderNetwork("N1", "Start/stop with seal-in", null,
            [
                PowerRailLeft.Create(),
                new NormallyOpenContact { Id = "C1", Variable = "Start" },
                new NormallyClosedContact { Id = "C2", Variable = "Stop" },
                new NormallyOpenContact { Id = "C3", Variable = "Run" },
                new OutputCoil { Id = "K1", Variable = "Run" },
                PowerRailRight.Create()
            ],
            [
                new LadderConnection(LadderNetwork.LeftRailId, LadderElement.OutPort, "C1", LadderElement.InPort),
                new LadderConnection("C1", LadderElement.OutPort, "C2", LadderElement.InPort),
                new LadderConnection("C2", LadderElement.OutPort, "K1", LadderElement.InPort),
                new LadderConnection(LadderNetwork.LeftRailId, LadderElement.OutPort, "C3", LadderElement.InPort),
                new LadderConnection("C3", LadderElement.OutPort, "C2", LadderElement.InPort)
            ],
            ["R1"]));

        var snapshot = await GenerateAsync(project, program, Target());

        // Reducing the seal-in graph yields (Start OR Run) AND NOT Stop — the canonical start/stop form.
        Assert.Equal(
            [
                "LD 0.00",
                "OR 100.00",
                "AND NOT 1.01",
                "OUT 100.00",
                "END"
            ],
            Instructions(snapshot.Text));

        Assert.Equal(GenerationStatus.Succeeded, snapshot.Result.Status);
        Assert.Equal(VerificationEvidence.FormatChecked, snapshot.Result.Evidence);
        Assert.True(snapshot.Result.FormatChecks.Single().Passed);
        Assert.Null(snapshot.Result.FormatChecks.Single().Diagnostics.FirstOrDefault(d => d.Severity == DiagnosticSeverity.Error));
    }

    [Fact]
    public async Task ParallelContacts_UsePlainOrMnemonic()
    {
        var project = Project(Input("Start", "0.00"), Input("Reset", "0.01"), Output("Run", "100.00"));
        var program = Program(new LadderNetwork("N1", "OR contacts", null,
            [
                PowerRailLeft.Create(),
                new NormallyOpenContact { Id = "C1", Variable = "Start" },
                new NormallyOpenContact { Id = "C2", Variable = "Reset" },
                new OutputCoil { Id = "K1", Variable = "Run" },
                PowerRailRight.Create()
            ],
            [
                new LadderConnection(LadderNetwork.LeftRailId, LadderElement.OutPort, "C1", LadderElement.InPort),
                new LadderConnection("C1", LadderElement.OutPort, "K1", LadderElement.InPort),
                new LadderConnection(LadderNetwork.LeftRailId, LadderElement.OutPort, "C2", LadderElement.InPort),
                new LadderConnection("C2", LadderElement.OutPort, "K1", LadderElement.InPort)
            ],
            []));

        var snapshot = await GenerateAsync(project, program, Target());

        Assert.Equal(["LD 0.00", "OR 0.01", "OUT 100.00", "END"], Instructions(snapshot.Text));
    }

    // ---- timer / counter rows ------------------------------------------------------------

    [Fact]
    public async Task TimerRung_UsesTimRowWithBcdPresetInTenthsOfASecond()
    {
        var project = Project(
            Input("Start", "0.00"),
            new VariableDefinition { Name = "Ton1", DataType = "TON", Kind = VariableKind.Instance, Address = "T10", Comment = "delay" });

        var program = Program(new LadderNetwork("N1", "Timer", null,
            [
                PowerRailLeft.Create(),
                new NormallyOpenContact { Id = "C1", Variable = "Start" },
                new TimerOn { Id = "T1", Instance = "Ton1", Preset = "T#3s" },
                PowerRailRight.Create()
            ],
            [
                new LadderConnection(LadderNetwork.LeftRailId, LadderElement.OutPort, "C1", LadderElement.InPort),
                new LadderConnection("C1", LadderElement.OutPort, "T1", LadderElement.InPort)
            ],
            []));

        var snapshot = await GenerateAsync(project, program, Target());

        Assert.Equal(["LD 0.00", "TIM 0010 #30", "END"], Instructions(snapshot.Text));
        Assert.Contains("Ton1,T0010,TON,Instance,delay,declared", snapshot.Csv.Replace("\r\n", "\n"));
    }

    [Fact]
    public async Task CounterRung_EmitsResetRungAndCntRow()
    {
        var project = Project(
            Input("Count", "0.00"),
            Input("Reset", "1.01"),
            new VariableDefinition { Name = "Cnt1", DataType = "CTU", Kind = VariableKind.Instance, Address = "C20" });

        var program = Program(new LadderNetwork("N1", "Counter", null,
            [
                PowerRailLeft.Create(),
                new NormallyOpenContact { Id = "C1", Variable = "Count" },
                new CounterUp { Id = "CN1", Instance = "Cnt1", Preset = "5", Reset = "Reset" },
                PowerRailRight.Create()
            ],
            [
                new LadderConnection(LadderNetwork.LeftRailId, LadderElement.OutPort, "C1", LadderElement.InPort),
                new LadderConnection("C1", LadderElement.OutPort, "CN1", LadderElement.InPort)
            ],
            []));

        var snapshot = await GenerateAsync(project, program, Target());

        Assert.Equal(["LD 1.01", "RSET C0020", "LD 0.00", "CNT 0020 #5", "END"], Instructions(snapshot.Text));
    }

    [Fact]
    public async Task TimerPresetBelowTenthOfASecond_IsRoundedWithWarning()
    {
        var project = Project(
            Input("Start", "0.00"),
            new VariableDefinition { Name = "Ton1", DataType = "TON", Kind = VariableKind.Instance, Address = "T0" });
        var program = Program(new LadderNetwork("N1", "Timer", null,
            [
                PowerRailLeft.Create(),
                new NormallyOpenContact { Id = "C1", Variable = "Start" },
                new TimerOn { Id = "T1", Instance = "Ton1", Preset = "T#250ms" },
                PowerRailRight.Create()
            ],
            [
                new LadderConnection(LadderNetwork.LeftRailId, LadderElement.OutPort, "C1", LadderElement.InPort),
                new LadderConnection("C1", LadderElement.OutPort, "T1", LadderElement.InPort)
            ],
            []));

        var snapshot = await GenerateAsync(project, program, Target());

        Assert.Equal(["LD 0.00", "TIM 0000 #3", "END"], Instructions(snapshot.Text));
        Assert.Contains(snapshot.Result.Diagnostics, d => d.Code == CxMnemonicCodes.PresetRounded && d.Severity == DiagnosticSeverity.Warning);
        Assert.Equal(GenerationStatus.SucceededWithWarnings, snapshot.Result.Status);
    }

    [Fact]
    public async Task DecimalPresetForm_UsesAmpersandConstant()
    {
        var project = Project(
            Input("Start", "0.00"),
            new VariableDefinition { Name = "Ton1", DataType = "TON", Kind = VariableKind.Instance, Address = "T0" });
        var program = Program(new LadderNetwork("N1", "Timer", null,
            [
                PowerRailLeft.Create(),
                new NormallyOpenContact { Id = "C1", Variable = "Start" },
                new TimerOn { Id = "T1", Instance = "Ton1", Preset = "T#2s" },
                PowerRailRight.Create()
            ],
            [
                new LadderConnection(LadderNetwork.LeftRailId, LadderElement.OutPort, "C1", LadderElement.InPort),
                new LadderConnection("C1", LadderElement.OutPort, "T1", LadderElement.InPort)
            ],
            []));

        var snapshot = await GenerateAsync(project, program, Target((CxMnemonicOptions.OptionPresetForm, "decimal")));

        Assert.Equal(["LD 0.00", "TIM 0000 &20", "END"], Instructions(snapshot.Text));
    }

    // ---- unsupported IR constructs -------------------------------------------------------

    [Fact]
    public async Task TimerOff_IsReportedAsError_AndRungIsOmitted()
    {
        var project = Project(
            Input("Start", "0.00"),
            new VariableDefinition { Name = "Tof1", DataType = "TOF", Kind = VariableKind.Instance, Address = "T5" });
        var program = Program(new LadderNetwork("N1", "Off delay", null,
            [
                PowerRailLeft.Create(),
                new NormallyOpenContact { Id = "C1", Variable = "Start" },
                new TimerOff { Id = "T1", Instance = "Tof1", Preset = "T#1s" },
                PowerRailRight.Create()
            ],
            [
                new LadderConnection(LadderNetwork.LeftRailId, LadderElement.OutPort, "C1", LadderElement.InPort),
                new LadderConnection("C1", LadderElement.OutPort, "T1", LadderElement.InPort)
            ],
            []));

        var snapshot = await GenerateAsync(project, program, Target());

        Assert.Equal(GenerationStatus.Failed, snapshot.Result.Status);
        Assert.Contains(snapshot.Result.Diagnostics, d => d.Code == CxMnemonicCodes.TimerOffNotRepresentable);
        Assert.Equal(["END"], Instructions(snapshot.Text));
    }

    [Fact]
    public async Task EdgeContact_IsReportedAsError()
    {
        var project = Project(Input("Pulse", "0.00"), Output("Run", "100.00"));
        var program = Program(new LadderNetwork("N1", "Edge", null,
            [
                PowerRailLeft.Create(),
                new PositiveEdgeContact { Id = "C1", Variable = "Pulse" },
                new OutputCoil { Id = "K1", Variable = "Run" },
                PowerRailRight.Create()
            ],
            [
                new LadderConnection(LadderNetwork.LeftRailId, LadderElement.OutPort, "C1", LadderElement.InPort),
                new LadderConnection("C1", LadderElement.OutPort, "K1", LadderElement.InPort)
            ],
            []));

        var snapshot = await GenerateAsync(project, program, Target());

        Assert.Contains(snapshot.Result.Diagnostics, d => d.Code == CxMnemonicCodes.EdgeContactNotRepresentable);
        Assert.Equal(GenerationStatus.Failed, snapshot.Result.Status);
    }

    [Fact]
    public async Task UnconditionalRung_NeedsAlwaysOnAddressOption()
    {
        var project = Project(Output("Run", "100.00"));
        var program = Program(new LadderNetwork("N1", null, null,
            [
                PowerRailLeft.Create(),
                new OutputCoil { Id = "K1", Variable = "Run" },
                PowerRailRight.Create()
            ],
            [new LadderConnection(LadderNetwork.LeftRailId, LadderElement.OutPort, "K1", LadderElement.InPort)],
            []));

        var withoutOption = await GenerateAsync(project, program, Target());
        Assert.Contains(withoutOption.Result.Diagnostics, d => d.Code == CxMnemonicCodes.UnconditionalRung);

        var withOption = await GenerateAsync(project, program,
            Target((CxMnemonicOptions.OptionAlwaysOnAddress, "A200.13")));
        Assert.Equal(["LD A200.13", "OUT 100.00", "END"], Instructions(withOption.Text));
        Assert.Equal(GenerationStatus.Succeeded, withOption.Result.Status);
    }

    // ---- vendor instruction passthrough --------------------------------------------------

    [Fact]
    public async Task VendorInstruction_PassesThroughWhenOmronTagged()
    {
        var project = Project(Input("Start", "0.00"), Output("Run", "100.00"));
        var program = Program(new LadderNetwork("N1", null, null,
            [
                PowerRailLeft.Create(),
                new NormallyOpenContact { Id = "C1", Variable = "Start" },
                new VendorInstruction { Id = "V1", Vendor = "Omron", InstructionCode = "MOV", Operands = ["#1", "D100"] },
                PowerRailRight.Create()
            ],
            [
                new LadderConnection(LadderNetwork.LeftRailId, LadderElement.OutPort, "C1", LadderElement.InPort),
                new LadderConnection("C1", LadderElement.OutPort, "V1", LadderElement.InPort)
            ],
            []));

        var snapshot = await GenerateAsync(project, program, Target());

        Assert.Equal(["LD 0.00", "MOV #1 D100", "END"], Instructions(snapshot.Text));
    }

    [Fact]
    public async Task VendorInstruction_TaggedForAnotherVendor_IsRejected()
    {
        var project = Project(Input("Start", "0.00"));
        var program = Program(new LadderNetwork("N1", null, null,
            [
                PowerRailLeft.Create(),
                new NormallyOpenContact { Id = "C1", Variable = "Start" },
                new VendorInstruction { Id = "V1", Vendor = "Mitsubishi", InstructionCode = "PLS", Operands = ["M10"] },
                PowerRailRight.Create()
            ],
            [
                new LadderConnection(LadderNetwork.LeftRailId, LadderElement.OutPort, "C1", LadderElement.InPort),
                new LadderConnection("C1", LadderElement.OutPort, "V1", LadderElement.InPort)
            ],
            []));

        var snapshot = await GenerateAsync(project, program, Target());

        Assert.Contains(snapshot.Result.Diagnostics, d => d.Code == CxMnemonicCodes.VendorMismatch);
    }

    // ---- contract, artifacts, honesty -----------------------------------------------------

    [Fact]
    public async Task WritesThreeArtifacts_AllWithHashes()
    {
        var project = Project(Input("Start", "0.00"), Output("Run", "100.00"));
        var program = Program(new LadderNetwork("N1", "Rung", null,
            [
                PowerRailLeft.Create(),
                new NormallyOpenContact { Id = "C1", Variable = "Start" },
                new OutputCoil { Id = "K1", Variable = "Run" },
                PowerRailRight.Create()
            ],
            [
                new LadderConnection(LadderNetwork.LeftRailId, LadderElement.OutPort, "C1", LadderElement.InPort),
                new LadderConnection("C1", LadderElement.OutPort, "K1", LadderElement.InPort)
            ],
            []));

        var snapshot = await GenerateAsync(project, program, Target());

        Assert.Equal(3, snapshot.Result.Artifacts.Count);
        Assert.All(snapshot.Result.Artifacts, a =>
        {
            Assert.Equal(64, a.Sha256.Length);
            Assert.True(a.ByteLength > 0);
        });
        Assert.Contains(snapshot.Result.Artifacts, a => a.RelativePath == "P1.cxmn.txt");
        Assert.Contains(snapshot.Result.Artifacts, a => a.RelativePath == "P1.cxmn.symbols.csv");
        Assert.Contains(snapshot.Result.Artifacts, a => a.RelativePath == "P1.cxmn.README.md");
        Assert.Contains(LadderBackendDisclaimers.Default, snapshot.Text);
    }

    [Fact]
    public void Capabilities_DeclareNoRealVerification()
    {
        var backend = new CxMnemonicBackend();
        var report = backend.GetCapabilities();

        Assert.Equal(VendorIdentity.OmronCxProgrammer.VendorId, backend.Identity.VendorId);
        Assert.Empty(report.VerifiedOn);
        Assert.False(report.HasRealVerification);
        Assert.Equal(CapabilityStatus.Supported, report.StatusOf(LadderBackendFeatures.Generate));
        Assert.Equal(CapabilityStatus.Unsupported, report.StatusOf(LadderBackendFeatures.Import));
        Assert.Equal(CapabilityStatus.Unsupported, report.StatusOf(LadderBackendFeatures.Build));
        Assert.Equal(LadderBackendDisclaimers.Default, report.Disclaimer);
    }

    [Fact]
    public async Task BuildIsReportedUnavailable_NotAttempted()
    {
        var backend = new CxMnemonicBackend();
        var build = await backend.BuildAsync(
            new GenerationResult(GenerationStatus.Succeeded, VerificationEvidence.FormatChecked, [],
                [new LadderDiagnostic(DiagnosticSeverity.Info, "X", "x")], ".", []),
            Target());

        Assert.Equal(BuildStatus.Unavailable, build.Status);
        Assert.Equal(0, build.ErrorCount);
        Assert.Null(build.LogPath);
        Assert.Contains(CxMnemonicCodes.BuildUnavailable, build.Diagnostics.Select(d => d.Code));
    }

    [Fact]
    public async Task ImportIsNotImplemented()
    {
        var import = await new CxMnemonicBackend().ImportAsync("whatever.cxp");

        Assert.False(import.Success);
        Assert.Empty(import.Programs);
        Assert.Contains(CxMnemonicCodes.ImportUnsupported, import.Diagnostics.Select(d => d.Code));
    }

    [Fact]
    public async Task WrongTargetVendor_FailsWithDiagnostic()
    {
        var project = Project(Input("Start", "0.00"), Output("Run", "100.00"));
        var program = Program(new LadderNetwork("N1", null, null,
            [
                PowerRailLeft.Create(),
                new NormallyOpenContact { Id = "C1", Variable = "Start" },
                new OutputCoil { Id = "K1", Variable = "Run" },
                PowerRailRight.Create()
            ],
            [
                new LadderConnection(LadderNetwork.LeftRailId, LadderElement.OutPort, "C1", LadderElement.InPort),
                new LadderConnection("C1", LadderElement.OutPort, "K1", LadderElement.InPort)
            ],
            []));

        var snapshot = await GenerateAsync(project, program,
            new EngineeringTarget { VendorId = VendorIdentity.SiemensTiaPortal.VendorId, ProductLine = "TIA Portal V19" });

        Assert.Equal(GenerationStatus.Failed, snapshot.Result.Status);
        Assert.Contains(snapshot.Result.Diagnostics, d => d.Code == CxMnemonicCodes.TargetMismatch);
        Assert.Empty(snapshot.Result.Artifacts);
    }

    [Fact]
    public void FormatChecker_RejectsUnknownMnemonic()
    {
        var check = CxMnemonicFormatChecker.Check("LD 0.00\nBOGUS 1.01\nEND\n");

        Assert.False(check.Passed);
        Assert.Contains(check.Diagnostics, d => d.Code == CxMnemonicCodes.FormatCheckFailed);
    }

    [Fact]
    public void FormatChecker_AcceptsGeneratedRowShapes()
    {
        var check = CxMnemonicFormatChecker.Check(
            "// comment\nLD 0.00\nAND NOT 1.01\nLD 0.01\nOR LD\nTIM 0010 #30\nCNT 0020 #5\nOUT 100.00\nEND\n");

        Assert.True(check.Passed, check.Summary);
        Assert.Contains("Re-read", check.Summary);
    }

    [Fact]
    public void SymbolTable_AutoAllocatesDeterministically()
    {
        var project = Project(
            new VariableDefinition { Name = "Start", DataType = "BOOL", Kind = VariableKind.Input },
            new VariableDefinition { Name = "Run", DataType = "BOOL", Kind = VariableKind.Output },
            new VariableDefinition { Name = "Flag", DataType = "BOOL", Kind = VariableKind.Internal },
            new VariableDefinition { Name = "Counter", DataType = "INT", Kind = VariableKind.Internal });

        var program = Program(new LadderNetwork("N1", null, null, [PowerRailLeft.Create(), PowerRailRight.Create()], [], []));
        var result = CxSymbolTableBuilder.Build(project, program);

        Assert.True(result.Table.TryResolve("Start", out var start));
        Assert.Equal("0.00", start.AddressText);
        Assert.True(result.Table.TryResolve("Run", out var run));
        Assert.Equal("100.00", run.AddressText);
        Assert.True(result.Table.TryResolve("Flag", out var flag));
        Assert.Equal("W0.00", flag.AddressText);
        Assert.True(result.Table.TryResolve("Counter", out var counter));
        Assert.Equal("D0", counter.AddressText);
        Assert.All(result.Diagnostics, d => Assert.Equal(DiagnosticSeverity.Info, d.Severity));
    }

    [Fact]
    public void SymbolTable_RejectsUnparsableDeclaredAddress()
    {
        var project = Project(new VariableDefinition
        {
            Name = "Broken", DataType = "BOOL", Kind = VariableKind.Input, Address = "%I0.0"
        });
        var program = Program(new LadderNetwork("N1", null, null, [PowerRailLeft.Create(), PowerRailRight.Create()], [], []));

        var result = CxSymbolTableBuilder.Build(project, program);

        Assert.Contains(result.Diagnostics, d => d.Code == CxMnemonicCodes.InvalidDeclaredAddress);
        Assert.Contains(result.Diagnostics, d => d.Code == CxMnemonicCodes.AutoAllocated);
        Assert.True(result.Table.TryResolve("Broken", out var broken));
        Assert.False(broken.AddressWasDeclared);
    }

    // ---- helpers -------------------------------------------------------------------------

    private sealed record GenerationSnapshot(GenerationResult Result, string Text, string Csv);

    private static async Task<GenerationSnapshot> GenerateAsync(
        EngineeringProject project, LadderProgram program, EngineeringTarget target)
    {
        var directory = Path.Combine(Path.GetTempPath(), "plcmcp-cxmn-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var result = await new CxMnemonicBackend().GenerateProjectAsync(project, program, target, directory);
            var stem = Path.Combine(directory, program.ProgramId);
            var text = File.Exists(stem + ".cxmn.txt") ? File.ReadAllText(stem + ".cxmn.txt") : string.Empty;
            var csv = File.Exists(stem + ".cxmn.symbols.csv") ? File.ReadAllText(stem + ".cxmn.symbols.csv") : string.Empty;
            return new GenerationSnapshot(result, text, csv);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static IReadOnlyList<string> Instructions(string text)
        => text.Replace("\r\n", "\n").Split('\n')
            .Select(line => line.Trim())
            .Where(line => line.Length > 0 && !line.StartsWith("//", StringComparison.Ordinal))
            .ToList();

    private static EngineeringProject Project(params VariableDefinition[] variables) => new()
    {
        ProjectId = "PROJ",
        Title = "CX mnemonic test project",
        Variables = variables
    };

    private static LadderProgram Program(LadderNetwork network) => new("P1", "Program", [network]);

    private static VariableDefinition Input(string name, string address)
        => new() { Name = name, DataType = "BOOL", Kind = VariableKind.Input, Address = address };

    private static VariableDefinition Output(string name, string address)
        => new() { Name = name, DataType = "BOOL", Kind = VariableKind.Output, Address = address };

    private static EngineeringTarget Target(params (string Key, string Value)[] options) => new()
    {
        VendorId = VendorIdentity.OmronCxProgrammer.VendorId,
        ProductLine = VendorIdentity.OmronCxProgrammer.ProductLines[0],
        CpuType = "CP1H",
        ProjectName = "CXMnemonicTest",
        Options = options.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal)
    };
}
