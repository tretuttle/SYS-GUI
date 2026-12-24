-------------------------- MODULE PipeServerFixed --------------------------
(*
  Formal model of the FIXED native/syshub-runner/src/pipe.rs accept_loop at HEAD 6d9a1a6.
  Matches the implemented explicit PipeAcceptState enum verbatim:
    Listening | Recovering | HandingOff | ShuttingDown

  Create-before-drop & DisconnectNamedPipe reuse invariants:
  - In Recovering (!connected), create replacement handle BEFORE dropping failed handle;
    if CreateNamedPipeW fails transiently, call DisconnectNamedPipe and reuse the open handle
    so open server instances NEVER reach 0.
  - In HandingOff (connected), create next listening handle BEFORE handing off connected
    handle to spawn_client_io so open server instances remain >= 1 across all client churn.
*)
EXTENDS Naturals

MaxClients == 2

VARIABLES
    running,               \* BOOLEAN: ~shutdown_flag
    acceptState,           \* "Listening" | "Recovering" | "HandingOff" | "ShuttingDown"
    pendingHandle,         \* 0..1: pending_pipe.is_some()
    activeHandle,          \* 0..1: active_pipe.is_some() (held across Listening/Recovering/HandingOff)
    activeClientHandles,   \* 0..MaxClients: open server handles inside spawned client I/O threads
    clientSawFileNotFound  \* BOOLEAN: ghost probe — MUST remain FALSE in every reachable state

vars == <<running, acceptState, pendingHandle, activeHandle,
          activeClientHandles, clientSawFileNotFound>>

TotalLiveInstances == pendingHandle + activeHandle + activeClientHandles

TypeOK ==
    /\ running \in BOOLEAN
    /\ acceptState \in {"Listening", "Recovering", "HandingOff", "ShuttingDown"}
    /\ pendingHandle \in 0..1
    /\ activeHandle \in 0..1
    /\ activeClientHandles \in 0..MaxClients
    /\ clientSawFileNotFound \in BOOLEAN

Init ==
    (* PipeServer::start synchronously creates first_pipe with FILE_FLAG_FIRST_PIPE_INSTANCE *)
    /\ running = TRUE
    /\ acceptState = "Listening"
    /\ pendingHandle = 0
    /\ activeHandle = 1
    /\ activeClientHandles = 0
    /\ clientSawFileNotFound = FALSE

(* Client connects and aborts before accept completes (!connected) -> Recovering with activeHandle still open *)
ConnectTransientFail ==
    /\ running
    /\ acceptState = "Listening"
    /\ activeHandle = 1
    /\ pendingHandle = 0
    /\ acceptState' = "Recovering"
    /\ UNCHANGED <<running, pendingHandle, activeHandle, activeClientHandles, clientSawFileNotFound>>

(* Recovering step 1a: CreateNamedPipeW succeeds BEFORE dropping failed handle -> 2 handles open *)
RecoverCreateReplacement ==
    /\ running
    /\ acceptState = "Recovering"
    /\ activeHandle = 1
    /\ pendingHandle = 0
    /\ pendingHandle' = 1
    /\ UNCHANGED <<running, acceptState, activeHandle, activeClientHandles, clientSawFileNotFound>>

(* Recovering step 2: drop failed handle ONLY AFTER replacement exists and resume Listening *)
RecoverDropFailedAndListen ==
    /\ running
    /\ acceptState = "Recovering"
    /\ activeHandle = 1
    /\ pendingHandle = 1
    /\ pendingHandle' = 0
    /\ activeHandle' = 1
    /\ acceptState' = "Listening"
    /\ UNCHANGED <<running, activeClientHandles, clientSawFileNotFound>>

(* Recovering step 1b (pipe.rs:510-514): CreateNamedPipeW fails -> DisconnectNamedPipe and reuse open handle *)
RecoverReuseViaDisconnect ==
    /\ running
    /\ acceptState = "Recovering"
    /\ activeHandle = 1
    /\ pendingHandle = 0
    /\ acceptState' = "Listening"
    /\ UNCHANGED <<running, pendingHandle, activeHandle, activeClientHandles, clientSawFileNotFound>>

(* Client connects cleanly -> HandingOff with connected handle still held *)
ConnectSucceeds ==
    /\ running
    /\ acceptState = "Listening"
    /\ activeHandle = 1
    /\ pendingHandle = 0
    /\ activeClientHandles < MaxClients
    /\ acceptState' = "HandingOff"
    /\ UNCHANGED <<running, pendingHandle, activeHandle, activeClientHandles, clientSawFileNotFound>>

(* HandingOff step 1: create next listening instance BEFORE spawning client I/O -> 2+ handles open *)
HandoffCreateNext ==
    /\ running
    /\ acceptState = "HandingOff"
    /\ activeHandle = 1
    /\ pendingHandle = 0
    /\ pendingHandle' = 1
    /\ UNCHANGED <<running, acceptState, activeHandle, activeClientHandles, clientSawFileNotFound>>

(* HandingOff step 2: spawn client I/O and promote next listening handle -> Listening *)
HandoffSpawnAndListen ==
    /\ running
    /\ acceptState = "HandingOff"
    /\ activeHandle = 1
    /\ pendingHandle = 1
    /\ activeClientHandles < MaxClients
    /\ pendingHandle' = 0
    /\ activeHandle' = 1
    /\ activeClientHandles' = activeClientHandles + 1
    /\ acceptState' = "Listening"
    /\ UNCHANGED <<running, clientSawFileNotFound>>

ActiveClientDisconnects ==
    /\ activeClientHandles > 0
    /\ activeClientHandles' = activeClientHandles - 1
    /\ UNCHANGED <<running, acceptState, pendingHandle, activeHandle, clientSawFileNotFound>>

ClientConnectHitsFileNotFound ==
    /\ running
    /\ TotalLiveInstances = 0
    /\ ~clientSawFileNotFound
    /\ clientSawFileNotFound' = TRUE
    /\ UNCHANGED <<running, acceptState, pendingHandle, activeHandle, activeClientHandles>>

BeginShutdown ==
    /\ running
    /\ running' = FALSE
    /\ acceptState' = "ShuttingDown"
    /\ pendingHandle' = 0
    /\ activeHandle' = 0
    /\ UNCHANGED <<activeClientHandles, clientSawFileNotFound>>

Done ==
    /\ ~running
    /\ activeClientHandles = 0
    /\ UNCHANGED vars

Next ==
    \/ ConnectTransientFail
    \/ RecoverCreateReplacement
    \/ RecoverDropFailedAndListen
    \/ RecoverReuseViaDisconnect
    \/ ConnectSucceeds
    \/ HandoffCreateNext
    \/ HandoffSpawnAndListen
    \/ ActiveClientDisconnects
    \/ ClientConnectHitsFileNotFound
    \/ BeginShutdown
    \/ Done

(* === Safety Invariants === *)

PipeAlwaysExistsWhileRunning ==
    running => (TotalLiveInstances >= 1)

AcceptLoopAlwaysHoldsHandle ==
    running => (activeHandle + pendingHandle >= 1)

NoClientFileNotFoundWhileRunning ==
    ~clientSawFileNotFound

ShuttingDownReleasesAcceptHandles ==
    ~running => (activeHandle = 0 /\ pendingHandle = 0)

=============================================================================
