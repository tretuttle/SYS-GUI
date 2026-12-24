-------------------- MODULE RehydrateWireOrderingFixed --------------------
(*
  Formal model of FIXED RunnerClient first-connect & reconnect wire ordering (Wave 6c):
  - NO fictitious SettingsService revision field! Ordering relies strictly on:
    1. First-connect subscriber registration (or pre-dispatcher queue) BEFORE
       ConnectAndHelloAsync starts ReadLoopAsync (App.xaml.cs / RunnerClient.cs, Opus #6) ->
       0 dropped post-hello events on initial connect!
    2. Synchronous FIFO reader-loop enqueue of SnapshotRehydrated(hello, pipeId) inside
       ProcessInboundLine BEFORE reading the next wire line on BOTH initial connect (epoch 1)
       and reconnect (epoch 2).
    3. DispatchForEpoch(pipeId, ...) dropping stale callbacks from superseded epoch 1
       after reconnect bumps ConnectionEpoch to 2.
    4. ReconnectCompleted(pipeId) firing strictly after SnapshotRehydrated on that epoch.
*)
EXTENDS Naturals, Sequences

VARIABLES
    subscribersReady,     \* BOOLEAN: services registered BEFORE ConnectAndHelloAsync (starts TRUE)
    activeEpoch,          \* 1..2: ConnectionEpoch (1 = first connect, 2 = reconnect)
    runnerAcquireActive,  \* BOOLEAN: Runner active_acquire.is_some()
    runnerSettingsVal,    \* "v1" | "v2": concrete Runner settings value (no fictitious wire rev!)
    wirePhase,            \* "Connecting" | "HelloOnWire" | "Streaming" | "Drained"
    helloAcq,             \* BOOLEAN: acquireActive captured in current hello
    helloSettingsVal,     \* "v1" | "v2": settings captured in current hello
    acquireExitOnWire,    \* BOOLEAN: acquire.exit queued on current pipe after hello
    settingsEventOnWire,  \* BOOLEAN: settings.changed("v2") queued on current pipe after hello
    uiQueue,              \* FIFO DispatcherQueue (or pre-dispatcher queue) of epoch-tagged callbacks
    uiAcquireActive,      \* BOOLEAN: ToolLauncherService._isAcquireActive
    uiSettingsVal,        \* "v1" | "v2": SettingsService.Current
    uiHelloAppliedEpoch,  \* 0..2: latest epoch whose SnapshotRehydrated ran
    reconnectDoneEpoch,   \* 0..2: latest epoch whose ReconnectCompleted ran
    eventDropped,         \* BOOLEAN: ghost observer — MUST remain FALSE
    eventBeforeHello      \* BOOLEAN: ghost observer — TRUE if post-hello event ran before hello on same epoch

vars == <<subscribersReady, activeEpoch, runnerAcquireActive, runnerSettingsVal,
          wirePhase, helloAcq, helloSettingsVal, acquireExitOnWire, settingsEventOnWire,
          uiQueue, uiAcquireActive, uiSettingsVal, uiHelloAppliedEpoch,
          reconnectDoneEpoch, eventDropped, eventBeforeHello>>

TypeOK ==
    /\ subscribersReady \in BOOLEAN
    /\ activeEpoch \in 1..2
    /\ runnerAcquireActive \in BOOLEAN
    /\ runnerSettingsVal \in {"v1", "v2"}
    /\ wirePhase \in {"Connecting", "HelloOnWire", "Streaming", "Drained"}
    /\ helloAcq \in BOOLEAN
    /\ helloSettingsVal \in {"v1", "v2"}
    /\ acquireExitOnWire \in BOOLEAN
    /\ settingsEventOnWire \in BOOLEAN
    /\ Len(uiQueue) <= 6
    /\ uiAcquireActive \in BOOLEAN
    /\ uiSettingsVal \in {"v1", "v2"}
    /\ uiHelloAppliedEpoch \in 0..2
    /\ reconnectDoneEpoch \in 0..2
    /\ eventDropped \in BOOLEAN
    /\ eventBeforeHello \in BOOLEAN

Init ==
    (* Wave 6c Opus #6: services register (or RunnerClient buffers pre-dispatcher events)
       BEFORE ConnectAndHelloAsync opens the first-connect pipe (epoch 1)! *)
    /\ subscribersReady = TRUE
    /\ activeEpoch = 1
    /\ runnerAcquireActive = TRUE
    /\ runnerSettingsVal = "v1"
    /\ wirePhase = "Connecting"
    /\ helloAcq = TRUE
    /\ helloSettingsVal = "v1"
    /\ acquireExitOnWire = FALSE
    /\ settingsEventOnWire = FALSE
    /\ uiQueue = <<>>
    /\ uiAcquireActive = TRUE
    /\ uiSettingsVal = "v1"
    /\ uiHelloAppliedEpoch = 0
    /\ reconnectDoneEpoch = 0
    /\ eventDropped = FALSE
    /\ eventBeforeHello = FALSE

RunnerSendsHello ==
    /\ wirePhase = "Connecting"
    /\ helloAcq' = runnerAcquireActive
    /\ helloSettingsVal' = runnerSettingsVal
    /\ wirePhase' = "HelloOnWire"
    /\ UNCHANGED <<subscribersReady, activeEpoch, runnerAcquireActive, runnerSettingsVal,
                   acquireExitOnWire, settingsEventOnWire, uiQueue,
                   uiAcquireActive, uiSettingsVal, uiHelloAppliedEpoch,
                   reconnectDoneEpoch, eventDropped, eventBeforeHello>>

(* ProcessInboundLine enqueues hello snapshot onto FIFO uiQueue synchronously BEFORE
   reading the next wire line on BOTH first connect (epoch 1) and reconnect (epoch 2)! *)
ReadLoopEnqueuesHelloInOrder ==
    /\ wirePhase = "HelloOnWire"
    /\ Len(uiQueue) < 6
    /\ wirePhase' = "Streaming"
    /\ uiQueue' = Append(uiQueue, [kind |-> "hello", epoch |-> activeEpoch,
                                   acq |-> helloAcq, val |-> helloSettingsVal])
    /\ UNCHANGED <<subscribersReady, activeEpoch, runnerAcquireActive, runnerSettingsVal,
                   helloAcq, helloSettingsVal, acquireExitOnWire, settingsEventOnWire,
                   uiAcquireActive, uiSettingsVal, uiHelloAppliedEpoch,
                   reconnectDoneEpoch, eventDropped, eventBeforeHello>>

