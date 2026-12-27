-------------------- MODULE RehydrateWireOrderingFixed --------------------
(*
  Formal model of RunnerClient first-connect & reconnect wire ordering and
  ToolLauncherService AcquireFlowState (Services/RunnerClient.cs,
  Services/ToolLauncherService.cs, Services/SettingsService.cs, App.xaml.cs):
  1. First-connect subscriber registration BEFORE ConnectAndHelloAsync starts
     ReadLoopAsync -> 0 dropped post-hello events on initial connect.
  2. Synchronous FIFO reader-loop enqueue of SnapshotRehydrated / InitialHelloReceived
     inside TryProcessInboundLine BEFORE reading the next wire line on both
     initial connect (epoch 1) and reconnect (epoch 2).
  3. DispatchForEpoch(pipeId, ...) dropping stale callbacks from superseded epoch 1
     after reconnect bumps ConnectionEpoch to 2.
  4. ReconnectCompleted(pipeId) firing strictly after SnapshotRehydrated on that epoch.
  5. AcquireFlowState ("Idle" | "Running" | "Cancelling" | "Ended") + _acquireEpoch:
     - Reconnect during an install keeps Running/Cancelling when hello.AcquireActive
       is true, and transitions to Ended(Unknown) via EndLostAcquire when a later
       epoch's hello has AcquireActive = false.
     - Late StartAcquireAsync replies from an earlier epoch (_acquireEpoch > epoch)
       never overwrite the state established by the newer connection's hello.
     - CancelAcquireAsync handles "nothing to cancel" ({ cancelled: false }) by
       waiting for a late acquire.exit within CancelExitGrace, keeping a known
       exit if it arrives and falling back to Ended(Unknown) otherwise; a failed
       cancel request reverts Cancelling -> Running only while IsAcquireActive.
*)
EXTENDS Naturals, Sequences

VARIABLES
    subscribersReady,     \* BOOLEAN: services registered BEFORE ConnectAndHelloAsync (starts TRUE)
    activeEpoch,          \* 1..2: RunnerClient.ConnectionEpoch (1 = first connect, 2 = reconnect)
    runnerAcquireActive,  \* BOOLEAN: Runner active_acquire.is_some()
    runnerSettingsVal,    \* "v1" | "v2": concrete Runner settings value
    wirePhase,            \* "Connecting" | "HelloOnWire" | "Streaming" | "Drained"
    helloAcq,             \* BOOLEAN: acquireActive captured in current hello
    helloSettingsVal,     \* "v1" | "v2": settings captured in current hello
    acquireExitOnWire,    \* BOOLEAN: acquire.exit queued on current pipe after hello
    settingsEventOnWire,  \* BOOLEAN: settings.changed("v2") queued on current pipe after hello
    uiQueue,              \* FIFO DispatcherQueue of epoch-tagged callbacks
    acquireState,         \* "Idle" | "Running" | "Cancelling" | "Ended" (AcquireFlowState)
    acquireOutcome,       \* "None" | "Known" | "Unknown" (LastAcquireResult.Outcome)
    acquireEpoch,         \* 0..2: ToolLauncherService._acquireEpoch
    acquireStartReqEpoch, \* 0..2: epoch of in-flight StartAcquireAsync RPC (0 = none)
    acquireStartAccepted, \* BOOLEAN: Runner already accepted the in-flight acquire.start
    acquireCancelPhase,   \* "None" | "InFlight" | "WaitingGrace" (CancelAcquireAsync state)
    acquireCancelEpoch,   \* 0..2: epoch on which CancelAcquireAsync sent acquire.cancel
    acquireStartedByUi,   \* BOOLEAN: bounds UI-initiated acquire.start to at most 1 per trace
    uiSettingsVal,        \* "v1" | "v2": SettingsService.Current
    uiHelloAppliedEpoch,  \* 0..2: latest epoch whose hello snapshot ran
    reconnectDoneEpoch,   \* 0..2: latest epoch whose ReconnectCompleted ran
    eventDropped,         \* BOOLEAN: ghost observer, MUST remain FALSE
    eventBeforeHello      \* BOOLEAN: ghost observer, TRUE if post-hello event ran before hello on same epoch

vars == <<subscribersReady, activeEpoch, runnerAcquireActive, runnerSettingsVal,
          wirePhase, helloAcq, helloSettingsVal, acquireExitOnWire, settingsEventOnWire,
          uiQueue, acquireState, acquireOutcome, acquireEpoch, acquireStartReqEpoch,
          acquireStartAccepted, acquireCancelPhase, acquireCancelEpoch, acquireStartedByUi,
          uiSettingsVal, uiHelloAppliedEpoch, reconnectDoneEpoch, eventDropped, eventBeforeHello>>

