using PlcMcp.Engineering.Analyzers;
using PlcMcp.Engineering.Generators.Text;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Models;
using PlcMcp.Engineering.Projects;
using Xunit;

namespace PlcMcp.Engineering.Tests.Generators.Text;

/// <summary>
/// Ladder IR → Structured Text. The condition text comes from <see cref="LadderConditionGraph.ReduceAll"/>, so these tests
/// pin both the ST shape (IF … THEN … END_IF, TON/CTU calls, NOT assignment) and the agreement with
/// <see cref="LadderConditionText.ToText"/>.
/// </summary>
public class LadderToStGeneratorTests
{
    private static LadderProgram Program(params LadderNetwork[] networks)
        => new("prog-1", "Demo", networks, LadderIrSchema.Version);

    private static LadderNetwork Network(string id, List<LadderElement> extra, params (string From, string To)[] wires)
        => Network(id, null, null, extra, wires);

    private static LadderNetwork Network(
        string id,
        string? title,
        string? comment,
        List<LadderElement> extra,
        params (string From, string To)[] wires)
    {
        var elements = new List<LadderElement> { PowerRailLeft.Create() };
        elements.AddRange(extra);
        elements.Add(PowerRailRight.Create());
        var connections = wires.Select(w => new LadderConnection(w.From, LadderElement.OutPort, w.To, LadderElement.InPort)).ToList();
        return new LadderNetwork(id, title, comment, elements, connections, []);
    }

    private static LadderElement Contact(string id, bool nc = false, string? variable = null)
        => nc
            ? new NormallyClosedContact { Id = id, Variable = variable ?? id }
            : new NormallyOpenContact { Id = id, Variable = variable ?? id };


    private static IReadOnlyList<string> Block(string st, string startKeyword, string endKeyword)
    {
        var lines = st.Split('\n');
        var from = Array.IndexOf(lines, startKeyword);
        var to = from < 0 ? -1 : Array.IndexOf(lines, endKeyword, from + 1);
        Assert.True(from >= 0 && to > from, $"'{startKeyword}' .. '{endKeyword}' block not found.");
        return lines[(from + 1)..to];
    }

    // ---- shape ---------------------------------------------------------------------------------------------------

    [Fact]
    public void StartStopLatch_EmitsOrdinaryCoilAssignmentEveryScan()
    {
        var network = Network("N1", [Contact("Start"), Contact("Stop", nc: true), new OutputCoil { Id = "K1", Variable = "Run" }],
            (LadderNetwork.LeftRailId, "Start"), ("Start", "Stop"), ("Stop", "K1"));

        var result = new LadderToStGenerator().Generate(Program(network));

        Assert.False(result.HasErrors);
        Assert.Equal("Main", result.PouName);
        Assert.Contains("PROGRAM Main", result.Text);
        Assert.Contains("END_PROGRAM", result.Text);
        Assert.Contains("    Run := Start AND NOT Stop;", result.Text);
        Assert.DoesNotContain("IF Start AND NOT Stop THEN", result.Text);
        Assert.Contains("    Run : BOOL;", result.Text);
    }

    [Fact]
    public void OrdinaryAndLatchedCoils_PreserveTheirDifferentScanSemantics()
    {
        var network = Network("N1",
            [Contact("Enable"), new OutputCoil { Id = "K1", Variable = "Run" },
             new SetCoil { Id = "K2", Variable = "Latched" },
             new ResetCoil { Id = "K3", Variable = "ResetLatched" }],
            (LadderNetwork.LeftRailId, "Enable"), ("Enable", "K1"), ("Enable", "K2"), ("Enable", "K3"));

        var result = new LadderToStGenerator().Generate(Program(network));

        Assert.False(result.HasErrors);
        // A direct assignment withdraws Run on the first scan with Enable=FALSE.
        Assert.Contains("    Run := Enable;", result.Text);
        Assert.DoesNotContain("Run := TRUE;", result.Text);
        // Set/reset outputs retain their previous value while the rung is false.
        Assert.Contains("IF Enable THEN\n        Latched := TRUE;\n    END_IF;", result.Text);
        Assert.Contains("IF Enable THEN\n        ResetLatched := FALSE;\n    END_IF;", result.Text);
    }

