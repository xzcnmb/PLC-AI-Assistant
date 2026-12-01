using System.Text.Json;
using PlcMcp.Server.Governance;

namespace PlcMcp.Server.Mcp;

/// <summary>
/// Engineering layer of the MCP tool router: the fourteen <c>plc_engineering_*</c> tools that make the offline
/// vendor-neutral engineering pipeline usable from an MCP client.
/// <para>
/// <b>Registration.</b> <see cref="RegisterEngineeringTools"/> is called from the constructor only when
/// <c>ServerGovernanceServices.EngineeringEnabled</c> is true, so a server started without <c>--engineering-enable</c>
/// advertises exactly zero engineering tools (and every other tool is untouched).
/// </para>
/// <para>
/// <b>Shape.</b> These handlers only validate and normalise arguments; all analysis, generation, layout, simulation and
/// file work is delegated to <see cref="EngineeringToolApplication"/> so this file stays a thin adapter over a testable
/// composition layer. Every tool is offline: no IDE, no process, no script, no socket, no PLC.
/// </para>
/// <para>
/// <b>Error convention.</b> Invalid, null, malformed or oversized input throws <see cref="ArgumentException"/>, which the
/// shared dispatcher maps to an MCP <c>isError</c> result carrying an actionable message — never a success envelope with
/// an embedded error. A <see cref="EngineeringToolOutcome"/> with <c>Success = false</c> (generation produced an invalid
/// program, the offline build is Unavailable, an import failed) is mapped the same way, but the structured payload with
/// every diagnostic is still emitted.
/// </para>
/// </summary>
public sealed partial class McpToolRouter
{
    private const string InlineProjectDescription =
        "Inline vendor-neutral EngineeringProject JSON (schemaVersion 1.0, camelCase; enums as strings). " +
        "Every entity is traceable to requirement ids. Maximum 4 MiB of JSON.";

    private const string InlineProgramDescription =
        "Inline ladder IR JSON (LadderProgram, schemaVersion 1.0) with the 'kind' discriminator on every element. " +
        "The exact shape this layer returns can be passed back in unchanged. Maximum 4 MiB of JSON.";

    private const string InlineVariablesDescription =
        "Optional project variable table (array of VariableDefinition objects). Drives the ST declarations and the " +
        "simulator's data types.";

    private const string TargetDescription =
        "Backend target: { productLine (required), cpuType?, firmware?, projectName?, options? }.";

    private EngineeringToolApplication? _engineering;

