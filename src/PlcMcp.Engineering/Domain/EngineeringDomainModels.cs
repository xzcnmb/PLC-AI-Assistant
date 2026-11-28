using System.Text.Json;
using System.Text.Json.Serialization;
using PlcMcp.Contracts.Models;
using PlcMcp.Engineering.Models;

namespace PlcMcp.Engineering.Domain;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum EngineeringVariableDirection { Input, Output, Internal, InOut }

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum EngineeringDeviceKind { Motor, Cylinder, Sensor, Valve, Conveyor, RobotHandshake, VisionStation, BarcodeReader, ServoAxis, Alarm, Generic }

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum RequirementCategory { Sequence, Interlock, Alarm, Manual, Auto, SafetyRelated, Timing, Communication }

public sealed record EngineeringDiagnostic(
    [property: JsonPropertyName("code")] string Code,
    [property: JsonPropertyName("message")] string Message,
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("severity")] DiagnosticSeverity Severity = DiagnosticSeverity.Error);

public sealed class EngineeringRequirement
{
    [JsonPropertyName("id")] public string Id { get; init; } = string.Empty;
    [JsonPropertyName("title")] public string Title { get; init; } = string.Empty;
    [JsonPropertyName("description")] public string Description { get; init; } = string.Empty;
    [JsonPropertyName("sourceText")] public string SourceText { get; init; } = string.Empty;
    [JsonPropertyName("category")] public RequirementCategory Category { get; init; }
    [JsonPropertyName("priority")] public int Priority { get; init; } = 3;
    [JsonPropertyName("preconditions")] public IReadOnlyList<string> Preconditions { get; init; } = Array.Empty<string>();
    [JsonPropertyName("trigger")] public string? Trigger { get; init; }
    [JsonPropertyName("expectedBehavior")] public string ExpectedBehavior { get; init; } = string.Empty;
    [JsonPropertyName("failureBehavior")] public string? FailureBehavior { get; init; }
    [JsonPropertyName("acceptanceCriteria")] public IReadOnlyList<string> AcceptanceCriteria { get; init; } = Array.Empty<string>();
    [JsonPropertyName("assumptions")] public IReadOnlyList<string> Assumptions { get; init; } = Array.Empty<string>();
    [JsonPropertyName("unresolvedQuestions")] public IReadOnlyList<string> UnresolvedQuestions { get; init; } = Array.Empty<string>();
    [JsonPropertyName("traceLinks")] public IReadOnlyList<string> TraceLinks { get; init; } = Array.Empty<string>();
}

public sealed class EngineeringVariable
{
    [JsonPropertyName("symbol")] public string Symbol { get; init; } = string.Empty;
    [JsonPropertyName("displayName")] public string? DisplayName { get; init; }
    [JsonPropertyName("description")] public string? Description { get; init; }
    [JsonPropertyName("dataType")] public PlcDataType DataType { get; init; }
    [JsonPropertyName("direction")] public EngineeringVariableDirection Direction { get; init; } = EngineeringVariableDirection.Internal;
    [JsonPropertyName("address")] public string? Address { get; init; }
    [JsonPropertyName("deviceId")] public string? DeviceId { get; init; }
    [JsonPropertyName("initialValue")] public JsonElement? InitialValue { get; init; }
    [JsonPropertyName("retain")] public bool Retain { get; init; }
    [JsonPropertyName("comment")] public string? Comment { get; init; }
    [JsonPropertyName("sourceRequirementIds")] public IReadOnlyList<string> SourceRequirementIds { get; init; } = Array.Empty<string>();
    [JsonPropertyName("vendorMapping")] public IReadOnlyDictionary<string, string> VendorMapping { get; init; } = new Dictionary<string, string>();
    [JsonPropertyName("safetyClassification")] public string SafetyClassification { get; init; } = "普通控制";
}

