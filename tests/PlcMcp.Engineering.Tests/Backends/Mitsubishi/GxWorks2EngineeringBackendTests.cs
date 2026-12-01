using PlcMcp.Contracts.Models;
using PlcMcp.Engineering.Backends;
using PlcMcp.Engineering.Backends.Mitsubishi.GxWorks2;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Models;
using PlcMcp.Engineering.Projects;

namespace PlcMcp.Engineering.Tests.Backends.Mitsubishi;

/// <summary>
/// Contract tests of the GX Works2 CSV backend. They lock the CSV column structure, field escaping, the LD→IL lowering
/// of the supported element subset, the honesty rules (never emit what cannot be expressed, never claim more than
/// <see cref="VerificationEvidence.FormatChecked"/>) and the readback format checks.
/// <para>
/// No GX Works2 installation exists on the machine running these tests, so nothing here proves that GX Works2 accepts
/// the files — only that they are deterministic, self-consistent and documented. Assertions are therefore about
/// PLCmcp's own contract, not about vendor behaviour.
/// </para>
/// </summary>
public class GxWorks2EngineeringBackendTests : IDisposable
{
    private readonly string _root;

    public GxWorks2EngineeringBackendTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "PlcMcp_GxWorks2Tests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // Temp cleanup must never fail a test run.
        }
        GC.SuppressFinalize(this);
    }

    // ---- fixtures ------------------------------------------------------------------------------------------------

    private static GxWorks2EngineeringBackend Backend() => new();

    private static EngineeringTarget Target(IDictionary<string, string>? options = null) => new()
    {
        VendorId = "mitsubishi-gxworks2",
        ProductLine = "GX Works2 1.x",
        CpuType = "FX3U-32MT/ES",
        ProjectName = "GxDemo",
        Options = options is null
            ? new Dictionary<string, string>()
            : new Dictionary<string, string>(options)
    };

    private static VariableDefinition V(string name, string dataType, VariableKind kind, string? address, string? comment = null)
        => new() { Name = name, DataType = dataType, Kind = kind, Address = address, Comment = comment };

    /// <summary>Variable table of the sample project: every device address is declared, nothing is synthesised.</summary>
    private static List<VariableDefinition> Variables() =>
    [
        V("Start", "BOOL", VariableKind.Input, "X0", "Start push button"),
        V("Stop", "BOOL", VariableKind.Input, "X1", "Stop push button"),
        V("AuxStart", "BOOL", VariableKind.Input, "X2", "Aux start"),
        V("Pulse", "BOOL", VariableKind.Input, "X3", "Pulse input"),
        V("Motor", "BOOL", VariableKind.Output, "Y0", "Motor contactor"),
        V("Latched", "BOOL", VariableKind.Internal, "M80", "Latched flag"),
        V("Inverted", "BOOL", VariableKind.Internal, "M82", "Inverted flag"),
        V("Acknowledge", "BOOL", VariableKind.Input, "M90", "Counter reset"),
        V("Count", "INT", VariableKind.Internal, "D20", "Count register"),
        V("Done", "INT", VariableKind.Internal, "D10", "Done register"),
        V("Speed", "INT", VariableKind.Constant, "D0", "Speed setpoint"),
        V("Ton1", "TON", VariableKind.Instance, "T0", "Delay timer"),
        V("Cnt1", "CTU", VariableKind.Instance, "C0", "Part counter")
    ];

    private static EngineeringProject Project(IReadOnlyList<VariableDefinition>? variables = null) => new()
    {
        ProjectId = "PRJ-GXW2",
        Title = "GX Works2 sample",
        Variables = variables ?? Variables()
    };

    private static LadderNetwork Net(string id, string? title, string? comment, LadderElement[] elements, LadderConnection[] connections)
        => new(id, title, comment, elements, connections, []);

    private static PowerRailLeft Rail() => PowerRailLeft.Create();
    private static PowerRailRight RailR() => PowerRailRight.Create();
    private static LadderElement No(string id, string variable) => new NormallyOpenContact { Id = id, Variable = variable };
    private static LadderElement Nc(string id, string variable) => new NormallyClosedContact { Id = id, Variable = variable };
    private static LadderElement Coil(string id, string variable) => new OutputCoil { Id = id, Variable = variable };
    private static LadderConnection W(string from, string to) => new(from, LadderElement.OutPort, to, LadderElement.InPort);

    /// <summary>Sample program covering the supported subset: contacts, coils, SET/RST, INV, TIM, CNT, comparison, MOV, vendor PLS.</summary>
    private static LadderProgram SampleProgram() => new(
        "P_GXW2", "GX Works2 sample",
        [
            Net("N1", "Start/stop", "Seal-in with the motor contact",
                [Rail(), No("C1", "Start"), Nc("C2", "Stop"), Coil("K1", "Motor"),
                 new RungComment { Id = "CM1", Text = "motor runs while Start is held" }, RailR()],
                [W(LadderNetwork.LeftRailId, "C1"), W("C1", "C2"), W("C2", "K1")]),

            Net("N2", "Parallel start", null,
                [Rail(), No("C3", "Start"), No("C4", "AuxStart"), Coil("K2", "Motor"), RailR()],
                [W(LadderNetwork.LeftRailId, "C3"), W(LadderNetwork.LeftRailId, "C4"), W("C3", "K2"), W("C4", "K2")]),

            Net("N3", "Timer", "TIM T0 K30",
                [Rail(), No("C5", "Motor"), new TimerOn { Id = "T1", Instance = "Ton1", Preset = "T#3s" }, RailR()],
                [W(LadderNetwork.LeftRailId, "C5"), W("C5", "T1")]),

            Net("N4", "Counter", "CNT C0 K5 plus a synthesised reset rung",
                [Rail(), No("C6", "Pulse"), new CounterUp { Id = "CN1", Instance = "Cnt1", Preset = "5", Reset = "Acknowledge" }, RailR()],
                [W(LadderNetwork.LeftRailId, "C6"), W("C6", "CN1")]),

            Net("N5", "Compare + move", null,
                [Rail(), new Compare { Id = "CMP1", Operator = "GT", OperandA = "Count", OperandB = "3" },
                 new Move { Id = "MV1", Source = "1", Target = "Done" }, RailR()],
                [W(LadderNetwork.LeftRailId, "CMP1"), W("CMP1", "MV1")]),

            Net("N6", "Set/reset", null,
                [Rail(), No("C7", "Start"), new SetCoil { Id = "K3", Variable = "Latched" },
                 new ResetCoil { Id = "K4", Variable = "Latched" }, RailR()],
                [W(LadderNetwork.LeftRailId, "C7"), W("C7", "K3"), W("C7", "K4")]),

            Net("N7", "Negated coil", null,
                [Rail(), No("C8", "Start"), new NegatedCoil { Id = "K5", Variable = "Inverted" }, RailR()],
                [W(LadderNetwork.LeftRailId, "C8"), W("C8", "K5")]),

            Net("N8", "Vendor instruction", "pass-through",
                [Rail(), No("C9", "Pulse"), new VendorInstruction { Id = "V1", Vendor = "Mitsubishi", InstructionCode = "PLS", Operands = ["M10"] }, RailR()],
                [W(LadderNetwork.LeftRailId, "C9"), W("C9", "V1")])
        ]);

    private static List<(string Instruction, string Operands)> Rows(string csv, GxWorks2Options? options = null)
        => GxWorks2InstructionList.Read(csv, options, out _)
            .Select(r => (r.Instruction, r.Operands))
            .ToList();

    private static List<(string Instruction, string Operands)> CompileSample(
        IReadOnlyList<VariableDefinition>? variables = null, GxWorks2Options? options = null)
    {
        var compiled = GxWorks2InstructionList.Compile(SampleProgram(), Project(variables), options);
        return Rows(GxWorks2InstructionList.ToCsv(compiled, options), options);
    }

    private static void AssertSequence(IReadOnlyList<(string Instruction, string Operands)> rows, params string[] expected)
    {
        for (var start = 0; start + expected.Length <= rows.Count; start++)
        {
            var matched = true;
            for (var offset = 0; offset < expected.Length; offset++)
            {
                var row = rows[start + offset];
                var text = row.Operands.Length == 0 ? row.Instruction : row.Instruction + " " + row.Operands;
                if (!string.Equals(text, expected[offset], StringComparison.Ordinal)) { matched = false; break; }
            }
            if (matched) return;
        }

        var actual = string.Join(" | ", rows.Select(r => r.Operands.Length == 0 ? r.Instruction : r.Instruction + " " + r.Operands));
        Assert.Fail($"Instruction sequence [{string.Join(" | ", expected)}] not found. Actual: {actual}");
    }

    // ---- capabilities --------------------------------------------------------------------------------------------

    [Fact]
    public void Capabilities_ClaimOnlyOfflineGeneration()
    {
        var report = Backend().GetCapabilities();

        Assert.Equal(VendorIdentity.MitsubishiGxWorks2, report.Identity);
        Assert.Equal("mitsubishi-gxworks2", report.Identity.VendorId);
        Assert.Equal(PlcVendor.Mitsubishi, report.Identity.Vendor);
        Assert.Equal(CapabilityStatus.Supported, report.StatusOf(LadderBackendFeatures.Generate));
        Assert.Equal(CapabilityStatus.Supported, report.StatusOf(LadderBackendFeatures.DeviceComments));
        Assert.Equal(CapabilityStatus.Supported, report.StatusOf(LadderBackendFeatures.ProgramText));
        Assert.Equal(CapabilityStatus.Unsupported, report.StatusOf(LadderBackendFeatures.Import));
        Assert.Equal(CapabilityStatus.Unsupported, report.StatusOf(LadderBackendFeatures.Build));
        Assert.Equal(CapabilityStatus.Unsupported, report.StatusOf(LadderBackendFeatures.Symbols));

        Assert.Empty(report.VerifiedOn);
        Assert.False(report.HasRealVerification);
        Assert.Equal(LadderBackendDisclaimers.Default, report.Disclaimer);
        Assert.Contains("未验证", report.Disclaimer, StringComparison.Ordinal);
        Assert.NotEmpty(report.RequiredTools);
        Assert.Contains(report.RequiredTools, tool => tool.Contains("NOT installed", StringComparison.Ordinal));
    }

    // ---- CSV structure and escaping ------------------------------------------------------------------------------

    [Fact]
    public void DeviceCommentCsv_HasDocumentedColumnsAndRows()
    {
        var table = GxWorks2DeviceComment.Build(Project());
        var csv = GxWorks2DeviceComment.ToCsv(table);
        var lines = csv.Split('\n', StringSplitOptions.RemoveEmptyEntries);

        Assert.Equal("Device,Comment", lines[0]);
        Assert.Equal("X0,Start push button", lines[1]);
        Assert.Equal("M90,Counter reset", lines[8]);
        Assert.Contains("D0,Speed setpoint", csv, StringComparison.Ordinal); // D0 is declared, so it is emitted too
        Assert.Equal(Variables().Count, table.Rows.Count);
        Assert.All(table.Rows, row => Assert.True(GxWorks2DeviceMap.IsPlausibleDevice(row.Device), row.Device));
    }

    [Fact]
    public void DeviceCommentCsv_HeaderCanBeDisabled()
    {
        var options = new GxWorks2Options { IncludeHeaderRow = false };
        var csv = GxWorks2DeviceComment.ToCsv(GxWorks2DeviceComment.Build(Project()), options);
        Assert.False(csv.StartsWith("Device,", StringComparison.Ordinal));
        Assert.True(GxWorks2DeviceComment.CheckFormat(csv, options).Passed);
    }

    [Fact]
    public void InstructionCsv_HasStepInstructionOperandsCommentColumns()
    {
        var compiled = GxWorks2InstructionList.Compile(SampleProgram(), Project());
        var csv = GxWorks2InstructionList.ToCsv(compiled);
        var lines = csv.Split('\n', StringSplitOptions.RemoveEmptyEntries);

        Assert.Equal("Step,Instruction,Operands,Comment", lines[0]);
        Assert.StartsWith("0,LD,X0,", lines[1], StringComparison.Ordinal);
        Assert.Equal(new[] { "Step", "Instruction", "Operands", "Comment" }, GxWorks2Options.InstructionHeader
            .Concat(new[] { "Comment" }).ToArray());
        Assert.Equal(4, new GxWorks2Options().InstructionColumnCount);
        Assert.Equal(3, new GxWorks2Options { IncludeCommentColumn = false }.InstructionColumnCount);
    }

    [Fact]
    public void Csv_EscapesCommaQuoteAndLineBreak()
    {
        Assert.Equal("plain", GxWorks2Csv.Escape("plain"));
        Assert.Equal("\"a,b\"", GxWorks2Csv.Escape("a,b"));
        Assert.Equal("\"say \"\"hi\"\"\"", GxWorks2Csv.Escape("say \"hi\""));
        Assert.Equal("a b", GxWorks2Csv.Escape("a\r\nb"));
        Assert.Equal(string.Empty, GxWorks2Csv.Escape(null));

        Assert.Equal("1,\"kon, \"\"x\"\"\",plain", GxWorks2Csv.FormatRow(["1", "kon, \"x\"", "plain"]));
        var parsed = GxWorks2Csv.ParseRow("1,\"kon, \"\"x\"\"\",plain");
        Assert.Equal(new[] { "1", "kon, \"x\"", "plain" }, parsed);
        Assert.Throws<FormatException>(() => GxWorks2Csv.ParseRow("\"unterminated"));
    }

    [Fact]
    public void DeviceCommentCsv_QuotesCommaAndQuoteInComment()
    {
        var variables = Variables();
        variables[0] = variables[0] with { Comment = "Start, \"main\" button" };
        var csv = GxWorks2DeviceComment.ToCsv(GxWorks2DeviceComment.Build(Project(variables)));

        Assert.Contains("X0,\"Start, \"\"main\"\" button\"", csv, StringComparison.Ordinal);

        var rows = GxWorks2DeviceComment.Read(csv, null, out var diagnostics);
        Assert.Empty(diagnostics);
        Assert.Equal("Start, \"main\" button", rows[0].Comment);
        Assert.True(GxWorks2DeviceComment.CheckFormat(csv).Passed);
    }

    [Fact]
    public void DeviceCommentCsv_SkipsVariablesWithoutAddressAndWarns()
    {
        var variables = Variables();
        variables.Add(V("Orphan", "BOOL", VariableKind.Internal, null));
        var table = GxWorks2DeviceComment.Build(Project(variables));

        Assert.DoesNotContain(table.Rows, row => row.Comment.Contains("Orphan", StringComparison.Ordinal));
        Assert.Contains(table.Diagnostics, d =>
            d.Code == GxWorks2Diagnostics.VariableWithoutDevice && d.Severity == DiagnosticSeverity.Warning);
    }

    [Fact]
    public void DeviceCommentCsv_ReportsDuplicateDevice()
    {
        var variables = Variables();
        variables.Add(V("AliasOfStart", "BOOL", VariableKind.Internal, "X0"));
        var table = GxWorks2DeviceComment.Build(Project(variables));

        Assert.Contains(table.Diagnostics, d => d.Code == GxWorks2Diagnostics.DuplicateDevice);
        Assert.Single(table.Rows, row => row.Device == "X0");
    }

    // ---- lowering ------------------------------------------------------------------------------------------------

    [Fact]
    public void Lowering_ExampleProgram_ProducesEverySupportedInstruction()
    {
        var rows = CompileSample();

        AssertSequence(rows, "LD X0", "ANI X1", "OUT Y0");            // series contacts + coil
        AssertSequence(rows, "LD X0", "OR X2", "OUT Y0");             // parallel contacts
        AssertSequence(rows, "LD Y0", "TIM T0 K30");                  // T#3s at a 100 ms time base
        AssertSequence(rows, "LD X3", "CNT C0 K5");                   // counter with its preset
        AssertSequence(rows, "LD M90", "RST C0");                     // counter reset emitted as its own rung
        AssertSequence(rows, "LD> D20 K3", "MOV K1 D10");             // comparison contact + move
        AssertSequence(rows, "LD X0", "SET M80");                     // SET coil
        AssertSequence(rows, "LD X0", "RST M80");                     // RST coil
        AssertSequence(rows, "LD X0", "INV", "OUT M82");               // negated coil
        AssertSequence(rows, "LD X3", "PLS M10");                     // Mitsubishi vendor instruction pass-through
    }

    [Fact]
    public void Lowering_StepsAreSequentialAndMonotonic()
    {
        var options = new GxWorks2Options { FirstStep = 10 };
        var compiled = GxWorks2InstructionList.Compile(SampleProgram(), Project(), options);

        Assert.NotEmpty(compiled.Rows);
        Assert.Equal(10, compiled.Rows[0].Step);
        for (var index = 1; index < compiled.Rows.Count; index++)
            Assert.Equal(compiled.Rows[index - 1].Step + 1, compiled.Rows[index].Step);
    }

    [Fact]
    public void Lowering_NegatedContactUsesAniAndEdgeContactsUsePAndF()
    {
        var program = new LadderProgram("P", "edges",
        [
            Net("N1", null, null,
                [Rail(), Nc("C1", "Stop"), new PositiveEdgeContact { Id = "C2", Variable = "Pulse" },
                 new NegativeEdgeContact { Id = "C3", Variable = "Pulse" }, Coil("K1", "Motor"), RailR()],
                [W(LadderNetwork.LeftRailId, "C1"), W("C1", "C2"), W("C2", "C3"), W("C3", "K1")])
        ]);

        var rows = Rows(GxWorks2InstructionList.ToCsv(GxWorks2InstructionList.Compile(program, Project())));
        AssertSequence(rows, "LDI X1", "ANDP X3", "ANDF X3", "OUT Y0");
    }

    [Fact]
    public void Lowering_TimerPresetRoundingIsReportedAsWarning()
    {
        var program = new LadderProgram("P", "rounding",
        [
            Net("N1", null, null,
                [Rail(), No("C1", "Start"), new TimerOn { Id = "T1", Instance = "Ton1", Preset = "T#250ms" }, RailR()],
                [W(LadderNetwork.LeftRailId, "C1"), W("C1", "T1")])
        ]);

        var compiled = GxWorks2InstructionList.Compile(program, Project());
        Assert.Contains(compiled.Rows, row => row.Instruction == "TIM" && row.Operands == "T0 K3");
        Assert.Contains(compiled.Diagnostics, d =>
            d.Code == GxWorks2Diagnostics.PresetConversion && d.Severity == DiagnosticSeverity.Warning);
    }

    [Fact]
    public void Lowering_UnsupportedElementIsRejectedWithError()
    {
        var program = new LadderProgram("P", "tof",
        [
            Net("N1", null, null,
                [Rail(), No("C1", "Start"), new TimerOff { Id = "T1", Instance = "Ton1", Preset = "T#1s" }, RailR()],
                [W(LadderNetwork.LeftRailId, "C1"), W("C1", "T1")])
        ]);

        var compiled = GxWorks2InstructionList.Compile(program, Project());

        Assert.True(compiled.HasErrors);
        Assert.Contains(compiled.Diagnostics, d =>
            d.Code == GxWorks2Diagnostics.UnsupportedElement && d.ElementId == "T1" && d.Severity == DiagnosticSeverity.Error);
        Assert.DoesNotContain(compiled.Rows, row => row.Instruction == "T1");
    }

    [Fact]
    public void Lowering_RejectsVendorInstructionOfAnotherVendor()
    {
        var program = new LadderProgram("P", "foreign",
        [
            Net("N1", null, null,
                [Rail(), new VendorInstruction { Id = "V1", Vendor = "Siemens", InstructionCode = "S", Operands = ["M0.0"] }, RailR()],
                [W(LadderNetwork.LeftRailId, "V1")])
        ]);

        var compiled = GxWorks2InstructionList.Compile(program, Project());
        Assert.Contains(compiled.Diagnostics, d => d.Code == GxWorks2Diagnostics.UnsupportedElement && d.ElementId == "V1");
        Assert.Empty(compiled.Rows);
    }

    [Fact]
    public void Lowering_MissingDeviceAddressIsAnError()
    {
        var variables = Variables();
        variables.Add(V("Orphan", "BOOL", VariableKind.Internal, null));
        var program = new LadderProgram("P", "orphan",
        [
            Net("N1", null, null,
                [Rail(), No("C1", "Orphan"), Coil("K1", "Motor"), RailR()],
                [W(LadderNetwork.LeftRailId, "C1"), W("C1", "K1")])
        ]);

        var compiled = GxWorks2InstructionList.Compile(program, Project(variables));

        Assert.Contains(compiled.Diagnostics, d =>
            d.Code == GxWorks2Diagnostics.UnresolvedOperand && d.Severity == DiagnosticSeverity.Error);
        Assert.Empty(compiled.Rows);
    }

    [Fact]
    public void Lowering_NestedParallelSeriesIsRejectedInsteadOfEmittedWrongly()
    {
        // (Start AND (AuxStart OR Pulse)) is not a plain LD/AND/OR series chain for this backend.
        var program = new LadderProgram("P", "nested",
        [
            Net("N1", null, null,
                [Rail(), No("C0", "Start"), No("C1", "AuxStart"), No("C2", "Pulse"), Coil("K1", "Motor"), RailR()],
                [W(LadderNetwork.LeftRailId, "C0"), W("C0", "C1"), W("C0", "C2"), W("C1", "K1"), W("C2", "K1")])
        ]);

        var compiled = GxWorks2InstructionList.Compile(program, Project());

        Assert.Contains(compiled.Diagnostics, d =>
            d.Code == GxWorks2Diagnostics.UnsupportedCondition && d.Severity == DiagnosticSeverity.Error);
        Assert.Empty(compiled.Rows);
    }

    [Fact]
    public void Lowering_RungCommentIsFoldedIntoTheCommentColumn()
    {
        var compiled = GxWorks2InstructionList.Compile(SampleProgram(), Project());

        Assert.DoesNotContain(compiled.Rows, row => row.Instruction.Contains("CM1", StringComparison.Ordinal));
        var first = compiled.Rows[0];
        Assert.NotNull(first.Comment);
        Assert.Contains("Start/stop", first.Comment!, StringComparison.Ordinal);
        Assert.Contains("motor runs while Start is held", first.Comment!, StringComparison.Ordinal);
        Assert.Contains(compiled.Diagnostics, d => d.Code == GxWorks2Diagnostics.CommentFolded);
    }

    [Theory]
    [InlineData("T#3s", 3000d)]
    [InlineData("T#500ms", 500d)]
    [InlineData("T#1m30s", 90000d)]
    [InlineData("T#1h", 3600000d)]
    [InlineData("T#2d", 172800000d)]
    [InlineData("time#1.5s", 1500d)]
    public void TimeLiteral_IsParsedToMilliseconds(string literal, double expected)
    {
        Assert.True(GxWorks2InstructionList.TryParseTimeLiteral(literal, out var milliseconds));
        Assert.Equal(expected, milliseconds, 3);
    }

    [Theory]
    [InlineData("3s")]
    [InlineData("T#")]
    [InlineData("T#abc")]
    [InlineData("X#3s")]
    [InlineData("")]
    public void TimeLiteral_RejectsAnythingElse(string literal)
        => Assert.False(GxWorks2InstructionList.TryParseTimeLiteral(literal, out _));

    // ---- generation ----------------------------------------------------------------------------------------------

    [Fact]
    public async Task Generate_WritesBothArtifactsAndFormatChecksThem()
    {
        var output = Path.Combine(_root, "generate");
        var result = await Backend().GenerateProjectAsync(Project(), SampleProgram(), Target(), output);

        Assert.Equal(GenerationStatus.Succeeded, result.Status);
        Assert.Equal(VerificationEvidence.FormatChecked, result.Evidence);
        Assert.NotEqual(VerificationEvidence.Imported, result.Evidence);
        Assert.False(result.HasErrors);

        Assert.Equal(2, result.Artifacts.Count);
        var comments = result.Artifacts.Single(a => a.Kind == GxWorks2DeviceComment.ArtifactKind);
        var instructions = result.Artifacts.Single(a => a.Kind == GxWorks2InstructionList.ArtifactKind);
        Assert.Equal("GXW2_DeviceComment.csv", comments.RelativePath);
        Assert.Equal("GXW2_InstructionList.csv", instructions.RelativePath);
        Assert.Equal(64, comments.Sha256.Length);
        Assert.All(result.Artifacts, artifact =>
        {
            var full = Path.Combine(output, artifact.RelativePath);
            Assert.True(File.Exists(full));
            Assert.Equal(new FileInfo(full).Length, artifact.ByteLength);
            Assert.Equal(artifact.Sha256, LadderArtifactWriter.Sha256Hex(File.ReadAllBytes(full)));
        });

        Assert.Equal(2, result.FormatChecks.Count);
        Assert.All(result.FormatChecks, check => Assert.True(check.Passed, check.Summary));
        Assert.Contains(result.FormatChecks, check => check.Checker == GxWorks2DeviceComment.Checker);
        Assert.Contains(result.FormatChecks, check => check.Checker == GxWorks2InstructionList.Checker);
        Assert.Equal(Path.GetFullPath(output), result.OutputDirectory);

        // UTF-8 without BOM, LF line endings: the artifacts stay diff-able and hash-stable.
        var bytes = File.ReadAllBytes(Path.Combine(output, instructions.RelativePath));
        Assert.NotEqual((byte)0xEF, bytes[0]);
        Assert.DoesNotContain("\r", File.ReadAllText(Path.Combine(output, instructions.RelativePath)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Generate_IsDeterministic()
    {
        var first = await Backend().GenerateProjectAsync(Project(), SampleProgram(), Target(), Path.Combine(_root, "a"));
        var second = await Backend().GenerateProjectAsync(Project(), SampleProgram(), Target(), Path.Combine(_root, "b"));

        Assert.Equal(
            first.Artifacts.Select(a => (a.Kind, a.Sha256)).ToList(),
            second.Artifacts.Select(a => (a.Kind, a.Sha256)).ToList());
    }

    [Fact]
    public async Task Generate_ReportsUnsupportedElementAsFailureButStillWritesFiles()
    {
        var program = new LadderProgram("P", "tof",
        [
            Net("N1", null, null,
                [Rail(), No("C1", "Start"), new TimerOff { Id = "T1", Instance = "Ton1", Preset = "T#1s" }, RailR()],
                [W(LadderNetwork.LeftRailId, "C1"), W("C1", "T1")])
        ]);

        var result = await Backend().GenerateProjectAsync(Project(), program, Target(), Path.Combine(_root, "failed"));

        Assert.Equal(GenerationStatus.Failed, result.Status);
        Assert.True(result.HasErrors);
        Assert.Contains(result.Diagnostics, d => d.Code == GxWorks2Diagnostics.UnsupportedElement);
        Assert.All(result.Artifacts, artifact => Assert.True(File.Exists(Path.Combine(_root, "failed", artifact.RelativePath))));
    }

    [Fact]
    public async Task Generate_RejectsForeignVendorId()
    {
        var target = Target();
        var result = await Backend().GenerateProjectAsync(Project(), SampleProgram(),
            target with { VendorId = "siemens-tia-portal" }, Path.Combine(_root, "vendor"));

        Assert.Equal(GenerationStatus.Failed, result.Status);
        Assert.Contains(result.Diagnostics, d =>
            d.Code == GxWorks2Diagnostics.VendorMismatch && d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public async Task Generate_WarnsOnUndeclaredProductLine()
    {
        var result = await Backend().GenerateProjectAsync(Project(), SampleProgram(),
            Target() with { ProductLine = "GX Works2 9.9 (unknown)" }, Path.Combine(_root, "productline"));

        Assert.Contains(result.Diagnostics, d =>
            d.Code == GxWorks2Diagnostics.ProductLineUnknown && d.Severity == DiagnosticSeverity.Warning);
        Assert.Equal(GenerationStatus.SucceededWithWarnings, result.Status);
    }

    [Fact]
    public async Task Generate_HonoursDocumentedOptions()
    {
        var options = new Dictionary<string, string>
        {
            ["GxWorks2.DeviceCommentFile"] = "comments.csv",
            ["GxWorks2.InstructionFile"] = "program.csv",
            ["GxWorks2.Delimiter"] = ";",
            ["GxWorks2.IncludeHeaderRow"] = "false",
            ["GxWorks2.IncludeCommentColumn"] = "false",
            ["GxWorks2.FirstStep"] = "5",
            ["GxWorks2.TimerBaseMs"] = "10",
            ["GxWorks2.AlwaysOnRelay"] = "SM400"
        };

        var output = Path.Combine(_root, "options");
        var result = await Backend().GenerateProjectAsync(Project(), SampleProgram(), Target(options), output);

        Assert.True(File.Exists(Path.Combine(output, "comments.csv")));
        var instructionFile = Path.Combine(output, "program.csv");
        Assert.True(File.Exists(instructionFile));

        var text = File.ReadAllText(instructionFile);
        Assert.DoesNotContain(",", text, StringComparison.Ordinal);
        Assert.StartsWith("5;LD;X0", text, StringComparison.Ordinal);
        Assert.Contains("TIM;T0 K300", text, StringComparison.Ordinal); // 3 s at a 10 ms base
        Assert.Equal(3, new GxWorks2Options { IncludeCommentColumn = false }.InstructionColumnCount);
        Assert.False(result.HasErrors);
    }

    [Fact]
    public async Task Generate_WarnsOnInvalidOptionValue()
    {
        var options = new Dictionary<string, string>
        {
            ["GxWorks2.TimerBaseMs"] = "zero",
            ["GxWorks2.DeviceCommentFile"] = "..\\escape.csv"
        };

        var result = await Backend().GenerateProjectAsync(Project(), SampleProgram(), Target(options), Path.Combine(_root, "badoptions"));

        Assert.Equal(2, result.Diagnostics.Count(d => d.Code == GxWorks2Diagnostics.InvalidOption));
        Assert.All(result.Artifacts, artifact => Assert.DoesNotContain("..", artifact.RelativePath, StringComparison.Ordinal));
    }

    // ---- format checks -------------------------------------------------------------------------------------------

    [Fact]
    public void FormatCheck_AcceptsGeneratedInstructionCsv()
    {
        var csv = GxWorks2InstructionList.ToCsv(GxWorks2InstructionList.Compile(SampleProgram(), Project()));
        var check = GxWorks2InstructionList.CheckFormat(csv);

        Assert.True(check.Passed, check.Summary);
        Assert.Equal(GxWorks2InstructionList.Checker, check.Checker);
        Assert.Contains("NOT verified", check.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public void FormatCheck_FailsOnWrongColumnCount()
    {
        var check = GxWorks2InstructionList.CheckFormat("Step,Instruction,Operands,Comment\n0,LD\n");
        Assert.False(check.Passed);
        Assert.Contains(check.Diagnostics, d => d.Code == GxWorks2Diagnostics.FormatCheckFailed);
    }

    [Fact]
    public void FormatCheck_FailsOnMissingHeader()
    {
        var check = GxWorks2InstructionList.CheckFormat("0,LD,X0\n1,OUT,Y0\n");
        Assert.False(check.Passed);
        Assert.Contains(check.Diagnostics, d => d.Message.Contains("header", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void FormatCheck_FailsOnNonMonotonicStepAndTooManyOperands()
    {
        var check = GxWorks2InstructionList.CheckFormat("Step,Instruction,Operands,Comment\n0,LD,X0,\n5,ADD,X0 X1 X2 D0,\n");
        Assert.False(check.Passed);
        Assert.Contains(check.Diagnostics, d => d.Message.Contains("steps must increase", StringComparison.Ordinal));
        Assert.Contains(check.Diagnostics, d => d.Message.Contains("more than 3", StringComparison.Ordinal));
    }

    [Fact]
    public void FormatCheck_DeviceCommentFailsOnDuplicateDevice()
    {
        var check = GxWorks2DeviceComment.CheckFormat("Device,Comment\nX0,one\nX0,two\n");
        Assert.False(check.Passed);
    }

    [Fact]
    public void FormatCheck_DeviceCommentFailsOnImplausibleDevice()
    {
        var check = GxWorks2DeviceComment.CheckFormat("Device,Comment\nnot-a-device,x\n");
        Assert.False(check.Passed);
    }

    // ---- import / build ------------------------------------------------------------------------------------------

    [Fact]
    public async Task Import_IsNotImplementedAndSaysSo()
    {
        var result = await Backend().ImportAsync(Path.Combine(_root, "missing.csv"));

        Assert.False(result.Success);
        Assert.Equal(VerificationEvidence.None, result.Evidence);
        Assert.Empty(result.Programs);
        Assert.Empty(result.Variables);
        Assert.Contains(result.Diagnostics, d => d.Code == GxWorks2Diagnostics.ImportNotImplemented);
        Assert.True(result.HasErrors);
    }

    [Fact]
    public async Task Build_IsUnavailableAndClaimsNothing()
    {
        var generation = await Backend().GenerateProjectAsync(Project(), SampleProgram(), Target(), Path.Combine(_root, "build"));
        var build = await Backend().BuildAsync(generation, Target());

        Assert.Equal(BuildStatus.Unavailable, build.Status);
        Assert.Equal(VerificationEvidence.Generated, build.Evidence);
        Assert.Equal(0, build.ErrorCount);
        Assert.Equal(0, build.WarningCount);
        Assert.Null(build.LogPath);
        Assert.Contains("未编译", build.Summary, StringComparison.Ordinal);
        Assert.DoesNotContain("Compiled", build.Summary, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(build.Diagnostics, d => d.Code == GxWorks2Diagnostics.NoBuildEngine);
    }

    [Fact]
    public async Task Generate_RequiresOutputDirectory()
    {
        await Assert.ThrowsAnyAsync<ArgumentException>(() =>
            Backend().GenerateProjectAsync(Project(), SampleProgram(), Target(), " "));
    }

    [Fact]
    public async Task Generate_RespectsCancellation()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Backend().GenerateProjectAsync(Project(), SampleProgram(), Target(), Path.Combine(_root, "cancelled"), cts.Token));
    }
}
