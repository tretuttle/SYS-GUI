------------------------- MODULE RunnerClientFixed -------------------------
(*
  Formal model of Services/RunnerClient.cs connection lifecycle.
  Models:
  - Explicit RunnerConnectionState enum:
      Disconnected | InitialConnecting | Connected | Reconnecting | Terminated
  - Private handshake pipe (_handshakePipe) vs published app pipe (_pipe):
    on initial connect _pipe is published only after hello succeeds; on reconnect
    it is published only after hello, ui.ready, and monitor.set replay succeed.
  - Reply-timeout isolation: a post-write reply timeout fails only that RPC
    without tearing down the healthy pipe; an aborted partial write aborts the pipe.
  - Stale-reader epoch guard: a reader with pipeId /= _activePipeId NEVER sets
    _reconnectNeeded, and transitioning to Connected on a new pipe clears _reconnectNeeded.
  - One-shot liveness-fail termination: when TryReconnectAsync observes !IsTrackedProcessAlive,
    it transitions atomically to Terminated and notifies ConnectionLostPermanently once
    without a racy second liveness re-check.
*)
EXTENDS Naturals

VARIABLES
    connState,             \* "Disconnected" | "InitialConnecting" | "Connected" | "Reconnecting" | "Terminated"
    pipeStatus,            \* "None" | "PrivateHandshake" | "PublishedActive"
    readerPending,         \* "None" | "Stale" | "Current"
    reconnectNeeded,       \* BOOLEAN: _reconnectNeeded (cleared on Connected, never set by stale reader)
    initialConnectActive,  \* BOOLEAN: ConnectAndHelloAsync driver running
    reconnectLoopActive,   \* BOOLEAN: TryReconnectAsync driver running
    fatalRejected,         \* BOOLEAN: fatal handshake rejection occurred
    permanentLossNotified, \* BOOLEAN: ConnectionLostPermanently fired (at most once, only in Terminated)
    runnerAlive            \* BOOLEAN: IsProcessAlive(RunnerPid)

vars == <<connState, pipeStatus, readerPending, reconnectNeeded, initialConnectActive,
          reconnectLoopActive, fatalRejected, permanentLossNotified, runnerAlive>>

TypeOK ==
    /\ connState \in {"Disconnected", "InitialConnecting", "Connected", "Reconnecting", "Terminated"}
    /\ pipeStatus \in {"None", "PrivateHandshake", "PublishedActive"}
    /\ readerPending \in {"None", "Stale", "Current"}
    /\ reconnectNeeded \in BOOLEAN
    /\ initialConnectActive \in BOOLEAN
    /\ reconnectLoopActive \in BOOLEAN
    /\ fatalRejected \in BOOLEAN
    /\ permanentLossNotified \in BOOLEAN
    /\ runnerAlive \in BOOLEAN

Init ==
    /\ connState = "Disconnected"
    /\ pipeStatus = "None"
    /\ readerPending = "None"
    /\ reconnectNeeded = FALSE
    /\ initialConnectActive = FALSE
    /\ reconnectLoopActive = FALSE
    /\ fatalRejected = FALSE
    /\ permanentLossNotified = FALSE
    /\ runnerAlive = TRUE

(* Start ConnectAndHelloAsync: Disconnected -> InitialConnecting with private _handshakePipe *)
StartInitialConnect ==
    /\ connState = "Disconnected"
    /\ runnerAlive
    /\ connState' = "InitialConnecting"
    /\ pipeStatus' = "PrivateHandshake"
    /\ initialConnectActive' = TRUE
    /\ UNCHANGED <<readerPending, reconnectNeeded, reconnectLoopActive,
                   fatalRejected, permanentLossNotified, runnerAlive>>

(* Initial hello succeeds: publishes _pipe, clears _reconnectNeeded, enters Connected *)
InitialHelloSucceeds ==
    /\ connState = "InitialConnecting"
    /\ pipeStatus = "PrivateHandshake"
    /\ connState' = "Connected"
    /\ pipeStatus' = "PublishedActive"
    /\ reconnectNeeded' = FALSE
    /\ initialConnectActive' = FALSE
    /\ UNCHANGED <<readerPending, reconnectLoopActive, fatalRejected, permanentLossNotified, runnerAlive>>

(* Initial hello fails transiently: AbortPipe wakes reader as Stale, stays InitialConnecting *)
InitialHelloTransientFail ==
    /\ connState = "InitialConnecting"
    /\ pipeStatus = "PrivateHandshake"
    /\ pipeStatus' = "None"
    /\ readerPending' = "Stale"
    /\ UNCHANGED <<connState, reconnectNeeded, initialConnectActive, reconnectLoopActive,
                   fatalRejected, permanentLossNotified, runnerAlive>>

