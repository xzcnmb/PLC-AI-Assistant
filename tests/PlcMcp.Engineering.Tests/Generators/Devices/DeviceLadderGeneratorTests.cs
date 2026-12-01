using System.Text.Json;
using PlcMcp.Engineering.Generators.Devices;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Models;
using PlcMcp.Engineering.Projects;

namespace PlcMcp.Engineering.Tests.Generators.Devices;

/// <summary>
/// Contract tests of <see cref="DeviceLadderGenerator"/>: one case per archetype (structure, interlock contacts,
/// network validity) plus the <c>GEN-DEV-xxx</c> diagnostic behaviour for missing / mis-typed variables.
/// </summary>
public class DeviceLadderGeneratorTests
{
    // ---- Fixtures ---------------------------------------------------------------------------

    private static VariableDefinition Var(string name, VariableKind kind, string dataType = "BOOL")
        => new() { Name = name, Kind = kind, DataType = dataType };

    private static VariableDefinition In(string name) => Var(name, VariableKind.Input);

    private static VariableDefinition Out(string name) => Var(name, VariableKind.Output);

    private static VariableDefinition Internal(string name, string dataType = "BOOL") => Var(name, VariableKind.Internal, dataType);

    private static VariableDefinition Instance(string name, string dataType = "TON") => Var(name, VariableKind.Instance, dataType);

    private static VariableDefinition Constant(string name, string dataType = "REAL") => Var(name, VariableKind.Constant, dataType);

    private static EngineeringProject Project(params VariableDefinition[] variables)
        => new() { ProjectId = "PRJ-W08", Title = "Device generator tests", Variables = variables };

    private static DeviceLadderRequest Request(DeviceArchetype archetype, string deviceId, Dictionary<string, string> variables)
        => new() { DeviceId = deviceId, Archetype = archetype, Variables = variables };

    private static string Describe(LadderGenerationResult result)
        => result.Diagnostics.Count == 0
            ? "(no diagnostics)"
            : string.Join(" | ", result.Diagnostics.Select(d => $"{d.Code} {d.Severity}: {d.Message}"));

    /// <summary>Json of the program, used to prove deterministic output.</summary>
    private static string Json(LadderProgram program) => JsonSerializer.Serialize(program, LadderIrSchema.JsonOptions);

    private static LadderNetwork NetworkBySuffix(LadderGenerationResult result, string suffix)
        => Assert.Single(result.Program.Networks, n => n.Id.EndsWith("." + suffix, StringComparison.Ordinal));

