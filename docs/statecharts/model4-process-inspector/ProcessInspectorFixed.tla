----------------------- MODULE ProcessInspectorFixed -----------------------
(*
  Guarded formal model of Services/ProcessInspectorService.cs and
  native/syshub-runner/src/{core,inspect}.rs.

  Models the implemented ProcessInspectorService lifecycle:
  - Explicit shell ProcessInspectorState:
      Closed | Loading | Ready | AccessDenied | Exited | MissingTool | Error
  - Separate overview vs signature check: InspectTargetAsync sends ["overview"]
    first; on success, State becomes Ready immediately and LoadQueuedTabsAsync
    starts the signature facet (tabSig) with its own loadId.
  - Per-tab loadId (Queued before Ready, InFlight with loadId once Ready) and
    captured-data tracking across Signature (tabSig), Dlls (tabDlls), and
    Handles (tabHandles), including CancelTabLoad restoring earlier data or
    settling to Cancelled.
  - Tab loads and cancellations permitted while an End (kill) is in flight.
  - KillTargetAsync sends one monitor.kill with the creation time that the first
    reply gave. The runner opens the process, compares the creation time on that
    handle, and ends it while it holds the handle, so Windows cannot give the PID
    to another process between the check and the end (pidOwner, otherEnded).
  - An answer that leaves the outcome open (tree_incomplete, timeout) starts one
    ["overview"] re-check with a short limit (CheckRootAfterEndAsync).
  - Recoverable kill failures (including protected_pid, not_confirmed, disconnect,
    access_denied) keep State = Ready with ErrorCode.
  - Absorbing Exited within a session and monotonic sessionId / loadId matching:
    stale replies after Close, Retarget, LiveRowDisappeared, Kill, CancelTabLoad,
    or OnHostUnloaded are unconditionally discarded.
*)
EXTENDS Naturals

VARIABLES
    shellState,           \* "Closed" | "Loading" | "Ready" | "AccessDenied" | "Exited" | "MissingTool" | "Error"
    targetKind,           \* "None" | "User" | "Protected"
    tabSig,               \* "Idle" | "Loading" | "Loaded" | "Cancelled" | "Error"
    tabDlls,              \* "Idle" | "Loading" | "Loaded" | "Cancelled" | "Error"
    tabHandles,           \* "Idle" | "Loading" | "Loaded" | "Cancelled" | "Error"
    sigLoad,              \* "None" | "Queued" | "InFlight" (TabSlot.LoadId state)
    dllsLoad,             \* "None" | "Queued" | "InFlight"
    handlesLoad,          \* "None" | "Queued" | "InFlight"
    sigCaptured,          \* BOOLEAN: TabSlot._captured for Overview signature
    dllsCaptured,         \* BOOLEAN: TabSlot._captured for Dlls
    handlesCaptured,      \* BOOLEAN: TabSlot._captured for Handles
    killPhase,            \* "None" | "Killing" | "Checking" (PendingEnd state)
    liveRowGoneDuringKill,\* BOOLEAN: PendingEnd.StopCode set by telemetry while End in flight
    pidOwner,             \* "Target" | "Nobody" | "Other": which process has the PID in Windows
    otherEnded,           \* BOOLEAN: ghost observer, SysHub ended a process other than the opened one
    exitedThisSession,    \* BOOLEAN: shell reached Exited during current session (absorbing until reset)
    pipeConnected,        \* BOOLEAN: RunnerClient pipe connected
    unloaded,             \* BOOLEAN: _unloaded (OnHostUnloaded)
    staleReplyPending,    \* BOOLEAN: cancelled, retargeted, or post-Exited reply still on wire
    staleApplied          \* BOOLEAN: ghost observer, MUST remain FALSE in all states

vars == <<shellState, targetKind, tabSig, tabDlls, tabHandles,
          sigLoad, dllsLoad, handlesLoad, sigCaptured, dllsCaptured, handlesCaptured,
          killPhase, liveRowGoneDuringKill, pidOwner, otherEnded, exitedThisSession,
          pipeConnected, unloaded, staleReplyPending, staleApplied>>

(* Windows gives a PID to one process at a time, and no two processes with one PID have the same creation time. *)
CreationTimeMatches == pidOwner = "Target"

KillInFlight == killPhase /= "None"

HasInFlightRpc ==
    shellState = "Loading"
    \/ sigLoad = "InFlight"
    \/ dllsLoad = "InFlight"
    \/ handlesLoad = "InFlight"
    \/ KillInFlight

TabStates == {"Idle", "Loading", "Loaded", "Cancelled", "Error"}
LoadStates == {"None", "Queued", "InFlight"}

