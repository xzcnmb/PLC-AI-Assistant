using System.Text.Json;
using System.Text.Json.Serialization;
using PlcMcp.Contracts.Models;
using PlcMcp.Engineering.Domain;

namespace PlcMcp.Engineering.Planning;

public sealed record IoSignalSpec(
    string Symbol,
    PlcDataType DataType,
    EngineeringVariableDirection Direction = EngineeringVariableDirection.Internal,
    string? DisplayName = null,
    string? Description = null,
    string? DeviceId = null,
    JsonElement? InitialValue = null,
    bool Retain = false,
    string? Comment = null,
    IReadOnlyList<string>? SourceRequirementIds = null,
    string SafetyClassification = "普通控制");

public sealed record ConfirmedIoBinding(
    string Symbol,
    string Address,
    PlcDataType? ExpectedDataType = null,
    EngineeringVariableDirection? ExpectedDirection = null);

public sealed record IoSuggestionItem(
    [property: JsonPropertyName("symbol")] string Symbol,
    [property: JsonPropertyName("dataType")] PlcDataType DataType,
    [property: JsonPropertyName("direction")] EngineeringVariableDirection Direction,
    [property: JsonPropertyName("address")] string? Address,
    [property: JsonPropertyName("isAddressConfirmed")] bool IsAddressConfirmed,
    [property: JsonPropertyName("deviceId")] string? DeviceId,
    [property: JsonPropertyName("sourceRequirementIds")] IReadOnlyList<string> SourceRequirementIds,
    [property: JsonPropertyName("safetyClassification")] string SafetyClassification);

public sealed record IoPlanningRequest(
    IReadOnlyList<IoSignalSpec> Signals,
    IReadOnlyList<ConfirmedIoBinding>? ConfirmedAddresses = null,
    IReadOnlySet<string>? KnownRequirementIds = null,
    IReadOnlySet<string>? KnownDeviceIds = null);

public sealed record IoPlanningResult(
    IReadOnlyList<EngineeringVariable> Variables,
    IReadOnlyList<IoSuggestionItem> Suggestions,
    IReadOnlyList<string> UnassignedIoSymbols,
    IReadOnlyList<string> ClarificationQuestions,
    IReadOnlyList<EngineeringDiagnostic> Diagnostics)
{
    public bool HasErrors => Diagnostics.Any(d => d.Severity == Models.DiagnosticSeverity.Error);
}

public sealed record PlanningTraceLink(
    [property: JsonPropertyName("entityKind")] string EntityKind,
    [property: JsonPropertyName("entityId")] string EntityId,
    [property: JsonPropertyName("sourceRequirementIds")] IReadOnlyList<string> SourceRequirementIds,
    [property: JsonPropertyName("traceUri")] string TraceUri);

public sealed record ConveyorMotorTraceMap(
    IReadOnlyList<string>? DefaultRequirementIds = null,
    IReadOnlyList<string>? StartStopRequirementIds = null,
    IReadOnlyList<string>? TimeoutRequirementIds = null,
    IReadOnlyList<string>? InterlockRequirementIds = null,
    IReadOnlyList<string>? FaultResetRequirementIds = null,
    IReadOnlyList<string>? ManualAutoRequirementIds = null,
    IReadOnlyList<string>? EmergencyStopRequirementIds = null);

public sealed record ConveyorMotorTemplateOptions(
    string DeviceId = "ConveyorMotor",
    string DeviceName = "Conveyor Motor",
    EngineeringDeviceKind DeviceKind = EngineeringDeviceKind.Conveyor,
    string SymbolPrefix = "Conveyor",
    bool ManualAllowed = true,
    bool IncludeAutoManualMode = true,
    int StartFeedbackTimeoutMs = 2000,
    int? StopFeedbackTimeoutMs = null,
    bool IncludeOverloadInterlock = true,
    bool IncludeJamSensor = false,
    bool IncludeEmergencyStopStatusInput = false,
    bool EmitFaultIndicatorOutput = false,
    bool RequireManualResetOnFault = true,
    string PowerLossPolicy = "SafeStopRequireManualRestart",
    string? ManualAutoConstraint = null,
    ConveyorMotorTraceMap? RequirementTraces = null,
    bool Executable = false);

