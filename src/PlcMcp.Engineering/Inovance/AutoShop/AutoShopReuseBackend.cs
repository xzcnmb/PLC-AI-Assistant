using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace PlcMcp.Engineering.Inovance;

/// <summary>
/// Controlled C# adapter for the AutoShop/H3U community CLI wrapper
/// (<c>tools/InovanceAutoShop/autoshop_worker.py</c>) — shared-contract backend
/// <c>autoshop-h3u</c>. It talks to the wrapper only through the shared
/// <see cref="IReuseProcessRunner"/> (default: <see cref="ReuseProcessRunner"/>) with a single
/// stdin JSON request and a single strict stdout JSON envelope. Before dispatching it enforces the
/// operation whitelist, per-parameter type/requirement checks, workspace containment via the
/// shared <see cref="ReuseWorkspace"/>, fresh separated destinations and the configured
/// worker/profile identity. For native (vendor-DLL) operations it re-reads the fingerprint gate on
/// every call (never cached) via <see cref="IAutoShopRuntimeInspector"/> (default: the shared
/// static <see cref="AutoShopRuntimeDoctor"/>) and verifies native compile claims against the raw
/// upstream report through <see cref="ReuseBuildEvidenceVerifier"/>. Every external run — success,
/// upstream failure, bad response, timeout, output limit, runner exception or cancellation — is
/// followed by a re-check of all snapshotted source directories; a changed source is always
/// surfaced explicitly and never ignored. Timeout/output-limit produce
/// <see cref="ReuseResult.OutcomeUnknown"/>; there is no automatic retry. Nothing here contacts a
/// device; only the wrapper can execute vendor code.
/// </summary>
public sealed class AutoShopReuseBackend : IReuseBackend
{
    private const int StderrTailChars = 4000;
    private const long MaxEvidenceFileBytes = 16L * 1024 * 1024;

    private static readonly string[] AllowedEnvelopeFields =
        { "success", "code", "message", "data", "outcomeUnknown", "nativeCompiled" };

    private readonly ReuseConfiguration _config;
    private readonly IReuseProcessRunner _runner;
    private readonly IAutoShopRuntimeInspector _inspector;

    public AutoShopReuseBackend(ReuseConfiguration config, IReuseProcessRunner? runner = null)
        : this(config, runner, new LocalAutoShopRuntimeInspector())
    {
    }

