# Offline PLCopen TC6 v2.01 LD export

`PlcMcp.Engineering.Plcopen.PlcopenLdExporter` converts a deliberately bounded vendor-neutral Ladder IR subset into a complete PLCopen TC6 v2.01 XML document containing an actual `<LD>` POU. It invokes no IDE, worker, shell, network service, compiler or PLC. It generates no runtime task/configuration or physical address allocation. A successful result means the checked IR was serialized and validated against the authoritative XSD, not that a vendor can import, compile, reopen or execute it.

## API and integration

```csharp
var result = new PlcopenLdExporter().Export(
    ladderProgram,
    project.Variables,
    new PlcopenLdExportOptions(PouName: "MAIN"));

// result.Success, result.Xml, result.Sha256, result.SchemaValidated,
// result.Diagnostics, result.IsVendorNative == false,
// result.VendorCompile == "not_run"
```

The arguments are `LadderProgram?`, `IReadOnlyList<EngineeringVariable>?`, and optional `PlcopenLdExportOptions`. The variable table is mandatory; variables are never inferred from node operands. Invalid input returns `EngineeringDiagnostic` errors. Any failure returns `Success=false`, `SchemaValidated=false`, `Xml=null`, and `Sha256=null`. Diagnostics are capped at 128. The evidence properties remain `isVendorNative=false` and `vendorCompile="not_run"` on success and failure. Result JSON property names are explicit camel case.

The exporter is stateless. Do not mutate input collections during an export. The immutable compiled schema is cached with `Lazy<T>`; each validation has a separate reader and diagnostics collection. `PlcopenTc6Schema.Validate(xml)` is also public for independent syntax/XSD checks; it does not validate reference topology or prove IEC behavior for arbitrary caller-supplied XML.

Before building, run `./scripts/Initialize-PlcopenTc6Schema.ps1` in PowerShell. The original XSD is downloaded and verified locally, and is excluded from Git; see [schema setup](plcopen-schema-setup.md). The Engineering project embeds it when present:

```xml
<EmbeddedResource Include="Plcopen\Schemas\tc6_xml_v201.xsd"
                  Condition="Exists('Plcopen\Schemas\tc6_xml_v201.xsd')">
  <LogicalName>PlcMcp.Engineering.Plcopen.Schemas.tc6_xml_v201.xsd</LogicalName>
</EmbeddedResource>
```

Without that exact resource, export fails with `E_PLCOPEN_SCHEMA_MISSING`; it does not fall back to a filesystem/network schema or weakened validation. A changed resource fails with `E_PLCOPEN_SCHEMA_INTEGRITY`. The initializer preserves the original bytes; CI initializes before building and does not distribute the resulting binaries. No NuGet dependency was added. MCP adapters preserve the evidence fields and distinguish a neutral XML artifact from a vendor-native project.

## Supported semantic subset

Only Ladder IR `schemaVersion="1.0"` is accepted. `ProgramId` is an opaque nonempty trace/header identifier; the actual exported program POU name defaults to `MAIN` and is an independently checked IEC identifier.

| IR element | TC6 mapping and constraints |
| --- | --- |
| `PowerRailLeft` | One per network; no incoming wires and exactly one outgoing wire; `<leftPowerRail>` has an explicit output connection point. |
| `PowerRailRight` | One per network; no outgoing wires; each incoming wire comes directly from a terminal coil or terminal TON. Each source has its own `<connectionPointIn>`. |
| `NormallyOpenContact` / `NormallyClosedContact` | `<contact>` with explicit `negated="false"` / `"true"`, one incoming and one outgoing IR wire, and a declared BOOL operand. |
| `OutputCoil` / `SetCoil` / `ResetCoil` | `<coil storage="none|set|reset">`, one incoming wire and one outgoing wire directly to the right rail. Input variables cannot be written. Set/reset preserve the stored value when their input is false. |
| `Branch` | Exactly one incoming wire and at least two outgoing wires. It is a pure conductor, not an instruction. |
| `BranchJoin` | At least two incoming wires and exactly one outgoing wire; pure OR of energized incoming paths. Nested splits/joins are supported. |
| `RungComment` | Unconnected annotation only, exported as a TC6 graphical `<comment>`. A wired comment is refused rather than treated as an undocumented conductor. |
| `TimerOn` | Only the exact terminal BOOL-Q form below. |

