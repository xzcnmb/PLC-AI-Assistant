# Ladder IR SVG preview

`PlcMcp.Engineering.Ladder.Rendering.LadderSvgRenderer` is a deterministic, offline preview of the
public Ladder IR. It is deliberately separate from every vendor worker: it does not open, import,
compile or write a vendor project. A successful render means the IR was drawable by this preview.
It is never evidence that a PLC IDE can import or compile the program.

```csharp
var renderer = new LadderSvgRenderer();
LadderSvgRenderResult result = renderer.Render(program);   // options are optional
```

`LadderSvgRenderResult` carries `Success`, the SVG text, structured diagnostics, `IsPreview` and a
`PreviewDisclaimer`. The renderer is a pure function of its inputs: no filesystem, process, network,
PLC or IDE access, and no mutation of the IR it is given.

## Preview-only markers

Every rendered document states what it is, and nothing more:

| Marker | Where | Meaning |
| --- | --- | --- |
| `data-preview="true"` | root `<svg>` and each network `<g>` | the output is a preview |
| `data-vendor-native="false"` | root `<svg>` and each network `<g>` | no vendor project is represented |
| `data-truncated="true/false"` | root `<svg>` and affected networks | content was omitted by a viewport cap |
| `data-error="true"` | root `<svg>` of a fault document | the renderer itself stopped (`IR028`) |
| `<title>` / `<desc>` | root `<svg>` | "not vendor native" disclaimer text |
| `PREVIEW ONLY - not a vendor-native ladder project` | visible footer text | watermark inside the image itself |

Rejecting input still returns a small, well-formed SVG carrying the same markers plus the first
error code, so a caller can always show something. A fault inside layout or drawing is caught the
same way (`IR028`): the caller gets a diagnostic and an error document marked `data-error="true"`,
never an exception and never a half-drawn document.

## Determinism

The layout depends on the graph, never on how that graph was serialised:

1. Nodes and connections are canonicalised by ordinal identifier before any geometry is computed.
2. Columns come from a longest-path walk over the acyclic part of the graph, seeded from a priority
   queue keyed by canonical index.
3. Rows come from two barycentre sweeps with ordinal tie-breaks, then rows are compacted.
4. Wires are routed in connection-id order; diagnostics are emitted in a fixed order.
5. Coordinates are integers, and every number is formatted with `CultureInfo.InvariantCulture`.

Two IRs that describe the same network therefore produce byte-identical SVG. The layout is a
derived view: nothing may read coordinates back as logical semantics.

## Layout model

Each network is one rung band with a left and a right power rail.

| Concern | Behaviour |
| --- | --- |
| Columns | Longest-path depth after feedback edges are removed, so a wire always advances rightward. |
| Series | Nodes in a chain stay on one row and are joined by a straight horizontal wire. |
| Parallel | Branches stack on neighbouring rows; the branch turns in the column gap right after its source and the merge turns in the gap right before its target. |
| Junctions | A filled dot marks a branch point and a merge point, matching ladder convention. |
| Cycles | Detected by iterative DFS, never dropped. They are drawn as feedback lanes below the rungs and reported (`LAY003`). |
| Overlap | Routes are scored against node bodies and use column, row or feedback gaps where possible (`LAY005`). If bounded cross-row candidates cannot avoid a body, the wire is marked `data-overlaps-node="true"` and `LAY005` reports the remaining overlap. |
| Rails | A row start with no incoming connection is tied to the left rail; a row end with no outgoing connection is tied to the right rail (`LAY011`). |
| Height | Row heights follow the tallest glyph in the row, so function blocks do not clip. |
| Text | Operands are drawn above the glyph, wrapped to two lines using a font-free width estimate that treats CJK glyphs and astral glyphs as one em. The band above a glyph reserves exactly those two lines, so a longer label is shortened inside the cell and keeps its full text in `<title>`. |
| Coordinates | Each network is one `transform="translate(0, y)"` group, so geometry inside a rung is rung-local and unaffected by the networks above it. |

Coordinates are emitted inside one `transform="translate(0, n)"` group per network, so every value
inside a network is rung-local and stable regardless of how many other networks exist.

