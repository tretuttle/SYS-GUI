------------------------- MODULE RunnerClientBuggy -------------------------
(*
  Formal model of Services/RunnerClient.cs prior to the connection state machine fix.
  Models the implicit state machine encoded by scattered booleans/ints:
  _reconnecting, _reconnectNeeded, _intentionalClose, _disposed, _pipe,
  without an explicit RunnerConnectionState enum or _initialHandshakeCompleted guard.
*)
EXTENDS Naturals

VARIABLES
    initPhase,          \* "Idle" | "PipeOpenHelloPending" | "RetryingInitial" | "Completed" | "Aborted"
    pipeAttached,       \* BOOLEAN: _pipe != null
    readerPendingExit,  \* BOOLEAN: a ReadLoopAsync task for a closed/aborted pipe is unwinding
    reconnecting,       \* BOOLEAN: _reconnecting == 1 (TryReconnectAsync active)
    reconnectPhase,     \* "None" | "Backoff" | "PipeOpenHelloPending"
    fatalRejected,      \* BOOLEAN: unauthorized_role / protocol_mismatch / PID mismatch observed
    intentionalClose,   \* BOOLEAN: _intentionalClose (SendUiClosingAsync / QuitAppAsync / app.quitting / Dispose)
    disposed,           \* BOOLEAN: _disposed (Dispose called)
    runnerAlive         \* BOOLEAN: IsProcessAlive(RunnerPid)

vars == <<initPhase, pipeAttached, readerPendingExit, reconnecting, reconnectPhase,
          fatalRejected, intentionalClose, disposed, runnerAlive>>

TypeOK ==
    /\ initPhase \in {"Idle", "PipeOpenHelloPending", "RetryingInitial", "Completed", "Aborted"}
    /\ pipeAttached \in BOOLEAN
    /\ readerPendingExit \in BOOLEAN
    /\ reconnecting \in BOOLEAN
    /\ reconnectPhase \in {"None", "Backoff", "PipeOpenHelloPending"}
    /\ fatalRejected \in BOOLEAN
    /\ intentionalClose \in BOOLEAN
    /\ disposed \in BOOLEAN
    /\ runnerAlive \in BOOLEAN

Init ==
    /\ initPhase = "Idle"
    /\ pipeAttached = FALSE
    /\ readerPendingExit = FALSE
    /\ reconnecting = FALSE
    /\ reconnectPhase = "None"
    /\ fatalRejected = FALSE
    /\ intentionalClose = FALSE
    /\ disposed = FALSE
    /\ runnerAlive = TRUE

(* ConnectOnceAndHelloAsync connects pipe, assigns _pipe, spawns ReadLoopAsync, sends hello *)
StartInitialConnect ==
    /\ initPhase = "Idle"
    /\ ~intentionalClose /\ ~disposed /\ runnerAlive
    /\ initPhase' = "PipeOpenHelloPending"
    /\ pipeAttached' = TRUE
    /\ UNCHANGED <<readerPendingExit, reconnecting, reconnectPhase, fatalRejected,
                   intentionalClose, disposed, runnerAlive>>

(* hello succeeds during initial connect *)
InitialHelloSucceeds ==
    /\ initPhase = "PipeOpenHelloPending"
    /\ pipeAttached /\ ~intentionalClose /\ ~disposed
    /\ initPhase' = "Completed"
    /\ UNCHANGED <<pipeAttached, readerPendingExit, reconnecting, reconnectPhase,
                   fatalRejected, intentionalClose, disposed, runnerAlive>>

(* Transient error or timeout during initial hello: catch calls AbortPipe and retries *)
InitialHelloTransientFail ==
    /\ initPhase = "PipeOpenHelloPending"
    /\ pipeAttached
    /\ initPhase' = "RetryingInitial"
    /\ pipeAttached' = FALSE
    /\ readerPendingExit' = TRUE
    /\ UNCHANGED <<reconnecting, reconnectPhase, fatalRejected,
                   intentionalClose, disposed, runnerAlive>>

(* Next attempt in ConnectAndHelloAsync backoff loop *)
InitialRetryConnect ==
    /\ initPhase = "RetryingInitial"
    /\ ~pipeAttached /\ ~intentionalClose /\ ~disposed /\ runnerAlive
    /\ initPhase' = "PipeOpenHelloPending"
    /\ pipeAttached' = TRUE
    /\ UNCHANGED <<readerPendingExit, reconnecting, reconnectPhase, fatalRejected,
                   intentionalClose, disposed, runnerAlive>>

(* Fatal rejection (unauthorized_role / protocol_mismatch): AbortPipe wakes ReadLoop, rethrows without terminal latch *)
InitialHelloFatalReject ==
    /\ initPhase = "PipeOpenHelloPending"
    /\ pipeAttached
    /\ initPhase' = "Aborted"
    /\ pipeAttached' = FALSE
    /\ readerPendingExit' = TRUE
    /\ fatalRejected' = TRUE
    /\ UNCHANGED <<reconnecting, reconnectPhase, intentionalClose, disposed, runnerAlive>>

(* Unexpected pipe drop after initial connect succeeded *)
ConnectedPipeDrops ==
    /\ initPhase = "Completed"
    /\ pipeAttached /\ ~reconnecting
    /\ pipeAttached' = FALSE
    /\ readerPendingExit' = TRUE
    /\ UNCHANGED <<initPhase, reconnecting, reconnectPhase, fatalRejected,
                   intentionalClose, disposed, runnerAlive>>

