using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace PlcMcp.Engineering.Inovance;

/// <summary>
/// The single controlled external-process runner shared by the reuse backends.
/// <para>
/// Guarantees, in the spirit of the existing <c>ExternalWorkerSecurityPolicy</c>/<c>ExternalWorkerClient</c> layer
/// but for one-shot offline drivers:
/// </para>
/// <list type="bullet">
/// <item>Only an absolute, existing executable file is launched; the working directory must be an absolute existing
/// directory that is not a reparse point (<see cref="ReuseProcessRequestValidator"/>).</item>
/// <item>No shell: <see cref="ProcessStartInfo.UseShellExecute"/> is always <see langword="false"/> and arguments are
/// passed through <see cref="ProcessStartInfo.ArgumentList"/>, so no quoting, expansion or metacharacter
/// interpretation happens in the host.</item>
/// <item>The child environment never inherits the host environment; see <see cref="ReuseProcessEnvironment"/>.</item>
/// <item>Standard input is optional UTF-8 without BOM and is always closed, so drivers see a clean EOF.</item>
/// <item>stdout and stderr are drained asynchronously and capped by a combined hard byte limit. Exceeding it kills the
/// whole process tree and sets <see cref="ReuseProcessResult.OutputLimitExceeded"/>.</item>
/// <item>Timeout kills the whole process tree, waits for it to be reaped and sets
/// <see cref="ReuseProcessResult.TimedOut"/>. The exit code is then reported as <see langword="null"/> because it does
/// not describe the driver's own completion; callers must map this to <c>OutcomeUnknown</c> instead of retrying.</item>
/// <item>Cancellation kills the tree, reaps it and rethrows <see cref="OperationCanceledException"/>.</item>
/// <item>No automatic retry, ever: a timed-out, cancelled or output-limited run is never replayed.</item>
/// </list>
/// </summary>
public sealed class ReuseProcessRunner : IReuseProcessRunner
{
    /// <summary>How long a killed process tree may take to be reaped before the run gives up waiting.</summary>
    private static readonly TimeSpan KillGracePeriod = TimeSpan.FromSeconds(10);

    /// <summary>How long the reader tasks may take to drain after exit/kill before the run stops waiting for them.</summary>
    private static readonly TimeSpan StreamDrainGracePeriod = TimeSpan.FromSeconds(5);

    private const int ReadBufferSize = 16 * 1024;

    /// <inheritdoc />
    public async Task<ReuseProcessResult> RunAsync(ReuseProcessRequest request, CancellationToken cancellationToken = default)
    {
        ReuseProcessPlan plan = ReuseProcessRequestValidator.Validate(request);
        cancellationToken.ThrowIfCancellationRequested();

        using var process = new Process { StartInfo = CreateStartInfo(plan) };
        try
        {
            if (!process.Start())
            {
                throw new InvalidOperationException($"Failed to start '{plan.ExecutablePath}'.");
            }
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or PlatformNotSupportedException)
        {
            throw new InvalidOperationException($"Failed to start '{plan.ExecutablePath}': {ex.Message}", ex);
        }

        var capture = new OutputCaptureState(plan.MaxOutputBytes);
        using var outputLimitCts = new CancellationTokenSource();
        using var timeoutCts = new CancellationTokenSource(plan.Timeout);
        using var stopCts = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            timeoutCts.Token,
            outputLimitCts.Token);

        Task stdoutRead = ReadStreamAsync(process.StandardOutput.BaseStream, capture.StandardOutput, capture, outputLimitCts);
        Task stderrRead = ReadStreamAsync(process.StandardError.BaseStream, capture.StandardError, capture, outputLimitCts);
        Task stdinWrite = WriteStandardInputAsync(process.StandardInput, plan.StandardInput);

        bool cancelled = false;
        bool timedOut = false;
        try
        {
            await process.WaitForExitAsync(stopCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Three possible causes; classify them explicitly instead of assuming a timeout.
            if (cancellationToken.IsCancellationRequested)
            {
                cancelled = true;
            }
            else if (!capture.OutputLimitExceeded)
            {
                timedOut = true;
            }
        }

        // Whether we hit the timeout, the output cap or cancellation, never leave an orphan tree behind.
        bool killed = false;
        if (!HasExited(process))
        {
            killed = await KillTreeAndWaitAsync(process).ConfigureAwait(false);
        }

        await DrainAsync(stdoutRead, stderrRead).ConfigureAwait(false);
        await DrainAsync(stdinWrite).ConfigureAwait(false);

        if (cancelled)
        {
            throw new OperationCanceledException(
                $"External process run of '{plan.ExecutablePath}' was cancelled; the process tree was killed.",
                cancellationToken);
        }

        bool outputLimitExceeded = capture.OutputLimitExceeded;
        bool hostKilled = killed || timedOut || outputLimitExceeded;
        int? exitCode = hostKilled ? null : SafeExitCode(process);

        return new ReuseProcessResult(
            exitCode,
            capture.StandardOutput.Text,
            capture.StandardError.Text,
            timedOut,
            outputLimitExceeded);
    }

    /// <summary>
    /// Builds the process start information for a validated plan. Public so callers and tests can inspect exactly what
    /// would be launched without spawning anything.
    /// </summary>
    public static ProcessStartInfo CreateStartInfo(ReuseProcessPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);

