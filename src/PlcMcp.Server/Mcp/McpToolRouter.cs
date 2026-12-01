using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PlcMcp.Adapters;
using PlcMcp.Adapters.Protocols;
using PlcMcp.Contracts.Models;
using PlcMcp.Core.Catalog;
using PlcMcp.Runtime;
using PlcMcp.Runtime.Monitoring;
using PlcMcp.Server.Governance;
using PlcMcp.Engineering.Jobs;
using PlcMcp.Engineering.Models;
using PlcMcp.Engineering.Requirements;
using PlcMcp.Engineering.Hmi;
using PlcMcp.Engineering.Workers.AutoShop;
using PlcMcp.Engineering.Workers.Codesys;
using PlcMcp.Engineering.Workers.Omron;

namespace PlcMcp.Server.Mcp;

public sealed partial class McpToolRouter
{
    private readonly PlcRuntimeHost _host;
    private readonly PlcRuntimeService _service;
    private readonly ServerGovernanceServices _governance;
    private readonly MonitoringService _monitoring;
    private readonly IRequirementAnalysisProvider? _requirementAnalysisProvider;
    private readonly IDisposable? _ownedRequirementAnalysisProvider;
    private readonly Dictionary<string, Func<JsonElement, CancellationToken, Task<object>>> _handlers;
    private readonly List<ToolDescriptor> _descriptors;
    private readonly object _engineeringWorkflowExecutorSync = new();
    private EngineeringWorkflowJobExecutor? _engineeringWorkflowExecutor;

    public McpToolRouter(
        PlcRuntimeHost host,
        ServerGovernanceServices? governance = null,
        IRequirementAnalysisProvider? requirementAnalysisProvider = null,
        bool enableEnvironmentRequirementProvider = true)
    {
        _host = host;
        _service = host.Service;
        _monitoring = new MonitoringService(_service);
        _governance = governance ?? new ServerGovernanceServices(Path.Combine(AppContext.BaseDirectory, "data"));
        if (requirementAnalysisProvider is not null)
        {
            _requirementAnalysisProvider = requirementAnalysisProvider;
        }
        else if (enableEnvironmentRequirementProvider)
        {
            OpenAiCompatibleRequirementProviderOptions providerOptions = OpenAiCompatibleRequirementProviderOptions.FromEnvironment();
            if (providerOptions.Enabled)
            {
                var ownedProvider = new OpenAiCompatibleRequirementAnalysisProvider(providerOptions);
                _requirementAnalysisProvider = ownedProvider;
                _ownedRequirementAnalysisProvider = ownedProvider;
            }
        }
        _handlers = new(StringComparer.OrdinalIgnoreCase);
        _descriptors = new();

        RegisterTools();
        if (_governance.SmartWorker is not null)
        {
            Register("plc_smart_inspect", "Inspects a Siemens SMART V2 project offline from a protected working copy.", true, false,
                new { type = "object", properties = new { projectPath = new { type = "string" } }, required = new[] { "projectPath" } }, HandleSmartInspectAsync);
            Register("plc_smart_validate", "Validates specified SMART POU networks using a separate local MicroWIN instance; no PLC connection.", true, false,
                new { type = "object", properties = new { projectPath = new { type = "string" }, blockNames = new { type = "array", items = new { type = "string" } } }, required = new[] { "projectPath", "blockNames" } }, HandleSmartValidateAsync);
        }
        if (_governance.AutoShopBridge is not null)
        {
            Register("plc_autoshop_inspect", "Inspects the local Inovance AutoShop installation and InoVarSharedService (read-only evidence: exe/version, service process, registry port, TCP listener, ITP register handshake). Reverse-engineered interface, no vendor endorsement.", true, false,
                new { type = "object", properties = new { }, required = Array.Empty<string>() }, HandleAutoShopInspectAsync);
            Register("plc_autoshop_read_shared_variables", "Attempts controlled read-only access to AutoShop shared variables via the ITP register handshake. Variable value decoding is Unsupported: the binary push layout is not verified and no publisher may be registered. Never writes, forces, downloads, compiles, or controls run/stop.", true, false,
                new
                {
                    type = "object",
                    properties = new
                    {
                        observationSeconds = new
                        {
                            type = "number",
                            minimum = 0.5,
                            maximum = 10,
                            description = "Bounded read-only window counting pushed ITP packets (default 2s)."
                        }
                    },
                    required = Array.Empty<string>()
                }, HandleAutoShopReadSharedVariablesAsync);
            Register("plc_autoshop_status", "Aggregates read-only AutoShop status evidence: local environment detection (installation, InoVarSharedService), ITP register handshake, H5U software simulator daemon discovery (h5u_daemon process plus loopback 127.0.0.1:502/12939 probes) and an honest capability matrix (Experimental/Unsupported with reasons). Reverse-engineered interface, no vendor endorsement, version-locked to AutoShop 4.12.0.2.", true, false,
                new { type = "object", properties = new { }, required = Array.Empty<string>() }, HandleAutoShopStatusAsync);
            Register("plc_autoshop_simulator", "Manages the local AutoShop H5U software simulator daemon (h5u_daemon.exe) as a local Windows process only. action=status is read-only discovery; action=start starts the daemon when none is running (duplicate-start protection, bounded start verification, on-disk log); action=stop stops only a simulator process previously started by this server (optional integer 'pid'; PID ownership protection, no bare taskkill). Never contacts a physical PLC, writes, forces, downloads, or compiles. Reverse-engineered interface, no vendor endorsement, version-locked to AutoShop 4.12.0.2.", false, false,
                new
                {
                    type = "object",
                    properties = new
                    {
                        action = new
                        {
                            type = "string",
                            @enum = new[] { "status", "start", "stop" },
                            description = "status = read-only daemon and endpoint discovery; start = start the local simulator daemon when not already running; stop = stop a simulator process previously started by this server."
                        },
                        pid = new
                        {
                            type = "integer",
                            description = "Optional simulator PID previously started by this server; required for stop when several owned processes exist."
                        }
                    },
                    required = new[] { "action" }
                }, HandleAutoShopSimulatorAsync);
        }
        if (_governance.AutoShopInject is not null)
        {
            Register("plc_autoshop_open_project", "Opens a local AutoShop project directory (E3 method): prepares a fresh .hcp (re-unpacked from the .hcpp source when present, because AutoShop decrypts the .hcp in place), starts a self-launched, journaled AutoShop instance with the inject bridge (AutoShop.exe <path>.hcp) and polls the window state; failure dialogs are classified into the reversed error states (property/version/filelist/open-failed/file-not-found/file-open) and the instance is stopped again. Local IDE instance only: no PLC connection, no writes. Reverse-engineered interface, no vendor endorsement, version-locked to AutoShop 4.12.0.2.", false, false,
                new
                {
                    type = "object",
                    properties = new
                    {
                        projectDir = new
                        {
                            type = "string",
                            description = "Absolute local directory containing a .hcp (or a .hcpp source to re-unpack a fresh .hcp from). Must not be inside the AutoShop installation directory."
                        }
                    },
                    required = new[] { "projectDir" }
                }, HandleAutoShopOpenProjectAsync);
            Register("plc_autoshop_compile", "Compiles the currently opened AutoShop project through the inject bridge: the bridge runs the F1-verified in-process compile-all chain inside the owned AutoShop instance (root 0x1581A70 -> cmpMgr 0x1581CA0 -> entry 0x15A2EC0, project gate 0x161B620 checked first; addresses configurable via --autoshop-compile-rva). The project must have been opened by plc_autoshop_open_project first. Polls the project's Compile directory for *.compile/*.foid artifacts and decrypts each .compile with the reversed UCodeCrypt decrypter. Experimental: offline IDE behaviour, no PLC action, verified against template-based projects on this host only; a bridge that answers Unsupported (old DLL / disabled surface / project-gate refusal) is reported verbatim without faking success. Never writes, forces, or downloads to a PLC. Reverse-engineered interface, no vendor endorsement, version-locked to AutoShop 4.12.0.2.", false, false,
                new { type = "object", properties = new { }, required = Array.Empty<string>() }, HandleAutoShopCompileAsync);
            Register("plc_autoshop_generate_project", "Generates an openable AutoShop project directory offline (E3 construction): builds the project XML (or unpacks a real .hcpp source byte-faithfully), encrypts it with the reversed UCodeCrypt encrypter into <name>.hcp, writes the declared files (full disk content including the 31-byte AutoShop header) and wraps them into a .hcpp container; the result is verified by an offline round trip. Experimental: whether AutoShop accepts generated file contents is unverified; open validation is the job of plc_autoshop_open_project. Local files only, no PLC actions. Reverse-engineered interface, no vendor endorsement, version-locked to AutoShop 4.12.0.2.", false, false,
                new
                {
                    type = "object",
                    properties = new
                    {
                        projectDir = new
                        {
                            type = "string",
                            description = "Absolute local directory to create the project in (created when missing; must not be inside the AutoShop installation directory)."
                        },
                        model = new
                        {
                            type = "string",
                            description = "Target model written to GCMModal (default H3U; H5U/H3U per the catalog)."
                        },
                        projectName = new
                        {
                            type = "string",
                            description = "Project name (1..64 chars; default: the projectDir leaf name)."
                        },
                        projectDescription = new { type = "string", description = "Optional ProjectDesc text." },
                        hardwareFile = new
                        {
                            type = "string",
                            description = "Optional HardwareFile value (default <model>.dll; only H3U.dll is verified from template evidence)."
                        },
                        sourceHcpp = new
                        {
                            type = "string",
                            description = "Optional absolute path of a real .hcpp to unpack byte-faithfully (reuses its main blob and file contents; e.g. a vendor template copy)."
                        },
                        files = new
                        {
                            type = "array",
                            description = "Optional additional declared files: [{name, text?, contentBase64?}]. Defaults declare MAIN.LD, VarList.gdt and Config.sdt with placeholder content (the .LD/.gdt internal format is not reverse-engineered).",
                            items = new
                            {
                                type = "object",
                                properties = new
                                {
                                    name = new { type = "string" },
                                    text = new { type = "string" },
                                    contentBase64 = new { type = "string" }
                                },
                                required = new[] { "name" }
                            }
                        }
                    },
                    required = new[] { "projectDir" }
                }, HandleAutoShopGenerateProjectAsync);
            Register("plc_autoshop_monitor_read", "Bounded, read-only loopback monitoring with an explicit source (no automatic fallback). source=vendor (default) requires an owned open AutoShop project for an in-process vendor read and returns call receipts plus delivered count; success=false when requested values were not fully delivered. Vendor value WRITE-BACK is not closed on the current backend: session establishment remains unverified, so unfilled values are CALL-LEVEL evidence, never PLC data. source=modbus uses the existing Inovance H5U Modbus TCP adapter at the configured loopback port; no IDE session required, Bool bits / UInt16 words only, max 32 addresses, per-tag type/quality/time/error. Modbus values are not vendor-DLL delivery or evidence of program loading. Experimental reverse-engineered interface/mapping, no vendor endorsement, version-locked to AutoShop 4.12.0.2, never hardware-verified. Physical endpoints and writes are not exposed by this tool.", true, false,
                new
                {
                    type = "object",
                    properties = new
                    {
                        addresses = new
                        {
                            type = "string",
                            description = "Comma-separated addresses (e.g. 'D100,M0'). Modbus source: Bool X/Y/M/S/T/C/DI, UInt16 D/R/HR/IR; H5U experimental mapping, 1..32 unique entries."
                        },
                        source = new
                        {
                            type = "string",
                            @enum = new[] { "vendor", "modbus" },
                            @default = "vendor",
                            description = "Explicit data source; never silently substituted."
                        }
                    },
                    required = new[] { "addresses" }
                }, HandleAutoShopMonitorReadAsync);
            Register("plc_autoshop_axis_config", "Reads (and optionally edits, repackages and re-opens) the axis configuration (xml\\axis.xml member) of a .hcpp project package via the F2 offline pipeline (AxisPackageEditor): reports the axis list (structural view, RE-derived schema) and applies '<axisName>.<field>' edits (e.g. X1.ForwardLimitValue) through read -> edit -> repackage -> readback verification; with open=true the repackaged project is re-opened in the owned AutoShop instance. Writes touch PROJECT FILES only - no PLC action. Experimental: structure-level only, the axis schema is reverse-engineered and the vendor consumption of edited values is unverified (no real H5U axis sample was available); hasAxisFile=false is reported honestly (\"no axis project\"). Reverse-engineered interface, no vendor endorsement, version-locked to AutoShop 4.12.0.2.", false, false,
                new
                {
                    type = "object",
                    properties = new
                    {
                        projectDir = new
                        {
                            type = "string",
                            description = "Absolute local directory containing exactly one .hcpp project package. Must not be inside the AutoShop installation directory."
                        },
                        edits = new
                        {
                            type = "object",
                            description = "Optional edits keyed '<axisName>.<field>' with the new value, e.g. {\"X1.ForwardLimitValue\": 4321.5, \"X1.EnableLimitSet\": false}. Supported fields: Name/AxisType/OutputDev/InputDev/SlaveName (string), Mode/Row (int), EnableLimitSet/IsVirtual/IsContour (bool), ForwardLimitValue/NegativeLimitValue/RotationPeriod (double). Omit for a read-only report."
                        },
                        open = new
                        {
                            type = "boolean",
                            description = "When true (and edits were applied), the repackaged project is re-opened in the owned AutoShop instance for open-level validation."
                        }
                    },
                    required = new[] { "projectDir" }
                }, HandleAutoShopAxisConfigAsync);
            Register("plc_autoshop_write_register", "Writes one Inovance soft element through Modbus TCP FC5 (single coil: M/X/Y/S/T/C bit devices) or FC6 (single register: D/R word devices) to a CONFIGURED runtime target (targetId) and reads the same address back (FC1/FC3) for closed-loop evidence; the address is mapped through the explicit Inovance soft-element table (no guessing). PHYSICAL WRITES ARE FORBIDDEN BY DEFAULT: only simulation targets on 127.0.0.0/8 hosts (the local H5U software simulator) are writable without the explicit --autoshop-allow-physical-write switch (default OFF; enabling it is an operator decision). Every non-loopback write ALSO requires approvalBinding: an externally signed, human-attested, one-shot approval whose actionKind is 'AutoShopWriteRegister' and whose projectHash equals the locally computed target/address/value operation digest; a missing, invalid or replayed binding fails closed before any socket is opened. Mapping table is an unverified documentation default - align it with the target project before any physical use; the device set follows AutoShop 4.12.0.2 simulator semantics and simulator results never prove hardware behaviour. Reverse-engineered soft-element mapping, no vendor endorsement, version-locked to AutoShop 4.12.0.2.", false, true,
                new
                {
                    type = "object",
                    properties = new
                    {
                        targetId = new
                        {
                            type = "string",
                            description = "Configured Inovance ModbusTcp target id (e.g. 'sim-inovance' or a simulator profile target)."
                        },
                        address = new
                        {
                            type = "string",
                            description = "Inovance soft element address (e.g. 'D100' word / FC6, 'M0' coil / FC5) or a Modbus-native HR address."
                        },
                        value = new
                        {
                            type = "number",
                            description = "Coil: boolean or 0/1. Register: raw integer 0..65535."
                        },
                        approvalBinding = new
                        {
                            type = "object",
                            description = "Optional for loopback simulator writes; REQUIRED for any non-loopback write. Externally issued approval binding (ApprovalBinding) whose targetId/actionKind/projectHash/signature/human attestation are verified and consumed exactly once before socket open. The shipped CLI currently has no external verifier configured, so every non-loopback call fails closed before socket open even when this object is supplied. Do not self-mint this object.",
                            properties = new
                            {
                                approvalId = new { type = "string", description = "External approval id; consumed once to prevent replay." },
                                targetId = new { type = "string", description = "Must equal the targetId parameter." },
                                actionKind = new { type = "string", description = "Must be 'AutoShopWriteRegister'." },
                                projectHash = new { type = "string", description = "SHA256 operation digest of the normalized target/host/port/unit/address/value; bind this to the exact operation." },
                                approvedBy = new { type = "string", description = "External human approver identity (must not be self/local)." },
                                issuedAt = new { type = "string", format = "date-time", description = "Approval issue time (ISO 8601)." },
                                expiresAt = new { type = "string", format = "date-time", description = "Approval expiry time (ISO 8601)." },
                                signature = new { type = "string", description = "External public-key signature over the canonical approval payload." },
                                reason = new { type = "string", description = "Optional operator reason for the approval." },
                                metadata = new { type = "object", description = "External IdP context (e.g. source, nonce, target_serial); required by the verifier." }
                            },
                            required = new[] { "approvalId", "targetId", "actionKind", "projectHash", "approvedBy", "issuedAt", "expiresAt", "signature" }
                        }
                    },
                    required = new[] { "targetId", "address", "value" }
                }, HandleAutoShopWriteRegisterAsync);
            Register("plc_autoshop_download", "Downloads the repackaged compile product (PPCH container .hcpp) of a local project directory into the loopback H5U software simulator workspace over the reverse-engineered D1 12939 native protocol (hard-limited to 127.0.0.1: both protocol clients refuse any non-loopback endpoint before a socket is created), then triggers program load and issues the RUN control word - the G2-verified minimal closed loop. Returns per-step evidence verbatim: payload path/length/md5, login + transport acks (chunk ACK + one-way finish), the load-trigger verdict and the RUN/STOP acks. HONEST BOUNDARIES: a download is a PLC action; local simulator demo only, physical targets require the explicit --autoshop-allow-physical-download switch (default OFF) plus operator approval and remain Experimental(真机待验) - the deep loopback red line of the protocol clients still refuses physical endpoints in this version, so nothing ever leaves 127.0.0.0/8. On the simulator the program LOAD is a stub (daemon status 0x82): the downloaded file is NOT activated as the running program and this tool never claims it; the vendor in-process Download export path is proven non-transferring (Unsupported). RUN moves the simulator registers live (G2 evidence: Modbus D100 0->4660 via the factory default app). A failed transfer never sends RUN; failures surface frame-level evidence, never a fake success. Reverse-engineered interface, no vendor endorsement, version-locked to AutoShop 4.12.0.2.", false, true,
                new
                {
                    type = "object",
                    properties = new
                    {
                        projectDir = new
                        {
                            type = "string",
                            description = "Absolute local project directory containing the repackaged .hcpp download payload (compile output; the newest .hcpp is used when compile artifacts are present). Must not be inside the AutoShop installation directory."
                        },
                        host = new
                        {
                            type = "string",
                            description = "Optional download host. MUST be loopback (default 127.0.0.1); any other value is refused unless --autoshop-allow-physical-download is enabled by the operator AND the protocol clients' deep loopback red line is lifted in a future version (currently it still refuses)."
                        },
                        port = new
                        {
                            type = "integer",
                            minimum = 1,
                            maximum = 65535,
                            description = "Optional native-protocol port (default 12939, the simulator's AutoShop native port)."
                        },
                        includeStop = new
                        {
                            type = "boolean",
                            description = "Issue a STOP (0xFF000020<-0) after RUN (default false: the simulator stays running for monitoring; STOP retains register values, it is not a reset)."
                        }
                    },
                    required = new[] { "projectDir" }
                }, HandleAutoShopDownloadAsync);
            Register("plc_autoshop_run_stop", "Starts (run: control word 0xFF000020<-1) or stops (stop: 0xFF000020<-0) the loopback H5U software simulator by writing the G2-verified register-chain control word on the native protocol port (default 12939), and returns the exact wire frame as hex, the daemon ack verdict, and the Modbus D100 before/after values read from 127.0.0.1:502 as register-alive evidence (G2 evidence: RUN moved D100 0->4660, i.e. the registers go live; STOP acks and the simulator RETAINS the last values - not a reset). Local simulator demo ONLY: hard-limited to 127.0.0.1 (the protocol client refuses non-loopback endpoints before connecting); a physical CPU RUN/STOP is Unsupported (the hardware control path is not reversed) and additionally requires the explicit --autoshop-allow-physical-download switch (default OFF) plus operator approval. The RUN verdict rests on the native-protocol ack; the Modbus evidence read is annotation - a failed evidence read is reported honestly and never fakes or cancels the verdict. Reverse-engineered interface, no vendor endorsement, version-locked to AutoShop 4.12.0.2.", false, true,
                new
                {
                    type = "object",
                    properties = new
                    {
                        action = new
                        {
                            type = "string",
                            @enum = new[] { "run", "stop" },
                            description = "run = write the RUN control word (0xFF000020<-1); stop = write the STOP control word (0xFF000020<-0)."
                        },
                        host = new
                        {
                            type = "string",
                            description = "Optional control host. MUST be loopback (default 127.0.0.1); other values are refused by the deep loopback red line."
                        },
                        port = new
                        {
                            type = "integer",
                            minimum = 1,
                            maximum = 65535,
                            description = "Optional native-protocol port (default 12939)."
                        },
                        readRegisterEvidence = new
                        {
                            type = "boolean",
                            description = "Read Modbus D100 on 127.0.0.1:502 before and after the control word (default true; the loopback evidence read can be turned off)."
                        }
                    },
                    required = new[] { "action" }
                }, HandleAutoShopRunStopAsync);
        }
        if (!_service.ListTargets().Any(t => t.IsSimulation))
        {
            _descriptors.RemoveAll(t => t.Name is "plc_plan_write" or "plc_apply_write");
            _handlers.Remove("plc_plan_write");
            _handlers.Remove("plc_apply_write");
        }
    }