    [Fact]
    public void Timer_EmitsTonCallAndTonDeclaration_WithoutIfWrapper()
    {
        var timerNetwork = Network("N1", "Delayed alarm", "Ton1 times out 3 s after Run goes high.",
            [Contact("Run"), new TimerOn { Id = "T1", Instance = "Ton1", Preset = "T#3s" }],
            (LadderNetwork.LeftRailId, "Run"), ("Run", "T1"));
        var readNetwork = Network("N2", [Contact("T1Q", variable: "Ton1.Q"), new OutputCoil { Id = "K2", Variable = "Alarm" }],
            (LadderNetwork.LeftRailId, "T1Q"), ("T1Q", "K2"));

        var result = new LadderToStGenerator().Generate(Program(timerNetwork, readNetwork));

        Assert.False(result.HasErrors);
        // A timer must be called every scan so IN can go FALSE and ET can reset; wrapping it in IF would latch IN.
        Assert.Contains("Ton1(IN := Run, PT := T#3s);", result.Text);
        Assert.DoesNotContain("IF Run THEN", result.Text);
        Assert.Contains("    Ton1 : TON;", result.Text);
        Assert.Contains("    Alarm := Ton1.Q;", result.Text);
    }

    [Fact]
    public void NegatedCoil_EmitsNotAssignment()
    {
        var compound = Network("N1", [Contact("Start"), Contact("Stop", nc: true), new NegatedCoil { Id = "K1", Variable = "Lamp" }],
            (LadderNetwork.LeftRailId, "Start"), ("Start", "Stop"), ("Stop", "K1"));
        var single = Network("N2", [Contact("Start"), new NegatedCoil { Id = "K2", Variable = "Idle" }],
            (LadderNetwork.LeftRailId, "Start"), ("Start", "K2"));

        var result = new LadderToStGenerator().Generate(Program(compound, single));

        Assert.False(result.HasErrors);
        // (/) holds the inverse of the rung, so the condition must be parenthesised for AND.
        Assert.Contains("Lamp := NOT (Start AND NOT Stop);", result.Text);
        // A single contact needs no parentheses.
        Assert.Contains("Idle := NOT Start;", result.Text);
    }

    [Fact]
    public void MultipleNetworks_AreEmittedInScanOrder()
    {
        var first = Network("N1", "First", null, [Contact("A"), new OutputCoil { Id = "K1", Variable = "First" }],
            (LadderNetwork.LeftRailId, "A"), ("A", "K1"));
        var second = Network("N2", "Second", null, [Contact("B"), new OutputCoil { Id = "K2", Variable = "Second" }],
            (LadderNetwork.LeftRailId, "B"), ("B", "K2"));
        var third = Network("N3", "Third", null, [Contact("C"), new SetCoil { Id = "K3", Variable = "Third" }],
            (LadderNetwork.LeftRailId, "C"), ("C", "K3"));

        var text = new LadderToStGenerator().Generate(Program(first, second, third)).Text;

        var n1 = text.IndexOf("(* N1: First *)", StringComparison.Ordinal);
        var n2 = text.IndexOf("(* N2: Second *)", StringComparison.Ordinal);
        var n3 = text.IndexOf("(* N3: Third *)", StringComparison.Ordinal);
        Assert.True(n1 >= 0 && n1 < n2 && n2 < n3, "Networks must be emitted top to bottom.");

        var s1 = text.IndexOf("First := A;", StringComparison.Ordinal);
        var s2 = text.IndexOf("Second := B;", StringComparison.Ordinal);
        var s3 = text.IndexOf("Third := TRUE;", StringComparison.Ordinal);
        Assert.True(s1 >= 0 && s1 < s2 && s2 < s3, "Statements must follow network order.");
    }

    // ---- condition agreement with LadderConditionText -------------------------------------------------------------

    [Fact]
    public void ConditionText_MatchesLadderConditionText_ForEveryReducedRung()
    {
        // Series, parallel, nested series-parallel and a compare with an ST-symbol operator.
        var series = Network("N1", [Contact("Start"), Contact("Stop", nc: true), new OutputCoil { Id = "K1", Variable = "R1" }],
            (LadderNetwork.LeftRailId, "Start"), ("Start", "Stop"), ("Stop", "K1"));
        var parallel = Network("N2", [Contact("A"), Contact("B"), new OutputCoil { Id = "K2", Variable = "R2" }],
            (LadderNetwork.LeftRailId, "A"), (LadderNetwork.LeftRailId, "B"), ("A", "K2"), ("B", "K2"));
        var nested = Network("N3", [Contact("A"), Contact("B"), Contact("C"), new OutputCoil { Id = "K3", Variable = "R3" }],
            (LadderNetwork.LeftRailId, "A"), (LadderNetwork.LeftRailId, "B"), ("A", "C"), ("B", "C"), ("C", "K3"));
        var compare = Network("N4",
            [new Compare { Id = "CMP", Operator = ">=", OperandA = "Cnt1.CV", OperandB = "5" },
             new OutputCoil { Id = "K4", Variable = "R4" }],
            (LadderNetwork.LeftRailId, "CMP"), ("CMP", "K4"));

        var networks = new[] { series, parallel, nested, compare };
        var reductions = networks
            .Select(network => LadderConditionGraph.Reduce(network, network.Elements.Single(e => e is OutputCoil)))
            .ToList();

        // The generator's condition text is the neutral text of the same tree …
        Assert.Equal(
            reductions.Select(r => LadderConditionText.ToText(r.Condition)).ToList(),
            reductions.Select(r => LadderToStGenerator.ConditionText(r.Condition)).ToList());

        // The same condition must be assigned unconditionally to each ordinary coil.
        var text = new LadderToStGenerator().Generate(Program(networks)).Text;
        for (var i = 0; i < reductions.Count; i++)
            Assert.Contains($"R{i + 1} := {LadderConditionText.ToText(reductions[i].Condition)};", text);
    }

