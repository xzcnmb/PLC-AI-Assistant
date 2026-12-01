using System.Text.Json;
using PlcMcp.Engineering.Inovance;

namespace PlcMcp.Server.Mcp;

/// <summary>
/// InoVance offline engineering reuse tools (AutoShop/H3U community CLI wrapper + InoProShop
/// single-shot offline driver), added in docs/inovance-reuse-contracts.md §MCP 接线.
/// <para>
/// Registration is strictly opt-in: nothing is exposed unless
/// <see cref="Governance.ServerGovernanceServices.InovanceReuse"/> is non-null, which only happens
/// when an explicit <c>--inovance-reuse-config &lt;json&gt;</c> file was supplied. The four tools are
/// a thin, validating front door onto <c>ReuseJobService</c>: every job is queued and executed by
/// the backend outside the MCP call, so no tool call ever waits for a native IDE and no tool call
/// can reach a PLC. Operation whitelists stay owned by the backends/wrappers (fail-closed); this
/// layer only enforces the frozen backend ids, identifier/argument hygiene and the hard refusal of
/// online / download / force / run-stop / arbitrary-code surfaces.
/// </para>
/// </summary>
public sealed partial class McpToolRouter
{
    private const string InovanceReuseNotConfiguredMessage =
        "InoVance offline reuse backends are not configured; pass --inovance-reuse-config <json> to opt in.";

    /// <summary>Frozen backend ids of docs/inovance-reuse-contracts.md (no other backend may be named).</summary>
    private static readonly string[] InovanceReuseBackendIds = { "autoshop-h3u", "inoproshop" };

    /// <summary>
    /// Operations that must never be routable, whatever a backend catalog says: this server only
    /// exposes offline engineering copies. Names are matched exactly (lowercase) after normalization
    /// so that legitimate operations such as <c>project_build_copy</c> are unaffected.
    /// </summary>
    private static readonly HashSet<string> InovanceReuseForbiddenOperations = new(StringComparer.Ordinal)
    {
        "download", "upload", "online", "force", "force_write", "run", "stop", "start", "reset",
        "serve", "server", "native_probe", "probe_native", "attach", "connect", "session",
        "exec", "execute", "eval", "script", "python", "shell", "cmd", "powershell", "write_tag"
    };

    private const int InovanceReuseMaxOperationLength = 64;
    private const int InovanceReuseMaxJobIdLength = 64;
    private const int InovanceReuseMaxArgumentsBytes = 64 * 1024;

    /// <summary>
    /// Registers the InoVance offline reuse tools. Called from <c>RegisterTools</c> (main router
    /// partial); a no-op unless the reuse configuration was explicitly provided.
    /// </summary>
    private void RegisterInovanceReuseTools()
    {
        if (_governance.InovanceReuse is null)
        {
            return;
        }

        Register(
            name: "plc_inovance_submit",
            description: "Queues one InoVance OFFLINE engineering job on an explicitly configured reuse backend "
                + "('autoshop-h3u' = community AutoShop/H3U CLI wrapper, 'inoproshop' = InoProShop single-shot offline driver) "
                + "and returns immediately with jobId, state and pollWith=plc_inovance_get_job; the MCP call never waits for the "
                + "native IDE and never blocks on a compile. Operation names are the frozen backend whitelists "
                + "(e.g. project_inspect, il_read, project_search, project_xref, project_audit, project_diff, project_export, "
                + "il_patch_copy, il_batch_patch_copy, package_project, native_compile_copy, ld_to_il_copy, il_to_ld_copy, "
                + "symbols_read, symbols_patch_copy, project_build_copy, project_convert_all_copy, or 'doctor' for the read-only "
                + "runtime/fingerprint inspection). Every mutating operation writes a FRESH working copy inside the configured "
                + "workspace; the source project is never modified. Native vendor DLL/IDE behaviour is gated by the exact IDE "
                + "version, file fingerprints and build-evidence verification, so a missing or mismatched installation fails "
                + "closed as Unsupported instead of being bypassed; results are IDE-call evidence only. No PLC connection, no "
                + "online mode, no download/upload, no force, no RUN/STOP and no arbitrary script/code are exposed, and none of "
                + "these tools has been validated against physical devices.",
            readOnly: false,
            destructive: false,
            schema: new
            {
                type = "object",
                properties = new
                {
                    backend = new
                    {
                        type = "string",
                        @enum = InovanceReuseBackendIds,
                        description = "Configured offline backend id: 'autoshop-h3u' (AutoShop/H3U community CLI wrapper) or 'inoproshop' (InoProShop offline driver). Any other id is rejected."
                    },
                    operation = new
                    {
                        type = "string",
                        description = "Frozen operation name of the selected backend, lowercase letters/digits/underscore, or 'doctor'. Validated again by the backend against its own whitelist; online/download/force/run-stop/arbitrary-code names are never routed."
                    },
                    arguments = new
                    {
                        type = "object",
                        description = "Operation arguments as a JSON object (optional, defaults to {}). Validated field by field by the backend against the frozen operation spec: paths must resolve inside the configured workspace and new-copy destinations must not exist yet. No arbitrary path, script, code or extra field is accepted."
                    }
                },
                required = new[] { "backend", "operation" }
            },
            handler: HandleInovanceReuseSubmitAsync);

        Register(
            name: "plc_inovance_get_job",
            description: "Reads the state, timestamps and result (success/code/message/data, outcomeUnknown, nativeCompiled) of a "
                + "previously submitted InoVance OFFLINE reuse job. Read-only: it never starts an IDE, never re-runs a job and never "
                + "touches a PLC; a job whose outcome is unknown after a timeout stays unknown and is not retried automatically.",
            readOnly: true,
            destructive: false,
            schema: new
            {
                type = "object",
                properties = new
                {
                    jobId = new
                    {
                        type = "string",
                        description = "Job identifier returned by plc_inovance_submit (server-issued: letters, digits, '-' and '_' only)."
                    }
                },
                required = new[] { "jobId" }
            },
            handler: HandleInovanceReuseGetJobAsync);

        Register(
            name: "plc_inovance_cancel_job",
            description: "Requests cancellation of a queued or running InoVance OFFLINE reuse job and returns the observed job state. "
                + "Cancellation is not a rollback: a cancelled or timed-out job is never retried automatically and any partial working "
                + "copy or evidence stays on disk for inspection. Offline only - no IDE is started by this call, no PLC is contacted and "
                + "no force/online action is possible.",
            readOnly: false,
            destructive: false,
            schema: new
            {
                type = "object",
                properties = new
                {
                    jobId = new
                    {
                        type = "string",
                        description = "Job identifier returned by plc_inovance_submit (server-issued: letters, digits, '-' and '_' only)."
                    }
                },
                required = new[] { "jobId" }
            },
            handler: HandleInovanceReuseCancelJobAsync);

        Register(
            name: "plc_inovance_list_jobs",
            description: "Lists the InoVance OFFLINE reuse jobs known to this server (jobId, backend, operation, state, timestamps) in "
                + "creation order. Read-only: it never starts an IDE, never re-runs a job and never touches a PLC; states are job "
                + "bookkeeping, not hardware evidence.",
            readOnly: true,
            destructive: false,
            schema: new
            {
                type = "object",
                properties = new { },
                required = Array.Empty<string>()
            },
            handler: HandleInovanceReuseListJobsAsync);
    }

