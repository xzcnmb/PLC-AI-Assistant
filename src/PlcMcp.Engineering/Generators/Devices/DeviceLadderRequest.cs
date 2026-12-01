using PlcMcp.Engineering.Projects;

namespace PlcMcp.Engineering.Generators.Devices;

/// <summary>
/// Input of <see cref="DeviceLadderGenerator"/>. The caller names the tags (role → variable) and optionally
/// hands over the project so that the generator can validate <see cref="VariableKind"/> and data type.
/// The generated topology depends only on <see cref="Archetype"/> and on which optional roles are bound,
/// so the same request always produces byte-identical <see cref="Ladder.LadderProgram"/> JSON.
/// </summary>
public sealed record DeviceLadderRequest
{
    /// <summary>Device instance id; sanitised into the element/network id prefix (for example <c>M1</c> → <c>M1_FWD_START</c>).</summary>
    public required string DeviceId { get; init; }

    public required DeviceArchetype Archetype { get; init; }

    /// <summary>
    /// Role → variable name, using the <see cref="DeviceRole"/> constants. Missing required roles produce
    /// <c>GEN-DEV-001</c>; unbound optional roles simply drop the corresponding network.
    /// </summary>
    public IReadOnlyDictionary<string, string> Variables { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>Preset → value, using the <see cref="DeviceRole.StarDeltaTransition"/> key (TIME literal or TIME variable).</summary>
    public IReadOnlyDictionary<string, string> Presets { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>Program id; defaults to <c>PGM_{DeviceId}</c>.</summary>
    public string? ProgramId { get; init; }

    /// <summary>Program title; defaults to the archetype display name plus the device id.</summary>
    public string? Title { get; init; }

    /// <summary>
    /// Requirement ids stamped on every generated network and element. When empty and the project has a device
    /// with this <see cref="DeviceId"/>, that device's requirement ids are used instead.
    /// </summary>
    public IReadOnlyList<string> SourceRequirementIds { get; init; } = [];
}

/// <summary>Convenience factory methods for <see cref="DeviceLadderRequest"/> (keeps call sites short and typed).</summary>
public static class DeviceLadderRequests
{
    public static DeviceLadderRequest For(DeviceArchetype archetype, string deviceId, IReadOnlyDictionary<string, string> variables)
        => new() { Archetype = archetype, DeviceId = deviceId, Variables = variables };
}
