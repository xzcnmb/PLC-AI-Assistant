using System.Text.Json.Serialization;
using PlcMcp.Engineering.Domain;

namespace PlcMcp.Engineering.Plcopen;

/// <summary>Fixed defensive limits for the offline TC6 v2.01 LD subset.</summary>
public static class PlcopenLdExportLimits
{
    public const int MaxNetworks = 100;
    public const int MaxNodesPerNetwork = 256;
    public const int MaxTotalNodes = 2048;
    public const int MaxConnectionsPerNetwork = 512;
    public const int MaxTotalConnections = 4096;
    public const int MaxVariables = 512;
    public const int MaxPortsPerNode = 64;
    public const int MaxRequirementIdsPerItem = 64;
    public const int MaxIdentifierLength = 128;
    public const int MaxTextLength = 4096;
    public const int MaxTotalTextLength = 262144;
    public const int MaxExpandedConnections = 16384;
    public const int MaxXmlLength = 4194304;
    public const int MaxDiagnostics = 128;
    public const int MaxTimerPresetMs = 3600000;
}

/// <summary>No clock is consulted: the default timestamp is the Unix epoch.</summary>
public sealed record PlcopenLdExportOptions(
    string PouName = "MAIN",
    DateTimeOffset? CreationDateTime = null);

public sealed record PlcopenLdExportResult(
    [property: JsonPropertyName("success")] bool Success,
    [property: JsonPropertyName("xml")] string? Xml,
    [property: JsonPropertyName("sha256")] string? Sha256,
    [property: JsonPropertyName("schemaValidated")] bool SchemaValidated,
    [property: JsonPropertyName("diagnostics")] IReadOnlyList<EngineeringDiagnostic> Diagnostics)
{
    [JsonPropertyName("isVendorNative")] public bool IsVendorNative => false;
    [JsonPropertyName("vendorCompile")] public string VendorCompile => "not_run";
}
