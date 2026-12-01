using System.Security.Cryptography;
using System.Text.Json;

namespace PlcMcp.Engineering.Inovance;

/// <summary>
/// Read-only AutoShop/H3U runtime environment doctor.
///
/// It answers exactly one question: <em>does this install directory still carry the vendor
/// components the pinned profile fingerprints, byte for byte?</em> The answer is derived from
/// files and SHA-256 digests only. Nothing here starts a process, loads a vendor DLL, reads an
/// environment variable, writes a file, or contacts a device, so a passing result is <b>not</b>
/// evidence that the IDE, the compiler, or an H3U CPU works.
///
/// Semantics are inherited from the pinned upstream implementation
/// (<c>tools/InovanceAutoShop/upstream/src/autoshop_mcp/compiler.py</c>, <c>runtime_status</c>)
/// at MIT AutoShop revision 3b511a9be8b7b814223d96f1a84feb73181977a4:
/// every component declared by <c>profile.json</c> must exist under the install directory and
/// match its declared digest, and a matching <c>mfc90.dll</c> must be resolvable inside the
/// install directory. A mismatch is reported as Unsupported. The gate is never lowered, the
/// profile is never re-hashed, and no WinSxS scan is performed (upstream only does that behind
/// its own environment-variable opt-in; the caller here supplies explicit paths only).
/// </summary>
public static class AutoShopRuntimeDoctor
{
    /// <summary>CPU family this doctor qualifies; anything else is Unsupported by construction.</summary>
    public const string SupportedModel = "H3U";

    /// <summary>Native backend name used by the pinned profile and by the wrapper's results.</summary>
    public const string Backend = "vendor-dll-x86-child";

    /// <summary>Identifier of the vendor runtime gate.</summary>
    public const string Gate = "vendor-dll-sha256-fingerprint";

    /// <summary>Immutable SHA-256 of the MIT upstream profile at the reviewed commit.</summary>
    public const string PinnedProfileSha256 = "156ccb3094b2fa59f148a8af54b2eaa5a9dab3e32e6893c9c29b10a19318d7f0";

    /// <summary>Optional upstream native host, reported as evidence only (never gated here).</summary>
    public const string NativeHostFileName = "host.exe";

    /// <summary>
    /// Components the pinned H3U profile must declare. Missing any of them means the profile no
    /// longer describes the runtime this backend needs, so the doctor fails closed.
    /// </summary>
    public static readonly IReadOnlyList<string> RequiredFiles = new[]
    {
        "Global.dll",
        "Converter.dll",
        "Parser.dll",
        "device/H3U.dll",
    };

    /// <summary>
    /// Locations searched for the MFC 9.0 runtime, relative to the install directory. This
    /// mirrors the upstream candidate list minus the machine-global WinSxS scan.
    /// </summary>
    public static readonly IReadOnlyList<string> MfcCandidateFiles = new[]
    {
        "mfc90.dll",
        "Microsoft.VC90.MFC/mfc90.dll",
    };

    /// <summary>
    /// Inspects <paramref name="installDir"/> against the pinned native
    /// <paramref name="profileJsonPath"/>. Read-only; cancellation is propagated as
    /// <see cref="OperationCanceledException"/> and never converted into a result.
    /// </summary>
    /// <returns>
    /// <c>Success=true</c> with code <c>ok</c> only when every declared component and the MFC
    /// runtime match. Every other outcome is <c>Success=false</c> with a specific code and a
    /// <c>data</c> payload carrying the actual/expected evidence.
    /// </returns>
    public static async Task<ReuseResult> InspectAsync(
        string installDir,
        string profileJsonPath,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var evidence = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["available"] = false,
            ["readOnly"] = true,
            ["processStarted"] = false,
            ["nativeCompiled"] = false,
            ["ideVerified"] = false,
            ["deviceContact"] = false,
            ["gate"] = Gate,
            ["backend"] = Backend,
            ["supportedModel"] = SupportedModel,
            ["guiRequired"] = false,
            ["installDir"] = installDir,
            ["profilePath"] = profileJsonPath,
            ["requiredFiles"] = RequiredFiles,
        };