RunnerFinishesAcquire ==
    /\ wirePhase \in {"HelloOnWire", "Streaming"}
    /\ runnerAcquireActive
    /\ runnerAcquireActive' = FALSE
    /\ acquireExitOnWire' = TRUE
    /\ UNCHANGED <<subscribersReady, activeEpoch, runnerSettingsVal, wirePhase,
                   helloAcq, helloSettingsVal, settingsEventOnWire, uiQueue,
                   uiAcquireActive, uiSettingsVal, uiHelloAppliedEpoch,
                   reconnectDoneEpoch, eventDropped, eventBeforeHello>>

RunnerUpdatesSettings ==
    /\ wirePhase \in {"HelloOnWire", "Streaming"}
    /\ runnerSettingsVal = "v1"
    /\ runnerSettingsVal' = "v2"
    /\ settingsEventOnWire' = TRUE
    /\ UNCHANGED <<subscribersReady, activeEpoch, runnerAcquireActive, wirePhase,
                   helloAcq, helloSettingsVal, acquireExitOnWire, uiQueue,
                   uiAcquireActive, uiSettingsVal, uiHelloAppliedEpoch,
                   reconnectDoneEpoch, eventDropped, eventBeforeHello>>

ReadLoopEnqueuesAcquireExit ==
    /\ wirePhase = "Streaming"
    /\ acquireExitOnWire
    /\ Len(uiQueue) < 6
    /\ acquireExitOnWire' = FALSE
    /\ uiQueue' = Append(uiQueue, [kind |-> "acquire_exit", epoch |-> activeEpoch,
                                   acq |-> FALSE, val |-> runnerSettingsVal])
    /\ UNCHANGED <<subscribersReady, activeEpoch, runnerAcquireActive, runnerSettingsVal,
                   wirePhase, helloAcq, helloSettingsVal, settingsEventOnWire,
                   uiAcquireActive, uiSettingsVal, uiHelloAppliedEpoch,
                   reconnectDoneEpoch, eventDropped, eventBeforeHello>>

ReadLoopEnqueuesSettingsChanged ==
    /\ wirePhase = "Streaming"
    /\ settingsEventOnWire
    /\ Len(uiQueue) < 6
    /\ settingsEventOnWire' = FALSE
    /\ uiQueue' = Append(uiQueue, [kind |-> "settings_changed", epoch |-> activeEpoch,
                                   acq |-> runnerAcquireActive, val |-> "v2"])
    /\ UNCHANGED <<subscribersReady, activeEpoch, runnerAcquireActive, runnerSettingsVal,
                   wirePhase, helloAcq, helloSettingsVal, acquireExitOnWire,
                   uiAcquireActive, uiSettingsVal, uiHelloAppliedEpoch,
                   reconnectDoneEpoch, eventDropped, eventBeforeHello>>

(* Pipe drops mid-stream and reconnects with bumped ConnectionEpoch (1 -> 2):
   DispatchForEpoch drops any remaining epoch-1 items in uiQueue cleanly! *)
