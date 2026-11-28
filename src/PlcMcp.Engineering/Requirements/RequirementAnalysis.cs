using System.Security.Cryptography;
using System.Text;
using PlcMcp.Contracts.Models;
using PlcMcp.Engineering.Domain;
using PlcMcp.Engineering.Models;

namespace PlcMcp.Engineering.Requirements;

public sealed record RequirementAnalysisRequest(
    string SourceText,
    string? ProjectId = null,
    string? ProjectName = null,
    PlcVendor? Vendor = null,
    string? ProductLine = null,
    string? CpuModel = null,
    string? EngineeringSoftwareName = null,
    string? EngineeringSoftwareVersion = null,
    int? TaskCycleMs = null,
    IReadOnlyDictionary<string, string>? ConfirmedAddresses = null);

public sealed record RequirementAnalysisProposal(
    IReadOnlyList<EngineeringRequirement> Requirements,
    IReadOnlyList<EngineeringVariable> Variables,
    IReadOnlyList<EngineeringDevice> Devices,
    IReadOnlyList<StateMachine> StateMachines,
    IReadOnlyList<InterlockDefinition> Interlocks,
    IReadOnlyList<AlarmDefinition> Alarms,
    IReadOnlyList<string> ClarificationQuestions,
    string? Description = null)
{
    public static RequirementAnalysisProposal Empty { get; } = new(
        Array.Empty<EngineeringRequirement>(),
        Array.Empty<EngineeringVariable>(),
        Array.Empty<EngineeringDevice>(),
        Array.Empty<StateMachine>(),
        Array.Empty<InterlockDefinition>(),
        Array.Empty<AlarmDefinition>(),
        Array.Empty<string>());
}

/// <summary>
/// Provider boundary for a structured interpretation of operator requirements.
/// Implementations may call an LLM, but must return data only and must not create
/// vendor project files or execute vendor tools.
/// </summary>
public interface IRequirementAnalysisProvider
{
    Task<RequirementAnalysisProposal> ProposeAsync(
        RequirementAnalysisRequest request,
        CancellationToken cancellationToken = default);
}

public sealed record RequirementAnalysisResult(
    EngineeringProject Project,
    string SourceText,
    IReadOnlyList<string> ClarificationQuestions,
    IReadOnlyList<EngineeringDiagnostic> Diagnostics,
    bool RequiresEngineerReview = true,
    bool RequiresSafetyReview = false,
    bool NativeVendorArtifactGenerated = false);

/// <summary>
/// Validates and normalizes provider output into a traceable engineering draft.
/// Hardware identity and physical I/O addresses are accepted only from the request.
/// The analyzer is deterministic: the same request plus provider proposal always
/// yields the same project model, and no vendor artifact is ever generated here.
/// </summary>
public sealed class RequirementAnalyzer
{
    public const int MaximumSourceTextLength = 20_000;

    private readonly IRequirementAnalysisProvider _provider;

    public RequirementAnalyzer(IRequirementAnalysisProvider provider)
    {
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
    }

