using PlcMcp.Contracts.Models;
using PlcMcp.Engineering.Domain;
using PlcMcp.Engineering.Models;
using PlcMcp.Engineering.Planning;

namespace PlcMcp.Engineering.Tests;

public sealed class EngineeringPlanningTests
{
    [Fact]
    public void Io_planning_keeps_unconfirmed_io_addresses_null_and_skips_internal_variables_in_unassigned_list()
    {
        var service = new IoPlanningService();

        var result = service.Plan(new IoPlanningRequest(
            Signals: new[]
            {
                new IoSignalSpec("MotorRun", PlcDataType.Bool, EngineeringVariableDirection.Output, SourceRequirementIds: new[] { "REQ-001" }),
                new IoSignalSpec("StartButton", PlcDataType.Bool, EngineeringVariableDirection.Input, SourceRequirementIds: new[] { "REQ-001" }),
                new IoSignalSpec("StepIndex", PlcDataType.Int16, EngineeringVariableDirection.Internal, SourceRequirementIds: new[] { "REQ-001" }),
                new IoSignalSpec("DriveBus", PlcDataType.UInt16, EngineeringVariableDirection.InOut, SourceRequirementIds: new[] { "REQ-001" })
            }));

        Assert.False(result.HasErrors);
        Assert.Equal(4, result.Variables.Count);
        Assert.All(result.Variables, v =>
        {
            Assert.Null(v.Address);
            Assert.Empty(v.VendorMapping);
        });
        Assert.Equal(new[] { "StartButton", "MotorRun", "DriveBus" }, result.UnassignedIoSymbols);
        Assert.All(result.Suggestions.Where(s => s.Direction != EngineeringVariableDirection.Internal), s => Assert.False(s.IsAddressConfirmed));
        Assert.Equal(3, result.ClarificationQuestions.Count);
        Assert.Equal(3, result.Diagnostics.Count(d => d.Code == "PLAN_UNCONFIRMED_IO_ADDRESS"));
    }

    [Fact]
    public void Io_planning_applies_confirmed_addresses_when_types_and_directions_match()
    {
        var service = new IoPlanningService();

        var result = service.Plan(new IoPlanningRequest(
            Signals: new[]
            {
                new IoSignalSpec("StartButton", PlcDataType.Bool, EngineeringVariableDirection.Input),
                new IoSignalSpec("MotorRun", PlcDataType.Bool, EngineeringVariableDirection.Output),
                new IoSignalSpec("SpeedSetpoint", PlcDataType.Real, EngineeringVariableDirection.Internal)
            },
            ConfirmedAddresses: new[]
            {
                new ConfirmedIoBinding(" startbutton ", " X0 ", PlcDataType.Bool, EngineeringVariableDirection.Input),
                new ConfirmedIoBinding("MotorRun", "Y0", PlcDataType.Bool, EngineeringVariableDirection.Output),
                new ConfirmedIoBinding("UnmatchedTag", "X99")
            }));

        Assert.False(result.HasErrors);
        Assert.Empty(result.UnassignedIoSymbols);
        Assert.Empty(result.ClarificationQuestions);

        var startVar = result.Variables.Single(v => v.Symbol == "StartButton");
        var runVar = result.Variables.Single(v => v.Symbol == "MotorRun");
        Assert.Equal("X0", startVar.Address);
        Assert.Equal("Y0", runVar.Address);

        Assert.Contains(result.Suggestions, s => s.Symbol == "StartButton" && s.IsAddressConfirmed && s.Address == "X0");
        Assert.Contains(result.Suggestions, s => s.Symbol == "MotorRun" && s.IsAddressConfirmed && s.Address == "Y0");
        Assert.Contains(result.Diagnostics, d => d.Code == "PLAN_UNUSED_CONFIRMED_ADDRESS" && d.Severity == DiagnosticSeverity.Warning);
    }

