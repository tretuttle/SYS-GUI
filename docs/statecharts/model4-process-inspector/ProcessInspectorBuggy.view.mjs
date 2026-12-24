export const title = "ProcessInspectorSession (Pre-Guard - Missing sessionId Matching)";

export const colors = {
  closed: "tan",
  loading: "purple",
  ready: "teal",
  terminal: "orange",
  bug: "pink",
};

export const state = (v) => {
  const breaksStale = v.staleApplied;
  const breaksUnload =
    v.unloaded &&
    (v.shellState !== "Closed" ||
      v.tabSig !== "Idle" ||
      v.tabDlls !== "Idle" ||
      v.tabHandles !== "Idle" ||
      v.killInFlight);

  if (breaksStale && breaksUnload) {
    return "Bug: Stale reply resurrected unloaded inspector";
  }
  if (breaksStale) {
    return "Bug: Stale reply corrupted inspector state";
  }
  if (v.unloaded) {
    return v.staleReplyPending ? "Unloaded (stale reply in flight)" : "Unloaded";
  }
  if (v.shellState === "Closed") {
    return v.staleReplyPending ? "Closed (stale reply in flight)" : "Closed";
  }
  if (v.shellState === "Loading") {
    return v.staleReplyPending ? "Loading (stale reply in flight)" : "Loading";
  }
  if (v.shellState === "Ready") {
    return "Ready";
  }
  return "Non-Ready or Exited";
};

export const group = (v) => {
  if (v.staleApplied) return "bug";
  if (v.unloaded || v.shellState === "Closed") return "closed";
  if (v.shellState === "Loading") return "loading";
  if (v.shellState === "Ready") return "ready";
  return "terminal";
};

export const step = (action, from, to) => {
  const fromLabel = state(from);
  const toLabel = state(to);

  if (
    action === "UnloadPage" &&
    fromLabel !== "Closed" &&
    fromLabel !== "Loading" &&
    fromLabel !== "Bug: Stale reply corrupted inspector state"
  ) {
    return null;
  }
  if (
    fromLabel === "Bug: Stale reply corrupted inspector state" &&
    toLabel !== "Bug: Stale reply resurrected unloaded inspector"
  ) {
    return null;
  }
  if (fromLabel === "Bug: Stale reply resurrected unloaded inspector") {
    return null;
  }
  if (action === "PipeDisconnects" && fromLabel !== "Loading") {
    return null;
  }
  if (action === "ClosePanel" && fromLabel !== "Loading" && fromLabel !== "Ready") {
    return null;
  }
  if (
    (action === "InspectUser" || action === "InspectProtected") &&
    fromLabel !== "Closed" &&
    fromLabel !== "Loading" &&
    fromLabel !== "Ready"
  ) {
    return null;
  }

  switch (action) {
    case "InspectUser":
    case "InspectProtected":
      return fromLabel === "Closed" ? "inspect process" : "retarget process";
    case "OverviewOk":
      return "overview and signature succeed";
    case "OverviewNonReady":
      return "access denied, exited, missing tool, or error";
    case "VisitDllsTab":
    case "VisitHandlesTab":
      return "lazy-load tab";
    case "DllsReplyOk":
    case "HandlesReplyOk":
      return "tab reply arrives";
    case "LiveRowDisappeared":
      return "live row disappears";
    case "StartKill":
      return "confirm monitor.kill";
    case "KillCompletes":
      return "kill succeeds";
    case "PipeDisconnects":
      return "pipe disconnects";
    case "PipeReconnects":
      return "pipe reconnects";
    case "ClosePanel":
      return "close drawer";
    case "UnloadPage":
      return "unload Live Monitor";
    case "StaleReplyCorruptsState":
      return "stale reply arrives (no sessionId check)";
    case "Done":
      return "stay unloaded";
    default:
      return action;
  }
};
