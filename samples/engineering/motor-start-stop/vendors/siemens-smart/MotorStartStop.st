// ============================================================================
// PLCmcp  S7-200 SMART  structured-text REVIEW listing
// NOT a STEP 7-Micro/WIN SMART import format: the vendor IDE edits LAD/FBD/STL.
// This file exists for review, diffing and design sign-off only.
// Project      : motor-start-stop — Offline motor start/stop example
// Program      : MotorStartStop — Start/stop latch (seal-in)
// Target       : STEP 7-Micro/WIN SMART V2.x
// Hardware     : (CPU unspecified)
// Evidence     : Generated only. Not imported, not compiled, not downloaded.
// Offline generation only. No vendor IDE or PLC was available on the machine that produced this report; output has not been imported, compiled or run. 未验证：未导入、未编译、未实机验证。
// ============================================================================

VAR_GLOBAL
  Start : BOOL;  // I0.0 — Input
  Stop : BOOL;  // I0.1 — Input
  Run : BOOL;  // Q0.0 — Output
END_VAR

(* ---- Network 1: Start/stop latch — Seal-in: Run stays energised until the Stop contact opens. ---- *)
  Run := (Start OR Run) AND NOT Stop;  // Q0.0 := (network N1)

