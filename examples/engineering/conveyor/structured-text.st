PROGRAM MAIN
VAR_INPUT
    Line_AutoMode : BOOL;
    Line_EmergencyStopActive : BOOL;
    Line_FaultReset : BOOL;
    Line_ManualJogCommand : BOOL;
    Line_ManualMode : BOOL;
    Line_OverloadTripped : BOOL;
    Line_RunFeedback : BOOL;
    Line_StartButton : BOOL;
    Line_StopButton : BOOL;
END_VAR
VAR_OUTPUT
    Line_FaultIndicator : BOOL := FALSE;
    Line_RunCommand : BOOL := FALSE;
END_VAR
VAR
    Line_AutoRunActive : BOOL := FALSE;
    Line_FaultLatched : BOOL := FALSE;
    Line_OverloadFault : BOOL := FALSE;
    Line_StartTimeoutFault : BOOL := FALSE;
    control_Entered00 : BOOL := FALSE;
    control_Entered01 : BOOL := FALSE;
    control_Entered02 : BOOL := FALSE;
    control_Entered03 : BOOL := FALSE;
    control_Entered04 : BOOL := FALSE;
    control_Event00 : BOOL := FALSE;
    control_Event01 : BOOL := FALSE;
    control_Event02 : BOOL := FALSE;
    control_Event03 : BOOL := FALSE;
    control_Event04 : BOOL := FALSE;
    control_Event05 : BOOL := FALSE;
    control_Event06 : BOOL := FALSE;
    control_Event07 : BOOL := FALSE;
    control_Event08 : BOOL := FALSE;
    control_Event09 : BOOL := FALSE;
    control_Event10 : BOOL := FALSE;
    control_Event11 : BOOL := FALSE;
    control_Event12 : BOOL := FALSE;
    control_Event13 : BOOL := FALSE;
    control_Event14 : BOOL := FALSE;
    control_Event15 : BOOL := FALSE;
    control_Exited00 : BOOL := FALSE;
    control_Exited01 : BOOL := FALSE;
    control_Exited02 : BOOL := FALSE;
    control_Exited03 : BOOL := FALSE;
    control_Exited04 : BOOL := FALSE;
    control_Initialized : BOOL := FALSE;
    control_Next00 : BOOL := FALSE;
    control_Next01 : BOOL := FALSE;
    control_Next02 : BOOL := FALSE;
    control_Next03 : BOOL := FALSE;
    control_Next04 : BOOL := FALSE;
    control_Snapshot00 : BOOL := FALSE;
    control_Snapshot01 : BOOL := FALSE;
    control_Snapshot02 : BOOL := FALSE;
    control_Snapshot03 : BOOL := FALSE;
    control_Snapshot04 : BOOL := FALSE;
    control_State00 : BOOL := FALSE;
    control_State01 : BOOL := FALSE;
    control_State02 : BOOL := FALSE;
    control_State03 : BOOL := FALSE;
    control_State04 : BOOL := FALSE;
    control_TimerQ12 : BOOL := FALSE;
    control_Untimed00 : BOOL := FALSE;
    control_Untimed01 : BOOL := FALSE;
    control_Untimed02 : BOOL := FALSE;
    control_Untimed03 : BOOL := FALSE;
    control_Untimed04 : BOOL := FALSE;
    control_Untimed05 : BOOL := FALSE;
    control_Untimed06 : BOOL := FALSE;
    control_Untimed07 : BOOL := FALSE;
    control_Untimed08 : BOOL := FALSE;
    control_Untimed09 : BOOL := FALSE;
    control_Untimed10 : BOOL := FALSE;
    control_Untimed11 : BOOL := FALSE;
    control_Untimed13 : BOOL := FALSE;
    control_Untimed14 : BOOL := FALSE;
    control_Untimed15 : BOOL := FALSE;
    control_Valid : BOOL := FALSE;
END_VAR
VAR
    control_Timer12 : TON;
END_VAR

