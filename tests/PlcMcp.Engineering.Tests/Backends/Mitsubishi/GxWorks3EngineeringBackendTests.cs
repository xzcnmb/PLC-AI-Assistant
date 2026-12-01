using System.Text.Json;
using PlcMcp.Contracts.Models;
using PlcMcp.Engineering.Backends;
using PlcMcp.Engineering.Backends.Mitsubishi.GxWorks3;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Models;
using PlcMcp.Engineering.Projects;

namespace PlcMcp.Engineering.Tests.Backends.Mitsubishi;

/// <summary>
/// Contract tests of the GX Works3 backend. They lock the GENERATED-OFFLINE promise: generated artifact set, device
/// assignment, device comment table ↔ variable consistency, format checks that really read the written bytes back,
/// a non-empty disclaimer, honest evidence/capability fields, and the round trip through the backend's own reader.
/// <para>
/// Nothing here asserts that GX Works3 accepts any of it — no GX Works3 exists on this machine, so the only claim the
/// tests may make is <see cref="VerificationEvidence.Generated"/> / <see cref="VerificationEvidence.FormatChecked"/>.
/// </para>
/// </summary>
public class GxWorks3EngineeringBackendTests : IDisposable
{
    private readonly List<string> _tempDirectories = new();

    public void Dispose()
    {
        foreach (var directory in _tempDirectories)
        {
            try
            {
                if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
            }
            catch (IOException)
            {
                // Best effort: a leftover temp directory must never fail a test run.
            }
        }
    }

    // ---- fixtures ------------------------------------------------------------------------------------------------

    private string NewTempDirectory()
    {
        var directory = Path.Combine(Path.GetTempPath(), "plcmcp-gxw3-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        _tempDirectories.Add(directory);
        return directory;
    }

    private static GxWorks3EngineeringBackend Backend() => new(new GxWorks3BackendOptions
    {
        TimestampUtc = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc)
    });

    private static EngineeringTarget Target(params (string Key, string Value)[] options) => new()
    {
        VendorId = VendorIdentity.MitsubishiGxWorks3.VendorId,
        ProductLine = "GX Works3 1.x",
        CpuType = "R08CPU",
        ProjectName = "GxWorks3Demo",
        Options = options.ToDictionary(o => o.Key, o => o.Value, StringComparer.OrdinalIgnoreCase)
    };

    private static VariableDefinition V(string name, string dataType, VariableKind kind, string? comment = null, string? address = null) => new()
    {
        Name = name,
        DataType = dataType,
        Kind = kind,
        Comment = comment,
        Address = address
    };

    private static IReadOnlyList<VariableDefinition> Variables() =>
    [
        V("Start", "BOOL", VariableKind.Input, "Start push button"),
        V("Stop", "BOOL", VariableKind.Input, "Stop push button"),
        V("Motor", "BOOL", VariableKind.Output, "Motor contactor"),
        V("Fan", "BOOL", VariableKind.Output, "Fan contactor"),
        V("Count", "INT", VariableKind.Internal, "Box counter"),
        V("Speed", "INT", VariableKind.Constant, "Rated speed"),
        V("T1", "TON", VariableKind.Instance, "Fan delay"),
        V("C1", "CTU", VariableKind.Instance, "Box counter instance")
    ];

    private static EngineeringProject Project(IReadOnlyList<VariableDefinition>? variables = null) => new()
    {
        ProjectId = "GxDemo",
        Title = "GX Works3 demo project",
        Variables = variables ?? Variables()
    };

    private static LadderConnection Edge(string from, string to) => new(from, LadderElement.OutPort, to, LadderElement.InPort);

    private static LadderElement Contact(string id, string variable) => new NormallyOpenContact { Id = id, Variable = variable };
    private static LadderElement Nc(string id, string variable) => new NormallyClosedContact { Id = id, Variable = variable };
    private static LadderElement Coil(string id, string variable) => new OutputCoil { Id = id, Variable = variable };

