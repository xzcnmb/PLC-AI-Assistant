# Level 1 Simulation Report

> **Scope Disclaimer:** Level 1 simulation evaluates a bounded Boolean Ladder IR subset only. It supports bounded TON, TOF, and TP timer subsets plus Boolean-Q-only CTU; CTD/CTUD, numeric counter values, edge contacts, analog/math blocks, state-machine execution, and vendor-specific instructions remain unsupported. This is not a vendor IDE compilation and does not establish behavioral equivalence with a vendor CPU or physical PLC.

## Summary

| Field | Value |
| --- | --- |
| Scenario ID | auto-manual-exclusion |
| Program ID | MAIN |
| Overall Status | PASSED |
| Scan Count | 21 |
| Cycle (ms) | 10 |
| Horizon (ms) | 200 |
| Assertions | 10/10 passed (0 failed) |
| Diagnostics | 0 total (0 error(s), 0 warning(s)) |

## Evidence Hashes

| Artifact | SHA-256 |
| --- | --- |
| Program IR | `b50c6aa9b95e651c78c24e534ab6f76a36ab5c00a3f6fde1d7e1bede8025b1bb` |
| Verification Scenario | `4661245a38830419dfc903e8dd68c7100d803ca5c7aa8604d0da6d057b6bbf1d` |
| Simulation Trace | `e26d7585d7a3fb327bf7d88556f7a68580e3eadb58e4123912cb3a28ec222e42` |

## Diagnostics

_None._

## Assertion Results

| At (ms) | Variable | Operator | Expected | Actual | Evaluated At (ms) | Scan | Outcome |
| --- | --- | --- | --- | --- | --- | --- | --- |
| 0 | Line_RunCommand | Equals | false | false | 0 | 1 | PASS |
| 10 | Line_RunCommand | Equals | false | false | 10 | 2 | PASS |
| 10 | control_State01 | Equals | true | true | 10 | 2 | PASS |
| 20 | Line_RunCommand | Equals | true | true | 20 | 3 | PASS |
| 30 | control_State02 | Equals | true | true | 30 | 4 | PASS |
| 100 | Line_RunCommand | Equals | false | false | 100 | 11 | PASS |
| 110 | control_State01 | Equals | true | true | 110 | 12 | PASS |
| 120 | Line_RunCommand | Equals | true | true | 120 | 13 | PASS |
| 130 | control_State02 | Equals | true | true | 130 | 14 | PASS |
| 200 | Line_RunCommand | Equals | false | false | 200 | 21 | PASS |

## Final Values

| Variable | Value |
| --- | --- |
| control_Entered00 | false |
| control_Entered01 | false |
| control_Entered02 | false |
| control_Entered03 | false |
| control_Entered04 | true |
| control_Event00 | false |
| control_Event01 | false |
| control_Event02 | false |
| control_Event03 | false |
| control_Event04 | false |
| control_Event05 | false |
| control_Event06 | false |
| control_Event07 | true |
| control_Event08 | false |
| control_Event09 | false |
| control_Event10 | false |
| control_Event11 | false |
| control_Event12 | false |
| control_Event13 | false |
| control_Event14 | false |
| control_Event15 | false |
| control_Exited00 | false |
| control_Exited01 | false |
| control_Exited02 | true |
| control_Exited03 | false |
| control_Exited04 | false |
| control_Initialized | true |
| control_Next00 | false |
| control_Next01 | false |
| control_Next02 | false |
| control_Next03 | false |
| control_Next04 | true |
| control_Snapshot00 | false |
| control_Snapshot01 | false |
| control_Snapshot02 | true |
| control_Snapshot03 | false |
| control_Snapshot04 | false |
| control_State00 | false |
| control_State01 | false |
| control_State02 | false |
| control_State03 | false |
| control_State04 | true |
| control_TimerQ12 | false |
| control_Untimed00 | false |
| control_Untimed01 | false |
| control_Untimed02 | false |
| control_Untimed03 | false |
| control_Untimed04 | false |
| control_Untimed05 | false |
| control_Untimed06 | false |
| control_Untimed07 | true |
| control_Untimed08 | false |
| control_Untimed09 | false |
| control_Untimed10 | false |
| control_Untimed11 | false |
| control_Untimed13 | false |
| control_Untimed14 | false |
| control_Untimed15 | false |
| control_Valid | true |
| Line_AutoMode | false |
| Line_AutoRunActive | false |
| Line_EmergencyStopActive | false |
| Line_FaultIndicator | false |
| Line_FaultLatched | false |
| Line_FaultReset | false |
| Line_ManualJogCommand | false |
| Line_ManualMode | true |
| Line_OverloadFault | false |
| Line_OverloadTripped | false |
| Line_RunCommand | false |
| Line_RunFeedback | true |
| Line_StartButton | false |
| Line_StartTimeoutFault | false |
| Line_StopButton | false |
