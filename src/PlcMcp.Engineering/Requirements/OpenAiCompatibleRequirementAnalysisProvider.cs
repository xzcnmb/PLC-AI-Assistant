using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using PlcMcp.Engineering.Domain;

namespace PlcMcp.Engineering.Requirements;

/// <summary>
/// Configuration for <see cref="OpenAiCompatibleRequirementAnalysisProvider"/>.
/// Disabled by default so callers must explicitly opt in before any outbound HTTP call is allowed.
/// </summary>
public sealed record OpenAiCompatibleRequirementProviderOptions
{
    public const int DefaultTimeoutSeconds = 30;
    public const int MaximumTimeoutSeconds = 300;
    public const int DefaultMaxRequestBytes = 160 * 1024;
    public const int MaximumAllowedRequestBytes = 512 * 1024;
    public const int DefaultMaxResponseBytes = 256 * 1024;
    public const int MaximumAllowedResponseBytes = 1024 * 1024;
    public const int DefaultMaxProposalChars = 128 * 1024;
    public const int MaximumAllowedProposalChars = 512 * 1024;
    public const int DefaultMaxOutputTokens = 4096;
    public const int MaximumAllowedOutputTokens = 16_384;
    public const int DefaultMaxItemsPerCollection = 128;
    public const int MaximumAllowedItemsPerCollection = 512;
    public const int DefaultMaxTextFieldLength = 4096;
    public const int DefaultMaxJsonDepth = 32;
    public const int MaxMetadataFieldLength = 256;
    public const int MaxConfirmedAddressSymbolLength = 256;

    public bool Enabled { get; init; }
    public string? Endpoint { get; init; }
    public string? Model { get; init; }
    public string? ApiKey { get; init; }
    public bool AllowEmptyApiKey { get; init; }
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(DefaultTimeoutSeconds);
    public int MaxRequestBytes { get; init; } = DefaultMaxRequestBytes;
    public int MaxResponseBytes { get; init; } = DefaultMaxResponseBytes;
    public int MaxProposalChars { get; init; } = DefaultMaxProposalChars;
    public int MaxOutputTokens { get; init; } = DefaultMaxOutputTokens;
    public double Temperature { get; init; }
    public int MaxItemsPerCollection { get; init; } = DefaultMaxItemsPerCollection;
    public int MaxTextFieldLength { get; init; } = DefaultMaxTextFieldLength;
    public int MaxJsonDepth { get; init; } = DefaultMaxJsonDepth;
    public bool UseJsonObjectResponseFormat { get; init; } = true;

    /// <summary>
    /// Builds opt-in provider options from environment variables (<c>PLC_MCP_LLM_*</c>).
    /// Remains disabled unless <c>PLC_MCP_LLM_ENABLED</c> is explicitly <c>true</c> or <c>1</c>.
    /// </summary>
    public static OpenAiCompatibleRequirementProviderOptions FromEnvironment(
        Func<string, string?>? getEnvironmentVariable = null)
    {
        var read = getEnvironmentVariable ?? Environment.GetEnvironmentVariable;
        bool enabled = ParseBooleanFlag(read("PLC_MCP_LLM_ENABLED"));
        bool allowEmptyApiKey = ParseBooleanFlag(read("PLC_MCP_LLM_ALLOW_EMPTY_API_KEY"));

        TimeSpan timeout = TimeSpan.FromSeconds(DefaultTimeoutSeconds);
        string? rawTimeout = read("PLC_MCP_LLM_TIMEOUT_SECONDS");
        if (!string.IsNullOrWhiteSpace(rawTimeout))
        {
            if (!int.TryParse(rawTimeout.Trim(), out int seconds))
                throw new ArgumentException("PLC_MCP_LLM_TIMEOUT_SECONDS must be an integer number of seconds.");
            timeout = TimeSpan.FromSeconds(seconds);
        }

        return new OpenAiCompatibleRequirementProviderOptions
        {
            Enabled = enabled,
            Endpoint = read("PLC_MCP_LLM_ENDPOINT"),
            Model = read("PLC_MCP_LLM_MODEL"),
            ApiKey = read("PLC_MCP_LLM_API_KEY"),
            AllowEmptyApiKey = allowEmptyApiKey,
            Timeout = timeout
        };
    }