    [Fact]
    public void Io_planning_detects_duplicate_physical_addresses_and_leaves_conflicted_addresses_null()
    {
        var service = new IoPlanningService();

        var result = service.Plan(new IoPlanningRequest(
            Signals: new[]
            {
                new IoSignalSpec("StartButton", PlcDataType.Bool, EngineeringVariableDirection.Input),
                new IoSignalSpec("StopButton", PlcDataType.Bool, EngineeringVariableDirection.Input),
                new IoSignalSpec("MotorRun", PlcDataType.Bool, EngineeringVariableDirection.Output)
            },
            ConfirmedAddresses: new[]
            {
                new ConfirmedIoBinding("StartButton", "X0"),
                new ConfirmedIoBinding("StopButton", "x0"),
                new ConfirmedIoBinding("MotorRun", "Y0")
            }));

        Assert.True(result.HasErrors);
        Assert.Contains(result.Diagnostics, d => d.Code == "PLAN_DUPLICATE_PHYSICAL_ADDRESS" && d.Severity == DiagnosticSeverity.Error);
        Assert.Null(result.Variables.Single(v => v.Symbol == "StartButton").Address);
        Assert.Null(result.Variables.Single(v => v.Symbol == "StopButton").Address);
        Assert.Equal("Y0", result.Variables.Single(v => v.Symbol == "MotorRun").Address);
        Assert.Equal(new[] { "StartButton", "StopButton" }, result.UnassignedIoSymbols);
    }

    [Fact]
    public void Io_planning_detects_conflicting_symbol_bindings_and_type_or_direction_mismatches()
    {
        var service = new IoPlanningService();

        var result = service.Plan(new IoPlanningRequest(
            Signals: new[]
            {
                new IoSignalSpec("StartButton", PlcDataType.Bool, EngineeringVariableDirection.Input),
                new IoSignalSpec("SpeedRef", PlcDataType.Real, EngineeringVariableDirection.Output),
                new IoSignalSpec("RunCmd", PlcDataType.Bool, EngineeringVariableDirection.Output),
                new IoSignalSpec("ResetButton", PlcDataType.Bool, EngineeringVariableDirection.Input)
            },
            ConfirmedAddresses: new[]
            {
                new ConfirmedIoBinding("StartButton", "X0"),
                new ConfirmedIoBinding("StartButton", "X1"),
                new ConfirmedIoBinding("SpeedRef", "D100", ExpectedDataType: PlcDataType.Int16),
                new ConfirmedIoBinding("RunCmd", "Y0", ExpectedDirection: EngineeringVariableDirection.Input),
                new ConfirmedIoBinding("ResetButton", "X2"),
                new ConfirmedIoBinding("resetbutton", "X2")
            }));

        Assert.True(result.HasErrors);
        Assert.Contains(result.Diagnostics, d => d.Code == "PLAN_CONFLICTING_CONFIRMED_BINDING" && d.Severity == DiagnosticSeverity.Error);
        Assert.Contains(result.Diagnostics, d => d.Code == "PLAN_CONFIRMED_TYPE_CONFLICT" && d.Severity == DiagnosticSeverity.Error);
        Assert.Contains(result.Diagnostics, d => d.Code == "PLAN_CONFIRMED_DIRECTION_CONFLICT" && d.Severity == DiagnosticSeverity.Error);
        Assert.Contains(result.Diagnostics, d => d.Code == "PLAN_DUPLICATE_CONFIRMED_BINDING" && d.Severity == DiagnosticSeverity.Warning);

        Assert.Null(result.Variables.Single(v => v.Symbol == "StartButton").Address);
        Assert.Null(result.Variables.Single(v => v.Symbol == "SpeedRef").Address);
        Assert.Null(result.Variables.Single(v => v.Symbol == "RunCmd").Address);
        Assert.Equal("X2", result.Variables.Single(v => v.Symbol == "ResetButton").Address);
    }

    [Fact]
    public void Io_planning_rejects_invalid_and_duplicate_signal_definitions()
    {
        var service = new IoPlanningService();

        var result = service.Plan(new IoPlanningRequest(
            Signals: new[]
            {
                null!,
                new IoSignalSpec(" ", PlcDataType.Bool, EngineeringVariableDirection.Input),
                new IoSignalSpec("BadType", (PlcDataType)999, EngineeringVariableDirection.Input),
                new IoSignalSpec("BadDir", PlcDataType.Bool, (EngineeringVariableDirection)999),
                new IoSignalSpec("DupTag", PlcDataType.Bool, EngineeringVariableDirection.Input),
                new IoSignalSpec("dupTag", PlcDataType.Int16, EngineeringVariableDirection.Output),
                new IoSignalSpec("SameDup", PlcDataType.Bool, EngineeringVariableDirection.Input),
                new IoSignalSpec("sameDup", PlcDataType.Bool, EngineeringVariableDirection.Input)
            },
            ConfirmedAddresses: new[]
            {
                null!,
                new ConfirmedIoBinding("SameDup", " ")
            }));

        Assert.True(result.HasErrors);
        Assert.Contains(result.Diagnostics, d => d.Code == "PLAN_NULL_ENTRY");
        Assert.Contains(result.Diagnostics, d => d.Code == "PLAN_REQUIRED_SYMBOL");
        Assert.Contains(result.Diagnostics, d => d.Code == "PLAN_INVALID_DATA_TYPE");
        Assert.Contains(result.Diagnostics, d => d.Code == "PLAN_INVALID_DIRECTION");
        Assert.Contains(result.Diagnostics, d => d.Code == "PLAN_CONFLICTING_SIGNAL_DEFINITION");
        Assert.Contains(result.Diagnostics, d => d.Code == "PLAN_DUPLICATE_SYMBOL");
        Assert.Contains(result.Diagnostics, d => d.Code == "PLAN_INVALID_CONFIRMED_BINDING");
    }