PipeDropsAndReconnectsNewEpoch ==
    /\ activeEpoch = 1
    /\ wirePhase \in {"HelloOnWire", "Streaming"}
    /\ activeEpoch' = 2
    /\ wirePhase' = "Connecting"
    /\ acquireExitOnWire' = FALSE
    /\ settingsEventOnWire' = FALSE
    /\ UNCHANGED <<subscribersReady, runnerAcquireActive, runnerSettingsVal,
                   helloAcq, helloSettingsVal, uiQueue, uiAcquireActive, uiSettingsVal,
                   uiHelloAppliedEpoch, reconnectDoneEpoch, eventDropped, eventBeforeHello>>

(* FIFO UI queue executes through DispatchForEpoch(item.epoch) - purely FIFO + epoch guard,
   no SettingsService wire revision field required! *)
UiProcessesQueueHead ==
    /\ Len(uiQueue) > 0
    /\ LET item == Head(uiQueue)
       IN /\ uiQueue' = Tail(uiQueue)
          /\ IF item.epoch /= activeEpoch THEN
                UNCHANGED <<uiAcquireActive, uiSettingsVal, uiHelloAppliedEpoch,
                            reconnectDoneEpoch, eventDropped, eventBeforeHello>>
             ELSE IF ~subscribersReady THEN
                /\ eventDropped' = TRUE
                /\ UNCHANGED <<uiAcquireActive, uiSettingsVal, uiHelloAppliedEpoch,
                               reconnectDoneEpoch, eventBeforeHello>>
             ELSE IF item.kind = "hello" THEN
                /\ uiAcquireActive' = item.acq
                /\ uiSettingsVal' = item.val
                /\ uiHelloAppliedEpoch' = item.epoch
                /\ UNCHANGED <<reconnectDoneEpoch, eventDropped, eventBeforeHello>>
             ELSE IF item.kind = "acquire_exit" THEN
                /\ eventBeforeHello' = (eventBeforeHello \/ (uiHelloAppliedEpoch /= item.epoch))
                /\ uiAcquireActive' = FALSE
                /\ UNCHANGED <<uiSettingsVal, uiHelloAppliedEpoch, reconnectDoneEpoch, eventDropped>>
             ELSE
                /\ eventBeforeHello' = (eventBeforeHello \/ (uiHelloAppliedEpoch /= item.epoch))
                /\ uiSettingsVal' = item.val
                /\ UNCHANGED <<uiAcquireActive, uiHelloAppliedEpoch, reconnectDoneEpoch, eventDropped>>
    /\ UNCHANGED <<subscribersReady, activeEpoch, runnerAcquireActive, runnerSettingsVal,
                   wirePhase, helloAcq, helloSettingsVal, acquireExitOnWire, settingsEventOnWire>>

EmitReconnectCompletedAndSettle ==
    /\ wirePhase = "Streaming"
    /\ ~acquireExitOnWire
    /\ ~settingsEventOnWire
    /\ Len(uiQueue) = 0
    /\ uiHelloAppliedEpoch = activeEpoch
    /\ reconnectDoneEpoch' = activeEpoch
    /\ wirePhase' = "Drained"
    /\ UNCHANGED <<subscribersReady, activeEpoch, runnerAcquireActive, runnerSettingsVal,
                   helloAcq, helloSettingsVal, acquireExitOnWire, settingsEventOnWire,
                   uiQueue, uiAcquireActive, uiSettingsVal, uiHelloAppliedEpoch,
                   eventDropped, eventBeforeHello>>

Done ==
    /\ wirePhase = "Drained"
    /\ Len(uiQueue) = 0
    /\ UNCHANGED vars

Next ==
    \/ RunnerSendsHello
    \/ ReadLoopEnqueuesHelloInOrder
    \/ RunnerFinishesAcquire
    \/ RunnerUpdatesSettings
    \/ ReadLoopEnqueuesAcquireExit
    \/ ReadLoopEnqueuesSettingsChanged
    \/ PipeDropsAndReconnectsNewEpoch
    \/ UiProcessesQueueHead
    \/ EmitReconnectCompletedAndSettle
    \/ Done

(* === Safety Invariants === *)

NoFirstConnectEventDropped ==
    ~eventDropped

HelloStrictlyBeforePostHelloEvents ==
    ~eventBeforeHello

ReconnectCompletedOnlyAfterHello ==
    (reconnectDoneEpoch > 0) => (uiHelloAppliedEpoch >= reconnectDoneEpoch)

UiMatchesRunnerAtQuiescence ==
    (wirePhase = "Drained" /\ Len(uiQueue) = 0) =>
        (uiAcquireActive = runnerAcquireActive
            /\ uiSettingsVal = runnerSettingsVal
            /\ reconnectDoneEpoch = activeEpoch)

=============================================================================
