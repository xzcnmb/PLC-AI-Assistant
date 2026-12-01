namespace PlcMcp.Engineering.Generators.Devices;

/// <summary>
/// Stable diagnostic codes of the device archetype generator. Codes are part of the public contract:
/// <list type="bullet">
/// <item><c>GEN-DEV-0xx</c> request / variable-binding problems (nothing is generated).</item>
/// <item><c>GEN-DEV-1xx</c> structural problems of a generated network (the IR would not be renderable/simulatable).</item>
/// </list>
/// </summary>
public static class DeviceDiagnosticCodes
{
    // ---- Request and variable binding (generation refused) ----
    /// <summary>Error: a required role has no variable bound, or the bound name is not declared in the project variable table.</summary>
    public const string MissingVariable = "GEN-DEV-001";

    /// <summary>Error: the bound variable's <c>VariableKind</c> does not match the role (for example an output tag used as a start button).</summary>
    public const string VariableKindMismatch = "GEN-DEV-002";

    /// <summary>Error: the bound variable's data type does not match the role (for example an INT used where BOOL is required).</summary>
    public const string VariableDataTypeMismatch = "GEN-DEV-003";

    /// <summary>Error: a preset (such as the star→delta transition time) is neither a TIME literal nor an identifier.</summary>
    public const string InvalidPreset = "GEN-DEV-004";

    /// <summary>Error: <see cref="DeviceLadderRequest.DeviceId"/> is empty, so no stable element/network id prefix can be derived.</summary>
    public const string InvalidRequest = "GEN-DEV-005";

    /// <summary>Warning: two roles of the same archetype are bound to the same variable (usually a copy/paste mistake).</summary>
    public const string SharedVariableBinding = "GEN-DEV-006";

    /// <summary>Error: the archetype value is not one of the defined <see cref="DeviceArchetype"/> members.</summary>
    public const string UnsupportedArchetype = "GEN-DEV-007";

    // ---- Structure of a generated network ----
    /// <summary>Error: exactly one <c>RAIL_L</c> and one <c>RAIL_R</c> must be present in each network.</summary>
    public const string MissingPowerRail = "GEN-DEV-101";

    /// <summary>Error: element ids are empty or not unique within a network.</summary>
    public const string DuplicateElementId = "GEN-DEV-102";

    /// <summary>Error: a connection references an element id that is not part of the network.</summary>
    public const string UnknownConnectionEndpoint = "GEN-DEV-103";

    /// <summary>Error: a connection does not go Out → In, or an endpoint does not own the named port.</summary>
    public const string InvalidConnectionPort = "GEN-DEV-104";

    /// <summary>Error: an element that owns an In port (other than the right rail) is not driven by any connection.</summary>
    public const string UndrivenInput = "GEN-DEV-105";

    /// <summary>Error: an element that owns an Out port feeds nothing.</summary>
    public const string UnconsumedOutput = "GEN-DEV-106";

    /// <summary>Error: a terminal element (coil, timer, block, right rail excluded) has no conducting path from <c>RAIL_L</c>.</summary>
    public const string UnreachableTerminal = "GEN-DEV-107";

    /// <summary>Error: two networks of the generated program share an id.</summary>
    public const string DuplicateNetworkId = "GEN-DEV-108";

    /// <summary>Error: the same Out → In edge appears more than once in a network.</summary>
    public const string DuplicateConnection = "GEN-DEV-109";
}