        if (string.IsNullOrWhiteSpace(installDir) || string.IsNullOrWhiteSpace(profileJsonPath))
        {
            return Fail("autoshop_not_configured",
                "AutoShop install directory or native profile path is not configured; the H3U vendor runtime gate cannot be evaluated.",
                evidence,
                "installDir and profileJsonPath must both be explicit absolute paths");
        }

        // ---- install directory ---------------------------------------------------------
        if (!Path.IsPathRooted(installDir))
            return Fail("install_dir_not_absolute",
                "AutoShop install directory must be an absolute path: " + installDir,
                evidence, "installDir is not rooted");

        string installDirFull;
        try
        {
            installDirFull = Path.GetFullPath(installDir);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return Fail("install_dir_invalid",
                "AutoShop install directory path is not usable: " + ex.Message,
                evidence, ex.Message);
        }

        evidence["installDir"] = installDirFull;

        if (!Directory.Exists(installDirFull))
            return Fail("install_dir_missing",
                "AutoShop install directory does not exist: " + installDirFull,
                evidence, "install directory missing");

        if (IsReparsePoint(installDirFull, out _))
            return Fail("install_dir_is_link",
                "AutoShop install directory is a reparse point (symlink/junction); refusing to fingerprint through it: " + installDirFull,
                evidence, "install directory is a reparse point");

        // ---- profile document ----------------------------------------------------------
        if (!Path.IsPathRooted(profileJsonPath))
            return Fail("profile_path_not_absolute",
                "Native profile path must be an absolute path: " + profileJsonPath,
                evidence, "profileJsonPath is not rooted");

