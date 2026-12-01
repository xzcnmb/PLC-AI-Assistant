using System.Text.Json;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Models;
using Xunit;

namespace PlcMcp.Engineering.Tests.Ladder;

/// <summary>Locks the JSON contract and port semantics of the ladder IR (schema 1.0). Every generator/backend depends on these.</summary>
public class LadderIrContractTests
{
    public static LadderProgram SampleProgram() => new(
        "P1", "Sample",
        [
            new LadderNetwork("N1", "Start/stop", "Seal-in",
            [
                PowerRailLeft.Create(),
                new NormallyOpenContact { Id = "C1", Variable = "Start", SourceRequirementIds = ["R1"], Comment = "start pb" },
                new NormallyClosedContact { Id = "C2", Variable = "Stop" },
                new PositiveEdgeContact { Id = "C3", Variable = "Pulse" },
                new NegativeEdgeContact { Id = "C4", Variable = "Pulse" },
                new OutputCoil { Id = "K1", Variable = "Run" },
                new SetCoil { Id = "K2", Variable = "Latched" },
                new ResetCoil { Id = "K3", Variable = "Latched" },
                new NegatedCoil { Id = "K4", Variable = "Inverted" },
                new TimerOn { Id = "T1", Preset = "T#3s", Instance = "Ton1" },
                new TimerOff { Id = "T2", Preset = "T#500ms", Instance = "Tof1" },
                new TimerPulse { Id = "T3", Preset = "T#1m30s", Instance = "Tp1" },
                new CounterUp { Id = "CN1", Instance = "Cnt1", Preset = "5", Reset = "Reset" },
                new CounterDown { Id = "CN2", Instance = "Cnt2", Preset = "3", Load = "Load" },
                new CounterUpDown { Id = "CN3", Instance = "Cnt3", Preset = "10", CountDown = "Down", Reset = "Reset", Load = "Load" },
                new Compare { Id = "CMP1", Operator = "GT", OperandA = "Cnt1.CV", OperandB = "3" },
                new Move { Id = "MV1", Source = "1", Target = "Done" },
                new Arithmetic { Id = "AR1", Operator = "ADD", OperandA = "A", OperandB = "B", Target = "Sum" },
                new FunctionBlockCall { Id = "FB1", BlockType = "RS", Instance = "Rs1", Arguments = new Dictionary<string, string> { ["S"] = "Set", ["R1"] = "Reset" } },
                new VendorInstruction { Id = "V1", Vendor = "Mitsubishi", InstructionCode = "PLS", Operands = ["M10"] },
                new RungComment { Id = "CM1", Text = "note" },
                PowerRailRight.Create()
            ],
            [new LadderConnection(LadderNetwork.LeftRailId, "Out", "C1", "In"), new LadderConnection("C1", "Out", "K1", "In")],
            ["R1"])
        ]);

    [Fact]
    public void RoundTrip_PreservesEveryElementKind()
    {
        var original = SampleProgram();
        var json = JsonSerializer.Serialize(original, LadderIrSchema.JsonOptions);
        var back = JsonSerializer.Deserialize<LadderProgram>(json, LadderIrSchema.JsonOptions);

        Assert.NotNull(back);
        Assert.Equal(original.ProgramId, back!.ProgramId); // records hold IReadOnlyList members → compare by parts; deep equality is the re-serialization below
        Assert.Equal(original.Title, back!.Title);
        Assert.Equal(original.SchemaVersion, back!.SchemaVersion);
        Assert.Equal(original.Networks[0].Elements.Select(e => e.GetType()), back!.Networks[0].Elements.Select(e => e.GetType()));
        Assert.Equal(json, JsonSerializer.Serialize(back, LadderIrSchema.JsonOptions));
    }

    [Fact]
    public void Json_UsesKindDiscriminatorAndCamelCase()
    {
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(SampleProgram(), LadderIrSchema.JsonOptions));
        var root = doc.RootElement;
        Assert.Equal("P1", root.GetProperty("programId").GetString());
        Assert.Equal(LadderIrSchema.Version, root.GetProperty("schemaVersion").GetString());

