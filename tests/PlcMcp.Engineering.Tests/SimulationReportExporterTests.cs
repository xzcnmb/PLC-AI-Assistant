using System.Text.Json;
using System.Text.RegularExpressions;
using PlcMcp.Engineering.Domain;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Models;
using PlcMcp.Engineering.Testing.Reporting;
using PlcMcp.Engineering.Testing.Scenarios;
using PlcMcp.Engineering.Testing.Simulation;

namespace PlcMcp.Engineering.Tests;

public sealed class SimulationReportExporterTests
{
    [Fact]
    public void Export_is_deterministic_across_formats_and_key_insertion_orders()
    {
        var first = CreateRichResult(reverseDictionaryOrder: false);
        var second = CreateRichResult(reverseDictionaryOrder: true);

        foreach (SimulationReportFormat format in Enum.GetValues<SimulationReportFormat>())
        {
            var exportA = SimulationReportExporter.Export(first, format);
            var exportB = SimulationReportExporter.Export(second, format);

            Assert.True(exportA.Success);
            Assert.True(exportB.Success);
            Assert.NotNull(exportA.Content);
            Assert.Equal(exportA.Content, exportB.Content);
            Assert.Equal(exportA.Content!.Length, exportA.ActualCharCount);
        }
    }

    [Fact]
    public void Json_export_reuses_engineering_json_and_preserves_diagnostics_assertions_hashes_and_disclaimer()
    {
        var result = CreateRichResult(reverseDictionaryOrder: false);

        var exported = SimulationReportExporter.Export(result, SimulationReportFormat.Json);

        Assert.True(exported.Success);
        Assert.NotNull(exported.Content);

        var parsed = EngineeringJson.Deserialize<SimulationReportDocument>(exported.Content!);
        Assert.NotNull(parsed);
        Assert.Equal("1.0", parsed!.SchemaVersion);
        Assert.Equal("level1-simulation-report", parsed.ReportKind);
        Assert.Equal(1, parsed.SimulationLevel);
        Assert.False(parsed.IsVendorCompile);
        Assert.False(parsed.IsVendorBehaviorEquivalent);
        Assert.Contains("Level 1", parsed.Disclaimer, StringComparison.Ordinal);
        Assert.Contains("not a vendor IDE compilation", parsed.Disclaimer, StringComparison.Ordinal);

        Assert.Equal(result.ScenarioId, parsed.Summary.ScenarioId);
        Assert.Equal(result.ProgramId, parsed.Summary.ProgramId);
        Assert.False(parsed.Summary.Passed);
        Assert.Equal(2, parsed.Summary.AssertionTotal);
        Assert.Equal(1, parsed.Summary.AssertionPassed);
        Assert.Equal(1, parsed.Summary.AssertionFailed);
        Assert.Equal(2, parsed.Summary.DiagnosticTotal);
        Assert.Equal(1, parsed.Summary.DiagnosticErrors);
        Assert.Equal(1, parsed.Summary.DiagnosticWarnings);
        Assert.Equal(result.ProgramHash, parsed.Summary.ProgramHash);
        Assert.Equal(result.ScenarioHash, parsed.Summary.ScenarioHash);
        Assert.Equal(result.TraceHash, parsed.Summary.TraceHash);

        Assert.Equal(2, parsed.Result.Diagnostics.Count);
        Assert.Contains(parsed.Result.Diagnostics, d => d.Code == "E_SIM_UNSUPPORTED_NODE");
        Assert.Equal(2, parsed.Result.AssertionResults.Count);
        Assert.Contains(parsed.Result.AssertionResults, a => !a.Passed && a.Variable == "MotorRun");

        using var doc = JsonDocument.Parse(exported.Content!);
        Assert.True(doc.RootElement.TryGetProperty("summary", out _));
        Assert.True(doc.RootElement.TryGetProperty("result", out var resultNode));
        Assert.Equal("deadbeef01", resultNode.GetProperty("traceHash").GetString());
    }

    [Fact]
    public void Markdown_export_preserves_diagnostics_assertions_hashes_and_disclaimer()
    {
        var result = CreateRichResult(reverseDictionaryOrder: false);

        var exported = SimulationReportExporter.Export(result, SimulationReportFormat.Markdown);

        Assert.True(exported.Success);
        string md = exported.Content!;
        Assert.Contains("# Level 1 Simulation Report", md, StringComparison.Ordinal);
        Assert.Contains("Scope Disclaimer:", md, StringComparison.Ordinal);
        Assert.Contains("not a vendor IDE compilation", md, StringComparison.Ordinal);
        Assert.Contains("FAILED", md, StringComparison.Ordinal);
        Assert.Contains("E_SIM_UNSUPPORTED_NODE", md, StringComparison.Ordinal);
        Assert.Contains("W_SIM_NO_COILS", md, StringComparison.Ordinal);
        Assert.Contains("MotorRun", md, StringComparison.Ordinal);
        Assert.Contains("FAIL", md, StringComparison.Ordinal);
        Assert.Contains("PASS", md, StringComparison.Ordinal);
        Assert.Contains("deadbeef01", md, StringComparison.Ordinal);
        Assert.Contains("cafebabe02", md, StringComparison.Ordinal);
        Assert.Contains("feedface03", md, StringComparison.Ordinal);
    }