public sealed class EngineeringDevice
{
    [JsonPropertyName("id")] public string Id { get; init; } = string.Empty;
    [JsonPropertyName("name")] public string Name { get; init; } = string.Empty;
    [JsonPropertyName("kind")] public EngineeringDeviceKind Kind { get; init; } = EngineeringDeviceKind.Generic;
    [JsonPropertyName("commandVariables")] public IReadOnlyList<string> CommandVariables { get; init; } = Array.Empty<string>();
    [JsonPropertyName("feedbackVariables")] public IReadOnlyList<string> FeedbackVariables { get; init; } = Array.Empty<string>();
    [JsonPropertyName("timeoutMs")] public int? TimeoutMs { get; init; }
    [JsonPropertyName("interlockIds")] public IReadOnlyList<string> InterlockIds { get; init; } = Array.Empty<string>();
    [JsonPropertyName("faultVariable")] public string? FaultVariable { get; init; }
    [JsonPropertyName("manualAllowed")] public bool ManualAllowed { get; init; }
    [JsonPropertyName("vendorExtensions")] public IReadOnlyDictionary<string, string> VendorExtensions { get; init; } = new Dictionary<string, string>();
}

public sealed class StateDefinition
{
    [JsonPropertyName("id")] public string Id { get; init; } = string.Empty;
    [JsonPropertyName("name")] public string Name { get; init; } = string.Empty;
    [JsonPropertyName("entryActions")] public IReadOnlyList<string> EntryActions { get; init; } = Array.Empty<string>();
    [JsonPropertyName("duringActions")] public IReadOnlyList<string> DuringActions { get; init; } = Array.Empty<string>();
    [JsonPropertyName("exitActions")] public IReadOnlyList<string> ExitActions { get; init; } = Array.Empty<string>();
    [JsonPropertyName("isFault")] public bool IsFault { get; init; }
}

public sealed class StateTransition
{
    [JsonPropertyName("id")] public string Id { get; init; } = string.Empty;
    [JsonPropertyName("fromStateId")] public string FromStateId { get; init; } = string.Empty;
    [JsonPropertyName("toStateId")] public string ToStateId { get; init; } = string.Empty;
    [JsonPropertyName("condition")] public string Condition { get; init; } = string.Empty;
    [JsonPropertyName("priority")] public int Priority { get; init; }
    [JsonPropertyName("timeoutMs")] public int? TimeoutMs { get; init; }
    [JsonPropertyName("failureBehavior")] public string? FailureBehavior { get; init; }
    [JsonPropertyName("actions")] public IReadOnlyList<string> Actions { get; init; } = Array.Empty<string>();
}

public sealed class StateMachine
{
    [JsonPropertyName("id")] public string Id { get; init; } = string.Empty;
    [JsonPropertyName("name")] public string Name { get; init; } = string.Empty;
    [JsonPropertyName("initialStateId")] public string InitialStateId { get; init; } = string.Empty;
    [JsonPropertyName("states")] public IReadOnlyList<StateDefinition> States { get; init; } = Array.Empty<StateDefinition>();
    [JsonPropertyName("transitions")] public IReadOnlyList<StateTransition> Transitions { get; init; } = Array.Empty<StateTransition>();
    [JsonPropertyName("powerLossPolicy")] public string? PowerLossPolicy { get; init; }
    [JsonPropertyName("manualAutoConstraint")] public string? ManualAutoConstraint { get; init; }
}

public sealed class InterlockDefinition
{
    [JsonPropertyName("id")] public string Id { get; init; } = string.Empty;
    [JsonPropertyName("name")] public string Name { get; init; } = string.Empty;
    [JsonPropertyName("condition")] public string Condition { get; init; } = string.Empty;
    [JsonPropertyName("inhibitActions")] public IReadOnlyList<string> InhibitActions { get; init; } = Array.Empty<string>();
    [JsonPropertyName("sourceRequirementIds")] public IReadOnlyList<string> SourceRequirementIds { get; init; } = Array.Empty<string>();
}