public sealed record ConveyorMotorControlMetadata(
    [property: JsonPropertyName("templateKind")] string TemplateKind,
    [property: JsonPropertyName("deviceId")] string DeviceId,
    [property: JsonPropertyName("deviceKind")] EngineeringDeviceKind DeviceKind,
    [property: JsonPropertyName("startFeedbackTimeoutMs")] int StartFeedbackTimeoutMs,
    [property: JsonPropertyName("stopFeedbackTimeoutMs")] int? StopFeedbackTimeoutMs,
    [property: JsonPropertyName("interlockIds")] IReadOnlyList<string> InterlockIds,
    [property: JsonPropertyName("alarmIds")] IReadOnlyList<string> AlarmIds,
    [property: JsonPropertyName("faultVariable")] string FaultVariable,
    [property: JsonPropertyName("requiresManualReset")] bool RequiresManualReset,
    [property: JsonPropertyName("resetVariable")] string? ResetVariable,
    [property: JsonPropertyName("resetCondition")] string ResetCondition,
    [property: JsonPropertyName("powerLossPolicy")] string PowerLossPolicy,
    [property: JsonPropertyName("manualAutoConstraint")] string? ManualAutoConstraint);

public sealed record ConveyorMotorTemplateRequest(
    ConveyorMotorTemplateOptions Options,
    IReadOnlyList<EngineeringRequirement>? Requirements = null,
    IReadOnlyList<ConfirmedIoBinding>? ConfirmedAddresses = null);

public sealed record ConveyorMotorTemplateResult(
    EngineeringDevice? Device,
    StateMachine? StateMachine,
    IReadOnlyList<EngineeringVariable> Variables,
    IReadOnlyList<IoSuggestionItem> IoSuggestions,
    IReadOnlyList<InterlockDefinition> Interlocks,
    IReadOnlyList<AlarmDefinition> Alarms,
    ConveyorMotorControlMetadata? Metadata,
    IReadOnlyList<PlanningTraceLink> TraceLinks,
    IReadOnlyList<string> UnassignedIoSymbols,
    IReadOnlyList<string> ClarificationQuestions,
    IReadOnlyList<EngineeringDiagnostic> Diagnostics,
    bool RequiresSafetyReview = false)
{
    public bool HasErrors => Diagnostics.Any(d => d.Severity == Models.DiagnosticSeverity.Error);
}

public sealed record ControlProjectPlanRequest(
    string ProjectId,
    string ProjectName,
    string? Description = null,
    PlcVendor? Vendor = null,
    string? ProductLine = null,
    string? CpuModel = null,
    string? EngineeringSoftwareName = null,
    string? EngineeringSoftwareVersion = null,
    int? TaskCycleMs = null,
    IReadOnlyList<string>? LanguagePreference = null,
    IReadOnlyList<EngineeringRequirement>? Requirements = null,
    IReadOnlyList<ConveyorMotorTemplateOptions>? ConveyorMotorTemplates = null,
    IReadOnlyList<IoSignalSpec>? AdditionalIoSignals = null,
    IReadOnlyList<ConfirmedIoBinding>? ConfirmedAddresses = null);

public sealed record ControlProjectPlanResult(
    EngineeringProject Project,
    IReadOnlyList<IoSuggestionItem> IoSuggestions,
    IReadOnlyList<ConveyorMotorTemplateResult> TemplateResults,
    IReadOnlyList<PlanningTraceLink> TraceLinks,
    IReadOnlyList<string> UnassignedIoSymbols,
    IReadOnlyList<string> ClarificationQuestions,
    IReadOnlyList<EngineeringDiagnostic> Diagnostics,
    bool RequiresEngineerReview = true,
    bool RequiresSafetyReview = false,
    bool NativeVendorArtifactGenerated = false)
{
    public bool HasErrors => Diagnostics.Any(d => d.Severity == Models.DiagnosticSeverity.Error);
}
