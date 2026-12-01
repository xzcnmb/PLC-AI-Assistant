using System.IO.Compression;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using PlcMcp.Contracts.Models;
using PlcMcp.Engineering.Backends;
using PlcMcp.Engineering.Generators.Devices;
using PlcMcp.Engineering.Generators.StateMachine;
using PlcMcp.Engineering.Generators.Text;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Ladder.Builder;
using PlcMcp.Engineering.Ladder.Layout;
using PlcMcp.Engineering.Ladder.Rendering;
using PlcMcp.Engineering.Ladder.Scenarios;
using PlcMcp.Engineering.Ladder.Simulation;
using PlcMcp.Engineering.Ladder.Validation;
using PlcMcp.Engineering.Models;
using PlcMcp.Engineering.Projects;
using PlcMcp.Engineering.Projects.Validation;
using PlcMcp.Runtime.Governance;

namespace PlcMcp.Server.Governance;

/// <summary>
/// The complete, stable set of <c>plc_engineering_*</c> MCP tool names. The router registers exactly these (and nothing
/// else) when the engineering layer is enabled, and <c>plc_engineering_capabilities</c> reports the same list, so the
/// advertised surface can never drift from the implemented one.
/// </summary>
public static class EngineeringToolNames
{
    public const string Capabilities = "plc_engineering_capabilities";
    public const string Validate = "plc_engineering_validate";
    public const string GenerateLadder = "plc_engineering_generate_ladder";
    public const string Templates = "plc_engineering_templates";
    public const string GenerateSt = "plc_engineering_generate_st";
    public const string RenderLadder = "plc_engineering_render_ladder";
    public const string Simulate = "plc_engineering_simulate";
    public const string RunTests = "plc_engineering_run_tests";
    public const string GenerateProject = "plc_engineering_generate_project";
    public const string Import = "plc_engineering_import";
    public const string Build = "plc_engineering_build";
    public const string GetArtifacts = "plc_engineering_get_artifacts";
    public const string GetJob = "plc_engineering_get_job";
    public const string Export = "plc_engineering_export";

    /// <summary>Every tool this layer registers, in registration order.</summary>
    public static IReadOnlyList<string> All { get; } =
    [
        Capabilities, Validate, GenerateLadder, Templates, GenerateSt, RenderLadder, Simulate, RunTests,
        GenerateProject, Import, Build, GetArtifacts, GetJob, Export
    ];
}

/// <summary>
/// Envelope returned by every <c>plc_engineering_*</c> tool. The router turns <see cref="Success"/> = false into the MCP
/// <c>isError</c> result (the structured payload is still emitted, so the caller keeps every diagnostic). Invalid, null or
/// oversized <em>input</em> never reaches this envelope: it throws, and the router maps that to <c>isError</c> too.
/// <para>
/// <see cref="Success"/> describes the OPERATION, not the analysed artifact. A project that validates with PRJ errors is a
/// successful analysis (<c>success:true</c>, <c>data.isValid:false</c>), because the caller needs the findings; a generation
/// whose output is structurally invalid is a failed operation (<c>success:false</c>).
/// </para>
/// </summary>
public sealed record EngineeringToolOutcome(bool Success, string Message, object? Data = null);

/// <summary>
/// Business composition of the offline engineering layer behind the MCP tools. Everything the vendor layer can do without
/// an IDE, a PLC or the network lives here so <see cref="Mcp.McpToolRouter"/> only validates arguments and delegates.
/// <para>
/// <b>Safety envelope (enforced in this class, not in the tools):</b>
/// <list type="bullet">
/// <item>No IDE is launched, no process is started, no script is executed, no socket is opened and no PLC is addressed.</item>
/// <item>Every write lands in a fresh <see cref="Guid"/>-named subdirectory of the configured engineering root; there is no
/// caller-supplied output path and no overwrite.</item>
/// <item><c>plc_engineering_import</c> only reads files that resolve inside the engineering root, and rejects traversal plus
/// every reparse point / link between the root and the file.</item>
/// <item>Artifact reads re-validate containment, so a run id can never address an arbitrary directory.</item>
/// <item>Evidence never exceeds <see cref="VerificationEvidence.FormatChecked"/>: without a vendor tool on this machine the
/// highest honest level is "our own reader parsed it back".</item>
/// <item>All loops are bounded (networks, elements, scans, scenarios, imported bytes, inline JSON) and cancellation is
/// observed before and after every expensive step.</item>
/// </list>
/// </para>
/// </summary>
public sealed class EngineeringToolApplication
{
    /// <summary>Schema version of the tool payloads; bumped only for breaking shape changes.</summary>
    public const string ToolSchemaVersion = "1.0";

    /// <summary>Largest inline JSON payload accepted for a project or a ladder program (4 MiB of JSON text).</summary>
    public const int MaxInlineJsonCharacters = 4 * 1024 * 1024;

    /// <summary>Largest file <c>plc_engineering_import</c> will read (16 MiB).</summary>
    public const long MaxImportBytes = 16L * 1024 * 1024;

    /// <summary>Hard per-call scan budget shared by <c>plc_engineering_simulate</c> and <c>plc_engineering_run_tests</c>.</summary>
    public const int MaxTotalScans = 10_000;

    /// <summary>Upper bound for one scenario step's <c>settleScans</c>.</summary>
    public const int MaxScenarioSettleScans = 1_000;

    /// <summary>Largest SVG document returned inline.</summary>
    public const int MaxSvgCharacters = 4 * 1024 * 1024;

    /// <summary>Largest number of networks accepted in one program.</summary>
    public const int MaxProgramNetworks = 256;

    /// <summary>Largest number of elements accepted across one program.</summary>
    public const int MaxProgramElements = 4_096;

    private const string EvidenceCeilingNote =
        "Ceiling applied: this layer runs fully offline, so reported evidence can never exceed FormatChecked " +
        "(\"parsed back by PLCmcp's own reader\"). No vendor IDE, compiler or PLC was involved.";

    private const string SimulationEvidenceNote =
        "Simulation evidence is level-1 offline: a scan-based interpreter over the vendor-neutral IR, not vendor " +
        "compiler output and not hardware behaviour.";

    private static readonly Regex IecIdentifier = new("^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.CultureInvariant);

    /// <summary>
    /// Diagnostic code the scenario runner emits when a step loop was interrupted by cancellation (its own
    /// <c>LadderScenarioRunner.CancelledCode</c> is private, and this layer keeps that type untouched).
    /// </summary>
    private const string ScenarioCancelledCode = "SCN-010";

    private static readonly JsonSerializerOptions ProjectJson = EngineeringProjectSchema.JsonOptions;

    private static readonly JsonSerializerOptions IrJson = LadderIrSchema.JsonOptions;

    private readonly string _root;
    private readonly LadderBackendRegistry _backends;
    private readonly IJobStateMachine _jobs;
    private readonly IAuditLog _audit;

    public EngineeringToolApplication(
        string engineeringRoot,
        LadderBackendRegistry backends,
        IJobStateMachine jobs,
        IAuditLog audit)
    {
        if (string.IsNullOrWhiteSpace(engineeringRoot))
        {
            throw new ArgumentException("An engineering root directory is required.", nameof(engineeringRoot));
        }

        _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(engineeringRoot));
        Directory.CreateDirectory(_root);
        _backends = backends ?? throw new ArgumentNullException(nameof(backends));
        _jobs = jobs ?? throw new ArgumentNullException(nameof(jobs));
        _audit = audit ?? throw new ArgumentNullException(nameof(audit));
    }

    /// <summary>Absolute engineering root; the only place this layer ever writes to or reads run artifacts from.</summary>
    public string EngineeringRoot => _root;

    public LadderBackendRegistry Backends => _backends;

    // ================================================================= capabilities

    /// <summary>
    /// Honest surface report: which offline backends exist, what each can actually do, which MCP tools exist and what the
    /// evidence ceiling is. <paramref name="vendorId"/> optionally narrows the report to one backend.
    /// </summary>
    public EngineeringToolOutcome Capabilities(string? vendorId)
    {
        var selected = new List<ILadderEngineeringBackend>();
        if (!string.IsNullOrWhiteSpace(vendorId))
        {
            selected.Add(_backends.GetRequired(vendorId.Trim()));
        }
        else
        {
            selected.AddRange(_backends.Backends);
        }

        var vendors = selected.Select(DescribeBackend).ToArray();
        var registered = _backends.Backends.Select(b => b.Identity.VendorId).ToArray();

        return new EngineeringToolOutcome(
            true,
            $"Engineering layer enabled: {vendors.Length} of {registered.Length} offline ladder backend(s) reported. " +
            "All tools are offline: no IDE, no compiler, no PLC, no network.",
            new
            {
                schemaVersion = ToolSchemaVersion,
                engineeringEnabled = true,
                engineeringRoot = _root,
                vendorCount = vendors.Length,
                registeredVendorIds = registered,
                vendors,
                tools = EngineeringToolNames.All,
                excludedVendors = new[] { "inovance (AutoShop) — out of scope for this layer", "keyence — out of scope for this layer" },
                evidenceCeiling = nameof(VerificationEvidence.FormatChecked),
                simulationEvidence = SimulationEvidenceNote,
                limitations = new object[]
                {
                    new { area = "vendor_verification", status = "Unavailable", note = EvidenceCeilingNote },
                    new { area = "ide_launch", status = "Unsupported", note = "No tool in this layer starts a vendor IDE, a worker process or a script." },
                    new { area = "plc_or_network", status = "Unsupported", note = "No tool contacts a PLC; no socket is opened." },
                    new { area = "build", status = "Unavailable", note = "Offline builds report BuildStatus.Unavailable instead of a fabricated success." }
                },
                disclaimer = LadderBackendDisclaimers.Default
            });
    }

