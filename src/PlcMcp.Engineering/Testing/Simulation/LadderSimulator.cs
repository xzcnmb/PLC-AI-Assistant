using System.Security.Cryptography;
using System.Text;
using PlcMcp.Contracts.Models;
using PlcMcp.Engineering.Domain;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Models;
using PlcMcp.Engineering.Testing.Scenarios;

namespace PlcMcp.Engineering.Testing.Simulation;

/// <summary>
/// Vendor-neutral, deterministic Level 1 simulator slice for the bounded Boolean LD subset
/// (架构方案 §6.4). It executes the existing <see cref="LadderProgram"/> connection graph —
/// NO/NC contacts, output coils, explicitly documented set/reset coils, bounded TON/TOF/TP nodes, and a
/// strict Boolean-Q-only CTU counter mapping — against a
/// <see cref="VerificationScenario"/> of initial values, timed input updates, and assertions.
///
/// Fixed execution rules (the contract the tests pin down):
/// <list type="bullet">
/// <item><description>Scan boundaries are <c>t = i * CycleMs</c> for <c>i = 0..scanCount-1</c>
/// with <c>scanCount = horizonMs / CycleMs + 1</c>; the horizon covers every step time, every
/// assertion time, and the optional <see cref="VerificationScenario.DurationMs"/>.</description></item>
/// <item><description>Scenario step inputs are committed to the image before the first scan whose
/// boundary satisfies <c>t &gt;= AtMs</c>; inputs never change mid-scan.</description></item>
/// <item><description>One scan evaluates every network in IR order using the compiled topological
/// order; coil writes are visible to nodes evaluated later in the same scan. Contacts read the
/// shared image, so a self-latch works across scans, not through wire feedback
/// (wire cycles are rejected).</description></item>
/// <item><description>Assertions are checked after the scan at the first boundary with
/// <c>t &gt;= AtMs</c>. A failed assertion is recorded with the actual value and keeps the
/// replay running.</description></item>
/// <item><description>Trace samples are captured after each scan boundary where
/// <c>t % TraceEveryMs == 0</c> (default: every scan).</description></item>
/// <item><description>Unsupported node kinds, unknown references, cycles, and broken timing or
/// budget rules produce error diagnostics and a non-running result; nothing is approximated.</description></item>
/// </list>
///
/// <see cref="Run"/> is a pure function of its inputs: replaying the same program and scenario
/// yields byte-identical traces and matching SHA-256 evidence hashes. Level 1 approximates
/// Boolean rung logic on the IR graph, the documented TON/TOF/TP timers, and a CTU subset with an
/// internal saturating count and Q output; numeric CV is not modeled. It is not vendor CPU
/// behavior and does not cover CTD/CTUD counters, edge contacts, or vendor instructions.
/// </summary>
public static class LadderSimulator
{
    /// <summary>
    /// Runs one deterministic Level 1 replay.
    /// </summary>
    /// <param name="program">Ladder IR program limited to the documented Boolean subset.</param>
    /// <param name="scenario">Timed inputs, initial values, and assertions.</param>
    /// <param name="variables">
    /// Optional declared variable table. When supplied, operand types are checked (Bool only) and
    /// declared symbols count as value providers; without it, values may only come from
    /// <see cref="VerificationScenario.InitialValues"/>, scenario steps, or coil writes.
    /// </param>
    public static SimulationResult Run(
        LadderProgram program,
        VerificationScenario scenario,
        IEnumerable<EngineeringVariable>? variables = null)
    {
        ArgumentNullException.ThrowIfNull(program);
        ArgumentNullException.ThrowIfNull(scenario);

        var diagnostics = new List<EngineeringDiagnostic>();
        var programHash = Sha256Lower(EngineeringJson.Serialize(program));
        var scenarioHash = Sha256Lower(EngineeringJson.Serialize(scenario));

        var rawSteps = scenario.Steps ?? Array.Empty<ScenarioStep>();
        var rawAssertions = scenario.Assertions ?? Array.Empty<ScenarioAssertion>();
        var steps = rawSteps.Where(x => x is not null).ToArray();
        var assertions = rawAssertions.Where(x => x is not null).ToArray();
        if (steps.Length < rawSteps.Count)
            diagnostics.Add(new("E_SIM_SCENARIO_SHAPE", "A scenario step entry is null.", "steps"));
        if (assertions.Length < rawAssertions.Count)
            diagnostics.Add(new("E_SIM_SCENARIO_SHAPE", "A scenario assertion entry is null.", "assertions"));

        int cycleMs = scenario.CycleMs;
        int horizonMs = Math.Max(scenario.DurationMs ?? 0,
            Math.Max(steps.Length == 0 ? 0 : steps.Max(x => x.AtMs),
                     assertions.Length == 0 ? 0 : assertions.Max(x => x.AtMs)));
        long plannedScans = cycleMs > 0 ? (long)horizonMs / cycleMs + 1 : 0;
        int maxScans = EffectiveLimit(scenario.MaxScans, SimulationLimits.DefaultMaxScans, "maxScans", diagnostics);
        int maxTraceSamples = EffectiveLimit(scenario.MaxTraceSamples, SimulationLimits.DefaultMaxTraceSamples, "maxTraceSamples", diagnostics);
        int maxEvents = EffectiveLimit(scenario.MaxScenarioEvents, SimulationLimits.DefaultMaxScenarioEvents, "maxScenarioEvents", diagnostics);
        if (plannedScans > maxScans)
            diagnostics.Add(new("E_SIM_SCAN_BUDGET",
                $"Replay would run {plannedScans} scans ({horizonMs}ms at {cycleMs}ms), above the budget of {maxScans}.", "scenario"));
        if (!ValidateScanWorkBudget(program, plannedScans, (long)rawSteps.Count + rawAssertions.Count, diagnostics))
        {
            return new SimulationResult
            {
                Passed = false, ScenarioId = scenario.ScenarioId, ProgramId = program.ProgramId,
                Diagnostics = diagnostics, ProgramHash = programHash, ScenarioHash = scenarioHash
            };
        }

        ValidateScenario(scenario, steps, assertions, diagnostics);
        var compiled = CompiledLadderProgram.Compile(program);
        diagnostics.AddRange(compiled.Diagnostics);

        var declared = new Dictionary<string, PlcDataType>(StringComparer.OrdinalIgnoreCase);
        foreach (var variable in variables ?? Array.Empty<EngineeringVariable>())
        {
            if (variable is null || string.IsNullOrWhiteSpace(variable.Symbol)) continue;
            declared.TryAdd(variable.Symbol, variable.DataType);
        }

        var coilVariables = new HashSet<string>(compiled.CoilVariables, StringComparer.OrdinalIgnoreCase);
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var symbol in declared.Keys) known.Add(symbol);
        foreach (var kv in scenario.InitialValues ?? new Dictionary<string, bool>())
        {
            if (string.IsNullOrWhiteSpace(kv.Key))
            {
                diagnostics.Add(new("E_SIM_SCENARIO_SHAPE", "An initial value entry has no variable name.", "initialValues"));
                continue;
            }
            known.Add(kv.Key);
        }
        foreach (var symbol in compiled.CoilVariables) known.Add(symbol);
        foreach (var step in steps)
        {
            foreach (var kv in step.SetInputs ?? new Dictionary<string, bool>())
            {
                if (string.IsNullOrWhiteSpace(kv.Key))
                {
                    diagnostics.Add(new("E_SIM_SCENARIO_SHAPE", "A step input entry has no variable name.", $"steps[{step.AtMs}].setInputs"));
                    continue;
                }
                if (coilVariables.Contains(kv.Key))
                    diagnostics.Add(new("E_SIM_STEP_DRIVER_CONFLICT",
                        $"Step at {step.AtMs}ms writes '{kv.Key}', which a coil already drives; scenario inputs must not fight the program image writers.",
                        $"steps[{step.AtMs}].setInputs[{kv.Key}]"));
                known.Add(kv.Key);
            }
        }
        foreach (var symbol in compiled.ContactVariables)
        {
            if (!known.Contains(symbol))
                diagnostics.Add(new("E_SIM_UNKNOWN_VARIABLE",
                    $"Contact variable '{symbol}' has no provider: it is not declared, initialized, stepped, or driven by a coil.",
                    "contacts"));
        }
        foreach (var assertion in assertions)
        {
            if (string.IsNullOrWhiteSpace(assertion.Variable))
            {
                diagnostics.Add(new("E_SIM_SCENARIO_SHAPE", "An assertion has no variable name.", $"assertions[{assertion.AtMs}]"));
                continue;
            }
            if (!known.Contains(assertion.Variable))
                diagnostics.Add(new("E_SIM_UNKNOWN_VARIABLE",
                    $"Assertion references unknown variable '{assertion.Variable}'.",
                    $"assertions[{assertion.AtMs}][{assertion.Variable}]"));
        }
        foreach (var symbol in compiled.ContactVariables.Concat(compiled.CoilVariables))
        {
            if (declared.TryGetValue(symbol, out var type) && type != PlcDataType.Bool)
                diagnostics.Add(new("E_SIM_TYPE_MISMATCH",
                    $"Variable '{symbol}' is '{type}'; the Level 1 Boolean subset only executes Bool operands.",
                    $"variables[{symbol}]"));
        }

