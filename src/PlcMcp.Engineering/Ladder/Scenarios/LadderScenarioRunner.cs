using System.Diagnostics;
using System.Text.Json.Serialization;
using PlcMcp.Engineering.Models;
using PlcMcp.Engineering.Projects;

namespace PlcMcp.Engineering.Ladder.Scenarios;

/// <summary>
/// One <see cref="ScenarioAssertion"/> after evaluation: what was expected, what the simulator actually held, and whether they agree.
/// <see cref="Actual"/> is the canonical text of the observed value (<see cref="LadderValue.ToText"/>), null when the variable is unknown.
/// </summary>
public sealed record ScenarioAssertionResult(
    [property: JsonPropertyName("variable")] string Variable,
    [property: JsonPropertyName("operator")] AssertionOperator Operator,
    [property: JsonPropertyName("expected")] string? Expected,
    [property: JsonPropertyName("actual")] string? Actual,
    [property: JsonPropertyName("passed")] bool Passed,
    [property: JsonPropertyName("message")] string? Message,
    [property: JsonPropertyName("sourceRequirementIds")] IReadOnlyList<string> SourceRequirementIds);

/// <summary>
/// Result of one executed <see cref="ScenarioStep"/>.
/// <see cref="AppliedInputs"/> holds the canonical <c>Name=value</c> pairs that the simulator accepted; rejected pairs only appear in <see cref="Diagnostics"/>.
/// </summary>
public sealed record ScenarioStepResult(
    [property: JsonPropertyName("index")] int Index,
    [property: JsonPropertyName("comment")] string? Comment,
    [property: JsonPropertyName("passed")] bool Passed,
    [property: JsonPropertyName("scansExecuted")] int ScansExecuted,
    [property: JsonPropertyName("appliedInputs")] IReadOnlyList<string> AppliedInputs,
    [property: JsonPropertyName("assertions")] IReadOnlyList<ScenarioAssertionResult> Assertions,
    [property: JsonPropertyName("diagnostics")] IReadOnlyList<LadderDiagnostic> Diagnostics);

/// <summary>Result of running a whole <see cref="VerificationScenario"/> against one simulator.</summary>
public sealed record ScenarioRunResult(
    [property: JsonPropertyName("scenarioId")] string ScenarioId,
    [property: JsonPropertyName("scenarioTitle")] string ScenarioTitle,
    [property: JsonPropertyName("passed")] bool Passed,
    [property: JsonPropertyName("steps")] IReadOnlyList<ScenarioStepResult> Steps,
    [property: JsonPropertyName("diagnostics")] IReadOnlyList<LadderDiagnostic> Diagnostics,
    [property: JsonPropertyName("totalScans")] int TotalScans,
    [property: JsonPropertyName("elapsedMs")] double ElapsedMs,
    [property: JsonPropertyName("sourceRequirementIds")] IReadOnlyList<string> SourceRequirementIds)
{
    /// <summary>Steps that did not pass (failed assertions, rejected inputs or error diagnostics).</summary>
    public IReadOnlyList<ScenarioStepResult> FailedSteps => Steps.Where(s => !s.Passed).ToList();

    /// <summary>Every failed assertion across all steps, in execution order.</summary>
    public IReadOnlyList<ScenarioAssertionResult> FailedAssertions
        => Steps.SelectMany(s => s.Assertions).Where(a => !a.Passed).ToList();

    public bool HasErrors => Diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error);
}

