-------------------- MODULE RehydrateWireOrderingBuggy --------------------
(*
  Formal model of RunnerClient hello rehydration & first-connect event ordering
  prior to Wave 6c (no fictitious SettingsService revision field — pure wire ordering!):

  Demonstrates BOTH real A1/ST1 defects:
  1. First-connect race (8a90cb0, Opus #6): App.xaml.cs called ConnectAndHelloAsync
     (starting ReadLoopAsync) BEFORE constructing and subscribing Settings/Launcher/
     MonitorStore services, so any wire event (`acquire.exit`, `settings.changed`)
     arriving immediately after initial `hello` was silently dropped (0 subscribers)!
  2. Reconnect TCS-hop race (893d601, Opus A1/ST1): delayed SnapshotRehydrated(hello)
     after direct wire events overwrote newer `acquire.exit` and rolled settings back!
*)
EXTENDS Naturals

VARIABLES
    connectKind,          \* "FirstConnect" | "Reconnect"
    subscribersReady,     \* BOOLEAN: services subscribed to RunnerClient events
    runnerAcquireActive,  \* BOOLEAN: Runner active_acquire.is_some()
    runnerSettingsVal,    \* "v1" | "v2" (concrete settings state, e.g. Dark -> Light)
    wirePhase,            \* "Connecting" | "HelloOnWire" | "Streaming" | "Drained"
    helloAcq,             \* BOOLEAN: acquireActive captured in hello reply
    helloSettingsVal,     \* "v1" | "v2": settings captured in hello reply
    helloHopPending,      \* BOOLEAN: SnapshotRehydrated(hello) still awaiting async hop
    acquireExitPending,   \* BOOLEAN: acquire.exit frame on wire after hello
    settingsEventPending, \* BOOLEAN: settings.changed("v2") frame on wire after hello
    uiAcquireActive,      \* BOOLEAN: ToolLauncherService._isAcquireActive
    uiSettingsVal,        \* "v1" | "v2": SettingsService.Current
    eventDropped,         \* BOOLEAN: ghost observer — wire event fired with 0 subscribers
    staleHelloOverwrote   \* BOOLEAN: ghost observer — older hello overwrote newer wire event

vars == <<connectKind, subscribersReady, runnerAcquireActive, runnerSettingsVal,
          wirePhase, helloAcq, helloSettingsVal, helloHopPending,
          acquireExitPending, settingsEventPending, uiAcquireActive, uiSettingsVal,
          eventDropped, staleHelloOverwrote>>

TypeOK ==
    /\ connectKind \in {"FirstConnect", "Reconnect"}
    /\ subscribersReady \in BOOLEAN
    /\ runnerAcquireActive \in BOOLEAN
    /\ runnerSettingsVal \in {"v1", "v2"}
    /\ wirePhase \in {"Connecting", "HelloOnWire", "Streaming", "Drained"}
    /\ helloAcq \in BOOLEAN
    /\ helloSettingsVal \in {"v1", "v2"}
    /\ helloHopPending \in BOOLEAN
    /\ acquireExitPending \in BOOLEAN
    /\ settingsEventPending \in BOOLEAN
    /\ uiAcquireActive \in BOOLEAN
    /\ uiSettingsVal \in {"v1", "v2"}
    /\ eventDropped \in BOOLEAN
    /\ staleHelloOverwrote \in BOOLEAN

Init ==
    (* Nondeterministically start in FirstConnect (subscribersReady = FALSE!) OR Reconnect (subscribersReady = TRUE) *)
    /\ connectKind \in {"FirstConnect", "Reconnect"}
    /\ subscribersReady = (connectKind = "Reconnect")
    /\ runnerAcquireActive = TRUE
    /\ runnerSettingsVal = "v1"
    /\ wirePhase = "Connecting"
    /\ helloAcq = TRUE
    /\ helloSettingsVal = "v1"
    /\ helloHopPending = FALSE
    /\ acquireExitPending = FALSE
    /\ settingsEventPending = FALSE
    /\ uiAcquireActive = TRUE
    /\ uiSettingsVal = "v1"
    /\ eventDropped = FALSE
    /\ staleHelloOverwrote = FALSE

RunnerSendsHello ==
    /\ wirePhase = "Connecting"
    /\ helloAcq' = runnerAcquireActive
    /\ helloSettingsVal' = runnerSettingsVal
    /\ wirePhase' = "HelloOnWire"
    /\ UNCHANGED <<connectKind, subscribersReady, runnerAcquireActive, runnerSettingsVal,
                   helloHopPending, acquireExitPending, settingsEventPending,
                   uiAcquireActive, uiSettingsVal, eventDropped, staleHelloOverwrote>>

(* ReadLoopAsync reads hello reply, resolves TCS asynchronously, and keeps reading next wire lines *)
ReadLoopReadsHelloTcsHop ==
    /\ wirePhase = "HelloOnWire"
    /\ wirePhase' = "Streaming"
    /\ helloHopPending' = TRUE
    /\ UNCHANGED <<connectKind, subscribersReady, runnerAcquireActive, runnerSettingsVal,
                   helloAcq, helloSettingsVal, acquireExitPending, settingsEventPending,
                   uiAcquireActive, uiSettingsVal, eventDropped, staleHelloOverwrote>>

RunnerFinishesAcquire ==
    /\ wirePhase \in {"HelloOnWire", "Streaming"}
    /\ runnerAcquireActive
    /\ runnerAcquireActive' = FALSE
    /\ acquireExitPending' = TRUE
    /\ UNCHANGED <<connectKind, subscribersReady, runnerSettingsVal, wirePhase,
                   helloAcq, helloSettingsVal, helloHopPending, settingsEventPending,
                   uiAcquireActive, uiSettingsVal, eventDropped, staleHelloOverwrote>>

RunnerUpdatesSettings ==
    /\ wirePhase \in {"HelloOnWire", "Streaming"}
    /\ runnerSettingsVal = "v1"
    /\ runnerSettingsVal' = "v2"
    /\ settingsEventPending' = TRUE
    /\ UNCHANGED <<connectKind, subscribersReady, runnerAcquireActive, wirePhase,
                   helloAcq, helloSettingsVal, helloHopPending, acquireExitPending,
                   uiAcquireActive, uiSettingsVal, eventDropped, staleHelloOverwrote>>

(* BUG (FirstConnect): ReadLoopAsync dispatches acquire.exit before services subscribe -> DROPPED! *)
ReadLoopDispatchesAcquireExit ==
    /\ wirePhase = "Streaming"
    /\ acquireExitPending
    /\ acquireExitPending' = FALSE
    /\ IF subscribersReady THEN
          /\ uiAcquireActive' = FALSE
          /\ UNCHANGED eventDropped
       ELSE
          /\ eventDropped' = TRUE
          /\ UNCHANGED uiAcquireActive
    /\ UNCHANGED <<connectKind, subscribersReady, runnerAcquireActive, runnerSettingsVal,
                   wirePhase, helloAcq, helloSettingsVal, helloHopPending,
                   settingsEventPending, uiSettingsVal, staleHelloOverwrote>>

ReadLoopDispatchesSettingsChanged ==
    /\ wirePhase = "Streaming"
    /\ settingsEventPending
    /\ settingsEventPending' = FALSE
    /\ IF subscribersReady THEN
          /\ uiSettingsVal' = "v2"
          /\ UNCHANGED eventDropped
       ELSE
          /\ eventDropped' = TRUE
          /\ UNCHANGED uiSettingsVal
    /\ UNCHANGED <<connectKind, subscribersReady, runnerAcquireActive, runnerSettingsVal,
                   wirePhase, helloAcq, helloSettingsVal, helloHopPending,
                   acquireExitPending, uiAcquireActive, staleHelloOverwrote>>

(* FirstConnect constructs services and applies hello AFTER ConnectAndHelloAsync returns;
   Reconnect fires delayed SnapshotRehydrated(hello) AFTER wire events already ran! *)
ThreadpoolHopAppliesHello ==
    /\ helloHopPending
    /\ helloHopPending' = FALSE
    /\ subscribersReady' = TRUE
    /\ staleHelloOverwrote' = (staleHelloOverwrote \/
           (subscribersReady /\ ((helloAcq /\ ~uiAcquireActive) \/ (helloSettingsVal = "v1" /\ uiSettingsVal = "v2"))))
    /\ uiAcquireActive' = helloAcq
    /\ uiSettingsVal' = helloSettingsVal
    /\ UNCHANGED <<connectKind, runnerAcquireActive, runnerSettingsVal, wirePhase,
                   helloAcq, helloSettingsVal, acquireExitPending, settingsEventPending, eventDropped>>

