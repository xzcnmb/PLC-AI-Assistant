using System;
using System.Threading;
using System.Threading.Tasks;

namespace PlcMcp.Engineering.Inovance;

/// <summary>
/// Read-only native-runtime inspection seam used by <see cref="AutoShopReuseBackend"/>. The
/// default implementation delegates to the shared static <see cref="AutoShopRuntimeDoctor"/>;
/// tests may inject a fake. Implementations must be strictly read-only (files + hashes): never
/// start a process, never load a vendor DLL, never contact a device. The backend intentionally
/// calls this on every doctor request and before every native operation (no caching) so a
/// swapped vendor DLL or a corrected configuration takes effect immediately.
/// </summary>
public interface IAutoShopRuntimeInspector
{
    Task<ReuseResult> InspectAsync(string installDir, string profileJsonPath, CancellationToken cancellationToken = default);
}

/// <summary>
/// Default inspector: a pure delegation to the frozen shared <see cref="AutoShopRuntimeDoctor"/>
/// (Inovance/Doctor). No caching, no retries, no relaxation of the fingerprint gate.
/// </summary>
internal sealed class LocalAutoShopRuntimeInspector : IAutoShopRuntimeInspector
{
    public Task<ReuseResult> InspectAsync(string installDir, string profileJsonPath, CancellationToken cancellationToken = default) =>
        AutoShopRuntimeDoctor.InspectAsync(installDir, profileJsonPath, cancellationToken);
}