## Supported visual semantics

`data-symbol` records what was drawn. The IR kind is always preserved in `data-kind`.

| `LadderElementKind` | `data-symbol` | Drawn |
| --- | --- | --- |
| `NormallyOpenContact` | `contact-no` | two bars with lead stubs |
| `NormallyClosedContact` | `contact-nc` | two bars plus a diagonal slash |
| `PositiveEdgeContact` / `NegativeEdgeContact` | `contact-edge-rising` / `contact-edge-falling` | bars plus a rising/falling triangle |
| `OutputCoil` | `coil` | paren arcs |
| `NegatedCoil` | `coil-negated` | paren arcs plus a slash |
| `SetCoil` / `ResetCoil` | `coil-set` / `coil-reset` | paren arcs plus an `S` / `R` marker |
| `TimerOn` / `TimerOff` / `TimerPulse` | `ton` / `tof` / `tp` | block with `TON`/`TOF`/`TP`, `IN`, `Q`, `ET`, operand and `PT` |
| `CounterUp` / `CounterDown` / `CounterUpDown` | `ctu` / `ctd` / `ctud` | block with `CU`/`R`, `CD`/`LD`, `Q`, `CV`, `QU`/`QD` |
| `Compare` | `compare` | block labelled with `=`, `<>`, `<`, `>`, `<=` or `>=` from `op`/`operator`/`cmp`, with `IN1`, `IN2`, `Q` |
| `Move` | `move` | block `MOV` with `IN`/`OUT` |
| `Arithmetic` | `arithmetic` | block `ADD`/`SUB`/`MUL`/`DIV`/`CALC` with `IN1`/`IN2`/`OUT` |
| `FunctionBlockCall` | `function-block` | block named from the variable, plus parameters |
| `VendorInstruction` | `vendor` | dashed block named `VENDOR` |
| `PowerRailLeft` / `PowerRailRight` | `rail-left` / `rail-right` | heavy vertical bar |
| `Branch` / `BranchJoin` | `branch` / `branch-join` | junction dot on a short bus |
| `RungComment` | `rung-comment` | comment box |

Every node also carries `data-column`, `data-row`, `data-node-id`, and a `<title>` holding the full
unshortened text (kind, id, operand, parameters, comment). Wires carry `data-connection-id`,
`data-source-node-id`, `data-target-node-id`, and `data-feedback` / `data-routed-around` when they
use a feedback lane or a safe row-gap route. A cross-row wire that still intersects a node after
bounded routing carries `data-overlaps-node="true"`.

## Not modelled

These are preview gaps, and the renderer says so through diagnostics:

- No vendor instruction semantics. `VendorInstruction`, `FunctionBlockCall`, `Move` and `Arithmetic`
  are drawn as generic blocks (`LAY007`). Nothing about execution, datatypes or addressing is checked.
- No electrical correctness claim. Double coils, missing feedback timers or unreachable logic are
  reported as preview warnings only; the Domain/IR validator remains the authority.
- Port geometry. A connection names ports, but wires are drawn node-to-node; an unknown port is
  diagnosed (`IR021`) rather than resolved to a specific pin position.
- Pin-level routing. Pins are labelled, not wired individually, so a real `PV`-to-`ET` relationship
  is not drawn as a distinct conductor.
- Font metrics. Label widths are estimated, not measured, so a font could still overflow a cell; the
  full text is kept in `<title>` and any shortening is diagnosed (`LAY004`).
- No zoom, pan, PNG export or incremental re-layout. The document is a single static SVG.

## Resource budgets

The IR arrives from an LLM or an external editor, so it is treated as untrusted input. Every budget
is a hard ceiling, is re-clamped by `Normalize()` so a caller cannot raise it above the documented
ceiling, and is enforced **before** layout. An IR over budget is rejected with a diagnostic and a
small fixed-size error SVG; no giant document is ever built. A program of 500 networks of 5000 nodes
is refused at the network-count or total-node ceiling, not rendered.