    public async Task<RequirementAnalysisResult> AnalyzeAsync(
        RequirementAnalysisRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        string sourceText = request.SourceText?.Trim() ?? string.Empty;
        if (sourceText.Length == 0)
            throw new ArgumentException("Requirement text is required.", nameof(request));
        if (sourceText.Length > MaximumSourceTextLength)
            throw new ArgumentException($"Requirement text exceeds the {MaximumSourceTextLength} character limit.", nameof(request));
        if (request.TaskCycleMs is <= 0)
            throw new ArgumentException("TaskCycleMs must be positive when provided.", nameof(request));

        var proposal = await _provider.ProposeAsync(request with { SourceText = sourceText }, cancellationToken)
            .ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        proposal ??= RequirementAnalysisProposal.Empty;

        var diagnostics = new List<EngineeringDiagnostic>();
        var questions = new List<string>();
        AddQuestions(questions, proposal.ClarificationQuestions);

        var requirementSourceHash = Hash(sourceText);
        var requirements = NormalizeRequirements(
            proposal.Requirements, sourceText, requirementSourceHash, diagnostics, questions,
            out var requirementIdMap, out var ambiguousRequirementIds);
        if (requirements.Count == 0)
        {
            questions.Add("Split the supplied description into explicit behaviors, triggers, expected outcomes, and failure behavior.");
            diagnostics.Add(new("REQ_NO_STRUCTURED_ITEMS", "The provider returned no structured requirements; the source text is retained for review.", "requirements", DiagnosticSeverity.Warning));
        }

        var interlocks = NormalizeInterlocks(
            proposal.Interlocks, requirementIdMap, ambiguousRequirementIds, diagnostics, questions, out var interlockIdMap);
        var alarms = NormalizeAlarms(proposal.Alarms, requirementIdMap, ambiguousRequirementIds, diagnostics, questions);
        var devices = NormalizeDevices(proposal.Devices, interlockIdMap, diagnostics, out var deviceIdMap);
        var variables = NormalizeVariables(
            proposal.Variables, request.ConfirmedAddresses, requirementIdMap, ambiguousRequirementIds, deviceIdMap, diagnostics, questions, out var safetyVariableHint);
        var stateMachines = NormalizeStateMachines(proposal.StateMachines, diagnostics);

        if (request.Vendor is null)
            questions.Add("Confirm the PLC vendor and product line.");
        if (string.IsNullOrWhiteSpace(request.CpuModel))
            questions.Add("Confirm the exact PLC CPU model before planning a vendor project.");
        if (string.IsNullOrWhiteSpace(request.EngineeringSoftwareName) || string.IsNullOrWhiteSpace(request.EngineeringSoftwareVersion))
            questions.Add("Confirm the engineering IDE name and version before any native project or compile claim.");
        if (variables.Any(x => (x.Direction is EngineeringVariableDirection.Input or EngineeringVariableDirection.Output) && string.IsNullOrWhiteSpace(x.Address)))
            questions.Add("Confirm physical addresses for each input/output variable; no address has been assigned by this analysis.");

        bool safetyReview = ContainsSafetyRelatedIntent(sourceText) ||
                            safetyVariableHint ||
                            requirements.Any(x => x.Category == RequirementCategory.SafetyRelated) ||
                            requirements.Any(x => ContainsSafetyRelatedIntent(x.Title) ||
                                                  ContainsSafetyRelatedIntent(x.Description) ||
                                                  ContainsSafetyRelatedIntent(x.ExpectedBehavior) ||
                                                  ContainsSafetyRelatedIntent(x.FailureBehavior ?? string.Empty));
        if (safetyReview)
        {
            questions.Add("Safety-related behavior is present. Have a qualified engineer define the risk assessment, safety category/PL or SIL, and independent safety circuit; this draft is not a safety design.");
            diagnostics.Add(new("REQ_SAFETY_REVIEW", "Safety-related language requires a separate qualified safety review; no safety function is certified here.", "requirements", DiagnosticSeverity.Warning));
        }

        var projectId = string.IsNullOrWhiteSpace(request.ProjectId)
            ? $"draft-{requirementSourceHash[..16]}"
            : request.ProjectId.Trim();
        var project = new EngineeringProject
        {
            SchemaVersion = "1.0",
            ProjectId = projectId,
            Name = string.IsNullOrWhiteSpace(request.ProjectName) ? "PLC engineering draft" : request.ProjectName.Trim(),
            Description = Clean(proposal.Description),
            Vendor = request.Vendor ?? PlcVendor.Generic,
            ProductLine = Clean(request.ProductLine),
            CpuModel = Clean(request.CpuModel),
            EngineeringSoftware = string.IsNullOrWhiteSpace(request.EngineeringSoftwareName)
                ? null
                : new EngineeringSoftware(request.EngineeringSoftwareName.Trim(), Clean(request.EngineeringSoftwareVersion)),
            TaskCycleMs = request.TaskCycleMs,
            Variables = variables,
            Devices = devices,
            Requirements = requirements,
            StateMachines = stateMachines,
            Interlocks = interlocks,
            Alarms = alarms,
            VendorExtensions = new Dictionary<string, string>()
        };

        foreach (var diagnostic in EngineeringModelValidator.Validate(project))
            diagnostics.Add(diagnostic);

        return new RequirementAnalysisResult(
            project,
            sourceText,
            questions.Distinct(StringComparer.Ordinal).ToArray(),
            diagnostics,
            RequiresEngineerReview: true,
            RequiresSafetyReview: safetyReview,
            NativeVendorArtifactGenerated: false);
    }

