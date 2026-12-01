using System.Text.Json;
using System.Globalization;

namespace PlcMcp.Engineering.Inovance;

/// <summary>
/// Fail-closed verification of vendor compile evidence.
/// A third-party worker returning <c>rc=0</c>/<c>ok</c> is never enough: the verifier re-checks the
/// upstream report structure, the completion/convergence signals (including one re-parsed vendor log
/// per AutoShop pass), the diagnostics severities, the artifact types and the bytes of every artifact
/// inside a single artifact root. Failures are returned as
/// <see cref="ReuseBuildEvidence"/> with a stable reason code instead of an implicit success, and
/// caller cancellation is always propagated.
/// </summary>
public static class ReuseBuildEvidenceVerifier
{
    public const string AutoShopBackendId = "autoshop-h3u";
    public const string InoProShopBackendId = "inoproshop";

    private const int MaxDetailLength = 512;

    /// <summary>
    /// Verifies the raw upstream compile report (the worker's <c>data</c> object, not a
    /// <see cref="ReuseResult"/> envelope) for <paramref name="backend"/> against
    /// <paramref name="artifactRoot"/>.
    /// </summary>
    public static async Task<ReuseBuildEvidence> VerifyAsync(
        string backend,
        JsonElement report,
        string artifactRoot,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var backendId = (backend ?? string.Empty).Trim();
            if (backendId.Length == 0)
            {
                throw new EvidenceFailure("unsupported_backend", "backend id is required");
            }

            var isAutoShop = string.Equals(backendId, AutoShopBackendId, StringComparison.OrdinalIgnoreCase);
            var isInoProShop = string.Equals(backendId, InoProShopBackendId, StringComparison.OrdinalIgnoreCase);
            if (!isAutoShop && !isInoProShop)
            {
                throw new EvidenceFailure(
                    "unsupported_backend",
                    $"unknown backend '{Truncate(backendId)}'; expected '{AutoShopBackendId}' or '{InoProShopBackendId}'");
            }

            EvidenceJson.RequireObject(report, "report");
            var resolver = EvidenceArtifactResolver.Create(artifactRoot);

            return isAutoShop
                ? await VerifyAutoShopAsync(report, resolver, cancellationToken).ConfigureAwait(false)
                : await VerifyInoProShopAsync(report, resolver, cancellationToken).ConfigureAwait(false);
        }
        catch (EvidenceFailure failure)
        {
            return new ReuseBuildEvidence(
                false,
                failure.CompletionObserved,
                failure.ErrorCount,
                failure.Diagnostics,
                failure.Artifacts,
                failure.Message);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new ReuseBuildEvidence(
                false,
                false,
                null,
                Array.Empty<ReuseDiagnostic>(),
                Array.Empty<ReuseArtifact>(),
                $"evidence_verifier_error: {ex.GetType().Name}: {Truncate(ex.Message)}");
        }
    }

    /// <summary>
    /// AutoShop (H3U) native compile evidence: upstream self-claims, a declared and fully covered
    /// block list, a destination/project pair inside the artifact root, a sequence of passes whose
    /// last two *adjacent* passes both reproduce the published hash, one bounded vendor log per pass
    /// that carries the completion marker and corroborates the diagnostics, and a re-measured
    /// <c>project/Output.prg</c> (and archive, when the report publishes one) inside the artifact root.
    /// </summary>
    private static async Task<ReuseBuildEvidence> VerifyAutoShopAsync(
        JsonElement report,
        EvidenceArtifactResolver resolver,
        CancellationToken cancellationToken)
    {
        RequireFlag(report, "ok", "autoshop_not_ok", DescribeUpstreamError(report));
        RequireFlag(report, "native_compiled", "autoshop_not_native_compiled", "upstream did not report a native vendor compile");
        RequireFlag(report, "source_unchanged", "autoshop_source_changed", "the source project changed during the build");
        RequireFlag(report, "configuration_unchanged", "autoshop_configuration_changed", "the build modified source or configuration files");

        // 1. The block list and its fresh-coverage count are mandatory. Upstream always publishes both
        //    (compiler.py:113 and compiler.py:197), so a report that omits either has not proven that
        //    every program block was compiled and full coverage must never be assumed.
        if (!EvidenceJson.TryGet(report, "blocks", out var blocksElement) || blocksElement.ValueKind == JsonValueKind.Null)
        {
            throw new EvidenceFailure(
                "autoshop_blocks_not_declared",
                "report does not publish the compiled block list; full fresh-block coverage cannot be confirmed");
        }

        var blocks = EvidenceJson.RequireStringArray(report, "blocks", EvidenceJson.MaxBlocks, allowEmpty: false);
        var expectedBlocks = BuildExpectedBlockNames(blocks);
        var coverage = EvidenceJson.OptionalInt(report, "fresh_block_coverage", 0, EvidenceJson.MaxBlocks);
        if (coverage is null)
        {
            throw new EvidenceFailure(
                "autoshop_block_coverage_missing",
                "report does not publish fresh_block_coverage; full fresh-block coverage cannot be confirmed");
        }

        if (coverage.Value != blocks.Count)
        {
            throw new EvidenceFailure(
                "autoshop_block_coverage_mismatch",
                $"fresh_block_coverage {coverage.Value} does not match {blocks.Count} declared block(s)");
        }

        // 2. destination/project must both resolve inside the single artifact root, and the delivered
        //    project must live under the published destination. Nothing may point outside the root:
        //    traversal, drive/stream syntax, links and junctions are rejected by the resolver.
        var destinationPath = EvidenceJson.RequireString(report, "destination");
        var destination = resolver.ResolveDirectory(destinationPath, "destination");
        var projectPath = EvidenceJson.RequireString(report, "project");
        var project = resolver.ResolveDirectory(projectPath, "project");
        if (!resolver.Contains(destination, project))
        {
            throw new EvidenceFailure(
                "autoshop_destination_mismatch",
                $"published project '{RelativePath(resolver, project)}' is not inside the published destination " +
                $"'{RelativePath(resolver, destination)}'");
        }

        // 3. A pass only exists as evidence when its own vendor log exists in the root.
        var passes = EvidenceJson.RequireArray(report, "passes", EvidenceJson.MaxPasses);
        var passCount = passes.GetArrayLength();
        if (passCount < 2)
        {
            throw new EvidenceFailure(
                "autoshop_passes_insufficient",
                $"{passCount} compile pass(es) reported; at least 2 stable passes are required");
        }

        var topLevelSha = EvidenceJson.OptionalSha256(report, "output_sha256");
        if (topLevelSha is null)
        {
            throw new EvidenceFailure("autoshop_output_sha256_invalid", "report does not publish a non-empty output_sha256");
        }

        var passShas = new List<string?>(passCount);
        var logArtifacts = new List<ReuseArtifact>(passCount);
        var logDiagnostics = new List<EvidenceLogDiagnostic>();
        var index = 0;
        foreach (var pass in passes.EnumerateArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var label = $"passes[{index}]";
            EvidenceJson.RequireObject(pass, label);
            var returnCode = EvidenceJson.RequireInt(pass, "returncode", int.MinValue, int.MaxValue);
            if (returnCode != 0)
            {
                throw new EvidenceFailure("autoshop_pass_returncode", $"{label} returned {returnCode}; exit code 0 is required but never sufficient");
            }

            var missing = EvidenceJson.RequireStringArray(pass, "missing_blocks", EvidenceJson.MaxBlocks, allowEmpty: true);
            foreach (var block in missing)
            {
                if (!expectedBlocks.Contains(block))
                {
                    throw new EvidenceFailure(
                        "autoshop_missing_blocks_unknown",
                        $"{label} reports a missing block '{Truncate(block)}' that is not part of the declared block list");
                }
            }

            if (index == passCount - 1 && missing.Count > 0)
            {
                throw new EvidenceFailure(
                    "autoshop_blocks_missing",
                    $"{label} still misses {missing.Count} block(s): {Truncate(string.Join(", ", missing))}");
            }

            passShas.Add(EvidenceJson.OptionalSha256(pass, "output_sha256"));

            // The log is re-read from disk and re-measured. Upstream writes it next to the published
            // outputs (compiler.py:109-139), i.e. inside the destination, which is itself required to
            // be inside the artifact root; the parser also demands the completion marker and agrees
            // with the report diagnostics.
            var log = await EvidencePassLog
                .ReadAsync(resolver, Combine(destination, PassLogRelativePath(index)), label, cancellationToken)
                .ConfigureAwait(false);
            logArtifacts.Add(new ReuseArtifact(log.RelativePath, log.Length, log.Sha256));
            if (logDiagnostics.Count + log.Diagnostics.Count > EvidenceJson.MaxDiagnostics)
            {
                throw new EvidenceFailure(
                    "report_limit_exceeded",
                    $"pass logs carry more than {EvidenceJson.MaxDiagnostics} diagnostic(s)");
            }

            logDiagnostics.AddRange(log.Diagnostics);
            index++;
        }

        // 4. Convergence is a property of the last two *adjacent* passes: upstream stops its loop on
        //    "not missing and digest == previous" (compiler.py:158-160), so a sequence such as A,B,A
        //    is not convergence even though it contains two passes with the published hash.
        var lastPassSha = passShas[^1];
        var previousPassSha = passShas[^2];
        if (lastPassSha is null ||
            previousPassSha is null ||
            !string.Equals(lastPassSha, topLevelSha, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(previousPassSha, topLevelSha, StringComparison.OrdinalIgnoreCase))
        {
            throw new EvidenceFailure(
                "autoshop_output_unstable",
                $"the last two adjacent passes must both reproduce the published output hash {topLevelSha}; " +
                $"pass {passCount - 1} produced '{previousPassSha ?? "<none>"}' and pass {passCount} produced '{lastPassSha ?? "<none>"}'");
        }

        var diagnostics = EvidenceJson.RequireDiagnostics(report, "diagnostics", out var errorCount, cancellationToken);
        EnsureDiagnosticsCorroborated(diagnostics, logDiagnostics, errorCount);
        if (errorCount > 0)
        {
            throw new EvidenceFailure(
                "autoshop_diagnostics_error",
                $"{errorCount} error diagnostic(s) reported",
                diagnostics,
                errorCount);
        }

        var artifacts = new List<ReuseArtifact>();
        var generated = ReadGeneratedManifest(report);
        var outputPrg = generated.FirstOrDefault(entry => string.Equals(entry.Name, "Output.prg", StringComparison.OrdinalIgnoreCase));
        if (outputPrg.Name is null)
        {
            throw new EvidenceFailure(
                "autoshop_output_prg_not_generated",
                "report does not list Output.prg in the generated manifest");
        }

        var outputPrgArtifact = await resolver
            .HashAsync(Combine(project, outputPrg.Name), "generated.Output.prg", null, outputPrg.Sha256, cancellationToken)
            .ConfigureAwait(false);
        if (!string.Equals(outputPrgArtifact.Sha256, topLevelSha, StringComparison.OrdinalIgnoreCase))
        {
            throw new EvidenceFailure(
                "autoshop_output_sha256_mismatch",
                $"generated Output.prg hashes to {outputPrgArtifact.Sha256} but the report publishes {topLevelSha}");
        }

        artifacts.Add(outputPrgArtifact);
        foreach (var entry in generated)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.Equals(entry.Name, "Output.prg", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            artifacts.Add(await resolver
                .HashAsync(Combine(project, entry.Name), $"generated[{Truncate(entry.Name)}]", null, entry.Sha256, cancellationToken)
                .ConfigureAwait(false));
        }

        var archivePath = EvidenceJson.OptionalString(report, "archive");
        var archiveSha = EvidenceJson.OptionalSha256(report, "archive_sha256");
        if (!string.IsNullOrEmpty(archivePath))
        {
            if (archiveSha is null)
            {
                throw new EvidenceFailure("autoshop_archive_sha256_missing", "report publishes an archive path without archive_sha256");
            }

            artifacts.Add(await resolver
                .HashAsync(archivePath, "archive", null, archiveSha, cancellationToken)
                .ConfigureAwait(false));
        }
        else if (archiveSha is not null)
        {
            throw new EvidenceFailure("autoshop_archive_missing", "report publishes archive_sha256 without an archive path");
        }

        // The pass logs are part of the evidence: their measured bytes are published next to the
        // outputs so a reviewer can re-hash them.
        artifacts.AddRange(logArtifacts);

        return new ReuseBuildEvidence(
            true,
            true,
            0,
            diagnostics,
            artifacts,
            $"autoshop-h3u: {passCount} native pass(es) with verified logs, {blocks.Count} declared block(s), output {topLevelSha}, {artifacts.Count} verified artifact(s)");
    }

    /// <summary>
    /// InoProShop offline driver evidence: an observed completion signal, a complete diagnostics read,
    /// a zero error count consistent with the diagnostics, re-measured artifacts from the reported
    /// manifest, and at least one genuine compiler output among them. Diagnostics JSON, logs, map
    /// files and source projects are adjuncts and can never turn a diagnostics summary into a build.
    /// </summary>
    private static async Task<ReuseBuildEvidence> VerifyInoProShopAsync(
        JsonElement report,
        EvidenceArtifactResolver resolver,
        CancellationToken cancellationToken)
    {
        RequireFlag(report, "completionObserved", "inoproshop_completion_not_observed", "the driver did not observe a compile completion signal");
        RequireFlag(report, "diagnosticsComplete", "inoproshop_diagnostics_incomplete", "the driver did not read the complete diagnostics list");

        var diagnostics = EvidenceJson.RequireDiagnostics(report, "diagnostics", out var errorDiagnostics, cancellationToken);
        var reportedErrorCount = EvidenceJson.RequireInt(report, "errorCount", 0, EvidenceJson.MaxDiagnostics);
        if (reportedErrorCount != errorDiagnostics)
        {
            throw new EvidenceFailure(
                "inoproshop_error_count_mismatch",
                $"report declares errorCount {reportedErrorCount} but carries {errorDiagnostics} error diagnostic(s)",
                diagnostics,
                errorDiagnostics);
        }

        if (reportedErrorCount > 0)
        {
            throw new EvidenceFailure(
                "inoproshop_error_count_nonzero",
                $"{reportedErrorCount} error diagnostic(s) reported",
                diagnostics,
                errorDiagnostics);
        }

        var manifest = EvidenceJson.FindArray(report, "artifacts", "artifactManifest", "buildArtifacts");
        if (manifest is null)
        {
            throw new EvidenceFailure(
                "inoproshop_artifacts_missing",
                "compile result carries no artifact manifest; presence of logs is not a zero-error proof",
                diagnostics,
                0);
        }

        var entries = manifest.Value;
        var entryCount = entries.GetArrayLength();
        if (entryCount == 0)
        {
            throw new EvidenceFailure(
                "inoproshop_artifacts_missing",
                "artifact manifest is empty; a compile without artifacts is not evidence of success",
                diagnostics,
                0);
        }

        if (entryCount > EvidenceJson.MaxArtifacts)
        {
            throw new EvidenceFailure(
                "report_limit_exceeded",
                $"artifact manifest has {entryCount} entries, limit is {EvidenceJson.MaxArtifacts}",
                diagnostics,
                0);
        }

        var artifacts = new List<ReuseArtifact>(entryCount);
        var genuineCompileArtifacts = 0;
        var position = 0;
        foreach (var entry in entries.EnumerateArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var label = $"artifacts[{position}]";
            EvidenceJson.RequireObject(entry, label);
            var relativePath = EvidenceJson.RequireString(entry, "relativePath");
            // "length" is verified when published (the driver always publishes it) and is never trusted
            // as the only evidence: the file must be non-empty and its SHA-256 must match.
            var length = EvidenceJson.OptionalInt(entry, "length", 0, int.MaxValue);
            var sha256 = EvidenceJson.OptionalSha256(entry, "sha256");
            if (sha256 is null)
            {
                throw new EvidenceFailure(
                    "report_field_missing",
                    $"{label}.sha256 is required to prove the artifact content",
                    diagnostics,
                    0);
            }

            artifacts.Add(await resolver
                .HashAsync(relativePath, label, length, sha256, cancellationToken)
                .ConfigureAwait(false));
            if (IsGenuineCompileArtifact(entry, relativePath))
            {
                genuineCompileArtifacts++;
            }

            position++;
        }

        // A matching hash only proves that the declared file is unchanged on disk. The offline driver
        // publishes diagnostics as JSON with nativeCompiled=false, so a manifest holding only such an
        // adjunct is a diagnostics summary, not a native build, and is refused as build evidence.
        if (genuineCompileArtifacts == 0)
        {
            throw new EvidenceFailure(
                "inoproshop_build_artifact_missing",
                $"artifact manifest declares {entryCount} file(s) but no genuine compiler output " +
                $"({string.Join(", ", BinaryArtifactExtensions)}); diagnostics JSON, logs, map files and " +
                "source projects are adjuncts and cannot prove a native build",
                diagnostics,
                0,
                artifacts);
        }

        return new ReuseBuildEvidence(
            true,
            true,
            0,
            diagnostics,
            artifacts,
            $"inoproshop: compile completion observed, 0 error(s), {artifacts.Count} verified artifact(s), " +
            $"{genuineCompileArtifacts} genuine compiler output(s)");
    }

    /// <summary>
    /// Conservative allowlist of genuine compiler outputs. Only these file types can stand for a
    /// native build: CODESYS/InoProShop emits an <c>.app</c> image plus <c>.compileinfo</c>, and the
    /// remaining entries are the usual native/firmware containers. Anything else — diagnostics JSON,
    /// logs, map files, reports, source projects — is an adjunct and never proof of a compile.
    /// </summary>
    private static readonly string[] BinaryArtifactExtensions =
    {
        ".app",
        ".compileinfo",
        ".o",
        ".obj",
        ".bin",
        ".hex",
        ".s19",
        ".elf",
    };

    private static readonly HashSet<string> BinaryArtifactExtensionSet =
        new(BinaryArtifactExtensions, StringComparer.OrdinalIgnoreCase);

    private static bool IsGenuineCompileArtifact(JsonElement entry, string relativePath)
    {
        // A declared staleness flag is never ignored: a file the producer itself marks as not fresh
        // cannot prove this build.
        if (EvidenceJson.OptionalBool(entry, "fresh") is false)
        {
            return false;
        }

        var extension = Path.GetExtension(relativePath);
        return extension.Length > 1 && BinaryArtifactExtensionSet.Contains(extension);
    }

    /// <summary>
    /// Upstream writes one log per native pass as <c>logs/pass-NN.log</c> with a 1-based pass number
    /// (<c>compiler.py:139</c>), relative to the published destination.
    /// </summary>
    private static string PassLogRelativePath(int passIndex)
    {
        return "logs/pass-" + (passIndex + 1).ToString("00", CultureInfo.InvariantCulture) + ".log";
    }

    private static string RelativePath(EvidenceArtifactResolver resolver, string fullPath)
    {
        return Path.GetRelativePath(resolver.Root, fullPath).Replace('\\', '/');
    }

    /// <summary>
    /// The report and the pass logs may not disagree. Upstream copies exactly the level 1 and level 3
    /// log lines into <c>diagnostics</c> (<c>compiler.py:140-145</c>, de-duplicated), so a diagnostic
    /// that only one side knows about means the report or the log was altered or truncated.
    /// </summary>
    private static void EnsureDiagnosticsCorroborated(
        IReadOnlyList<ReuseDiagnostic> reported,
        IReadOnlyList<EvidenceLogDiagnostic> logged,
        int errorCount)
    {
        var reportedPairs = new HashSet<(string Severity, string Text)>();
        foreach (var diagnostic in reported)
        {
            reportedPairs.Add((diagnostic.Severity, diagnostic.Message));
        }

        var loggedPairs = new HashSet<(string Severity, string Text)>();
        foreach (var diagnostic in logged)
        {
            loggedPairs.Add((diagnostic.Severity, diagnostic.Text));
            if (!reportedPairs.Contains((diagnostic.Severity, diagnostic.Text)))
            {
                throw new EvidenceFailure(
                    "autoshop_diagnostics_mismatch",
                    $"a pass log reports a '{diagnostic.Severity}' diagnostic that the upstream report omits: {Truncate(diagnostic.Text)}",
                    reported,
                    errorCount);
            }
        }

        foreach (var diagnostic in reported)
        {
            if (!loggedPairs.Contains((diagnostic.Severity, diagnostic.Message)))
            {
                throw new EvidenceFailure(
                    "autoshop_diagnostics_mismatch",
                    $"the upstream report carries a '{diagnostic.Severity}' diagnostic that no pass log produced: {Truncate(diagnostic.Message)}",
                    reported,
                    errorCount);
            }
        }
    }

    private static bool RequireFlag(JsonElement report, string name, string failureCode, string detail)
    {
        var value = EvidenceJson.RequireBool(report, name);
        if (!value)
        {
            throw new EvidenceFailure(failureCode, detail);
        }

        return value;
    }

    private static HashSet<string> BuildExpectedBlockNames(IReadOnlyList<string> blocks)
    {
        var expected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var block in blocks)
        {
            if (!expected.Add(block))
            {
                throw new EvidenceFailure(
                    "autoshop_block_coverage_ambiguous",
                    $"block '{Truncate(block)}' is declared more than once; coverage cannot be confirmed");
            }

            var stem = Path.GetFileNameWithoutExtension(block);
            if (stem.Length > 0)
            {
                expected.Add(stem + ".compile");
            }
        }

        return expected;
    }

    private static List<(string Name, string Sha256)> ReadGeneratedManifest(JsonElement report)
    {
        var entries = new List<(string Name, string Sha256)>();
        if (!EvidenceJson.TryGetObject(report, "generated", out var generated))
        {
            return entries;
        }

        foreach (var property in generated.EnumerateObject())
        {
            if (entries.Count >= EvidenceJson.MaxGeneratedEntries)
            {
                throw new EvidenceFailure(
                    "report_limit_exceeded",
                    $"generated manifest exceeds {EvidenceJson.MaxGeneratedEntries} entries");
            }

            var sha = EvidenceJson.ReadString(property.Value, $"generated[{Truncate(property.Name)}]", allowEmpty: false);
            if (!EvidenceJson.IsSha256(sha))
            {
                throw new EvidenceFailure(
                    "report_invalid_field",
                    $"generated[{Truncate(property.Name)}] is not a 64 character hexadecimal SHA-256");
            }

            entries.Add((property.Name, sha));
        }

        return entries;
    }

    private static string Combine(string directory, string name)
    {
        return directory.EndsWith('\\') || directory.EndsWith('/')
            ? directory + name
            : directory + Path.DirectorySeparatorChar + name;
    }

    private static string DescribeUpstreamError(JsonElement report)
    {
        if (!EvidenceJson.TryGet(report, "error", out var error))
        {
            return "upstream reported ok=false";
        }

        if (error.ValueKind == JsonValueKind.String)
        {
            return $"upstream reported ok=false: {Truncate(error.GetString())}";
        }

        if (error.ValueKind != JsonValueKind.Object)
        {
            return "upstream reported ok=false";
        }

        var code = ReadStringOrNull(error, "code");
        var message = ReadStringOrNull(error, "message");
        if (code is null && message is null)
        {
            return "upstream reported ok=false";
        }

        return $"upstream reported ok=false: {Truncate(code)} {Truncate(message)}".TrimEnd();
    }

    private static string? ReadStringOrNull(JsonElement obj, string name)
    {
        return EvidenceJson.TryGet(obj, name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    private static string Truncate(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        return text.Length <= MaxDetailLength ? text : text[..MaxDetailLength] + "...";
    }
}
