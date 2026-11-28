# AI Engineering Baseline

Snapshot date: 2026-11-28

This baseline describes the checked-out repository and the Phase 1 domain/ladder additions in the shared worktree. It does not imply that a vendor-native ladder project or compiler pipeline has been verified.

## Existing solution

`PlcMcp.slnx` targets .NET 8 for the main application and contains these projects:

| Project | Current responsibility | Relevant entry points |
| --- | --- | --- |
| `PlcMcp.Contracts` | Shared PLC, MCP, governance, job, and monitoring contracts | `Models/PlcModels.cs`, `GovernanceModels.cs`, `Models/McpModels.cs` |
| `PlcMcp.Core` | Vendor catalog and shared capability metadata | `Catalog/VendorCatalog.cs` |
| `PlcMcp.Adapters` | Protocol adapters and default/configured composition | `Protocols/*Adapter.cs`, `DefaultPlcComposition.cs`, `ConfiguredPlcComposition.cs` |
| `PlcMcp.Runtime` | Runtime operations, policy, monitoring, leases, durable jobs and audit | `PlcRuntimeService.cs`, `Policy/SafetyPolicy.cs`, `Governance/*` |
| `PlcMcp.Engineering` | Offline engineering analysis, project workspace, PLCopen parsing, HMI artifacts, and vendor-specific workers | `Analyzers`, `Plcopen`, `Workspace`, `Workers`, `Hmi`, `Jobs`, `Models` |
| `PlcMcp.Server` | MCP JSON-RPC server, tool router, configuration and governance composition | `Mcp/McpServer.cs`, `Mcp/McpToolRouter.cs`, `Governance/ServerGovernanceServices.cs`, `Program.cs` |
| `PlcMcp.GxWorks3.Worker` | Separate .NET Framework 4.8 worker process for isolated GX Works3 inspection | `Program.cs`, `JsonRpcDispatcher.cs` |

## Reusable engineering capabilities

- `ProjectWorkspaceManager` creates isolated copies and enforces rooted path checks. `ExternalEngineeringWorker` adds executable allowlisting, timeout/cancellation, output limits, identity checks, artifact hash checks, and refuses dangerous online operations. Its self-reported result remains Experimental.
- `EngineeringJobRequest`, `EngineeringExecutionResult`, and `IEngineeringWorker` provide a vendor worker contract. Existing implementations include Siemens SMART, CODESYS, GX Works3 probing, Inovance AutoShop bridge, KEYENCE generation/deployment support, and Omron project exchange. Their capabilities are not interchangeable and remain subject to their specific evidence/status.
- `FileJobStateMachine` persists job state, validates locally generated IDs, handles bounded state transitions, and quarantines interrupted jobs after restart. `FileAuditLog` provides hash-chained audit records.
- `PlcopenXmlParser` structurally parses and compares PLCopen XML; it is not a vendor compiler. `StPrecheckAnalyzer` is a bounded heuristic precheck, not a complete IEC compiler.
- `McpToolRouter` owns tool schemas, annotations, handlers, and conditional registration. `ServerGovernanceServices` composes workspace, audit, jobs, and opt-in vendor services. Tool handlers should delegate to these services instead of adding a second business-logic layer.
- Existing tests are split between `PlcMcp.Engineering.Tests` (engineering, workers, workspace and parsers) and `PlcMcp.Tests` (runtime, MCP, safety, governance, protocol and end-to-end contracts).

## Current gaps for AI engineering

- Before this task, the repository had no shared engineering project model, typed Ladder IR, or deterministic ladder preview renderer. The current worktree adds these as `Domain/EngineeringDomainModels.cs`, `Ladder/LadderIr.cs`, and `Ladder/Rendering/LadderSvgRenderer.cs`, with focused tests and specifications. Review and integration are still required.
- There is no verified general natural-language requirement analyzer that produces traceable I/O, state-machine, interlock, alarm, and test models. Existing vendor tools must not be treated as that capability.
- There is no general deterministic Ladder IR-to-vendor-native project generator. Existing vendor workers remain vendor/version-specific and must not be changed to accept generic IR without a separately verified backend contract.
- There is no general compiler job orchestration, bounded repair loop, or deterministic scenario simulator for generated engineering projects. Existing runtime jobs and vendor workers solve narrower tasks.
- MCP tool calls are currently routed directly by `McpToolRouter`; adding engineering workflows needs explicit service boundaries, durable job state, audit evidence, path restrictions, cancellation and truthful Experimental/Unsupported reporting.

