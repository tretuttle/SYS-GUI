-------------------------- MODULE PipeServerBuggy --------------------------
(*
  Formal model of native/syshub-runner/src/pipe.rs accept_loop at HEAD 7d151d0 (pre-fix).
  Models the drop-before-create !connected path and best-effort post-accept create:
  when the last open server handle is dropped before CreateNamedPipeW creates a
  replacement, \Device\NamedPipe\<name> vanishes from the Windows kernel while
  PipeServer is still running, causing ERROR_FILE_NOT_FOUND on concurrent connects.
*)
EXTENDS Naturals

MaxClients == 2

VARIABLES
    running,               \* BOOLEAN: ~shutdown_flag
    acceptPhase,           \* "TakeOrCreate" | "WaitingConnect" | "AcceptFailed" | "AcceptSucceeded" | "Stopped"
    pendingHandle,         \* 0..1: pending_pipe.is_some()
    acceptHandle,          \* 0..1: local `pipe` owned by accept_loop
    activeClientHandles,   \* 0..MaxClients: open server handles inside spawned client I/O threads
    clientSawFileNotFound  \* BOOLEAN: concurrent CreateFileW observed 0 live instances while running

vars == <<running, acceptPhase, pendingHandle, acceptHandle,
          activeClientHandles, clientSawFileNotFound>>

TotalLiveInstances == pendingHandle + acceptHandle + activeClientHandles

TypeOK ==
    /\ running \in BOOLEAN
    /\ acceptPhase \in {"TakeOrCreate", "WaitingConnect", "AcceptFailed", "AcceptSucceeded", "Stopped"}
    /\ pendingHandle \in 0..1
    /\ acceptHandle \in 0..1
    /\ activeClientHandles \in 0..MaxClients
    /\ clientSawFileNotFound \in BOOLEAN

Init ==
    /\ running = TRUE
    /\ acceptPhase = "TakeOrCreate"
    /\ pendingHandle = 1
    /\ acceptHandle = 0
    /\ activeClientHandles = 0
    /\ clientSawFileNotFound = FALSE

TakePendingPipe ==
    /\ running
    /\ acceptPhase = "TakeOrCreate"
    /\ pendingHandle = 1
    /\ acceptHandle = 0
    /\ pendingHandle' = 0
    /\ acceptHandle' = 1
    /\ acceptPhase' = "WaitingConnect"
    /\ UNCHANGED <<running, activeClientHandles, clientSawFileNotFound>>

CreateReplacementPipe ==
    /\ running
    /\ acceptPhase = "TakeOrCreate"
    /\ pendingHandle = 0
    /\ acceptHandle = 0
    /\ acceptHandle' = 1
    /\ acceptPhase' = "WaitingConnect"
    /\ UNCHANGED <<running, pendingHandle, activeClientHandles, clientSawFileNotFound>>

ConnectSucceeds ==
    /\ running
    /\ acceptPhase = "WaitingConnect"
    /\ acceptHandle = 1
    /\ activeClientHandles < MaxClients
    /\ acceptPhase' = "AcceptSucceeded"
    /\ UNCHANGED <<running, pendingHandle, acceptHandle, activeClientHandles, clientSawFileNotFound>>

ConnectTransientFail ==
    /\ running
    /\ acceptPhase = "WaitingConnect"
    /\ acceptHandle = 1
    /\ acceptPhase' = "AcceptFailed"
    /\ UNCHANGED <<running, pendingHandle, acceptHandle, activeClientHandles, clientSawFileNotFound>>

(* BUG (7d151d0 pipe.rs:465-469): drops failed pipe BEFORE creating replacement *)
DropFailedPipeBeforeCreate ==
    /\ running
    /\ acceptPhase = "AcceptFailed"
    /\ acceptHandle = 1
    /\ acceptHandle' = 0
    /\ acceptPhase' = "TakeOrCreate"
    /\ UNCHANGED <<running, pendingHandle, activeClientHandles, clientSawFileNotFound>>

CreateNextAndSpawnClient ==
    /\ running
    /\ acceptPhase = "AcceptSucceeded"
    /\ acceptHandle = 1
    /\ pendingHandle = 0
    /\ activeClientHandles < MaxClients
    /\ pendingHandle' = 1
    /\ acceptHandle' = 0
    /\ activeClientHandles' = activeClientHandles + 1
    /\ acceptPhase' = "TakeOrCreate"
    /\ UNCHANGED <<running, clientSawFileNotFound>>

CreateNextFailsAndSpawnClient ==
    /\ running
    /\ acceptPhase = "AcceptSucceeded"
    /\ acceptHandle = 1
    /\ pendingHandle = 0
    /\ activeClientHandles < MaxClients
    /\ acceptHandle' = 0
    /\ activeClientHandles' = activeClientHandles + 1
    /\ acceptPhase' = "TakeOrCreate"
    /\ UNCHANGED <<running, pendingHandle, clientSawFileNotFound>>

ActiveClientDisconnects ==
    /\ activeClientHandles > 0
    /\ activeClientHandles' = activeClientHandles - 1
    /\ UNCHANGED <<running, acceptPhase, pendingHandle, acceptHandle, clientSawFileNotFound>>

ClientConnectHitsFileNotFound ==
    /\ running
    /\ TotalLiveInstances = 0
    /\ ~clientSawFileNotFound
    /\ clientSawFileNotFound' = TRUE
    /\ UNCHANGED <<running, acceptPhase, pendingHandle, acceptHandle, activeClientHandles>>

BeginShutdown ==
    /\ running
    /\ running' = FALSE
    /\ acceptPhase' = "Stopped"
    /\ pendingHandle' = 0
    /\ acceptHandle' = 0
    /\ UNCHANGED <<activeClientHandles, clientSawFileNotFound>>

Done ==
    /\ ~running
    /\ activeClientHandles = 0
    /\ UNCHANGED vars

Next ==
    \/ TakePendingPipe
    \/ CreateReplacementPipe
    \/ ConnectSucceeds
    \/ ConnectTransientFail
    \/ DropFailedPipeBeforeCreate
    \/ CreateNextAndSpawnClient
    \/ CreateNextFailsAndSpawnClient
    \/ ActiveClientDisconnects
    \/ ClientConnectHitsFileNotFound
    \/ BeginShutdown
    \/ Done

(* === Safety Invariants === *)

PipeAlwaysExistsWhileRunning ==
    running => (TotalLiveInstances >= 1)

NoClientFileNotFoundWhileRunning ==
    ~clientSawFileNotFound

=============================================================================