    [Fact]
    public void ComparisonOperators_AreTranslatedToStSymbols()
    {
        Assert.Equal("N = 5", LadderToStGenerator.ConditionText(new CompareCondition("EQ", "N", "5")));
        Assert.Equal("N <> 5", LadderToStGenerator.ConditionText(new CompareCondition("NE", "N", "5")));
        Assert.Equal("N > 5", LadderToStGenerator.ConditionText(new CompareCondition("GT", "N", "5")));
        Assert.Equal("N >= 5", LadderToStGenerator.ConditionText(new CompareCondition("GE", "N", "5")));
        Assert.Equal("N < 5", LadderToStGenerator.ConditionText(new CompareCondition("LT", "N", "5")));
        Assert.Equal("N <= 5", LadderToStGenerator.ConditionText(new CompareCondition("LE", "N", "5")));

        // Operators that already are ST operators pass through unchanged (agreement with the neutral text).
        Assert.Equal("N >= 5", LadderConditionText.ToText(new CompareCondition(">=", "N", "5")));
        Assert.Equal("N >= 5", LadderToStGenerator.ConditionText(new CompareCondition(">=", "N", "5")));
        Assert.Equal("N <> 5", LadderToStGenerator.ConditionText(new CompareCondition("<>", "N", "5")));

        var network = Network("N1",
            [new Compare { Id = "CMP", Operator = "EQ", OperandA = "Mode", OperandB = "2" },
             new OutputCoil { Id = "K1", Variable = "Auto" }],
            (LadderNetwork.LeftRailId, "CMP"), ("CMP", "K1"));

        Assert.Contains("Auto := Mode = 2;", new LadderToStGenerator().Generate(Program(network)).Text);
    }

    // ---- other statements ----------------------------------------------------------------------------------------

    [Fact]
    public void CounterUp_EmitsCtuCallWithResetAndPreset()
    {
        var network = Network("N1",
            [Contact("Count"), new CounterUp { Id = "C1", Instance = "Ctu1", Preset = "10", Reset = "Reset1" }],
            (LadderNetwork.LeftRailId, "Count"), ("Count", "C1"));

        var result = new LadderToStGenerator().Generate(Program(network));

        Assert.False(result.HasErrors);
        Assert.Contains("Ctu1(CU := Count, RESET := Reset1, PV := 10);", result.Text);
        Assert.Contains("    Ctu1 : CTU;", result.Text);
    }

    [Fact]
    public void CounterUpDown_EmitsCtudCallWithDefaultsForMissingInputs()
    {
        var network = Network("N1",
            [Contact("Count"), new CounterUpDown { Id = "C1", Instance = "Ctud1", Preset = "5" }],
            (LadderNetwork.LeftRailId, "Count"), ("Count", "C1"));

        var text = new LadderToStGenerator().Generate(Program(network)).Text;

        Assert.Contains("Ctud1(CU := Count, CD := FALSE, RESET := FALSE, LOAD := FALSE, PV := 5);", text);
        Assert.Contains("    Ctud1 : CTUD;", text);
    }

    [Fact]
    public void ArithmeticAndMove_RunOnlyWhenTheRungConducts()
    {
        var network = Network("N1",
            [Contact("X"),
             new Arithmetic { Id = "ADD1", Operator = "ADD", OperandA = "Count", OperandB = "1", Target = "Count" },
             new Move { Id = "MOV1", Source = "0", Target = "Sum" }],
            (LadderNetwork.LeftRailId, "X"), ("X", "ADD1"), ("X", "MOV1"));

        var text = new LadderToStGenerator().Generate(Program(network)).Text;

        Assert.Contains("    IF X THEN\n        Count := Count + 1;\n    END_IF;", text);
        Assert.Contains("    IF X THEN\n        Sum := 0;\n    END_IF;", text);
    }