        long eventCount = (long)steps.Length + assertions.Length;
        if (eventCount > maxEvents)
            diagnostics.Add(new("E_SIM_EVENT_BUDGET",
                $"Scenario declares {eventCount} steps+assertions, above the budget of {maxEvents}.", "scenario"));

        int traceEveryMs = scenario.TraceEveryMs ?? cycleMs;
        int scanCount = 0;
        int expectedSamples = 0;
        if (cycleMs > 0)
        {
            // The maximum int horizon at cycle=1 requires 2147483648 scans. Keep
            // all planning arithmetic in long until the hard limits have passed.
            if (plannedScans <= maxScans)
                scanCount = (int)plannedScans;

            long plannedEvaluations = checked(plannedScans * compiled.EvalOrder.Count);
            if (plannedEvaluations > SimulationLimits.MaxNodeScanEvaluations)
                diagnostics.Add(new("E_SIM_EVALUATION_BUDGET",
                    $"Replay would perform {plannedEvaluations} node-scan evaluations, above the offline simulation budget of {SimulationLimits.MaxNodeScanEvaluations}.", "scenario"));
            if (traceEveryMs > 0)
            {
                int step = traceEveryMs / Gcd(traceEveryMs, cycleMs);
                long plannedSamples = (plannedScans - 1) / step + 1;
                if (plannedSamples > maxTraceSamples)
                    diagnostics.Add(new("E_SIM_TRACE_BUDGET",
                        $"Trace would record {plannedSamples} samples every {traceEveryMs}ms, above the budget of {maxTraceSamples}.", "scenario"));
                else
                    expectedSamples = (int)plannedSamples;

                long plannedStoredValues = checked(plannedSamples * known.Count);
                if (plannedStoredValues > SimulationLimits.MaxTraceStoredValues)
                    diagnostics.Add(new("E_SIM_TRACE_VALUE_BUDGET",
                        $"Trace would retain {plannedStoredValues} Boolean image entries, above the offline simulation budget of {SimulationLimits.MaxTraceStoredValues}.", "scenario"));
            }
        }

