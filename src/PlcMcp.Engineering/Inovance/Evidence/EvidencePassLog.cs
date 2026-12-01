using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace PlcMcp.Engineering.Inovance;

/// <summary>One diagnostic line parsed out of an AutoShop native pass log.</summary>
internal sealed record EvidenceLogDiagnostic(string Severity, string Text);

/// <summary>
/// A re-measured <c>logs/pass-NN.log</c> together with the diagnostics and the completion marker it
/// carries. The log is the only locally available record of what the vendor host actually printed,
/// so it is never taken from the report: it is resolved inside the artifact root, bounded, hashed
/// and re-parsed on every verification.
/// </summary>
internal sealed record EvidenceLogArtifact(
    string RelativePath,
    long Length,
    string Sha256,
    IReadOnlyList<EvidenceLogDiagnostic> Diagnostics);

/// <summary>
/// Reads, bounds and parses one AutoShop native pass log (<c>logs/pass-NN.log</c>), which upstream
/// writes for every native pass of <c>native_compile_copy</c>
/// (<c>tools/InovanceAutoShop/upstream/src/autoshop_mcp/compiler.py:139</c>).
/// A pass that only appears in <c>passes[]</c> is not evidence: the log must exist, be bounded, be
/// readable UTF-8, carry the vendor completion marker and agree line-for-line with the report
/// diagnostics. Every unreadable, unknown or malformed line fails closed.
/// </summary>
internal static class EvidencePassLog
{
    /// <summary>
    /// Upper bound for a single pass log. Upstream captures the decoded stdout of one 30 s vendor
    /// pass (<c>compiler.py:136-139</c>), so anything larger is not a plausible log.
    /// </summary>
    public const long MaxBytes = 4L * 1024 * 1024;

    private const int MaxDiagnosticTextLength = EvidenceJson.MaxStringLength;
    private const int MaxDiagnosticsPerLog = EvidenceJson.MaxDiagnostics;

    // host.cpp:25 prints "compile_finished w=<WPARAM> l=<LPARAM>" from the 0x464 completion
    // callback and counts l != 0 as a native error; compiler.py:156 accepts a pass only when the
    // exact marker "compile_finished w=2 l=0" is present. Both facts come from the vendored
    // sources, not from a guess, so a different w/l is treated as an unfinished pass.
    private static readonly Regex CompletionPattern =
        new("^compile_finished w=(?<w>[0-9]+) l=(?<l>-?[0-9]+)$", RegexOptions.CultureInvariant);

    // host.cpp:22 prints "diagnostic op=<WPARAM> level=<p[6]> page=<p[7]> text=<p[5]>" and
    // compiler.py:142 scans exactly this shape (including the "text=" capture used for the
    // diagnostic text), so the parser below mirrors the upstream regex and refuses anything else
    // that starts with "diagnostic".
    private static readonly Regex DiagnosticPattern =
        new("^diagnostic .* level=(?<level>[0-9]+) page=(?<page>[0-9]+) text=(?<text>.*)$", RegexOptions.CultureInvariant);

    /// <summary>
    /// Severity per vendor diagnostic level, confirmed from the vendored sources instead of assumed:
    /// <list type="bullet">
    /// <item><description><c>host.cpp:22</c> increments <c>nativeErrors</c> only when <c>p[6]==1</c>
    /// (level 1), and <c>host.cpp:187</c> returns exit code 12 from that counter, so level 1 is the
    /// only level the native host itself reports as a failure.</description></item>
    /// <item><description><c>compiler.py:143-144</c> copies level 1 into the report as
    /// <c>error</c> and level 3 as <c>warning</c>.</description></item>
    /// </list>
    /// No other level has a documented meaning in either source, so every other value fails closed
    /// with <c>autoshop_diagnostic_level_unknown</c> rather than being assumed benign.
    /// </summary>
    private static readonly Dictionary<int, string> LevelSeverities = new()
    {
        [1] = "error",
        [3] = "warning",
    };

    private const int CompletionWidth = 2;
    private const int CompletionErrors = 0;

