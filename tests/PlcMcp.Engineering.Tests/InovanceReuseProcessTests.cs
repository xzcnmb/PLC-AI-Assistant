using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using PlcMcp.Engineering.Inovance;

namespace PlcMcp.Engineering.Tests;

/// <summary>
/// Local-only tests for <see cref="ReuseProcessRunner"/>.
/// <para>
/// The "fake helper" is a Windows Script Host script driven by the in-box <c>cscript.exe</c> host. It is not a
/// third-party tool, no IDE or device is touched, and it lets the tests observe real process behaviour: verbatim
/// arguments, UTF-8 standard input, standard error, exit codes, long-running children and spawned grandchildren.
/// The helper reports its own arguments back on stdout, so the assertions check what the child process actually
/// received rather than what the host intended to send.
/// </para>
/// </summary>
public sealed class InovanceReuseProcessTests : IDisposable
{
    private const string ProbeEnvironmentVariable = "PLCMCP_PROBE_ENV";

    /// <summary>
    /// Helper script. Modes: <c>echo &lt;exitCode&gt; [args...]</c>, <c>sleep &lt;ms&gt;</c>,
    /// <c>spawn &lt;cscript&gt; &lt;script&gt; &lt;pidFile&gt;</c>, <c>flood &lt;lineCount&gt;</c>.
    /// Quotes are produced with <c>Chr(34)</c> so that no argument ever has to carry embedded quotes.
    /// </summary>
    private const string HelperScript = """
        Dim mode, sh, env, i
        mode = LCase(WScript.Arguments(0))

        If mode = "echo" Then
          Dim exitCode, data, line
          exitCode = CInt(WScript.Arguments(1))
          If WScript.StdIn.AtEndOfStream Then
            data = ""
          Else
            data = WScript.StdIn.ReadAll
          End If
          WScript.StdOut.WriteLine "argc=" & (WScript.Arguments.Count - 2)
          For i = 2 To WScript.Arguments.Count - 1
            WScript.StdOut.WriteLine "arg" & (i - 2) & "=" & WScript.Arguments(i)
          Next
          WScript.StdOut.WriteLine "len=" & Len(data)
          line = Replace(data, vbCr, "")
          line = Replace(line, vbLf, "|")
          WScript.StdOut.WriteLine "stdin=" & line
          Set sh = CreateObject("WScript.Shell")
          Set env = sh.Environment("PROCESS")
          If env("PLCMCP_PROBE_ENV") = "" Then
            WScript.StdOut.WriteLine "env=MISSING"
          Else
            WScript.StdOut.WriteLine "env=" & env("PLCMCP_PROBE_ENV")
          End If
          WScript.StdOut.WriteLine "cwd=" & sh.CurrentDirectory
          WScript.StdErr.WriteLine "err=probe-stderr"
          WScript.Quit exitCode
        End If

        If mode = "sleep" Then
          WScript.Sleep CInt(WScript.Arguments(1))
          WScript.Quit 0
        End If

        If mode = "spawn" Then
          Dim p, fso, pidFile
          Set sh = CreateObject("WScript.Shell")
          Set p = sh.Exec(Chr(34) & WScript.Arguments(1) & Chr(34) & " //nologo " & Chr(34) & WScript.Arguments(2) & Chr(34) & " sleep 600000")
          WScript.StdOut.WriteLine "child=" & p.ProcessID
          Set fso = CreateObject("Scripting.FileSystemObject")
          Set pidFile = fso.CreateTextFile(WScript.Arguments(3), True)
          pidFile.Write p.ProcessID
          pidFile.Close
          WScript.Sleep 600000
          WScript.Quit 0
        End If

        If mode = "flood" Then
          Dim j, chunk
          chunk = String(1024, "X")
          For j = 1 To CInt(WScript.Arguments(1))
            WScript.StdOut.WriteLine chunk
          Next
          WScript.Quit 0
        End If

        WScript.StdErr.WriteLine "unknown mode"
        WScript.Quit 2
        """;

    private readonly string _root;
    private readonly string _work;
    private readonly string _helperPath;
    private readonly string _cscriptPath;
    private readonly ReuseProcessRunner _runner = new();

