using System.Text.Json;
using System.Text.Json.Serialization;
using System.Globalization;
using System.Xml.Linq;
using PlcMcp.Engineering.Domain;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Ladder.Rendering;
using PlcMcp.Engineering.Models;
using PlcMcp.Server.Governance;

namespace PlcMcp.Server.Mcp;

internal static class EngineeringMcpHandlers
{
    public const int MaxPayloadChars = 65_536;

    internal const string SupportedSchemaVersion = "1.0";
    private static readonly LadderSvgRenderer SvgRenderer = new();
    private static readonly LadderSvgRenderOptions PreviewLimits = new(
        MaxNodesPerNetwork: 100,
        MaxNetworks: 20,
        MaxWidth: 4096,
        MaxHeight: 16_384);
    private static readonly JsonSerializerOptions StrictJsonOptions = new(EngineeringJson.Options)
    {
        MaxDepth = 32,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public static Task<object> ValidateAsync(JsonElement args, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ValidateArguments(args, "schema", "payload");
        string schema = RequiredString(args, "schema");
        if (schema is not ("project" or "ladder"))
            return Task.FromResult(Failure(schema, "E_SCHEMA_UNSUPPORTED", "Supported schemas are 'project' and 'ladder'.", "schema", previewRequested: false));

        JsonDocument document;
        try
        {
            document = ParsePayload(RequiredString(args, "payload"));
        }
        catch (EngineeringPayloadException ex)
        {
            return Task.FromResult(Failure(schema, ex.Code, ex.Message, ex.Path, previewRequested: false));
        }

        using (document)
        {
            JsonElement root = document.RootElement;
            try
            {
                object result = schema switch
                {
                    "project" => ValidateProject(root),
                    "ladder" => ValidateLadder(root),
                    _ => throw new InvalidOperationException("Schema was checked before parsing.")
                };
                return Task.FromResult(result);
            }
            catch (EngineeringPayloadException ex)
            {
                return Task.FromResult(Failure(schema, ex.Code, ex.Message, ex.Path, previewRequested: false));
            }
        }
    }

    public static Task<object> PreviewLadderSvgAsync(JsonElement args, CancellationToken cancellationToken)
        => PreviewLadderSvgAsync(args, cancellationToken, projectStore: null);

    public static Task<object> PreviewLadderSvgAsync(
        JsonElement args,
        CancellationToken cancellationToken,
        EngineeringProjectArtifactStore? projectStore)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ValidateArguments(args, "schema", "payload", "persistPreview", "projectId");
        bool persistPreview = args.TryGetProperty("persistPreview", out JsonElement persistValue)
            ? persistValue.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => throw new ArgumentException("'persistPreview' must be a boolean.", "persistPreview")
            }
            : false;
        string? projectId = args.TryGetProperty("projectId", out JsonElement projectValue)
            ? projectValue.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(projectValue.GetString())
                ? projectValue.GetString()
                : throw new ArgumentException("'projectId' must be a non-empty string.", "projectId")
            : null;
        if (args.TryGetProperty("payload", out JsonElement referencePayload) && referencePayload.ValueKind == JsonValueKind.Object)
        {
            if (referencePayload.GetRawText().Length > MaxPayloadChars)
                return Task.FromResult(Failure(RequiredString(args, "schema"), "E_PAYLOAD_SIZE", $"Payload must contain 1..{MaxPayloadChars} characters.", "payload", previewRequested: true));
            return PreviewReferencedLadderWithStoreDiagnostics(args, referencePayload, persistPreview, projectId, projectStore, cancellationToken);
        }
        // Workflow clients already encode structured payloads as JSON strings. Recognize the
        // reference shape before applying the inline-only persistence project requirement.
        if (referencePayload.ValueKind == JsonValueKind.String)
        {
            try
            {
                using JsonDocument referenceDocument = ParsePayload(referencePayload.GetString()!);
                JsonElement possibleReference = referenceDocument.RootElement;
                if (possibleReference.ValueKind == JsonValueKind.Object
                    && (possibleReference.TryGetProperty("programArtifactId", out _) || possibleReference.TryGetProperty("projectId", out _)))
                    return PreviewReferencedLadderWithStoreDiagnostics(args, possibleReference, persistPreview, projectId, projectStore, cancellationToken);
            }
            catch (EngineeringPayloadException ex)
            {
                return Task.FromResult(Failure(RequiredString(args, "schema"), ex.Code, ex.Message, ex.Path, previewRequested: true));
            }
        }
        if (persistPreview && projectId is null)
            throw new ArgumentException("'projectId' is required when 'persistPreview' is true.", "projectId");
        if (!persistPreview && projectId is not null)
            throw new ArgumentException("Set 'persistPreview' to true when supplying 'projectId'.", "projectId");
        if (persistPreview && projectStore is null)
            throw new EngineeringProjectStoreException("E_ARTIFACT_STORE_UNAVAILABLE", "Artifact persistence is unavailable for this request.", "persistPreview");
        string schema = RequiredString(args, "schema");
        if (schema != "ladder")
            return Task.FromResult(Failure(schema, "E_SCHEMA_UNSUPPORTED", "SVG preview requires the 'ladder' schema.", "schema", previewRequested: true));