public sealed class AlarmDefinition
{
    [JsonPropertyName("id")] public string Id { get; init; } = string.Empty;
    [JsonPropertyName("name")] public string Name { get; init; } = string.Empty;
    [JsonPropertyName("trigger")] public string Trigger { get; init; } = string.Empty;
    [JsonPropertyName("message")] public string Message { get; init; } = string.Empty;
    [JsonPropertyName("requiresReset")] public bool RequiresReset { get; init; }
    [JsonPropertyName("resetCondition")] public string? ResetCondition { get; init; }
    [JsonPropertyName("sourceRequirementIds")] public IReadOnlyList<string> SourceRequirementIds { get; init; } = Array.Empty<string>();
}

public sealed class EngineeringProject
{
    [JsonPropertyName("schemaVersion")] public string SchemaVersion { get; init; } = "1.0";
    [JsonPropertyName("projectId")] public string ProjectId { get; init; } = string.Empty;
    [JsonPropertyName("name")] public string Name { get; init; } = string.Empty;
    [JsonPropertyName("description")] public string? Description { get; init; }
    [JsonPropertyName("vendor")] public PlcVendor Vendor { get; init; } = PlcVendor.Generic;
    [JsonPropertyName("productLine")] public string? ProductLine { get; init; }
    [JsonPropertyName("cpuModel")] public string? CpuModel { get; init; }
    [JsonPropertyName("engineeringSoftware")] public EngineeringSoftware? EngineeringSoftware { get; init; }
    [JsonPropertyName("taskCycleMs")] public int? TaskCycleMs { get; init; }
    [JsonPropertyName("languagePreference")] public IReadOnlyList<string> LanguagePreference { get; init; } = Array.Empty<string>();
    [JsonPropertyName("variables")] public IReadOnlyList<EngineeringVariable> Variables { get; init; } = Array.Empty<EngineeringVariable>();
    [JsonPropertyName("devices")] public IReadOnlyList<EngineeringDevice> Devices { get; init; } = Array.Empty<EngineeringDevice>();
    [JsonPropertyName("requirements")] public IReadOnlyList<EngineeringRequirement> Requirements { get; init; } = Array.Empty<EngineeringRequirement>();
    [JsonPropertyName("stateMachines")] public IReadOnlyList<StateMachine> StateMachines { get; init; } = Array.Empty<StateMachine>();
    [JsonPropertyName("interlocks")] public IReadOnlyList<InterlockDefinition> Interlocks { get; init; } = Array.Empty<InterlockDefinition>();
    [JsonPropertyName("alarms")] public IReadOnlyList<AlarmDefinition> Alarms { get; init; } = Array.Empty<AlarmDefinition>();
    [JsonPropertyName("vendorExtensions")] public IReadOnlyDictionary<string, string> VendorExtensions { get; init; } = new Dictionary<string, string>();
}

public sealed record EngineeringSoftware(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("version")] string? Version = null);

public static class EngineeringJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DictionaryKeyPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() }
    };

    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Options);
    public static T? Deserialize<T>(string json) => JsonSerializer.Deserialize<T>(json, Options);
}

public static class EngineeringModelValidator
{
    public const string SupportedSchemaVersion = "1.0";

    public static bool IsSupportedSchemaVersion(string? schemaVersion)
        => string.Equals(schemaVersion, SupportedSchemaVersion, StringComparison.Ordinal);

    public static IReadOnlyList<EngineeringDiagnostic> ValidateSchemaVersion(
        string? schemaVersion,
        string path = "schemaVersion")
    {
        if (IsSupportedSchemaVersion(schemaVersion))
            return Array.Empty<EngineeringDiagnostic>();

        return new[]
        {
            new EngineeringDiagnostic(
                "E_SCHEMA_VERSION",
                $"Unsupported or missing project schemaVersion; expected '{SupportedSchemaVersion}'.",
                path)
        };
    }