| Option | Default | Hard ceiling | Rejected with |
| --- | --- | --- | --- |
| `MaxNodesPerNetwork` | 500 | 5000 | `IR006` |
| `MaxNetworks` | 100 | 500 | `IR003` |
| `MaxTotalNodes` | 5000 | 20000 | `IR014` |
| `MaxConnectionsPerNetwork` | 2000 | 20000 | `IR013` |
| `MaxTotalConnections` | 10000 | 100000 | `IR015` |
| `MaxTextLength` | 2048 | 8192 | `IR016` |
| `MaxSvgChars` | 4000000 | 8000000 | `IR017` |
| `MaxWidth` | 8192 | 32768 | `LAY001` / `LAY008` (omitted, diagnosed) |
| `MaxHeight` | 65536 | 262144 | `LAY002` / `LAY009` (omitted, diagnosed) |
| Geometry (`NodeWidth`, `NodeHeight`, gaps, `Margin`) | see record | clamped to a usable range; `RowGap` has a 40px minimum so labels and detours do not collide | never rejected |

`MaxTextLength` covers every user-controlled string: program id, network id/title/comment, node
id/variable/comment, port ids, connection ids and all parameter keys and values.

Two further guards bound the output itself: the emitted document is checked against `MaxSvgChars`
before it is returned, and the diagnostic list is capped at 200 entries with a trailing `DIAG001`
summary, because a program with thousands of problems must not trade a huge SVG for a huge payload.
`NetworkId` and `NodeId` diagnostic metadata is limited to 128 characters; identifiers over the
limit keep an ellipsis so invalid oversized IDs cannot inflate the result.

## Diagnostics

Errors stop rendering and return the small error SVG. Warnings and info items accompany a rendered
preview. Every diagnostic carries an optional `NetworkId` and `NodeId`.

| Code | Severity | Meaning |
| --- | --- | --- |
| `IR001` | Error | No ladder program was supplied. |
| `IR002` | Warning | The program has no networks; an empty preview is returned. |
| `IR003` | Error | Too many networks, or a duplicated network id. |
| `IR004` | Error | A network entry is null. |
| `IR005` | Error | A network id is missing. |
| `IR006` | Error | A network exceeds `MaxNodesPerNetwork`. |
| `IR007` | Error | A node entry is null. |
| `IR008` | Error | A node id is missing. |
| `IR009` | Error | A node id is duplicated inside one network. |
| `IR010` | Error | A connection entry is null. |
| `IR011` / `IR012` | Error | A connection references an unknown source / target node. |
| `IR013` | Error | A network exceeds `MaxConnectionsPerNetwork`. |
| `IR014` | Error | The program exceeds `MaxTotalNodes`. |
| `IR015` | Error | The program exceeds `MaxTotalConnections`. |
| `IR016` | Error | A single text field exceeds `MaxTextLength`. |
| `IR017` | Error | The estimated or actual SVG exceeds `MaxSvgChars`. |
| `IR018` | Error | A connection id is missing or duplicated. |
| `IR019` | Error | A connection joins a node to itself. |
| `IR020` | Warning | A contact or coil has no variable reference; drawn with `data-missing-variable`. |
| `IR021` | Warning | A connection names a port the node does not declare. |
| `IR022` | Warning | A node has no connections; drawn isolated. |
| `IR023` | Warning | A coil drives other nodes; drawn as a branch source. |
| `IR024` | Info | The shared validator was skipped because the IR contains null entries. |
| `IR025` | Warning | A required-field finding forwarded from `LadderValidator` that has no renderer-specific diagnostic. |
| `IR026` | Warning | A null or unnamed port entry. |
| `IR028` | Error | Layout or drawing stopped on an unexpected fault. Nothing is drawn, no partial document is emitted, and the error SVG is marked `data-error="true"`. |
| `LAY001` / `LAY002` | Warning | Width or height capped by the viewport budget. |
| `LAY003` | Warning | The network contains a cycle; feedback lanes are drawn. |
| `LAY004` | Warning | Node text (label, block name, operand or visible parameter) was shortened to fit its cell. |
| `LAY005` | Warning | A wire was routed through a gap or a cross-row wire still intersects a node body (`data-overlaps-node="true"`). |
| `LAY006` | Warning | Parameters beyond the drawn limit were left out; count in `data-parameters-hidden`. |
| `LAY007` | Info | A kind with no modelled vendor semantics. |
| `LAY008` | Warning | Nodes past the width cap are omitted; count in `data-omitted-node-count`. |
| `LAY009` | Warning | Trailing networks omitted by the height cap, listed by id. |
| `LAY011` | Info | Rows tied to the power rails because that side had no IR connection. |
| `DIAG001` | Warning | Further diagnostics were suppressed after the cap. |