TypeOK ==
    /\ shellState \in {"Closed", "Loading", "Ready", "AccessDenied", "Exited", "MissingTool", "Error"}
    /\ targetKind \in {"None", "User", "Protected"}
    /\ tabSig \in TabStates
    /\ tabDlls \in TabStates
    /\ tabHandles \in TabStates
    /\ sigLoad \in LoadStates
    /\ dllsLoad \in LoadStates
    /\ handlesLoad \in LoadStates
    /\ sigCaptured \in BOOLEAN
    /\ dllsCaptured \in BOOLEAN
    /\ handlesCaptured \in BOOLEAN
    /\ killPhase \in {"None", "Killing", "Checking"}
    /\ liveRowGoneDuringKill \in BOOLEAN
    /\ pidOwner \in {"Target", "Nobody", "Other"}
    /\ otherEnded \in BOOLEAN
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
    /\ sigLoad = "None"
    /\ dllsLoad = "None"
    /\ handlesLoad = "None"
    /\ sigCaptured = FALSE
    /\ dllsCaptured = FALSE
    /\ handlesCaptured = FALSE
    /\ killPhase = "None"
    /\ liveRowGoneDuringKill = FALSE
    /\ pidOwner = "Target"
    /\ otherEnded = FALSE
    /\ exitedThisSession = FALSE
    /\ pipeConnected = TRUE
    /\ unloaded = FALSE
    /\ staleReplyPending = FALSE
    /\ staleApplied = FALSE

(* Start InspectTargetAsync (Overview active): sends ["overview"] and queues tabSig (LoadId = null).
   Allowed even while an End is in flight for a previous target (retarget). *)
InspectUser ==
    /\ ~unloaded
    /\ pipeConnected
    /\ ~(shellState = "Loading" /\ targetKind = "User")
    /\ staleReplyPending' = (staleReplyPending \/ HasInFlightRpc)
    /\ shellState' = "Loading"
    /\ targetKind' = "User"
    /\ tabSig' = "Loading"
    /\ tabDlls' = "Idle"
    /\ tabHandles' = "Idle"
    /\ sigLoad' = "Queued"
    /\ dllsLoad' = "None"
    /\ handlesLoad' = "None"
    /\ sigCaptured' = FALSE
    /\ dllsCaptured' = FALSE
    /\ handlesCaptured' = FALSE
    /\ killPhase' = "None"
    /\ liveRowGoneDuringKill' = FALSE
    /\ exitedThisSession' = FALSE
    /\ pidOwner' = "Target"
    /\ UNCHANGED <<otherEnded, pipeConnected, unloaded, staleApplied>>

InspectProtected ==
    /\ ~unloaded
    /\ pipeConnected
    /\ ~(shellState = "Loading" /\ targetKind = "Protected")
    /\ staleReplyPending' = (staleReplyPending \/ HasInFlightRpc)
    /\ shellState' = "Loading"
    /\ targetKind' = "Protected"
    /\ tabSig' = "Loading"
    /\ tabDlls' = "Idle"
    /\ tabHandles' = "Idle"
    /\ sigLoad' = "Queued"
    /\ dllsLoad' = "None"
    /\ handlesLoad' = "None"
    /\ sigCaptured' = FALSE
    /\ dllsCaptured' = FALSE
    /\ handlesCaptured' = FALSE
    /\ killPhase' = "None"
    /\ liveRowGoneDuringKill' = FALSE
    /\ exitedThisSession' = FALSE
    /\ pidOwner' = "Target"
    /\ UNCHANGED <<otherEnded, pipeConnected, unloaded, staleApplied>>

(* ["overview"] succeeds: State becomes Ready immediately, and LoadQueuedTabsAsync
   assigns a per-tab LoadId (InFlight) to every tab that was Queued. *)
OverviewOk ==
    /\ shellState = "Loading"
    /\ ~exitedThisSession
    /\ pipeConnected
    /\ shellState' = "Ready"
    /\ sigLoad' = IF sigLoad = "Queued" THEN "InFlight" ELSE sigLoad
    /\ dllsLoad' = IF dllsLoad = "Queued" THEN "InFlight" ELSE dllsLoad
    /\ handlesLoad' = IF handlesLoad = "Queued" THEN "InFlight" ELSE handlesLoad
    /\ UNCHANGED <<pidOwner, otherEnded, targetKind, tabSig, tabDlls, tabHandles,
                   sigCaptured, dllsCaptured, handlesCaptured,
                   killPhase, liveRowGoneDuringKill, exitedThisSession,
                   pipeConnected, unloaded, staleReplyPending, staleApplied>>

(* ["overview"] ends the session in AccessDenied, Exited, MissingTool, or Error;
   SettleBlockedTabs settles any Queued tabs. *)
