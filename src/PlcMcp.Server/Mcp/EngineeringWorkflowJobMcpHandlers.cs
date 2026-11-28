using System.Text.Json;
using PlcMcp.Server.Governance;
using PlcMcp.Runtime.Governance;

namespace PlcMcp.Server.Mcp;

internal static class EngineeringWorkflowJobMcpHandlers
{
    private static readonly HashSet<string> SupportedWorkflowKinds = new(StringComparer.Ordinal)
    {
        "run_tests",
        "generate_ladder",
        "generate_st"
    };

    public static async Task<object> StartAsync(
        JsonElement args,
        CancellationToken cancellationToken,
        EngineeringWorkflowJobExecutor executor,
        EngineeringProjectArtifactStore projects,
        IAuditLog audit)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ValidateStartArguments(args);
        string workflowKind = ReadRequiredString(args, "workflowKind", EngineeringWorkflowJobStore.MaxWorkflowKindChars);
        if (!SupportedWorkflowKinds.Contains(workflowKind))
            throw new EngineeringWorkflowJobStoreException("E_JOB_WORKFLOW_UNSUPPORTED", "Only run_tests, generate_ladder, and generate_st jobs are supported.", "workflowKind");

        string projectId = ReadRequiredString(args, "projectId", EngineeringProjectArtifactStore.MaxProjectIdChars);
        string payload = ReadRequiredString(args, "payload", EngineeringWorkflowMcpHandlers.MaxPayloadChars);
        if (!projects.GetArtifacts(projectId).Any(artifact => artifact.Kind == "engineering-project-json"))
            throw new EngineeringProjectStoreException("E_PROJECT_NOT_FOUND", $"Project '{projectId}' must be persisted before starting an engineering workflow job.");

        if (workflowKind is "generate_ladder" or "generate_st")
            EnsureGenerationProjectMatches(payload, projectId);
        else if (workflowKind == "run_tests")
            EnsureSimulationReferenceProjectMatches(payload, projectId);

        string requestId = Guid.NewGuid().ToString("N");
        await audit.AppendAsync(
            "engineering_workflow_job_start_requested",
            projectId,
            "mcp",
            "start",
            new { requestId, workflowKind },
            cancellationToken).ConfigureAwait(false);

