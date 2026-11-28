using PlcMcp.Contracts.Models;
using PlcMcp.Engineering.Domain;
using PlcMcp.Engineering.Generation;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Models;
using PlcMcp.Engineering.Workers.External;

namespace PlcMcp.Engineering.Vendors.Abstractions;

/// <summary>An exact offline engineering target, independent of a live PLC connection.</summary>
public sealed record EngineeringTarget(
    PlcVendor Vendor,
    string ProductLine,
    string CpuModel,
    string IdeName,
    string IdeVersion,
    string? RuntimeVersion = null);

/// <summary>
/// Evidence is scoped to Target, never inferred from a brand name. SupportedNodeKinds describes
/// the backend's accepted mapping; it is not a claim of electrical correctness or device support.
/// </summary>
public sealed record BackendCapabilityReport(
    EngineeringTarget Target,
    CapabilityStatus Status,
    bool ExactTargetMatched,
    bool LocalInstallationChecked,
    bool IsSimulation,
    bool NativeLadderVerified,
    IReadOnlyList<LadderElementKind> SupportedNodeKinds,
    IReadOnlyList<string> RequiredLibrariesOrDevicePackages,
    IReadOnlyList<string> UnsupportedInstructions,
    IReadOnlyList<CapabilityDescriptor> Operations,
    IReadOnlyList<string> Evidence);

/// <summary>
/// Workspace identifies a dedicated backend-owned work copy; never an original user project.
/// A real implementation must constrain its filesystem path and verify TemplateSnapshot before
/// delegating IDE operations to the existing Jobs.IEngineeringWorker isolation boundary.
/// Mock implementations treat Workspace as an in-memory key and never touch either snapshot path.
/// </summary>
public sealed record LadderBackendProjectRequest(
    EngineeringTarget Target,
    EngineeringProject Project,
    LadderProgram Program,
    string Workspace,
    ProjectSnapshot? TemplateSnapshot = null);

/// <summary>UTF-8 content and the existing worker descriptor; persistence is reported separately.</summary>
public sealed record BackendArtifact(WorkerArtifactDescriptor Descriptor, string Content);

public sealed record BackendArtifactResult(
    bool Success,
    CapabilityStatus Status,
    IReadOnlyList<BuildRepairDiagnostic> Diagnostics,
    IReadOnlyList<BackendArtifact> Artifacts,
    bool IsSimulation,
    bool IsVendorNativePackage,
    bool Persisted);

/// <summary>
/// Compilation reuses BuildRepairAgent's diagnostic/result contract. Callers must retain the
/// simulation and vendor-execution flags when presenting evidence or persisting build results.
/// </summary>
public sealed record BackendBuildResult(
    BuildRepairCompilationResult Compilation,
    CapabilityStatus Status,
    bool IsSimulation,
    bool VendorCompileExecuted,
    IReadOnlyList<WorkerArtifactDescriptor> Artifacts);

/// <summary>
/// Offline LD lifecycle contract, not a second job scheduler. Real implementations use the
/// existing engineering worker infrastructure for IDE execution and must fail closed when the
/// exact target, node mapping or installation has not been established. Save/reopen are explicit
/// gates so an import/build response alone cannot stand in for a persistent native project.
/// </summary>
public interface ILadderEngineeringBackend
{
    string Name { get; }
    PlcVendor Vendor { get; }
    Task<BackendCapabilityReport> GetCapabilitiesAsync(EngineeringTarget target, CancellationToken cancellationToken = default);
    Task<BackendArtifactResult> GenerateProjectAsync(LadderBackendProjectRequest request, CancellationToken cancellationToken = default);
    Task<BackendBuildResult> BuildAsync(string workspace, CancellationToken cancellationToken = default);
    Task<BackendArtifactResult> SaveProjectAsync(string workspace, CancellationToken cancellationToken = default);
    Task<BackendArtifactResult> ReopenProjectAsync(string workspace, CancellationToken cancellationToken = default);
    Task<BackendArtifactResult> ExportProjectAsync(string workspace, CancellationToken cancellationToken = default);
}