(* ReadLoopAsync teardown: _pipe is null, !_intentionalClose && !_disposed -> starts TryReconnectAsync *)
ReadLoopStartsReconnect ==
    /\ readerPendingExit
    /\ ~pipeAttached
    /\ ~intentionalClose /\ ~disposed
    /\ ~reconnecting
    /\ readerPendingExit' = FALSE
    /\ reconnecting' = TRUE
    /\ reconnectPhase' = "Backoff"
    /\ UNCHANGED <<initPhase, pipeAttached, fatalRejected, intentionalClose, disposed, runnerAlive>>

(* ReadLoopAsync exits without starting a new reconnect *)
ReadLoopExitsNoReconnect ==
    /\ readerPendingExit
    /\ (pipeAttached \/ reconnecting \/ intentionalClose \/ disposed)
    /\ readerPendingExit' = FALSE
    /\ UNCHANGED <<initPhase, pipeAttached, reconnecting, reconnectPhase, fatalRejected,
                   intentionalClose, disposed, runnerAlive>>

(* TryReconnectAsync backoff completes and opens a new pipe + sends hello *)
ReconnectOpenPipe ==
    /\ reconnecting /\ reconnectPhase = "Backoff"
    /\ ~intentionalClose /\ ~disposed /\ runnerAlive
    /\ pipeAttached' = TRUE
    /\ reconnectPhase' = "PipeOpenHelloPending"
    /\ UNCHANGED <<initPhase, readerPendingExit, reconnecting, fatalRejected,
                   intentionalClose, disposed, runnerAlive>>

(* TryReconnectAsync hello + ui.ready + monitor.set succeed; finally resets _reconnecting = 0 *)
ReconnectSucceeds ==
    /\ reconnecting /\ reconnectPhase = "PipeOpenHelloPending"
    /\ pipeAttached /\ ~intentionalClose /\ ~disposed
    /\ reconnecting' = FALSE
    /\ reconnectPhase' = "None"
    /\ UNCHANGED <<initPhase, pipeAttached, readerPendingExit, fatalRejected,
                   intentionalClose, disposed, runnerAlive>>

(* TryReconnectAsync fatal rejection: AbortPipe wakes ReadLoop, finally resets _reconnecting = 0 without terminal latch *)
ReconnectFatalReject ==
    /\ reconnecting /\ reconnectPhase = "PipeOpenHelloPending"
    /\ pipeAttached
    /\ pipeAttached' = FALSE
    /\ readerPendingExit' = TRUE
    /\ fatalRejected' = TRUE
    /\ reconnecting' = FALSE
    /\ reconnectPhase' = "None"
    /\ UNCHANGED <<initPhase, intentionalClose, disposed, runnerAlive>>

(* TryReconnectAsync detects !IsProcessAlive(RunnerPid) *)
ReconnectRunnerDead ==
    /\ reconnecting /\ reconnectPhase = "Backoff"
    /\ ~runnerAlive
    /\ reconnecting' = FALSE
    /\ reconnectPhase' = "None"
    /\ UNCHANGED <<initPhase, pipeAttached, readerPendingExit, fatalRejected,
                   intentionalClose, disposed, runnerAlive>>

(* Runner process terminates *)
RunnerExits ==
    /\ runnerAlive
    /\ runnerAlive' = FALSE
    /\ pipeAttached' = FALSE
    /\ readerPendingExit' = IF pipeAttached THEN TRUE ELSE readerPendingExit
    /\ reconnectPhase' = IF reconnecting /\ reconnectPhase = "PipeOpenHelloPending"
                         THEN "Backoff" ELSE reconnectPhase
    /\ UNCHANGED <<initPhase, reconnecting, fatalRejected, intentionalClose, disposed>>

(* Intentional close / app.quitting / Dispose *)
CloseAndDispose ==
    /\ (~intentionalClose \/ ~disposed)
    /\ intentionalClose' = TRUE
    /\ disposed' = TRUE
    /\ pipeAttached' = FALSE
    /\ reconnecting' = FALSE
    /\ reconnectPhase' = "None"
    /\ readerPendingExit' = FALSE
    /\ UNCHANGED <<initPhase, fatalRejected, runnerAlive>>

(* Stuttering end-state action when client is disposed *)
Done ==
    /\ disposed
    /\ UNCHANGED vars

Next ==
    \/ StartInitialConnect
    \/ InitialHelloSucceeds
    \/ InitialHelloTransientFail
    \/ InitialRetryConnect
    \/ InitialHelloFatalReject
    \/ ConnectedPipeDrops
    \/ ReadLoopStartsReconnect
    \/ ReadLoopExitsNoReconnect
    \/ ReconnectOpenPipe
    \/ ReconnectSucceeds
    \/ ReconnectFatalReject
    \/ ReconnectRunnerDead
    \/ RunnerExits
    \/ CloseAndDispose
    \/ Done

(* === Safety Invariants === *)

NoConcurrentReconnectDuringInitialConnect ==
    ~(initPhase \in {"PipeOpenHelloPending", "RetryingInitial"} /\ reconnecting)

NoReconnectAfterFatalRejection ==
    ~(fatalRejected /\ reconnecting)

=============================================================================