    /// <summary>
    /// Registers the fourteen engineering tools. Only invoked when the engineering layer is enabled in governance; the
    /// application object is built from the governance services so the tools share the configured root, the frozen
    /// backend registry, the job state machine and the audit log.
    /// </summary>
    private void RegisterEngineeringTools()
    {
        var app = new EngineeringToolApplication(
            _governance.EngineeringRoot,
            _governance.LadderBackends,
            _governance.Jobs,
            _governance.Audit);
        _engineering = app;

        Register(EngineeringToolNames.Capabilities,
            "Reports the engineering layer surface honestly: the registered offline ladder backends (CODESYS, Omron Sysmac, Omron CX-Programmer, Mitsubishi GX Works3, Mitsubishi GX Works2, Siemens TIA Portal, Siemens STEP 7-Micro/WIN SMART), each backend's declared capabilities and required tools, the MCP tools that exist, the configured engineering root and the evidence ceiling (never above FormatChecked, because no vendor IDE/compiler/PLC is involved). Inovance and Keyence are out of scope for this layer.",
            true, false,
            new { type = "object", properties = new { vendorId = new { type = "string", description = "Optional vendor id (e.g. 'codesys', 'siemens-tia-portal'); omit for all seven." } }, required = Array.Empty<string>() },
            HandleEngineeringCapabilitiesAsync);

        Register(EngineeringToolNames.Validate,
            "Runs the offline static analysis of an EngineeringProject (variable table, requirement traceability, devices, state machines, scenarios) plus the requirement gate, and optionally validates a ladder program against the IR structure rules (LDR-1xx) and the project variable table (binding and type rules ENG-101..ENG-104: undeclared operand, wrong data type, write to a read-only variable). Pure analysis: nothing is generated, compiled, downloaded or executed. A project with findings is still a successful analysis (isValid=false lists every diagnostic).",
            true, false,
            new
            {
                type = "object",
                properties = new
                {
                    project = new { type = "object", description = InlineProjectDescription },
                    program = new { type = "object", description = "Optional ladder IR program to validate structurally and against the project's variable table (LDR-1xx plus ENG-101..ENG-104)." },
                    includeRequirementGate = new { type = "boolean", description = "Evaluate the requirement gate (default true)." }
                },
                required = new[] { "project" }
            },
            HandleEngineeringValidateAsync);

        Register(EngineeringToolNames.GenerateLadder,
            "Generates a ladder program from a project state machine (stateMachineId) or from a device archetype request (deviceRequest), and returns the program together with the project with the generated variables and program merged in, so the result can be fed straight back into validate / generate_st / render_ladder / simulate / run_tests. Memory only; nothing is written.",
            true, false,
            new
            {
                type = "object",
                properties = new
                {
                    project = new { type = "object", description = InlineProjectDescription },
                    stateMachineId = new { type = "string", description = "Id of a state machine declared in the project." },
                    deviceRequest = new
                    {
                        type = "object",
                        description = "Device archetype request: { deviceId (required), archetype (required), variables?, presets?, programId?, title?, sourceRequirementIds? }. Archetypes: ForwardReverseMotor, StarDeltaStarter, DualCoilValve, HeaterOverTemperature.",
                        properties = new
                        {
                            deviceId = new { type = "string" },
                            archetype = new { type = "string" },
                            variables = new { type = "object", description = "Role -> variable name (e.g. { \"StartForward\": \"SB1\" })." },
                            presets = new { type = "object", description = "Preset key -> TIME literal (e.g. { \"StarDeltaTransition\": \"T#3s\" })." },
                            programId = new { type = "string" },
                            title = new { type = "string" },
                            sourceRequirementIds = new { type = "array", items = new { type = "string" } }
                        },
                        required = new[] { "deviceId", "archetype" }
                    },
                    emitStateNumberMapping = new { type = "boolean", description = "Also write the active state number into the INT state variable (state machine generations only, default false)." }
                },
                required = new[] { "project" }
            },
            HandleEngineeringGenerateLadderAsync);

        Register(EngineeringToolNames.Templates,
            "Lists the three vendor-neutral ladder template programs (start/stop latch, delay-on timer, count-to-batch) or builds one with IEC 61131-3 identifier renames per role, returning the program plus a matching variable table and project so it can be validated, rendered, translated to ST or simulated immediately. Memory only.",
            true, false,
            new
            {
                type = "object",
                properties = new
                {
                    action = new { type = "string", @enum = new[] { "list", "build" }, description = "list = describe the templates; build = emit one program plus its variable table." },
                    templateId = new { type = "string", description = "Required for build: TPL_START_STOP_LATCH, TPL_TIMER_DELAY_ON or TPL_COUNTER_BATCH." },
                    variables = new { type = "object", description = "Optional role -> IEC identifier renames. Roles: latch = start/stop/run; timer = enable/timer/output; counter = count/counter/output/reset." },
                    presets = new { type = "object", description = "Optional { \"preset\": value } (TIME literal for the timer, integer for the counter)." }
                },
                required = new[] { "action" }
            },
            HandleEngineeringTemplatesAsync);

        Register(EngineeringToolNames.GenerateSt,
            "Translates a ladder program into vendor-neutral IEC 61131-3 Structured Text (CODESYS V3 dialect) with a hash of the text. Offline text generation: nothing is written, imported or compiled, and edge contacts need the R_TRIG/F_TRIG helpers the generator reports. When a variable table is supplied, the program must bind to it: undeclared operands, type mismatches and writes to read-only variables block the generation instead of emitting ST.",
            true, false,
            new
            {
                type = "object",
                properties = new
                {
                    program = new { type = "object", description = InlineProgramDescription },
                    variables = new { type = "array", items = new { type = "object" }, description = InlineVariablesDescription },
                    pouName = new { type = "string", description = "Name of the emitted PROGRAM POU (default 'Main'); sanitised when it is not an IEC identifier." }
                },
                required = new[] { "program" }
            },
            HandleEngineeringGenerateStAsync);

        Register(EngineeringToolNames.RenderLadder,
            "Lays a ladder program out with the real shared grid layout engine and renders it to SVG, returning the document, its SHA-256 and an explicit non-native preview marker (PLCmcp's own deterministic layout and renderer, NOT a vendor IDE rendering).",
            true, false,
            new
            {
                type = "object",
                properties = new
                {
                    program = new { type = "object", description = InlineProgramDescription },
                    layout = new
                    {
                        type = "object",
                        description = "Optional grid geometry: { cellWidth?, cellHeight?, marginX?, marginY?, elementWidth?, elementHeight?, maxColumns? }.",
                        properties = new
                        {
                            cellWidth = new { type = "number" },
                            cellHeight = new { type = "number" },
                            marginX = new { type = "number" },
                            marginY = new { type = "number" },
                            elementWidth = new { type = "number" },
                            elementHeight = new { type = "number" },
                            maxColumns = new { type = "integer", minimum = 1, maximum = 256 }
                        }
                    }
                },
                required = new[] { "program" }
            },
            HandleEngineeringRenderLadderAsync);

        Register(EngineeringToolNames.Simulate,
            "Runs a bounded number of PLC scans of a ladder program in the level-1 offline interpreter and reports the resulting variable state. Simulation is explicitly not vendor evidence: values are interpreter state, never PLC data, and no hardware behaviour is implied. When a variable table is supplied, a program that does not bind to it is rejected before the first scan.",
            true, false,
            new
            {
                type = "object",
                properties = new
                {
                    program = new { type = "object", description = InlineProgramDescription },
                    variables = new { type = "array", items = new { type = "object" }, description = InlineVariablesDescription },
                    inputs = new { type = "object", description = "Initial input values as { variable: text } (text is parsed against the declared data type)." },
                    scans = new { type = "integer", minimum = 1, maximum = EngineeringToolApplication.MaxTotalScans, description = "Number of scans to execute (default 10)." },
                    scanCycleMs = new { type = "integer", minimum = 1, maximum = 1000, description = "Simulated scan cycle in milliseconds (default 10)." },
                    watch = new { type = "array", items = new { type = "string" }, description = "Optional variables whose final values are reported separately." }
                },
                required = new[] { "program" }
            },
            HandleEngineeringSimulateAsync);

        Register(EngineeringToolNames.RunTests,
            "Replays the verification scenarios of a project against the offline simulator with every scan count clamped to the per-call budget (settleScansLimit, maxTotalScans up to 10000) and reports per-scenario and per-assertion pass/fail. Level-1 offline evidence only: a passing scenario never proves vendor compiler acceptance or hardware behaviour. Binding/type errors in the project program and an unsatisfied requirement gate block the replay before any scan runs.",
            true, false,
            new
            {
                type = "object",
                properties = new
                {
                    project = new { type = "object", description = InlineProjectDescription + " Must contain programs[] and scenarios[]." },
                    scenarioIds = new { type = "array", items = new { type = "string" }, description = "Optional subset of scenario ids; omit to run every scenario." },
                    settleScansLimit = new { type = "integer", minimum = 1, maximum = EngineeringToolApplication.MaxScenarioSettleScans, description = "Upper bound applied to each step's settleScans (default 50)." },
                    scanCycleMs = new { type = "integer", minimum = 1, maximum = 1000, description = "Simulated scan cycle in milliseconds (default 10)." },
                    maxTotalScans = new { type = "integer", minimum = 1, maximum = EngineeringToolApplication.MaxTotalScans, description = "Per-call scan budget (default 2000)." }
                },
                required = new[] { "project" }
            },
            HandleEngineeringRunTestsAsync);

        Register(EngineeringToolNames.GenerateProject,
            "Runs one vendor backend's offline generator and writes its artifacts into a FRESH run directory under the engineering root (no caller-supplied path, no overwrite). Returns the run id, the artifacts with sizes and SHA-256, the format checks and an honest evidence level capped at FormatChecked with the offline disclaimer. The requirement gate and the program's binding/type rules against the project variable table are evaluated first, so nothing is written for a blocked project.",
            false, false,
            new
            {
                type = "object",
                properties = new
                {
                    vendorId = new { type = "string", description = "Backend vendor id (see plc_engineering_capabilities)." },
                    program = new { type = "object", description = InlineProgramDescription },
                    project = new { type = "object", description = "Optional EngineeringProject supplying the variable table and traceability; derived from 'variables' + 'program' when omitted." },
                    variables = new { type = "array", items = new { type = "object" }, description = InlineVariablesDescription },
                    target = new { type = "object", description = TargetDescription }
                },
                required = new[] { "vendorId", "program", "target" }
            },
            HandleEngineeringGenerateProjectAsync);

        Register(EngineeringToolNames.Import,
            "Reads a vendor export or project file back into the IR and returns the programs, the variable table and a ready-to-use project. ONLY files that resolve inside the configured engineering root are readable: traversal, UNC/device paths and every reparse point (link/junction) between the root and the file are refused, and the size is capped, so this tool can never read an arbitrary file.",
            true, false,
            new
            {
                type = "object",
                properties = new
                {
                    vendorId = new { type = "string", description = "Backend vendor id whose importer should read the file." },
                    path = new { type = "string", description = "Path to the file; must resolve strictly inside the engineering root (relative paths are resolved against that root)." }
                },
                required = new[] { "vendorId", "path" }
            },
            HandleEngineeringImportAsync);

        Register(EngineeringToolNames.Build,
            "Generates into a fresh run directory and then asks the backend to compile. No vendor IDE or compiler is ever launched: an offline backend reports BuildStatus.Unavailable, which is surfaced as a failed operation with the generated artifacts still listed — the tool never claims a build it did not perform. The requirement gate and the binding/type rules are evaluated before anything is generated, and the attempt is recorded in the shared governance job store (plc_engineering_get_job).",
            false, false,
            new
            {
                type = "object",
                properties = new
                {
                    vendorId = new { type = "string", description = "Backend vendor id." },
                    program = new { type = "object", description = InlineProgramDescription },
                    project = new { type = "object", description = "Optional EngineeringProject supplying the variable table and traceability." },
                    variables = new { type = "array", items = new { type = "object" }, description = InlineVariablesDescription },
                    target = new { type = "object", description = TargetDescription }
                },
                required = new[] { "vendorId", "program", "target" }
            },
            HandleEngineeringBuildAsync);

        Register(EngineeringToolNames.GetArtifacts,
            "Lists the artifacts of one run with recomputed SHA-256 hashes. The run id is validated as a 32-hex identifier and its directory is re-checked for containment, so artifact retrieval can never address an arbitrary directory.",
            true, false,
            new
            {
                type = "object",
                properties = new { runId = new { type = "string", description = "Run id returned by plc_engineering_generate_project / plc_engineering_build / plc_engineering_export (32 hex characters)." } },
                required = new[] { "runId" }
            },
            HandleEngineeringGetArtifactsAsync);

        Register(EngineeringToolNames.GetJob,
            "Reads one engineering governance job (created by plc_engineering_build) through the shared append-only job state machine, so a build attempt can be followed up by its job id.",
            true, false,
            new
            {
                type = "object",
                properties = new { jobId = new { type = "string", description = "Job id returned by plc_engineering_build." } },
                required = new[] { "jobId" }
            },
            HandleEngineeringGetJobAsync);

        Register(EngineeringToolNames.Export,
            "Zips the artifacts of one run into a NEW run directory and writes a manifest holding the SHA-256 of the archive and of every member, so the export is self-verifying. Offline only: no vendor tool verified the bytes.",
            false, false,
            new
            {
                type = "object",
                properties = new { runId = new { type = "string", description = "Source run id (32 hex characters) to export." } },
                required = new[] { "runId" }
            },
            HandleEngineeringExportAsync);
    }

