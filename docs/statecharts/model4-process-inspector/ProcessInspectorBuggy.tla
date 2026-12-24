----------------------- MODULE ProcessInspectorBuggy -----------------------
(*
  Pre-guard formal model of Live Monitor Inline Process Inspector.
  Models what happens WITHOUT monotonic CurrentSessionId matching on in-flight
  IPC replies: closing, retargeting, or unloading the page while an inspect RPC
  is in flight allows the stale reply to mutate shell and tab state.
*)
EXTENDS Naturals

VARIABLES
    shellState,        \* "Closed" | "Loading" | "Ready" | "AccessDenied" | "Exited" | "MissingTool" | "Error"
    targetKind,        \* "None" | "User" | "Protected"
    tabSig,            \* "Idle" | "Loading" | "Loaded"
    tabDlls,           \* "Idle" | "Loading" | "Loaded"
    tabHandles,        \* "Idle" | "Loading" | "Loaded"
    killInFlight,      \* BOOLEAN: monitor.kill RPC in flight
    pipeConnected,     \* BOOLEAN: RunnerClient pipe connected
    unloaded,          \* BOOLEAN: LiveMonitorPage unloaded / navigated away
    staleReplyPending, \* BOOLEAN: cancelled/retargeted session reply still in flight on wire
    staleApplied       \* BOOLEAN: ghost observer — TRUE iff a stale reply mutated state

vars == <<shellState, targetKind, tabSig, tabDlls, tabHandles,
          killInFlight, pipeConnected, unloaded, staleReplyPending, staleApplied>>

HasInFlightInspect ==
    shellState = "Loading" \/ tabDlls = "Loading" \/ tabHandles = "Loading"

TypeOK ==
    /\ shellState \in {"Closed", "Loading", "Ready", "AccessDenied", "Exited", "MissingTool", "Error"}
    /\ targetKind \in {"None", "User", "Protected"}
    /\ tabSig \in {"Idle", "Loading", "Loaded"}
    /\ tabDlls \in {"Idle", "Loading", "Loaded"}
    /\ tabHandles \in {"Idle", "Loading", "Loaded"}
    /\ killInFlight \in BOOLEAN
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
    /\ UNCHANGED <<killInFlight, pipeConnected, unloaded, staleApplied>>

OverviewOk ==
    /\ shellState = "Loading"
    /\ pipeConnected
    /\ shellState' = "Ready"
    /\ tabSig' = "Loaded"
    /\ UNCHANGED <<targetKind, tabDlls, tabHandles, killInFlight,
                   pipeConnected, unloaded, staleReplyPending, staleApplied>>

OverviewNonReady ==
    /\ shellState = "Loading"
    /\ pipeConnected
    /\ \E outcome \in {"AccessDenied", "Exited", "MissingTool", "Error"} :
        shellState' = outcome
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
                   pipeConnected, unloaded, staleReplyPending, staleApplied>>

DllsReplyOk ==
    /\ shellState = "Ready"
    /\ tabDlls = "Loading"
    /\ pipeConnected
    /\ tabDlls' = "Loaded"
    /\ UNCHANGED <<shellState, targetKind, tabSig, tabHandles, killInFlight,
                   pipeConnected, unloaded, staleReplyPending, staleApplied>>

VisitHandlesTab ==
    /\ shellState = "Ready"
    /\ tabHandles = "Idle"
    /\ ~killInFlight
    /\ pipeConnected
    /\ tabHandles' = "Loading"
    /\ UNCHANGED <<shellState, targetKind, tabSig, tabDlls, killInFlight,
                   pipeConnected, unloaded, staleReplyPending, staleApplied>>

HandlesReplyOk ==
    /\ shellState = "Ready"
    /\ tabHandles = "Loading"
    /\ pipeConnected
    /\ tabHandles' = "Loaded"
    /\ UNCHANGED <<shellState, targetKind, tabSig, tabDlls, killInFlight,
                   pipeConnected, unloaded, staleReplyPending, staleApplied>>

