using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Serialization;
using PlcMcp.Engineering.Domain;
using PlcMcp.Engineering.Models;
using PlcMcp.Engineering.Testing.Scenarios;
using PlcMcp.Engineering.Testing.Simulation;

namespace PlcMcp.Engineering.Testing.Reporting;

/// <summary>
/// Supported read-only output formats for Level 1 <see cref="SimulationResult"/> reports.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum SimulationReportFormat
{
    Json,
    Markdown,
    Html
}

/// <summary>
/// Options controlling deterministic Level 1 simulation report rendering and hard output budgets.
/// </summary>
public sealed record SimulationReportExportOptions(
    int MaxOutputChars = SimulationReportExportOptions.DefaultMaxOutputChars,
    bool IncludeTrace = true)
{
    public const int DefaultMaxOutputChars = 1_000_000;
    public const int MaxOutputCharsCeiling = 4_000_000;
}

/// <summary>
/// Summary counters and evidence metadata extracted deterministically from a <see cref="SimulationResult"/>.
/// </summary>
public sealed record SimulationReportSummary(
    [property: JsonPropertyName("scenarioId")] string ScenarioId,
    [property: JsonPropertyName("programId")] string ProgramId,
    [property: JsonPropertyName("passed")] bool Passed,
    [property: JsonPropertyName("scanCount")] int ScanCount,
    [property: JsonPropertyName("cycleMs")] int CycleMs,
    [property: JsonPropertyName("horizonMs")] int HorizonMs,
    [property: JsonPropertyName("assertionTotal")] int AssertionTotal,
    [property: JsonPropertyName("assertionPassed")] int AssertionPassed,
    [property: JsonPropertyName("assertionFailed")] int AssertionFailed,
    [property: JsonPropertyName("diagnosticTotal")] int DiagnosticTotal,
    [property: JsonPropertyName("diagnosticErrors")] int DiagnosticErrors,
    [property: JsonPropertyName("diagnosticWarnings")] int DiagnosticWarnings,
    [property: JsonPropertyName("programHash")] string? ProgramHash,
    [property: JsonPropertyName("scenarioHash")] string? ScenarioHash,
    [property: JsonPropertyName("traceHash")] string? TraceHash);

/// <summary>
/// Canonical JSON report envelope serialized via <see cref="EngineeringJson"/>.
/// </summary>
public sealed record SimulationReportDocument(
    [property: JsonPropertyName("schemaVersion")] string SchemaVersion,
    [property: JsonPropertyName("reportKind")] string ReportKind,
    [property: JsonPropertyName("simulationLevel")] int SimulationLevel,
    [property: JsonPropertyName("isVendorCompile")] bool IsVendorCompile,
    [property: JsonPropertyName("isVendorBehaviorEquivalent")] bool IsVendorBehaviorEquivalent,
    [property: JsonPropertyName("disclaimer")] string Disclaimer,
    [property: JsonPropertyName("summary")] SimulationReportSummary Summary,
    [property: JsonPropertyName("result")] SimulationResult Result);

/// <summary>
/// Outcome of exporting a <see cref="SimulationResult"/> to a bounded report string.
/// Exceeding <see cref="MaxOutputChars"/> fails explicitly with <see cref="Success"/> = <c>false</c>
/// and <see cref="Content"/> = <c>null</c>; output is never silently truncated.
/// </summary>
public sealed record SimulationReportExportResult(
    bool Success,
    SimulationReportFormat Format,
    string? Content,
    string? ErrorCode = null,
    string? ErrorMessage = null,
    int MaxOutputChars = SimulationReportExportOptions.DefaultMaxOutputChars,
    int? ActualCharCount = null);

/// <summary>
/// Pure, read-only, deterministic formatter that exports a Level 1 <see cref="SimulationResult"/>
/// into JSON, Markdown, or self-contained HTML without writing files or invoking vendor tools.
/// </summary>
public static class SimulationReportExporter
{
    public const string SchemaVersion = "1.0";
    public const string ReportKind = "level1-simulation-report";
    public const string ErrorCodeOutputBudget = "E_REPORT_OUTPUT_BUDGET";