    /// <summary>
    /// Validates options and resolves the normalized OpenAI-compatible chat completions endpoint URI.
    /// </summary>
    public Uri ValidateAndResolveEndpoint()
    {
        if (!Enabled)
            throw new InvalidOperationException("OpenAI-compatible requirement provider is disabled. Set Enabled = true to opt in.");

        if (string.IsNullOrWhiteSpace(Endpoint))
            throw new InvalidOperationException("OpenAI-compatible requirement provider Endpoint is required.");

        string rawEndpoint = Endpoint.Trim();
        if (!Uri.TryCreate(rawEndpoint, UriKind.Absolute, out Uri? parsedUri) ||
            (parsedUri.Scheme != Uri.UriSchemeHttp && parsedUri.Scheme != Uri.UriSchemeHttps))
        {
            throw new InvalidOperationException("OpenAI-compatible requirement provider Endpoint must be an absolute http or https URI.");
        }

        if (parsedUri.Scheme == Uri.UriSchemeHttp && !parsedUri.IsLoopback)
        {
            throw new InvalidOperationException("OpenAI-compatible requirement provider Endpoint must use https for remote hosts; http is permitted only for loopback addresses.");
        }

        if (!string.IsNullOrEmpty(parsedUri.UserInfo))
            throw new InvalidOperationException("OpenAI-compatible requirement provider Endpoint must not include embedded credentials.");

        if (string.IsNullOrWhiteSpace(Model))
            throw new InvalidOperationException("OpenAI-compatible requirement provider Model is required.");

        string trimmedModel = Model.Trim();
        if (trimmedModel.Length > 256 || ContainsControlCharacters(trimmedModel))
            throw new InvalidOperationException("OpenAI-compatible requirement provider Model is invalid.");

        if (!AllowEmptyApiKey && string.IsNullOrWhiteSpace(ApiKey))
            throw new InvalidOperationException("OpenAI-compatible requirement provider ApiKey is required unless AllowEmptyApiKey is true.");

        if (!string.IsNullOrEmpty(ApiKey) && ContainsControlCharacters(ApiKey))
            throw new InvalidOperationException("OpenAI-compatible requirement provider ApiKey contains invalid control characters.");

        if (Timeout <= TimeSpan.Zero || Timeout > TimeSpan.FromSeconds(MaximumTimeoutSeconds))
            throw new ArgumentOutOfRangeException(nameof(Timeout), Timeout, $"Timeout must be greater than zero and at most {MaximumTimeoutSeconds} seconds.");

        if (MaxRequestBytes <= 0 || MaxRequestBytes > MaximumAllowedRequestBytes)
            throw new ArgumentOutOfRangeException(nameof(MaxRequestBytes), MaxRequestBytes, $"MaxRequestBytes must be within 1..{MaximumAllowedRequestBytes}.");

        if (MaxResponseBytes <= 0 || MaxResponseBytes > MaximumAllowedResponseBytes)
            throw new ArgumentOutOfRangeException(nameof(MaxResponseBytes), MaxResponseBytes, $"MaxResponseBytes must be within 1..{MaximumAllowedResponseBytes}.");

        if (MaxProposalChars <= 0 || MaxProposalChars > MaximumAllowedProposalChars)
            throw new ArgumentOutOfRangeException(nameof(MaxProposalChars), MaxProposalChars, $"MaxProposalChars must be within 1..{MaximumAllowedProposalChars}.");

        if (MaxOutputTokens <= 0 || MaxOutputTokens > MaximumAllowedOutputTokens)
            throw new ArgumentOutOfRangeException(nameof(MaxOutputTokens), MaxOutputTokens, $"MaxOutputTokens must be within 1..{MaximumAllowedOutputTokens}.");

        if (double.IsNaN(Temperature) || double.IsInfinity(Temperature) || Temperature < 0.0 || Temperature > 2.0)
            throw new ArgumentOutOfRangeException(nameof(Temperature), Temperature, "Temperature must be finite and within 0.0..2.0.");

        if (MaxItemsPerCollection <= 0 || MaxItemsPerCollection > MaximumAllowedItemsPerCollection)
            throw new ArgumentOutOfRangeException(nameof(MaxItemsPerCollection), MaxItemsPerCollection, $"MaxItemsPerCollection must be within 1..{MaximumAllowedItemsPerCollection}.");

        if (MaxTextFieldLength <= 0 || MaxTextFieldLength > RequirementAnalyzer.MaximumSourceTextLength)
            throw new ArgumentOutOfRangeException(nameof(MaxTextFieldLength), MaxTextFieldLength, $"MaxTextFieldLength must be within 1..{RequirementAnalyzer.MaximumSourceTextLength}.");

        if (MaxJsonDepth < 8 || MaxJsonDepth > 64)
            throw new ArgumentOutOfRangeException(nameof(MaxJsonDepth), MaxJsonDepth, "MaxJsonDepth must be within 8..64.");

        var builder = new UriBuilder(parsedUri);
        string path = builder.Path.TrimEnd('/');
        if (!path.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
            builder.Path = string.IsNullOrEmpty(path) ? "/chat/completions" : $"{path}/chat/completions";
        else
            builder.Path = path;

        return builder.Uri;
    }

    private static bool ParseBooleanFlag(string? value) =>
        !string.IsNullOrWhiteSpace(value) &&
        (string.Equals(value.Trim(), "true", StringComparison.OrdinalIgnoreCase) ||
         string.Equals(value.Trim(), "1", StringComparison.Ordinal));

    private static bool ContainsControlCharacters(string value)
    {
        foreach (char ch in value)
        {
            if (char.IsControl(ch))
                return true;
        }
        return false;
    }
}

/// <summary>
/// Opt-in OpenAI-compatible HTTP implementation of <see cref="IRequirementAnalysisProvider"/>.
/// Produces structured <see cref="RequirementAnalysisProposal"/> data only, enforces bounded I/O and parsing,
/// and never infers physical hardware addresses or vendor mappings; <see cref="RequirementAnalyzer"/> remains authoritative.
/// </summary>
public sealed class OpenAiCompatibleRequirementAnalysisProvider : IRequirementAnalysisProvider, IDisposable
{
    public const string PromptVersion = "plc-req-analysis.v1";

