export const title = "RehydrateWireOrdering (Pre-Fix - First-Connect Drop and Async Hello Hop)";

export const colors = {
  connect: "blue",
  streaming: "purple",
  quiescent: "teal",
  bug: "pink",
};

export const state = (v) => {
  const bDrop = v.eventDropped;
  const bOverwrite = v.staleHelloOverwrote;
  const bQuiescence =
    v.wirePhase === "Drained" &&
    (v.uiAcquireActive !== v.runnerAcquireActive ||
      v.uiSettingsVal !== v.runnerSettingsVal);

  if (bDrop && bQuiescence) {
    return "Bug: Quiescent UI missed dropped first-connect event";
  }
  if (bDrop) {
    return "Bug: First-connect wire event dropped (no subscriber)";
  }
  if (bOverwrite && bQuiescence) {
    return "Bug: Quiescent UI overwritten by stale hello";
  }
  if (bOverwrite) {
    return "Bug: Delayed hello overwrote newer wire event";
  }
  if (bQuiescence) {
    return "Bug: Quiescent UI out of sync with Runner";
  }
  if (v.wirePhase === "Connecting") {
    return v.connectKind === "FirstConnect"
      ? "FirstConnect (services not subscribed)"
      : "Reconnect (services subscribed)";
  }
  if (v.wirePhase === "HelloOnWire") {
    return v.subscribersReady ? "Hello on wire (reconnect)" : "Hello on wire (first connect)";
  }
  if (v.wirePhase === "Drained") {
    return "Quiescent (UI matches Runner)";
  }
  if (v.helloHopPending) {
    const uiNewer =
      v.uiAcquireActive !== v.helloAcq || v.uiSettingsVal !== v.helloSettingsVal;
    return uiNewer
      ? "Wire event applied before pending hello hop"
      : v.subscribersReady
        ? "Streaming reconnect (hello hop pending)"
        : "Streaming first connect (unsubscribed)";
  }
  return "Streaming (hello applied)";
};

export const group = (v) => {
  if (state(v).startsWith("Bug:")) return "bug";
  if (v.wirePhase === "Drained") return "quiescent";
  if (v.wirePhase === "Streaming") return "streaming";
  return "connect";
};

export const step = (action, from) => {

  switch (action) {
    case "RunnerSendsHello":
      return "runner serializes hello snapshot";
    case "ReadLoopReadsHelloTcsHop":
      return "reader resolves hello TCS (async hop)";
    case "RunnerFinishesAcquire":
      return "runner sends acquire.exit";
    case "RunnerUpdatesSettings":
      return "runner sends settings.changed";
    case "ReadLoopDispatchesAcquireExit":
    case "ReadLoopDispatchesSettingsChanged":
      return from.subscribersReady
        ? "reader dispatches wire event directly"
        : "reader dispatches event to 0 subscribers";
    case "ThreadpoolHopAppliesHello":
      return from.subscribersReady
        ? "delayed TCS hop applies stale hello"
        : "services subscribe and apply hello";
    case "SettleQuiescent":
      return "wire and queues drain";
    case "Done":
      return "stay quiescent";
    default:
      return action;
  }
};
