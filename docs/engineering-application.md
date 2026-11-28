# Engineering Application Orchestration (`EngineeringOrchestrator`)

`EngineeringOrchestrator` (`src/PlcMcp.Engineering/Application/EngineeringOrchestrator.cs`, namespace `PlcMcp.Engineering.Application`) is the offline application-layer orchestration service designed for reuse by MCP handlers and library callers without introducing HTTP, artifact-store, filesystem, or `JsonElement` transport coupling.

## Public API

- `AnalyzeAsync(RequirementAnalysisRequest request, IRequirementAnalysisProvider provider, CancellationToken cancellationToken = default) -> Task<RequirementAnalysisResult>`
  - Delegates to `RequirementAnalyzer.AnalyzeAsync` after checking `CancellationToken` before and after provider analysis.
- `Plan(ControlProjectPlanRequest request)` / `Plan(ControlProjectPlanRequest request, CancellationToken cancellationToken)` `-> ControlProjectPlanResult`
  - Delegates to `ControlProjectPlanner.Plan` with cancellation checks around the stage.
- `Lower(EngineeringProject project, StateMachineLoweringRequest request)` / `Lower(EngineeringProject project, StateMachineLoweringRequest request, CancellationToken cancellationToken)` `-> StateMachineLoweringResult`
  - Delegates to `StateMachineLowerer.Lower` with cancellation checks around the stage.
- `GenerateLadder(EngineeringProject project, DeterministicGenerationRequest request)` / `GenerateLadder(EngineeringProject project, DeterministicGenerationRequest request, CancellationToken cancellationToken)` `-> LadderGenerationResult`
  - Delegates to `DeterministicLogicGenerator.GenerateLadder`.
- `GenerateStructuredText(EngineeringProject project, DeterministicGenerationRequest request)` / `GenerateStructuredText(EngineeringProject project, DeterministicGenerationRequest request, CancellationToken cancellationToken)` `-> StructuredTextGenerationResult`
  - Delegates to `DeterministicLogicGenerator.GenerateStructuredText`.
- `Compile(EngineeringProject project, DeterministicGenerationRequest? request = null, StateMachineLoweringRequest? lowering = null, CancellationToken cancellationToken = default) -> EngineeringCompileResult`
  - Enforces exclusive mode selection (`request` XOR `lowering`). Providing neither or both fails closed with `E_GENERATION_MODE` and returns `null` for `Project`, `Program`, and `StructuredText`.
  - **Lowering mode**: invokes `StateMachineLowerer.Lower` once and preserves `CompiledMachineId`, `StateVariables`, `GenerationRequest`, `UncompiledObjectIds`, `UncompiledObjectCount`, `UncompiledObjectListTruncated`, and `LOWER_PARTIAL_SCOPE` diagnostics.
  - **Request mode**: generates both `LadderProgram` and `StructuredText` from the exact same `(project, request)` input, checking `CancellationToken` between stages. If either generator fails (for example, `GEN_TIMER_PRESET` or ST-only `GEN_INITIAL_VALUE_UNSUPPORTED`), no partial `Project`, `Program`, or `StructuredText` is returned.

## Governance, Limits, and Vendor Boundaries

- **No relaxed limits**: All typed engine bounds remain enforced by `RequirementAnalyzer`, `ControlProjectPlanner`, `StateMachineLowerer`, and `DeterministicLogicGenerator` (including `MaximumStates = 8`, `MaximumTransitions = 16`, `MaximumActions = 64`, `MaxNetworks = 100`, `MaxTimers = 16`, `MaximumTimerPresetMs = 3_600_000`, and `MaximumSourceTextLength = 20_000`).
- **Explicit non-native boundaries**: `EngineeringCompileResult` fixes `RequiresEngineerReview` (`true`), `NativeVendorArtifactGenerated` (`false`), `VendorCompileExecuted` (`false`), and `CapabilityStatus` (`CapabilityStatus.Experimental`) as get-only properties so neither constructors nor `with` expressions can promote them; `RequiresSafetyReview` is derived from actual project requirements and variable safety classifications.
- **No IDE or native upgrade**: No vendor IDE process is launched, no native vendor project file is created, and no capability is upgraded to `Verified`.

## Verification

Targeted tests live in `tests/PlcMcp.Engineering.Tests/EngineeringOrchestratorTests.cs`, covering:
- Deterministic output in both `Request` and `Lowering` modes
- Exclusive XOR rejection (`null`/`null` and `request`/`lowering` both set) and `null` project rejection without partial output
- `CancellationToken` enforcement before and between stages
- Lowering uncompiled object manifest, truncation boundary (`>100`), and safety-review propagation
- TON preset/timeout boundaries (`1`, `20`, `3_600_000` ms) with Level 1 simulator verification and out-of-range / ST-failure rejection without partial success
