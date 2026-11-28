using System.Text.Json;
using System.Text.Json.Serialization;
using PlcMcp.Engineering.Analyzers;
using PlcMcp.Engineering.Application;
using PlcMcp.Engineering.Domain;
using PlcMcp.Engineering.Generation;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Planning;
using PlcMcp.Engineering.Requirements;
using PlcMcp.Engineering.Testing.Reporting;
using PlcMcp.Engineering.Testing.Scenarios;
using PlcMcp.Engineering.Testing.Simulation;
using PlcMcp.Server.Governance;

namespace PlcMcp.Server.Mcp;

/// <summary>
/// MCP boundary for the implemented offline engineering slices. The handlers only
/// orchestrate bounded structured data; they do not call a vendor IDE or a PLC.
/// </summary>
internal static class EngineeringWorkflowMcpHandlers
{
    public const int MaxPayloadChars = 131_072;

    private static readonly JsonSerializerOptions StrictOptions = CreateOptions();
    private static readonly EngineeringOrchestrator Application = new();

    public static Task<object> AnalyzeRequirementsAsync(JsonElement args, CancellationToken cancellationToken)
        => AnalyzeRequirementsAsync(args, cancellationToken, configuredLlmProvider: null);

    public static Task<object> AnalyzeRequirementsAsync(
        JsonElement args,
        CancellationToken cancellationToken,
        IRequirementAnalysisProvider? configuredLlmProvider)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ExecuteAsync(args, "analyze_requirements", async () =>
        {
            AnalysisEnvelope envelope = Deserialize<AnalysisEnvelope>(args);
            (IRequirementAnalysisProvider provider, string providerName, string? model, string? promptVersion) =
                SelectAnalysisProvider(envelope, configuredLlmProvider);
            RequirementAnalysisResult result = await Application.AnalyzeAsync(envelope.Request, provider, cancellationToken).ConfigureAwait(false);
            return new
            {
                status = result.Diagnostics.Any(d => d.Severity == Engineering.Models.DiagnosticSeverity.Error) ? "invalid" : "draft",
                capabilityStatus = "Experimental",
                analysisMode = NormalizeAnalysisMode(envelope.AnalysisMode),
                provider = providerName,
                model,
                promptVersion,
                project = result.Project,
                sourceText = result.SourceText,
                clarificationQuestions = result.ClarificationQuestions,
                diagnostics = result.Diagnostics,
                requiresEngineerReview = result.RequiresEngineerReview,
                requiresSafetyReview = result.RequiresSafetyReview,
                nativeVendorArtifactGenerated = result.NativeVendorArtifactGenerated,
                vendorCompile = new { status = "not_run" }
            };
        });
    }

    public static Task<object> PlanControlAsync(JsonElement args, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Execute(args, "plan_control", () =>
        {
            ControlProjectPlanRequest request = Deserialize<ControlProjectPlanRequest>(args);
            ControlProjectPlanResult result = Application.Plan(request, cancellationToken);
            return new
            {
                status = result.HasErrors ? "invalid" : "draft",
                capabilityStatus = "Experimental",
                project = result.Project,
                ioSuggestions = result.IoSuggestions,
                templateResults = result.TemplateResults,
                traceLinks = result.TraceLinks,
                unassignedIoSymbols = result.UnassignedIoSymbols,
                clarificationQuestions = result.ClarificationQuestions,
                diagnostics = result.Diagnostics,
                requiresEngineerReview = result.RequiresEngineerReview,
                requiresSafetyReview = result.RequiresSafetyReview,
                nativeVendorArtifactGenerated = result.NativeVendorArtifactGenerated,
                vendorCompile = new { status = "not_run" }
            };
        });
    }

    public static Task<object> GetEngineeringCapabilitiesAsync(JsonElement args, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var diagnostics = new List<object>();
        bool hasError = false;
        if (args.ValueKind != JsonValueKind.Object)
        {
            return Task.FromResult<object>(new
            {
                status = "invalid",
                capabilityStatus = "Unsupported",
                capabilities = Array.Empty<object>(),
                diagnostics = new[] { new { code = "E_CAPABILITY_ARGUMENTS", message = "Tool arguments must be a JSON object.", path = "arguments", severity = "Error" } },
                evidence = Array.Empty<string>()
            });
        }

        string[] allowedNames = ["vendor", "productLine", "cpuModel", "engineeringSoftwareName", "engineeringSoftwareVersion", "runtimeVersion"];
        foreach (JsonProperty property in args.EnumerateObject())
        {
            if (!allowedNames.Contains(property.Name, StringComparer.Ordinal))
            {
                diagnostics.Add(new { code = "E_CAPABILITY_ARGUMENT", message = $"Unknown argument '{property.Name}'.", path = property.Name, severity = "Error" });
                hasError = true;
            }
        }

        string? vendor = ReadIdentityValue("vendor", 64, required: true);
        string? productLine = ReadIdentityValue("productLine", 64, required: true);
        string? cpuModel = ReadIdentityValue("cpuModel", 128, required: false);
        string? engineeringSoftwareName = ReadIdentityValue("engineeringSoftwareName", 128, required: false);
        string? engineeringSoftwareVersion = ReadIdentityValue("engineeringSoftwareVersion", 64, required: false);
        string? runtimeVersion = ReadIdentityValue("runtimeVersion", 64, required: false);

        if (hasError)
        {
            return Task.FromResult<object>(new
            {
                status = "invalid",
                capabilityStatus = "Unsupported",
                capabilities = Array.Empty<object>(),
                diagnostics,
                evidence = Array.Empty<string>()
            });
        }

        var missingIdentityFields = new[]
            {
                cpuModel is null ? "cpuModel" : null,
                engineeringSoftwareName is null ? "engineeringSoftwareName" : null,
                engineeringSoftwareVersion is null ? "engineeringSoftwareVersion" : null,
                runtimeVersion is null ? "runtimeVersion" : null
            }
            .Where(value => value is not null)
            .ToArray();
        bool identityComplete = missingIdentityFields.Length == 0;
        if (!identityComplete)
        {
            diagnostics.Add(new
            {
                code = "E_CAPABILITY_IDENTITY_INCOMPLETE",
                message = "CPU, engineering software, engineering software version, and runtime version must all be supplied for an exact target query. Omitted values are not inferred.",
                path = "target",
                missingFields = missingIdentityFields,
                severity = "Warning"
            });
        }

        object[] capabilities =
        [
            new { name = "project_model_and_validation", status = "Experimental", scope = "vendor_neutral", notes = "Structured PLC project models, domain validation, and project JSON persistence are implemented and covered by tests." },
            new { name = "runtime_json_schema_validation", status = "Experimental", scope = "vendor_neutral", notes = "Embedded Project, Ladder IR and requirement proposal schemas are evaluated locally with JsonSchema.Net; schema validation does not establish vendor compatibility." },
            new { name = "level0_structural_validation", status = "Experimental", scope = "vendor_neutral", notes = "run_tests(level=0) performs schema, domain, IR and static analysis with zero scans; rules that cannot be evaluated remain explicitly NotEvaluated." },
            new { name = "requirement_analysis", status = "Experimental", scope = "vendor_neutral", notes = "Structured proposals are the default. An OpenAI-compatible provider can be called only when analysisMode='llm' is explicit and PLC_MCP_LLM_ENABLED=true; the result remains a draft requiring engineer review." },
            new { name = "io_and_device_planning", status = "Experimental", scope = "vendor_neutral", notes = "Deterministic suggestions and templates; unconfirmed physical addresses remain unassigned." },
            new { name = "ladder_ir_validation", status = "Experimental", scope = "vendor_neutral", notes = "Versioned Ladder IR validation is available; it does not establish compatibility with the requested CPU." },
            new { name = "ladder_svg_preview", status = "Experimental", scope = "vendor_neutral", notes = "Preview-only SVG rendering accepts inline IR or verified project/artifact references. References validate the complete program before bounded network pagination; no native vendor project is produced." },
            new { name = "deterministic_ladder_generation", status = "Experimental", scope = "vendor_neutral", notes = "Generation supports bounded Boolean rungs and explicit typed TON specifications. It produces vendor-neutral IR, not an editable native vendor project." },
            new { name = "structured_text_generation", status = "Experimental", scope = "vendor_neutral", notes = "Generation supports the bounded Boolean ST subset with typed TON declarations and calls; no vendor compiler is invoked." },
            new { name = "state_machine_boolean_lowering", status = "Experimental", scope = "vendor_neutral", notes = "generate_ladder/generate_st accept either request or lowering. Lowering selects one Boolean state machine with bounded timed transitions and explicit cold-start policy; other devices, alarms and interlocks remain listed as uncompiled. Persisted expanded models use immutable derived project revisions. Inline payloads remain limited to 131072 characters." },
            new { name = "level1_boolean_simulation", status = "Simulated", scope = "vendor_neutral", notes = "Executes the supported Boolean Ladder subset, bounded TON/TOF/TP timers, and a constrained Boolean-Q-only CTU. CTD/CTUD, numeric counter values, state transitions, and vendor runtime behavior are not modeled." },
            new { name = "project_json_artifact_store", status = "Experimental", scope = "vendor_neutral", notes = "Validated project drafts, Ladder IR, Structured Text, simulation results and reports, SVG previews, PLCopen LD XML and repair diffs use controlled project/artifact IDs and content hashes. Referenced inputs load complete verified bytes without increasing client payload limits." },
            new { name = "plcopen_ld_xml_export", status = "Experimental", scope = "vendor_neutral", notes = "Exports a bounded Boolean/TON Ladder subset to PLCopen TC6 v2.01 LD with pinned official XSD validation. Schema initialization is required. Vendor import, compilation and native editable-project verification are not run." },
            new { name = "simulation_report_artifact_store", status = "Experimental", scope = "vendor_neutral", notes = "A bounded Level 1 JSON/Markdown/HTML report can be explicitly persisted under an existing project and retrieved by content hash." },
            new { name = "durable_engineering_workflow_jobs", status = "Experimental", scope = "vendor_neutral", notes = "Bounded offline generation and Level 0/1 test jobs persist progress, deadlines, source/result hashes and responses; timed-out or cancelled jobs reject late responses and artifact publication." },
            new { name = "native_ladder_project_generation", status = "Unsupported", scope = "vendor_specific", notes = "No verified Ladder IR to vendor-native editable project backend is configured for this target tuple." },
            new { name = "vendor_ide_compile_and_reopen", status = "Unsupported", scope = "vendor_specific", notes = "No exact vendor/CPU/IDE/runtime compile-save-reopen evidence is registered for this target tuple." },
            new { name = "build_repair_agent", status = "Experimental", scope = "vendor_neutral", notes = "Host-injected build/repair is limited to three rounds with static checks and independent diff artifacts. Semantic repairs can bind an externally verified, single-use human approval to persisted source, candidate, target and round hashes. Default MCP build is not connected to a vendor compiler and remains unsupported; these approvals do not authorize physical operations." }
        ];

        return Task.FromResult<object>(new
        {
            status = identityComplete ? "available" : "partial",
            capabilityStatus = "Experimental",
            target = new
            {
                vendor,
                productLine,
                cpuModel,
                engineeringSoftware = new { name = engineeringSoftwareName, version = engineeringSoftwareVersion },
                runtimeVersion
            },
            identityComplete,
            exactTargetValidated = false,
            localInstallationChecked = false,
            capabilities,
            diagnostics,
            evidence = new[]
            {
                "docs/vendor-engineering-capability-matrix.md",
                "docs/architecture-implementation-status.md"
            }
        });

        string? ReadIdentityValue(string name, int maxLength, bool required)
        {
            if (!args.TryGetProperty(name, out JsonElement value))
            {
                if (required)
                {
                    diagnostics.Add(new { code = "E_CAPABILITY_IDENTITY_REQUIRED", message = $"'{name}' is required.", path = name, severity = "Error" });
                    hasError = true;
                }
                return null;
            }

            if (value.ValueKind != JsonValueKind.String)
            {
                diagnostics.Add(new { code = "E_CAPABILITY_IDENTITY_TYPE", message = $"'{name}' must be a string.", path = name, severity = "Error" });
                hasError = true;
                return null;
            }

            string? text = value.GetString()?.Trim();
            if (string.IsNullOrWhiteSpace(text))
            {
                if (required)
                {
                    diagnostics.Add(new { code = "E_CAPABILITY_IDENTITY_REQUIRED", message = $"'{name}' must not be empty.", path = name, severity = "Error" });
                    hasError = true;
                }
                return null;
            }

            if (text.Length > maxLength)
            {
                diagnostics.Add(new { code = "E_CAPABILITY_IDENTITY_SIZE", message = $"'{name}' must not exceed {maxLength} characters.", path = name, severity = "Error" });
                hasError = true;
                return null;
            }

            return text;
        }
    }

    public static Task<object> GenerateIoAsync(JsonElement args, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Execute(args, "generate_io", () =>
        {
            IoPlanningRequest request = Deserialize<IoPlanningRequest>(args);
            IoPlanningResult result = new IoPlanningService().Plan(request);
            return new
            {
                status = result.HasErrors ? "invalid" : "generated",
                capabilityStatus = "Experimental",
                variables = result.Variables,
                suggestions = result.Suggestions,
                unassignedIoSymbols = result.UnassignedIoSymbols,
                clarificationQuestions = result.ClarificationQuestions,
                diagnostics = result.Diagnostics,
                vendorCompile = new { status = "not_run" }
            };
        });
    }

    public static Task<object> GenerateLadderAsync(JsonElement args, CancellationToken cancellationToken)
        => GenerateLadderAsync(args, cancellationToken, projectStore: null);

    public static Task<object> GenerateLadderAsync(
        JsonElement args,
        CancellationToken cancellationToken,
        EngineeringProjectArtifactStore? projectStore)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Execute(args, "generate_ladder", () =>
        {
            GenerationEnvelope envelope = ReadGenerationEnvelope(args);
            bool persistArtifact = ReadPersistArtifact(args);
            if (envelope.Lowering is { } lowering)
            {
                StateMachineLoweringResult lowered = Application.Lower(envelope.Project, lowering, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                LoweringPersistence persisted = PersistLowering(envelope.Project, lowered, "ladder", persistArtifact, projectStore);
                return new
                {
                    status = lowered.Success ? "generated" : "not_generated",
                    capabilityStatus = "Experimental",
                    generationMode = "lowering",
                    ladder = lowered.Program,
                    expandedProject = persisted.Project,
                    sourceProjectId = envelope.Project.ProjectId,
                    sourceProjectSha256 = persisted.SourceProjectSha256,
                    stateVariables = lowered.StateVariables,
                    compiledMachineId = lowered.CompiledMachineId,
                    uncompiledObjectIds = lowered.UncompiledObjectIds,
                    uncompiledObjectCount = lowered.UncompiledObjectCount,
                    uncompiledObjectListTruncated = lowered.UncompiledObjectListTruncated,
                    diagnostics = lowered.Diagnostics,
                    vendorCompile = new { status = "not_run" },
                    isVendorNativeArtifact = false,
                    persisted = persisted.Artifact is not null,
                    artifact = persisted.Artifact,
                    expandedProjectArtifact = persisted.ProjectArtifact
                };
            }

            LadderGenerationResult result = Application.GenerateLadder(envelope.Project, envelope.Request!, cancellationToken);
            StoredEngineeringArtifact? artifact = result.Success && persistArtifact
                ? (projectStore ?? throw new WorkflowPayloadException("E_ARTIFACT_STORE_UNAVAILABLE", "Artifact persistence is unavailable for this request.", "persistArtifact"))
                    .SaveGeneratedArtifact(envelope.Project, "ladder", EngineeringJson.Serialize(result.Program!))
                : null;
            return new
            {
                status = result.Success ? "generated" : "not_generated",
                capabilityStatus = "Experimental",
                ladder = result.Program,
                diagnostics = result.Diagnostics,
                vendorCompile = new { status = "not_run" },
                isVendorNativeArtifact = false,
                persisted = artifact is not null,
                artifact
            };
        }, "persistArtifact");
    }

    public static Task<object> GenerateStructuredTextAsync(JsonElement args, CancellationToken cancellationToken)
        => GenerateStructuredTextAsync(args, cancellationToken, projectStore: null);

    public static Task<object> GenerateStructuredTextAsync(
        JsonElement args,
        CancellationToken cancellationToken,
        EngineeringProjectArtifactStore? projectStore)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Execute(args, "generate_st", () =>
        {
            GenerationEnvelope envelope = ReadGenerationEnvelope(args);
            bool persistArtifact = ReadPersistArtifact(args);
            if (envelope.Lowering is { } lowering)
            {
                StateMachineLoweringResult lowered = Application.Lower(envelope.Project, lowering, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                LoweringPersistence persisted = PersistLowering(envelope.Project, lowered, "st", persistArtifact, projectStore);
                return new
                {
                    status = lowered.Success ? "generated" : "not_generated",
                    capabilityStatus = "Experimental",
                    generationMode = "lowering",
                    source = lowered.StructuredText,
                    expandedProject = persisted.Project,
                    sourceProjectId = envelope.Project.ProjectId,
                    sourceProjectSha256 = persisted.SourceProjectSha256,
                    stateVariables = lowered.StateVariables,
                    compiledMachineId = lowered.CompiledMachineId,
                    uncompiledObjectIds = lowered.UncompiledObjectIds,
                    uncompiledObjectCount = lowered.UncompiledObjectCount,
                    uncompiledObjectListTruncated = lowered.UncompiledObjectListTruncated,
                    diagnostics = lowered.Diagnostics,
                    vendorCompile = new { status = "not_run" },
                    isVendorNativeArtifact = false,
                    persisted = persisted.Artifact is not null,
                    artifact = persisted.Artifact,
                    expandedProjectArtifact = persisted.ProjectArtifact
                };
            }

            StructuredTextGenerationResult result = Application.GenerateStructuredText(envelope.Project, envelope.Request!, cancellationToken);
            StoredEngineeringArtifact? artifact = result.Success && persistArtifact
                ? (projectStore ?? throw new WorkflowPayloadException("E_ARTIFACT_STORE_UNAVAILABLE", "Artifact persistence is unavailable for this request.", "persistArtifact"))
                    .SaveGeneratedArtifact(envelope.Project, "st", result.Source!)
                : null;
            return new
            {
                status = result.Success ? "generated" : "not_generated",
                capabilityStatus = "Experimental",
                source = result.Source,
                diagnostics = result.Diagnostics,
                vendorCompile = new { status = "not_run" },
                isVendorNativeArtifact = false,
                persisted = artifact is not null,
                artifact
            };
        }, "persistArtifact");
    }

    private static GenerationEnvelope ReadGenerationEnvelope(JsonElement args)
    {
        GenerationEnvelope envelope = Deserialize<GenerationEnvelope>(args);
        if (envelope.Project is null)
            throw new WorkflowPayloadException("E_WORKFLOW_SCHEMA", "A project is required for generation.", "payload.project");
        if ((envelope.Request is null) == (envelope.Lowering is null))
            throw new WorkflowPayloadException("E_GENERATION_MODE", "Provide exactly one non-null request or lowering specification.", "payload");
        return envelope;
    }

    private sealed record LoweringPersistence(
        EngineeringProject? Project,
        string SourceProjectSha256,
        StoredEngineeringArtifact? ProjectArtifact = null,
        StoredEngineeringArtifact? Artifact = null);

    private static LoweringPersistence PersistLowering(
        EngineeringProject source,
        StateMachineLoweringResult lowered,
        string format,
        bool persist,
        EngineeringProjectArtifactStore? store)
    {
        string sourceHash = Sha256(CanonicalProjectJson(source));
        if (!lowered.Success || !persist)
            return new(lowered.Project, sourceHash);
        if (store is null)
            throw new WorkflowPayloadException("E_ARTIFACT_STORE_UNAVAILABLE", "Artifact persistence is unavailable for this request.", "persistArtifact");

        // The source remains immutable. A caller cannot sidestep an existing source conflict by
        // asking for a new lowered revision of a different project with the same identifier.
        StoredEngineeringArtifact? original = store.GetArtifacts(source.ProjectId)
            .FirstOrDefault(artifact => artifact.Kind == "engineering-project-json");
        if (original is null)
            throw new EngineeringProjectStoreException("E_PROJECT_NOT_FOUND", $"Project '{source.ProjectId}' must be persisted before attaching generated artifacts.");
        if (!string.Equals(original.Sha256, sourceHash, StringComparison.Ordinal))
            throw new EngineeringProjectStoreException("E_PROJECT_CONFLICT", "The lowering source does not match the immutable persisted project.");

        EngineeringProject expanded = lowered.Project!;
        var provenance = new Dictionary<string, string>(expanded.VendorExtensions, StringComparer.Ordinal)
        {
            ["plcmcp.loweredSourceProjectId"] = source.ProjectId,
            ["plcmcp.loweredSourceProjectSha256"] = sourceHash
        };
        EngineeringProject withProvenance = CopyProject(expanded, expanded.ProjectId, provenance);
        // Hash the fully expanded model INCLUDING provenance and its original projectId.
        // Only then replace projectId, avoiding a circular hash and binding both LD and ST to
        // the same revision for identical inputs.
        string revisionHash = Sha256(CanonicalProjectJson(withProvenance));
        string suffix = "-lowered-" + revisionHash[..16];
        int prefixLength = Math.Min(source.ProjectId.Length, EngineeringProjectArtifactStore.MaxProjectIdChars - suffix.Length);
        if (prefixLength > 0 && char.IsHighSurrogate(source.ProjectId[prefixLength - 1]))
            prefixLength--;
        EngineeringProject revision = CopyProject(withProvenance, source.ProjectId[..prefixLength] + suffix, provenance);
        PersistedEngineeringProject project = store.SaveProject(revision);
        string content = format == "ladder" ? EngineeringJson.Serialize(lowered.Program!) : lowered.StructuredText!;
        StoredEngineeringArtifact generated = store.SaveGeneratedArtifact(revision, format, content);
        return new(revision, sourceHash, project.Artifact, generated);
    }

    private static EngineeringProject CopyProject(EngineeringProject value, string projectId, IReadOnlyDictionary<string, string> extensions) => new()
    {
        SchemaVersion = value.SchemaVersion, ProjectId = projectId, Name = value.Name, Description = value.Description,
        Vendor = value.Vendor, ProductLine = value.ProductLine, CpuModel = value.CpuModel, EngineeringSoftware = value.EngineeringSoftware,
        TaskCycleMs = value.TaskCycleMs, LanguagePreference = value.LanguagePreference, Variables = value.Variables,
        Devices = value.Devices, Requirements = value.Requirements, StateMachines = value.StateMachines,
        Interlocks = value.Interlocks, Alarms = value.Alarms, VendorExtensions = extensions
    };

    private static string CanonicalProjectJson(EngineeringProject project)
    {
        JsonElement element = JsonSerializer.SerializeToElement(project, EngineeringJson.Options);
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
            WriteCanonical(writer, element);
        return System.Text.Encoding.UTF8.GetString(stream.ToArray());

        static void WriteCanonical(Utf8JsonWriter writer, JsonElement element)
        {
            if (element.ValueKind == JsonValueKind.Object)
            {
                writer.WriteStartObject();
                foreach (JsonProperty property in element.EnumerateObject().OrderBy(value => value.Name, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(property.Name);
                    WriteCanonical(writer, property.Value);
                }
                writer.WriteEndObject();
            }
            else if (element.ValueKind == JsonValueKind.Array)
            {
                writer.WriteStartArray();
                foreach (JsonElement item in element.EnumerateArray())
                    WriteCanonical(writer, item);
                writer.WriteEndArray();
            }
            else
                element.WriteTo(writer);
        }
    }

    private static bool ReadPersistArtifact(JsonElement args)
    {
        if (!args.TryGetProperty("persistArtifact", out JsonElement value))
            return false;
        if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new WorkflowPayloadException("E_ARTIFACT_PERSISTENCE_TYPE", "'persistArtifact' must be a boolean.", "persistArtifact");
        return value.GetBoolean();
    }

    public static Task<object> RunTestsAsync(JsonElement args, CancellationToken cancellationToken)
        => RunTestsWithOptionsAsync(args, cancellationToken, reportOptions: null, projectStore: null);

    public static Task<object> RunTestsAsync(
        JsonElement args,
        CancellationToken cancellationToken,
        EngineeringProjectArtifactStore projectStore)
        => RunTestsWithOptionsAsync(args, cancellationToken, reportOptions: null, projectStore: projectStore);

    internal static Task<object> RunTestsWithOptionsAsync(
        JsonElement args,
        CancellationToken cancellationToken,
        SimulationReportExportOptions? reportOptions)
        => RunTestsWithOptionsAsync(args, cancellationToken, reportOptions, projectStore: null);

    internal static Task<object> RunTestsWithOptionsAsync(
        JsonElement args,
        CancellationToken cancellationToken,
        SimulationReportExportOptions? reportOptions,
        EngineeringProjectArtifactStore? projectStore)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Execute(args, "run_tests", () =>
        {
            int simulationLevel = ReadSimulationLevel(args);
            (string reportFormatName, SimulationReportFormat? reportFormat) = ReadReportFormat(args);
            ArtifactSimulationInput? artifactInput = ReadArtifactSimulationInput(args, projectStore);
            (bool persistReport, bool persistResult, string? projectId) = ReadSimulationPersistence(args, reportFormat, artifactInput?.Source.ProjectId);
            if (simulationLevel == 0 && reportFormat is not null)
                throw new WorkflowPayloadException("E_LEVEL0_REPORT_UNSUPPORTED", "Level 0 structural validation does not produce a Level 1 simulation report.", "reportFormat");
            if (persistReport || persistResult)
            {
                if (projectStore is null)
                    throw new WorkflowPayloadException("E_ARTIFACT_STORE_UNAVAILABLE", "Artifact persistence is unavailable for this request.", "persistReport");

                IReadOnlyList<StoredEngineeringArtifact> existingArtifacts = projectStore.GetArtifacts(projectId!);
                if (!existingArtifacts.Any(artifact => artifact.Kind == "engineering-project-json"))
                {
                    throw new EngineeringProjectStoreException(
                        "E_PROJECT_NOT_FOUND",
                        $"Project '{projectId}' must be persisted before attaching a simulation report.",
                        "projectId");
                }
            }

            if (simulationLevel == 0 && artifactInput is null)
            {
                IReadOnlyList<EngineeringDiagnostic> schemaDiagnostics = ValidateLevel0Schemas(args);
                if (schemaDiagnostics.Any(diagnostic => diagnostic.Severity == PlcMcp.Engineering.Models.DiagnosticSeverity.Error))
                    return BuildLevel0SchemaFailure(args, schemaDiagnostics, persistResult, projectId, projectStore);
            }

            SimulationEnvelope envelope = artifactInput?.Envelope ?? Deserialize<SimulationEnvelope>(args);
            EngineeringStaticAnalysisResult? staticAnalysis = null;
            SimulationResult result;
            if (artifactInput is not null && artifactInput.SchemaDiagnostics.Any(d => d.Severity == Engineering.Models.DiagnosticSeverity.Error))
            {
                result = new SimulationResult
                {
                    Passed = false,
                    ScenarioId = simulationLevel == 0 ? "level0-structural-validation" : envelope.Scenario?.ScenarioId ?? string.Empty,
                    ProgramId = envelope.Program?.ProgramId ?? artifactInput.ProgramId,
                    ProgramHash = artifactInput.Source.ProgramArtifactSha256,
                    Diagnostics = artifactInput.SchemaDiagnostics
                };
            }
            else if (simulationLevel == 0)
            {
                if (envelope.Project is null)
                    throw new WorkflowPayloadException("E_LEVEL0_PROJECT_REQUIRED", "Level 0 validation requires an Engineering Project in payload.project.", "payload.project");

                var diagnostics = new List<EngineeringDiagnostic>();
                diagnostics.AddRange(artifactInput?.SchemaDiagnostics ?? ValidateLevel0Schemas(args));

                staticAnalysis = EngineeringStaticAnalyzer.Analyze(new EngineeringStaticAnalysisRequest(
                    envelope.Project,
                    envelope.Program,
                    envelope.TestedRequirementIds));
                diagnostics.AddRange(staticAnalysis.Diagnostics);
                result = new SimulationResult
                {
                    Passed = diagnostics.All(d => d.Severity != PlcMcp.Engineering.Models.DiagnosticSeverity.Error),
                    ScenarioId = "level0-structural-validation",
                    ProgramId = envelope.Program?.ProgramId ?? string.Empty,
                    ScanCount = 0,
                    CycleMs = envelope.Project.TaskCycleMs ?? 0,
                    HorizonMs = 0,
                    Diagnostics = diagnostics,
                    ProgramHash = envelope.Program is null ? null : Sha256(EngineeringJson.Serialize(envelope.Program)),
                    ScenarioHash = null,
                    TraceHash = null
                };
            }
            else
            {
                if (envelope.Scenario is null)
                    throw new WorkflowPayloadException("E_SIM_SCENARIO_REQUIRED", "Level 1 simulation requires a scenario.", "payload.scenario");
                if (envelope.Program is null)
                    throw new WorkflowPayloadException("E_WORKFLOW_SCHEMA", "Level 1 simulation requires Ladder IR in payload.program.", "payload.program");
                if (artifactInput is not null)
                {
                    staticAnalysis = EngineeringStaticAnalyzer.Analyze(new EngineeringStaticAnalysisRequest(
                        envelope.Project!, envelope.Program, envelope.TestedRequirementIds));
                    if (!staticAnalysis.Passed)
                    {
                        result = new SimulationResult
                        {
                            Passed = false,
                            ScenarioId = envelope.Scenario.ScenarioId,
                            ProgramId = envelope.Program.ProgramId,
                            ProgramHash = Sha256(EngineeringJson.Serialize(envelope.Program)),
                            Diagnostics = staticAnalysis.Diagnostics,
                            CycleMs = envelope.Scenario.CycleMs
                        };
                    }
                    else
                    {
                        SimulationResult simulated = LadderSimulator.Run(envelope.Program, envelope.Scenario, envelope.Variables);
                        result = CopySimulationWithDiagnostics(simulated, staticAnalysis.Diagnostics);
                    }
                }
                else
                {
                    result = LadderSimulator.Run(envelope.Program, envelope.Scenario, envelope.Variables);
                }
            }
            StoredEngineeringArtifact? storedResultArtifact = null;
            string resultPersistenceStatus = persistResult ? "failed" : "not_requested";
            object[] resultPersistenceDiagnostics = Array.Empty<object>();
            if (persistResult)
            {
                try
                {
                    storedResultArtifact = projectStore!.SaveSimulationResult(projectId!, EngineeringJson.Serialize(result));
                    resultPersistenceStatus = "persisted";
                }
                catch (EngineeringProjectStoreException ex)
                {
                    resultPersistenceDiagnostics =
                    [
                        new
                        {
                            code = ex.Code,
                            message = ex.Message,
                            path = ex.Path,
                            severity = "Error"
                        }
                    ];
                }
            }

            if (reportFormat is null)
            {
                return new
                {
                    status = simulationLevel == 0 ? (result.Passed ? "validated" : "invalid") : (result.Passed ? "passed" : "failed"),
                    capabilityStatus = simulationLevel == 0 ? "Experimental" : "Simulated",
                    level = simulationLevel,
                    result,
                    source = artifactInput?.Source,
                    validation = staticAnalysis is null ? null : new
                    {
                        rules = staticAnalysis.Rules,
                        evaluatedRuleCount = staticAnalysis.Rules.Count(rule => rule.Status == EngineeringStaticRuleStatus.Evaluated),
                        notEvaluatedRuleCount = staticAnalysis.Rules.Count(rule => rule.Status == EngineeringStaticRuleStatus.NotEvaluated)
                    },
                    simulationResultPersistence = new
                    {
                        status = resultPersistenceStatus,
                        persisted = storedResultArtifact is not null,
                        artifact = storedResultArtifact
                    },
                    diagnostics = resultPersistenceDiagnostics,
                    vendorCompile = new { status = "not_run" },
                    isVendorBehaviorEquivalent = false
                };
            }

            SimulationReportExportOptions resolvedOptions = reportOptions ?? new SimulationReportExportOptions();
            SimulationReportExportResult export = SimulationReportExporter.Export(result, reportFormat.Value, resolvedOptions);
            StoredEngineeringArtifact? storedArtifact = null;
            object[] reportPersistenceDiagnostics = Array.Empty<object>();
            string persistenceStatus = persistReport ? "not_generated" : "not_requested";
            if (export.Success && persistReport)
            {
                try
                {
                    storedArtifact = projectStore!.SaveSimulationReport(projectId!, reportFormatName, export.Content!);
                    persistenceStatus = "persisted";
                }
                catch (EngineeringProjectStoreException ex)
                {
                    persistenceStatus = "failed";
                    reportPersistenceDiagnostics =
                    [
                        new
                        {
                            code = ex.Code,
                            message = ex.Message,
                            path = ex.Path,
                            severity = "Error"
                        }
                    ];
                }
            }

            object[] exportDiagnostics = export.Success
                ? Array.Empty<object>()
                :
                [
                    new
                    {
                        code = export.ErrorCode ?? "E_REPORT_EXPORT_FAILED",
                        message = export.ErrorMessage ?? "Simulation report export failed.",
                        path = "simulationReport",
                        severity = "Error"
                    }
                ];
            object[] reportDiagnostics = exportDiagnostics.Concat(resultPersistenceDiagnostics).Concat(reportPersistenceDiagnostics).ToArray();

            return new
            {
                status = result.Passed ? "passed" : "failed",
                capabilityStatus = "Simulated",
                level = 1,
                result,
                source = artifactInput?.Source,
                validation = staticAnalysis is null ? null : new
                {
                    rules = staticAnalysis.Rules,
                    evaluatedRuleCount = staticAnalysis.Rules.Count(rule => rule.Status == EngineeringStaticRuleStatus.Evaluated),
                    notEvaluatedRuleCount = staticAnalysis.Rules.Count(rule => rule.Status == EngineeringStaticRuleStatus.NotEvaluated)
                },
                simulationResultPersistence = new
                {
                    status = resultPersistenceStatus,
                    persisted = storedResultArtifact is not null,
                    artifact = storedResultArtifact
                },
                simulationReport = new
                {
                    status = export.Success ? "generated" : "not_generated",
                    format = reportFormatName,
                    contentType = GetReportContentType(reportFormat.Value),
                    content = export.Success ? export.Content : null,
                    charCount = export.ActualCharCount,
                    maxOutputChars = export.MaxOutputChars,
                    truncated = false,
                    errorCode = export.Success ? null : export.ErrorCode,
                    errorMessage = export.Success ? null : export.ErrorMessage,
                    persistenceStatus,
                    persisted = storedArtifact is not null,
                    artifact = storedArtifact,
                    simulationLevel = 1,
                    isVendorCompile = false,
                    isVendorBehaviorEquivalent = false,
                    disclaimer = SimulationReportExporter.SimulationScopeDisclaimer,
                    diagnostics = reportDiagnostics
                },
                diagnostics = reportDiagnostics,
                vendorCompile = new { status = "not_run" },
                isVendorBehaviorEquivalent = false
            };
        }, "level", "reportFormat", "persistReport", "persistResult", "projectId");
    }

    private static int ReadSimulationLevel(JsonElement args)
    {
        if (!args.TryGetProperty("level", out JsonElement value))
            return 1;
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out int level) || level is not (0 or 1))
            throw new WorkflowPayloadException("E_SIM_LEVEL_UNSUPPORTED", "'level' must be 0 (structural validation) or 1 (bounded simulation).", "level");
        return level;
    }

    private static ArtifactSimulationInput? ReadArtifactSimulationInput(JsonElement args, EngineeringProjectArtifactStore? store)
    {
        using JsonDocument payloadDocument = JsonDocument.Parse(RequiredPayload(args));
        JsonElement payload = payloadDocument.RootElement;
        if (payload.ValueKind != JsonValueKind.Object
            || (!payload.TryGetProperty("projectId", out _) && !payload.TryGetProperty("programArtifactId", out _)))
            return null;
        if (new[] { "program", "project", "variables" }.Any(name => payload.TryGetProperty(name, out _)))
            throw new WorkflowPayloadException("E_SIM_INPUT_MODE", "Provide either an artifact reference or inline project/program/variables, not both.", "payload");
        ArtifactSimulationEnvelope reference = JsonSerializer.Deserialize<ArtifactSimulationEnvelope>(payload.GetRawText(), StrictOptions)
            ?? throw new WorkflowPayloadException("E_WORKFLOW_SCHEMA", "Artifact reference payload must be an object.", "payload");
        if (string.IsNullOrWhiteSpace(reference.ProjectId) || reference.ProjectId.Length > EngineeringProjectArtifactStore.MaxProjectIdChars)
            throw new WorkflowPayloadException("E_PROJECT_ID_REQUIRED", "Artifact reference requires a bounded projectId.", "payload.projectId");
        if (string.IsNullOrWhiteSpace(reference.ProgramArtifactId))
            throw new WorkflowPayloadException("E_ARTIFACT_ID_INVALID", "Artifact reference requires a programArtifactId.", "payload.programArtifactId");
        if (store is null)
            throw new WorkflowPayloadException("E_ARTIFACT_STORE_UNAVAILABLE", "Artifact-backed tests require the configured project store.", "payload.programArtifactId");

        StoredEngineeringProjectSnapshot project = store.ReadProjectSnapshot(reference.ProjectId);
        StoredEngineeringArtifactContent program = store.ReadArtifact(reference.ProjectId, reference.ProgramArtifactId, "ladder-ir-json");
        using JsonDocument projectDocument = JsonDocument.Parse(project.Content);
        using JsonDocument programDocument = JsonDocument.Parse(program.Content);
        var diagnostics = ValidateSimulationSchemas(projectDocument.RootElement, programDocument.RootElement);
        LadderProgram? ladder = diagnostics.Any(d => d.Severity == Engineering.Models.DiagnosticSeverity.Error)
            ? null : JsonSerializer.Deserialize<LadderProgram>(program.Content, StrictOptions);
        string programId = programDocument.RootElement.ValueKind == JsonValueKind.Object
            && programDocument.RootElement.TryGetProperty("programId", out JsonElement id) && id.ValueKind == JsonValueKind.String
                ? id.GetString() ?? string.Empty : string.Empty;
        var source = new ArtifactSimulationSource("artifact_reference", reference.ProjectId, reference.ProgramArtifactId,
            project.Artifact.Sha256, program.Artifact.Sha256, false, "complete_program");
        return new(new SimulationEnvelope(ladder, reference.Scenario, project.Project.Variables, project.Project,
            reference.TestedRequirementIds), diagnostics, source, programId);
    }

    private static SimulationResult CopySimulationWithDiagnostics(SimulationResult result, IReadOnlyList<EngineeringDiagnostic> additional)
        => new()
        {
            Passed = result.Passed, ScenarioId = result.ScenarioId, ProgramId = result.ProgramId,
            ScanCount = result.ScanCount, CycleMs = result.CycleMs, HorizonMs = result.HorizonMs,
            Trace = result.Trace, AssertionResults = result.AssertionResults, FinalValues = result.FinalValues,
            Diagnostics = additional.Concat(result.Diagnostics).ToArray(),
            ProgramHash = result.ProgramHash, ScenarioHash = result.ScenarioHash, TraceHash = result.TraceHash
        };

    private static IReadOnlyList<EngineeringDiagnostic> ValidateSimulationSchemas(JsonElement project, JsonElement program)
        => EngineeringJsonSchemaValidator.Validate(EngineeringSchemaKind.Project, project).Diagnostics
            .Select(d => new EngineeringDiagnostic(d.Code, d.Message, "$/project" + d.Path))
            .Concat(EngineeringJsonSchemaValidator.Validate(EngineeringSchemaKind.Ladder, program).Diagnostics
                .Select(d => new EngineeringDiagnostic(d.Code, d.Message, "$/program" + d.Path))).ToArray();

    private static IReadOnlyList<EngineeringDiagnostic> ValidateLevel0Schemas(JsonElement args)
    {
        using JsonDocument payloadDocument = JsonDocument.Parse(RequiredPayload(args));
        JsonElement payload = payloadDocument.RootElement;
        if (payload.ValueKind != JsonValueKind.Object)
            return [new EngineeringDiagnostic("E_SCHEMA_ROOT_TYPE", "Level 0 payload must be a JSON object.", "$")];

        var diagnostics = new List<EngineeringDiagnostic>();
        if (!payload.TryGetProperty("project", out JsonElement project))
            diagnostics.Add(new EngineeringDiagnostic("E_LEVEL0_PROJECT_REQUIRED", "Level 0 validation requires an Engineering Project in payload.project.", "$/project"));
        else
            diagnostics.AddRange(EngineeringJsonSchemaValidator.Validate(EngineeringSchemaKind.Project, project).Diagnostics
                .Select(d => new EngineeringDiagnostic(d.Code, d.Message, "$/project" + d.Path)));

        if (!payload.TryGetProperty("program", out JsonElement program))
            diagnostics.Add(new EngineeringDiagnostic("E_WORKFLOW_SCHEMA", "Level 0 validation requires Ladder IR in payload.program.", "$/program"));
        else
            diagnostics.AddRange(EngineeringJsonSchemaValidator.Validate(EngineeringSchemaKind.Ladder, program).Diagnostics
                .Select(d => new EngineeringDiagnostic(d.Code, d.Message, "$/program" + d.Path)));
        return diagnostics;
    }

    private static object BuildLevel0SchemaFailure(
        JsonElement args,
        IReadOnlyList<EngineeringDiagnostic> schemaDiagnostics,
        bool persistResult,
        string? projectId,
        EngineeringProjectArtifactStore? projectStore)
    {
        string programId = string.Empty;
        string? programHash = null;
        try
        {
            using JsonDocument payloadDocument = JsonDocument.Parse(RequiredPayload(args));
            if (payloadDocument.RootElement.TryGetProperty("program", out JsonElement program))
            {
                if (program.ValueKind == JsonValueKind.Object
                    && program.TryGetProperty("programId", out JsonElement id)
                    && id.ValueKind == JsonValueKind.String)
                    programId = id.GetString() ?? string.Empty;
                programHash = Sha256(program.GetRawText());
            }
        }
        catch (JsonException)
        {
            // ValidateLevel0Schemas already returned a stable JSON diagnostic.
        }

        var result = new SimulationResult
        {
            Passed = false,
            ScenarioId = "level0-structural-validation",
            ProgramId = programId,
            ScanCount = 0,
            Diagnostics = schemaDiagnostics,
            ProgramHash = programHash
        };
        StoredEngineeringArtifact? artifact = null;
        string persistenceStatus = persistResult ? "failed" : "not_requested";
        object[] persistenceDiagnostics = Array.Empty<object>();
        if (persistResult)
        {
            try
            {
                artifact = projectStore!.SaveSimulationResult(projectId!, EngineeringJson.Serialize(result));
                persistenceStatus = "persisted";
            }
            catch (EngineeringProjectStoreException ex)
            {
                persistenceDiagnostics = [new { code = ex.Code, message = ex.Message, path = ex.Path, severity = "Error" }];
            }
        }

        EngineeringStaticRuleAssessment[] unevaluatedRules = Enumerable.Range(1, 15)
            .Select(index => new EngineeringStaticRuleAssessment(
                $"STATIC{index:000}",
                EngineeringStaticRuleStatus.NotEvaluated,
                0,
                "Rule evaluation was blocked by invalid JSON Schema input."))
            .ToArray();
        return new
        {
            status = "invalid",
            capabilityStatus = "Experimental",
            level = 0,
            result,
            validation = new { rules = unevaluatedRules, evaluatedRuleCount = 0, notEvaluatedRuleCount = unevaluatedRules.Length },
            simulationResultPersistence = new { status = persistenceStatus, persisted = artifact is not null, artifact },
            diagnostics = persistenceDiagnostics,
            vendorCompile = new { status = "not_run" },
            isVendorBehaviorEquivalent = false
        };
    }

    private static (bool PersistReport, bool PersistResult, string? ProjectId) ReadSimulationPersistence(
        JsonElement args,
        SimulationReportFormat? reportFormat,
        string? referenceProjectId = null)
    {
        bool persistReport = ReadOptionalPersistenceFlag(args, "persistReport", "E_REPORT_PERSISTENCE_TYPE");
        bool persistResult = ReadOptionalPersistenceFlag(args, "persistResult", "E_RESULT_PERSISTENCE_TYPE");

        string? projectId = null;
        if (args.TryGetProperty("projectId", out JsonElement projectIdElement))
        {
            if (projectIdElement.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(projectIdElement.GetString())
                || projectIdElement.GetString()!.Length > EngineeringProjectArtifactStore.MaxProjectIdChars)
            {
                throw new WorkflowPayloadException(
                    "E_PROJECT_ID_REQUIRED",
                    $"'projectId' must contain 1..{EngineeringProjectArtifactStore.MaxProjectIdChars} characters.",
                    "projectId");
            }

            projectId = projectIdElement.GetString();
        }

        if (persistReport && reportFormat is null)
            throw new WorkflowPayloadException("E_REPORT_FORMAT_REQUIRED", "Set reportFormat to json, markdown, or html when persisting a simulation report.", "reportFormat");
        if (referenceProjectId is not null)
        {
            if (projectId is not null && !string.Equals(projectId, referenceProjectId, StringComparison.Ordinal))
                throw new WorkflowPayloadException("E_SIM_PROJECT_MISMATCH", "Top-level projectId must match the referenced source project.", "projectId");
            return (persistReport, persistResult, referenceProjectId);
        }
        if ((persistReport || persistResult) && projectId is null)
            throw new WorkflowPayloadException("E_PROJECT_ID_REQUIRED", "A persisted projectId is required when persisting simulation output.", "projectId");
        if (!persistReport && !persistResult && projectId is not null)
        {
            string code = reportFormat is null ? "E_RESULT_PERSISTENCE_REQUIRED" : "E_REPORT_PERSISTENCE_REQUIRED";
            string message = reportFormat is null
                ? "Set persistResult or persistReport to true when supplying projectId."
                : "Set persistReport or persistResult to true when supplying projectId with a report format.";
            throw new WorkflowPayloadException(code, message, "projectId");
        }

        return (persistReport, persistResult, projectId);
    }

    private static bool ReadOptionalPersistenceFlag(JsonElement args, string name, string errorCode)
    {
        if (!args.TryGetProperty(name, out JsonElement value))
            return false;
        if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new WorkflowPayloadException(errorCode, $"'{name}' must be a boolean.", name);
        return value.GetBoolean();
    }

    private static (string Name, SimulationReportFormat? Format) ReadReportFormat(JsonElement args)
    {
        if (!args.TryGetProperty("reportFormat", out JsonElement formatElement) || formatElement.ValueKind == JsonValueKind.Null)
        {
            return ("none", null);
        }

        if (formatElement.ValueKind != JsonValueKind.String)
        {
            throw new WorkflowPayloadException(
                "E_REPORT_FORMAT_TYPE",
                "'reportFormat' must be a string: one of 'none', 'json', 'markdown', 'html'.",
                "reportFormat");
        }

        string? raw = formatElement.GetString();
        return raw switch
        {
            "none" => ("none", null),
            "json" => ("json", SimulationReportFormat.Json),
            "markdown" => ("markdown", SimulationReportFormat.Markdown),
            "html" => ("html", SimulationReportFormat.Html),
            _ => throw new WorkflowPayloadException(
                "E_REPORT_FORMAT_UNSUPPORTED",
                $"Unsupported reportFormat '{raw}'; expected one of 'none', 'json', 'markdown', 'html'.",
                "reportFormat")
        };
    }

    private static string GetReportContentType(SimulationReportFormat format) => format switch
    {
        SimulationReportFormat.Json => "application/json",
        SimulationReportFormat.Markdown => "text/markdown",
        SimulationReportFormat.Html => "text/html",
        _ => throw new ArgumentOutOfRangeException(nameof(format), format, "Unsupported simulation report format.")
    };

    public static Task<object> GetQuestionsAsync(JsonElement args, CancellationToken cancellationToken)
        => GetQuestionsAsync(args, cancellationToken, configuredLlmProvider: null);

    public static Task<object> GetQuestionsAsync(
        JsonElement args,
        CancellationToken cancellationToken,
        IRequirementAnalysisProvider? configuredLlmProvider)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ExecuteAsync(args, "get_questions", async () =>
        {
            AnalysisEnvelope envelope = Deserialize<AnalysisEnvelope>(args);
            (IRequirementAnalysisProvider provider, string providerName, string? model, string? promptVersion) =
                SelectAnalysisProvider(envelope, configuredLlmProvider);
            RequirementAnalysisResult result = await Application.AnalyzeAsync(envelope.Request, provider, cancellationToken).ConfigureAwait(false);
            return new
            {
                status = "draft",
                analysisMode = NormalizeAnalysisMode(envelope.AnalysisMode),
                provider = providerName,
                model,
                promptVersion,
                clarificationQuestions = result.ClarificationQuestions,
                diagnostics = result.Diagnostics
            };
        });
    }

    public static Task<object> CreateProjectAsync(
        JsonElement args,
        CancellationToken cancellationToken,
        EngineeringProjectArtifactStore projectStore)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Execute(args, "create_project", () =>
        {
            EngineeringProject project = Deserialize<EngineeringProject>(args);
            IReadOnlyList<EngineeringDiagnostic> diagnostics = EngineeringModelValidator.ValidateStrict(project);
            if (diagnostics.Any(d => d.Severity == Engineering.Models.DiagnosticSeverity.Error))
            {
                return new
                {
                    status = "invalid",
                    capabilityStatus = "Experimental",
                    project,
                    diagnostics,
                    workspacePersisted = false,
                    nativeVendorArtifactGenerated = false,
                    vendorCompile = new { status = "not_run" }
                };
            }

            PersistedEngineeringProject saved = projectStore.SaveProject(project);
            return new
            {
                status = "draft",
                capabilityStatus = "Experimental",
                project,
                diagnostics,
                workspacePersisted = true,
                created = saved.Created,
                workspacePath = saved.Artifact.RelativePath,
                projectSha256 = saved.Artifact.Sha256,
                artifacts = new[] { saved.Artifact },
                nativeVendorArtifactGenerated = false,
                vendorCompile = new { status = "not_run" }
            };
        });
    }

    public static Task<object> GetArtifactsAsync(
        JsonElement args,
        CancellationToken cancellationToken,
        EngineeringProjectArtifactStore projectStore)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Execute(args, "get_artifacts", () =>
        {
            bool hasProjectId = args.TryGetProperty("projectId", out JsonElement projectIdElement);
            bool hasPayload = args.TryGetProperty("payload", out _);
            if (hasProjectId && hasPayload)
                throw new WorkflowPayloadException("E_WORKFLOW_ARGUMENT", "Provide either projectId or payload, not both.", "arguments");

            if (hasProjectId)
            {
                if (projectIdElement.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(projectIdElement.GetString()))
                    throw new WorkflowPayloadException("E_PROJECT_ID_REQUIRED", "A non-empty projectId is required.", "projectId");

                string projectId = projectIdElement.GetString()!;
                IReadOnlyList<StoredEngineeringArtifact> storedArtifacts = projectStore.GetArtifacts(projectId);
                if (storedArtifacts.Count == 0)
                {
                    return new
                    {
                        status = "not_found",
                        capabilityStatus = "Experimental",
                        projectId,
                        artifacts = Array.Empty<StoredEngineeringArtifact>(),
                        diagnostics = new[] { new { code = "E_PROJECT_NOT_FOUND", message = "No persisted project artifacts were found.", path = "projectId", severity = "Error" } }
                    };
                }

                return new
                {
                    status = "available",
                    capabilityStatus = "Experimental",
                    projectId,
                    artifacts = storedArtifacts,
                    diagnostics = Array.Empty<object>()
                };
            }

            JsonElement payload = JsonDocument.Parse(RequiredPayload(args)).RootElement.Clone();
            string canonical = Canonicalize(payload);
            string hash = Sha256(canonical);
            return new
            {
                status = "available",
                capabilityStatus = "Experimental",
                artifacts = new[]
                {
                    new { artifactId = $"inline-{hash[..16]}", kind = "inline-json", sha256 = hash, size = System.Text.Encoding.UTF8.GetByteCount(canonical), persisted = false }
                },
                diagnostics = Array.Empty<object>()
            };
        }, "projectId");
    }

    public static Task<object> CompareAsync(JsonElement args, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Execute(args, "compare", () =>
        {
            CompareEnvelope envelope = Deserialize<CompareEnvelope>(args);
            string left = Canonicalize(envelope.Left);
            string right = Canonicalize(envelope.Right);
            return new
            {
                status = left == right ? "equal" : "different",
                capabilityStatus = "Experimental",
                leftHash = Sha256(left),
                rightHash = Sha256(right),
                equal = left == right,
                diagnostics = Array.Empty<object>()
            };
        });
    }

    public static Task<object> UnsupportedBuildAsync(JsonElement args, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<object>(new
        {
            status = "unsupported",
            capabilityStatus = "Unsupported",
            jobId = (string?)null,
            diagnostics = new[] { new { code = "E_VENDOR_BACKEND_UNAVAILABLE", message = "No verified vendor-native engineering backend is configured for this workflow.", severity = "Error" } },
            vendorCompile = new { status = "not_run" },
            evidence = Array.Empty<object>()
        });
    }

    private static Task<object> Execute(JsonElement args, string operation, Func<object> callback, params string[] additionalAllowedArguments)
    {
        try
        {
            ValidateArgs(args, additionalAllowedArguments);
            return Task.FromResult(callback());
        }
        catch (EngineeringProjectStoreException ex)
        {
            return Task.FromResult<object>(new
            {
                status = ex.Code == "E_PROJECT_CONFLICT" ? "conflict" : "invalid",
                capabilityStatus = "Experimental",
                diagnostics = new[] { new { code = ex.Code, message = ex.Message, path = ex.Path, severity = "Error" } },
                operation,
                vendorCompile = new { status = "not_run" }
            });
        }
        catch (WorkflowPayloadException ex)
        {
            return Task.FromResult<object>(new
            {
                status = "invalid",
                capabilityStatus = "Unsupported",
                diagnostics = new[] { new { code = ex.Code, message = ex.Message, path = ex.Path, severity = "Error" } },
                operation,
                vendorCompile = new { status = "not_run" }
            });
        }
        catch (JsonException ex)
        {
            return Task.FromResult<object>(new
            {
                status = "invalid",
                capabilityStatus = "Unsupported",
                diagnostics = new[] { new { code = "E_WORKFLOW_JSON", message = "Payload does not match the bounded workflow schema.", path = ex.Path ?? "$", severity = "Error" } },
                operation,
                vendorCompile = new { status = "not_run" }
            });
        }
        catch (ArgumentException ex)
        {
            return Task.FromResult<object>(new
            {
                status = "invalid",
                capabilityStatus = "Unsupported",
                diagnostics = new[] { new { code = "E_WORKFLOW_ARGUMENT", message = ex.Message, path = "payload", severity = "Error" } },
                operation,
                vendorCompile = new { status = "not_run" }
            });
        }
    }

    private static async Task<object> ExecuteAsync(JsonElement args, string operation, Func<Task<object>> callback)
    {
        try
        {
            ValidateArgs(args, Array.Empty<string>());
            return await callback().ConfigureAwait(false);
        }
        catch (WorkflowPayloadException ex)
        {
            return new
            {
                status = "invalid",
                capabilityStatus = "Unsupported",
                diagnostics = new[] { new { code = ex.Code, message = ex.Message, path = ex.Path, severity = "Error" } },
                operation,
                vendorCompile = new { status = "not_run" }
            };
        }
        catch (JsonException ex)
        {
            return new
            {
                status = "invalid",
                capabilityStatus = "Unsupported",
                diagnostics = new[] { new { code = "E_WORKFLOW_JSON", message = "Payload does not match the bounded workflow schema.", path = ex.Path ?? "$", severity = "Error" } },
                operation,
                vendorCompile = new { status = "not_run" }
            };
        }
        catch (ArgumentException ex)
        {
            return new
            {
                status = "invalid",
                capabilityStatus = "Unsupported",
                diagnostics = new[] { new { code = "E_WORKFLOW_ARGUMENT", message = ex.Message, path = "payload", severity = "Error" } },
                operation,
                vendorCompile = new { status = "not_run" }
            };
        }
        catch (ProviderCallException ex)
        {
            return new
            {
                status = "failed",
                capabilityStatus = "Experimental",
                diagnostics = new[]
                {
                    new
                    {
                        code = ex.TimedOut ? "E_LLM_PROVIDER_TIMEOUT" : "E_LLM_PROVIDER_FAILED",
                        message = ex.TimedOut
                            ? "The configured requirement provider timed out. No analysis result was produced."
                            : "The configured requirement provider failed. Provider details were withheld.",
                        path = "provider",
                        severity = "Error"
                    }
                },
                operation,
                vendorCompile = new { status = "not_run" }
            };
        }
        catch (OperationCanceledException)
        {
            // Provider cancellation is allowed to propagate to the MCP request dispatcher.
            throw;
        }
        catch
        {
            return new
            {
                status = "failed",
                capabilityStatus = "Experimental",
                diagnostics = new[] { new { code = "E_ANALYSIS_FAILED", message = "Requirement analysis failed. Internal and provider details were withheld.", path = "analysis", severity = "Error" } },
                operation,
                vendorCompile = new { status = "not_run" }
            };
        }
    }

    private static (IRequirementAnalysisProvider Provider, string ProviderName, string? Model, string? PromptVersion) SelectAnalysisProvider(
        AnalysisEnvelope envelope,
        IRequirementAnalysisProvider? configuredLlmProvider)
    {
        string mode = NormalizeAnalysisMode(envelope.AnalysisMode);
        if (mode == "structured")
            return (new InlineRequirementProvider(envelope.Proposal ?? RequirementAnalysisProposal.Empty), "structured_proposal", null, null);

        if (mode == "llm")
        {
            if (configuredLlmProvider is null)
                throw new WorkflowPayloadException(
                    "E_LLM_PROVIDER_DISABLED",
                    "LLM requirement analysis is disabled or not configured. Set PLC_MCP_LLM_ENABLED=true and configure the endpoint, model, and API key before selecting analysisMode='llm'.",
                    "analysisMode");

            if (configuredLlmProvider is OpenAiCompatibleRequirementAnalysisProvider openAiProvider)
                return (new SanitizedRequirementProvider(configuredLlmProvider), "openai_compatible", openAiProvider.Options.Model?.Trim(), OpenAiCompatibleRequirementAnalysisProvider.PromptVersion);

            return (new SanitizedRequirementProvider(configuredLlmProvider), "configured_provider", null, null);
        }

        throw new WorkflowPayloadException(
            "E_ANALYSIS_MODE_UNSUPPORTED",
            "analysisMode must be either 'structured' or 'llm'.",
            "analysisMode");
    }

    private static string NormalizeAnalysisMode(string? mode)
        => string.IsNullOrWhiteSpace(mode) ? "structured" : mode.Trim().ToLowerInvariant();

    private static T Deserialize<T>(JsonElement args)
    {
        string payload = RequiredPayload(args);
        return JsonSerializer.Deserialize<T>(payload, StrictOptions)
            ?? throw new WorkflowPayloadException("E_WORKFLOW_SCHEMA", "Payload must contain a JSON object matching the workflow schema.", "payload");
    }

    private static string RequiredPayload(JsonElement args)
    {
        if (!args.TryGetProperty("payload", out JsonElement payload) || payload.ValueKind != JsonValueKind.String)
            throw new WorkflowPayloadException("E_WORKFLOW_PAYLOAD_REQUIRED", "A JSON string payload is required.", "payload");
        string value = payload.GetString() ?? string.Empty;
        if (value.Length is 0 or > MaxPayloadChars)
            throw new WorkflowPayloadException("E_WORKFLOW_PAYLOAD_SIZE", $"Payload must contain 1..{MaxPayloadChars} characters.", "payload");
        return value;
    }

    private static void ValidateArgs(JsonElement args, IReadOnlyCollection<string> additionalAllowedArguments)
    {
        if (args.ValueKind != JsonValueKind.Object)
            throw new WorkflowPayloadException("E_WORKFLOW_ARGUMENTS", "Tool arguments must be a JSON object.", "arguments");
        foreach (JsonProperty property in args.EnumerateObject())
            if (property.Name != "payload" && !additionalAllowedArguments.Contains(property.Name, StringComparer.Ordinal))
                throw new WorkflowPayloadException("E_WORKFLOW_ARGUMENT", $"Unknown argument '{property.Name}'.", property.Name);
    }

    private static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions(EngineeringJson.Options)
        {
            MaxDepth = 64,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
        };
        return options;
    }

    private static string Canonicalize<T>(T value) => JsonSerializer.Serialize(value, StrictOptions);

    private static string Sha256(string value)
    {
        byte[] hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private sealed record AnalysisEnvelope(
        RequirementAnalysisRequest Request,
        RequirementAnalysisProposal? Proposal = null,
        string AnalysisMode = "structured");

    private sealed record GenerationEnvelope(
        EngineeringProject Project,
        DeterministicGenerationRequest? Request = null,
        StateMachineLoweringRequest? Lowering = null);

    private sealed record SimulationEnvelope(
        LadderProgram? Program,
        VerificationScenario? Scenario = null,
        IReadOnlyList<EngineeringVariable>? Variables = null,
        EngineeringProject? Project = null,
        IReadOnlyCollection<string>? TestedRequirementIds = null);

    private sealed record ArtifactSimulationEnvelope(
        string ProjectId,
        string ProgramArtifactId,
        VerificationScenario? Scenario = null,
        IReadOnlyCollection<string>? TestedRequirementIds = null);

    private sealed record ArtifactSimulationSource(
        string Kind, string ProjectId, string ProgramArtifactId, string ProjectSha256,
        string ProgramArtifactSha256, bool IsVendorNative, string ValidatedScope);

    private sealed record ArtifactSimulationInput(
        SimulationEnvelope Envelope, IReadOnlyList<EngineeringDiagnostic> SchemaDiagnostics,
        ArtifactSimulationSource Source, string ProgramId);

    private sealed record CompareEnvelope(JsonElement Left, JsonElement Right);

    private sealed class InlineRequirementProvider : IRequirementAnalysisProvider
    {
        private readonly RequirementAnalysisProposal _proposal;

        public InlineRequirementProvider(RequirementAnalysisProposal proposal)
        {
            _proposal = proposal ?? RequirementAnalysisProposal.Empty;
        }

        public Task<RequirementAnalysisProposal> ProposeAsync(RequirementAnalysisRequest request, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(_proposal);
        }
    }

    private sealed class SanitizedRequirementProvider : IRequirementAnalysisProvider
    {
        private readonly IRequirementAnalysisProvider _inner;

        public SanitizedRequirementProvider(IRequirementAnalysisProvider inner) => _inner = inner;

        public async Task<RequirementAnalysisProposal> ProposeAsync(
            RequirementAnalysisRequest request,
            CancellationToken cancellationToken = default)
        {
            try
            {
                return await _inner.ProposeAsync(request, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (TimeoutException)
            {
                throw new ProviderCallException(timedOut: true);
            }
            catch
            {
                throw new ProviderCallException(timedOut: false);
            }
        }
    }

    private sealed class ProviderCallException(bool timedOut) : Exception
    {
        public bool TimedOut { get; } = timedOut;
    }

    private sealed class WorkflowPayloadException : Exception
    {
        public WorkflowPayloadException(string code, string message, string path) : base(message)
        {
            Code = code;
            Path = path;
        }

        public string Code { get; }
        public string Path { get; }
    }
}
