using PlcMcp.Contracts.Models;
using PlcMcp.Engineering.Domain;
using PlcMcp.Engineering.Models;

namespace PlcMcp.Engineering.Planning;

/// <summary>
/// Deterministic Phase 2 project planner that composes structured requirements,
/// configurable conveyor/motor templates, and I/O suggestions/confirmed bindings
/// into a validated <see cref="EngineeringProject"/> without fabricating hardware facts.
/// </summary>
public sealed class ControlProjectPlanner
{
    private readonly IoPlanningService _ioPlanningService;
    private readonly ConveyorMotorTemplate _conveyorMotorTemplate;

    public ControlProjectPlanner()
        : this(new IoPlanningService(), new ConveyorMotorTemplate())
    {
    }

    public ControlProjectPlanner(
        IoPlanningService ioPlanningService,
        ConveyorMotorTemplate conveyorMotorTemplate)
    {
        _ioPlanningService = ioPlanningService ?? throw new ArgumentNullException(nameof(ioPlanningService));
        _conveyorMotorTemplate = conveyorMotorTemplate ?? throw new ArgumentNullException(nameof(conveyorMotorTemplate));
    }

    public ControlProjectPlanResult Plan(ControlProjectPlanRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var diagnostics = new List<EngineeringDiagnostic>();
        var questions = new List<string>();

        var projectId = PlanningHelpers.Clean(request.ProjectId) ?? string.Empty;
        var projectName = PlanningHelpers.Clean(request.ProjectName) ?? string.Empty;
        if (projectId.Length == 0)
        {
            diagnostics.Add(new("PLAN_REQUIRED_PROJECT_ID", "ProjectId is required.", "projectId", DiagnosticSeverity.Error));
        }
        if (projectName.Length == 0)
        {
            diagnostics.Add(new("PLAN_REQUIRED_PROJECT_NAME", "ProjectName is required.", "name", DiagnosticSeverity.Error));
        }
        if (request.TaskCycleMs is <= 0)
        {
            diagnostics.Add(new("PLAN_INVALID_PROJECT_CYCLE", "TaskCycleMs must be positive when provided.", "taskCycleMs", DiagnosticSeverity.Error));
        }

        if (request.Vendor is { } vendor && !Enum.IsDefined(vendor))
        {
            diagnostics.Add(new("PLAN_INVALID_VENDOR", $"Vendor '{vendor}' is not defined.", "vendor", DiagnosticSeverity.Error));
        }

        if (request.Vendor is null)
        {
            questions.Add("Confirm the PLC vendor and product line.");
        }
        if (string.IsNullOrWhiteSpace(request.CpuModel))
        {
            questions.Add("Confirm the exact PLC CPU model before planning a vendor project.");
        }
        if (string.IsNullOrWhiteSpace(request.EngineeringSoftwareName) || string.IsNullOrWhiteSpace(request.EngineeringSoftwareVersion))
        {
            questions.Add("Confirm the engineering IDE name and version before any native project or compile claim.");
        }

        var normalizedRequirements = NormalizeRequirements(request.Requirements, diagnostics);
        var requirementIds = normalizedRequirements
            .Select(r => r.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var templateResults = new List<ConveyorMotorTemplateResult>();
        var combinedSignals = new List<IoSignalSpec>();
        var devices = new List<EngineeringDevice>();
        var stateMachines = new List<StateMachine>();
        var interlocks = new List<InterlockDefinition>();
        var alarms = new List<AlarmDefinition>();
        var templateTraceLinks = new List<PlanningTraceLink>();
        var requiresSafetyReview = normalizedRequirements.Any(r => r.Category == RequirementCategory.SafetyRelated);

        var seenDeviceIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var templateList = request.ConveyorMotorTemplates ?? Array.Empty<ConveyorMotorTemplateOptions>();
        for (var index = 0; index < templateList.Count; index++)
        {
            var templateOptions = templateList[index];
            if (templateOptions is null)
            {
                diagnostics.Add(new("PLAN_NULL_ENTRY", "Conveyor/motor template option entry must not be null.", $"conveyorMotorTemplates[{index}]", DiagnosticSeverity.Error));
                continue;
            }

            var templateResult = _conveyorMotorTemplate.Generate(new ConveyorMotorTemplateRequest(
                Options: templateOptions,
                Requirements: normalizedRequirements,
                ConfirmedAddresses: null));

            templateResults.Add(templateResult);
            foreach (var diag in templateResult.Diagnostics.Where(d => d.Code != "PLAN_UNCONFIRMED_IO_ADDRESS"))
            {
                diagnostics.Add(diag);
            }
            if (templateResult.RequiresSafetyReview)
            {
                requiresSafetyReview = true;
            }
            foreach (var q in templateResult.ClarificationQuestions.Where(q => !q.StartsWith("Confirm physical address for I/O variable ", StringComparison.Ordinal)))
            {
                questions.Add(q);
            }

            if (templateResult.Device is not null)
            {
                if (!seenDeviceIds.Add(templateResult.Device.Id))
                {
                    diagnostics.Add(new(
                        "PLAN_DUPLICATE_DEVICE_ID",
                        $"Device '{templateResult.Device.Id}' is declared by multiple templates.",
                        $"conveyorMotorTemplates[{index}].deviceId",
                        DiagnosticSeverity.Error));
                    continue;
                }

                devices.Add(templateResult.Device);
            }

            if (templateResult.StateMachine is not null)
            {
                stateMachines.Add(templateResult.StateMachine);
            }

            interlocks.AddRange(templateResult.Interlocks);
            alarms.AddRange(templateResult.Alarms);
            templateTraceLinks.AddRange(templateResult.TraceLinks);

            foreach (var variable in templateResult.Variables)
            {
                combinedSignals.Add(new IoSignalSpec(
                    Symbol: variable.Symbol,
                    DataType: variable.DataType,
                    Direction: variable.Direction,
                    DisplayName: variable.DisplayName,
                    Description: variable.Description,
                    DeviceId: variable.DeviceId,
                    InitialValue: variable.InitialValue,
                    Retain: variable.Retain,
                    Comment: variable.Comment,
                    SourceRequirementIds: variable.SourceRequirementIds,
                    SafetyClassification: variable.SafetyClassification));
            }
        }

        if (request.AdditionalIoSignals is not null)
        {
            combinedSignals.AddRange(request.AdditionalIoSignals);
        }

        var knownDeviceIds = devices
            .Select(d => d.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var ioResult = _ioPlanningService.Plan(new IoPlanningRequest(
            Signals: combinedSignals,
            ConfirmedAddresses: request.ConfirmedAddresses,
            KnownRequirementIds: requirementIds,
            KnownDeviceIds: knownDeviceIds));

        diagnostics.AddRange(ioResult.Diagnostics);
        questions.AddRange(ioResult.ClarificationQuestions);

        if (ioResult.Variables.Any(v => v.SafetyClassification.Contains("安全", StringComparison.OrdinalIgnoreCase) ||
                                        v.SafetyClassification.Contains("safety", StringComparison.OrdinalIgnoreCase) ||
                                        v.SafetyClassification.Contains("sil", StringComparison.OrdinalIgnoreCase)))
        {
            requiresSafetyReview = true;
        }

        var sortedDevices = devices
            .OrderBy(d => d.Id, StringComparer.OrdinalIgnoreCase)
            .ThenBy(d => d.Id, StringComparer.Ordinal)
            .ToArray();
        var sortedMachines = stateMachines
            .OrderBy(m => m.Id, StringComparer.OrdinalIgnoreCase)
            .ThenBy(m => m.Id, StringComparer.Ordinal)
            .ToArray();
        var sortedInterlocks = interlocks
            .OrderBy(i => i.Id, StringComparer.OrdinalIgnoreCase)
            .ThenBy(i => i.Id, StringComparer.Ordinal)
            .ToArray();
        var sortedAlarms = alarms
            .OrderBy(a => a.Id, StringComparer.OrdinalIgnoreCase)
            .ThenBy(a => a.Id, StringComparer.Ordinal)
            .ToArray();

        var allTraceLinks = BuildAllTraceLinks(
            sortedDevices,
            sortedMachines,
            ioResult.Variables,
            sortedInterlocks,
            sortedAlarms,
            templateTraceLinks);

        var enrichedRequirements = EnrichRequirementsWithTraceLinks(normalizedRequirements, allTraceLinks);

        var project = new EngineeringProject
        {
            SchemaVersion = "1.0",
            ProjectId = projectId,
            Name = projectName,
            Description = PlanningHelpers.Clean(request.Description),
            Vendor = request.Vendor is { } validVendor && Enum.IsDefined(validVendor) ? validVendor : PlcVendor.Generic,
            ProductLine = PlanningHelpers.Clean(request.ProductLine),
            CpuModel = PlanningHelpers.Clean(request.CpuModel),
            EngineeringSoftware = string.IsNullOrWhiteSpace(request.EngineeringSoftwareName)
                ? null
                : new EngineeringSoftware(
                    request.EngineeringSoftwareName.Trim(),
                    PlanningHelpers.Clean(request.EngineeringSoftwareVersion)),
            TaskCycleMs = request.TaskCycleMs,
            LanguagePreference = PlanningHelpers.NormalizeSortedStrings(request.LanguagePreference),
            Variables = ioResult.Variables,
            Devices = sortedDevices,
            Requirements = enrichedRequirements,
            StateMachines = sortedMachines,
            Interlocks = sortedInterlocks,
            Alarms = sortedAlarms,
            VendorExtensions = new Dictionary<string, string>(StringComparer.Ordinal)
        };

        var validatorDiagnostics = EngineeringModelValidator.Validate(project);
        diagnostics.AddRange(validatorDiagnostics);

        var deduplicatedDiagnostics = diagnostics
            .Distinct()
            .ToArray();

        return new ControlProjectPlanResult(
            Project: project,
            IoSuggestions: ioResult.Suggestions,
            TemplateResults: templateResults,
            TraceLinks: allTraceLinks,
            UnassignedIoSymbols: ioResult.UnassignedIoSymbols,
            ClarificationQuestions: PlanningHelpers.SortDistinctQuestions(questions),
            Diagnostics: PlanningHelpers.SortDiagnostics(deduplicatedDiagnostics),
            RequiresEngineerReview: true,
            RequiresSafetyReview: requiresSafetyReview,
            NativeVendorArtifactGenerated: false);
    }

    private static IReadOnlyList<EngineeringRequirement> NormalizeRequirements(
        IReadOnlyList<EngineeringRequirement>? source,
        ICollection<EngineeringDiagnostic> diagnostics)
    {
        if (source is null || source.Count == 0)
        {
            return Array.Empty<EngineeringRequirement>();
        }

        var result = new List<EngineeringRequirement>(source.Count);
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (var index = 0; index < source.Count; index++)
        {
            var req = source[index];
            var path = $"requirements[{index}]";
            if (req is null)
            {
                diagnostics.Add(new("PLAN_NULL_ENTRY", "Requirement entry must not be null.", path, DiagnosticSeverity.Error));
                continue;
            }

            var id = PlanningHelpers.Clean(req.Id) ?? string.Empty;
            if (id.Length == 0)
            {
                diagnostics.Add(new("PLAN_REQUIRED_REQUIREMENT_ID", "Requirement Id is required.", $"{path}.id", DiagnosticSeverity.Error));
            }
            else if (!seenIds.Add(id))
            {
                diagnostics.Add(new("PLAN_DUPLICATE_REQUIREMENT_ID", $"Requirement id '{id}' is duplicated.", $"{path}.id", DiagnosticSeverity.Error));
            }

            if (!Enum.IsDefined(req.Category))
            {
                diagnostics.Add(new("PLAN_INVALID_REQUIREMENT_CATEGORY", $"Requirement '{id}' has undefined category '{req.Category}'.", $"{path}.category", DiagnosticSeverity.Error));
            }

            result.Add(new EngineeringRequirement
            {
                Id = id,
                Title = PlanningHelpers.Clean(req.Title) ?? string.Empty,
                Description = PlanningHelpers.Clean(req.Description) ?? string.Empty,
                SourceText = PlanningHelpers.Clean(req.SourceText) ?? string.Empty,
                Category = Enum.IsDefined(req.Category) ? req.Category : RequirementCategory.Sequence,
                Priority = req.Priority,
                Preconditions = PlanningHelpers.NormalizeSortedStrings(req.Preconditions),
                Trigger = PlanningHelpers.Clean(req.Trigger),
                ExpectedBehavior = PlanningHelpers.Clean(req.ExpectedBehavior) ?? string.Empty,
                FailureBehavior = PlanningHelpers.Clean(req.FailureBehavior),
                AcceptanceCriteria = PlanningHelpers.NormalizeSortedStrings(req.AcceptanceCriteria),
                Assumptions = PlanningHelpers.NormalizeSortedStrings(req.Assumptions),
                UnresolvedQuestions = PlanningHelpers.NormalizeSortedStrings(req.UnresolvedQuestions),
                TraceLinks = PlanningHelpers.NormalizeSortedStrings(req.TraceLinks)
            });
        }

        return result
            .OrderBy(r => r.Id, StringComparer.OrdinalIgnoreCase)
            .ThenBy(r => r.Id, StringComparer.Ordinal)
            .ToArray();
    }

    private static IReadOnlyList<PlanningTraceLink> BuildAllTraceLinks(
        IReadOnlyList<EngineeringDevice> devices,
        IReadOnlyList<StateMachine> stateMachines,
        IReadOnlyList<EngineeringVariable> variables,
        IReadOnlyList<InterlockDefinition> interlocks,
        IReadOnlyList<AlarmDefinition> alarms,
        IReadOnlyList<PlanningTraceLink> templateTraceLinks)
    {
        var byUri = new Dictionary<string, (string Kind, string Id, HashSet<string> ReqIds)>(StringComparer.OrdinalIgnoreCase);

        void Add(string kind, string id, IEnumerable<string> reqIds, string uri)
        {
            var normalizedReqIds = reqIds
                .Select(PlanningHelpers.Clean)
                .Where(x => x is not null)
                .Select(x => x!)
                .ToArray();
            if (normalizedReqIds.Length == 0) return;

            if (!byUri.TryGetValue(uri, out var entry))
            {
                entry = (kind, id, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
                byUri[uri] = entry;
            }
            foreach (var reqId in normalizedReqIds)
            {
                entry.ReqIds.Add(reqId);
            }
        }

        foreach (var link in templateTraceLinks)
        {
            Add(link.EntityKind, link.EntityId, link.SourceRequirementIds, link.TraceUri);
        }

        foreach (var variable in variables)
        {
            Add("Variable", variable.Symbol, variable.SourceRequirementIds, $"plan:variable:{variable.Symbol}");
        }

        foreach (var interlock in interlocks)
        {
            Add("Interlock", interlock.Id, interlock.SourceRequirementIds, $"plan:interlock:{interlock.Id}");
        }

        foreach (var alarm in alarms)
        {
            Add("Alarm", alarm.Id, alarm.SourceRequirementIds, $"plan:alarm:{alarm.Id}");
        }

        foreach (var device in devices)
        {
            var devReqIds = variables
                .Where(v => string.Equals(v.DeviceId, device.Id, StringComparison.OrdinalIgnoreCase))
                .SelectMany(v => v.SourceRequirementIds);
            Add("Device", device.Id, devReqIds, $"plan:device:{device.Id}");
        }

        foreach (var machine in stateMachines)
        {
            var matchingDevice = devices.FirstOrDefault(d => string.Equals(machine.Id, $"SM-{d.Id}", StringComparison.OrdinalIgnoreCase));
            if (matchingDevice is not null)
            {
                var smReqIds = variables
                    .Where(v => string.Equals(v.DeviceId, matchingDevice.Id, StringComparison.OrdinalIgnoreCase))
                    .SelectMany(v => v.SourceRequirementIds);
                Add("StateMachine", machine.Id, smReqIds, $"plan:stateMachine:{machine.Id}");
            }
        }

        return byUri
            .Select(pair => new PlanningTraceLink(
                EntityKind: pair.Value.Kind,
                EntityId: pair.Value.Id,
                SourceRequirementIds: PlanningHelpers.NormalizeSortedStrings(pair.Value.ReqIds),
                TraceUri: pair.Key))
            .OrderBy(l => l.EntityKind, StringComparer.Ordinal)
            .ThenBy(l => l.EntityId, StringComparer.OrdinalIgnoreCase)
            .ThenBy(l => l.EntityId, StringComparer.Ordinal)
            .ToArray();
    }

    private static IReadOnlyList<EngineeringRequirement> EnrichRequirementsWithTraceLinks(
        IReadOnlyList<EngineeringRequirement> requirements,
        IReadOnlyList<PlanningTraceLink> traceLinks)
    {
        if (requirements.Count == 0)
        {
            return requirements;
        }

        var result = new List<EngineeringRequirement>(requirements.Count);
        foreach (var req in requirements)
        {
            var linkedUris = traceLinks
                .Where(l => l.SourceRequirementIds.Contains(req.Id, StringComparer.OrdinalIgnoreCase))
                .Select(l => l.TraceUri);
            var mergedLinks = PlanningHelpers.NormalizeSortedStrings(req.TraceLinks.Concat(linkedUris));

            result.Add(new EngineeringRequirement
            {
                Id = req.Id,
                Title = req.Title,
                Description = req.Description,
                SourceText = req.SourceText,
                Category = req.Category,
                Priority = req.Priority,
                Preconditions = req.Preconditions,
                Trigger = req.Trigger,
                ExpectedBehavior = req.ExpectedBehavior,
                FailureBehavior = req.FailureBehavior,
                AcceptanceCriteria = req.AcceptanceCriteria,
                Assumptions = req.Assumptions,
                UnresolvedQuestions = req.UnresolvedQuestions,
                TraceLinks = mergedLinks
            });
        }

        return result;
    }
}