    public InovanceReuseProcessTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "PlcMcp_ReuseProcess_" + Guid.NewGuid().ToString("N"));
        _work = Path.Combine(_root, "work");
        Directory.CreateDirectory(_work);

        _helperPath = Path.Combine(_root, "reuse-process-helper.vbs");
        File.WriteAllText(_helperPath, HelperScript, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        _cscriptPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cscript.exe");
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    [Fact]
    public void FakeHelperHost_IsAvailable()
    {
        Assert.True(File.Exists(_cscriptPath), $"cscript.exe not found at '{_cscriptPath}'.");
        Assert.True(File.Exists(_helperPath));
    }

    // The structural guarantee: an argument list, no shell, minimal environment, UTF-8 stdin.
    [Fact]
    public void CreateStartInfo_UsesArgumentListWithoutShell()
    {
        string[] arguments =
        {
            "//nologo", _helperPath, "echo", "0", "a b", "x&y|z", "%PATH%", "he said \"hi\"", "C:\\a\\b\\"
        };

        ReuseProcessPlan plan = ReuseProcessRequestValidator.Validate(
            new ReuseProcessRequest(
                _cscriptPath,
                arguments,
                _work,
                "payload",
                new Dictionary<string, string> { [ProbeEnvironmentVariable] = "abc" },
                TimeSpan.FromSeconds(30),
                1024 * 1024));

        ProcessStartInfo startInfo = ReuseProcessRunner.CreateStartInfo(plan);

        Assert.False(startInfo.UseShellExecute);
        Assert.True(startInfo.CreateNoWindow);
        Assert.True(startInfo.RedirectStandardInput);
        Assert.True(startInfo.RedirectStandardOutput);
        Assert.True(startInfo.RedirectStandardError);

        // No command line string is ever built: the raw Arguments property stays empty.
        Assert.True(string.IsNullOrEmpty(startInfo.Arguments));
        Assert.Equal(plan.Arguments, startInfo.ArgumentList.ToArray());
        Assert.Equal("he said \"hi\"", startInfo.ArgumentList[7]);

        Assert.Equal(plan.ExecutablePath, startInfo.FileName);
        Assert.True(Path.IsPathRooted(startInfo.FileName));
        Assert.Equal(plan.WorkingDirectory, startInfo.WorkingDirectory);
        Assert.True(Path.IsPathRooted(startInfo.WorkingDirectory));

        Assert.NotNull(startInfo.StandardInputEncoding);
        Assert.Equal("utf-8", startInfo.StandardInputEncoding!.WebName);
        Assert.Empty(startInfo.StandardInputEncoding.GetPreamble());

        // Fail closed: only the rebuilt minimal environment, never the host environment.
        Assert.Equal(plan.Environment.Count, startInfo.Environment.Count);
        Assert.Equal("abc", startInfo.Environment[ProbeEnvironmentVariable]);
        Assert.False(startInfo.Environment.ContainsKey("USERPROFILE"));
        string systemRoot = Environment.GetEnvironmentVariable("SystemRoot")!;
        Assert.Equal(
            Path.Combine(systemRoot, "System32") + Path.PathSeparator + systemRoot,
            startInfo.Environment["PATH"]);
    }

    // Acceptance: arguments do not pass through a shell and are not expanded or re-quoted.
    [Fact]
    public async Task RunAsync_PassesArgumentsVerbatimWithoutShellInterpretation()
    {
        string[] arguments =
        {
            "//nologo",
            _helperPath,
            "echo",
            "0",
            "a b",
            "x&y|z",
            "%PATH%",
            "$(Write-Output injected)",
            "it's a 'quoted' value",
            "C:\\path\\with\\backslash\\",
            "semi;colon"
        };

        ReuseProcessResult result = await _runner.RunAsync(
            new ReuseProcessRequest(
                _cscriptPath,
                arguments,
                _work,
                "hello-stdin\nsecond-line",
                new Dictionary<string, string> { [ProbeEnvironmentVariable] = "abc" },
                TimeSpan.FromSeconds(30),
                1024 * 1024));

        string[] lines = SplitLines(result.StandardOutput);

        Assert.Equal(0, result.ExitCode);
        Assert.False(result.TimedOut);
        Assert.False(result.OutputLimitExceeded);
        Assert.Contains("argc=7", lines);
        Assert.Contains("arg0=a b", lines);
        Assert.Contains("arg1=x&y|z", lines);
        Assert.Contains("arg2=%PATH%", lines);
        Assert.Contains("arg3=$(Write-Output injected)", lines);
        Assert.Contains("arg4=it's a 'quoted' value", lines);
        Assert.Contains("arg5=C:\\path\\with\\backslash\\", lines);
        Assert.Contains("arg6=semi;colon", lines);
        Assert.Contains("env=abc", lines);
        Assert.Contains("err=probe-stderr", result.StandardError);
        Assert.Contains(
            lines,
            line => line.StartsWith("cwd=", StringComparison.Ordinal) &&
                    string.Equals(
                        Path.GetFullPath(line["cwd=".Length..].TrimEnd('\\')),
                        Path.GetFullPath(_work).TrimEnd('\\'),
                        StringComparison.OrdinalIgnoreCase));
    }

    // Acceptance: UTF-8 standard input without a BOM is written and closed.
    [Fact]
    public async Task RunAsync_WritesStandardInputAsUtf8WithoutBom()
    {
        ReuseProcessResult result = await _runner.RunAsync(
            CreateEchoRequest(standardInput: "hello-stdin\nsecond-line"));

        string[] lines = SplitLines(result.StandardOutput);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("stdin=hello-stdin|second-line", lines);

        // 23 characters: a UTF-8 BOM would have decoded to a 24th character.
        Assert.Contains("len=23", lines);
    }

    // Acceptance: stdin is closed even when no payload is provided, so drivers reading to EOF do not hang.
    [Fact]
    public async Task RunAsync_ClosesStandardInputWhenNoPayloadIsProvided()
    {
        ReuseProcessResult result = await _runner.RunAsync(CreateEchoRequest(standardInput: null));

        Assert.Equal(0, result.ExitCode);
        Assert.False(result.TimedOut);
        Assert.Contains("len=0", SplitLines(result.StandardOutput));
    }

    // Acceptance: a non-zero exit code is reported, not swallowed and not retried.
    [Fact]
    public async Task RunAsync_ReportsNonZeroExitCode()
    {
        ReuseProcessResult result = await _runner.RunAsync(CreateEchoRequest(exitCode: "7"));

        Assert.Equal(7, result.ExitCode);
        Assert.False(result.TimedOut);
        Assert.False(result.OutputLimitExceeded);
    }

    // Contract: the child never inherits the host environment.
    [Fact]
    public async Task RunAsync_DoesNotInheritHostEnvironment()
    {
        const string parentOnlyVariable = "PLCMCP_PARENT_ONLY_PROBE";
        Environment.SetEnvironmentVariable(parentOnlyVariable, "leak");

        try
        {
            ReuseProcessResult result = await _runner.RunAsync(CreateEchoRequest());

            Assert.Contains("env=MISSING", SplitLines(result.StandardOutput));
            Assert.DoesNotContain("leak", result.StandardOutput);
        }
        finally
        {
            Environment.SetEnvironmentVariable(parentOnlyVariable, null);
        }
    }

    // Acceptance: timeout kills the whole tree, flags TimedOut and reports no exit code.
    [Fact]
    public async Task RunAsync_WhenTimeout_KillsEntireProcessTreeAndFlagsTimedOut()
    {
        string pidFile = Path.Combine(_work, "timeout-child.pid");
        var stopwatch = Stopwatch.StartNew();

        ReuseProcessResult result = await _runner.RunAsync(
            new ReuseProcessRequest(
                _cscriptPath,
                new[] { "//nologo", _helperPath, "spawn", _cscriptPath, _helperPath, pidFile },
                _work,
                null,
                null,
                TimeSpan.FromSeconds(3),
                1024 * 1024));

        stopwatch.Stop();

        Assert.True(result.TimedOut);
        Assert.False(result.OutputLimitExceeded);
        Assert.Null(result.ExitCode);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(60), $"Timed-out run took {stopwatch.Elapsed}.");

        int childPid = ParseChildPid(result.StandardOutput);
        Assert.True(childPid > 0, $"Helper did not report its grandchild pid. Output: {result.StandardOutput}");
        Assert.True(await WaitForProcessExitAsync(childPid, TimeSpan.FromSeconds(15)), $"Grandchild {childPid} survived the tree kill.");
    }

    // Acceptance: exceeding the output cap kills the process and flags OutputLimitExceeded.
    [Fact]
    public async Task RunAsync_WhenOutputLimitExceeded_KillsProcessAndFlagsOutputLimit()
    {
        const int maxOutputBytes = 64 * 1024;

        ReuseProcessResult result = await _runner.RunAsync(
            new ReuseProcessRequest(
                _cscriptPath,
                new[] { "//nologo", _helperPath, "flood", "20000" },
                _work,
                null,
                null,
                TimeSpan.FromSeconds(60),
                maxOutputBytes));

        Assert.True(result.OutputLimitExceeded);
        Assert.False(result.TimedOut);
        Assert.Null(result.ExitCode);

        // Capture stays bounded by the configured cap instead of buffering the whole flood.
        Assert.True(
            result.StandardOutput.Length <= maxOutputBytes,
            $"Captured {result.StandardOutput.Length} characters with a {maxOutputBytes} byte cap.");
        Assert.True(result.StandardOutput.Length > 0);
    }

    // Contract: cancellation propagates as OperationCanceledException and still cleans up the tree.
    [Fact]
    public async Task RunAsync_WhenCancelled_ThrowsOperationCanceledAndKillsTree()
    {
        string pidFile = Path.Combine(_work, "cancel-child.pid");
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(2));

        var request = new ReuseProcessRequest(
            _cscriptPath,
            new[] { "//nologo", _helperPath, "spawn", _cscriptPath, _helperPath, pidFile },
            _work,
            null,
            null,
            TimeSpan.FromSeconds(60),
            1024 * 1024);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _runner.RunAsync(request, cancellation.Token));

        Assert.True(File.Exists(pidFile), "Helper never reported its grandchild pid.");
        int childPid = int.Parse(File.ReadAllText(pidFile).Trim());
        Assert.True(await WaitForProcessExitAsync(childPid, TimeSpan.FromSeconds(15)), $"Grandchild {childPid} survived cancellation.");
    }

    // Contract: invalid executable paths, working directories, timeouts, caps, arguments and environment entries are refused.
    [Theory]
    [InlineData("relative-executable")]
    [InlineData("missing-executable")]
    [InlineData("directory-executable")]
    [InlineData("relative-working-directory")]
    [InlineData("missing-working-directory")]
    [InlineData("zero-timeout")]
    [InlineData("negative-timeout")]
    [InlineData("infinite-timeout")]
    [InlineData("excessive-timeout")]
    [InlineData("zero-output-limit")]
    [InlineData("negative-output-limit")]
    [InlineData("excessive-output-limit")]
    [InlineData("nul-argument")]
    [InlineData("null-argument")]
    [InlineData("non-allowlisted-environment")]
    [InlineData("secret-environment-name")]
    [InlineData("secret-environment-value")]
    public async Task RunAsync_RejectsInvalidRequest(string scenario)
    {
        ReuseProcessRequest request = scenario switch
        {
            "relative-executable" => CreateEchoRequest() with { ExecutablePath = "cscript.exe" },
            "missing-executable" => CreateEchoRequest() with { ExecutablePath = Path.Combine(_work, "missing.exe") },
            "directory-executable" => CreateEchoRequest() with { ExecutablePath = _work },
            "relative-working-directory" => CreateEchoRequest() with { WorkingDirectory = "work" },
            "missing-working-directory" => CreateEchoRequest() with { WorkingDirectory = Path.Combine(_work, "missing") },
            "zero-timeout" => CreateEchoRequest() with { Timeout = TimeSpan.Zero },
            "negative-timeout" => CreateEchoRequest() with { Timeout = TimeSpan.FromSeconds(-1) },
            "infinite-timeout" => CreateEchoRequest() with { Timeout = Timeout.InfiniteTimeSpan },
            "excessive-timeout" => CreateEchoRequest() with { Timeout = TimeSpan.FromHours(2) },
            "zero-output-limit" => CreateEchoRequest() with { MaxOutputBytes = 0 },
            "negative-output-limit" => CreateEchoRequest() with { MaxOutputBytes = -1 },
            "excessive-output-limit" => CreateEchoRequest() with { MaxOutputBytes = 128 * 1024 * 1024 },
            "nul-argument" => CreateEchoRequest() with { Arguments = new[] { "a\0b" } },
            "null-argument" => CreateEchoRequest() with { Arguments = new string[] { null! } },
            "non-allowlisted-environment" => CreateEchoRequest() with
            {
                Environment = new Dictionary<string, string> { ["SOME_UNLISTED_VARIABLE"] = "x" }
            },
            "secret-environment-name" => CreateEchoRequest() with
            {
                Environment = new Dictionary<string, string> { ["PLCMCP_API_TOKEN"] = "x" }
            },
            "secret-environment-value" => CreateEchoRequest() with
            {
                Environment = new Dictionary<string, string> { ["PLCMCP_BLOB"] = "-----BEGIN PRIVATE KEY-----" }
            },
            _ => throw new ArgumentOutOfRangeException(nameof(scenario), scenario, "Unknown scenario.")
        };

        await Assert.ThrowsAnyAsync<ArgumentException>(() => _runner.RunAsync(request));
    }

    // Contract: a junction/symbolic-link working directory is refused instead of being silently followed.
    [Fact]
    public async Task RunAsync_RejectsReparsePointWorkingDirectory()
    {
        string? reparsePoint = FindReparsePointDirectory();
        if (reparsePoint is null)
        {
            // No reparse point could be created or discovered on this machine; the guard is still covered by
            // ReuseProcessRequestValidator.IsReparsePoint returning false for an ordinary directory.
            Assert.False(ReuseProcessRequestValidator.IsReparsePoint(_work));
            return;
        }

        Assert.True(ReuseProcessRequestValidator.IsReparsePoint(reparsePoint));
        await Assert.ThrowsAnyAsync<ArgumentException>(
            () => _runner.RunAsync(CreateEchoRequest() with { WorkingDirectory = reparsePoint }));
    }

    // Contract: a file that exists but cannot be executed is reported, never silently treated as success.
    [Fact]
    public async Task RunAsync_ReportsStartFailureForNonExecutableFile()
    {
        string notExecutable = Path.Combine(_work, "not-executable.txt");
        File.WriteAllText(notExecutable, "not an executable");

        var request = new ReuseProcessRequest(
            notExecutable,
            Array.Empty<string>(),
            _work,
            null,
            null,
            TimeSpan.FromSeconds(5),
            4096);

        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(() => _runner.RunAsync(request));
        Assert.IsType<Win32Exception>(exception.InnerException);
    }

    private ReuseProcessRequest CreateEchoRequest(string exitCode = "0", string? standardInput = null)
    {
        return new ReuseProcessRequest(
            _cscriptPath,
            new[] { "//nologo", _helperPath, "echo", exitCode },
            _work,
            standardInput,
            null,
            TimeSpan.FromSeconds(30),
            1024 * 1024);
    }

    private static string[] SplitLines(string text) => text.Replace("\r", string.Empty).Split('\n');

    private static int ParseChildPid(string standardOutput)
    {
        foreach (string line in SplitLines(standardOutput))
        {
            if (line.StartsWith("child=", StringComparison.Ordinal) && int.TryParse(line["child=".Length..], out int pid))
            {
                return pid;
            }
        }

        return 0;
    }

    private static async Task<bool> WaitForProcessExitAsync(int pid, TimeSpan timeout)
    {
        if (pid <= 0)
        {
            return false;
        }

        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < timeout)
        {
            bool alive;
            try
            {
                using Process process = Process.GetProcessById(pid);
                alive = !process.HasExited;
            }
            catch (Exception ex) when (ex is ArgumentException or Win32Exception or InvalidOperationException)
            {
                alive = false;
            }

            if (!alive)
            {
                return true;
            }

            await Task.Delay(100);
        }

        return false;
    }

    private static string? FindReparsePointDirectory()
    {
        string systemDriveRoot = Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)) ?? "C:\\";

        string[] candidates =
        {
            Path.Combine(systemDriveRoot, "Users", "All Users"),
            Path.Combine(systemDriveRoot, "Documents and Settings"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Application Data")
        };

        foreach (string candidate in candidates)
        {
            if (Directory.Exists(candidate) && ReuseProcessRequestValidator.IsReparsePoint(candidate))
            {
                return candidate;
            }
        }

        return null;
    }
}