    [Fact]
    public void Conveyor_template_emits_domain_objects_with_timeout_interlock_fault_reset_and_trace_metadata()
    {
        var requirements = new[]
        {
            new EngineeringRequirement { Id = "REQ-001", Title = "Auto/Manual Run", Category = RequirementCategory.Sequence, ExpectedBehavior = "Start and stop conveyor." },
            new EngineeringRequirement { Id = "REQ-002", Title = "Start Timeout", Category = RequirementCategory.Timing, ExpectedBehavior = "Fault if feedback missing within 2000ms." },
            new EngineeringRequirement { Id = "REQ-003", Title = "Overload & Jam Interlock", Category = RequirementCategory.Interlock, ExpectedBehavior = "Inhibit run on overload or jam." },
            new EngineeringRequirement { Id = "REQ-004", Title = "Fault Reset", Category = RequirementCategory.Alarm, ExpectedBehavior = "Latch fault and require manual reset." },
            new EngineeringRequirement { Id = "REQ-005", Title = "E-Stop Status Input", Category = RequirementCategory.SafetyRelated, ExpectedBehavior = "Ordinary logic inhibit when external safety relay opens." }
        };

        var template = new ConveyorMotorTemplate();
        var result = template.Generate(new ConveyorMotorTemplateRequest(
            Options: new ConveyorMotorTemplateOptions(
                DeviceId: "Line01Conveyor",
                DeviceName: "Line 01 Conveyor",
                DeviceKind: EngineeringDeviceKind.Conveyor,
                SymbolPrefix: "Conv01",
                ManualAllowed: true,
                IncludeAutoManualMode: true,
                StartFeedbackTimeoutMs: 2000,
                StopFeedbackTimeoutMs: 1500,
                IncludeOverloadInterlock: true,
                IncludeJamSensor: true,
                IncludeEmergencyStopStatusInput: true,
                EmitFaultIndicatorOutput: true,
                RequireManualResetOnFault: true,
                PowerLossPolicy: "SafeStopRequireManualRestart"),
            Requirements: requirements,
            ConfirmedAddresses: new[]
            {
                new ConfirmedIoBinding("Conv01_StartButton", "X0", PlcDataType.Bool, EngineeringVariableDirection.Input),
                new ConfirmedIoBinding("Conv01_RunCommand", "Y0", PlcDataType.Bool, EngineeringVariableDirection.Output)
            }));

        Assert.False(result.HasErrors);
        Assert.True(result.RequiresSafetyReview);
        Assert.NotNull(result.Device);
        Assert.NotNull(result.StateMachine);
        Assert.NotNull(result.Metadata);

        Assert.Equal("Line01Conveyor", result.Device!.Id);
        Assert.Equal(EngineeringDeviceKind.Conveyor, result.Device.Kind);
        Assert.Equal(2000, result.Device.TimeoutMs);
        Assert.Equal("Conv01_FaultLatched", result.Device.FaultVariable);
        Assert.True(result.Device.ManualAllowed);
        Assert.Empty(result.Device.VendorExtensions);

        var sm = result.StateMachine!;
        Assert.Equal("Idle", sm.InitialStateId);
        Assert.Equal("SafeStopRequireManualRestart", sm.PowerLossPolicy);
        Assert.NotNull(sm.ManualAutoConstraint);
        Assert.Equal(new[] { "Idle", "Starting", "Running", "Stopping", "Fault" }, sm.States.Select(s => s.Id).ToArray());
        Assert.True(sm.States.Single(s => s.Id == "Fault").IsFault);
        Assert.Contains(sm.Transitions, t => t.FromStateId == "Starting" && t.ToStateId == "Fault" && t.TimeoutMs == 2000 && !string.IsNullOrWhiteSpace(t.FailureBehavior));
        Assert.Contains(sm.Transitions, t => t.FromStateId == "Stopping" && t.ToStateId == "Fault" && t.TimeoutMs == 1500 && !string.IsNullOrWhiteSpace(t.FailureBehavior));

        Assert.Contains(result.Interlocks, i => i.Id == "ILK-Line01Conveyor-PERMISSIVE");
        Assert.Contains(result.Interlocks, i => i.Id == "ILK-Line01Conveyor-OVERLOAD");
        Assert.Contains(result.Interlocks, i => i.Id == "ILK-Line01Conveyor-JAM");
        Assert.Contains(result.Interlocks, i => i.Id == "ILK-Line01Conveyor-MODE-MUTEX");
        Assert.Contains(result.Interlocks, i => i.Id == "ILK-Line01Conveyor-ESTOP-STATUS" && i.SourceRequirementIds.Contains("REQ-005"));

        var startTimeoutAlarm = result.Alarms.Single(a => a.Id == "ALM-Line01Conveyor-START-TIMEOUT");
        Assert.True(startTimeoutAlarm.RequiresReset);
        Assert.Contains("Conv01_FaultReset", startTimeoutAlarm.ResetCondition);
        Assert.Contains("REQ-002", startTimeoutAlarm.SourceRequirementIds);
        Assert.Contains("REQ-004", startTimeoutAlarm.SourceRequirementIds);

        Assert.Equal(2000, result.Metadata!.StartFeedbackTimeoutMs);
        Assert.Equal(1500, result.Metadata.StopFeedbackTimeoutMs);
        Assert.True(result.Metadata.RequiresManualReset);
        Assert.Equal("Conv01_FaultReset", result.Metadata.ResetVariable);
        Assert.Equal("X0", result.Variables.Single(v => v.Symbol == "Conv01_StartButton").Address);
        Assert.Equal("Y0", result.Variables.Single(v => v.Symbol == "Conv01_RunCommand").Address);
        Assert.Null(result.Variables.Single(v => v.Symbol == "Conv01_StopButton").Address);

        Assert.Contains(result.TraceLinks, l => l.EntityKind == "Device" && l.EntityId == "Line01Conveyor" && l.SourceRequirementIds.Contains("REQ-001"));
        Assert.Contains(result.TraceLinks, l => l.EntityKind == "StateMachine" && l.EntityId == "SM-Line01Conveyor");
        Assert.Contains(result.TraceLinks, l => l.EntityKind == "Alarm" && l.EntityId == "ALM-Line01Conveyor-START-TIMEOUT");
        Assert.Contains(result.Diagnostics, d => d.Code == "PLAN_SAFETY_REVIEW_REQUIRED");
    }

