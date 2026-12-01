(* ===================================================================================
   PLCmcp generated ST export - Omron Sysmac Studio (NJ/NX series)
   Project      : motor-start-stop - Offline motor start/stop example
   POU          : PROGRAM MotorStartStop - Start/stop latch (seal-in)
   Source IR    : program 'MotorStartStop', schema 1.0, 1 network(s)
   Target       : Sysmac Studio 1.x; CPU (not specified); firmware (not specified)
   Not produced : ladder grid, task configuration, I/O map, Sysmac project container (.smc2/.oem).
   Evidence: Generated + FormatChecked by PLCmcp's own ST text structure check only. NOT imported into Sysmac Studio, NOT compiled by the Sysmac compiler, NOT downloaded to a controller. 未验证：未导入 Sysmac Studio、未编译、未实机验证。
   =================================================================================== *)

PROGRAM MotorStartStop
VAR
    (* --- project variables (3) --- *)
    Start : BOOL; (* input; req REQ-RUN *)
    Stop : BOOL; (* input; req REQ-STOP *)
    Run : BOOL := FALSE; (* output; req REQ-RUN,REQ-STOP *)
END_VAR

(* ---------- N1: Start/stop latch ---------- *)
(* Seal-in: Run stays energised until the Stop contact opens. *)
(* requirements: REQ-RUN, REQ-STOP *)
Run := (Start OR Run) AND NOT Stop; (* Run output *)

END_PROGRAM

(* Evidence: Generated + FormatChecked by PLCmcp's own ST text structure check only. NOT imported into Sysmac Studio, NOT compiled by the Sysmac compiler, NOT downloaded to a controller. 未验证：未导入 Sysmac Studio、未编译、未实机验证。 *)