    [Fact]
    public void Html_export_escapes_untrusted_text_and_forbids_scripts_or_external_links()
    {
        var hostile = new SimulationResult
        {
            Passed = false,
            ScenarioId = "<script>alert('xss')</script>",
            ProgramId = "MAIN\" onclick=\"alert(1)",
            ScanCount = 1,
            CycleMs = 10,
            HorizonMs = 0,
            ProgramHash = "<img src=x onerror=alert(2)>",
            ScenarioHash = "https://evil.example/payload",
            TraceHash = "trace-hash-001",
            Diagnostics = new[]
            {
                new EngineeringDiagnostic(
                    Code: "<E_XSS>",
                    Message: "Bad <script>evil()</script> & \"quotes\" 'single'",
                    Path: "networks[<N1>].nodes[1]",
                    Severity: DiagnosticSeverity.Error)
            },
            AssertionResults = new[]
            {
                new AssertionOutcome(0, "<img src=x>", ScenarioAssertionOperator.Equals, true, 0, 1, false, false)
            },
            FinalValues = new Dictionary<string, bool>
            {
                ["<coil>"] = false
            },
            Trace = new[]
            {
                new TraceSample(0, 1, new Dictionary<string, bool> { ["<coil>"] = false })
            }
        };

        var exported = SimulationReportExporter.Export(hostile, SimulationReportFormat.Html);

        Assert.True(exported.Success);
        string html = exported.Content!;

        Assert.Contains("<!DOCTYPE html>", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<script", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("</script", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<img", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<a ", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<link", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("url(", html, StringComparison.OrdinalIgnoreCase);

        // Verify every HTML element tag in the rendered output belongs to the static whitelist (no injected tags/attributes).
        var allowedTags = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "html", "head", "meta", "title", "style", "body",
            "h1", "h2", "div", "strong", "table", "thead", "tbody", "tr", "th", "td", "code", "span", "p"
        };
        foreach (Match match in Regex.Matches(html, @"<\s*/?\s*([A-Za-z][A-Za-z0-9]*)\b([^>]*)>"))
        {
            string tag = match.Groups[1].Value;
            string attrs = match.Groups[2].Value;
            Assert.Contains(tag, allowedTags);
            Assert.DoesNotContain("href=", attrs, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("src=", attrs, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotMatch(new Regex(@"\bon[a-z]+\s*=", RegexOptions.IgnoreCase), attrs);
        }

        // Ensure hostile values were HTML-encoded and retained in the report rather than dropped.
        Assert.Contains("&lt;script&gt;alert(&#39;xss&#39;)&lt;/script&gt;", html, StringComparison.Ordinal);
        Assert.Contains("MAIN&quot; onclick=&quot;alert(1)", html, StringComparison.Ordinal);
        Assert.Contains("&lt;img src=x onerror=alert(2)&gt;", html, StringComparison.Ordinal);
        Assert.Contains("&lt;E_XSS&gt;", html, StringComparison.Ordinal);
        Assert.Contains("&lt;img src=x&gt;", html, StringComparison.Ordinal);
        Assert.Contains("&lt;coil&gt;", html, StringComparison.Ordinal);
        Assert.Contains("https://evil.example/payload", html, StringComparison.Ordinal);
        Assert.Contains("trace-hash-001", html, StringComparison.Ordinal);
        Assert.Contains("not a vendor IDE compilation", html, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(SimulationReportFormat.Json)]
    [InlineData(SimulationReportFormat.Markdown)]
    [InlineData(SimulationReportFormat.Html)]
    public void Output_budget_overflow_fails_explicitly_without_truncating(SimulationReportFormat format)
    {
        var result = CreateRichResult(reverseDictionaryOrder: false);
        var tinyBudget = new SimulationReportExportOptions(MaxOutputChars: 120);

        var exported = SimulationReportExporter.Export(result, format, tinyBudget);

        Assert.False(exported.Success);
        Assert.Null(exported.Content);
        Assert.Equal(SimulationReportExporter.ErrorCodeOutputBudget, exported.ErrorCode);
        Assert.Equal(120, exported.MaxOutputChars);
        Assert.True(exported.ActualCharCount > 120);
        Assert.Contains("without truncation", exported.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void IncludeTrace_false_omits_trace_samples_while_preserving_trace_hash()
    {
        var result = CreateRichResult(reverseDictionaryOrder: false);
        var options = new SimulationReportExportOptions(IncludeTrace: false);

        var md = SimulationReportExporter.Export(result, SimulationReportFormat.Markdown, options);
        var html = SimulationReportExporter.Export(result, SimulationReportFormat.Html, options);
        var json = SimulationReportExporter.Export(result, SimulationReportFormat.Json, options);

        Assert.True(md.Success);
        Assert.True(html.Success);
        Assert.True(json.Success);

        Assert.DoesNotContain("## Trace Samples", md.Content!, StringComparison.Ordinal);
        Assert.Contains("deadbeef01", md.Content!, StringComparison.Ordinal);
        Assert.DoesNotContain("<h2>Trace Samples</h2>", html.Content!, StringComparison.Ordinal);
        Assert.Contains("deadbeef01", html.Content!, StringComparison.Ordinal);

        var parsed = EngineeringJson.Deserialize<SimulationReportDocument>(json.Content!)!;
        Assert.Empty(parsed.Result.Trace);
        Assert.Equal("deadbeef01", parsed.Summary.TraceHash);
    }

    [Fact]
    public void Live_simulator_failure_and_pass_results_export_cleanly_in_all_formats()
    {
        var program = new LadderProgram
        {
            ProgramId = "CONVEYOR",
            Networks = new[]
            {
                new LadderNetwork
                {
                    Id = "N1",
                    Nodes = new[]
                    {
                        new LadderNode { Id = "rail", Kind = LadderElementKind.PowerRailLeft },
                        new LadderNode { Id = "start", Kind = LadderElementKind.NormallyOpenContact, Variable = "Start" },
                        new LadderNode { Id = "coil", Kind = LadderElementKind.OutputCoil, Variable = "Run" }
                    },
                    Connections = new[]
                    {
                        new LadderConnection("c1", "rail", "out", "start", "in"),
                        new LadderConnection("c2", "start", "out", "coil", "in")
                    }
                }
            }
        };

        var scenario = new VerificationScenario
        {
            ScenarioId = "sim-check-001",
            CycleMs = 10,
            DurationMs = 20,
            InitialValues = new Dictionary<string, bool> { ["Start"] = true },
            Assertions = new[]
            {
                new ScenarioAssertion { AtMs = 20, Variable = "Run", Expected = false }
            }
        };

        var simResult = LadderSimulator.Run(program, scenario);
        Assert.False(simResult.Passed);

        foreach (SimulationReportFormat format in Enum.GetValues<SimulationReportFormat>())
        {
            var exported = SimulationReportExporter.Export(simResult, format);
            Assert.True(exported.Success);
            Assert.Contains(simResult.TraceHash!, exported.Content!, StringComparison.Ordinal);
            Assert.Contains("Run", exported.Content!, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Null_result_or_invalid_options_fail_explicitly()
    {
        Assert.Throws<ArgumentNullException>(() =>
            SimulationReportExporter.Export(null!, SimulationReportFormat.Json));

        var result = CreateRichResult(reverseDictionaryOrder: false);

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            SimulationReportExporter.Export(result, (SimulationReportFormat)999));

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            SimulationReportExporter.Export(result, SimulationReportFormat.Markdown, new SimulationReportExportOptions(MaxOutputChars: 0)));

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            SimulationReportExporter.Export(result, SimulationReportFormat.Html, new SimulationReportExportOptions(MaxOutputChars: SimulationReportExportOptions.MaxOutputCharsCeiling + 1)));
    }

    private static SimulationResult CreateRichResult(bool reverseDictionaryOrder)
    {
        Dictionary<string, bool> finalValues = reverseDictionaryOrder
            ? new Dictionary<string, bool> { ["MotorRun"] = false, ["Alarm"] = true }
            : new Dictionary<string, bool> { ["Alarm"] = true, ["MotorRun"] = false };

        Dictionary<string, bool> sample0 = reverseDictionaryOrder
            ? new Dictionary<string, bool> { ["MotorRun"] = false, ["Alarm"] = false }
            : new Dictionary<string, bool> { ["Alarm"] = false, ["MotorRun"] = false };

        Dictionary<string, bool> sample1 = reverseDictionaryOrder
            ? new Dictionary<string, bool> { ["MotorRun"] = false, ["Alarm"] = true }
            : new Dictionary<string, bool> { ["Alarm"] = true, ["MotorRun"] = false };

        return new SimulationResult
        {
            Passed = false,
            ScenarioId = "conveyor-001",
            ProgramId = "MAIN",
            ScanCount = 2,
            CycleMs = 10,
            HorizonMs = 10,
            ProgramHash = "cafebabe02",
            ScenarioHash = "feedface03",
            TraceHash = "deadbeef01",
            Diagnostics = new[]
            {
                new EngineeringDiagnostic("W_SIM_NO_COILS", "Network drives no coil.", "networks[N2]", DiagnosticSeverity.Warning),
                new EngineeringDiagnostic("E_SIM_UNSUPPORTED_NODE", "Node 'T1' uses TimerOn.", "networks[N1].nodes[T1]", DiagnosticSeverity.Error)
            },
            AssertionResults = new[]
            {
                new AssertionOutcome(0, "Alarm", ScenarioAssertionOperator.Equals, true, 0, 1, true, true),
                new AssertionOutcome(10, "MotorRun", ScenarioAssertionOperator.Equals, true, 10, 2, false, false)
            },
            FinalValues = finalValues,
            Trace = new[]
            {
                new TraceSample(0, 1, sample0),
                new TraceSample(10, 2, sample1)
            }
        };
    }
}