    public static bool HasValidProjectShape(EngineeringProject project)
    {
        ArgumentNullException.ThrowIfNull(project);
        return project.Variables is not null
            && project.Devices is not null
            && project.Requirements is not null
            && project.StateMachines is not null
            && project.Interlocks is not null
            && project.Alarms is not null
            && project.VendorExtensions is not null
            && project.Variables.All(value => value is not null)
            && project.Devices.All(value => value is not null && value.CommandVariables is not null && value.FeedbackVariables is not null)
            && project.Requirements.All(value => value is not null)
            && project.StateMachines.All(value => value is not null
                && value.States is not null
                && value.Transitions is not null
                && value.States.All(state => state is not null)
                && value.Transitions.All(transition => transition is not null))
            && project.Interlocks.All(value => value is not null)
            && project.Alarms.All(value => value is not null);
    }

    public static IReadOnlyList<EngineeringDiagnostic> ValidateStrict(EngineeringProject project)
    {
        ArgumentNullException.ThrowIfNull(project);
        var diagnostics = Validate(project).ToList();
        if (!HasValidProjectShape(project) && diagnostics.All(d => d.Code != "E_NULL_ENTRY"))
        {
            diagnostics.Add(new(
                "E_NULL_ENTRY",
                "Project payload contains null where a schema collection or item is required.",
                "$"));
        }

        return diagnostics;
    }

    public static IReadOnlyList<EngineeringDiagnostic> Validate(EngineeringProject project)
    {
        ArgumentNullException.ThrowIfNull(project);
        var diagnostics = new List<EngineeringDiagnostic>();
        diagnostics.AddRange(ValidateSchemaVersion(project.SchemaVersion));
        Required(project.ProjectId, "projectId", diagnostics);
        Required(project.Name, "name", diagnostics);
        if (project.TaskCycleMs is <= 0)
            diagnostics.Add(new("E_PROJECT_CYCLE", "Task cycle must be positive when provided.", "taskCycleMs"));

        var requirements = CollectItems(project.Requirements, x => x.Id, "requirements", "E_DUPLICATE_REQUIREMENT", "requirement", diagnostics);
        var variables = CollectItems(project.Variables, x => x.Symbol, "variables", "E_DUPLICATE_VARIABLE", "variable", diagnostics);
        var devices = CollectItems(project.Devices, x => x.Id, "devices", "E_DUPLICATE_DEVICE", "device", diagnostics);
        var machines = CollectItems(project.StateMachines, x => x.Id, "stateMachines", "E_DUPLICATE_STATE_MACHINE", "state machine", diagnostics);
        var interlocks = CollectItems(project.Interlocks, x => x.Id, "interlocks", "E_DUPLICATE_INTERLOCK", "interlock", diagnostics);
        var alarms = CollectItems(project.Alarms, x => x.Id, "alarms", "E_DUPLICATE_ALARM", "alarm", diagnostics);

        var requirementIds = Ids(requirements, x => x.Id);
        var deviceIds = Ids(devices, x => x.Id);
        var variableNames = Ids(variables, x => x.Symbol);
        var interlockIds = Ids(interlocks, x => x.Id);

        foreach (var variable in variables)
        {
            foreach (var requirementId in NotBlank(variable.SourceRequirementIds))
                if (!requirementIds.Contains(requirementId))
                    diagnostics.Add(new("E_UNKNOWN_REQUIREMENT", $"Variable '{variable.Symbol}' traces to unknown requirement '{requirementId}'.", $"variables[{variable.Symbol}]"));
            if (!string.IsNullOrWhiteSpace(variable.DeviceId) && !deviceIds.Contains(variable.DeviceId))
                diagnostics.Add(new("E_UNKNOWN_DEVICE", $"Variable '{variable.Symbol}' references unknown device '{variable.DeviceId}'.", $"variables[{variable.Symbol}]"));
        }

        foreach (var device in devices)
        {
            foreach (var symbol in (device.CommandVariables ?? Array.Empty<string>()).Concat(device.FeedbackVariables ?? Array.Empty<string>()).Append(device.FaultVariable).Where(x => !string.IsNullOrWhiteSpace(x)))
                if (!variableNames.Contains(symbol!)) diagnostics.Add(new("E_UNKNOWN_VARIABLE", $"Device references unknown variable '{symbol}'.", $"devices[{device.Id}]"));
            foreach (var interlockId in NotBlank(device.InterlockIds))
                if (!interlockIds.Contains(interlockId))
                    diagnostics.Add(new("E_UNKNOWN_INTERLOCK", $"Device '{device.Id}' references unknown interlock '{interlockId}'.", $"devices[{device.Id}]"));
        }

        foreach (var interlock in interlocks)
        {
            Required(interlock.Condition, $"interlocks[{interlock.Id}].condition", diagnostics);
            foreach (var requirementId in NotBlank(interlock.SourceRequirementIds))
                if (!requirementIds.Contains(requirementId))
                    diagnostics.Add(new("E_UNKNOWN_REQUIREMENT", $"Interlock '{interlock.Id}' traces to unknown requirement '{requirementId}'.", $"interlocks[{interlock.Id}]"));
        }

        foreach (var alarm in alarms)
        {
            Required(alarm.Trigger, $"alarms[{alarm.Id}].trigger", diagnostics);
            foreach (var requirementId in NotBlank(alarm.SourceRequirementIds))
                if (!requirementIds.Contains(requirementId))
                    diagnostics.Add(new("E_UNKNOWN_REQUIREMENT", $"Alarm '{alarm.Id}' traces to unknown requirement '{requirementId}'.", $"alarms[{alarm.Id}]"));
        }

        foreach (var machine in machines)
        {
            var states = CollectItems(machine.States, x => x.Id, $"stateMachines[{machine.Id}].states", "E_DUPLICATE_STATE", "state", diagnostics);
            var stateIds = Ids(states, x => x.Id);
            if (!stateIds.Contains(machine.InitialStateId)) diagnostics.Add(new("E_UNKNOWN_INITIAL_STATE", $"Initial state '{machine.InitialStateId}' is not declared.", $"stateMachines[{machine.Id}]"));

            var transitions = CollectItems(machine.Transitions, x => x.Id, $"stateMachines[{machine.Id}].transitions", "E_DUPLICATE_TRANSITION", "transition", diagnostics);
            foreach (var transition in transitions)
            {
                if (!stateIds.Contains(transition.FromStateId) || !stateIds.Contains(transition.ToStateId))
                    diagnostics.Add(new("E_UNKNOWN_STATE", $"Transition '{transition.Id}' references an unknown state.", $"stateMachines[{machine.Id}].transitions"));
            }
        }
        return diagnostics;
    }

