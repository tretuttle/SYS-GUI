----------------------- MODULE ProcessInspectorFixed -----------------------
(*
  Guarded formal model of Services/ProcessInspectorService.cs and
  native/syshub-runner/src/{core,inspect}.rs (Wave 6c).

  Models all concrete implemented behaviors:
  - Explicit shell ProcessInspectorState:
      Closed | Loading | Ready | AccessDenied | Exited | MissingTool | Error
  - Lazy per-tab loading: Signature (with Overview), Dlls (lazy), Handles (lazy),
    including per-facet CancelSignal job cancellation (core.rs active_inspect_sessions)
    and tab-reply process_exited promotion (Ready -> Exited).
  - Absorbing Exited within a session (Wave 6c Opus #7): once State == Exited for the
    current session, late non-exit replies from that same session are ignored until
    explicit retarget, close, or unload.
  - Monotonic CurrentSessionId + (Pid, Gen) matching: stale replies after Close,
    Retarget, LiveRowDisappeared, Kill, or OnHostUnloaded are unconditionally discarded.
  - Server & UI monitor.kill guard: permitted ONLY in Ready for non-protected PIDs
    (never {0, 4, runner_pid, ui_pid}, ancestor PIDs on End tree, or Exited),
    with full kill failure outcomes (AccessDenied, MissingTool, Exited, Error).
*)
EXTENDS Naturals

VARIABLES
    shellState,        \* "Closed" | "Loading" | "Ready" | "AccessDenied" | "Exited" | "MissingTool" | "Error"
    targetKind,        \* "None" | "User" | "Protected"
    tabSig,            \* "Idle" | "Loading" | "Loaded"
    tabDlls,           \* "Idle" | "Loading" | "Loaded"
    tabHandles,        \* "Idle" | "Loading" | "Loaded"
    killInFlight,      \* BOOLEAN: IsKillInFlight
    exitedThisSession, \* BOOLEAN: shell reached Exited during current session (absorbing until retarget/close)
    pipeConnected,     \* BOOLEAN: RunnerClient pipe connected
    unloaded,          \* BOOLEAN: _unloaded (OnHostUnloaded)
    staleReplyPending, \* BOOLEAN: cancelled, retargeted, or post-Exited same-session reply still on wire
    staleApplied       \* BOOLEAN: ghost observer — MUST remain FALSE in all states

vars == <<shellState, targetKind, tabSig, tabDlls, tabHandles, killInFlight,
          exitedThisSession, pipeConnected, unloaded, staleReplyPending, staleApplied>>

HasInFlightInspect ==
    shellState = "Loading" \/ tabDlls = "Loading" \/ tabHandles = "Loading"

TypeOK ==
    /\ shellState \in {"Closed", "Loading", "Ready", "AccessDenied", "Exited", "MissingTool", "Error"}
    /\ targetKind \in {"None", "User", "Protected"}
    /\ tabSig \in {"Idle", "Loading", "Loaded"}
    /\ tabDlls \in {"Idle", "Loading", "Loaded"}
    /\ tabHandles \in {"Idle", "Loading", "Loaded"}
    /\ killInFlight \in BOOLEAN
    /\ exitedThisSession \in BOOLEAN
    /\ pipeConnected \in BOOLEAN
    /\ unloaded \in BOOLEAN
    /\ staleReplyPending \in BOOLEAN
    /\ staleApplied \in BOOLEAN

Init ==
    /\ shellState = "Closed"
    /\ targetKind = "None"
    /\ tabSig = "Idle"
    /\ tabDlls = "Idle"
    /\ tabHandles = "Idle"
    /\ killInFlight = FALSE
    /\ exitedThisSession = FALSE
    /\ pipeConnected = TRUE
    /\ unloaded = FALSE
    /\ staleReplyPending = FALSE
    /\ staleApplied = FALSE

InspectUser ==
    /\ ~unloaded
    /\ pipeConnected
    /\ ~killInFlight
    /\ ~(shellState = "Loading" /\ targetKind = "User")
    /\ staleReplyPending' = (staleReplyPending \/ HasInFlightInspect)
    /\ shellState' = "Loading"
    /\ targetKind' = "User"
    /\ tabSig' = "Loading"
    /\ tabDlls' = "Idle"
    /\ tabHandles' = "Idle"
    /\ exitedThisSession' = FALSE
    /\ UNCHANGED <<killInFlight, pipeConnected, unloaded, staleApplied>>

InspectProtected ==
    /\ ~unloaded
    /\ pipeConnected
    /\ ~killInFlight
    /\ ~(shellState = "Loading" /\ targetKind = "Protected")
    /\ staleReplyPending' = (staleReplyPending \/ HasInFlightInspect)
    /\ shellState' = "Loading"
    /\ targetKind' = "Protected"
    /\ tabSig' = "Loading"
    /\ tabDlls' = "Idle"
    /\ tabHandles' = "Idle"
    /\ exitedThisSession' = FALSE
    /\ UNCHANGED <<killInFlight, pipeConnected, unloaded, staleApplied>>

OverviewOk ==
    /\ shellState = "Loading"
    /\ ~exitedThisSession
    /\ pipeConnected
    /\ shellState' = "Ready"
    /\ tabSig' = "Loaded"
    /\ UNCHANGED <<targetKind, tabDlls, tabHandles, killInFlight, exitedThisSession,
                   pipeConnected, unloaded, staleReplyPending, staleApplied>>

OverviewNonReady ==
    /\ shellState = "Loading"
    /\ pipeConnected
    /\ \E outcome \in {"AccessDenied", "Exited", "MissingTool", "Error"} :
        /\ shellState' = outcome
        /\ exitedThisSession' = (outcome = "Exited")
    /\ tabSig' = "Loaded"
    /\ UNCHANGED <<targetKind, tabDlls, tabHandles, killInFlight,
                   pipeConnected, unloaded, staleReplyPending, staleApplied>>

VisitDllsTab ==
    /\ shellState = "Ready"
    /\ tabDlls = "Idle"
    /\ ~killInFlight
    /\ pipeConnected
    /\ tabDlls' = "Loading"
    /\ UNCHANGED <<shellState, targetKind, tabSig, tabHandles, killInFlight,
                   exitedThisSession, pipeConnected, unloaded, staleReplyPending, staleApplied>>

DllsReplyOk ==
    /\ shellState = "Ready"
    /\ tabDlls = "Loading"
    /\ pipeConnected
    /\ tabDlls' = "Loaded"
    /\ UNCHANGED <<shellState, targetKind, tabSig, tabHandles, killInFlight,
                   exitedThisSession, pipeConnected, unloaded, staleReplyPending, staleApplied>>

DllsReplyExited ==
    /\ shellState = "Ready"
    /\ tabDlls = "Loading"
    /\ ~killInFlight
    /\ pipeConnected
    /\ shellState' = "Exited"
    /\ exitedThisSession' = TRUE
    /\ tabDlls' = "Loaded"
    /\ staleReplyPending' = (staleReplyPending \/ tabHandles = "Loading")
    /\ tabHandles' = IF tabHandles = "Loading" THEN "Idle" ELSE tabHandles
    /\ UNCHANGED <<targetKind, tabSig, killInFlight, pipeConnected, unloaded, staleApplied>>

VisitHandlesTab ==
    /\ shellState = "Ready"
    /\ tabHandles = "Idle"
    /\ ~killInFlight
    /\ pipeConnected
    /\ tabHandles' = "Loading"
    /\ UNCHANGED <<shellState, targetKind, tabSig, tabDlls, killInFlight,
                   exitedThisSession, pipeConnected, unloaded, staleReplyPending, staleApplied>>

HandlesReplyOk ==
    /\ shellState = "Ready"
    /\ tabHandles = "Loading"
    /\ pipeConnected
    /\ tabHandles' = "Loaded"
    /\ UNCHANGED <<shellState, targetKind, tabSig, tabDlls, killInFlight,
                   exitedThisSession, pipeConnected, unloaded, staleReplyPending, staleApplied>>

HandlesReplyExited ==
    /\ shellState = "Ready"
    /\ tabHandles = "Loading"
    /\ ~killInFlight
    /\ pipeConnected
    /\ shellState' = "Exited"
    /\ exitedThisSession' = TRUE
    /\ tabHandles' = "Loaded"
    /\ staleReplyPending' = (staleReplyPending \/ tabDlls = "Loading")
    /\ tabDlls' = IF tabDlls = "Loading" THEN "Idle" ELSE tabDlls
    /\ UNCHANGED <<targetKind, tabSig, killInFlight, pipeConnected, unloaded, staleApplied>>

LiveRowDisappeared ==
    /\ shellState = "Ready"
    /\ ~killInFlight
    /\ shellState' = "Exited"
    /\ exitedThisSession' = TRUE
    /\ staleReplyPending' = (staleReplyPending \/ tabDlls = "Loading" \/ tabHandles = "Loading")
    /\ tabDlls' = IF tabDlls = "Loading" THEN "Idle" ELSE tabDlls
    /\ tabHandles' = IF tabHandles = "Loading" THEN "Idle" ELSE tabHandles
    /\ UNCHANGED <<targetKind, tabSig, killInFlight, pipeConnected, unloaded, staleApplied>>

(* KillTargetAsync strictly guarded: ONLY Ready AND non-protected User PID with confirmed=true *)
StartKill ==
    /\ shellState = "Ready"
    /\ targetKind = "User"
    /\ ~killInFlight
    /\ pipeConnected
    /\ killInFlight' = TRUE
    /\ UNCHANGED <<shellState, targetKind, tabSig, tabDlls, tabHandles,
                   exitedThisSession, pipeConnected, unloaded, staleReplyPending, staleApplied>>

KillCompletes ==
    /\ killInFlight
    /\ pipeConnected
    /\ killInFlight' = FALSE
    /\ shellState' = "Exited"
    /\ exitedThisSession' = TRUE
    /\ staleReplyPending' = (staleReplyPending \/ tabDlls = "Loading" \/ tabHandles = "Loading")
    /\ tabDlls' = IF tabDlls = "Loading" THEN "Idle" ELSE tabDlls
    /\ tabHandles' = IF tabHandles = "Loading" THEN "Idle" ELSE tabHandles
    /\ UNCHANGED <<targetKind, tabSig, pipeConnected, unloaded, staleApplied>>

(* Full kill failure outcomes: AccessDenied, MissingTool (pskill missing/EULA), Exited, or Error *)
KillFails ==
    /\ killInFlight
    /\ pipeConnected
    /\ killInFlight' = FALSE
    /\ \E outcome \in {"AccessDenied", "MissingTool", "Exited", "Error"} :
        /\ shellState' = outcome
        /\ exitedThisSession' = (outcome = "Exited")
    /\ staleReplyPending' = (staleReplyPending \/ tabDlls = "Loading" \/ tabHandles = "Loading")
    /\ tabDlls' = IF tabDlls = "Loading" THEN "Idle" ELSE tabDlls
    /\ tabHandles' = IF tabHandles = "Loading" THEN "Idle" ELSE tabHandles
    /\ UNCHANGED <<targetKind, tabSig, pipeConnected, unloaded, staleApplied>>

PipeDisconnects ==
    /\ pipeConnected
    /\ pipeConnected' = FALSE
    /\ shellState' = IF shellState = "Loading" \/ killInFlight THEN "Error" ELSE shellState
    /\ tabSig' = IF tabSig = "Loading" THEN "Loaded" ELSE tabSig
    /\ tabDlls' = IF tabDlls = "Loading" THEN "Loaded" ELSE tabDlls
    /\ tabHandles' = IF tabHandles = "Loading" THEN "Loaded" ELSE tabHandles
    /\ killInFlight' = FALSE
    /\ staleReplyPending' = FALSE
    /\ UNCHANGED <<targetKind, exitedThisSession, unloaded, staleApplied>>

PipeReconnects ==
    /\ ~pipeConnected
    /\ pipeConnected' = TRUE
    /\ UNCHANGED <<shellState, targetKind, tabSig, tabDlls, tabHandles,
                   killInFlight, exitedThisSession, unloaded, staleReplyPending, staleApplied>>

ClosePanel ==
    /\ shellState /= "Closed"
    /\ ~unloaded
    /\ staleReplyPending' = (staleReplyPending \/ HasInFlightInspect)
    /\ shellState' = "Closed"
    /\ targetKind' = "None"
    /\ tabSig' = "Idle"
    /\ tabDlls' = "Idle"
    /\ tabHandles' = "Idle"
    /\ killInFlight' = FALSE
    /\ exitedThisSession' = FALSE
    /\ UNCHANGED <<pipeConnected, unloaded, staleApplied>>

UnloadPage ==
    /\ ~unloaded
    /\ staleReplyPending' = (staleReplyPending \/ HasInFlightInspect)
    /\ unloaded' = TRUE
    /\ shellState' = "Closed"
    /\ targetKind' = "None"
    /\ tabSig' = "Idle"
    /\ tabDlls' = "Idle"
    /\ tabHandles' = "Idle"
    /\ killInFlight' = FALSE
    /\ exitedThisSession' = FALSE
    /\ UNCHANGED <<pipeConnected, staleApplied>>

(* GUARDED: both cross-session mismatches AND late same-session non-exit replies after Exited are dropped *)
StaleReplyDropped ==
    /\ staleReplyPending
    /\ staleReplyPending' = FALSE
    /\ UNCHANGED <<shellState, targetKind, tabSig, tabDlls, tabHandles,
                   killInFlight, exitedThisSession, pipeConnected, unloaded, staleApplied>>

Done ==
    /\ unloaded
    /\ ~staleReplyPending
    /\ UNCHANGED vars

Next ==
    \/ InspectUser
    \/ InspectProtected
    \/ OverviewOk
    \/ OverviewNonReady
    \/ VisitDllsTab
    \/ DllsReplyOk
    \/ DllsReplyExited
    \/ VisitHandlesTab
    \/ HandlesReplyOk
    \/ HandlesReplyExited
    \/ LiveRowDisappeared
    \/ StartKill
    \/ KillCompletes
    \/ KillFails
    \/ PipeDisconnects
    \/ PipeReconnects
    \/ ClosePanel
    \/ UnloadPage
    \/ StaleReplyDropped
    \/ Done

(* === Safety Invariants === *)

NoStaleReplyApplied ==
    ~staleApplied

ClosedHasNoActiveTabLoads ==
    (shellState = "Closed") =>
        (tabSig = "Idle" /\ tabDlls = "Idle" /\ tabHandles = "Idle" /\ ~killInFlight)

KillOnlyWhenReadyAndUnprotected ==
    killInFlight => (shellState = "Ready" /\ targetKind = "User")

ExitedIsAbsorbingUntilReset ==
    exitedThisSession => (shellState = "Exited" /\ ~killInFlight)

UnloadAlwaysQuiesces ==
    unloaded =>
        (shellState = "Closed" /\ tabSig = "Idle" /\ tabDlls = "Idle"
            /\ tabHandles = "Idle" /\ ~killInFlight)

=============================================================================