        bool failed = diagnostics.Any(x => x.Severity == DiagnosticSeverity.Error);
        if (failed)
        {
            var rejected = SimulationResult.Failed(scenario.ScenarioId, program.ProgramId, diagnostics);
            return new SimulationResult
            {
                Passed = false,
                ScenarioId = rejected.ScenarioId,
                ProgramId = rejected.ProgramId,
                Diagnostics = rejected.Diagnostics,
                ProgramHash = programHash,
                ScenarioHash = scenarioHash
            };
        }

        var knownSorted = known.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray();
        var store = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (var symbol in knownSorted) store[symbol] = false;
        foreach (var kv in scenario.InitialValues ?? new Dictionary<string, bool>())
            if (!string.IsNullOrWhiteSpace(kv.Key)) store[kv.Key] = kv.Value;

        var trace = new List<TraceSample>(expectedSamples);
        var outcomes = new AssertionOutcome[assertions.Length];
        var stepApplied = new bool[steps.Length];
        var assertionDone = new bool[assertions.Length];

        for (int scan = 0; scan < scanCount; scan++)
        {
            int timeMs = scan * cycleMs;

            for (int s = 0; s < steps.Length; s++)
            {
                if (stepApplied[s] || steps[s].AtMs > timeMs) continue;
                stepApplied[s] = true;
                foreach (var kv in steps[s].SetInputs ?? new Dictionary<string, bool>())
                    if (!string.IsNullOrWhiteSpace(kv.Key)) store[kv.Key] = kv.Value;
            }

            compiled.EvaluateScan(store, timeMs);

            if (timeMs % traceEveryMs == 0)
                trace.Add(new TraceSample(timeMs, scan + 1, Snapshot(store, knownSorted)));

            for (int a = 0; a < assertions.Length; a++)
            {
                if (assertionDone[a] || assertions[a].AtMs > timeMs) continue;
                assertionDone[a] = true;
                var assertion = assertions[a];
                bool actual = store.TryGetValue(assertion.Variable, out var value) && value;
                bool passed = assertion.Operator == ScenarioAssertionOperator.NotEquals
                    ? actual != assertion.Expected
                    : actual == assertion.Expected;
                outcomes[a] = new AssertionOutcome(
                    assertion.AtMs, assertion.Variable, assertion.Operator, assertion.Expected,
                    timeMs, scan + 1, actual, passed);
            }
        }

