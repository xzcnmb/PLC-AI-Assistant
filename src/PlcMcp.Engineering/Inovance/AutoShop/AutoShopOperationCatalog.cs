using System;
using System.Collections.Generic;

namespace PlcMcp.Engineering.Inovance;

/// <summary>Role of one CLI parameter; drives the C# pre-dispatch validation and path handling.</summary>
public enum AutoShopParameterRole
{
    /// <summary>Source directory parameter: must exist inside the workspace; snapshotted before and re-verified after every run.</summary>
    ReadDir,
    /// <summary>Fresh destination parameter (directory or output zip): must not exist, must be separated from all sources.</summary>
    NewPath,
    /// <summary>Within-project basename (the <c>file</c> parameter): no separators, no traversal.</summary>
    Basename,
    /// <summary>Required non-empty JSON string (query, texts, device).</summary>
    Text,
    /// <summary>Optional JSON boolean.</summary>
    Bool,
    /// <summary>Optional JSON integer.</summary>
    Int,
    /// <summary>Required non-empty JSON array (patches, changes).</summary>
    Array,
    /// <summary>SHA-256 hex string (64 hex chars, optional <c>algo:</c> prefix like upstream <c>_norm_sha</c>).</summary>
    Sha256,
}

/// <summary>One declared CLI parameter of an allowed operation.</summary>
public sealed record AutoShopParameter(string Name, AutoShopParameterRole Role, bool Required);

/// <summary>
/// Static, frozen description of one operation the AutoShop/H3U community CLI wrapper allows.
/// Mirrors <c>tools/InovanceAutoShop/autoshop_worker.py</c> (<c>ALLOWED_OPERATIONS</c> /
/// <c>NATIVE_OPERATIONS</c>) and the pinned upstream <c>TOOL_SPECS</c> parameter lists. The C#
/// layer validates operation names and every parameter type/requirement before dispatch.
/// </summary>
public sealed record AutoShopOperationSpec(
    string Name,
    bool Native,
    bool Mutating,
    IReadOnlyList<AutoShopParameter> Parameters)
{
    /// <summary>True when the operation may legitimately report <c>nativeCompiled=true</c> (invokes the vendor DLL).</summary>
    public bool CanReportNative => Native;
}

/// <summary>
/// Read-only registry of the AutoShop reuse operations. The backend rejects any operation name not
/// present here (fail closed) before touching the process runner.
/// </summary>
internal static class AutoShopOperationCatalog
{
    private static AutoShopParameter Read(string name, bool required = true) => new(name, AutoShopParameterRole.ReadDir, required);
    private static AutoShopParameter Dest(string name, bool required = true) => new(name, AutoShopParameterRole.NewPath, required);
    private static AutoShopParameter Base(string name, bool required = true) => new(name, AutoShopParameterRole.Basename, required);
    private static AutoShopParameter Text(string name, bool required = true) => new(name, AutoShopParameterRole.Text, required);
    private static AutoShopParameter Flag(string name) => new(name, AutoShopParameterRole.Bool, false);
    private static AutoShopParameter Number(string name) => new(name, AutoShopParameterRole.Int, false);
    private static AutoShopParameter Arr(string name, bool required = true) => new(name, AutoShopParameterRole.Array, required);
    private static AutoShopParameter Sha(string name, bool required = true) => new(name, AutoShopParameterRole.Sha256, required);

    private static AutoShopOperationSpec[] Build() => new[]
    {
        // ---- pure offline reads (no vendor DLL, no new copy) ----
        new AutoShopOperationSpec("capabilities", false, false, Array.Empty<AutoShopParameter>()),
        new AutoShopOperationSpec("project_inspect", false, false, new[] { Read("project") }),
        new AutoShopOperationSpec("il_read", false, false, new[] { Read("project"), Base("file") }),
        new AutoShopOperationSpec("project_search", false, false, new[]
        {
            Read("project"), Text("query"), Flag("case_sensitive"), Number("limit"), Number("context"),
        }),
        new AutoShopOperationSpec("project_xref", false, false, new[] { Read("project"), Text("device", required: false) }),
        new AutoShopOperationSpec("project_audit", false, false, new[] { Read("project") }),
        new AutoShopOperationSpec("project_diff", false, false, new[] { Read("before"), Read("after") }),

        // ---- native read (vendor DLL, no new copy) ----
        new AutoShopOperationSpec("symbols_read", true, false, new[] { Read("project") }),

        // ---- text mutations (new copy, no vendor DLL) ----
        new AutoShopOperationSpec("il_patch_copy", false, true, new[]
        {
            Read("project"), Base("file"), Sha("expected_sha256"),
            Text("old_text"), Text("new_text"), Dest("dest"), Flag("quarantine"),
        }),
        new AutoShopOperationSpec("il_batch_patch_copy", false, true, new[]
        {
            Read("project"), Dest("dest"), Arr("patches"),
        }),
        new AutoShopOperationSpec("package_project", false, true, new[]
        {
            Read("project"), Dest("out_zip"), Flag("include_stale"),
        }),
        new AutoShopOperationSpec("project_export", false, true, new[]
        {
            Read("project"), Dest("dest"),
        }),

        // ---- native compile (vendor DLL + fresh copy; top-level raw compile report) ----
        new AutoShopOperationSpec("native_compile_copy", true, true, new[] { Read("project"), Dest("dest") }),

        // ---- native language conversion (vendor DLL; raw compile evidence in dest/compiled/compile-report.json) ----
        new AutoShopOperationSpec("ld_to_il_copy", true, true, new[] { Read("project"), Base("file"), Dest("dest") }),
        new AutoShopOperationSpec("il_to_ld_copy", true, true, new[] { Read("project"), Base("file"), Dest("dest") }),

        // ---- native symbol write-back (raw compile evidence in dest/compile-report.json) ----
        new AutoShopOperationSpec("symbols_patch_copy", true, true, new[]
        {
            Read("project"), Dest("dest"), Sha("expected_sha256"), Arr("changes"),
        }),

        // ---- workflow compositions (native; upstream publishes only stage summaries) ----
        new AutoShopOperationSpec("project_build_copy", true, true, new[]
        {
            Read("project"), Dest("dest"), Arr("patches", required: false), Flag("convert_all"),
        }),
        new AutoShopOperationSpec("project_convert_all_copy", true, true, new[] { Read("project"), Dest("dest") }),
    };

    private static readonly Dictionary<string, AutoShopOperationSpec> ByName =
        Build().ToDictionary(s => s.Name, StringComparer.Ordinal);

    /// <summary>
    /// The only parameter name that is accepted and then removed instead of validated: the
    /// wrapper always receives the configured install directory as a top-level envelope field,
    /// never as a caller argument.
    /// </summary>
    public const string StrippedInstallDirParam = "install_dir";

    public static bool TryGet(string name, out AutoShopOperationSpec spec)
    {
        if (!string.IsNullOrWhiteSpace(name) && ByName.TryGetValue(name.Trim(), out var found))
        {
            spec = found;
            return true;
        }
        spec = null!;
        return false;
    }

    /// <summary>Operation names allowed to be dispatched (upstream names).</summary>
    public static IReadOnlyCollection<string> AllowedOperations => ByName.Keys;
}