Nothing is dropped silently. A node or network that cannot be drawn is named in a warning, counted
in `data-omitted-node-count` / `data-drawn-network-count`, and flagged with `data-truncated="true"`.

## XML safety

- All user-controlled text goes through `SecurityElement.Escape`, so `<`, `>`, `&`, `'` and `"`
  cannot terminate an element or an attribute.
- Characters that are illegal in XML 1.0 (C0 controls other than tab/LF/CR, `U+FFFE`, `U+FFFF` and
  unpaired surrogates) are replaced with `U+FFFD`, which keeps the document parsable by strict
  readers such as `XDocument.Parse`.
- Text is walked by code point, not by UTF-16 unit. A valid astral glyph (emoji, CJK extension B)
  stays whole: a surrogate pair is never split by escaping, line wrapping or shortening, so an
  operand such as `U+1F600` cannot decay into two `U+FFFD` replacements. Only an unpaired surrogate
  is replaced, and it is replaced wherever it appears, including in the middle of a name.
- Only `<svg>`, `<title>`, `<desc>`, `<g>`, `<text>`, `<rect>`, `<path>` and `<circle>` are emitted.
  No `<script>`, no event handler attribute, no external image, no `xlink:href`, no `<style>` and no
  `CDATA` section, so the SVG is safe to inline in a web UI or an agent transcript.
- Identifiers are placed in `data-*` attributes only, and numeric geometry never contains user text.

## Tests

```powershell
$env:DOTNET_ROLL_FORWARD = "LatestMajor"   # needed on a host without the .NET 8 runtime
dotnet test tests/PlcMcp.Engineering.Tests/PlcMcp.Engineering.Tests.csproj --filter "FullyQualifiedName~LadderSvgRendererTests"
```

`tests/PlcMcp.Engineering.Tests/LadderSvgRendererTests.cs` covers: byte-identical output and
input-order independence; the preview and non-native markers; markup escaping, attribute break-out
and illegal control characters; every budget at its boundary and one past it, including the
500-by-5000 rejection and the ceiling that a caller cannot disable; series rows and straight wires;
parallel rows, junction dots and merge convergence; cycles kept as feedback lanes without crossing
intermediate node bodies or rails; diagnostic overflow cannot hide later errors; resource budgets
reject oversized collections before enumerating them; row labels remain clear at the minimum gap;
height clipping preserves network order; failure SVGs honor the character ceiling; shortening
diagnostics retain network context; block parameter baselines stay inside glyphs; the symbol mapping
for all 24 IR kinds; block pins, operands and parameters; hidden
parameters and shortening diagnostics; width and height clipping diagnostics; rail stubs; the shared
validator pass-through; the diagnostic list staying bounded; and that malformed input never throws,
including an IR that fails while it is being read, which is reported as `IR028` instead of surfacing
an exception. Astral characters are checked to survive wrapping and escaping whole and inside the
reserved label band.

## Integration boundary

The renderer consumes the public types in `PlcMcp.Engineering.Ladder` (`LadderProgram`,
`LadderNetwork`, `LadderNode`, `LadderPort`, `LadderConnection`, `LadderElementKind`,
`LadderValidator`) and defines no second IR and no vendor concept. `LadderValidator` remains the
authority for semantic and type validation; the renderer runs it for agreement, then performs only
the structural and budget checks it needs to draw safely. `PlcOpenXmlParser` and the vendor workers
are not referenced from this namespace and must not be reached through it.