/// <summary>
/// Offline verification-scenario executor: replays a <see cref="VerificationScenario"/> against an <see cref="ILadderSimulator"/>
/// and collects a pass/fail/actual-value result per step.
/// <list type="bullet">
/// <item>Execution is sequential: <see cref="ILadderSimulator.Reset"/> once, then <see cref="VerificationScenario.InitialInputs"/>,
/// then per step: apply <see cref="ScenarioStep.SetInputs"/>, run <see cref="ScenarioStep.SettleScans"/> scans, evaluate the assertions
/// against the resulting snapshot. Simulator state carries over between steps (only the explicit <see cref="ILadderSimulator.Reset"/> at the start).</item>
/// <item>The runner depends on nothing but <see cref="ILadderSimulator"/> and the project models; it never interprets ladder logic itself.</item>
/// <item>A rejected input, an unparsable literal or an unknown variable fails its step with an Error diagnostic; later steps still run so the
/// report covers the whole scenario. Only an exception from the simulator aborts the run.</item>
/// <item>"Unknown variable" means the name is absent from the simulator snapshot (unknown to the program) or the simulator refused
/// <see cref="ILadderSimulator.TrySetInput(string, LadderValue)"/> (for example a read-only composite such as <c>T1.Q</c>).</item>
/// <item><see cref="AssertionOperator.Changed"/>/<see cref="AssertionOperator.Unchanged"/> compare against the value held when the step started
/// (before its inputs were applied).</item>
/// <item><see cref="Run(VerificationScenario, CancellationToken)"/> stops between steps and between scans when its token is cancelled: the report keeps
/// every completed step, the interrupted step is recorded with the scans it actually ran and without assertions (a half-settled
/// state is not evidence), and a cancelled run is never reported as passed.</item>
/// </list>
/// Diagnostic codes produced here: <c>SCN-001</c> unknown variable, <c>SCN-002</c> unparsable input text, <c>SCN-003</c> input rejected by the
/// simulator, <c>SCN-004</c> failed assertion, <c>SCN-005</c> non-positive settle scans clamped to 1, <c>SCN-006</c> unparsable expected text,
/// <c>SCN-007</c> run aborted by a simulator exception, <c>SCN-008</c> no previous value for Changed/Unchanged, <c>SCN-009</c> scenario without steps,
/// <c>SCN-010</c> run cancelled.
/// Simulator diagnostics (<c>SIM-*</c>) are passed through unchanged.
/// </summary>
public sealed class LadderScenarioRunner
{
    private readonly ILadderSimulator _simulator;
    private readonly IReadOnlyDictionary<string, string> _dataTypes;

    /// <summary>Diagnostic code of a scenario run that was stopped by its cancellation token.</summary>
    private const string CancelledCode = "SCN-010";

    public LadderScenarioRunner(ILadderSimulator simulator)
        : this(simulator, null)
    {
    }

    /// <param name="simulator">Simulator that owns the program and the variable state.</param>
    /// <param name="project">Optional project used only to resolve variable data types (so an expected literal <c>"1"</c> is read as BOOL for a BOOL tag and as an integer otherwise).</param>
    public LadderScenarioRunner(ILadderSimulator simulator, EngineeringProject? project)
    {
        _simulator = simulator ?? throw new ArgumentNullException(nameof(simulator));

        var dataTypes = new Dictionary<string, string>(StringComparer.Ordinal);
        if (project is not null)
        {
            foreach (var variable in project.Variables)
            {
                if (!string.IsNullOrEmpty(variable.DataType)) dataTypes[variable.Name] = variable.DataType;
            }
        }
        _dataTypes = dataTypes;
    }

    public ILadderSimulator Simulator => _simulator;

    /// <summary>Runs every scenario of <paramref name="project"/>, each starting from a fresh simulator state.</summary>
    public IReadOnlyList<ScenarioRunResult> RunAll(EngineeringProject project) => RunAll(project, CancellationToken.None);

    /// <summary>Runs every scenario of <paramref name="project"/> until <paramref name="cancellationToken"/> is cancelled.</summary>
    public IReadOnlyList<ScenarioRunResult> RunAll(EngineeringProject project, CancellationToken cancellationToken)
        => RunAll(project?.Scenarios ?? throw new ArgumentNullException(nameof(project)), cancellationToken);