(* ConnectAndHelloAsync retries next backoff attempt *)
InitialRetryConnect ==
    /\ connState = "InitialConnecting"
    /\ pipeStatus = "None"
    /\ runnerAlive
    /\ pipeStatus' = "PrivateHandshake"
    /\ UNCHANGED <<connState, readerPending, reconnectNeeded, initialConnectActive,
                   reconnectLoopActive, fatalRejected, permanentLossNotified, runnerAlive>>

(* Initial connect stops when runner exited: reverts InitialConnecting -> Disconnected *)
InitialGiveUpRunnerDead ==
    /\ connState = "InitialConnecting"
    /\ pipeStatus = "None"
    /\ ~runnerAlive
    /\ connState' = "Disconnected"
    /\ initialConnectActive' = FALSE
    /\ UNCHANGED <<pipeStatus, readerPending, reconnectNeeded, reconnectLoopActive,
                   fatalRejected, permanentLossNotified, runnerAlive>>

(* Fatal rejection during initial hello: atomically InitialConnecting -> Terminated *)
InitialHelloFatalReject ==
    /\ connState = "InitialConnecting"
    /\ pipeStatus = "PrivateHandshake"
    /\ connState' = "Terminated"
    /\ pipeStatus' = "None"
    /\ readerPending' = "Stale"
    /\ reconnectNeeded' = FALSE
    /\ initialConnectActive' = FALSE
    /\ fatalRejected' = TRUE
    /\ UNCHANGED <<reconnectLoopActive, permanentLossNotified, runnerAlive>>

(* Reply timeout isolation: post-write reply timeout fails only that RPC; pipe stays PublishedActive *)
ReplyTimeoutIsolated ==
    /\ connState = "Connected"
    /\ pipeStatus = "PublishedActive"
    /\ UNCHANGED vars

(* Unexpected EOF, overlapped read cancellation, or aborted partial write while Connected *)
ConnectedPipeDrops ==
    /\ connState = "Connected"
    /\ pipeStatus = "PublishedActive"
    /\ pipeStatus' = "None"
    /\ readerPending' = "Current"
    /\ UNCHANGED <<connState, reconnectNeeded, initialConnectActive, reconnectLoopActive,
                   fatalRejected, permanentLossNotified, runnerAlive>>

(* Active pipe ReadLoop exits while Connected: atomically Connected -> Reconnecting, sets _reconnectNeeded *)
ReadLoopStartsReconnect ==
    /\ readerPending = "Current"
    /\ connState = "Connected"
    /\ connState' = "Reconnecting"
    /\ readerPending' = "None"
    /\ reconnectNeeded' = TRUE
    /\ reconnectLoopActive' = TRUE
    /\ UNCHANGED <<pipeStatus, initialConnectActive, fatalRejected, permanentLossNotified, runnerAlive>>

(* Stale reader (pipeId /= _activePipeId) NEVER sets _reconnectNeeded or starts reconnect *)
ReadLoopIgnored ==
    /\ readerPending /= "None"
    /\ (readerPending = "Stale" \/ connState /= "Connected")
    /\ readerPending' = "None"
    /\ UNCHANGED <<connState, pipeStatus, reconnectNeeded, initialConnectActive,
                   reconnectLoopActive, fatalRejected, permanentLossNotified, runnerAlive>>

(* TryReconnectAsync clears _reconnectNeeded, opens private _handshakePipe, runs hello + replay *)
ReconnectOpenPipe ==
    /\ connState = "Reconnecting"
    /\ pipeStatus = "None"
    /\ runnerAlive
    /\ pipeStatus' = "PrivateHandshake"
    /\ reconnectNeeded' = FALSE
    /\ UNCHANGED <<connState, readerPending, initialConnectActive, reconnectLoopActive,
                   fatalRejected, permanentLossNotified, runnerAlive>>

(* Reconnect replay succeeds (no drop during replay): publishes _pipe, clears _reconnectNeeded, commits Connected *)
ReconnectSucceeds ==
    /\ connState = "Reconnecting"
    /\ pipeStatus = "PrivateHandshake"
    /\ ~reconnectNeeded
    /\ connState' = "Connected"
    /\ pipeStatus' = "PublishedActive"
    /\ reconnectNeeded' = FALSE
    /\ reconnectLoopActive' = FALSE
    /\ UNCHANGED <<readerPending, initialConnectActive, fatalRejected, permanentLossNotified, runnerAlive>>

(* Active reconnect pipe drops during replay: sets _reconnectNeeded = TRUE and retries cleanly *)
ReconnectTransientFail ==
    /\ connState = "Reconnecting"
    /\ pipeStatus = "PrivateHandshake"
    /\ pipeStatus' = "None"
    /\ readerPending' = "Stale"
    /\ reconnectNeeded' = TRUE
    /\ UNCHANGED <<connState, initialConnectActive, reconnectLoopActive,
                   fatalRejected, permanentLossNotified, runnerAlive>>