    private static IReadOnlyList<EngineeringRequirement> NormalizeRequirements(
        IReadOnlyList<EngineeringRequirement>? source,
        string requestText,
        string sourceHash,
        ICollection<EngineeringDiagnostic> diagnostics,
        ICollection<string> questions,
        out IReadOnlyDictionary<string, string> requirementIdMap,
        out IReadOnlySet<string> ambiguousRequirementIds)
    {
        var idMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var ambiguous = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (source is null || source.Count == 0)
        {
            requirementIdMap = idMap;
            ambiguousRequirementIds = ambiguous;
            return Array.Empty<EngineeringRequirement>();
        }

        var result = new List<EngineeringRequirement>(source.Count);
        for (var index = 0; index < source.Count; index++)
        {
            var item = source[index];
            var path = $"requirements[{index}]";
            if (item is null)
            {
                AddNullEntryDiagnostic(diagnostics, path, "requirement");
                continue;
            }

            var normalizedId = $"REQ-{result.Count + 1:D3}";
            var candidateSource = Clean(item.SourceText);
            if (candidateSource is null || !requestText.Contains(candidateSource, StringComparison.OrdinalIgnoreCase))
            {
                diagnostics.Add(new("REQ_TRACE_SOURCE", $"{normalizedId} did not identify a source phrase present in the request; the full request is linked instead.", $"{path}.sourceText", DiagnosticSeverity.Warning));
                candidateSource = requestText;
            }

            var title = Clean(item.Title);
            var expected = Clean(item.ExpectedBehavior);
            if (title is null)
            {
                diagnostics.Add(new("REQ_INCOMPLETE", $"{normalizedId} has no title; an engineer must name the behavior.", $"{path}.title", DiagnosticSeverity.Warning));
                questions.Add($"{normalizedId} has no title; confirm which behavior this requirement covers.");
            }
            if (expected is null)
            {
                diagnostics.Add(new("REQ_INCOMPLETE", $"{normalizedId} has no expected behavior; the trigger and outcome are ambiguous.", $"{path}.expectedBehavior", DiagnosticSeverity.Warning));
                questions.Add($"{normalizedId} has no expected behavior; describe the expected output and state change.");
            }

            result.Add(new EngineeringRequirement
            {
                Id = normalizedId,
                Title = title ?? string.Empty,
                Description = Clean(item.Description) ?? string.Empty,
                SourceText = candidateSource,
                Category = item.Category,
                Priority = item.Priority,
                Preconditions = NormalizeStrings(item.Preconditions),
                Trigger = Clean(item.Trigger),
                ExpectedBehavior = expected ?? string.Empty,
                FailureBehavior = Clean(item.FailureBehavior),
                AcceptanceCriteria = NormalizeStrings(item.AcceptanceCriteria),
                Assumptions = NormalizeStrings(item.Assumptions),
                UnresolvedQuestions = NormalizeStrings(item.UnresolvedQuestions),
                TraceLinks = new[] { $"source:sha256:{Hash(candidateSource)}", $"request:sha256:{sourceHash}" }
            });

            var providerId = Clean(item.Id);
            if (providerId is not null)
            {
                if (ambiguous.Contains(providerId) || idMap.ContainsKey(providerId))
                {
                    // A duplicated provider id is genuinely ambiguous: drop any mapping so later
                    // references are removed instead of silently binding to the first occurrence.
                    idMap.Remove(providerId);
                    ambiguous.Add(providerId);
                    diagnostics.Add(new("REQ_DUPLICATE_PROVIDER_ID", $"Provider requirement id '{providerId}' is duplicated; references to it are ambiguous and were removed.", $"{path}.id", DiagnosticSeverity.Warning));
                }
                else
                {
                    idMap[providerId] = normalizedId;
                }
            }
        }

        requirementIdMap = idMap;
        ambiguousRequirementIds = ambiguous;
        return result;
    }