OverviewNonReady ==
    /\ shellState = "Loading"
    /\ pipeConnected
    /\ \E outcome \in {"AccessDenied", "Exited", "MissingTool", "Error"} :
        /\ shellState' = outcome
        /\ exitedThisSession' = (outcome = "Exited")
    /\ tabSig' = IF tabSig = "Loading" THEN "Error" ELSE tabSig
    /\ tabDlls' = IF tabDlls = "Loading" THEN "Error" ELSE tabDlls
    /\ tabHandles' = IF tabHandles = "Loading" THEN "Error" ELSE tabHandles
    /\ sigLoad' = "None"
    /\ dllsLoad' = "None"
    /\ handlesLoad' = "None"
    /\ UNCHANGED <<pidOwner, otherEnded, targetKind, sigCaptured, dllsCaptured, handlesCaptured,
                   killPhase, liveRowGoneDuringKill,
                   pipeConnected, unloaded, staleReplyPending, staleApplied>>

(* SelectTabAsync / EnsureTabLoadedAsync / Refresh:
   Permitted in Loading (queues tab with LoadId = null) or Ready (assigns per-tab LoadId),
   including while an End is in flight! *)
LoadOrRefreshSig ==
    /\ ~unloaded
    /\ pipeConnected
    /\ shellState \in {"Loading", "Ready"}
    /\ tabSig /= "Loading"
    /\ tabSig' = "Loading"
    /\ sigLoad' = IF shellState = "Loading" THEN "Queued" ELSE "InFlight"
    /\ UNCHANGED <<pidOwner, otherEnded, shellState, targetKind, tabDlls, tabHandles,
                   dllsLoad, handlesLoad, sigCaptured, dllsCaptured, handlesCaptured,
                   killPhase, liveRowGoneDuringKill, exitedThisSession,
                   pipeConnected, unloaded, staleReplyPending, staleApplied>>

LoadOrRefreshDlls ==
    /\ ~unloaded
    /\ pipeConnected
    /\ shellState \in {"Loading", "Ready"}
    /\ tabDlls /= "Loading"
    /\ tabDlls' = "Loading"
    /\ dllsLoad' = IF shellState = "Loading" THEN "Queued" ELSE "InFlight"
    /\ UNCHANGED <<pidOwner, otherEnded, shellState, targetKind, tabSig, tabHandles,
                   sigLoad, handlesLoad, sigCaptured, dllsCaptured, handlesCaptured,
                   killPhase, liveRowGoneDuringKill, exitedThisSession,
                   pipeConnected, unloaded, staleReplyPending, staleApplied>>

LoadOrRefreshHandles ==
    /\ ~unloaded
    /\ pipeConnected
    /\ shellState \in {"Loading", "Ready"}
    /\ tabHandles /= "Loading"
    /\ tabHandles' = "Loading"
    /\ handlesLoad' = IF shellState = "Loading" THEN "Queued" ELSE "InFlight"
    /\ UNCHANGED <<pidOwner, otherEnded, shellState, targetKind, tabSig, tabDlls,
                   sigLoad, dllsLoad, sigCaptured, dllsCaptured, handlesCaptured,
                   killPhase, liveRowGoneDuringKill, exitedThisSession,
                   pipeConnected, unloaded, staleReplyPending, staleApplied>>

(* CancelTabLoad: drops per-tab LoadId (sending monitor.inspect.cancel if InFlight)
   and settles to earlier captured data ("Loaded") if any, otherwise "Cancelled". *)
CancelSigLoad ==
    /\ tabSig = "Loading"
    /\ staleReplyPending' = (staleReplyPending \/ sigLoad = "InFlight")
    /\ sigLoad' = "None"
    /\ tabSig' = IF sigCaptured THEN "Loaded" ELSE "Cancelled"
    /\ UNCHANGED <<pidOwner, otherEnded, shellState, targetKind, tabDlls, tabHandles,
                   dllsLoad, handlesLoad, sigCaptured, dllsCaptured, handlesCaptured,
                   killPhase, liveRowGoneDuringKill, exitedThisSession,
                   pipeConnected, unloaded, staleApplied>>

CancelDllsLoad ==
    /\ tabDlls = "Loading"
    /\ staleReplyPending' = (staleReplyPending \/ dllsLoad = "InFlight")
    /\ dllsLoad' = "None"
    /\ tabDlls' = IF dllsCaptured THEN "Loaded" ELSE "Cancelled"
    /\ UNCHANGED <<pidOwner, otherEnded, shellState, targetKind, tabSig, tabHandles,
                   sigLoad, handlesLoad, sigCaptured, dllsCaptured, handlesCaptured,
                   killPhase, liveRowGoneDuringKill, exitedThisSession,
                   pipeConnected, unloaded, staleApplied>>