Branch and join nodes are expanded into the real upstream source references of each consumer. Multiple `<connection refLocalId="...">` children on its input represent the parallel LD paths. No ST conversion, pseudo branch instruction, constant Boolean replacement, or removed logical condition is used. The original conductor IDs, requirements, comments and complete original wire inventory are preserved in body documentation. All emitted references point to real output elements, never to comment boxes. Wire paths include consumer and producer endpoints as required by TC6 when explicit positions are supplied.

Every non-comment node must be reachable from the unique left rail and able to reach the unique right rail. Each network must have at least one writer. Cycles, self-connections, unknown endpoints, duplicate IDs (ignoring case within their scope), duplicate wires, unsupported fan-in/fan-out, orphan nodes, non-terminal coils, and paths bypassing an output are errors. Splitting or merging at an ordinary contact is refused; express it with `Branch`/`BranchJoin`.

Explicit port declarations must be unique, use lowercase direction strings `in`/`out`, match the known semantic role, and each be connected exactly once. With no declarations, documented canonical implicit pins are allowed. Rails and ordinary contacts/coils use `in`/`out` as applicable. Branch outputs additionally allow `out0` through three-digit suffixes; join inputs similarly allow `in0` through three-digit suffixes. Case-insensitive wire matching resolves to the declared/canonical role. Unknown or unnamed pins fail; this exporter does not inherit the preview renderer's warning-only port tolerance.

Positive/negative edge contacts, negated coils, TOF/TP, all counters, compare/move/arithmetic, arbitrary function blocks, vendor instructions, undefined enum values, extra instruction parameters and unrecognized semantics are explicitly refused.

## Exact terminal TON mapping

The accepted IR form has a declared BOOL `Variable` for the Q image, exactly one `parameters.presetMs` unsigned decimal integer in `0..3,600,000`, one incoming `IN` wire and one outgoing `Q` wire directly to the right rail. If ports are declared they must be exactly `IN:in` and `Q:out`. In the legacy ports-less form, `in` is an alias of `IN`, and `out` an alias of `Q`. Unnamed pins are not accepted.

For each such node the exporter emits:

1. A distinct generated, collision-checked, explicitly non-retained local instance of standard IEC `TON` (`<type><derived name="TON"/></type>`).
2. An `<inVariable>` literal `T#<presetMs>ms` connected to `PT`, preserving integer milliseconds including zero without unit conversion/rounding.
3. A `<block typeName="TON" instanceName="...">` whose `IN` is the actual preceding rung expression; input pins are `IN`, `PT`, and output pins are `Q`, `ET`. There is no `EN`/`ENO` gate. The standard instance is evaluated every scan, including on false `IN`, so false input resets elapsed time/Q rather than freezing the function block.
4. A generated normal coil fed specifically from the block's `formalParameter="Q"`; it writes the IR's named BOOL Q image on every scan, including false. The terminal right rail references that coil. Merely naming a TON instance without writing the Q image would not preserve this IR.

`ET` is intentionally unconnected because this IR form represents no elapsed-time value. `PT` is a generated literal input, not Boolean wiring. Any numeric `PT`/`ET`/`CV` wire, wrong pin set, extra parameter, absent/non-integer/out-of-range preset, or downstream contact/instruction after TON is an error (`E_PLCOPEN_PORT`, `E_PLCOPEN_TON_PRESET`, or `E_PLCOPEN_TON_TOPOLOGY`). Retained timer instances, arbitrary timer resets, optional pins and alternate timer semantics are not inferred.