        string profilePathFull;
        try
        {
            profilePathFull = Path.GetFullPath(profileJsonPath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return Fail("profile_path_invalid",
                "Native profile path is not usable: " + ex.Message,
                evidence, ex.Message);
        }

        evidence["profilePath"] = profilePathFull;

        if (!File.Exists(profilePathFull))
            return Fail("profile_missing",
                "Native profile JSON does not exist: " + profilePathFull,
                evidence, "profile document missing");

        if (IsReparsePoint(profilePathFull, out _))
            return Fail("profile_is_link",
                "Native profile is a reparse point (symlink/junction); refusing to read the gate definition through it: " + profilePathFull,
                evidence, "profile document is a reparse point");

        byte[] profileBytes;
        try
        {
            var info = new FileInfo(profilePathFull);
            if (info.Length > AutoShopNativeProfileReader.MaxProfileBytes)
                return Fail("profile_too_large",
                    $"Native profile is {info.Length} bytes, above the {AutoShopNativeProfileReader.MaxProfileBytes} byte limit.",
                    evidence, "profile document too large");

            profileBytes = await File.ReadAllBytesAsync(profilePathFull, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Fail("profile_unreadable",
                "Native profile cannot be read: " + ex.Message,
                evidence, ex.Message);
        }

        cancellationToken.ThrowIfCancellationRequested();

        var profileSha256 = Convert.ToHexString(SHA256.HashData(profileBytes)).ToLowerInvariant();
        evidence["profileSha256"] = profileSha256;
        evidence["pinnedProfileSha256"] = PinnedProfileSha256;
        evidence["profileLength"] = profileBytes.LongLength;

        var parse = AutoShopNativeProfileReader.Read(profileBytes, profileSha256, profileBytes.LongLength);
        if (!parse.Success)
        {
            evidence["profileProblems"] = parse.Problems;
            return Fail(parse.Code, parse.Message, evidence, parse.Problems.ToArray());
        }

        if (!string.Equals(profileSha256, PinnedProfileSha256, StringComparison.Ordinal))
        {
            return Fail("profile_fingerprint_mismatch",
                "Native profile SHA-256 does not match the reviewed upstream profile; changing declared DLL hashes cannot relax this gate.",
                evidence, $"expected {PinnedProfileSha256}, actual {profileSha256}");
        }

        var profile = parse.Profile!;
        evidence["profile"] = profile.ProfileId;
        evidence["profileVersionEvidence"] = new
        {
            model = profile.Model,
            vendorVersion = profile.VendorVersion,
            localRevision = profile.LocalRevision,
            source = "profile identifier",
        };
        evidence["mfcExpectedSha256"] = profile.MfcSha256;

        // ---- model + required component coverage ---------------------------------------
        if (!string.Equals(profile.Model, "h3u", StringComparison.OrdinalIgnoreCase))
            return Fail("profile_model_unsupported",
                $"Native profile '{profile.ProfileId}' targets model family '{profile.Model}'; this backend only qualifies H3U.",
                evidence, "profile model is not h3u");

        var declaredPaths = new HashSet<string>(profile.Files.Select(f => f.RelativePath), StringComparer.OrdinalIgnoreCase);
        var missingRequired = RequiredFiles.Where(r => !declaredPaths.Contains(r)).ToArray();
        if (missingRequired.Length > 0)
        {
            evidence["missingRequiredFiles"] = missingRequired;
            return Fail("profile_required_file_missing",
                "Native profile does not declare required H3U components: " + string.Join(", ", missingRequired) + ".",
                evidence, missingRequired.Select(m => "required component not declared: " + m).ToArray());
        }

        // ---- per-component fingerprint --------------------------------------------------
        var checkedFiles = new List<object>(profile.Files.Count);
        var mismatches = new List<string>();
        var problems = new List<string>();

        foreach (var file in profile.Files)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var relative = file.RelativePath;
            string? actualSha = null;
            long? length = null;
            string status;

            var candidate = Path.GetFullPath(Path.Combine(installDirFull, relative.Replace('/', Path.DirectorySeparatorChar)));
            if (!IsWithin(installDirFull, candidate))
            {
                status = "escape";
                mismatches.Add(relative);
                problems.Add(relative + ": resolved outside the install directory");
            }
            else if (TryFindReparsePoint(installDirFull, relative, out var linkPath))
            {
                status = "link";
                mismatches.Add(relative);
                problems.Add(relative + ": path traverses a reparse point (" + linkPath + ")");
            }
            else if (!File.Exists(candidate))
            {
                status = "missing";
                mismatches.Add(relative);
                problems.Add(relative + ": file is missing");
            }
            else
            {
                try
                {
                    length = new FileInfo(candidate).Length;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    length = null;
                }

                actualSha = await TryHashAsync(candidate, cancellationToken).ConfigureAwait(false);
                if (actualSha is null)
                {
                    status = "unreadable";
                    mismatches.Add(relative);
                    problems.Add(relative + ": file cannot be read");
                }
                else if (!string.Equals(actualSha, file.Sha256, StringComparison.Ordinal))
                {
                    status = "mismatch";
                    mismatches.Add(relative);
                    problems.Add(relative + ": SHA-256 mismatch (expected " + file.Sha256 + ", actual " + actualSha + ")");
                }
                else
                {
                    status = "match";
                }
            }

            checkedFiles.Add(new
            {
                relativePath = relative,
                declaredName = file.DeclaredName,
                expectedSha256 = file.Sha256,
                actualSha256 = actualSha,
                length,
                status,
            });
        }

        evidence["checkedFiles"] = checkedFiles;

        // ---- MFC 9.0 runtime ------------------------------------------------------------
        // Only resolved when the vendor set matched, mirroring upstream: a vendor mismatch
        // already fails the gate and a WinSxS-style scan must not paper over it.
        object mfcEvidence;
        if (mismatches.Count == 0)
        {
            var candidates = new List<object>(MfcCandidateFiles.Count);
            string? matchedPath = null;
            var anyPresent = false;

            foreach (var candidateRelative in MfcCandidateFiles)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var candidatePath = Path.GetFullPath(Path.Combine(installDirFull, candidateRelative.Replace('/', Path.DirectorySeparatorChar)));
                if (!IsWithin(installDirFull, candidatePath) || TryFindReparsePoint(installDirFull, candidateRelative, out _))
                {
                    candidates.Add(new { relativePath = candidateRelative, present = false, sha256 = (string?)null, status = "rejected_path" });
                    continue;
                }

                if (!File.Exists(candidatePath))
                {
                    candidates.Add(new { relativePath = candidateRelative, present = false, sha256 = (string?)null, status = "missing" });
                    continue;
                }

                anyPresent = true;
                var sha = await TryHashAsync(candidatePath, cancellationToken).ConfigureAwait(false);
                bool matches = sha is not null && string.Equals(sha, profile.MfcSha256, StringComparison.Ordinal);
                candidates.Add(new
                {
                    relativePath = candidateRelative,
                    present = true,
                    sha256 = sha,
                    status = matches ? "match" : sha is null ? "unreadable" : "mismatch",
                });

                if (matches && matchedPath is null)
                    matchedPath = candidatePath;
            }

            if (matchedPath is null)
            {
                mismatches.Add("mfc90.dll");
                problems.Add(anyPresent
                    ? "mfc90.dll: SHA-256 mismatch (expected " + profile.MfcSha256 + ")"
                    : "mfc90.dll: not present in the install directory");
            }

            mfcEvidence = new
            {
                @checked = true,
                expectedSha256 = profile.MfcSha256,
                candidates,
                matchedPath,
                status = matchedPath is not null ? "match" : anyPresent ? "mismatch" : "missing",
            };
        }
        else
        {
            mfcEvidence = new
            {
                @checked = false,
                expectedSha256 = profile.MfcSha256,
                candidates = Array.Empty<object>(),
                matchedPath = (string?)null,
                status = "skipped_after_vendor_mismatch",
            };
        }

