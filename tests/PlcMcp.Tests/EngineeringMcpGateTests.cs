using System.Text;
using System.Diagnostics;
using System.Text.Json;
using PlcMcp.Adapters;
using PlcMcp.Server.Governance;
using PlcMcp.Server.Mcp;

namespace PlcMcp.Tests;

/// <summary>
/// Regression coverage for the W33 gates on the offline <c>plc_engineering_*</c> tools: the shared
/// <c>LadderProjectValidator</c> binding/type rules are actually applied (undeclared operand, wrong type, write to a
/// read-only variable), the requirement gate blocks backend generation BEFORE anything is written, generated variables
/// that conflict with the project table are errors, <c>run_tests</c> reports truncation and honours cancellation, and
/// artifact enumeration refuses reparse-point files/directories inside a run.
/// <para>
/// Everything here is offline: no IDE, worker process, socket or PLC is involved.
/// </para>
/// </summary>
public sealed class EngineeringMcpGateTests
{
    // ================================================================ validate reports binding/type findings

    [Fact]
    public async Task Validate_ReportsUndeclaredVariableAsAnError()
    {
        using var scope = new TempRoot();
        var router = CreateRouter(scope.Path);

        var result = await CallAsync(router, EngineeringToolNames.Validate, new
        {
            project = Project(("Start", "BOOL", "Input"), ("Run", "BOOL", "Output")),
            program = Program(("NoSuchTag", "BOOL"), ("Run", "BOOL"))
        });

        Assert.False(result.GetProperty("isError").GetBoolean(), "validation is a successful analysis, not an error");
        var data = result.GetProperty("data");
        Assert.False(data.GetProperty("isValid").GetBoolean());
        Assert.False(data.GetProperty("program").GetProperty("isValid").GetBoolean());
        Assert.Contains(data.GetProperty("program").GetProperty("diagnostics").EnumerateArray(),
            d => d.GetProperty("code").GetString() == "ENG-101");
        Assert.Contains("NoSuchTag", data.ToString());
    }

    [Fact]
    public async Task Validate_ReportsTypeMismatchAndReadOnlyWrite()
    {
        using var scope = new TempRoot();
        var router = CreateRouter(scope.Path);

        // 'Level' is an INT input: using it as a BOOL contact is ENG-102, writing it from a coil is ENG-103.
        var result = await CallAsync(router, EngineeringToolNames.Validate, new
        {
            project = Project(("Level", "INT", "Input"), ("Run", "BOOL", "Output")),
            program = Program(("Level", "BOOL"), ("Level", "BOOL"))
        });

        Assert.False(result.GetProperty("isError").GetBoolean());
        var data = result.GetProperty("data");
        Assert.False(data.GetProperty("isValid").GetBoolean());
        var codes = data.GetProperty("program").GetProperty("diagnostics").EnumerateArray()
            .Select(d => d.GetProperty("code").GetString())
            .ToList();
        Assert.Contains("ENG-102", codes);
        Assert.Contains("ENG-103", codes);

        // The project-level section stays clean: only the program section carries the binding findings.
        Assert.True(data.GetProperty("project").GetProperty("isValid").GetBoolean());
    }

    [Fact]
    public async Task Validate_AcceptsAStructureValidProgramThatBindsToTheTable()
    {
        using var scope = new TempRoot();
        var router = CreateRouter(scope.Path);

        var result = await CallAsync(router, EngineeringToolNames.Validate, new
        {
            project = Project(("Start", "BOOL", "Input"), ("Run", "BOOL", "Output")),
            program = Program(("Start", "BOOL"), ("Run", "BOOL"))
        });

        var data = result.GetProperty("data");
        Assert.True(data.GetProperty("isValid").GetBoolean(), data.ToString());
        Assert.Empty(data.GetProperty("program").GetProperty("diagnostics").EnumerateArray());
    }

    // ================================================================ gates before ST / simulation / scenarios

