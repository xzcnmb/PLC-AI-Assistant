namespace PlcMcp.Engineering.Inovance;

/// <summary>
/// One entry of the frozen InoProShop operation whitelist (docs/inovance-reuse-contracts.md §InoProShop).
/// Every operation in this catalog is executed by the InoProShop IDE itself
/// (<c>--noUI --noConsole --profile=… --runscript=…</c>) against a disposable working copy, therefore
/// <b>all</b> of them are gated by <see cref="ReuseConfiguration.EnableOfflineBuild"/>.
/// </summary>
public sealed record InoProShopOperationSpec(
    string Name,
    bool RequiresPouPath,
    bool RequiresPouCode,
    bool RequiresExpectedHash,
    bool RequiresOutputPath,
    bool ProducesBuild);

/// <summary>
/// Fixed operation whitelist for the InoProShop backend. Anything not listed here never reaches the
/// driver: there is no "run arbitrary script", no online/download/force and no session attach entry point.
/// </summary>
public static class InoProShopOperationCatalog
{
    /// <summary>Read-only doctor operation (delegates to <c>IReuseBackend.DoctorAsync</c>; never starts the IDE).</summary>
    public const string DoctorOperation = "doctor";

    public const string Inspect = "inspect";
    public const string ReadPou = "read_pou";
    public const string SetPouCode = "set_pou_code";
    public const string Compile = "compile";
    public const string Export = "export";

    private static readonly Dictionary<string, InoProShopOperationSpec> Specs =
        new(StringComparer.OrdinalIgnoreCase)
        {
            [Inspect] = new(Inspect, false, false, false, false, false),
            [ReadPou] = new(ReadPou, true, false, false, false, false),
            [SetPouCode] = new(SetPouCode, true, true, true, false, false),
            [Compile] = new(Compile, false, false, false, false, true),
            [Export] = new(Export, false, false, false, true, false),
        };

    public static IReadOnlyCollection<string> Names => Specs.Keys;

    public static bool TryGet(string? operation, out InoProShopOperationSpec spec)
    {
        spec = null!;
        if (string.IsNullOrWhiteSpace(operation))
            return false;
        if (!Specs.TryGetValue(operation.Trim(), out var found))
            return false;
        spec = found;
        return true;
    }
}