        evidence["mfc"] = mfcEvidence;

        // ---- upstream native host (evidence only) ---------------------------------------
        // The wrapper's own runtime_status is authoritative for host.exe; recording it here
        // keeps the report honest without inventing a second gate.
        var hostPath = Path.Combine(Path.GetDirectoryName(profilePathFull) ?? installDirFull, NativeHostFileName);
        evidence["nativeHost"] = new
        {
            path = hostPath,
            present = File.Exists(hostPath),
            gated = false,
            note = "informational: the AutoShop wrapper re-checks host.exe before spawning the native backend",
        };

        evidence["mismatches"] = mismatches;

        if (mismatches.Count > 0)
        {
            evidence["diagnostics"] = problems;
            return new ReuseResult(false, "native_runtime_unavailable",
                "AutoShop H3U native runtime unavailable: " + string.Join("; ", problems)
                + ". Unsupported for native operations; the profile is never re-hashed to bypass a version mismatch.",
                Serialize(evidence));
        }

        evidence["available"] = true;
        return new ReuseResult(true, "ok",
            $"H3U vendor runtime fingerprint gate passed for profile '{profile.ProfileId}' "
            + $"(AutoShop {profile.VendorVersion}, local revision {profile.LocalRevision}). "
            + "Static file/SHA-256 evidence only: no process was started, no vendor DLL was loaded, "
            + "and this does not verify IDE, compiler, or CPU behaviour.",
            Serialize(evidence));
    }

    // ------------------------------------------------------------------ helpers

    private static ReuseResult Fail(string code, string message, Dictionary<string, object?> evidence, params string[] diagnostics)
    {
        evidence["available"] = false;
        evidence["diagnostics"] = diagnostics;
        return new ReuseResult(false, code, message, Serialize(evidence));
    }

    private static JsonElement Serialize(Dictionary<string, object?> evidence) =>
        JsonSerializer.SerializeToElement(evidence);

    private static async Task<string?> TryHashAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                81920,
                FileOptions.Asynchronous | FileOptions.SequentialScan);

            var digest = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
            return Convert.ToHexString(digest).ToLowerInvariant();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool IsWithin(string rootFullPath, string candidateFullPath)
    {
        var root = Path.TrimEndingDirectorySeparator(rootFullPath);
        var separator = Path.DirectorySeparatorChar;
        if (string.Equals(candidateFullPath, root, StringComparison.OrdinalIgnoreCase))
            return false; // a component path must never resolve to the directory itself

        return candidateFullPath.StartsWith(root + separator, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsReparsePoint(string path, out string? linkPath)
    {
        linkPath = null;
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0)
                return false;

            linkPath = path;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    private static bool TryFindReparsePoint(string rootFullPath, string relativePath, out string? linkPath)
    {
        linkPath = null;
        var current = rootFullPath;
        foreach (var segment in relativePath.Split('/'))
        {
            current = Path.Combine(current, segment);
            if (!File.Exists(current) && !Directory.Exists(current))
                return false;

            if (IsReparsePoint(current, out var found))
            {
                linkPath = found;
                return true;
            }
        }

        return false;
    }
}