## Build and test baseline

- `dotnet build PlcMcp.slnx -c Release`: passed in this environment after resolving an in-progress domain namespace reference; 0 errors and existing analyzer/nullability warnings remain.
- The machine has no .NET 8 runtime installed, so executing `dotnet test` with the repository's `net8.0` test assemblies may fail before tests start. Record that as an environment limitation; a build of a test assembly is not a test pass.
- Vendor IDE integration tests require their relevant Windows installation and must report skipped/unavailable when absent. No IDE, physical PLC, download, Force, or RUN/STOP action was performed for this baseline.

## Extension map and ownership

| Concern | Intended location | Contract and checks |
| --- | --- | --- |
| Project, requirements, variables, devices and safety annotations | `PlcMcp.Engineering/Domain` | Versioned JSON; required IDs; duplicate/reference checks; unknown CPU, IDE and physical addresses stay unset |
| Ladder graph and validation | `PlcMcp.Engineering/Ladder` | Stable IDs, typed node/port/reference checks, deterministic serialization; preview does not imply vendor compatibility |
| Ladder layout and preview | `PlcMcp.Engineering/Ladder/Rendering` | Bounded deterministic SVG, escaped text, diagnostics, preview-only metadata |
| Requirement analysis | `PlcMcp.Engineering/Requirements` or the existing Engineering application boundary | Mockable provider, structured output validation, traceability and unresolved questions; no direct vendor artifact generation |
| Vendor build/import/compile | Existing `Workers/<Vendor>` plus `IEngineeringWorker` or a separately pinned worker | Isolated work copy, allowlisted process, timeout/cancel, exit/diagnostic evidence, artifact hashes, version and capability status |
| Durable operation state and MCP surface | Existing `Runtime/Governance`, `Server/Governance`, and `Server/Mcp` | Existing job/audit contracts, conditional registration, bounded schema and paths, mock-backed tests |

Do not modify existing runtime protocol adapters to implement offline project engineering. Keep vendor-private formats and APIs inside their vendor worker. Preserve status distinctions: model generated, IR validated, preview rendered, vendor import accepted, vendor compile passed, simulator passed, and hardware verified are separate outcomes.

## Phase 1 integration plan

1. Review `Domain/EngineeringDomainModels.cs` and `Ladder/LadderIr.cs` against existing `PlcDataType`, `DiagnosticSeverity`, and JSON conventions; keep the public shape versioned and deterministic.
2. Verify validator coverage for missing/duplicate IDs, node and variable references, type constraints, connection endpoints, cycles, and round-trip semantics. Keep error diagnostics machine-readable and path-qualified.
3. Review `LadderSvgRenderer` for input bounds, XML escaping, stable layout, diagnostic behavior, and the explicit preview disclaimer. Do not label SVG output as an editable PLC project.
4. Run engineering unit tests and the full Release build on a host with .NET 8. If this host cannot execute tests, capture that failure exactly and use another .NET 8 runner before accepting the phase.
5. Merge only after shared DTO/namespace contracts are confirmed. Requirement analysis, MCP orchestration, vendor backends, and simulation remain separate phases and owners.

## Verification vocabulary

- `Verified`: the stated behavior is backed by a reproducible test or direct evidence for the specific CPU/IDE/version and operation.
- `Experimental`: an implementation exists but evidence is incomplete, host-specific, or based on a mock/reverse-engineered interface.
- `Simulated`: only a local simulator result was observed; it does not establish physical PLC behavior.
- `Planned`: no implementation or direct verification exists yet.
- `Unsupported`: the operation is intentionally unavailable or fails closed.
