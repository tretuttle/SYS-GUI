export const title = "RunnerClient Lifecycle (Fixed - Guarded State Enum, Private Handshake, Stale-Reader Guard)";

export const colors = {
  idle: "blue",
  connecting: "purple",
  connected: "teal",
  reconnecting: "orange",
  terminated: "tan",
};

export const state = (v) => {
  switch (v.connState) {
    case "Disconnected":
      return "Disconnected";
    case "InitialConnecting":
      return "InitialConnecting (private handshake pipe)";
    case "Connected":
      if (v.readerPending === "Current") {
        return "Connected (Current reader drop pending)";
      }
      if (v.readerPending === "Stale") {
        return "Connected (Stale reader pending)";
      }
      return v.pipeStatus === "PublishedActive"
        ? "Connected"
        : "Connected (pipe drop detected)";
    case "Reconnecting":
      if (v.readerPending === "Current") {
        return "Reconnecting (Current reader pending)";
      }
      if (v.readerPending === "Stale") {
        return "Reconnecting (Stale reader pending)";
      }
      return "Reconnecting (private handshake pipe)";
    case "Terminated":
      if (v.readerPending === "Current") {
        return "Terminated (Current reader pending)";
      }
      if (v.readerPending === "Stale") {
        return "Terminated (Stale reader pending)";
      }
      return "Terminated";
    default:
      return v.connState;
  }
};

export const group = (v) => {
  switch (v.connState) {
    case "Disconnected":
      return "idle";
    case "InitialConnecting":
      return "connecting";
    case "Connected":
      return "connected";
    case "Reconnecting":
      return "reconnecting";
    default:
      return "terminated";
  }
};

export const step = (action, from, to) => {
  const fromLabel = state(from);
  const toLabel = state(to);

  if (
    (fromLabel === "Disconnected" &&
      (toLabel === "Terminated" || toLabel === "Terminated (Stale reader pending)")) ||
    (fromLabel === "InitialConnecting (private handshake pipe)" &&
      toLabel === "Terminated") ||
    (fromLabel === "Connected (Stale reader pending)" &&
      toLabel === "Terminated (Stale reader pending)")
  ) {
    return null;
  }

  switch (action) {
    case "StartInitialConnect":
      return "start initial connect";
    case "InitialHelloSucceeds":
      return "initial hello ok (publish pipe, clear reconnect flag)";
    case "InitialHelloTransientFail":
    case "InitialRetryConnect":
      return "retry transient initial failure";
    case "InitialGiveUpRunnerDead":
      return "runner dead, revert to disconnected";
    case "InitialHelloFatalReject":
      return "fatal rejection during initial hello";
    case "ReplyTimeoutIsolated":
      return "reply timeout isolated (keep pipe)";
    case "ConnectedPipeDrops":
      return "pipe drops or write aborted";
    case "ReadLoopStartsReconnect":
      return "reader starts reconnect";
    case "ReadLoopIgnored":
      return from.readerPending === "Current"
        ? "reader drop ignored while terminated"
        : "stale reader ignored (no reconnect flag mutation)";
    case "ReconnectOpenPipe":
    case "ReconnectTransientFail":
      return "retry reconnect attempt";
    case "ReconnectSucceeds":
      return "reconnect ok (publish pipe, clear reconnect flag)";
    case "ReconnectFatalReject":
      return "fatal rejection during reconnect";
    case "ReconnectRunnerDeadOneShot":
      return "runner dead, one-shot terminate";
    case "RunnerExits":
      return from.connState === "Connected" && from.pipeStatus === "PublishedActive"
        ? "runner exits (pipe drops)"
        : "runner exits";
    case "CloseOrDispose":
      return "close or dispose";
    case "Done":
      return "stay terminated";
    default:
      return action;
  }
};
