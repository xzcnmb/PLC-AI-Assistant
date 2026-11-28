using System.Globalization;
using PlcMcp.Contracts.Models;
using PlcMcp.Engineering.Domain;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Models;
using PlcMcp.Engineering.Testing.Scenarios;
using PlcMcp.Engineering.Testing.Simulation;

namespace PlcMcp.Engineering.Tests;

/// <summary>
/// TON Boolean-port closure tests: the canonical generator shape (declared IN/Q ports) executes,
/// the legacy ports-less shape and its legacy wire aliases (in == IN, out == Q, unnamed ports) keep
/// executing, while declared port sets are constrained to exactly IN/Q and numeric elapsed-time
/// pin wiring (ET/PT/CV, any casing) fails closed with E_SIM_TON_NUMERIC_PIN_UNSUPPORTED instead
/// of being silently run as a Bool. Also pins that the legacy aliases do not relax TOF/TP.
/// </summary>
public sealed class TonPortValidationTests
{
    [Fact]
    public void TonCanonicalGeneratorShapeExecutes()
    {
        var program = Program(Network("N1",
            Node("rail", LadderElementKind.PowerRailLeft),
            Node("start", LadderElementKind.NormallyOpenContact, "Start"),
            Ton("ton", "Done", 20, new LadderPort("IN", "in"), new LadderPort("Q", "out")),
            Node("coil", LadderElementKind.OutputCoil, "Run")),
            Conn("w1", "rail", "start"),
            Wire("w2", "start", "out", "ton", "IN"),
            Wire("w3", "ton", "Q", "coil", "in"));

        var result = LadderSimulator.Run(program, TonScenario("ton-canonical"), BoolVars("Start", "Done", "Run"));

        Assert.True(result.Passed, EngineeringDiagnosticText(result));
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Equal(new[] { false, false, true, true }, result.AssertionResults.Select(a => a.Actual));
    }

    [Fact]
    public void TonLegacyPortslessInOutShapeStillExecutes()
    {
        // Legacy IR0 shape: the TON node declared no ports and the wires used in/out aliases.
        var program = Program(Network("N1",
            Node("rail", LadderElementKind.PowerRailLeft),
            Node("start", LadderElementKind.NormallyOpenContact, "Start"),
            Ton("ton", "Done", 20),
            Node("coil", LadderElementKind.OutputCoil, "Run")),
            Conn("w1", "rail", "start"),
            Conn("w2", "start", "ton"),
            Conn("w3", "ton", "coil"));

        var result = LadderSimulator.Run(program, TonScenario("ton-legacy-inout"), BoolVars("Start", "Done", "Run"));

        Assert.True(result.Passed, EngineeringDiagnosticText(result));
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Equal(new[] { false, false, true, true }, result.AssertionResults.Select(a => a.Actual));
    }

    [Fact]
    public void TonLegacyUnnamedWiresStillExecute()
    {
        // railr carries the legacy unnamed right-rail wire target; conductor ports stay
        // uninterpreted and the TON accepts unnamed pins on both sides of the legacy shape.
        var program = Program(Network("N1",
            Node("rail", LadderElementKind.PowerRailLeft),
            Node("start", LadderElementKind.NormallyOpenContact, "Start"),
            Ton("ton", "Done", 20),
            Node("railr", LadderElementKind.PowerRailRight)),
            Conn("w1", "rail", "start"),
            Wire("w2", "start", "", "ton", ""),
            Wire("w3", "ton", "", "railr", ""));

        var scenario = new VerificationScenario
        {
            ScenarioId = "ton-legacy-unnamed",
            CycleMs = 10,
            DurationMs = 20,
            InitialValues = new Dictionary<string, bool> { ["Start"] = true },
            Assertions = new[]
            {
                new ScenarioAssertion { AtMs = 0, Variable = "Done", Expected = false },
                new ScenarioAssertion { AtMs = 10, Variable = "Done", Expected = false },
                new ScenarioAssertion { AtMs = 20, Variable = "Done", Expected = true }
            }
        };

        var result = LadderSimulator.Run(program, scenario, BoolVars("Start", "Done"));

        Assert.True(result.Passed, EngineeringDiagnosticText(result));
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Equal(new[] { false, false, true }, result.AssertionResults.Select(a => a.Actual));
    }