    private static object DescribeBackend(ILadderEngineeringBackend backend)
    {
        var report = backend.GetCapabilities();
        return new
        {
            vendorId = report.Identity.VendorId,
            vendor = report.Identity.Vendor.ToString(),
            displayName = report.Identity.DisplayName,
            productLines = report.Identity.ProductLines,
            capabilities = report.Capabilities,
            requiredTools = report.RequiredTools,
            verifiedOn = report.VerifiedOn,
            hasRealVerification = report.HasRealVerification,
            evidenceCeiling = nameof(VerificationEvidence.FormatChecked),
            disclaimer = report.Disclaimer
        };
    }

    // ================================================================= validate

    /// <summary>
    /// Project-level static analysis (<see cref="EngineeringProjectValidator"/>), optional requirement gate
    /// (<see cref="RequirementGate"/>) and optional IR structure validation (<see cref="LadderValidator"/>).
    /// </summary>
    public EngineeringToolOutcome Validate(JsonElement projectElement, JsonElement programElement, bool includeRequirementGate)
    {
        var project = ReadProject(projectElement, "project");

        ProjectValidationResult projectResult = EngineeringProjectValidator.Default.Validate(project);
        RequirementGateResult? gate = includeRequirementGate ? RequirementGate.Default.Evaluate(project) : null;

        object? programReport = null;
        var irDiagnostics = Array.Empty<LadderDiagnostic>();
        if (HasValue(programElement))
        {
            var program = ReadProgram(programElement, "program");
            irDiagnostics = AnalyzeProgram(project, program, projectResult.Diagnostics).ToArray();
            programReport = new
            {
                programId = program.ProgramId,
                schemaVersion = program.SchemaVersion,
                isValid = irDiagnostics.All(d => d.Severity != DiagnosticSeverity.Error),
                errorCount = irDiagnostics.Count(d => d.Severity == DiagnosticSeverity.Error),
                warningCount = irDiagnostics.Count(d => d.Severity == DiagnosticSeverity.Warning),
                networkCount = program.Networks.Count,
                diagnostics = irDiagnostics,
                checks = "Ladder IR structure (LDR-1xx) and variable binding/type rules (ENG-101..ENG-104) against this project's variable table."
            };
        }

        var isValid = projectResult.IsValid
                      && (gate?.IsSatisfied ?? true)
                      && irDiagnostics.All(d => d.Severity != DiagnosticSeverity.Error);

        var summary = $"Project analysis for '{project.ProjectId}': {(isValid ? "no blocking findings" : "blocking findings reported")}. "
                      + projectResult.Summary
                      + (gate is null ? string.Empty : " " + gate.Summary)
                      + (programReport is null
                          ? string.Empty
                          : $" Ladder IR: {irDiagnostics.Count(d => d.Severity == DiagnosticSeverity.Error)} error(s), " +
                            $"{irDiagnostics.Count(d => d.Severity == DiagnosticSeverity.Warning)} warning(s).");

        return new EngineeringToolOutcome(true, summary, new
        {
            schemaVersion = ToolSchemaVersion,
            projectId = project.ProjectId,
            isValid,
            project = projectResult,
            requirementGate = gate,
            program = programReport,
            summary,
            note = "Static analysis only. Nothing was generated, compiled, downloaded or executed."
        });

    }

    /// <summary>
    /// Structure plus variable-binding/type analysis of one program against a project's variable table, using the shared
    /// <see cref="LadderProjectValidator"/> (the same rules the engineering pipeline applies). Project-level findings that
    /// the caller already received from <see cref="EngineeringProjectValidator"/> are removed, so no finding is reported
    /// twice and the program section only carries what the program itself adds.
    /// </summary>
    private static IReadOnlyList<LadderDiagnostic> AnalyzeProgram(
        EngineeringProject project,
        LadderProgram program,
        IReadOnlyList<LadderDiagnostic>? alreadyReported = null)
    {
        var diagnostics = new LadderProjectValidator().Validate(project, program).ToList();
        if (alreadyReported is { Count: > 0 })
        {
            var remaining = alreadyReported.ToList();
            diagnostics = diagnostics.Where(d => !remaining.Remove(d)).ToList();
        }

        return diagnostics;
    }

    /// <summary>
    /// Blocks generation or scenario replay when the program violates the declared variable table (undeclared operand, wrong
    /// data type, or a write to a read-only variable). <paramref name="gate"/> optionally adds the requirement gate, and
    /// <paramref name="requireBinding"/> is false only when no variable table exists to bind against.
    /// </summary>
    private static EngineeringToolOutcome? BlockedByAnalysis(
        string operation,
        EngineeringProject project,
        LadderProgram program,
        RequirementGateResult? gate = null,
        bool requireBinding = true)
    {
        var errors = requireBinding
            ? AnalyzeProgram(project, program).Where(d => d.Severity == DiagnosticSeverity.Error).ToList()
            : [];
        var gateFailed = gate is { IsSatisfied: false };
        if (gateFailed)
        {
            errors.AddRange(gate!.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error));
        }

        if (errors.Count == 0)
        {
            return null;
        }