(* Fatal rejection on reconnect: atomically Reconnecting -> Terminated & notifies ConnectionLostPermanently once *)
ReconnectFatalReject ==
    /\ connState = "Reconnecting"
    /\ pipeStatus = "PrivateHandshake"
    /\ connState' = "Terminated"
    /\ pipeStatus' = "None"
    /\ readerPending' = "Stale"
    /\ reconnectNeeded' = FALSE
    /\ reconnectLoopActive' = FALSE
    /\ fatalRejected' = TRUE
    /\ permanentLossNotified' = TRUE
    /\ UNCHANGED <<initialConnectActive, runnerAlive>>

(* One-shot liveness-fail termination: !IsTrackedProcessAlive transitions atomically to Terminated
   and invokes ConnectionLostPermanently directly without a second liveness re-check *)
ReconnectRunnerDeadOneShot ==
    /\ connState = "Reconnecting"
    /\ pipeStatus = "None"
    /\ ~runnerAlive
    /\ connState' = "Terminated"
    /\ reconnectNeeded' = FALSE
    /\ reconnectLoopActive' = FALSE
    /\ permanentLossNotified' = TRUE
    /\ UNCHANGED <<pipeStatus, readerPending, initialConnectActive, fatalRejected, runnerAlive>>

(* Runner exits externally: if a reconnect handshake pipe is open, ReadLoopAsync sees
   pipeId == _activePipeId in Reconnecting and sets _reconnectNeeded = TRUE *)
RunnerExits ==
    /\ runnerAlive
    /\ runnerAlive' = FALSE
    /\ pipeStatus' = "None"
    /\ readerPending' = IF pipeStatus = "PublishedActive" THEN "Current"
                        ELSE IF pipeStatus = "PrivateHandshake" THEN "Stale"
                        ELSE readerPending
    /\ reconnectNeeded' = IF connState = "Reconnecting" /\ pipeStatus = "PrivateHandshake"
                          THEN TRUE ELSE reconnectNeeded
    /\ UNCHANGED <<connState, initialConnectActive, reconnectLoopActive,
                   fatalRejected, permanentLossNotified>>

(* Intentional Close, SendUiClosingAsync, QuitAppAsync, app.quitting, or Dispose *)
CloseOrDispose ==
    /\ connState /= "Terminated"
    /\ connState' = "Terminated"
    /\ pipeStatus' = "None"
    /\ readerPending' = IF pipeStatus /= "None" THEN "Stale" ELSE readerPending
    /\ reconnectNeeded' = FALSE
    /\ initialConnectActive' = FALSE
    /\ reconnectLoopActive' = FALSE
    /\ UNCHANGED <<fatalRejected, permanentLossNotified, runnerAlive>>

Done ==
    /\ connState = "Terminated"
    /\ readerPending = "None"
    /\ UNCHANGED vars

Next ==
    \/ StartInitialConnect
    \/ InitialHelloSucceeds
    \/ InitialHelloTransientFail
    \/ InitialRetryConnect
    \/ InitialGiveUpRunnerDead
    \/ InitialHelloFatalReject
    \/ ReplyTimeoutIsolated
    \/ ConnectedPipeDrops
    \/ ReadLoopStartsReconnect
    \/ ReadLoopIgnored
    \/ ReconnectOpenPipe
    \/ ReconnectSucceeds
    \/ ReconnectTransientFail
    \/ ReconnectFatalReject
    \/ ReconnectRunnerDeadOneShot
    \/ RunnerExits
    \/ CloseOrDispose
    \/ Done

(* === Safety Invariants === *)

NoConcurrentReconnectDuringInitialConnect ==
    ~(initialConnectActive /\ reconnectLoopActive)

NoReconnectAfterFatalRejection ==
    ~(fatalRejected /\ reconnectLoopActive)

HandshakePipeNeverPublishedEarly ==
    (pipeStatus = "PublishedActive") => (connState = "Connected")

ConnectedNeverHasStaleReconnectNeeded ==
    (connState = "Connected" /\ pipeStatus = "PublishedActive") => ~reconnectNeeded

TerminatedIsAbsorbingAndQuiet ==
    (connState = "Terminated") =>
        (~initialConnectActive /\ ~reconnectLoopActive /\ pipeStatus = "None" /\ ~reconnectNeeded)

PermanentLossOnlyWhenTerminated ==
    permanentLossNotified => (connState = "Terminated")

FatalRejectionForcesTerminated ==
    fatalRejected => (connState = "Terminated")

=============================================================================