    private static IReadOnlyList<EngineeringVariable> NormalizeVariables(
        IReadOnlyList<EngineeringVariable>? source,
        IReadOnlyDictionary<string, string>? confirmedAddresses,
        IReadOnlyDictionary<string, string> requirementIdMap,
        IReadOnlySet<string> ambiguousRequirementIds,
        IReadOnlyDictionary<string, string> deviceIdMap,
        ICollection<EngineeringDiagnostic> diagnostics,
        ICollection<string> questions,
        out bool safetyClassificationHint)
    {
        safetyClassificationHint = false;
        if (source is null || source.Count == 0) return Array.Empty<EngineeringVariable>();

        var allowed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (confirmedAddresses is not null)
        {
            foreach (var pair in confirmedAddresses)
            {
                if (!string.IsNullOrWhiteSpace(pair.Key) && !string.IsNullOrWhiteSpace(pair.Value))
                    allowed[pair.Key.Trim()] = pair.Value.Trim();
            }
        }

        var usedConfirmed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<EngineeringVariable>(source.Count);
        for (var index = 0; index < source.Count; index++)
        {
            var variable = source[index];
            var path = $"variables[{index}]";
            if (variable is null)
            {
                AddNullEntryDiagnostic(diagnostics, path, "variable");
                continue;
            }

            var symbol = Clean(variable.Symbol);
            if (symbol is null)
            {
                diagnostics.Add(new("REQ_VARIABLE_SYMBOL", "A provider variable has no symbol; it cannot be traced or referenced.", $"{path}.symbol", DiagnosticSeverity.Warning));
                questions.Add("A proposed variable has no symbol; provide a unique symbol name.");
            }

            string? address = null;
            if (symbol is not null && allowed.TryGetValue(symbol, out var confirmed))
            {
                address = confirmed;
                usedConfirmed.Add(symbol);
            }
            if (Clean(variable.Address) is not null && address is null)
                diagnostics.Add(new("REQ_UNCONFIRMED_ADDRESS", $"Provider-supplied address for '{symbol}' was removed because it was not supplied as confirmed input.", $"{path}.address", DiagnosticSeverity.Warning));

            var safetyClassification = Clean(variable.SafetyClassification);
            if (IsSafetyClassification(safetyClassification)) safetyClassificationHint = true;

            if (variable.VendorMapping is { Count: > 0 })
                diagnostics.Add(new("REQ_VENDOR_MAPPING_REMOVED", $"Provider-supplied vendor mapping for '{symbol}' was removed; vendor mappings are not produced by analysis.", $"{path}.vendorMapping", DiagnosticSeverity.Warning));

            var deviceId = Clean(variable.DeviceId);
            if (deviceId is not null)
            {
                if (deviceIdMap.TryGetValue(deviceId, out var mappedDeviceId))
                {
                    deviceId = mappedDeviceId;
                }
                else
                {
                    diagnostics.Add(new("REQ_UNKNOWN_DEVICE_REFERENCE", $"Variable '{symbol}' references unknown or normalized-away device id '{deviceId}'; the reference was removed.", $"{path}.deviceId", DiagnosticSeverity.Warning));
                    deviceId = null;
                }
            }

            result.Add(new EngineeringVariable
            {
                Symbol = symbol ?? string.Empty,
                DisplayName = Clean(variable.DisplayName),
                Description = Clean(variable.Description),
                DataType = variable.DataType,
                Direction = variable.Direction,
                Address = address,
                DeviceId = deviceId,
                InitialValue = variable.InitialValue,
                Retain = variable.Retain,
                Comment = Clean(variable.Comment),
                SafetyClassification = safetyClassification ?? "普通控制",
                VendorMapping = new Dictionary<string, string>(),
                SourceRequirementIds = RemapRequirementIds(variable.SourceRequirementIds, requirementIdMap, ambiguousRequirementIds, $"{path}.sourceRequirementIds", diagnostics)
            });
        }

        foreach (var unknown in allowed.Keys.Where(k => !usedConfirmed.Contains(k)))
            diagnostics.Add(new("REQ_UNUSED_CONFIRMED_ADDRESS", $"Confirmed address for '{unknown}' did not match any provider variable symbol.", "confirmedAddresses", DiagnosticSeverity.Warning));

        return result;
    }

