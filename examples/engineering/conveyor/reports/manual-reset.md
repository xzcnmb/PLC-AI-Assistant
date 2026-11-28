# Level 1 Simulation Report

> **Scope Disclaimer:** Level 1 simulation evaluates a bounded Boolean Ladder IR subset only. It supports bounded TON, TOF, and TP timer subsets plus Boolean-Q-only CTU; CTD/CTUD, numeric counter values, edge contacts, analog/math blocks, state-machine execution, and vendor-specific instructions remain unsupported. This is not a vendor IDE compilation and does not establish behavioral equivalence with a vendor CPU or physical PLC.

## Summary

| Field | Value |
| --- | --- |
| Scenario ID | manual-reset |
| Program ID | MAIN |
| Overall Status | PASSED |
| Scan Count | 17 |
| Cycle (ms) | 10 |
| Horizon (ms) | 160 |
| Assertions | 11/11 passed (0 failed) |
| Diagnostics | 0 total (0 error(s), 0 warning(s)) |

## Evidence Hashes

| Artifact | SHA-256 |
| --- | --- |
| Program IR | `b50c6aa9b95e651c78c24e534ab6f76a36ab5c00a3f6fde1d7e1bede8025b1bb` |
| Verification Scenario | `8250e4cd28769a00848c6d2561fbb7b7b80af8ccaec6dc47d6b8ca44932dabc8` |
| Simulation Trace | `e9a95e25aaac8a050f7f8ddf3ec0d1f18e49fb8f86867132b3666e11593ed892` |

## Diagnostics

_None._

## Assertion Results

| At (ms) | Variable | Operator | Expected | Actual | Evaluated At (ms) | Scan | Outcome |
| --- | --- | --- | --- | --- | --- | --- | --- |
| 110 | control_State00 | Equals | true | true | 110 | 12 | PASS |
| 110 | Line_RunCommand | Equals | false | false | 110 | 12 | PASS |
| 120 | control_State00 | Equals | true | true | 120 | 13 | PASS |
| 120 | Line_FaultLatched | Equals | true | true | 120 | 13 | PASS |
| 140 | control_State01 | Equals | true | true | 140 | 15 | PASS |
| 140 | Line_RunCommand | Equals | false | false | 140 | 15 | PASS |
| 140 | Line_FaultLatched | Equals | false | false | 140 | 15 | PASS |
| 140 | Line_OverloadFault | Equals | false | false | 140 | 15 | PASS |
| 140 | Line_StartTimeoutFault | Equals | false | false | 140 | 15 | PASS |
| 150 | Line_RunCommand | Equals | true | true | 150 | 16 | PASS |
| 160 | control_State02 | Equals | true | true | 160 | 17 | PASS |

## Final Values

| Variable | Value |
| --- | --- |
| control_Entered00 | false |
| control_Entered01 | false |
| control_Entered02 | true |
| control_Entered03 | false |
| control_Entered04 | false |
| control_Event00 | false |
| control_Event01 | false |
| control_Event02 | false |
| control_Event03 | false |
| control_Event04 | false |
| control_Event05 | false |
| control_Event06 | false |
| control_Event07 | false |
| control_Event08 | false |
| control_Event09 | false |
| control_Event10 | false |
| control_Event11 | true |
| control_Event12 | false |
| control_Event13 | false |
| control_Event14 | false |
| control_Event15 | false |
| control_Exited00 | false |
| control_Exited01 | false |
| control_Exited02 | false |
| control_Exited03 | true |
| control_Exited04 | false |
| control_Initialized | true |
| control_Next00 | false |
| control_Next01 | false |
| control_Next02 | true |
| control_Next03 | false |
| control_Next04 | false |
| control_Snapshot00 | false |
| control_Snapshot01 | false |
| control_Snapshot02 | false |
| control_Snapshot03 | true |
| control_Snapshot04 | false |
| control_State00 | false |
| control_State01 | false |
| control_State02 | true |
| control_State03 | false |
| control_State04 | false |
| control_TimerQ12 | false |
| control_Untimed00 | false |
| control_Untimed01 | false |
| control_Untimed02 | false |
| control_Untimed03 | false |
| control_Untimed04 | false |
| control_Untimed05 | false |
| control_Untimed06 | false |
| control_Untimed07 | false |
| control_Untimed08 | false |
| control_Untimed09 | false |
| control_Untimed10 | false |
| control_Untimed11 | true |
| control_Untimed13 | false |
| control_Untimed14 | false |
| control_Untimed15 | false |
| control_Valid | true |
| Line_AutoMode | true |
| Line_AutoRunActive | true |
| Line_EmergencyStopActive | false |
| Line_FaultIndicator | false |
| Line_FaultLatched | false |
| Line_FaultReset | false |
| Line_ManualJogCommand | false |
| Line_ManualMode | false |
| Line_OverloadFault | false |
| Line_OverloadTripped | false |
| Line_RunCommand | true |
| Line_RunFeedback | true |
| Line_StartButton | false |
| Line_StartTimeoutFault | false |
| Line_StopButton | false |