        JsonDocument document;
        try
        {
            document = ParsePayload(RequiredString(args, "payload"));
        }
        catch (EngineeringPayloadException ex)
        {
            return Task.FromResult(Failure(schema, ex.Code, ex.Message, ex.Path, previewRequested: true));
        }

        using (document)
        {
            LadderProgram program;
            try
            {
                JsonElement root = document.RootElement;
                EnsureSchemaVersion(root, "ladder");
                program = Deserialize<LadderProgram>(root, "ladder");
                EnsureValidLadderShape(program);
            }
            catch (EngineeringPayloadException ex)
            {
                return Task.FromResult(Failure(schema, ex.Code, ex.Message, ex.Path, previewRequested: true));
            }

            LadderValidationResult validation = LadderValidator.Validate(program);
            EngineeringSchemaValidationResult schemaValidation = EngineeringJsonSchemaValidator.Validate(EngineeringSchemaKind.Ladder, document.RootElement);
            var diagnostics = validation.Diagnostics.Select(ToDiagnostic).Concat(schemaValidation.Diagnostics.Select(ToSchemaDiagnostic)).ToArray();
            if (!validation.Passed || !schemaValidation.Passed)
            {
                return Task.FromResult<object>(new
                {
                    schemaType = "ladder",
                    irValidated = false,
                    diagnostics,
                    svgPreview = SvgPreviewNotGenerated(),
                    vendorCompile = new { status = "not_run" }
                });
            }

            LadderSvgRenderResult rendered = SvgRenderer.Render(program, PreviewLimits);
            var renderDiagnostics = rendered.Diagnostics.Select(d => new
            {
                code = d.Code,
                message = d.Message,
                severity = d.Severity.ToString(),
                networkId = d.NetworkId,
                nodeId = d.NodeId
            }).ToArray();

            StoredEngineeringArtifact? artifact = null;
            object[] persistenceDiagnostics = Array.Empty<object>();
            string persistenceStatus = persistPreview ? "failed" : "not_requested";
            if (rendered.Success && persistPreview)
            {
                try
                {
                    artifact = projectStore!.SaveSimulationPreview(projectId!, rendered.Svg!);
                    persistenceStatus = "persisted";
                }
                catch (EngineeringProjectStoreException ex)
                {
                    persistenceDiagnostics =
                    [new { code = ex.Code, message = ex.Message, path = ex.Path, severity = "Error" }];
                }
            }

            return Task.FromResult<object>(new
            {
                schemaType = "ladder",
                irValidated = true,
                diagnostics = diagnostics.Cast<object>().Concat(persistenceDiagnostics).ToArray(),
                svgPreview = new
                {
                    status = rendered.Success ? "generated" : "not_generated",
                    contentType = "image/svg+xml",
                    isPreview = true,
                    svg = rendered.Success ? rendered.Svg : null,
                    persistenceStatus,
                    persisted = artifact is not null,
                    artifact,
                    diagnostics = renderDiagnostics.Concat(persistenceDiagnostics).ToArray()
                },
                vendorCompile = new { status = "not_run" }
            });
        }
    }

    private static Task<object> PreviewReferencedLadderWithStoreDiagnostics(
        JsonElement args,
        JsonElement reference,
        bool persistPreview,
        string? explicitProjectId,
        EngineeringProjectArtifactStore? projectStore,
        CancellationToken cancellationToken)
    {
        try
        {
            return PreviewReferencedLadderSvgAsync(args, reference, persistPreview, explicitProjectId, projectStore, cancellationToken);
        }
        catch (EngineeringProjectStoreException ex)
        {
            return Task.FromResult(Failure("ladder", ex.Code, ex.Message, ex.Path, previewRequested: true));
        }
    }

    private static Task<object> PreviewReferencedLadderSvgAsync(
        JsonElement args,
        JsonElement reference,
        bool persistPreview,
        string? explicitProjectId,
        EngineeringProjectArtifactStore? projectStore,
        CancellationToken cancellationToken)
    {
        string schema = RequiredString(args, "schema");
        if (schema != "ladder")
            return Task.FromResult(Failure(schema, "E_SCHEMA_UNSUPPORTED", "SVG preview requires the 'ladder' schema.", "schema", previewRequested: true));
        ValidateArguments(reference, "projectId", "programArtifactId", "networkOffset", "networkLimit", "viewportWidth");
        string projectId = RequiredString(reference, "projectId");
        string artifactId = RequiredString(reference, "programArtifactId");
        if (explicitProjectId is not null && !string.Equals(projectId, explicitProjectId, StringComparison.Ordinal))
            return Task.FromResult(Failure(schema, "E_ARTIFACT_PROJECT_MISMATCH", "The preview reference and persistence projectId must match.", "projectId", previewRequested: true));
        if (projectStore is null)
            throw new EngineeringProjectStoreException("E_ARTIFACT_STORE_UNAVAILABLE", "Artifact references are unavailable for this request.", "payload");

        int offset = ReadPageInteger(reference, "networkOffset", 0);
        int limit = ReadPageInteger(reference, "networkLimit", 10);
        int viewportWidth = ReadPageInteger(reference, "viewportWidth", 4096);
        if (offset < 0 || limit is < 1 or > 20)
            return Task.FromResult(Failure(schema, "E_PREVIEW_PAGE_RANGE", "networkOffset must be non-negative and networkLimit must be in 1..20.", "payload", previewRequested: true));
        if (viewportWidth is < 512 or > 8192)
            return Task.FromResult(Failure(schema, "E_PREVIEW_VIEWPORT_RANGE", "viewportWidth must be an integer in 512..8192; the default is 4096.", "payload.viewportWidth", previewRequested: true));

        StoredEngineeringProjectSnapshot projectSnapshot = projectStore.ReadProjectSnapshot(projectId);
        StoredEngineeringArtifactContent programSnapshot = projectStore.ReadArtifact(projectId, artifactId, "ladder-ir-json");
        cancellationToken.ThrowIfCancellationRequested();
        JsonDocument projectDocument;
        JsonDocument programDocument;
        try
        {
            projectDocument = ParseStoredPayload(projectSnapshot.Content);
            try { programDocument = ParseStoredPayload(programSnapshot.Content); }
            catch { projectDocument.Dispose(); throw; }
        }
        catch (EngineeringPayloadException ex)
        {
            return Task.FromResult(Failure(schema, ex.Code, ex.Message, ex.Path, previewRequested: true));
        }

        using (projectDocument)
        using (programDocument)
        {
            EngineeringProject project;
            LadderProgram completeProgram;
            try
            {
                EnsureSchemaVersion(projectDocument.RootElement, "project");
                project = Deserialize<EngineeringProject>(projectDocument.RootElement, "project");
                EnsureValidProjectShape(project);
                EnsureSchemaVersion(programDocument.RootElement, "ladder");
                completeProgram = Deserialize<LadderProgram>(programDocument.RootElement, "ladder");
                EnsureValidLadderShape(completeProgram);
            }
            catch (EngineeringPayloadException ex)
            {
                return Task.FromResult(Failure(schema, ex.Code, ex.Message, ex.Path, previewRequested: true));
            }

            // Always validate the complete, hash-checked source before selecting a page. Invalid
            // off-page networks and references to undeclared project variables must block preview.
            IReadOnlyList<EngineeringDiagnostic> projectDiagnostics = EngineeringModelValidator.ValidateStrict(project);
            EngineeringSchemaValidationResult projectSchema = EngineeringJsonSchemaValidator.Validate(EngineeringSchemaKind.Project, projectDocument.RootElement);
            LadderValidationResult programValidation = LadderValidator.Validate(completeProgram, project.Variables);
            EngineeringSchemaValidationResult programSchema = EngineeringJsonSchemaValidator.Validate(EngineeringSchemaKind.Ladder, programDocument.RootElement);
            object[] diagnostics = projectDiagnostics.Select(ToDiagnostic)
                .Concat(projectSchema.Diagnostics.Select(ToSchemaDiagnostic))
                .Concat(programValidation.Diagnostics.Select(ToDiagnostic))
                .Concat(programSchema.Diagnostics.Select(ToSchemaDiagnostic)).ToArray();
            object source = new
            {
                kind = "artifact_reference",
                projectId,
                programArtifactId = artifactId,
                projectSha256 = projectSnapshot.Artifact.Sha256,
                programArtifactSha256 = programSnapshot.Artifact.Sha256,
                isVendorNative = false,
                validatedScope = "complete_program"
            };
            if (projectDiagnostics.Any(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
                || !projectSchema.Passed || !programValidation.Passed || !programSchema.Passed)
                return Task.FromResult<object>(new
                {
                    schemaType = "ladder", irValidated = false, diagnostics, source,
                    svgPreview = SvgPreviewNotGenerated(), vendorCompile = new { status = "not_run" }
                });

            int totalNetworks = completeProgram.Networks.Count;
            if (offset > totalNetworks || (offset == totalNetworks && totalNetworks != 0))
                return Task.FromResult(Failure(schema, "E_PREVIEW_PAGE_RANGE", "networkOffset must select an existing network; an empty program accepts offset 0.", "payload.networkOffset", previewRequested: true));
            var pageProgram = new LadderProgram
            {
                SchemaVersion = completeProgram.SchemaVersion,
                ProgramId = completeProgram.ProgramId,
                Networks = completeProgram.Networks.Skip(offset).Take(limit).ToArray()
            };
            cancellationToken.ThrowIfCancellationRequested();
            LadderSvgRenderResult rendered = SvgRenderer.Render(pageProgram, PreviewLimits with { MaxWidth = viewportWidth });
            object[] renderDiagnostics = rendered.Diagnostics.Select(diagnostic => (object)new
            {
                code = diagnostic.Code, message = diagnostic.Message, severity = diagnostic.Severity.ToString(),
                networkId = diagnostic.NetworkId, nodeId = diagnostic.NodeId
            }).ToArray();
            bool textTruncated = rendered.Diagnostics.Any(diagnostic => diagnostic.Code is "LAY004" or "LAY006");
            bool isTruncated = rendered.Svg.Contains("data-truncated=\"true\"", StringComparison.Ordinal);
            bool isComplete = rendered.Success
                && !rendered.Diagnostics.Any(diagnostic => diagnostic.Code is "LAY001" or "LAY002" or "LAY008" or "LAY009");
            if (isComplete)
            {
                // The renderer bounds its diagnostic list. Check its actual omission metadata too,
                // so a suppressed geometry warning cannot make an incomplete page appear complete.
                XElement? svgRoot = XDocument.Parse(rendered.Svg).Root;
                XElement[] drawnNetworks = svgRoot?.Descendants().Where(element => element.Attribute("data-network-id") is not null).ToArray()
                    ?? Array.Empty<XElement>();
                isComplete = svgRoot?.Attribute("data-drawn-network-count")?.Value == pageProgram.Networks.Count.ToString(CultureInfo.InvariantCulture)
                    && drawnNetworks.Length == pageProgram.Networks.Count
                    && drawnNetworks.All(network => network.Attribute("data-omitted-node-count")?.Value == "0");
            }
            StoredEngineeringArtifact? artifact = null;
            var persistenceDiagnostics = new List<object>();
            string persistenceStatus = persistPreview ? "failed" : "not_requested";
            if (rendered.Success && persistPreview)
            {
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    artifact = projectStore.SaveSimulationPreview(projectId, rendered.Svg);
                    persistenceStatus = "persisted";
                }
                catch (EngineeringProjectStoreException ex)
                {
                    persistenceDiagnostics.Add(new { code = ex.Code, message = ex.Message, path = ex.Path, severity = "Error" });
                }
            }
            return Task.FromResult<object>(new
            {
                schemaType = "ladder", irValidated = true,
                diagnostics = diagnostics.Concat(persistenceDiagnostics).ToArray(), source,
                page = new
                {
                    totalNetworks, offset, count = pageProgram.Networks.Count,
                    hasMore = offset + pageProgram.Networks.Count < totalNetworks,
                    sourceArtifactSha256 = programSnapshot.Artifact.Sha256
                },
                svgPreview = new
                {
                    status = rendered.Success ? "generated" : "not_generated", contentType = "image/svg+xml",
                    isPreview = true, isVendorNative = false, viewportWidth, isComplete, isTruncated, textTruncated,
                    networkIds = pageProgram.Networks.Select(network => network.Id).ToArray(),
                    svg = rendered.Success ? rendered.Svg : null, persistenceStatus,
                    persisted = artifact is not null, artifact,
                    diagnostics = renderDiagnostics.Concat(persistenceDiagnostics).ToArray()
                },
                vendorCompile = new { status = "not_run" }
            });
        }
    }

    private static int ReadPageInteger(JsonElement reference, string name, int fallback)
    {
        if (!reference.TryGetProperty(name, out JsonElement value)) return fallback;
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out int result))
            throw new ArgumentException($"'{name}' must be an integer.", name);
        return result;
    }

    private static JsonDocument ParseStoredPayload(byte[] content)
    {
        try
        {
            JsonDocument document = JsonDocument.Parse(content, new JsonDocumentOptions
            {
                MaxDepth = 32, AllowTrailingCommas = false, CommentHandling = JsonCommentHandling.Disallow
            });
            if (document.RootElement.ValueKind == JsonValueKind.Object) return document;
            document.Dispose();
            throw new EngineeringPayloadException("E_JSON_ROOT", "Stored payload root must be a JSON object.", "payload");
        }
        catch (JsonException)
        {
            throw new EngineeringPayloadException("E_JSON_INVALID", "Stored payload must contain valid JSON within depth 32.", "payload");
        }
    }

    private static object ValidateProject(JsonElement root)
    {
        EnsureSchemaVersion(root, "project");
        EngineeringProject project = Deserialize<EngineeringProject>(root, "project");
        EnsureValidProjectShape(project);
        IReadOnlyList<EngineeringDiagnostic> diagnostics = EngineeringModelValidator.Validate(project);
        EngineeringSchemaValidationResult schemaValidation = EngineeringJsonSchemaValidator.Validate(EngineeringSchemaKind.Project, root);
        return new
        {
            schemaType = "project",
            irValidated = schemaValidation.Passed && diagnostics.All(d => d.Severity != DiagnosticSeverity.Error),
            diagnostics = diagnostics.Select(ToDiagnostic).Concat(schemaValidation.Diagnostics.Select(ToSchemaDiagnostic)).ToArray(),
            svgPreview = new { status = "not_requested" },
            vendorCompile = new { status = "not_run" }
        };
    }

    private static object ValidateLadder(JsonElement root)
    {
        EnsureSchemaVersion(root, "ladder");
        LadderProgram program = Deserialize<LadderProgram>(root, "ladder");
        EnsureValidLadderShape(program);
        LadderValidationResult result = LadderValidator.Validate(program);
        EngineeringSchemaValidationResult schemaValidation = EngineeringJsonSchemaValidator.Validate(EngineeringSchemaKind.Ladder, root);
        return new
        {
            schemaType = "ladder",
            irValidated = schemaValidation.Passed && result.Passed,
            diagnostics = result.Diagnostics.Select(ToDiagnostic).Concat(schemaValidation.Diagnostics.Select(ToSchemaDiagnostic)).ToArray(),
            svgPreview = new { status = "not_requested" },
            vendorCompile = new { status = "not_run" }
        };
    }

    private static JsonDocument ParsePayload(string payload)
    {
        if (payload.Length is 0 or > MaxPayloadChars)
            throw new EngineeringPayloadException("E_PAYLOAD_SIZE", $"Payload must contain 1..{MaxPayloadChars} characters.", "payload");

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(payload, new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = 32
            });
        }
        catch (JsonException ex)
        {
            string code = ex.Message.Contains("depth", StringComparison.OrdinalIgnoreCase)
                ? "E_JSON_DEPTH"
                : "E_JSON_INVALID";
            throw new EngineeringPayloadException(code, "Payload must be valid JSON within the maximum JSON depth of 32.", ex.Path ?? "payload");
        }

        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            document.Dispose();
            throw new EngineeringPayloadException("E_JSON_ROOT", "Payload root must be a JSON object.", "$");
        }

        return document;
    }

    private static T Deserialize<T>(JsonElement root, string schema)
    {
        try
        {
            return root.Deserialize<T>(StrictJsonOptions)
                ?? throw new EngineeringPayloadException("E_SCHEMA_INVALID", $"Payload does not match the '{schema}' schema.", "$");
        }
        catch (JsonException ex)
        {
            throw new EngineeringPayloadException("E_SCHEMA_INVALID", $"Payload does not match the bounded '{schema}' schema or contains an unknown field.", ex.Path ?? "$");
        }
    }

    private static void EnsureSchemaVersion(JsonElement root, string schema)
    {
        if (!root.TryGetProperty("schemaVersion", out JsonElement version) ||
            version.ValueKind != JsonValueKind.String ||
            version.GetString() != SupportedSchemaVersion)
        {
            throw new EngineeringPayloadException("E_SCHEMA_VERSION", $"Unsupported or missing {schema} schemaVersion; expected '{SupportedSchemaVersion}'.", "$.schemaVersion");
        }
    }

    private static void EnsureValidProjectShape(EngineeringProject project)
    {
        if (project.Variables is null || project.Devices is null || project.Requirements is null ||
            project.StateMachines is null || project.Interlocks is null || project.Alarms is null ||
            project.VendorExtensions is null || project.Variables.Any(x => x is null) ||
            project.Devices.Any(x => x is null || x.CommandVariables is null || x.FeedbackVariables is null) ||
            project.Requirements.Any(x => x is null) ||
            project.StateMachines.Any(x => x is null || x.States is null || x.Transitions is null ||
                x.States.Any(state => state is null) || x.Transitions.Any(transition => transition is null)) ||
            project.Interlocks.Any(x => x is null) || project.Alarms.Any(x => x is null))
        {
            throw new EngineeringPayloadException("E_NULL_ENTRY", "Project payload contains null where a schema collection or item is required.", "$");
        }
    }

    private static void EnsureValidLadderShape(LadderProgram program)
    {
        if (program.Networks is null || program.Networks.Any(network => network is null ||
            network.Nodes is null || network.Connections is null ||
            network.Nodes.Any(node => node is null) || network.Connections.Any(connection => connection is null)))
        {
            throw new EngineeringPayloadException("E_NULL_ENTRY", "Ladder payload contains null where a schema collection or item is required.", "$");
        }
    }

    private static void ValidateArguments(JsonElement args, params string[] allowed)
    {
        if (args.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("Tool arguments must be a JSON object.", "arguments");

        var allowedNames = allowed.ToHashSet(StringComparer.Ordinal);
        foreach (JsonProperty property in args.EnumerateObject())
        {
            if (!allowedNames.Contains(property.Name))
                throw new ArgumentException($"Unknown tool argument '{property.Name}'.", "arguments");
        }
    }

    private static string RequiredString(JsonElement args, string name)
    {
        if (!args.TryGetProperty(name, out JsonElement value) || value.ValueKind != JsonValueKind.String ||
            string.IsNullOrEmpty(value.GetString()))
        {
            throw new ArgumentException($"'{name}' is required and must be a non-empty string.", name);
        }

        return value.GetString()!;
    }

    private static object ToDiagnostic(EngineeringDiagnostic diagnostic) => new
    {
        code = diagnostic.Code,
        message = diagnostic.Message,
        path = diagnostic.Path,
        severity = diagnostic.Severity.ToString()
    };

    private static object ToSchemaDiagnostic(EngineeringSchemaDiagnostic diagnostic) => new
    {
        code = diagnostic.Code,
        message = diagnostic.Message,
        path = diagnostic.Path.Length == 0 ? "$" : diagnostic.Path,
        severity = "Error"
    };

    private static object Failure(string schema, string code, string message, string path, bool previewRequested) => new
    {
        schemaType = schema,
        irValidated = false,
        diagnostics = new[] { new { code, message, path, severity = "Error" } },
        svgPreview = previewRequested ? SvgPreviewNotGenerated() : SvgPreviewNotRequested(),
        vendorCompile = new { status = "not_run" }
    };

    private static object SvgPreviewNotGenerated() => new
    {
        status = "not_generated",
        contentType = "image/svg+xml",
        isPreview = true,
        svg = (string?)null,
        diagnostics = Array.Empty<object>()
    };

    private static object SvgPreviewNotRequested() => new { status = "not_requested" };

    private sealed class EngineeringPayloadException(string code, string message, string path) : Exception(message)
    {
        public string Code { get; } = code;
        public string Path { get; } = path;
    }
}
