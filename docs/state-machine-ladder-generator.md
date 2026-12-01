# State machine → ladder generator (W07)

Namespace: `PlcMcp.Engineering.Generators.StateMachine`
Location: `src/PlcMcp.Engineering/Generators/StateMachine/`

| File | Purpose |
|---|---|
| `ConditionExpressionParser.cs` | Tokenizer + recursive-descent parser for `ConditionExpression.Grammar` (`&& || ! ( )` and `= == != <> < <= > >=`, `AND OR NOT`, `R_EDGE/F_EDGE`, dotted names, TIME/text/number literals, `//` comments). Produces a `LadderCondition` tree plus structured `ConditionParseError`s. |
| `LadderConditionNegation.cs` | De Morgan / negation-push-down (negation normal form). `NOT(contact)` → inverted contact form, `NOT(compare)` → inverted operator, `NOT(AND)` → `OR` of negations, `NOT(OR)` → `AND` of negations. |
| `LadderConditionGraphBuilder.cs` | `LadderCondition` tree → IR contacts/compares plus fork/join `LadderConnection`s. AND = series, OR = parallel; `Wire(leftRail, condition, terminal)` splices the segment between the rail and a coil/block. |
| `StateMachineLadderGenerator.cs` | The generator (`Generate(machine, options?, knownVariables?)` and `Generate(project, stateMachineId, options?)`) plus `StateMachineGenerationOptions` and the flag-naming helpers. |
| `StateMachineDiagnosticCodes.cs` | The stable `GEN-SM-xxx` code table. |

## 1. Ladder shape

One self-latching BOOL bit per state plus SET/RESET coils. The sections are emitted in this scan order:

```
NET_SET_00n   |----[ flag(source) ]--[ effective guard ]------------( S ) flag(state)
NET_EA_00n_00m|----[ flag(state)  ]--[ NOT flag(state)_PREV ]-------[ MOVE / ( S ) / ( R ) ] entry action
NET_RST_00n   |----[ flag(state)  ]--[ effective guard ]------------( R ) flag(state)
NET_PREV_00n  |----[ flag(state)  ]---------------------------------(   ) flag(state)_PREV
NET_NUM_00n   |----[ flag(state)  ]---------------------------------[ MOVE n -> StateVariable ]
NET_OUT_00n   |----[ flag(a) ]--+--[ flag(b) ]----------------------(   ) output
```

* Flag name: `{Sanitize(StateVariable)}_{Sanitize(StateName)}`, for example `MotorStep_Running`.
  A state name with no ASCII identifier characters falls back to `_{n}` (`S1`, `S2`, …) so the flag stays a valid IEC name.
* Entry section = one network per state that has incoming transitions, in state declaration order.
* Entry-action section = only for states that declare `EntryActions`; one network per action, in declaration order
  (`NET_EA_{stateNumber}_{actionNumber}`), see §1.1.
* Reset section = one network per state that has outgoing transitions, in state declaration order.
* Latch section = only for states with entry actions: one ordinary coil per state that stores the flag value of the scan
  (`NET_PREV_{stateNumber}`). It runs after the reset section, so the latch mirrors the state that is still active at the
  end of the scan.
* State-number section = only with `EmitStateNumberMapping = true`; it writes the 1-based declaration index into
  `StateMachineDefinition.StateVariable` (declared INT, `initialValue` = initial state number).
* Active-output section = only for states that declare `ActiveOutputs`; one ordinary coil per distinct tag
  (`NET_OUT_{n}`), see §1.2.
* The initial state's flag is declared with `initialValue = "true"`; every other flag starts FALSE, and so does every
  entry latch.

### 1.1 Entry actions (`StateDefinition.EntryActions`)

Grammar: `Target := Source`. `Target` must be a plain IEC identifier (instance members such as `T1.Q` are rejected, the
generator never guesses a member). `Source` must be a single literal (integer, real, quoted text, `T#…`, `TRUE`/`FALSE`)
or a single, possibly dotted, variable reference — no operators, calls or comparisons:

| `EntryActions` entry | Emitted terminal |
|---|---|
| `Counter := Setpoint`, `Marker := 7` | `<flag> --[ NOT <flag>_PREV ]-- MOVE(Source → Target)` |
| `Out_Run := TRUE`, `Out_Run := FALSE` | `SET` / `RESET` coil on the BOOL target |

One network per action, gated by `flag(state) AND NOT flag(state)_PREV`. `…_PREV` is a generated BOOL latch
(`{flag}_PREV`, `VariableKind.Internal`, no `initialValue`) that its own ordinary coil writes after the reset section.
Because the latch holds the **end-of-scan** flag value of the previous scan, the gate conducts on exactly one scan:

* the first scan of the initial state (the latch starts FALSE, so cold start needs no extra first-scan bit);
* every later entry, including a re-entry after the state was inactive for at least one scan;
* never while the state simply stays active — overwrite the target from outside and the value stays overwritten.