    private EngineeringToolApplication Engineering => _engineering
        ?? throw new InvalidOperationException(
            "Engineering tools are not enabled on this server; start it with --engineering-enable to opt in.");

    // ------------------------------------------------------------------ handlers

    private Task<object> HandleEngineeringCapabilitiesAsync(JsonElement args, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<object>(Engineering.Capabilities(TryGetString(args, "vendorId", "vendor_id")));
    }

    private Task<object> HandleEngineeringValidateAsync(JsonElement args, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var includeGate = ReadOptionalBoolean(args, "includeRequirementGate", true);
        return Task.FromResult<object>(Engineering.Validate(
            ReadObject(args, "project"),
            ReadObject(args, "program"),
            includeGate));
    }

    private Task<object> HandleEngineeringGenerateLadderAsync(JsonElement args, CancellationToken cancellationToken)
    {
        return Task.FromResult<object>(Engineering.GenerateLadder(
            ReadObject(args, "project"),
            TryGetString(args, "stateMachineId", "state_machine_id"),
            ReadObject(args, "deviceRequest", "device_request"),
            ReadOptionalBoolean(args, "emitStateNumberMapping", false),
            cancellationToken));
    }

    private Task<object> HandleEngineeringTemplatesAsync(JsonElement args, CancellationToken cancellationToken)
    {
        return Task.FromResult<object>(Engineering.Templates(
            TryGetString(args, "action"),
            TryGetString(args, "templateId", "template_id"),
            ReadOptionalStringMap(args, "variables"),
            ReadOptionalStringMap(args, "presets"),
            cancellationToken));
    }

