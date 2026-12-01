namespace PlcMcp.Engineering.Inovance;

/// <summary>
/// Adapter that exposes the frozen static <see cref="AutoShopRuntimeDoctor"/> through the
/// injectable <see cref="IAutoShopRuntimeInspector"/> seam used by the AutoShop backend.
///
/// The adapter is deliberately thin: it adds no caching, no retries, and no fallback. A caller
/// that wants the real read-only vendor-DLL gate instead of the backend's local default should
/// pass <c>new AutoShopRuntimeDoctorInspector()</c> to
/// <c>AutoShopReuseBackend(ReuseConfiguration, IReuseProcessRunner?, IAutoShopRuntimeInspector)</c>.
/// </summary>
public sealed class AutoShopRuntimeDoctorInspector : IAutoShopRuntimeInspector
{
    /// <inheritdoc />
    public Task<ReuseResult> InspectAsync(
        string installDir,
        string profileJsonPath,
        CancellationToken cancellationToken = default) =>
        AutoShopRuntimeDoctor.InspectAsync(installDir, profileJsonPath, cancellationToken);
}
