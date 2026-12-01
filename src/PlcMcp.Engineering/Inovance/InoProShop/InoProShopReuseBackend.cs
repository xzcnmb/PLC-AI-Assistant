using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PlcMcp.Engineering.Inovance;

/// <summary>Raised for a rejected/insufficient <c>arguments</c> payload; carries the public result code.</summary>
internal sealed class InoProShopArgumentException : Exception
{
    public InoProShopArgumentException(string code, string message) : base(message)
    {
        Code = code;
    }

    public string Code { get; }
}

/// <summary>
/// Controlled C# adapter for the InoProShop (CODESYS-OEM) single-shot offline driver
/// <c>tools/InoProShopReuse/offline_driver.py</c>. This is the shared-contract backend <c>inoproshop</c>.
/// <para>
/// Design rules enforced here, in C#, before the IDE is ever started:
/// </para>
/// <list type="bullet">
/// <item><b>Static identity lock</b> — the configured absolute executable, its exact version, the
/// <c>--profile</c> value and the driver's SHA-256 must all match (<see cref="DoctorAsync"/>). A missing or
/// mismatched item is reported as Unsupported with an explicit code; nothing is re-hashed to bypass it.</item>
/// <item><b>Operation whitelist</b> — <c>inspect</c>, <c>read_pou</c>, <c>set_pou_code</c>, <c>compile</c>,
/// <c>export</c> only (plus the read-only <c>doctor</c> alias). No arbitrary script, no online/download/force,
/// no attach-to-existing-session entry point.</item>
/// <item><b>Offline-build gate</b> — every whitelisted operation launches the IDE on a working copy, so all of
/// them require <see cref="ReuseConfiguration.EnableOfflineBuild"/>.</item>
/// <item><b>Working copy only</b> — the source <c>.project</c> and its parent directory are never handed to the
/// IDE. Only a fresh <c>dest</c> directory inside the workspace and outside the source is used, the request and
/// result JSON files live inside it, and the source tree is snapshotted before and verified after the run.</item>
/// <item><b>Fail closed</b> — a compile needs verified completion, complete diagnostics, known severities, a
/// consistent <c>errorCount</c> and on-disk artifacts; a timeout or output overflow is <c>OutcomeUnknown</c> and
/// is never retried.</item>
/// </list>
/// <para>
/// <para>
/// Dependencies on the frozen shared types: the process runner is the shared <see cref="ReuseProcessRunner"/>
/// (default when the host passes <c>null</c>) and compile evidence is verified by the shared
/// <see cref="ReuseBuildEvidenceVerifier"/>. Working-copy creation uses the local, contract-shaped
/// <see cref="InoProShopWorkspaceGuard"/> because the shared <c>ReuseWorkspace.CopyDirectoryAsync</c> cannot
/// exclude a nested state root, cannot reject a destination that overlaps the source, and does not verify copy
/// fidelity with a byte-for-byte limit; those three behaviours are mandatory here. The guard mirrors the frozen
/// <c>ReuseWorkspace</c> semantics (absolute anchoring, traversal and reparse-point rejection, snapshots) and can
/// be replaced once the shared type grows an exclusion overload.
/// </para>
/// </summary>
public sealed class InoProShopReuseBackend : IReuseBackend
{
    public const string BackendId = "inoproshop";

    /// <summary>Environment variable the driver reads for the request JSON path (inside the working copy).</summary>
    public const string RequestPathVariable = "PLCMCP_INOPROSHOP_REQUEST";

    /// <summary>Environment variable the driver writes the result JSON to (inside the working copy).</summary>
    public const string ResultPathVariable = "PLCMCP_INOPROSHOP_RESULT";

    public const string RequestFileName = ".plcmcp-inoproshop-request.json";
    public const string ResultFileName = ".plcmcp-inoproshop-result.json";

    private const string ProjectExtension = ".project";
    private const int StderrTailChars = 4000;
    private const int MaxPouPathChars = 1024;
    private const int MaxPouCodeChars = 1024 * 1024;
    private const long HardResultLimitBytes = 8L * 1024 * 1024;

