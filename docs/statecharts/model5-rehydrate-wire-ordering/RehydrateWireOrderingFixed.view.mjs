export const title = "RehydrateWireOrdering (Fixed - Pre-Connect Subscribe, FIFO Hello, Epoch Guard, Acquire Flow)";

export const colors = {
  connect: "blue",
  hello: "purple",
  streaming: "orange",
  quiescent: "teal",
};

export const state = (v) => {
  const items = Object.values(v.uiQueue);
  const qLen = items.length;
  const hasStaleEpoch = items.some((item) => item.epoch !== v.activeEpoch);
  if (v.wirePhase === "Connecting") {
    if (v.activeEpoch === 1) {
      return "First connect (subscribers wired, epoch 1)";
    }
    return hasStaleEpoch
      ? "Reconnecting (stale epoch items still queued)"
      : "Reconnecting (epoch 2, no stale items)";
  }
  if (v.wirePhase === "HelloOnWire") {
    return "Hello reply on wire";
  }
  if (v.wirePhase === "Drained") {
    return "Quiescent (UI matches Runner)";
  }
  if (v.uiHelloAppliedEpoch !== v.activeEpoch) {
    return "Hello queued on FIFO before post-hello events";
  }
  if (v.acquireCancelPhase === "WaitingGrace") {
    return "Streaming (awaiting late acquire.exit)";
  }
  if (v.acquireState === "Cancelling") {
    return "Streaming (cancelling install)";
  }
  if (v.acquireState === "Running") {
    return "Streaming (install active)";
  }
  return qLen > 0 || v.acquireExitOnWire || v.settingsEventOnWire
    ? "Hello applied, draining wire events"
    : "Streaming (caught up)";
};

export const group = (v) => {
  if (v.wirePhase === "Connecting") return "connect";
  if (v.wirePhase === "HelloOnWire") return "hello";
  if (v.wirePhase === "Drained") return "quiescent";
  return v.uiHelloAppliedEpoch !== v.activeEpoch ? "hello" : "streaming";
};

export const step = (action, from, to) => {
  switch (action) {
    case "RunnerSendsHello":
      return "runner serializes hello snapshot";
    case "ReadLoopEnqueuesHelloInOrder":
      return "TryProcessInboundLine enqueues hello on FIFO first";
    case "UiStartAcquire":
      return "start acquire";
    case "RunnerAcceptsAcquireStart":
      return "runner starts acquire";
    case "StartAcquireReplyOk":
      return "acquire.start ok";
    case "StartAcquireFailsOrLateReply":
      return "acquire.start failed or ignored on newer epoch";
    case "UiStartCancelAcquire":
      return "cancel acquire";
    case "RunnerHandlesCancelActive":
      return "runner cancels active acquire";
    case "RunnerHandlesCancelNothingToCancel":
      return "nothing to cancel (wait grace)";
    case "CancelAcquireFails":
      return "acquire.cancel failed (revert if active)";
    case "CancelGraceExpires":
      return "cancel grace expires";
    case "UiDismissAcquireLog":
      return "dismiss acquire log";
    case "RunnerFinishesAcquire":
      return "runner sends acquire.exit";
    case "RunnerUpdatesSettings":
      return "runner sends settings.changed";
    case "ReadLoopEnqueuesAcquireExit":
    case "ReadLoopEnqueuesSettingsChanged":
      return "reader enqueues post-hello event";
    case "PipeDropsAndReconnectsNewEpoch":
      return "pipe drops (bump ConnectionEpoch 1 to 2)";
    case "UiProcessesQueueHead":
      if (from.uiQueue[1] && from.uiQueue[1].epoch !== from.activeEpoch) {
        return "DispatchForEpoch drops stale epoch item";
      }
      return to.uiHelloAppliedEpoch === to.activeEpoch &&
        from.uiHelloAppliedEpoch !== from.activeEpoch
        ? "DispatchForEpoch applies hello snapshot first"
        : "DispatchForEpoch applies wire event";
    case "EmitReconnectCompletedAndSettle":
      return "ReconnectCompleted fires and queues drain";
    case "Done":
      return "stay quiescent";
    default:
      return action;
  }
};