    private static IReadOnlyList<InterlockDefinition> NormalizeInterlocks(
        IReadOnlyList<InterlockDefinition>? source,
        IReadOnlyDictionary<string, string> requirementIdMap,
        IReadOnlySet<string> ambiguousRequirementIds,
        ICollection<EngineeringDiagnostic> diagnostics,
        ICollection<string> questions,
        out IReadOnlyDictionary<string, string> interlockIdMap)
    {
        var idMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (source is null || source.Count == 0)
        {
            interlockIdMap = idMap;
            return Array.Empty<InterlockDefinition>();
        }

        var result = new List<InterlockDefinition>(source.Count);
        for (var index = 0; index < source.Count; index++)
        {
            var item = source[index];
            var path = $"interlocks[{index}]";
            if (item is null)
            {
                AddNullEntryDiagnostic(diagnostics, path, "interlock");
                continue;
            }

            var normalizedId = NormalizeEntityId(item.Id, "ILK", result.Count + 1, idMap, path, diagnostics, "Interlock");
            var condition = Clean(item.Condition);
            if (condition is null)
            {
                diagnostics.Add(new("REQ_INCOMPLETE", $"{normalizedId} has no condition; the interlock cannot be evaluated.", $"{path}.condition", DiagnosticSeverity.Warning));
                questions.Add($"{normalizedId} has no interlock condition; define when the inhibited actions must be blocked.");
            }

            result.Add(new InterlockDefinition
            {
                Id = normalizedId,
                Name = Clean(item.Name) ?? string.Empty,
                Condition = condition ?? string.Empty,
                InhibitActions = NormalizeStrings(item.InhibitActions),
                SourceRequirementIds = RemapRequirementIds(item.SourceRequirementIds, requirementIdMap, ambiguousRequirementIds, $"{path}.sourceRequirementIds", diagnostics)
            });
        }

        interlockIdMap = idMap;
        return result;
    }

    private static IReadOnlyList<AlarmDefinition> NormalizeAlarms(
        IReadOnlyList<AlarmDefinition>? source,
        IReadOnlyDictionary<string, string> requirementIdMap,
        IReadOnlySet<string> ambiguousRequirementIds,
        ICollection<EngineeringDiagnostic> diagnostics,
        ICollection<string> questions)
    {
        if (source is null || source.Count == 0) return Array.Empty<AlarmDefinition>();

        var idMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<AlarmDefinition>(source.Count);
        for (var index = 0; index < source.Count; index++)
        {
            var item = source[index];
            var path = $"alarms[{index}]";
            if (item is null)
            {
                AddNullEntryDiagnostic(diagnostics, path, "alarm");
                continue;
            }

            var normalizedId = NormalizeEntityId(item.Id, "ALM", result.Count + 1, idMap, path, diagnostics, "Alarm");
            var trigger = Clean(item.Trigger);
            if (trigger is null)
            {
                diagnostics.Add(new("REQ_INCOMPLETE", $"{normalizedId} has no trigger; the alarm cannot be raised deterministically.", $"{path}.trigger", DiagnosticSeverity.Warning));
                questions.Add($"{normalizedId} has no alarm trigger; define the condition that raises it.");
            }

            result.Add(new AlarmDefinition
            {
                Id = normalizedId,
                Name = Clean(item.Name) ?? string.Empty,
                Trigger = trigger ?? string.Empty,
                Message = Clean(item.Message) ?? string.Empty,
                RequiresReset = item.RequiresReset,
                ResetCondition = Clean(item.ResetCondition),
                SourceRequirementIds = RemapRequirementIds(item.SourceRequirementIds, requirementIdMap, ambiguousRequirementIds, $"{path}.sourceRequirementIds", diagnostics)
            });
        }

        return result;
    }

