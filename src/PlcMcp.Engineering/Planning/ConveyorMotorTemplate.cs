using System.Text.Json;
using PlcMcp.Contracts.Models;
using PlcMcp.Engineering.Domain;
using PlcMcp.Engineering.Models;

namespace PlcMcp.Engineering.Planning;

/// <summary>
/// Configurable deterministic Phase 2 control template for a single-motor conveyor or motor.
/// Emits domain objects (variables, device, state machine, interlocks, alarms) with
/// requirement trace links and timeout/interlock/fault/reset metadata.
/// </summary>
public sealed class ConveyorMotorTemplate
{
    private readonly IoPlanningService _ioPlanningService;

    public ConveyorMotorTemplate() : this(new IoPlanningService())
    {
    }

    public ConveyorMotorTemplate(IoPlanningService ioPlanningService)
    {
        _ioPlanningService = ioPlanningService ?? throw new ArgumentNullException(nameof(ioPlanningService));
    }

    public ConveyorMotorTemplateResult Generate(ConveyorMotorTemplateRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Options is null)
        {
            return InvalidResult(
                new[] { new EngineeringDiagnostic("PLAN_REQUIRED_OPTIONS", "Template options are required.", "options", DiagnosticSeverity.Error) });
        }

        var options = request.Options;
        var diagnostics = new List<EngineeringDiagnostic>();
        var questions = new List<string>();

        var deviceId = PlanningHelpers.Clean(options.DeviceId);
        var deviceName = PlanningHelpers.Clean(options.DeviceName);
        var prefix = PlanningHelpers.Clean(options.SymbolPrefix);
        var powerLossPolicy = PlanningHelpers.Clean(options.PowerLossPolicy);

        if (deviceId is null)
        {
            diagnostics.Add(new("PLAN_REQUIRED_DEVICE_ID", "Template DeviceId is required.", "options.deviceId", DiagnosticSeverity.Error));
        }

        if (deviceName is null)
        {
            diagnostics.Add(new("PLAN_REQUIRED_DEVICE_NAME", "Template DeviceName is required.", "options.deviceName", DiagnosticSeverity.Error));
        }

        if (options.DeviceKind is not (EngineeringDeviceKind.Conveyor or EngineeringDeviceKind.Motor))
        {
            diagnostics.Add(new(
                "PLAN_INVALID_TEMPLATE_DEVICE_KIND",
                $"Conveyor/motor template supports only Conveyor or Motor device kinds, not '{options.DeviceKind}'.",
                "options.deviceKind",
                DiagnosticSeverity.Error));
        }

        if (options.StartFeedbackTimeoutMs <= 0)
        {
            diagnostics.Add(new(
                "PLAN_INVALID_TIMEOUT",
                "StartFeedbackTimeoutMs must be a positive integer.",
                "options.startFeedbackTimeoutMs",
                DiagnosticSeverity.Error));
        }

        if (options.StopFeedbackTimeoutMs is <= 0)
        {
            diagnostics.Add(new(
                "PLAN_INVALID_TIMEOUT",
                "StopFeedbackTimeoutMs must be a positive integer when provided.",
                "options.stopFeedbackTimeoutMs",
                DiagnosticSeverity.Error));
        }

        if (powerLossPolicy is null)
        {
            diagnostics.Add(new(
                "PLAN_REQUIRED_POWER_LOSS_POLICY",
                "PowerLossPolicy must be explicitly specified.",
                "options.powerLossPolicy",
                DiagnosticSeverity.Error));
        }

        if (options.Executable)
        {
            if (!string.Equals(powerLossPolicy, "cold_start_idle", StringComparison.Ordinal))
                diagnostics.Add(new("PLAN_EXECUTABLE_POWER_LOSS_POLICY", "Executable mode supports only the explicit 'cold_start_idle' policy; retained restart policies are not implemented.", "options.powerLossPolicy"));
            if (!options.RequireManualResetOnFault)
                diagnostics.Add(new("PLAN_EXECUTABLE_RESET_REQUIRED", "Executable mode requires an operator fault reset.", "options.requireManualResetOnFault"));
            if (options.IncludeJamSensor || options.StopFeedbackTimeoutMs.HasValue)
                diagnostics.Add(new("PLAN_EXECUTABLE_FEATURE_UNSUPPORTED", "Executable mode currently supports start-feedback timing, overload and emergency-stop status; jam and stop-feedback timing are not implemented.", "options"));
            if (!string.IsNullOrWhiteSpace(options.ManualAutoConstraint))
                diagnostics.Add(new("PLAN_EXECUTABLE_MODE_POLICY_UNSUPPORTED", "Executable mode uses Boolean mode exclusion and stops on an active mode change; arbitrary mode-policy prose is not executable.", "options.manualAutoConstraint"));
        }