    private async Task<object> HandleInovanceReuseSubmitAsync(JsonElement args, CancellationToken cancellationToken)
    {
        var jobs = _governance.InovanceReuse ?? throw new NotSupportedException(InovanceReuseNotConfiguredMessage);
        RejectUnknownInovanceReuseParameters(args, "backend", "operation", "arguments");
        string backend = RequireInovanceReuseBackend(args);
        string operation = RequireInovanceReuseOperation(args);
        JsonElement operationArguments = ReadInovanceReuseOperationArguments(args);

        ReuseJobInfo job = await jobs.SubmitAsync(backend, operation, operationArguments, cancellationToken)
            .ConfigureAwait(false);

        return new
        {
            jobId = job.JobId,
            backend = job.Backend,
            operation = job.Operation,
            state = job.State,
            createdAt = job.CreatedAt,
            completedAt = job.CompletedAt,
            result = job.Result,
            pollWith = "plc_inovance_get_job",
            note = "Queued asynchronously: this call never waits for a native IDE or a PLC. Poll plc_inovance_get_job; "
                + "an unknown outcome after a timeout is not retried automatically."
        };
    }

    private async Task<object> HandleInovanceReuseGetJobAsync(JsonElement args, CancellationToken cancellationToken)
    {
        var jobs = _governance.InovanceReuse ?? throw new NotSupportedException(InovanceReuseNotConfiguredMessage);
        RejectUnknownInovanceReuseParameters(args, "jobId", "job_id");
        string jobId = RequireInovanceReuseJobId(args);

        ReuseJobInfo job = await jobs.GetAsync(jobId, cancellationToken).ConfigureAwait(false)
            ?? throw new KeyNotFoundException("Job not found.");

        return ProjectInovanceReuseJob(job);
    }

    private async Task<object> HandleInovanceReuseCancelJobAsync(JsonElement args, CancellationToken cancellationToken)
    {
        var jobs = _governance.InovanceReuse ?? throw new NotSupportedException(InovanceReuseNotConfiguredMessage);
        RejectUnknownInovanceReuseParameters(args, "jobId", "job_id");
        string jobId = RequireInovanceReuseJobId(args);

        ReuseJobInfo job = await jobs.CancelAsync(jobId, cancellationToken).ConfigureAwait(false)
            ?? throw new KeyNotFoundException("Job not found.");

        return ProjectInovanceReuseJob(job);
    }

    private async Task<object> HandleInovanceReuseListJobsAsync(JsonElement args, CancellationToken cancellationToken)
    {
        var jobs = _governance.InovanceReuse ?? throw new NotSupportedException(InovanceReuseNotConfiguredMessage);
        RejectUnknownInovanceReuseParameters(args);

        IReadOnlyList<ReuseJobInfo> list = await jobs.ListAsync(cancellationToken).ConfigureAwait(false);
        return new
        {
            count = list.Count,
            jobs = list.Select(ProjectInovanceReuseJob).ToArray()
        };
    }

