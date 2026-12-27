# SysHub state machines

SysHub has concurrent parts on both sides of a pipe: connections, sampling, inline runs, and windows that close at any moment. This document lists the state machines that control them, and it presents TLA+ models of the five with the hardest interleavings.

Each model has two specifications in [statecharts](statecharts/). A `Buggy` specification describes an earlier version of the code, or a design without the guard. A `Fixed` specification describes the current design with the guard. TLC, the TLA+ model checker, explores every reachable state of a specification and tests rules in each one.

The models are written by hand. They show that a design has no bad interleaving within the limits of the model. They do not prove that the code matches the design. The tests in [TESTING_AND_DEMOS.md](TESTING_AND_DEMOS.md) cover that side.

## Results

The 5 TLA+ models have 10 specifications.

| Model | Specification | Distinct states | Result |
| --- | --- | ---: | --- |
| 1. Runner client connection | [RunnerClientBuggy](statecharts/model1-runner-client/RunnerClientBuggy.tla) | 103 | Breaks 2 rules |
| | [RunnerClientFixed](statecharts/model1-runner-client/RunnerClientFixed.tla) | 35 | All rules hold |
| 2. Live Monitor subscription | [LiveMonitorSyncBuggy](statecharts/model2-live-monitor-sync/LiveMonitorSyncBuggy.tla) | 150 | Breaks 3 rules |
| | [LiveMonitorSyncFixed](statecharts/model2-live-monitor-sync/LiveMonitorSyncFixed.tla) | 66 | All rules hold |
| 3. Pipe accept loop | [PipeServerBuggy](statecharts/model3-pipe-server/PipeServerBuggy.tla) | 34 | Breaks 2 rules |
| | [PipeServerFixed](statecharts/model3-pipe-server/PipeServerFixed.tla) | 16 | All rules hold |
| 4. Process Inspector session | [ProcessInspectorBuggy](statecharts/model4-process-inspector/ProcessInspectorBuggy.tla) | 296 | Breaks 2 rules |
| | [ProcessInspectorFixed](statecharts/model4-process-inspector/ProcessInspectorFixed.tla) | 13,386 | All rules hold |
| 5. Snapshot and event order | [RehydrateWireOrderingBuggy](statecharts/model5-rehydrate-wire-ordering/RehydrateWireOrderingBuggy.tla) | 78 | Breaks 3 rules |
| | [RehydrateWireOrderingFixed](statecharts/model5-rehydrate-wire-ordering/RehydrateWireOrderingFixed.tla) | 3,919 | All rules hold |

