using PlcMcp.Engineering.Backends;
using PlcMcp.Contracts.Models;
using PlcMcp.Engineering.Backends.Siemens.Smart;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Models;
using PlcMcp.Engineering.Projects;
using Xunit;

namespace PlcMcp.Engineering.Tests.Backends.Siemens.Smart;

/// <summary>
/// Covers the S7-200 SMART engineering backend: artifact generation, symbol-table/variable consistency, format checks
/// and the honesty of the capability report. Nothing here touches a real PLC or the vendor IDE.
/// </summary>
public class SmartLadderEngineeringBackendTests : IDisposable
{
    private readonly string _outputDirectory;

    public SmartLadderEngineeringBackendTests()
    {
        _outputDirectory = Path.Combine(Path.GetTempPath(), "PlcMcp_SmartBackend_" + Guid.NewGuid().ToString("N"));
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_outputDirectory)) Directory.Delete(_outputDirectory, recursive: true);
        }
        catch
        {
            // best effort cleanup
        }
    }

    // ---- fixtures ------------------------------------------------------------------------------------------------

    private static EngineeringProject SampleProject() => new()
    {
        ProjectId = "PRJ-1",
        Title = "Conveyor start/stop",
        Variables =
        [
            new VariableDefinition { Name = "Start", DataType = "BOOL", Kind = VariableKind.Input, Comment = "start push-button, panel X1" },
            new VariableDefinition { Name = "Stop", DataType = "BOOL", Kind = VariableKind.Input },
            new VariableDefinition { Name = "Run", DataType = "BOOL", Kind = VariableKind.Output },
            new VariableDefinition { Name = "Fault", DataType = "BOOL", Kind = VariableKind.Internal, Address = "%M1.1" },
            new VariableDefinition { Name = "CycleCount", DataType = "INT", Kind = VariableKind.Internal },
            new VariableDefinition { Name = "Ton1", DataType = "TON", Kind = VariableKind.Instance }
        ],
        Requirements =
        [
            new RequirementDefinition { Id = "R1", Title = "Run output is latched by the start/stop station" }
        ],
        Devices =
        [
            new DeviceDefinition
            {
                Id = "D1",
                Name = "Start button",
                Kind = DeviceKind.Sensor,
                Signals = [new DeviceSignal { Name = "S1", Variable = "Stop", Comment = "stop push-button, panel X1" }]
            }
        ]
    };

    private static LadderProgram SampleProgram() => new(
        "Main",
        "Main POU",
        [
            new LadderNetwork(
                "N1",
                "Start/stop station",
                "Seal-in network",
                [
                    PowerRailLeft.Create(),
                    new NormallyOpenContact { Id = "C1", Variable = "Start", SourceRequirementIds = ["R1"] },
                    new NormallyClosedContact { Id = "C2", Variable = "Stop" },
                    new OutputCoil { Id = "K1", Variable = "Run" },
                    new RungComment { Id = "CM1", Text = "start dominates stop" },
                    PowerRailRight.Create()
                ],
                [
                    new LadderConnection(LadderNetwork.LeftRailId, LadderElement.OutPort, "C1", LadderElement.InPort),
                    new LadderConnection("C1", LadderElement.OutPort, "C2", LadderElement.InPort),
                    new LadderConnection("C2", LadderElement.OutPort, "K1", LadderElement.InPort)
                ],
                ["R1"]),
            new LadderNetwork(
                "N2",
                "Run delay",
                null,
                [
                    PowerRailLeft.Create(),
                    new NormallyOpenContact { Id = "C3", Variable = "Run" },
                    new TimerOn { Id = "T1", Preset = "T#3s", Instance = "Ton1" },
                    PowerRailRight.Create()
                ],
                [
                    new LadderConnection(LadderNetwork.LeftRailId, LadderElement.OutPort, "C3", LadderElement.InPort),
                    new LadderConnection("C3", LadderElement.OutPort, "T1", LadderElement.InPort)
                ],
                [])
        ]);

    private static EngineeringTarget SampleTarget(string vendorId = "siemens-smart") => new()
    {
        VendorId = vendorId,
        ProductLine = "STEP 7-Micro/WIN SMART V2.x",
        CpuType = "CPU SR20",
        Firmware = "V2.8",
        ProjectName = "ConveyorDemo"
    };

    private async Task<GenerationResult> GenerateAsync(EngineeringProject? project = null, LadderProgram? program = null, EngineeringTarget? target = null)
    {
        var backend = new SmartLadderEngineeringBackend();
        return await backend.GenerateProjectAsync(
            project ?? SampleProject(),
            program ?? SampleProgram(),
            target ?? SampleTarget(),
            _outputDirectory);
    }

    private string PathOf(GenerationResult result, string kind)
        => Path.Combine(_outputDirectory, result.Artifacts.Single(a => a.Kind == kind).RelativePath);

    // ---- generation ----------------------------------------------------------------------------------------------

    [Fact]
    public async Task Generate_WritesSymbolTableStlAndStReview()
    {
        var result = await GenerateAsync();

        Assert.Equal(GenerationStatus.Succeeded, result.Status);
        Assert.Equal(VerificationEvidence.FormatChecked, result.Evidence);
        Assert.DoesNotContain(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);

        Assert.Equal(3, result.Artifacts.Count);
        Assert.Equal(
            ["st-review-text", "stl-listing", "symbol-table"],
            result.Artifacts.Select(a => a.Kind).OrderBy(k => k, StringComparer.Ordinal).ToArray());

        foreach (var artifact in result.Artifacts)
        {
            var full = Path.Combine(_outputDirectory, artifact.RelativePath);
            Assert.True(File.Exists(full), $"missing artifact: {full}");
            var bytes = await File.ReadAllBytesAsync(full);
            Assert.Equal(artifact.ByteLength, bytes.Length);
            Assert.Equal(artifact.Sha256, LadderArtifactWriter.Sha256Hex(bytes));
        }

        Assert.True(File.Exists(Path.Combine(_outputDirectory, SmartLadderEngineeringBackend.SymbolTableFileName)));
        Assert.True(File.Exists(Path.Combine(_outputDirectory, "Main.awl")));
        Assert.True(File.Exists(Path.Combine(_outputDirectory, "Main.st")));
    }

    // ---- symbol table / variable consistency ---------------------------------------------------------------------

    [Fact]
    public async Task SymbolTable_MatchesProjectVariables()
    {
        var project = SampleProject();
        var result = await GenerateAsync(project);

        var csv = await File.ReadAllTextAsync(PathOf(result, "symbol-table"));
        Assert.True(SmartSymbolMap.TryParseCsv(csv, out var rows, out var error), error);

        // One row per project variable, same order, same names.
        Assert.Equal(project.Variables.Count, rows.Count);
        Assert.Equal(project.Variables.Select(v => v.Name), rows.Select(r => r.Name));

        var byName = rows.ToDictionary(r => r.Name, StringComparer.Ordinal);

        // Deterministic allocation: inputs → I, outputs → Q, 16-bit internals → VW, timers → T37.
        Assert.Equal("I0.0", byName["Start"].Address);
        Assert.Equal("I0.1", byName["Stop"].Address);
        Assert.Equal("Q0.0", byName["Run"].Address);
        Assert.Equal("VW0", byName["CycleCount"].Address);
        Assert.Equal("T37", byName["Ton1"].Address);

        // The address hint is honoured verbatim (IEC '%' form normalised to the S7 spelling).
        Assert.Equal("M1.1", byName["Fault"].Address);

        // Types are S7-200 SMART names, kinds survive the round trip.
        Assert.Equal("BOOL", byName["Run"].DataType);
        Assert.Equal("INT", byName["CycleCount"].DataType);
        Assert.Equal("TON", byName["Ton1"].DataType);
        Assert.Equal(VariableKind.Input, byName["Start"].Kind);

        // Every device address is one the Wave-0 worker would also accept.
        foreach (var row in rows)
            Assert.True(SmartAddressMap.IsValidVendorAddress(row.Address), $"invalid address for {row.Name}: {row.Address}");

        // Comments come from the variable table and, when absent there, from the device signal.
        Assert.Contains("start push-button", byName["Start"].Comment);
        Assert.Contains("stop push-button", byName["Stop"].Comment);
    }

    // ---- format checks -------------------------------------------------------------------------------------------

    [Fact]
    public async Task FormatChecks_Pass()
    {
        var result = await GenerateAsync();

        Assert.NotEmpty(result.FormatChecks);
        Assert.All(result.FormatChecks, check => Assert.True(check.Passed, $"{check.Checker}: {check.Summary}"));
        Assert.Contains(result.FormatChecks, c => c.Checker == SmartStlSyntaxChecker.CheckerName);
        Assert.Contains(result.FormatChecks, c => c.Checker == SmartLadderEngineeringBackend.SymbolRoundTripCheckerName);
        Assert.All(result.FormatChecks, check => Assert.False(string.IsNullOrWhiteSpace(check.Summary)));
    }

    [Fact]
    public void FormatCheck_CatchesBrokenStl()
    {
        // The checker is the thing that grants FormatChecked evidence, so prove it actually rejects bad input.
        var broken = "NETWORK 1\nLD I0.0\nFOOBAR I0.1\n= Q0.0\nNETWORK 2\nA I0.0\n= Q0.1\n";
        var check = SmartStlSyntaxChecker.Check(broken);

        Assert.False(check.Passed);
        Assert.Contains(check.Diagnostics, d => d.Code == SmartBackendCodes.StlUnknownMnemonic);
        Assert.Contains(check.Diagnostics, d => d.Code == SmartBackendCodes.StlStackUnderflow);
    }

    // ---- emitted text --------------------------------------------------------------------------------------------

    [Fact]
    public async Task Awl_ContainsExpectedInstructions()
    {
        var result = await GenerateAsync();
        var awl = await File.ReadAllTextAsync(PathOf(result, "stl-listing"));

        Assert.Contains("NETWORK 1", awl);
        Assert.Contains("NETWORK 2", awl);
        Assert.Contains("LD I0.0", awl);          // Start
        Assert.Contains("AN I0.1", awl);          // NOT Stop
        Assert.Contains("= Q0.0", awl);           // Run
        Assert.Contains("TON T37, +30", awl);     // 3 s at a 100 ms time base
        Assert.Contains("// start dominates stop", awl);
        Assert.Contains("未验证", awl);            // disclaimer travels with the artifact
        Assert.Contains("Offline generation only", awl);
    }

    [Fact]
    public async Task StReview_IsLabelledAsReviewText()
    {
        var result = await GenerateAsync();
        var st = await File.ReadAllTextAsync(PathOf(result, "st-review-text"));

        Assert.Contains("NOT a STEP 7-Micro/WIN SMART import format", st);
        Assert.Contains("VAR_GLOBAL", st);
        Assert.Contains("Run := Start AND NOT Stop;", st);
        Assert.Contains("Ton1(IN := Run, PT := T#3s)", st);
    }

    // ---- capability / disclaimer honesty -------------------------------------------------------------------------

    [Fact]
    public void Capabilities_DisclaimerIsNonEmpty()
    {
        var backend = new SmartLadderEngineeringBackend();
        var report = backend.GetCapabilities();

        Assert.Equal(VendorIdentity.SiemensSmart.VendorId, backend.Identity.VendorId);
        Assert.Equal(VendorIdentity.SiemensSmart, backend.Identity);

        Assert.False(string.IsNullOrWhiteSpace(report.Disclaimer));
        Assert.Contains("未验证", report.Disclaimer);
        Assert.Equal(LadderBackendDisclaimers.Default, report.Disclaimer);

        // No vendor tool produced evidence, so nothing may be claimed as verified.
        Assert.Empty(report.VerifiedOn);
        Assert.False(report.HasRealVerification);

        Assert.Equal(CapabilityStatus.Supported, report.StatusOf(LadderBackendFeatures.Generate));
        Assert.Equal(CapabilityStatus.Supported, report.StatusOf(LadderBackendFeatures.Symbols));
        Assert.Equal(CapabilityStatus.Supported, report.StatusOf(LadderBackendFeatures.ProgramText));
        Assert.Equal(CapabilityStatus.Unsupported, report.StatusOf(LadderBackendFeatures.Build));
        Assert.NotEmpty(report.RequiredTools);

        var text = SmartLadderEngineeringBackend.DescribeCapabilities(report);
        Assert.Contains("siemens-smart", text);
        Assert.Contains("未验证", text);
    }

    // ---- edge cases ----------------------------------------------------------------------------------------------

    [Fact]
    public async Task MissingVariable_ProducesWarningAndImplicitSymbol()
    {
        var project = SampleProject();
        var program = new LadderProgram("Main", "Main POU",
        [
            new LadderNetwork(
                "N1",
                null,
                null,
                [
                    PowerRailLeft.Create(),
                    new NormallyOpenContact { Id = "C1", Variable = "Start" },
                    new NormallyOpenContact { Id = "C9", Variable = "ExtraPermissive" },
                    new OutputCoil { Id = "K1", Variable = "Run" },
                    PowerRailRight.Create()
                ],
                [
                    new LadderConnection(LadderNetwork.LeftRailId, LadderElement.OutPort, "C1", LadderElement.InPort),
                    new LadderConnection("C1", LadderElement.OutPort, "C9", LadderElement.InPort),
                    new LadderConnection("C9", LadderElement.OutPort, "K1", LadderElement.InPort)
                ],
                [])
        ]);

        var result = await GenerateAsync(project, program);

        Assert.Equal(GenerationStatus.SucceededWithWarnings, result.Status);
        Assert.Contains(result.Diagnostics, d => d.Code == SmartBackendCodes.ImplicitSymbol);

        var csv = await File.ReadAllTextAsync(PathOf(result, "symbol-table"));
        Assert.True(SmartSymbolMap.TryParseCsv(csv, out var rows, out _));
        Assert.Contains(rows, r => r.Name == "ExtraPermissive");
    }

    [Fact]
    public async Task TargetMismatch_FailsWithoutWritingAnything()
    {
        var result = await GenerateAsync(target: SampleTarget("codesys"));

        Assert.Equal(GenerationStatus.Failed, result.Status);
        Assert.Equal(VerificationEvidence.None, result.Evidence);
        Assert.Contains(result.Diagnostics, d => d.Code == SmartBackendCodes.TargetMismatch);
        Assert.Empty(result.Artifacts);
        Assert.False(Directory.Exists(_outputDirectory));
    }

    [Fact]
    public async Task Build_IsUnavailableAndSaysSo()
    {
        var backend = new SmartLadderEngineeringBackend();
        var generation = await GenerateAsync();

        var build = await backend.BuildAsync(generation, SampleTarget());

        Assert.Equal(BuildStatus.Unavailable, build.Status);
        Assert.Equal(VerificationEvidence.Generated, build.Evidence);
        Assert.Null(build.LogPath);
        Assert.Contains(build.Diagnostics, d => d.Code == SmartBackendCodes.BuildUnavailable);
        Assert.Contains("未验证", build.Summary);
        Assert.Equal(0, build.ErrorCount);
    }

    // ---- import --------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Import_SymbolCsv_ReturnsVariables()
    {
        var backend = new SmartLadderEngineeringBackend();
        var generation = await GenerateAsync();

        var import = await backend.ImportAsync(PathOf(generation, "symbol-table"));

        Assert.True(import.Success);
        Assert.Equal(VerificationEvidence.FormatChecked, import.Evidence);
        Assert.Empty(import.Programs);
        Assert.Equal(SampleProject().Variables.Count, import.Variables.Count);
        Assert.Contains(import.Variables, v => v.Name == "Run" && v.Address == "Q0.0");
        Assert.Contains(import.Diagnostics, d => d.Code == SmartBackendCodes.ImportSymbolsOk);
    }

    [Fact]
    public async Task Import_StlBody_IsRejectedHonestly()
    {
        var backend = new SmartLadderEngineeringBackend();
        var generation = await GenerateAsync();

        var import = await backend.ImportAsync(PathOf(generation, "stl-listing"));

        Assert.False(import.Success);
        Assert.Empty(import.Programs);
        Assert.Contains(import.Diagnostics, d => d.Code == SmartBackendCodes.ImportBodyUnsupported && d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public async Task Import_UnknownFormat_IsRejected()
    {
        Directory.CreateDirectory(_outputDirectory);
        var path = Path.Combine(_outputDirectory, "project.smart");
        await File.WriteAllTextAsync(path, "not a real project");

        var backend = new SmartLadderEngineeringBackend();
        var import = await backend.ImportAsync(path);

        Assert.False(import.Success);
        Assert.Contains(import.Diagnostics, d => d.Code == SmartBackendCodes.ImportUnsupportedFormat);
    }

    // ---- options -------------------------------------------------------------------------------------------------

    [Fact]
    public async Task TimerTimeBaseOption_ChangesPtCounts()
    {
        var target = SampleTarget() with
        {
            Options = new Dictionary<string, string> { ["TimerTimeBaseMs"] = "10" }
        };

        var result = await GenerateAsync(target: target);
        var awl = await File.ReadAllTextAsync(PathOf(result, "stl-listing"));

        // 3 s at a 10 ms time base is 300 counts, not 30.
        Assert.Contains("TON T37, +300", awl);
    }

    [Fact]
    public async Task ConstantVariable_IsSubstitutedAsLiteral()
    {
        var project = new EngineeringProject
        {
            ProjectId = "PRJ-2",
            Variables =
            [
                new VariableDefinition { Name = "Run", DataType = "BOOL", Kind = VariableKind.Output },
                new VariableDefinition { Name = "CycleCount", DataType = "INT", Kind = VariableKind.Internal },
                new VariableDefinition { Name = "PresetCount", DataType = "INT", Kind = VariableKind.Constant, InitialValue = "42" }
            ]
        };

        var program = new LadderProgram("Main", null,
        [
            new LadderNetwork(
                "N1",
                null,
                null,
                [
                    PowerRailLeft.Create(),
                    new NormallyOpenContact { Id = "C1", Variable = "Run" },
                    new Move { Id = "MV1", Source = "PresetCount", Target = "CycleCount" },
                    PowerRailRight.Create()
                ],
                [
                    new LadderConnection(LadderNetwork.LeftRailId, LadderElement.OutPort, "C1", LadderElement.InPort),
                    new LadderConnection("C1", LadderElement.OutPort, "MV1", LadderElement.InPort)
                ],
                [])
        ]);

        var result = await GenerateAsync(project, program);

        // A constant has no device; it must be substituted, not reported as a missing symbol.
        Assert.Equal(GenerationStatus.Succeeded, result.Status);
        Assert.DoesNotContain(result.Diagnostics, d => d.Code == SmartBackendCodes.InvalidAddress);
        var awl = await File.ReadAllTextAsync(PathOf(result, "stl-listing"));
        Assert.Contains("MOVW 42, VW0", awl);
    }
}