    private static object ProjectInovanceReuseJob(ReuseJobInfo job) => new
    {
        jobId = job.JobId,
        backend = job.Backend,
        operation = job.Operation,
        state = job.State,
        createdAt = job.CreatedAt,
        completedAt = job.CompletedAt,
        result = job.Result
    };

    /// <summary>
    /// Strict top-level parameter check: only the documented names (camelCase plus the snake_case
    /// alias used elsewhere in this router) are accepted, so a caller cannot smuggle a path, an
    /// install directory or a flag through an unexpected field.
    /// </summary>
    private static void RejectUnknownInovanceReuseParameters(JsonElement args, params string[] allowedNames)
    {
        if (args.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException("Tool arguments must be a JSON object.");
        }

        foreach (JsonProperty property in args.EnumerateObject())
        {
            bool allowed = false;
            foreach (string name in allowedNames)
            {
                if (string.Equals(name, property.Name, StringComparison.Ordinal))
                {
                    allowed = true;
                    break;
                }
            }

            if (!allowed)
            {
                string expected = allowedNames.Length == 0
                    ? "no parameters are accepted"
                    : "allowed parameters: " + string.Join(", ", allowedNames);
                throw new ArgumentException($"Unknown parameter '{property.Name}' ({expected}).");
            }
        }
    }

    /// <summary>Frozen backend id only; the id is echoed back normalized, never as a path or command.</summary>
    private static string RequireInovanceReuseBackend(JsonElement args)
    {
        string raw = RequireString(args, "backend");
        string backend = raw.Trim().ToLowerInvariant();
        if (!InovanceReuseBackendIds.Contains(backend, StringComparer.Ordinal))
        {
            throw new ArgumentException(
                "Parameter 'backend' must be one of: " + string.Join(", ", InovanceReuseBackendIds) + ".");
        }

        return backend;
    }

    /// <summary>
    /// Operation name hygiene plus the hard refusal list. The authoritative whitelist stays in the
    /// backend/wrapper (fail-closed); this layer guarantees that no online/download/force/run-stop/
    /// arbitrary-code name can even reach it.
    /// </summary>
    private static string RequireInovanceReuseOperation(JsonElement args)
    {
        string raw = RequireString(args, "operation");
        string operation = raw.Trim().ToLowerInvariant();
        if (operation.Length > InovanceReuseMaxOperationLength)
        {
            throw new ArgumentException(
                $"Parameter 'operation' must be at most {InovanceReuseMaxOperationLength} characters.");
        }

        foreach (char c in operation)
        {
            bool valid = (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '_';
            if (!valid)
            {
                throw new ArgumentException(
                    "Parameter 'operation' must contain only lowercase letters, digits and underscores (for example 'project_inspect' or 'doctor').");
            }
        }

        if (InovanceReuseForbiddenOperations.Contains(operation))
        {
            throw new ArgumentException(
                $"Operation '{operation}' is not available: this server only routes offline engineering-copy operations. "
                + "Online, download/upload, force, RUN/STOP and arbitrary code/script operations are never exposed.");
        }

        return operation;
    }

    /// <summary>
    /// Optional 'arguments' object handed to the backend unchanged. Only type and size are enforced
    /// here; path containment and per-operation field rules belong to the backend workspace guard.
    /// </summary>
    private static JsonElement ReadInovanceReuseOperationArguments(JsonElement args)
    {
        if (args.ValueKind != JsonValueKind.Object ||
            !args.TryGetProperty("arguments", out JsonElement value) ||
            value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return EmptyInovanceReuseArguments();
        }

        if (value.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException("Parameter 'arguments' must be a JSON object of operation arguments.");
        }

        if (value.GetRawText().Length > InovanceReuseMaxArgumentsBytes)
        {
            throw new ArgumentException(
                $"Parameter 'arguments' is too large (maximum {InovanceReuseMaxArgumentsBytes} characters of JSON).");
        }

        return value.Clone();
    }

    private static JsonElement EmptyInovanceReuseArguments()
    {
        using var document = JsonDocument.Parse("{}");
        return document.RootElement.Clone();
    }

    /// <summary>
    /// Server-issued job identifier only: bounded length and an identifier charset, which rejects
    /// separators, drive letters, dots and control characters before any state-store lookup.
    /// </summary>
    private static string RequireInovanceReuseJobId(JsonElement args)
    {
        string raw = RequireString(args, "jobId", "job_id");
        string jobId = raw.Trim();
        if (jobId.Length == 0 || jobId.Length > InovanceReuseMaxJobIdLength)
        {
            throw new ArgumentException(
                $"Parameter 'jobId' must be 1 to {InovanceReuseMaxJobIdLength} characters long.");
        }

        foreach (char c in jobId)
        {
            bool valid = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '-' || c == '_';
            if (!valid)
            {
                throw new ArgumentException(
                    "Parameter 'jobId' must be a server-issued job identifier (letters, digits, '-' and '_' only).");
            }
        }

        return jobId;
    }
}
