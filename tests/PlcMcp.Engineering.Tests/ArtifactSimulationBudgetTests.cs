using PlcMcp.Contracts.Models;
using PlcMcp.Engineering.Domain;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Testing.Scenarios;
using PlcMcp.Engineering.Testing.Simulation;

namespace PlcMcp.Engineering.Tests;

public sealed class ArtifactSimulationBudgetTests
{
    [Fact]
    public void Total_nodes_at_the_limit_across_multiple_networks_can_run_one_scan()
    {
        LadderProgram program = Program(Network("N1", 10_000), Network("N2", 10_000));

        SimulationResult result = LadderSimulator.Run(program, Scenario());

        Assert.True(result.Passed);
        Assert.Equal(1, result.ScanCount);
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Code == "E_SIM_NODE_BUDGET");
    }

    [Theory]
    [InlineData(10_000, 10_001)]
    [InlineData(20_001, 0)]
    public void Total_node_limit_rejects_before_scanning_even_when_each_network_may_fit(int firstNodes, int secondNodes)
    {
        LadderProgram program = secondNodes == 0
            ? Program(Network("N1", firstNodes))
            : Program(Network("N1", firstNodes), Network("N2", secondNodes));

        SimulationResult result = LadderSimulator.Run(program, Scenario());

        AssertRejected(result, "E_SIM_NODE_BUDGET");
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Path == "networks");
    }

    [Fact]
    public void Unsupported_nodes_cannot_bypass_the_aggregate_node_budget()
    {
        LadderProgram program = Program(new LadderNetwork
        {
            Id = "invalid-large", Nodes = Enumerable.Range(0, SimulationLimits.MaxTotalNodes + 1)
                .Select(index => new LadderNode { Id = "vendor-" + index, Kind = LadderElementKind.VendorInstruction }).ToArray()
        });

        SimulationResult result = LadderSimulator.Run(program, Scenario());

        AssertRejected(result, "E_SIM_NODE_BUDGET");
        Assert.Single(result.Diagnostics);
    }

    [Fact]
    public void The_exact_node_scan_limit_is_allowed_without_executing_ten_million_evaluations()
    {
        LadderProgram program = Program(Network("N1", 10_000), Network("N2", 10_000));
        // 20000 nodes x 500 planned scans is exactly the limit. The independent
        // one-scan override deliberately rejects execution to keep this test small.
        var scenario = new VerificationScenario
        {
            ScenarioId = "evaluation-boundary", CycleMs = 1, DurationMs = 499,
            TraceEveryMs = 500, MaxScans = 1
        };

        SimulationResult result = LadderSimulator.Run(program, scenario);

        AssertRejected(result, "E_SIM_SCAN_BUDGET");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Code == "E_SIM_EVALUATION_BUDGET");
    }

    [Fact]
    public void Node_scan_work_is_aggregated_across_networks_and_rejected_before_execution()
    {
        LadderProgram program = Program(Network("N1", 5_000), Network("N2", 5_000));
        var scenario = new VerificationScenario
        {
            ScenarioId = "evaluation-overflow", CycleMs = 1, DurationMs = 1_000, TraceEveryMs = 1_001
        };

        SimulationResult result = LadderSimulator.Run(program, scenario);

        AssertRejected(result, "E_SIM_EVALUATION_BUDGET");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Code is "E_SIM_NODE_BUDGET" or "E_SIM_SCAN_BUDGET" or "E_SIM_TRACE_BUDGET");
    }

    [Theory]
    [InlineData(1, 2_147_483_648L)]
    [InlineData(2, 1_073_741_824L)]
    public void Maximum_horizon_planning_does_not_wrap_scan_or_work_counts(int cycleMs, long expectedScans)
    {
        var scenario = new VerificationScenario
        {
            ScenarioId = "maximum-horizon", CycleMs = cycleMs,
            DurationMs = int.MaxValue, TraceEveryMs = int.MaxValue
        };

        SimulationResult result = LadderSimulator.Run(Program(Network("N1", 2)), scenario);

        AssertRejected(result, "E_SIM_SCAN_BUDGET");
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == "E_SIM_SCAN_BUDGET"
            && diagnostic.Message.Contains(expectedScans.ToString(), StringComparison.Ordinal));
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == "E_SIM_EVALUATION_BUDGET");
    }

    [Theory]
    [InlineData(1_000, false)]
    [InlineData(1_001, true)]
    public void Trace_cells_have_a_separate_exact_global_budget(int variables, bool exceedsBudget)
    {
        // 1000 planned samples x variables. MaxScans=1 stops the accepted-boundary
        // case before it allocates a million cells; both cases execute zero scans.
        var scenario = new VerificationScenario
        {
            ScenarioId = "trace-cell-boundary", CycleMs = 1, DurationMs = 999, MaxScans = 1
        };

        SimulationResult result = LadderSimulator.Run(Program(Network("N1", 1)), scenario, Variables(variables));

        AssertRejected(result, "E_SIM_SCAN_BUDGET");
        Assert.Equal(exceedsBudget, result.Diagnostics.Any(diagnostic => diagnostic.Code == "E_SIM_TRACE_VALUE_BUDGET"));
    }

    [Fact]
    public void A_small_trace_sample_count_cannot_hide_an_oversized_variable_image()
    {
        var scenario = new VerificationScenario { ScenarioId = "wide-image", CycleMs = 1, DurationMs = 1_000 };

        SimulationResult result = LadderSimulator.Run(Program(Network("N1", 1)), scenario, Variables(1_000));

        AssertRejected(result, "E_SIM_TRACE_VALUE_BUDGET");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Code is "E_SIM_SCAN_BUDGET" or "E_SIM_TRACE_BUDGET");
    }

    [Theory]
    [InlineData(10, 25, 100, 3)]
    [InlineData(10, 30, 100, 4)]
    [InlineData(10, 1, 100, 11)]
    [InlineData(10, 10_001, 10_000, 1)]
    public void Trace_work_uses_actual_scan_sampling_intersections(int cycleMs, int traceEveryMs, int durationMs, int expectedSamples)
    {
        // The coprime sparse case would exceed 1m cells if every scan were counted
        // as a sample. Only t=0 is sampled, so its true trace contains 1000 cells.
        var scenario = new VerificationScenario
        {
            ScenarioId = "sampling-intersection", CycleMs = cycleMs,
            DurationMs = durationMs, TraceEveryMs = traceEveryMs
        };

        SimulationResult result = LadderSimulator.Run(Program(Network("N1", 1)), scenario, Variables(1_000));

        Assert.True(result.Passed);
        Assert.Equal(expectedSamples, result.Trace.Count);
        Assert.All(result.Trace, sample => Assert.Equal(0, sample.TimeMs % traceEveryMs));
        Assert.All(result.Trace, sample => Assert.Equal(1_000, sample.Values.Count));
    }

    [Fact]
    public void Trace_image_count_deduplicates_declared_initial_and_step_symbols_case_insensitively()
    {
        EngineeringVariable[] declared = Variables(1_000);
        var aliases = declared.Select(variable => new EngineeringVariable
        {
            Symbol = variable.Symbol.ToLowerInvariant(), DataType = PlcDataType.Bool
        });
        var image = declared.ToDictionary(variable => variable.Symbol.ToLowerInvariant(), _ => false);
        var scenario = new VerificationScenario
        {
            ScenarioId = "image-aliases", CycleMs = 1, DurationMs = 999, MaxScans = 1,
            InitialValues = image, Steps = [new ScenarioStep { AtMs = 1, SetInputs = image }]
        };

        SimulationResult result = LadderSimulator.Run(Program(Network("N1", 1)), scenario, declared.Concat(aliases));

        AssertRejected(result, "E_SIM_SCAN_BUDGET");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Code == "E_SIM_TRACE_VALUE_BUDGET");
    }

    [Theory]
    [InlineData(4_900, false)]
    [InlineData(4_901, true)]
    public void Combined_work_limit_accounts_for_connections_and_preserves_the_exact_boundary(int connections, bool exceedsBudget)
    {
        // (100 nodes + 4900 connections) x 4000 scans is exactly 20m.
        // An independent scan override prevents the boundary case from executing.
        var scenario = new VerificationScenario
        {
            ScenarioId = "combined-work-boundary", CycleMs = 1, DurationMs = 3_999,
            TraceEveryMs = 4_000, MaxScans = 1
        };

        SimulationResult result = LadderSimulator.Run(Program(DenseNetwork("N1", 100, connections)), scenario);

        AssertRejected(result, "E_SIM_SCAN_BUDGET");
        Assert.Equal(exceedsBudget, result.Diagnostics.Any(diagnostic => diagnostic.Code == "E_SIM_WORK_BUDGET"));
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Code == "E_SIM_EVALUATION_BUDGET");
    }

    [Fact]
    public void Combined_connection_work_is_aggregated_across_all_networks()
    {
        var scenario = new VerificationScenario
        {
            ScenarioId = "combined-network-work", CycleMs = 1, DurationMs = 7_999, TraceEveryMs = 8_000
        };
        // Each network fits on its own; their combined 2550 units x 8000 scans do not.
        LadderProgram program = Program(DenseNetwork("N1", 50, 1_225), DenseNetwork("N2", 50, 1_225));

        SimulationResult result = LadderSimulator.Run(program, scenario);

        AssertRejected(result, "E_SIM_WORK_BUDGET");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Code is "E_SIM_SCAN_BUDGET" or "E_SIM_EVALUATION_BUDGET");
    }

    [Theory]
    [InlineData(10_000, 0)]
    [InlineData(0, 10_000)]
    [InlineData(5_000, 5_000)]
    public void Combined_work_includes_every_step_and_assertion_visited_per_scan(int steps, int assertions)
    {
        var scenario = new VerificationScenario
        {
            ScenarioId = "combined-event-work", CycleMs = 1, DurationMs = 1_999, TraceEveryMs = 2_000,
            Steps = Enumerable.Range(0, steps).Select(_ => new ScenarioStep { AtMs = 0 }).ToArray(),
            Assertions = Enumerable.Range(0, assertions).Select(_ => new ScenarioAssertion
            {
                AtMs = 0, Variable = "NotReachedBecauseBudgetRejectsFirst"
            }).ToArray()
        };

        SimulationResult result = LadderSimulator.Run(Program(Network("N1", 1)), scenario);

        AssertRejected(result, "E_SIM_WORK_BUDGET");
        Assert.Single(result.Diagnostics);
    }

    [Fact]
    public void Invalid_connections_are_counted_and_rejected_before_graph_validation()
    {
        LadderProgram program = Program(new LadderNetwork
        {
            Id = "malformed-connections", Nodes = Network("N1", 1).Nodes,
            Connections = Enumerable.Repeat<LadderConnection>(null!, 300).ToArray()
        });
        var scenario = new VerificationScenario
        {
            ScenarioId = "invalid-connection-budget", CycleMs = 1, DurationMs = 99_999, TraceEveryMs = 100_000
        };

        SimulationResult result = LadderSimulator.Run(program, scenario);

        AssertRejected(result, "E_SIM_WORK_BUDGET");
        Assert.Single(result.Diagnostics);
    }

    private static LadderNetwork DenseNetwork(string id, int nodes, int connections) => new()
    {
        Id = id, Nodes = Network(id, nodes).Nodes,
        Connections = Enumerable.Range(0, nodes).SelectMany(source =>
            Enumerable.Range(source + 1, nodes - source - 1).Select(target =>
                new LadderConnection($"c-{source}-{target}", "node-" + source, "out", "node-" + target, "in")))
            .Take(connections).ToArray()
    };

    private static void AssertRejected(SimulationResult result, string code)
    {
        Assert.False(result.Passed);
        Assert.Equal(0, result.ScanCount);
        Assert.Empty(result.Trace);
        Assert.Empty(result.FinalValues);
        Assert.Empty(result.AssertionResults);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == code);
    }

    private static LadderProgram Program(params LadderNetwork[] networks) => new() { ProgramId = "ARTIFACT_BUDGET", Networks = networks };

    private static LadderNetwork Network(string id, int nodes) => new()
    {
        Id = id, Nodes = Enumerable.Range(0, nodes).Select(index => new LadderNode
        {
            Id = "node-" + index,
            Kind = index == 0 ? LadderElementKind.PowerRailLeft : LadderElementKind.RungComment
        }).ToArray()
    };

    private static VerificationScenario Scenario() => new() { ScenarioId = "node-budget", CycleMs = 10, DurationMs = 0 };

    private static EngineeringVariable[] Variables(int count) => Enumerable.Range(0, count)
        .Select(index => new EngineeringVariable { Symbol = "V" + index, DataType = PlcDataType.Bool }).ToArray();
}