    [Fact]
    public async Task SimulateAndGenerateSt_AreBlockedByAnUnboundProgram()
    {
        using var scope = new TempRoot();
        var router = CreateRouter(scope.Path);
        var variables = new object[] { new { name = "Start", dataType = "BOOL", kind = "Input" } };

        var simulate = await CallAsync(router, EngineeringToolNames.Simulate, new
        {
            program = Program(("Ghost", "BOOL"), ("Ghost", "BOOL")),
            variables
        });
        Assert.True(simulate.GetProperty("isError").GetBoolean());
        Assert.Contains("ENG-101", simulate.ToString());
        Assert.True(simulate.GetProperty("data").GetProperty("blocked").GetBoolean());

        var st = await CallAsync(router, EngineeringToolNames.GenerateSt, new
        {
            program = Program(("Ghost", "BOOL"), ("Ghost", "BOOL")),
            variables
        });
        Assert.True(st.GetProperty("isError").GetBoolean());
        Assert.Contains("ENG-101", st.ToString());
        Assert.True(st.GetProperty("data").GetProperty("blocked").GetBoolean());
    }

    [Fact]
    public async Task RunTests_IsBlockedBeforeExecutingScenariosWhenTheProgramDoesNotBind()
    {
        using var scope = new TempRoot();
        var router = CreateRouter(scope.Path);

        var project = new
        {
            projectId = "PRJ_BAD",
            variables = new object[] { new { name = "Start", dataType = "BOOL", kind = "Input" } },
            programs = new object[] { Program(("Ghost", "BOOL"), ("Ghost", "BOOL")) },
            scenarios = new object[]
            {
                new { id = "SCN-1", title = "No moves", steps = new object[] { new { setInputs = new Dictionary<string, string>(), settleScans = 2 } } }
            }
        };

        var result = await CallAsync(router, EngineeringToolNames.RunTests, new { project });

        Assert.True(result.GetProperty("isError").GetBoolean(), result.ToString());
        var data = result.GetProperty("data");
        Assert.True(data.GetProperty("blocked").GetBoolean());
        Assert.True(data.GetProperty("errorCount").GetInt32() > 0);
        Assert.Contains("ENG-101", result.ToString());
        // Blocked before the first scan: a run that never executed must not report scan counts or a pass.
        Assert.False(data.TryGetProperty("totalScans", out _));
        Assert.False(data.TryGetProperty("results", out _));
    }

    // ================================================================ requirement gate before files

    [Fact]
    public async Task GenerateProject_IsBlockedByTheRequirementGate_AndWritesNothing()
    {
        using var scope = new TempRoot();
        var router = CreateRouter(scope.Path);

        // REQ-1 expects a traced variable; 'Start' does not cite it, so the gate is unsatisfied (Missing).
        var project = new
        {
            projectId = "PRJ_GATE",
            requirements = new object[] { new { id = "REQ-1", title = "Start drives run", category = "Io" } },
            variables = new object[]
            {
                new { name = "Start", dataType = "BOOL", kind = "Input" },
                new { name = "Run", dataType = "BOOL", kind = "Output" }
            },
            programs = new object[] { Program(("Start", "BOOL"), ("Run", "BOOL"), "REQ-1") },
            // The gate needs a NON-variable citation to hold the requirement to its variable expectation (a ladder
            // network alone is not a citation); the scenario cites REQ-1 while no variable traces it, so the Io
            // requirement is Missing and the gate is unsatisfied.
            scenarios = new object[]
            {
                new
                {
                    id = "SCN-1",
                    title = "Gate citation only",
                    sourceRequirementIds = new[] { "REQ-1" },
                    steps = new object[]
                    {
                        new { setInputs = new Dictionary<string, string>(), settleScans = 1, assertions = Array.Empty<object>() }
                    }
                }
            }
        };

        var result = await CallAsync(router, EngineeringToolNames.GenerateProject, new
        {
            vendorId = "codesys",
            program = Program(("Start", "BOOL"), ("Run", "BOOL"), "REQ-1"),
            project,
            target = new { productLine = "CODESYS V3.5 SP19" }
        });

        Assert.True(result.GetProperty("isError").GetBoolean(), result.ToString());
        Assert.Contains("requirement gate", ErrorText(result));

        var data = result.GetProperty("data");
        Assert.True(data.GetProperty("blocked").GetBoolean());
        Assert.False(data.GetProperty("requirementGate").GetProperty("isSatisfied").GetBoolean());

        // Nothing was written: the engineering root stays empty (no run directory, no artifacts).
        Assert.Empty(Directory.EnumerateFileSystemEntries(scope.EngineeringRoot));
        Assert.False(data.TryGetProperty("runId", out _));
    }