The importer still needs its standard IEC TON library. The exporter does not insert a vendor library or claim target timer resolution, scan scheduling or wall-clock equivalence with Level 1 simulation. A vendor import/build/reopen test remains a separate required gate.

## Variables, traceability and determinism

All declarations in this slice are BOOL. Symbols must be ASCII IEC identifiers of at most 128 characters: initial letter/underscore, following letters/digits/underscores, no consecutive or trailing underscore, and no reserved word. Symbols are unique ignoring case and cannot share the POU name. Node references use the canonical spelling from the declaration. Input, output, internal and in/out directions map to `inputVars`, `outputVars`, `localVars` and `inOutVars`. JSON Boolean initial values and each variable's retain flag are preserved; string/number/null coercions are rejected. An absent initial value stays absent.

Nonempty physical addresses and vendor mappings are rejected, not silently lost or synthesized. Display names, descriptions, comments, device IDs, safety-classification annotations and source requirement IDs remain plain escaped XHTML documentation. They do not create safety behavior or operational logic. Network titles/comments and node provenance are also exported. No XML markup supplied in comments is executed. XML 1.0-invalid characters, null mandatory collections/items and oversized text fail before serialization.

Networks retain original IR order. Within a network, a stable topological order uses original node position to break ties, matching the current Level 1 scan-order contract. Positive, unique `executionOrderId` values preserve this order, including generated TON Q writeback before a following network reads Q. `localId` values are unique across the entire LD POU and allocated deterministically. Generated instance names avoid all caller variable names and the POU name. Variable declarations are sorted; connection/requirement ordering is canonical; dictionary enumeration is not used to select behavior. Layout coordinates and line paths are deterministic.

No clock is consulted. `CreationDateTime` defaults to `1970-01-01T00:00:00Z`; an explicit value is converted to UTC. XML uses UTF-8 without BOM, fixed LF formatting and invariant numeric/date formatting. SHA-256 is lowercase hex over exactly the returned XML's UTF-8 bytes, not a separate prettified document. The same inputs/options produce the same XML/SHA across cultures.

## Fixed defensive limits

| Limit | Value |
| --- | ---: |
| Networks | 1–100 |
| Nodes per network / total | 256 / 2,048 |
| IR connections per network / total | 512 / 4,096 |
| Variables | 512 |
| Explicit ports per node | 64 |
| Requirement IDs per annotated item | 64 |
| Identifier / requirement ID characters | 128 |
| Individual descriptive text characters | 4,096 |
| Aggregate checked text characters | 262,144 |
| Expanded consumer connections | 16,384 |
| Serialized UTF-8 XML bytes | 4,194,304 |
| Public validator XML characters / nesting depth | 4,194,304 / 128 |
| Returned diagnostics | 128 |
| TON preset milliseconds | 0–3,600,000 |

The implementation uses iterative graph traversal/topological ordering; it does not recursively enumerate exponential branch paths. Limit failures return `E_PLCOPEN_LIMIT` and no artifact.

## Authoritative schema provenance and license status

Verified on 2026-11-29 against the PLCopen official downloads page:

- Publisher/download index: `https://www.plcopen.org/downloads/`, entry **PLCopen XML version 2.01 xsd file**.
- Original archive: `https://www.plcopen.org/download_file/force/d397ab98-6a21-47d5-9fb1-37da9e94ef34/342/`.
- Original archive size/SHA-256: 7,431 bytes / `2e412f478a21fdedaf758cb7da19e333bcbf95e30b56ee24293f09dc32244b99`.
- Its only entry, unchanged: `tc6_xml_v201.xsd`, 85,975 bytes / `591b92ba65018a77c32ab9e606abf27bd810cb1f7761d972a85689531c51e20f`.
- Official namespace: `http://www.plcopen.org/xml/tc6_0201`.
- Official technical document: `https://www.plcopen.org/download_file/force/df0925d6-8953-4d87-a12d-f603ad25ddc6/342/`, **XML Formats for IEC 61131-3, Version 2.01 – Official Release**, dated May 8, 2009.