    private static IReadOnlyList<EngineeringDevice> NormalizeDevices(
        IReadOnlyList<EngineeringDevice>? source,
        IReadOnlyDictionary<string, string> interlockIdMap,
        ICollection<EngineeringDiagnostic> diagnostics,
        out IReadOnlyDictionary<string, string> deviceIdMap)
    {
        var idMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (source is null || source.Count == 0)
        {
            deviceIdMap = idMap;
            return Array.Empty<EngineeringDevice>();
        }

        var result = new List<EngineeringDevice>(source.Count);
        for (var index = 0; index < source.Count; index++)
        {
            var device = source[index];
            var path = $"devices[{index}]";
            if (device is null)
            {
                AddNullEntryDiagnostic(diagnostics, path, "device");
                continue;
            }

            var normalizedId = NormalizeEntityId(device.Id, "DEV", result.Count + 1, idMap, path, diagnostics, "Device");
            if (device.TimeoutMs is < 0)
                diagnostics.Add(new("REQ_INVALID_TIMEOUT", $"Device '{normalizedId}' has a negative timeout; it was cleared for review.", $"{path}.timeoutMs", DiagnosticSeverity.Warning));
            if (device.VendorExtensions is { Count: > 0 })
                diagnostics.Add(new("REQ_VENDOR_EXTENSION_REMOVED", $"Provider-supplied vendor extensions for device '{normalizedId}' were removed; vendor extensions are not carried from provider output.", $"{path}.vendorExtensions", DiagnosticSeverity.Warning));

            var faultVariable = Clean(device.FaultVariable);
            var interlockIds = new List<string>();
            foreach (var interlockId in device.InterlockIds ?? Array.Empty<string>())
            {
                var key = Clean(interlockId);
                if (key is null) continue;
                if (interlockIdMap.TryGetValue(key, out var mapped)) interlockIds.Add(mapped);
                else diagnostics.Add(new("REQ_UNKNOWN_INTERLOCK_REFERENCE", $"Device '{normalizedId}' references unknown interlock id '{key}'; the reference was removed.", $"{path}.interlockIds", DiagnosticSeverity.Warning));
            }

            result.Add(new EngineeringDevice
            {
                Id = normalizedId,
                Name = Clean(device.Name) ?? string.Empty,
                Kind = device.Kind,
                CommandVariables = NormalizeStrings(device.CommandVariables),
                FeedbackVariables = NormalizeStrings(device.FeedbackVariables),
                TimeoutMs = device.TimeoutMs is < 0 ? null : device.TimeoutMs,
                InterlockIds = interlockIds.Distinct(StringComparer.Ordinal).ToArray(),
                FaultVariable = faultVariable,
                ManualAllowed = device.ManualAllowed,
                VendorExtensions = new Dictionary<string, string>(StringComparer.Ordinal)
            });
        }

        deviceIdMap = idMap;
        return result;
    }