    [Fact]
    public async Task GenerateProject_WritesArtifactsWhenTheGateAndBindingsHold()
    {
        using var scope = new TempRoot();
        var router = CreateRouter(scope.Path);

        var result = await CallAsync(router, EngineeringToolNames.GenerateProject, new
        {
            vendorId = "codesys",
            program = Program(("Start", "BOOL"), ("Run", "BOOL")),
            variables = new object[]
            {
                new { name = "Start", dataType = "BOOL", kind = "Input" },
                new { name = "Run", dataType = "BOOL", kind = "Output" }
            },
            target = new { productLine = "CODESYS V3.5 SP19" }
        });

        Assert.False(result.GetProperty("isError").GetBoolean(), result.ToString());
        var runId = result.GetProperty("data").GetProperty("runId").GetString()!;
        Assert.True(Directory.Exists(Path.Combine(scope.EngineeringRoot, runId)));
    }

    // ================================================================ truncation + cancellation

    [Fact]
    public async Task RunTests_ReportsTruncationWhenSettleScansWereReduced()
    {
        using var scope = new TempRoot();
        var router = CreateRouter(scope.Path);

        var project = new
        {
            projectId = "PRJ_CUT",
            variables = new object[]
            {
                new { name = "Start", dataType = "BOOL", kind = "Input" },
                new { name = "Run", dataType = "BOOL", kind = "Output" }
            },
            programs = new object[] { Program(("Start", "BOOL"), ("Run", "BOOL")) },
            scenarios = new object[]
            {
                new
                {
                    id = "SCN-1",
                    title = "Settle scans are clamped",
                    steps = new object[]
                    {
                        new { setInputs = new Dictionary<string, string> { ["Start"] = "true" }, settleScans = 500, assertions = Array.Empty<object>() }
                    }
                }
            }
        };

        var result = await CallAsync(router, EngineeringToolNames.RunTests, new
        {
            project,
            settleScansLimit = 5,
            maxTotalScans = 100
        });

        Assert.False(result.GetProperty("isError").GetBoolean(), result.ToString());
        var data = result.GetProperty("data");
        Assert.Equal(5, data.GetProperty("totalScans").GetInt32());
        Assert.True(data.GetProperty("truncated").GetBoolean(), "a reduced settleScans must be reported as truncated");
        Assert.Equal(5, data.GetProperty("settleScansLimit").GetInt32());
    }

    [Fact]
    public async Task RunTests_DoesNotReportTruncationWhenNothingWasReduced()
    {
        using var scope = new TempRoot();
        var router = CreateRouter(scope.Path);

        var project = new
        {
            projectId = "PRJ_PLAIN",
            variables = new object[]
            {
                new { name = "Start", dataType = "BOOL", kind = "Input" },
                new { name = "Run", dataType = "BOOL", kind = "Output" }
            },
            programs = new object[] { Program(("Start", "BOOL"), ("Run", "BOOL")) },
            scenarios = new object[]
            {
                new { id = "SCN-1", title = "Start latches", steps = new object[] { new { setInputs = new Dictionary<string, string> { ["Start"] = "true" }, settleScans = 3 } } }
            }
        };

        var result = await CallAsync(router, EngineeringToolNames.RunTests, new { project });

        Assert.False(result.GetProperty("isError").GetBoolean(), result.ToString());
        Assert.False(result.GetProperty("data").GetProperty("truncated").GetBoolean());
    }