        var elements = root.GetProperty("networks")[0].GetProperty("elements");
        Assert.Equal("PowerRailLeft", elements[0].GetProperty("kind").GetString());
        Assert.Equal("NormallyOpenContact", elements[1].GetProperty("kind").GetString());
        Assert.Equal("Start", elements[1].GetProperty("variable").GetString());
        Assert.Equal("R1", elements[1].GetProperty("sourceRequirementIds")[0].GetString());
        Assert.Equal("T#3s", elements[9].GetProperty("preset").GetString());
        Assert.Equal("Ton1", elements[9].GetProperty("instance").GetString());
        Assert.Equal("Reset", elements[12].GetProperty("reset").GetString());

        var conns = root.GetProperty("networks")[0].GetProperty("connections");
        Assert.Equal(LadderNetwork.LeftRailId, conns[0].GetProperty("from").GetString());
        Assert.Equal("Out", conns[0].GetProperty("fromPort").GetString());
        Assert.Equal("In", conns[0].GetProperty("toPort").GetString());
    }

    [Fact]
    public void MissingRequiredProperty_ThrowsJsonException()
    {
        const string json = """{"programId":"P","networks":[{"id":"N","elements":[{"kind":"NormallyOpenContact","variable":"X"}],"connections":[],"sourceRequirementIds":[]}]}""";
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<LadderProgram>(json, LadderIrSchema.JsonOptions));
    }

    [Fact]
    public void UnknownKind_ThrowsJsonException()
    {
        const string json = """{"programId":"P","networks":[{"id":"N","elements":[{"kind":"Foo","id":"1"}],"connections":[],"sourceRequirementIds":[]}]}""";
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<LadderProgram>(json, LadderIrSchema.JsonOptions));
    }

    [Fact]
    public void PortRules_MatchSchema()
    {
        foreach (var element in SampleProgram().Networks[0].Elements)
        {
            var expectedIn = element is not (PowerRailLeft or RungComment);
            var expectedOut = element is PowerRailLeft or NormallyOpenContact or NormallyClosedContact or PositiveEdgeContact
                or NegativeEdgeContact or Compare;
            Assert.Equal(expectedIn, LadderIrSchema.HasInPort(element));
            Assert.Equal(expectedOut, LadderIrSchema.HasOutPort(element));
            Assert.Equal(expectedIn && expectedOut, LadderIrSchema.ConductsPower(element));
            Assert.Equal(expectedIn && !expectedOut, LadderIrSchema.IsTerminal(element));
        }
        Assert.True(LadderIrSchema.HasInPort(PowerRailRight.Create())); // the right rail is the power sink
        Assert.False(LadderIrSchema.HasOutPort(PowerRailRight.Create()));
        Assert.True(LadderIrSchema.IsTerminal(PowerRailRight.Create()));
    }

    [Fact]
    public void ElementTypes_ContainAllKinds()
    {
        Assert.Equal(22, LadderIrSchema.ElementTypes.Count);
        Assert.Equal("RungComment", LadderIrSchema.KindOf(new RungComment { Id = "c", Text = "t" }));
        Assert.Equal("TimerOn", LadderIrSchema.KindOf(new TimerOn { Id = "t", Preset = "T#1s", Instance = "I" }));
    }

    [Fact]
    public void InstanceMembers_CoverEveryTimerAndCounter()
    {
        foreach (var kind in new[] { nameof(TimerOn), nameof(TimerOff), nameof(TimerPulse), nameof(CounterUp), nameof(CounterDown), nameof(CounterUpDown) })
            Assert.True(LadderIrSchema.InstanceMembers.ContainsKey(kind), kind);
        Assert.Equal(["Q", "ET"], LadderIrSchema.InstanceMembers[nameof(TimerOn)]);
        Assert.Equal(["QU", "QD", "CV"], LadderIrSchema.InstanceMembers[nameof(CounterUpDown)]);
    }

    [Fact]
    public void Rails_UseStableIds()
    {
        Assert.Equal("RAIL_L", PowerRailLeft.Create().Id);
        Assert.Equal("RAIL_R", PowerRailRight.Create().Id);
        Assert.Equal("In", LadderElement.InPort);
        Assert.Equal("Out", LadderElement.OutPort);
    }

    [Fact]
    public void Diagnostic_SerializesSeverityAsString()
    {
        var d = new LadderDiagnostic(DiagnosticSeverity.Warning, "LDR-001", "msg", "N1", "C1", "R1");
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(d, LadderIrSchema.JsonOptions));
        Assert.Equal("Warning", doc.RootElement.GetProperty("severity").GetString());
        Assert.Equal("R1", doc.RootElement.GetProperty("requirementId").GetString());
    }
}