    public const string SystemPrompt = """
        PromptVersion: plc-req-analysis.v1
        Role: Offline PLC engineering requirement structuring assistant.
        Task: Convert the user's requirement request JSON into a single valid JSON object matching RequirementAnalysisProposal.

        Output rules:
        1. Return valid JSON ONLY. Do not output prose, explanations, or extra JSON fields outside the schema.
        2. Top-level camelCase properties:
           - description: string or null
           - requirements: array of { id, title, description, sourceText, category, priority, preconditions, trigger, expectedBehavior, failureBehavior, acceptanceCriteria, assumptions, unresolvedQuestions }
           - variables: array of { symbol, displayName, description, dataType, direction, address, deviceId, initialValue, retain, comment, sourceRequirementIds, vendorMapping, safetyClassification }
           - devices: array of { id, name, kind, commandVariables, feedbackVariables, timeoutMs, interlockIds, faultVariable, manualAllowed, vendorExtensions }
           - stateMachines: array of { id, name, initialStateId, states: [{ id, name, entryActions, duringActions, exitActions, isFault }], transitions: [{ id, fromStateId, toStateId, condition, priority, timeoutMs, failureBehavior }], powerLossPolicy, manualAutoConstraint }
           - interlocks: array of { id, name, condition, inhibitActions, sourceRequirementIds }
           - alarms: array of { id, name, trigger, message, requiresReset, resetCondition, sourceRequirementIds }
           - clarificationQuestions: array of strings
        3. Allowed enum strings only:
           - category: Sequence | Interlock | Alarm | Manual | Auto | SafetyRelated | Timing | Communication
           - dataType: Bool | Int16 | UInt16 | Int32 | UInt32 | Real | Double | String
           - direction: Input | Output | Internal | InOut
           - kind: Motor | Cylinder | Sensor | Valve | Conveyor | RobotHandshake | VisionStation | BarcodeReader | ServoAxis | Alarm | Generic

        Hard engineering and safety constraints:
        - NEVER infer, guess, or assign physical I/O or hardware addresses. Every variable "address" MUST be null.
        - NEVER generate vendor-specific mappings, register layouts, vendor blocks, or extensions. "vendorMapping" and "vendorExtensions" MUST be empty objects {}.
        - NEVER invent PLC CPU models, rack/slot layouts, IDE versions, or claim native compilation/certification.
        - Copy an exact verbatim phrase from the request "sourceText" into each requirement's "sourceText" when possible.
        - If safety-related intent appears (e.g., emergency stop, E-stop, safety gate/door, light curtain, protective stop, safety relay), set category to "SafetyRelated", mark relevant variable safetyClassification as safety-related, and add a clarificationQuestion noting qualified safety engineering review is required.
        - Record missing parameters (e.g., physical addresses, CPU/IDE details, unstated timeouts, reset conditions) in clarificationQuestions instead of guessing.
        """;

    private readonly OpenAiCompatibleRequirementProviderOptions _options;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly JsonSerializerOptions _proposalJsonOptions;
    private bool _disposed;

    public OpenAiCompatibleRequirementAnalysisProvider(OpenAiCompatibleRequirementProviderOptions options)
        : this(options, CreateOwnedHttpClient())
    {
        _ownsHttpClient = true;
    }

    public OpenAiCompatibleRequirementAnalysisProvider(
        OpenAiCompatibleRequirementProviderOptions options,
        HttpMessageHandler messageHandler,
        bool disposeHandler = false)
        : this(options, CreateOwnedHttpClient(messageHandler ?? throw new ArgumentNullException(nameof(messageHandler)), disposeHandler))
    {
        _ownsHttpClient = true;
    }

    public OpenAiCompatibleRequirementAnalysisProvider(
        OpenAiCompatibleRequirementProviderOptions options,
        HttpClient httpClient)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _proposalJsonOptions = CreateProposalSerializerOptions(options.MaxJsonDepth);
    }

    public OpenAiCompatibleRequirementProviderOptions Options => _options;