    private Task<object> HandleEngineeringGenerateStAsync(JsonElement args, CancellationToken cancellationToken)
    {
        return Task.FromResult<object>(Engineering.GenerateSt(
            ReadObject(args, "program"),
            ReadObject(args, "variables"),
            TryGetString(args, "pouName", "pou_name"),
            cancellationToken));
    }

    private Task<object> HandleEngineeringRenderLadderAsync(JsonElement args, CancellationToken cancellationToken)
    {
        return Task.FromResult<object>(Engineering.RenderLadder(
            ReadObject(args, "program"),
            ReadObject(args, "layout"),
            cancellationToken));
    }

    private Task<object> HandleEngineeringSimulateAsync(JsonElement args, CancellationToken cancellationToken)
    {
        var scans = ReadBoundedInteger(args, "scans", 10, 1, EngineeringToolApplication.MaxTotalScans);
        var scanCycleMs = ReadBoundedInteger(args, "scanCycleMs", 10, 1, 1_000);
        return Task.FromResult<object>(Engineering.Simulate(
            ReadObject(args, "program"),
            ReadObject(args, "variables"),
            ReadOptionalStringMap(args, "inputs"),
            scans,
            scanCycleMs,
            ReadOptionalStringList(args, "watch"),
            cancellationToken));
    }