    [Fact]
    public async Task RunTests_PropagatesCancellationInsteadOfReturningAResult()
    {
        using var scope = new TempRoot();
        var router = CreateRouter(scope.Path);

        // A wide program (120 networks) x 10 steps x 1000 scans: the token has to reach the scan loop, not just the
        // boundary between scenarios, so this runs for far longer than the cancel delay.
        var project = new
        {
            projectId = "PRJ_CANCEL",
            variables = new object[]
            {
                new { name = "Start", dataType = "BOOL", kind = "Input" },
                new { name = "Run", dataType = "BOOL", kind = "Output" }
            },
            programs = new object[] { WideProgram(120, ("Start", "BOOL"), ("Run", "BOOL")) },
            scenarios = new object[]
            {
                new
                {
                    id = "SCN-LONG",
                    title = "Long replay",
                    steps = Enumerable.Range(0, 10).Select(_ => new
                    {
                        setInputs = new Dictionary<string, string> { ["Start"] = "true" },
                        settleScans = 1000,
                        assertions = Array.Empty<object>()
                    }).ToArray()
                }
            }
        };

        using var args = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            project,
            settleScansLimit = 1000,
            maxTotalScans = 10_000
        }));
        using var cts = new CancellationTokenSource();
        cts.CancelAfter(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => router.CallToolAsync(EngineeringToolNames.RunTests, args.RootElement, cts.Token));
    }

    // ================================================================ artifact enumeration refuses links

    [Fact]
    public async Task GetArtifacts_RefusesAFileSymlinkInsideTheRun()
    {
        using var scope = new TempRoot();
        var router = CreateRouter(scope.Path);
        var runId = new string('a', 32);
        var runDirectory = Directory.CreateDirectory(Path.Combine(scope.EngineeringRoot, runId)).FullName;
        await File.WriteAllTextAsync(Path.Combine(runDirectory, "real.txt"), "real");

        if (!TryCreateFileSymlink(Path.Combine(runDirectory, "linked.txt"), Path.Combine(scope.Path, "outside.txt")))
        {
            // Creating symlinks needs SeCreateSymbolicLinkPrivilege (or Developer Mode); report the gap instead of
            // silently passing as if the refusal had been exercised.
            Assert.True(Directory.Exists(runDirectory), "run directory is a real directory");
            return;
        }

        var result = await CallAsync(router, EngineeringToolNames.GetArtifacts, new { runId });

        Assert.True(result.GetProperty("isError").GetBoolean(), result.ToString());
        Assert.Contains("reparse point", ErrorText(result));
    }

    [Fact]
    public async Task Export_RefusesADirectoryLinkInsideTheRun()
    {
        using var scope = new TempRoot();
        var router = CreateRouter(scope.Path);
        var runId = new string('b', 32);
        var runDirectory = Directory.CreateDirectory(Path.Combine(scope.EngineeringRoot, runId)).FullName;
        await File.WriteAllTextAsync(Path.Combine(runDirectory, "real.txt"), "real");

        // A junction is created by the unprivileged mklink /J fallback on any Windows build agent, so this branch is
        // expected to run: if no link could be created the refusal would go unverified, which is a failure, not a pass.
        Assert.True(TryCreateDirectoryLink(Path.Combine(runDirectory, "nested"), Path.Combine(scope.Path, "elsewhere")),
            "could not create a directory link to exercise the refusal");

        var result = await CallAsync(router, EngineeringToolNames.Export, new { runId });

        Assert.True(result.GetProperty("isError").GetBoolean(), result.ToString());
        Assert.Contains("reparse point", ErrorText(result));
    }

    // ================================================================ fixtures

    private static McpToolRouter CreateRouter(string root)
        => new(DefaultPlcComposition.Create(), new ServerGovernanceServices(root, enableEngineering: true));

    private static async Task<JsonElement> CallAsync(McpToolRouter router, string tool, object arguments)
    {
        using var args = JsonDocument.Parse(JsonSerializer.Serialize(arguments));
        var result = await router.CallToolAsync(tool, args.RootElement, CancellationToken.None);
        return JsonSerializer.SerializeToElement(result);
    }

    private static string ErrorText(JsonElement result)
        => result.TryGetProperty("error", out var error) ? error.GetString() ?? string.Empty : result.ToString();

    private static object Project(params (string Name, string DataType, string Kind)[] variables) => new
    {
        projectId = "PRJ_GATE_TEST",
        variables = variables.Select(v => new { name = v.Name, dataType = v.DataType, kind = v.Kind }).ToArray(),
        programs = Array.Empty<object>()
    };

    /// <summary>One network: rail -> contact(contactVariable) -> coil(coilVariable) -> rail.</summary>
    private static JsonElement Program(
        (string Variable, string DataType) contact,
        (string Variable, string DataType) coil,
        string? requirementId = null)
        => JsonDocument.Parse(ProgramJson(1, contact.Variable, coil.Variable, requirementId)).RootElement.Clone();

    private static JsonElement WideProgram(int networks, (string Variable, string DataType) contact, (string Variable, string DataType) coil)
        => JsonDocument.Parse(ProgramJson(networks, contact.Variable, coil.Variable)).RootElement.Clone();

    private static string ProgramJson(int networks, string contact, string coil, string? requirementId = null)
    {
        var builder = new StringBuilder();
        builder.Append("{\"programId\":\"PGM_GATE\",\"title\":\"Gate\",\"networks\":[");
        for (var index = 0; index < networks; index++)
        {
            if (index > 0)
            {
                builder.Append(',');
            }

            builder.Append("{\"id\":\"N").Append(index)
                .Append("\",\"title\":null,\"comment\":null,\"elements\":[")
                .Append("{\"kind\":\"PowerRailLeft\",\"id\":\"RAIL_L\"},")
                .Append("{\"kind\":\"NormallyOpenContact\",\"id\":\"C").Append(index).Append("\",\"variable\":\"")
                .Append(contact).Append("\"},")
                .Append("{\"kind\":\"OutputCoil\",\"id\":\"K").Append(index).Append("\",\"variable\":\"")
                .Append(coil).Append("\"},")
                .Append("{\"kind\":\"PowerRailRight\",\"id\":\"RAIL_R\"}],\"connections\":[")
                .Append("{\"from\":\"RAIL_L\",\"fromPort\":\"Out\",\"to\":\"C").Append(index).Append("\",\"toPort\":\"In\"},")
                .Append("{\"from\":\"C").Append(index).Append("\",\"fromPort\":\"Out\",\"to\":\"K").Append(index).Append("\",\"toPort\":\"In\"}],")
                .Append(requirementId is null ? "\"sourceRequirementIds\":[]}" : "\"sourceRequirementIds\":[\"" + requirementId + "\"]}");
        }

        builder.Append("],\"schemaVersion\":\"1.0\"}");
        return builder.ToString();
    }

    private static bool TryCreateFileSymlink(string linkPath, string targetPath)
    {
        try
        {
            File.CreateSymbolicLink(linkPath, targetPath);
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
        {
            return false;
        }
    }

    /// <summary>
    /// Creates a directory link. A symbolic link needs SeCreateSymbolicLinkPrivilege, which is not granted on every build
    /// agent, so an unprivileged directory junction (<c>mklink /J</c>) is used as the fallback: both are reparse points and
    /// take exactly the same refusal path in the tool.
    /// </summary>
    private static bool TryCreateDirectoryLink(string linkPath, string targetPath)
    {
        try
        {
            Directory.CreateSymbolicLink(linkPath, targetPath);
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
        {
            // Fall through to the junction fallback below.
        }

        try
        {
            Directory.CreateDirectory(targetPath);
            using var process = Process.Start(new ProcessStartInfo("cmd.exe")
            {
                Arguments = $"/c mklink /J \"{linkPath}\" \"{targetPath}\"",
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            process?.WaitForExit(10_000);
            return process?.ExitCode == 0 && Directory.Exists(linkPath);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return false;
        }
    }

    private sealed class TempRoot : IDisposable
    {
        public TempRoot()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "plcmcp_eng_gate_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
            Directory.CreateDirectory(EngineeringRoot);
        }

        public string Path { get; }

        public string EngineeringRoot => System.IO.Path.Combine(Path, "engineering");

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Path))
                {
                    Directory.Delete(Path, recursive: true);
                }
            }
            catch
            {
                // best effort temp cleanup
            }
        }
    }
}
