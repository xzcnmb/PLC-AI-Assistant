using System.Text.Json;
using System.Text.Json.Serialization;
using PlcMcp.Engineering.Domain;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Models;
using PlcMcp.Engineering.Plcopen;
using PlcMcp.Server.Governance;

namespace PlcMcp.Server.Mcp;

internal static class EngineeringPlcopenExportMcpHandlers
{
    private static readonly JsonSerializerOptions Options = new(EngineeringJson.Options)
    {
        MaxDepth = 64, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public static Task<object> ExportAsync(JsonElement payload, CancellationToken cancellationToken,
        EngineeringProjectArtifactStore store)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            if (payload.EnumerateObject().GroupBy(property => property.Name, StringComparer.Ordinal).Any(group => group.Count() != 1))
                return Task.FromResult(Invalid("E_PLCOPEN_REQUEST", "Duplicate request fields are not allowed."));
            ExportRequest? request = payload.Deserialize<ExportRequest>(Options);
            if (request is null || request.PackageKind != "plcopen_ld_xml" || string.IsNullOrWhiteSpace(request.ProjectId)
                || string.IsNullOrWhiteSpace(request.ProgramArtifactId))
                return Task.FromResult(Invalid("E_PLCOPEN_REQUEST", "A projectId and programArtifactId are required."));

            StoredEngineeringProjectSnapshot project = store.ReadProjectSnapshot(request.ProjectId);
            StoredEngineeringArtifactContent artifact = store.ReadArtifact(request.ProjectId, request.ProgramArtifactId, "ladder-ir-json");

            // The stored bytes already passed the content-address check inside ReadArtifact, so a
            // JsonException from this block is an integrity fault in a persisted artifact, not a malformed
            // request. Folding it into E_PLCOPEN_REQUEST would blame the caller for a corrupt artifact and
            // let store damage look like client error.
            List<EngineeringDiagnostic> diagnostics;
            LadderProgram program;
            try
            {
                using JsonDocument programDocument = JsonDocument.Parse(artifact.Content, new JsonDocumentOptions { MaxDepth = 64 });
                diagnostics = EngineeringJsonSchemaValidator.Validate(EngineeringSchemaKind.Ladder, programDocument.RootElement)
                    .Diagnostics.Select(d => new EngineeringDiagnostic(d.Code, d.Message, d.Path)).ToList();
                diagnostics.AddRange(EngineeringModelValidator.ValidateStrict(project.Project));
                if (diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error))
                    return Task.FromResult<object>(new
                    {
                        status = "not_exported", packageKind = "plcopen_ld_xml", diagnostics,
                        isVendorNativePackage = false, vendorCompile = new { status = "not_run" }
                    });
                program = programDocument.RootElement.Deserialize<LadderProgram>(Options) ?? throw new JsonException();
            }
            catch (JsonException)
            {
                return Task.FromResult<object>(CorruptProgram(
                    "The stored ladder IR JSON cannot be decoded as a program model."));
            }

            diagnostics.AddRange(LadderValidator.Validate(program, project.Project.Variables).Diagnostics);
            if (diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error))
                return Task.FromResult<object>(new
                {
                    status = "not_exported", packageKind = "plcopen_ld_xml", diagnostics,
                    isVendorNativePackage = false, vendorCompile = new { status = "not_run" }
                });
            cancellationToken.ThrowIfCancellationRequested();
            PlcopenLdExportResult exported = new PlcopenLdExporter().Export(program, project.Project.Variables,
                new(PouName: request.PouName ?? program.ProgramId));
            diagnostics.AddRange(exported.Diagnostics);
            if (!exported.Success)
                return Task.FromResult<object>(new
                {
                    status = "not_exported", packageKind = "plcopen_ld_xml", schemaValidated = exported.SchemaValidated,
                    diagnostics, isVendorNativePackage = false, vendorCompile = new { status = "not_run" }
                });
            cancellationToken.ThrowIfCancellationRequested();
            StoredEngineeringArtifact output = store.SaveGeneratedArtifact(project.Project, "plcopen", exported.Xml!);
            return Task.FromResult<object>(new
            {
                status = "exported", capabilityStatus = "Experimental", packageKind = "plcopen_ld_xml",
                artifact = output, schemaValidated = true, schemaSha256 = PlcopenTc6Schema.SchemaSha256,
                source = new
                {
                    kind = "artifact_reference", projectId = request.ProjectId, programArtifactId = request.ProgramArtifactId,
                    projectSha256 = project.Artifact.Sha256, programArtifactSha256 = artifact.Artifact.Sha256,
                    isVendorNative = false, validatedScope = "complete_program"
                },
                diagnostics, isVendorNativePackage = false, isVendorNativeArtifact = false,
                vendorCompile = new { status = "not_run" }, vendorImport = new { status = "not_run" },
                requiresEngineerReview = true
            });
        }
        catch (EngineeringProjectStoreException error) { return Task.FromResult(Invalid(error.Code, error.Message)); }
        catch (JsonException) { return Task.FromResult(Invalid("E_PLCOPEN_REQUEST", "The request does not satisfy the supported schema.")); }
        catch (ArgumentException) { return Task.FromResult(Invalid("E_PLCOPEN_REQUEST", "The offline PLCopen request is invalid.")); }
    }

    private static object Invalid(string code, string message) => new
    {
        status = "not_exported", capabilityStatus = "Experimental", packageKind = "plcopen_ld_xml",
        isVendorNativePackage = false, vendorCompile = new { status = "not_run" },
        diagnostics = new[] { new EngineeringDiagnostic(code, message, "payload") }
    };

    /// <summary>
    /// A persisted artifact that cannot be decoded. Reported against the reference the caller supplied, so
    /// it is never mistaken for a request-shape rejection, and it never carries an artifact or XML payload.
    /// </summary>
    private static object CorruptProgram(string message) => new
    {
        status = "not_exported", capabilityStatus = "Experimental", packageKind = "plcopen_ld_xml",
        isVendorNativePackage = false, vendorCompile = new { status = "not_run" },
        diagnostics = new[] { new EngineeringDiagnostic("E_ARTIFACT_CORRUPT", message, "programArtifactId") }
    };

    private sealed record ExportRequest(string PackageKind, string ProjectId, string ProgramArtifactId, string? PouName = null);
}
