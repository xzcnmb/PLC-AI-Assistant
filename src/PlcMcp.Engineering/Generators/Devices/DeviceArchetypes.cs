using PlcMcp.Engineering.Projects;

namespace PlcMcp.Engineering.Generators.Devices;

/// <summary>
/// The device control patterns <see cref="DeviceLadderGenerator"/> can emit.
/// Every archetype is a fixed, vendor-neutral circuit template: the caller only supplies the tag names,
/// the generated network topology is therefore fully deterministic for a given request.
/// </summary>
public enum DeviceArchetype
{
    /// <summary>Reversing motor starter: two contactors with cross interlock, stop and thermal overload in series.</summary>
    ForwardReverseMotor,

    /// <summary>Star-delta (Y-Δ) reduced-voltage starter: main, star and delta contactors with a timed star→delta transition.</summary>
    StarDeltaStarter,

    /// <summary>Double-acting valve driven by two coils (open/close) with mutual exclusion and end-of-stroke limit stops.</summary>
    DualCoilValve,

    /// <summary>Heater contactor with latching over-temperature cut-out (digital thermostat and optional analog limit).</summary>
    HeaterOverTemperature
}

/// <summary>
/// Stable role keys of <see cref="DeviceLadderRequest.Variables"/> / <see cref="DeviceLadderRequest.Presets"/>.
/// Roles are the contract between the caller and the archetype templates; the values are the caller's tag names.
/// </summary>
public static class DeviceRole
{
    // --- Forward/reverse motor ---
    public const string StartForward = "StartForward";
    public const string StartReverse = "StartReverse";
    public const string Stop = "Stop";
    public const string Overload = "Overload";
    public const string ForwardContactor = "ForwardContactor";
    public const string ReverseContactor = "ReverseContactor";
    public const string FaultLamp = "FaultLamp";

    // --- Star/delta starter ---
    public const string Start = "Start";
    public const string MainContactor = "MainContactor";
    public const string StarContactor = "StarContactor";
    public const string DeltaContactor = "DeltaContactor";
    public const string StarDeltaTimer = "StarDeltaTimer";

    // --- Dual-coil valve ---
    public const string OpenCommand = "OpenCommand";
    public const string CloseCommand = "CloseCommand";
    public const string OpenedLimit = "OpenedLimit";
    public const string ClosedLimit = "ClosedLimit";
    public const string OpenCoil = "OpenCoil";
    public const string CloseCoil = "CloseCoil";
    public const string LimitFaultLamp = "LimitFaultLamp";

    // --- Heater over-temperature ---
    public const string EnableSwitch = "EnableSwitch";
    public const string OverTemperature = "OverTemperature";
    public const string ResetButton = "ResetButton";
    public const string OverTemperatureLatch = "OverTemperatureLatch";
    public const string HeaterContactor = "HeaterContactor";
    public const string Temperature = "Temperature";
    public const string TemperatureSetpoint = "TemperatureSetpoint";
    public const string RunningLamp = "RunningLamp";

    // --- Preset keys (timing literals, not variables) ---
    /// <summary>Star→delta transition delay as a TIME literal (<c>T#3s</c>) or TIME variable name.</summary>
    public const string StarDeltaTransition = "StarDeltaTransition";
}

/// <summary>
/// Required or optional variable of an archetype: role key, accepted <see cref="VariableKind"/>s and data types.
/// A binding that violates <see cref="ExpectedKinds"/> / <see cref="ExpectedDataTypes"/> is rejected by the generator
/// (<c>GEN-DEV-002</c> / <c>GEN-DEV-003</c>) instead of being silently accepted.
/// </summary>
public sealed record DeviceRoleSpec(
    string Role,
    IReadOnlyList<VariableKind> ExpectedKinds,
    IReadOnlyList<string> ExpectedDataTypes,
    string Description,
    bool Required = true)
{
    public bool Accepts(VariableKind kind) => ExpectedKinds.Contains(kind);

    public bool AcceptsDataType(string? dataType)
        => !string.IsNullOrWhiteSpace(dataType)
           && ExpectedDataTypes.Any(t => string.Equals(t, dataType.Trim(), StringComparison.OrdinalIgnoreCase));

    public string KindList => string.Join("|", ExpectedKinds.Select(k => k.ToString()));

    public string DataTypeList => string.Join("|", ExpectedDataTypes);
}

/// <summary>Static role tables: which tags each archetype needs and what they must look like.</summary>
public static class DeviceArchetypeCatalog
{
    /// <summary>Default star→delta transition time when the request supplies no <see cref="DeviceRole.StarDeltaTransition"/> preset.</summary>
    public const string DefaultStarDeltaTransition = "T#3s";

    private static readonly IReadOnlyList<DeviceRoleSpec> ForwardReverseRoles =
    [
        new(DeviceRole.StartForward, [VariableKind.Input], ["BOOL"], "Forward start push-button (normally open)"),
        new(DeviceRole.StartReverse, [VariableKind.Input], ["BOOL"], "Reverse start push-button (normally open)"),
        new(DeviceRole.Stop, [VariableKind.Input], ["BOOL"], "Stop push-button (field contact wired normally closed)"),
        new(DeviceRole.Overload, [VariableKind.Input], ["BOOL"], "Thermal overload trip: TRUE means tripped"),
        new(DeviceRole.ForwardContactor, [VariableKind.Output], ["BOOL"], "Forward contactor coil output"),
        new(DeviceRole.ReverseContactor, [VariableKind.Output], ["BOOL"], "Reverse contactor coil output"),
        new(DeviceRole.FaultLamp, [VariableKind.Output], ["BOOL"], "Optional overload indication lamp", Required: false)
    ];