    private Task<object> HandleEngineeringRunTestsAsync(JsonElement args, CancellationToken cancellationToken)
    {
        var settleScansLimit = ReadBoundedInteger(args, "settleScansLimit", 50, 1, EngineeringToolApplication.MaxScenarioSettleScans);
        var scanCycleMs = ReadBoundedInteger(args, "scanCycleMs", 10, 1, 1_000);
        var maxTotalScans = ReadBoundedInteger(args, "maxTotalScans", 2_000, 1, EngineeringToolApplication.MaxTotalScans);
        return Task.FromResult<object>(Engineering.RunTests(
            ReadObject(args, "project"),
            ReadOptionalStringList(args, "scenarioIds"),
            settleScansLimit,
            scanCycleMs,
            maxTotalScans,
            cancellationToken));
    }

    private async Task<object> HandleEngineeringGenerateProjectAsync(JsonElement args, CancellationToken cancellationToken)
    {
        return await Engineering.GenerateProjectAsync(
            RequireString(args, "vendorId", "vendor_id"),
            ReadObject(args, "program"),
            ReadObject(args, "project"),
            ReadObject(args, "variables"),
            ReadObject(args, "target"),
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<object> HandleEngineeringImportAsync(JsonElement args, CancellationToken cancellationToken)
    {
        return await Engineering.ImportAsync(
            RequireString(args, "vendorId", "vendor_id"),
            RequireString(args, "path", "filePath", "file_path"),
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<object> HandleEngineeringBuildAsync(JsonElement args, CancellationToken cancellationToken)
    {
        return await Engineering.BuildAsync(
            RequireString(args, "vendorId", "vendor_id"),
            ReadObject(args, "program"),
            ReadObject(args, "project"),
            ReadObject(args, "variables"),
            ReadObject(args, "target"),
            cancellationToken).ConfigureAwait(false);
    }

    private Task<object> HandleEngineeringGetArtifactsAsync(JsonElement args, CancellationToken cancellationToken)
    {
        return Task.FromResult<object>(Engineering.GetArtifacts(RequireString(args, "runId", "run_id"), cancellationToken));
    }

    private async Task<object> HandleEngineeringGetJobAsync(JsonElement args, CancellationToken cancellationToken)
    {
        return await Engineering.GetJobAsync(RequireString(args, "jobId", "job_id"), cancellationToken).ConfigureAwait(false);
    }

    private async Task<object> HandleEngineeringExportAsync(JsonElement args, CancellationToken cancellationToken)
    {
        return await Engineering.ExportAsync(RequireString(args, "runId", "run_id"), cancellationToken).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ argument helpers

    /// <summary>Returns the named JSON object, or <c>default</c> (Undefined) when the property is absent or null.</summary>
    private static JsonElement ReadObject(JsonElement args, params string[] propertyNames)
    {
        if (args.ValueKind != JsonValueKind.Object)
        {
            return default;
        }

        foreach (var name in propertyNames)
        {
            if (!args.TryGetProperty(name, out var value))
            {
                continue;
            }

            if (value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            {
                return default;
            }

            return value;
        }

        return default;
    }

    private static bool ReadOptionalBoolean(JsonElement args, string name, bool defaultValue)
    {
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty(name, out var value))
        {
            return defaultValue;
        }

        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Null => defaultValue,
            _ => throw new ArgumentException($"Parameter '{name}' must be a boolean.")
        };
    }

    private static IReadOnlyDictionary<string, string>? ReadOptionalStringMap(JsonElement args, string name)
    {
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty(name, out var value) ||
            value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException($"Parameter '{name}' must be an object of string values.");
        }

        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var property in value.EnumerateObject())
        {
            if (property.Value.ValueKind != JsonValueKind.String)
            {
                throw new ArgumentException($"Property '{name}.{property.Name}' must be a string.");
            }

            map[property.Name] = property.Value.GetString() ?? string.Empty;
        }

        return map;
    }

    private static IReadOnlyList<string>? ReadOptionalStringList(JsonElement args, string name)
    {
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty(name, out var value) ||
            value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.Array)
        {
            throw new ArgumentException($"Parameter '{name}' must be an array of strings.");
        }

        var list = new List<string>();
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.GetString()))
            {
                throw new ArgumentException($"Parameter '{name}' must contain non-empty strings only.");
            }

            list.Add(item.GetString()!);
        }

        return list;
    }
}