    [Fact]
    public void Motor_template_supports_minimal_configuration_and_explicit_trace_overrides()
    {
        var requirements = new[]
        {
            new EngineeringRequirement { Id = "REQ-M1", Title = "Motor Start/Stop", Category = RequirementCategory.Sequence, ExpectedBehavior = "Run motor." },
            new EngineeringRequirement { Id = "REQ-M2", Title = "Timeout", Category = RequirementCategory.Timing, ExpectedBehavior = "Timeout in 1200ms." }
        };

        var template = new ConveyorMotorTemplate();
        var result = template.Generate(new ConveyorMotorTemplateRequest(
            Options: new ConveyorMotorTemplateOptions(
                DeviceId: "FeedMotor",
                DeviceName: "Feed Motor",
                DeviceKind: EngineeringDeviceKind.Motor,
                SymbolPrefix: "Feed",
                ManualAllowed: false,
                IncludeAutoManualMode: false,
                StartFeedbackTimeoutMs: 1200,
                IncludeOverloadInterlock: false,
                IncludeJamSensor: false,
                IncludeEmergencyStopStatusInput: false,
                RequireManualResetOnFault: false,
                RequirementTraces: new ConveyorMotorTraceMap(
                    StartStopRequirementIds: new[] { "REQ-M1" },
                    TimeoutRequirementIds: new[] { "REQ-M2" },
                    InterlockRequirementIds: new[] { "REQ-M1" },
                    FaultResetRequirementIds: new[] { "REQ-M2" })),
            Requirements: requirements));

        Assert.False(result.HasErrors);
        Assert.False(result.RequiresSafetyReview);
        Assert.Equal(EngineeringDeviceKind.Motor, result.Device!.Kind);
        Assert.Equal(1200, result.Metadata!.StartFeedbackTimeoutMs);
        Assert.False(result.Metadata.RequiresManualReset);
        Assert.Null(result.Metadata.ResetVariable);
        Assert.DoesNotContain(result.Variables, v => v.Symbol.Contains("AutoMode") || v.Symbol.Contains("JamSensor") || v.Symbol.Contains("FaultReset"));

        var runFeedback = result.Variables.Single(v => v.Symbol == "Feed_RunFeedback");
        Assert.Equal(new[] { "REQ-M1", "REQ-M2" }, runFeedback.SourceRequirementIds);
        var startTimeoutAlarm = result.Alarms.Single(a => a.Id == "ALM-FeedMotor-START-TIMEOUT");
        Assert.False(startTimeoutAlarm.RequiresReset);
        Assert.Equal(new[] { "REQ-M2" }, startTimeoutAlarm.SourceRequirementIds);
    }