    /// <summary>Reduced boolean condition that feeds the terminal driving <paramref name="variable"/>.</summary>
    private static string ConditionText(LadderNetwork network, string variable)
    {
        var terminal = Assert.Single(network.Elements, e => e.Variable == variable && LadderIrSchema.IsTerminal(e));
        var reduction = LadderConditionGraph.Reduce(network, terminal);
        Assert.Empty(reduction.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error));
        return LadderConditionText.ToText(reduction.Condition);
    }

    private static bool HasNcContact(LadderNetwork network, string variable)
        => network.Elements.OfType<NormallyClosedContact>().Any(c => c.Variable == variable);

    private static bool HasNoContact(LadderNetwork network, string variable)
        => network.Elements.OfType<NormallyOpenContact>().Any(c => c.Variable == variable);

    // ---- 1. Reversing motor ------------------------------------------------------------------

    [Fact]
    public void ForwardReverseMotor_GeneratesCrossInterlockedRungs()
    {
        var project = Project(In("SB_FWD"), In("SB_REV"), In("SB_STOP"), In("OL_M1"), Out("KM_FWD"), Out("KM_REV"));
        var result = DeviceLadderGenerator.Generate(Request(DeviceArchetype.ForwardReverseMotor, "M1", new()
        {
            [DeviceRole.StartForward] = "SB_FWD",
            [DeviceRole.StartReverse] = "SB_REV",
            [DeviceRole.Stop] = "SB_STOP",
            [DeviceRole.Overload] = "OL_M1",
            [DeviceRole.ForwardContactor] = "KM_FWD",
            [DeviceRole.ReverseContactor] = "KM_REV"
        }), project);

        Assert.False(result.HasErrors, Describe(result));
        Assert.Empty(LadderNetworkStructureCheck.Validate(result.Program));
        Assert.Equal(2, result.Program.Networks.Count);

        var forward = NetworkBySuffix(result, "FWD_RUN");
        var reverse = NetworkBySuffix(result, "REV_RUN");

        // Each direction has its own start button and its own seal-in contact in parallel.
        Assert.True(HasNoContact(forward, "SB_FWD"));
        Assert.True(HasNoContact(forward, "KM_FWD"));
        Assert.True(HasNoContact(reverse, "SB_REV"));
        Assert.True(HasNoContact(reverse, "KM_REV"));

        // Stop + overload in series in both rungs, and the opposite contactor as NC cross interlock.
        Assert.True(HasNcContact(forward, "SB_STOP"));
        Assert.True(HasNcContact(forward, "OL_M1"));
        Assert.True(HasNcContact(forward, "KM_REV"));
        Assert.True(HasNcContact(reverse, "KM_FWD"));

        var forwardCondition = ConditionText(forward, "KM_FWD");
        Assert.Contains("SB_FWD", forwardCondition);
        Assert.Contains("OR", forwardCondition); // start ∥ seal-in
        Assert.Contains("NOT SB_STOP", forwardCondition);
        Assert.Contains("NOT OL_M1", forwardCondition);
        Assert.Contains("NOT KM_REV", forwardCondition);

        var reverseCondition = ConditionText(reverse, "KM_REV");
        Assert.Contains("NOT KM_FWD", reverseCondition);
        Assert.Contains("NOT SB_STOP", reverseCondition);
    }

    [Fact]
    public void ForwardReverseMotor_OptionalFaultLampAddsAlarmRung()
    {
        var project = Project(In("SB_FWD"), In("SB_REV"), In("SB_STOP"), In("OL_M1"), Out("KM_FWD"), Out("KM_REV"), Out("HL_OL"));
        var variables = new Dictionary<string, string>
        {
            [DeviceRole.StartForward] = "SB_FWD",
            [DeviceRole.StartReverse] = "SB_REV",
            [DeviceRole.Stop] = "SB_STOP",
            [DeviceRole.Overload] = "OL_M1",
            [DeviceRole.ForwardContactor] = "KM_FWD",
            [DeviceRole.ReverseContactor] = "KM_REV",
            [DeviceRole.FaultLamp] = "HL_OL"
        };

        var result = DeviceLadderGenerator.Generate(Request(DeviceArchetype.ForwardReverseMotor, "M1", variables), project);

        Assert.False(result.HasErrors, Describe(result));
        Assert.Equal(3, result.Program.Networks.Count);
        var lamp = NetworkBySuffix(result, "OVERLOAD_LAMP");
        Assert.Single(lamp.Elements.OfType<OutputCoil>(), c => c.Variable == "HL_OL");
        Assert.Empty(LadderNetworkStructureCheck.Validate(result.Program));
    }

    // ---- 2. Star-delta starter ---------------------------------------------------------------

    [Fact]
    public void StarDeltaStarter_GeneratesTimedTransitionWithStarDeltaInterlock()
    {
        var project = Project(
            In("SB_START"), In("SB_STOP"), In("OL_M2"),
            Out("KM_MAIN"), Out("KM_STAR"), Out("KM_DELTA"), Instance("T_STAR"));
        var request = Request(DeviceArchetype.StarDeltaStarter, "M2", new()
        {
            [DeviceRole.Start] = "SB_START",
            [DeviceRole.Stop] = "SB_STOP",
            [DeviceRole.Overload] = "OL_M2",
            [DeviceRole.MainContactor] = "KM_MAIN",
            [DeviceRole.StarContactor] = "KM_STAR",
            [DeviceRole.DeltaContactor] = "KM_DELTA",
            [DeviceRole.StarDeltaTimer] = "T_STAR"
        }) with
        {
            Presets = new Dictionary<string, string> { [DeviceRole.StarDeltaTransition] = "T#5s" }
        };

        var result = DeviceLadderGenerator.Generate(request, project);

        Assert.False(result.HasErrors, Describe(result));
        Assert.Empty(LadderNetworkStructureCheck.Validate(result.Program));
        Assert.Equal(4, result.Program.Networks.Count);

        // Main contactor: start ∥ seal-in, stop and overload in series.
        var main = NetworkBySuffix(result, "MAIN");
        var mainCondition = ConditionText(main, "KM_MAIN");
        Assert.Contains("SB_START", mainCondition);
        Assert.Contains("NOT SB_STOP", mainCondition);
        Assert.Contains("NOT OL_M2", mainCondition);

        // Transition timer: TON instance driven by the main contactor, preset from the request.
        var timerNetwork = NetworkBySuffix(result, "TRANSITION_TIMER");
        var timer = Assert.Single(timerNetwork.Elements.OfType<TimerOn>());
        Assert.Equal("T_STAR", timer.Instance);
        Assert.Equal("T#5s", timer.Preset);
        Assert.True(timerNetwork.Connections.Any(c => c.ToElementId == timer.Id));

        // Star: driven while the main contactor is on and the timer has NOT elapsed, delta interlocked out.
        var star = NetworkBySuffix(result, "STAR_RUN");
        Assert.True(HasNcContact(star, "T_STAR.Q"));
        Assert.True(HasNcContact(star, "KM_DELTA"));
        var starCondition = ConditionText(star, "KM_STAR");
        Assert.Contains("NOT T_STAR.Q", starCondition);
        Assert.Contains("NOT KM_DELTA", starCondition);

        // Delta: only after the timer elapsed, star interlocked out — star and delta can never be on together.
        var delta = NetworkBySuffix(result, "DELTA_RUN");
        Assert.True(HasNoContact(delta, "T_STAR.Q"));
        Assert.True(HasNcContact(delta, "KM_STAR"));
        var deltaCondition = ConditionText(delta, "KM_DELTA");
        Assert.Contains("T_STAR.Q", deltaCondition);
        Assert.Contains("NOT KM_STAR", deltaCondition);
    }

    [Fact]
    public void StarDeltaStarter_UsesDefaultTransitionPresetWhenNoneSupplied()
    {
        var (project, request) = FullCase(DeviceArchetype.StarDeltaStarter);
        var result = DeviceLadderGenerator.Generate(request, project);

        Assert.False(result.HasErrors, Describe(result));
        var timer = Assert.Single(NetworkBySuffix(result, "TRANSITION_TIMER").Elements.OfType<TimerOn>());
        Assert.Equal(DeviceArchetypeCatalog.DefaultStarDeltaTransition, timer.Preset);
    }

    [Fact]
    public void StarDeltaStarter_RejectsMalformedTransitionPreset()
    {
        var (project, request) = FullCase(DeviceArchetype.StarDeltaStarter);
        var result = DeviceLadderGenerator.Generate(request with
        {
            Presets = new Dictionary<string, string> { [DeviceRole.StarDeltaTransition] = "3s" }
        }, project);

        Assert.True(result.HasErrors);
        Assert.Contains(result.Diagnostics, d => d.Code == DeviceDiagnosticCodes.InvalidPreset);
        Assert.Empty(result.Program.Networks);
    }

    // ---- 3. Dual-coil valve ------------------------------------------------------------------

    [Fact]
    public void DualCoilValve_GeneratesMutuallyExclusiveCommandsAndLimitStops()
    {
        var project = Project(
            In("SB_OPEN"), In("SB_CLOSE"), In("SQ_OPENED"), In("SQ_CLOSED"), Out("YV_OPEN"), Out("YV_CLOSE"));
        var result = DeviceLadderGenerator.Generate(Request(DeviceArchetype.DualCoilValve, "XV1", new()
        {
            [DeviceRole.OpenCommand] = "SB_OPEN",
            [DeviceRole.CloseCommand] = "SB_CLOSE",
            [DeviceRole.OpenedLimit] = "SQ_OPENED",
            [DeviceRole.ClosedLimit] = "SQ_CLOSED",
            [DeviceRole.OpenCoil] = "YV_OPEN",
            [DeviceRole.CloseCoil] = "YV_CLOSE"
        }), project);

        Assert.False(result.HasErrors, Describe(result));
        Assert.Empty(LadderNetworkStructureCheck.Validate(result.Program));
        Assert.Equal(2, result.Program.Networks.Count);

        var open = NetworkBySuffix(result, "OPEN");
        Assert.True(HasNcContact(open, "YV_CLOSE"));   // mutual exclusion
        Assert.True(HasNcContact(open, "SQ_OPENED"));  // end-of-stroke stop
        var openCondition = ConditionText(open, "YV_OPEN");
        Assert.Contains("SB_OPEN", openCondition);
        Assert.Contains("NOT YV_CLOSE", openCondition);
        Assert.Contains("NOT SQ_OPENED", openCondition);

        var close = NetworkBySuffix(result, "CLOSE");
        Assert.True(HasNcContact(close, "YV_OPEN"));
        Assert.True(HasNcContact(close, "SQ_CLOSED"));
        var closeCondition = ConditionText(close, "YV_CLOSE");
        Assert.Contains("SB_CLOSE", closeCondition);
        Assert.Contains("NOT YV_OPEN", closeCondition);
        Assert.Contains("NOT SQ_CLOSED", closeCondition);
    }

    [Fact]
    public void DualCoilValve_OptionalLimitFaultLampAddsDiagnosticRung()
    {
        var project = Project(
            In("SB_OPEN"), In("SB_CLOSE"), In("SQ_OPENED"), In("SQ_CLOSED"),
            Out("YV_OPEN"), Out("YV_CLOSE"), Out("HL_LIMIT"));
        var result = DeviceLadderGenerator.Generate(Request(DeviceArchetype.DualCoilValve, "XV1", new()
        {
            [DeviceRole.OpenCommand] = "SB_OPEN",
            [DeviceRole.CloseCommand] = "SB_CLOSE",
            [DeviceRole.OpenedLimit] = "SQ_OPENED",
            [DeviceRole.ClosedLimit] = "SQ_CLOSED",
            [DeviceRole.OpenCoil] = "YV_OPEN",
            [DeviceRole.CloseCoil] = "YV_CLOSE",
            [DeviceRole.LimitFaultLamp] = "HL_LIMIT"
        }), project);

        Assert.False(result.HasErrors, Describe(result));
        Assert.Equal(3, result.Program.Networks.Count);
        var fault = NetworkBySuffix(result, "LIMIT_FAULT");
        Assert.True(HasNoContact(fault, "SQ_OPENED"));
        Assert.True(HasNoContact(fault, "SQ_CLOSED"));
        Assert.Single(fault.Elements.OfType<OutputCoil>(), c => c.Variable == "HL_LIMIT");
        Assert.Empty(LadderNetworkStructureCheck.Validate(result.Program));
    }

    // ---- 4. Heater over-temperature ----------------------------------------------------------

    [Fact]
    public void HeaterOverTemperature_GeneratesLatchingCutOutAndAnalogBackup()
    {
        var project = Project(
            In("SW_HEAT"), In("SB_STOP"), In("TS_OVER_TEMP"), In("SB_RESET"),
            Out("KM_HEAT"), Internal("M_TRIP"), Internal("AI_TEMP", "REAL"), Constant("SP_TEMP"), Out("HL_HEAT"));
        var result = DeviceLadderGenerator.Generate(Request(DeviceArchetype.HeaterOverTemperature, "E1", new()
        {
            [DeviceRole.EnableSwitch] = "SW_HEAT",
            [DeviceRole.Stop] = "SB_STOP",
            [DeviceRole.OverTemperature] = "TS_OVER_TEMP",
            [DeviceRole.ResetButton] = "SB_RESET",
            [DeviceRole.OverTemperatureLatch] = "M_TRIP",
            [DeviceRole.HeaterContactor] = "KM_HEAT",
            [DeviceRole.Temperature] = "AI_TEMP",
            [DeviceRole.TemperatureSetpoint] = "SP_TEMP",
            [DeviceRole.RunningLamp] = "HL_HEAT"
        }), project);

        Assert.False(result.HasErrors, Describe(result));
        Assert.Empty(LadderNetworkStructureCheck.Validate(result.Program));
        Assert.Equal(5, result.Program.Networks.Count);

        // Heating rung: enable ∥ seal-in, then stop, thermostat trip and the latched trip in series.
        var heat = NetworkBySuffix(result, "HEAT");
        Assert.True(HasNoContact(heat, "SW_HEAT"));
        Assert.True(HasNoContact(heat, "KM_HEAT"));
        Assert.True(HasNcContact(heat, "TS_OVER_TEMP"));
        Assert.True(HasNcContact(heat, "M_TRIP"));
        var heatCondition = ConditionText(heat, "KM_HEAT");
        Assert.Contains("SW_HEAT", heatCondition);
        Assert.Contains("OR", heatCondition);
        Assert.Contains("NOT TS_OVER_TEMP", heatCondition);
        Assert.Contains("NOT M_TRIP", heatCondition);

        // Trip latch is set by the thermostat and cleared only by the reset button.
        Assert.Single(NetworkBySuffix(result, "TRIP_LATCH").Elements.OfType<SetCoil>(), c => c.Variable == "M_TRIP");
        Assert.Single(NetworkBySuffix(result, "RESET").Elements.OfType<ResetCoil>(), c => c.Variable == "M_TRIP");

        // Analog back-up: Compare GT drives the same latch.
        var analog = NetworkBySuffix(result, "TRIP_ANALOG");
        var compare = Assert.Single(analog.Elements.OfType<Compare>());
        Assert.Equal("GT", compare.Operator);
        Assert.Equal("AI_TEMP", compare.OperandA);
        Assert.Equal("SP_TEMP", compare.OperandB);
        Assert.Contains("AI_TEMP GT SP_TEMP", ConditionText(analog, "M_TRIP"));

        Assert.Single(NetworkBySuffix(result, "RUN_LAMP").Elements.OfType<OutputCoil>(), c => c.Variable == "HL_HEAT");
    }

    [Fact]
    public void HeaterOverTemperature_WithoutAnalogRolesHasNoCompareNetwork()
    {
        var (project, request) = FullCase(DeviceArchetype.HeaterOverTemperature, includeAnalog: false);
        var result = DeviceLadderGenerator.Generate(request, project);

        Assert.False(result.HasErrors, Describe(result));
        Assert.Equal(3, result.Program.Networks.Count); // heat, trip latch, reset
        Assert.DoesNotContain(result.Program.Networks, n => n.Elements.OfType<Compare>().Any());
    }

    // ---- Whole-catalogue validity ------------------------------------------------------------

    public static TheoryData<DeviceArchetype> Archetypes => new()
    {
        DeviceArchetype.ForwardReverseMotor,
        DeviceArchetype.StarDeltaStarter,
        DeviceArchetype.DualCoilValve,
        DeviceArchetype.HeaterOverTemperature
    };

    [Theory]
    [MemberData(nameof(Archetypes))]
    public void EveryArchetype_GeneratesStructurallyValidNetworks(DeviceArchetype archetype)
    {
        var (project, request) = FullCase(archetype);
        var result = DeviceLadderGenerator.Generate(request, project);

        Assert.False(result.HasErrors, Describe(result));
        Assert.NotEmpty(result.Program.Networks);
        Assert.Empty(LadderNetworkStructureCheck.Validate(result.Program));
        Assert.All(result.Program.Networks, network =>
        {
            Assert.Contains(network.Elements, e => e is PowerRailLeft);
            Assert.Contains(network.Elements, e => e is PowerRailRight);
            Assert.All(network.Connections, c =>
            {
                Assert.Equal(LadderElement.OutPort, c.FromPort);
                Assert.Equal(LadderElement.InPort, c.ToPort);
            });
        });
        // Every referenced tag is reported back so the caller can add it to the variable table.
        Assert.All(result.Variables, v => Assert.Contains(project.Variables, p => p.Name == v.Name));
    }

    [Theory]
    [MemberData(nameof(Archetypes))]
    public void EveryArchetype_IsDeterministic(DeviceArchetype archetype)
    {
        var (project, request) = FullCase(archetype);

        var first = DeviceLadderGenerator.Generate(request, project);
        var second = DeviceLadderGenerator.Generate(request, project);

        Assert.False(first.HasErrors, Describe(first));
        Assert.Equal(Json(first.Program), Json(second.Program));
        Assert.Equal(
            first.Program.Networks.Select(n => n.Id),
            second.Program.Networks.Select(n => n.Id));
        Assert.Equal(
            first.Variables.Select(v => v.Name),
            second.Variables.Select(v => v.Name));
    }

    [Theory]
    [MemberData(nameof(Archetypes))]
    public void EveryArchetype_WorksWithoutProjectBySynthesisingTagDefinitions(DeviceArchetype archetype)
    {
        var (project, request) = FullCase(archetype);

        var withProject = DeviceLadderGenerator.Generate(request, project);
        var withoutProject = DeviceLadderGenerator.Generate(request);

        Assert.False(withoutProject.HasErrors, Describe(withoutProject));
        Assert.Equal(Json(withProject.Program), Json(withoutProject.Program));
        Assert.Equal(withProject.Variables.Select(v => v.Name), withoutProject.Variables.Select(v => v.Name));
        Assert.All(withoutProject.Variables, v => Assert.False(string.IsNullOrWhiteSpace(v.DataType)));
    }

    // ---- Diagnostics: GEN-DEV-001 .. GEN-DEV-007 --------------------------------------------

    [Fact]
    public void MissingRequiredVariable_ProducesGenDev001AndEmitsNothing()
    {
        var project = Project(In("SB_FWD"), In("SB_REV"), In("OL_M1"), Out("KM_FWD"), Out("KM_REV"));
        var result = DeviceLadderGenerator.Generate(Request(DeviceArchetype.ForwardReverseMotor, "M1", new()
        {
            [DeviceRole.StartForward] = "SB_FWD",
            [DeviceRole.StartReverse] = "SB_REV",
            [DeviceRole.Stop] = "SB_STOP",
            [DeviceRole.Overload] = "OL_M1",
            [DeviceRole.ForwardContactor] = "KM_FWD",
            [DeviceRole.ReverseContactor] = "KM_REV"
            // Stop is missing on purpose
        }), project);

        Assert.True(result.HasErrors);
        var diagnostic = Assert.Single(result.Diagnostics, d => d.Code == DeviceDiagnosticCodes.MissingVariable);
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Contains(DeviceRole.Stop, diagnostic.Message);
        Assert.Empty(result.Program.Networks);
        Assert.Empty(result.Variables);
    }

    [Fact]
    public void VariableDeclaredButMissingInProject_ProducesGenDev001()
    {
        var project = Project(In("SB_FWD"), In("SB_REV"), In("SB_STOP"), Out("KM_FWD"), Out("KM_REV"));
        var result = DeviceLadderGenerator.Generate(Request(DeviceArchetype.ForwardReverseMotor, "M1", new()
        {
            [DeviceRole.StartForward] = "SB_FWD",
            [DeviceRole.StartReverse] = "SB_REV",
            [DeviceRole.Stop] = "SB_STOP",
            [DeviceRole.Overload] = "OL_NOT_DECLARED",
            [DeviceRole.ForwardContactor] = "KM_FWD",
            [DeviceRole.ReverseContactor] = "KM_REV"
        }), project);

        Assert.True(result.HasErrors);
        var diagnostic = Assert.Single(result.Diagnostics, d => d.Code == DeviceDiagnosticCodes.MissingVariable);
        Assert.Contains("OL_NOT_DECLARED", diagnostic.Message);
        Assert.Empty(result.Program.Networks);
    }

    [Fact]
    public void VariableKindMismatch_ProducesGenDev002()
    {
        // Stop is wired as an output tag: the stop contact would read a coil, which is never allowed.
        var project = Project(In("SB_FWD"), In("SB_REV"), Out("SB_STOP"), In("OL_M1"), Out("KM_FWD"), Out("KM_REV"));
        var result = DeviceLadderGenerator.Generate(Request(DeviceArchetype.ForwardReverseMotor, "M1", new()
        {
            [DeviceRole.StartForward] = "SB_FWD",
            [DeviceRole.StartReverse] = "SB_REV",
            [DeviceRole.Stop] = "SB_STOP",
            [DeviceRole.Overload] = "OL_M1",
            [DeviceRole.ForwardContactor] = "KM_FWD",
            [DeviceRole.ReverseContactor] = "KM_REV"
        }), project);

        Assert.True(result.HasErrors);
        var diagnostic = Assert.Single(result.Diagnostics, d => d.Code == DeviceDiagnosticCodes.VariableKindMismatch);
        Assert.Contains(DeviceRole.Stop, diagnostic.Message);
        Assert.Contains("Output", diagnostic.Message);
        Assert.Empty(result.Program.Networks);
    }

    [Fact]
    public void TimerKindMismatch_ProducesGenDev002()
    {
        var project = Project(
            In("SB_START"), In("SB_STOP"), In("OL_M2"),
            Out("KM_MAIN"), Out("KM_STAR"), Out("KM_DELTA"), Internal("T_STAR", "TON"));
        var (_, request) = FullCase(DeviceArchetype.StarDeltaStarter);

        var result = DeviceLadderGenerator.Generate(request, project);

        Assert.True(result.HasErrors);
        Assert.Contains(result.Diagnostics, d => d.Code == DeviceDiagnosticCodes.VariableKindMismatch && d.Message.Contains(DeviceRole.StarDeltaTimer));
        Assert.Empty(result.Program.Networks);
    }

    [Fact]
    public void VariableDataTypeMismatch_ProducesGenDev003()
    {
        var project = Project(
            In("SB_OPEN"), In("SB_CLOSE"), Var("SQ_OPENED", VariableKind.Input, "INT"), In("SQ_CLOSED"), Out("YV_OPEN"), Out("YV_CLOSE"));
        var result = DeviceLadderGenerator.Generate(Request(DeviceArchetype.DualCoilValve, "XV1", new()
        {
            [DeviceRole.OpenCommand] = "SB_OPEN",
            [DeviceRole.CloseCommand] = "SB_CLOSE",
            [DeviceRole.OpenedLimit] = "SQ_OPENED",
            [DeviceRole.ClosedLimit] = "SQ_CLOSED",
            [DeviceRole.OpenCoil] = "YV_OPEN",
            [DeviceRole.CloseCoil] = "YV_CLOSE"
        }), project);

        Assert.True(result.HasErrors);
        Assert.Contains(result.Diagnostics, d => d.Code == DeviceDiagnosticCodes.VariableDataTypeMismatch && d.Message.Contains("SQ_OPENED"));
        Assert.Empty(result.Program.Networks);
    }

    [Fact]
    public void UnpairedTemperatureRoles_ProduceGenDev001()
    {
        var (project, request) = FullCase(DeviceArchetype.HeaterOverTemperature, includeAnalog: false);
        var partial = request with
        {
            Variables = new Dictionary<string, string>(request.Variables) { [DeviceRole.Temperature] = "AI_TEMP" }
        };

        var result = DeviceLadderGenerator.Generate(partial, project);

        Assert.True(result.HasErrors);
        Assert.Contains(result.Diagnostics,
            d => d.Code == DeviceDiagnosticCodes.MissingVariable && d.Message.Contains(DeviceRole.TemperatureSetpoint));
        Assert.Empty(result.Program.Networks);
    }

    [Fact]
    public void SharedVariableBinding_ProducesWarningButStillGenerates()
    {
        var project = Project(In("SB_BOTH"), In("SB_STOP"), In("OL_M1"), Out("KM_FWD"), Out("KM_REV"));
        var result = DeviceLadderGenerator.Generate(Request(DeviceArchetype.ForwardReverseMotor, "M1", new()
        {
            [DeviceRole.StartForward] = "SB_BOTH",
            [DeviceRole.StartReverse] = "SB_BOTH",
            [DeviceRole.Stop] = "SB_STOP",
            [DeviceRole.Overload] = "OL_M1",
            [DeviceRole.ForwardContactor] = "KM_FWD",
            [DeviceRole.ReverseContactor] = "KM_REV"
        }), project);

        Assert.False(result.HasErrors, Describe(result));
        var warning = Assert.Single(result.Diagnostics, d => d.Code == DeviceDiagnosticCodes.SharedVariableBinding);
        Assert.Equal(DiagnosticSeverity.Warning, warning.Severity);
        Assert.Equal(2, result.Program.Networks.Count);
    }

    [Fact]
    public void EmptyDeviceId_ProducesGenDev005()
    {
        var (project, request) = FullCase(DeviceArchetype.DualCoilValve);
        var result = DeviceLadderGenerator.Generate(request with { DeviceId = "   " }, project);

        Assert.True(result.HasErrors);
        Assert.Contains(result.Diagnostics, d => d.Code == DeviceDiagnosticCodes.InvalidRequest);
        Assert.Empty(result.Program.Networks);
    }

    [Fact]
    public void UndefinedArchetype_ProducesGenDev007()
    {
        var (project, request) = FullCase(DeviceArchetype.DualCoilValve);
        var result = DeviceLadderGenerator.Generate(request with { Archetype = (DeviceArchetype)99 }, project);

        Assert.True(result.HasErrors);
        Assert.Contains(result.Diagnostics, d => d.Code == DeviceDiagnosticCodes.UnsupportedArchetype);
        Assert.Empty(result.Program.Networks);
    }

    // ---- Structure check is not vacuous ------------------------------------------------------

    [Fact]
    public void StructureCheck_FlagsUndrivenTerminalAndDanglingRung()
    {
        var network = new LadderNetwork(
            "N_BROKEN", "broken", null,
            [PowerRailLeft.Create(), new OutputCoil { Id = "K1", Variable = "Run" }, PowerRailRight.Create()],
            [],
            []);

        var diagnostics = LadderNetworkStructureCheck.Validate(network);

        Assert.Contains(diagnostics, d => d.Code == DeviceDiagnosticCodes.UndrivenInput && d.ElementId == "K1");
        Assert.Contains(diagnostics, d => d.Code == DeviceDiagnosticCodes.UnreachableTerminal && d.ElementId == "K1");
        Assert.Contains(diagnostics, d => d.Code == DeviceDiagnosticCodes.UnconsumedOutput && d.ElementId == LadderNetwork.LeftRailId);
    }

    [Fact]
    public void StructureCheck_FlagsDuplicatedConnectionsAndPortViolations()
    {
        var coil = new OutputCoil { Id = "K1", Variable = "Run" };
        var network = new LadderNetwork(
            "N_PORTS", "ports", null,
            [PowerRailLeft.Create(), coil, PowerRailRight.Create()],
            [
                new LadderConnection(LadderNetwork.LeftRailId, LadderElement.OutPort, "K1", LadderElement.InPort),
                new LadderConnection(LadderNetwork.LeftRailId, LadderElement.OutPort, "K1", LadderElement.InPort),
                new LadderConnection("K1", LadderElement.OutPort, LadderNetwork.RightRailId, LadderElement.InPort),
                new LadderConnection("K1", LadderElement.InPort, LadderNetwork.LeftRailId, LadderElement.OutPort)
            ],
            []);

        var diagnostics = LadderNetworkStructureCheck.Validate(network);

        Assert.Contains(diagnostics, d => d.Code == DeviceDiagnosticCodes.DuplicateConnection);
        Assert.Contains(diagnostics, d => d.Code == DeviceDiagnosticCodes.InvalidConnectionPort);
    }

    // ---- Complete fixture per archetype ------------------------------------------------------

    private static (EngineeringProject Project, DeviceLadderRequest Request) FullCase(
        DeviceArchetype archetype, bool includeAnalog = true) => archetype switch
    {
        DeviceArchetype.ForwardReverseMotor => (
            Project(In("SB_FWD"), In("SB_REV"), In("SB_STOP"), In("OL_M1"), Out("KM_FWD"), Out("KM_REV")),
            Request(archetype, "M1", new()
            {
                [DeviceRole.StartForward] = "SB_FWD",
                [DeviceRole.StartReverse] = "SB_REV",
                [DeviceRole.Stop] = "SB_STOP",
                [DeviceRole.Overload] = "OL_M1",
                [DeviceRole.ForwardContactor] = "KM_FWD",
                [DeviceRole.ReverseContactor] = "KM_REV"
            })),

        DeviceArchetype.StarDeltaStarter => (
            Project(
                In("SB_START"), In("SB_STOP"), In("OL_M2"),
                Out("KM_MAIN"), Out("KM_STAR"), Out("KM_DELTA"), Instance("T_STAR")),
            Request(archetype, "M2", new()
            {
                [DeviceRole.Start] = "SB_START",
                [DeviceRole.Stop] = "SB_STOP",
                [DeviceRole.Overload] = "OL_M2",
                [DeviceRole.MainContactor] = "KM_MAIN",
                [DeviceRole.StarContactor] = "KM_STAR",
                [DeviceRole.DeltaContactor] = "KM_DELTA",
                [DeviceRole.StarDeltaTimer] = "T_STAR"
            })),

        DeviceArchetype.DualCoilValve => (
            Project(In("SB_OPEN"), In("SB_CLOSE"), In("SQ_OPENED"), In("SQ_CLOSED"), Out("YV_OPEN"), Out("YV_CLOSE")),
            Request(archetype, "XV1", new()
            {
                [DeviceRole.OpenCommand] = "SB_OPEN",
                [DeviceRole.CloseCommand] = "SB_CLOSE",
                [DeviceRole.OpenedLimit] = "SQ_OPENED",
                [DeviceRole.ClosedLimit] = "SQ_CLOSED",
                [DeviceRole.OpenCoil] = "YV_OPEN",
                [DeviceRole.CloseCoil] = "YV_CLOSE"
            })),

        DeviceArchetype.HeaterOverTemperature => (
            includeAnalog
                ? Project(
                    In("SW_HEAT"), In("SB_STOP"), In("TS_OVER_TEMP"), In("SB_RESET"),
                    Out("KM_HEAT"), Internal("M_TRIP"), Internal("AI_TEMP", "REAL"), Constant("SP_TEMP"))
                : Project(
                    In("SW_HEAT"), In("SB_STOP"), In("TS_OVER_TEMP"), In("SB_RESET"),
                    Out("KM_HEAT"), Internal("M_TRIP")),
            includeAnalog
                ? Request(archetype, "E1", new()
                {
                    [DeviceRole.EnableSwitch] = "SW_HEAT",
                    [DeviceRole.Stop] = "SB_STOP",
                    [DeviceRole.OverTemperature] = "TS_OVER_TEMP",
                    [DeviceRole.ResetButton] = "SB_RESET",
                    [DeviceRole.OverTemperatureLatch] = "M_TRIP",
                    [DeviceRole.HeaterContactor] = "KM_HEAT",
                    [DeviceRole.Temperature] = "AI_TEMP",
                    [DeviceRole.TemperatureSetpoint] = "SP_TEMP"
                })
                : Request(archetype, "E1", new()
                {
                    [DeviceRole.EnableSwitch] = "SW_HEAT",
                    [DeviceRole.Stop] = "SB_STOP",
                    [DeviceRole.OverTemperature] = "TS_OVER_TEMP",
                    [DeviceRole.ResetButton] = "SB_RESET",
                    [DeviceRole.OverTemperatureLatch] = "M_TRIP",
                    [DeviceRole.HeaterContactor] = "KM_HEAT"
                })),

        _ => throw new ArgumentOutOfRangeException(nameof(archetype), archetype, "No fixture for this archetype.")
    };
}