CancelHandlesLoad ==
    /\ tabHandles = "Loading"
    /\ staleReplyPending' = (staleReplyPending \/ handlesLoad = "InFlight")
    /\ handlesLoad' = "None"
    /\ tabHandles' = IF handlesCaptured THEN "Loaded" ELSE "Cancelled"
    /\ UNCHANGED <<pidOwner, otherEnded, shellState, targetKind, tabSig, tabDlls,
                   sigLoad, dllsLoad, sigCaptured, dllsCaptured, handlesCaptured,
                   killPhase, liveRowGoneDuringKill, exitedThisSession,
                   pipeConnected, unloaded, staleApplied>>

(* Tab replies when slot.LoadId matches (InFlight) while Ready (even during End!) *)
SigReplyOk ==
    /\ shellState = "Ready"
    /\ sigLoad = "InFlight"
    /\ pipeConnected
    /\ tabSig' = "Loaded"
    /\ sigLoad' = "None"
    /\ sigCaptured' = TRUE
    /\ UNCHANGED <<pidOwner, otherEnded, shellState, targetKind, tabDlls, tabHandles,
                   dllsLoad, handlesLoad, dllsCaptured, handlesCaptured,
                   killPhase, liveRowGoneDuringKill, exitedThisSession,
                   pipeConnected, unloaded, staleReplyPending, staleApplied>>

SigReplyFail ==
    /\ shellState = "Ready"
    /\ sigLoad = "InFlight"
    /\ pipeConnected
    /\ tabSig' = "Error"
    /\ sigLoad' = "None"
    /\ UNCHANGED <<pidOwner, otherEnded, shellState, targetKind, tabDlls, tabHandles,
                   dllsLoad, handlesLoad, sigCaptured, dllsCaptured, handlesCaptured,
                   killPhase, liveRowGoneDuringKill, exitedThisSession,
                   pipeConnected, unloaded, staleReplyPending, staleApplied>>

DllsReplyOk ==
    /\ shellState = "Ready"
    /\ dllsLoad = "InFlight"
    /\ pipeConnected
    /\ tabDlls' = "Loaded"
    /\ dllsLoad' = "None"
    /\ dllsCaptured' = TRUE
    /\ UNCHANGED <<pidOwner, otherEnded, shellState, targetKind, tabSig, tabHandles,
                   sigLoad, handlesLoad, sigCaptured, handlesCaptured,
                   killPhase, liveRowGoneDuringKill, exitedThisSession,
                   pipeConnected, unloaded, staleReplyPending, staleApplied>>

DllsReplyFail ==
    /\ shellState = "Ready"
    /\ dllsLoad = "InFlight"
    /\ pipeConnected
    /\ tabDlls' = "Error"
    /\ dllsLoad' = "None"
    /\ UNCHANGED <<pidOwner, otherEnded, shellState, targetKind, tabSig, tabHandles,
                   sigLoad, handlesLoad, sigCaptured, dllsCaptured, handlesCaptured,
                   killPhase, liveRowGoneDuringKill, exitedThisSession,
                   pipeConnected, unloaded, staleReplyPending, staleApplied>>

HandlesReplyOk ==
    /\ shellState = "Ready"
    /\ handlesLoad = "InFlight"
    /\ pipeConnected
    /\ tabHandles' = "Loaded"
    /\ handlesLoad' = "None"
    /\ handlesCaptured' = TRUE
    /\ UNCHANGED <<pidOwner, otherEnded, shellState, targetKind, tabSig, tabDlls,
                   sigLoad, dllsLoad, sigCaptured, dllsCaptured,
                   killPhase, liveRowGoneDuringKill, exitedThisSession,
                   pipeConnected, unloaded, staleReplyPending, staleApplied>>

HandlesReplyFail ==
    /\ shellState = "Ready"
    /\ handlesLoad = "InFlight"
    /\ pipeConnected
    /\ tabHandles' = "Error"
    /\ handlesLoad' = "None"
    /\ UNCHANGED <<pidOwner, otherEnded, shellState, targetKind, tabSig, tabDlls,
                   sigLoad, dllsLoad, sigCaptured, dllsCaptured, handlesCaptured,
                   killPhase, liveRowGoneDuringKill, exitedThisSession,
                   pipeConnected, unloaded, staleReplyPending, staleApplied>>

(* Any tab facet reply reports exited/pid_reused -> EndSession(Exited), cancelling
   other in-flight tab loads and settling PendingEnd. *)