    public const string SimulationScopeDisclaimer =
        "Level 1 simulation evaluates a bounded Boolean Ladder IR subset only. " +
        "It supports bounded TON, TOF, and TP timer subsets plus Boolean-Q-only CTU; CTD/CTUD, numeric counter values, edge contacts, analog/math blocks, state-machine execution, and vendor-specific instructions remain unsupported. " +
        "This is not a vendor IDE compilation and does not establish behavioral equivalence with a vendor CPU or physical PLC.";

    public static SimulationReportExportResult Export(
        SimulationResult result,
        SimulationReportFormat format,
        SimulationReportExportOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (!Enum.IsDefined(format))
        {
            throw new ArgumentOutOfRangeException(nameof(format), format, "Unsupported simulation report format.");
        }

        SimulationReportExportOptions resolved = options ?? new SimulationReportExportOptions();
        if (resolved.MaxOutputChars <= 0 || resolved.MaxOutputChars > SimulationReportExportOptions.MaxOutputCharsCeiling)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                resolved.MaxOutputChars,
                $"MaxOutputChars must be within 1..{SimulationReportExportOptions.MaxOutputCharsCeiling}.");
        }

        NormalizedSimulation normalized = Normalize(result, resolved.IncludeTrace);
        SimulationReportSummary summary = BuildSummary(normalized);

        try
        {
            string content = format switch
            {
                SimulationReportFormat.Json => RenderJson(normalized, summary, resolved.MaxOutputChars),
                SimulationReportFormat.Markdown => RenderMarkdown(normalized, summary, resolved.IncludeTrace, resolved.MaxOutputChars),
                SimulationReportFormat.Html => RenderHtml(normalized, summary, resolved.IncludeTrace, resolved.MaxOutputChars),
                _ => throw new ArgumentOutOfRangeException(nameof(format), format, "Unsupported simulation report format.")
            };

            if (content.Length > resolved.MaxOutputChars)
            {
                return BudgetExceeded(format, resolved.MaxOutputChars, content.Length);
            }

            return new SimulationReportExportResult(
                Success: true,
                Format: format,
                Content: content,
                MaxOutputChars: resolved.MaxOutputChars,
                ActualCharCount: content.Length);
        }
        catch (OutputBudgetExceededException ex)
        {
            return BudgetExceeded(format, resolved.MaxOutputChars, ex.ObservedChars);
        }
    }

    private static SimulationReportExportResult BudgetExceeded(
        SimulationReportFormat format,
        int maxOutputChars,
        int observedChars)
        => new(
            Success: false,
            Format: format,
            Content: null,
            ErrorCode: ErrorCodeOutputBudget,
            ErrorMessage: $"Report output in '{format}' format exceeded the {maxOutputChars}-character budget (observed at least {observedChars} characters); output was rejected without truncation.",
            MaxOutputChars: maxOutputChars,
            ActualCharCount: observedChars);

    private static string RenderJson(
        NormalizedSimulation normalized,
        SimulationReportSummary summary,
        int maxOutputChars)
    {
        var document = new SimulationReportDocument(
            SchemaVersion: SchemaVersion,
            ReportKind: ReportKind,
            SimulationLevel: 1,
            IsVendorCompile: false,
            IsVendorBehaviorEquivalent: false,
            Disclaimer: SimulationScopeDisclaimer,
            Summary: summary,
            Result: normalized.Result);

        string json = EngineeringJson.Serialize(document);
        if (json.Length > maxOutputChars)
        {
            throw new OutputBudgetExceededException(json.Length);
        }

        return json;
    }

    private static string RenderMarkdown(
        NormalizedSimulation normalized,
        SimulationReportSummary summary,
        bool includeTrace,
        int maxOutputChars)
    {
        var sb = new BoundedStringBuilder(maxOutputChars);

        sb.AppendLine("# Level 1 Simulation Report");
        sb.AppendLine();
        sb.Append("> **Scope Disclaimer:** ").AppendLine(SimulationScopeDisclaimer);
        sb.AppendLine();

        sb.AppendLine("## Summary");
        sb.AppendLine();
        sb.AppendLine("| Field | Value |");
        sb.AppendLine("| --- | --- |");
        sb.Append("| Scenario ID | ").Append(EscapeMarkdownCell(summary.ScenarioId)).AppendLine(" |");
        sb.Append("| Program ID | ").Append(EscapeMarkdownCell(summary.ProgramId)).AppendLine(" |");
        sb.Append("| Overall Status | ").Append(summary.Passed ? "PASSED" : "FAILED").AppendLine(" |");
        sb.Append("| Scan Count | ").Append(Int(summary.ScanCount)).AppendLine(" |");
        sb.Append("| Cycle (ms) | ").Append(Int(summary.CycleMs)).AppendLine(" |");
        sb.Append("| Horizon (ms) | ").Append(Int(summary.HorizonMs)).AppendLine(" |");
        sb.Append("| Assertions | ")
            .Append(Int(summary.AssertionPassed)).Append('/')
            .Append(Int(summary.AssertionTotal)).Append(" passed (")
            .Append(Int(summary.AssertionFailed)).AppendLine(" failed) |");
        sb.Append("| Diagnostics | ")
            .Append(Int(summary.DiagnosticTotal)).Append(" total (")
            .Append(Int(summary.DiagnosticErrors)).Append(" error(s), ")
            .Append(Int(summary.DiagnosticWarnings)).AppendLine(" warning(s)) |");
        sb.AppendLine();

        sb.AppendLine("## Evidence Hashes");
        sb.AppendLine();
        sb.AppendLine("| Artifact | SHA-256 |");
        sb.AppendLine("| --- | --- |");
        sb.Append("| Program IR | ").Append(FormatMarkdownHash(summary.ProgramHash)).AppendLine(" |");
        sb.Append("| Verification Scenario | ").Append(FormatMarkdownHash(summary.ScenarioHash)).AppendLine(" |");
        sb.Append("| Simulation Trace | ").Append(FormatMarkdownHash(summary.TraceHash)).AppendLine(" |");
        sb.AppendLine();

        sb.AppendLine("## Diagnostics");
        sb.AppendLine();
        if (normalized.Diagnostics.Count == 0)
        {
            sb.AppendLine("_None._");
        }
        else
        {
            sb.AppendLine("| Severity | Code | Path | Message |");
            sb.AppendLine("| --- | --- | --- | --- |");
            foreach (EngineeringDiagnostic diagnostic in normalized.Diagnostics)
            {
                sb.Append("| ")
                    .Append(EscapeMarkdownCell(diagnostic.Severity.ToString())).Append(" | ")
                    .Append(EscapeMarkdownCell(diagnostic.Code)).Append(" | ")
                    .Append(EscapeMarkdownCell(diagnostic.Path)).Append(" | ")
                    .Append(EscapeMarkdownCell(diagnostic.Message)).AppendLine(" |");
            }
        }
        sb.AppendLine();

        sb.AppendLine("## Assertion Results");
        sb.AppendLine();
        if (normalized.Assertions.Count == 0)
        {
            sb.AppendLine("_None._");
        }
        else
        {
            sb.AppendLine("| At (ms) | Variable | Operator | Expected | Actual | Evaluated At (ms) | Scan | Outcome |");
            sb.AppendLine("| --- | --- | --- | --- | --- | --- | --- | --- |");
            foreach (AssertionOutcome assertion in normalized.Assertions)
            {
                sb.Append("| ")
                    .Append(Int(assertion.AtMs)).Append(" | ")
                    .Append(EscapeMarkdownCell(assertion.Variable)).Append(" | ")
                    .Append(EscapeMarkdownCell(assertion.Operator.ToString())).Append(" | ")
                    .Append(BoolText(assertion.Expected)).Append(" | ")
                    .Append(BoolText(assertion.Actual)).Append(" | ")
                    .Append(Int(assertion.EvaluatedAtMs)).Append(" | ")
                    .Append(Int(assertion.EvaluatedAfterScan)).Append(" | ")
                    .Append(assertion.Passed ? "PASS" : "FAIL").AppendLine(" |");
            }
        }
        sb.AppendLine();

        sb.AppendLine("## Final Values");
        sb.AppendLine();
        if (normalized.FinalValues.Count == 0)
        {
            sb.AppendLine("_None._");
        }
        else
        {
            sb.AppendLine("| Variable | Value |");
            sb.AppendLine("| --- | --- |");
            foreach (KeyValuePair<string, bool> entry in normalized.FinalValues)
            {
                sb.Append("| ")
                    .Append(EscapeMarkdownCell(entry.Key)).Append(" | ")
                    .Append(BoolText(entry.Value)).AppendLine(" |");
            }
        }

        if (includeTrace)
        {
            sb.AppendLine();
            sb.AppendLine("## Trace Samples");
            sb.AppendLine();
            if (normalized.Trace.Count == 0)
            {
                sb.AppendLine("_None._");
            }
            else
            {
                sb.AppendLine("| Time (ms) | Scan | Values |");
                sb.AppendLine("| --- | --- | --- |");
                foreach (TraceSample sample in normalized.Trace)
                {
                    sb.Append("| ")
                        .Append(Int(sample.TimeMs)).Append(" | ")
                        .Append(Int(sample.Scan)).Append(" | ")
                        .Append(EscapeMarkdownCell(FormatSampleValues(sample.Values))).AppendLine(" |");
                }
            }
        }

        return sb.ToString();
    }

    private static string RenderHtml(
        NormalizedSimulation normalized,
        SimulationReportSummary summary,
        bool includeTrace,
        int maxOutputChars)
    {
        var sb = new BoundedStringBuilder(maxOutputChars);
        string titleSuffix = string.IsNullOrWhiteSpace(summary.ScenarioId) ? "Untitled" : summary.ScenarioId;

        sb.AppendLine("<!DOCTYPE html>");
        sb.AppendLine("<html lang=\"en\">");
        sb.AppendLine("<head>");
        sb.AppendLine("<meta charset=\"utf-8\">");
        sb.AppendLine("<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">");
        sb.Append("<title>Level 1 Simulation Report - ").Append(Html(titleSuffix)).AppendLine("</title>");
        sb.AppendLine("<style>");
        sb.AppendLine("body{font-family:system-ui,-apple-system,Segoe UI,Roboto,sans-serif;margin:24px;color:#1f2937;background:#ffffff;line-height:1.45;}");
        sb.AppendLine("h1,h2{color:#111827;margin-top:24px;margin-bottom:10px;}");
        sb.AppendLine(".disclaimer{border-left:4px solid #b45309;background:#fffbeb;padding:12px 16px;margin:12px 0 20px;color:#78350f;}");
        sb.AppendLine(".badge{display:inline-block;padding:2px 8px;border-radius:4px;font-weight:600;font-size:0.9em;}");
        sb.AppendLine(".pass{background:#dcfce7;color:#166534;}");
        sb.AppendLine(".fail{background:#fee2e2;color:#991b1b;}");
        sb.AppendLine(".warn{background:#fef3c7;color:#92400e;}");
        sb.AppendLine(".info{background:#e0f2fe;color:#075985;}");
        sb.AppendLine("table{border-collapse:collapse;width:100%;margin-bottom:18px;font-size:0.92em;}");
        sb.AppendLine("th,td{border:1px solid #d1d5db;padding:6px 10px;text-align:left;vertical-align:top;}");
        sb.AppendLine("th{background:#f3f4f6;font-weight:600;}");
        sb.AppendLine("code{font-family:Consolas,ui-monospace,monospace;font-size:0.92em;word-break:break-all;}");
        sb.AppendLine(".empty{color:#6b7280;font-style:italic;}");
        sb.AppendLine("</style>");
        sb.AppendLine("</head>");
        sb.AppendLine("<body>");

        sb.AppendLine("<h1>Level 1 Simulation Report</h1>");
        sb.Append("<div class=\"disclaimer\" role=\"note\"><strong>Scope Disclaimer:</strong> ")
            .Append(Html(SimulationScopeDisclaimer)).AppendLine("</div>");

        sb.AppendLine("<h2>Summary</h2>");
        sb.AppendLine("<table><tbody>");
        sb.Append("<tr><th>Scenario ID</th><td><code>").Append(Html(summary.ScenarioId)).AppendLine("</code></td></tr>");
        sb.Append("<tr><th>Program ID</th><td><code>").Append(Html(summary.ProgramId)).AppendLine("</code></td></tr>");
        sb.Append("<tr><th>Overall Status</th><td><span class=\"badge ")
            .Append(summary.Passed ? "pass\">PASSED" : "fail\">FAILED").AppendLine("</span></td></tr>");
        sb.Append("<tr><th>Scan Count</th><td>").Append(Int(summary.ScanCount)).AppendLine("</td></tr>");
        sb.Append("<tr><th>Cycle (ms)</th><td>").Append(Int(summary.CycleMs)).AppendLine("</td></tr>");
        sb.Append("<tr><th>Horizon (ms)</th><td>").Append(Int(summary.HorizonMs)).AppendLine("</td></tr>");
        sb.Append("<tr><th>Assertions</th><td>")
            .Append(Int(summary.AssertionPassed)).Append('/').Append(Int(summary.AssertionTotal))
            .Append(" passed (").Append(Int(summary.AssertionFailed)).AppendLine(" failed)</td></tr>");
        sb.Append("<tr><th>Diagnostics</th><td>")
            .Append(Int(summary.DiagnosticTotal)).Append(" total (")
            .Append(Int(summary.DiagnosticErrors)).Append(" error(s), ")
            .Append(Int(summary.DiagnosticWarnings)).AppendLine(" warning(s))</td></tr>");
        sb.AppendLine("</tbody></table>");

        sb.AppendLine("<h2>Evidence Hashes</h2>");
        sb.AppendLine("<table><thead><tr><th>Artifact</th><th>SHA-256</th></tr></thead><tbody>");
        sb.Append("<tr><td>Program IR</td><td><code>").Append(Html(summary.ProgramHash ?? "(none)")).AppendLine("</code></td></tr>");
        sb.Append("<tr><td>Verification Scenario</td><td><code>").Append(Html(summary.ScenarioHash ?? "(none)")).AppendLine("</code></td></tr>");
        sb.Append("<tr><td>Simulation Trace</td><td><code>").Append(Html(summary.TraceHash ?? "(none)")).AppendLine("</code></td></tr>");
        sb.AppendLine("</tbody></table>");

        sb.AppendLine("<h2>Diagnostics</h2>");
        if (normalized.Diagnostics.Count == 0)
        {
            sb.AppendLine("<p class=\"empty\">None.</p>");
        }
        else
        {
            sb.AppendLine("<table><thead><tr><th>Severity</th><th>Code</th><th>Path</th><th>Message</th></tr></thead><tbody>");
            foreach (EngineeringDiagnostic diagnostic in normalized.Diagnostics)
            {
                string badgeClass = diagnostic.Severity switch
                {
                    DiagnosticSeverity.Error => "fail",
                    DiagnosticSeverity.Warning => "warn",
                    _ => "info"
                };

                sb.Append("<tr><td><span class=\"badge ").Append(badgeClass).Append("\">")
                    .Append(Html(diagnostic.Severity.ToString())).Append("</span></td><td><code>")
                    .Append(Html(diagnostic.Code)).Append("</code></td><td><code>")
                    .Append(Html(diagnostic.Path)).Append("</code></td><td>")
                    .Append(Html(diagnostic.Message)).AppendLine("</td></tr>");
            }
            sb.AppendLine("</tbody></table>");
        }

        sb.AppendLine("<h2>Assertion Results</h2>");
        if (normalized.Assertions.Count == 0)
        {
            sb.AppendLine("<p class=\"empty\">None.</p>");
        }
        else
        {
            sb.AppendLine("<table><thead><tr><th>At (ms)</th><th>Variable</th><th>Operator</th><th>Expected</th><th>Actual</th><th>Evaluated At (ms)</th><th>Scan</th><th>Outcome</th></tr></thead><tbody>");
            foreach (AssertionOutcome assertion in normalized.Assertions)
            {
                sb.Append("<tr><td>").Append(Int(assertion.AtMs))
                    .Append("</td><td><code>").Append(Html(assertion.Variable)).Append("</code></td><td>")
                    .Append(Html(assertion.Operator.ToString())).Append("</td><td>")
                    .Append(BoolText(assertion.Expected)).Append("</td><td>")
                    .Append(BoolText(assertion.Actual)).Append("</td><td>")
                    .Append(Int(assertion.EvaluatedAtMs)).Append("</td><td>")
                    .Append(Int(assertion.EvaluatedAfterScan))
                    .Append("</td><td><span class=\"badge ")
                    .Append(assertion.Passed ? "pass\">PASS" : "fail\">FAIL")
                    .AppendLine("</span></td></tr>");
            }
            sb.AppendLine("</tbody></table>");
        }

        sb.AppendLine("<h2>Final Values</h2>");
        if (normalized.FinalValues.Count == 0)
        {
            sb.AppendLine("<p class=\"empty\">None.</p>");
        }
        else
        {
            sb.AppendLine("<table><thead><tr><th>Variable</th><th>Value</th></tr></thead><tbody>");
            foreach (KeyValuePair<string, bool> entry in normalized.FinalValues)
            {
                sb.Append("<tr><td><code>").Append(Html(entry.Key)).Append("</code></td><td>")
                    .Append(BoolText(entry.Value)).AppendLine("</td></tr>");
            }
            sb.AppendLine("</tbody></table>");
        }

        if (includeTrace)
        {
            sb.AppendLine("<h2>Trace Samples</h2>");
            if (normalized.Trace.Count == 0)
            {
                sb.AppendLine("<p class=\"empty\">None.</p>");
            }
            else
            {
                sb.AppendLine("<table><thead><tr><th>Time (ms)</th><th>Scan</th><th>Values</th></tr></thead><tbody>");
                foreach (TraceSample sample in normalized.Trace)
                {
                    sb.Append("<tr><td>").Append(Int(sample.TimeMs))
                        .Append("</td><td>").Append(Int(sample.Scan))
                        .Append("</td><td><code>").Append(Html(FormatSampleValues(sample.Values)))
                        .AppendLine("</code></td></tr>");
                }
                sb.AppendLine("</tbody></table>");
            }
        }

        sb.AppendLine("</body>");
        sb.AppendLine("</html>");
        return sb.ToString();
    }

    private static NormalizedSimulation Normalize(SimulationResult source, bool includeTrace)
    {
        IReadOnlyList<EngineeringDiagnostic> diagnostics = (source.Diagnostics ?? Array.Empty<EngineeringDiagnostic>())
            .Where(d => d is not null)
            .ToArray();

        IReadOnlyList<AssertionOutcome> assertions = (source.AssertionResults ?? Array.Empty<AssertionOutcome>())
            .Where(a => a is not null)
            .ToArray();

        IReadOnlyDictionary<string, bool> finalValues = SortValues(source.FinalValues);

        IReadOnlyList<TraceSample> trace = includeTrace
            ? (source.Trace ?? Array.Empty<TraceSample>())
                .Where(s => s is not null)
                .Select(s => new TraceSample(s.TimeMs, s.Scan, SortValues(s.Values)))
                .ToArray()
            : Array.Empty<TraceSample>();

        var normalizedResult = new SimulationResult
        {
            Passed = source.Passed,
            ScenarioId = source.ScenarioId ?? string.Empty,
            ProgramId = source.ProgramId ?? string.Empty,
            ScanCount = source.ScanCount,
            CycleMs = source.CycleMs,
            HorizonMs = source.HorizonMs,
            Trace = trace,
            AssertionResults = assertions,
            FinalValues = finalValues,
            Diagnostics = diagnostics,
            ProgramHash = EmptyToNull(source.ProgramHash),
            ScenarioHash = EmptyToNull(source.ScenarioHash),
            TraceHash = EmptyToNull(source.TraceHash)
        };

        return new NormalizedSimulation(normalizedResult, diagnostics, assertions, finalValues, trace);
    }

    private static SimulationReportSummary BuildSummary(NormalizedSimulation normalized)
    {
        int assertionPassed = normalized.Assertions.Count(a => a.Passed);
        int assertionFailed = normalized.Assertions.Count - assertionPassed;
        int diagnosticErrors = normalized.Diagnostics.Count(d => d.Severity == DiagnosticSeverity.Error);
        int diagnosticWarnings = normalized.Diagnostics.Count(d => d.Severity == DiagnosticSeverity.Warning);

        return new SimulationReportSummary(
            ScenarioId: normalized.Result.ScenarioId,
            ProgramId: normalized.Result.ProgramId,
            Passed: normalized.Result.Passed,
            ScanCount: normalized.Result.ScanCount,
            CycleMs: normalized.Result.CycleMs,
            HorizonMs: normalized.Result.HorizonMs,
            AssertionTotal: normalized.Assertions.Count,
            AssertionPassed: assertionPassed,
            AssertionFailed: assertionFailed,
            DiagnosticTotal: normalized.Diagnostics.Count,
            DiagnosticErrors: diagnosticErrors,
            DiagnosticWarnings: diagnosticWarnings,
            ProgramHash: normalized.Result.ProgramHash,
            ScenarioHash: normalized.Result.ScenarioHash,
            TraceHash: normalized.Result.TraceHash);
    }

    private static IReadOnlyDictionary<string, bool> SortValues(IReadOnlyDictionary<string, bool>? values)
    {
        if (values is null || values.Count == 0)
        {
            return new Dictionary<string, bool>(0, StringComparer.OrdinalIgnoreCase);
        }

        var sorted = new Dictionary<string, bool>(values.Count, StringComparer.Ordinal);
        foreach (KeyValuePair<string, bool> pair in values
                     .Where(kv => kv.Key is not null)
                     .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                     .ThenBy(kv => kv.Key, StringComparer.Ordinal))
        {
            sorted[pair.Key] = pair.Value;
        }

        return sorted;
    }

    private static string FormatSampleValues(IReadOnlyDictionary<string, bool> values)
    {
        if (values.Count == 0)
        {
            return "(empty)";
        }

        return string.Join(", ", values.Select(kv => $"{kv.Key}={(kv.Value ? "true" : "false")}"));
    }

    private static string FormatMarkdownHash(string? hash)
        => string.IsNullOrWhiteSpace(hash) ? "_(none)_" : $"`{EscapeMarkdownInlineCode(hash)}`";

    private static string EscapeMarkdownInlineCode(string text)
        => text
            .Replace("\r", " ", StringComparison.Ordinal)
            .Replace("\n", " ", StringComparison.Ordinal)
            .Replace("`", "'", StringComparison.Ordinal)
            .Replace("|", "\\|", StringComparison.Ordinal);

    private static string EscapeMarkdownCell(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(text.Length);
        foreach (char ch in text)
        {
            switch (ch)
            {
                case '\r':
                case '\n':
                case '\t':
                    sb.Append(' ');
                    break;
                case '\\':
                    sb.Append("\\\\");
                    break;
                case '|':
                    sb.Append("\\|");
                    break;
                case '`':
                    sb.Append("\\`");
                    break;
                case '<':
                    sb.Append("&lt;");
                    break;
                case '>':
                    sb.Append("&gt;");
                    break;
                default:
                    if (!char.IsControl(ch))
                    {
                        sb.Append(ch);
                    }
                    break;
            }
        }

        return sb.ToString();
    }

    private static string Html(string? text)
        => string.IsNullOrEmpty(text) ? string.Empty : WebUtility.HtmlEncode(text);

    private static string Int(int value)
        => value.ToString(CultureInfo.InvariantCulture);

    private static string BoolText(bool value)
        => value ? "true" : "false";

    private static string? EmptyToNull(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value;

    private sealed record NormalizedSimulation(
        SimulationResult Result,
        IReadOnlyList<EngineeringDiagnostic> Diagnostics,
        IReadOnlyList<AssertionOutcome> Assertions,
        IReadOnlyDictionary<string, bool> FinalValues,
        IReadOnlyList<TraceSample> Trace);

    private sealed class BoundedStringBuilder
    {
        private readonly int _maxChars;
        private readonly StringBuilder _builder = new();

        public BoundedStringBuilder(int maxChars)
        {
            _maxChars = maxChars;
        }

        public BoundedStringBuilder Append(string value)
        {
            EnsureCapacity(value.Length);
            _builder.Append(value);
            return this;
        }

        public BoundedStringBuilder Append(char value)
        {
            EnsureCapacity(1);
            _builder.Append(value);
            return this;
        }

        public BoundedStringBuilder AppendLine()
        {
            EnsureCapacity(1);
            _builder.Append('\n');
            return this;
        }

        public BoundedStringBuilder AppendLine(string value)
        {
            EnsureCapacity(value.Length + 1);
            _builder.Append(value).Append('\n');
            return this;
        }

        public override string ToString() => _builder.ToString();

        private void EnsureCapacity(int delta)
        {
            long projected = (long)_builder.Length + delta;
            if (projected > _maxChars)
            {
                int observed = projected > int.MaxValue ? int.MaxValue : (int)projected;
                throw new OutputBudgetExceededException(observed);
            }
        }
    }

    private sealed class OutputBudgetExceededException : Exception
    {
        public OutputBudgetExceededException(int observedChars)
        {
            ObservedChars = observedChars;
        }

        public int ObservedChars { get; }
    }
}
