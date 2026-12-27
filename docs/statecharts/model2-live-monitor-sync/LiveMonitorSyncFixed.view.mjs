export const title = "LiveMonitor Sync (Fixed - Post-Detach Stop and LastConfirmed Rollback)";

export const colors = {
  detached: "tan",
  synced: "teal",
  syncing: "purple",
  recovery: "orange",
  reconciling: "blue",
};

export const state = (v) => {
  switch (v.syncState) {
    case "Detached":
      return "Detached (Runner stopped)";
    case "Synced":
      return "Synced (UI matches Runner)";
    case "Syncing":
      return "Syncing toggle RPC";
    case "AwaitingReconnect":
      return "Awaiting reconnect";
    case "Reconciling":
      return "Reconciling via ReconnectCompleted";
    case "CleanupStop":
      return "Detached during reconcile (stop pending)";
    default:
      return v.syncState;
  }
};

export const group = (v) => {
  switch (v.syncState) {
    case "Detached":
      return "detached";
    case "Synced":
      return "synced";
    case "Syncing":
      return "syncing";
    case "AwaitingReconnect":
      return "recovery";
    default:
      return "reconciling";
  }
};

export const step = (action) => {
  switch (action) {
    case "AttachConnected":
      return "open Live Monitor [connected]";
    case "AttachWhileDisconnected":
      return "open Live Monitor [disconnected]";
    case "DetachQuiescent":
      return "leave Live Monitor (clear cache)";
    case "DetachDuringReconciling":
      return "leave during reconcile (arm post-detach stop)";
    case "ReconnectCleanupStop":
      return "ReconnectCompleted sends post-detach stop";
    case "UserFirstToggle":
    case "UserSecondRapidToggle":
      return "toggle pause/section (no pre-cache)";
    case "FirstToggleFailsSuperseded":
      return "superseded toggle ignored";
    case "ToggleRpcSucceeds":
      return "monitor.set ACK (update lastConfirmed)";
    case "ToggleRpcFailsRollsBackToConfirmed":
      return "monitor.set fails (rollback to lastConfirmed)";
    case "PipeDrops":
      return "pipe drops (runner stops)";
    case "ReconnectStartsReconcile":
      return "reconnect opens pipe";
    case "ReconnectWhileDetached":
      return "reconnect completes";
    case "ReconnectReconcileSucceeds":
      return "reconcile authoritative state ACK";
    default:
      return action;
  }
};