    private static readonly string[] VersionEvidenceKeys =
    {
        "version", "versionEvidence", "driverVersion", "ideVersion", "executableVersion",
    };

    private readonly ReuseConfiguration _config;
    private readonly IReuseProcessRunner? _runner;
    private readonly IInoProShopInstallationInspector _inspector;

    public InoProShopReuseBackend(ReuseConfiguration config, IReuseProcessRunner? runner = null)
        : this(config, runner, new LocalInoProShopInstallationInspector())
    {
    }

    /// <summary>
    /// Adapter seam: lets the host pass the shared <c>ReuseProcessRunner</c> and (once implemented by the
    /// Doctor/Evidence agents) shared inspector implementations without changing this class.
    /// </summary>
    public InoProShopReuseBackend(
        ReuseConfiguration config,
        IReuseProcessRunner? runner,
        IInoProShopInstallationInspector inspector)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _runner = runner ?? new ReuseProcessRunner();
        _inspector = inspector ?? new LocalInoProShopInstallationInspector();
    }

    public string Id => BackendId;

    /// <summary>Read-only: verifies paths, the exact executable version and the driver SHA-256. Never starts the IDE.</summary>
    public Task<ReuseResult> DoctorAsync(CancellationToken cancellationToken = default)
        => _inspector.InspectAsync(_config, cancellationToken);

    public async Task<ReuseResult> ExecuteAsync(
        string operation,
        JsonElement arguments,
        CancellationToken cancellationToken = default)
    {
        // 1. Operation whitelist (fail closed before anything else).
        if (string.IsNullOrWhiteSpace(operation))
            return Fail("operation_rejected", "Operation is required.");

        operation = operation.Trim();

        // The doctor alias is read-only and must stay usable even when the IDE is Unsupported.
        if (string.Equals(operation, InoProShopOperationCatalog.DoctorOperation, StringComparison.OrdinalIgnoreCase))
            return await DoctorAsync(cancellationToken).ConfigureAwait(false);

        if (!InoProShopOperationCatalog.TryGet(operation, out var spec))
        {
            return Fail("operation_rejected",
                $"Operation '{operation}' is not in the InoProShop reuse whitelist ({string.Join(", ", InoProShopOperationCatalog.Names)}).");
        }
        operation = spec.Name;

        // 2. Workspace guard.
        InoProShopWorkspaceGuard guard;
        try
        {
            guard = new InoProShopWorkspaceGuard(_config.WorkspaceRoot);
        }
        catch (InoProShopPathRejectedException ex)
        {
            return Fail("workspace_not_configured", ex.Message);
        }

        // 3. Caller arguments (unknown keys are rejected: nothing is smuggled to the IDE).
        JsonObject callerArgs;
        try
        {
            callerArgs = ToArgumentsObject(arguments);
            ValidateArgumentKeys(callerArgs, spec);
        }
        catch (InoProShopArgumentException ex)
        {
            return Fail(ex.Code, ex.Message);
        }

        // 4. Source project (a .project file inside the workspace) and a fresh, disjoint destination.
        string sourceProject;
        string sourceDirectory;
        string dest;
        string workingProject;
        try
        {
            sourceProject = guard.ResolveReadFile(RequireString(callerArgs, "project", "project_required"));
            if (!string.Equals(Path.GetExtension(sourceProject), ProjectExtension, StringComparison.OrdinalIgnoreCase))
            {
                return Fail("project_not_project_file",
                    $"The source project must be a '{ProjectExtension}' file: {sourceProject}");
            }

            sourceDirectory = Path.GetDirectoryName(sourceProject)!;
            dest = guard.ResolveNewDirectory(RequireString(callerArgs, "dest", "dest_required"), new[] { sourceDirectory });
            workingProject = Path.Combine(dest, Path.GetFileName(sourceProject));
        }
        catch (InoProShopArgumentException ex)
        {
            return Fail(ex.Code, ex.Message);
        }
        catch (InoProShopPathRejectedException ex)
        {
            return Fail("path_rejected", ex.Message);
        }

        // 5. Offline-build gate: every whitelisted operation starts the IDE on a working copy.
        if (!_config.EnableOfflineBuild)
        {
            return Fail("offline_build_disabled",
                $"'{operation}' runs the InoProShop IDE against a working copy; EnableOfflineBuild must be true.");
        }

        // 6. Static identity lock (version + driver SHA-256) before any process starts.
        var doctor = await _inspector.InspectAsync(_config, cancellationToken).ConfigureAwait(false);
        if (!doctor.Success)
        {
            return new ReuseResult(false, doctor.Code,
                "InoProShop is Unsupported for this host: " + doctor.Message, doctor.Data);
        }

        // 7. The host must supply the process runner (shared ReuseProcessRunner).
        if (_runner is null)
        {
            return Fail("runner_not_configured",
                "No IReuseProcessRunner is configured for the InoProShop backend.");
        }

        // 8. Operation-specific arguments (pouPath / code / expectedHash / outputPath).
        JsonObject driverArguments;
        try
        {
            driverArguments = BuildDriverArguments(spec, callerArgs, guard, dest);
        }
        catch (InoProShopArgumentException ex)
        {
            return Fail(ex.Code, ex.Message);
        }
        catch (InoProShopPathRejectedException ex)
        {
            return Fail("path_rejected", ex.Message);
        }

        // 9. Snapshot the source before touching anything.
        IReadOnlyList<string> exclusions;
        ReuseDirectorySnapshot sourceBefore;
        try
        {
            exclusions = guard.BuildExclusions(sourceDirectory, _config.StateRoot);
            sourceBefore = guard.CaptureDirectory(sourceDirectory, exclusions, cancellationToken);
        }
        catch (InoProShopPathRejectedException ex)
        {
            return Fail("source_unreadable", ex.Message);
        }

        // 10. Working copy. A recursive copy of the workspace root itself is never taken: when the project sits
        //     directly in the workspace root only the required project file is copied.
        ReuseDirectorySnapshot workingCopy;
        try
        {
            workingCopy = guard.IsWorkspaceRoot(sourceDirectory)
                ? guard.CopySingleFile(sourceProject, dest, cancellationToken)
                : guard.CopyDirectory(sourceDirectory, dest, exclusions, cancellationToken);
        }
        catch (InoProShopPathRejectedException ex)
        {
            return Fail("working_copy_failed", ex.Message);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Fail("working_copy_failed", "Working copy could not be created: " + ex.Message);
        }

        if (!File.Exists(workingProject))
        {
            return Fail("working_copy_incomplete",
                "The working copy does not contain the project file: " + workingProject);
        }

        // 11. An export target must not collide with a file that was just copied.
        if (spec.RequiresOutputPath && driverArguments["outputPath"] is JsonValue outputValue &&
            outputValue.TryGetValue<string>(out var outputPath) &&
            (File.Exists(outputPath) || Directory.Exists(outputPath)))
        {
            return Fail("output_path_conflict",
                "The export outputPath already exists in the working copy and is never overwritten: " + outputPath);
        }

        // 12. Request JSON inside the working copy (atomically written, never to the source).
        string requestPath = Path.Combine(dest, RequestFileName);
        string resultPath = Path.Combine(dest, ResultFileName);
        var requestDocument = new JsonObject
        {
            ["operation"] = operation,
            ["projectPath"] = workingProject,
            ["arguments"] = driverArguments,
        };

        try
        {
            WriteJsonAtomically(requestPath, requestDocument.ToJsonString());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Fail("request_write_failed", "Cannot write the driver request: " + ex.Message);
        }

        // 13. Launch the IDE on the working copy only. ArgumentList is used deliberately (no raw command line
        //     is composed here); if a specific InoProShop build turns out to need raw quoting, that must be
        //     measured and reported, not guessed.
        int timeoutSeconds = _config.TimeoutSeconds > 0 ? _config.TimeoutSeconds : 120;
        int maxOutputBytes = _config.MaxOutputBytes > 0 ? _config.MaxOutputBytes : 4 * 1024 * 1024;
        string executablePath = Path.GetFullPath(_config.InoProShopExecutablePath ?? string.Empty);
        string driverPath = Path.GetFullPath(_config.InoProShopDriverPath ?? string.Empty);
        string profile = (_config.InoProShopProfile ?? string.Empty).Trim();

        var processRequest = new ReuseProcessRequest(
            ExecutablePath: executablePath,
            Arguments: new List<string>
            {
                "--noUI",
                "--noConsole",
                $"--profile={profile}",
                $"--runscript={driverPath}",
            },
            WorkingDirectory: dest,
            StandardInput: null,
            Environment: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [RequestPathVariable] = requestPath,
                [ResultPathVariable] = resultPath,
            },
            Timeout: TimeSpan.FromSeconds(timeoutSeconds),
            MaxOutputBytes: maxOutputBytes);

        ReuseProcessResult processResult;
        try
        {
            processResult = await _runner.RunAsync(processRequest, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException cancellation)
        {
            try
            {
                bool unchanged = guard.VerifyUnchanged(sourceBefore, sourceDirectory, exclusions, CancellationToken.None);
                cancellation.Data["InoProShop.SourceUnchanged"] = unchanged;
                if (!unchanged)
                    cancellation.Data["InoProShop.SourceIntegrity"] = "The source tree changed while the IDE was running.";
            }
            catch (Exception verificationError)
            {
                cancellation.Data["InoProShop.SourceUnchanged"] = false;
                cancellation.Data["InoProShop.SourceIntegrity"] = verificationError.Message;
            }
            CleanupWorkingCopy(dest);
            throw;
        }
        catch (Exception processError)
        {
            bool unchanged;
            try
            {
                unchanged = guard.VerifyUnchanged(sourceBefore, sourceDirectory, exclusions, CancellationToken.None);
            }
            catch (Exception verificationError)
            {
                throw new InvalidOperationException("Source integrity could not be verified after the InoProShop runner failed.",
                    new AggregateException(processError, verificationError));
            }
            if (!unchanged)
                throw new InvalidOperationException("The source project tree changed while the InoProShop runner failed.", processError);
            throw;
        }

        // Verify every process-runner outcome before timeout, output-limit or invalid-result returns.
        bool sourceUnchanged;
        try
        {
            sourceUnchanged = guard.VerifyUnchanged(sourceBefore, sourceDirectory, exclusions, CancellationToken.None);
        }
        catch (Exception ex)
        {
            return new ReuseResult(false, "source_changed",
                "The source could not be verified after the InoProShop run; outcome unknown: " + ex.Message,
                ComposeData(operation, sourceProject, workingProject, dest, ideLaunched: true, null, null,
                    workingCopy, processResult, sourceUnchanged: null),
                OutcomeUnknown: true);
        }

        if (!sourceUnchanged)
        {
            return new ReuseResult(false, "source_changed",
                "The InoProShop run changed the source project tree; the operation outcome is unknown and the result is rejected.",
                ComposeData(operation, sourceProject, workingProject, dest, ideLaunched: true, null, null,
                    workingCopy, processResult, sourceUnchanged: false),
                OutcomeUnknown: true);
        }

        // 14. Timeout / output overflow: the IDE may or may not have acted -> outcome unknown, never retried.
        if (processResult.TimedOut || processResult.OutputLimitExceeded)
        {
            return new ReuseResult(false, "outcome_unknown",
                processResult.TimedOut
                    ? $"The InoProShop driver exceeded the {timeoutSeconds}s budget; the outcome is unknown and the run is not retried."
                    : "The InoProShop driver exceeded the output limit; the outcome is unknown and the run is not retried.",
                ComposeData(operation, sourceProject, workingProject, dest, ideLaunched: true, null, null,
                    workingCopy, processResult, sourceUnchanged: true),
                OutcomeUnknown: true);
        }

        // 15. Read the driver result strictly (UTF-8 JSON, size-limited, inside the working copy).
        long resultLimit = Math.Min(maxOutputBytes, HardResultLimitBytes);
        if (!TryReadResultFile(resultPath, resultLimit, out var driver, out var readCode, out var readDetail))
        {
            return new ReuseResult(false, readCode,
                $"{readDetail} (exit={processResult.ExitCode?.ToString() ?? "<none>"}).{StderrSuffix(processResult.StandardError)}",
                ComposeData(operation, sourceProject, workingProject, dest, ideLaunched: true, null, null,
                    workingCopy, processResult, sourceUnchanged: true),
                OutcomeUnknown: true);
        }
        // 17. Exit code and reported success must agree (fail closed on a mismatch).
        if (driver.Success && (processResult.ExitCode ?? -1) != 0)
        {
            return new ReuseResult(false, "exit_status_mismatch",
                $"The driver reported success but exited {processResult.ExitCode}.",
                ComposeData(operation, sourceProject, workingProject, dest, ideLaunched: true, driver, null,
                    workingCopy, processResult, sourceUnchanged: true),
                OutcomeUnknown: true);
        }

        // 18. Driver-reported failure is propagated verbatim (its code, its message, its data).
        if (!driver.Success)
        {
            return new ReuseResult(false,
                string.IsNullOrWhiteSpace(driver.Code) ? "driver_error" : driver.Code,
                driver.Message ?? "The InoProShop driver reported failure.",
                ComposeData(operation, sourceProject, workingProject, dest, ideLaunched: true, driver, null,
                    workingCopy, processResult, sourceUnchanged: true),
                OutcomeUnknown: driver.OutcomeUnknown);
        }

        // 19. The driver must prove it opened the working copy (never the user's original project).
        if (!TryGetDriverString(driver.Data, "projectPath", out var reportedProject) ||
            !PathEquals(reportedProject, workingProject))
        {
            return new ReuseResult(false, "result_project_mismatch",
                $"The driver reported projectPath '{reportedProject ?? "<missing>"}' but the working copy is '{workingProject}'.",
                ComposeData(operation, sourceProject, workingProject, dest, ideLaunched: true, driver, null,
                    workingCopy, processResult, sourceUnchanged: true),
                OutcomeUnknown: true);
        }

        // 20. Version evidence is part of the contract ("data 至少包含 operation、实际 projectPath、版本证据").
        if (!HasVersionEvidence(driver.Data))
        {
            return new ReuseResult(false, "result_version_evidence_missing",
                "The driver result does not carry IDE/driver version evidence.",
                ComposeData(operation, sourceProject, workingProject, dest, ideLaunched: true, driver, null,
                    workingCopy, processResult, sourceUnchanged: true),
                OutcomeUnknown: true);
        }

        // 21. Compile: the exit code is not evidence. Verify the report and the artifacts on disk.
        ReuseBuildEvidence? evidence = null;
        bool nativeCompiled = false;
        if (spec.ProducesBuild)
        {
            // The shared, frozen verifier: a rc=0 / success:true envelope is never taken as zero errors.
            evidence = await ReuseBuildEvidenceVerifier
                .VerifyAsync(BackendId, driver.Data, dest, cancellationToken)
                .ConfigureAwait(false);
            if (!evidence.Success)
            {
                // A report that shows real errors is a known failure; an unverifiable report is an unknown outcome.
                bool errorsReported = evidence.ErrorCount is > 0;
                return new ReuseResult(false,
                    errorsReported ? "compile_failed" : "compile_evidence_unverified",
                    evidence.Message,
                    ComposeData(operation, sourceProject, workingProject, dest, ideLaunched: true, driver, evidence,
                        workingCopy, processResult, sourceUnchanged: true),
                    OutcomeUnknown: !errorsReported,
                    NativeCompiled: false);
            }

            // Only a verified compile may claim nativeCompiled=true, and only if the driver agrees.
            nativeCompiled = evidence.CompletionObserved && driver.NativeCompiled;
        }

        return new ReuseResult(true,
            string.IsNullOrWhiteSpace(driver.Code) ? "ok" : driver.Code,
            driver.Message ?? string.Empty,
            ComposeData(operation, sourceProject, workingProject, dest, ideLaunched: true, driver, evidence,
                workingCopy, processResult, sourceUnchanged: true),
            OutcomeUnknown: driver.OutcomeUnknown,
            NativeCompiled: nativeCompiled);
    }

    // ------------------------------------------------------------------ arguments

    private static JsonObject ToArgumentsObject(JsonElement arguments)
    {
        switch (arguments.ValueKind)
        {
            case JsonValueKind.Object:
                return JsonSerializer.Deserialize<JsonObject>(arguments.GetRawText()) ?? new JsonObject();
            case JsonValueKind.Undefined:
            case JsonValueKind.Null:
                throw new InoProShopArgumentException("invalid_arguments",
                    "'arguments' must be a JSON object with 'project' and 'dest'.");
            default:
                throw new InoProShopArgumentException("invalid_arguments", "'arguments' must be a JSON object.");
        }
    }

    /// <summary>Only the keys a given operation actually consumes are accepted.</summary>
    private static void ValidateArgumentKeys(JsonObject arguments, InoProShopOperationSpec spec)
    {
        var allowed = new HashSet<string>(StringComparer.Ordinal) { "project", "dest" };
        if (spec.RequiresPouPath)
            allowed.Add("pouPath");
        if (spec.RequiresPouCode)
        {
            allowed.Add("declaration");
            allowed.Add("implementation");
        }
        if (spec.RequiresExpectedHash)
        {
            allowed.Add("expectedHash");
            allowed.Add("expected_hash");
        }
        if (spec.RequiresOutputPath)
            allowed.Add("outputPath");

        foreach (var pair in arguments)
        {
            if (!allowed.Contains(pair.Key))
            {
                throw new InoProShopArgumentException("invalid_arguments",
                    $"Argument '{pair.Key}' is not accepted for operation '{spec.Name}'.");
            }
        }
    }

    private static JsonObject BuildDriverArguments(
        InoProShopOperationSpec spec,
        JsonObject callerArgs,
        InoProShopWorkspaceGuard guard,
        string workingRoot)
    {
        var arguments = new JsonObject();

        if (spec.RequiresPouPath)
        {
            var pouPath = RequireString(callerArgs, "pouPath", "pou_path_required").Trim();
            if (pouPath.Length > MaxPouPathChars)
                throw new InoProShopArgumentException("pou_path_invalid",
                    $"pouPath exceeds {MaxPouPathChars} characters.");
            if (pouPath.IndexOf('\0') >= 0 || pouPath.IndexOf('\r') >= 0 || pouPath.IndexOf('\n') >= 0)
                throw new InoProShopArgumentException("pou_path_invalid", "pouPath contains control characters.");
            arguments["pouPath"] = pouPath;
        }

        if (spec.RequiresPouCode)
        {
            var declaration = OptionalString(callerArgs, "declaration");
            var implementation = OptionalString(callerArgs, "implementation");
            if (string.IsNullOrWhiteSpace(declaration) && string.IsNullOrWhiteSpace(implementation))
            {
                throw new InoProShopArgumentException("pou_code_required",
                    "set_pou_code requires a 'declaration' and/or an 'implementation' body.");
            }
            if ((declaration?.Length ?? 0) + (implementation?.Length ?? 0) > MaxPouCodeChars)
            {
                throw new InoProShopArgumentException("pou_code_too_large",
                    $"declaration + implementation exceed {MaxPouCodeChars} characters.");
            }
            if (declaration is not null)
                arguments["declaration"] = declaration;
            if (implementation is not null)
                arguments["implementation"] = implementation;
        }

        if (spec.RequiresExpectedHash)
        {
            // Optimistic lock: an edit without the pre-image hash is refused, so a stale POU is never overwritten.
            var expectedHash = OptionalString(callerArgs, "expectedHash") ?? OptionalString(callerArgs, "expected_hash");
            if (string.IsNullOrWhiteSpace(expectedHash))
            {
                throw new InoProShopArgumentException("expected_hash_required",
                    "set_pou_code requires 'expectedHash' (SHA-256 of the current POU content).");
            }

            expectedHash = expectedHash.Trim().ToLowerInvariant();
            if (expectedHash.Length != 64 || !expectedHash.All(Uri.IsHexDigit))
                throw new InoProShopArgumentException("expected_hash_invalid",
                    "'expectedHash' must be a 64-character SHA-256 hex string.");
            arguments["expectedHash"] = expectedHash;
        }

        if (spec.RequiresOutputPath)
        {
            var outputPath = RequireString(callerArgs, "outputPath", "output_path_required");
            // Constrained to the working copy: escapes, traversal and absolute outside paths are rejected here,
            // and the driver is expected to re-check containment itself.
            arguments["outputPath"] = guard.ResolveProjectChild(workingRoot, outputPath);
        }

        return arguments;
    }

    private static string RequireString(JsonObject arguments, string name, string code)
    {
        var value = OptionalString(arguments, name);
        if (string.IsNullOrWhiteSpace(value))
            throw new InoProShopArgumentException(code, $"Argument '{name}' is required.");
        return value;
    }

    private static string? OptionalString(JsonObject arguments, string name) =>
        arguments[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    // ------------------------------------------------------------------ driver result

    private sealed record DriverResult(
        bool Success,
        string? Code,
        string? Message,
        bool OutcomeUnknown,
        bool NativeCompiled,
        JsonElement Data,
        bool HasData);

    private static bool TryReadResultFile(
        string resultPath,
        long limit,
        out DriverResult result,
        out string code,
        out string detail)
    {
        result = null!;
        code = "result_missing";
        detail = "The driver did not write a result file inside the working copy.";

        try
        {
            var info = new FileInfo(resultPath);
            if (!info.Exists)
                return false;

            if ((info.Attributes & FileAttributes.ReparsePoint) == FileAttributes.ReparsePoint)
            {
                code = "result_rejected";
                detail = "The driver result file is a reparse point and is not trusted.";
                return false;
            }

            if (info.Length > limit)
            {
                code = "result_too_large";
                detail = $"The driver result file is {info.Length} bytes, above the {limit} byte limit.";
                return false;
            }

            byte[] bytes = File.ReadAllBytes(resultPath);
            string text;
            try
            {
                // Strict UTF-8: invalid byte sequences are rejected, not silently replaced.
                text = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true)
                    .GetString(bytes);
            }
            catch (DecoderFallbackException)
            {
                code = "result_invalid_utf8";
                detail = "The driver result file is not valid UTF-8.";
                return false;
            }

            if (text.Length > 0 && text[0] == '\uFEFF')
                text = text[1..];

            using var document = JsonDocument.Parse(text, new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = 64,
            });

            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                code = "result_malformed";
                detail = "The driver result must be a JSON object.";
                return false;
            }

            if (!root.TryGetProperty("success", out var successElement) ||
                successElement.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                code = "result_malformed";
                detail = "The driver result has no boolean 'success' field.";
                return false;
            }

            var data = root.TryGetProperty("data", out var dataElement) && dataElement.ValueKind != JsonValueKind.Null
                ? dataElement.Clone()
                : default;

            result = new DriverResult(
                Success: successElement.GetBoolean(),
                Code: GetString(root, "code"),
                Message: GetString(root, "message"),
                OutcomeUnknown: root.TryGetProperty("outcomeUnknown", out var unknown) && unknown.ValueKind == JsonValueKind.True,
                NativeCompiled: root.TryGetProperty("nativeCompiled", out var compiled) && compiled.ValueKind == JsonValueKind.True,
                Data: data,
                HasData: data.ValueKind == JsonValueKind.Object);

            code = "ok";
            detail = string.Empty;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            code = "result_unreadable";
            detail = "The driver result file could not be read: " + ex.Message;
            return false;
        }
        catch (JsonException ex)
        {
            code = "result_malformed";
            detail = "The driver result is not valid JSON: " + ex.Message;
            return false;
        }
    }

    private static bool TryGetDriverString(JsonElement data, string name, out string? value)
    {
        value = null;
        if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty(name, out var element) ||
            element.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        value = element.GetString();
        return !string.IsNullOrWhiteSpace(value);
    }

    private static bool HasVersionEvidence(JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object)
            return false;

        foreach (var key in VersionEvidenceKeys)
        {
            if (!data.TryGetProperty(key, out var element))
                continue;

            if (element.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(element.GetString()))
                return true;
            if (element.ValueKind == JsonValueKind.Object && element.EnumerateObject().Any())
                return true;
        }

        return false;
    }

    private static string? GetString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static bool PathEquals(string? left, string right)
    {
        if (string.IsNullOrWhiteSpace(left))
            return false;

        try
        {
            var comparison = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            var a = Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var b = Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return string.Equals(a, b, comparison);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    // ------------------------------------------------------------------ plumbing

    private static void WriteJsonAtomically(string path, string json)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        var temporary = path + ".tmp";
        File.WriteAllText(temporary, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        File.Move(temporary, path, overwrite: false);
    }

    private static JsonElement ComposeData(
        string operation,
        string sourceProject,
        string workingProject,
        string dest,
        bool ideLaunched,
        DriverResult? driver,
        ReuseBuildEvidence? evidence,
        ReuseDirectorySnapshot workingCopy,
        ReuseProcessResult processResult,
        bool? sourceUnchanged)
    {
        var payload = new JsonObject
        {
            ["backend"] = BackendId,
            ["operation"] = operation,
            ["sourceProject"] = sourceProject,
            ["workingProject"] = workingProject,
            ["dest"] = dest,
            ["ideLaunched"] = ideLaunched,
            ["exitCode"] = processResult.ExitCode,
            ["copiedFiles"] = workingCopy.Files.Count,
            ["workingCopySha256"] = workingCopy.Sha256,
        };

        if (sourceUnchanged.HasValue)
            payload["sourceUnchanged"] = sourceUnchanged.Value;

        if (!string.IsNullOrEmpty(processResult.StandardError))
            payload["stderrPreview"] = Truncate(processResult.StandardError);

        if (driver is not null && driver.HasData)
        {
            payload["driver"] = JsonNode.Parse(driver.Data.GetRawText());
        }

        if (evidence is not null)
        {
            payload["evidence"] = new JsonObject
            {
                ["success"] = evidence.Success,
                ["completionObserved"] = evidence.CompletionObserved,
                ["errorCount"] = evidence.ErrorCount,
                ["message"] = evidence.Message,
                ["diagnostics"] = new JsonArray(evidence.Diagnostics.Select(d => (JsonNode)new JsonObject
                {
                    ["severity"] = d.Severity,
                    ["message"] = d.Message,
                    ["file"] = d.File,
                    ["line"] = d.Line,
                }).ToArray()),
                ["artifacts"] = new JsonArray(evidence.Artifacts.Select(a => (JsonNode)new JsonObject
                {
                    ["relativePath"] = a.RelativePath,
                    ["length"] = a.Length,
                    ["sha256"] = a.Sha256,
                }).ToArray()),
            };
        }

        return JsonSerializer.SerializeToElement(payload);
    }

    private static string StderrSuffix(string? stderr) =>
        string.IsNullOrWhiteSpace(stderr) ? string.Empty : " stderr: " + Truncate(stderr);

    private static string Truncate(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;
        return value.Length <= StderrTailChars ? value : value[..StderrTailChars] + " …[truncated]";
    }

    private static void CleanupWorkingCopy(string dest)
    {
        try
        {
            if (Directory.Exists(dest))
                Directory.Delete(dest, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort: a cancelled run must not mask the cancellation with a cleanup failure.
        }
    }

    private static ReuseResult Fail(string code, string message, JsonElement? data = null, bool outcomeUnknown = false)
        => new(false, code, message, data, outcomeUnknown, NativeCompiled: false);
}