        if (diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error))
        {
            return InvalidResult(diagnostics);
        }

        var validDeviceId = deviceId!;
        var validDeviceName = deviceName!;
        var validPowerLossPolicy = powerLossPolicy!;

        var traceContext = ResolveRequirementTraces(
            options.RequirementTraces,
            request.Requirements,
            diagnostics);

        var startButtonSymbol = PrefixSymbol(prefix, "StartButton");
        var stopButtonSymbol = PrefixSymbol(prefix, "StopButton");
        var runFeedbackSymbol = PrefixSymbol(prefix, "RunFeedback");
        var runCommandSymbol = PrefixSymbol(prefix, "RunCommand");
        var faultOutputSymbol = PrefixSymbol(prefix, "FaultIndicator");
        var autoModeSymbol = PrefixSymbol(prefix, "AutoMode");
        var manualModeSymbol = PrefixSymbol(prefix, "ManualMode");
        var manualJogSymbol = PrefixSymbol(prefix, "ManualJogCommand");
        var overloadSymbol = PrefixSymbol(prefix, "OverloadTripped");
        var jamSymbol = PrefixSymbol(prefix, "JamSensor");
        var resetSymbol = PrefixSymbol(prefix, "FaultReset");
        var estopSymbol = PrefixSymbol(prefix, "EmergencyStopActive");

        var currentStateSymbol = PrefixSymbol(prefix, "CurrentState");
        var faultLatchedSymbol = PrefixSymbol(prefix, "FaultLatched");
        var startTimeoutFaultSymbol = PrefixSymbol(prefix, "StartTimeoutFault");
        var stopTimeoutFaultSymbol = PrefixSymbol(prefix, "StopTimeoutFault");
        var overloadFaultSymbol = PrefixSymbol(prefix, "OverloadFault");
        var jamFaultSymbol = PrefixSymbol(prefix, "JamFault");
        var permissiveSymbol = PrefixSymbol(prefix, "InterlockPermissive");
        var autoRunActiveSymbol = PrefixSymbol(prefix, "AutoRunActive");

        var signals = new List<IoSignalSpec>
        {
            new(
                Symbol: startButtonSymbol,
                DataType: PlcDataType.Bool,
                Direction: EngineeringVariableDirection.Input,
                DisplayName: $"{validDeviceName} 启动按钮",
                Description: "Start command input for automatic sequence.",
                DeviceId: validDeviceId,
                SourceRequirementIds: traceContext.StartStopIds),
            new(
                Symbol: stopButtonSymbol,
                DataType: PlcDataType.Bool,
                Direction: EngineeringVariableDirection.Input,
                DisplayName: $"{validDeviceName} 停止按钮",
                Description: "Stop command input.",
                DeviceId: validDeviceId,
                SourceRequirementIds: traceContext.StartStopIds),
            new(
                Symbol: runFeedbackSymbol,
                DataType: PlcDataType.Bool,
                Direction: EngineeringVariableDirection.Input,
                DisplayName: $"{validDeviceName} 运行反馈",
                Description: "Motor contactor or drive running feedback input.",
                DeviceId: validDeviceId,
                SourceRequirementIds: CombineTraceIds(traceContext.StartStopIds, traceContext.TimeoutIds)),
            new(
                Symbol: runCommandSymbol,
                DataType: PlcDataType.Bool,
                Direction: EngineeringVariableDirection.Output,
                DisplayName: $"{validDeviceName} 运行指令",
                Description: "Motor run command output.",
                DeviceId: validDeviceId,
                InitialValue: BoolElement(false),
                SourceRequirementIds: CombineTraceIds(traceContext.StartStopIds, traceContext.InterlockIds)),
            new(
                Symbol: currentStateSymbol,
                DataType: PlcDataType.Int16,
                Direction: EngineeringVariableDirection.Internal,
                DisplayName: $"{validDeviceName} 当前状态",
                Description: "Explicit state machine state index (0=Idle,1=Starting,2=Running,3=Stopping,4=Fault).",
                DeviceId: validDeviceId,
                InitialValue: IntElement(0),
                SourceRequirementIds: traceContext.StartStopIds),
            new(
                Symbol: faultLatchedSymbol,
                DataType: PlcDataType.Bool,
                Direction: EngineeringVariableDirection.Internal,
                DisplayName: $"{validDeviceName} 故障锁存",
                Description: "Latched device fault status.",
                DeviceId: validDeviceId,
                InitialValue: BoolElement(false),
                SourceRequirementIds: traceContext.FaultResetIds),
            new(
                Symbol: startTimeoutFaultSymbol,
                DataType: PlcDataType.Bool,
                Direction: EngineeringVariableDirection.Internal,
                DisplayName: $"{validDeviceName} 启动超时故障",
                Description: $"Latched fault when {runFeedbackSymbol} is not received within {options.StartFeedbackTimeoutMs} ms.",
                DeviceId: validDeviceId,
                InitialValue: BoolElement(false),
                SourceRequirementIds: CombineTraceIds(traceContext.TimeoutIds, traceContext.FaultResetIds)),
            new(
                Symbol: permissiveSymbol,
                DataType: PlcDataType.Bool,
                Direction: EngineeringVariableDirection.Internal,
                DisplayName: $"{validDeviceName} 运行允许",
                Description: "Combined ordinary control interlock permissive.",
                DeviceId: validDeviceId,
                InitialValue: BoolElement(false),
                SourceRequirementIds: traceContext.InterlockIds)
        };

        var feedbackVariables = new List<string> { runFeedbackSymbol };
        var commandVariables = new List<string> { runCommandSymbol };

        if (options.Executable)
        {
            // The executable machine embeds these Boolean conditions directly. Do not expose an
            // uncomputed permissive or a numeric state index as if lowering wrote either one.
            signals.RemoveAll(signal => signal.Symbol == currentStateSymbol || signal.Symbol == permissiveSymbol);
            if (options.IncludeAutoManualMode)
                signals.Add(new IoSignalSpec(
                    Symbol: autoRunActiveSymbol,
                    DataType: PlcDataType.Bool,
                    Direction: EngineeringVariableDirection.Internal,
                    Description: "Mode latched by the accepted start transition; an active mode change withdraws the run command.",
                    DeviceId: validDeviceId,
                    InitialValue: BoolElement(false),
                    SourceRequirementIds: traceContext.ManualAutoIds));
        }

        if (options.EmitFaultIndicatorOutput)
        {
            signals.Add(new IoSignalSpec(
                Symbol: faultOutputSymbol,
                DataType: PlcDataType.Bool,
                Direction: EngineeringVariableDirection.Output,
                DisplayName: $"{validDeviceName} 故障指示",
                Description: "Fault status output indicator.",
                DeviceId: validDeviceId,
                InitialValue: BoolElement(false),
                SourceRequirementIds: traceContext.FaultResetIds));
        }

        if (options.IncludeAutoManualMode)
        {
            signals.Add(new IoSignalSpec(
                Symbol: autoModeSymbol,
                DataType: PlcDataType.Bool,
                Direction: EngineeringVariableDirection.Input,
                DisplayName: $"{validDeviceName} 自动模式",
                Description: "Automatic mode selector input.",
                DeviceId: validDeviceId,
                SourceRequirementIds: traceContext.ManualAutoIds));
            signals.Add(new IoSignalSpec(
                Symbol: manualModeSymbol,
                DataType: PlcDataType.Bool,
                Direction: EngineeringVariableDirection.Input,
                DisplayName: $"{validDeviceName} 手动模式",
                Description: "Manual mode selector input.",
                DeviceId: validDeviceId,
                SourceRequirementIds: traceContext.ManualAutoIds));

            if (options.ManualAllowed)
            {
                signals.Add(new IoSignalSpec(
                    Symbol: manualJogSymbol,
                    DataType: PlcDataType.Bool,
                    Direction: EngineeringVariableDirection.Input,
                    DisplayName: $"{validDeviceName} 手动点动",
                    Description: "Manual jog/run input permitted only in Manual mode.",
                    DeviceId: validDeviceId,
                    SourceRequirementIds: traceContext.ManualAutoIds));
            }
        }

        if (options.IncludeOverloadInterlock)
        {
            feedbackVariables.Add(overloadSymbol);
            signals.Add(new IoSignalSpec(
                Symbol: overloadSymbol,
                DataType: PlcDataType.Bool,
                Direction: EngineeringVariableDirection.Input,
                DisplayName: $"{validDeviceName} 电机过载",
                Description: "Motor overload relay feedback input.",
                DeviceId: validDeviceId,
                SourceRequirementIds: CombineTraceIds(traceContext.InterlockIds, traceContext.FaultResetIds)));
            signals.Add(new IoSignalSpec(
                Symbol: overloadFaultSymbol,
                DataType: PlcDataType.Bool,
                Direction: EngineeringVariableDirection.Internal,
                DisplayName: $"{validDeviceName} 过载故障锁存",
                Description: "Latched overload fault bit.",
                DeviceId: validDeviceId,
                InitialValue: BoolElement(false),
                SourceRequirementIds: traceContext.FaultResetIds));
        }

        if (options.IncludeJamSensor)
        {
            feedbackVariables.Add(jamSymbol);
            signals.Add(new IoSignalSpec(
                Symbol: jamSymbol,
                DataType: PlcDataType.Bool,
                Direction: EngineeringVariableDirection.Input,
                DisplayName: $"{validDeviceName} 堵料传感器",
                Description: "Conveyor jam detection sensor input.",
                DeviceId: validDeviceId,
                SourceRequirementIds: CombineTraceIds(traceContext.InterlockIds, traceContext.FaultResetIds)));
            signals.Add(new IoSignalSpec(
                Symbol: jamFaultSymbol,
                DataType: PlcDataType.Bool,
                Direction: EngineeringVariableDirection.Internal,
                DisplayName: $"{validDeviceName} 堵料故障锁存",
                Description: "Latched jam fault bit.",
                DeviceId: validDeviceId,
                InitialValue: BoolElement(false),
                SourceRequirementIds: traceContext.FaultResetIds));
        }

        if (options.StopFeedbackTimeoutMs.HasValue)
        {
            signals.Add(new IoSignalSpec(
                Symbol: stopTimeoutFaultSymbol,
                DataType: PlcDataType.Bool,
                Direction: EngineeringVariableDirection.Internal,
                DisplayName: $"{validDeviceName} 停止超时故障",
                Description: $"Latched fault when {runFeedbackSymbol} remains active after {options.StopFeedbackTimeoutMs.Value} ms stop timeout.",
                DeviceId: validDeviceId,
                InitialValue: BoolElement(false),
                SourceRequirementIds: CombineTraceIds(traceContext.TimeoutIds, traceContext.FaultResetIds)));
        }

        if (options.RequireManualResetOnFault)
        {
            signals.Add(new IoSignalSpec(
                Symbol: resetSymbol,
                DataType: PlcDataType.Bool,
                Direction: EngineeringVariableDirection.Input,
                DisplayName: $"{validDeviceName} 故障复位",
                Description: "Operator manual fault reset input.",
                DeviceId: validDeviceId,
                SourceRequirementIds: traceContext.FaultResetIds));
        }

        if (options.IncludeEmergencyStopStatusInput)
        {
            feedbackVariables.Add(estopSymbol);
            signals.Add(new IoSignalSpec(
                Symbol: estopSymbol,
                DataType: PlcDataType.Bool,
                Direction: EngineeringVariableDirection.Input,
                DisplayName: $"{validDeviceName} 急停状态输入",
                Description: "Ordinary PLC status input from external safety relay; not a certified safety circuit.",
                DeviceId: validDeviceId,
                SourceRequirementIds: traceContext.EmergencyStopIds,
                SafetyClassification: "安全相关待专业审核"));

            questions.Add($"Confirm independent external safety circuit and qualified safety review for '{estopSymbol}'; this ordinary PLC logic template is not a certified safety function.");
            diagnostics.Add(new(
                "PLAN_SAFETY_REVIEW_REQUIRED",
                $"Emergency stop status input '{estopSymbol}' is modeled as ordinary control logic only and requires qualified safety engineering review.",
                $"devices[{validDeviceId}]",
                DiagnosticSeverity.Warning));
        }

        var ioResult = _ioPlanningService.Plan(new IoPlanningRequest(
            Signals: signals,
            ConfirmedAddresses: request.ConfirmedAddresses,
            KnownRequirementIds: traceContext.KnownRequirementIds));

        diagnostics.AddRange(ioResult.Diagnostics);
        questions.AddRange(ioResult.ClarificationQuestions);

        var interlocks = BuildInterlocks(
            validDeviceId,
            validDeviceName,
            options,
            runCommandSymbol,
            faultLatchedSymbol,
            overloadSymbol,
            jamSymbol,
            autoModeSymbol,
            manualModeSymbol,
            estopSymbol,
            traceContext);

        var resetClearCondition = BuildResetClearCondition(options, overloadSymbol, jamSymbol, estopSymbol);
        var fullResetCondition = options.RequireManualResetOnFault
            ? $"{resetSymbol} && {resetClearCondition}"
            : resetClearCondition;

        if (options.Executable)
        {
            fullResetCondition += $" && !{runFeedbackSymbol} && !{startButtonSymbol}";
            if (options.IncludeAutoManualMode)
            {
                fullResetCondition += options.ManualAllowed
                    ? $" && !{manualJogSymbol} && (({autoModeSymbol} && !{manualModeSymbol}) || ({manualModeSymbol} && !{autoModeSymbol}))"
                    : $" && {autoModeSymbol} && !{manualModeSymbol}";
            }
        }

        var alarms = BuildAlarms(
            validDeviceId,
            validDeviceName,
            options,
            runFeedbackSymbol,
            overloadSymbol,
            jamSymbol,
            fullResetCondition,
            traceContext);

        var manualAutoConstraint = options.IncludeAutoManualMode
            ? options.Executable
                ? "Auto and Manual are mutually exclusive; changing the accepted run mode withdraws the command and requires a stopped sequence."
                : PlanningHelpers.Clean(options.ManualAutoConstraint)
              ?? $"{autoModeSymbol} and {manualModeSymbol} are mutually exclusive; mode change while active requires stopping first."
            : PlanningHelpers.Clean(options.ManualAutoConstraint);

        var stateMachine = options.Executable
            ? BuildExecutableStateMachine(validDeviceId, validDeviceName, prefix, options, fullResetCondition)
            : BuildStateMachine(
            validDeviceId,
            validDeviceName,
            options,
            validPowerLossPolicy,
            manualAutoConstraint,
            startButtonSymbol,
            stopButtonSymbol,
            runFeedbackSymbol,
            runCommandSymbol,
            faultLatchedSymbol,
            startTimeoutFaultSymbol,
            stopTimeoutFaultSymbol,
            permissiveSymbol,
            autoModeSymbol,
            manualModeSymbol,
            manualJogSymbol,
            overloadSymbol,
            jamSymbol,
            estopSymbol,
            fullResetCondition,
            alarms);

        var orderedInterlockIds = interlocks
            .Select(i => i.Id)
            .OrderBy(id => id, StringComparer.OrdinalIgnoreCase)
            .ThenBy(id => id, StringComparer.Ordinal)
            .ToArray();

        var orderedFeedbackVars = feedbackVariables
            .Distinct(StringComparer.Ordinal)
            .OrderBy(v => v, StringComparer.OrdinalIgnoreCase)
            .ThenBy(v => v, StringComparer.Ordinal)
            .ToArray();

        var orderedCommandVars = commandVariables
            .Distinct(StringComparer.Ordinal)
            .OrderBy(v => v, StringComparer.OrdinalIgnoreCase)
            .ThenBy(v => v, StringComparer.Ordinal)
            .ToArray();

        var device = new EngineeringDevice
        {
            Id = validDeviceId,
            Name = validDeviceName,
            Kind = options.DeviceKind,
            CommandVariables = orderedCommandVars,
            FeedbackVariables = orderedFeedbackVars,
            TimeoutMs = options.StartFeedbackTimeoutMs,
            InterlockIds = orderedInterlockIds,
            FaultVariable = faultLatchedSymbol,
            ManualAllowed = options.ManualAllowed,
            VendorExtensions = new Dictionary<string, string>(StringComparer.Ordinal)
        };

        var metadata = new ConveyorMotorControlMetadata(
            TemplateKind: "ConveyorMotor",
            DeviceId: validDeviceId,
            DeviceKind: options.DeviceKind,
            StartFeedbackTimeoutMs: options.StartFeedbackTimeoutMs,
            StopFeedbackTimeoutMs: options.StopFeedbackTimeoutMs,
            InterlockIds: orderedInterlockIds,
            AlarmIds: alarms.Select(a => a.Id).ToArray(),
            FaultVariable: faultLatchedSymbol,
            RequiresManualReset: options.RequireManualResetOnFault,
            ResetVariable: options.RequireManualResetOnFault ? resetSymbol : null,
            ResetCondition: fullResetCondition,
            PowerLossPolicy: validPowerLossPolicy,
            ManualAutoConstraint: manualAutoConstraint);

        var traceLinks = BuildTraceLinks(
            device,
            stateMachine,
            ioResult.Variables,
            interlocks,
            alarms,
            traceContext);

        return new ConveyorMotorTemplateResult(
            Device: device,
            StateMachine: stateMachine,
            Variables: ioResult.Variables,
            IoSuggestions: ioResult.Suggestions,
            Interlocks: interlocks,
            Alarms: alarms,
            Metadata: metadata,
            TraceLinks: traceLinks,
            UnassignedIoSymbols: ioResult.UnassignedIoSymbols,
            ClarificationQuestions: PlanningHelpers.SortDistinctQuestions(questions),
            Diagnostics: PlanningHelpers.SortDiagnostics(diagnostics),
            RequiresSafetyReview: options.IncludeEmergencyStopStatusInput || traceContext.HasSafetyRequirement);
    }

    private static IReadOnlyList<InterlockDefinition> BuildInterlocks(
        string deviceId,
        string deviceName,
        ConveyorMotorTemplateOptions options,
        string runCommandSymbol,
        string faultLatchedSymbol,
        string overloadSymbol,
        string jamSymbol,
        string autoModeSymbol,
        string manualModeSymbol,
        string estopSymbol,
        ResolvedTraceContext traceContext)
    {
        var list = new List<InterlockDefinition>();

        var permissiveTerms = new List<string> { $"!{faultLatchedSymbol}" };
        if (options.IncludeOverloadInterlock) permissiveTerms.Add($"!{overloadSymbol}");
        if (options.IncludeJamSensor) permissiveTerms.Add($"!{jamSymbol}");
        if (options.IncludeEmergencyStopStatusInput) permissiveTerms.Add($"!{estopSymbol}");

        list.Add(new InterlockDefinition
        {
            Id = $"ILK-{deviceId}-PERMISSIVE",
            Name = $"{deviceName} run permissive",
            Condition = string.Join(" && ", permissiveTerms),
            InhibitActions = new[] { runCommandSymbol, "Transition:Idle->Starting" },
            SourceRequirementIds = CombineTraceIds(traceContext.InterlockIds, traceContext.FaultResetIds)
        });

        if (options.IncludeOverloadInterlock)
        {
            list.Add(new InterlockDefinition
            {
                Id = $"ILK-{deviceId}-OVERLOAD",
                Name = $"{deviceName} overload inhibit",
                Condition = $"{overloadSymbol} == true",
                InhibitActions = new[] { runCommandSymbol },
                SourceRequirementIds = traceContext.InterlockIds
            });
        }

        if (options.IncludeAutoManualMode)
        {
            list.Add(new InterlockDefinition
            {
                Id = $"ILK-{deviceId}-MODE-MUTEX",
                Name = $"{deviceName} auto/manual mutual exclusion",
                Condition = $"!({autoModeSymbol} && {manualModeSymbol})",
                InhibitActions = new[] { runCommandSymbol, "AutoSequence", "ManualJog" },
                SourceRequirementIds = CombineTraceIds(traceContext.ManualAutoIds, traceContext.InterlockIds)
            });
        }

        if (options.IncludeJamSensor)
        {
            list.Add(new InterlockDefinition
            {
                Id = $"ILK-{deviceId}-JAM",
                Name = $"{deviceName} jam inhibit",
                Condition = $"{jamSymbol} == true",
                InhibitActions = new[] { runCommandSymbol },
                SourceRequirementIds = traceContext.InterlockIds
            });
        }

        if (options.IncludeEmergencyStopStatusInput)
        {
            list.Add(new InterlockDefinition
            {
                Id = $"ILK-{deviceId}-ESTOP-STATUS",
                Name = $"{deviceName} E-Stop status inhibit (non-safety ordinary logic)",
                Condition = $"{estopSymbol} == true",
                InhibitActions = new[] { runCommandSymbol },
                SourceRequirementIds = traceContext.EmergencyStopIds
            });
        }

        return list
            .OrderBy(i => i.Id, StringComparer.OrdinalIgnoreCase)
            .ThenBy(i => i.Id, StringComparer.Ordinal)
            .ToArray();
    }

    private static IReadOnlyList<AlarmDefinition> BuildAlarms(
        string deviceId,
        string deviceName,
        ConveyorMotorTemplateOptions options,
        string runFeedbackSymbol,
        string overloadSymbol,
        string jamSymbol,
        string resetCondition,
        ResolvedTraceContext traceContext)
    {
        var list = new List<AlarmDefinition>
        {
            new()
            {
                Id = $"ALM-{deviceId}-START-TIMEOUT",
                Name = $"{deviceName} start feedback timeout",
                Trigger = options.Executable
                    ? PrefixSymbol(PlanningHelpers.Clean(options.SymbolPrefix), "StartTimeoutFault")
                    : $"State == Starting && !{runFeedbackSymbol} for >= {options.StartFeedbackTimeoutMs} ms",
                Message = $"{deviceName} failed to confirm {runFeedbackSymbol} within {options.StartFeedbackTimeoutMs} ms.",
                RequiresReset = options.RequireManualResetOnFault,
                ResetCondition = resetCondition,
                SourceRequirementIds = CombineTraceIds(traceContext.TimeoutIds, traceContext.FaultResetIds)
            }
        };

        if (options.StopFeedbackTimeoutMs.HasValue)
        {
            list.Add(new AlarmDefinition
            {
                Id = $"ALM-{deviceId}-STOP-TIMEOUT",
                Name = $"{deviceName} stop feedback timeout",
                Trigger = $"State == Stopping && {runFeedbackSymbol} for >= {options.StopFeedbackTimeoutMs.Value} ms",
                Message = $"{deviceName} failed to drop {runFeedbackSymbol} within {options.StopFeedbackTimeoutMs.Value} ms.",
                RequiresReset = options.RequireManualResetOnFault,
                ResetCondition = resetCondition,
                SourceRequirementIds = CombineTraceIds(traceContext.TimeoutIds, traceContext.FaultResetIds)
            });
        }

        if (options.IncludeOverloadInterlock)
        {
            list.Add(new AlarmDefinition
            {
                Id = $"ALM-{deviceId}-OVERLOAD",
                Name = $"{deviceName} motor overload",
                Trigger = options.Executable
                    ? PrefixSymbol(PlanningHelpers.Clean(options.SymbolPrefix), "OverloadFault")
                    : $"{overloadSymbol} == true",
                Message = $"{deviceName} tripped on motor overload.",
                RequiresReset = options.RequireManualResetOnFault,
                ResetCondition = resetCondition,
                SourceRequirementIds = CombineTraceIds(traceContext.InterlockIds, traceContext.FaultResetIds)
            });
        }

        if (options.IncludeJamSensor)
        {
            list.Add(new AlarmDefinition
            {
                Id = $"ALM-{deviceId}-JAM",
                Name = $"{deviceName} jam detected",
                Trigger = $"{jamSymbol} == true",
                Message = $"{deviceName} detected a conveyor jam.",
                RequiresReset = options.RequireManualResetOnFault,
                ResetCondition = resetCondition,
                SourceRequirementIds = CombineTraceIds(traceContext.InterlockIds, traceContext.FaultResetIds)
            });
        }

        return list
            .OrderBy(a => a.Id, StringComparer.OrdinalIgnoreCase)
            .ThenBy(a => a.Id, StringComparer.Ordinal)
            .ToArray();
    }

    /// <summary>
    /// A bounded five-state implementation. Every action is an explicit Boolean assignment;
    /// transition actions preserve the initiating overload/timeout reason until valid reset.
    /// The machine owns ordinary control only; the external emergency-stop circuit is unchanged.
    /// </summary>
    private static StateMachine BuildExecutableStateMachine(
        string deviceId,
        string deviceName,
        string? prefix,
        ConveyorMotorTemplateOptions options,
        string resetCondition)
    {
        string Symbol(string suffix) => PrefixSymbol(prefix, suffix);
        string run = Symbol("RunCommand");
        string start = Symbol("StartButton");
        string stop = Symbol("StopButton");
        string feedback = Symbol("RunFeedback");
        string fault = Symbol("FaultLatched");
        string timeoutFault = Symbol("StartTimeoutFault");
        string overload = Symbol("OverloadTripped");
        string overloadFault = Symbol("OverloadFault");
        string estop = Symbol("EmergencyStopActive");
        string auto = Symbol("AutoMode");
        string manual = Symbol("ManualMode");
        string jog = Symbol("ManualJogCommand");
        string acceptedAuto = Symbol("AutoRunActive");

        var idleEntry = new List<string> { $"{run} := FALSE", $"{fault} := FALSE", $"{timeoutFault} := FALSE" };
        if (options.IncludeOverloadInterlock) idleEntry.Add($"{overloadFault} := FALSE");
        if (options.IncludeAutoManualMode) idleEntry.Add($"{acceptedAuto} := FALSE");
        if (options.EmitFaultIndicatorOutput) idleEntry.Add($"{Symbol("FaultIndicator")} := FALSE");
        var faultActions = new List<string> { $"{run} := FALSE", $"{fault} := TRUE" };
        if (options.EmitFaultIndicatorOutput) faultActions.Add($"{Symbol("FaultIndicator")} := TRUE");

        var states = new[]
        {
            new StateDefinition { Id = "Idle", Name = "Idle", EntryActions = idleEntry, DuringActions = new[] { $"{run} := FALSE" } },
            new StateDefinition { Id = "Starting", Name = "Starting", DuringActions = new[] { $"{run} := TRUE" } },
            new StateDefinition { Id = "Running", Name = "Running", DuringActions = new[] { $"{run} := TRUE" } },
            new StateDefinition { Id = "Stopping", Name = "Stopping", DuringActions = new[] { $"{run} := FALSE" } },
            new StateDefinition { Id = "Fault", Name = "Fault", EntryActions = faultActions, DuringActions = new[] { $"{run} := FALSE" }, IsFault = true }
        };

        string stopCondition = stop;
        if (options.IncludeAutoManualMode)
        {
            string automaticLost = $"(!{auto} || {manual})";
            string manualLost = options.ManualAllowed
                ? $"(!{manual} || {auto} || !{jog})"
                : "TRUE";
            stopCondition += $" || ({acceptedAuto} && {automaticLost}) || (!{acceptedAuto} && {manualLost})";
        }
        var healthyTerms = new List<string> { $"!{fault}", $"!{stop}" };
        if (options.IncludeOverloadInterlock) healthyTerms.Add($"!{overload}");
        if (options.IncludeEmergencyStopStatusInput) healthyTerms.Add($"!{estop}");
        string healthy = string.Join(" && ", healthyTerms);

        var transitions = new List<StateTransition>();
        void Add(string suffix, string from, string to, string condition, int priority,
            int? timeout = null, params string[] actions) => transitions.Add(new StateTransition
        {
            Id = $"TR-{deviceId}-{suffix}", FromStateId = from, ToStateId = to,
            Condition = condition, Priority = priority, TimeoutMs = timeout, Actions = actions
        });

        foreach (string state in new[] { "Idle", "Starting", "Running", "Stopping" })
        {
            string stateId = state.ToUpperInvariant();
            if (options.IncludeOverloadInterlock)
                Add($"{stateId}-TO-FAULT-OVERLOAD", state, "Fault", overload, 1, null, $"{overloadFault} := TRUE");
            var faultConditions = new List<string>();
            if (options.IncludeEmergencyStopStatusInput) faultConditions.Add(estop);
            // A requested stop may drop feedback in this scan; that is a normal stop, not a
            // running-feedback failure. Overload and emergency-stop still preempt every stop.
            if (state == "Running") faultConditions.Add($"(!{feedback} && !({stopCondition}))");
            if (faultConditions.Count != 0)
                Add($"{stateId}-TO-FAULT-INTERLOCK", state, "Fault", string.Join(" || ", faultConditions), 2);
        }
        Add("STARTING-TO-STOPPING", "Starting", "Stopping", stopCondition, 3);
        Add("RUNNING-TO-STOPPING", "Running", "Stopping", stopCondition, 3);
        Add("STARTING-TO-FAULT-TIMEOUT", "Starting", "Fault", $"!{feedback}", 6,
            options.StartFeedbackTimeoutMs, $"{timeoutFault} := TRUE");
        Add("STARTING-TO-RUNNING", "Starting", "Running", feedback, 5);

        if (options.IncludeAutoManualMode)
        {
            Add("IDLE-TO-STARTING-AUTO", "Idle", "Starting", $"{auto} && !{manual} && {start} && {healthy}", 10,
                null, $"{acceptedAuto} := TRUE");
            if (options.ManualAllowed)
                Add("IDLE-TO-STARTING-MANUAL", "Idle", "Starting", $"{manual} && !{auto} && {jog} && {healthy}", 11,
                    null, $"{acceptedAuto} := FALSE");
        }
        else
        {
            Add("IDLE-TO-STARTING", "Idle", "Starting", $"{start} && {healthy}", 10);
        }
        Add("STOPPING-TO-IDLE", "Stopping", "Idle", $"!{feedback}", 5);
        Add("FAULT-TO-IDLE", "Fault", "Idle", resetCondition, 10);

        return new StateMachine
        {
            Id = $"SM-{deviceId}", Name = $"{deviceName} Executable Control State Machine",
            InitialStateId = "Idle", States = states,
            Transitions = transitions.OrderBy(transition => transition.Priority)
                .ThenBy(transition => transition.Id, StringComparer.Ordinal).ToArray(),
            PowerLossPolicy = "cold_start_idle",
            // The supported mode policy is encoded above and retained as explanatory metadata.
            // No free-form policy is passed to the lowerer as if it were executable semantics.
            ManualAutoConstraint = null
        };
    }

    private static StateMachine BuildStateMachine(
        string deviceId,
        string deviceName,
        ConveyorMotorTemplateOptions options,
        string powerLossPolicy,
        string? manualAutoConstraint,
        string startButtonSymbol,
        string stopButtonSymbol,
        string runFeedbackSymbol,
        string runCommandSymbol,
        string faultLatchedSymbol,
        string startTimeoutFaultSymbol,
        string stopTimeoutFaultSymbol,
        string permissiveSymbol,
        string autoModeSymbol,
        string manualModeSymbol,
        string manualJogSymbol,
        string overloadSymbol,
        string jamSymbol,
        string estopSymbol,
        string fullResetCondition,
        IReadOnlyList<AlarmDefinition> alarms)
    {
        var faultTriggers = new List<string>();
        if (options.IncludeOverloadInterlock) faultTriggers.Add(overloadSymbol);
        if (options.IncludeJamSensor) faultTriggers.Add(jamSymbol);
        if (options.IncludeEmergencyStopStatusInput) faultTriggers.Add(estopSymbol);

        var commonFaultCondition = faultTriggers.Count > 0
            ? string.Join(" || ", faultTriggers)
            : $"!{permissiveSymbol}";

        var states = new[]
        {
            new StateDefinition
            {
                Id = "Idle",
                Name = "Idle",
                EntryActions = new[] { $"{runCommandSymbol} := FALSE", $"{faultLatchedSymbol} := FALSE" },
                DuringActions = new[] { $"{runCommandSymbol} := FALSE" },
                ExitActions = Array.Empty<string>(),
                IsFault = false
            },
            new StateDefinition
            {
                Id = "Starting",
                Name = "Starting",
                EntryActions = new[] { $"{runCommandSymbol} := TRUE", $"StartTimeoutTimer({options.StartFeedbackTimeoutMs}ms)" },
                DuringActions = new[] { $"{runCommandSymbol} := TRUE" },
                ExitActions = new[] { "ResetStartTimeoutTimer()" },
                IsFault = false
            },
            new StateDefinition
            {
                Id = "Running",
                Name = "Running",
                EntryActions = new[] { $"{runCommandSymbol} := TRUE" },
                DuringActions = new[] { $"{runCommandSymbol} := TRUE" },
                ExitActions = Array.Empty<string>(),
                IsFault = false
            },
            new StateDefinition
            {
                Id = "Stopping",
                Name = "Stopping",
                EntryActions = options.StopFeedbackTimeoutMs.HasValue
                    ? new[] { $"{runCommandSymbol} := FALSE", $"StopTimeoutTimer({options.StopFeedbackTimeoutMs.Value}ms)" }
                    : new[] { $"{runCommandSymbol} := FALSE" },
                DuringActions = new[] { $"{runCommandSymbol} := FALSE" },
                ExitActions = options.StopFeedbackTimeoutMs.HasValue
                    ? new[] { "ResetStopTimeoutTimer()" }
                    : Array.Empty<string>(),
                IsFault = false
            },
            new StateDefinition
            {
                Id = "Fault",
                Name = "Fault",
                EntryActions = new[] { $"{runCommandSymbol} := FALSE", $"{faultLatchedSymbol} := TRUE" },
                DuringActions = new[] { $"{runCommandSymbol} := FALSE", $"{faultLatchedSymbol} := TRUE" },
                ExitActions = new[] { $"{faultLatchedSymbol} := FALSE", $"{startTimeoutFaultSymbol} := FALSE" },
                IsFault = true
            }
        };

        var startCondition = options.IncludeAutoManualMode
            ? options.ManualAllowed
                ? $"(({autoModeSymbol} && !{manualModeSymbol} && {startButtonSymbol}) || ({manualModeSymbol} && !{autoModeSymbol} && {manualJogSymbol})) && {permissiveSymbol} && !{stopButtonSymbol}"
                : $"({autoModeSymbol} && !{manualModeSymbol} && {startButtonSymbol}) && {permissiveSymbol} && !{stopButtonSymbol}"
            : $"{startButtonSymbol} && {permissiveSymbol} && !{stopButtonSymbol}";

        var stopCondition = options.IncludeAutoManualMode
            ? options.ManualAllowed
                ? $"{stopButtonSymbol} || ({manualModeSymbol} && !{manualJogSymbol}) || ({autoModeSymbol} && {manualModeSymbol})"
                : $"{stopButtonSymbol} || !{autoModeSymbol} || ({autoModeSymbol} && {manualModeSymbol})"
            : stopButtonSymbol;

        var startTimeoutAlarmId = alarms.First(a => a.Id.EndsWith("-START-TIMEOUT", StringComparison.Ordinal)).Id;
        var transitions = new List<StateTransition>
        {
            new()
            {
                Id = $"TR-{deviceId}-IDLE-TO-FAULT",
                FromStateId = "Idle",
                ToStateId = "Fault",
                Condition = commonFaultCondition,
                Priority = 1,
                FailureBehavior = $"Inhibit {runCommandSymbol} and latch {faultLatchedSymbol}."
            },
            new()
            {
                Id = $"TR-{deviceId}-STARTING-TO-FAULT-INTERLOCK",
                FromStateId = "Starting",
                ToStateId = "Fault",
                Condition = commonFaultCondition,
                Priority = 1,
                FailureBehavior = $"Inhibit {runCommandSymbol} and latch {faultLatchedSymbol}."
            },
            new()
            {
                Id = $"TR-{deviceId}-RUNNING-TO-FAULT-INTERLOCK",
                FromStateId = "Running",
                ToStateId = "Fault",
                Condition = $"{commonFaultCondition} || !{runFeedbackSymbol}",
                Priority = 1,
                FailureBehavior = $"Inhibit {runCommandSymbol} and latch {faultLatchedSymbol}."
            },
            new()
            {
                Id = $"TR-{deviceId}-STOPPING-TO-FAULT-INTERLOCK",
                FromStateId = "Stopping",
                ToStateId = "Fault",
                Condition = commonFaultCondition,
                Priority = 1,
                FailureBehavior = $"Inhibit {runCommandSymbol} and latch {faultLatchedSymbol}."
            },
            new()
            {
                Id = $"TR-{deviceId}-STARTING-TO-FAULT-TIMEOUT",
                FromStateId = "Starting",
                ToStateId = "Fault",
                Condition = $"!{runFeedbackSymbol}",
                Priority = 2,
                TimeoutMs = options.StartFeedbackTimeoutMs,
                FailureBehavior = $"Latch {startTimeoutFaultSymbol}, raise {startTimeoutAlarmId}, inhibit {runCommandSymbol}."
            },
            new()
            {
                Id = $"TR-{deviceId}-STARTING-TO-RUNNING",
                FromStateId = "Starting",
                ToStateId = "Running",
                Condition = $"{runFeedbackSymbol} && {permissiveSymbol}",
                Priority = 3
            },
            new()
            {
                Id = $"TR-{deviceId}-STARTING-TO-STOPPING",
                FromStateId = "Starting",
                ToStateId = "Stopping",
                Condition = stopCondition,
                Priority = 4
            },
            new()
            {
                Id = $"TR-{deviceId}-IDLE-TO-STARTING",
                FromStateId = "Idle",
                ToStateId = "Starting",
                Condition = startCondition,
                Priority = 5
            },
            new()
            {
                Id = $"TR-{deviceId}-RUNNING-TO-STOPPING",
                FromStateId = "Running",
                ToStateId = "Stopping",
                Condition = stopCondition,
                Priority = 5
            },
            new()
            {
                Id = $"TR-{deviceId}-STOPPING-TO-IDLE",
                FromStateId = "Stopping",
                ToStateId = "Idle",
                Condition = $"!{runFeedbackSymbol}",
                Priority = 6
            },
            new()
            {
                Id = $"TR-{deviceId}-FAULT-TO-IDLE",
                FromStateId = "Fault",
                ToStateId = "Idle",
                Condition = fullResetCondition,
                Priority = 7
            }
        };

        if (options.StopFeedbackTimeoutMs.HasValue)
        {
            var stopTimeoutAlarmId = alarms.First(a => a.Id.EndsWith("-STOP-TIMEOUT", StringComparison.Ordinal)).Id;
            transitions.Add(new StateTransition
            {
                Id = $"TR-{deviceId}-STOPPING-TO-FAULT-TIMEOUT",
                FromStateId = "Stopping",
                ToStateId = "Fault",
                Condition = runFeedbackSymbol,
                Priority = 2,
                TimeoutMs = options.StopFeedbackTimeoutMs.Value,
                FailureBehavior = $"Latch {stopTimeoutFaultSymbol}, raise {stopTimeoutAlarmId}, keep {runCommandSymbol} FALSE."
            });
        }

        var sortedTransitions = transitions
            .OrderBy(t => t.Priority)
            .ThenBy(t => t.Id, StringComparer.OrdinalIgnoreCase)
            .ThenBy(t => t.Id, StringComparer.Ordinal)
            .ToArray();

        return new StateMachine
        {
            Id = $"SM-{deviceId}",
            Name = $"{deviceName} Control State Machine",
            InitialStateId = "Idle",
            States = states,
            Transitions = sortedTransitions,
            PowerLossPolicy = powerLossPolicy,
            ManualAutoConstraint = manualAutoConstraint
        };
    }

    private static IReadOnlyList<PlanningTraceLink> BuildTraceLinks(
        EngineeringDevice device,
        StateMachine stateMachine,
        IReadOnlyList<EngineeringVariable> variables,
        IReadOnlyList<InterlockDefinition> interlocks,
        IReadOnlyList<AlarmDefinition> alarms,
        ResolvedTraceContext traceContext)
    {
        var links = new List<PlanningTraceLink>();

        var deviceReqIds = CombineTraceIds(
            variables.SelectMany(v => v.SourceRequirementIds),
            interlocks.SelectMany(i => i.SourceRequirementIds),
            alarms.SelectMany(a => a.SourceRequirementIds));
        if (deviceReqIds.Count > 0)
        {
            links.Add(new("Device", device.Id, deviceReqIds, $"plan:device:{device.Id}"));
            links.Add(new("StateMachine", stateMachine.Id, deviceReqIds, $"plan:stateMachine:{stateMachine.Id}"));
        }

        foreach (var variable in variables)
        {
            if (variable.SourceRequirementIds.Count > 0)
            {
                links.Add(new("Variable", variable.Symbol, variable.SourceRequirementIds, $"plan:variable:{variable.Symbol}"));
            }
        }

        foreach (var interlock in interlocks)
        {
            if (interlock.SourceRequirementIds.Count > 0)
            {
                links.Add(new("Interlock", interlock.Id, interlock.SourceRequirementIds, $"plan:interlock:{interlock.Id}"));
            }
        }

        foreach (var alarm in alarms)
        {
            if (alarm.SourceRequirementIds.Count > 0)
            {
                links.Add(new("Alarm", alarm.Id, alarm.SourceRequirementIds, $"plan:alarm:{alarm.Id}"));
            }
        }

        if (traceContext.AllReferencedIds.Count == 0 && links.Count == 0)
        {
            return Array.Empty<PlanningTraceLink>();
        }

        return links
            .OrderBy(l => l.EntityKind, StringComparer.Ordinal)
            .ThenBy(l => l.EntityId, StringComparer.OrdinalIgnoreCase)
            .ThenBy(l => l.EntityId, StringComparer.Ordinal)
            .ToArray();
    }

    private static string BuildResetClearCondition(
        ConveyorMotorTemplateOptions options,
        string overloadSymbol,
        string jamSymbol,
        string estopSymbol)
    {
        var healthyTerms = new List<string>();
        if (options.IncludeOverloadInterlock) healthyTerms.Add($"!{overloadSymbol}");
        if (options.IncludeJamSensor) healthyTerms.Add($"!{jamSymbol}");
        if (options.IncludeEmergencyStopStatusInput) healthyTerms.Add($"!{estopSymbol}");
        return healthyTerms.Count == 0 ? "TRUE" : string.Join(" && ", healthyTerms);
    }

    private static ResolvedTraceContext ResolveRequirementTraces(
        ConveyorMotorTraceMap? map,
        IReadOnlyList<EngineeringRequirement>? requirements,
        ICollection<EngineeringDiagnostic> diagnostics)
    {
        var validRequirements = (requirements ?? Array.Empty<EngineeringRequirement>())
            .Where(r => r is not null && !string.IsNullOrWhiteSpace(r.Id))
            .ToArray();
        var knownIds = requirements is null
            ? null
            : validRequirements.Select(r => r.Id.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var defaultIds = PlanningHelpers.NormalizeSortedStrings(map?.DefaultRequirementIds);

        IReadOnlyList<string> FromCategory(params RequirementCategory[] categories)
        {
            var matched = validRequirements
                .Where(r => categories.Contains(r.Category))
                .Select(r => r.Id.Trim())
                .ToArray();
            if (matched.Length > 0)
            {
                return PlanningHelpers.NormalizeSortedStrings(matched);
            }

            if (defaultIds.Count > 0)
            {
                return defaultIds;
            }

            return PlanningHelpers.NormalizeSortedStrings(validRequirements.Select(r => r.Id));
        }

        IReadOnlyList<string> Resolve(IReadOnlyList<string>? explicitIds, params RequirementCategory[] fallbackCategories)
        {
            var normalizedExplicit = PlanningHelpers.NormalizeSortedStrings(explicitIds);
            if (normalizedExplicit.Count > 0) return normalizedExplicit;
            if (defaultIds.Count > 0) return defaultIds;
            return FromCategory(fallbackCategories);
        }

        var startStop = Resolve(map?.StartStopRequirementIds, RequirementCategory.Sequence, RequirementCategory.Auto);
        var timeout = Resolve(map?.TimeoutRequirementIds, RequirementCategory.Timing, RequirementCategory.Alarm, RequirementCategory.Sequence);
        var interlock = Resolve(map?.InterlockRequirementIds, RequirementCategory.Interlock, RequirementCategory.Alarm, RequirementCategory.Sequence);
        var faultReset = Resolve(map?.FaultResetRequirementIds, RequirementCategory.Alarm, RequirementCategory.Sequence);
        var manualAuto = Resolve(map?.ManualAutoRequirementIds, RequirementCategory.Manual, RequirementCategory.Auto, RequirementCategory.Sequence);
        var estop = Resolve(map?.EmergencyStopRequirementIds, RequirementCategory.SafetyRelated, RequirementCategory.Interlock);

        var allReferenced = CombineTraceIds(startStop, timeout, interlock, faultReset, manualAuto, estop);

        if (knownIds is not null)
        {
            foreach (var referenced in allReferenced)
            {
                if (!knownIds.Contains(referenced))
                {
                    diagnostics.Add(new(
                        "PLAN_UNKNOWN_REQUIREMENT",
                        $"Template trace configuration references unknown requirement '{referenced}'.",
                        "options.requirementTraces",
                        DiagnosticSeverity.Error));
                }
            }
        }

        if (allReferenced.Count == 0)
        {
            diagnostics.Add(new(
                "PLAN_MISSING_REQUIREMENT_TRACE",
                "No requirement IDs were provided; generated template objects have no requirement trace links.",
                "requirements",
                DiagnosticSeverity.Warning));
        }

        var hasSafetyRequirement = validRequirements.Any(r => r.Category == RequirementCategory.SafetyRelated);

        return new ResolvedTraceContext(
            KnownRequirementIds: knownIds,
            StartStopIds: startStop,
            TimeoutIds: timeout,
            InterlockIds: interlock,
            FaultResetIds: faultReset,
            ManualAutoIds: manualAuto,
            EmergencyStopIds: estop,
            AllReferencedIds: allReferenced,
            HasSafetyRequirement: hasSafetyRequirement);
    }

    private static ConveyorMotorTemplateResult InvalidResult(IEnumerable<EngineeringDiagnostic> diagnostics) =>
        new(
            Device: null,
            StateMachine: null,
            Variables: Array.Empty<EngineeringVariable>(),
            IoSuggestions: Array.Empty<IoSuggestionItem>(),
            Interlocks: Array.Empty<InterlockDefinition>(),
            Alarms: Array.Empty<AlarmDefinition>(),
            Metadata: null,
            TraceLinks: Array.Empty<PlanningTraceLink>(),
            UnassignedIoSymbols: Array.Empty<string>(),
            ClarificationQuestions: Array.Empty<string>(),
            Diagnostics: PlanningHelpers.SortDiagnostics(diagnostics));

    private static string PrefixSymbol(string? prefix, string baseName) =>
        prefix is null ? baseName : $"{prefix}_{baseName}";

    private static IReadOnlyList<string> CombineTraceIds(params IEnumerable<string>[] lists) =>
        PlanningHelpers.NormalizeSortedStrings(lists.SelectMany(x => x));

    private static JsonElement BoolElement(bool value)
    {
        using var doc = JsonDocument.Parse(value ? "true" : "false");
        return doc.RootElement.Clone();
    }

    private static JsonElement IntElement(int value)
    {
        using var doc = JsonDocument.Parse(value.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return doc.RootElement.Clone();
    }

    private sealed record ResolvedTraceContext(
        IReadOnlySet<string>? KnownRequirementIds,
        IReadOnlyList<string> StartStopIds,
        IReadOnlyList<string> TimeoutIds,
        IReadOnlyList<string> InterlockIds,
        IReadOnlyList<string> FaultResetIds,
        IReadOnlyList<string> ManualAutoIds,
        IReadOnlyList<string> EmergencyStopIds,
        IReadOnlyList<string> AllReferencedIds,
        bool HasSafetyRequirement);
}