TabReplyExited ==
    /\ shellState = "Ready"
    /\ pipeConnected
    /\ (sigLoad = "InFlight" \/ dllsLoad = "InFlight" \/ handlesLoad = "InFlight")
    /\ \E facet \in {"Sig", "Dlls", "Handles"} :
        /\ (facet = "Sig" => sigLoad = "InFlight")
        /\ (facet = "Dlls" => dllsLoad = "InFlight")
        /\ (facet = "Handles" => handlesLoad = "InFlight")
        /\ staleReplyPending' = (staleReplyPending
               \/ (facet /= "Sig" /\ sigLoad = "InFlight")
               \/ (facet /= "Dlls" /\ dllsLoad = "InFlight")
               \/ (facet /= "Handles" /\ handlesLoad = "InFlight")
               \/ KillInFlight)
    /\ shellState' = "Exited"
    /\ exitedThisSession' = TRUE
    /\ killPhase' = "None"
    /\ liveRowGoneDuringKill' = FALSE
    /\ tabSig' = IF sigLoad = "InFlight" THEN (IF sigCaptured THEN "Loaded" ELSE "Error") ELSE tabSig
    /\ tabDlls' = IF dllsLoad = "InFlight" THEN (IF dllsCaptured THEN "Loaded" ELSE "Error") ELSE tabDlls
    /\ tabHandles' = IF handlesLoad = "InFlight" THEN (IF handlesCaptured THEN "Loaded" ELSE "Error") ELSE tabHandles
    /\ sigLoad' = "None"
    /\ dllsLoad' = "None"
    /\ handlesLoad' = "None"
    /\ UNCHANGED <<pidOwner, otherEnded, targetKind, sigCaptured, dllsCaptured, handlesCaptured,
                   pipeConnected, unloaded, staleApplied>>

(* Live row disappears in telemetry:
   - When not KillInFlight: immediately transitions Ready -> Exited and drops active tab loads.
   - When KillInFlight: sets PendingEnd.StopCode, which settles an End whose outcome stays unclear. *)
LiveRowDisappeared ==
    /\ shellState = "Ready"
    /\ IF KillInFlight THEN
          /\ ~liveRowGoneDuringKill
          /\ liveRowGoneDuringKill' = TRUE
          /\ UNCHANGED <<shellState, exitedThisSession, tabSig, tabDlls, tabHandles,
                         sigLoad, dllsLoad, handlesLoad, staleReplyPending>>
       ELSE
          /\ shellState' = "Exited"
          /\ exitedThisSession' = TRUE
          /\ staleReplyPending' = (staleReplyPending \/ sigLoad = "InFlight" \/ dllsLoad = "InFlight" \/ handlesLoad = "InFlight")
          /\ tabSig' = IF sigLoad = "InFlight" THEN (IF sigCaptured THEN "Loaded" ELSE "Error") ELSE tabSig
          /\ tabDlls' = IF dllsLoad = "InFlight" THEN (IF dllsCaptured THEN "Loaded" ELSE "Error") ELSE tabDlls
          /\ tabHandles' = IF handlesLoad = "InFlight" THEN (IF handlesCaptured THEN "Loaded" ELSE "Error") ELSE tabHandles
          /\ sigLoad' = "None"
          /\ dllsLoad' = "None"
          /\ handlesLoad' = "None"
          /\ UNCHANGED liveRowGoneDuringKill
    /\ UNCHANGED <<pidOwner, otherEnded, targetKind, sigCaptured, dllsCaptured, handlesCaptured,
                   killPhase, pipeConnected, unloaded, staleApplied>>

(* What Windows does on its own while the panel shows the process. *)
TargetExits ==
    /\ shellState = "Ready"
    /\ pidOwner = "Target"
    /\ pidOwner' = "Nobody"
    /\ UNCHANGED <<shellState, targetKind, tabSig, tabDlls, tabHandles,
                   sigLoad, dllsLoad, handlesLoad, sigCaptured, dllsCaptured, handlesCaptured,
                   killPhase, liveRowGoneDuringKill, otherEnded, exitedThisSession,
                   pipeConnected, unloaded, staleReplyPending, staleApplied>>

PidGoesToAnotherProcess ==
    /\ shellState = "Ready"
    /\ pidOwner = "Nobody"
    /\ pidOwner' = "Other"
    /\ UNCHANGED <<shellState, targetKind, tabSig, tabDlls, tabHandles,
                   sigLoad, dllsLoad, handlesLoad, sigCaptured, dllsCaptured, handlesCaptured,
                   killPhase, liveRowGoneDuringKill, otherEnded, exitedThisSession,
                   pipeConnected, unloaded, staleReplyPending, staleApplied>>

(* KillTargetAsync: strictly guarded to Ready and unprotected User PID. It sends monitor.kill
   with the creation time. Without a creation time it sends nothing and reports not_confirmed. *)
