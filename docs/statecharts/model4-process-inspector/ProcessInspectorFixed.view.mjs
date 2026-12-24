export const title = "ProcessInspectorSession (Fixed Wave 6c - Absorbing Exited, sessionId, Kill Guard)";

export const colors = {
  closed: "tan",
  loading: "purple",
  ready: "teal",
  killing: "orange",
  terminal: "blue",
  stale: "yellow",
};

export const state = (v) => {
  if (v.unloaded) {
    return v.staleReplyPending
      ? "Unloaded (stale reply in flight)"
      : "Unloaded (Quiesced)";
  }
  if (v.shellState === "Closed") {
    return v.staleReplyPending ? "Closed (stale reply in flight)" : "Closed";
  }
  if (v.shellState === "Exited") {
    return v.staleReplyPending
      ? "Exited (stale reply in flight)"
      : "Exited (Absorbing, kill disabled)";
  }
  if (v.staleReplyPending) {
    return "Loading or Active (stale reply in flight)";
  }
  switch (v.shellState) {
    case "Loading":
      return "Loading (Overview and Signature)";
    case "Ready":
      return v.killInFlight
        ? "Ready (Kill in flight)"
        : "Ready (Lazy tabs enabled)";
    default:
      return "Non-Ready (AccessDenied, MissingTool, or Error)";
  }
};

export const group = (v) => {
  if (v.unloaded || v.shellState === "Closed") return "closed";
  if (v.shellState === "Exited") return "terminal";
  if (v.staleReplyPending) return "stale";
  if (v.shellState === "Loading") return "loading";
  if (v.shellState === "Ready") return v.killInFlight ? "killing" : "ready";
  return "terminal";
};

const VISIBLE_ARROWS = new Set([
  "Closed->Loading (Overview and Signature)",
  "Closed->Unloaded (Quiesced)",
  "Loading (Overview and Signature)->Ready (Lazy tabs enabled)",
  "Loading (Overview and Signature)->Exited (Absorbing, kill disabled)",
  "Loading (Overview and Signature)->Non-Ready (AccessDenied, MissingTool, or Error)",
  "Loading (Overview and Signature)->Closed (stale reply in flight)",
  "Loading (Overview and Signature)->Unloaded (stale reply in flight)",
  "Loading (Overview and Signature)->Loading or Active (stale reply in flight)",
  "Ready (Lazy tabs enabled)->Closed",
  "Ready (Lazy tabs enabled)->Exited (Absorbing, kill disabled)",
  "Ready (Lazy tabs enabled)->Exited (stale reply in flight)",
  "Ready (Lazy tabs enabled)->Ready (Kill in flight)",
  "Ready (Kill in flight)->Exited (Absorbing, kill disabled)",
  "Ready (Kill in flight)->Non-Ready (AccessDenied, MissingTool, or Error)",
  "Exited (Absorbing, kill disabled)->Closed",
  "Non-Ready (AccessDenied, MissingTool, or Error)->Closed",
  "Unloaded (stale reply in flight)->Unloaded (Quiesced)",
  "Closed (stale reply in flight)->Closed",
  "Exited (stale reply in flight)->Exited (Absorbing, kill disabled)",
  "Loading or Active (stale reply in flight)->Loading (Overview and Signature)",
]);

export const step = (action, from, to) => {
  const fromLabel = state(from);
  const toLabel = state(to);

  if (fromLabel !== toLabel && !VISIBLE_ARROWS.has(`${fromLabel}->${toLabel}`)) {
    return null;
  }

  switch (action) {
    case "InspectUser":
    case "InspectProtected":
      return from.shellState === "Closed"
        ? "inspect process"
        : "retarget process (bump sessionId)";
    case "OverviewOk":
      return "overview and signature ok";
    case "OverviewNonReady":
      return to.shellState === "Exited"
        ? "process exited"
        : "access denied, missing tool, or error";
    case "VisitDllsTab":
    case "VisitHandlesTab":
      return "lazy-load tab";
    case "DllsReplyOk":
    case "HandlesReplyOk":
      return "tab reply arrives";
    case "DllsReplyExited":
    case "HandlesReplyExited":
    case "LiveRowDisappeared":
      return "target exited (live row or facet reply)";
    case "StartKill":
      return "confirm monitor.kill [unprotected PID]";
    case "KillCompletes":
      return "kill succeeds";
    case "KillFails":
      return to.shellState === "Exited"
        ? "kill target already exited"
        : "kill denied, missing tool, or error";
    case "PipeDisconnects":
      return "pipe disconnects";
    case "PipeReconnects":
      return "pipe reconnects";
    case "ClosePanel":
      return "close drawer (cancel jobs)";
    case "UnloadPage":
      return "unload page (cancel and quiesce)";
    case "StaleReplyDropped":
      return "stale or post-Exited reply ignored";
    case "Done":
      return "stay unloaded";
    default:
      return action;
  }
};