"All rules hold" includes the absence of deadlocks. [Check the models](#check-the-models) has the commands that reproduce the table.

### How to read the diagrams

Each diagram groups the TLC states with the `.view.mjs` file next to the specification. Steps that stay inside one group are not drawn. Some views also leave out repeated arrows, such as "close" from every state. In the `Buggy` diagrams, a pink state breaks a rule, and the legend marks the shortest path to it.

## State machines in the code

### Runner

| State machine | States | Rules |
| --- | --- | --- |
| Shutdown (`core.rs`) | `RunnerShutdownState`: `Running`, `QuitAfterAcquire`, `Quitting` | While `Quitting`, every method except `hello` and `app.quit` fails with `quitting`. Reopening the window returns `QuitAfterAcquire` to `Running`. |
| Client process (`core.rs`) | `UiLifecycleState`: `Absent`, `Launching`, `AwaitingReady`, `Connected`, `Reconnecting`, `Closing` | Only the expected process ID gets the `ui` role. A client that needs more than 15 seconds to start, or more than 5 seconds to reconnect or close, is replaced at the next request to open the window. |
| Inline run (`core.rs`) | `RunLifecycleState`: `Running`, `Cancelling`, `Completed` | The run ID stays reserved until `run.exit` is queued. A cancelled run reports `cancelled`. |
| Suite installation (`core.rs`) | `active_acquire`: absent or present | One `winget` operation at a time |
| Inspection jobs (`core.rs`) | `active_inspect_sessions`: a list of jobs for each session | Cancelling a session ends all of its jobs. |
| Pipe accept loop (`pipe.rs`), model 3 | `PipeAcceptState`: `Listening`, `HandingOff`, `Recovering`, `ShuttingDown` | At least one server handle is open until shutdown, unless Windows refuses to create the next one in `HandingOff`. |
| Connection writer (`pipe.rs`) | `OutboundQueueState`: open, `closing_after_flush`, `closed` | A closing connection accepts no new frames. Queued replies are sent first. |
| Live Monitor (`monitor.rs`) | `MonitorPollState`: `Stopped`, `Active`, `Paused`, `PausedRefresh`, `ShuttingDown` | One sample at a time |
| Paused banner (`monitor.rs`) | `PausedBannerState`: `NotEmitted`, `Emitted`, `PreservingError` | An error from a refresh stays visible while Live Monitor is paused. |
| Overlap of `pslist -t` (`monitor.rs`) | `TreeOverlap`: `Unproven`, `Allowed`, `Banned` | `pslist -t` runs next to `pslist` only after both together stayed within the time limit of one. After a failure while they overlapped, it does not until the configuration changes. |
| Hardware query (`monitor.rs`) | `PsInfoRetryState`: loaded for a configuration, or waiting for a retry | A cancelled query does not count as a failure. A new configuration starts over. |
| Process metrics (`monitor.rs`) | `ProcessMetricsState`: baselines, tree cache, sample counter | If another process has the process ID in the next sample, the row gets a higher `gen` and no CPU value. After a sample without the process ID, `gen` starts at 1 again. |
| Inspected process (`inspect.rs`) | `ProcessClass`: `Alive`, `Exited`, `AccessDenied`, `Invalid`, `Protected` | The class is known before any tool starts. |
| Settings file (`settings.rs`) | `SettingsLoadState`: `Clean`, `StartupReadBlocked`, `LegacyMigrationBlocked` | In a blocked state, and after a file that is not valid JSON, `autoAcceptEula` is `false`. In a blocked state, the Runner also writes no settings until it can read the blocked file or the file is gone. |
| Fallback spawn (`supervise.rs`) | `FallbackRootState`: `shutting_down` and the number of processes in creation | Shutdown waits up to 3 seconds for a process that is being created, so that none stays suspended. |
| Tray icon (`tray.rs`) | `TrayWindowState`: the icon and the pinned tools shown in the open menu | A menu click starts the tool that the menu showed, even if the pins changed. |

### Client

| State machine | States | Rules |
| --- | --- | --- |
| Connection (`RunnerClient.cs`), models 1 and 5 | `RunnerConnectionState`: `Disconnected`, `InitialConnecting`, `Connected`, `Reconnecting`, `Terminated` | `Terminated` is final. Events apply in the order in which the Runner sent them. |
| Live Monitor subscription (`SystemTelemetryService.cs`), model 2 | `MonitorSubscriptionState`: `Detached`, `Active`, `Paused`, `PausedRefreshing`, `Disposed` | A failed change returns to the last state that the Runner confirmed. |
| Inline run (`ToolLauncherService.cs`) | `InlineRunState`: `Starting`, `Running`, `Cancelling`, `Completed`, `Cancelled`, `TimedOut`, `Failed`, `CancelUnconfirmed`, `OutcomeUnknown` | A lost connection or timed-out start gives `OutcomeUnknown`, not `Cancelled`. |
| Suite installation (`ToolLauncherService.cs`), model 5 | `AcquireFlowState`: `Idle`, `Running`, `Cancelling`, `Ended`. Also `_acquireEpoch` | A snapshot from an earlier connection is ignored. An operation becomes `Ended` with an unknown outcome when the snapshot of a later connection shows none, or when the connection is lost permanently. When cancel finds nothing to cancel, it waits briefly for a late exit before falling back to an unknown outcome. |
| Restart as administrator (`ToolLauncherService.cs`) | `_restartPending`, `_elevatedCopyStarted` | While the UAC prompt is open, and after the elevated copy has started, no inline run, installation, or second restart starts. A restart cannot begin during an inline run or an installation. |
| Settings (`SettingsService.cs`), model 5 | `_appliedSeq`, `_lastAppliedEpoch` | One change at a time. A reply does not replace a newer event. |
| Tools folder change (`SysinternalsDiscoveryService.cs`) | `ToolsFolderApplyStage`: `CheckingFolder`, `Saving`, `StillSaving`, `Scanning` | A newer change replaces an older one until the save of the older one is sent. After that, it waits for that save to end. SysHub checks a new folder before it saves it, but not a folder that the user reverts to. If the reply is lost, the next settings from the Runner show whether the folder was saved. |
| Process Inspector (`ProcessInspectorService.cs`), model 4 | `ProcessInspectorState`: `Closed`, `Loading`, `Ready`, `AccessDenied`, `Exited`, `MissingTool`, `Error` | `Exited` is final for the session. A reply for another session is ignored. |
| Process Inspector tabs (`ProcessInspectorService.cs`) | `ProcessInspectorTabState`: `Idle`, `Loading`, `Ready`, `TruncatedReady`, `AccessDenied`, `Exited`, `MissingTool`, `Cancelled`, `Error` | The signature belongs to the **Overview** tab and loads after the overview. The DLL and handle tabs load when the user opens them. After a cancelled load, a tab shows its earlier data again, or `Cancelled` if it had none. |
| Inline console (`ToolDetailPage.xaml.cs`) | `_session`, `_attachment` | The page shows the current or last run of its tool and receives output from that run only. The run continues when the user leaves the page. |

## Model 1: Runner client connection

The code is `RunnerClient.cs`. Five guards keep the connection state consistent:

- A read loop of an old pipe (`pipeId != _activePipeId`) cannot set `_reconnectNeeded` or start a reconnect.
- A new pipe stays in `_handshakePipe` until `hello` succeeds on initial connect, or until `hello`, `ui.ready`, and `monitor.set` replay succeed on reconnect.
- During reconnect, when `TryReconnectAsync` sees that the Runner process has ended (`!IsTrackedProcessAlive`), it goes to `Terminated` and fires `ConnectionLostPermanently` once without a second liveness re-check.
- A post-write reply timeout fails only that request and keeps the pipe open.
- A write that stops partway (`writeStarted && !writeCompleted`) aborts the pipe (`AbortPipe`).

### Without the guards

The read loop started before `hello` was sent, and the client had no state for "still connecting" or "rejected". When `hello` failed, the read loop ended and started a reconnect.

Rule `NoReconnectAfterFatalRejection` breaks after 3 steps:

1. The client starts the initial connection.
2. The Runner rejects `hello` permanently.
3. The read loop ends and starts a reconnect.

Rule `NoConcurrentReconnectDuringInitialConnect` breaks after 3 steps:

1. The client starts the initial connection.
2. `hello` fails with a temporary error, and the client prepares a retry.
3. The read loop ends and starts a reconnect next to that retry.

```mermaid
---
title: "Runner client connection without the guards"
---
stateDiagram-v2
  state "Legend" as legend {
    lg0: startup
    lg1: connected
    lg2: recovery
    lg3: stopped
    lg4: bug
    lg5: Breaks NoConcurrentReconnectDuringInitialConnect or NoReconnectAfterFatalRejection
    lg6: Path to the NoConcurrentReconnectDuringInitialConnect or NoReconnectAfterFatalRejection bug
  }
  class lg0 blue
  class lg1 teal
  class lg2 orange
  class lg3 tan
  class lg4 pink
  class lg5 breaks
  class lg6 bugPath
  s0: Disconnected
  s1: Initial handshake
  s2: Disposed
  s3: Fatal rejection
  s4: Connected
  s5: Initial retrying
  s6: Bug: Reconnecting after fatal rejection
  s7: Dropped (reader exiting)
  s8: Bug: Reconnect racing initial connect
  s9: Reconnecting
  s10: Bug: Racing reconnect and fatal rejection
  [*] --> s0
  s0 --> s1: start initial connect
  s1 --> s3: runner fatally rejects hello
  s1 --> s4: initial hello succeeds
  s1 --> s5: initial hello fails transiently
  s3 --> s6: reader exits and starts reconnect
  s4 --> s7: runner process exits or pipe drops unexpectedly
  s4 --> s2: close and dispose
  s1 --> s8: reader exits and starts reconnect
  s5 --> s1: retry initial connect
  s5 --> s8: reader exits and starts reconnect
  s7 --> s9: reader exits and starts reconnect
  s6 --> s3: runner dead, stop reconnect or runner fatally rejects reconnect or reconnect succeeds
  s9 --> s7: runner dead, stop reconnect
  s8 --> s5: runner dead, stop reconnect or reconnect succeeds
  s9 --> s4: reconnect succeeds
  s9 --> s3: runner fatally rejects reconnect
  s3 --> s10: reader exits and starts reconnect
  s10 --> s3: runner dead, stop reconnect or runner fatally rejects reconnect or reconnect succeeds
  classDef breaks fill:#ffecee,stroke:#e72e3b,stroke-width:2.5px,color:#cd2834
  class s0 blue
  class s0 bugPath
  class s1 blue
  class s1 bugPath
  class s2 tan
  class s3 tan
  class s3 bugPath
  class s4 teal
  class s5 blue
  class s5 bugPath
  class s6 pink
  class s6 breaks
  class s6 bugPath
  class s7 blue
  class s8 pink
  class s8 breaks
  class s8 bugPath
  class s9 orange
  class s10 pink
  class s10 breaks
```

### Current design

These rules hold: `NoConcurrentReconnectDuringInitialConnect`, `NoReconnectAfterFatalRejection`, `HandshakePipeNeverPublishedEarly`, `ConnectedNeverHasStaleReconnectNeeded`, `TerminatedIsAbsorbingAndQuiet`, `PermanentLossOnlyWhenTerminated`, and `FatalRejectionForcesTerminated`.

```mermaid
---
title: "Runner client connection, current design"
---
stateDiagram-v2
  state "Legend" as legend {
    lg0: idle
    lg1: connecting
    lg2: connected
    lg3: reconnecting
    lg4: terminated
  }
  class lg0 blue
  class lg1 purple
  class lg2 teal
  class lg3 orange
  class lg4 tan
  s0: Disconnected
  s1: InitialConnecting (private handshake pipe)
  s2: Terminated
  s3: Connected
  s4: Terminated (Stale reader pending)
  s5: Connected (Current reader drop pending)
  s6: Reconnecting (private handshake pipe)
  s7: Terminated (Current reader pending)
  s8: Connected (Stale reader pending)
  s9: Reconnecting (Stale reader pending)
  [*] --> s0
  s0 --> s1: start initial connect
  s1 --> s3: initial hello ok (publish pipe, clear reconnect flag)
  s1 --> s4: close or dispose or fatal rejection during initial hello
  s3 --> s5: pipe drops or write aborted or runner exits (pipe drops)
  s3 --> s4: close or dispose
  s4 --> s2: stale reader ignored (no reconnect flag mutation)
  s1 --> s0: runner dead, revert to disconnected
  s5 --> s6: reader starts reconnect
  s5 --> s7: close or dispose
  s1 --> s8: initial hello ok (publish pipe, clear reconnect flag)
  s6 --> s2: close or dispose or runner dead, one-shot terminate
  s7 --> s2: reader drop ignored while terminated
  s8 --> s5: pipe drops or write aborted or runner exits (pipe drops)
  s8 --> s3: stale reader ignored (no reconnect flag mutation)
  s6 --> s3: reconnect ok (publish pipe, clear reconnect flag)
  s6 --> s9: retry reconnect attempt or runner exits
  s6 --> s4: close or dispose or fatal rejection during reconnect
  s9 --> s6: stale reader ignored (no reconnect flag mutation)
  s9 --> s4: close or dispose or fatal rejection during reconnect or runner dead, one-shot terminate
  s9 --> s8: reconnect ok (publish pipe, clear reconnect flag)
  class s0 blue
  class s1 purple
  class s2 tan
  class s3 teal
  class s4 tan
  class s5 teal
  class s6 orange
  class s7 tan
  class s8 teal
  class s9 orange
```

The model leaves out the lengths of the retry delays, the number of initial attempts, individual requests, and the frame size limits.

## Model 2: Live Monitor subscription

The code is `RunnerClient.cs`, `SystemTelemetryService.cs`, and `monitor.rs`. The model uses three modes: processes running, processes paused, and connections running. Two race conditions were fixed:

- **Detach during reconnect**: the user leaves the page during a reconnect, and without a post-detach stop the Runner keeps sampling.
- **Double-failed toggle rollback**: two quick changes fail, and rolling back to the local previous value returns to the first unconfirmed change instead of the last confirmed state.

### Without the guards

Rule `DetachedImpliesRunnerStopped` breaks after 4 steps (detach during reconnect):

1. The pipe drops, and the Runner stops sampling.
2. The client opens a new pipe.
3. The user leaves Live Monitor.
4. The client replays the stored `monitor.set`, and the Runner samples for nobody.

Rule `RollbackRestoresConfirmedState` breaks after 4 steps (double-failed toggle rollback):

1. The user pauses.
2. The user selects Connections before the first request ends.
3. The first request fails.
4. The second request fails, and the page returns to the paused state that the Runner never confirmed.

Rule `RunnerAndUiPauseAgreeAfterReconnect` breaks after 5 steps:

1. The pipe drops, and the Runner stops sampling.
2. The client opens a new pipe.
3. The user pauses, and the client stores the new state before the Runner confirms it.
4. The client replays the stored state.
5. The user's request fails, and the page returns to the running state while the Runner is paused.

TLC prints another path of the same length, in which the request fails before the pipe drops.

```mermaid
---
title: "Live Monitor subscription without the guards"
---
stateDiagram-v2
  state "Legend" as legend {
    lg0: detached
    lg1: synced
    lg2: inflight
    lg3: disconnected
    lg4: bug
    lg5: Breaks DetachedImpliesRunnerStopped or RollbackRestoresConfirmedState or RunnerAndUiPauseAgreeAfterReconnect
    lg6: Path to the DetachedImpliesRunnerStopped or RollbackRestoresConfirmedState or RunnerAndUiPauseAgreeAfterReconnect bug
  }
  class lg0 tan
  class lg1 teal
  class lg2 purple
  class lg3 orange
  class lg4 pink
  class lg5 breaks
  class lg6 bugPath
  s0: Synced (UI matches Runner)
  s1: Detached
  s2: Disconnected
  s3: Toggle RPC in flight (connected)
  s4: Toggle RPC in flight (not connected)
  s5: Replaying
  s6: Two rapid toggles in flight
  s7: Poisoned cache (awaiting replay)
  s8: Detached during replay
  s9: Bug: Rollback restored unconfirmed click
  s10: Bug: Runner polling after Detach
  s11: Bug: UI and Runner disagree after reconnect
  [*] --> s0
  s0 --> s2: pipe drops (runner stops)
  s0 --> s3: click 1: ProcRun to ProcPause
  s1 --> s0: open Live Monitor
  s2 --> s5: reconnect opens pipe
  s3 --> s0: monitor.set succeeds
  s3 --> s6: click 2: ProcPause to ConnRun
  s3 --> s7: monitor.set fails (rollback to local prev)
  s5 --> s4: click 1: ProcRun to ProcPause
  s5 --> s8: leave Live Monitor
  s6 --> s3: click 1 fails (superseded)
  s4 --> s3: replay cached monitor.set
  s8 --> s10: replay cached monitor.set
  s3 --> s9: monitor.set fails (rollback to local prev)
  s7 --> s11: replay cached monitor.set
  s9 --> s1: leave Live Monitor
  s9 --> s7: pipe drops (runner stops)
  s3 --> s11: monitor.set fails (rollback to local prev)
  s10 --> s1: pipe drops (runner stops)
  s11 --> s1: leave Live Monitor
  s11 --> s7: pipe drops (runner stops)
  classDef breaks fill:#ffecee,stroke:#e72e3b,stroke-width:2.5px,color:#cd2834
  class s0 teal
  class s0 bugPath
  class s1 tan
  class s2 orange
  class s2 bugPath
  class s3 purple
  class s3 bugPath
  class s4 purple
  class s4 bugPath
  class s5 orange
  class s5 bugPath
  class s6 purple
  class s6 bugPath
  class s8 tan
  class s8 bugPath
  class s9 pink
  class s9 breaks
  class s9 bugPath
  class s10 pink
  class s10 breaks
  class s10 bugPath
  class s11 pink
  class s11 breaks
  class s11 bugPath
```

### Current design

- `RunnerClient` stores a subscription only after the Runner confirms it.
- `SysinternalsMonitorStore` keeps the last confirmed section and pause state, and a failed change returns to them.
- After a reconnect, a store without a visible page sends a stop.

These rules hold: `RunnerAndUiPauseAgreeAfterReconnect`, `SyncedImpliesRunnerMatchesUi`, `RollbackRestoresConfirmedState`, and `DetachedImpliesRunnerStopped`.

```mermaid
---
title: "Live Monitor subscription, current design"
---
stateDiagram-v2
  state "Legend" as legend {
    lg0: detached
    lg1: synced
    lg2: syncing
    lg3: recovery
    lg4: reconciling
  }
  class lg0 tan
  class lg1 teal
  class lg2 purple
  class lg3 orange
  class lg4 blue
  s0: Synced (UI matches Runner)
  s1: Awaiting reconnect
  s2: Detached (Runner stopped)
  s3: Syncing toggle RPC
  s4: Reconciling via ReconnectCompleted
  s5: Detached during reconcile (stop pending)
  [*] --> s0
  s0 --> s1: pipe drops (runner stops)
  s0 --> s2: leave Live Monitor (clear cache)
  s0 --> s3: toggle pause/section (no pre-cache)
  s1 --> s2: leave Live Monitor (clear cache)
  s1 --> s4: reconnect opens pipe
  s1 --> s3: toggle pause/section (no pre-cache)
  s2 --> s0: open Live Monitor [connected]
  s3 --> s0: monitor.set fails (rollback to lastConfirmed) or monitor.set ACK (update lastConfirmed)
  s2 --> s1: open Live Monitor [disconnected]
  s4 --> s1: pipe drops (runner stops)
  s4 --> s5: leave during reconcile (arm post-detach stop)
  s4 --> s0: reconcile authoritative state ACK
  s3 --> s1: monitor.set fails (rollback to lastConfirmed)
  s5 --> s2: pipe drops (runner stops) or ReconnectCompleted sends post-detach stop
  class s0 teal
  class s1 orange
  class s2 tan
  class s3 purple
  class s4 blue
  class s5 blue
```

The model leaves out the one-time refresh while paused, warnings from a single failed tool, and more than one attached page.

## Model 3: pipe accept loop

The code is `accept_loop` in `pipe.rs`. A named pipe exists only while at least one server handle is open.

### Without the guard

When a client disconnected before the Runner accepted it, the loop closed the failed handle and then created a new one. Without other clients, the pipe name did not exist in between.

Rule `PipeAlwaysExistsWhileRunning` breaks after 3 steps:

1. The loop takes the waiting pipe handle.
2. A client connects and leaves before the loop accepts it.
3. The loop closes the failed handle before it creates the next one.

Rule `NoClientFileNotFoundWhileRunning` breaks one step later, when another client tries to connect and gets `ERROR_FILE_NOT_FOUND`.

```mermaid
---
title: "Pipe accept loop without the guard"
---
stateDiagram-v2
  state "Legend" as legend {
    lg0: ready
    lg1: listening
    lg2: accepting
    lg3: stopped
    lg4: bug
    lg5: Breaks NoClientFileNotFoundWhileRunning or PipeAlwaysExistsWhileRunning
    lg6: Path to the NoClientFileNotFoundWhileRunning or PipeAlwaysExistsWhileRunning bug
  }
  class lg0 blue
  class lg1 teal
  class lg2 purple
  class lg3 tan
  class lg4 pink
  class lg5 breaks
  class lg6 bugPath
  s0: Ready (pending handle queued)
  s1: Stopped
  s2: Listening on pipe instance
  s3: Accept failed (handle still open)
  s4: Client accepted (spawning I/O)
  s5: Bug: Zero pipe instances while running
  s6: No pending handle (client holds pipe)
  s7: Bug: Pipe vanished and client got NOT FOUND
  s8: Bug: Client already saw NOT FOUND
  [*] --> s0
  s0 --> s2: take pending pipe handle
  s2 --> s1: shut down server
  s2 --> s3: client aborts before accept
  s2 --> s4: client connects
  s3 --> s5: drop failed handle before creating next
  s4 --> s6: next handle fails, still spawn I/O
  s4 --> s0: create next handle and spawn I/O
  s5 --> s2: create replacement pipe
  s5 --> s7: client probe hits ERROR_FILE_NOT_FOUND
  s6 --> s5: active client disconnects
  s6 --> s2: create replacement pipe
  s7 --> s8: create replacement pipe
  s3 --> s6: drop failed handle before creating next
  s8 --> s7: drop failed handle before creating next or active client disconnects
  classDef breaks fill:#ffecee,stroke:#e72e3b,stroke-width:2.5px,color:#cd2834
  class s0 blue
  class s0 bugPath
  class s1 tan
  class s2 teal
  class s2 bugPath
  class s3 purple
  class s3 bugPath
  class s4 purple
  class s5 pink
  class s5 breaks
  class s5 bugPath
  class s6 blue
  class s7 pink
  class s7 breaks
  class s7 bugPath
  class s8 pink
  class s8 breaks
```

### Current design

- `Recovering` creates the replacement before it closes the failed handle. If that fails, it disconnects the failed handle and uses it again.
- `HandingOff` creates the next handle before it gives the connected one to the client threads.

These rules hold: `PipeAlwaysExistsWhileRunning`, `AcceptLoopAlwaysHoldsHandle`, `NoClientFileNotFoundWhileRunning`, and `ShuttingDownReleasesAcceptHandles`. An integration test in `runner_integration.rs` covers the same case with a real pipe.

```mermaid
---
title: "Pipe accept loop, current design"
---
stateDiagram-v2
  state "Legend" as legend {
    lg0: listening
    lg1: recovering
    lg2: accepting
    lg3: handoff
    lg4: stopped
  }
  class lg0 teal
  class lg1 orange
  class lg2 blue
  class lg3 purple
  class lg4 tan
  s0: Listening (1 handle open)
  s1: ShuttingDown (accept handles released)
  s2: HandingOff (connected handle held)
  s3: Recovering (failed handle still open)
  s4: HandingOff (next handle open, 2 handles)
  s5: Recovering (replacement open, 2 handles)
  [*] --> s0
  s0 --> s1: shut down server
  s0 --> s2: client connects
  s0 --> s3: client aborts before accept
  s2 --> s1: shut down server
  s2 --> s4: create next handle first
  s3 --> s0: create failed, DisconnectNamedPipe reuse
  s3 --> s1: shut down server
  s3 --> s5: create replacement handle first
  s4 --> s1: shut down server
  s4 --> s0: spawn client I/O and resume listening
  s5 --> s0: drop failed handle and resume listening
  s5 --> s1: shut down server
  class s0 teal
  class s1 tan
  class s2 blue
  class s3 orange
  class s4 purple
  class s5 purple
```

The model allows two clients at a time. In `HandingOff` it assumes that creating the next handle succeeds. It leaves out overlapped I/O, access control, and the client threads.

## Model 4: Process Inspector session

The code is `ProcessInspectorService.cs` in the client, and `core.rs` and `inspect.rs` in the Runner. A user can close the panel, select another process, or leave the page while an inspection runs. Its reply then arrives late.

### Without session checks

Rule `UnloadAlwaysQuiesces` breaks after 3 steps:

1. The user inspects a process.
2. The user leaves Live Monitor.
3. The late reply opens the inspector again.

Rule `NoStaleReplyApplied` breaks after 3 steps:

1. The user inspects a process.
2. The user selects another process.
3. The late reply shows data of the first process under the second one.

```mermaid
---
title: "Process Inspector session without session checks"
---
stateDiagram-v2
  state "Legend" as legend {
    lg0: closed
    lg1: loading
    lg2: ready
    lg3: terminal
    lg4: bug
    lg5: Breaks NoStaleReplyApplied or UnloadAlwaysQuiesces
    lg6: Path to the NoStaleReplyApplied or UnloadAlwaysQuiesces bug
  }
  class lg0 tan
  class lg1 purple
  class lg2 teal
  class lg3 orange
  class lg4 pink
  class lg5 breaks
  class lg6 bugPath
  s0: Closed
  s1: Loading
  s2: Unloaded
  s3: Non-Ready or Exited
  s4: Ready
  s5: Closed (stale reply in flight)
  s6: Loading (stale reply in flight)
  s7: Unloaded (stale reply in flight)
  s8: Bug: Stale reply corrupted inspector state
  s9: Bug: Stale reply resurrected unloaded inspector
  [*] --> s0
  s0 --> s1: inspect process
  s0 --> s2: unload Live Monitor
  s1 --> s3: pipe disconnects or access denied, exited, missing tool, or error
  s1 --> s4: overview and signature succeed
  s1 --> s5: close drawer
  s1 --> s6: retarget process
  s1 --> s7: unload Live Monitor
  s4 --> s0: close drawer
  s4 --> s1: retarget process
  s4 --> s3: live row disappears or kill succeeds
  s5 --> s8: stale reply arrives (no sessionId check)
  s6 --> s8: stale reply arrives (no sessionId check)
  s6 --> s3: access denied, exited, missing tool, or error
  s6 --> s4: overview and signature succeed
  s7 --> s9: stale reply arrives (no sessionId check)
  s4 --> s5: close drawer
  s4 --> s6: retarget process
  s3 --> s8: stale reply arrives (no sessionId check)
  s4 --> s8: stale reply arrives (no sessionId check)
  s8 --> s9: stale reply arrives (no sessionId check)
  classDef breaks fill:#ffecee,stroke:#e72e3b,stroke-width:2.5px,color:#cd2834
  class s0 tan
  class s0 bugPath
  class s1 purple
  class s1 bugPath
  class s2 tan
  class s3 orange
  class s4 teal
  class s5 tan
  class s6 purple
  class s6 bugPath
  class s7 tan
  class s7 bugPath
  class s8 pink
  class s8 breaks
  class s8 bugPath
  class s9 pink
  class s9 breaks
  class s9 bugPath
```

### Current design

- Every inspection request carries a session ID that only increases. The client ignores every reply that belongs to an earlier session.
- Overview (`["overview"]`) transitions the session to `Ready`, and the signature check (`tabSig`) runs afterwards as a separate facet with its own per-tab load ID (`LoadId`), alongside lazy loads for DLLs and handles.
- Cancelling a tab load drops its `LoadId` on the Runner and restores earlier captured data if present, or settles to `Cancelled`.
- `KillTargetAsync` sends one `monitor.kill` with the creation time of the process. The Runner compares it on an open handle and ends the process through the same check, so a process that got the ID later is never ended.
- When the answer leaves the result open (`tree_incomplete` or `timeout`), the client reads the process once more with a 5 second limit. Tab loads and cancellations remain allowed while an End is in flight. End failures and a lost connection keep the session `Ready` with an error code, unless the process is gone.
- After `Exited`, the client ignores every further reply of that session.
- The Runner ends the tools of a cancelled session, and both client and Runner refuse to end a protected process.

These rules hold: `NoStaleReplyApplied`, `ClosedHasNoActiveTabLoads`, `KillOnlyWhenReadyAndUnprotected`, `OnlyTheOpenedProcessIsEnded`, `ExitedIsAbsorbingUntilReset`, `LoadIdMatchesTabState`, `QueuedLoadOnlyWhileOverviewLoading`, `InFlightLoadOnlyWhileReady`, and `UnloadAlwaysQuiesces`.

```mermaid
---
title: "Process Inspector session, current design"
---
stateDiagram-v2
  state "Legend" as legend {
    lg0: closed
    lg1: loading
    lg2: ready
    lg3: killing
    lg4: terminal
    lg5: stale
  }
  class lg0 tan
  class lg1 purple
  class lg2 teal
  class lg3 orange
  class lg4 blue
  class lg5 yellow
  s0: Closed
  s1: Loading (Overview only)
  s2: Unloaded (Quiesced)
  s3: Non-Ready (AccessDenied, MissingTool, or Error)
  s4: Ready (Signature check in flight)
  s5: Closed (stale reply in flight)
  s6: Loading or Active (stale reply in flight)
  s7: Exited (Absorbing, kill disabled)
  s8: Unloaded (stale reply in flight)
  s9: Ready (End in flight)
  s10: Ready (Signature and lazy tabs)
  s11: Exited (stale reply in flight)
  s12: Ready (Checking the target after End)
  [*] --> s0
  s0 --> s1: inspect process
  s0 --> s2: unload page (cancel and quiesce)
  s1 --> s3: access denied, missing tool, or error or pipe disconnects
  s1 --> s4: overview ok (Ready, start signature load)
  s1 --> s5: close drawer (cancel jobs)
  s1 --> s6: retarget process (bump sessionId)
  s1 --> s7: process exited
  s1 --> s8: unload page (cancel and quiesce)
  s1 --> s10: overview ok (Ready, start signature load)
  s3 --> s0: close drawer (cancel jobs)
  s4 --> s5: close drawer (cancel jobs)
  s4 --> s7: target exited (live row or facet reply)
  s4 --> s8: unload page (cancel and quiesce)
  s4 --> s10: pipe disconnects or tab reply failed (session stays Ready) or tab reply ok
  s4 --> s11: target exited (live row or facet reply)
  s4 --> s9: send monitor.kill with the creation time
  s5 --> s0: stale or post-Exited reply ignored or pipe disconnects
  s6 --> s1: stale or post-Exited reply ignored
  s7 --> s0: close drawer (cancel jobs)
  s8 --> s2: stale or post-Exited reply ignored or pipe disconnects
  s9 --> s4: End failed (stay Ready)
  s9 --> s10: pipe disconnects or End failed (stay Ready)
  s9 --> s11: target exited (live row or facet reply) or process ended or target already gone
  s9 --> s12: tree incomplete or timeout
  s10 --> s0: close drawer (cancel jobs)
  s10 --> s7: target exited (live row or facet reply)
  s10 --> s9: send monitor.kill with the creation time
  s11 --> s7: stale or post-Exited reply ignored or pipe disconnects
  s10 --> s11: target exited (live row or facet reply)
  s12 --> s4: target still runs or no answer (stay Ready)
  s12 --> s10: pipe disconnects or target still runs or no answer (stay Ready)
  s12 --> s11: target already gone or target exited (live row or facet reply)
  s9 --> s7: process ended or target already gone
  s12 --> s7: target already gone
  class s0 tan
  class s1 purple
  class s2 tan
  class s3 blue
  class s4 teal
  class s5 tan
  class s6 yellow
  class s7 blue
  class s8 tan
  class s9 orange
  class s10 teal
  class s11 blue
  class s12 orange
```

The model tracks per-tab load states (`Idle`, `Loading`, `Loaded`, `Cancelled`, `Error`), queued versus in-flight `LoadId` ownership, and the two-step End confirmation, and reduces a process to user or protected. It leaves out tool timeouts, parsing, and the confirmation dialog.

## Model 5: snapshot and event order

The code is `App.xaml.cs`, `RunnerClient.cs`, and the services that subscribe to it. After `hello`, the client receives a snapshot of the Runner state in the reply and newer changes as events.

### Without the guards

Two faults existed. At startup, the client connected before its services subscribed to events. After a reconnect, the client applied the snapshot later than the events that followed it.

In the diagram, `TCS` is the `TaskCompletionSource` that passes the `hello` reply to the waiting code on another thread.

Rule `NoFirstConnectEventDropped` breaks after 4 steps:

1. The Runner writes the `hello` reply.
2. The client reads it and continues on another thread.
3. The Runner sends `acquire.exit`.
4. The client raises the event, and no service has subscribed.

Rule `NoStaleHelloOverwrite` breaks after 5 steps:

1. The Runner writes the `hello` reply.
2. The client reads it and postpones the snapshot.
3. The Runner sends `acquire.exit`.
4. The client applies the event.
5. The client applies the older snapshot over it.

Rule `UiMatchesRunnerAtQuiescence` breaks after 6 steps. It continues the first path: the services subscribe, all messages are processed, and the window still shows an installation that has ended.

```mermaid
---
title: "Snapshot and event order without the guards"
---
stateDiagram-v2
  state "Legend" as legend {
    lg0: connect
    lg1: streaming
    lg2: quiescent
    lg3: bug
    lg4: Breaks NoFirstConnectEventDropped or NoStaleHelloOverwrite or UiMatchesRunnerAtQuiescence
    lg5: Path to the NoFirstConnectEventDropped or NoStaleHelloOverwrite or UiMatchesRunnerAtQuiescence bug
  }
  class lg0 blue
  class lg1 purple
  class lg2 teal
  class lg3 pink
  class lg4 breaks
  class lg5 bugPath
  s0: FirstConnect (services not subscribed)
  s1: Reconnect (services subscribed)
  s2: Hello on wire (first connect)
  s3: Hello on wire (reconnect)
  s4: Streaming first connect (unsubscribed)
  s5: Streaming reconnect (hello hop pending)
  s6: Streaming (hello applied)
  s7: Quiescent (UI matches Runner)
  s8: Wire event applied before pending hello hop
  s9: Bug: First-connect wire event dropped (no subscriber)
  s10: Bug: Delayed hello overwrote newer wire event
  s11: Bug: Quiescent UI missed dropped first-connect event
  s12: Bug: Quiescent UI overwritten by stale hello
  [*] --> s0
  [*] --> s1
  s0 --> s2: runner serializes hello snapshot
  s1 --> s3: runner serializes hello snapshot
  s2 --> s4: reader resolves hello TCS (async hop)
  s3 --> s5: reader resolves hello TCS (async hop)
  s4 --> s6: services subscribe and apply hello
  s4 --> s4: runner sends acquire.exit
  s5 --> s6: delayed TCS hop applies stale hello
  s5 --> s5: runner sends acquire.exit
  s6 --> s7: wire and queues drain
  s4 --> s9: reader dispatches event to 0 subscribers
  s5 --> s8: reader dispatches wire event directly
  s8 --> s10: delayed TCS hop applies stale hello
  s9 --> s9: services subscribe and apply hello
  s9 --> s11: wire and queues drain
  s10 --> s12: wire and queues drain
  classDef breaks fill:#ffecee,stroke:#e72e3b,stroke-width:2.5px,color:#cd2834
  class s0 blue
  class s0 bugPath
  class s1 blue
  class s1 bugPath
  class s2 blue
  class s2 bugPath
  class s3 blue
  class s3 bugPath
  class s4 purple
  class s4 bugPath
  class s5 purple
  class s5 bugPath
  class s6 purple
  class s7 teal
  class s8 purple
  class s8 bugPath
  class s9 pink
  class s9 breaks
  class s9 bugPath
  class s10 pink
  class s10 breaks
  class s10 bugPath
  class s11 pink
  class s11 breaks
  class s11 bugPath
  class s12 pink
  class s12 breaks
```

### Current design

- `App.xaml.cs` creates all services before it connects.
- `TryProcessInboundLine` queues the snapshot before the client reads the next line, on the same queue as the events.
- `DispatchForEpoch` discards queued work that belongs to an earlier connection.
- `ToolLauncherService` tracks `AcquireFlowState` (`Idle`, `Running`, `Cancelling`, `Ended`) and `_acquireEpoch`: a reconnect during an install keeps it active when `hello.AcquireActive` is true and ends it with `AcquireOutcome.Unknown` when a later connection's `hello` sees it gone, late `acquire.start` replies from superseded epochs are ignored, and a cancel reply of "nothing to cancel" waits briefly for a late `acquire.exit` before falling back to `Unknown`.

These rules hold: `NoFirstConnectEventDropped`, `HelloStrictlyBeforePostHelloEvents`, `ReconnectCompletedOnlyAfterHello`, `AcquireEpochNeverExceedsActive`, `CancelNeverLeavesRunning`, and `UiMatchesRunnerAtQuiescence`.

```mermaid
---
title: "Snapshot and event order, current design"
---
stateDiagram-v2
  state "Legend" as legend {
    lg0: connect
    lg1: hello
    lg2: streaming
    lg3: quiescent
  }
  class lg0 blue
  class lg1 purple
  class lg2 orange
  class lg3 teal
  s0: First connect (subscribers wired, epoch 1)
  s1: Hello reply on wire
  s2: Hello queued on FIFO before post-hello events
  s3: Reconnecting (epoch 2, no stale items)
  s4: Reconnecting (stale epoch items still queued)
  s5: Streaming (caught up)
  s6: Streaming (install active)
  s7: Hello applied, draining wire events
  s8: Quiescent (UI matches Runner)
  s9: Streaming (cancelling install)
  s10: Streaming (awaiting late acquire.exit)
  [*] --> s0
  s0 --> s1: runner serializes hello snapshot
  s1 --> s2: TryProcessInboundLine enqueues hello on FIFO first
  s1 --> s3: pipe drops (bump ConnectionEpoch 1 to 2)
  s2 --> s4: pipe drops (bump ConnectionEpoch 1 to 2)
  s2 --> s5: DispatchForEpoch applies hello snapshot first
  s3 --> s1: runner serializes hello snapshot
  s2 --> s6: DispatchForEpoch applies hello snapshot first
  s2 --> s7: DispatchForEpoch applies hello snapshot first
  s4 --> s1: runner serializes hello snapshot
  s4 --> s3: DispatchForEpoch drops stale epoch item
  s5 --> s6: start acquire
  s5 --> s7: runner sends settings.changed
  s5 --> s3: pipe drops (bump ConnectionEpoch 1 to 2)
  s5 --> s8: ReconnectCompleted fires and queues drain
  s6 --> s9: cancel acquire
  s6 --> s3: pipe drops (bump ConnectionEpoch 1 to 2)
  s6 --> s8: ReconnectCompleted fires and queues drain
  s7 --> s6: start acquire
  s7 --> s3: pipe drops (bump ConnectionEpoch 1 to 2)
  s6 --> s5: DispatchForEpoch applies wire event or acquire.start failed or ignored on newer epoch
  s9 --> s6: acquire.cancel failed (revert if active)
  s9 --> s3: pipe drops (bump ConnectionEpoch 1 to 2)
  s7 --> s4: pipe drops (bump ConnectionEpoch 1 to 2)
  s7 --> s5: DispatchForEpoch applies wire event
  s6 --> s7: DispatchForEpoch applies wire event or acquire.start failed or ignored on newer epoch
  s6 --> s4: pipe drops (bump ConnectionEpoch 1 to 2)
  s9 --> s10: nothing to cancel (wait grace)
  s9 --> s4: pipe drops (bump ConnectionEpoch 1 to 2)
  s9 --> s5: DispatchForEpoch applies wire event
  s10 --> s7: cancel grace expires
  s10 --> s3: pipe drops (bump ConnectionEpoch 1 to 2)
  s9 --> s7: DispatchForEpoch applies wire event
  s10 --> s4: pipe drops (bump ConnectionEpoch 1 to 2)
  s5 --> s10: nothing to cancel (wait grace)
  s2 --> s9: DispatchForEpoch applies hello snapshot first
  s7 --> s10: nothing to cancel (wait grace)
  s10 --> s5: cancel grace expires
  s2 --> s10: DispatchForEpoch applies hello snapshot first
  class s0 blue
  class s1 purple
  class s2 purple
  class s3 blue
  class s4 blue
  class s5 orange
  class s6 orange
  class s7 orange
  class s8 teal
  class s9 orange
  class s10 orange
```

The model tracks `AcquireFlowState` (`Idle`, `Running`, `Cancelling`, `Ended`), `_acquireEpoch`, and one settings value. It allows one connection loss and at most six queued messages.

## Check the models

You need Java 11 or later and [tla2tools.jar 1.7.4](https://github.com/tlaplus/tlaplus/releases/download/v1.7.4/tla2tools.jar). Set `$tlc` to the path of the file and run this from the repository root:

```powershell
$tlc = 'C:\tools\tla2tools.jar'
foreach ($spec in Get-ChildItem docs\statecharts -Recurse -Filter *.tla) {
	Push-Location $spec.DirectoryName
	$output = java -jar $tlc -workers 1 -metadir "$env:TEMP\syshub-tlc" -config "$($spec.BaseName).cfg" $spec.Name
	"$($spec.BaseName): exit code $LASTEXITCODE"
	$output | Select-String 'No error has been found|is violated|distinct states found'
	Pop-Location
}
Remove-Item "$env:TEMP\syshub-tlc" -Recurse
```

A `Fixed` specification ends with exit code 0 and "No error has been found". A `Buggy` specification ends with exit code 12 at the first broken rule.

To get the number of distinct states of a `Buggy` specification, add `-continue`. TLC then explores all states and prints one line for each state that breaks a rule. It names only the first broken rule of a state, so `UnloadAlwaysQuiesces` (model 4) and `UiMatchesRunnerAtQuiescence` (model 5) never appear. To check one of them, copy the `.cfg` file and keep only that `INVARIANT` line. With `-continue`, TLC ends with exit code 0 and "No error has been found" even when rules break.