StartKill ==
    /\ shellState = "Ready"
    /\ targetKind = "User"
    /\ killPhase = "None"
    /\ pipeConnected
    /\ killPhase' = "Killing"
    /\ liveRowGoneDuringKill' = FALSE
    /\ UNCHANGED <<shellState, targetKind, tabSig, tabDlls, tabHandles,
                   sigLoad, dllsLoad, handlesLoad, sigCaptured, dllsCaptured, handlesCaptured,
                   pidOwner, otherEnded,
                   exitedThisSession, pipeConnected, unloaded, staleReplyPending, staleApplied>>

(* The runner ends whatever has the PID, and only while its creation time matches -> Exited *)
KillEndsProcess ==
    /\ shellState = "Ready"
    /\ killPhase = "Killing"
    /\ pipeConnected
    /\ CreationTimeMatches
    /\ otherEnded' = (otherEnded \/ pidOwner = "Other")
    /\ pidOwner' = "Nobody"
    /\ killPhase' = "None"
    /\ liveRowGoneDuringKill' = FALSE
    /\ shellState' = "Exited"
    /\ exitedThisSession' = TRUE
    /\ staleReplyPending' = (staleReplyPending \/ sigLoad = "InFlight" \/ dllsLoad = "InFlight" \/ handlesLoad = "InFlight")
    /\ tabSig' = IF sigLoad = "InFlight" THEN (IF sigCaptured THEN "Loaded" ELSE "Error") ELSE tabSig
    /\ tabDlls' = IF dllsLoad = "InFlight" THEN (IF dllsCaptured THEN "Loaded" ELSE "Error") ELSE tabDlls
    /\ tabHandles' = IF handlesLoad = "InFlight" THEN (IF handlesCaptured THEN "Loaded" ELSE "Error") ELSE tabHandles
    /\ sigLoad' = "None"
    /\ dllsLoad' = "None"
    /\ handlesLoad' = "None"
    /\ UNCHANGED <<targetKind, sigCaptured, dllsCaptured, handlesCaptured,
                   pipeConnected, unloaded, staleApplied>>

(* process_exited or pid_reused from the runner: it ended nothing -> Exited *)
KillFindsTargetGone ==
    /\ shellState = "Ready"
    /\ killPhase = "Killing"
    /\ pipeConnected
    /\ ~CreationTimeMatches
    /\ killPhase' = "None"
    /\ liveRowGoneDuringKill' = FALSE
    /\ shellState' = "Exited"
    /\ exitedThisSession' = TRUE
    /\ staleReplyPending' = (staleReplyPending \/ sigLoad = "InFlight" \/ dllsLoad = "InFlight" \/ handlesLoad = "InFlight")
    /\ tabSig' = IF sigLoad = "InFlight" THEN (IF sigCaptured THEN "Loaded" ELSE "Error") ELSE tabSig
    /\ tabDlls' = IF dllsLoad = "InFlight" THEN (IF dllsCaptured THEN "Loaded" ELSE "Error") ELSE tabDlls
    /\ tabHandles' = IF handlesLoad = "InFlight" THEN (IF handlesCaptured THEN "Loaded" ELSE "Error") ELSE tabHandles
    /\ sigLoad' = "None"
    /\ dllsLoad' = "None"
    /\ handlesLoad' = "None"
    /\ UNCHANGED <<targetKind, sigCaptured, dllsCaptured, handlesCaptured,
                   pidOwner, otherEnded, pipeConnected, unloaded, staleApplied>>

(* tree_incomplete or timeout: the runner may have ended the target. Unless telemetry already
   saw it exit, CheckRootAfterEndAsync asks for ["overview"] once. *)
KillOutcomeUnclear ==
    /\ shellState = "Ready"
    /\ killPhase = "Killing"
    /\ pipeConnected
    /\ ~liveRowGoneDuringKill
    /\ killPhase' = "Checking"
    /\ pidOwner' \in (IF CreationTimeMatches THEN {"Target", "Nobody"} ELSE {pidOwner})
    /\ UNCHANGED <<shellState, targetKind, tabSig, tabDlls, tabHandles,
                   sigLoad, dllsLoad, handlesLoad, sigCaptured, dllsCaptured, handlesCaptured,
                   liveRowGoneDuringKill, otherEnded, exitedThisSession,
                   pipeConnected, unloaded, staleReplyPending, staleApplied>>