    private static IReadOnlyList<StateMachine> NormalizeStateMachines(
        IReadOnlyList<StateMachine>? source,
        ICollection<EngineeringDiagnostic> diagnostics)
    {
        if (source is null || source.Count == 0) return Array.Empty<StateMachine>();

        var idMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<StateMachine>(source.Count);
        for (var index = 0; index < source.Count; index++)
        {
            var machine = source[index];
            var path = $"stateMachines[{index}]";
            if (machine is null)
            {
                AddNullEntryDiagnostic(diagnostics, path, "state machine");
                continue;
            }

            var normalizedId = NormalizeEntityId(machine.Id, "SM", result.Count + 1, idMap, path, diagnostics, "State machine");

            var states = new List<StateDefinition>();
            var stateIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var state in machine.States ?? Array.Empty<StateDefinition>())
            {
                if (state is null) { AddNullEntryDiagnostic(diagnostics, $"{path}.states", "state"); continue; }
                var stateId = Clean(state.Id);
                if (stateId is null || !stateIds.Add(stateId))
                {
                    diagnostics.Add(new("REQ_DUPLICATE_STATE_ID", $"State machine '{normalizedId}' has a blank or duplicated state id; the state was kept but cannot be referenced deterministically.", $"{path}.states", DiagnosticSeverity.Warning));
                }
                states.Add(new StateDefinition
                {
                    Id = stateId ?? string.Empty,
                    Name = Clean(state.Name) ?? string.Empty,
                    EntryActions = NormalizeActions(state.EntryActions),
                    DuringActions = NormalizeActions(state.DuringActions),
                    ExitActions = NormalizeActions(state.ExitActions),
                    IsFault = state.IsFault
                });
            }

            var transitions = new List<StateTransition>();
            foreach (var transition in machine.Transitions ?? Array.Empty<StateTransition>())
            {
                if (transition is null) { AddNullEntryDiagnostic(diagnostics, $"{path}.transitions", "transition"); continue; }
                if (transition.TimeoutMs is < 0)
                    diagnostics.Add(new("REQ_INVALID_TIMEOUT", $"Transition '{transition.Id}' in state machine '{normalizedId}' has a negative timeout; it was cleared for review.", $"{path}.transitions", DiagnosticSeverity.Warning));
                transitions.Add(new StateTransition
                {
                    Id = Clean(transition.Id) ?? string.Empty,
                    FromStateId = Clean(transition.FromStateId) ?? string.Empty,
                    ToStateId = Clean(transition.ToStateId) ?? string.Empty,
                    Condition = Clean(transition.Condition) ?? string.Empty,
                    Priority = transition.Priority,
                    TimeoutMs = transition.TimeoutMs is < 0 ? null : transition.TimeoutMs,
                    FailureBehavior = Clean(transition.FailureBehavior),
                    Actions = NormalizeActions(transition.Actions)
                });
            }

            result.Add(new StateMachine
            {
                Id = normalizedId,
                Name = Clean(machine.Name) ?? string.Empty,
                InitialStateId = Clean(machine.InitialStateId) ?? string.Empty,
                States = states,
                Transitions = transitions,
                PowerLossPolicy = Clean(machine.PowerLossPolicy),
                ManualAutoConstraint = Clean(machine.ManualAutoConstraint)
            });
        }