    /// <summary>
    /// Resolves, bounds, hashes and parses the pass log at <paramref name="reportedPath"/>.
    /// </summary>
    public static async Task<EvidenceLogArtifact> ReadAsync(
        EvidenceArtifactResolver resolver,
        string reportedPath,
        string label,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string full;
        try
        {
            full = resolver.ResolveFile(reportedPath, label + ".log");
        }
        catch (EvidenceFailure failure) when (failure.Code == "artifact_missing")
        {
            throw new EvidenceFailure(
                "autoshop_pass_log_missing",
                $"{label} has no log at '{reportedPath}' inside the artifact root; a pass without its vendor log cannot be confirmed");
        }

        long declaredLength;
        DateTime declaredWriteTimeUtc;
        try
        {
            var before = new FileInfo(full);
            declaredLength = before.Length;
            declaredWriteTimeUtc = before.LastWriteTimeUtc;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new EvidenceFailure("autoshop_pass_log_unreadable", $"{label}: {reportedPath}: {ex.Message}");
        }

        if (declaredLength <= 0)
        {
            throw new EvidenceFailure("autoshop_pass_log_empty", $"{label}: pass log is empty: {reportedPath}");
        }

        if (declaredLength > MaxBytes)
        {
            throw new EvidenceFailure(
                "autoshop_pass_log_too_large",
                $"{label}: pass log is {declaredLength} bytes, limit is {MaxBytes}");
        }

        var bytes = new byte[(int)declaredLength];
        var readTotal = 0;
        try
        {
            await using var stream = new FileStream(
                full,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                81920,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            while (readTotal < bytes.Length)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var read = await stream.ReadAsync(bytes.AsMemory(readTotal), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                readTotal += read;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new EvidenceFailure("autoshop_pass_log_unreadable", $"{label}: {reportedPath}: {ex.Message}");
        }

        if (readTotal != bytes.Length)
        {
            throw new EvidenceFailure(
                "artifact_changed",
                $"{label}: {reportedPath} changed while being read ({bytes.Length} declared, {readTotal} read)");
        }

        try
        {
            var after = new FileInfo(full);
            after.Refresh();
            if (after.Length != declaredLength || after.LastWriteTimeUtc != declaredWriteTimeUtc)
            {
                throw new EvidenceFailure("artifact_changed", $"{label}: {reportedPath} was modified during verification");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new EvidenceFailure("autoshop_pass_log_unreadable", $"{label}: {reportedPath}: {ex.Message}");
        }

        var sha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

        string text;
        try
        {
            text = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            throw new EvidenceFailure(
                "autoshop_pass_log_encoding",
                $"{label}: {reportedPath} is not valid UTF-8; the pass log cannot be interpreted");
        }

        var diagnostics = new List<EvidenceLogDiagnostic>();
        var completionObserved = false;
        foreach (var rawLine in text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var line = rawLine.TrimEnd();
            if (line.Length == 0)
            {
                continue;
            }

            if (line.StartsWith("compile_finished", StringComparison.Ordinal))
            {
                var completion = CompletionPattern.Match(line);
                if (!completion.Success)
                {
                    throw new EvidenceFailure(
                        "autoshop_pass_log_parse",
                        $"{label}: malformed completion marker: {Truncate(line)}");
                }

                if (!int.TryParse(
                        completion.Groups["w"].Value,
                        System.Globalization.NumberStyles.None,
                        System.Globalization.CultureInfo.InvariantCulture,
                        out var width) ||
                    !long.TryParse(
                        completion.Groups["l"].Value,
                        System.Globalization.NumberStyles.AllowLeadingSign,
                        System.Globalization.CultureInfo.InvariantCulture,
                        out var errors))
                {
                    throw new EvidenceFailure(
                        "autoshop_pass_log_parse",
                        $"{label}: completion marker fields are out of range: {Truncate(line)}");
                }

                if (width != CompletionWidth || errors != CompletionErrors)
                {
                    throw new EvidenceFailure(
                        "autoshop_pass_log_incomplete",
                        $"{label}: completion marker reports w={width} l={errors}; only 'compile_finished w=2 l=0' proves a clean pass");
                }

                completionObserved = true;
                continue;
            }

            if (!line.StartsWith("diagnostic", StringComparison.Ordinal))
            {
                continue;
            }

            var diagnostic = DiagnosticPattern.Match(line);
            if (!diagnostic.Success)
            {
                throw new EvidenceFailure(
                    "autoshop_pass_log_parse",
                    $"{label}: malformed diagnostic line: {Truncate(line)}");
            }

            if (!int.TryParse(
                    diagnostic.Groups["level"].Value,
                    System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out var level))
            {
                throw new EvidenceFailure(
                    "autoshop_pass_log_parse",
                    $"{label}: diagnostic level is out of range: {Truncate(line)}");
            }

            if (!LevelSeverities.TryGetValue(level, out var severity))
            {
                throw new EvidenceFailure(
                    "autoshop_diagnostic_level_unknown",
                    $"{label}: vendor diagnostic level {level} has no confirmed severity; refusing to guess whether it is an error");
            }

            var message = diagnostic.Groups["text"].Value;
            if (message.Length > MaxDiagnosticTextLength)
            {
                throw new EvidenceFailure(
                    "autoshop_pass_log_too_large",
                    $"{label}: diagnostic text exceeds {MaxDiagnosticTextLength} characters");
            }

            if (diagnostics.Count >= MaxDiagnosticsPerLog)
            {
                throw new EvidenceFailure(
                    "report_limit_exceeded",
                    $"{label}: more than {MaxDiagnosticsPerLog} diagnostic lines");
            }

            diagnostics.Add(new EvidenceLogDiagnostic(severity, message));
        }

        if (!completionObserved)
        {
            throw new EvidenceFailure(
                "autoshop_pass_log_incomplete",
                $"{label}: pass log carries no 'compile_finished w=2 l=0' marker; the pass did not prove completion");
        }

        var relative = Path.GetRelativePath(resolver.Root, full).Replace('\\', '/');
        return new EvidenceLogArtifact(relative, readTotal, sha256, diagnostics);
    }

    private static string Truncate(string text)
    {
        return text.Length <= 200 ? text : text[..200] + "...";
    }
}