    [Fact]
    public void Conveyor_template_reports_invalid_options_diagnostics()
    {
        var template = new ConveyorMotorTemplate();

        var result = template.Generate(new ConveyorMotorTemplateRequest(
            Options: new ConveyorMotorTemplateOptions(
                DeviceId: " ",
                DeviceName: " ",
                DeviceKind: EngineeringDeviceKind.Cylinder,
                StartFeedbackTimeoutMs: 0,
                StopFeedbackTimeoutMs: -10,
                PowerLossPolicy: " ")));

        Assert.True(result.HasErrors);
        Assert.Null(result.Device);
        Assert.Null(result.StateMachine);
        Assert.Null(result.Metadata);
        Assert.Contains(result.Diagnostics, d => d.Code == "PLAN_REQUIRED_DEVICE_ID");
        Assert.Contains(result.Diagnostics, d => d.Code == "PLAN_REQUIRED_DEVICE_NAME");
        Assert.Contains(result.Diagnostics, d => d.Code == "PLAN_INVALID_TEMPLATE_DEVICE_KIND");
        Assert.Contains(result.Diagnostics, d => d.Code == "PLAN_INVALID_TIMEOUT");
        Assert.Contains(result.Diagnostics, d => d.Code == "PLAN_REQUIRED_POWER_LOSS_POLICY");
    }

    [Fact]
    public void Project_planner_produces_valid_deterministic_project_and_enriches_requirement_trace_links()
    {
        var planner = new ControlProjectPlanner();

        var req1 = new EngineeringRequirement { Id = "REQ-001", Title = "Run", Category = RequirementCategory.Sequence, ExpectedBehavior = "Run conveyor." };
        var req2 = new EngineeringRequirement { Id = "REQ-002", Title = "Overload", Category = RequirementCategory.Interlock, ExpectedBehavior = "Stop on overload." };
        var extraSignal1 = new IoSignalSpec("UpstreamReady", PlcDataType.Bool, EngineeringVariableDirection.Input, DeviceId: "ConvA", SourceRequirementIds: new[] { "REQ-001" });
        var extraSignal2 = new IoSignalSpec("LineFaultCount", PlcDataType.Int32, EngineeringVariableDirection.Internal, DeviceId: "ConvA", SourceRequirementIds: new[] { "REQ-002" });
        var templateA = new ConveyorMotorTemplateOptions(DeviceId: "ConvA", DeviceName: "Conveyor A", SymbolPrefix: "ConvA", StartFeedbackTimeoutMs: 2000);
        var templateB = new ConveyorMotorTemplateOptions(DeviceId: "ConvB", DeviceName: "Conveyor B", SymbolPrefix: "ConvB", StartFeedbackTimeoutMs: 2500);
        var binding1 = new ConfirmedIoBinding("UpstreamReady", "X10", PlcDataType.Bool, EngineeringVariableDirection.Input);
        var binding2 = new ConfirmedIoBinding("ConvA_RunCommand", "Y0", PlcDataType.Bool, EngineeringVariableDirection.Output);

        var first = planner.Plan(new ControlProjectPlanRequest(
            ProjectId: "line-01",
            ProjectName: "Line 01 Control",
            Requirements: new[] { req1, req2 },
            ConveyorMotorTemplates: new[] { templateA, templateB },
            AdditionalIoSignals: new[] { extraSignal1, extraSignal2 },
            ConfirmedAddresses: new[] { binding1, binding2 }));

        var reordered = planner.Plan(new ControlProjectPlanRequest(
            ProjectId: "line-01",
            ProjectName: "Line 01 Control",
            Requirements: new[] { req2, req1 },
            ConveyorMotorTemplates: new[] { templateB, templateA },
            AdditionalIoSignals: new[] { extraSignal2, extraSignal1 },
            ConfirmedAddresses: new[] { binding2, binding1 }));

        Assert.False(first.HasErrors);
        Assert.True(first.RequiresEngineerReview);
        Assert.False(first.NativeVendorArtifactGenerated);
        Assert.Equal(PlcVendor.Generic, first.Project.Vendor);
        Assert.Null(first.Project.CpuModel);
        Assert.Null(first.Project.EngineeringSoftware);

        Assert.Empty(EngineeringModelValidator.Validate(first.Project));
        Assert.Equal(EngineeringJson.Serialize(first.Project), EngineeringJson.Serialize(reordered.Project));
        Assert.Equal(EngineeringJson.Serialize(first.TraceLinks), EngineeringJson.Serialize(reordered.TraceLinks));
        Assert.Equal(EngineeringJson.Serialize(first.IoSuggestions), EngineeringJson.Serialize(reordered.IoSuggestions));
        Assert.Equal(first.ClarificationQuestions, reordered.ClarificationQuestions);
        Assert.Equal(first.Diagnostics, reordered.Diagnostics);

        var plannedReq1 = first.Project.Requirements.Single(r => r.Id == "REQ-001");
        Assert.Contains("plan:device:ConvA", plannedReq1.TraceLinks);
        Assert.Contains("plan:stateMachine:SM-ConvA", plannedReq1.TraceLinks);
        Assert.Contains("plan:variable:UpstreamReady", plannedReq1.TraceLinks);
        Assert.Contains("plan:variable:ConvA_RunCommand", plannedReq1.TraceLinks);
        Assert.Contains(first.ClarificationQuestions, q => q.Contains("PLC vendor", StringComparison.Ordinal));
        Assert.Contains(first.ClarificationQuestions, q => q.Contains("CPU model", StringComparison.Ordinal));
    }

