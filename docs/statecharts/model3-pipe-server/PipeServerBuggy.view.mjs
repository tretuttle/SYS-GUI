export const title = "PipeServer Accept Loop (Pre-Fix 7d151d0 - Drop Before Create)";

export const colors = {
  ready: "blue",
  listening: "teal",
  accepting: "purple",
  stopped: "tan",
  bug: "pink",
};

export const state = (v) => {
  const total = v.pendingHandle + v.acceptHandle + v.activeClientHandles;
  const noPipe = v.running && total === 0;
  const sawNotFound = v.clientSawFileNotFound;

  if (noPipe && sawNotFound) {
    return "Bug: Pipe vanished and client got NOT FOUND";
  }
  if (noPipe) {
    return "Bug: Zero pipe instances while running";
  }
  if (sawNotFound) {
    return "Bug: Client already saw NOT FOUND";
  }
  if (!v.running) {
    return "Stopped";
  }
  if (v.acceptPhase === "TakeOrCreate") {
    return v.pendingHandle === 1
      ? "Ready (pending handle queued)"
      : "No pending handle (client holds pipe)";
  }
  if (v.acceptPhase === "WaitingConnect") {
    return "Listening on pipe instance";
  }
  if (v.acceptPhase === "AcceptFailed") {
    return "Accept failed (handle still open)";
  }
  return "Client accepted (spawning I/O)";
};

export const group = (v) => {
  const total = v.pendingHandle + v.acceptHandle + v.activeClientHandles;
  if ((v.running && total === 0) || v.clientSawFileNotFound) return "bug";
  if (!v.running) return "stopped";
  if (v.acceptPhase === "WaitingConnect") return "listening";
  if (v.acceptPhase === "TakeOrCreate") return "ready";
  return "accepting";
};

export const step = (action, from) => {
  if (action === "BeginShutdown" && state(from) !== "Listening on pipe instance") {
    return null;
  }
  switch (action) {
    case "TakePendingPipe":
      return "take pending pipe handle";
    case "CreateReplacementPipe":
      return "create replacement pipe";
    case "ConnectSucceeds":
      return "client connects";
    case "ConnectTransientFail":
      return "client aborts before accept";
    case "DropFailedPipeBeforeCreate":
      return "drop failed handle before creating next";
    case "CreateNextAndSpawnClient":
      return "create next handle and spawn I/O";
    case "CreateNextFailsAndSpawnClient":
      return "next handle fails, still spawn I/O";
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
