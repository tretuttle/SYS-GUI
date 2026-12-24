export const title = "RunnerClient Lifecycle (Pre-Fix 7d151d0 - Implicit Booleans)";

export const colors = {
  startup: "blue",
  connected: "teal",
  recovery: "orange",
  stopped: "tan",
  bug: "pink",
};

const isInitialActive = (v) =>
  v.initPhase === "PipeOpenHelloPending" || v.initPhase === "RetryingInitial";

export const state = (v) => {
  const breaksConcurrent = isInitialActive(v) && v.reconnecting;
  const breaksFatal = v.fatalRejected && v.reconnecting;

  if (breaksConcurrent && breaksFatal) {
    return "Bug: Racing reconnect and fatal rejection";
  }
  if (breaksConcurrent) {
    return "Bug: Reconnect racing initial connect";
  }
  if (breaksFatal) {
    return "Bug: Reconnecting after fatal rejection";
  }
  if (v.disposed) {
    return "Disposed";
  }
  if (v.reconnecting) {
    return "Reconnecting";
  }
  if (v.fatalRejected) {
    return "Fatal rejection";
  }
  if (v.initPhase === "Idle") {
    return "Disconnected";
  }
  if (v.initPhase === "PipeOpenHelloPending") {
    return "Initial handshake";
  }
  if (v.initPhase === "RetryingInitial") {
    return "Initial retrying";
  }
  if (v.initPhase === "Completed" && v.pipeAttached) {
    return "Connected";
  }
  return "Dropped (reader exiting)";
};

export const group = (v) => {
  if ((isInitialActive(v) && v.reconnecting) || (v.fatalRejected && v.reconnecting)) {
    return "bug";
  }
  if (v.disposed || v.fatalRejected) return "stopped";
  if (v.reconnecting) return "recovery";
  if (v.initPhase === "Completed" && v.pipeAttached) return "connected";
  return "startup";
};

export const step = (action, from, to) => {
  const fromLabel = state(from);
  const toLabel = state(to);

  if (toLabel === "Disposed" && fromLabel !== "Connected") {
    return null;
  }
  if (fromLabel === "Bug: Reconnect racing initial connect" && toLabel !== "Initial retrying") {
    return null;
  }
  if (fromLabel === "Bug: Reconnecting after fatal rejection" && toLabel !== "Fatal rejection") {
    return null;
  }
  if (fromLabel === "Bug: Racing reconnect and fatal rejection" && toLabel !== "Fatal rejection") {
    return null;
  }

  switch (action) {
    case "StartInitialConnect":
      return "start initial connect";
    case "InitialHelloSucceeds":
      return "initial hello succeeds";
    case "InitialHelloTransientFail":
      return "initial hello fails transiently";
    case "InitialRetryConnect":
      return "retry initial connect";
    case "InitialHelloFatalReject":
      return "runner fatally rejects hello";
    case "ConnectedPipeDrops":
      return "pipe drops unexpectedly";
    case "ReadLoopStartsReconnect":
      return "reader exits and starts reconnect";
    case "ReadLoopExitsNoReconnect":
      return "reader exits cleanly";
    case "ReconnectOpenPipe":
      return "open reconnect pipe";
    case "ReconnectSucceeds":
      return "reconnect succeeds";
    case "ReconnectFatalReject":
      return "runner fatally rejects reconnect";
    case "ReconnectRunnerDead":
      return "runner dead, stop reconnect";
    case "RunnerExits":
      return "runner process exits";
    case "CloseAndDispose":
      return "close and dispose";
    case "Done":
      return "stay disposed";
    default:
      return action;
  }
};