    [Fact]
    public void Project_planner_reports_invalid_project_inputs_duplicate_devices_and_unknown_requirement_references()
    {
        var planner = new ControlProjectPlanner();

        var result = planner.Plan(new ControlProjectPlanRequest(
            ProjectId: " ",
            ProjectName: " ",
            TaskCycleMs: 0,
            Requirements: new[]
            {
                new EngineeringRequirement { Id = "REQ-001", Title = "Run", Category = RequirementCategory.Sequence, ExpectedBehavior = "Run." },
                new EngineeringRequirement { Id = "REQ-001", Title = "Dup", Category = RequirementCategory.Sequence, ExpectedBehavior = "Dup." }
            },
            ConveyorMotorTemplates: new[]
            {
                new ConveyorMotorTemplateOptions(
                    DeviceId: "Conv1",
                    DeviceName: "Conveyor 1",
                    SymbolPrefix: "Conv1",
                    RequirementTraces: new ConveyorMotorTraceMap(DefaultRequirementIds: new[] { "REQ-404" })),
                new ConveyorMotorTemplateOptions(
                    DeviceId: "conv1",
                    DeviceName: "Duplicate Conveyor",
                    SymbolPrefix: "Conv2")
            },
            AdditionalIoSignals: new[]
            {
                new IoSignalSpec("GhostSignal", PlcDataType.Bool, EngineeringVariableDirection.Input, DeviceId: "MissingDevice", SourceRequirementIds: new[] { "REQ-999" })
            }));

        Assert.True(result.HasErrors);
        Assert.Contains(result.Diagnostics, d => d.Code == "PLAN_REQUIRED_PROJECT_ID");
        Assert.Contains(result.Diagnostics, d => d.Code == "PLAN_REQUIRED_PROJECT_NAME");
        Assert.Contains(result.Diagnostics, d => d.Code == "PLAN_INVALID_PROJECT_CYCLE");
        Assert.Contains(result.Diagnostics, d => d.Code == "PLAN_DUPLICATE_REQUIREMENT_ID");
        Assert.Contains(result.Diagnostics, d => d.Code == "PLAN_DUPLICATE_DEVICE_ID");
        Assert.Contains(result.Diagnostics, d => d.Code == "PLAN_UNKNOWN_REQUIREMENT");
        Assert.Contains(result.Diagnostics, d => d.Code == "PLAN_UNKNOWN_DEVICE");
        Assert.Contains(result.Diagnostics, d => d.Code == "E_UNKNOWN_REQUIREMENT");
        Assert.Contains(result.Diagnostics, d => d.Code == "E_UNKNOWN_DEVICE");
    }
}