        return new SimulationResult
        {
            Passed = outcomes.All(x => x is not null && x.Passed),
            ScenarioId = scenario.ScenarioId,
            ProgramId = program.ProgramId,
            ScanCount = scanCount,
            CycleMs = cycleMs,
            HorizonMs = horizonMs,
            Trace = trace,
            AssertionResults = outcomes!,
            FinalValues = Snapshot(store, knownSorted),
            Diagnostics = diagnostics,
            ProgramHash = programHash,
            ScenarioHash = scenarioHash,
            TraceHash = ComputeTraceHash(trace)
        };
    }

    private static bool ValidateScanWorkBudget(
        LadderProgram program,
        long plannedScans,
        long eventCount,
        ICollection<EngineeringDiagnostic> diagnostics)
    {
        if (plannedScans <= 0) return true; // Invalid timing is diagnosed separately.

        // Division makes the comparison safe even for a deliberately enormous input.
        // Counts cover raw invalid/duplicate entries, so graph validation and wire
        // deduplication cannot bypass the work budget or allocate a huge graph first.
        long maxUnitsPerScan = SimulationLimits.MaxScanWorkEvaluations / plannedScans;
        long workUnits = eventCount;
        long countedNodes = 0;
        if (workUnits <= maxUnitsPerScan)
        {
            foreach (var network in program.Networks ?? Array.Empty<LadderNetwork>())
            {
                long networkNodes = network?.Nodes?.Count ?? 0;
                countedNodes = checked(countedNodes + networkNodes);
                workUnits = checked(workUnits + networkNodes + (network?.Connections?.Count ?? 0));
                if (workUnits > maxUnitsPerScan) break;
            }
        }
        if (workUnits <= maxUnitsPerScan) return true;

        diagnostics.Add(new("E_SIM_WORK_BUDGET",
            $"Replay plans {plannedScans} scans with at least {workUnits} node/connection/event work units per scan, above the offline simulation budget of {SimulationLimits.MaxScanWorkEvaluations} total work units.", "scenario"));
        if (countedNodes > SimulationLimits.MaxNodeScanEvaluations / plannedScans)
            diagnostics.Add(new("E_SIM_EVALUATION_BUDGET",
                $"Replay would exceed the offline simulation budget of {SimulationLimits.MaxNodeScanEvaluations} node-scan evaluations from the counted input nodes alone.", "scenario"));
        return false;
    }

    private static void ValidateScenario(
        VerificationScenario scenario,
        ScenarioStep[] steps,
        ScenarioAssertion[] assertions,
        List<EngineeringDiagnostic> diagnostics)
    {
        if (string.IsNullOrWhiteSpace(scenario.ScenarioId))
            diagnostics.Add(new("E_SIM_SCENARIO_ID", "Scenario id is required.", "scenarioId"));
        if (scenario.CycleMs <= 0)
            diagnostics.Add(new("E_SIM_INVALID_TIMING", $"cycleMs must be positive, found {scenario.CycleMs}.", "cycleMs"));
        if (scenario.DurationMs is < 0)
            diagnostics.Add(new("E_SIM_INVALID_TIMING", "durationMs must not be negative.", "durationMs"));
        if (scenario.TraceEveryMs is <= 0)
            diagnostics.Add(new("E_SIM_INVALID_TIMING", "traceEveryMs must be positive when provided.", "traceEveryMs"));

        foreach (var step in steps)
        {
            if (step.AtMs < 0)
                diagnostics.Add(new("E_SIM_INVALID_TIMING", $"Step atMs must not be negative (found {step.AtMs}).", "steps"));
        }

        foreach (var assertion in assertions)
        {
            if (assertion.AtMs < 0)
                diagnostics.Add(new("E_SIM_INVALID_TIMING", $"Assertion atMs must not be negative (found {assertion.AtMs}).", "assertions"));
            if (!Enum.IsDefined(assertion.Operator))
                diagnostics.Add(new("E_SIM_SCENARIO_SHAPE", $"Assertion operator '{assertion.Operator}' is not defined.", $"assertions[{assertion.AtMs}]"));
        }
    }

    private static int EffectiveLimit(int? overrideValue, int defaultValue, string path, List<EngineeringDiagnostic> diagnostics)
    {
        if (overrideValue is null) return defaultValue;
        if (overrideValue.Value <= 0)
        {
            diagnostics.Add(new("E_SIM_SCENARIO_SHAPE", $"'{path}' must be positive when provided.", path));
            return defaultValue;
        }
        return Math.Min(overrideValue.Value, defaultValue);
    }

    private static Dictionary<string, bool> Snapshot(Dictionary<string, bool> store, string[] canonicalOrder)
    {
        var snapshot = new Dictionary<string, bool>(canonicalOrder.Length, StringComparer.OrdinalIgnoreCase);
        foreach (var symbol in canonicalOrder)
            snapshot[symbol] = store.TryGetValue(symbol, out var value) && value;
        return snapshot;
    }

    /// <summary>
    /// Canonical trace text: one row per sample as
    /// <c>timeMs|scan|lowercase-symbol=0|1;...</c> with symbols in canonical order. Key casing is
    /// folded so a scenario round-tripped through camelCase JSON policy replays identically.
    /// </summary>
    private static string ComputeTraceText(IReadOnlyList<TraceSample> trace)
    {
        var sb = new StringBuilder(trace.Count * 64);
        foreach (var sample in trace)
        {
            sb.Append(sample.TimeMs).Append('|').Append(sample.Scan).Append('|');
            foreach (var kv in sample.Values)
                sb.Append(kv.Key.ToLowerInvariant()).Append('=').Append(kv.Value ? '1' : '0').Append(';');
            sb.Append('\n');
        }
        return sb.ToString();
    }

    private static string ComputeTraceHash(IReadOnlyList<TraceSample> trace) => Sha256Lower(ComputeTraceText(trace));

    private static string Sha256Lower(string text)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    private static int Gcd(int a, int b)
    {
        while (b != 0)
        {
            (a, b) = (b, a % b);
        }
        return a;
    }
}