    /// <summary>
    /// Four strictly series rungs (serial on purpose: the backend's own importer can rebuild those):
    /// Start/Stop → Motor, Start → T1 (T#3s), T1.Q → Fan, Start → C1 (preset 3, reset Stop).
    /// </summary>
    private static LadderProgram SerialProgram()
    {
        var n1 = new LadderNetwork("N1", "Start / stop", null,
            [PowerRailLeft.Create(), PowerRailRight.Create(), Contact("c1", "Start"), Nc("c2", "Stop"), Coil("m", "Motor")],
            [Edge(LadderNetwork.LeftRailId, "c1"), Edge("c1", "c2"), Edge("c2", "m")],
            []);

        var n2 = new LadderNetwork("N2", "Fan delay", null,
            [PowerRailLeft.Create(), PowerRailRight.Create(), Contact("c3", "Start"), new TimerOn { Id = "t1", Instance = "T1", Preset = "T#3s" }],
            [Edge(LadderNetwork.LeftRailId, "c3"), Edge("c3", "t1")],
            []);

        var n3 = new LadderNetwork("N3", "Fan output", null,
            [PowerRailLeft.Create(), PowerRailRight.Create(), Contact("c4", "T1.Q"), Coil("f", "Fan")],
            [Edge(LadderNetwork.LeftRailId, "c4"), Edge("c4", "f")],
            []);

        var n4 = new LadderNetwork("N4", "Box count", null,
            [PowerRailLeft.Create(), PowerRailRight.Create(), Contact("c5", "Start"),
                new CounterUp { Id = "cnt", Instance = "C1", Preset = "3", Reset = "Stop" }],
            [Edge(LadderNetwork.LeftRailId, "c5"), Edge("c5", "cnt")],
            []);

        return new LadderProgram("GxDemo", "GX Works3 demo program", [n1, n2, n3, n4]);
    }

    private static string ReadArtifact(GenerationResult result, string suffix)
    {
        var artifact = result.Artifacts.Single(a => a.RelativePath.EndsWith(suffix, StringComparison.Ordinal));
        return File.ReadAllText(Path.Combine(result.OutputDirectory, artifact.RelativePath));
    }

    // ---- artifact structure --------------------------------------------------------------------------------------

    [Fact]
    public async Task Generate_WritesInstructionListCommentTableSymbolsAndManifest()
    {
        var output = NewTempDirectory();
        var result = await Backend().GenerateProjectAsync(Project(), SerialProgram(), Target(), output);

        Assert.Equal(GenerationStatus.Succeeded, result.Status);
        Assert.False(result.HasErrors);
        Assert.Equal(
            ["GxDemo.il.txt", "GxDemo.devices.csv", "GxDemo.symbols.json", "GxDemo.manifest.json"],
            result.Artifacts.Select(a => a.RelativePath).ToArray());

        foreach (var artifact in result.Artifacts)
        {
            Assert.True(File.Exists(Path.Combine(output, artifact.RelativePath)), artifact.RelativePath);
            Assert.True(artifact.ByteLength > 0, artifact.RelativePath);
            Assert.Equal(64, artifact.Sha256.Length);
            Assert.Equal(artifact.Sha256.ToLowerInvariant(), artifact.Sha256);
        }

        var list = ReadArtifact(result, ".il.txt");
        Assert.Contains("LD     X0", list);
        Assert.Contains("ANI    X1", list);
        Assert.Contains("OUT    Y0", list);
        Assert.Contains("OUT    T0 K30", list);
        Assert.Contains("LD     T0", list);
        Assert.Contains("OUT    C0 K3", list);
        Assert.Contains(";@program id=GxDemo schema=1.0 networks=4 rungs=5", list);
        Assert.EndsWith("END\n", list);
    }

