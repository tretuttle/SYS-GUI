export const title = "LiveMonitor Sync (Pre-Fix - Pre-Send Cache, Detach Race, Double-Fail Rollback)";

export const colors = {
  detached: "tan",
  synced: "teal",
  inflight: "purple",
  disconnected: "orange",
  bug: "pink",
};

export const state = (v) => {
  const bReconnect =
    v.reconnected &&
    v.pipe === "Connected" &&
    v.uiAttached &&
    v.inFlightToggles === 0 &&
    (!v.runnerActive || v.runnerMode !== v.uiMode);
  const bDetached =
    !v.uiAttached &&
    v.pipe === "Connected" &&
    v.inFlightToggles === 0 &&
    v.runnerActive;
  const bRollback =
    v.pipe === "Connected" &&
    v.uiAttached &&
    v.inFlightToggles === 0 &&
    !v.reconnected &&
    (!v.runnerActive || v.uiMode !== v.runnerMode);

  if (bDetached) {
    return "Bug: Runner polling after Detach";
  }
  if (bRollback) {
    return "Bug: Rollback restored unconfirmed click";
  }
  if (bReconnect) {
    return "Bug: UI and Runner disagree after reconnect";
  }
  if (!v.uiAttached) {
    return v.pipe === "Replaying" ? "Detached during replay" : "Detached";
  }
  if (v.inFlightToggles === 2) {
    return "Two rapid toggles in flight";
  }
  if (v.inFlightToggles === 1) {
    return v.pipe === "Connected"
      ? "Toggle RPC in flight (connected)"
      : "Toggle RPC in flight (not connected)";
  }
  if (v.cachedMode !== v.uiMode) {
    return "Poisoned cache (awaiting replay)";
  }
  if (v.pipe === "Disconnected") {
    return "Disconnected";
  }
  if (v.pipe === "Replaying") {
    return "Replaying";
  }
  return "Synced (UI matches Runner)";
};

export const group = (v) => {
  const s = state(v);
  if (s.startsWith("Bug")) return "bug";
  if (!v.uiAttached) return "detached";
  if (v.inFlightToggles > 0) return "inflight";
  if (v.pipe !== "Connected") return "disconnected";
  return "synced";
};

export const step = (action, from, to) => {
  const fromLabel = state(from);
  const toLabel = state(to);

  // Hide secondary off-bug-path edges while keeping all 3 shortest bug paths & valid exits intact
  if (
    (fromLabel === "Synced (UI matches Runner)" && toLabel === "Detached") ||
    (fromLabel === "Detached" && toLabel === "Detached during replay") ||
    (fromLabel === "Detached during replay" && toLabel === "Detached") ||
    (fromLabel === "Disconnected" && toLabel === "Toggle RPC in flight (not connected)") ||
    (fromLabel === "Toggle RPC in flight (connected)" && toLabel === "Toggle RPC in flight (not connected)") ||
    (fromLabel === "Toggle RPC in flight (not connected)" && toLabel === "Two rapid toggles in flight") ||
    (fromLabel === "Two rapid toggles in flight" && toLabel === "Toggle RPC in flight (not connected)") ||
    (fromLabel === "Replaying" && toLabel === "Synced (UI matches Runner)") ||
    (fromLabel === "Poisoned cache (awaiting replay)" && toLabel === "Detached during replay") ||
    (fromLabel === "Poisoned cache (awaiting replay)" && toLabel === "Toggle RPC in flight (not connected)") ||
    (fromLabel === "Poisoned cache (awaiting replay)" && toLabel === "Toggle RPC in flight (connected)") ||
    (fromLabel === "Poisoned cache (awaiting replay)" && toLabel === "Detached") ||
    (fromLabel === "Toggle RPC in flight (not connected)" && toLabel === "Poisoned cache (awaiting replay)")
  ) {
    return null;
  }
  if (
    fromLabel.startsWith("Bug") &&
    toLabel !== "Detached" &&
    toLabel !== "Poisoned cache (awaiting replay)"
  ) {
    return null;
  }

  switch (action) {
    case "AttachPage":
      return "open Live Monitor";
    case "DetachConnected":
    case "DetachDuringReplay":
      return "leave Live Monitor";
    case "UserFirstToggle":
      return "click 1: ProcRun to ProcPause";
    case "UserSecondRapidToggle":
      return "click 2: ProcPause to ConnRun";
    case "FirstToggleFailsSuperseded":
      return "click 1 fails (superseded)";
    case "ToggleRpcSucceeds":
      return "monitor.set succeeds";
    case "ToggleRpcFailsRollsBackToPrev":
      return "monitor.set fails (rollback to local prev)";
    case "PipeDrops":
      return "pipe drops (runner stops)";
    case "ReconnectStartsReplay":
      return "reconnect opens pipe";
    case "ReconnectReplaysCachedSub":
      return "replay cached monitor.set";
    default:
      return action;
  }
};