IsAcquireActive == acquireState \in {"Running", "Cancelling"}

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
    /\ acquireState \in {"Idle", "Running", "Cancelling", "Ended"}
    /\ acquireOutcome \in {"None", "Known", "Unknown"}
    /\ acquireEpoch \in 0..2
    /\ acquireStartReqEpoch \in 0..2
    /\ acquireStartAccepted \in BOOLEAN
    /\ acquireCancelPhase \in {"None", "InFlight", "WaitingGrace"}
    /\ acquireCancelEpoch \in 0..2
    /\ acquireStartedByUi \in BOOLEAN
    /\ uiSettingsVal \in {"v1", "v2"}
    /\ uiHelloAppliedEpoch \in 0..2
    /\ reconnectDoneEpoch \in 0..2
    /\ eventDropped \in BOOLEAN
    /\ eventBeforeHello \in BOOLEAN

Init ==
    /\ subscribersReady = TRUE
    /\ activeEpoch = 1
    /\ runnerAcquireActive \in BOOLEAN
    /\ runnerSettingsVal = "v1"
    /\ wirePhase = "Connecting"
    /\ helloAcq = FALSE
    /\ helloSettingsVal = "v1"
    /\ acquireExitOnWire = FALSE
    /\ settingsEventOnWire = FALSE
    /\ uiQueue = <<>>
    /\ acquireState = "Idle"
    /\ acquireOutcome = "None"
    /\ acquireEpoch = 0
    /\ acquireStartReqEpoch = 0
    /\ acquireStartAccepted = FALSE
    /\ acquireCancelPhase = "None"
    /\ acquireCancelEpoch = 0
    /\ acquireStartedByUi = FALSE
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
                   acquireState, acquireOutcome, acquireEpoch, acquireStartReqEpoch,
                   acquireStartAccepted, acquireCancelPhase, acquireCancelEpoch,
                   acquireStartedByUi, uiSettingsVal, uiHelloAppliedEpoch,
                   reconnectDoneEpoch, eventDropped, eventBeforeHello>>

(* TryProcessInboundLine enqueues hello snapshot onto FIFO uiQueue synchronously BEFORE
   reading the next wire line on BOTH first connect (epoch 1) and reconnect (epoch 2)! *)
ReadLoopEnqueuesHelloInOrder ==
    /\ wirePhase = "HelloOnWire"
    /\ Len(uiQueue) < 6
    /\ wirePhase' = "Streaming"
    /\ uiQueue' = Append(uiQueue, [kind |-> "hello", epoch |-> activeEpoch,
                                   acq |-> helloAcq, val |-> helloSettingsVal])
    /\ UNCHANGED <<subscribersReady, activeEpoch, runnerAcquireActive, runnerSettingsVal,
                   helloAcq, helloSettingsVal, acquireExitOnWire, settingsEventOnWire,
                   acquireState, acquireOutcome, acquireEpoch, acquireStartReqEpoch,
                   acquireStartAccepted, acquireCancelPhase, acquireCancelEpoch,
                   acquireStartedByUi, uiSettingsVal, uiHelloAppliedEpoch,
                   reconnectDoneEpoch, eventDropped, eventBeforeHello>>

(* UI initiates StartAcquireAsync while connected and no install is active *)
UiStartAcquire ==
    /\ wirePhase = "Streaming"
    /\ uiHelloAppliedEpoch = activeEpoch
    /\ ~IsAcquireActive
    /\ acquireCancelPhase = "None"
    /\ ~acquireStartedByUi
    /\ acquireStartReqEpoch = 0
    /\ ~runnerAcquireActive
    /\ ~acquireExitOnWire
    /\ ~\E i \in 1..Len(uiQueue) : uiQueue[i].kind = "acquire_exit" /\ uiQueue[i].epoch = activeEpoch
    /\ acquireStartedByUi' = TRUE
    /\ acquireEpoch' = activeEpoch
    /\ acquireState' = "Running"
    /\ acquireOutcome' = "None"
    /\ acquireStartReqEpoch' = activeEpoch
    /\ acquireStartAccepted' = FALSE
    /\ UNCHANGED <<subscribersReady, activeEpoch, runnerAcquireActive, runnerSettingsVal,
                   wirePhase, helloAcq, helloSettingsVal, acquireExitOnWire, settingsEventOnWire,
                   uiQueue, acquireCancelPhase, acquireCancelEpoch, uiSettingsVal,
                   uiHelloAppliedEpoch, reconnectDoneEpoch, eventDropped, eventBeforeHello>>