    [Fact]
    public async Task Generate_AllFormatChecksPass()
    {
        var output = NewTempDirectory();
        var result = await Backend().GenerateProjectAsync(Project(), SerialProgram(), Target(), output);

        Assert.Equal(3, result.FormatChecks.Count);
        Assert.All(result.FormatChecks, check =>
        {
            Assert.True(check.Passed, check.Summary + " :: " + string.Join("; ", check.Diagnostics.Select(d => d.Message)));
            Assert.False(string.IsNullOrWhiteSpace(check.Checker));
            Assert.False(string.IsNullOrWhiteSpace(check.Summary));
        });
    }

    // ---- comment table ↔ variables -------------------------------------------------------------------------------

    [Fact]
    public async Task Generate_DeviceCommentTableMatchesVariableTable()
    {
        var output = NewTempDirectory();
        var project = Project();
        var result = await Backend().GenerateProjectAsync(project, SerialProgram(), Target(), output);

        var parsed = GxWorks3DeviceCommentTable.Parse(ReadArtifact(result, ".devices.csv"));
        Assert.True(parsed.Success);

        // One row per variable WITH a device; CONSTANT variables are excluded (documented and reported).
        var expectedVariables = project.Variables.Where(v => v.Kind != VariableKind.Constant).Select(v => v.Name).ToList();
        Assert.Equal(expectedVariables.Count, parsed.Rows.Count);
        Assert.Equal(expectedVariables.OrderBy(n => n, StringComparer.Ordinal), parsed.Rows.Select(r => r.Variable).OrderBy(n => n, StringComparer.Ordinal));

        foreach (var row in parsed.Rows)
        {
            var variable = project.FindVariable(row.Variable);
            Assert.NotNull(variable);
            Assert.Equal(variable!.DataType, row.DataType);
            Assert.Equal(variable.Kind.ToString(), row.Kind);
            Assert.False(string.IsNullOrWhiteSpace(row.Comment), row.Variable);
            Assert.Equal(row.Device, GxWorks3Device.Parse(row.Device).Text);
        }

        // Device classes follow the documented pools: BOOL input → X, BOOL output → Y, BOOL internal → M,
        // word internal → D, TON instance → T, CTU instance → C.
        Assert.Equal("X", parsed.Rows.Single(r => r.Variable == "Start").DeviceClass);
        Assert.Equal("Y", parsed.Rows.Single(r => r.Variable == "Motor").DeviceClass);
        Assert.Equal("D", parsed.Rows.Single(r => r.Variable == "Count").DeviceClass);
        Assert.Equal("T", parsed.Rows.Single(r => r.Variable == "T1").DeviceClass);
        Assert.Equal("C", parsed.Rows.Single(r => r.Variable == "C1").DeviceClass);
        Assert.DoesNotContain(parsed.Rows, r => r.Variable == "Speed");

        // Devices are unique: two variables must never alias on the PLC.
        Assert.Equal(parsed.Rows.Count, parsed.Rows.Select(r => r.Device).Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public async Task Generate_HonoursDeclaredAddressesAndRejectsKindMismatch()
    {
        var output = NewTempDirectory();
        var variables = new List<VariableDefinition>
        {
            V("Start", "BOOL", VariableKind.Input, "Start", address: "X5"),
            V("Wrong", "BOOL", VariableKind.Input, "Mislabelled input", address: "M10"),
            V("Motor", "BOOL", VariableKind.Output, "Motor")
        };

        var program = new LadderProgram("Addressed", null,
        [
            new LadderNetwork("N1", null, null,
                [PowerRailLeft.Create(), PowerRailRight.Create(), Contact("c1", "Start"), Coil("m", "Motor")],
                [Edge(LadderNetwork.LeftRailId, "c1"), Edge("c1", "m")],
                [])
        ]);

        var result = await Backend().GenerateProjectAsync(Project(variables), program, Target(), output);

        Assert.Equal(GenerationStatus.Failed, result.Status);
        Assert.Contains(result.Diagnostics, d => d.Code == GxWorks3DiagnosticCodes.InvalidDeviceAddress && d.Severity == DiagnosticSeverity.Error);
        Assert.Contains(result.Diagnostics, d => d.Message.Contains("'Wrong'", StringComparison.Ordinal));

        var csv = GxWorks3DeviceCommentTable.Parse(ReadArtifact(result, ".devices.csv"));
        Assert.Equal("X5", csv.Rows.Single(r => r.Variable == "Start").Device);
        Assert.DoesNotContain(csv.Rows, r => r.Variable == "Wrong");
    }

    // ---- honesty -------------------------------------------------------------------------------------------------

    [Fact]
    public void Capabilities_DeclareNoVendorVerificationAndKeepTheDisclaimer()
    {
        var capabilities = Backend().GetCapabilities();

        Assert.Equal(VendorIdentity.MitsubishiGxWorks3, capabilities.Identity);
        Assert.Empty(capabilities.VerifiedOn);
        Assert.False(capabilities.HasRealVerification);
        Assert.Equal(LadderBackendDisclaimers.Default, capabilities.Disclaimer);
        Assert.False(string.IsNullOrWhiteSpace(capabilities.Disclaimer));
        Assert.Contains("未验证", capabilities.Disclaimer);

        Assert.Equal(CapabilityStatus.Supported, capabilities.StatusOf(LadderBackendFeatures.Generate));
        Assert.Equal(CapabilityStatus.Experimental, capabilities.StatusOf(LadderBackendFeatures.DeviceComments));
        Assert.Equal(CapabilityStatus.Experimental, capabilities.StatusOf(LadderBackendFeatures.Import));
        Assert.Equal(CapabilityStatus.Unsupported, capabilities.StatusOf(LadderBackendFeatures.Build));
        Assert.NotEmpty(capabilities.RequiredTools);
    }

    [Fact]
    public async Task Generate_EvidenceIsFormatCheckedAndManifestHonestyFlagsAreFalse()
    {
        var output = NewTempDirectory();
        var result = await Backend().GenerateProjectAsync(Project(), SerialProgram(), Target(), output);

        // Never Imported / Compiled / VerifiedOnDevice: nothing but our own reader touched the output.
        Assert.Equal(VerificationEvidence.FormatChecked, result.Evidence);

        using var document = JsonDocument.Parse(ReadArtifact(result, ".manifest.json"));
        var root = document.RootElement;

        Assert.Equal("FormatChecked", root.GetProperty("evidence").GetString());
        Assert.Equal("mitsubishi-gxworks3", root.GetProperty("vendorId").GetString());
        Assert.Equal("R08CPU", root.GetProperty("cpuType").GetString());
        Assert.False(root.GetProperty("vendorToolUsed").GetBoolean());
        Assert.False(root.GetProperty("importedIntoTool").GetBoolean());
        Assert.False(root.GetProperty("compiledByVendorTool").GetBoolean());
        Assert.False(root.GetProperty("verifiedOnDevice").GetBoolean());
        Assert.False(root.GetProperty("manifestListsItself").GetBoolean());
        Assert.Contains("未验证", root.GetProperty("disclaimer").GetString()!);

        var totals = root.GetProperty("totals");
        Assert.Equal(4, totals.GetProperty("networks").GetInt32());
        Assert.Equal(5, totals.GetProperty("rungs").GetInt32()); // 4 rungs + the synthesised counter reset rung
        Assert.Equal(8, totals.GetProperty("variables").GetInt32());
        Assert.Equal(7, totals.GetProperty("variablesWithDevice").GetInt32());
        Assert.Equal(1, totals.GetProperty("variablesWithoutDevice").GetInt32());
    }

    [Fact]
    public async Task Build_IsUnavailableAndNeverClaimsACompilation()
    {
        var output = NewTempDirectory();
        var generation = await Backend().GenerateProjectAsync(Project(), SerialProgram(), Target(), output);
        var build = await Backend().BuildAsync(generation, Target());

        Assert.Equal(BuildStatus.Unavailable, build.Status);
        Assert.Equal(VerificationEvidence.Generated, build.Evidence);
        Assert.Equal(0, build.ErrorCount);
        Assert.Null(build.LogPath);
        Assert.Contains(build.Diagnostics, d => d.Code == GxWorks3DiagnosticCodes.BuildUnavailable);
        Assert.False(string.IsNullOrWhiteSpace(build.Summary));
    }

    // ---- unmapped / rejected elements ----------------------------------------------------------------------------

    [Fact]
    public async Task Generate_UnmappedElementBecomesWarningAndProducesNoInstruction()
    {
        var output = NewTempDirectory();
        var variables = new List<VariableDefinition>
        {
            V("Start", "BOOL", VariableKind.Input),
            V("Lamp", "BOOL", VariableKind.Output)
        };
        var program = new LadderProgram("Unmapped", null,
        [
            new LadderNetwork("N1", null, null,
                [PowerRailLeft.Create(), PowerRailRight.Create(), Contact("c1", "Start"),
                    new TimerOff { Id = "tof", Instance = "T1", Preset = "T#1s" }],
                [Edge(LadderNetwork.LeftRailId, "c1"), Edge("c1", "tof")],
                []),
            new LadderNetwork("N2", null, null,
                [PowerRailLeft.Create(), PowerRailRight.Create(), Contact("c2", "Start"), Coil("l", "Lamp")],
                [Edge(LadderNetwork.LeftRailId, "c2"), Edge("c2", "l")],
                [])
        ]);

        var result = await Backend().GenerateProjectAsync(Project(variables), program, Target(), output);

        Assert.Equal(GenerationStatus.SucceededWithWarnings, result.Status);
        Assert.Contains(result.Diagnostics, d => d.Code == GxWorks3DiagnosticCodes.UnmappedElement && d.ElementId == "tof");
        var list = ReadArtifact(result, ".il.txt");
        Assert.DoesNotContain("tof", list);
        Assert.Contains("OUT    Y0", list);
    }

    [Fact]
    public async Task Generate_ForeignVendorInstructionIsAnError()
    {
        var output = NewTempDirectory();
        var program = new LadderProgram("Foreign", null,
        [
            new LadderNetwork("N1", null, null,
                [PowerRailLeft.Create(), PowerRailRight.Create(), Contact("c1", "Start"),
                    new VendorInstruction { Id = "vi", Vendor = "Siemens", InstructionCode = "S_ODT", Operands = ["T1"] }],
                [Edge(LadderNetwork.LeftRailId, "c1"), Edge("c1", "vi")],
                [])
        ]);

        var result = await Backend().GenerateProjectAsync(Project(), program, Target(), output);

        Assert.Equal(GenerationStatus.Failed, result.Status);
        Assert.Contains(result.Diagnostics, d => d.Code == GxWorks3DiagnosticCodes.ForeignVendorInstruction && d.Severity == DiagnosticSeverity.Error);
        Assert.DoesNotContain("S_ODT", ReadArtifact(result, ".il.txt"));
    }

    [Fact]
    public async Task Generate_RejectsAForeignTargetVendorWithoutWritingAnything()
    {
        var output = NewTempDirectory();
        var target = new EngineeringTarget { VendorId = VendorIdentity.Codesys.VendorId, ProductLine = "CODESYS V3.5 SP19" };

        var result = await Backend().GenerateProjectAsync(Project(), SerialProgram(), target, output);

        Assert.Equal(GenerationStatus.Failed, result.Status);
        Assert.Equal(VerificationEvidence.None, result.Evidence);
        Assert.Empty(result.Artifacts);
        Assert.Empty(result.FormatChecks);
        Assert.Contains(result.Diagnostics, d => d.Code == GxWorks3DiagnosticCodes.TargetVendorMismatch);
    }

    [Fact]
    public async Task Generate_TargetOptionsDriveTheDeviceWindows()
    {
        var output = NewTempDirectory();
        var target = Target(("InputDeviceStart", "X10"), ("TimerBaseMs", "10"), ("NotAnOption", "1"));

        var result = await Backend().GenerateProjectAsync(Project(), SerialProgram(), target, output);

        Assert.Contains(result.Diagnostics, d => d.Code == GxWorks3DiagnosticCodes.IgnoredTargetOption);
        var csv = GxWorks3DeviceCommentTable.Parse(ReadArtifact(result, ".devices.csv"));
        Assert.Equal("X10", csv.Rows.Single(r => r.Variable == "Start").Device);
        // 3 s at a 10 ms base = 300 ticks.
        Assert.Contains("OUT    T0 K300", ReadArtifact(result, ".il.txt"));
    }

    // ---- determinism ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task Generate_IsDeterministicForAFixedTimestamp()
    {
        var first = await Backend().GenerateProjectAsync(Project(), SerialProgram(), Target(), NewTempDirectory());
        var second = await Backend().GenerateProjectAsync(Project(), SerialProgram(), Target(), NewTempDirectory());

        Assert.Equal(
            first.Artifacts.Select(a => (a.RelativePath, a.Sha256)).ToArray(),
            second.Artifacts.Select(a => (a.RelativePath, a.Sha256)).ToArray());
    }

    // ---- import round trip ---------------------------------------------------------------------------------------

    [Fact]
    public async Task Import_RebuildsTheIrFromItsOwnBundle()
    {
        var output = NewTempDirectory();
        var backend = Backend();
        var generation = await backend.GenerateProjectAsync(Project(), SerialProgram(), Target(), output);
        Assert.Equal(GenerationStatus.Succeeded, generation.Status);

        var import = await backend.ImportAsync(output);

        Assert.True(import.Success, string.Join("; ", import.Diagnostics.Select(d => d.Message)));
        Assert.Equal(VerificationEvidence.FormatChecked, import.Evidence);
        var program = Assert.Single(import.Programs);
        Assert.Equal(5, program.Networks.Count); // 4 networks + the synthesised counter reset rung

        var variables = import.Variables.Select(v => v.Name).ToList();
        Assert.Contains("Start", variables);
        Assert.Contains("Stop", variables);
        Assert.Contains("Motor", variables);
        Assert.Contains("T1", variables);
        Assert.Contains("C1", variables);

        // N1 keeps its series contact chain: Start → Stop(NC) → Motor coil.
        var n1 = program.Networks[0];
        Assert.Contains(n1.Elements, e => e is NormallyOpenContact { Variable: "Start" });
        Assert.Contains(n1.Elements, e => e is NormallyClosedContact { Variable: "Stop" });
        Assert.Contains(n1.Elements, e => e is OutputCoil { Variable: "Motor" });

        // The timer preset survives as an IR TIME literal (3 s), the counter preset as an integer.
        var timer = program.Networks[1].Elements.OfType<TimerOn>().Single();
        Assert.Equal("T#3s", timer.Preset);
        Assert.Equal("T1", timer.Instance);
        var counter = program.Networks[3].Elements.OfType<CounterUp>().Single();
        Assert.Equal("3", counter.Preset);
    }

    [Fact]
    public async Task Import_RejectsAPathThatIsNotABundle()
    {
        var directory = NewTempDirectory();
        File.WriteAllText(Path.Combine(directory, "notes.txt"), "not a bundle");

        var import = await Backend().ImportAsync(directory);

        Assert.False(import.Success);
        Assert.Equal(VerificationEvidence.None, import.Evidence);
        Assert.Contains(import.Diagnostics, d => d.Code == GxWorks3DiagnosticCodes.ImportNotABundle);
    }

    [Fact]
    public async Task Import_ReportsMissingSymbolsFile()
    {
        var output = NewTempDirectory();
        var generation = await Backend().GenerateProjectAsync(Project(), SerialProgram(), Target(), output);
        var symbolsPath = Path.Combine(output, generation.Artifacts.Single(a => a.RelativePath.EndsWith(".symbols.json", StringComparison.Ordinal)).RelativePath);
        File.Delete(symbolsPath);

        var import = await Backend().ImportAsync(output);

        Assert.False(import.Success);
        Assert.Contains(import.Diagnostics, d => d.Code == GxWorks3DiagnosticCodes.ImportMissingSymbols);
    }

    // ---- device model --------------------------------------------------------------------------------------------

    [Fact]
    public void DeviceModel_UsesHexadecimalForXYBWAndDecimalForOthers()
    {
        var x = GxWorks3Device.Parse("X10");
        Assert.Equal(GxWorks3DeviceClass.X, x.DeviceClass);
        Assert.Equal(16, x.Number);
        Assert.Equal("X10", x.Text);
        Assert.Equal("YF", new GxWorks3Device(GxWorks3DeviceClass.Y, 15).Text);
        Assert.Equal("XF", new GxWorks3Device(GxWorks3DeviceClass.X, 15).Text);

        var d = GxWorks3Device.Parse("D100");
        Assert.Equal(100, d.Number);
        Assert.True(d.HasWordValue);
        Assert.False(d.IsBitDevice);

        Assert.True(GxWorks3Device.Parse("M7").IsBitDevice);
        Assert.True(GxWorks3Device.Parse("ST3").IsBitDevice);
        Assert.Equal(3, GxWorks3Device.Parse("ST3").Number);
        Assert.True(GxWorks3Device.Parse("ZR512").HasWordValue);
        Assert.False(GxWorks3Device.Parse("SM400").IsWritable);
        Assert.False(GxWorks3Device.Parse("X0").IsWritable);

        Assert.False(GxWorks3Device.TryParse("Q10", out _));
        Assert.False(GxWorks3Device.TryParse("M1.5", out _));
        Assert.False(GxWorks3Device.TryParse("D", out _));
    }

    [Fact]
    public void InstructionListConstants_AreConvertedToMelseconstants()
    {
        Assert.True(GxWorks3OperandFormat.TryFormatConstant("1500", out var k));
        Assert.Equal("K1500", k);
        Assert.True(GxWorks3OperandFormat.TryFormatConstant("-3", out var negative));
        Assert.Equal("K-3", negative);
        Assert.True(GxWorks3OperandFormat.TryFormatConstant("16#1F", out var hex));
        Assert.Equal("H1F", hex);
        Assert.True(GxWorks3OperandFormat.TryFormatConstant("1.5", out var real));
        Assert.Equal("E1.5", real);
        Assert.False(GxWorks3OperandFormat.TryFormatConstant("T#3s", out _));
        Assert.False(GxWorks3OperandFormat.TryFormatConstant("Start", out _));
    }

    [Fact]
    public async Task Generate_InlinesConstantVariableAsMelsecConstant()
    {
        var output = NewTempDirectory();
        var variables = new List<VariableDefinition>
        {
            new() { Name = "Count", DataType = "INT", Kind = VariableKind.Internal, Comment = "Box counter" },
            new() { Name = "Speed", DataType = "INT", Kind = VariableKind.Constant, InitialValue = "1500", Comment = "Rated speed" }
        };
        var program = new LadderProgram("Constants", null,
        [
            new LadderNetwork("N1", null, null,
                [PowerRailLeft.Create(), PowerRailRight.Create(),
                    new Compare { Id = "cmp", Operator = "GE", OperandA = "Count", OperandB = "Speed" },
                    new Move { Id = "mv", Source = "0", Target = "Count" }],
                [Edge(LadderNetwork.LeftRailId, "cmp"), Edge("cmp", "mv")],
                [])
        ]);

        var result = await Backend().GenerateProjectAsync(Project(variables), program, Target(), output);

        // A CONSTANT variable owns no device; its initial value becomes the operand (never a guessed device).
        Assert.Equal(GenerationStatus.Succeeded, result.Status);
        var list = ReadArtifact(result, ".il.txt");
        Assert.Contains("LD>=   D0 K1500", list);
        Assert.Contains("MOV    K0 D0", list);
        Assert.All(result.Diagnostics, d => Assert.NotEqual(GxWorks3DiagnosticCodes.UnmappedElement, d.Code));
    }
}