The historic `https://www.plcopen.org/tc6_xml/tc6_xml_v201.xsd` URL returned 404 during verification; the current official archive above is the source. The separate IEC 61131-10 code-components archive uses a different schema/namespace and is not substituted for TC6 v2.01.

**License finding:** the official v2.01 archive contains no standalone license; the technical document states PLCopen copyright 2003–2009, all rights reserved. The official legal notice is `https://www.plcopen.org/legal/legal-notice/`. The linked PLCopen IPR Policy (`https://www.plcopen.org/download_file/force/cc4b21e9-cf80-4309-aaf9-e5b95da3e1e1/342/`, dated March 5, 2020), §3.2, describes copyright rights for members/affiliates. Applicable project membership or a separate redistribution grant was not established by this task. The XSD was downloaded unchanged for the explicitly authorized local offline validation work. **Redistribution clearance is not confirmed:** the distribution owner must establish applicable rights before shipping the XSD or a binary embedding it. Do not label it MIT, GPL, public domain or unrestricted open source. The adjacent `Schemas/provenance.json` records these observations; no copyright/license grant was fabricated.

At runtime the authoritative XSD is verified by SHA before `XmlSchemaSet.Compile()`. The reader and schema set both use `XmlResolver=null`; DTDs are prohibited. Inline schema processing and `xsi:schemaLocation` processing are disabled. The public validator additionally checks the exact root/namespace, because an unknown namespace alone can otherwise produce only an XML validation warning. A missing/tampered/uncompilable schema blocks export; there is no hand-written substitute schema.

## Verification and remaining gates

`tests/PlcMcp.Engineering.Tests/PlcopenLdExporterTests.cs` covers the actual original XSD bytes, positive XSD validation, malformed/wrong-namespace XML and XXE refusal, neutral evidence/SHA, NO/NC and all three coil modes, nested branch truth tables evaluated independently from exported references, valid generated Ladder IR, trace escaping, case normalization, declaration direction/initial/retain behavior, deterministic culture/order handling, TON pins/literals/Q writeback/reset sequences, instance collisions, scan order, invalid nodes/ports/topology/variables/nulls/limits, and the explicit terminal-TON boundary.

The delegated test run uses temporary projects/output under `%TEMP%\plcmcp-plcopen-phase4`, compiling the Engineering source and only this new test file with the exact embedded resource entry above. It does not build the solution or touch shared build outputs. Target framework is `net8.0`; this host has no .NET 8 runtime, so test execution uses the explicit `DOTNET_ROLL_FORWARD=Major` setting with .NET 10.0.8. A true .NET 8 runtime run remains an environment-specific verification gate. NuGet vulnerability-data lookup may warn `NU1900` when the NuGet service is unreachable; it is not an exporter test failure.

The 100-network ceiling accommodates the architecture conveyor's actual complete selected-machine output (65 networks / 714 IR nodes) while keeping the 2,048-total-node, 4,096-total-connection and all other budgets unchanged. Dedicated tests export that real planner/template/lowerer output with official XSD validation, unique/resolved connection references, complete variable declarations and deterministic SHA. A separate boundary test accepts 100 complete networks; the existing negative test rejects 101. The lowerer's partial-scope disclosure still applies to descriptive device/interlock/alarm objects outside the compiled machine.

Local result on 2026-11-29 after the capacity follow-up: **53 passed, 0 failed, 0 skipped**, including the actual 65-network / 714-node generated conveyor and the 100-network boundary. This is the isolated exporter suite, not a full-solution regression run. Existing unrelated Engineering source warnings remain outside this change.

Root must retain the exact resource item and perform normal integration acceptance. Vendor IDE import/build/save/reopen and real target behavior have **not run**; native generation and vendor compile capabilities must not be promoted on this evidence alone. Distribution clearance for the schema is also separate from the successful local exporter tests.
