----------------------- MODULE LiveMonitorSyncFixed -----------------------
(*
  Formal model of the FIXED LiveMonitor subscription, pause & reconnect sync (Wave 6c):
  - RunnerClient.SetMonitorAsync caches confirmed (section, paused) ONLY after reply.Ok.
  - SysinternalsMonitorStore tracks _lastConfirmedSection / _lastConfirmedPaused separately
    from desired state: on failed toggle matching latest _intentSeq, rolls back to
    _lastConfirmed (NEVER an unconfirmed intermediate click - fixes M3!).
  - Detach() clears RunnerClient cache AND if user detaches during Reconciling,
    ReconnectCompleted -> ReconcileSubscriptionAfterReconnect observes _attachCount == 0
    and explicitly sends stop/cleanup so Runner never keeps polling for nobody (fixes M2!).
*)
EXTENDS Naturals

Modes == {"ProcRun", "ProcPause", "ConnRun"}

VARIABLES
    pipe,            \* "Connected" | "Disconnected" | "Replaying"
    syncState,       \* "Detached" | "Synced" | "Syncing" | "AwaitingReconnect" | "Reconciling" | "CleanupStop"
    uiAttached,      \* BOOLEAN: _attachCount > 0
    uiMode,          \* desired UI mode ("ProcRun" | "ProcPause" | "ConnRun")
    lastConfirmed,   \* _lastConfirmedSection + _lastConfirmedPaused (updated ONLY on reply.Ok!)
    inFlightToggles, \* 0..2: overlapping user toggles serialized by _intentSeq
    confirmedHasSub, \* BOOLEAN: RunnerClient confirmed replay cache flag (ACK-only)
    runnerActive,    \* BOOLEAN: MonitorPollState != Stopped
    runnerMode,      \* current mode running on Runner
    reconnected      \* BOOLEAN: reconnect reconcile completed

vars == <<pipe, syncState, uiAttached, uiMode, lastConfirmed, inFlightToggles,
          confirmedHasSub, runnerActive, runnerMode, reconnected>>

TypeOK ==
    /\ pipe \in {"Connected", "Disconnected", "Replaying"}
    /\ syncState \in {"Detached", "Synced", "Syncing", "AwaitingReconnect", "Reconciling", "CleanupStop"}
    /\ uiAttached \in BOOLEAN
    /\ uiMode \in Modes
    /\ lastConfirmed \in Modes
    /\ inFlightToggles \in 0..2
    /\ confirmedHasSub \in BOOLEAN
    /\ runnerActive \in BOOLEAN
    /\ runnerMode \in Modes
    /\ reconnected \in BOOLEAN

Init ==
    /\ pipe = "Connected"
    /\ syncState = "Synced"
    /\ uiAttached = TRUE
    /\ uiMode = "ProcRun"
    /\ lastConfirmed = "ProcRun"
    /\ inFlightToggles = 0
    /\ confirmedHasSub = TRUE
    /\ runnerActive = TRUE
    /\ runnerMode = "ProcRun"
    /\ reconnected = FALSE

AttachConnected ==
    /\ syncState = "Detached"
    /\ pipe = "Connected"
    /\ uiAttached' = TRUE
    /\ lastConfirmed' = uiMode
    /\ confirmedHasSub' = TRUE
    /\ runnerActive' = TRUE
    /\ runnerMode' = uiMode
    /\ syncState' = "Synced"
    /\ UNCHANGED <<pipe, uiMode, inFlightToggles, reconnected>>

AttachWhileDisconnected ==
    /\ syncState = "Detached"
    /\ pipe = "Disconnected"
    /\ uiAttached' = TRUE
    /\ syncState' = "AwaitingReconnect"
    /\ UNCHANGED <<pipe, uiMode, lastConfirmed, inFlightToggles,
                   confirmedHasSub, runnerActive, runnerMode, reconnected>>