    [Theory]
    [InlineData("ET")]
    [InlineData("PT")]
    [InlineData("CV")]
    [InlineData("et")]
    [InlineData("Pt")]
    public void TonRejectsNumericPinAsInputWire(string pin)
    {
        var program = Program(Network("N1",
            Node("rail", LadderElementKind.PowerRailLeft),
            Ton("ton", "Done", 20, new LadderPort("IN", "in"), new LadderPort("Q", "out"))),
            Wire("w1", "rail", "out", "ton", pin));

        var result = LadderSimulator.Run(program, EmptyScenario("ton-numeric-input-" + pin));

        Assert.False(result.Passed);
        Assert.Contains(result.Diagnostics, diagnostic =>
            diagnostic.Code == "E_SIM_TON_NUMERIC_PIN_UNSUPPORTED" && diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Code == "E_SIM_TIMER_PORTS");
        Assert.Equal(0, result.ScanCount);
    }

    [Theory]
    [InlineData("ET")]
    [InlineData("PT")]
    [InlineData("CV")]
    [InlineData("Et")]
    public void TonRejectsNumericPinAsSourceWire(string pin)
    {
        var program = Program(Network("N1",
            Node("rail", LadderElementKind.PowerRailLeft),
            Ton("ton", "Done", 20, new LadderPort("IN", "in"), new LadderPort("Q", "out")),
            Node("coil", LadderElementKind.OutputCoil, "Run")),
            Wire("w1", "rail", "out", "ton", "IN"),
            Wire("w2", "ton", pin, "coil", "in"));

        var result = LadderSimulator.Run(program, EmptyScenario("ton-numeric-source-" + pin));

        Assert.False(result.Passed);
        Assert.Contains(result.Diagnostics, diagnostic =>
            diagnostic.Code == "E_SIM_TON_NUMERIC_PIN_UNSUPPORTED" && diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Equal(0, result.ScanCount);
    }

    [Theory]
    [InlineData("X1")]
    [InlineData("Q")]
    [InlineData("CU")]
    public void TonRejectsUnknownOrReversedInputPin(string pin)
    {
        var program = Program(Network("N1",
            Node("rail", LadderElementKind.PowerRailLeft),
            Ton("ton", "Done", 20)),
            Wire("w1", "rail", "out", "ton", pin));

        var result = LadderSimulator.Run(program, EmptyScenario("ton-bad-input-" + pin));

        Assert.False(result.Passed);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == "E_SIM_TIMER_INPUT_PIN");
        Assert.Equal(0, result.ScanCount);
    }