        int timeoutMs = args.TryGetProperty("timeoutMs", out JsonElement timeout)
            ? timeout.GetInt32()
            : EngineeringWorkflowJobStore.DefaultTimeoutMs;
        EngineeringWorkflowJob job = executor.Start(workflowKind, projectId, args.GetRawText(), timeoutMs);
        return new
        {
            status = "accepted",
            asynchronous = true,
            requestId,
            job
        };
    }

    public static Task<object> GetStatusAsync(
        JsonElement args,
        CancellationToken cancellationToken,
        EngineeringWorkflowJobExecutor executor)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ValidateExactArguments(args, new[] { "jobId" });
        string jobId = ReadRequiredString(args, "jobId", 64);
        EngineeringWorkflowJobExecutionSnapshot? snapshot = executor.Get(jobId);
        if (snapshot is null)
            return Task.FromResult<object>(new { status = "not_found", jobId });

        JsonElement? response = null;
        if (snapshot.ResponseJson is not null)
        {
            using JsonDocument document = JsonDocument.Parse(snapshot.ResponseJson);
            response = document.RootElement.Clone();
        }

        return Task.FromResult<object>(new
        {
            status = ToStatus(snapshot.Job.State),
            job = snapshot.Job,
            result = response,
            responseSha256 = snapshot.ResponseSha256
        });
    }

    public static async Task<object> CancelAsync(
        JsonElement args,
        CancellationToken cancellationToken,
        EngineeringWorkflowJobExecutor executor,
        IAuditLog audit)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ValidateExactArguments(args, new[] { "jobId" });
        string jobId = ReadRequiredString(args, "jobId", 64);
        EngineeringWorkflowJobExecutionSnapshot? current = executor.Get(jobId);
        if (current is null)
            return new { status = "not_found", jobId };

        await audit.AppendAsync(
            "engineering_workflow_job_cancel_requested",
            current.Job.ProjectId,
            "mcp",
            "cancel",
            new { jobId, workflowKind = current.Job.WorkflowKind, state = ToStatus(current.Job.State) },
            cancellationToken).ConfigureAwait(false);

        EngineeringWorkflowJobExecutionSnapshot cancelled = executor.Cancel(jobId);
        return new { status = ToStatus(cancelled.Job.State), job = cancelled.Job };
    }

    public static async Task<string> ExecuteOperationAsync(
        EngineeringWorkflowJobExecutionContext context,
        CancellationToken cancellationToken,
        EngineeringProjectArtifactStore projects)
    {
        cancellationToken.ThrowIfCancellationRequested();
        context.ReportProgress(5, "Dispatching the bounded offline engineering workflow.");
        using IDisposable commitScope = projects.BeginCommitScope(context.ArtifactCommitGate);
        using JsonDocument invocation = CreateInvocationArguments(context.WorkflowKind, context.ProjectId, context);
        JsonElement args = invocation.RootElement;

        object result = context.WorkflowKind switch
        {
            "run_tests" => await EngineeringWorkflowMcpHandlers.RunTestsAsync(args, cancellationToken, projects).ConfigureAwait(false),
            "generate_ladder" => await EngineeringWorkflowMcpHandlers.GenerateLadderAsync(args, cancellationToken, projects).ConfigureAwait(false),
            "generate_st" => await EngineeringWorkflowMcpHandlers.GenerateStructuredTextAsync(args, cancellationToken, projects).ConfigureAwait(false),
            _ => throw new EngineeringWorkflowJobStoreException("E_JOB_WORKFLOW_UNSUPPORTED", "The stored workflow kind is not supported by this executor.", "workflowKind")
        };

        cancellationToken.ThrowIfCancellationRequested();
        string response = JsonSerializer.Serialize(result, JsonRpc.SerializerOptions);
        context.ReportProgress(95, "Workflow result serialized; final state is being persisted.");
        return response;
    }

    private static JsonDocument CreateInvocationArguments(
        string workflowKind,
        string projectId,
        EngineeringWorkflowJobExecutionContext context)
    {
        using JsonDocument request = ParseJobJson(context.RequestJson, "request");
        JsonElement requestArgs = request.RootElement;
        string payload = ReadRequiredString(requestArgs, "payload", EngineeringWorkflowMcpHandlers.MaxPayloadChars);
        bool artifactReference = workflowKind == "run_tests"
            && EnsureSimulationReferenceProjectMatches(payload, projectId);
        if (workflowKind is "generate_ladder" or "generate_st")
            EnsureGenerationProjectMatches(payload, projectId);

        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            string[] allowed = workflowKind == "run_tests"
                ? ["payload", "level", "reportFormat", "persistReport", "persistResult"]
                : ["payload", "persistArtifact"];
            foreach (JsonProperty property in requestArgs.EnumerateObject())
            {
                if (allowed.Contains(property.Name, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(property.Name);
                    property.Value.WriteTo(writer);
                }
            }

            if (workflowKind == "run_tests"
                && (artifactReference || ReadBoolean(requestArgs, "persistReport") || ReadBoolean(requestArgs, "persistResult")))
            {
                writer.WriteString("projectId", projectId);
            }

            writer.WriteEndObject();
        }

        return JsonDocument.Parse(stream.ToArray(), new JsonDocumentOptions { MaxDepth = 64 });
    }

    private static string ReadRequiredString(JsonElement args, string name, int maxChars)
    {
        if (!args.TryGetProperty(name, out JsonElement value)
            || value.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(value.GetString())
            || value.GetString()!.Length > maxChars)
        {
            throw new EngineeringWorkflowJobStoreException(
                "E_JOB_ARGUMENT",
                $"'{name}' must contain 1..{maxChars} characters.",
                name);
        }

        return value.GetString()!;
    }

    private static bool ReadBoolean(JsonElement args, string name)
        => args.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.True;

    private static void ValidateStartArguments(JsonElement args)
    {
        if (args.ValueKind != JsonValueKind.Object)
            throw new EngineeringWorkflowJobStoreException("E_JOB_ARGUMENT", "Job start arguments must be a JSON object.", "arguments");

        string workflowKind = ReadRequiredString(args, "workflowKind", EngineeringWorkflowJobStore.MaxWorkflowKindChars);
        var allowed = new HashSet<string>(StringComparer.Ordinal)
        {
            "workflowKind", "projectId", "payload", "timeoutMs"
        };
        if (args.TryGetProperty("timeoutMs", out JsonElement timeout)
            && (timeout.ValueKind != JsonValueKind.Number || !timeout.TryGetInt32(out int milliseconds)
                || milliseconds is < 1 or > EngineeringWorkflowJobStore.MaximumTimeoutMs))
            throw new EngineeringWorkflowJobStoreException("E_JOB_TIMEOUT", $"'timeoutMs' must be an integer within 1..{EngineeringWorkflowJobStore.MaximumTimeoutMs}.", "timeoutMs");
        if (workflowKind == "run_tests")
        {
            allowed.UnionWith(["level", "reportFormat", "persistReport", "persistResult"]);
            if (args.TryGetProperty("level", out JsonElement level)
                && (level.ValueKind != JsonValueKind.Number || !level.TryGetInt32(out int levelValue) || levelValue is < 0 or > 1))
                throw new EngineeringWorkflowJobStoreException("E_JOB_ARGUMENT", "'level' must be 0 or 1.", "level");
            if (args.TryGetProperty("reportFormat", out JsonElement reportFormat)
                && (reportFormat.ValueKind != JsonValueKind.String
                    || reportFormat.GetString() is not ("none" or "json" or "markdown" or "html")))
                throw new EngineeringWorkflowJobStoreException("E_JOB_ARGUMENT", "'reportFormat' must be one of none, json, markdown, or html.", "reportFormat");
        }
        else
        {
            allowed.Add("persistArtifact");
        }

        foreach (JsonProperty property in args.EnumerateObject())
        {
            if (!allowed.Contains(property.Name))
                throw new EngineeringWorkflowJobStoreException("E_JOB_ARGUMENT_UNKNOWN", $"Unknown job start argument '{property.Name}'.", property.Name);
        }

        foreach (string name in new[] { "persistReport", "persistResult", "persistArtifact" })
        {
            if (args.TryGetProperty(name, out JsonElement value)
                && value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new EngineeringWorkflowJobStoreException("E_JOB_ARGUMENT", $"'{name}' must be a boolean.", name);
        }
    }

    private static void ValidateExactArguments(JsonElement args, IEnumerable<string> allowed)
    {
        if (args.ValueKind != JsonValueKind.Object)
            throw new EngineeringWorkflowJobStoreException("E_JOB_ARGUMENT", "Job arguments must be a JSON object.", "arguments");
        var allowedSet = allowed is IReadOnlySet<string> set
            ? set
            : new HashSet<string>(allowed, StringComparer.Ordinal);
        foreach (JsonProperty property in args.EnumerateObject())
        {
            if (!allowedSet.Contains(property.Name))
                throw new EngineeringWorkflowJobStoreException("E_JOB_ARGUMENT_UNKNOWN", $"Unknown job argument '{property.Name}'.", property.Name);
        }
    }

    private static void EnsureGenerationProjectMatches(string payload, string expectedProjectId)
    {
        using JsonDocument document = ParseJobJson(payload);
        if (!document.RootElement.TryGetProperty("project", out JsonElement project)
            || project.ValueKind != JsonValueKind.Object
            || !project.TryGetProperty("projectId", out JsonElement projectIdElement)
            || projectIdElement.ValueKind != JsonValueKind.String
            || !string.Equals(projectIdElement.GetString(), expectedProjectId, StringComparison.Ordinal))
        {
            throw new EngineeringWorkflowJobStoreException(
                "E_JOB_PROJECT_MISMATCH",
                "The projectId in the generation payload must match the job projectId.",
                "projectId");
        }
    }

    private static bool EnsureSimulationReferenceProjectMatches(string payload, string expectedProjectId)
    {
        using JsonDocument document = ParseJobJson(payload);
        JsonElement root = document.RootElement;
        if (!root.TryGetProperty("projectId", out _) && !root.TryGetProperty("programArtifactId", out _))
            return false;
        if (!root.TryGetProperty("projectId", out JsonElement id)
            || id.ValueKind != JsonValueKind.String
            || !string.Equals(id.GetString(), expectedProjectId, StringComparison.Ordinal))
            throw new EngineeringWorkflowJobStoreException(
                "E_JOB_PROJECT_MISMATCH", "The referenced projectId must match the job projectId.", "projectId");
        if (!root.TryGetProperty("programArtifactId", out JsonElement artifactId)
            || artifactId.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(artifactId.GetString())
            || artifactId.GetString()!.Length > 256
            || artifactId.GetString()!.Any(character => !char.IsAsciiLetterOrDigit(character) && character != '-'))
            throw new EngineeringWorkflowJobStoreException(
                "E_JOB_REFERENCE", "A bounded catalog programArtifactId is required for an artifact reference.", "payload.programArtifactId");
        string[] allowed = ["projectId", "programArtifactId", "scenario", "testedRequirementIds"];
        if (root.EnumerateObject().Any(property => !allowed.Contains(property.Name, StringComparer.Ordinal))
            || root.EnumerateObject().GroupBy(property => property.Name, StringComparer.Ordinal).Any(group => group.Count() > 1))
            throw new EngineeringWorkflowJobStoreException(
                "E_JOB_REFERENCE", "Artifact references accept only unique reference and scenario fields; inline overrides are prohibited.", "payload");
        return true;
    }

    private static JsonDocument ParseJobJson(string json, string path = "payload")
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 64 });
        }
        catch (JsonException)
        {
            throw new EngineeringWorkflowJobStoreException(
                "E_JOB_PAYLOAD_JSON", "Job input must contain valid JSON within the maximum nesting depth of 64.", path);
        }
        if (document.RootElement.ValueKind == JsonValueKind.Object) return document;
        document.Dispose();
        throw new EngineeringWorkflowJobStoreException(
            "E_JOB_PAYLOAD_SCHEMA", "Job input must contain a JSON object.", path);
    }

    private static string ToStatus(EngineeringWorkflowJobState state)
        => state == EngineeringWorkflowJobState.TimedOut ? "timed_out" : state.ToString().ToLowerInvariant();

}