(* Detach from Synced or AwaitingReconnect clears confirmed cache & stops Runner *)
DetachQuiescent ==
    /\ syncState \in {"Synced", "AwaitingReconnect"}
    /\ uiAttached' = FALSE
    /\ syncState' = "Detached"
    /\ confirmedHasSub' = FALSE
    /\ runnerActive' = FALSE
    /\ UNCHANGED <<pipe, uiMode, lastConfirmed, inFlightToggles, runnerMode, reconnected>>

(* M2 FIX: Detach while TryReconnectAsync is in Reconciling!
   Marks uiAttached = FALSE and transitions to CleanupStop so ReconcileSubscriptionAfterReconnect
   explicitly sends monitor.set(null, false) after reconnect commits. *)
DetachDuringReconciling ==
    /\ syncState = "Reconciling"
    /\ pipe = "Replaying"
    /\ uiAttached' = FALSE
    /\ confirmedHasSub' = FALSE
    /\ syncState' = "CleanupStop"
    /\ UNCHANGED <<pipe, uiMode, lastConfirmed, inFlightToggles,
                   runnerActive, runnerMode, reconnected>>

(* Reconnect commits after user detached mid-reconcile -> ReconcileSubscriptionAfterReconnect
   detects _attachCount == 0 and sends stop cleanup so Runner stays Stopped (M2 fix!) *)
ReconnectCleanupStop ==
    /\ syncState = "CleanupStop"
    /\ pipe = "Replaying"
    /\ pipe' = "Connected"
    /\ syncState' = "Detached"
    /\ runnerActive' = FALSE
    /\ confirmedHasSub' = FALSE
    /\ reconnected' = TRUE
    /\ UNCHANGED <<uiAttached, uiMode, lastConfirmed, inFlightToggles, runnerMode>>

(* User click 1: ProcRun -> ProcPause (does NOT touch confirmed cache pre-send!) *)
UserFirstToggle ==
    /\ syncState \in {"Synced", "AwaitingReconnect"}
    /\ inFlightToggles = 0
    /\ uiMode = "ProcRun"
    /\ uiMode' = "ProcPause"
    /\ inFlightToggles' = 1
    /\ syncState' = "Syncing"
    /\ UNCHANGED <<pipe, uiAttached, lastConfirmed, confirmedHasSub,
                   runnerActive, runnerMode, reconnected>>

(* M3: Rapid click 2 while click 1 is still in flight: ProcPause -> ConnRun *)
UserSecondRapidToggle ==
    /\ syncState = "Syncing"
    /\ inFlightToggles = 1
    /\ uiMode = "ProcPause"
    /\ uiMode' = "ConnRun"
    /\ inFlightToggles' = 2
    /\ UNCHANGED <<pipe, syncState, uiAttached, lastConfirmed, confirmedHasSub,
                   runnerActive, runnerMode, reconnected>>

(* Superseded click 1 fails: ignored because seq 1 < _intentSeq 2 *)
FirstToggleFailsSuperseded ==
    /\ syncState = "Syncing"
    /\ inFlightToggles = 2
    /\ inFlightToggles' = 1
    /\ UNCHANGED <<pipe, syncState, uiAttached, uiMode, lastConfirmed,
                   confirmedHasSub, runnerActive, runnerMode, reconnected>>

(* Latest toggle succeeds on connected pipe: commits lastConfirmed AND RunnerClient cache on ACK *)
ToggleRpcSucceeds ==
    /\ syncState = "Syncing"
    /\ inFlightToggles = 1
    /\ pipe = "Connected"
    /\ runnerActive' = TRUE
    /\ runnerMode' = uiMode
    /\ lastConfirmed' = uiMode
    /\ confirmedHasSub' = TRUE
    /\ inFlightToggles' = 0
    /\ syncState' = "Synced"
    /\ UNCHANGED <<pipe, uiAttached, uiMode, reconnected>>

