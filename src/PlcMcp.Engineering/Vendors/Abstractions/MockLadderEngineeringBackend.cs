using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PlcMcp.Contracts.Models;
using PlcMcp.Engineering.Domain;
using PlcMcp.Engineering.Generation;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Models;
using PlcMcp.Engineering.Workers.External;

namespace PlcMcp.Engineering.Vendors.Abstractions;

/// <summary>
/// An in-memory contract test double. It copies/validates IR and simulates build/save/reopen gates;
/// it does not execute LD, launch an IDE, invoke a worker, read a template, or write files.
/// TimerOn is accepted through a bounded structural gate: exactly one positive-integer presetMs
/// parameter up to <see cref="MaximumTimerPresetMs"/>, plus a Boolean Q output variable reference.
/// The mock records and revalidates the IR but never runs a timer, so acceptance is structural
/// only. All artifacts are explicitly mock JSON. Nothing here establishes a vendor native capability.
/// </summary>
public sealed class MockLadderEngineeringBackend : ILadderEngineeringBackend
{
    public const int MaximumDiagnostics = 100;
    public const int MaximumPayloadChars = 1_048_576;
    public const int MaximumWorkspaces = 32;
    public const int MaximumNodes = 5000;
    // Upper bound for the simulated TON preset gate: one day in milliseconds. The bound keeps a
    // caller-controlled preset inside an engineerable range; real vendor limits remain unproven.
    public const int MaximumTimerPresetMs = 86_400_000;
    private static readonly LadderElementKind[] AcceptedNodes =
    [
        LadderElementKind.PowerRailLeft, LadderElementKind.PowerRailRight,
        LadderElementKind.Branch, LadderElementKind.BranchJoin, LadderElementKind.RungComment,
        LadderElementKind.NormallyOpenContact, LadderElementKind.NormallyClosedContact,
        LadderElementKind.OutputCoil, LadderElementKind.NegatedCoil,
        LadderElementKind.SetCoil, LadderElementKind.ResetCoil, LadderElementKind.TimerOn
    ];
    private readonly EngineeringTarget _target;
    private readonly object _gate = new();
    private readonly Dictionary<string, WorkspaceState> _workspaces = new(StringComparer.Ordinal);

    public string Name => "offline-ladder-mock";
    public PlcVendor Vendor => _target.Vendor;

    public MockLadderEngineeringBackend(EngineeringTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (!Enum.IsDefined(target.Vendor) || new[] { target.ProductLine, target.CpuModel, target.IdeName, target.IdeVersion }
            .Any(value => string.IsNullOrWhiteSpace(value) || value.Length > 256) || target.RuntimeVersion?.Length > 256)
            throw new ArgumentException("Mock target must contain bounded, exact product/CPU/IDE identifiers.", nameof(target));
        _target = target;
    }

    public Task<BackendCapabilityReport> GetCapabilitiesAsync(EngineeringTarget target, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(target);
        bool matched = target == _target;
        CapabilityStatus status = matched ? CapabilityStatus.Experimental : CapabilityStatus.Unsupported;
        return Task.FromResult(new BackendCapabilityReport(
            target, status, matched, LocalInstallationChecked: false, IsSimulation: true, NativeLadderVerified: false,
            matched ? AcceptedNodes.ToArray() : Array.Empty<LadderElementKind>(),
            Array.Empty<string>(),
            Enum.GetValues<LadderElementKind>().Where(kind => !AcceptedNodes.Contains(kind)).Select(kind => kind.ToString()).ToArray(),
            [new("generate", status, "In-memory mock copy only."), new("import", status, "Simulated mapping only."),
             new("build", status, "Mock IR validation only; no vendor compiler."), new("save", status, "In-memory snapshot only."),
             new("reopen", status, "In-memory JSON round trip only."), new("export", status, "Mock JSON content; not persisted."),
             new("timer_on", status, "TON gate accepted in memory: TimerOn requires exactly one bounded positive-integer presetMs; the timer is never executed."),
             new("vendor_compile", CapabilityStatus.Unsupported, "No IDE or vendor compiler is invoked."),
             new("native_ladder_project", CapabilityStatus.Unsupported, "No native project format is implemented.")],
            ["Mock contract evidence only. No local installation, library, device package or native IDE evidence.",
             "TimerOn support is a structural presetMs gate on the in-memory copy; no timer runs, nothing is compiled by a vendor tool, and no artifact is persisted."]));
    }