Scan order is entry ⇒ entry-action ⇒ reset: the action section runs while a flag that this scan's entry section just set
is still TRUE, so a state that is entered and left again inside the same scan (`S1→S2→S3` with level guards) still
performs its entry actions exactly once. Every write is checked against the declared variable table when
`knownVariables` is supplied: the target must exist, be writable (`Internal`/`Output`/`Instance`), plain, and
type-compatible with the source (BOOL↔BOOL, numbers↔numbers, text↔text, TIME↔TIME; unknown/custom types are not
judged). Undeclared sources and undeclared, read-only, instance-member or type-mismatched targets are
Errors (`GEN-SM-017`), and the affected action is not emitted. A write that another generated rung owns is an
Error (`GEN-SM-018`), and a value that another writer of the same scan overwrites is a warning (`GEN-SM-019`).

### 1.2 Active outputs (`StateDefinition.ActiveOutputs`)

Each distinct tag becomes exactly one ordinary coil fed by the OR of the flags of every state that declares it:

```
NET_OUT_001  |----[ flag(MotorStep_Idle) ]--+--[ flag(MotorStep_Holding) ]----(   ) Out_Run
```

* TRUE while at least one declaring state is active, FALSE while none is (an ordinary coil is written every scan).
* One coil per tag, so a tag declared by several states produces one parallel OR network and no later rung can clobber a
  shared output; `LDR-111` (duplicate coil across networks) cannot trigger on the generated program.
* The tag's own `sourceRequirementIds` are carried by the network, next to the machine's requirement ids.
* The tag must be a declared, writable `BOOL`; anything else is an Error (`GEN-SM-016`) and is not written.
* The section runs last, so it reflects the state that is still active at the end of the scan: a state that was entered
  and left inside the same scan does not flash its output.

### Why two sections (set first, reset after)

A scan-based PLC writes each coil immediately, in rung order. A single `hold OR enter` network per state makes the
result depend on rung order: when the source rung clears its bit before the target rung reads it, the state token is
lost. Emitting **all entry networks first and every reset network afterwards** makes the machine order independent:

1. No bit is cleared during the entry section, so every entry rung sees the state that was active at the start of the scan.
2. Exactly one outgoing transition of the active state is enabled (see arbitration), so exactly one target bit is set.
3. The reset section then clears the source bit (and never the newly set target, whose own guards were false to reach it).

### Transition arbitration

`StateTransition.Priority`: among the enabled transitions of the active state the lowest value wins; equal values are
broken by declaration order (`GEN-SM-011` warns about the tie). The generator enforces this inside the ladder:

```
effectiveGuard(t) = condition(t) AND NOT( condition(b) )   for every sibling b of the same source state that beats t
```

This makes exactly one outgoing guard conduct, which keeps the machine single-token and makes the target unambiguous.
The negation is pushed into contact/compare form, so the guard stays a plain series-parallel contact network.

### Documented behaviours / limitations

* Guards are **level** conditions. A chain of already-true guards may therefore move the machine through more than one
  state within a single scan (`S1→S2→S3` if both guards are true after the entry section). Keep guards edge-based or use
  priorities when one step per scan is required.
* Initialisation happens through the flag's `initialValue` (cold start). Retentive warm starts and remanent bit areas
  are the backend's / variable table's business.
* Self transitions (`from == to`) are ignored with a warning (`GEN-SM-006`); a SET/RESET latch cannot express them.
* Edge contacts are supported in positive polarity. A **negated** edge contact (`NOT R_EDGE(x)`) has no ladder
  equivalent: Error `GEN-SM-012`, and the affected term collapses (entry networks of the losing transition and the reset
  network that shares the guard), so the program must be rejected via `LadderGenerationResult.HasErrors`.
* Entry actions and active outputs add generated variables to `LadderGenerationResult.Variables` only when a state
  declares them: one `{flag}_PREV` BOOL latch per state with entry actions (see §1.1). Nothing else is added.
* The structured-text exporter assigns ordinary coils on every scan (`tag := condition;`), including FALSE when the
  rung is not powered. Set/reset coils remain conditional assignments and retain their value on an unpowered rung.
  Generated text still has no vendor compiler evidence and must be reviewed before controller use.
* An entry action may write `StateMachineDefinition.StateVariable` while `EmitStateNumberMapping` is enabled; the mapping
  rewrites that variable every scan, so the value is reported with `GEN-SM-019` instead of being presented as durable.
* Conditions are the project's business, not the generator's: referenced variables are **not** added to
  `LadderGenerationResult.Variables` (only the generated flags, the entry latches and the optional INT state variable
  are). Pass the
  project variable table as `knownVariables` to get `GEN-SM-007` for undeclared names.

## 2. Diagnostic code table (`GEN-SM-xxx`)

Codes are stable; never renumber. `StateMachineDiagnosticCodes` holds the constants.