    [Fact]
    public void FunctionBlockTypeNames_CoverExactlyTheTimerAndCounterKindsOfTheIrSchema()
    {
        Assert.Equal(
            LadderIrSchema.InstanceMembers.Keys.OrderBy(k => k, StringComparer.Ordinal),
            LadderToStGenerator.FunctionBlockTypeNames.Keys.OrderBy(k => k, StringComparer.Ordinal));

        Assert.Equal("TON", LadderToStGenerator.FunctionBlockTypeNames[nameof(TimerOn)]);
        Assert.Equal("TOF", LadderToStGenerator.FunctionBlockTypeNames[nameof(TimerOff)]);
        Assert.Equal("TP", LadderToStGenerator.FunctionBlockTypeNames[nameof(TimerPulse)]);
        Assert.Equal("CTU", LadderToStGenerator.FunctionBlockTypeNames[nameof(CounterUp)]);
        Assert.Equal("CTD", LadderToStGenerator.FunctionBlockTypeNames[nameof(CounterDown)]);
        Assert.Equal("CTUD", LadderToStGenerator.FunctionBlockTypeNames[nameof(CounterUpDown)]);
    }

    // ---- POU naming / declarations -------------------------------------------------------------------------------

    [Fact]
    public void PouName_IsConfigurable()
    {
        var network = Network("N1", [Contact("A"), new OutputCoil { Id = "K1", Variable = "Run" }],
            (LadderNetwork.LeftRailId, "A"), ("A", "K1"));

        var result = new LadderToStGenerator().Generate(Program(network), null, new LadderToStOptions { PouName = "PlcMain" });

        Assert.Equal("PlcMain", result.PouName);
        Assert.Contains("PROGRAM PlcMain", result.Text);
        Assert.Contains("END_PROGRAM", result.Text);
        Assert.False(result.HasErrors);
    }

    [Fact]
    public void InvalidPouName_IsReportedAndSanitised()
    {
        var network = Network("N1", [Contact("A"), new OutputCoil { Id = "K1", Variable = "Run" }],
            (LadderNetwork.LeftRailId, "A"), ("A", "K1"));

        var result = new LadderToStGenerator().Generate(Program(network), null, new LadderToStOptions { PouName = "1 bad name" });

        Assert.True(result.HasErrors);
        Assert.Contains(result.Diagnostics, d => d.Code == "GEN-ST-006" && d.Severity == DiagnosticSeverity.Error);
        Assert.Contains("PROGRAM _1_bad_name", result.Text);
    }

    [Fact]
    public void Declarations_AreSynthesisedInFirstAppearanceOrder_WhenNoVariableTableIsGiven()
    {
        var network = Network("N1",
            [Contact("Start"), Contact("Stop", nc: true),
             new OutputCoil { Id = "K1", Variable = "Run" },
             new TimerOn { Id = "T1", Instance = "Ton1", Preset = "T#2s" }],
            (LadderNetwork.LeftRailId, "Start"), ("Start", "Stop"), ("Stop", "K1"), ("Stop", "T1"));

        var text = new LadderToStGenerator().Generate(Program(network)).Text;

        Assert.Equal(["    Start : BOOL;", "    Stop : BOOL;", "    Run : BOOL;", "    Ton1 : TON;"], Block(text, "VAR", "END_VAR"));
    }

    [Fact]
    public void VariableTable_DrivesDeclarationsWhenProvided()
    {
        var network = Network("N1",
            [Contact("Start"), new OutputCoil { Id = "K1", Variable = "Run" },
             new TimerOn { Id = "T1", Instance = "Ton1", Preset = "T#2s" }],
            (LadderNetwork.LeftRailId, "Start"), ("Start", "K1"), ("Start", "T1"));

        var variables = new List<VariableDefinition>
        {
            new() { Name = "Start", DataType = "BOOL", Kind = VariableKind.Input },
            new() { Name = "Run", DataType = "BOOL", Kind = VariableKind.Output, InitialValue = "false" },
            new() { Name = "Ton1", DataType = "TON", Kind = VariableKind.Instance }
        };

        var text = new LadderToStGenerator().Generate(Program(network), variables).Text;

        Assert.Contains("VAR_INPUT\n    Start : BOOL;\nEND_VAR", text);
        Assert.Contains("VAR_OUTPUT\n    Run : BOOL := FALSE;\nEND_VAR", text);
        Assert.Contains("VAR\n    Ton1 : TON;\nEND_VAR", text);
    }