    private EngineeringWorkflowJobExecutor GetEngineeringWorkflowExecutor()
    {
        lock (_engineeringWorkflowExecutorSync)
        {
            return _engineeringWorkflowExecutor ??= new EngineeringWorkflowJobExecutor(
                _governance.EngineeringWorkflowJobs,
                Path.Combine(_governance.DataRoot, "engineering-job-responses"),
                (context, cancellationToken) => EngineeringWorkflowJobMcpHandlers.ExecuteOperationAsync(
                    context,
                    cancellationToken,
                    _governance.EngineeringProjects));
        }
    }

    public async ValueTask DisposeAsync()
    {
        EngineeringWorkflowJobExecutor? executor;
        lock (_engineeringWorkflowExecutorSync)
        {
            executor = _engineeringWorkflowExecutor;
            _engineeringWorkflowExecutor = null;
        }

        if (executor is not null)
            await executor.DisposeAsync().ConfigureAwait(false);
        _ownedRequirementAnalysisProvider?.Dispose();
    }

    public IReadOnlyList<ToolDescriptor> ToolDescriptors => _descriptors;

    public async Task<object> CallToolAsync(string name, JsonElement args, CancellationToken cancellationToken)
    {
        if (!_handlers.TryGetValue(name, out var handler))
        {
            string message = $"Unknown tool '{name}'.";
            return CreateToolCallResult(isError: true, new { error = message }, message);
        }

        try
        {
            var rawResult = await handler(args, cancellationToken).ConfigureAwait(false);

            if (rawResult is ApplyWriteResult { Applied: false } failedApply)
            {
                string applyErr = failedApply.Error ?? "Apply write rejected or failed.";
                return CreateToolCallResult(isError: true, failedApply, applyErr);
            }
            if (rawResult is EngineeringExecutionResult { Success: false } failedEngineering)
                return CreateToolCallResult(isError: true, failedEngineering, failedEngineering.Message);
            if (rawResult is JsonElement jsonElem && jsonElem.ValueKind == JsonValueKind.Object)
            {
                if (jsonElem.TryGetProperty("healthy", out var healthyProp) && !healthyProp.GetBoolean())
                {
                    string details = jsonElem.TryGetProperty("details", out var det) ? (det.GetString() ?? "Doctor diagnosis reported failures.") : "Doctor diagnosis reported failures.";
                    return CreateToolCallResult(isError: true, jsonElem, details);
                }
            }

            return CreateToolCallResult(isError: false, rawResult);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (EngineeringWorkflowJobStoreException ex)
        {
            return CreateToolCallResult(isError: true, new
            {
                status = "invalid",
                diagnostics = new[] { new { code = ex.Code, message = ex.Message, path = ex.Path, severity = "Error" } }
            }, ex.Message);
        }
        catch (EngineeringProjectStoreException ex)
        {
            return CreateToolCallResult(isError: true, new
            {
                status = ex.Code == "E_PROJECT_CONFLICT" ? "conflict" : "invalid",
                diagnostics = new[] { new { code = ex.Code, message = ex.Message, path = ex.Path, severity = "Error" } }
            }, ex.Message);
        }
        catch (ArgumentException ex)
        {
            return CreateToolCallResult(isError: true, new { error = ex.Message }, ex.Message);
        }
        catch (KeyNotFoundException ex)
        {
            return CreateToolCallResult(isError: true, new { error = ex.Message }, ex.Message);
        }
        catch (InvalidOperationException ex)
        {
            return CreateToolCallResult(isError: true, new { error = ex.Message }, ex.Message);
        }
        catch (Exception ex)
        {
            string message = $"Tool execution error: {ex.Message}";
            return CreateToolCallResult(isError: true, new { error = message }, message);
        }
    }

    private void RegisterTools()
    {
        RegisterInovanceReuseTools();
        Register(
            name: "plc_engineering_validate",
            description: "Validates an inline Engineering Project or Ladder IR JSON payload (maximum 65,536 characters and depth 32; unknown fields are rejected). Returns machine-readable diagnostics; vendor compilation is not run.",
            readOnly: true,
            destructive: false,
            schema: new
            {
                type = "object",
                properties = new
                {
                    schema = new { type = "string", @enum = new[] { "project", "ladder" } },
                    payload = new { type = "string", minLength = 1, maxLength = EngineeringMcpHandlers.MaxPayloadChars }
                },
                required = new[] { "schema", "payload" },
                additionalProperties = false
            },
            handler: EngineeringMcpHandlers.ValidateAsync);

        Register(
            name: "plc_engineering_render_ladder",
            description: "Renders a bounded preview-only SVG from inline Ladder IR or a controlled artifact reference. Payload is at most 65,536 characters: supply LadderProgram JSON, or {projectId,programArtifactId,networkOffset?,networkLimit?,viewportWidth?} as JSON string or object. Pages contain at most 20 networks (default 10); width is 512..8192 (default 4096). References validate the complete stored program before paging. isComplete describes geometry; textTruncated separately discloses shortened labels. persistPreview=true stores the SVG under the referenced project (or the explicit inline projectId). Vendor compilation is not run.",
            readOnly: false,
            destructive: false,
            schema: new
            {
                type = "object",
                properties = new
                {
                    schema = new { type = "string", @enum = new[] { "ladder" } },
                    payload = new
                    {
                        oneOf = new object[]
                        {
                            new { type = "string", minLength = 1, maxLength = EngineeringMcpHandlers.MaxPayloadChars },
                            new
                            {
                                type = "object",
                                properties = new
                                {
                                    projectId = new { type = "string", minLength = 1, maxLength = EngineeringProjectArtifactStore.MaxProjectIdChars },
                                    programArtifactId = new { type = "string", minLength = 1, maxLength = 128 },
                                    networkOffset = new { type = "integer", minimum = 0 },
                                    networkLimit = new { type = "integer", minimum = 1, maximum = 20 },
                                    viewportWidth = new { type = "integer", minimum = 512, maximum = 8192 }
                                },
                                required = new[] { "projectId", "programArtifactId" },
                                additionalProperties = false
                            }
                        }
                    },
                    persistPreview = new { type = "boolean" },
                    projectId = new { type = "string", minLength = 1, maxLength = EngineeringProjectArtifactStore.MaxProjectIdChars }
                },
                required = new[] { "schema", "payload" },
                additionalProperties = false
            },
            handler: (args, ct) => EngineeringMcpHandlers.PreviewLadderSvgAsync(args, ct, _governance.EngineeringProjects));

        RegisterEngineeringWorkflowTool("plc_engineering_create_project", "Validates and persists a structured offline PLC Engineering Project draft under the configured data root. Existing project ids are immutable in this slice; no vendor artifact is claimed.", false,
            (args, ct) => EngineeringWorkflowMcpHandlers.CreateProjectAsync(args, ct, _governance.EngineeringProjects));
        Register(
            "plc_engineering_capabilities",
            "Returns the implemented engineering capability matrix for an explicitly named vendor/product line/CPU/IDE/runtime tuple. This is repository evidence only; it does not inspect local installations or claim exact target validation.",
            readOnly: true,
            destructive: false,
            schema: new
            {
                type = "object",
                properties = new
                {
                    vendor = new { type = "string", minLength = 1, maxLength = 64 },
                    productLine = new { type = "string", minLength = 1, maxLength = 64 },
                    cpuModel = new { type = "string", maxLength = 128 },
                    engineeringSoftwareName = new { type = "string", maxLength = 128 },
                    engineeringSoftwareVersion = new { type = "string", maxLength = 64 },
                    runtimeVersion = new { type = "string", maxLength = 64 }
                },
                required = new[] { "vendor", "productLine" },
                additionalProperties = false
            },
            handler: EngineeringWorkflowMcpHandlers.GetEngineeringCapabilitiesAsync);
        Register(
            "plc_engineering_analyze_requirements",
            "Normalizes a structured requirement proposal by default. An explicitly selected analysisMode='llm' uses the configured OpenAI-compatible provider only when PLC_MCP_LLM_ENABLED=true.",
            readOnly: true,
            destructive: false,
            schema: new
            {
                type = "object",
                properties = new
                {
                    payload = new { type = "string", minLength = 1, maxLength = EngineeringWorkflowMcpHandlers.MaxPayloadChars }
                },
                required = new[] { "payload" },
                additionalProperties = false
            },
            handler: (args, ct) => EngineeringWorkflowMcpHandlers.AnalyzeRequirementsAsync(args, ct, _requirementAnalysisProvider),
            openWorld: true);
        Register(
            "plc_engineering_get_questions",
            "Returns clarification questions from a structured proposal by default, or uses the configured OpenAI-compatible provider when analysisMode='llm' is explicitly selected.",
            readOnly: true,
            destructive: false,
            schema: new
            {
                type = "object",
                properties = new
                {
                    payload = new { type = "string", minLength = 1, maxLength = EngineeringWorkflowMcpHandlers.MaxPayloadChars }
                },
                required = new[] { "payload" },
                additionalProperties = false
            },
            handler: (args, ct) => EngineeringWorkflowMcpHandlers.GetQuestionsAsync(args, ct, _requirementAnalysisProvider),
            openWorld: true);
        RegisterEngineeringWorkflowTool("plc_engineering_generate_io", "Generates deterministic I/O suggestions and variables; physical addresses remain unassigned unless explicitly confirmed.", false, EngineeringWorkflowMcpHandlers.GenerateIoAsync);
        RegisterEngineeringWorkflowTool("plc_engineering_generate_logic", "Generates a bounded conveyor/motor control project plan with state, interlock, alarm, and trace metadata.", false, EngineeringWorkflowMcpHandlers.PlanControlAsync);
        RegisterEngineeringGenerationTool(
            "plc_engineering_generate_ladder",
            "Generates deterministic Ladder IR from Boolean/TON specifications or an explicitly selected bounded state machine. Persistence retains the validated source and stores lowered memory in a distinct revision.",
            (args, ct) => EngineeringWorkflowMcpHandlers.GenerateLadderAsync(args, ct, _governance.EngineeringProjects));
        RegisterEngineeringGenerationTool(
            "plc_engineering_generate_st",
            "Generates deterministic bounded IEC ST with Boolean logic and TON, or lowers an explicitly selected state machine. This is auxiliary source, without vendor compilation.",
            (args, ct) => EngineeringWorkflowMcpHandlers.GenerateStructuredTextAsync(args, ct, _governance.EngineeringProjects));
        Register(
            name: "plc_engineering_run_tests",
            description: "Runs Level 0 structural validation or vendor-neutral Level 1 simulation (default). Payload accepts inline project/program/variables or {projectId,programArtifactId,scenario?}; references load the complete stored Project and Ladder IR with verified hashes and do not accept caller variable overrides. scenario is required for Level 1. Explicit persistence flags store content-addressed outputs under the referenced or explicit projectId. No vendor compiler or PLC is called.",
            readOnly: false,
            destructive: false,
            schema: new
            {
                type = "object",
                properties = new
                {
                    payload = new { type = "string", minLength = 1, maxLength = EngineeringWorkflowMcpHandlers.MaxPayloadChars },
                    level = new { type = "integer", @enum = new[] { 0, 1 }, description = "0 validates project and Ladder IR without executing scans; 1 runs the bounded simulator (default)." },
                    reportFormat = new
                    {
                        type = "string",
                        @enum = new[] { "none", "json", "markdown", "html" },
                        description = "Optional bounded simulation report format: none (default), json, markdown, or html."
                    },
                    persistReport = new { type = "boolean", description = "When true, persist the generated report under the specified existing projectId." },
                    persistResult = new { type = "boolean", description = "When true, persist the raw Level 1 SimulationResult JSON under the specified existing projectId." },
                    projectId = new { type = "string", minLength = 1, maxLength = EngineeringProjectArtifactStore.MaxProjectIdChars }
                },
                required = new[] { "payload" },
                additionalProperties = false
            },
            handler: (args, ct) => EngineeringWorkflowMcpHandlers.RunTestsAsync(args, ct, _governance.EngineeringProjects));
        RegisterEngineeringWorkflowTool("plc_engineering_compare", "Compares two inline structured engineering JSON values by canonical serialization and SHA-256.", true, EngineeringWorkflowMcpHandlers.CompareAsync);
        Register(
            "plc_engineering_get_artifacts",
            "Returns persisted project artifact hashes by projectId, or hash evidence for an inline engineering payload.",
            readOnly: true,
            destructive: false,
            schema: new
            {
                type = "object",
                oneOf = new object[]
                {
                    new
                    {
                        type = "object",
                        properties = new
                        {
                            projectId = new { type = "string", minLength = 1, maxLength = EngineeringProjectArtifactStore.MaxProjectIdChars }
                        },
                        required = new[] { "projectId" },
                        additionalProperties = false
                    },
                    new
                    {
                        type = "object",
                        properties = new
                        {
                            payload = new { type = "string", minLength = 1, maxLength = EngineeringWorkflowMcpHandlers.MaxPayloadChars }
                        },
                        required = new[] { "payload" },
                        additionalProperties = false
                    }
                },
            },
            handler: (args, ct) => EngineeringWorkflowMcpHandlers.GetArtifactsAsync(args, ct, _governance.EngineeringProjects));
        RegisterEngineeringWorkflowTool("plc_engineering_build", "Requests a vendor-native offline build. No verified vendor-native backend is configured, so this fails closed.", false, EngineeringWorkflowMcpHandlers.UnsupportedBuildAsync);
        RegisterEngineeringWorkflowTool("plc_engineering_export", "Exports packageKind=offline_review_bundle as a persisted review ZIP, or packageKind=plcopen_ld_xml with projectId/programArtifactId as offline XSD-validated PLCopen LD XML. All outputs remain non-native, uncompiled and subject to review; vendor-native packages remain unsupported.", false,
            (args, ct) => EngineeringOfflineReviewBundleMcpHandlers.ExportAsync(args, ct, _governance.EngineeringProjects, Path.Combine(_governance.DataRoot, "engineering-projects")));
        Register(
            "plc_engineering_start_job",
            "Starts a bounded asynchronous engineering workflow job. Jobs are vendor-neutral unless a separately verified vendor backend is configured.",
            readOnly: false,
            destructive: false,
            schema: new
            {
                type = "object",
                properties = new
                {
                    workflowKind = new { type = "string", @enum = new[] { "run_tests", "generate_ladder", "generate_st" } },
                    timeoutMs = new { type = "integer", minimum = 1, maximum = EngineeringWorkflowJobStore.MaximumTimeoutMs, @default = EngineeringWorkflowJobStore.DefaultTimeoutMs },
                    level = new { type = "integer", minimum = 0, maximum = 1, @default = 1 },
                    projectId = new { type = "string", minLength = 1, maxLength = EngineeringProjectArtifactStore.MaxProjectIdChars },
                    payload = new { type = "string", minLength = 1, maxLength = EngineeringWorkflowMcpHandlers.MaxPayloadChars },
                    reportFormat = new { type = "string", @enum = new[] { "none", "json", "markdown", "html" } },
                    persistReport = new { type = "boolean" },
                    persistResult = new { type = "boolean" },
                    persistArtifact = new { type = "boolean" }
                },
                required = new[] { "workflowKind", "projectId", "payload" },
                additionalProperties = false
            },
            handler: (args, ct) => EngineeringWorkflowJobMcpHandlers.StartAsync(
                args,
                ct,
                GetEngineeringWorkflowExecutor(),
                _governance.EngineeringProjects,
                _governance.Audit));
        Register(
            "plc_engineering_get_job_status",
            "Returns persisted state, progress, lifecycle events, and a hash-validated result for an engineering workflow job.",
            readOnly: true,
            destructive: false,
            schema: new
            {
                type = "object",
                properties = new { jobId = new { type = "string", minLength = 1, maxLength = 64 } },
                required = new[] { "jobId" },
                additionalProperties = false
            },
            handler: (args, ct) => EngineeringWorkflowJobMcpHandlers.GetStatusAsync(args, ct, GetEngineeringWorkflowExecutor()));
        Register(
            "plc_engineering_cancel_job",
            "Requests cooperative cancellation of a pending or running engineering workflow job.",
            readOnly: false,
            destructive: false,
            schema: new
            {
                type = "object",
                properties = new { jobId = new { type = "string", minLength = 1, maxLength = 64 } },
                required = new[] { "jobId" },
                additionalProperties = false
            },
            handler: (args, ct) => EngineeringWorkflowJobMcpHandlers.CancelAsync(
                args,
                ct,
                GetEngineeringWorkflowExecutor(),
                _governance.Audit));
        Register(
            name: "plc_engineering_get_job",
            description: "Queries an existing persisted governance job by jobId without starting a new build.",
            readOnly: true,
            destructive: false,
            schema: new { type = "object", properties = new { jobId = new { type = "string" } }, required = new[] { "jobId" }, additionalProperties = false },
            handler: HandleGetJobAsync);

        Register(
            name: "plc_list_targets",
            description: "Lists all configured PLC targets and simulation connection profiles.",
            readOnly: true,
            destructive: false,
            schema: new
            {
                type = "object",
                properties = new { },
                required = Array.Empty<string>()
            },
            handler: HandleListTargetsAsync);

        Register(
            name: "plc_get_capabilities",
            description: "Returns supported runtime and engineering capabilities for a specified PLC target or the catalog.",
            readOnly: true,
            destructive: false,
            schema: new
            {
                type = "object",
                properties = new
                {
                    targetId = new
                    {
                        type = "string",
                        description = "Target identifier (e.g. 'sim-siemens'). If omitted, returns capabilities of all targets."
                    }
                },
                required = Array.Empty<string>()
            },
            handler: HandleGetCapabilitiesAsync);

        Register(
            name: "plc_list_tags",
            description: "Lists defined PLC tags and manifest metadata for a target, with optional keyword filtering.",
            readOnly: true,
            destructive: false,
            schema: new
            {
                type = "object",
                properties = new
                {
                    targetId = new
                    {
                        type = "string",
                        description = "Target identifier (e.g. 'sim-siemens')."
                    },
                    filter = new
                    {
                        type = "string",
                        description = "Optional filter keyword to match tag names or aliases."
                    }
                },
                required = new[] { "targetId" }
            },
            handler: HandleListTagsAsync);

        Register(
            name: "plc_probe_target",
            description: "Tests reachability and handshake for a specified PLC target.",
            readOnly: true,
            destructive: false,
            schema: new
            {
                type = "object",
                properties = new
                {
                    targetId = new
                    {
                        type = "string",
                        description = "Target identifier (e.g. 'sim-siemens')."
                    }
                },
                required = new[] { "targetId" }
            },
            handler: HandleProbeTargetAsync);

        Register(
            name: "plc_read_tags",
            description: "Reads one or more tag values from a target.",
            readOnly: true,
            destructive: false,
            schema: new
            {
                type = "object",
                properties = new
                {
                    targetId = new
                    {
                        type = "string",
                        description = "Target identifier (e.g. 'sim-siemens')."
                    },
                    tags = new
                    {
                        type = "array",
                        items = new { type = "string" },
                        description = "List of tag names or aliases to read."
                    }
                },
                required = new[] { "targetId", "tags" }
            },
            handler: HandleReadTagsAsync);

        Register(
            name: "plc_plan_write",
            description: "Creates an isolated write plan with type and safety range validation, returning an approval token.",
            readOnly: true,
            destructive: false,
            schema: new
            {
                type = "object",
                properties = new
                {
                    targetId = new
                    {
                        type = "string",
                        description = "Target identifier (e.g. 'sim-siemens')."
                    },
                    changes = new
                    {
                        type = "object",
                        description = "Dictionary of tag names and proposed string values."
                    },
                    lifetimeMinutes = new
                    {
                        type = "number",
                        description = "Optional plan lifetime in minutes (max 5)."
                    }
                },
                required = new[] { "targetId", "changes" }
            },
            handler: HandlePlanWriteAsync);

        Register(
            name: "plc_apply_write",
            description: "Consumes an approved write plan, verifies state hash, and applies tag writes sequentially (no batch atomicity or automatic rollback).",
            readOnly: false,
            destructive: true,
            schema: new
            {
                type = "object",
                properties = new
                {
                    planId = new
                    {
                        type = "string",
                        description = "Plan identifier returned by plc_plan_write."
                    },
                    approvalToken = new
                    {
                        type = "string",
                        description = "Approval token returned by plc_plan_write."
                    }
                },
                required = new[] { "planId", "approvalToken" }
            },
            handler: HandleApplyWriteAsync);

        Register(
            name: "plc_browse_symbols",
            description: "Browses symbol and tag definitions from the target manifest, supporting filtering by keyword.",
            readOnly: true,
            destructive: false,
            schema: new
            {
                type = "object",
                properties = new
                {
                    targetId = new
                    {
                        type = "string",
                        description = "Target identifier (e.g. 'sim-siemens')."
                    },
                    filter = new
                    {
                        type = "string",
                        description = "Optional filter keyword matching symbol name or aliases."
                    }
                },
                required = new[] { "targetId" }
            },
            handler: HandleBrowseSymbolsAsync);

        Register(
            name: "plc_opcua_browse",
            description: "Read-only browse of a configured physical OPC UA target's address space. Returns structural node metadata only (NodeId, browse name, display name, node class, data type) - never Node Values, never Method execution, never writes. nodeId is an OPC UA NodeId (default 'i=85' = ObjectsFolder); depth is bounded to 1..4 and the node budget to 1..500 with honest truncation reporting. Invalid arguments, non-OPC-UA targets and unknown targets are rejected before any connection is opened; an untrusted server certificate fails closed (import it into the local trusted store, see plc_doctor / OPCUA_CERTIFICATE_UNTRUSTED).",
            readOnly: true,
            destructive: false,
            schema: new
            {
                type = "object",
                properties = new
                {
                    targetId = new
                    {
                        type = "string",
                        description = "Configured physical OPC UA target identifier; its RuntimeProtocols must contain OpcUa (e.g. 'plc-opcua-line-1'). Simulation targets are rejected."
                    },
                    nodeId = new
                    {
                        type = "string",
                        description = "OPC UA NodeId to start browsing from (default 'i=85' = ObjectsFolder)."
                    },
                    maxDepth = new
                    {
                        type = "integer",
                        minimum = 1,
                        maximum = 4,
                        description = "Browse depth below the start node (default 1)."
                    },
                    maxNodes = new
                    {
                        type = "integer",
                        minimum = 1,
                        maximum = 500,
                        description = "Maximum number of nodes returned (default 100); truncation is reported, never silently ignored."
                    }
                },
                required = new[] { "targetId" }
            },
            handler: HandleOpcUaBrowseAsync);

        Register("plc_doctor", "Runs read-only local vendor software and simulator detection.", true, false,
            new { type = "object", properties = new { }, required = Array.Empty<string>() }, HandleDoctorAsync);
        if (_governance.SmartWorker is not null)
            Register("plc_project_inspect", "Inspects Siemens SMART V2 offline from a protected workcopy; V3 encrypted data is reported unsupported.", true, false,
                new { type = "object", properties = new { projectPath = new { type = "string" }, vendor = new { type = "string" } }, required = new[] { "projectPath", "vendor" } }, HandleProjectInspectAsync);
        Register("plc_lint_program", "Runs bounded heuristic ST/SCL precheck; filePath requires configured engineering root.", true, false,
            new { type = "object", properties = new { source = new { type = "string" }, filePath = new { type = "string" } }, required = Array.Empty<string>() }, HandleLintProgramAsync);
        if (_governance.SmartProjectRoot is not null)
            Register("plc_compare_projects", "Compares two <=1 MiB PLCopen XML files within the configured engineering root.", true, false,
                new { type = "object", properties = new { leftPath = new { type = "string" }, rightPath = new { type = "string" } }, required = new[] { "leftPath", "rightPath" } }, HandleCompareProjectsAsync);
        Register("plc_get_capabilities_report", "Returns capability evidence and local doctor status for a target.", true, false,
            new { type = "object", properties = new { targetId = new { type = "string" } }, required = new[] { "targetId" } }, HandleCapabilityReportAsync);
        if (_governance.CodesysWorker is not null)
        {
            Register("plc_codesys_doctor", "Read-only CODESYS offline worker diagnosis (version/profile/script pin); never starts CODESYS or touches a PLC.", true, false,
                new { type = "object", properties = new { }, required = Array.Empty<string>() }, HandleCodesysDoctorAsync);
        }
        if (_governance.CodesysWorker?.IsAvailable == true)
        {
            Register("plc_codesys_inspect", "Inspects a CODESYS project from a protected working copy via the installed ScriptEngine; offline only.", true, false,
                new { type = "object", properties = new { projectPath = new { type = "string" } }, required = new[] { "projectPath" } }, HandleCodesysInspectAsync);
            Register("plc_codesys_export", "Exports a CODESYS project to PLCopen XML inside an isolated working copy; offline only.", true, false,
                new { type = "object", properties = new { projectPath = new { type = "string" } }, required = new[] { "projectPath" } }, HandleCodesysExportAsync);
            Register("plc_codesys_compile", "Runs CODESYS clean/build/rebuild on a protected working copy and returns verifiable artifacts; no download or online action.", false, false,
                new { type = "object", properties = new { projectPath = new { type = "string" }, mode = new { type = "string", @enum = new[] { "build", "clean", "rebuild" } } }, required = new[] { "projectPath" } }, HandleCodesysCompileAsync);
        }
        if (_governance.GxWorks3Probe is not null)
        {
            Register("plc_gxworks3_doctor", "Runs isolated read-only GX Works3 metadata and service probe diagnosis; never starts GXW3 or touches a PLC.", true, false,
                new { type = "object", properties = new { }, required = Array.Empty<string>() }, HandleGxWorks3DoctorAsync);
        }
        Register("plc_omron_doctor", "Reports Sysmac Studio/CX-Server files, versions, PE bitness, hashes, and static COM registration; never starts Omron software or activates COM.", true, false,
            new { type = "object", properties = new { }, required = Array.Empty<string>() }, HandleOmronDoctorAsync);
        Register("plc_keyence_doctor", "Reports KEYENCE KV STUDIO 12G files, versions, PE bitness, hashes, and static COM registration (ACComm2, KVControl, ACCommPathMgr2); never starts KV STUDIO software or activates COM.", true, false,
            new { type = "object", properties = new { }, required = Array.Empty<string>() }, HandleKeyenceDoctorAsync);
        Register("plc_keyence_generate_program", "Generates a KV STUDIO MNM program module from ST source (DEVICE header must come from the target project own export; offline red-line prechecks: declaration wrappers, container injection, FBEXEC/FBEAND instance registration, timer-number reuse, reserved names). Writes the module file under the server data root.", false, false,
            new { type = "object", properties = new {
                source = new { type = "string", description = "ST executable statements only - no VAR/PROGRAM/FUNCTION_BLOCK wrappers, no MNM container lines." },
                moduleName = new { type = "string", description = "^[A-Za-z_][A-Za-z0-9_]{0,47}$" },
                category = new { type = "string", @enum = new[] { "scan", "function_block" } },
                deviceCode = new { type = "integer", minimum = 0, maximum = 255, description = "DEVICE code from the target project export (known-good: 60 KV-X520, 59 KV-X310, 63 BOOL ladder example)." }
            }, required = new[] { "source", "moduleName", "deviceCode" } },
            HandleKeyenceGenerateProgramAsync);
        Register("plc_keyence_project_snapshot", "Read-only snapshot of a KV STUDIO project directory: .kpr container header (40-byte PROJECT family), member file inventory, XML summaries (WsTreeEnv.xml / DocumentWindowInfo.xml). Never decodes encrypted payloads.", true, false,
            new { type = "object", properties = new { projectDir = new { type = "string" } }, required = new[] { "projectDir" } },
            HandleKeyenceProjectSnapshotAsync);
        if (_governance.KeyenceDeploy is not null)
        {
            Register("plc_keyence_deploy_program", "One-step KEYENCE KV STUDIO deploy (behind --keyence-deploy): ST source -> MNM generation (offline red-line prechecks) -> gated PowerShell deployment script (scripts/kv_studio_deploy.ps1 drives KV STUDIO import, variable-table registration, Ctrl+F9 conversion and project save). Returns the five-gate report (mnm/import/variables/compile/persist) with parsed compile errors, messages and file paths; cross-checks persistence with an independent directory fingerprint. Operates only on the passed project directory (use a project copy; the KV STUDIO installation directory is refused); never contacts a PLC, never downloads, never RUN/STOP. A real deployment additionally requires allowKvs=true: dryRun=false with allowKvs=false (default) is rejected before the IDE is touched and never reports success, and a script result whose dryRun echo disagrees with the request can never pass. The script is owned separately - a missing script is reported as an environment failure, not faked.", false, false,
                new { type = "object", properties = new {
                    source = new { type = "string", description = "ST executable statements only - no VAR/PROGRAM/FUNCTION_BLOCK wrappers, no MNM container lines (same red lines as plc_keyence_generate_program)." },
                    moduleName = new { type = "string", description = "^[A-Za-z_][A-Za-z0-9_]{0,47}$" },
                    deviceCode = new { type = "integer", minimum = 0, maximum = 255, description = "DEVICE code from the target project export (known-good: 60 KV-X520, 59 KV-X310, 63 BOOL ladder example)." },
                    category = new { type = "string", @enum = new[] { "scan", "function_block" } },
                    projectDir = new { type = "string", description = "Absolute path of the KV STUDIO project directory to deploy into (a copy; must not be inside the KV STUDIO installation directory)." },
                    variables = new { type = "array", description = "Optional variable-table rows registered before compiling.", items = new { type = "object", properties = new { name = new { type = "string" }, dataType = new { type = "string" } }, required = new[] { "name", "dataType" } } },
                    kvsExe = new { type = "string", description = "Optional Kvs.exe path override (default: --keyence-kvs-exe, else the doctor's known 12G location)." },
                    kvUia = new { type = "string", description = "Optional kv-uia.exe path forwarded to the deployment script." },
                    waitCompileSeconds = new { type = "integer", minimum = 5, maximum = 600, description = "Seconds the script waits for the conversion result (default 40)." },
                    outDir = new { type = "string", description = "Absolute output directory for the generated MNM, variables TSV and kv-deploy-result.json (default %TEMP%\\kv-deploy)." },
                    dryRun = new { type = "boolean", description = "Pass -DryRun to the script: discovery without IDE mutations (default false)." },
                    allowKvs = new { type = "boolean", description = "Explicit authorization for the REAL deployment (default false). dryRun=false with allowKvs=false is rejected before the IDE is touched and never reports success; only an authorized real run forwards -AllowKvs to the script." }
                }, required = new[] { "source", "moduleName", "deviceCode", "projectDir" } },
                HandleKeyenceDeployProgramAsync);
        }
        if (_governance.OmronExchange is not null)
        {
            Register("plc_omron_exchange_inspect", "Structurally inspects IEC 61131-10/PLCopen XML or AutomationML within the bounded engineering root; no vendor compiler or import.", true, false,
                new { type = "object", properties = new { path = new { type = "string" } }, required = new[] { "path" } }, HandleOmronExchangeInspectAsync);
            Register("plc_omron_exchange_compare", "Compares two bounded Omron standard exchange files with stable structural and raw-extension hashes.", true, false,
                new { type = "object", properties = new { leftPath = new { type = "string" }, rightPath = new { type = "string" } }, required = new[] { "leftPath", "rightPath" } }, HandleOmronExchangeCompareAsync);
        }
        Register("plc_get_audit", "Verifies and reads the append-only audit hash chain.", true, false,
            new { type = "object", properties = new { verify = new { type = "boolean" } }, required = Array.Empty<string>() }, HandleGetAuditAsync);
        Register("plc_monitor_window", "Samples a finite read-only window; values are not an atomic PLC scan snapshot.", true, false,
            new { type = "object", properties = new {
                targetId = new { type = "string" }, tags = new { type = "array", items = new { type = "string" } },
                intervalMs = new { type = "integer", minimum = 50, maximum = 60000 },
                durationSeconds = new { type = "number", minimum = 0.05, maximum = 15 },
                maxSamples = new { type = "integer", minimum = 1, maximum = 20 }
            }, required = new[] { "targetId", "tags" } }, HandleMonitorWindowAsync);
        if (_governance.SmartProjectRoot is not null)
        {
            Register("plc_hmi_validate", "Validates vendor-neutral HMI bindings/alarms/recipes against a configured PLC tag manifest; no HMI device contact.", true, false,
                new { type = "object", properties = new { targetId = new { type = "string" }, manifestPath = new { type = "string" } }, required = new[] { "targetId", "manifestPath" } }, HandleHmiValidateAsync);
            Register("plc_hmi_generate", "Writes vendor-neutral JSON/CSV HMI artifacts to a new directory under the local workspaces root; no HMI publish.", false, false,
                new { type = "object", properties = new { targetId = new { type = "string" }, manifestPath = new { type = "string" } }, required = new[] { "targetId", "manifestPath" } }, HandleHmiGenerateAsync);
        }
    }

    private void RegisterEngineeringWorkflowTool(
        string name,
        string description,
        bool readOnly,
        Func<JsonElement, CancellationToken, Task<object>> handler)
    {
        Register(
            name,
            description,
            readOnly,
            destructive: !readOnly,
            schema: new
            {
                type = "object",
                properties = new
                {
                    payload = new { type = "string", minLength = 1, maxLength = EngineeringWorkflowMcpHandlers.MaxPayloadChars }
                },
                required = new[] { "payload" },
                additionalProperties = false
            },
            handler);
    }

    private void RegisterEngineeringGenerationTool(
        string name,
        string description,
        Func<JsonElement, CancellationToken, Task<object>> handler)
    {
        Register(
            name,
            description,
            readOnly: false,
            destructive: false,
            schema: new
            {
                type = "object",
                properties = new
                {
                    payload = new { type = "string", minLength = 1, maxLength = EngineeringWorkflowMcpHandlers.MaxPayloadChars },
                    persistArtifact = new { type = "boolean", description = "Explicitly persist the generated Ladder IR or Structured Text as a project artifact." }
                },
                required = new[] { "payload" },
                additionalProperties = false
            },
            handler);
    }

    private void Register(
        string name,
        string description,
        bool readOnly,
        bool destructive,
        object schema,
        Func<JsonElement, CancellationToken, Task<object>> handler,
        bool openWorld = false)
    {
        var annotations = new ToolAnnotations(
            ReadOnlyHint: readOnly,
            DestructiveHint: destructive,
            OpenWorldHint: openWorld);

        _descriptors.Add(new ToolDescriptor(name, description, readOnly, destructive, schema, annotations));
        _handlers[name] = name is "plc_engineering_create_project" or "plc_engineering_generate_ladder"
            or "plc_engineering_generate_st" or "plc_engineering_run_tests"
            or "plc_engineering_render_ladder" or "plc_engineering_export"
            ? (args, ct) => EngineeringOperationAudit.ExecuteAsync(name, args, ct, _governance.Audit, handler)
            : handler;
    }

    private Task<object> HandleListTargetsAsync(JsonElement args, CancellationToken cancellationToken)
    {
        var targets = _service.ListTargets();
        var result = new
        {
            targets = targets.Select(t => new
            {
                id = t.Id,
                vendor = t.Vendor,
                family = t.Family,
                model = t.Model,
                firmware = t.Firmware,
                endpoint = t.Endpoint,
                runtimeProtocols = t.RuntimeProtocols,
                engineeringBackend = t.EngineeringBackend,
                capabilities = t.Capabilities.Items,
                policyId = t.PolicyId,
                isSimulation = t.IsSimulation
            }).ToArray()
        };
        return Task.FromResult<object>(result);
    }

    private Task<object> HandleGetCapabilitiesAsync(JsonElement args, CancellationToken cancellationToken)
    {
        string? targetId = TryGetString(args, "targetId", "target_id");
        if (!string.IsNullOrWhiteSpace(targetId))
        {
            var target = _service.GetTarget(targetId);
            var singleResult = new
            {
                targetId = target.Id,
                vendor = target.Vendor,
                family = target.Family,
                isSimulation = target.IsSimulation,
                capabilities = target.Capabilities.Items,
                runtimeProtocols = target.RuntimeProtocols,
                engineeringBackend = target.EngineeringBackend,
                policyId = target.PolicyId
            };
            return Task.FromResult<object>(singleResult);
        }

        var allTargets = _service.ListTargets();
        var catalogResult = new
        {
            protocols = VendorCatalog.Protocols,
            targets = allTargets.Select(t => new
            {
                targetId = t.Id,
                vendor = t.Vendor,
                family = t.Family,
                capabilities = t.Capabilities.Items,
                runtimeProtocols = t.RuntimeProtocols
            }).ToArray()
        };
        return Task.FromResult<object>(catalogResult);
    }

    private Task<object> HandleListTagsAsync(JsonElement args, CancellationToken cancellationToken)
    {
        string targetId = RequireString(args, "targetId", "target_id");
        string? filter = TryGetString(args, "filter");

        var tags = _service.ListTags(targetId, filter);
        var result = new
        {
            targetId,
            count = tags.Count,
            tags
        };
        return Task.FromResult<object>(result);
    }

    private Task<object> HandleBrowseSymbolsAsync(JsonElement args, CancellationToken cancellationToken)
    {
        return HandleListTagsAsync(args, cancellationToken);
    }

    /// <summary>
    /// Read-only OPC UA address-space browse. Every argument (target transport, NodeId type,
    /// depth/node budget) is validated here before the adapter may open a session; the browse
    /// result itself carries structural metadata only - the adapter has no value or write path.
    /// </summary>
    private async Task<object> HandleOpcUaBrowseAsync(JsonElement args, CancellationToken cancellationToken)
    {
        string targetId = RequireString(args, "targetId", "target_id");
        var target = _service.GetTarget(targetId);
        if (target.IsSimulation || !target.RuntimeProtocols.Contains(TransportKind.OpcUa))
            throw new ArgumentException(
                $"Target '{targetId}' does not expose the OPC UA runtime protocol; browsing requires a configured physical OpcUa target.");

        int maxDepth = ReadBoundedInteger(args, "maxDepth", 1, 1, 4);
        int maxNodes = ReadBoundedInteger(args, "maxNodes", 100, 1, 500);
        string startNodeId = TryGetString(args, "nodeId", "node_id") ?? "i=85";
        if (string.IsNullOrWhiteSpace(startNodeId))
            throw new ArgumentException("Parameter 'nodeId' cannot be empty; omit it to browse from the default ObjectsFolder (i=85).");
        var startNode = ParseBrowseStartNode(startNodeId);

        var browse = await new OpcUaReadAdapter().BrowseAsync(target, startNode, maxDepth, maxNodes, cancellationToken)
            .ConfigureAwait(false);
        return new { targetId, startNodeId, maxDepth, maxNodes, browse };
    }

    /// <summary>
    /// The MCP tool takes the browse start as a JSON string; it is converted to the SDK NodeId
    /// here so an invalid format is rejected before the adapter can open a session.
    /// </summary>
    private static Opc.Ua.NodeId ParseBrowseStartNode(string startNodeId)
    {
        if (!Opc.Ua.NodeId.TryParse(startNodeId, out var nodeId) || Opc.Ua.NodeId.IsNull(nodeId))
            throw new ArgumentException($"Parameter 'nodeId' is not a valid OPC UA NodeId: '{startNodeId}'.");
        return nodeId;
    }

    private async Task<object> HandleSmartInspectAsync(JsonElement args, CancellationToken cancellationToken)
    {
        var worker = _governance.SmartWorker ?? throw new NotSupportedException("SMART worker unavailable.");
        var path = RequireString(args, "projectPath", "project_path");
        var job = new EngineeringJobRequest(Guid.NewGuid().ToString("N"), EngineeringJobType.InspectProject, PlcVendor.Siemens, path);
        return await worker.ExecuteAsync(job, cancellationToken);
    }

    private async Task<object> HandleSmartValidateAsync(JsonElement args, CancellationToken cancellationToken)
    {
        var worker = _governance.SmartWorker ?? throw new NotSupportedException("SMART worker unavailable.");
        var path = RequireString(args, "projectPath", "project_path");
        var blocks = RequireStringList(args, "blockNames", "block_names");
        var job = new EngineeringJobRequest(Guid.NewGuid().ToString("N"), EngineeringJobType.ValidatePou, PlcVendor.Siemens, path,
            new Dictionary<string, string> { ["blockNames"] = string.Join(",", blocks) });
        return await worker.ExecuteAsync(job, cancellationToken);
    }

    private Task<object> HandleCodesysDoctorAsync(JsonElement args, CancellationToken cancellationToken)
    {
        var worker = _governance.CodesysWorker ?? throw new NotSupportedException("CODESYS worker unavailable.");
        return Task.FromResult<object>(worker.CheckDoctor(cancellationToken));
    }

    private async Task<object> HandleCodesysInspectAsync(JsonElement args, CancellationToken cancellationToken)
    {
        var worker = _governance.CodesysWorker ?? throw new NotSupportedException("CODESYS worker unavailable.");
        var path = RequireString(args, "projectPath", "project_path");
        var job = new EngineeringJobRequest(Guid.NewGuid().ToString("N"), EngineeringJobType.InspectProject, PlcVendor.Generic, path);
        return await worker.ExecuteAsync(job, cancellationToken).ConfigureAwait(false);
    }

    private async Task<object> HandleCodesysExportAsync(JsonElement args, CancellationToken cancellationToken)
    {
        var worker = _governance.CodesysWorker ?? throw new NotSupportedException("CODESYS worker unavailable.");
        var path = RequireString(args, "projectPath", "project_path");
        var job = new EngineeringJobRequest(Guid.NewGuid().ToString("N"), EngineeringJobType.ExportPou, PlcVendor.Generic, path);
        return await worker.ExecuteAsync(job, cancellationToken).ConfigureAwait(false);
    }

    private async Task<object> HandleCodesysCompileAsync(JsonElement args, CancellationToken cancellationToken)
    {
        var worker = _governance.CodesysWorker ?? throw new NotSupportedException("CODESYS worker unavailable.");
        var path = RequireString(args, "projectPath", "project_path");
        var modeRaw = TryGetString(args, "mode") ?? "build";
        var mode = modeRaw.ToLowerInvariant();
        if (mode is not ("build" or "clean" or "rebuild"))
            throw new ArgumentException("Parameter 'mode' must be one of: build, clean, rebuild.");
        var job = new EngineeringJobRequest(Guid.NewGuid().ToString("N"), EngineeringJobType.CompileProject, PlcVendor.Generic, path,
            new Dictionary<string, string> { ["mode"] = mode });
        return await worker.ExecuteAsync(job, cancellationToken).ConfigureAwait(false);
    }

    private async Task<object> HandleGxWorks3DoctorAsync(JsonElement args, CancellationToken cancellationToken)
    {
        var probe = _governance.GxWorks3Probe ?? throw new NotSupportedException("GX Works3 probe worker unavailable.");
        return await probe.RunDoctorAsync(cancellationToken).ConfigureAwait(false);
    }

    private Task<object> HandleOmronDoctorAsync(JsonElement args, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<object>(_governance.OmronDoctor.Diagnose());
    }

    private Task<object> HandleKeyenceDoctorAsync(JsonElement args, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<object>(_governance.KeyenceDoctor.Diagnose());
    }

    private async Task<object> HandleKeyenceGenerateProgramAsync(JsonElement args, CancellationToken cancellationToken)
    {
        var source = RequireString(args, "source");
        var moduleName = RequireString(args, "moduleName");
        var category = args.TryGetProperty("category", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() ?? "scan" : "scan";
        var deviceCode = args.TryGetProperty("deviceCode", out var d) && d.ValueKind == JsonValueKind.Number ? d.GetInt32() : 0;
        var result = PlcMcp.Engineering.Workers.Keyence.KeyenceMnmGenerator.Generate(source, moduleName, deviceCode, category == "function_block");
        if (!result.Ok)
        {
            return new { ok = false, error = result.Error, warnings = result.Warnings };
        }

        var dir = Path.Combine(_governance.DataRoot, "keyence-generated");
        Directory.CreateDirectory(dir);
        var filePath = Path.Combine(dir, moduleName + ".mnm");
        await File.WriteAllBytesAsync(filePath, result.Payload, cancellationToken).ConfigureAwait(false);
        return new
        {
            ok = true,
            moduleName = moduleName,
            category = category,
            deviceCode = deviceCode,
            encoding = result.OutputEncoding,
            sourceLines = result.SourceLines,
            filePath = filePath,
            mnmBase64 = Convert.ToBase64String(result.Payload),
            warnings = result.Warnings
        };
    }

    private Task<object> HandleKeyenceProjectSnapshotAsync(JsonElement args, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var projectDir = RequireString(args, "projectDir");
        return Task.FromResult<object>(PlcMcp.Engineering.Workers.Keyence.KeyenceProjectSnapshot.Take(projectDir));
    }

    private async Task<object> HandleKeyenceDeployProgramAsync(JsonElement args, CancellationToken cancellationToken)
    {
        var deploy = _governance.KeyenceDeploy ?? throw new NotSupportedException(
            "KV deploy is not enabled; pass --keyence-deploy to opt in.");

        var source = RequireString(args, "source");
        var moduleName = RequireString(args, "moduleName");
        var projectDir = RequireString(args, "projectDir", "project_path");
        var category = TryGetString(args, "category") ?? "scan";
        if (category is not ("scan" or "function_block"))
        {
            throw new ArgumentException("Parameter 'category' must be one of: scan, function_block.");
        }

        var deviceCode = args.TryGetProperty("deviceCode", out var d) && d.ValueKind == JsonValueKind.Number
            ? d.GetInt32()
            : throw new ArgumentException("Parameter 'deviceCode' must be provided as an integer 0..255.");
        var waitCompileSeconds = ReadBoundedInteger(args, "waitCompileSeconds", 40, 5, 600);
        var dryRun = ReadOptionalBoolean(args, "dryRun", false);
        var allowKvs = ReadOptionalBoolean(args, "allowKvs", false);

        List<PlcMcp.Engineering.Workers.Keyence.KeyenceDeployVariable>? variables = null;
        if (args.TryGetProperty("variables", out var variablesElement) && variablesElement.ValueKind == JsonValueKind.Array)
        {
            variables = [];
            foreach (var item in variablesElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    throw new ArgumentException("Elements in array 'variables' must be objects with name/dataType.");
                }

                var name = RequireString(item, "name");
                var dataType = RequireString(item, "dataType");
                variables.Add(new(name, dataType));
            }

            if (variables.Count == 0)
            {
                throw new ArgumentException("Parameter 'variables' cannot be an empty array; omit it for no registration.");
            }
        }

        var options = _governance.KeyenceDeployOptions;
        var kvsExe = TryGetString(args, "kvsExe", "kvs_exe") ?? options?.KvsExe;
        var kvUia = TryGetString(args, "kvUia", "kv_uia") ?? options?.KvUia;

        // Doctor-lite: refuse early with explicit guidance when Kvs.exe is absent (dry runs skip it;
        // the orchestrator re-checks per the environment gate either way).
        if (!dryRun)
        {
            var resolvedKvs = Path.GetFullPath(kvsExe ?? PlcMcp.Engineering.Workers.Keyence.KeyenceInstallationDoctor.DefaultIdeExePath);
            if (!File.Exists(resolvedKvs))
            {
                return new
                {
                    ok = false,
                    error = $"Kvs.exe not found at '{resolvedKvs}'. Pass kvsExe or configure --keyence-kvs-exe; " +
                            "run plc_keyence_doctor for installation evidence; gates 2-5 were not attempted.",
                    doctor = new { installed = false, ideExePath = resolvedKvs }
                };
            }
        }

        var request = new PlcMcp.Engineering.Workers.Keyence.KeyenceDeployRequest
        {
            Source = source,
            ModuleName = moduleName,
            DeviceCode = deviceCode,
            Category = category,
            ProjectDir = projectDir,
            Variables = variables,
            KvsExe = kvsExe,
            KvUia = kvUia,
            WaitCompileSeconds = waitCompileSeconds,
            OutDir = TryGetString(args, "outDir", "out_dir"),
            DryRun = dryRun,
            AllowKvs = allowKvs,
            ScriptPath = options?.ScriptPath
        };

        var report = await deploy.RunAsync(request, cancellationToken).ConfigureAwait(false);
        return new
        {
            ok = report.Passed,
            passed = report.Passed,
            stages = report.Stages,
            projectDir = report.ProjectDir,
            moduleName = report.ModuleName,
            outputDir = report.OutputDir,
            mnmPath = report.MnmPath,
            compile = report.Compile,
            errors = report.Errors,
            messages = report.Messages,
            warnings = report.Warnings,
            fatalError = report.FatalError,
            exitCode = report.ExitCode,
            detail = report.Detail
        };
    }

    private Task<object> HandleOmronExchangeInspectAsync(JsonElement args, CancellationToken cancellationToken)
    {
        var service = _governance.OmronExchange ?? throw new NotSupportedException("Omron exchange root is not configured.");
        var path = RequireString(args, "path", "filePath", "file_path");
        return Task.FromResult<object>(service.Inspect(path));
    }

    private Task<object> HandleOmronExchangeCompareAsync(JsonElement args, CancellationToken cancellationToken)
    {
        var service = _governance.OmronExchange ?? throw new NotSupportedException("Omron exchange root is not configured.");
        var left = RequireString(args, "leftPath", "left_path");
        var right = RequireString(args, "rightPath", "right_path");
        return Task.FromResult<object>(service.Compare(left, right));
    }

    private Task<object> HandleDoctorAsync(JsonElement args, CancellationToken cancellationToken) =>
        Task.FromResult<object>(_governance.Doctor.RunFullDiagnosis());

    private async Task<object> HandleAutoShopInspectAsync(JsonElement args, CancellationToken cancellationToken)
    {
        var bridge = _governance.AutoShopBridge ?? throw new NotSupportedException("AutoShop bridge is not enabled; pass --autoshop-bridge to opt in.");
        return await bridge.InspectAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<object> HandleAutoShopReadSharedVariablesAsync(JsonElement args, CancellationToken cancellationToken)
    {
        var bridge = _governance.AutoShopBridge ?? throw new NotSupportedException("AutoShop bridge is not enabled; pass --autoshop-bridge to opt in.");
        double observationSeconds = ReadBoundedDouble(args, "observationSeconds", 2, 0.5, 10);
        return await bridge.ReadSharedVariablesAsync(TimeSpan.FromSeconds(observationSeconds), cancellationToken).ConfigureAwait(false);
    }

    private async Task<object> HandleAutoShopStatusAsync(JsonElement args, CancellationToken cancellationToken)
    {
        var bridge = _governance.AutoShopBridge ?? throw new NotSupportedException("AutoShop bridge is not enabled; pass --autoshop-bridge to opt in.");
        var simulator = _governance.AutoShopSimulator ?? throw new NotSupportedException("AutoShop simulator services are unavailable.");
        AutoShopInspectionReport inspection = await bridge.InspectAsync(cancellationToken).ConfigureAwait(false);
        AutoShopSimulatorStatusReport simulatorStatus = await simulator.GetStatusAsync(cancellationToken).ConfigureAwait(false);
        return BuildAutoShopStatusPayload(inspection, simulatorStatus);
    }

    private async Task<object> HandleAutoShopSimulatorAsync(JsonElement args, CancellationToken cancellationToken)
    {
        var simulator = _governance.AutoShopSimulator ?? throw new NotSupportedException("AutoShop simulator services are unavailable; pass --autoshop-bridge to opt in.");
        string action = RequireString(args, "action").ToLowerInvariant();
        switch (action)
        {
            case "status":
                return await simulator.GetStatusAsync(cancellationToken).ConfigureAwait(false);
            case "start":
                return await simulator.StartAsync(cancellationToken).ConfigureAwait(false);
            case "stop":
                int? pid = TryGetInt(args, "pid");
                return await simulator.StopAsync(pid, cancellationToken).ConfigureAwait(false);
            default:
                throw new ArgumentException("Parameter 'action' must be one of: status, start, stop.");
        }
    }

    private static object BuildAutoShopStatusPayload(AutoShopInspectionReport inspection, AutoShopSimulatorStatusReport simulator)
    {
        AutoShopEnvironmentReport environment = inspection.Environment;
        return new
        {
            environment = new
            {
                installed = inspection.EnvironmentInstalled,
                environment.ExecutablePath,
                environment.Version,
                environment.ServiceName,
                serviceProcessRunning = environment.ServiceProcessRunning,
                registryPort = environment.RegistryPort,
                registryPortLocation = environment.RegistryPortLocation,
                itpEndpoint = $"127.0.0.1:{environment.EffectivePort}",
                itpLoopbackListening = environment.LoopbackListening,
                newestServiceLog = environment.NewestLogFile,
                environment.Details
            },
            itpHandshake = inspection.Handshake,
            simulator = new
            {
                daemonPath = simulator.DaemonPath,
                daemonFilePresent = simulator.DaemonFilePresent,
                running = simulator.Running,
                runningPids = simulator.RunningPids,
                ownedPids = simulator.OwnedPids,
                modbusTcp = new { host = "127.0.0.1", port = simulator.ModbusPort, listening = simulator.ModbusPortListening },
                nativeProtocol = new { host = "127.0.0.1", port = simulator.NativePort, listening = simulator.NativePortListening },
                simulator.Summary
            },
            capabilities = BuildAutoShopCapabilityMatrix(inspection, simulator),
            summary = $"AutoShop installed: {inspection.EnvironmentInstalled}; ITP handshake answered: {inspection.Handshake?.Answered == true}; " +
                $"h5u_daemon running: {simulator.Running} ({string.Join(", ", simulator.RunningPids)}); " +
                $"loopback 127.0.0.1:{simulator.ModbusPort} (Modbus TCP) listening: {simulator.ModbusPortListening}; " +
                $"loopback 127.0.0.1:{simulator.NativePort} (AutoShop native) listening: {simulator.NativePortListening}.",
            disclaimer = inspection.Disclaimer + " " + simulator.Disclaimer
        };
    }

    private static IReadOnlyList<object> BuildAutoShopCapabilityMatrix(AutoShopInspectionReport inspection, AutoShopSimulatorStatusReport simulator)
    {
        bool handshakeAnswered = inspection.Handshake?.Answered == true;
        bool simListening = simulator.ModbusPortListening;
        var items = new List<object>
        {
            Item("environment_inspection", "Experimental",
                "Local filesystem/registry/TCP/process evidence only; no vendor endorsement."),
            Item("itp_register_handshake", handshakeAnswered ? "Experimental" : "Unsupported",
                handshakeAnswered
                    ? "Register handshake answered by the local InoVarSharedService endpoint."
                    : "ITP endpoint unreachable or handshake not answered; no verified handshake evidence."),
            Item("shared_variable_read", "Unsupported",
                "ITP variable data-push packet layout is not verified; no value decoding is implemented."),
            Item("runtime_read_modbus_tcp", simListening ? "Experimental" : "Unsupported",
                simListening
                    ? "Local simulator daemon is listening on 127.0.0.1:" + simulator.ModbusPort + "; use plc_probe_target/plc_read_tags with a configured Inovance ModbusTcp target (verified against the local simulator only, not hardware)."
                    : "No listener on loopback 127.0.0.1:" + simulator.ModbusPort + "; configure an Inovance ModbusTcp target profile and start the local simulator daemon to test."),
            Item("monitoring_window", simListening ? "Experimental" : "Unsupported",
                simListening
                    ? "plc_monitor_window has a real backend via a configured Inovance ModbusTcp target; values are not an atomic PLC scan snapshot."
                    : "Requires a configured reachable target."),
            Item("simulator_status", "Experimental",
                "Read-only local process and loopback endpoint discovery for the h5u_daemon simulator; probes are restricted to 127.0.0.1."),
            Item("simulator_start", "Experimental",
                "Starts the local h5u_daemon.exe process only (no AutoShop UI, no PLC contact); duplicate-start protection, bounded verification and on-disk log."),
            Item("simulator_stop", "Experimental",
                "Stops only simulator PIDs recorded by this server's own start (PID ownership protection; no bare taskkill of arbitrary processes)."),
            Item("compile", "Experimental",
                "plc_autoshop_compile (behind --autoshop-bridge) runs the F1-verified in-process compile-all " +
                "chain inside the owned AutoShop instance (root 0x1581A70 -> cmpMgr 0x1581CA0 -> entry 0x15A2EC0, " +
                "project gate 0x161B620 checked first) and polls/decrypts the Compile artifacts; offline IDE " +
                "behaviour, no PLC action; verified against template-based projects on this host only."),
            Item("autoshop_inject_bridge_open", "Experimental",
                "plc_autoshop_open_project (behind --autoshop-bridge) starts a self-launched, journaled AutoShop instance " +
                "and opens a locally constructed project (E3 method, verified on this host for template-based projects); " +
                "local IDE instance only, no PLC connection."),
            Item("autoshop_inject_bridge_generate", "Experimental",
                "plc_autoshop_generate_project (behind --autoshop-bridge) constructs an openable project offline " +
                "(UCodeCrypt .hcp + declared files, offline round-trip verified); whether AutoShop accepts generated file " +
                "contents is unverified."),
            Item("autoshop_inject_bridge_monitor_read", "Experimental",
                "plc_autoshop_monitor_read (behind --autoshop-bridge) performs an in-process vendor read inside the " +
                "owned AutoShop instance (CSoftAddrMap filled via tagSoftAddr ctor + CMap::SetAt, ReadElemValue " +
                "accepted rc=0, dual-slot polling: the tag+0x0C CString delivery slot and the +0x20 double mirror, " +
                "with a delivered=N discriminator). The raw-HWND misuse is explained (CWnd* vs HWND); the blocker to " +
                "delivery is the in-process session establishment, which is NOT reverse-engineered (the injected " +
                "process sends zero wire bytes), so on the current backend delivered is always 0 and reported " +
                "values are call-level evidence, never PLC data (delivered>0 would be vendor-stack delivered values, " +
                "still Experimental/loopback scope)."),
            Item("autoshop_inject_bridge_axis_config", "Experimental",
                "plc_autoshop_axis_config (behind --autoshop-bridge) reads/edits the xml\\axis.xml member of a .hcpp " +
                "package (F2 pipeline, offline round-trip verified) and can re-open the project; structure-level only, " +
                "vendor consumption of edited values is unverified (no real H5U axis sample)."),
            Item("autoshop_write_register", "Experimental",
                "plc_autoshop_write_register (behind --autoshop-bridge) writes FC5/FC6 Modbus TCP frames with readback; " +
                "by default ONLY simulation targets on 127.0.0.0/8 hosts are writable; physical targets require " +
                "--autoshop-allow-physical-write (default OFF) plus operator approval; mapping table is an unverified " +
                "documentation default."),
            Item("download", "Unsupported",
                "PHYSICAL download to hardware PLC targets remains Unsupported: the hardware download state machine " +
                "is unverified, the physical gate --autoshop-allow-physical-download defaults OFF (approval required) " +
                "and the D1 protocol clients keep a deep loopback red line that refuses non-loopback endpoints in this " +
                "version. The loopback SIMULATOR download transfer is available behind --autoshop-bridge " +
                "(see autoshop_download_transfer)."),
            Item("autoshop_download_transfer", "Experimental",
                "plc_autoshop_download (behind --autoshop-bridge) transfers the repackaged project.hcpp into the " +
                "LOOPBACK H5U simulator workspace over the D1 12939 native protocol (login + chunk ACKs; byte-exact " +
                "landing verified in the G2 experiment for this payload shape). Local simulator demo only: physical " +
                "targets require --autoshop-allow-physical-download (default OFF) plus operator approval and remain " +
                "Experimental(真机待验); the protocol clients' deep loopback red line still refuses non-loopback " +
                "endpoints in this version, so nothing ever leaves 127.0.0.0/8."),
            Item("autoshop_program_load", "Unsupported",
                "The simulator load_down_file_start is a stub: the load trigger (0xFF000010<-1) answers daemon status " +
                "0x82 and the downloaded file is NOT activated as the running program (G2 + D1 evidence). Hardware " +
                "load (non-stub + full download state machine) is unverified; no tool claims a program load."),
            Item("autoshop_run_stop", "Experimental",
                "plc_autoshop_run_stop (behind --autoshop-bridge) writes the 0xFF000020 RUN/STOP control word on the " +
                "loopback simulator register chain: RUN acked [06] and moved Modbus D100 0->4660 (registers alive, G2 " +
                "evidence via the factory default app); STOP acks and the simulator RETAINS values. Local simulator " +
                "demo only; hardware CPU RUN/STOP remains Unsupported (control path not reversed)."),
            Item("autoshop_download_via_vendor_export", "Unsupported",
                "The in-process vendor CCommunicateEth::Download export was proven a dead automation channel " +
                "(G2 harness: rc=0 accepted, ZERO file-transfer frames; DownloadPlcSoft standalone crashes) - the " +
                "bridge gate defaults closed, the export is never invoked, and the closed loop runs on the D1 " +
                "protocol layer instead."),
            Item("force", "Unsupported",
                "Forcing is forbidden; no force tool is registered (the inject-bridge force gate defaults closed; F1 " +
                "runtime-verified that the vendor Force body terminates the process in a way user SEH cannot catch)."),
            Item("plc_write", "Unsupported",
                "Writes THROUGH AutoShop are deterministically unavailable: the vendor comm-stack eth-channel write " +
                "exports are stubs (WriteElemValue/Unforce return 0xF390=62352 with no function body, F1-verified); the " +
                "inject-bridge write gate defaults closed and the exports are never invoked. Simulator writes go through " +
                "Modbus TCP 502 (plc_autoshop_write_register / plc_plan_write+plc_apply_write), not the inject bridge."),
            Item("plc_run_stop", "Unsupported",
                "The physical CPU RUN/STOP control path is not reversed and no execution entry exists for hardware " +
                "targets (the loopback SIMULATOR run/stop control word is covered by autoshop_run_stop above and " +
                "never claims hardware behaviour)."),
            Item("plugin_framework", "Unsupported",
                "Plugin framework intelligence is archived only; its layout is version-locked to AutoShop 4.12.0.2 and not implemented."),
            Item("native_comm_stack", "Unsupported",
                "Communication-stack exports are archived as evidence; only the inject bridge (behind --autoshop-bridge) " +
                "exercises the verified read/compile subset in-process.")
        };
        return items;

        static object Item(string name, string status, string reason) => new { name, status, reason };
    }

    private async Task<object> HandleAutoShopOpenProjectAsync(JsonElement args, CancellationToken cancellationToken)
    {
        var tools = _governance.AutoShopInject ?? throw new NotSupportedException("AutoShop bridge is not enabled; pass --autoshop-bridge to opt in.");
        string projectDir = RequireString(args, "projectDir", "project_dir");
        return await tools.OpenProjectAsync(projectDir, cancellationToken).ConfigureAwait(false);
    }

    private async Task<object> HandleAutoShopCompileAsync(JsonElement args, CancellationToken cancellationToken)
    {
        var tools = _governance.AutoShopInject ?? throw new NotSupportedException("AutoShop bridge is not enabled; pass --autoshop-bridge to opt in.");
        return await tools.CompileAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<object> HandleAutoShopGenerateProjectAsync(JsonElement args, CancellationToken cancellationToken)
    {
        var tools = _governance.AutoShopInject ?? throw new NotSupportedException("AutoShop bridge is not enabled; pass --autoshop-bridge to opt in.");
        string projectDir = RequireString(args, "projectDir", "project_dir");
        string? model = TryGetString(args, "model");
        string? projectName = TryGetString(args, "projectName", "project_name");
        string? description = TryGetString(args, "projectDescription", "project_description");
        string? hardwareFile = TryGetString(args, "hardwareFile", "hardware_file");
        string? sourceHcpp = TryGetString(args, "sourceHcpp", "source_hcpp");

        List<AutoShopGeneratedFileSpec>? files = null;
        if (args.ValueKind == JsonValueKind.Object && args.TryGetProperty("files", out JsonElement filesElement) &&
            filesElement.ValueKind == JsonValueKind.Array)
        {
            files = new List<AutoShopGeneratedFileSpec>();
            foreach (JsonElement item in filesElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("name", out JsonElement nameElement) ||
                    nameElement.ValueKind != JsonValueKind.String)
                {
                    throw new ArgumentException("Each entry in 'files' must be an object with a string 'name'.");
                }
                string name = nameElement.GetString() ?? string.Empty;
                byte[] content;
                if (item.TryGetProperty("contentBase64", out JsonElement base64Element) &&
                    base64Element.ValueKind == JsonValueKind.String)
                {
                    try
                    {
                        content = Convert.FromBase64String(base64Element.GetString() ?? string.Empty);
                    }
                    catch (FormatException ex)
                    {
                        throw new ArgumentException($"File '{name}' has invalid base64 content: {ex.Message}");
                    }
                }
                else
                {
                    content = Encoding.UTF8.GetBytes(item.TryGetProperty("text", out JsonElement textElement) &&
                        textElement.ValueKind == JsonValueKind.String ? textElement.GetString() ?? string.Empty : string.Empty);
                }
                files.Add(new AutoShopGeneratedFileSpec(name, content));
            }
        }

        return await tools.GenerateProjectAsync(projectDir, model, projectName, description,
            hardwareFile, sourceHcpp, files, cancellationToken).ConfigureAwait(false);
    }

    private async Task<object> HandleAutoShopMonitorReadAsync(JsonElement args, CancellationToken cancellationToken)
    {
        var tools = _governance.AutoShopInject ?? throw new NotSupportedException("AutoShop bridge is not enabled; pass --autoshop-bridge to opt in.");
        string addresses = RequireString(args, "addresses");
        string source = TryGetString(args, "source") ?? "vendor";
        return await tools.MonitorReadAsync(addresses, source, cancellationToken).ConfigureAwait(false);
    }

    private async Task<object> HandleAutoShopAxisConfigAsync(JsonElement args, CancellationToken cancellationToken)
    {
        var tools = _governance.AutoShopInject ?? throw new NotSupportedException("AutoShop bridge is not enabled; pass --autoshop-bridge to opt in.");
        string projectDir = RequireString(args, "projectDir", "project_dir");
        bool open = false;
        if (args.ValueKind == JsonValueKind.Object && args.TryGetProperty("open", out JsonElement openElement) &&
            openElement.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            open = openElement.GetBoolean();
        }

        IReadOnlyDictionary<string, object?>? edits = null;
        if (args.ValueKind == JsonValueKind.Object && args.TryGetProperty("edits", out JsonElement editsElement) &&
            editsElement.ValueKind == JsonValueKind.Object)
        {
            edits = RequireDictionary(args, "edits");
        }

        return await tools.AxisConfigAsync(projectDir, edits, open, cancellationToken).ConfigureAwait(false);
    }

    private async Task<object> HandleAutoShopDownloadAsync(JsonElement args, CancellationToken cancellationToken)
    {
        var tools = _governance.AutoShopInject ?? throw new NotSupportedException("AutoShop bridge is not enabled; pass --autoshop-bridge to opt in.");
        string projectDir = RequireString(args, "projectDir", "project_dir");
        string? host = TryGetString(args, "host");
        int? port = TryGetBoundedPort(args);
        bool includeStop = false;
        if (args.ValueKind == JsonValueKind.Object && args.TryGetProperty("includeStop", out JsonElement stopElement) &&
            stopElement.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            includeStop = stopElement.GetBoolean();
        }
        return await tools.DownloadAsync(projectDir, host, port, includeStop, _governance.AllowPhysicalDownload, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<object> HandleAutoShopRunStopAsync(JsonElement args, CancellationToken cancellationToken)
    {
        var tools = _governance.AutoShopInject ?? throw new NotSupportedException("AutoShop bridge is not enabled; pass --autoshop-bridge to opt in.");
        string action = RequireString(args, "action");
        string? host = TryGetString(args, "host");
        int? port = TryGetBoundedPort(args);
        bool readEvidence = true;
        if (args.ValueKind == JsonValueKind.Object && args.TryGetProperty("readRegisterEvidence", out JsonElement evidenceElement) &&
            evidenceElement.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            readEvidence = evidenceElement.GetBoolean();
        }
        return await tools.RunStopAsync(action, host, port, readEvidence, _governance.AllowPhysicalDownload, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<object> HandleAutoShopWriteRegisterAsync(JsonElement args, CancellationToken cancellationToken)
    {
        var service = _governance.AutoShopWriteRegister ?? throw new NotSupportedException("AutoShop bridge is not enabled; pass --autoshop-bridge to opt in.");
        string targetId = RequireString(args, "targetId", "target_id");
        string address = RequireString(args, "address");
        object? value = null;
        if (args.ValueKind == JsonValueKind.Object && args.TryGetProperty("value", out JsonElement valueElement) &&
            valueElement.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
        {
            value = valueElement;
        }
        ApprovalBinding? approval = TryGetApprovalBinding(args);
        TargetProfile target = _service.GetTarget(targetId);
        return await service.WriteAsync(target, address, value,
                allowPhysicalWrite: _governance.AllowPhysicalWrite,
                approval: approval,
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Optional external approval binding. Null/absent stays null (loopback-only); any malformed
    /// JSON shape fails closed as an invalid-params error, never silently ignored.
    /// </summary>
    private static ApprovalBinding? TryGetApprovalBinding(JsonElement args)
    {
        if (args.ValueKind != JsonValueKind.Object ||
            !args.TryGetProperty("approvalBinding", out JsonElement element) ||
            element.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return null;
        }
        if (element.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException("Parameter 'approvalBinding' must be a JSON object.");
        }
        try
        {
            return JsonSerializer.Deserialize<ApprovalBinding>(element.GetRawText(),
                new JsonSerializerOptions(JsonRpc.SerializerOptions) { PropertyNameCaseInsensitive = true });
        }
        catch (JsonException ex)
        {
            throw new ArgumentException($"Parameter 'approvalBinding' is malformed (fail-closed): {ex.Message}");
        }
    }

    /// <summary>Bounded optional port parameter: absent/null -> null (caller default), otherwise 1..65535.</summary>
    private static int? TryGetBoundedPort(JsonElement args)
    {
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty("port", out JsonElement value) ||
            value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out int parsed) || parsed < 1 || parsed > 65535)
        {
            throw new ArgumentException("Parameter 'port' must be an integer from 1 to 65535.");
        }
        return parsed;
    }

    private static int? TryGetInt(JsonElement args, string name)
    {
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty(name, out var value)) return null;
        if (value.ValueKind == JsonValueKind.Null) return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var parsed) && parsed > 0) return parsed;
        throw new ArgumentException($"Parameter '{name}' must be a positive integer.");
    }

    private Task<object> HandleCapabilityReportAsync(JsonElement args, CancellationToken cancellationToken)
    {
        var target = _service.GetTarget(RequireString(args, "targetId", "target_id"));
        return GetReportAsync(target, cancellationToken);

        async Task<object> GetReportAsync(TargetProfile profile, CancellationToken token) =>
            await _governance.GetCapabilityReportAsync(profile, token).ConfigureAwait(false);
    }

    private async Task<object> HandleProjectInspectAsync(JsonElement args, CancellationToken cancellationToken)
    {
        var path = RequireString(args, "projectPath", "project_path");
        var vendorText = RequireString(args, "vendor");
        if (!Enum.TryParse<PlcVendor>(vendorText, true, out var vendor)) throw new ArgumentException("Unknown vendor.");
        if (vendor != PlcVendor.Siemens || _governance.SmartWorker is null)
            throw new NotSupportedException("No verified engineering worker is configured for this vendor. Set --smart-project-root to enable SMART offline inspect.");
        var job = new EngineeringJobRequest(Guid.NewGuid().ToString("N"), EngineeringJobType.InspectProject, vendor, path);
        return await _governance.SmartWorker.ExecuteAsync(job, cancellationToken).ConfigureAwait(false);
    }

    private string ReadAllowedEngineeringFile(string requestedPath)
    {
        var root = _governance.SmartProjectRoot ?? throw new NotSupportedException(
            "File operations require --smart-project-root; pass bounded inline source for the standalone linter.");
        var safe = PlcMcp.Engineering.Workspace.ProjectWorkspaceManager.SanitizePath(requestedPath, root);
        var file = new FileInfo(safe);
        if (!file.Exists || file.Length > 1_048_576)
            throw new ArgumentException("Engineering input file must exist and be <=1 MiB under the configured root.");
        return safe;
    }

    private Task<object> HandleLintProgramAsync(JsonElement args, CancellationToken cancellationToken)
    {
        var source = TryGetString(args, "source");
        if (source is null)
            source = File.ReadAllText(ReadAllowedEngineeringFile(RequireString(args, "filePath", "file_path")));
        if (source.Length > 1_048_576)
            throw new ArgumentException("Inline ST source is too large (maximum 1 MiB characters).");
        return Task.FromResult<object>(_governance.StAnalyzer.Analyze(source));
    }

    private Task<object> HandleCompareProjectsAsync(JsonElement args, CancellationToken cancellationToken)
    {
        var left = _governance.Plcopen.ParseFile(ReadAllowedEngineeringFile(RequireString(args, "leftPath", "left_path")));
        var right = _governance.Plcopen.ParseFile(ReadAllowedEngineeringFile(RequireString(args, "rightPath", "right_path")));
        return Task.FromResult<object>(_governance.Plcopen.Compare(left, right));
    }

    private async Task<object> HandleGetJobAsync(JsonElement args, CancellationToken cancellationToken)
    {
        var job = await _governance.Jobs.GetJobAsync(RequireString(args, "jobId", "job_id"), cancellationToken);
        return job ?? throw new KeyNotFoundException("Job not found.");
    }

    private async Task<object> HandleGetAuditAsync(JsonElement args, CancellationToken cancellationToken)
    {
        var result = await _governance.Audit.VerifyChainAsync(cancellationToken);
        if (!result.IsValid) return new { verification = result, records = Array.Empty<AuditRecord>() };
        return new { verification = result, records = await _governance.Audit.ReadAllAsync(cancellationToken) };
    }

    private HmiManifest LoadHmiManifest(JsonElement args, out TargetProfile target)
    {
        target = _service.GetTarget(RequireString(args, "targetId", "target_id"));
        var path = RequireString(args, "manifestPath", "manifest_path");
        if (_governance.SmartProjectRoot is null)
            throw new NotSupportedException("HMI source root is not configured; supply --smart-project-root as a local engineering workspace root.");
        var safe = PlcMcp.Engineering.Workspace.ProjectWorkspaceManager.SanitizePath(path, _governance.SmartProjectRoot);
        if (!File.Exists(safe) || new FileInfo(safe).Length > 1_048_576)
            throw new ArgumentException("HMI manifest must exist and be <=1 MiB under the configured engineering root.");
        var json = File.ReadAllText(safe);
        var manifest = JsonSerializer.Deserialize<HmiManifest>(json, new JsonSerializerOptions(JsonRpc.SerializerOptions) { PropertyNameCaseInsensitive = true })
            ?? throw new ArgumentException("HMI manifest cannot be null.");
        if (manifest.TargetVendor != target.Vendor)
            throw new ArgumentException("HMI manifest vendor must match the selected PLC target vendor.");
        return manifest;
    }

    private Task<object> HandleHmiValidateAsync(JsonElement args, CancellationToken cancellationToken)
    {
        var manifest = LoadHmiManifest(args, out var target);
        return Task.FromResult<object>(new HmiValidator().Validate(manifest, _service.ListTags(target.Id), requirePlcDefinitions: true));
    }

    private Task<object> HandleHmiGenerateAsync(JsonElement args, CancellationToken cancellationToken)
    {
        var manifest = LoadHmiManifest(args, out var target);
        var root = Path.Combine(_governance.DataRoot, "workspaces", "hmi");
        Directory.CreateDirectory(root);
        var output = Path.Combine(root, Guid.NewGuid().ToString("N"));
        return Task.FromResult<object>(new HmiArtifactGenerator(defaultAllowedRoot: root).Generate(
            manifest, output, _service.ListTags(target.Id), requirePlcDefinitions: true));
    }

    private async Task<object> HandleMonitorWindowAsync(JsonElement args, CancellationToken cancellationToken)
    {
        var targetId = RequireString(args, "targetId", "target_id");
        var tags = RequireStringList(args, "tags");
        var target = _service.GetTarget(targetId);
        var maxSamples = ReadBoundedInteger(args, "maxSamples", 3, 1, 20);
        var intervalMs = ReadBoundedInteger(args, "intervalMs", 500, 50, 60000);
        var durationSeconds = ReadBoundedDouble(args, "durationSeconds", 5, 0.05, 15);
        if (!target.IsSimulation && intervalMs < 200)
            throw new ArgumentException("Physical targets require at least 200 ms between monitoring samples.");
        var request = new MonitoringRequest
        {
            TargetId = target.Id, Tags = tags,
            Interval = TimeSpan.FromMilliseconds(intervalMs),
            Duration = TimeSpan.FromSeconds(durationSeconds),
            MaxSamples = maxSamples
        };
        return await _monitoring.SampleWindowAsync(request, cancellationToken).ConfigureAwait(false);
    }

    private static int ReadBoundedInteger(JsonElement args, string name, int defaultValue, int min, int max)
    {
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty(name, out var value)) return defaultValue;
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var parsed) || parsed < min || parsed > max)
            throw new ArgumentException($"Parameter '{name}' must be an integer from {min} to {max}.");
        return parsed;
    }

    private static bool ReadOptionalBoolean(JsonElement args, string name, bool defaultValue)
    {
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty(name, out var value) ||
            value.ValueKind == JsonValueKind.Null)
            return defaultValue;

        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw new ArgumentException($"Parameter '{name}' must be a boolean.")
        };
    }

    private static double ReadBoundedDouble(JsonElement args, string name, double defaultValue, double min, double max)
    {
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty(name, out var value)) return defaultValue;
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out var parsed) || !double.IsFinite(parsed) || parsed < min || parsed > max)
            throw new ArgumentException($"Parameter '{name}' must be a number from {min} to {max}.");
        return parsed;
    }

    private async Task<object> HandleProbeTargetAsync(JsonElement args, CancellationToken cancellationToken)
    {
        string targetId = RequireString(args, "targetId", "target_id");
        var probe = await _service.ProbeAsync(targetId, cancellationToken).ConfigureAwait(false);
        return probe;
    }

    private async Task<object> HandleReadTagsAsync(JsonElement args, CancellationToken cancellationToken)
    {
        string targetId = RequireString(args, "targetId", "target_id");
        var names = RequireStringList(args, "tags", "names");

        var values = await _service.ReadAsync(targetId, names, cancellationToken).ConfigureAwait(false);
        return new
        {
            targetId,
            values
        };
    }

    private async Task<object> HandlePlanWriteAsync(JsonElement args, CancellationToken cancellationToken)
    {
        string targetId = RequireString(args, "targetId", "target_id");
        var changes = RequireDictionary(args, "changes");
        double? lifetimeMinutes = TryGetDouble(args, "lifetimeMinutes", "lifetime");

        TimeSpan? lifetime = lifetimeMinutes.HasValue ? TimeSpan.FromMinutes(lifetimeMinutes.Value) : null;
        if (lifetime.HasValue && (lifetime.Value <= TimeSpan.Zero || lifetime.Value > TimeSpan.FromMinutes(5)))
        {
            throw new ArgumentException("Parameter 'lifetimeMinutes' must be a positive number up to 5 minutes.");
        }

        var plan = await _service.PlanWriteAsync(targetId, changes, lifetime, cancellationToken).ConfigureAwait(false);
        return plan;
    }

    private async Task<object> HandleApplyWriteAsync(JsonElement args, CancellationToken cancellationToken)
    {
        string planId = RequireString(args, "planId", "plan_id");
        string approvalToken = RequireString(args, "approvalToken", "approval_token");

        var result = await _service.ApplyWriteAsync(planId, approvalToken, cancellationToken).ConfigureAwait(false);
        return result;
    }

    private static object CreateToolCallResult(bool isError, object structuredResult, string? errorText = null)
    {
        string jsonText = JsonSerializer.Serialize(structuredResult, JsonRpc.SerializerOptions);
        JsonObject? node = null;
        try
        {
            node = JsonNode.Parse(jsonText) as JsonObject;
        }
        catch
        {
            node = new JsonObject();
        }
        node ??= new JsonObject();

        string textToEmit = isError && !string.IsNullOrWhiteSpace(errorText)
            ? $"Error: {errorText}"
            : jsonText;

        var contentArray = new JsonArray
        {
            new JsonObject
            {
                ["type"] = "text",
                ["text"] = textToEmit
            }
        };

        node["content"] = contentArray;
        node["isError"] = isError;

        if (isError && !node.ContainsKey("error") && !string.IsNullOrWhiteSpace(errorText))
        {
            node["error"] = errorText;
        }

        return node;
    }

    private static string? TryGetString(JsonElement args, params string[] propertyNames)
    {
        if (args.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (var name in propertyNames)
        {
            if (args.TryGetProperty(name, out var prop))
            {
                if (prop.ValueKind == JsonValueKind.String)
                {
                    return prop.GetString();
                }
                if (prop.ValueKind == JsonValueKind.Null)
                {
                    return null;
                }
                throw new ArgumentException($"Parameter '{name}' must be a string.");
            }
        }

        return null;
    }

    private static string RequireString(JsonElement args, params string[] propertyNames)
    {
        if (args.ValueKind != JsonValueKind.Object)
        {
            string primary = propertyNames.FirstOrDefault() ?? "parameter";
            throw new ArgumentException($"Parameter '{primary}' must be provided in an arguments object.");
        }

        var val = TryGetString(args, propertyNames);
        if (string.IsNullOrWhiteSpace(val))
        {
            string primaryName = propertyNames.FirstOrDefault() ?? "parameter";
            throw new ArgumentException($"Parameter '{primaryName}' is required and cannot be empty.");
        }
        return val;
    }

    private static IReadOnlyList<string> RequireStringList(JsonElement args, params string[] propertyNames)
    {
        if (args.ValueKind != JsonValueKind.Object)
        {
            string primaryName = propertyNames.FirstOrDefault() ?? "parameter";
            throw new ArgumentException($"Parameter '{primaryName}' must be provided in an arguments object.");
        }

        foreach (var name in propertyNames)
        {
            if (args.TryGetProperty(name, out var prop))
            {
                if (prop.ValueKind == JsonValueKind.Array)
                {
                    var list = new List<string>();
                    foreach (var item in prop.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.String)
                        {
                            var s = item.GetString();
                            if (!string.IsNullOrWhiteSpace(s))
                            {
                                list.Add(s);
                            }
                            else
                            {
                                throw new ArgumentException($"Elements in array '{name}' cannot be empty strings.");
                            }
                        }
                        else
                        {
                            throw new ArgumentException($"Elements in array '{name}' must be strings.");
                        }
                    }

                    if (list.Count == 0)
                    {
                        throw new ArgumentException($"Parameter '{name}' cannot be an empty array.");
                    }

                    return list;
                }

                if (prop.ValueKind == JsonValueKind.String)
                {
                    var s = prop.GetString();
                    if (!string.IsNullOrWhiteSpace(s))
                    {
                        return new[] { s };
                    }
                    throw new ArgumentException($"Parameter '{name}' cannot be an empty string.");
                }

                throw new ArgumentException($"Parameter '{name}' must be an array of strings.");
            }
        }

        string primary = propertyNames.FirstOrDefault() ?? "parameter";
        throw new ArgumentException($"Parameter '{primary}' must be provided in an arguments object.");
    }

    private static double? TryGetDouble(JsonElement args, params string[] propertyNames)
    {
        if (args.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (var name in propertyNames)
        {
            if (args.TryGetProperty(name, out var prop))
            {
                if (prop.ValueKind == JsonValueKind.Number && prop.TryGetDouble(out var num))
                {
                    return num;
                }
                if (prop.ValueKind == JsonValueKind.Null)
                {
                    return null;
                }
                throw new ArgumentException($"Parameter '{name}' must be a number.");
            }
        }

        return null;
    }

    private static IReadOnlyDictionary<string, object?> RequireDictionary(JsonElement args, params string[] propertyNames)
    {
        if (args.ValueKind != JsonValueKind.Object)
        {
            string primary = propertyNames.FirstOrDefault() ?? "parameter";
            throw new ArgumentException($"Parameter '{primary}' must be provided in an arguments object.");
        }

        foreach (var name in propertyNames)
        {
            if (args.TryGetProperty(name, out var prop))
            {
                if (prop.ValueKind != JsonValueKind.Object)
                {
                    throw new ArgumentException($"Parameter '{name}' must be an object.");
                }

                var dict = new Dictionary<string, object?>();
                foreach (var propItem in prop.EnumerateObject())
                {
                    if (propItem.Value.ValueKind == JsonValueKind.String)
                    {
                        dict[propItem.Name] = propItem.Value.GetString()!;
                    }
                    else if (propItem.Value.ValueKind == JsonValueKind.Number)
                    {
                        dict[propItem.Name] = propItem.Value.GetRawText();
                    }
                    else if (propItem.Value.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    {
                        dict[propItem.Name] = propItem.Value.GetBoolean().ToString().ToLowerInvariant();
                    }
                    else
                    {
                        throw new ArgumentException($"Property '{propItem.Name}' in '{name}' must be a scalar string, number, or boolean.");
                    }
                }

                if (dict.Count == 0)
                {
                    throw new ArgumentException($"Parameter '{name}' cannot be an empty dictionary.");
                }

                return dict;
            }
        }

        string primaryName = propertyNames.FirstOrDefault() ?? "parameter";
        throw new ArgumentException($"Parameter '{primaryName}' must be provided in an arguments object.");
    }
}