    /// <summary>
    /// Adapter seam: pass a custom <see cref="IReuseProcessRunner"/> or
    /// <see cref="IAutoShopRuntimeInspector"/> (e.g. a fake for tests). Defaults wire the shared
    /// <see cref="ReuseProcessRunner"/> and the shared <see cref="AutoShopRuntimeDoctor"/>.
    /// </summary>
    public AutoShopReuseBackend(ReuseConfiguration config, IReuseProcessRunner? runner, IAutoShopRuntimeInspector inspector)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _runner = runner ?? new ReuseProcessRunner();
        _inspector = inspector ?? new LocalAutoShopRuntimeInspector();
    }

    public string Id => "autoshop-h3u";

    /// <summary>
    /// Fresh, read-only native runtime report. Never cached: a swapped vendor DLL, a corrected
    /// profile or a removed install takes effect on the next call. The configured profile must be
    /// byte-identical to the upstream profile bundled next to the configured wrapper.
    /// </summary>
    public Task<ReuseResult> DoctorAsync(CancellationToken cancellationToken = default) =>
        InspectNativeRuntimeAsync(cancellationToken);

    public async Task<ReuseResult> ExecuteAsync(string operation, JsonElement arguments, CancellationToken cancellationToken = default)
    {
        // 1. Operation whitelist (fail closed before anything else).
        if (!AutoShopOperationCatalog.TryGet(operation ?? string.Empty, out var spec))
            return Fail("operation_rejected", $"Operation '{operation}' is not in the AutoShop reuse whitelist.");
        operation = spec.Name;

        // 2. Shared workspace bound to the configured root.
        ReuseWorkspace workspace;
        try
        {
            workspace = new ReuseWorkspace(_config.WorkspaceRoot);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return Fail("workspace_not_configured", "AutoShop workspace root is not usable: " + ex.Message);
        }

        // 3. Typed C# validation of every declared parameter (presence, null, JSON type).
        JsonObject argsObj;
        try
        {
            argsObj = ValidateArguments(arguments, spec);
        }
        catch (AutoShopPathRejectedException ex)
        {
            return Fail("invalid_arguments", ex.Message);
        }

        // 4. Resolve paths through the shared workspace: sources must exist, destinations must be
        //    fresh, not escape the workspace and stay separated from every source.
        var sourceAbs = new List<string>();
        var resolvedDest = (string?)null;
        try
        {
            foreach (var param in spec.Parameters)
            {
                switch (param.Role)
                {
                    case AutoShopParameterRole.ReadDir:
                    {
                        var value = RequireStringValue(argsObj, param.Name);
                        var full = workspace.ResolveReadPath(value);
                        if (!Directory.Exists(full))
                            throw new AutoShopPathRejectedException($"source directory '{param.Name}' does not exist: {value}");
                        argsObj[param.Name] = full;
                        sourceAbs.Add(full);
                        break;
                    }
                    case AutoShopParameterRole.NewPath:
                    {
                        var value = RequireStringValue(argsObj, param.Name);
                        var full = workspace.ResolveNewPath(value);
                        AutoShopWorkspaceGuard.EnsureSeparatedFromSources(full, sourceAbs, param.Name);
                        argsObj[param.Name] = full;
                        resolvedDest ??= full;
                        break;
                    }
                    case AutoShopParameterRole.Basename:
                        AutoShopWorkspaceGuard.ValidateBasename(RequireStringValue(argsObj, param.Name), param.Name);
                        break;
                    case AutoShopParameterRole.Sha256:
                        AutoShopWorkspaceGuard.ValidateSha256(RequireStringValue(argsObj, param.Name), param.Name);
                        break;
                }
            }
        }
        catch (Exception ex) when (ex is AutoShopPathRejectedException or UnauthorizedAccessException or IOException or ArgumentException)
        {
            return Fail("path_rejected", ex.Message);
        }

        // 5. Pre-run configuration gate: the wrapper must exist at an absolute path.
        if (!TryResolveCommand(out string exe, out var argList, out string? commandError, out string? commandDetail))
            return Fail(commandError!, "AutoShop wrapper command is not usable: " + commandDetail);

        // 6. Native gate (fresh, never cached): profile identity + shared doctor fingerprint.
        if (spec.Native)
        {
            var gate = await InspectNativeRuntimeAsync(cancellationToken).ConfigureAwait(false);
            if (!gate.Success)
                return new ReuseResult(false, "unsupported", "Native AutoShop operation is Unsupported: " + gate.Message, gate.Data);
        }

        // 7. Offline-build gate for every mutating operation.
        if (spec.Mutating && !_config.EnableOfflineBuild)
        {
            return Fail("offline_build_disabled",
                $"'{operation}' mutates an AutoShop project; EnableOfflineBuild must be true.");
        }

        // 8. Snapshot ALL source directories (project, before, after, …) before every external run,
        //    including read-only operations.
        var snapshots = new List<ReuseDirectorySnapshot>();
        try
        {
            foreach (var source in sourceAbs)
                snapshots.Add(await workspace.CaptureDirectoryAsync(source, cancellationToken).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or ArgumentException)
        {
            return Fail("path_rejected", "cannot snapshot source: " + ex.Message);
        }

        // 9. Run the wrapper once. No retry, ever.
        var request = new ReuseProcessRequest(exe, argList, workspace.Root, BuildStdinJson(operation, argsObj), null,
            TimeSpan.FromSeconds(_config.TimeoutSeconds > 0 ? _config.TimeoutSeconds : 120),
            _config.MaxOutputBytes > 0 ? _config.MaxOutputBytes : 4 * 1024 * 1024);

        ReuseProcessResult proc;
        try
        {
            proc = await _runner.RunAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException oce)
        {
            // Propagate cancellation, but re-check sources with an independent token first: a
            // killed run that also touched the source must not be silently swallowed.
            var changed = await FindChangedSourcesAsync(workspace, snapshots).ConfigureAwait(false);
            if (changed.Count > 0)
            {
                throw new OperationCanceledException(
                    oce.Message + " | AutoShop source project(s) also changed during the cancelled run: " + string.Join(", ", changed),
                    oce, cancellationToken);
            }
            ExceptionDispatchInfo.Capture(oce).Throw();
            throw; // unreachable
        }
        catch (Exception ex)
        {
            var changed = await FindChangedSourcesAsync(workspace, snapshots).ConfigureAwait(false);
            if (changed.Count > 0)
            {
                throw new AutoShopSourceChangedException(
                    "AutoShop source project(s) changed during the failed run: " + string.Join(", ", changed) +
                    " (underlying error: " + ex.GetType().Name + ": " + ex.Message + ")", ex);
            }
            ExceptionDispatchInfo.Capture(ex).Throw();
            throw; // unreachable
        }

        // 10. Every terminal path re-checks the sources (independent token; never ignored).
        var changedSources = await FindChangedSourcesAsync(workspace, snapshots).ConfigureAwait(false);
        string SourceNote() => changedSources.Count == 0
            ? string.Empty
            : " | WARNING: AutoShop source project(s) changed during the run: " + string.Join(", ", changedSources);

        if (proc.TimedOut || proc.OutputLimitExceeded)
        {
            return new ReuseResult(false, "outcome_unknown",
                (proc.TimedOut
                    ? "AutoShop wrapper exceeded its timeout; build outcome unknown; not retried."
                    : "AutoShop wrapper exceeded the output limit; build outcome unknown; not retried.") + SourceNote(),
                null, OutcomeUnknown: true, NativeCompiled: false);
        }

        if (!TryParseEnvelope(proc.StandardOutput, out var env, out string envelopeError))
        {
            var tail = Truncate(proc.StandardError);
            var detail = $"AutoShop wrapper response rejected ({envelopeError}; exit={proc.ExitCode ?? -1})."
                + (string.IsNullOrEmpty(tail) ? string.Empty : " stderr: " + tail) + SourceNote();
            // Exit code missing (killed without timeout flag) means the state is genuinely unknown.
            return new ReuseResult(false,
                changedSources.Count > 0 ? "source_changed" : "invalid_response",
                detail, null, OutcomeUnknown: proc.ExitCode is null || changedSources.Count > 0, NativeCompiled: false);
        }

        // 11. Envelope consistency (fail closed; a contradictory envelope is untrusted).
        if (env.Success && env.OutcomeUnknown)
        {
            return new ReuseResult(false, "invalid_envelope",
                "Wrapper reported success=true together with outcomeUnknown=true; the response is contradictory and rejected." + SourceNote(),
                env.Data, OutcomeUnknown: true, NativeCompiled: false);
        }
        if (env.NativeCompiled && !spec.CanReportNative)
        {
            return new ReuseResult(false, "invalid_envelope",
                $"Operation '{operation}' is not a native compile operation but reported nativeCompiled=true." + SourceNote(),
                env.Data, OutcomeUnknown: false, NativeCompiled: false);
        }
        if (env.NativeCompiled && !DataClaimsNativeCompiled(env.Data))
        {
            return new ReuseResult(false, "invalid_envelope",
                "Envelope reports nativeCompiled=true but the upstream data does not carry native_compiled=true." + SourceNote(),
                env.Data, OutcomeUnknown: false, NativeCompiled: false);
        }
        if (env.Success && (proc.ExitCode ?? -1) != 0)
        {
            return new ReuseResult(false, "exit_status_mismatch",
                $"Wrapper reported success but exited {proc.ExitCode}." + SourceNote(), env.Data,
                OutcomeUnknown: changedSources.Count > 0, NativeCompiled: false);
        }

        if (!env.Success)
        {
            return new ReuseResult(false, env.Code ?? "upstream_error",
                (env.Message ?? "AutoShop wrapper reported failure") + SourceNote(), env.Data,
                OutcomeUnknown: env.OutcomeUnknown || changedSources.Count > 0, NativeCompiled: false);
        }

        // Success from here on: a changed source invalidates the result for ALL operations
        // (reads too — their output is then provably inconsistent with one snapshot).
        if (changedSources.Count > 0)
        {
            return new ReuseResult(false, "source_changed",
                "An AutoShop source project changed while the wrapper ran; the result cannot be attributed to the snapshotted inputs." + SourceNote(),
                env.Data, OutcomeUnknown: true, NativeCompiled: false);
        }

        // 12. Native compile claims must be backed by the full shared build evidence; structural
        //     (non-compile) native results may succeed with NativeCompiled=false.
        bool finalNative = false;
        if (env.NativeCompiled)
        {
            var rawReport = await ExtractRawCompileReportAsync(operation, env.Data, resolvedDest).ConfigureAwait(false);
            if (rawReport is null)
            {
                return new ReuseResult(false, "build_evidence_failed",
                    $"Operation '{operation}' claims a native compile but no raw upstream compile report is available for independent verification " +
                    "(workflow summaries are not accepted as build evidence).",
                    env.Data, OutcomeUnknown: false, NativeCompiled: false);
            }

            var artifactRoot = resolvedDest ?? workspace.Root;
            var evidence = await ReuseBuildEvidenceVerifier
                .VerifyAsync(Id, rawReport.Value, artifactRoot, cancellationToken)
                .ConfigureAwait(false);

            if (!evidence.Success || !evidence.CompletionObserved)
            {
                return new ReuseResult(false, "build_evidence_failed",
                    "Native build evidence failed closed: " + evidence.Message, env.Data,
                    OutcomeUnknown: false, NativeCompiled: false);
            }

            finalNative = true;
        }

        return new ReuseResult(true, env.Code ?? "ok", env.Message ?? string.Empty, env.Data,
            false, NativeCompiled: finalNative);
    }

    // ----------------------------------------------------------------- native gate

    private async Task<ReuseResult> InspectNativeRuntimeAsync(CancellationToken ct)
    {
        // Profile identity: the configured gate profile must be byte-identical to the upstream
        // profile bundled with the pinned wrapper, so a doctored profile can never lower the gate.
        var worker = _config.AutoShopWorkerPath;
        var profile = _config.AutoShopProfilePath;
        if (string.IsNullOrWhiteSpace(worker) || !Path.IsPathFullyQualified(worker))
            return new ReuseResult(false, "worker_not_configured", "AutoShop worker path must be an absolute, existing file path.");
        if (!File.Exists(worker))
            return new ReuseResult(false, "worker_not_found", "AutoShop wrapper file does not exist: " + worker);
        if (string.IsNullOrWhiteSpace(profile) || !Path.IsPathFullyQualified(profile))
            return new ReuseResult(false, "profile_not_configured", "AutoShop native profile path must be an absolute, existing file path.");
        if (!File.Exists(profile))
            return new ReuseResult(false, "profile_missing", "AutoShop native profile does not exist: " + profile);

        var embeddedProfile = Path.Combine(
            Path.GetDirectoryName(worker)!, "upstream", "src", "autoshop_mcp", "native", "profile.json");
        if (!File.Exists(embeddedProfile))
            return new ReuseResult(false, "embedded_profile_missing",
                "The upstream profile bundled with the wrapper is missing; the fingerprint gate cannot be anchored: " + embeddedProfile);

        string configuredSha;
        string embeddedSha;
        try
        {
            configuredSha = Sha256File(profile);
            embeddedSha = Sha256File(embeddedProfile);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new ReuseResult(false, "profile_unreadable", "AutoShop native profile cannot be read: " + ex.Message);
        }

        if (!string.Equals(configuredSha, embeddedSha, StringComparison.OrdinalIgnoreCase))
        {
            return new ReuseResult(false, "profile_identity_mismatch",
                $"Configured profile ({configuredSha}) is not the upstream-pinned profile ({embeddedSha}) bundled with the wrapper; " +
                "a different profile cannot be used to bypass the vendor-DLL fingerprint gate.");
        }

        // Fresh shared-doctor inspection on every call (no cache).
        return await _inspector.InspectAsync(_config.AutoShopInstallDirectory, profile, ct).ConfigureAwait(false);
    }

    // ----------------------------------------------------------------- arguments

    private static string RequireStringValue(JsonObject obj, string name)
    {
        var node = obj[name];
        if (node is null || node is JsonValue jv && !jv.TryGetValue<string>(out _))
            throw new AutoShopPathRejectedException($"parameter '{name}' must be a non-empty JSON string");
        var text = ((JsonValue)node).GetValue<string>();
        if (string.IsNullOrWhiteSpace(text))
            throw new AutoShopPathRejectedException($"parameter '{name}' must be a non-empty JSON string");
        return text;
    }

    private static JsonObject ValidateArguments(JsonElement arguments, AutoShopOperationSpec spec)
    {
        if (arguments.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
            return new JsonObject();
        if (arguments.ValueKind != JsonValueKind.Object)
            throw new AutoShopPathRejectedException("arguments must be a JSON object");

        var obj = JsonSerializer.Deserialize<JsonObject>(arguments.GetRawText())
            ?? throw new AutoShopPathRejectedException("arguments must be a JSON object");

        // The configured install dir is authoritative; a caller-supplied one is dropped, not used.
        obj.Remove(AutoShopOperationCatalog.StrippedInstallDirParam);

        var declared = new HashSet<string>(StringComparer.Ordinal);
        foreach (var param in spec.Parameters) declared.Add(param.Name);

        var unexpected = new List<string>();
        foreach (var kv in obj)
        {
            if (!declared.Contains(kv.Key)) unexpected.Add(kv.Key);
        }
        if (unexpected.Count > 0)
        {
            unexpected.Sort(StringComparer.Ordinal);
            throw new AutoShopPathRejectedException(
                $"Unknown parameters for '{spec.Name}': {string.Join(", ", unexpected)}.");
        }

        foreach (var param in spec.Parameters)
        {
            // Presence / null. JSON null and absent are both treated as missing.
            if (!obj.TryGetPropertyValue(param.Name, out var value) || value is null)
            {
                if (param.Required)
                    throw new AutoShopPathRejectedException($"missing required parameter '{param.Name}' for operation '{spec.Name}'.");
                continue; // absent/null optional parameter: the wrapper applies its own default
            }

            if (param.Required && value is JsonValue sv && sv.TryGetValue<string>(out var s) && string.IsNullOrEmpty(s)
                && param.Role is AutoShopParameterRole.Text or AutoShopParameterRole.ReadDir
                    or AutoShopParameterRole.NewPath or AutoShopParameterRole.Basename or AutoShopParameterRole.Sha256)
            {
                throw new AutoShopPathRejectedException($"required parameter '{param.Name}' must not be empty.");
            }

            // JSON type by role.
            switch (param.Role)
            {
                case AutoShopParameterRole.Bool:
                    if (value.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False))
                        throw new AutoShopPathRejectedException($"parameter '{param.Name}' must be a JSON boolean.");
                    break;
                case AutoShopParameterRole.Int:
                    if (value is not JsonValue iv || !iv.TryGetValue<int>(out _))
                        throw new AutoShopPathRejectedException($"parameter '{param.Name}' must be a JSON integer.");
                    break;
                case AutoShopParameterRole.Array:
                    if (value is not JsonArray arr || (param.Required && arr.Count == 0))
                        throw new AutoShopPathRejectedException($"parameter '{param.Name}' must be a non-empty JSON array.");
                    break;
                default: // string-typed roles validated on use (paths/basenames/hashes above)
                    if (value.GetValueKind() != JsonValueKind.String)
                        throw new AutoShopPathRejectedException($"parameter '{param.Name}' must be a JSON string.");
                    break;
            }

        }

        return obj;
    }

    // ----------------------------------------------------------------- process command

    /// <summary>
    /// Resolves the wrapper command. The wrapper file must exist at an absolute configured path
    /// (never a normalized empty path). When a Python interpreter is configured it must also be
    /// absolute and present, and the wrapper is passed as <c>-I -B &lt;abs wrapper&gt;</c>.
    /// </summary>
    private bool TryResolveCommand(out string exe, out List<string> argList, out string? errorCode, out string? detail)
    {
        exe = string.Empty;
        argList = new List<string>();
        errorCode = null;
        detail = null;

        var worker = _config.AutoShopWorkerPath;
        if (string.IsNullOrWhiteSpace(worker) || !Path.IsPathFullyQualified(worker))
        {
            errorCode = "worker_not_configured";
            detail = "AutoShopWorkerPath must be an absolute path (no empty-path fallback is allowed).";
            return false;
        }
        if (!File.Exists(worker))
        {
            errorCode = "worker_not_found";
            detail = "AutoShop wrapper file does not exist: " + worker;
            return false;
        }

        var python = _config.PythonExecutablePath;
        if (!string.IsNullOrWhiteSpace(python))
        {
            if (!Path.IsPathFullyQualified(python))
            {
                errorCode = "python_not_configured";
                detail = "PythonExecutablePath must be an absolute path: " + python;
                return false;
            }
            if (!File.Exists(python))
            {
                errorCode = "python_not_found";
                detail = "Python executable does not exist: " + python;
                return false;
            }
            exe = python;
            argList.Add("-I");
            argList.Add("-B");
            argList.Add(worker);
            return true;
        }

        // Standalone worker executable mode (no separate interpreter configured).
        exe = worker;
        return true;
    }

    private string BuildStdinJson(string operation, JsonObject argsObj)
    {
        var root = new JsonObject
        {
            ["operation"] = operation,
            ["arguments"] = argsObj,
            ["installDir"] = _config.AutoShopInstallDirectory ?? string.Empty,
        };
        return root.ToJsonString();
    }

    // ----------------------------------------------------------------- sources

    /// <summary>
    /// Re-verifies every snapshot against its directory on disk using the shared
    /// <see cref="ReuseWorkspace.VerifyAsync"/>. Runs on an independent token (never the caller
    /// cancellation token) so the check also executes on cancelled/failed runs. Returns the names
    /// of directories that changed, vanished or became links; never throws.
    /// </summary>
    private static async Task<List<string>> FindChangedSourcesAsync(ReuseWorkspace workspace, IReadOnlyList<ReuseDirectorySnapshot> snapshots)
    {
        var changed = new List<string>();
        foreach (var snapshot in snapshots)
        {
            try
            {
                await workspace.VerifyAsync(snapshot, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is InvalidOperationException or UnauthorizedAccessException or IOException)
            {
                changed.Add(Path.GetFileName(snapshot.Root.TrimEnd(Path.DirectorySeparatorChar)));
            }
        }
        return changed;
    }

    // ----------------------------------------------------------------- envelope

    private sealed record WrapperEnvelope(
        bool Success, string? Code, string? Message, JsonElement? Data, bool OutcomeUnknown, bool NativeCompiled);

    /// <summary>
    /// Strict parse of the wrapper's single stdout JSON envelope: exact camelCase field set, no
    /// duplicates, no missing fields, correct JSON types, no comments, no trailing commas, no
    /// extra content. Anything else is rejected.
    /// </summary>
    private static bool TryParseEnvelope(string stdout, out WrapperEnvelope envelope, out string error)
    {
        envelope = new WrapperEnvelope(false, null, null, null, false, false);
        error = string.Empty;

        var text = (stdout ?? string.Empty).Trim();
        if (text.Length == 0)
        {
            error = "empty stdout";
            return false;
        }

        JsonDocument doc;
        try
        {
            // Defaults already reject comments and trailing commas; extra content after one value
            // also throws, which enforces "exactly one JSON document on stdout".
            doc = JsonDocument.Parse(text, new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
            });
        }
        catch (JsonException ex)
        {
            error = "stdout is not exactly one JSON document: " + ex.Message;
            return false;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = "stdout JSON must be an object";
                return false;
            }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            JsonElement success = default, code = default, message = default, data = default,
                outcomeUnknown = default, nativeCompiled = default;
            foreach (var property in root.EnumerateObject())
            {
                if (!seen.Add(property.Name))
                {
                    error = $"duplicate envelope field '{property.Name}'";
                    return false;
                }
                switch (property.Name)
                {
                    case "success": success = property.Value; break;
                    case "code": code = property.Value; break;
                    case "message": message = property.Value; break;
                    case "data": data = property.Value; break;
                    case "outcomeUnknown": outcomeUnknown = property.Value; break;
                    case "nativeCompiled": nativeCompiled = property.Value; break;
                    default:
                        error = $"unexpected envelope field '{property.Name}'";
                        return false;
                }
            }

            foreach (var name in AllowedEnvelopeFields)
            {
                if (!seen.Contains(name))
                {
                    error = $"missing envelope field '{name}'";
                    return false;
                }
            }

            if (!TryBool(success, out var successValue) ||
                !TryBool(outcomeUnknown, out var outcomeUnknownValue) ||
                !TryBool(nativeCompiled, out var nativeCompiledValue))
            {
                error = "success/outcomeUnknown/nativeCompiled must be JSON booleans";
                return false;
            }
            if (code.ValueKind != JsonValueKind.String || message.ValueKind != JsonValueKind.String)
            {
                error = "code and message must be JSON strings";
                return false;
            }

            envelope = new WrapperEnvelope(
                successValue,
                code.GetString(),
                message.GetString(),
                data.ValueKind == JsonValueKind.Null ? null : data.Clone(),
                outcomeUnknownValue,
                nativeCompiledValue);
            return true;
        }
    }

    private static bool TryBool(JsonElement element, out bool value)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.True:
                value = true;
                return true;
            case JsonValueKind.False:
                value = false;
                return true;
            default:
                value = false;
                return false;
        }
    }

    private static bool DataClaimsNativeCompiled(JsonElement? data) =>
        data is { } d && d.ValueKind == JsonValueKind.Object &&
        d.TryGetProperty("native_compiled", out var flag) && flag.ValueKind == JsonValueKind.True;

    // ----------------------------------------------------------------- evidence extraction

    /// <summary>
    /// Locates the raw upstream compile report for a native-compile claim, using the actual
    /// upstream field layout (pinned sources):
    /// <list type="bullet">
    /// <item><c>native_compile_copy</c> — the wrapper's <c>data</c> IS the raw
    /// <c>compile_copy</c> report (<c>ok/native_compiled/passes/generated/project/archive/…</c>).</item>
    /// <item><c>ld_to_il_copy</c>/<c>il_to_ld_copy</c> (<c>compiler._convert_copy</c>) — the top-level
    /// report carries only summary fields; the raw compile report lives at
    /// <c>dest/compiled/compile-report.json</c>.</item>
    /// <item><c>symbols_patch_copy</c> (<c>symbols.py</c>) — the raw (re-based) compile report lives
    /// at <c>dest/compile-report.json</c>.</item>
    /// <item><c>project_build_copy</c>/<c>project_convert_all_copy</c> (<c>workflows._pipeline</c>)
    /// — upstream publishes only a stage summary (<c>stages</c>); no raw compile report is retained,
    /// so there is no acceptable evidence and the native claim fails closed.</item>
    /// </list>
    /// </summary>
    private static async Task<JsonElement?> ExtractRawCompileReportAsync(string operation, JsonElement? data, string? destAbs)
    {
        switch (operation)
        {
            case "native_compile_copy":
                return data is { } d && d.ValueKind == JsonValueKind.Object ? d : null;

            case "ld_to_il_copy":
            case "il_to_ld_copy":
                return destAbs is null
                    ? null
                    : await ReadJsonFileAsync(Path.Combine(destAbs, "compiled", "compile-report.json")).ConfigureAwait(false);

            case "symbols_patch_copy":
                return destAbs is null
                    ? null
                    : await ReadJsonFileAsync(Path.Combine(destAbs, "compile-report.json")).ConfigureAwait(false);

            case "project_build_copy":
            case "project_convert_all_copy":
                // Upstream workflow reports embed only stage summaries; the full compile report
                // existed in a temporary directory that is already gone.
                return null;

            default:
                return data is { } f && f.ValueKind == JsonValueKind.Object ? f : null;
        }
    }

    private static async Task<JsonElement?> ReadJsonFileAsync(string path)
    {
        try
        {
            if (!File.Exists(path))
                return null;
            var info = new FileInfo(path);
            if (info.Length <= 0 || info.Length > MaxEvidenceFileBytes)
                return null;
            var bytes = await File.ReadAllBytesAsync(path).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(bytes, new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
            });
            return doc.RootElement.ValueKind == JsonValueKind.Object ? doc.RootElement.Clone() : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // ----------------------------------------------------------------- misc

    private static string Sha256File(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private static string Truncate(string? value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        return value.Length <= StderrTailChars ? value : value.Substring(0, StderrTailChars) + " …[truncated]";
    }

    private static ReuseResult Fail(string code, string message, JsonElement? data = null, bool outcomeUnknown = false)
        => new(false, code, message, data, outcomeUnknown, NativeCompiled: false);
}