    public async Task<RequirementAnalysisProposal> ProposeAsync(
        RequirementAnalysisRequest request,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        Uri endpointUri = _options.ValidateAndResolveEndpoint();

        string sourceText = request.SourceText?.Trim() ?? string.Empty;
        if (sourceText.Length == 0)
            throw new ArgumentException("Requirement text is required.", nameof(request));
        if (sourceText.Length > RequirementAnalyzer.MaximumSourceTextLength)
            throw new ArgumentException($"Requirement text exceeds the {RequirementAnalyzer.MaximumSourceTextLength} character limit.", nameof(request));
        if (request.TaskCycleMs is <= 0)
            throw new ArgumentException("TaskCycleMs must be positive when provided.", nameof(request));

        string requestJson = BuildChatCompletionsRequestJson(request with { SourceText = sourceText });
        int requestByteCount = Encoding.UTF8.GetByteCount(requestJson);
        if (requestByteCount > _options.MaxRequestBytes)
            throw new ArgumentException($"Serialized request payload ({requestByteCount} bytes) exceeds the {_options.MaxRequestBytes} byte limit.", nameof(request));

        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, endpointUri)
        {
            Content = new StringContent(requestJson, Encoding.UTF8, "application/json")
        };
        httpRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (!string.IsNullOrWhiteSpace(_options.ApiKey))
            httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _options.ApiKey.Trim());

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(_options.Timeout);

        byte[] responseBytes;
        try
        {
            using HttpResponseMessage response = await _httpClient
                .SendAsync(httpRequest, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token)
                .ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                throw new HttpRequestException(
                    $"OpenAI-compatible requirement provider returned HTTP {(int)response.StatusCode} ({response.ReasonPhrase}).",
                    inner: null,
                    response.StatusCode);
            }

            responseBytes = await ReadBoundedBytesAsync(response.Content, _options.MaxResponseBytes, timeoutCts.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
        catch (OperationCanceledException ex) when (timeoutCts.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"OpenAI-compatible requirement provider timed out after {_options.Timeout.TotalSeconds:0.###}s.",
                ex);
        }

        string proposalJson = ExtractProposalJsonFromEnvelope(responseBytes);
        return ParseAndSanitizeProposal(proposalJson);
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        if (_ownsHttpClient)
            _httpClient.Dispose();
    }

    private string BuildChatCompletionsRequestJson(RequirementAnalysisRequest request)
    {
        var userPayload = new
        {
            promptVersion = PromptVersion,
            sourceText = request.SourceText,
            projectId = CleanBoundedMetadata(request.ProjectId, nameof(request.ProjectId)),
            projectName = CleanBoundedMetadata(request.ProjectName, nameof(request.ProjectName)),
            vendor = request.Vendor?.ToString(),
            productLine = CleanBoundedMetadata(request.ProductLine, nameof(request.ProductLine)),
            cpuModel = CleanBoundedMetadata(request.CpuModel, nameof(request.CpuModel)),
            engineeringSoftwareName = CleanBoundedMetadata(request.EngineeringSoftwareName, nameof(request.EngineeringSoftwareName)),
            engineeringSoftwareVersion = CleanBoundedMetadata(request.EngineeringSoftwareVersion, nameof(request.EngineeringSoftwareVersion)),
            taskCycleMs = request.TaskCycleMs,
            confirmedAddressSymbols = CollectBoundedAddressSymbolKeys(request.ConfirmedAddresses)
        };

        string userJson = JsonSerializer.Serialize(userPayload, EngineeringJson.Options);
        var messages = new[]
        {
            new ChatMessage("system", SystemPrompt),
            new ChatMessage("user", userJson)
        };

        var payload = new ChatCompletionsRequest(
            Model: _options.Model!.Trim(),
            Temperature: _options.Temperature,
            MaxTokens: _options.MaxOutputTokens,
            ResponseFormat: _options.UseJsonObjectResponseFormat ? new ResponseFormatObject("json_object") : null,
            Messages: messages);

        return JsonSerializer.Serialize(payload, RequestSerializerOptions);
    }

    private static string? CleanBoundedMetadata(string? value, string fieldName)
    {
        string? cleaned = Clean(value);
        if (cleaned is not null && cleaned.Length > OpenAiCompatibleRequirementProviderOptions.MaxMetadataFieldLength)
        {
            throw new ArgumentException(
                $"{fieldName} length ({cleaned.Length} chars) exceeds the {OpenAiCompatibleRequirementProviderOptions.MaxMetadataFieldLength} character limit.",
                nameof(value));
        }
        return cleaned;
    }

    private string[]? CollectBoundedAddressSymbolKeys(IReadOnlyDictionary<string, string>? confirmedAddresses)
    {
        if (confirmedAddresses is null || confirmedAddresses.Count == 0)
            return null;

        var symbols = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string rawKey in confirmedAddresses.Keys)
        {
            string? key = Clean(rawKey);
            if (key is null)
                continue;

            if (key.Length > OpenAiCompatibleRequirementProviderOptions.MaxConfirmedAddressSymbolLength)
            {
                throw new ArgumentException(
                    $"Confirmed address symbol length ({key.Length} chars) exceeds the {OpenAiCompatibleRequirementProviderOptions.MaxConfirmedAddressSymbolLength} character limit.",
                    nameof(confirmedAddresses));
            }

            if (seen.Add(key))
            {
                if (symbols.Count >= _options.MaxItemsPerCollection)
                {
                    throw new ArgumentException(
                        $"Confirmed address symbol count exceeds the {_options.MaxItemsPerCollection} item limit.",
                        nameof(confirmedAddresses));
                }

                symbols.Add(key);
            }
        }

        return symbols.Count == 0 ? null : symbols.ToArray();
    }

    private static async Task<byte[]> ReadBoundedBytesAsync(
        HttpContent content,
        int maxBytes,
        CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength is long contentLength && contentLength > maxBytes)
            throw new InvalidDataException($"Provider HTTP response Content-Length ({contentLength} bytes) exceeds the {maxBytes} byte limit.");

        await using Stream stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var bufferStream = new MemoryStream();
        byte[] chunk = new byte[8192];

        while (true)
        {
            int bytesRead = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
            if (bytesRead == 0)
                break;

            if (bufferStream.Length + bytesRead > maxBytes)
                throw new InvalidDataException($"Provider HTTP response body exceeded the {maxBytes} byte limit.");

            bufferStream.Write(chunk, 0, bytesRead);
        }

        return bufferStream.ToArray();
    }

    private string ExtractProposalJsonFromEnvelope(byte[] responseBytes)
    {
        if (responseBytes.Length == 0)
            throw new InvalidDataException("Provider returned an empty HTTP response body.");

        JsonDocument envelope;
        try
        {
            envelope = JsonDocument.Parse(responseBytes, new JsonDocumentOptions
            {
                MaxDepth = _options.MaxJsonDepth,
                CommentHandling = JsonCommentHandling.Disallow,
                AllowTrailingCommas = false
            });
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("Provider returned malformed JSON in the HTTP response envelope.", ex);
        }

        using (envelope)
        {
            if (envelope.RootElement.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("Provider HTTP response JSON root must be an object.");

            if (!envelope.RootElement.TryGetProperty("choices", out JsonElement choices) ||
                choices.ValueKind != JsonValueKind.Array ||
                choices.GetArrayLength() == 0)
            {
                throw new InvalidDataException("Provider HTTP response did not include a non-empty 'choices' array.");
            }

            JsonElement firstChoice = choices[0];
            if (firstChoice.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("Provider HTTP response 'choices[0]' must be an object.");

            if (firstChoice.TryGetProperty("finish_reason", out JsonElement finishReasonElement) &&
                finishReasonElement.ValueKind == JsonValueKind.String)
            {
                string? finishReason = finishReasonElement.GetString();
                if (string.Equals(finishReason, "length", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Provider response was truncated (finish_reason=length).");
                if (string.Equals(finishReason, "content_filter", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Provider response was blocked by content filtering (finish_reason=content_filter).");
            }

            if (!firstChoice.TryGetProperty("message", out JsonElement messageElement) ||
                messageElement.ValueKind != JsonValueKind.Object ||
                !messageElement.TryGetProperty("content", out JsonElement contentElement))
            {
                throw new InvalidDataException("Provider HTTP response 'choices[0].message.content' is missing.");
            }

            string rawContent = ExtractMessageText(contentElement);
            string unwrapped = UnwrapJsonCodeFence(rawContent);
            if (string.IsNullOrWhiteSpace(unwrapped))
                throw new InvalidDataException("Provider returned empty requirement proposal content.");

            if (unwrapped.Length > _options.MaxProposalChars)
                throw new InvalidDataException($"Provider proposal content ({unwrapped.Length} chars) exceeds the {_options.MaxProposalChars} character limit.");

            return unwrapped;
        }
    }

    private string ExtractMessageText(JsonElement contentElement)
    {
        if (contentElement.ValueKind == JsonValueKind.String)
        {
            string value = contentElement.GetString() ?? string.Empty;
            if (value.Length > _options.MaxProposalChars + 32)
                throw new InvalidDataException($"Provider message content exceeds the {_options.MaxProposalChars} character limit.");
            return value;
        }

        if (contentElement.ValueKind == JsonValueKind.Array)
        {
            var sb = new StringBuilder();
            int partCount = 0;
            foreach (JsonElement part in contentElement.EnumerateArray())
            {
                partCount++;
                if (partCount > _options.MaxItemsPerCollection)
                    throw new InvalidDataException("Provider message content contains too many parts.");

                if (part.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException("Provider message content array items must be objects.");

                if (part.TryGetProperty("type", out JsonElement typeElement) &&
                    typeElement.ValueKind == JsonValueKind.String &&
                    !string.Equals(typeElement.GetString(), "text", StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException($"Unsupported provider message content part type '{typeElement.GetString()}'.");
                }

                if (!part.TryGetProperty("text", out JsonElement textElement) ||
                    textElement.ValueKind != JsonValueKind.String)
                {
                    throw new InvalidDataException("Provider message text part is missing a string 'text' property.");
                }

                string segment = textElement.GetString() ?? string.Empty;
                if (sb.Length + segment.Length > _options.MaxProposalChars + 32)
                    throw new InvalidDataException($"Provider message content exceeds the {_options.MaxProposalChars} character limit.");

                sb.Append(segment);
            }

            return sb.ToString();
        }

        throw new InvalidDataException("Provider HTTP response 'choices[0].message.content' must be a string or text-part array.");
    }

    private static string UnwrapJsonCodeFence(string rawContent)
    {
        string trimmed = rawContent.Trim();
        if (!trimmed.StartsWith("```", StringComparison.Ordinal))
            return trimmed;

        int firstNewLine = trimmed.IndexOf('\n');
        int lastFence = trimmed.LastIndexOf("```", StringComparison.Ordinal);
        if (firstNewLine < 0 || lastFence <= firstNewLine)
            throw new InvalidDataException("Provider returned an unclosed markdown code fence.");

        string fenceHeader = trimmed[3..firstNewLine].Trim();
        if (fenceHeader.Length > 0 && !string.Equals(fenceHeader, "json", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Unsupported code fence language '{fenceHeader}' in provider response.");

        string trailing = trimmed[(lastFence + 3)..].Trim();
        if (trailing.Length > 0)
            throw new InvalidDataException("Provider returned unexpected trailing text after the JSON code fence.");

        return trimmed[(firstNewLine + 1)..lastFence].Trim();
    }

    private RequirementAnalysisProposal ParseAndSanitizeProposal(string proposalJson)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(proposalJson, new JsonDocumentOptions
            {
                MaxDepth = _options.MaxJsonDepth,
                CommentHandling = JsonCommentHandling.Disallow,
                AllowTrailingCommas = false
            });

            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("Provider proposal JSON root must be an object.");

            EngineeringSchemaValidationResult schema = EngineeringJsonSchemaValidator.Validate(
                EngineeringSchemaKind.RequirementAnalysisProposal,
                doc.RootElement);
            if (!schema.Passed)
            {
                EngineeringSchemaDiagnostic first = schema.Diagnostics[0];
                throw new InvalidDataException($"Provider proposal failed schema validation ({first.Code}) at '{first.Path}'.");
            }
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("Provider proposal content is not valid JSON.", ex);
        }

        ProposalDto? dto;
        try
        {
            dto = JsonSerializer.Deserialize<ProposalDto>(proposalJson, _proposalJsonOptions);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("Provider proposal JSON does not match the RequirementAnalysisProposal schema.", ex);
        }

        if (dto is null)
            throw new InvalidDataException("Provider proposal deserialized to null.");

        var requirements = SanitizeCollection(dto.Requirements, "requirements", SanitizeRequirement);
        var variables = SanitizeCollection(dto.Variables, "variables", SanitizeVariable);
        var devices = SanitizeCollection(dto.Devices, "devices", SanitizeDevice);
        var stateMachines = SanitizeCollection(dto.StateMachines, "stateMachines", SanitizeStateMachine);
        var interlocks = SanitizeCollection(dto.Interlocks, "interlocks", SanitizeInterlock);
        var alarms = SanitizeCollection(dto.Alarms, "alarms", SanitizeAlarm);
        var questions = SanitizeStringList(dto.ClarificationQuestions, "clarificationQuestions");
        string? description = BoundOptionalText(dto.Description, "description", _options.MaxTextFieldLength);

        return new RequirementAnalysisProposal(
            Requirements: requirements,
            Variables: variables,
            Devices: devices,
            StateMachines: stateMachines,
            Interlocks: interlocks,
            Alarms: alarms,
            ClarificationQuestions: questions,
            Description: description);
    }

    private IReadOnlyList<T> SanitizeCollection<T>(
        IReadOnlyList<T?>? items,
        string path,
        Func<T, int, T> sanitizeItem) where T : class
    {
        if (items is null || items.Count == 0)
            return Array.Empty<T>();

        if (items.Count > _options.MaxItemsPerCollection)
            throw new InvalidDataException($"Provider '{path}' count ({items.Count}) exceeds the {_options.MaxItemsPerCollection} item limit.");

        var result = new List<T>(items.Count);
        for (int i = 0; i < items.Count; i++)
        {
            T? item = items[i];
            if (item is null)
                continue;
            result.Add(sanitizeItem(item, i));
        }

        return result;
    }

    private EngineeringRequirement SanitizeRequirement(EngineeringRequirement item, int index)
    {
        string path = $"requirements[{index}]";
        return new EngineeringRequirement
        {
            Id = BoundOptionalText(item.Id, $"{path}.id", 128) ?? string.Empty,
            Title = BoundOptionalText(item.Title, $"{path}.title", _options.MaxTextFieldLength) ?? string.Empty,
            Description = BoundOptionalText(item.Description, $"{path}.description", _options.MaxTextFieldLength) ?? string.Empty,
            SourceText = BoundOptionalText(item.SourceText, $"{path}.sourceText", RequirementAnalyzer.MaximumSourceTextLength) ?? string.Empty,
            Category = item.Category,
            Priority = item.Priority,
            Preconditions = SanitizeStringList(item.Preconditions, $"{path}.preconditions"),
            Trigger = BoundOptionalText(item.Trigger, $"{path}.trigger", _options.MaxTextFieldLength),
            ExpectedBehavior = BoundOptionalText(item.ExpectedBehavior, $"{path}.expectedBehavior", _options.MaxTextFieldLength) ?? string.Empty,
            FailureBehavior = BoundOptionalText(item.FailureBehavior, $"{path}.failureBehavior", _options.MaxTextFieldLength),
            AcceptanceCriteria = SanitizeStringList(item.AcceptanceCriteria, $"{path}.acceptanceCriteria"),
            Assumptions = SanitizeStringList(item.Assumptions, $"{path}.assumptions"),
            UnresolvedQuestions = SanitizeStringList(item.UnresolvedQuestions, $"{path}.unresolvedQuestions"),
            // TraceLinks are generated authoritatively by RequirementAnalyzer.
            TraceLinks = Array.Empty<string>()
        };
    }

    private EngineeringVariable SanitizeVariable(EngineeringVariable item, int index)
    {
        string path = $"variables[{index}]";
        if (item.InitialValue is { ValueKind: JsonValueKind.Object or JsonValueKind.Array })
            throw new InvalidDataException($"Provider '{path}.initialValue' must be a scalar value or null.");

        return new EngineeringVariable
        {
            Symbol = BoundOptionalText(item.Symbol, $"{path}.symbol", 256) ?? string.Empty,
            DisplayName = BoundOptionalText(item.DisplayName, $"{path}.displayName", _options.MaxTextFieldLength),
            Description = BoundOptionalText(item.Description, $"{path}.description", _options.MaxTextFieldLength),
            DataType = item.DataType,
            Direction = item.Direction,
            // Hardware addresses must never be inferred by the LLM provider; RequirementAnalyzer binds ConfirmedAddresses.
            Address = null,
            DeviceId = BoundOptionalText(item.DeviceId, $"{path}.deviceId", 128),
            InitialValue = item.InitialValue,
            Retain = item.Retain,
            Comment = BoundOptionalText(item.Comment, $"{path}.comment", _options.MaxTextFieldLength),
            SourceRequirementIds = SanitizeStringList(item.SourceRequirementIds, $"{path}.sourceRequirementIds"),
            // Vendor mappings must never be inferred by the LLM provider.
            VendorMapping = new Dictionary<string, string>(StringComparer.Ordinal),
            SafetyClassification = BoundOptionalText(item.SafetyClassification, $"{path}.safetyClassification", 256) ?? "普通控制"
        };
    }

    private EngineeringDevice SanitizeDevice(EngineeringDevice item, int index)
    {
        string path = $"devices[{index}]";
        return new EngineeringDevice
        {
            Id = BoundOptionalText(item.Id, $"{path}.id", 128) ?? string.Empty,
            Name = BoundOptionalText(item.Name, $"{path}.name", _options.MaxTextFieldLength) ?? string.Empty,
            Kind = item.Kind,
            CommandVariables = SanitizeStringList(item.CommandVariables, $"{path}.commandVariables"),
            FeedbackVariables = SanitizeStringList(item.FeedbackVariables, $"{path}.feedbackVariables"),
            TimeoutMs = item.TimeoutMs,
            InterlockIds = SanitizeStringList(item.InterlockIds, $"{path}.interlockIds"),
            FaultVariable = BoundOptionalText(item.FaultVariable, $"{path}.faultVariable", 256),
            ManualAllowed = item.ManualAllowed,
            // Vendor extensions must never be inferred by the LLM provider.
            VendorExtensions = new Dictionary<string, string>(StringComparer.Ordinal)
        };
    }

    private StateMachine SanitizeStateMachine(StateMachine item, int index)
    {
        string path = $"stateMachines[{index}]";
        var states = SanitizeCollection(item.States, $"{path}.states", (state, sIdx) => new StateDefinition
        {
            Id = BoundOptionalText(state.Id, $"{path}.states[{sIdx}].id", 128) ?? string.Empty,
            Name = BoundOptionalText(state.Name, $"{path}.states[{sIdx}].name", _options.MaxTextFieldLength) ?? string.Empty,
            EntryActions = SanitizeStringList(state.EntryActions, $"{path}.states[{sIdx}].entryActions"),
            DuringActions = SanitizeStringList(state.DuringActions, $"{path}.states[{sIdx}].duringActions"),
            ExitActions = SanitizeStringList(state.ExitActions, $"{path}.states[{sIdx}].exitActions"),
            IsFault = state.IsFault
        });

        var transitions = SanitizeCollection(item.Transitions, $"{path}.transitions", (transition, tIdx) => new StateTransition
        {
            Id = BoundOptionalText(transition.Id, $"{path}.transitions[{tIdx}].id", 128) ?? string.Empty,
            FromStateId = BoundOptionalText(transition.FromStateId, $"{path}.transitions[{tIdx}].fromStateId", 128) ?? string.Empty,
            ToStateId = BoundOptionalText(transition.ToStateId, $"{path}.transitions[{tIdx}].toStateId", 128) ?? string.Empty,
            Condition = BoundOptionalText(transition.Condition, $"{path}.transitions[{tIdx}].condition", _options.MaxTextFieldLength) ?? string.Empty,
            Priority = transition.Priority,
            TimeoutMs = transition.TimeoutMs,
            FailureBehavior = BoundOptionalText(transition.FailureBehavior, $"{path}.transitions[{tIdx}].failureBehavior", _options.MaxTextFieldLength)
        });

        return new StateMachine
        {
            Id = BoundOptionalText(item.Id, $"{path}.id", 128) ?? string.Empty,
            Name = BoundOptionalText(item.Name, $"{path}.name", _options.MaxTextFieldLength) ?? string.Empty,
            InitialStateId = BoundOptionalText(item.InitialStateId, $"{path}.initialStateId", 128) ?? string.Empty,
            States = states,
            Transitions = transitions,
            PowerLossPolicy = BoundOptionalText(item.PowerLossPolicy, $"{path}.powerLossPolicy", _options.MaxTextFieldLength),
            ManualAutoConstraint = BoundOptionalText(item.ManualAutoConstraint, $"{path}.manualAutoConstraint", _options.MaxTextFieldLength)
        };
    }

    private InterlockDefinition SanitizeInterlock(InterlockDefinition item, int index)
    {
        string path = $"interlocks[{index}]";
        return new InterlockDefinition
        {
            Id = BoundOptionalText(item.Id, $"{path}.id", 128) ?? string.Empty,
            Name = BoundOptionalText(item.Name, $"{path}.name", _options.MaxTextFieldLength) ?? string.Empty,
            Condition = BoundOptionalText(item.Condition, $"{path}.condition", _options.MaxTextFieldLength) ?? string.Empty,
            InhibitActions = SanitizeStringList(item.InhibitActions, $"{path}.inhibitActions"),
            SourceRequirementIds = SanitizeStringList(item.SourceRequirementIds, $"{path}.sourceRequirementIds")
        };
    }

    private AlarmDefinition SanitizeAlarm(AlarmDefinition item, int index)
    {
        string path = $"alarms[{index}]";
        return new AlarmDefinition
        {
            Id = BoundOptionalText(item.Id, $"{path}.id", 128) ?? string.Empty,
            Name = BoundOptionalText(item.Name, $"{path}.name", _options.MaxTextFieldLength) ?? string.Empty,
            Trigger = BoundOptionalText(item.Trigger, $"{path}.trigger", _options.MaxTextFieldLength) ?? string.Empty,
            Message = BoundOptionalText(item.Message, $"{path}.message", _options.MaxTextFieldLength) ?? string.Empty,
            RequiresReset = item.RequiresReset,
            ResetCondition = BoundOptionalText(item.ResetCondition, $"{path}.resetCondition", _options.MaxTextFieldLength),
            SourceRequirementIds = SanitizeStringList(item.SourceRequirementIds, $"{path}.sourceRequirementIds")
        };
    }

    private IReadOnlyList<string> SanitizeStringList(IEnumerable<string?>? values, string path)
    {
        if (values is null)
            return Array.Empty<string>();

        var result = new List<string>();
        int count = 0;
        foreach (string? raw in values)
        {
            count++;
            if (count > _options.MaxItemsPerCollection)
                throw new InvalidDataException($"Provider '{path}' count exceeds the {_options.MaxItemsPerCollection} item limit.");

            string? cleaned = BoundOptionalText(raw, $"{path}[{count - 1}]", _options.MaxTextFieldLength);
            if (cleaned is not null)
                result.Add(cleaned);
        }

        return result;
    }

    private static string? BoundOptionalText(string? value, string path, int maxLength)
    {
        string? cleaned = Clean(value);
        if (cleaned is not null && cleaned.Length > maxLength)
            throw new InvalidDataException($"Provider '{path}' length ({cleaned.Length} chars) exceeds the {maxLength} character limit.");
        return cleaned;
    }

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static HttpClient CreateOwnedHttpClient() =>
        new() { Timeout = Timeout.InfiniteTimeSpan };

    private static HttpClient CreateOwnedHttpClient(HttpMessageHandler handler, bool disposeHandler) =>
        new(handler, disposeHandler) { Timeout = Timeout.InfiniteTimeSpan };

    private static JsonSerializerOptions CreateProposalSerializerOptions(int maxDepth) => new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DictionaryKeyPolicy = JsonNamingPolicy.CamelCase,
        MaxDepth = maxDepth,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter(namingPolicy: null, allowIntegerValues: false) }
    };

    private static readonly JsonSerializerOptions RequestSerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private sealed record ChatMessage(
        [property: JsonPropertyName("role")] string Role,
        [property: JsonPropertyName("content")] string Content);

    private sealed record ResponseFormatObject(
        [property: JsonPropertyName("type")] string Type);

    private sealed record ChatCompletionsRequest(
        [property: JsonPropertyName("model")] string Model,
        [property: JsonPropertyName("temperature")] double Temperature,
        [property: JsonPropertyName("max_tokens")] int MaxTokens,
        [property: JsonPropertyName("response_format")] ResponseFormatObject? ResponseFormat,
        [property: JsonPropertyName("messages")] IReadOnlyList<ChatMessage> Messages);

    private sealed class ProposalDto
    {
        [JsonPropertyName("requirements")]
        public List<EngineeringRequirement?>? Requirements { get; init; }

        [JsonPropertyName("variables")]
        public List<EngineeringVariable?>? Variables { get; init; }

        [JsonPropertyName("devices")]
        public List<EngineeringDevice?>? Devices { get; init; }

        [JsonPropertyName("stateMachines")]
        public List<StateMachine?>? StateMachines { get; init; }

        [JsonPropertyName("interlocks")]
        public List<InterlockDefinition?>? Interlocks { get; init; }

        [JsonPropertyName("alarms")]
        public List<AlarmDefinition?>? Alarms { get; init; }

        [JsonPropertyName("clarificationQuestions")]
        public List<string?>? ClarificationQuestions { get; init; }

        [JsonPropertyName("description")]
        public string? Description { get; init; }
    }
}