(* The check, or telemetry during the request, says that the target is gone -> Exited *)
KillCheckFindsTargetGone ==
    /\ shellState = "Ready"
    /\ \/ killPhase = "Checking" /\ pipeConnected /\ ~CreationTimeMatches
       \/ killPhase = "Killing" /\ liveRowGoneDuringKill
    /\ killPhase' = "None"
    /\ liveRowGoneDuringKill' = FALSE
    /\ shellState' = "Exited"
    /\ exitedThisSession' = TRUE
    /\ staleReplyPending' = (staleReplyPending \/ sigLoad = "InFlight" \/ dllsLoad = "InFlight" \/ handlesLoad = "InFlight")
    /\ tabSig' = IF sigLoad = "InFlight" THEN (IF sigCaptured THEN "Loaded" ELSE "Error") ELSE tabSig
    /\ tabDlls' = IF dllsLoad = "InFlight" THEN (IF dllsCaptured THEN "Loaded" ELSE "Error") ELSE tabDlls
    /\ tabHandles' = IF handlesLoad = "InFlight" THEN (IF handlesCaptured THEN "Loaded" ELSE "Error") ELSE tabHandles
    /\ sigLoad' = "None"
    /\ dllsLoad' = "None"
    /\ handlesLoad' = "None"
    /\ UNCHANGED <<targetKind, sigCaptured, dllsCaptured, handlesCaptured,
                   pidOwner, otherEnded, pipeConnected, unloaded, staleApplied>>

(* The check says that the target still runs, or gets no answer in time: stays Ready with ErrorCode *)
KillCheckLeavesReady ==
    /\ shellState = "Ready"
    /\ killPhase = "Checking"
    /\ killPhase' = "None"
    /\ liveRowGoneDuringKill' = FALSE
    /\ UNCHANGED <<shellState, targetKind, tabSig, tabDlls, tabHandles,
                   sigLoad, dllsLoad, handlesLoad, sigCaptured, dllsCaptured, handlesCaptured,
                   pidOwner, otherEnded, exitedThisSession,
                   pipeConnected, unloaded, staleReplyPending, staleApplied>>

(* monitor.kill fails while target still runs: stays Ready with ErrorCode;
   if protected_pid, also marks targetKind = "Protected" (CanKill becomes FALSE). *)
KillFailsStaysReady ==
    /\ shellState = "Ready"
    /\ killPhase = "Killing"
    /\ pipeConnected
    /\ killPhase' = "None"
    /\ liveRowGoneDuringKill' = FALSE
    /\ targetKind' \in {"User", "Protected"}
    /\ UNCHANGED <<shellState, tabSig, tabDlls, tabHandles,
                   sigLoad, dllsLoad, handlesLoad, sigCaptured, dllsCaptured, handlesCaptured,
                   pidOwner, otherEnded,
                   exitedThisSession, pipeConnected, unloaded, staleReplyPending, staleApplied>>

(* HandleRunnerDisconnected:
   - Loading -> EndSession(Error, "disconnected")
   - KillInFlight -> clears PendingEnd and sets ErrorCode = "disconnected", keeping State = Ready!
   - Any tab with LoadId (InFlight) or Queued during Loading -> Error *)
PipeDisconnects ==
    /\ pipeConnected
    /\ pipeConnected' = FALSE
    /\ shellState' = IF shellState = "Loading" THEN "Error" ELSE shellState
    /\ tabSig' = IF (shellState = "Loading" /\ tabSig = "Loading") \/ sigLoad = "InFlight" THEN "Error" ELSE tabSig
    /\ tabDlls' = IF (shellState = "Loading" /\ tabDlls = "Loading") \/ dllsLoad = "InFlight" THEN "Error" ELSE tabDlls
    /\ tabHandles' = IF (shellState = "Loading" /\ tabHandles = "Loading") \/ handlesLoad = "InFlight" THEN "Error" ELSE tabHandles
    /\ sigLoad' = "None"
    /\ dllsLoad' = "None"
    /\ handlesLoad' = "None"
    /\ killPhase' = "None"
    /\ liveRowGoneDuringKill' = FALSE
    /\ staleReplyPending' = FALSE
    /\ UNCHANGED <<pidOwner, otherEnded, targetKind, sigCaptured, dllsCaptured, handlesCaptured,
                   exitedThisSession, unloaded, staleApplied>>

PipeReconnects ==
    /\ ~pipeConnected
    /\ pipeConnected' = TRUE
    /\ UNCHANGED <<pidOwner, otherEnded, shellState, targetKind, tabSig, tabDlls, tabHandles,
                   sigLoad, dllsLoad, handlesLoad, sigCaptured, dllsCaptured, handlesCaptured,
                   killPhase, liveRowGoneDuringKill, exitedThisSession,
                   unloaded, staleReplyPending, staleApplied>>