        var reason = gateFailed
            ? $"the requirement gate is not satisfied ({gate!.ErrorCount} error(s)) and the program has {errors.Count} finding(s)"
            : $"the program has {errors.Count} error(s) against the declared variable table";
        return new EngineeringToolOutcome(false,
            $"{operation} was blocked before anything was generated, written or executed: {reason}.",
            new
            {
                schemaVersion = ToolSchemaVersion,
                blocked = true,
                errorCount = errors.Count,
                requirementGate = gate,
                diagnostics = errors,
                note = "Nothing was generated, written, imported, compiled or executed."
            });
    }

    /// <summary>Builds the minimal project a program-only tool needs for binding checks (identity, table and program).</summary>
    private static EngineeringProject ProjectFor(LadderProgram program, IReadOnlyList<VariableDefinition> variables) => new()
    {
        ProjectId = string.IsNullOrWhiteSpace(program.ProgramId) ? "PROGRAM" : program.ProgramId,
        Title = program.Title,
        Variables = variables,
        Programs = [program]
    };

    // ================================================================= generate_ladder

    /// <summary>
    /// Turns a state machine (by id) or a device archetype request into a ladder program, and returns the program plus the
    /// project with the generated variables and program merged in, so the result can be fed straight back into
    /// <c>validate</c>, <c>generate_st</c>, <c>render_ladder</c> and <c>simulate</c>.
    /// </summary>
    public EngineeringToolOutcome GenerateLadder(
        JsonElement projectElement,
        string? stateMachineId,
        JsonElement deviceRequestElement,
        bool emitStateNumberMapping,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var project = ReadProject(projectElement, "project");

        var hasStateMachine = !string.IsNullOrWhiteSpace(stateMachineId);
        var hasDeviceRequest = HasValue(deviceRequestElement);
        if (hasStateMachine == hasDeviceRequest)
        {
            throw new ArgumentException(
                "Provide exactly one of 'stateMachineId' (generate from a project state machine) or 'deviceRequest' " +
                "(generate from a device archetype); both were " + (hasStateMachine ? "provided." : "missing."));
        }

        LadderGenerationResult result;
        string source;
        if (hasStateMachine)
        {
            var options = new StateMachineGenerationOptions { EmitStateNumberMapping = emitStateNumberMapping };
            result = StateMachineLadderGenerator.Generate(project, stateMachineId!.Trim(), options);
            source = $"state machine '{stateMachineId!.Trim()}'";
        }
        else
        {
            var request = ReadDeviceRequest(deviceRequestElement);
            result = DeviceLadderGenerator.Generate(request, project);
            source = $"device '{request.DeviceId}' ({request.Archetype})";
        }

        if (result.Program is null || result.Program.Networks.Count == 0)
        {
            return new EngineeringToolOutcome(false,
                $"Generation for {source} produced no network; see the diagnostics.",
                new { source, diagnostics = result.Diagnostics, program = (object?)null });
        }

        EnsureProgramBounds(result.Program, "generated program");

        var diagnostics = result.Diagnostics.ToList();
        var mergedVariables = MergeVariables(project.Variables, result.Variables, diagnostics);
        var mergedProject = project with
        {
            Variables = mergedVariables,
            Programs = MergePrograms(project.Programs, result.Program)
        };

        // The generated program is checked against the EFFECTIVE merged project (project declarations plus the generated
        // variables) with the same binding/type rules the rest of the pipeline uses, so a program that cannot bind to the
        // merged table is reported as a failed generation instead of a valid-looking result. Project-level findings the
        // caller already had are not re-reported here and do not block generation.
        var programFindings = AnalyzeProgram(mergedProject, result.Program,
                EngineeringProjectValidator.Default.Validate(project).Diagnostics)
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .ToList();
        diagnostics.AddRange(programFindings);

        var success = !diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error);
        var message = success
            ? $"Generated {result.Program.Networks.Count} network(s) from {source}; {mergedVariables.Count} variable(s) in the merged project."
            : $"Generation for {source} produced {diagnostics.Count(d => d.Severity == DiagnosticSeverity.Error)} error(s); the program must not be used.";

        return new EngineeringToolOutcome(success, message, new
        {
            schemaVersion = ToolSchemaVersion,
            source,
            programId = result.Program.ProgramId,
            networkCount = result.Program.Networks.Count,
            program = ToElement(result.Program, IrJson),
            generatedVariables = ToElement(result.Variables, ProjectJson),
            project = ToElement(mergedProject, ProjectJson),
            diagnostics,
            mergedProjectValidated = true,
            note = "Memory only: nothing was written to disk. Feed 'project' back into validate/generate_st/simulate/run_tests."
        });
    }

    private static IReadOnlyList<VariableDefinition> MergeVariables(
        IReadOnlyList<VariableDefinition> existing,
        IReadOnlyList<VariableDefinition> generated,
        List<LadderDiagnostic> diagnostics)
    {
        var merged = new List<VariableDefinition>(existing);
        var index = merged
            .Where(v => !string.IsNullOrWhiteSpace(v.Name))
            .GroupBy(v => v.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        foreach (var variable in generated)
        {
            if (string.IsNullOrWhiteSpace(variable.Name))
            {
                continue;
            }

            if (!index.TryGetValue(variable.Name, out var kept))
            {
                merged.Add(variable);
                index[variable.Name] = variable;
                continue;
            }

            var sameType = string.Equals(kept.DataType, variable.DataType, StringComparison.OrdinalIgnoreCase);
            if (sameType && kept.Kind == variable.Kind)
            {
                // Identical redeclaration: the generator agrees with the project, nothing to report.
                continue;
            }

            // A different data type, an instance/non-instance clash or a writability clash makes the generated program
            // unbindable to the kept declaration, so the merge is an error rather than a silent warning. Kind differences
            // that stay compatible (two writable scalars of the same type) remain a warning.
            var incompatible = !sameType
                               || kept.Kind == VariableKind.Instance
                               || variable.Kind == VariableKind.Instance
                               || VariableTypeRules.IsWritable(kept.Kind) != VariableTypeRules.IsWritable(variable.Kind);
            diagnostics.Add(new LadderDiagnostic(
                incompatible ? DiagnosticSeverity.Error : DiagnosticSeverity.Warning,
                incompatible ? "ENG-MCP-003" : "ENG-MCP-002",
                $"Generated variable '{variable.Name}' ({variable.Kind}/{variable.DataType}) collides with the project " +
                $"declaration ({kept.Kind}/{kept.DataType}); "
                + (incompatible
                    ? "the declarations are incompatible, so the generated program must not be used."
                    : "the project declaration was kept."),
                ElementId: variable.Name));
        }

        return merged;
    }

    private static IReadOnlyList<LadderProgram> MergePrograms(IReadOnlyList<LadderProgram> existing, LadderProgram generated)
    {
        var merged = existing
            .Where(p => !string.Equals(p.ProgramId, generated.ProgramId, StringComparison.Ordinal))
            .ToList();
        merged.Add(generated);
        return merged;
    }

    // ================================================================= templates

    /// <summary>
    /// Lists or builds the three vendor-neutral template programs of <see cref="LadderTemplates"/>, with optional IEC
    /// identifier renames per role so the caller can bind the template to its own tag table.
    /// </summary>
    public EngineeringToolOutcome Templates(
        string? action,
        string? templateId,
        IReadOnlyDictionary<string, string>? variables,
        IReadOnlyDictionary<string, string>? presets,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var verb = (action ?? "list").Trim().ToLowerInvariant();
        if (verb is not ("list" or "build"))
        {
            throw new ArgumentException("Parameter 'action' must be 'list' or 'build'.");
        }

        if (verb == "list")
        {
            var listed = LadderTemplates.All().Select(p => new
            {
                templateId = p.ProgramId,
                title = p.Title,
                networkCount = p.Networks.Count,
                elementCount = p.Networks.Sum(n => n.Elements.Count),
                roles = RolesOf(p.ProgramId),
                program = ToElement(p, IrJson)
            }).ToArray();

            return new EngineeringToolOutcome(true,
                $"{listed.Length} template program(s) available.",
                new
                {
                    schemaVersion = ToolSchemaVersion,
                    action = "list",
                    templates = listed,
                    note = "Templates are memory only. Pass action=build with 'templateId' to receive the program plus a " +
                           "matching variable table for ST generation and simulation."
                });
        }

        if (string.IsNullOrWhiteSpace(templateId))
        {
            throw new ArgumentException(
                "Parameter 'templateId' is required for action=build. Known ids: " +
                $"{LadderTemplates.StartStopLatchProgramId}, {LadderTemplates.TimerDelayOnProgramId}, {LadderTemplates.CounterBatchProgramId}.");
        }

        var id = templateId.Trim();
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (role, name) in variables ?? new Dictionary<string, string>())
        {
            if (!RolesOf(id).Contains(role, StringComparer.OrdinalIgnoreCase))
            {
                throw new ArgumentException(
                    $"Unknown role '{role}' for template '{id}'. Valid roles: {string.Join(", ", RolesOf(id))}.");
            }

            names[role] = RequireIdentifier(name, $"variables.{role}");
        }

        var presetOverrides = presets ?? new Dictionary<string, string>();
        string Name(string role, string fallback) => names.TryGetValue(role, out var custom) ? custom : fallback;
        string Preset(string fallback) => presetOverrides.TryGetValue("preset", out var custom) && !string.IsNullOrWhiteSpace(custom)
            ? custom.Trim()
            : fallback;

        LadderProgram program;
        List<VariableDefinition> variableTable;
        switch (id)
        {
            case LadderTemplates.StartStopLatchProgramId:
            {
                var start = Name("start", "Start");
                var stop = Name("stop", "Stop");
                var run = Name("run", "Run");
                program = LadderTemplates.StartStopLatch(startVariable: start, stopVariable: stop, runVariable: run);
                variableTable =
                [
                    Bool(start, VariableKind.Input),
                    Bool(stop, VariableKind.Input),
                    Bool(run, VariableKind.Output)
                ];
                break;
            }

            case LadderTemplates.TimerDelayOnProgramId:
            {
                var enable = Name("enable", "Enable");
                var timer = Name("timer", "Ton1");
                var output = Name("output", "DelayedOut");
                var preset = Preset("T#3s");
                program = LadderTemplates.TimerDelayOn(enableVariable: enable, timerInstance: timer, preset: preset,
                    outputVariable: output);
                variableTable =
                [
                    Bool(enable, VariableKind.Input),
                    new VariableDefinition { Name = timer, DataType = "TON", Kind = VariableKind.Instance },
                    Bool(output, VariableKind.Output)
                ];
                break;
            }

            case LadderTemplates.CounterBatchProgramId:
            {
                var count = Name("count", "PartSensor");
                var counter = Name("counter", "Cnt1");
                var output = Name("output", "BatchDone");
                var reset = Name("reset", "ResetBatch");
                var preset = Preset("10");
                program = LadderTemplates.CounterBatch(countVariable: count, counterInstance: counter, preset: preset,
                    resetVariable: reset, doneVariable: output);
                variableTable =
                [
                    Bool(count, VariableKind.Input),
                    new VariableDefinition { Name = counter, DataType = "CTU", Kind = VariableKind.Instance },
                    Bool(output, VariableKind.Output),
                    Bool(reset, VariableKind.Internal)
                ];
                break;
            }

            default:
                throw new ArgumentException(
                    $"Unknown templateId '{id}'. Known ids: {LadderTemplates.StartStopLatchProgramId}, " +
                    $"{LadderTemplates.TimerDelayOnProgramId}, {LadderTemplates.CounterBatchProgramId}.");
        }

        EnsureProgramBounds(program, "template program");

        return new EngineeringToolOutcome(true,
            $"Built template '{id}' with {program.Networks.Count} network(s) and {variableTable.Count} variable(s).",
            new
            {
                schemaVersion = ToolSchemaVersion,
                action = "build",
                templateId = id,
                program = ToElement(program, IrJson),
                variables = ToElement(variableTable, ProjectJson),
                project = ToElement(new EngineeringProject
                {
                    ProjectId = program.ProgramId,
                    Title = program.Title,
                    Variables = variableTable,
                    Programs = [program]
                }, ProjectJson),
                note = "Memory only. The variable table matches the emitted tag names; validate, generate ST or simulate from it."
            });
    }

    private static IReadOnlyList<string> RolesOf(string templateId) => templateId switch
    {
        LadderTemplates.StartStopLatchProgramId => ["start", "stop", "run"],
        LadderTemplates.TimerDelayOnProgramId => ["enable", "timer", "output"],
        LadderTemplates.CounterBatchProgramId => ["count", "counter", "output", "reset"],
        _ => []
    };

    private static VariableDefinition Bool(string name, VariableKind kind) => new()
    {
        Name = name,
        DataType = "BOOL",
        Kind = kind
    };

    private static string RequireIdentifier(string value, string path)
    {
        var trimmed = (value ?? string.Empty).Trim();
        if (!IecIdentifier.IsMatch(trimmed))
        {
            throw new ArgumentException(
                $"'{value}' in '{path}' is not an IEC 61131-3 identifier (ASCII letters, digits and '_', not starting with a digit).");
        }

        return trimmed;
    }

    // ================================================================= generate_st

    /// <summary>Ladder IR to Structured Text through <see cref="LadderToStGenerator"/> (memory only).</summary>
    public EngineeringToolOutcome GenerateSt(
        JsonElement programElement,
        JsonElement variablesElement,
        string? pouName,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var program = ReadProgram(programElement, "program");
        var variables = ReadVariables(variablesElement, "variables");

        // Binding/type gate: with a supplied variable table the program must bind to it before any ST is emitted. Without a
        // table there is nothing to bind against, so the generator's own symbol handling stays in charge.
        if (variables.Count > 0)
        {
            var blocked = BlockedByAnalysis("ST generation", ProjectFor(program, variables), program);
            if (blocked is not null)
            {
                return blocked;
            }
        }

        var options = new LadderToStOptions();
        if (!string.IsNullOrWhiteSpace(pouName))
        {
            options = options with { PouName = pouName.Trim() };
        }

        var result = new LadderToStGenerator().Generate(program, variables.Count == 0 ? null : variables, options);
        if (result.Text.Length > MaxInlineJsonCharacters)
        {
            throw new ArgumentException(
                $"Generated ST source is {result.Text.Length} characters, above the {MaxInlineJsonCharacters} character " +
                "inline limit; reduce the program before exporting it.");
        }

        var success = !result.HasErrors;
        return new EngineeringToolOutcome(success,
            success
                ? $"Generated {result.Text.Length} characters of ST for '{result.PouName}' (sha256 {result.Sha256})."
                : $"ST generation reported {result.Diagnostics.Count(d => d.Severity == DiagnosticSeverity.Error)} error(s).",
            new
            {
                schemaVersion = ToolSchemaVersion,
                language = "ST",
                pouName = result.PouName,
                text = result.Text,
                characterCount = result.Text.Length,
                sha256 = result.Sha256,
                diagnostics = result.Diagnostics,
                note = "Vendor-neutral IEC 61131-3 text. Nothing was written, imported or compiled."
            });
    }

    // ================================================================= render_ladder

    /// <summary>
    /// Lays the program out with the real shared grid layout engine and renders it with the real SVG renderer. The result is
    /// explicitly identified as a <em>non-native</em> preview: no vendor IDE produced it.
    /// </summary>
    public EngineeringToolOutcome RenderLadder(
        JsonElement programElement,
        JsonElement layoutElement,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var program = ReadProgram(programElement, "program");
        var options = ReadLayoutOptions(layoutElement);

        var model = options is null
            ? LadderGridLayout.Layout(program)
            : new LadderGridLayout(options).Build(program);
        var svg = LadderSvgRenderer.Render(model);

        if (svg.Length > MaxSvgCharacters)
        {
            throw new ArgumentException(
                $"Rendered SVG is {svg.Length} characters, above the {MaxSvgCharacters} character inline limit; " +
                "reduce the program or the network count before rendering.");
        }

        var networks = model.Networks.Count;
        var elements = model.Networks.Sum(n => n.Elements.Count);
        var sha256 = HashText(svg);

        return new EngineeringToolOutcome(true,
            $"Rendered {networks} network(s) / {elements} element(s) to {svg.Length} characters of SVG (sha256 {sha256}).",
            new
            {
                schemaVersion = ToolSchemaVersion,
                svg,
                sha256,
                characterCount = svg.Length,
                networkCount = networks,
                elementCount = elements,
                layoutEngine = nameof(LadderGridLayout),
                renderer = nameof(LadderSvgRenderer),
                svgNamespace = LadderSvgRenderer.SvgNamespace,
                preview = new
                {
                    native = false,
                    kind = "non-native-preview",
                    note = "PLCmcp's own deterministic grid layout plus SVG renderer. It is NOT a vendor IDE rendering, " +
                           "does not prove the diagram is accepted by any IDE and never reflects vendor-specific layout rules."
                }
            });
    }

    private static LadderLayoutOptions? ReadLayoutOptions(JsonElement element)
    {
        if (!HasValue(element))
        {
            return null;
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException("Parameter 'layout' must be an object.");
        }

        var options = new LadderLayoutOptions();
        if (TryNumber(element, "cellWidth", out var cellWidth)) options = options with { CellWidth = cellWidth };
        if (TryNumber(element, "cellHeight", out var cellHeight)) options = options with { CellHeight = cellHeight };
        if (TryNumber(element, "marginX", out var marginX)) options = options with { MarginX = marginX };
        if (TryNumber(element, "marginY", out var marginY)) options = options with { MarginY = marginY };
        if (TryNumber(element, "elementWidth", out var elementWidth)) options = options with { ElementWidth = elementWidth };
        if (TryNumber(element, "elementHeight", out var elementHeight)) options = options with { ElementHeight = elementHeight };
        if (element.TryGetProperty("maxColumns", out var maxColumns) && maxColumns.ValueKind == JsonValueKind.Number)
        {
            if (!maxColumns.TryGetInt32(out var parsed) || parsed < 1)
            {
                throw new ArgumentException("Parameter 'layout.maxColumns' must be a positive integer.");
            }

            options = options with { MaxColumns = parsed };
        }

        return options;
    }

    private static bool TryNumber(JsonElement parent, string name, out double value)
    {
        value = 0;
        if (!parent.TryGetProperty(name, out var property) || property.ValueKind == JsonValueKind.Null)
        {
            return false;
        }

        if (property.ValueKind != JsonValueKind.Number || !property.TryGetDouble(out value) || !double.IsFinite(value))
        {
            throw new ArgumentException($"Parameter 'layout.{name}' must be a finite number.");
        }

        return true;
    }

    // ================================================================= simulate

    /// <summary>
    /// Bounded, offline, level-1 simulation of a ladder program (<see cref="LadderSimulatorFactory"/> /
    /// <see cref="ILadderSimulator"/>): <paramref name="scans"/> scans are executed, then the state is reported.
    /// </summary>
    public EngineeringToolOutcome Simulate(
        JsonElement programElement,
        JsonElement variablesElement,
        IReadOnlyDictionary<string, string>? inputs,
        int scans,
        int scanCycleMs,
        IReadOnlyList<string>? watch,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (scans < 1 || scans > MaxTotalScans)
        {
            throw new ArgumentException($"Parameter 'scans' must be an integer from 1 to {MaxTotalScans}.");
        }

        if (scanCycleMs < 1 || scanCycleMs > 1_000)
        {
            throw new ArgumentException("Parameter 'scanCycleMs' must be an integer from 1 to 1000.");
        }

        var program = ReadProgram(programElement, "program");
        var variables = ReadVariables(variablesElement, "variables");

        // Binding/type gate before any scan runs, but only when a table was supplied: without one there is no declared model
        // to bind against and the simulator keeps its own symbol inference.
        if (variables.Count > 0)
        {
            var blocked = BlockedByAnalysis("Simulation", ProjectFor(program, variables), program);
            if (blocked is not null)
            {
                return blocked;
            }
        }
        var simulator = new LadderSimulatorFactory().Create(program, variables, scanCycleMs);

        var rejected = new List<string>();
        if (inputs is not null)
        {
            foreach (var (name, text) in inputs)
            {
                if (!simulator.TrySetInput(name, text ?? string.Empty))
                {
                    rejected.Add(name);
                }
            }
        }

        if (rejected.Count > 0)
        {
            throw new ArgumentException(
                $"Parameter 'inputs' drives variable(s) the simulator cannot set: {string.Join(", ", rejected)}. " +
                $"Settable inputs: {string.Join(", ", simulator.Inputs.Take(50))}" +
                (simulator.Inputs.Count > 50 ? ", …" : string.Empty) + ".");
        }

        var diagnostics = new List<LadderDiagnostic>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var scan = 0; scan < scans; scan++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var diagnostic in simulator.StepScan().Diagnostics)
            {
                if (diagnostics.Count < 64 && seen.Add(diagnostic.Code + "\u001f" + diagnostic.Message))
                {
                    diagnostics.Add(diagnostic);
                }
            }
        }

        var snapshot = simulator.Snapshot();
        var state = snapshot
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .ToDictionary(pair => pair.Key, pair => pair.Value.ToText(), StringComparer.Ordinal);

        if (watch is not null)
        {
            var unknown = watch.Where(name => !snapshot.ContainsKey(name)).ToArray();
            if (unknown.Length > 0)
            {
                throw new ArgumentException(
                    $"Parameter 'watch' names variable(s) the program does not know: {string.Join(", ", unknown)}.");
            }
        }

        var watched = watch is null
            ? null
            : watch.ToDictionary(name => name, name => snapshot[name].ToText(), StringComparer.Ordinal);

        var failed = diagnostics.Count(d => d.Severity == DiagnosticSeverity.Error);
        return new EngineeringToolOutcome(failed == 0,
            failed == 0
                ? $"Simulated {scans} scan(s) at {scanCycleMs} ms; {simulator.Outputs.Count} output variable(s) tracked."
                : $"Simulation produced {failed} error diagnostic(s); the result is not a valid program behaviour.",
            new
            {
                schemaVersion = ToolSchemaVersion,
                scans,
                scanCycleMs,
                elapsedProgramMs = scans * scanCycleMs,
                errorCount = failed,
                warningCount = diagnostics.Count(d => d.Severity == DiagnosticSeverity.Warning),
                diagnostics,
                inputs = simulator.Inputs,
                outputs = simulator.Outputs,
                watched,
                state,
                evidence = "LadderSimulationLevel1",
                evidenceLevel = 1,
                note = SimulationEvidenceNote + " Values are interpreter state, never PLC data."
            });
    }

    // ================================================================= run_tests

    /// <summary>
    /// Replays the project's verification scenarios against the offline simulator, with all scan counts clamped to the
    /// per-call budget so a runaway scenario cannot hang the server.
    /// </summary>
    public EngineeringToolOutcome RunTests(
        JsonElement projectElement,
        IReadOnlyList<string>? scenarioIds,
        int settleScansLimit,
        int scanCycleMs,
        int maxTotalScans,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (settleScansLimit < 1 || settleScansLimit > MaxScenarioSettleScans)
        {
            throw new ArgumentException(
                $"Parameter 'settleScansLimit' must be an integer from 1 to {MaxScenarioSettleScans}.");
        }

        if (maxTotalScans < 1 || maxTotalScans > MaxTotalScans)
        {
            throw new ArgumentException($"Parameter 'maxTotalScans' must be an integer from 1 to {MaxTotalScans}.");
        }

        if (scanCycleMs < 1 || scanCycleMs > 1_000)
        {
            throw new ArgumentException("Parameter 'scanCycleMs' must be an integer from 1 to 1000.");
        }

        var project = ReadProject(projectElement, "project");
        if (project.Programs.Count == 0)
        {
            throw new ArgumentException(
                $"Project '{project.ProjectId}' declares no ladder program (programs[] is empty); run " +
                "plc_engineering_generate_ladder first and pass its merged 'project' back in.");
        }

        var program = project.Programs[0];
        EnsureProgramBounds(program, "project program");

        var scenarios = project.Scenarios;
        if (scenarioIds is { Count: > 0 })
        {
            var wanted = new HashSet<string>(scenarioIds, StringComparer.OrdinalIgnoreCase);
            scenarios = project.Scenarios.Where(s => wanted.Contains(s.Id)).ToList();
            var missing = wanted.Where(id => scenarios.All(s => !string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase))).ToArray();
            if (missing.Length > 0)
            {
                throw new ArgumentException(
                    $"Parameter 'scenarioIds' names unknown scenario(s): {string.Join(", ", missing)}. " +
                    $"Project scenarios: {string.Join(", ", project.Scenarios.Select(s => s.Id))}.");
            }
        }

        if (scenarios.Count == 0)
        {
            throw new ArgumentException(
                $"Project '{project.ProjectId}' declares no verification scenario; add scenarios[] or use " +
                "plc_engineering_simulate for a direct scan run.");
        }

        var clamped = new List<VerificationScenario>(scenarios.Count);
        var anyClamped = false;
        foreach (var scenario in scenarios)
        {
            var reduced = ClampScenario(scenario, settleScansLimit, out var wasClamped);
            clamped.Add(reduced);
            anyClamped |= wasClamped;
        }
        var plannedScans = clamped.Sum(s => s.Steps.Sum(step => Math.Max(1, step.SettleScans)));
        if (plannedScans > maxTotalScans)
        {
            throw new ArgumentException(
                $"The selected scenario(s) would execute {plannedScans} scan(s), above the per-call budget of " +
                $"{maxTotalScans}. Lower 'settleScansLimit', select fewer 'scenarioIds' or raise 'maxTotalScans' " +
                $"(hard ceiling {MaxTotalScans}).");
        }
        // Binding/type gate plus the requirement gate: a scenario replay on a program that violates the table (or a project
        // whose requirements are not traceable) would produce passing evidence for a program that cannot be built.
        var blocked = BlockedByAnalysis("Scenario replay", project, program, RequirementGate.Default.Evaluate(project));
        if (blocked is not null)
        {
            return blocked;
        }

        var simulator = new LadderSimulatorFactory().Create(program, project.Variables, scanCycleMs);
        var runner = new LadderScenarioRunner(simulator, project);

        var results = new List<ScenarioRunResult>();
        var executed = 0;
        foreach (var scenario in clamped)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // The token reaches the runner's per-scan loop, and a scenario it had to cut short is surfaced as a real
            // cancellation instead of being folded into a "some scenario failed" result that would look like analysis output.
            var result = runner.Run(scenario, cancellationToken);
            if (result.Diagnostics.Any(d => d.Code == ScenarioCancelledCode))
            {
                throw new OperationCanceledException(
                    $"Scenario '{scenario.Id}' was cancelled after {result.TotalScans} scan(s); the run_tests result was discarded.",
                    cancellationToken);
            }
            executed += result.TotalScans;
            results.Add(result);
            if (executed > maxTotalScans)
            {
                throw new InvalidOperationException(
                    $"Aborted: the scenarios executed {executed} scans, above the budget of {maxTotalScans}.");
            }
        }

        var passed = results.Count(r => r.Passed);
        var failedScenarios = results.Count - passed;

        return new EngineeringToolOutcome(failedScenarios == 0,
            failedScenarios == 0
                ? $"{passed}/{results.Count} scenario(s) passed in {executed} scan(s)."
                : $"{passed}/{results.Count} scenario(s) passed; {failedScenarios} failed. See the per-step assertions.",
            new
            {
                schemaVersion = ToolSchemaVersion,
                programId = program.ProgramId,
                scenarioCount = results.Count,
                passedCount = passed,
                failedCount = failedScenarios,
                totalScans = executed,
                scanCycleMs,
                settleScansLimit,
                truncated = anyClamped,
                results,
                evidence = "LadderSimulationLevel1",
                evidenceLevel = 1,
                note = SimulationEvidenceNote +
                       " A passing scenario proves the IR behaves as asserted in this interpreter; it never proves " +
                       "vendor compiler acceptance or hardware behaviour."
            });
    }

    private static VerificationScenario ClampScenario(VerificationScenario scenario, int settleScansLimit, out bool clamped)
    {
        clamped = false;
        if (scenario.Steps.Count == 0)
        {
            return scenario;
        }

        var steps = scenario.Steps
            .Select(step => step.SettleScans switch
            {
                < 1 => step with { SettleScans = 1 },
                _ when step.SettleScans > settleScansLimit => step with { SettleScans = settleScansLimit },
                _ => step
            })
            .ToList();

        clamped = steps.Where((step, index) => step.SettleScans != scenario.Steps[index].SettleScans).Any();
        return scenario with { Steps = steps };
    }

    // ================================================================= generate_project

    /// <summary>
    /// Runs one vendor backend's offline generator into a fresh run directory. Evidence is clamped to
    /// <see cref="VerificationEvidence.FormatChecked"/> and files are only ever written below the engineering root.
    /// </summary>
    public async Task<EngineeringToolOutcome> GenerateProjectAsync(
        string vendorId,
        JsonElement programElement,
        JsonElement projectElement,
        JsonElement variablesElement,
        JsonElement targetElement,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var backend = _backends.GetRequired(RequireText(vendorId, "vendorId"));
        var program = ReadProgram(programElement, "program");
        var project = ResolveProject(projectElement, variablesElement, program);
        var target = ReadTarget(targetElement, backend.Identity.VendorId);

        // Gates BEFORE anything is written: the requirement gate and the program's binding/type rules against the project
        // table both have to pass, so no run directory and no artifact is ever produced from an unusable program. Binding is
        // only checked when a variable table exists (a program-only call has no declared model to bind against).
        var blocked = BlockedByAnalysis("Project generation", project, program, RequirementGate.Default.Evaluate(project),
            requireBinding: project.Variables.Count > 0);
        if (blocked is not null)
        {
            return blocked;
        }

        var runId = NewRunId();
        var outputDirectory = Path.Combine(_root, runId);
        Directory.CreateDirectory(outputDirectory);
        var generation = await backend.GenerateProjectAsync(project, program, target, outputDirectory, cancellationToken)
            .ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        var evidence = ClampEvidence(generation.Evidence, out var clamped, out var reported);
        var diagnostics = generation.Diagnostics.ToList();
        if (clamped)
        {
            diagnostics.Add(ClampDiagnostic(backend.Identity.VendorId, reported));
        }

        await RecordAsync("engineering.generate_project", backend.Identity.VendorId, "generate_project",
            new { runId, status = generation.Status.ToString(), artifacts = generation.Artifacts.Count }, cancellationToken)
            .ConfigureAwait(false);

        var success = generation.Status != GenerationStatus.Failed && generation.Artifacts.Count > 0;
        var message = success
            ? $"Backend '{backend.Identity.VendorId}' wrote {generation.Artifacts.Count} artifact(s) into run '{runId}' " +
              $"(evidence {evidence})."
            : $"Backend '{backend.Identity.VendorId}' produced no usable artifact (status {generation.Status}); " +
              "nothing is claimed as generated.";

        return new EngineeringToolOutcome(success, message, new
        {
            schemaVersion = ToolSchemaVersion,
            runId,
            outputDirectory,
            vendorId = backend.Identity.VendorId,
            displayName = backend.Identity.DisplayName,
            projectId = project.ProjectId,
            programId = program.ProgramId,
            target = new { target.ProductLine, target.CpuType, target.Firmware, target.ProjectName },
            status = generation.Status,
            evidence,
            reportedEvidence = reported,
            evidenceClamped = clamped,
            artifacts = generation.Artifacts,
            formatChecks = generation.FormatChecks,
            diagnostics,
            disclaimer = LadderBackendDisclaimers.Default
        });
    }

    // ================================================================= import

    /// <summary>
    /// Reads a vendor export back into the IR. The path must resolve inside the engineering root; traversal, links and
    /// reparse points between the root and the file are rejected, and the size is bounded.
    /// </summary>
    public async Task<EngineeringToolOutcome> ImportAsync(
        string vendorId,
        string path,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var backend = _backends.GetRequired(RequireText(vendorId, "vendorId"));
        var safePath = ResolveReadableFile(path);

        var info = new FileInfo(safePath);
        if (info.Length > MaxImportBytes)
        {
            throw new ArgumentException(
                $"File '{safePath}' is {info.Length} bytes, above the {MaxImportBytes} byte import limit.");
        }

        var import = await backend.ImportAsync(safePath, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        var evidence = ClampEvidence(import.Evidence, out var clamped, out var reported);
        var diagnostics = import.Diagnostics.ToList();
        if (clamped)
        {
            diagnostics.Add(ClampDiagnostic(backend.Identity.VendorId, reported));
        }

        await RecordAsync("engineering.import", backend.Identity.VendorId, "import",
            new { sourcePath = safePath, success = import.Success, programs = import.Programs.Count }, cancellationToken)
            .ConfigureAwait(false);

        var project = new EngineeringProject
        {
            ProjectId = import.Programs.Count > 0 && !string.IsNullOrWhiteSpace(import.Programs[0].ProgramId)
                ? import.Programs[0].ProgramId
                : "IMPORTED",
            Title = import.Programs.Count > 0 ? import.Programs[0].Title : null,
            Variables = import.Variables,
            Programs = import.Programs
        };

        return new EngineeringToolOutcome(import.Success, import.Summary, new
        {
            schemaVersion = ToolSchemaVersion,
            vendorId = backend.Identity.VendorId,
            sourcePath = safePath,
            byteLength = info.Length,
            evidence,
            reportedEvidence = reported,
            evidenceClamped = clamped,
            programCount = import.Programs.Count,
            variableCount = import.Variables.Count,
            programs = ToElement(import.Programs, IrJson),
            variables = ToElement(import.Variables, ProjectJson),
            project = ToElement(project, ProjectJson),
            diagnostics,
            note = "Only files inside the engineering root are readable. The returned 'project' can be fed straight into " +
                   "validate / generate_st / simulate."
        });
    }

    // ================================================================= build

    /// <summary>
    /// Generates into a fresh run directory and then asks the backend to compile. Contrary to the vendor tools, an offline
    /// backend reports <see cref="BuildStatus.Unavailable"/>; that is surfaced as a failed operation, never as a build.
    /// </summary>
    public async Task<EngineeringToolOutcome> BuildAsync(
        string vendorId,
        JsonElement programElement,
        JsonElement projectElement,
        JsonElement variablesElement,
        JsonElement targetElement,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var backend = _backends.GetRequired(RequireText(vendorId, "vendorId"));
        var program = ReadProgram(programElement, "program");
        var project = ResolveProject(projectElement, variablesElement, program);
        var target = ReadTarget(targetElement, backend.Identity.VendorId);

        // Same two gates as generation, and again before the run directory exists: a build is never attempted for a
        // program that violates the table or a project whose requirements are not satisfied. Binding needs a table, so it
        // applies only when the caller supplied one.
        var blocked = BlockedByAnalysis("Build", project, program, RequirementGate.Default.Evaluate(project),
            requireBinding: project.Variables.Count > 0);
        if (blocked is not null)
        {
            return blocked;
        }

        var runId = NewRunId();
        var outputDirectory = Path.Combine(_root, runId);
        Directory.CreateDirectory(outputDirectory);

        var generation = await backend.GenerateProjectAsync(project, program, target, outputDirectory, cancellationToken)
            .ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        var projectHash = HashText(JsonSerializer.Serialize(program, IrJson));
        var job = await _jobs.CreateJobAsync(backend.Identity.VendorId, EngineeringActionKind.Compile, projectHash,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        await _jobs.TransitionAsync(job.JobId, JobState.Running, cancellationToken: cancellationToken).ConfigureAwait(false);

        BuildJobResult build;
        try
        {
            build = await backend.BuildAsync(generation, target, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await _jobs.TransitionAsync(job.JobId, JobState.Cancelled, "Cancelled by the caller.", cancellationToken: CancellationToken.None)
                .ConfigureAwait(false);
            throw;
        }
        catch (Exception ex)
        {
            await _jobs.TransitionAsync(job.JobId, JobState.Failed, $"{ex.GetType().Name}: {ex.Message}",
                cancellationToken: CancellationToken.None).ConfigureAwait(false);
            throw;
        }

        cancellationToken.ThrowIfCancellationRequested();

        var evidence = ClampEvidence(build.Evidence, out var clamped, out var reported);
        var diagnostics = build.Diagnostics.ToList();
        if (clamped)
        {
            diagnostics.Add(ClampDiagnostic(backend.Identity.VendorId, reported));
        }

        var succeeded = build.Status == BuildStatus.Succeeded;
        var jobState = succeeded ? JobState.Succeeded : JobState.Failed;
        var jobError = succeeded ? null : $"Build status {build.Status}: {build.Summary}";
        await _jobs.TransitionAsync(job.JobId, jobState, jobError, build.Summary, CancellationToken.None)
            .ConfigureAwait(false);

        await RecordAsync("engineering.build", backend.Identity.VendorId, "build",
            new { runId, jobId = job.JobId, status = build.Status.ToString() }, CancellationToken.None)
            .ConfigureAwait(false);

        var message = succeeded
            ? $"Backend '{backend.Identity.VendorId}' reported a successful build (job {job.JobId})."
            : $"No build was performed: backend '{backend.Identity.VendorId}' reports {build.Status}. {build.Summary}";

        return new EngineeringToolOutcome(succeeded, message, new
        {
            schemaVersion = ToolSchemaVersion,
            runId,
            outputDirectory,
            jobId = job.JobId,
            vendorId = backend.Identity.VendorId,
            projectId = project.ProjectId,
            programId = program.ProgramId,
            target = new { target.ProductLine, target.CpuType, target.Firmware, target.ProjectName },
            generationStatus = generation.Status,
            buildStatus = build.Status,
            evidence,
            reportedEvidence = reported,
            evidenceClamped = clamped,
            errorCount = build.ErrorCount,
            warningCount = build.WarningCount,
            logPath = build.LogPath,
            artifacts = generation.Artifacts,
            formatChecks = generation.FormatChecks,
            diagnostics,
            summary = build.Summary,
            note = "An offline build cannot succeed: no vendor compiler is invoked. The generated artifacts in 'runId' are " +
                   "the only verified output (evidence <= " + nameof(VerificationEvidence.FormatChecked) + ").",
            disclaimer = LadderBackendDisclaimers.Default
        });
    }

    // ================================================================= artifacts / jobs / export

    /// <summary>Recomputes the hash of every file of one run, re-validating containment first.</summary>
    public EngineeringToolOutcome GetArtifacts(string runId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var directory = ResolveRunDirectory(runId);

        var artifacts = EnumerateFiles(directory)
            .Select(file =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                var info = new FileInfo(file);
                return new
                {
                    relativePath = RelativeTo(directory, file),
                    byteLength = info.Length,
                    sha256 = HashFile(file),
                    modifiedAt = info.LastWriteTimeUtc
                };
            })
            .OrderBy(a => a.relativePath, StringComparer.Ordinal)
            .ToArray();

        return new EngineeringToolOutcome(true,
            $"Run '{Path.GetFileName(directory)}' holds {artifacts.Length} artifact(s); every hash was recomputed from disk.",
            new
            {
                schemaVersion = ToolSchemaVersion,
                runId = Path.GetFileName(directory),
                outputDirectory = directory,
                artifactCount = artifacts.Length,
                totalBytes = artifacts.Sum(a => a.byteLength),
                artifacts
            });
    }

    /// <summary>Reads one governance job (created by <c>plc_engineering_build</c>) through the shared job state machine.</summary>
    public async Task<EngineeringToolOutcome> GetJobAsync(string jobId, CancellationToken cancellationToken)
    {
        var job = await _jobs.GetJobAsync(RequireText(jobId, "jobId"), cancellationToken).ConfigureAwait(false)
                 ?? throw new KeyNotFoundException($"Job '{jobId}' was not found in the local job store.");
        return new EngineeringToolOutcome(true, $"Job {job.JobId} is {job.State}.", job);
    }

    /// <summary>
    /// Zips the artifacts of one run into a NEW run directory and writes a manifest with the hashes of both the archive and
    /// every member, so the export is self-verifying.
    /// </summary>
    public async Task<EngineeringToolOutcome> ExportAsync(string runId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var sourceDirectory = ResolveRunDirectory(runId);
        var files = EnumerateFiles(sourceDirectory).OrderBy(f => f, StringComparer.Ordinal).ToArray();
        if (files.Length == 0)
        {
            throw new ArgumentException($"Run '{Path.GetFileName(sourceDirectory)}' contains no artifact to export.");
        }

        var exportId = NewRunId();
        var exportDirectory = Path.Combine(_root, exportId);
        Directory.CreateDirectory(exportDirectory);

        var stagingDirectory = Path.Combine(exportDirectory, "files");
        var members = new List<object>();
        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relative = RelativeTo(sourceDirectory, file);
            var target = Path.Combine(stagingDirectory, relative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: false);
            var info = new FileInfo(target);
            members.Add(new { relativePath = relative, byteLength = info.Length, sha256 = HashFile(target) });
        }

        var zipPath = Path.Combine(exportDirectory, "artifacts.zip");
        ZipFile.CreateFromDirectory(stagingDirectory, zipPath, CompressionLevel.Optimal, includeBaseDirectory: false);
        var zipInfo = new FileInfo(zipPath);

        var manifest = new
        {
            schemaVersion = ToolSchemaVersion,
            sourceRunId = Path.GetFileName(sourceDirectory),
            exportRunId = exportId,
            createdAtUtc = DateTimeOffset.UtcNow,
            archive = new { fileName = "artifacts.zip", byteLength = zipInfo.Length, sha256 = HashFile(zipPath) },
            members,
            note = "Offline export. The archive holds the exact bytes of the source run; no vendor tool verified them."
        };
        var manifestPath = Path.Combine(exportDirectory, "manifest.json");
        await File.WriteAllTextAsync(manifestPath, JsonSerializer.Serialize(manifest, ProjectJson), Encoding.UTF8, cancellationToken)
            .ConfigureAwait(false);
        Directory.Delete(stagingDirectory, recursive: true);

        await RecordAsync("engineering.export", "engineering", "export",
            new { sourceRunId = Path.GetFileName(sourceDirectory), exportRunId = exportId, members = members.Count }, cancellationToken)
            .ConfigureAwait(false);

        return new EngineeringToolOutcome(true,
            $"Exported {members.Count} artifact(s) into run '{exportId}' (zip sha256 {HashFile(zipPath)}).",
            new
            {
                schemaVersion = ToolSchemaVersion,
                exportRunId = exportId,
                outputDirectory = exportDirectory,
                archivePath = zipPath,
                archiveByteLength = zipInfo.Length,
                archiveSha256 = HashFile(zipPath),
                manifestPath,
                manifestByteLength = new FileInfo(manifestPath).Length,
                memberCount = members.Count,
                members
            });
    }

    // ================================================================= shared plumbing

    private EngineeringProject ResolveProject(JsonElement projectElement, JsonElement variablesElement, LadderProgram program)
    {
        if (HasValue(projectElement))
        {
            var declared = ReadProject(projectElement, "project");
            return declared.Programs.Any(p => string.Equals(p.ProgramId, program.ProgramId, StringComparison.Ordinal))
                ? declared
                : declared with { Programs = MergePrograms(declared.Programs, program) };
        }

        var variables = ReadVariables(variablesElement, "variables");
        return new EngineeringProject
        {
            ProjectId = string.IsNullOrWhiteSpace(program.ProgramId) ? "PROGRAM" : program.ProgramId,
            Title = program.Title,
            Variables = variables,
            Programs = [program]
        };
    }

    private static EngineeringTarget ReadTarget(JsonElement element, string vendorId)
    {
        if (!HasValue(element))
        {
            throw new ArgumentException(
                "Parameter 'target' is required: an object with at least 'productLine' (one of the backend's product " +
                "lines, optionally with a version, e.g. 'CODESYS V3.5 SP19').");
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException("Parameter 'target' must be an object.");
        }

        var productLine = RequireText(ReadString(element, "productLine"), "target.productLine");
        string? cpuType = ReadString(element, "cpuType");
        string? firmware = ReadString(element, "firmware");
        var projectName = ReadString(element, "projectName");
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        if (element.TryGetProperty("options", out var optionsElement) && optionsElement.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in optionsElement.EnumerateObject())
            {
                if (property.Value.ValueKind is not (JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False))
                {
                    throw new ArgumentException($"Parameter 'target.options.{property.Name}' must be a scalar.");
                }

                options[property.Name] = property.Value.ValueKind == JsonValueKind.String
                    ? property.Value.GetString() ?? string.Empty
                    : property.Value.GetRawText().Trim('"');
            }
        }

        return new EngineeringTarget
        {
            VendorId = vendorId,
            ProductLine = productLine,
            CpuType = cpuType,
            Firmware = firmware,
            ProjectName = string.IsNullOrWhiteSpace(projectName) ? "PLCmcpProject" : projectName!.Trim(),
            Options = options
        };
    }

    private static DeviceLadderRequest ReadDeviceRequest(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException("Parameter 'deviceRequest' must be an object.");
        }

        var deviceId = RequireIdentifier(RequireText(ReadString(element, "deviceId"), "deviceRequest.deviceId"),
            "deviceRequest.deviceId");

        var archetypeText = RequireText(ReadString(element, "archetype"), "deviceRequest.archetype");
        if (!Enum.TryParse<DeviceArchetype>(archetypeText, ignoreCase: true, out var archetype))
        {
            throw new ArgumentException(
                $"Parameter 'deviceRequest.archetype' must be one of: {string.Join(", ", Enum.GetNames<DeviceArchetype>())}.");
        }

        var variables = ReadStringMap(element, "variables", "deviceRequest.variables");
        foreach (var role in variables.Keys)
        {
            RequireIdentifier(variables[role], $"deviceRequest.variables.{role}");
        }

        return new DeviceLadderRequest
        {
            DeviceId = deviceId,
            Archetype = archetype,
            Variables = variables,
            Presets = ReadStringMap(element, "presets", "deviceRequest.presets"),
            ProgramId = ReadString(element, "programId"),
            Title = ReadString(element, "title"),
            SourceRequirementIds = ReadStringList(element, "sourceRequirementIds")
        };
    }

    private static Dictionary<string, string> ReadStringMap(JsonElement parent, string name, string path)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!parent.TryGetProperty(name, out var element) || element.ValueKind == JsonValueKind.Null)
        {
            return result;
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException($"Parameter '{path}' must be an object of string values.");
        }

        foreach (var property in element.EnumerateObject())
        {
            if (property.Value.ValueKind != JsonValueKind.String)
            {
                throw new ArgumentException($"Property '{path}.{property.Name}' must be a string.");
            }

            result[property.Name] = property.Value.GetString() ?? string.Empty;
        }

        return result;
    }

    private static IReadOnlyList<string> ReadStringList(JsonElement parent, string name)
    {
        if (!parent.TryGetProperty(name, out var element) || element.ValueKind == JsonValueKind.Null)
        {
            return [];
        }

        if (element.ValueKind != JsonValueKind.Array)
        {
            throw new ArgumentException($"Parameter '{name}' must be an array of strings.");
        }

        var list = new List<string>();
        foreach (var item in element.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
            {
                throw new ArgumentException($"Parameter '{name}' must contain strings only.");
            }

            var text = item.GetString();
            if (!string.IsNullOrWhiteSpace(text))
            {
                list.Add(text!);
            }
        }

        return list;
    }

    private static string? ReadString(JsonElement parent, string name)
    {
        if (!parent.TryGetProperty(name, out var element) || element.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (element.ValueKind != JsonValueKind.String)
        {
            throw new ArgumentException($"Parameter '{name}' must be a string.");
        }

        var value = element.GetString();
        return string.IsNullOrWhiteSpace(value) ? null : value!.Trim();
    }

    private static EngineeringProject ReadProject(JsonElement element, string parameterName)
    {
        if (!HasValue(element))
        {
            throw new ArgumentException(
                $"Parameter '{parameterName}' is required: an inline EngineeringProject JSON object " +
                $"(schemaVersion {EngineeringProjectSchema.Version}, camelCase, 'kind' discriminators preserved).");
        }

        EnsureInlineSize(element, parameterName);
        if (element.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException($"Parameter '{parameterName}' must be a JSON object.");
        }

        try
        {
            return JsonSerializer.Deserialize<EngineeringProject>(element.GetRawText(), ProjectJson)
                   ?? throw new ArgumentException($"Parameter '{parameterName}' deserialized to null.");
        }
        catch (JsonException ex)
        {
            throw new ArgumentException(
                $"Parameter '{parameterName}' is not a valid EngineeringProject: {ex.Message}", ex);
        }
    }

    private static LadderProgram ReadProgram(JsonElement element, string parameterName)
    {
        if (!HasValue(element))
        {
            throw new ArgumentException(
                $"Parameter '{parameterName}' is required: an inline ladder IR JSON object (LadderProgram, schemaVersion " +
                $"{LadderIrSchema.Version}, 'kind' discriminator on every element).");
        }

        EnsureInlineSize(element, parameterName);
        if (element.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException($"Parameter '{parameterName}' must be a JSON object.");
        }

        LadderProgram program;
        try
        {
            program = JsonSerializer.Deserialize<LadderProgram>(element.GetRawText(), IrJson)
                      ?? throw new ArgumentException($"Parameter '{parameterName}' deserialized to null.");
        }
        catch (JsonException ex)
        {
            throw new ArgumentException($"Parameter '{parameterName}' is not a valid ladder program: {ex.Message}", ex);
        }

        if (program.Networks is null)
        {
            throw new ArgumentException($"Parameter '{parameterName}' has no 'networks' array.");
        }

        EnsureProgramBounds(program, parameterName);
        return program;
    }

    private static IReadOnlyList<VariableDefinition> ReadVariables(JsonElement element, string parameterName)
    {
        if (!HasValue(element))
        {
            return [];
        }

        EnsureInlineSize(element, parameterName);
        if (element.ValueKind != JsonValueKind.Array)
        {
            throw new ArgumentException($"Parameter '{parameterName}' must be an array of VariableDefinition objects.");
        }

        try
        {
            return JsonSerializer.Deserialize<List<VariableDefinition>>(element.GetRawText(), ProjectJson) ?? [];
        }
        catch (JsonException ex)
        {
            throw new ArgumentException($"Parameter '{parameterName}' is not a valid variable table: {ex.Message}", ex);
        }
    }

    private static void EnsureInlineSize(JsonElement element, string parameterName)
    {
        var length = element.GetRawText().Length;
        if (length > MaxInlineJsonCharacters)
        {
            throw new ArgumentException(
                $"Parameter '{parameterName}' is {length} characters of JSON, above the {MaxInlineJsonCharacters} " +
                "character inline limit.");
        }
    }

    private static void EnsureProgramBounds(LadderProgram program, string what)
    {
        if (program.Networks.Count > MaxProgramNetworks)
        {
            throw new ArgumentException(
                $"The {what} has {program.Networks.Count} networks, above the limit of {MaxProgramNetworks}.");
        }

        var elements = program.Networks.Sum(n => n.Elements?.Count ?? 0);
        if (elements > MaxProgramElements)
        {
            throw new ArgumentException(
                $"The {what} has {elements} elements, above the limit of {MaxProgramElements}.");
        }
    }

    // -- path safety ------------------------------------------------------------------------

    /// <summary>Resolves <paramref name="requested"/> and proves it is a readable file strictly inside the root.</summary>
    private string ResolveReadableFile(string? requested)
    {
        var text = RequireText(requested, "path");
        if (text.IndexOf('\0') >= 0)
        {
            throw new ArgumentException("Parameter 'path' contains a NUL character.");
        }

        if (text.StartsWith(@"\\", StringComparison.Ordinal) || text.StartsWith("//", StringComparison.Ordinal))
        {
            throw new ArgumentException(
                "Parameter 'path' must be a local path inside the engineering root; UNC and device paths are refused.");
        }

        string full;
        try
        {
            full = Path.GetFullPath(text, _root);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new ArgumentException($"Parameter 'path' is not a usable file path: {ex.Message}", ex);
        }

        EnsureContained(full, "path");
        if (Directory.Exists(full))
        {
            throw new ArgumentException($"'{full}' is a directory; parameter 'path' must name a file inside the engineering root.");
        }

        if (!File.Exists(full))
        {
            throw new ArgumentException($"'{full}' does not exist inside the engineering root.");
        }

        RejectReparsePoints(full);
        return full;
    }

    /// <summary>Resolves a run id (32 hex characters) to its directory and re-validates containment.</summary>
    private string ResolveRunDirectory(string? runId)
    {
        var id = RequireText(runId, "runId");
        if (id.Length != 32 || !id.All(Uri.IsHexDigit))
        {
            throw new ArgumentException(
                "Parameter 'runId' must be the 32 hexadecimal character run id returned by " +
                "plc_engineering_generate_project / plc_engineering_build / plc_engineering_export.");
        }

        var directory = Path.Combine(_root, id.ToLowerInvariant());
        EnsureContained(directory, "runId");
        if (!Directory.Exists(directory))
        {
            throw new ArgumentException($"Run '{id}' does not exist under the engineering root '{_root}'.");
        }

        RejectReparsePoints(directory);
        return Path.TrimEndingDirectorySeparator(directory);
    }

    private void EnsureContained(string fullPath, string parameterName)
    {
        var normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(fullPath));
        if (string.Equals(normalized, _root, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"Parameter '{parameterName}' must not address the engineering root itself.");
        }

        var prefix = _root + Path.DirectorySeparatorChar;
        if (!normalized.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException(
                $"Parameter '{parameterName}' resolves to '{normalized}', which is outside the engineering root " +
                $"'{_root}'. Only files and runs below that root are reachable.");
        }
    }

    /// <summary>Rejects any reparse point (junction, symlink, mount point) between the root and <paramref name="target"/>.</summary>
    private void RejectReparsePoints(string target)
    {
        var normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(target));
        var current = normalized;
        while (!string.Equals(current, _root, StringComparison.OrdinalIgnoreCase))
        {
            FileAttributes attributes;
            try
            {
                attributes = File.GetAttributes(current);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new ArgumentException($"Cannot inspect '{current}' for links: {ex.Message}", ex);
            }

            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                throw new ArgumentException(
                    $"'{current}' is a reparse point (link/junction); paths through links are refused so a run can never " +
                    "escape the engineering root.");
            }

            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || parent.Length >= current.Length)
            {
                throw new ArgumentException($"'{target}' is not inside the engineering root '{_root}'.");
            }

            current = Path.TrimEndingDirectorySeparator(parent);
        }
    }

    /// <summary>
    /// Recursively lists the real files of one run directory. Directories and files that are reparse points (symlinks,
    /// junctions, mount points) are refused rather than followed, so enumeration can never read or zip bytes from outside
    /// the run: <c>get_artifacts</c> and <c>export</c> fail loudly instead of silently following a link.
    /// </summary>
    private static IEnumerable<string> EnumerateFiles(string directory)
    {
        var pending = new Stack<string>();
        pending.Push(directory);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            foreach (var sub in Directory.EnumerateDirectories(current))
            {
                if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) != 0)
                {
                    throw new ArgumentException(
                        $"'{sub}' is a reparse point (link/junction); a run directory must contain real directories only, " +
                        "so nothing below it is enumerated, hashed or exported.");
                }

                pending.Push(sub);
            }

            foreach (var file in Directory.EnumerateFiles(current))
            {
                if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
                {
                    throw new ArgumentException(
                        $"'{file}' is a reparse point (link/junction); artifact hashing and export only read real files, " +
                        "so no bytes are taken through the link.");
                }

                yield return file;
            }
        }
    }

    private static string RelativeTo(string directory, string file)
        => Path.GetRelativePath(directory, file).Replace('\\', '/');

    // -- helpers ----------------------------------------------------------------------------

    private static bool HasValue(JsonElement element)
        => element.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null);

    private static string RequireText(string? value, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException($"Parameter '{parameterName}' is required and cannot be empty.");
        }

        return value.Trim();
    }

    private static string NewRunId() => Guid.NewGuid().ToString("N");

    private static JsonElement ToElement<T>(T value, JsonSerializerOptions options)
        => JsonSerializer.SerializeToElement(value, options);

    private static string HashText(string text) => HashBytes(Encoding.UTF8.GetBytes(text));

    private static string HashBytes(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static string HashFile(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private static VerificationEvidence ClampEvidence(
        VerificationEvidence reported,
        out bool clamped,
        out VerificationEvidence reportedValue)
    {
        reportedValue = reported;
        clamped = reported > VerificationEvidence.FormatChecked;
        return clamped ? VerificationEvidence.FormatChecked : reported;
    }

    private static LadderDiagnostic ClampDiagnostic(string vendorId, VerificationEvidence reported)
        => new(
            DiagnosticSeverity.Warning,
            "ENG-MCP-001",
            $"Backend '{vendorId}' reported evidence level {reported}, above the offline ceiling " +
            $"{VerificationEvidence.FormatChecked}; the reported level was capped. {EvidenceCeilingNote}");

    private async Task RecordAsync(string eventType, string targetId, string action, object details, CancellationToken cancellationToken)
    {
        try
        {
            await _audit.AppendAsync(eventType, targetId, "mcp", action, details, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Audit is best effort for offline tooling; a full/locked audit log must not mask the tool result.
            _ = ex;
        }
    }

}