(* Runner accepts acquire.start and starts the operation; reply may arrive now or be delayed *)
RunnerAcceptsAcquireStart ==
    /\ acquireStartReqEpoch = activeEpoch
    /\ ~acquireStartAccepted
    /\ wirePhase = "Streaming"
    /\ ~runnerAcquireActive
    /\ runnerAcquireActive' = TRUE
    /\ acquireStartAccepted' = TRUE
    /\ UNCHANGED <<subscribersReady, activeEpoch, runnerSettingsVal, wirePhase,
                   helloAcq, helloSettingsVal, acquireExitOnWire, settingsEventOnWire,
                   uiQueue, acquireState, acquireOutcome, acquireEpoch, acquireStartReqEpoch,
                   acquireCancelPhase, acquireCancelEpoch, acquireStartedByUi, uiSettingsVal,
                   uiHelloAppliedEpoch, reconnectDoneEpoch, eventDropped, eventBeforeHello>>

(* Runner's reply.Ok for acquire.start arrives on same epoch *)
StartAcquireReplyOk ==
    /\ acquireStartReqEpoch = activeEpoch
    /\ acquireStartAccepted
    /\ wirePhase = "Streaming"
    /\ acquireStartReqEpoch' = 0
    /\ acquireStartAccepted' = FALSE
    /\ UNCHANGED <<subscribersReady, activeEpoch, runnerAcquireActive, runnerSettingsVal,
                   wirePhase, helloAcq, helloSettingsVal, acquireExitOnWire, settingsEventOnWire,
                   uiQueue, acquireState, acquireOutcome, acquireEpoch,
                   acquireCancelPhase, acquireCancelEpoch, acquireStartedByUi, uiSettingsVal,
                   uiHelloAppliedEpoch, reconnectDoneEpoch, eventDropped, eventBeforeHello>>

(* StartAcquireAsync fails:
   - Same epoch, not accepted by Runner: refused -> Ended(Known).
   - Same epoch, already accepted by Runner (timeout): stays Running (mayBeRunning).
   - After pipe dropped and reconnected (acquireStartReqEpoch < activeEpoch):
     if epoch 2 hello already ran (acquireEpoch > acquireStartReqEpoch), ignored;
     if epoch 2 hello has not run yet, LostTheAnswer sets Ended(Unknown) and epoch 2
     hello will re-sync BeginAcquire() if runnerAcquireActive is still TRUE. *)
StartAcquireFailsOrLateReply ==
    /\ acquireStartReqEpoch /= 0
    /\ (acquireStartReqEpoch < activeEpoch \/ wirePhase = "Streaming")
    /\ acquireStartReqEpoch' = 0
    /\ acquireStartAccepted' = FALSE
    /\ IF acquireEpoch > acquireStartReqEpoch THEN
          UNCHANGED <<acquireState, acquireOutcome>>
       ELSE IF acquireStartReqEpoch < activeEpoch THEN
          /\ acquireState' = "Ended"
          /\ acquireOutcome' = "Unknown"
       ELSE IF acquireStartAccepted THEN
          UNCHANGED <<acquireState, acquireOutcome>>
       ELSE
          /\ acquireState' = "Ended"
          /\ acquireOutcome' = "Known"
    /\ UNCHANGED <<subscribersReady, activeEpoch, runnerAcquireActive, runnerSettingsVal,
                   wirePhase, helloAcq, helloSettingsVal, acquireExitOnWire, settingsEventOnWire,
                   uiQueue, acquireEpoch, acquireCancelPhase, acquireCancelEpoch,
                   acquireStartedByUi, uiSettingsVal, uiHelloAppliedEpoch, reconnectDoneEpoch,
                   eventDropped, eventBeforeHello>>

(* UI initiates CancelAcquireAsync while acquireState = "Running" (after acquire.start
   reached the Runner on the FIFO pipe) *)
UiStartCancelAcquire ==
    /\ acquireState = "Running"
    /\ acquireCancelPhase = "None"
    /\ wirePhase = "Streaming"
    /\ uiHelloAppliedEpoch = activeEpoch
    /\ (acquireStartReqEpoch = 0 \/ acquireStartAccepted)
    /\ acquireState' = "Cancelling"
    /\ acquireCancelPhase' = "InFlight"
    /\ acquireCancelEpoch' = activeEpoch
    /\ UNCHANGED <<subscribersReady, activeEpoch, runnerAcquireActive, runnerSettingsVal,
                   wirePhase, helloAcq, helloSettingsVal, acquireExitOnWire, settingsEventOnWire,
                   uiQueue, acquireOutcome, acquireEpoch, acquireStartReqEpoch,
                   acquireStartAccepted, acquireStartedByUi, uiSettingsVal, uiHelloAppliedEpoch,
                   reconnectDoneEpoch, eventDropped, eventBeforeHello>>

(* Runner handles acquire.cancel while active_acquire is present on the same epoch *)
RunnerHandlesCancelActive ==
    /\ acquireCancelPhase = "InFlight"
    /\ acquireCancelEpoch = activeEpoch
    /\ wirePhase = "Streaming"
    /\ runnerAcquireActive
    /\ runnerAcquireActive' = FALSE
    /\ acquireExitOnWire' = TRUE
    /\ acquireCancelPhase' = "None"
    /\ acquireCancelEpoch' = 0
    /\ UNCHANGED <<subscribersReady, activeEpoch, runnerSettingsVal, wirePhase,
                   helloAcq, helloSettingsVal, settingsEventOnWire, uiQueue,
                   acquireState, acquireOutcome, acquireEpoch, acquireStartReqEpoch,
                   acquireStartAccepted, acquireStartedByUi, uiSettingsVal, uiHelloAppliedEpoch,
                   reconnectDoneEpoch, eventDropped, eventBeforeHello>>

(* Runner handles acquire.cancel when active_acquire is already absent ("nothing to cancel"):
   client waits up to CancelExitGrace for a late acquire.exit *)
RunnerHandlesCancelNothingToCancel ==
    /\ acquireCancelPhase = "InFlight"
    /\ acquireCancelEpoch = activeEpoch
    /\ wirePhase = "Streaming"
    /\ ~runnerAcquireActive
    /\ acquireCancelPhase' = "WaitingGrace"
    /\ UNCHANGED <<subscribersReady, activeEpoch, runnerAcquireActive, runnerSettingsVal,
                   wirePhase, helloAcq, helloSettingsVal, acquireExitOnWire, settingsEventOnWire,
                   uiQueue, acquireState, acquireOutcome, acquireEpoch, acquireStartReqEpoch,
                   acquireStartAccepted, acquireCancelEpoch, acquireStartedByUi, uiSettingsVal,
                   uiHelloAppliedEpoch, reconnectDoneEpoch, eventDropped, eventBeforeHello>>

(* CancelAcquireAsync fails (refused or pipe dropped): reverts Cancelling -> Running only while IsAcquireActive *)
CancelAcquireFails ==
    /\ acquireCancelPhase = "InFlight"
    /\ acquireCancelPhase' = "None"
    /\ acquireCancelEpoch' = 0
    /\ acquireState' = IF IsAcquireActive THEN "Running" ELSE acquireState
    /\ UNCHANGED <<subscribersReady, activeEpoch, runnerAcquireActive, runnerSettingsVal,
                   wirePhase, helloAcq, helloSettingsVal, acquireExitOnWire, settingsEventOnWire,
                   uiQueue, acquireOutcome, acquireEpoch, acquireStartReqEpoch,
                   acquireStartAccepted, acquireStartedByUi, uiSettingsVal, uiHelloAppliedEpoch,
                   reconnectDoneEpoch, eventDropped, eventBeforeHello>>

(* CancelExitGrace expires after "nothing to cancel": if late acquire.exit already ended the
   operation, its known outcome is preserved; otherwise transitions Cancelling -> Ended(Unknown) *)
CancelGraceExpires ==
    /\ acquireCancelPhase = "WaitingGrace"
    /\ acquireCancelPhase' = "None"
    /\ acquireCancelEpoch' = 0
    /\ IF acquireState = "Cancelling" THEN
          /\ acquireState' = "Ended"
          /\ acquireOutcome' = "Unknown"
       ELSE
          UNCHANGED <<acquireState, acquireOutcome>>
    /\ UNCHANGED <<subscribersReady, activeEpoch, runnerAcquireActive, runnerSettingsVal,
                   wirePhase, helloAcq, helloSettingsVal, acquireExitOnWire, settingsEventOnWire,
                   uiQueue, acquireEpoch, acquireStartReqEpoch, acquireStartAccepted,
                   acquireStartedByUi, uiSettingsVal, uiHelloAppliedEpoch, reconnectDoneEpoch,
                   eventDropped, eventBeforeHello>>

(* User dismisses acquire log after it has Ended: Ended -> Idle (keeps acquireOutcome) *)
UiDismissAcquireLog ==
    /\ acquireState = "Ended"
    /\ acquireState' = "Idle"
    /\ UNCHANGED <<subscribersReady, activeEpoch, runnerAcquireActive, runnerSettingsVal,
                   wirePhase, helloAcq, helloSettingsVal, acquireExitOnWire, settingsEventOnWire,
                   uiQueue, acquireOutcome, acquireEpoch, acquireStartReqEpoch,
                   acquireStartAccepted, acquireCancelPhase, acquireCancelEpoch,
                   acquireStartedByUi, uiSettingsVal, uiHelloAppliedEpoch,
                   reconnectDoneEpoch, eventDropped, eventBeforeHello>>

RunnerFinishesAcquire ==
    /\ wirePhase \in {"HelloOnWire", "Streaming"}
    /\ runnerAcquireActive
    /\ runnerAcquireActive' = FALSE
    /\ acquireExitOnWire' = TRUE
    /\ UNCHANGED <<subscribersReady, activeEpoch, runnerSettingsVal, wirePhase,
                   helloAcq, helloSettingsVal, settingsEventOnWire, uiQueue,
                   acquireState, acquireOutcome, acquireEpoch, acquireStartReqEpoch,
                   acquireStartAccepted, acquireCancelPhase, acquireCancelEpoch,
                   acquireStartedByUi, uiSettingsVal, uiHelloAppliedEpoch,
                   reconnectDoneEpoch, eventDropped, eventBeforeHello>>

RunnerUpdatesSettings ==
    /\ wirePhase \in {"HelloOnWire", "Streaming"}
    /\ runnerSettingsVal = "v1"
    /\ runnerSettingsVal' = "v2"
    /\ settingsEventOnWire' = TRUE
    /\ UNCHANGED <<subscribersReady, activeEpoch, runnerAcquireActive, wirePhase,
                   helloAcq, helloSettingsVal, acquireExitOnWire, uiQueue,
                   acquireState, acquireOutcome, acquireEpoch, acquireStartReqEpoch,
                   acquireStartAccepted, acquireCancelPhase, acquireCancelEpoch,
                   acquireStartedByUi, uiSettingsVal, uiHelloAppliedEpoch,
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
                   acquireState, acquireOutcome, acquireEpoch, acquireStartReqEpoch,
                   acquireStartAccepted, acquireCancelPhase, acquireCancelEpoch,
                   acquireStartedByUi, uiSettingsVal, uiHelloAppliedEpoch,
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
                   acquireState, acquireOutcome, acquireEpoch, acquireStartReqEpoch,
                   acquireStartAccepted, acquireCancelPhase, acquireCancelEpoch,
                   acquireStartedByUi, uiSettingsVal, uiHelloAppliedEpoch,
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
                   helloAcq, helloSettingsVal, uiQueue,
                   acquireState, acquireOutcome, acquireEpoch, acquireStartReqEpoch,
                   acquireStartAccepted, acquireCancelPhase, acquireCancelEpoch,
                   acquireStartedByUi, uiSettingsVal, uiHelloAppliedEpoch,
                   reconnectDoneEpoch, eventDropped, eventBeforeHello>>

(* FIFO UI queue executes through DispatchForEpoch(item.epoch) *)
UiProcessesQueueHead ==
    /\ Len(uiQueue) > 0
    /\ LET item == Head(uiQueue)
       IN /\ uiQueue' = Tail(uiQueue)
          /\ IF item.epoch /= activeEpoch THEN
                UNCHANGED <<acquireState, acquireOutcome, acquireEpoch,
                            uiSettingsVal, uiHelloAppliedEpoch,
                            reconnectDoneEpoch, eventDropped, eventBeforeHello>>
             ELSE IF ~subscribersReady THEN
                /\ eventDropped' = TRUE
                /\ UNCHANGED <<acquireState, acquireOutcome, acquireEpoch,
                               uiSettingsVal, uiHelloAppliedEpoch,
                               reconnectDoneEpoch, eventBeforeHello>>
             ELSE IF item.kind = "hello" THEN
                /\ uiSettingsVal' = item.val
                /\ uiHelloAppliedEpoch' = item.epoch
                /\ IF item.epoch < acquireEpoch THEN
                      UNCHANGED <<acquireState, acquireOutcome, acquireEpoch>>
                   ELSE
                      LET canEnd == item.epoch > acquireEpoch
                      IN /\ acquireEpoch' = item.epoch
                         /\ IF item.acq /\ ~IsAcquireActive THEN
                               /\ acquireState' = "Running"
                               /\ acquireOutcome' = "None"
                            ELSE IF ~item.acq /\ canEnd /\ IsAcquireActive THEN
                               /\ acquireState' = "Ended"
                               /\ acquireOutcome' = "Unknown"
                            ELSE
                               UNCHANGED <<acquireState, acquireOutcome>>
                /\ UNCHANGED <<reconnectDoneEpoch, eventDropped, eventBeforeHello>>
             ELSE IF item.kind = "acquire_exit" THEN
                /\ eventBeforeHello' = (eventBeforeHello \/ (uiHelloAppliedEpoch /= item.epoch))
                /\ acquireState' = "Ended"
                /\ acquireOutcome' = "Known"
                /\ UNCHANGED <<acquireEpoch, uiSettingsVal, uiHelloAppliedEpoch,
                               reconnectDoneEpoch, eventDropped>>
             ELSE
                /\ eventBeforeHello' = (eventBeforeHello \/ (uiHelloAppliedEpoch /= item.epoch))
                /\ uiSettingsVal' = item.val
                /\ UNCHANGED <<acquireState, acquireOutcome, acquireEpoch,
                               uiHelloAppliedEpoch, reconnectDoneEpoch, eventDropped>>
    /\ UNCHANGED <<subscribersReady, activeEpoch, runnerAcquireActive, runnerSettingsVal,
                   wirePhase, helloAcq, helloSettingsVal, acquireExitOnWire, settingsEventOnWire,
                   acquireStartReqEpoch, acquireStartAccepted, acquireCancelPhase,
                   acquireCancelEpoch, acquireStartedByUi>>

EmitReconnectCompletedAndSettle ==
    /\ wirePhase = "Streaming"
    /\ ~acquireExitOnWire
    /\ ~settingsEventOnWire
    /\ Len(uiQueue) = 0
    /\ uiHelloAppliedEpoch = activeEpoch
    /\ acquireStartReqEpoch = 0
    /\ acquireCancelPhase = "None"
    /\ reconnectDoneEpoch' = activeEpoch
    /\ wirePhase' = "Drained"
    /\ UNCHANGED <<subscribersReady, activeEpoch, runnerAcquireActive, runnerSettingsVal,
                   helloAcq, helloSettingsVal, acquireExitOnWire, settingsEventOnWire,
                   uiQueue, acquireState, acquireOutcome, acquireEpoch,
                   acquireStartReqEpoch, acquireStartAccepted, acquireCancelPhase,
                   acquireCancelEpoch, acquireStartedByUi, uiSettingsVal, uiHelloAppliedEpoch,
                   eventDropped, eventBeforeHello>>

Done ==
    /\ wirePhase = "Drained"
    /\ Len(uiQueue) = 0
    /\ acquireStartReqEpoch = 0
    /\ acquireCancelPhase = "None"
    /\ UNCHANGED vars

Next ==
    \/ RunnerSendsHello
    \/ ReadLoopEnqueuesHelloInOrder
    \/ UiStartAcquire
    \/ RunnerAcceptsAcquireStart
    \/ StartAcquireReplyOk
    \/ StartAcquireFailsOrLateReply
    \/ UiStartCancelAcquire
    \/ RunnerHandlesCancelActive
    \/ RunnerHandlesCancelNothingToCancel
    \/ CancelAcquireFails
    \/ CancelGraceExpires
    \/ UiDismissAcquireLog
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

AcquireEpochNeverExceedsActive ==
    acquireEpoch <= activeEpoch

CancelNeverLeavesRunning ==
    (acquireCancelPhase /= "None" /\ acquireCancelEpoch = activeEpoch /\ acquireStartReqEpoch = 0) =>
        (acquireState /= "Running")

UiMatchesRunnerAtQuiescence ==
    (wirePhase = "Drained" /\ Len(uiQueue) = 0) =>
        (IsAcquireActive = runnerAcquireActive
            /\ uiSettingsVal = runnerSettingsVal
            /\ reconnectDoneEpoch = activeEpoch)

=============================================================================