(* M3 FIX: Latest toggle fails -> rolls back strictly to lastConfirmed (NEVER unconfirmed intermediate click!) *)
ToggleRpcFailsRollsBackToConfirmed ==
    /\ syncState = "Syncing"
    /\ inFlightToggles = 1
    /\ uiMode' = lastConfirmed
    /\ inFlightToggles' = 0
    /\ syncState' = IF pipe = "Connected" THEN "Synced" ELSE "AwaitingReconnect"
    /\ UNCHANGED <<pipe, uiAttached, lastConfirmed, confirmedHasSub,
                   runnerActive, runnerMode, reconnected>>

PipeDrops ==
    /\ pipe \in {"Connected", "Replaying"}
    /\ pipe' = "Disconnected"
    /\ runnerActive' = FALSE
    /\ syncState' = IF syncState \in {"Synced", "Reconciling"} THEN "AwaitingReconnect"
                    ELSE IF syncState = "CleanupStop" THEN "Detached"
                    ELSE syncState
    /\ UNCHANGED <<uiAttached, uiMode, lastConfirmed, inFlightToggles,
                   confirmedHasSub, runnerMode, reconnected>>

ReconnectStartsReconcile ==
    /\ pipe = "Disconnected"
    /\ syncState = "AwaitingReconnect"
    /\ pipe' = "Replaying"
    /\ syncState' = "Reconciling"
    /\ UNCHANGED <<uiAttached, uiMode, lastConfirmed, inFlightToggles,
                   confirmedHasSub, runnerActive, runnerMode, reconnected>>

ReconnectWhileDetached ==
    /\ pipe = "Disconnected"
    /\ syncState = "Detached"
    /\ pipe' = "Connected"
    /\ reconnected' = TRUE
    /\ UNCHANGED <<syncState, uiAttached, uiMode, lastConfirmed, inFlightToggles,
                   confirmedHasSub, runnerActive, runnerMode>>

ReconnectReconcileSucceeds ==
    /\ pipe = "Replaying"
    /\ syncState = "Reconciling"
    /\ pipe' = "Connected"
    /\ syncState' = "Synced"
    /\ runnerActive' = TRUE
    /\ runnerMode' = uiMode
    /\ lastConfirmed' = uiMode
    /\ confirmedHasSub' = TRUE
    /\ reconnected' = TRUE
    /\ UNCHANGED <<uiAttached, uiMode, inFlightToggles>>

Next ==
    \/ AttachConnected
    \/ AttachWhileDisconnected
    \/ DetachQuiescent
    \/ DetachDuringReconciling
    \/ ReconnectCleanupStop
    \/ UserFirstToggle
    \/ UserSecondRapidToggle
    \/ FirstToggleFailsSuperseded
    \/ ToggleRpcSucceeds
    \/ ToggleRpcFailsRollsBackToConfirmed
    \/ PipeDrops
    \/ ReconnectStartsReconcile
    \/ ReconnectWhileDetached
    \/ ReconnectReconcileSucceeds

(* === Safety Invariants === *)

RunnerAndUiPauseAgreeAfterReconnect ==
    (reconnected /\ pipe = "Connected" /\ uiAttached /\ syncState = "Synced")
        => (runnerActive /\ runnerMode = uiMode)

SyncedImpliesRunnerMatchesUi ==
    (syncState = "Synced")
        => (pipe = "Connected" /\ uiAttached /\ runnerActive /\ runnerMode = uiMode /\ lastConfirmed = uiMode)

RollbackRestoresConfirmedState ==
    (pipe = "Connected" /\ uiAttached /\ inFlightToggles = 0 /\ syncState = "Synced")
        => (uiMode = lastConfirmed /\ uiMode = runnerMode)

DetachedImpliesRunnerStopped ==
    (syncState = "Detached") => (~uiAttached /\ ~runnerActive /\ ~confirmedHasSub)

=============================================================================