SettleQuiescent ==
    /\ wirePhase = "Streaming"
    /\ ~helloHopPending
    /\ ~acquireExitPending
    /\ ~settingsEventPending
    /\ wirePhase' = "Drained"
    /\ UNCHANGED <<connectKind, subscribersReady, runnerAcquireActive, runnerSettingsVal,
                   helloAcq, helloSettingsVal, helloHopPending, acquireExitPending,
                   settingsEventPending, uiAcquireActive, uiSettingsVal,
                   eventDropped, staleHelloOverwrote>>

Done ==
    /\ wirePhase = "Drained"
    /\ UNCHANGED vars

Next ==
    \/ RunnerSendsHello
    \/ ReadLoopReadsHelloTcsHop
    \/ RunnerFinishesAcquire
    \/ RunnerUpdatesSettings
    \/ ReadLoopDispatchesAcquireExit
    \/ ReadLoopDispatchesSettingsChanged
    \/ ThreadpoolHopAppliesHello
    \/ SettleQuiescent
    \/ Done

(* === Safety Invariants === *)

NoFirstConnectEventDropped ==
    ~eventDropped

NoStaleHelloOverwrite ==
    ~staleHelloOverwrote

UiMatchesRunnerAtQuiescence ==
    (wirePhase = "Drained") =>
        (uiAcquireActive = runnerAcquireActive /\ uiSettingsVal = runnerSettingsVal)

=============================================================================