    private static readonly IReadOnlyList<DeviceRoleSpec> StarDeltaRoles =
    [
        new(DeviceRole.Start, [VariableKind.Input], ["BOOL"], "Start push-button (normally open)"),
        new(DeviceRole.Stop, [VariableKind.Input], ["BOOL"], "Stop push-button (field contact wired normally closed)"),
        new(DeviceRole.Overload, [VariableKind.Input], ["BOOL"], "Thermal overload trip: TRUE means tripped"),
        new(DeviceRole.MainContactor, [VariableKind.Output], ["BOOL"], "Main contactor coil output"),
        new(DeviceRole.StarContactor, [VariableKind.Output], ["BOOL"], "Star (Y) contactor coil output"),
        new(DeviceRole.DeltaContactor, [VariableKind.Output], ["BOOL"], "Delta (Δ) contactor coil output"),
        new(DeviceRole.StarDeltaTimer, [VariableKind.Instance], ["TON"], "TON instance timing the star→delta transition")
    ];

    private static readonly IReadOnlyList<DeviceRoleSpec> DualCoilValveRoles =
    [
        new(DeviceRole.OpenCommand, [VariableKind.Input], ["BOOL"], "Open command push-button (normally open)"),
        new(DeviceRole.CloseCommand, [VariableKind.Input], ["BOOL"], "Close command push-button (normally open)"),
        new(DeviceRole.OpenedLimit, [VariableKind.Input], ["BOOL"], "Fully-open limit switch"),
        new(DeviceRole.ClosedLimit, [VariableKind.Input], ["BOOL"], "Fully-closed limit switch"),
        new(DeviceRole.OpenCoil, [VariableKind.Output], ["BOOL"], "Open solenoid output"),
        new(DeviceRole.CloseCoil, [VariableKind.Output], ["BOOL"], "Close solenoid output"),
        new(DeviceRole.LimitFaultLamp, [VariableKind.Output], ["BOOL"], "Optional lamp for the both-limits-active fault", Required: false)
    ];

    private static readonly IReadOnlyList<DeviceRoleSpec> HeaterRoles =
    [
        new(DeviceRole.EnableSwitch, [VariableKind.Input], ["BOOL"], "Heating enable switch (normally open)"),
        new(DeviceRole.Stop, [VariableKind.Input], ["BOOL"], "Stop push-button (field contact wired normally closed)"),
        new(DeviceRole.OverTemperature, [VariableKind.Input], ["BOOL"], "Over-temperature thermostat trip: TRUE means tripped"),
        new(DeviceRole.ResetButton, [VariableKind.Input], ["BOOL"], "Acknowledge/reset push-button for the latched trip"),
        new(DeviceRole.OverTemperatureLatch, [VariableKind.Internal], ["BOOL"], "Internal latched over-temperature trip flag"),
        new(DeviceRole.HeaterContactor, [VariableKind.Output], ["BOOL"], "Heater contactor coil output"),
        new(DeviceRole.Temperature, [VariableKind.Input, VariableKind.Internal], ["REAL", "INT", "DINT"], "Optional measured temperature (bound together with the setpoint)", Required: false),
        new(DeviceRole.TemperatureSetpoint, [VariableKind.Constant, VariableKind.Internal, VariableKind.Input], ["REAL", "INT", "DINT"], "Optional temperature setpoint (bound together with the measurement)", Required: false),
        new(DeviceRole.RunningLamp, [VariableKind.Output], ["BOOL"], "Optional heating-active lamp", Required: false)
    ];

    private static readonly IReadOnlyList<DeviceRoleSpec> NoRoles = [];

    public static bool IsDefined(DeviceArchetype archetype) => archetype is
        DeviceArchetype.ForwardReverseMotor or DeviceArchetype.StarDeltaStarter
        or DeviceArchetype.DualCoilValve or DeviceArchetype.HeaterOverTemperature;

    /// <summary>Roles of an archetype in canonical order; the order defines generated element and variable order.</summary>
    public static IReadOnlyList<DeviceRoleSpec> RolesOf(DeviceArchetype archetype) => archetype switch
    {
        DeviceArchetype.ForwardReverseMotor => ForwardReverseRoles,
        DeviceArchetype.StarDeltaStarter => StarDeltaRoles,
        DeviceArchetype.DualCoilValve => DualCoilValveRoles,
        DeviceArchetype.HeaterOverTemperature => HeaterRoles,
        _ => NoRoles
    };

    public static string DisplayName(DeviceArchetype archetype) => archetype switch
    {
        DeviceArchetype.ForwardReverseMotor => "Forward/reverse motor starter",
        DeviceArchetype.StarDeltaStarter => "Star-delta starter",
        DeviceArchetype.DualCoilValve => "Dual-coil valve",
        DeviceArchetype.HeaterOverTemperature => "Heater with over-temperature cut-out",
        _ => "Unknown device archetype"
    };
}