(* N001: Check one-hot state image *)
control_Valid := (control_State00 OR control_State01 OR control_State02 OR control_State03 OR control_State04) AND (NOT control_State00 OR NOT control_State01) AND (NOT control_State00 OR NOT control_State02) AND (NOT control_State00 OR NOT control_State03) AND (NOT control_State00 OR NOT control_State04) AND (NOT control_State01 OR NOT control_State02) AND (NOT control_State01 OR NOT control_State03) AND (NOT control_State01 OR NOT control_State04) AND (NOT control_State02 OR NOT control_State03) AND (NOT control_State02 OR NOT control_State04) AND (NOT control_State03 OR NOT control_State04);
(* N002: Snapshot state Fault *)
control_Snapshot00 := control_Initialized AND control_Valid AND control_State00;
(* N003: Snapshot state Idle *)
control_Snapshot01 := NOT control_Initialized OR NOT control_Valid OR control_Initialized AND control_Valid AND control_State01;
(* N004: Snapshot state Running *)
control_Snapshot02 := control_Initialized AND control_Valid AND control_State02;
(* N005: Snapshot state Starting *)
control_Snapshot03 := control_Initialized AND control_Valid AND control_State03;
(* N006: Snapshot state Stopping *)
control_Snapshot04 := control_Initialized AND control_Valid AND control_State04;
(* N007: Select untimed candidate TR-ConveyorMotor-FAULT-TO-IDLE *)
control_Untimed00 := control_Initialized AND control_Valid AND control_Snapshot00 AND Line_FaultReset AND NOT Line_OverloadTripped AND NOT Line_EmergencyStopActive AND NOT Line_RunFeedback AND NOT Line_StartButton AND NOT Line_ManualJogCommand AND (Line_AutoMode AND NOT Line_ManualMode OR Line_ManualMode AND NOT Line_AutoMode) AND (NOT control_Initialized OR control_Initialized);
(* N008: Select untimed candidate TR-ConveyorMotor-IDLE-TO-FAULT-OVERLOAD *)
control_Untimed01 := control_Initialized AND control_Valid AND control_Snapshot01 AND Line_OverloadTripped AND (NOT control_Initialized OR control_Initialized);
(* N009: Select untimed candidate TR-ConveyorMotor-IDLE-TO-FAULT-INTERLOCK *)
control_Untimed02 := control_Initialized AND control_Valid AND control_Snapshot01 AND Line_EmergencyStopActive AND NOT control_Untimed01;
(* N010: Select untimed candidate TR-ConveyorMotor-IDLE-TO-STARTING-AUTO *)
control_Untimed03 := control_Initialized AND control_Valid AND control_Snapshot01 AND Line_AutoMode AND NOT Line_ManualMode AND Line_StartButton AND NOT Line_FaultLatched AND NOT Line_StopButton AND NOT Line_OverloadTripped AND NOT Line_EmergencyStopActive AND NOT control_Untimed01 AND NOT control_Untimed02;
(* N011: Select untimed candidate TR-ConveyorMotor-IDLE-TO-STARTING-MANUAL *)
control_Untimed04 := control_Initialized AND control_Valid AND control_Snapshot01 AND Line_ManualMode AND NOT Line_AutoMode AND Line_ManualJogCommand AND NOT Line_FaultLatched AND NOT Line_StopButton AND NOT Line_OverloadTripped AND NOT Line_EmergencyStopActive AND NOT control_Untimed01 AND NOT control_Untimed02 AND NOT control_Untimed03;
(* N012: Select untimed candidate TR-ConveyorMotor-RUNNING-TO-FAULT-OVERLOAD *)
control_Untimed05 := control_Initialized AND control_Valid AND control_Snapshot02 AND Line_OverloadTripped AND (NOT control_Initialized OR control_Initialized);
(* N013: Select untimed candidate TR-ConveyorMotor-RUNNING-TO-FAULT-INTERLOCK *)
control_Untimed06 := control_Initialized AND control_Valid AND control_Snapshot02 AND (Line_EmergencyStopActive OR NOT Line_RunFeedback AND NOT Line_StopButton AND (NOT Line_AutoRunActive OR Line_AutoMode AND NOT Line_ManualMode) AND (Line_AutoRunActive OR Line_ManualMode AND NOT Line_AutoMode AND Line_ManualJogCommand)) AND NOT control_Untimed05;
(* N014: Select untimed candidate TR-ConveyorMotor-RUNNING-TO-STOPPING *)
control_Untimed07 := control_Initialized AND control_Valid AND control_Snapshot02 AND (Line_StopButton OR Line_AutoRunActive AND (NOT Line_AutoMode OR Line_ManualMode) OR NOT Line_AutoRunActive AND (NOT Line_ManualMode OR Line_AutoMode OR NOT Line_ManualJogCommand)) AND NOT control_Untimed05 AND NOT control_Untimed06;
(* N015: Select untimed candidate TR-ConveyorMotor-STARTING-TO-FAULT-OVERLOAD *)
control_Untimed08 := control_Initialized AND control_Valid AND control_Snapshot03 AND Line_OverloadTripped AND (NOT control_Initialized OR control_Initialized);
(* N016: Select untimed candidate TR-ConveyorMotor-STARTING-TO-FAULT-INTERLOCK *)
control_Untimed09 := control_Initialized AND control_Valid AND control_Snapshot03 AND Line_EmergencyStopActive AND NOT control_Untimed08;
(* N017: Select untimed candidate TR-ConveyorMotor-STARTING-TO-STOPPING *)
control_Untimed10 := control_Initialized AND control_Valid AND control_Snapshot03 AND (Line_StopButton OR Line_AutoRunActive AND (NOT Line_AutoMode OR Line_ManualMode) OR NOT Line_AutoRunActive AND (NOT Line_ManualMode OR Line_AutoMode OR NOT Line_ManualJogCommand)) AND NOT control_Untimed08 AND NOT control_Untimed09;
(* N018: Select untimed candidate TR-ConveyorMotor-STARTING-TO-RUNNING *)
control_Untimed11 := control_Initialized AND control_Valid AND control_Snapshot03 AND Line_RunFeedback AND NOT control_Untimed08 AND NOT control_Untimed09 AND NOT control_Untimed10;
(* N019: Select untimed candidate TR-ConveyorMotor-STOPPING-TO-FAULT-OVERLOAD *)
control_Untimed13 := control_Initialized AND control_Valid AND control_Snapshot04 AND Line_OverloadTripped AND (NOT control_Initialized OR control_Initialized);
(* N020: Select untimed candidate TR-ConveyorMotor-STOPPING-TO-FAULT-INTERLOCK *)
control_Untimed14 := control_Initialized AND control_Valid AND control_Snapshot04 AND Line_EmergencyStopActive AND NOT control_Untimed13;
(* N021: Select untimed candidate TR-ConveyorMotor-STOPPING-TO-IDLE *)
control_Untimed15 := control_Initialized AND control_Valid AND control_Snapshot04 AND NOT Line_RunFeedback AND NOT control_Untimed13 AND NOT control_Untimed14;
(* N022: Time transition TR-ConveyorMotor-STARTING-TO-FAULT-TIMEOUT *)
control_Timer12(IN := (control_Initialized AND control_Valid AND control_Snapshot03 AND NOT control_Untimed08 AND NOT control_Untimed09 AND NOT control_Untimed10 AND NOT control_Untimed11 OR control_Untimed03 OR control_Untimed04) AND NOT Line_RunFeedback, PT := T#2000ms);
control_TimerQ12 := control_Timer12.Q;
(* N023: Select transition TR-ConveyorMotor-FAULT-TO-IDLE *)
control_Event00 := control_Initialized AND control_Valid AND control_Snapshot00 AND control_Untimed00 AND (NOT control_Initialized OR control_Initialized);
(* N024: Select transition TR-ConveyorMotor-IDLE-TO-FAULT-OVERLOAD *)
control_Event01 := control_Initialized AND control_Valid AND control_Snapshot01 AND control_Untimed01 AND (NOT control_Initialized OR control_Initialized);
(* N025: Select transition TR-ConveyorMotor-IDLE-TO-FAULT-INTERLOCK *)
control_Event02 := control_Initialized AND control_Valid AND control_Snapshot01 AND control_Untimed02 AND NOT control_Event01;
(* N026: Select transition TR-ConveyorMotor-IDLE-TO-STARTING-AUTO *)
control_Event03 := control_Initialized AND control_Valid AND control_Snapshot01 AND control_Untimed03 AND NOT control_Event01 AND NOT control_Event02;
(* N027: Select transition TR-ConveyorMotor-IDLE-TO-STARTING-MANUAL *)
control_Event04 := control_Initialized AND control_Valid AND control_Snapshot01 AND control_Untimed04 AND NOT control_Event01 AND NOT control_Event02 AND NOT control_Event03;
(* N028: Select transition TR-ConveyorMotor-RUNNING-TO-FAULT-OVERLOAD *)
control_Event05 := control_Initialized AND control_Valid AND control_Snapshot02 AND control_Untimed05 AND (NOT control_Initialized OR control_Initialized);
(* N029: Select transition TR-ConveyorMotor-RUNNING-TO-FAULT-INTERLOCK *)
control_Event06 := control_Initialized AND control_Valid AND control_Snapshot02 AND control_Untimed06 AND NOT control_Event05;
(* N030: Select transition TR-ConveyorMotor-RUNNING-TO-STOPPING *)
control_Event07 := control_Initialized AND control_Valid AND control_Snapshot02 AND control_Untimed07 AND NOT control_Event05 AND NOT control_Event06;
(* N031: Select transition TR-ConveyorMotor-STARTING-TO-FAULT-OVERLOAD *)
control_Event08 := control_Initialized AND control_Valid AND control_Snapshot03 AND control_Untimed08 AND (NOT control_Initialized OR control_Initialized);
(* N032: Select transition TR-ConveyorMotor-STARTING-TO-FAULT-INTERLOCK *)
control_Event09 := control_Initialized AND control_Valid AND control_Snapshot03 AND control_Untimed09 AND NOT control_Event08;
(* N033: Select transition TR-ConveyorMotor-STARTING-TO-STOPPING *)
control_Event10 := control_Initialized AND control_Valid AND control_Snapshot03 AND control_Untimed10 AND NOT control_Event08 AND NOT control_Event09;
(* N034: Select transition TR-ConveyorMotor-STARTING-TO-RUNNING *)
control_Event11 := control_Initialized AND control_Valid AND control_Snapshot03 AND control_Untimed11 AND NOT control_Event08 AND NOT control_Event09 AND NOT control_Event10;
(* N035: Select transition TR-ConveyorMotor-STARTING-TO-FAULT-TIMEOUT *)
control_Event12 := control_Initialized AND control_Valid AND control_Snapshot03 AND control_TimerQ12 AND NOT control_Event08 AND NOT control_Event09 AND NOT control_Event10 AND NOT control_Event11;
(* N036: Select transition TR-ConveyorMotor-STOPPING-TO-FAULT-OVERLOAD *)
control_Event13 := control_Initialized AND control_Valid AND control_Snapshot04 AND control_Untimed13 AND (NOT control_Initialized OR control_Initialized);
(* N037: Select transition TR-ConveyorMotor-STOPPING-TO-FAULT-INTERLOCK *)
control_Event14 := control_Initialized AND control_Valid AND control_Snapshot04 AND control_Untimed14 AND NOT control_Event13;
(* N038: Select transition TR-ConveyorMotor-STOPPING-TO-IDLE *)
control_Event15 := control_Initialized AND control_Valid AND control_Snapshot04 AND control_Untimed15 AND NOT control_Event13 AND NOT control_Event14;
(* N039: Capture exit event Fault *)
control_Exited00 := control_Event00;
(* N040: Capture entry event Fault *)
control_Entered00 := control_Event01 OR control_Event02 OR control_Event05 OR control_Event06 OR control_Event08 OR control_Event09 OR control_Event12 OR control_Event13 OR control_Event14;
(* N041: Compute next state Fault *)
control_Next00 := control_Snapshot00 AND NOT control_Event00 OR control_Event01 OR control_Event02 OR control_Event05 OR control_Event06 OR control_Event08 OR control_Event09 OR control_Event12 OR control_Event13 OR control_Event14;
(* N042: Capture exit event Idle *)
control_Exited01 := control_Event01 OR control_Event02 OR control_Event03 OR control_Event04;
(* N043: Capture entry event Idle *)
control_Entered01 := control_Event00 OR control_Event15;
(* N044: Compute next state Idle *)
control_Next01 := control_Snapshot01 AND NOT control_Event01 AND NOT control_Event02 AND NOT control_Event03 AND NOT control_Event04 OR control_Event00 OR control_Event15;
(* N045: Capture exit event Running *)
control_Exited02 := control_Event05 OR control_Event06 OR control_Event07;
(* N046: Capture entry event Running *)
control_Entered02 := control_Event11;
(* N047: Compute next state Running *)
control_Next02 := control_Snapshot02 AND NOT control_Event05 AND NOT control_Event06 AND NOT control_Event07 OR control_Event11;
(* N048: Capture exit event Starting *)
control_Exited03 := control_Event08 OR control_Event09 OR control_Event10 OR control_Event11 OR control_Event12;
(* N049: Capture entry event Starting *)
control_Entered03 := control_Event03 OR control_Event04;
(* N050: Compute next state Starting *)
control_Next03 := control_Snapshot03 AND NOT control_Event08 AND NOT control_Event09 AND NOT control_Event10 AND NOT control_Event11 AND NOT control_Event12 OR control_Event03 OR control_Event04;
(* N051: Capture exit event Stopping *)
control_Exited04 := control_Event13 OR control_Event14 OR control_Event15;
(* N052: Capture entry event Stopping *)
control_Entered04 := control_Event07 OR control_Event10;
(* N053: Compute next state Stopping *)
control_Next04 := control_Snapshot04 AND NOT control_Event13 AND NOT control_Event14 AND NOT control_Event15 OR control_Event07 OR control_Event10;
(* N054: Apply actions for Line_AutoRunActive *)
Line_AutoRunActive := NOT control_Entered01 AND NOT control_Event04 AND (control_Event03 OR NOT control_Event03 AND control_Initialized AND control_Valid AND Line_AutoRunActive);
(* N055: Apply actions for Line_FaultIndicator *)
Line_FaultIndicator := NOT control_Entered01 AND (control_Entered00 OR NOT control_Entered00 AND control_Initialized AND control_Valid AND Line_FaultIndicator);
(* N056: Apply actions for Line_FaultLatched *)
Line_FaultLatched := NOT control_Entered01 AND (control_Entered00 OR NOT control_Entered00 AND control_Initialized AND control_Valid AND Line_FaultLatched);
(* N057: Apply actions for Line_OverloadFault *)
Line_OverloadFault := NOT control_Entered01 AND (control_Event13 OR NOT control_Event13 AND (control_Event08 OR NOT control_Event08 AND (control_Event05 OR NOT control_Event05 AND (control_Event01 OR NOT control_Event01 AND control_Initialized AND control_Valid AND Line_OverloadFault))));
(* N058: Apply actions for Line_RunCommand *)
Line_RunCommand := NOT control_Next04 AND (control_Next03 OR NOT control_Next03 AND (control_Next02 OR NOT control_Next02 AND NOT control_Next01 AND NOT control_Next00 AND NOT control_Entered01 AND NOT control_Entered00 AND control_Initialized AND control_Valid AND Line_RunCommand));
(* N059: Apply actions for Line_StartTimeoutFault *)
Line_StartTimeoutFault := NOT control_Entered01 AND (control_Event12 OR NOT control_Event12 AND control_Initialized AND control_Valid AND Line_StartTimeoutFault);
(* N060: Commit state Fault *)
control_State00 := control_Next00;
(* N061: Commit state Idle *)
control_State01 := control_Next01;
(* N062: Commit state Running *)
control_State02 := control_Next02;
(* N063: Commit state Starting *)
control_State03 := control_Next03;
(* N064: Commit state Stopping *)
control_State04 := control_Next04;
(* N065: Finish non-retained state initialization *)
control_Initialized := control_Initialized OR NOT control_Initialized;
END_PROGRAM