    [Fact]
    public void Declarations_CanBeSuppressed()
    {
        var network = Network("N1", [Contact("A"), new OutputCoil { Id = "K1", Variable = "Run" }],
            (LadderNetwork.LeftRailId, "A"), ("A", "K1"));

        var text = new LadderToStGenerator().Generate(Program(network), null, new LadderToStOptions { EmitVariableDeclarations = false }).Text;

        Assert.DoesNotContain("END_VAR", text);
        Assert.Contains("Run := A;", text);
    }

    // ---- diagnostics and honesty ---------------------------------------------------------------------------------

    [Fact]
    public void VendorInstruction_IsRejectedWithError()
    {
        var network = Network("N1",
            [Contact("A"), new VendorInstruction { Id = "V1", Vendor = "Mitsubishi", InstructionCode = "MOV", Operands = ["D0", "D1"] }],
            (LadderNetwork.LeftRailId, "A"), ("A", "V1"));

        var result = new LadderToStGenerator().Generate(Program(network));

        Assert.True(result.HasErrors);
        Assert.Contains(result.Diagnostics, d => d.Code == "GEN-ST-001" && d.Severity == DiagnosticSeverity.Error && d.ElementId == "V1");
        Assert.Contains("GEN-ST-001", result.Text);
    }

    [Fact]
    public void RungWithoutConductingPath_PropagatesReductionErrorAndEmitsNoStatement()
    {
        var network = Network("N1", [Contact("A"), new OutputCoil { Id = "K1", Variable = "Run" }],
            (LadderNetwork.LeftRailId, "A"));

        var result = new LadderToStGenerator().Generate(Program(network));

        Assert.True(result.HasErrors);
        Assert.Contains(result.Diagnostics, d => d.Code == "LDR-210" && d.Severity == DiagnosticSeverity.Error);
        Assert.DoesNotContain("Run :=", result.Text);
        Assert.DoesNotContain("IF ", result.Text);
    }

    [Fact]
    public void EdgeContacts_AreReportedAsInfoBecauseTheHelpersAreNotGenerated()
    {
        var network = Network("N1",
            [new PositiveEdgeContact { Id = "P", Variable = "Pulse" }, new OutputCoil { Id = "K1", Variable = "Latch" }],
            (LadderNetwork.LeftRailId, "P"), ("P", "K1"));

        var result = new LadderToStGenerator().Generate(Program(network));

        Assert.Contains(result.Diagnostics, d => d.Code == "GEN-ST-004" && d.Severity == DiagnosticSeverity.Info);
        Assert.Contains("Latch := R_EDGE(Pulse);", result.Text);
    }

    [Fact]
    public void NetworkCommentsAndRungComments_AreSanitisedBlockComments()
    {
        var network = Network("N1", "Start/stop (* station", "closing *) inside",
            [new RungComment { Id = "RC1", Text = "press start to run" },
             Contact("A"), new OutputCoil { Id = "K1", Variable = "Run" }],
            (LadderNetwork.LeftRailId, "A"), ("A", "K1"));

        var text = new LadderToStGenerator().Generate(Program(network)).Text;

        Assert.Contains("(* N1: Start/stop (  station *)", text);
        Assert.Contains("(* closing  ) inside *)", text);
        Assert.Contains("(* press start to run *)", text);
        // No nested comment delimiters may leak into the text.
        Assert.DoesNotContain("(* station", text);
    }

    // ---- output validity -----------------------------------------------------------------------------------------

    [Fact]
    public void GeneratedText_IsLfOnlyAndPassesTheStPrecheck()
    {
        var timerNetwork = Network("N1", "Delay", null,
            [Contact("Start"), Contact("Stop", nc: true),
             new OutputCoil { Id = "K1", Variable = "Run" },
             new TimerOn { Id = "T1", Instance = "Ton1", Preset = "T#1s500ms" }],
            (LadderNetwork.LeftRailId, "Start"), ("Start", "Stop"), ("Stop", "K1"), ("Stop", "T1"));
        var compareNetwork = Network("N2",
            [new Compare { Id = "CMP", Operator = "GE", OperandA = "Ton1.ET", OperandB = "T#1s" },
             new NegatedCoil { Id = "K2", Variable = "Alarm" }],
            (LadderNetwork.LeftRailId, "CMP"), ("CMP", "K2"));

        var result = new LadderToStGenerator().Generate(Program(timerNetwork, compareNetwork));

        Assert.DoesNotContain('\r', result.Text);
        Assert.EndsWith("\n", result.Text, StringComparison.Ordinal);
        Assert.Equal(64, result.Sha256.Length);

        var precheck = new StPrecheckAnalyzer().Analyze(result.Text);
        Assert.True(precheck.Passed, precheck.Summary);
    }
}