LiveRowDisappeared ==
    /\ shellState = "Ready"
    /\ ~killInFlight
    /\ shellState' = "Exited"
    /\ staleReplyPending' = (staleReplyPending \/ tabDlls = "Loading" \/ tabHandles = "Loading")
    /\ tabDlls' = IF tabDlls = "Loading" THEN "Idle" ELSE tabDlls
    /\ tabHandles' = IF tabHandles = "Loading" THEN "Idle" ELSE tabHandles
    /\ UNCHANGED <<targetKind, tabSig, killInFlight, pipeConnected, unloaded, staleApplied>>

StartKill ==
    /\ shellState = "Ready"
    /\ targetKind = "User"
    /\ ~killInFlight
    /\ pipeConnected
    /\ killInFlight' = TRUE
    /\ UNCHANGED <<shellState, targetKind, tabSig, tabDlls, tabHandles,
                   pipeConnected, unloaded, staleReplyPending, staleApplied>>

KillCompletes ==
    /\ killInFlight
    /\ pipeConnected
    /\ killInFlight' = FALSE
    /\ shellState' = "Exited"
    /\ staleReplyPending' = (staleReplyPending \/ tabDlls = "Loading" \/ tabHandles = "Loading")
    /\ tabDlls' = IF tabDlls = "Loading" THEN "Idle" ELSE tabDlls
    /\ tabHandles' = IF tabHandles = "Loading" THEN "Idle" ELSE tabHandles
    /\ UNCHANGED <<targetKind, tabSig, pipeConnected, unloaded, staleApplied>>

PipeDisconnects ==
    /\ pipeConnected
    /\ pipeConnected' = FALSE
    /\ shellState' = IF shellState = "Loading" \/ killInFlight THEN "Error" ELSE shellState
    /\ tabSig' = IF tabSig = "Loading" THEN "Idle" ELSE tabSig
    /\ tabDlls' = IF tabDlls = "Loading" THEN "Idle" ELSE tabDlls
    /\ tabHandles' = IF tabHandles = "Loading" THEN "Idle" ELSE tabHandles
    /\ killInFlight' = FALSE
    /\ staleReplyPending' = FALSE
    /\ UNCHANGED <<targetKind, unloaded, staleApplied>>

PipeReconnects ==
    /\ ~pipeConnected
    /\ pipeConnected' = TRUE
    /\ UNCHANGED <<shellState, targetKind, tabSig, tabDlls, tabHandles,
                   killInFlight, unloaded, staleReplyPending, staleApplied>>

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
    /\ UNCHANGED <<pipeConnected, staleApplied>>

(* BUG (no sessionId matching): late reply from cancelled/retargeted session mutates shell & tab state *)
StaleReplyCorruptsState ==
    /\ staleReplyPending
    /\ staleReplyPending' = FALSE
    /\ staleApplied' = TRUE
    /\ shellState' = "Ready"
    /\ tabSig' = "Loaded"
    /\ UNCHANGED <<targetKind, tabDlls, tabHandles, killInFlight, pipeConnected, unloaded>>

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
    \/ VisitHandlesTab
    \/ HandlesReplyOk
    \/ LiveRowDisappeared
    \/ StartKill
    \/ KillCompletes
    \/ PipeDisconnects
    \/ PipeReconnects
    \/ ClosePanel
    \/ UnloadPage
    \/ StaleReplyCorruptsState
    \/ Done

(* === Safety Invariants === *)

NoStaleReplyApplied ==
    ~staleApplied

ClosedHasNoActiveTabLoads ==
    (shellState = "Closed") =>
        (tabSig = "Idle" /\ tabDlls = "Idle" /\ tabHandles = "Idle" /\ ~killInFlight)

KillOnlyWhenReadyAndUnprotected ==
    killInFlight => (shellState = "Ready" /\ targetKind = "User")

UnloadAlwaysQuiesces ==
    unloaded =>
        (shellState = "Closed" /\ tabSig = "Idle" /\ tabDlls = "Idle"
            /\ tabHandles = "Idle" /\ ~killInFlight)

=============================================================================