| Code | Severity | Meaning | Effect on output |
|---|---|---|---|
| `GEN-SM-001` | Error | The state machine declares no (usable) state. | No networks, no variables. |
| `GEN-SM-002` | Error | State id or state name is empty, duplicated, or two states collapse to the same flag name. | The offending state is skipped. |
| `GEN-SM-003` | Error | A transition references a from/to state that is not declared. | The transition is skipped. |
| `GEN-SM-004` | Error | `InitialStateId` is empty or not a declared state. | No flag starts TRUE. |
| `GEN-SM-005` | Error | A transition condition could not be parsed (message contains the position and the offending token). | The transition is skipped. |
| `GEN-SM-006` | Warning | Self transition (source == target). | Ignored. |
| `GEN-SM-007` | Warning | A condition references a variable that the supplied variable table does not declare. | None (only reported). |
| `GEN-SM-008` | Warning | A state has no incoming transition and is not the initial state. | No entry network for it. |
| `GEN-SM-009` | Warning | A state has no outgoing transition (trap) while the machine has several states. | No reset network for it. |
| `GEN-SM-010` | Warning | A coil condition reduced to a constant. | `FALSE`: network skipped; `TRUE`: coil always energized. |
| `GEN-SM-011` | Warning | Two transitions leave the same state with the same priority. | Declaration order breaks the tie. |
| `GEN-SM-012` | Error | A negated edge contact cannot be expressed in ladder IR. | The negated term collapses; reject the program. |
| `GEN-SM-013` | Error | Comparison operator outside `EQ/NE/GT/GE/LT/LE` (defensive; the parser never produces it). | Operator left unchanged. |
| `GEN-SM-014` | Error | `StateVariable` is not a valid IEC identifier, or a generated flag collides with a declared variable. | Stem sanitized / state skipped; state-number mapping disabled. |
| `GEN-SM-015` | Error | `Generate(project, stateMachineId)` — the project has no such state machine. | Empty program. |
| `GEN-SM-016` | Error | A state's `ActiveOutputs` entry is empty, not a plain IEC identifier, not declared by the supplied variable table, not `BOOL`, or read-only. | The entry is ignored; the program must be rejected. |
| `GEN-SM-017` | Error | A state's `EntryActions` entry is not `Target := Source`, uses a source expression the ladder cannot express (operator, call, comparison), or writes a target that is undeclared, read-only, an instance member or type-incompatible. | The action is ignored; the program must be rejected. |
| `GEN-SM-018` | Error | A state effect would write a variable that another generated rung of the same machine owns: a state flag, its entry latch, or an `ActiveOutputs` tag whose ordinary coil rewrites it every scan. | The action / output is not generated; the program must be rejected. |
| `GEN-SM-019` | Warning | An entry action's value is overwritten within the same scan by a later entry action of the same state, or by the enabled state-number mapping that rewrites `StateVariable`. | Both are generated; declaration / section order decides. |

Ladder validation itself stays in the `LDR-xxx` family (`LadderConditionGraph`), vendor backends in `BD-xxx`.

## 3. API

```csharp
// machine level
LadderGenerationResult StateMachineLadderGenerator.Generate(
    StateMachineDefinition machine,
    StateMachineGenerationOptions? options = null,
    IReadOnlyList<VariableDefinition>? knownVariables = null);

// project level (variables of the project are used as knownVariables)
LadderGenerationResult StateMachineLadderGenerator.Generate(
    EngineeringProject project, string stateMachineId, StateMachineGenerationOptions? options = null);

// condition language, reusable by device/interlock generators
ConditionParseResult ConditionExpressionParser.Parse(string? expression);   // never throws on bad input
bool ConditionExpressionParser.TryParse(string? expression, out LadderCondition? condition);

// condition tree -> ladder graph, reusable by other generators
var builder = new LadderConditionGraphBuilder();
bool wired = builder.Wire(LadderNetwork.LeftRailId, condition, terminal.Id);
```

`StateMachineGenerationOptions`: `ProgramId` (default `{Id}_LD`), `Title` (default machine name),
`EmitStateNumberMapping` (default `false`).

`LadderGenerationResult.HasErrors` is the single gate for callers: any `GEN-SM-xxx` Error means the program must not be
downloaded to a controller.

## 4. Verification

`tests/PlcMcp.Engineering.Tests/Generators/StateMachine/`

* `ConditionExpressionParserTests` — precedence, parentheses, keyword/comparison/edge/dotted/TIME/text forms, comments,
  12 malformed expressions with position + `GEN-SM-005` diagnostics, NNF round-trip.
* `StateMachineLadderGeneratorTests` — network shape and naming, IR JSON round-trip, structural well-formedness
  (unique ids, both rails, one terminal, every In port fed exactly once, reduction is series-parallel with no `LDR-`
  diagnostics) and **scan-by-scan simulation** of a two-state start/stop latch, a three-state sequence with priority
  arbitration, the tie-break, and the INT state-number mapping, plus one test per diagnostic code.
* State effects (`ActiveOutputs` / `EntryActions`) are covered by `StateMachineLadderGeneratorTests` scan-by-scan: one
  coil per output tag, a shared output ORing two flags, the first scan of the initial state, no repeat while the state
  stays active, re-entry, a state entered and left inside one scan, `TRUE`/`FALSE` → SET/RESET, and one test per
  new diagnostic code. `EngineeringPipelineIntegrationTests.StateActiveOutputsAndEntryActions_AreNotSilentlyDroppedByTheGenerator`
  (formerly the skipped PIPE-01 gap) drives the same declarations through validator → generator → simulator.