        var startInfo = new ProcessStartInfo
        {
            FileName = plan.ExecutablePath,
            WorkingDirectory = plan.WorkingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false)
        };

        // Argument list only: never build a command line string, so no shell parsing is involved.
        foreach (string argument in plan.Arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        // Fail closed: the child gets the rebuilt minimal environment, never the host environment.
        startInfo.Environment.Clear();
        foreach (KeyValuePair<string, string> variable in plan.Environment)
        {
            startInfo.Environment[variable.Key] = variable.Value;
        }

        return startInfo;
    }

    private static async Task WriteStandardInputAsync(StreamWriter writer, string? standardInput)
    {
        try
        {
            if (!string.IsNullOrEmpty(standardInput))
            {
                await writer.WriteAsync(standardInput.AsMemory()).ConfigureAwait(false);
                await writer.FlushAsync().ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // The driver may exit before reading its input; that is reported through the exit code, not here.
        }
        finally
        {
            // Always close stdin so drivers that read to EOF do not block until the timeout.
            try
            {
                writer.Close();
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
            }
        }
    }

    private static async Task ReadStreamAsync(
        Stream stream,
        StreamCapture capture,
        OutputCaptureState state,
        CancellationTokenSource outputLimitCts)
    {
        byte[] buffer = new byte[ReadBufferSize];
        char[] chars = new char[Encoding.UTF8.GetMaxCharCount(ReadBufferSize)];
        Decoder decoder = Encoding.UTF8.GetDecoder();

        try
        {
            while (true)
            {
                int read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length)).ConfigureAwait(false);
                if (read <= 0)
                {
                    break;
                }

                long total = state.AddBytes(read);
                if (total > state.MaxOutputBytes)
                {
                    state.MarkOutputLimitExceeded();
                    TryCancel(outputLimitCts);
                    break;
                }

                int charCount = decoder.GetChars(buffer, 0, read, chars, 0, flush: false);
                if (charCount > 0)
                {
                    capture.Append(chars, charCount);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException or InvalidOperationException)
        {
            // Killing the tree closes the pipes; a truncated capture is expected and is flagged by the result.
        }
    }

    private static async Task<bool> KillTreeAndWaitAsync(Process process)
    {
        bool killRequested = false;

        try
        {
            process.Kill(entireProcessTree: true);
            killRequested = true;
        }
        catch (InvalidOperationException)
        {
            // Already exited between the check and the kill.
        }
        catch (NotSupportedException)
        {
            // Platform without tree kill support; fall through to a single-process kill.
            killRequested = TryKillSingle(process);
        }
        catch (Win32Exception)
        {
            // Tree enumeration can fail (for example access denied on a child); still try the root process.
            killRequested = TryKillSingle(process);
        }

        try
        {
            using var grace = new CancellationTokenSource(KillGracePeriod);
            await process.WaitForExitAsync(grace.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException)
        {
            // Reaping did not finish inside the grace period; the caller still gets a flag-based result.
        }

        return killRequested;
    }

    private static bool TryKillSingle(Process process)
    {
        try
        {
            process.Kill();
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            return false;
        }
    }

    private static async Task DrainAsync(params Task[] tasks)
    {
        Task all = Task.WhenAll(tasks);

        try
        {
            await Task.WhenAny(all, Task.Delay(StreamDrainGracePeriod)).ConfigureAwait(false);
            if (all.IsCompleted)
            {
                await all.ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            // Reader tasks swallow their own I/O failures; nothing here should surface to the caller.
        }
    }

    private static void TryCancel(CancellationTokenSource cancellation)
    {
        try
        {
            cancellation.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The run already finished.
        }
    }

    private static bool HasExited(Process process)
    {
        try
        {
            return process.HasExited;
        }
        catch (InvalidOperationException)
        {
            return true;
        }
    }

    private static int? SafeExitCode(Process process)
    {
        try
        {
            return process.HasExited ? process.ExitCode : null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>Combined stdout+stderr byte accounting and per-stream bounded capture.</summary>
    private sealed class OutputCaptureState
    {
        private long _totalBytes;
        private int _outputLimitExceeded;

        public OutputCaptureState(int maxOutputBytes)
        {
            MaxOutputBytes = maxOutputBytes;
            StandardOutput = new StreamCapture(maxOutputBytes);
            StandardError = new StreamCapture(maxOutputBytes);
        }

        public int MaxOutputBytes { get; }

        public StreamCapture StandardOutput { get; }

        public StreamCapture StandardError { get; }

        public bool OutputLimitExceeded => Volatile.Read(ref _outputLimitExceeded) != 0;

        public long AddBytes(int count) => Interlocked.Add(ref _totalBytes, count);

        public void MarkOutputLimitExceeded() => Interlocked.Exchange(ref _outputLimitExceeded, 1);
    }

    /// <summary>Bounded text capture; memory stays proportional to the configured output cap, not to the driver output.</summary>
    private sealed class StreamCapture
    {
        private readonly StringBuilder _buffer = new();
        private readonly object _gate = new();
        private readonly long _maxChars;
        private long _captured;

        public StreamCapture(long maxChars)
        {
            _maxChars = maxChars;
        }

        public void Append(char[] chars, int count)
        {
            lock (_gate)
            {
                if (_captured >= _maxChars)
                {
                    return;
                }

                int allowed = (int)Math.Min(count, _maxChars - _captured);
                _buffer.Append(chars, 0, allowed);
                _captured += allowed;
            }
        }

        public string Text
        {
            get
            {
                lock (_gate)
                {
                    return _buffer.ToString();
                }
            }
        }
    }
}