ClosePanel ==
    /\ shellState /= "Closed"
    /\ ~unloaded
    /\ staleReplyPending' = (staleReplyPending \/ HasInFlightRpc)
    /\ shellState' = "Closed"
    /\ targetKind' = "None"
    /\ tabSig' = "Idle"
    /\ tabDlls' = "Idle"
    /\ tabHandles' = "Idle"
    /\ sigLoad' = "None"
    /\ dllsLoad' = "None"
    /\ handlesLoad' = "None"
    /\ sigCaptured' = FALSE
    /\ dllsCaptured' = FALSE
    /\ handlesCaptured' = FALSE
    /\ killPhase' = "None"
    /\ liveRowGoneDuringKill' = FALSE
    /\ exitedThisSession' = FALSE
    /\ pidOwner' = "Target"
    /\ UNCHANGED <<otherEnded, pipeConnected, unloaded, staleApplied>>

UnloadPage ==
    /\ ~unloaded
    /\ staleReplyPending' = (staleReplyPending \/ HasInFlightRpc)
    /\ unloaded' = TRUE
    /\ shellState' = "Closed"
    /\ targetKind' = "None"
    /\ tabSig' = "Idle"
    /\ tabDlls' = "Idle"
    /\ tabHandles' = "Idle"
    /\ sigLoad' = "None"
    /\ dllsLoad' = "None"
    /\ handlesLoad' = "None"
    /\ sigCaptured' = FALSE
    /\ dllsCaptured' = FALSE
    /\ handlesCaptured' = FALSE
    /\ killPhase' = "None"
    /\ liveRowGoneDuringKill' = FALSE
    /\ exitedThisSession' = FALSE
    /\ pidOwner' = "Target"
    /\ UNCHANGED <<otherEnded, pipeConnected, staleApplied>>

(* GUARDED: cross-session mismatches, cancelled tab LoadIds, orphaned Ends,
   and late same-session replies after Exited are dropped. *)
StaleReplyDropped ==
    /\ staleReplyPending
    /\ staleReplyPending' = FALSE
    /\ UNCHANGED <<pidOwner, otherEnded, shellState, targetKind, tabSig, tabDlls, tabHandles,
                   sigLoad, dllsLoad, handlesLoad, sigCaptured, dllsCaptured, handlesCaptured,
                   killPhase, liveRowGoneDuringKill, exitedThisSession,
                   pipeConnected, unloaded, staleApplied>>

Done ==
    /\ unloaded
    /\ ~staleReplyPending
    /\ UNCHANGED vars

Next ==
    \/ InspectUser
    \/ InspectProtected
    \/ OverviewOk
    \/ OverviewNonReady
    \/ LoadOrRefreshSig
    \/ LoadOrRefreshDlls
    \/ LoadOrRefreshHandles
    \/ CancelSigLoad
    \/ CancelDllsLoad
    \/ CancelHandlesLoad
    \/ SigReplyOk
    \/ SigReplyFail
    \/ DllsReplyOk
    \/ DllsReplyFail
    \/ HandlesReplyOk
    \/ HandlesReplyFail
    \/ TabReplyExited
    \/ LiveRowDisappeared
    \/ TargetExits
    \/ PidGoesToAnotherProcess
    \/ StartKill
    \/ KillEndsProcess
    \/ KillFindsTargetGone
    \/ KillOutcomeUnclear
    \/ KillCheckFindsTargetGone
    \/ KillCheckLeavesReady
    \/ KillFailsStaysReady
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
        (tabSig = "Idle" /\ tabDlls = "Idle" /\ tabHandles = "Idle"
            /\ sigLoad = "None" /\ dllsLoad = "None" /\ handlesLoad = "None"
            /\ ~KillInFlight)

KillOnlyWhenReadyAndUnprotected ==
    KillInFlight => (shellState = "Ready" /\ targetKind = "User")

OnlyTheOpenedProcessIsEnded ==
    ~otherEnded

ExitedIsAbsorbingUntilReset ==
    exitedThisSession => (shellState = "Exited" /\ ~KillInFlight)

LoadIdMatchesTabState ==
    /\ (sigLoad /= "None" <=> tabSig = "Loading")
    /\ (dllsLoad /= "None" <=> tabDlls = "Loading")
    /\ (handlesLoad /= "None" <=> tabHandles = "Loading")

QueuedLoadOnlyWhileOverviewLoading ==
    (sigLoad = "Queued" \/ dllsLoad = "Queued" \/ handlesLoad = "Queued") =>
        (shellState = "Loading")

InFlightLoadOnlyWhileReady ==
    (sigLoad = "InFlight" \/ dllsLoad = "InFlight" \/ handlesLoad = "InFlight") =>
        (shellState = "Ready")

UnloadAlwaysQuiesces ==
    unloaded =>
        (shellState = "Closed" /\ tabSig = "Idle" /\ tabDlls = "Idle"
            /\ tabHandles = "Idle" /\ ~KillInFlight)

=============================================================================
