using System.Text.Json;
using System.Text.Json.Serialization;
using PlcMcp.Engineering.Domain;
using PlcMcp.Server.Governance;

namespace PlcMcp.Server.Mcp;

internal static class EngineeringOfflineReviewBundleMcpHandlers
{
    private static readonly JsonSerializerOptions Options = new(EngineeringJson.Options)
    {
        MaxDepth = 32, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public static async Task<object> ExportAsync(JsonElement args, CancellationToken cancellationToken,
        EngineeringProjectArtifactStore store, string artifactRoot)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            if (args.ValueKind != JsonValueKind.Object || HasDuplicateFields(args)
                || args.EnumerateObject().Any(p => p.Name != "payload")
                || !args.TryGetProperty("payload", out JsonElement payload) || payload.ValueKind != JsonValueKind.String)
                return Invalid("E_WORKFLOW_PAYLOAD_REQUIRED", "A JSON string payload is required.");
            string json = payload.GetString()!;
            if (json.Length is 0 or > EngineeringWorkflowMcpHandlers.MaxPayloadChars)
                return Invalid("E_WORKFLOW_PAYLOAD_SIZE", "Export payload exceeds the accepted size.");
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return Invalid("E_WORKFLOW_SCHEMA", "Export payload must be an object.");
            // Reject ambiguous envelopes before dispatch. Parsing preserves every duplicate field, and
            // TryGetProperty resolves a repeated name to the last occurrence, which is the same value the
            // bound request model uses, so the earlier value would be silently ignored. A payload that
            // names one field twice is ambiguous, and callers must supply exactly one value per field.
            if (HasDuplicateFields(document.RootElement))
                return Invalid("E_BUNDLE_REQUEST", "Duplicate envelope fields are not allowed.");
            if (document.RootElement.TryGetProperty("packageKind", out JsonElement kind)
                && kind.ValueKind == JsonValueKind.String && kind.GetString() == "plcopen_ld_xml")
                return await EngineeringPlcopenExportMcpHandlers.ExportAsync(document.RootElement, cancellationToken, store).ConfigureAwait(false);
            if (!document.RootElement.TryGetProperty("packageKind", out JsonElement packageKind)
                || packageKind.ValueKind != JsonValueKind.String || packageKind.GetString() != "offline_review_bundle")
                return await EngineeringWorkflowMcpHandlers.UnsupportedBuildAsync(args, cancellationToken).ConfigureAwait(false);

            var request = JsonSerializer.Deserialize<ExportRequest>(json, Options);
            if (request is null || string.IsNullOrWhiteSpace(request.ProjectId) || request.ArtifactIds is null)
                return Invalid("E_BUNDLE_REQUEST", "projectId and an explicit artifactIds array are required.");
            var exporter = new EngineeringOfflineReviewBundleExporter(store, artifactRoot,
                new(MaxZipBytes: EngineeringProjectArtifactStore.MaxReviewBundleBytes));
            EngineeringOfflineReviewBundle bundle = exporter.Export(request.ProjectId, request.ArtifactIds, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            StoredEngineeringArtifact artifact = store.SaveOfflineReviewBundle(request.ProjectId, bundle);
            return new
            {
                status = "exported", capabilityStatus = "Experimental", packageKind = "offline_review_bundle",
                projectId = request.ProjectId, artifact, manifestSha256 = bundle.ManifestSha256,
                isVendorNativePackage = false, vendorCompile = new { status = "not_run" },
                reviewStatus = "pending", approvalStatus = "not_verified"
            };
        }
        catch (EngineeringOfflineReviewBundleException ex) { return Invalid(ex.Code, ex.Message); }
        catch (EngineeringProjectStoreException ex) { return Invalid(ex.Code, ex.Message); }
        catch (JsonException) { return Invalid("E_WORKFLOW_SCHEMA", "Export payload does not match the supported schema."); }
        catch (ArgumentException) { return Invalid("E_BUNDLE_REQUEST", "The review bundle request is invalid."); }
        catch (IOException) { return Invalid("E_BUNDLE_IO", "The controlled artifact snapshot could not be read or published."); }
        catch (UnauthorizedAccessException) { return Invalid("E_BUNDLE_IO", "The controlled artifact snapshot is unavailable."); }
    }

    private static object Invalid(string code, string message) => new
    {
        status = "not_exported", capabilityStatus = "Experimental", isVendorNativePackage = false,
        vendorCompile = new { status = "not_run" },
        diagnostics = new[] { new { code, message, path = "payload", severity = "Error" } }
    };

    /// <summary>
    /// True when one field name occurs more than once in the same object, compared ordinally. Enumeration
    /// reports every duplicate while a name lookup resolves to the last occurrence, so a repeated field in
    /// the envelope that decides dispatch makes the request ambiguous and is rejected rather than resolved.
    /// </summary>
    private static bool HasDuplicateFields(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object) return false;
        HashSet<string> seen = new(StringComparer.Ordinal);
        foreach (JsonProperty property in element.EnumerateObject())
        {
            if (!seen.Add(property.Name)) return true;
        }

        return false;
    }

    private sealed record ExportRequest(string PackageKind, string ProjectId, IReadOnlyList<string> ArtifactIds);
}