    [Theory]
    [InlineData("IN")]
    [InlineData("in")]
    [InlineData("X1")]
    public void TonRejectsUnknownOrReversedOutputPin(string pin)
    {
        var program = Program(Network("N1",
            Node("rail", LadderElementKind.PowerRailLeft),
            Ton("ton", "Done", 20),
            Node("coil", LadderElementKind.OutputCoil, "Run")),
            Conn("w1", "rail", "ton"),
            Wire("w2", "ton", pin, "coil", "in"));

        var result = LadderSimulator.Run(program, EmptyScenario("ton-bad-output-" + pin));

        Assert.False(result.Passed);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == "E_SIM_TIMER_OUTPUT_PIN");
        Assert.Equal(0, result.ScanCount);
    }

    [Fact]
    public void TonRejectsExtraOrDuplicateDeclaredPorts()
    {
        var extraPort = Program(Network("N1",
            Node("rail", LadderElementKind.PowerRailLeft),
            Ton("ton", "Done", 20, new LadderPort("IN", "in"), new LadderPort("Q", "out"), new LadderPort("ET", "out"))),
            Wire("w1", "rail", "out", "ton", "IN"));
        var extraResult = LadderSimulator.Run(extraPort, EmptyScenario("ton-extra-port"));
        Assert.False(extraResult.Passed);
        Assert.Contains(extraResult.Diagnostics, diagnostic => diagnostic.Code == "E_SIM_TIMER_PORTS");
        Assert.Equal(0, extraResult.ScanCount);

        var duplicatePort = Program(Network("N1",
            Node("rail", LadderElementKind.PowerRailLeft),
            Ton("ton", "Done", 20, new LadderPort("IN", "in"), new LadderPort("IN", "in"), new LadderPort("Q", "out"))),
            Wire("w1", "rail", "out", "ton", "IN"));
        var duplicateResult = LadderSimulator.Run(duplicatePort, EmptyScenario("ton-duplicate-port"));
        Assert.False(duplicateResult.Passed);
        Assert.Contains(duplicateResult.Diagnostics, diagnostic => diagnostic.Code == "E_SIM_TIMER_PORTS");
        Assert.Equal(0, duplicateResult.ScanCount);
    }

    [Fact]
    public void TonRejectsDeclaredPortDirectionMismatch()
    {
        var program = Program(Network("N1",
            Node("rail", LadderElementKind.PowerRailLeft),
            Ton("ton", "Done", 20, new LadderPort("IN", "out"), new LadderPort("Q", "in"))),
            Wire("w1", "rail", "out", "ton", "IN"));

        var result = LadderSimulator.Run(program, EmptyScenario("ton-port-direction"));

        Assert.False(result.Passed);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == "E_SIM_TIMER_PORT_DIRECTION");
        Assert.Equal(0, result.ScanCount);
    }

    [Theory]
    [InlineData(LadderElementKind.TimerOff)]
    [InlineData(LadderElementKind.TimerPulse)]
    public void TofAndTpKeepRejectingLegacyOutAlias(LadderElementKind kind)
    {
        // The TON legacy alias (out == Q) must not leak into TOF/TP port rules.
        var timer = new LadderNode
        {
            Id = "timer",
            Kind = kind,
            Variable = "Done",
            Parameters = new Dictionary<string, string> { ["presetMs"] = "20" },
            Ports = new[] { new LadderPort("IN", "in"), new LadderPort("Q", "out") }
        };
        var program = Program(Network("N1",
            Node("rail", LadderElementKind.PowerRailLeft),
            timer,
            Node("coil", LadderElementKind.OutputCoil, "Run")),
            Wire("w1", "rail", "out", "timer", "IN"),
            Wire("w2", "timer", "out", "coil", "in"));

        var result = LadderSimulator.Run(program, EmptyScenario("tof-tp-out-alias"));

        Assert.False(result.Passed);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == "E_SIM_TIMER_OUTPUT_PIN");
        Assert.Equal(0, result.ScanCount);
    }

    private static LadderNode Node(string id, LadderElementKind kind, string? variable = null)
        => new() { Id = id, Kind = kind, Variable = variable };

    private static LadderNode Ton(string id, string variable, int presetMs, params LadderPort[] ports)
        => new()
        {
            Id = id,
            Kind = LadderElementKind.TimerOn,
            Variable = variable,
            Parameters = new Dictionary<string, string>
            {
                ["presetMs"] = presetMs.ToString(CultureInfo.InvariantCulture)
            },
            Ports = ports
        };

    private static LadderConnection Conn(string id, string source, string target)
        => new(id, source, "out", target, "in");

    private static LadderConnection Wire(string id, string source, string sourcePort, string target, string targetPort)
        => new(id, source, sourcePort, target, targetPort);

    private static LadderNetwork Network(string id, params LadderNode[] nodes)
        => new() { Id = id, Nodes = nodes };

    private static LadderProgram Program(LadderNetwork network, params LadderConnection[] connections)
        => new()
        {
            ProgramId = "MAIN",
            Networks = new[] { new LadderNetwork { Id = network.Id, Nodes = network.Nodes, Connections = connections } }
        };

    private static VerificationScenario TonScenario(string id) => new()
    {
        ScenarioId = id,
        CycleMs = 10,
        DurationMs = 20,
        InitialValues = new Dictionary<string, bool> { ["Start"] = true },
        Assertions = new[]
        {
            new ScenarioAssertion { AtMs = 0, Variable = "Done", Expected = false },
            new ScenarioAssertion { AtMs = 10, Variable = "Run", Expected = false },
            new ScenarioAssertion { AtMs = 20, Variable = "Done", Expected = true },
            new ScenarioAssertion { AtMs = 20, Variable = "Run", Expected = true }
        }
    };

    private static VerificationScenario EmptyScenario(string id)
        => new() { ScenarioId = id, CycleMs = 10, DurationMs = 20 };

    private static EngineeringVariable[] BoolVars(params string[] symbols)
        => symbols.Select(s => new EngineeringVariable { Symbol = s, DataType = PlcDataType.Bool }).ToArray();

    private static string EngineeringDiagnosticText(SimulationResult result)
        => string.Join("; ", result.Diagnostics.Select(d => $"{d.Code}:{d.Message}"));
}
