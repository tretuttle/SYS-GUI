----------------------- MODULE LiveMonitorSyncBuggy -----------------------
(*
  Formal model of LiveMonitor subscription, pause & reconnect sync prior to Wave 6c.
  Demonstrates THREE concrete bugs caught by TLC and Opus 5.6 audit:
  1. Pre-send cache poisoning (7d151d0): SetMonitorAsync caches target mode BEFORE
     RPC succeeds -> failed toggle rolls back UI while reconnect replays stale cache
     (breaks RunnerAndUiPauseAgreeAfterReconnect).
  2. M2 Detach during Reconciling (8a90cb0): user detaches while TryReconnectAsync
     already snapshotted monitor.set for replay, and ReconcileSubscriptionAfterReconnect
     returns early on _attachCount == 0 without sending stop
     (breaks DetachedImpliesRunnerStopped in 4 steps).
  3. M3 Double consecutive failed toggles (8a90cb0): rolling back to local `prev`
     instead of `_lastConfirmed` restores the FIRST UNCONFIRMED intermediate click
     (breaks RollbackRestoresConfirmedState in 4 steps).
*)
EXTENDS Naturals

Modes == {"ProcRun", "ProcPause", "ConnRun"}

VARIABLES
    pipe,             \* "Connected" | "Disconnected" | "Replaying"
    uiAttached,       \* BOOLEAN: _attachCount > 0
    uiMode,           \* "ProcRun" | "ProcPause" | "ConnRun"
    prevUiMode,       \* local `prev` saved in latest SetPausedAsync / SetActiveSectionAsync
    inFlightToggles,  \* 0..2: overlapping user toggles in flight
    cachedSubscribed, \* BOOLEAN: RunnerClient replay snapshot active
    cachedMode,       \* mode cached in RunnerClient (written pre-send!)
    runnerActive,     \* BOOLEAN: MonitorPollState != Stopped
    runnerMode,       \* current mode running on Runner
    reconnected       \* BOOLEAN: reconnect replay completed

vars == <<pipe, uiAttached, uiMode, prevUiMode, inFlightToggles,
          cachedSubscribed, cachedMode, runnerActive, runnerMode, reconnected>>

TypeOK ==
    /\ pipe \in {"Connected", "Disconnected", "Replaying"}
    /\ uiAttached \in BOOLEAN
    /\ uiMode \in Modes
    /\ prevUiMode \in Modes
    /\ inFlightToggles \in 0..2
    /\ cachedSubscribed \in BOOLEAN
    /\ cachedMode \in Modes
    /\ runnerActive \in BOOLEAN
    /\ runnerMode \in Modes
    /\ reconnected \in BOOLEAN

Init ==
    (* LiveMonitorPage starts attached and synced on ProcRun *)
    /\ pipe = "Connected"
    /\ uiAttached = TRUE
    /\ uiMode = "ProcRun"
    /\ prevUiMode = "ProcRun"
    /\ inFlightToggles = 0
    /\ cachedSubscribed = TRUE
    /\ cachedMode = "ProcRun"
    /\ runnerActive = TRUE
    /\ runnerMode = "ProcRun"
    /\ reconnected = FALSE

AttachPage ==
    /\ ~uiAttached
    /\ pipe = "Connected"
    /\ inFlightToggles = 0
    /\ uiAttached' = TRUE
    /\ cachedSubscribed' = TRUE
    /\ cachedMode' = uiMode
    /\ runnerActive' = TRUE
    /\ runnerMode' = uiMode
    /\ UNCHANGED <<pipe, uiMode, prevUiMode, inFlightToggles, reconnected>>

(* Detach while connected *)
DetachConnected ==
    /\ uiAttached
    /\ pipe = "Connected"
    /\ inFlightToggles = 0
    /\ uiAttached' = FALSE
    /\ cachedSubscribed' = FALSE
    /\ runnerActive' = FALSE
    /\ UNCHANGED <<pipe, uiMode, prevUiMode, inFlightToggles, cachedMode, runnerMode, reconnected>>

(* M2 BUG: Detach while TryReconnectAsync is already Replaying its snapshotted monitor.set!
   ReconcileSubscriptionAfterReconnect returns early on _attachCount == 0 without sending stop. *)
DetachDuringReplay ==
    /\ uiAttached
    /\ pipe = "Replaying"
    /\ inFlightToggles = 0
    /\ uiAttached' = FALSE
    /\ UNCHANGED <<pipe, uiMode, prevUiMode, inFlightToggles,
                   cachedSubscribed, cachedMode, runnerActive, runnerMode, reconnected>>