    /// <summary>Runs every scenario in order, each starting from a fresh simulator state.</summary>
    public IReadOnlyList<ScenarioRunResult> RunAll(IEnumerable<VerificationScenario> scenarios) => RunAll(scenarios, CancellationToken.None);

    /// <summary>
    /// Runs every scenario in order, each starting from a fresh simulator state, until <paramref name="cancellationToken"/> is cancelled.
    /// A cancelled run stays in the result list (it reports <c>SCN-010</c>); the scenarios after it are not started.
    /// </summary>
    public IReadOnlyList<ScenarioRunResult> RunAll(IEnumerable<VerificationScenario> scenarios, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scenarios);

        var results = new List<ScenarioRunResult>();
        foreach (var scenario in scenarios)
        {
            if (cancellationToken.IsCancellationRequested) break;
            var result = Run(scenario, cancellationToken);
            results.Add(result);
            if (IsCancelled(result)) break;
        }

        return results;
    }

    /// <summary>Replays <paramref name="scenario"/> and reports per-step results. Never throws for scenario content errors.</summary>
    public ScenarioRunResult Run(VerificationScenario scenario) => Run(scenario, CancellationToken.None);

    /// <summary>
    /// Replays <paramref name="scenario"/>, stopping between steps and between scans once <paramref name="cancellationToken"/>
    /// is cancelled. The interrupted step is reported with the scans it actually ran and without assertions, and the run is
    /// reported as not passed with <c>SCN-010</c>; scenario content errors never throw.
    /// </summary>
    public ScenarioRunResult Run(VerificationScenario scenario, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scenario);

        var diagnostics = new List<LadderDiagnostic>();
        var steps = new List<ScenarioStepResult>();
        var totalScans = 0;
        var cancelled = cancellationToken.IsCancellationRequested;
        var stopwatch = Stopwatch.StartNew();

        try
        {
            if (!cancelled)
            {
                _simulator.Reset();

                if (scenario.Steps.Count == 0)
                    diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Warning, "SCN-009", $"Scenario '{scenario.Id}' has no steps; it verifies nothing."));

                ApplyInputs(scenario.InitialInputs, $"scenario '{scenario.Id}' initialInputs", diagnostics);

                for (var i = 0; i < scenario.Steps.Count; i++)
                {
                    var stepResult = RunStep(i, scenario.Steps[i], cancellationToken, out var interrupted);
                    steps.Add(stepResult);
                    totalScans += stepResult.ScansExecuted;
                    diagnostics.AddRange(stepResult.Diagnostics);
                    if (!interrupted) continue;
                    cancelled = true;
                    break;
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            diagnostics.Add(new LadderDiagnostic(
                DiagnosticSeverity.Error, "SCN-007",
                $"Scenario '{scenario.Id}' aborted by simulator exception: {ex.GetType().Name}: {ex.Message}"));
        }

        stopwatch.Stop();

        if (cancelled)
        {
            diagnostics.Add(new LadderDiagnostic(
                DiagnosticSeverity.Warning, CancelledCode,
                $"Scenario '{scenario.Id}' was cancelled after {steps.Count} of {scenario.Steps.Count} step(s); the remaining steps were not executed."));
        }

        var hasError = diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error);
        var passed = !cancelled && !hasError && steps.All(s => s.Passed);

        return new ScenarioRunResult(
            scenario.Id,
            scenario.Title,
            passed,
            steps,
            diagnostics,
            totalScans,
            stopwatch.Elapsed.TotalMilliseconds,
            scenario.SourceRequirementIds);
    }

    private static bool IsCancelled(ScenarioRunResult result) => result.Diagnostics.Any(d => d.Code == CancelledCode);

    private ScenarioStepResult RunStep(int index, ScenarioStep step, CancellationToken cancellationToken, out bool interrupted)
    {
        interrupted = false;
        var diagnostics = new List<LadderDiagnostic>();
        var applied = new List<string>();

        var before = _simulator.Snapshot();
        ApplyInputs(step.SetInputs, $"step[{index}].setInputs", diagnostics, applied);

        var scans = step.SettleScans;
        if (scans < 1)
        {
            diagnostics.Add(new LadderDiagnostic(
                DiagnosticSeverity.Warning, "SCN-005",
                $"Step {index} requested SettleScans={step.SettleScans}; clamped to 1 (a step must run at least one scan)."));
            scans = 1;
        }

        var executed = 0;
        for (var scan = 0; scan < scans; scan++)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                interrupted = true;
                break;
            }

            diagnostics.AddRange(_simulator.StepScan().Diagnostics);
            executed++;
        }

        if (interrupted)
        {
            // A half-settled state is not evidence: keep the scans that ran, skip the assertions, never report a pass.
            diagnostics.Add(new LadderDiagnostic(
                DiagnosticSeverity.Warning, CancelledCode,
                $"Step {index} was cancelled after {executed} of {scans} scan(s); its assertions were not evaluated."));
            return new ScenarioStepResult(index, step.Comment, false, executed, applied, [], diagnostics);
        }

        var after = _simulator.Snapshot();
        var assertions = step.Assertions.Select(a => Evaluate(a, before, after, diagnostics)).ToList();

        var passed = assertions.All(a => a.Passed) && diagnostics.All(d => d.Severity != DiagnosticSeverity.Error);
        return new ScenarioStepResult(index, step.Comment, passed, scans, applied, assertions, diagnostics);
    }

    /// <summary>Applies <c>Name=text</c> pairs, reporting every rejected pair instead of throwing.</summary>
    private void ApplyInputs(
        IReadOnlyDictionary<string, string> inputs,
        string origin,
        List<LadderDiagnostic> diagnostics,
        List<string>? applied = null)
    {
        if (inputs.Count == 0) return;

        var known = KnownVariables();
        foreach (var (name, text) in inputs)
        {
            if (!known.Contains(name))
            {
                diagnostics.Add(new LadderDiagnostic(
                    DiagnosticSeverity.Error, "SCN-001",
                    $"{origin}: unknown variable '{name}'. Nothing was written."));
                continue;
            }

            if (!LadderValue.TryParse(text, DataTypeOf(name), out var value))
            {
                diagnostics.Add(new LadderDiagnostic(
                    DiagnosticSeverity.Error, "SCN-002",
                    $"{origin}: cannot parse '{text}' as '{DataTypeOf(name) ?? "auto"}' for variable '{name}'."));
                continue;
            }

            if (!_simulator.TrySetInput(name, value))
            {
                diagnostics.Add(new LadderDiagnostic(
                    DiagnosticSeverity.Error, "SCN-003",
                    $"{origin}: variable '{name}' is not a writable input (read-only instance member or element-driven value)."));
                continue;
            }

            applied?.Add($"{name}={value.ToText()}");
        }
    }

    private ScenarioAssertionResult Evaluate(
        ScenarioAssertion assertion,
        IReadOnlyDictionary<string, LadderValue> before,
        IReadOnlyDictionary<string, LadderValue> after,
        List<LadderDiagnostic> diagnostics)
    {
        var requirements = assertion.SourceRequirementIds;

        if (string.IsNullOrWhiteSpace(assertion.Variable))
        {
            diagnostics.Add(new LadderDiagnostic(
                DiagnosticSeverity.Error, "SCN-001",
                $"Assertion with operator {assertion.Operator} has no variable."));
            return new ScenarioAssertionResult(assertion.Variable ?? string.Empty, assertion.Operator, assertion.Expected, null, false,
                $"Assertion has no variable: {assertion.Message}".TrimEnd(), requirements);
        }

        if (!after.TryGetValue(assertion.Variable, out var actual))
        {
            diagnostics.Add(new LadderDiagnostic(
                DiagnosticSeverity.Error, "SCN-001",
                $"Assertion on unknown variable '{assertion.Variable}': the simulator holds no value for it.",
                RequirementId: requirements.FirstOrDefault()));
            return new ScenarioAssertionResult(assertion.Variable, assertion.Operator, assertion.Expected, null, false,
                assertion.Message ?? $"Unknown variable '{assertion.Variable}'.", requirements);
        }

        var actualText = actual.ToText();

        switch (assertion.Operator)
        {
            case AssertionOperator.IsTrue:
            case AssertionOperator.IsFalse:
            {
                var truthy = actual.IsTruthy();
                var expectedTrue = assertion.Operator == AssertionOperator.IsTrue;
                if (truthy == expectedTrue)
                    return new ScenarioAssertionResult(assertion.Variable, assertion.Operator, null, actualText, true, assertion.Message, requirements);

                diagnostics.Add(Failed(assertion, $"expected {(expectedTrue ? "TRUE" : "FALSE")} but was {actualText}"));
                return new ScenarioAssertionResult(assertion.Variable, assertion.Operator, null, actualText, false,
                    assertion.Message ?? $"'{assertion.Variable}' was {actualText}, expected {(expectedTrue ? "true" : "false")}.", requirements);
            }

            case AssertionOperator.Changed:
            case AssertionOperator.Unchanged:
            {
                var hadPrevious = before.TryGetValue(assertion.Variable, out var previous);
                if (!hadPrevious)
                {
                    diagnostics.Add(new LadderDiagnostic(
                        DiagnosticSeverity.Info, "SCN-008",
                        $"Assertion {assertion.Operator} on '{assertion.Variable}': no value was recorded before the step; treating the previous value as unknown.",
                        RequirementId: requirements.FirstOrDefault()));
                    previous = LadderValue.Unknown;
                }

                var changed = !ValuesEqual(previous, actual);
                var expectedChanged = assertion.Operator == AssertionOperator.Changed;
                if (changed == expectedChanged)
                    return new ScenarioAssertionResult(assertion.Variable, assertion.Operator, null, actualText, true, assertion.Message, requirements);

                var previousText = hadPrevious ? previous.ToText() : "<unknown>";
                diagnostics.Add(Failed(assertion, $"expected {assertion.Operator} but value stayed {previousText} → {actualText}"));
                return new ScenarioAssertionResult(assertion.Variable, assertion.Operator, null, actualText, false,
                    assertion.Message ?? $"'{assertion.Variable}' {(changed ? "changed" : "did not change")} ({previousText} → {actualText}).", requirements);
            }
        }

        // Value comparisons (Equals / NotEquals / GreaterThan / …) need an expected literal parsed against the variable's type.
        if (assertion.Expected is null)
        {
            diagnostics.Add(new LadderDiagnostic(
                DiagnosticSeverity.Error, "SCN-006",
                $"Assertion {assertion.Operator} on '{assertion.Variable}' requires an expected value.",
                RequirementId: requirements.FirstOrDefault()));
            return new ScenarioAssertionResult(assertion.Variable, assertion.Operator, null, actualText, false,
                assertion.Message ?? $"Assertion {assertion.Operator} on '{assertion.Variable}' has no expected value.", requirements);
        }

        var dataType = DataTypeOf(assertion.Variable) ?? TypeNameOf(actual.Kind);
        if (!LadderValue.TryParse(assertion.Expected, dataType, out var expected))
        {
            diagnostics.Add(new LadderDiagnostic(
                DiagnosticSeverity.Error, "SCN-006",
                $"Cannot parse expected value '{assertion.Expected}' as '{dataType}' for variable '{assertion.Variable}'.",
                RequirementId: requirements.FirstOrDefault()));
            return new ScenarioAssertionResult(assertion.Variable, assertion.Operator, assertion.Expected, actualText, false,
                assertion.Message ?? $"Cannot parse expected '{assertion.Expected}' as '{dataType}'.", requirements);
        }

        if (Compare(assertion.Operator, actual, expected))
            return new ScenarioAssertionResult(assertion.Variable, assertion.Operator, expected.ToText(), actualText, true, assertion.Message, requirements);

        diagnostics.Add(Failed(assertion, $"expected {assertion.Operator} {expected.ToText()} but was {actualText}"));
        return new ScenarioAssertionResult(assertion.Variable, assertion.Operator, expected.ToText(), actualText, false,
            assertion.Message ?? $"'{assertion.Variable}' was {actualText}, expected {assertion.Operator} {expected.ToText()}.", requirements);
    }

    private static LadderDiagnostic Failed(ScenarioAssertion assertion, string detail)
        => new(DiagnosticSeverity.Error, "SCN-004",
            $"Assertion failed on '{assertion.Variable}': {detail}.",
            RequirementId: assertion.SourceRequirementIds.FirstOrDefault());

    private static bool Compare(AssertionOperator op, LadderValue actual, LadderValue expected)
        => op switch
        {
            AssertionOperator.Equals => ValuesEqual(actual, expected),
            AssertionOperator.NotEquals => !ValuesEqual(actual, expected),
            AssertionOperator.GreaterThan => CompareOrder(actual, expected) > 0,
            AssertionOperator.GreaterOrEqual => CompareOrder(actual, expected) >= 0,
            AssertionOperator.LessThan => CompareOrder(actual, expected) < 0,
            AssertionOperator.LessOrEqual => CompareOrder(actual, expected) <= 0,
            _ => false
        };

    /// <summary>Typed equality: numbers (incl. BOOL) compare by value, TIME by duration, TEXT ordinally; an unknown operand never equals anything.</summary>
    private static bool ValuesEqual(LadderValue left, LadderValue right)
    {
        if (left.IsUnknown || right.IsUnknown) return false;
        if (left.Kind == LadderValueKind.Text || right.Kind == LadderValueKind.Text)
            return string.Equals(left.ToText(), right.ToText(), StringComparison.Ordinal);
        if (left.Kind == LadderValueKind.Time || right.Kind == LadderValueKind.Time)
            return left.AsTime() == right.AsTime();
        return left.AsReal().Equals(right.AsReal());
    }

    /// <summary>Ordering for numeric/time operands; TEXT falls back to ordinal string order.</summary>
    private static int CompareOrder(LadderValue left, LadderValue right)
    {
        if (left.Kind == LadderValueKind.Text || right.Kind == LadderValueKind.Text)
            return string.CompareOrdinal(left.ToText(), right.ToText());
        if (left.Kind == LadderValueKind.Time || right.Kind == LadderValueKind.Time)
            return left.AsTime().CompareTo(right.AsTime());
        return left.AsReal().CompareTo(right.AsReal());
    }

    /// <summary>Data type from the project table (composite instance members typed by their standard member type), or null when unknown.</summary>
    private string? DataTypeOf(string variable)
    {
        if (_dataTypes.TryGetValue(variable, out var declared)) return declared;

        var dot = variable.LastIndexOf('.');
        if (dot <= 0 || dot == variable.Length - 1) return null;

        return variable[(dot + 1)..].ToUpperInvariant() switch
        {
            "Q" or "QU" or "QD" => "BOOL",
            "ET" => "TIME",
            "CV" => "INT",
            _ => null
        };
    }

    private static string TypeNameOf(LadderValueKind kind) => kind switch
    {
        LadderValueKind.Bool => "BOOL",
        LadderValueKind.Int => "DINT",
        LadderValueKind.Real => "REAL",
        LadderValueKind.Time => "TIME",
        LadderValueKind.Text => "STRING",
        _ => "DINT"
    };

    /// <summary>Every name the simulator can resolve: snapshot keys plus declared inputs/outputs.</summary>
    private HashSet<string> KnownVariables()
    {
        var known = new HashSet<string>(_simulator.Snapshot().Keys, StringComparer.Ordinal);
        known.UnionWith(_simulator.Inputs);
        known.UnionWith(_simulator.Outputs);
        return known;
    }
}
