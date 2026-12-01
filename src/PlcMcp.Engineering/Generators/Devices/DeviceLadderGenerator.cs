using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Models;
using PlcMcp.Engineering.Projects;

namespace PlcMcp.Engineering.Generators.Devices;

/// <summary>
/// Generates the control networks of a device archetype (reversing motor, star-delta starter, dual-coil valve,
/// heater with over-temperature cut-out) from tag bindings, including the interlock and protection contacts
/// the archetype requires.
/// <para>
/// Contract:
/// <list type="bullet">
/// <item>Input is a <see cref="DeviceLadderRequest"/> (role → variable names) plus optionally the
/// <see cref="EngineeringProject"/>; with the project the generator validates <see cref="VariableKind"/> and data type,
/// without it the variable definitions are synthesised from the role table.</item>
/// <item>Output is the canonical <see cref="LadderGenerationResult"/> of the engineering pipeline
/// (program + referenced variables + diagnostics), so a backend or the simulator can consume it directly.</item>
/// <item>Determinism: element ids, network ids, element order, connection order and variable order depend only on the
/// request. The same request always yields byte-identical <see cref="LadderIrSchema.JsonOptions"/> JSON.</item>
/// <item>Fail-closed: any <c>GEN-DEV-00x</c> error means nothing is emitted (empty program, empty variable list).
/// Generated networks are then re-checked by <see cref="LadderNetworkStructureCheck"/> (<c>GEN-DEV-1xx</c>).</item>
/// <item>This generator produces ladder IR only. It does not write to a PLC, does not pick vendor addresses and does
/// not replace hardware safety circuits; outputs are contactor/solenoid coil commands, never safety-rated.</item>
/// </list>
/// </para>
/// </summary>
public static class DeviceLadderGenerator
{
    /// <summary>
    /// Generates the ladder program for <paramref name="request"/>.
    /// </summary>
    /// <param name="request">Archetype plus role → variable bindings; see <see cref="DeviceRole"/>.</param>
    /// <param name="project">
    /// Optional engineering project. When supplied, every bound tag must be declared in
    /// <see cref="EngineeringProject.Variables"/> and its kind/data type are validated.
    /// </param>
    public static LadderGenerationResult Generate(DeviceLadderRequest request, EngineeringProject? project = null)
    {
        ArgumentNullException.ThrowIfNull(request);

        var diagnostics = new List<LadderDiagnostic>();
        var deviceId = request.DeviceId?.Trim() ?? string.Empty;
        var deviceKey = SanitizeIdentifier(deviceId);

        if (deviceId.Length == 0)
            diagnostics.Add(Error(DeviceDiagnosticCodes.InvalidRequest,
                "DeviceLadderRequest.DeviceId must not be empty; it provides the stable element and network id prefix."));

        if (!DeviceArchetypeCatalog.IsDefined(request.Archetype))
        {
            diagnostics.Add(Error(DeviceDiagnosticCodes.UnsupportedArchetype,
                $"DeviceArchetype value '{request.Archetype}' is not defined; supported values: "
                + string.Join(", ", Enum.GetNames<DeviceArchetype>()) + "."));
            return Refused(request, deviceId, deviceKey, diagnostics);
        }

        var specifications = DeviceArchetypeCatalog.RolesOf(request.Archetype);
        var bindings = ResolveVariables(request, project, specifications, diagnostics);
        CheckPairedRoles(request, diagnostics);
        var presets = ResolvePresets(request, diagnostics);

        if (diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error))
            return Refused(request, deviceId, deviceKey, diagnostics);

        var networkBuilder = new DeviceBuildContext(deviceKey, bindings, ResolveRequirementIds(request, project, deviceId), presets);
        var networks = BuildNetworks(networkBuilder, request.Archetype);
        var program = new LadderProgram(ProgramIdOf(request, deviceKey), TitleOf(request, deviceId), networks);

        diagnostics.AddRange(LadderNetworkStructureCheck.Validate(program));