    private static List<T> CollectItems<T>(
        IReadOnlyList<T>? source,
        Func<T, string?> idSelector,
        string path,
        string duplicateCode,
        string entryLabel,
        ICollection<EngineeringDiagnostic> diagnostics) where T : class
    {
        if (source is null || source.Count == 0)
            return new List<T>();

        var result = new List<T>(source.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in source)
        {
            if (item is null)
            {
                diagnostics.Add(new("E_NULL_ENTRY", $"A {entryLabel} entry must not be null.", path));
                continue;
            }

            result.Add(item);
            var id = idSelector(item);
            if (string.IsNullOrWhiteSpace(id))
                diagnostics.Add(new("E_REQUIRED_ID", "Identifier is required.", path));
            else if (!seen.Add(id))
                diagnostics.Add(new(duplicateCode, $"Identifier '{id}' is duplicated.", path));
        }

        return result;
    }

    private static HashSet<string> Ids<T>(IEnumerable<T> source, Func<T, string?> selector)
        => source.Select(selector).Where(x => !string.IsNullOrWhiteSpace(x)).ToHashSet(StringComparer.OrdinalIgnoreCase)!;

    private static IEnumerable<string> NotBlank(IEnumerable<string>? values)
        => (values ?? Array.Empty<string>()).Where(x => !string.IsNullOrWhiteSpace(x));

    private static void Required(string? value, string path, ICollection<EngineeringDiagnostic> diagnostics)
    {
        if (string.IsNullOrWhiteSpace(value)) diagnostics.Add(new("E_REQUIRED", $"'{path}' is required.", path));
    }
}