    public Task<BackendArtifactResult> GenerateProjectAsync(LadderBackendProjectRequest request, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(request);
        if (request.Target != _target)
            return ArtifactFailure("E_BACKEND_TARGET_UNSUPPORTED", "Exact target is not configured for this mock.", CapabilityStatus.Unsupported);
        if (request.Project is null || request.Program is null || string.IsNullOrWhiteSpace(request.Workspace) || request.Workspace.Length > 256)
            return ArtifactFailure("E_BACKEND_REQUEST", "Project, IR and a bounded dedicated workspace identifier are required.");
        if (request.Project.Vendor != request.Target.Vendor
            || (request.Project.ProductLine is not null && request.Project.ProductLine != request.Target.ProductLine)
            || (request.Project.CpuModel is not null && request.Project.CpuModel != request.Target.CpuModel)
            || (request.Project.EngineeringSoftware is { } software
                && (software.Name != request.Target.IdeName || software.Version != request.Target.IdeVersion)))
            return ArtifactFailure("E_BACKEND_TARGET_MISMATCH", "Specified project vendor, product, CPU and IDE must agree with the exact target.");
        if (request.Project.SchemaVersion != "1.0" || request.Program.SchemaVersion != "1.0")
            return ArtifactFailure("E_SCHEMA_VERSION", "Mock project and Ladder IR require schemaVersion '1.0'.");
        if (!EngineeringModelValidator.HasValidProjectShape(request.Project))
            return ArtifactFailure("E_NULL_ENTRY", "Project collections and entries must not be null.");
        if (request.TemplateSnapshot is { } snapshot && (!snapshot.ReadOnly || string.IsNullOrWhiteSpace(snapshot.WorkingPath)
            || string.Equals(snapshot.SourcePath, snapshot.WorkingPath, StringComparison.OrdinalIgnoreCase)))
            return ArtifactFailure("E_BACKEND_WORKCOPY_REQUIRED", "An original project cannot be used as the mutable working copy.");
        if (request.Program.Networks is null || request.Program.Networks.Count > 500)
            return ArtifactFailure("E_BACKEND_IR_BUDGET", "IR must contain at most 500 non-null networks.");

        long nodes = 0, connections = 0;
        var diagnostics = new List<BuildRepairDiagnostic>();
        foreach (LadderNetwork network in request.Program.Networks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (network is null || network.Nodes is null || network.Connections is null)
                return ArtifactFailure("E_NULL_ENTRY", "IR collections and entries must not be null.");
            nodes += network.Nodes.Count;
            connections += network.Connections.Count;
            if (nodes > MaximumNodes || connections > 20_000)
                return ArtifactFailure("E_BACKEND_IR_BUDGET", "Mock IR exceeds its node or connection budget.");
            foreach (LadderNode node in network.Nodes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (node is null)
                    Add(diagnostics, Error("E_NULL_ENTRY", "IR collections and entries must not be null."));
                else if (!AcceptedNodes.Contains(node.Kind))
                    Add(diagnostics, Error("E_BACKEND_UNSUPPORTED_NODE", "Node has no mapping in the mock backend.",
                        $"networks[{Cap(network.Id)}].nodes[{Cap(node.Id)}]"));
                else if (node.Kind == LadderElementKind.TimerOn)
                    CheckTimerOn(node, $"networks[{Cap(network.Id)}].nodes[{Cap(node.Id)}]", request.Project.Variables, diagnostics);
            }
            if (network.Connections.Any(connection => connection is null))
                Add(diagnostics, Error("E_NULL_ENTRY", "IR collections and entries must not be null."));
        }
        if (diagnostics.Count > 0)
            return Task.FromResult(ArtifactResult(false, diagnostics));

        // A bounded writer stops before an arbitrary caller-controlled value can create an
        // unbounded snapshot string. The mock never opens Workspace or either template path.
        string json;
        try
        {
            using var buffer = new BoundedJsonStream(MaximumPayloadChars);
            JsonSerializer.Serialize(buffer, new
            {
                schemaVersion = "mock-ladder-backend-v1", isSimulation = true, isVendorNativePackage = false,
                target = request.Target, project = request.Project, program = request.Program
            }, EngineeringJson.Options);
            json = Encoding.UTF8.GetString(buffer.ToArray());
        }
        catch (PayloadBudgetException)
        {
            return ArtifactFailure("E_BACKEND_PAYLOAD_BUDGET", "Mock project exceeds the serialized payload budget.");
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or ArgumentException)
        {
            return ArtifactFailure("E_BACKEND_PAYLOAD_INVALID", "Project and IR could not be serialized safely.");
        }
        cancellationToken.ThrowIfCancellationRequested();
        using (JsonDocument copyDocument = JsonDocument.Parse(json))
        {
            foreach (EngineeringSchemaDiagnostic diagnostic in EngineeringJsonSchemaValidator.Validate(
                EngineeringSchemaKind.Project, copyDocument.RootElement.GetProperty("project")).Diagnostics
                .Concat(EngineeringJsonSchemaValidator.Validate(
                    EngineeringSchemaKind.Ladder, copyDocument.RootElement.GetProperty("program")).Diagnostics))
                Add(diagnostics, Error(diagnostic.Code, Cap(diagnostic.Message, 512), Cap(diagnostic.Path, 256)));
        }
        if (diagnostics.Count > 0)
            return Task.FromResult(ArtifactResult(false, diagnostics));
        (EngineeringProject project, LadderProgram program) = ReadCopy(json);
        if (!EngineeringModelValidator.HasValidProjectShape(project))
            return ArtifactFailure("E_NULL_ENTRY", "Project collections and entries must not be null.");
        foreach (EngineeringDiagnostic diagnostic in EngineeringModelValidator.ValidateStrict(project)
            .Concat(LadderValidator.Validate(program, project.Variables).Diagnostics))
            Add(diagnostics, Map(diagnostic));
        if (diagnostics.Any(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error))
            return Task.FromResult(ArtifactResult(false, diagnostics));

        lock (_gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_workspaces.ContainsKey(request.Workspace))
                return ArtifactFailure("E_BACKEND_WORKSPACE_EXISTS", "Workspace is already owned; use a new work copy identifier.");
            if (_workspaces.Count >= MaximumWorkspaces)
                return ArtifactFailure("E_BACKEND_WORKSPACE_BUDGET", "Mock workspace budget is exhausted.");
            _workspaces.Add(request.Workspace, new WorkspaceState(json));
        }
        return Task.FromResult(ArtifactResult(true, diagnostics));
    }

    public Task<BackendBuildResult> BuildAsync(string workspace, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!TryWorkspace(workspace, out WorkspaceState? state))
                return BuildFailure("E_BACKEND_WORKSPACE_NOT_FOUND", "No generated mock workspace exists.");
            // Validation was completed on the immutable snapshot during GenerateProjectAsync.
            // This result is deliberately distinct from a vendor compile success.
            state!.Stage = Stage.Built;
            return Task.FromResult(new BackendBuildResult(new BuildRepairCompilationResult(true,
                [new("mock_build", "I_BACKEND_MOCK_BUILD", "Mock snapshot accepted; no vendor compiler was executed.", DiagnosticSeverity.Info)]),
                CapabilityStatus.Experimental, IsSimulation: true, VendorCompileExecuted: false, Array.Empty<WorkerArtifactDescriptor>()));
        }
    }

    public Task<BackendArtifactResult> SaveProjectAsync(string workspace, CancellationToken cancellationToken = default)
        => Advance(workspace, Stage.Built, Stage.Saved, cancellationToken);

    public Task<BackendArtifactResult> ReopenProjectAsync(string workspace, CancellationToken cancellationToken = default)
        => Advance(workspace, Stage.Saved, Stage.Reopened, cancellationToken);

    public Task<BackendArtifactResult> ExportProjectAsync(string workspace, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!TryWorkspace(workspace, out WorkspaceState? state))
                return ArtifactFailure("E_BACKEND_WORKSPACE_NOT_FOUND", "No generated mock workspace exists.");
            if (state!.Stage != Stage.Reopened)
                return ArtifactFailure("E_BACKEND_LIFECYCLE", "Build, save and reopen must complete before exporting.");
            byte[] content = Encoding.UTF8.GetBytes(state.SavedJson!);
            var descriptor = new WorkerArtifactDescriptor("mock-project", "mock-project.json", "mock-ladder-project-json", content.Length,
                Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant());
            return Task.FromResult(ArtifactResult(true, Array.Empty<BuildRepairDiagnostic>(), [new BackendArtifact(descriptor, state.SavedJson!)]));
        }
    }

    private Task<BackendArtifactResult> Advance(string workspace, Stage required, Stage next, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!TryWorkspace(workspace, out WorkspaceState? state))
                return ArtifactFailure("E_BACKEND_WORKSPACE_NOT_FOUND", "No generated mock workspace exists.");
            if (state!.Stage != required)
                return ArtifactFailure("E_BACKEND_LIFECYCLE", "Requested stage requires the preceding lifecycle gate.");
            if (next == Stage.Saved)
                state.SavedJson = state.Json;
            else
                _ = ReadCopy(state.SavedJson!); // The stored copy must survive a fresh deserialize.
            cancellationToken.ThrowIfCancellationRequested();
            state.Stage = next;
            return Task.FromResult(ArtifactResult(true, Array.Empty<BuildRepairDiagnostic>()));
        }
    }

    private bool TryWorkspace(string workspace, out WorkspaceState? state)
    {
        state = null;
        return !string.IsNullOrWhiteSpace(workspace) && workspace.Length <= 256 && _workspaces.TryGetValue(workspace, out state);
    }

    /// <summary>
    /// Bounded TON gate for the simulation. The generator's shape is a terminal Boolean-Q writer:
    /// condition → TimerOn(variable = declared Bool Q image, only a presetMs parameter, ports IN/Q)
    /// → right rail, with no downstream coil; the ST instance name belongs to the ST declaration and
    /// never to parameters. The gate mirrors those structural rules (preset in [1, MaximumTimerPresetMs],
    /// non-blank Q variable that is Bool when declared) but still only records and revalidates the IR:
    /// it never runs a timer or a vendor compiler.
    /// </summary>
    private static void CheckTimerOn(LadderNode node, string path,
        IReadOnlyList<EngineeringVariable> projectVariables, List<BuildRepairDiagnostic> diagnostics)
    {
        if (string.IsNullOrWhiteSpace(node.Variable))
            Add(diagnostics, Error("E_BACKEND_TIMER_VARIABLE",
                "TimerOn is the terminal Q writer and must reference a Boolean output variable.", path + ".variable"));
        else if (projectVariables.FirstOrDefault(candidate => candidate is not null
                && string.Equals(candidate.Symbol, node.Variable, StringComparison.OrdinalIgnoreCase)) is { } declared
            && declared.DataType != PlcDataType.Bool)
            Add(diagnostics, Error("E_BACKEND_TIMER_VARIABLE",
                $"TimerOn output variable '{Cap(node.Variable)}' is declared '{declared.DataType}'; the mock gate accepts Bool Q images only.",
                path + ".variable"));
        if (node.Parameters is null)
        {
            Add(diagnostics, Error("E_BACKEND_TIMER_PRESET",
                "TimerOn requires exactly one bounded positive-integer presetMs parameter.", path + ".parameters"));
            return;
        }
        string? rawPreset = null;
        int presetCount = 0;
        foreach (KeyValuePair<string, string> parameter in node.Parameters)
        {
            if (string.Equals(parameter.Key, "presetMs", StringComparison.OrdinalIgnoreCase))
            {
                rawPreset = parameter.Value;
                presetCount++;
            }
            else
            {
                Add(diagnostics, Error("E_BACKEND_TIMER_PARAMETER",
                    $"TimerOn parameter '{Cap(parameter.Key)}' is not supported; the mock gate accepts only presetMs.",
                    $"{path}.parameters[{Cap(parameter.Key)}]"));
            }
        }
        // The gate is stricter than the simulator's non-negative rule: an unbounded or zero TON
        // preset cannot stand in for vendor acceptance evidence.
        if (presetCount != 1
            || !int.TryParse(rawPreset, NumberStyles.None, CultureInfo.InvariantCulture, out int presetMs)
            || presetMs < 1 || presetMs > MaximumTimerPresetMs)
            Add(diagnostics, Error("E_BACKEND_TIMER_PRESET",
                $"TimerOn requires exactly one integer presetMs between 1 and {MaximumTimerPresetMs}.",
                path + ".parameters.presetMs"));
    }

    private static (EngineeringProject, LadderProgram) ReadCopy(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        return (document.RootElement.GetProperty("project").Deserialize<EngineeringProject>(EngineeringJson.Options)!,
            document.RootElement.GetProperty("program").Deserialize<LadderProgram>(EngineeringJson.Options)!);
    }

    private static BackendArtifactResult ArtifactResult(bool success, IReadOnlyList<BuildRepairDiagnostic> diagnostics,
        IReadOnlyList<BackendArtifact>? artifacts = null) => new(success, CapabilityStatus.Experimental, diagnostics,
            artifacts ?? Array.Empty<BackendArtifact>(), IsSimulation: true, IsVendorNativePackage: false, Persisted: false);

    private static Task<BackendArtifactResult> ArtifactFailure(string code, string message, CapabilityStatus status = CapabilityStatus.Experimental)
        => Task.FromResult(ArtifactResult(false, [Error(code, message)]) with { Status = status });

    private static Task<BackendBuildResult> BuildFailure(string code, string message)
        => Task.FromResult(new BackendBuildResult(new BuildRepairCompilationResult(false, [Error(code, message)]),
            CapabilityStatus.Experimental, IsSimulation: true, VendorCompileExecuted: false, Array.Empty<WorkerArtifactDescriptor>()));

    private static BuildRepairDiagnostic Error(string code, string message, string? path = null) => new("mock_backend", code, message, Path: path);
    private static BuildRepairDiagnostic Map(EngineeringDiagnostic diagnostic) => new("mock_validation", diagnostic.Code,
        Cap(diagnostic.Message, 512), diagnostic.Severity, Cap(diagnostic.Path, 256));
    private static string Cap(string? text, int limit = 96) => text is null ? "" : text.Length <= limit ? text : text[..limit];

    private static void Add(List<BuildRepairDiagnostic> diagnostics, BuildRepairDiagnostic diagnostic)
    {
        if (diagnostics.Count < MaximumDiagnostics - 1)
            diagnostics.Add(diagnostic);
        else if (diagnostics.Count == MaximumDiagnostics - 1)
            diagnostics.Add(Error("E_BACKEND_DIAGNOSTICS_TRUNCATED", "Additional diagnostics were omitted."));
    }

    private enum Stage { Generated, Built, Saved, Reopened }
    private sealed class WorkspaceState(string json)
    {
        public string Json { get; } = json;
        public string? SavedJson { get; set; }
        public Stage Stage { get; set; } = Stage.Generated;
    }

    private sealed class PayloadBudgetException : IOException;
    private sealed class BoundedJsonStream(int maximumBytes) : MemoryStream
    {
        public override void Write(byte[] buffer, int offset, int count)
        {
            if (Length + count > maximumBytes) throw new PayloadBudgetException();
            base.Write(buffer, offset, count);
        }
        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (Length + buffer.Length > maximumBytes) throw new PayloadBudgetException();
            base.Write(buffer);
        }
    }
}