        return new LadderGenerationResult(program, ReferencedVariables(specifications, bindings), diagnostics);
    }

    // ---- Request resolution ------------------------------------------------------------------

    private static Dictionary<string, VariableDefinition> ResolveVariables(
        DeviceLadderRequest request,
        EngineeringProject? project,
        IReadOnlyList<DeviceRoleSpec> specifications,
        List<LadderDiagnostic> diagnostics)
    {
        var bindings = new Dictionary<string, VariableDefinition>(StringComparer.Ordinal);
        var ownerOfVariable = new Dictionary<string, string>(StringComparer.Ordinal);
        var archetypeName = DeviceArchetypeCatalog.DisplayName(request.Archetype);

        foreach (var spec in specifications)
        {
            if (!request.Variables.TryGetValue(spec.Role, out var boundName) || string.IsNullOrWhiteSpace(boundName))
            {
                if (spec.Required)
                    diagnostics.Add(Error(DeviceDiagnosticCodes.MissingVariable,
                        $"{archetypeName} requires the '{spec.Role}' variable ({spec.Description}); no variable name was supplied for that role."));
                continue;
            }

            var variableName = boundName.Trim();
            var declared = project?.FindVariable(variableName);
            if (project is not null && declared is null)
            {
                diagnostics.Add(Error(DeviceDiagnosticCodes.MissingVariable,
                    $"Variable '{variableName}' bound to role '{spec.Role}' of device '{request.DeviceId}' is not declared in project '{project.ProjectId}'."));
                continue;
            }

            var definition = declared ?? new VariableDefinition
            {
                Name = variableName,
                Kind = spec.ExpectedKinds[0],
                DataType = spec.ExpectedDataTypes[0],
                Comment = spec.Description
            };

            if (!spec.Accepts(definition.Kind))
                diagnostics.Add(Error(DeviceDiagnosticCodes.VariableKindMismatch,
                    $"Role '{spec.Role}' expects kind {spec.KindList} but variable '{definition.Name}' is declared as {definition.Kind}."));

            if (!spec.AcceptsDataType(definition.DataType))
                diagnostics.Add(Error(DeviceDiagnosticCodes.VariableDataTypeMismatch,
                    $"Role '{spec.Role}' expects data type {spec.DataTypeList} but variable '{definition.Name}' is declared as '{definition.DataType}'."));

            if (ownerOfVariable.TryGetValue(definition.Name, out var owner))
                diagnostics.Add(Warning(DeviceDiagnosticCodes.SharedVariableBinding,
                    $"Roles '{owner}' and '{spec.Role}' are both bound to variable '{definition.Name}'; check for a copy/paste mistake."));
            else
                ownerOfVariable[definition.Name] = spec.Role;

            bindings[spec.Role] = definition;
        }

        return bindings;
    }

    /// <summary>Optional roles that only make sense as a pair (measurement + setpoint) must be bound together.</summary>
    private static void CheckPairedRoles(DeviceLadderRequest request, List<LadderDiagnostic> diagnostics)
    {
        if (request.Archetype != DeviceArchetype.HeaterOverTemperature) return;

        var hasTemperature = IsBound(request, DeviceRole.Temperature);
        var hasSetpoint = IsBound(request, DeviceRole.TemperatureSetpoint);
        if (hasTemperature == hasSetpoint) return;

        diagnostics.Add(Error(DeviceDiagnosticCodes.MissingVariable, hasTemperature
            ? $"Role '{DeviceRole.TemperatureSetpoint}' must be bound together with '{DeviceRole.Temperature}' (analog over-temperature limit needs both)."
            : $"Role '{DeviceRole.Temperature}' must be bound together with '{DeviceRole.TemperatureSetpoint}' (analog over-temperature limit needs both)."));
    }

    private static IReadOnlyDictionary<string, string> ResolvePresets(DeviceLadderRequest request, List<LadderDiagnostic> diagnostics)
    {
        var presets = new Dictionary<string, string>(StringComparer.Ordinal);
        if (request.Archetype != DeviceArchetype.StarDeltaStarter) return presets;

        var value = request.Presets.TryGetValue(DeviceRole.StarDeltaTransition, out var supplied) && !string.IsNullOrWhiteSpace(supplied)
            ? supplied.Trim()
            : DeviceArchetypeCatalog.DefaultStarDeltaTransition;

        if (!IsTimeLiteralOrIdentifier(value))
        {
            diagnostics.Add(Error(DeviceDiagnosticCodes.InvalidPreset,
                $"Star-delta transition preset '{value}' must be a TIME literal such as '{DeviceArchetypeCatalog.DefaultStarDeltaTransition}' or a TIME variable name."));
            return presets;
        }

        presets[DeviceRole.StarDeltaTransition] = value;
        return presets;
    }

    private static bool IsTimeLiteralOrIdentifier(string value)
        => value.StartsWith("T#", StringComparison.OrdinalIgnoreCase)
            ? value.Length > 2
            : LadderConditionGraph.IsIdentifier(value);

    private static bool IsBound(DeviceLadderRequest request, string role)
        => request.Variables.TryGetValue(role, out var name) && !string.IsNullOrWhiteSpace(name);

    private static IReadOnlyList<string> ResolveRequirementIds(DeviceLadderRequest request, EngineeringProject? project, string deviceId)
    {
        if (request.SourceRequirementIds.Count > 0) return request.SourceRequirementIds;
        var device = project?.Devices.FirstOrDefault(d => string.Equals(d.Id, deviceId, StringComparison.Ordinal));
        return device?.SourceRequirementIds ?? [];
    }

    private static IReadOnlyList<VariableDefinition> ReferencedVariables(
        IReadOnlyList<DeviceRoleSpec> specifications, IReadOnlyDictionary<string, VariableDefinition> bindings)
    {
        var variables = new List<VariableDefinition>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var spec in specifications)
            if (bindings.TryGetValue(spec.Role, out var definition) && seen.Add(definition.Name))
                variables.Add(definition);
        return variables;
    }

    private static string ProgramIdOf(DeviceLadderRequest request, string deviceKey)
        => string.IsNullOrWhiteSpace(request.ProgramId) ? $"PGM_{deviceKey}" : request.ProgramId.Trim();

    private static string TitleOf(DeviceLadderRequest request, string deviceId)
    {
        if (!string.IsNullOrWhiteSpace(request.Title)) return request.Title.Trim();
        var archetypeName = DeviceArchetypeCatalog.DisplayName(request.Archetype);
        return deviceId.Length == 0 ? archetypeName : $"{archetypeName} - {deviceId}";
    }

    /// <summary>A request that cannot be honoured yields no networks and no variables at all (fail closed).</summary>
    private static LadderGenerationResult Refused(
        DeviceLadderRequest request, string deviceId, string deviceKey, IReadOnlyList<LadderDiagnostic> diagnostics)
        => new(
            new LadderProgram(ProgramIdOf(request, deviceKey), TitleOf(request, deviceId), []),
            [],
            diagnostics.ToArray());

    private static LadderDiagnostic Error(string code, string message)
        => new(DiagnosticSeverity.Error, code, message);

    private static LadderDiagnostic Warning(string code, string message)
        => new(DiagnosticSeverity.Warning, code, message);

    private static string SanitizeIdentifier(string deviceId)
    {
        if (deviceId.Length == 0) return "DEV";
        var buffer = new System.Text.StringBuilder(deviceId.Length);
        foreach (var ch in deviceId)
            buffer.Append(char.IsLetterOrDigit(ch) || ch == '_' ? ch : '_');
        return buffer.ToString();
    }

    // ---- Archetype templates -----------------------------------------------------------------

    private static IReadOnlyList<LadderNetwork> BuildNetworks(DeviceBuildContext context, DeviceArchetype archetype) => archetype switch
    {
        DeviceArchetype.ForwardReverseMotor => BuildForwardReverse(context),
        DeviceArchetype.StarDeltaStarter => BuildStarDelta(context),
        DeviceArchetype.DualCoilValve => BuildDualCoilValve(context),
        DeviceArchetype.HeaterOverTemperature => BuildHeaterOverTemperature(context),
        _ => []
    };

    /// <summary>
    /// Reversing starter. Each direction needs its own start button plus its own seal-in contact, and the opposite
    /// contactor's normally-closed auxiliary contact sits in series: the two directions can never be energised together,
    /// even if both start buttons are pressed in the same scan. Stop and thermal overload open both rungs.
    /// </summary>
    private static IReadOnlyList<LadderNetwork> BuildForwardReverse(DeviceBuildContext context)
    {
        var startForward = context.Name(DeviceRole.StartForward);
        var startReverse = context.Name(DeviceRole.StartReverse);
        var stop = context.Name(DeviceRole.Stop);
        var overload = context.Name(DeviceRole.Overload);
        var forward = context.Name(DeviceRole.ForwardContactor);
        var reverse = context.Name(DeviceRole.ReverseContactor);
        var networks = new List<LadderNetwork>();

        var fwd = context.Draft("FWD");
        var fwdStart = fwd.No("START", startForward, "Forward start push-button (NO)");
        var fwdSeal = fwd.No("SEAL", forward, "Forward contactor seal-in");
        var fwdStop = fwd.Nc("STOP", stop, "Stop push-button (NC)");
        var fwdOverload = fwd.Nc("OVERLOAD", overload, "Thermal overload trip (NC, opens when tripped)");
        var fwdInterlock = fwd.Nc("INTERLOCK_REV", reverse, "Reverse contactor interlock (NC)");
        var fwdCoil = fwd.Coil("COIL", forward, "Forward contactor coil");
        fwd.Note("NOTE", "Forward run: start or seal-in, in series with stop, overload and the reverse interlock.");
        fwd.Feed(fwd.LeftRail, fwdStart, fwdSeal);
        fwd.Feed(fwdStart, fwdStop);
        fwd.Feed(fwdSeal, fwdStop);
        fwd.Series(fwdStop, fwdOverload, fwdInterlock, fwdCoil);
        networks.Add(fwd.Build(context.NetworkId("FWD_RUN"), "Forward run - cross-interlocked",
            "Start/seal-in in series with stop, thermal overload and the reverse contactor interlock."));

        var rev = context.Draft("REV");
        var revStart = rev.No("START", startReverse, "Reverse start push-button (NO)");
        var revSeal = rev.No("SEAL", reverse, "Reverse contactor seal-in");
        var revStop = rev.Nc("STOP", stop, "Stop push-button (NC)");
        var revOverload = rev.Nc("OVERLOAD", overload, "Thermal overload trip (NC, opens when tripped)");
        var revInterlock = rev.Nc("INTERLOCK_FWD", forward, "Forward contactor interlock (NC)");
        var revCoil = rev.Coil("COIL", reverse, "Reverse contactor coil");
        rev.Note("NOTE", "Reverse run: start or seal-in, in series with stop, overload and the forward interlock.");
        rev.Feed(rev.LeftRail, revStart, revSeal);
        rev.Feed(revStart, revStop);
        rev.Feed(revSeal, revStop);
        rev.Series(revStop, revOverload, revInterlock, revCoil);
        networks.Add(rev.Build(context.NetworkId("REV_RUN"), "Reverse run - cross-interlocked",
            "Start/seal-in in series with stop, thermal overload and the forward contactor interlock."));

        if (context.Has(DeviceRole.FaultLamp))
        {
            var lampVar = context.Name(DeviceRole.FaultLamp);
            var fault = context.Draft("FAULT");
            var faultOverload = fault.No("OVERLOAD", overload, "Thermal overload trip (alarm form)");
            var faultLamp = fault.Coil("LAMP", lampVar, "Overload indication lamp");
            fault.Note("NOTE", "Overload indication; both contactors drop out because their rungs are opened above.");
            fault.Series(fault.LeftRail, faultOverload, faultLamp);
            networks.Add(fault.Build(context.NetworkId("OVERLOAD_LAMP"), "Overload indication", "Lamp follows the overload trip."));
        }

        return networks;
    }

    /// <summary>
    /// Star-delta starter. The main contactor seals itself in; the transition timer runs while the main contactor is on;
    /// the star and delta contactors are mutually interlocked and switched by the timer, so the winding can never be
    /// shorted by simultaneous star and delta pick-up.
    /// </summary>
    private static IReadOnlyList<LadderNetwork> BuildStarDelta(DeviceBuildContext context)
    {
        var start = context.Name(DeviceRole.Start);
        var stop = context.Name(DeviceRole.Stop);
        var overload = context.Name(DeviceRole.Overload);
        var main = context.Name(DeviceRole.MainContactor);
        var star = context.Name(DeviceRole.StarContactor);
        var delta = context.Name(DeviceRole.DeltaContactor);
        var timer = context.Name(DeviceRole.StarDeltaTimer);
        var preset = context.Preset(DeviceRole.StarDeltaTransition);
        var networks = new List<LadderNetwork>();

        var mainDraft = context.Draft("MAIN");
        var mainStart = mainDraft.No("START", start, "Start push-button (NO)");
        var mainSeal = mainDraft.No("SEAL", main, "Main contactor seal-in");
        var mainStop = mainDraft.Nc("STOP", stop, "Stop push-button (NC)");
        var mainOverload = mainDraft.Nc("OVERLOAD", overload, "Thermal overload trip (NC)");
        var mainCoil = mainDraft.Coil("COIL", main, "Main contactor coil");
        mainDraft.Note("NOTE", "Main contactor: start or seal-in, in series with stop and thermal overload.");
        mainDraft.Feed(mainDraft.LeftRail, mainStart, mainSeal);
        mainDraft.Feed(mainStart, mainStop);
        mainDraft.Feed(mainSeal, mainStop);
        mainDraft.Series(mainStop, mainOverload, mainCoil);
        networks.Add(mainDraft.Build(context.NetworkId("MAIN"), "Main contactor",
            "Start/seal-in in series with stop and thermal overload."));

        var timerDraft = context.Draft("TIMER");
        var timerRun = timerDraft.No("RUN", main, "Timer runs while the main contactor is energised");
        var timerBlock = timerDraft.Ton("TON", timer, preset, $"Star to delta transition delay ({preset})");
        timerDraft.Note("NOTE", "Transition timer: starts with the main contactor and stays timing until stop opens.");
        timerDraft.Series(timerDraft.LeftRail, timerRun, timerBlock);
        networks.Add(timerDraft.Build(context.NetworkId("TRANSITION_TIMER"), "Star to delta transition timer",
            $"TON instance '{timer}' with preset {preset}."));

        var starDraft = context.Draft("STAR");
        var starRun = starDraft.No("RUN", main, "Only while the main contactor is on");
        var starUntilDone = starDraft.Nc("TIMER_Q", $"{timer}.Q", "Star ends when the transition timer elapses");
        var starInterlock = starDraft.Nc("INTERLOCK_DELTA", delta, "Delta contactor interlock (NC)");
        var starCoil = starDraft.Coil("COIL", star, "Star contactor coil");
        starDraft.Note("NOTE", "Star contactor: energised from pick-up until the transition timer elapses.");
        starDraft.Series(starDraft.LeftRail, starRun, starUntilDone, starInterlock, starCoil);
        networks.Add(starDraft.Build(context.NetworkId("STAR_RUN"), "Star contactor - interlocked",
            "Off as soon as the transition timer (or the delta interlock) opens the rung."));

        var deltaDraft = context.Draft("DELTA");
        var deltaRun = deltaDraft.No("RUN", main, "Only while the main contactor is on");
        var deltaAfterDone = deltaDraft.No("TIMER_Q", $"{timer}.Q", "Delta starts when the transition timer elapses");
        var deltaInterlock = deltaDraft.Nc("INTERLOCK_STAR", star, "Star contactor interlock (NC)");
        var deltaCoil = deltaDraft.Coil("COIL", delta, "Delta contactor coil");
        deltaDraft.Note("NOTE", "Delta contactor: energised after the transition timer, with the star contactor interlocked out.");
        deltaDraft.Series(deltaDraft.LeftRail, deltaRun, deltaAfterDone, deltaInterlock, deltaCoil);
        networks.Add(deltaDraft.Build(context.NetworkId("DELTA_RUN"), "Delta contactor - interlocked",
            "Star contactor NC contact in series: star and delta can never be energised together."));

        return networks;
    }

    /// <summary>
    /// Double-acting valve with two solenoids. Each command is routed through the other solenoid's normally-closed
    /// auxiliary contact (mutual exclusion) and through its own end-of-stroke limit switch (NC), which drops the coil
    /// when the stroke is complete.
    /// </summary>
    private static IReadOnlyList<LadderNetwork> BuildDualCoilValve(DeviceBuildContext context)
    {
        var openCommand = context.Name(DeviceRole.OpenCommand);
        var closeCommand = context.Name(DeviceRole.CloseCommand);
        var openedLimit = context.Name(DeviceRole.OpenedLimit);
        var closedLimit = context.Name(DeviceRole.ClosedLimit);
        var openCoilVar = context.Name(DeviceRole.OpenCoil);
        var closeCoilVar = context.Name(DeviceRole.CloseCoil);
        var networks = new List<LadderNetwork>();

        var openDraft = context.Draft("OPEN");
        var openRequest = openDraft.No("CMD", openCommand, "Open command (NO)");
        var openInterlock = openDraft.Nc("INTERLOCK_CLOSE", closeCoilVar, "Close solenoid interlock (NC)");
        var openStop = openDraft.Nc("LIMIT_OPEN", openedLimit, "Fully-open limit stop (NC)");
        var openCoil = openDraft.Coil("COIL", openCoilVar, "Open solenoid");
        openDraft.Note("NOTE", "Open solenoid: command, close-solenoid interlock and the fully-open limit stop.");
        openDraft.Series(openDraft.LeftRail, openRequest, openInterlock, openStop, openCoil);
        networks.Add(openDraft.Build(context.NetworkId("OPEN"), "Valve open - interlocked",
            "Open command in series with the close-solenoid interlock and the fully-open limit."));

        var closeDraft = context.Draft("CLOSE");
        var closeRequest = closeDraft.No("CMD", closeCommand, "Close command (NO)");
        var closeInterlock = closeDraft.Nc("INTERLOCK_OPEN", openCoilVar, "Open solenoid interlock (NC)");
        var closeStop = closeDraft.Nc("LIMIT_CLOSE", closedLimit, "Fully-closed limit stop (NC)");
        var closeCoil = closeDraft.Coil("COIL", closeCoilVar, "Close solenoid");
        closeDraft.Note("NOTE", "Close solenoid: command, open-solenoid interlock and the fully-closed limit stop.");
        closeDraft.Series(closeDraft.LeftRail, closeRequest, closeInterlock, closeStop, closeCoil);
        networks.Add(closeDraft.Build(context.NetworkId("CLOSE"), "Valve close - interlocked",
            "Close command in series with the open-solenoid interlock and the fully-closed limit."));

        if (context.Has(DeviceRole.LimitFaultLamp))
        {
            var lampVar = context.Name(DeviceRole.LimitFaultLamp);
            var faultDraft = context.Draft("LIMIT_FAULT");
            var faultOpened = faultDraft.No("LIMIT_OPEN", openedLimit, "Fully-open limit active");
            var faultClosed = faultDraft.No("LIMIT_CLOSE", closedLimit, "Fully-closed limit active");
            var faultLamp = faultDraft.Coil("LAMP", lampVar, "Both-limits-active indication");
            faultDraft.Note("NOTE", "Both limit switches active at once indicates a limit switch or wiring fault.");
            faultDraft.Series(faultDraft.LeftRail, faultOpened, faultClosed, faultLamp);
            networks.Add(faultDraft.Build(context.NetworkId("LIMIT_FAULT"), "Limit switch fault indication",
                "Enabled when the open and closed limits report simultaneously."));
        }

        return networks;
    }

    /// <summary>
    /// Heater control with a latching over-temperature cut-out. The digital thermostat trip sets an internal latch that
    /// opens the heating rung until the reset button is pressed; when a measurement and a setpoint are bound, an
    /// additional <see cref="Compare"/> network sets the same latch above the setpoint (software back-up, not a
    /// substitute for the hardware thermostat or a safety PLC).
    /// </summary>
    private static IReadOnlyList<LadderNetwork> BuildHeaterOverTemperature(DeviceBuildContext context)
    {
        var enable = context.Name(DeviceRole.EnableSwitch);
        var stop = context.Name(DeviceRole.Stop);
        var overTemperature = context.Name(DeviceRole.OverTemperature);
        var reset = context.Name(DeviceRole.ResetButton);
        var latch = context.Name(DeviceRole.OverTemperatureLatch);
        var heater = context.Name(DeviceRole.HeaterContactor);
        var networks = new List<LadderNetwork>();

        var heatDraft = context.Draft("HEAT");
        var heatEnable = heatDraft.No("ENABLE", enable, "Heating enable switch (NO)");
        var heatSeal = heatDraft.No("SEAL", heater, "Heater contactor seal-in");
        var heatStop = heatDraft.Nc("STOP", stop, "Stop push-button (NC)");
        var heatThermostat = heatDraft.Nc("OVER_TEMP", overTemperature, "Over-temperature thermostat trip (NC)");
        var heatLatch = heatDraft.Nc("TRIP_LATCH", latch, "Latched over-temperature trip (NC)");
        var heatCoil = heatDraft.Coil("COIL", heater, "Heater contactor coil");
        heatDraft.Note("NOTE", "Heating: enable or seal-in, in series with stop, thermostat trip and the latched trip.");
        heatDraft.Feed(heatDraft.LeftRail, heatEnable, heatSeal);
        heatDraft.Feed(heatEnable, heatStop);
        heatDraft.Feed(heatSeal, heatStop);
        heatDraft.Series(heatStop, heatThermostat, heatLatch, heatCoil);
        networks.Add(heatDraft.Build(context.NetworkId("HEAT"), "Heating - protected",
            "Enable/seal-in in series with stop, the over-temperature thermostat and the latched trip."));

        var tripDraft = context.Draft("TRIP");
        var tripThermostat = tripDraft.No("OVER_TEMP", overTemperature, "Over-temperature thermostat trip (NO form)");
        var tripSet = tripDraft.Set("LATCH", latch, "Latch the over-temperature trip");
        tripDraft.Note("NOTE", "The thermostat trip latches here; only the reset network clears it.");
        tripDraft.Series(tripDraft.LeftRail, tripThermostat, tripSet);
        networks.Add(tripDraft.Build(context.NetworkId("TRIP_LATCH"), "Over-temperature trip latch",
            "Set-coil on the internal trip flag."));

        if (context.Has(DeviceRole.Temperature) && context.Has(DeviceRole.TemperatureSetpoint))
        {
            var temperature = context.Name(DeviceRole.Temperature);
            var setpoint = context.Name(DeviceRole.TemperatureSetpoint);
            var analogDraft = context.Draft("TRIP_ANALOG");
            var compare = analogDraft.Compare("OVER_SETPOINT", "GT", temperature, setpoint,
                $"{temperature} > {setpoint} sets the trip latch");
            var analogSet = analogDraft.Set("LATCH", latch, "Latch the analog over-temperature trip");
            analogDraft.Note("NOTE", "Software back-up limit; it does not replace the hardware thermostat.");
            analogDraft.Series(analogDraft.LeftRail, compare, analogSet);
            networks.Add(analogDraft.Build(context.NetworkId("TRIP_ANALOG"), "Analog over-temperature back-up",
                $"Compare GT '{temperature}' vs '{setpoint}' sets the same trip latch."));
        }

        var resetDraft = context.Draft("RESET");
        var resetButton = resetDraft.No("RESET", reset, "Reset push-button (NO)");
        var resetCoil = resetDraft.Reset("LATCH", latch, "Clear the latched over-temperature trip");
        resetDraft.Note("NOTE", "Reset only clears the latch; heating restarts from the enable switch.");
        resetDraft.Series(resetDraft.LeftRail, resetButton, resetCoil);
        networks.Add(resetDraft.Build(context.NetworkId("RESET"), "Over-temperature trip reset",
            "Reset-coil on the internal trip flag."));

        if (context.Has(DeviceRole.RunningLamp))
        {
            var lampVar = context.Name(DeviceRole.RunningLamp);
            var lampDraft = context.Draft("RUN_LAMP");
            var lampRun = lampDraft.No("RUN", heater, "Heater contactor feedback");
            var lampCoil = lampDraft.Coil("LAMP", lampVar, "Heating active lamp");
            lampDraft.Note("NOTE", "Follows the heater contactor state.");
            lampDraft.Series(lampDraft.LeftRail, lampRun, lampCoil);
            networks.Add(lampDraft.Build(context.NetworkId("RUN_LAMP"), "Heating active indication",
                "Lamp follows the heater contactor."));
        }

        return networks;
    }

    /// <summary>Immutable per-generation context: id prefixes, resolved bindings, requirement ids and presets.</summary>
    private sealed class DeviceBuildContext
    {
        private readonly IReadOnlyDictionary<string, VariableDefinition> _bindings;
        private readonly IReadOnlyDictionary<string, string> _presets;

        public DeviceBuildContext(
            string deviceKey,
            IReadOnlyDictionary<string, VariableDefinition> bindings,
            IReadOnlyList<string> requirementIds,
            IReadOnlyDictionary<string, string> presets)
        {
            DeviceKey = deviceKey;
            _bindings = bindings;
            Requirements = requirementIds;
            _presets = presets;
        }

        public string DeviceKey { get; }

        public IReadOnlyList<string> Requirements { get; }

        public bool Has(string role) => _bindings.ContainsKey(role);

        /// <summary>Tag name of a bound role. Only called after <see cref="Generate"/> verified that it is bound.</summary>
        public string Name(string role)
            => _bindings.TryGetValue(role, out var definition)
                ? definition.Name
                : throw new InvalidOperationException($"Role '{role}' is not bound; Generate must reject such requests before building networks.");

        public string Preset(string role)
            => _presets.TryGetValue(role, out var value) ? value : DeviceArchetypeCatalog.DefaultStarDeltaTransition;

        public string NetworkId(string networkKey) => $"{DeviceKey}.{networkKey}";

        public DeviceNetworkDraft Draft(string networkKey) => new($"{DeviceKey}_{networkKey}", Requirements);
    }
}