        return result;
    }

    private static string NormalizeEntityId(
        string? providerId,
        string prefix,
        int ordinal,
        IDictionary<string, string> idMap,
        string path,
        ICollection<EngineeringDiagnostic> diagnostics,
        string kind)
    {
        var id = Clean(providerId);
        if (id is null)
        {
            var generated = AllocateGeneratedId(prefix, ordinal, idMap);
            diagnostics.Add(new("REQ_MISSING_ID", $"{kind} at {path} has no id; assigned {generated}.", $"{path}.id", DiagnosticSeverity.Info));
            return generated;
        }

        if (idMap.ContainsKey(id))
        {
            var generated = AllocateGeneratedId(prefix, ordinal, idMap);
            diagnostics.Add(new("REQ_DUPLICATE_ENTITY_ID", $"{kind} id '{id}' collides with an existing or generated id; renamed this entry to {generated}.", $"{path}.id", DiagnosticSeverity.Warning));
            return generated;
        }

        idMap[id] = id;
        return id;
    }

    private static string AllocateGeneratedId(string prefix, int startOrdinal, IDictionary<string, string> idMap)
    {
        var ordinal = startOrdinal;
        string candidate;
        do
        {
            candidate = $"{prefix}-{ordinal:D3}";
            ordinal++;
        }
        while (idMap.ContainsKey(candidate));

        idMap[candidate] = candidate;
        return candidate;
    }

    private static IReadOnlyList<string> RemapRequirementIds(
        IEnumerable<string>? ids,
        IReadOnlyDictionary<string, string> requirementIdMap,
        IReadOnlySet<string> ambiguousRequirementIds,
        string path,
        ICollection<EngineeringDiagnostic> diagnostics)
    {
        var mapped = new List<string>();
        foreach (var raw in ids ?? Array.Empty<string>())
        {
            var id = Clean(raw);
            if (id is null) continue;
            if (ambiguousRequirementIds.Contains(id))
                diagnostics.Add(new("REQ_TRACE_AMBIGUOUS_REFERENCE", $"Provider requirement id '{id}' is duplicated, so the reference is ambiguous and was removed.", path, DiagnosticSeverity.Warning));
            else if (requirementIdMap.TryGetValue(id, out var normalized)) mapped.Add(normalized);
            else diagnostics.Add(new("REQ_TRACE_REFERENCE", $"Unknown provider requirement id '{id}' was removed.", path, DiagnosticSeverity.Warning));
        }
        return mapped.Distinct(StringComparer.Ordinal).ToArray();
    }

    // Assignment order, including repeated assignments, determines the final scan image.
    // Set-style de-duplication would turn TRUE; FALSE; TRUE into TRUE; FALSE.
    private static IReadOnlyList<string> NormalizeActions(IEnumerable<string>? values)
        => (values ?? Array.Empty<string>()).Select(Clean).Where(value => value is not null).Select(value => value!).ToArray();

    private static IReadOnlyList<string> NormalizeStrings(IEnumerable<string>? values)
    {
        if (values is null) return Array.Empty<string>();
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var value in values)
        {
            var cleaned = Clean(value);
            if (cleaned is not null && seen.Add(cleaned)) result.Add(cleaned);
        }
        return result;
    }

    private static void AddNullEntryDiagnostic(ICollection<EngineeringDiagnostic> diagnostics, string path, string kind) =>
        diagnostics.Add(new("REQ_NULL_ITEM", $"Provider returned a null {kind} entry; it was ignored.", path, DiagnosticSeverity.Warning));

    private static void AddQuestions(ICollection<string> destination, IEnumerable<string>? questions)
    {
        if (questions is null) return;
        foreach (var question in questions)
            if (!string.IsNullOrWhiteSpace(question)) destination.Add(question.Trim());
    }

    private static bool IsSafetyClassification(string? classification) =>
        classification is not null &&
        (classification.Contains("安全", StringComparison.OrdinalIgnoreCase) ||
         classification.Contains("safety", StringComparison.OrdinalIgnoreCase) ||
         classification.Contains("sil", StringComparison.OrdinalIgnoreCase));

    private static bool ContainsSafetyRelatedIntent(string text) =>
        !string.IsNullOrEmpty(text) &&
        (text.Contains("急停", StringComparison.OrdinalIgnoreCase) ||
         text.Contains("emergency stop", StringComparison.OrdinalIgnoreCase) ||
         text.Contains("e-stop", StringComparison.OrdinalIgnoreCase) ||
         text.Contains("safety", StringComparison.OrdinalIgnoreCase) ||
         text.Contains("安全", StringComparison.OrdinalIgnoreCase) ||
         text.Contains("安全回路", StringComparison.OrdinalIgnoreCase) ||
         text.Contains("安全门", StringComparison.OrdinalIgnoreCase) ||
         text.Contains("光幕", StringComparison.OrdinalIgnoreCase) ||
         text.Contains("light curtain", StringComparison.OrdinalIgnoreCase) ||
         text.Contains("protective stop", StringComparison.OrdinalIgnoreCase) ||
         text.Contains("safety relay", StringComparison.OrdinalIgnoreCase) ||
         text.Contains("safety plc", StringComparison.OrdinalIgnoreCase));

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
}
