namespace PlcMcp.Engineering.Inovance;

/// <summary>
/// Job-level operation gate. <see cref="ReuseJobService"/> rejects an operation before a record is
/// persisted or a backend is touched, so a typo can never reach a vendor process.
/// <para>
/// The lists below mirror the frozen whitelists of docs/inovance-reuse-contracts.md
/// (AutoShop wrapper <c>ALLOWED_OPERATIONS</c>, InoProShop <c>inspect|read_pou|set_pou_code|compile|export</c>).
/// They are deliberately duplicated here instead of referencing the backend catalogs: the job layer
/// stays independent of adapter internals and both layers fail closed on their own. The adapters
/// re-validate every argument, path and build gate; this gate only decides whether a job exists at all.
/// </para>
/// </summary>
internal static class ReuseOperationPolicy
{
    /// <summary>Reserved read-only operation routed to <see cref="IReuseBackend.DoctorAsync"/>.</summary>
    public const string DoctorOperation = "doctor";

    private const string AutoShopBackendId = "autoshop-h3u";
    private const string InoProShopBackendId = "inoproshop";
    private const int MaxOperationLength = 64;

    private static readonly HashSet<string> AutoShopOperations = new(StringComparer.Ordinal)
    {
        "capabilities",
        "project_inspect",
        "il_read",
        "project_search",
        "project_xref",
        "project_audit",
        "project_export",
        "project_diff",
        "il_patch_copy",
        "il_batch_patch_copy",
        "package_project",
        "native_compile_copy",
        "ld_to_il_copy",
        "il_to_ld_copy",
        "symbols_read",
        "symbols_patch_copy",
        "project_build_copy",
        "project_convert_all_copy",
    };

    private static readonly HashSet<string> InoProShopOperations = new(StringComparer.Ordinal)
    {
        "inspect",
        "read_pou",
        "set_pou_code",
        "compile",
        "export",
    };

    /// <summary>True when the operation is the reserved doctor operation (never sent to <c>ExecuteAsync</c>).</summary>
    public static bool IsDoctor(string? operation) =>
        string.Equals(operation, DoctorOperation, StringComparison.Ordinal);

    /// <summary>
    /// Validates the operation for a registered backend and returns the exact name to persist.
    /// Names are case-sensitive and never trimmed: the client must send the catalog name verbatim.
    /// </summary>
    public static string RequireOperation(string backendId, string? operation, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(operation))
            throw new ArgumentException("operation is required.", parameterName);

        if (IsDoctor(operation))
            return DoctorOperation;

        if (string.Equals(backendId, AutoShopBackendId, StringComparison.Ordinal))
        {
            return AutoShopOperations.Contains(operation)
                ? operation
                : throw new ArgumentException(
                    $"Operation '{operation}' is not part of the frozen AutoShop/H3U reuse whitelist. " +
                    "Allowed operations: doctor, " + string.Join(", ", AutoShopOperations.OrderBy(o => o, StringComparer.Ordinal)) + ".",
                    parameterName);
        }

        if (string.Equals(backendId, InoProShopBackendId, StringComparison.Ordinal))
        {
            return InoProShopOperations.Contains(operation)
                ? operation
                : throw new ArgumentException(
                    $"Operation '{operation}' is not part of the frozen InoProShop reuse whitelist. " +
                    "Allowed operations: doctor, " + string.Join(", ", InoProShopOperations.OrderBy(o => o, StringComparer.Ordinal)) + ".",
                    parameterName);
        }

        // A host may register additional backends in the future. The frozen contract only defines the
        // two ids above, so for any other registered backend the job layer cannot enumerate its
        // operation space: it only enforces a safe lowercase token and leaves the whitelist to the
        // backend, which must fail closed itself (IReuseBackend contract).
        return IsSafeOperationToken(operation)
            ? operation
            : throw new ArgumentException(
                $"Operation '{operation}' is not a valid reuse operation token for backend '{backendId}'.",
                parameterName);
    }

    /// <summary>Lowercase identifier token: <c>[a-z][a-z0-9_]{0,63}</c>. No paths, dots, spaces or control characters.</summary>
    public static bool IsSafeOperationToken(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > MaxOperationLength)
            return false;
        if (!char.IsAsciiLetterLower(value[0]))
            return false;
        for (int index = 1; index < value.Length; index++)
        {
            var character = value[index];
            if (!(char.IsAsciiLetterLower(character) || char.IsAsciiDigit(character) || character == '_'))
                return false;
        }
        return true;
    }
}
