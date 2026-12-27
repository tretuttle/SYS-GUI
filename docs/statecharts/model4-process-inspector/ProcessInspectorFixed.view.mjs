export const title = "ProcessInspectorSession (Fixed - Absorbing Exited, sessionId and Tab LoadId, Separate Signature, End by creation time)";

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
      return "Loading (Overview only)";
    case "Ready":
      if (v.killPhase === "Killing") {
        return "Ready (End in flight)";
      }
      if (v.killPhase === "Checking") {
        return "Ready (Checking the target after End)";
      }
      return v.tabSig === "Loading"
        ? "Ready (Signature check in flight)"
        : "Ready (Signature and lazy tabs)";
    default:
      return "Non-Ready (AccessDenied, MissingTool, or Error)";
  }
};

export const group = (v) => {
  if (v.unloaded || v.shellState === "Closed") return "closed";
  if (v.shellState === "Exited") return "terminal";
  if (v.staleReplyPending) return "stale";
  if (v.shellState === "Loading") return "loading";
  if (v.shellState === "Ready") {
    return v.killPhase !== "None" ? "killing" : "ready";
  }
  return "terminal";
};

const VISIBLE_ARROWS = new Set([
  "Closed->Loading (Overview only)",
  "Closed->Unloaded (Quiesced)",
  "Loading (Overview only)->Ready (Signature check in flight)",
  "Loading (Overview only)->Ready (Signature and lazy tabs)",
  "Loading (Overview only)->Exited (Absorbing, kill disabled)",
  "Loading (Overview only)->Non-Ready (AccessDenied, MissingTool, or Error)",
  "Loading (Overview only)->Closed (stale reply in flight)",
  "Loading (Overview only)->Unloaded (stale reply in flight)",
  "Loading (Overview only)->Loading or Active (stale reply in flight)",
  "Ready (Signature check in flight)->Ready (Signature and lazy tabs)",
  "Ready (Signature check in flight)->Ready (End in flight)",
  "Ready (Signature check in flight)->Exited (Absorbing, kill disabled)",
  "Ready (Signature check in flight)->Exited (stale reply in flight)",
  "Ready (Signature check in flight)->Closed (stale reply in flight)",
  "Ready (Signature check in flight)->Unloaded (stale reply in flight)",
  "Ready (Signature and lazy tabs)->Closed",
  "Ready (Signature and lazy tabs)->Exited (Absorbing, kill disabled)",
  "Ready (Signature and lazy tabs)->Exited (stale reply in flight)",
  "Ready (Signature and lazy tabs)->Ready (End in flight)",
  "Ready (End in flight)->Ready (Checking the target after End)",
  "Ready (Checking the target after End)->Ready (Signature and lazy tabs)",
  "Ready (Checking the target after End)->Ready (Signature check in flight)",
  "Ready (Checking the target after End)->Exited (Absorbing, kill disabled)",
  "Ready (Checking the target after End)->Exited (stale reply in flight)",
  "Ready (End in flight)->Exited (Absorbing, kill disabled)",
  "Ready (End in flight)->Exited (stale reply in flight)",
  "Ready (End in flight)->Ready (Signature and lazy tabs)",
  "Ready (End in flight)->Ready (Signature check in flight)",
  "Exited (Absorbing, kill disabled)->Closed",
  "Non-Ready (AccessDenied, MissingTool, or Error)->Closed",
  "Unloaded (stale reply in flight)->Unloaded (Quiesced)",
  "Closed (stale reply in flight)->Closed",
  "Exited (stale reply in flight)->Exited (Absorbing, kill disabled)",
  "Loading or Active (stale reply in flight)->Loading (Overview only)",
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
      return "overview ok (Ready, start signature load)";
    case "OverviewNonReady":
      return to.shellState === "Exited"
        ? "process exited"
        : "access denied, missing tool, or error";
    case "LoadOrRefreshSig":
    case "LoadOrRefreshDlls":
    case "LoadOrRefreshHandles":
      return "load or refresh tab (new loadId)";
    case "CancelSigLoad":
    case "CancelDllsLoad":
    case "CancelHandlesLoad":
      return "cancel tab load (restore data or Cancelled)";
    case "SigReplyOk":
    case "DllsReplyOk":
    case "HandlesReplyOk":
      return "tab reply ok";
    case "SigReplyFail":
    case "DllsReplyFail":
    case "HandlesReplyFail":
      return "tab reply failed (session stays Ready)";
    case "TabReplyExited":
    case "LiveRowDisappeared":
      return "target exited (live row or facet reply)";
    case "StartKill":
      return "send monitor.kill with the creation time";
    case "KillEndsProcess":
      return "process ended";
    case "KillFindsTargetGone":
      return "target already gone";
    case "KillOutcomeUnclear":
      return "tree incomplete or timeout";
    case "KillCheckFindsTargetGone":
      return "target already gone";
    case "KillCheckLeavesReady":
      return "target still runs or no answer (stay Ready)";
    case "KillFailsStaysReady":
      return "End failed (stay Ready)";
    case "TargetExits":
    case "PidGoesToAnotherProcess":
      return "Windows ends the process or reuses its PID";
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
