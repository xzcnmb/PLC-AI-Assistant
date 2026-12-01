using PlcMcp.Engineering.Backends.Codesys;
using PlcMcp.Engineering.Backends.Mitsubishi.GxWorks2;
using PlcMcp.Engineering.Backends.Mitsubishi.GxWorks3;
using PlcMcp.Engineering.Backends.Omron.Cx;
using PlcMcp.Engineering.Backends.Omron.Sysmac;
using PlcMcp.Engineering.Backends.Siemens.Smart;
using PlcMcp.Engineering.Backends.Siemens.Tia;

namespace PlcMcp.Engineering.Backends;

/// <summary>
/// Lookup table of the ladder engineering backends this build knows about, keyed by
/// <see cref="VendorIdentity.VendorId"/>. The registry is deliberately dumb: it owns no files, launches no IDE, opens no
/// project and talks to no PLC. It only answers "which backend serves vendor id X".
/// <para>
/// Keys are matched case-insensitively (surrounding whitespace is ignored) because vendor ids come from tools, CLI
/// arguments and JSON payloads that are not consistently cased. Canonical spelling is always
/// <see cref="VendorIdentity.VendorId"/> (lower case, hyphen separated).
/// </para>
/// <para>
/// <b>Scope.</b> <see cref="CreateDefault"/> registers exactly the seven offline vendors of <see cref="VendorIdentity"/>:
/// CODESYS (<c>codesys</c>), Omron Sysmac (<c>omron-sysmac</c>), Omron CX-Programmer (<c>omron-cx-programmer</c>),
/// Mitsubishi GX Works3 (<c>mitsubishi-gxworks3</c>), Mitsubishi GX Works2 (<c>mitsubishi-gxworks2</c>),
/// Siemens TIA Portal (<c>siemens-tia-portal</c>) and Siemens STEP 7-Micro/WIN SMART (<c>siemens-smart</c>). Inovance
/// (AutoShop) and Keyence are intentionally absent: they are not part of this contract and must not be advertised here.
/// </para>
/// </summary>
public sealed class LadderBackendRegistry
{
    private readonly IReadOnlyList<ILadderEngineeringBackend> _backends;
    private readonly Dictionary<string, ILadderEngineeringBackend> _byVendorId;

    /// <summary>
    /// Builds a registry from <paramref name="backends"/> in enumeration order. The list is copied, so later changes to the
    /// caller's collection do not affect the registry.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="backends"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// An element is <see langword="null"/>, exposes a <see langword="null"/> <see cref="ILadderEngineeringBackend.Identity"/>,
    /// has an empty <see cref="VendorIdentity.VendorId"/>, or repeats a vendor id already registered (case-insensitively).
    /// </exception>
    public LadderBackendRegistry(IEnumerable<ILadderEngineeringBackend> backends)
    {
        ArgumentNullException.ThrowIfNull(backends);

        var ordered = new List<ILadderEngineeringBackend>();
        var byVendorId = new Dictionary<string, ILadderEngineeringBackend>(StringComparer.OrdinalIgnoreCase);

        foreach (var backend in backends)
        {
            if (backend is null)
            {
                throw new ArgumentException(
                    $"Backend #{ordered.Count} is null; a ladder backend registry cannot contain null entries.", nameof(backends));
            }

            var identity = backend.Identity
                ?? throw new ArgumentException(
                    $"Backend #{ordered.Count} ({backend.GetType().FullName}) exposes a null Identity; the vendor id is the registry key and is required.",
                    nameof(backends));

            if (string.IsNullOrWhiteSpace(identity.VendorId))
            {
                throw new ArgumentException(
                    $"Backend #{ordered.Count} ({backend.GetType().FullName}) exposes an empty vendor id; the vendor id is the registry key and is required.",
                    nameof(backends));
            }

            if (!byVendorId.TryAdd(identity.VendorId, backend))
            {
                throw new ArgumentException(
                    $"Vendor id '{identity.VendorId}' is registered twice: backend #{ordered.Count} ({backend.GetType().FullName}) collides with " +
                    $"{byVendorId[identity.VendorId].GetType().FullName}. Vendor ids are matched case-insensitively.",
                    nameof(backends));
            }

            ordered.Add(backend);
        }

        _backends = ordered.AsReadOnly();
        _byVendorId = byVendorId;
    }

    /// <summary>All registered backends in registration order (never <see langword="null"/>, read-only).</summary>
    public IReadOnlyList<ILadderEngineeringBackend> Backends => _backends;

    /// <summary>
    /// The seven offline backends this build ships, in canonical order: CODESYS, Omron Sysmac, Omron CX-Programmer,
    /// Mitsubishi GX Works3, Mitsubishi GX Works2, Siemens TIA Portal, Siemens STEP 7-Micro/WIN SMART.
    /// Construction is side-effect free — no IDE is located or launched, no port is opened.
    /// </summary>
    public static LadderBackendRegistry CreateDefault() => new(
    [
        new CodesysEngineeringBackend(),
        new SysmacStudioEngineeringBackend(),
        new CxMnemonicBackend(),
        new GxWorks3EngineeringBackend(),
        new GxWorks2EngineeringBackend(),
        new TiaPortalEngineeringBackend(),
        new SmartLadderEngineeringBackend()
    ]);

    /// <summary>
    /// Resolves <paramref name="vendorId"/> case-insensitively. Returns <see langword="false"/> (and a
    /// <see langword="null"/> backend) for <see langword="null"/>, empty or unknown ids instead of throwing, so callers can
    /// probe optional vendors.
    /// </summary>
    public bool TryGet(string? vendorId, out ILadderEngineeringBackend? backend)
    {
        if (string.IsNullOrWhiteSpace(vendorId))
        {
            backend = null;
            return false;
        }

        return _byVendorId.TryGetValue(vendorId.Trim(), out backend);
    }

    /// <summary>
    /// Resolves <paramref name="vendorId"/> case-insensitively or throws.
    /// </summary>
    /// <exception cref="KeyNotFoundException">The id is unknown (or <see langword="null"/>/empty).</exception>
    public ILadderEngineeringBackend GetRequired(string vendorId)
    {
        if (TryGet(vendorId, out var backend) && backend is not null)
        {
            return backend;
        }

        throw new KeyNotFoundException(
            $"No ladder engineering backend is registered for vendor id '{vendorId}'. " +
            $"Registered vendor ids: {string.Join(", ", _byVendorId.Keys)}.");
    }
}
