export const title = "PipeServer Accept Loop (Fixed 6d9a1a6 - PipeAcceptState Create Before Drop)";

export const colors = {
  listening: "teal",
  recovering: "orange",
  accepting: "blue",
  handoff: "purple",
  stopped: "tan",
};

export const state = (v) => {
  if (!v.running) {
    return "ShuttingDown (accept handles released)";
  }
  switch (v.acceptState) {
    case "Listening":
      return "Listening (1 handle open)";
    case "Recovering":
      return v.pendingHandle === 1
        ? "Recovering (replacement open, 2 handles)"
        : "Recovering (failed handle still open)";
    case "HandingOff":
      return v.pendingHandle === 1
        ? "HandingOff (next handle open, 2 handles)"
        : "HandingOff (connected handle held)";
    default:
      return v.acceptState;
  }
};

export const group = (v) => {
  if (!v.running) return "stopped";
  if (v.acceptState === "Listening") return "listening";
  if (v.acceptState === "Recovering") {
    return v.pendingHandle === 1 ? "handoff" : "recovering";
  }
  return v.pendingHandle === 1 ? "handoff" : "accepting";
};

export const step = (action) => {
  switch (action) {
    case "ConnectTransientFail":
      return "client aborts before accept";
    case "RecoverCreateReplacement":
      return "create replacement handle first";
    case "RecoverDropFailedAndListen":
      return "drop failed handle and resume listening";
    case "RecoverReuseViaDisconnect":
      return "create failed, DisconnectNamedPipe reuse";
    case "ConnectSucceeds":
      return "client connects";
    case "HandoffCreateNext":
      return "create next handle first";
    case "HandoffSpawnAndListen":
      return "spawn client I/O and resume listening";
    case "ActiveClientDisconnects":
      return "active client disconnects";
    case "ClientConnectHitsFileNotFound":
      return "client probe hits ERROR_FILE_NOT_FOUND";
    case "BeginShutdown":
      return "shut down server";
    case "Done":
      return "stay stopped";
    default:
      return action;
  }
};