(* User click 1: ProcRun -> ProcPause (pre-caches ProcPause!) *)
UserFirstToggle ==
    /\ uiAttached
    /\ inFlightToggles = 0
    /\ uiMode = "ProcRun"
    /\ prevUiMode' = uiMode
    /\ uiMode' = "ProcPause"
    /\ cachedSubscribed' = TRUE
    /\ cachedMode' = "ProcPause"
    /\ inFlightToggles' = 1
    /\ UNCHANGED <<pipe, uiAttached, runnerActive, runnerMode, reconnected>>

(* M3: Second rapid click BEFORE first toggle settles: ProcPause -> ConnRun,
   saving local prev = ProcPause (an UNCONFIRMED intermediate value!) *)
UserSecondRapidToggle ==
    /\ uiAttached
    /\ inFlightToggles = 1
    /\ uiMode = "ProcPause"
    /\ prevUiMode' = uiMode
    /\ uiMode' = "ConnRun"
    /\ cachedSubscribed' = TRUE
    /\ cachedMode' = "ConnRun"
    /\ inFlightToggles' = 2
    /\ UNCHANGED <<pipe, uiAttached, runnerActive, runnerMode, reconnected>>

(* First toggle fails while second toggle is already newer (ignored by _intentSeq) *)
FirstToggleFailsSuperseded ==
    /\ inFlightToggles = 2
    /\ inFlightToggles' = 1
    /\ UNCHANGED <<pipe, uiAttached, uiMode, prevUiMode,
                   cachedSubscribed, cachedMode, runnerActive, runnerMode, reconnected>>

(* Latest toggle succeeds on connected pipe *)
ToggleRpcSucceeds ==
    /\ inFlightToggles = 1
    /\ pipe = "Connected"
    /\ runnerActive' = TRUE
    /\ runnerMode' = uiMode
    /\ inFlightToggles' = 0
    /\ UNCHANGED <<pipe, uiAttached, uiMode, prevUiMode,
                   cachedSubscribed, cachedMode, reconnected>>

(* BUG (7d151d0 + M3): latest toggle fails and rolls back to local prevUiMode (NOT _lastConfirmed),
   AND leaves RunnerClient's pre-send cachedMode poisoned! *)
ToggleRpcFailsRollsBackToPrev ==
    /\ inFlightToggles = 1
    /\ uiMode' = prevUiMode
    /\ inFlightToggles' = 0
    /\ UNCHANGED <<pipe, uiAttached, prevUiMode,
                   cachedSubscribed, cachedMode, runnerActive, runnerMode, reconnected>>

PipeDrops ==
    /\ pipe = "Connected"
    /\ pipe' = "Disconnected"
    /\ runnerActive' = FALSE
    /\ UNCHANGED <<uiAttached, uiMode, prevUiMode, inFlightToggles,
                   cachedSubscribed, cachedMode, runnerMode, reconnected>>

ReconnectStartsReplay ==
    /\ pipe = "Disconnected"
    /\ pipe' = "Replaying"
    /\ UNCHANGED <<uiAttached, uiMode, prevUiMode, inFlightToggles,
                   cachedSubscribed, cachedMode, runnerActive, runnerMode, reconnected>>

ReconnectReplaysCachedSub ==
    /\ pipe = "Replaying"
    /\ pipe' = "Connected"
    /\ runnerActive' = cachedSubscribed
    /\ runnerMode' = IF cachedSubscribed THEN cachedMode ELSE runnerMode
    /\ reconnected' = TRUE
    /\ UNCHANGED <<uiAttached, uiMode, prevUiMode, inFlightToggles,
                   cachedSubscribed, cachedMode>>

Next ==
    \/ AttachPage
    \/ DetachConnected
    \/ DetachDuringReplay
    \/ UserFirstToggle
    \/ UserSecondRapidToggle
    \/ FirstToggleFailsSuperseded
    \/ ToggleRpcSucceeds
    \/ ToggleRpcFailsRollsBackToPrev
    \/ PipeDrops
    \/ ReconnectStartsReplay
    \/ ReconnectReplaysCachedSub

(* === Safety Invariants === *)

(* Bug 1 (7d151d0): After reconnect settles, Runner mode/pause must match UI *)
RunnerAndUiPauseAgreeAfterReconnect ==
    (reconnected /\ pipe = "Connected" /\ uiAttached /\ inFlightToggles = 0)
        => (runnerActive /\ runnerMode = uiMode)

(* Bug 2 (M2): A detached page must NEVER leave Runner polling on a connected pipe *)
DetachedImpliesRunnerStopped ==
    (~uiAttached /\ pipe = "Connected" /\ inFlightToggles = 0) => ~runnerActive

(* Bug 3 (M3): After failed toggles roll back on a connected pipe, UI must match Runner *)
RollbackRestoresConfirmedState ==
    (pipe = "Connected" /\ uiAttached /\ inFlightToggles = 0 /\ ~reconnected)
        => (runnerActive /\ uiMode = runnerMode)

=============================================================================
