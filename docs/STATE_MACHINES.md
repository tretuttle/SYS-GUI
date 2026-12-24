# SysHub State Machines and Formal TLC Verification

This document catalogs every state machine in SysHub across the native Rust Runner (`native/syshub-runner/src/`) and the WinUI 3 thin client (`App.xaml.cs`, `Services/`, and `Views/`), aligned to the Wave 6c codebase (tracking the evolution from `7d151d0` implicit boolean encodings through `6d9a1a6` and Wave 6c hardening), and presents exhaustive TLA+ / TLC formal model checking results for the five highest-risk concurrency and protocol state machines.

All ten TLA+ specifications (five pre-fix/pre-guard models and five fixed/guarded models matching Wave 6c) are checked into [`docs/statecharts/`](statecharts/) and were reproduced directly from those in-repo files with TLC (`tla2tools.jar` 1.7.4 via `statechart.ts`, `-workers 1 -fp 0 -lncheck final`).

---

## 1. Formal Verification Summary (Wave 6c)

| Model | Variant & In-Repo Spec | TLC Distinct States | TLC Steps | Chart States / Arrows | Counterexample Length(s) | Exit | Verdict |
|---|---|---:|---:|---:|---|---:|---|
| **Model 1:** `RunnerClient` Lifecycle | Pre-fix `7d151d0` ([`RunnerClientBuggy.tla`](statecharts/model1-runner-client/RunnerClientBuggy.tla)) | 103 | 323 | 11 / 18 | `NoReconnectAfterFatalRejection`: **3 steps**<br>`NoConcurrentReconnectDuringInitialConnect`: **3 steps** | 1 | **FAIL (2 bugs found)** |
| **Model 1:** `RunnerClient` Lifecycle | Fixed Wave 6c ([`RunnerClientFixed.tla`](statecharts/model1-runner-client/RunnerClientFixed.tla)) | 37 | 94 | 10 / 20 | None (0 violations, 0 deadlocks) | 0 | **PASS** |
| **Model 2:** `LiveMonitor` Pause & Reconnect Sync | Pre-fix ([`LiveMonitorSyncBuggy.tla`](statecharts/model2-live-monitor-sync/LiveMonitorSyncBuggy.tla)) | 150 | 265 | 12 / 20 | `DetachedImpliesRunnerStopped` (`M2`): **4 steps**<br>`RollbackRestoresConfirmedState` (`M3`): **4 steps**<br>`RunnerAndUiPauseAgreeAfterReconnect`: **5 steps** | 1 | **FAIL (3 bugs found)** |
| **Model 2:** `LiveMonitor` Pause & Reconnect Sync | Fixed Wave 6c ([`LiveMonitorSyncFixed.tla`](statecharts/model2-live-monitor-sync/LiveMonitorSyncFixed.tla)) | 66 | 148 | 6 / 14 | None (0 violations, 0 deadlocks) | 0 | **PASS** |
| **Model 3:** `PipeServer` Accept Loop | Pre-fix `7d151d0` ([`PipeServerBuggy.tla`](statecharts/model3-pipe-server/PipeServerBuggy.tla)) | 34 | 89 | 9 / 14 | `PipeAlwaysExistsWhileRunning`: **3 steps**<br>`NoClientFileNotFoundWhileRunning`: **4 steps** | 1 | **FAIL (2 bugs found)** |
| **Model 3:** `PipeServer` Accept Loop | Fixed Wave 6c ([`PipeServerFixed.tla`](statecharts/model3-pipe-server/PipeServerFixed.tla)) | 16 | 42 | 6 / 12 | None (0 violations, 0 deadlocks) | 0 | **PASS** |
| **Model 4:** `ProcessInspectorSession` | Pre-guard ([`ProcessInspectorBuggy.tla`](statecharts/model4-process-inspector/ProcessInspectorBuggy.tla)) | 296 | 1,637 | 10 / 20 | `UnloadAlwaysQuiesces`: **3 steps**<br>`NoStaleReplyApplied`: **3 steps** | 1 | **FAIL (2 bugs found)** |
| **Model 4:** `ProcessInspectorSession` | Fixed Wave 6c ([`ProcessInspectorFixed.tla`](statecharts/model4-process-inspector/ProcessInspectorFixed.tla)) | 141 | 898 | 11 / 20 | None (0 violations, 0 deadlocks) | 0 | **PASS** |
| **Model 5:** `RehydrateWireOrdering` | Pre-fix ([`RehydrateWireOrderingBuggy.tla`](statecharts/model5-rehydrate-wire-ordering/RehydrateWireOrderingBuggy.tla)) | 78 | 128 | 13 / 15 | `NoFirstConnectEventDropped`: **4 steps**<br>`NoStaleHelloOverwrite`: **5 steps**<br>`UiMatchesRunnerAtQuiescence`: **6 steps** | 1 | **FAIL (3 bugs found)** |
| **Model 5:** `RehydrateWireOrdering` | Fixed Wave 6c ([`RehydrateWireOrderingFixed.tla`](statecharts/model5-rehydrate-wire-ordering/RehydrateWireOrderingFixed.tla)) | 320 | 584 | 8 / 15 | None (0 violations, 0 deadlocks) | 0 | **PASS** |

---

## 2. Complete State Machine Inventory (`7d151d0` Implicit -> Wave 6c Explicit)

Every inspected module in `native/syshub-runner/src/{core,pipe,monitor,inspect,supervise,settings,tray,acquire}.rs`, `App.xaml.cs`, `Services/{RunnerClient,SystemTelemetryService,ProcessInspectorService,ToolLauncherService,SettingsService}.cs`, and `Views/{LiveMonitorPage,AllToolsPage,ToolDetailPage}.xaml.cs` is mapped below from its pre-fix implicit encoding to its implemented Wave 6c or canonical explicit state identifier enum.

### 2.1 Native Rust Runner (`native/syshub-runner/src/`)

| # | Component & File (Wave 6c) | Historical Implicit Encoding (`7d151d0`) | Canonical / Implemented State Enum (Wave 6c) | Key Invariants |
|---|---|---|---|---|
| **R1** | **Runner Actor Shutdown Lifecycle**<br>`src/core.rs:78-131` | `quitting: bool`, `quit_deadline: Option<Instant>`, `has_live_ui_process()` | **Implemented:** `RunnerShutdownState { Running, QuitAfterAcquire, Quitting { deadline: Instant } }` with production methods `on_ui_closed`, `on_ui_reopened`, `on_acquire_finished` | `QuitAfterAcquire` defers UI-close quit during active WinGet (cleared if UI reopens); once `Quitting`, non-`app.quit` RPCs return `"quitting"`; teardown runs once in strict order. |
| **R2** | **UI Process Supervision**<br>`src/core.rs:68-76` | `UiState` + separate `ui_hwnd: isize` + `pending_open_target: Option<String>` | **Implemented:** `UiLifecycleState { Absent, Starting { pid, since }, Connected { pid, client_id }, Reconnecting { pid, since }, Closing { pid, reopen, since } }` | `role = "ui"` accepted strictly when `client_pid == expected_ui_pid()`; reconnecting `hello` promotes `Reconnecting -> Connected`; stale UI disconnect never cancels a live UI's monitor or runs. |
| **R3** | **Inline CLI Run Entry**<br>`src/core.rs:90-104, 1770-1790` | `active_runs` presence + `cancel_requested: bool` + `CancelSignal` | **Implemented:** `RunLifecycleState { Running, Cancelling, Completed }` inside `ActiveRun` | `run_id` stays reserved until `run.exit` is queued strictly after all `run.output` frames; if `Cancelling` purged buffered output, `run.exit` reports `cancelled = true`. |
| **R4** | **WinGet Acquire Slot & Per-Session Inspect Jobs**<br>`src/core.rs:106-110, 1796-1968` | `active_acquire: Option<CancelSignal>`; per-facet `active_inspect_sessions: HashMap<u64, Vec<ActiveInspectJob>>` | `AcquireSlotState { Idle, Running { cancel }, Cancelling { cancel } }` + per-facet `ActiveInspectJob { job_id, cancel }` | At most one active WinGet acquisition (`"busy"` otherwise); `monitor.inspect.cancel { sessionId }` cancels every active facet Job Object for `sessionId` immediately. |
| **R5** | **Pipe Accept Loop** *(TLC Model 3)*<br>`src/pipe.rs:418-545` | `shutdown_flag: AtomicBool`, `pending_pipe: Option<OwnedHandle>`, local `pipe`, `connected: bool` | **Implemented:** `PipeAcceptState { Listening, HandingOff, Recovering, ShuttingDown }` | **`PipeAlwaysExistsWhileRunning`**: `Recovering` creates a replacement handle before dropping the failed handle (falling back to `DisconnectNamedPipe` reuse on transient error); `HandingOff` creates the next listening handle before spawning client I/O. |
| **R6** | **Per-Client Pipe Channel & Auth**<br>`src/pipe.rs:76-95, 550-820` | `OutboundQueueState { closing_after_flush, closed, writer_finished, stream_bytes }` + `authenticated: AtomicBool` | `ClientChannelState { Open, ClosingAfterFlush, Aborted, WriterExited }` + `ClientAuthState { AwaitingHello { deadline }, Authenticated }` | Once `ClosingAfterFlush` or `Aborted`, sends return `false`; `cancel_and_drain_overlapped` returns `(completed, transferred)` so timeout-boundary bytes are never dropped; unauthenticated clients close at 5s. |
| **R7** | **Monitor Single-Flight Engine**<br>`src/monitor.rs:42-95` | `MonitorControl { mode, paused, refresh_seq, config_version, shutdown, active_cancel }` + `emitted_paused: bool` | **Implemented:** `MonitorPollState { Stopped, Active(MonitorMode), Paused(MonitorMode), PausedRefresh(MonitorMode), ShuttingDown }` | Single-flight (at most one active child capture); partial tick errors (`pslist -t` / `psinfo`) are not masked by `"ok"`; clean `PausedRefresh` re-emits `"paused"`, failed refresh preserves error status. |
| **R8** | **PsInfo Hardware Latch & Backoff**<br>`src/monitor.rs:540-620` | `psinfo_loaded_for_config: Option<u64>`, `psinfo_fail_count: u32`, `psinfo_next_retry: Option<Instant>` | `PsInfoCacheState { Unloaded, Loaded { config_version }, BackoffRetry { config_version, fail_count, next_retry } }` | Latches `Loaded` only when `psinfo` exits 0 with `>= 1` parsed field; config version bump resets to `Unloaded`; cancelled probe does not increment backoff. |
| **R9** | **Process Metrics Baseline Tracker**<br>`src/monitor.rs:150-380` | `tick_counter: u64`, `prev_pid4_elapsed: Option<f64>`, `cached_tree_order.is_empty()` | `MetricsBaselinePhase { ColdStart, WarmWithTree { tick }, WarmNeedsTree { tick } }` | CPU% emitted only when PID 4 elapsed delta is in `[0.15s, 30.0s]` and PID was not reused; `(pid, gen)` tree/WS metadata evicted immediately on exit or reuse. |
| **R10** | **Process Inspector Preflight, Ancestor Guard & Parsers**<br>`src/inspect.rs:21-75, 1062-1081`, `src/win32.rs:412-455` | Pre-Feature 2 absent | **Implemented:** `ProcessClass { Alive, Exited, AccessDenied, Invalid, Protected }`, `InspectFacet { Overview, Signature, Dlls, Handles }`, `ParsedDlls`, `ParsedHandles` | Preflight `classify_process` runs before spawning CLIs so dead PIDs never report fake "0 handles"; `Protected` (`{4, runner_pid, ui_pid}` + cycle-safe depth-64 ancestor walk `is_ancestor_pid_of_any` on `End tree`) and `Invalid` (`0`) are rejected before `pskill`. |
| **R11** | **Settings Store Lock & Migration Guard**<br>`src/settings.rs:219-462` | Silent fallback to defaults on startup/migration I/O lock | `SettingsStoreLockState { Ready, StartupReadBlocked, LegacyMigrationBlocked }` (`startup_read_blocked`, `legacy_migration_blocked`) | Fail-safe `auto_accept_eula = false` on startup I/O lock (`ST4`); refuses writes while locked and retries legacy migration before creating `settings.json` (`ST5`), clearing lock flags only after atomic save succeeds. |
| **R12** | **Tray Host Window, Icon & Menu**<br>`src/tray.rs:64-85, 135-260, 450-568` | `hwnd_raw: isize`, `thread: Option<JoinHandle>`, `owns_icon: bool`, `open_menu_pinned` | `TrayHostState { Starting, Active { hwnd, thread }, ShuttingDown, Stopped }`, `TrayIconOwnership { Owned, SharedFallback }`, `TrayMenuState { Closed, Open { pinned_snapshot } }` | `DestroyIcon` called only on `Owned`; `WM_TASKBAR_CREATED` performs `NIM_DELETE` -> `NIM_ADD` + `NIM_SETVERSION`; menu clicks resolve against open-time `pinned_snapshot`. |
| **R13** | **WinGet Acquisition Planner & Runner**<br>`src/acquire.rs:58-65, 248-445` | `AcquireOutcome { exit_code, timed_out, cancelled, installed, message }` + `last_code` | `AcquirePhase { Planning, RunningAttempt { idx, label }, InteractiveFallback, Finished(AcquireOutcomeKind) }` | Terminal outcomes are mutually exclusive; never exits 0 when `winget.exe` is absent; `Auto` upgrade targets only the installed edition and never falls through from Store to Portable. |

### 2.2 WinUI 3 Thin Client (`App.xaml.cs`, `Services/`, and `Views/`)

| # | Component & File (Wave 6c) | Historical Implicit Encoding (`7d151d0`) | Canonical / Implemented State Enum (Wave 6c) | Key Invariants |
|---|---|---|---|---|
| **C1** | **Runner IPC Client Connection Lifecycle** *(TLC Model 1)*<br>`Services/RunnerClient.cs:19-27, 70-95, 200-351, 1024-1216` | `_pipe`, `_reconnecting: int`, `_reconnectNeeded: int`, `_intentionalClose: bool`, `_disposed: bool` | **Implemented:** `RunnerConnectionState { Disconnected, InitialConnecting, Connected, Reconnecting, Terminated }` + private `_handshakePipe` (C3) + `ConnectionEpoch` + stale-reader `C1` guard + one-shot `C4` termination + `C5` timeout isolation | **`NoConcurrentReconnectDuringInitialConnect`**; **`NoReconnectAfterFatalRejection`**; **`HandshakePipeNeverPublishedEarly`**; **`ConnectedNeverHasStaleReconnectNeeded`** (`C1`); **`PermanentLossOnlyWhenTerminated`** (`C4`, no second `IsProcessAlive` re-check). |
| **C2** | **LiveMonitor Subscription, Pause & Reconnect Sync** *(TLC Model 2)*<br>`Services/RunnerClient.cs:77, 91, 408-464, 1139` + `Services/SystemTelemetryService.cs:359-364, 507-595, 648-783, 837-843` | Pre-send `_lastMonitorPaused` cache; local `prev` rollback; early return on `_attachCount == 0` during reconcile | **Implemented:** `MonitorSubscriptionState { Detached, Active, Paused, PausedRefreshing, Idle, Disposed }` + `(_lastConfirmedSection, _lastConfirmedPaused)` (`M3`) + `_pendingDetachStop` / `LastReconnectReplayedMonitor` (`M2`) + `_pendingRefreshSection` (`M4` + partial-error preservation) | **`RunnerAndUiPauseAgreeAfterReconnect`**; **`RollbackRestoresConfirmedState`** (`M3` rolls back to `_lastConfirmed`, never an unconfirmed intermediate click); **`DetachedImpliesRunnerStopped`** (`M2` sends post-reconnect stop on `_attachCount == 0`); partial `PsInfo`/`pslist -t` errors never clobbered by frame receipt or clear paused-refresh token. |
| **C3** | **Client Inline CLI Run Proxy**<br>`Services/ToolLauncherService.cs:11-94, 255-282, 366-376` | `_inlineRuns` + `StartCompleted` + `Completion` + `CancelInitiated: int` | **Implemented:** `InlineRunState { Starting, Running, Cancelling, Completed, Cancelled, TimedOut, Failed, CancelUnconfirmed, OutcomeUnknown }` | Pre-cancelled `ct` never sends `run.start` (`I3`); `run.start` timeout settles `OutcomeUnknown` (`Cancelled = false`) and sends best-effort `run.cancel` (`I5`); disconnect sets `OutcomeUnknown`, cancel grace expiry sets `CancelUnconfirmed` (`I1`/`I2`). |
| **C4** | **Client WinGet Acquire Job Proxy** *(TLC Model 5)*<br>`App.xaml.cs:60-78` + `Services/ToolLauncherService.cs:143-157` + `Services/RunnerClient.cs:1259-1305, 1414-1443` | `_isAcquireActive: bool` missed first-connect `acquire.exit` (unsubscribed) and overwritten by delayed `SnapshotRehydrated` | `AcquireJobState { Idle, Starting, Running, Cancelling }` + pre-connect subscription + `InitialHelloReceived` / `SnapshotRehydrated` FIFO `DispatchForEpoch` | **`NoFirstConnectEventDropped`** (`App.xaml.cs` binds dispatcher and subscribes all 5 services before `ConnectAndHelloAsync`); **`UiMatchesRunnerAtQuiescence`**: `ProcessInboundLine` enqueues `hello` on FIFO queue strictly before any post-hello `acquire.exit`. |
| **C5** | **Settings Mutation, Rehydration & Pin Authority** *(TLC Model 5)*<br>`App.xaml.cs:60-78` + `Services/SettingsService.cs:29-43` + `Services/SysinternalsDiscoveryService.cs:44-50` | Missed first-connect `settings.changed` + delayed `SnapshotRehydrated` overwrite + `Discovery` ORing `dto.IsPinned` | `SettingsSyncState { Idle { applied_seq }, InFlight { base_seq }, Superseded { applied_seq } }` + FIFO `InitialHelloReceived` / `SnapshotRehydrated` via `DispatchForEpoch` | **`NoFirstConnectEventDropped`** + **`HelloStrictlyBeforePostHelloEvents`** (pure FIFO wire ordering + epoch drop, no fictitious wire revision field); `SettingsService` is sole pin authority (`D1`). |
| **C6** | **LiveMonitorPage Attachment & Control Sync**<br>`Views/LiveMonitorPage.xaml.cs` | `_attached: bool`, `_syncingControls: bool`, `_inkEventsHooked: bool` | `MonitorPageAttachState { Detached, Attached }` + `ControlSyncMode { UserDriven, ProgrammaticSync }` | `Attach()`/`Detach()` remain balanced across `Loaded`, `OnNavigatedFrom`, and `Unloaded`; Tree-off calls only `ClearParentBy()` without re-arming `Sort("PrivateKb")`. |
| **C7** | **Scratchpad Ink Save Coalescer**<br>`Views/LiveMonitorPage.xaml.cs` | `_inkSaving: bool`, `_inkSavePending: bool`, `_scratchpadRestored: bool` | `InkPersistenceState { Unrestored, Idle, Saving, SavingWithPendingDirty, Clearing }` | Leaving before restore never overwrites persisted ink; at most one `StrokeContainer.SaveAsync` runs concurrently; `ScratchpadInkTheme` drives cross-nav default-stroke recoloring. |
| **C8** | **AllToolsPage View, Filter & BackStack State**<br>`Views/AllToolsPage.xaml.cs` | Static `s_last*` fields + stringly-typed `_viewMode` / `_typeFilter` + XAML `SelectedIndex="0"` | Per-depth `s_stateByDepth[Frame.BackStackDepth]` + `ToolsViewMode { Cards, TableFlat, TableGrouped }`, `ToolsTypeFilter { All, Gui, Cli, Pinned }`, `PageInitPhase { Initializing, Interactive }` | `ViewModeSegmented`/`TypeSegmented` restored in `Loaded`; `DoubleTapped`/`Enter` restricted strictly to `TableViewRow` outside `ButtonBase`; Back navigation matches sidebar selection. |
| **C9** | **ToolDetailPage Binding & Inline Console Runner**<br>`Views/ToolDetailPage.xaml.cs` | `_toolId`, `_tool`, `_isRunning`, `_activeRunId`, `_cliCts`, `_flushTimer`, `_outputTruncated`, `_outputDirty` | `ToolBindingState { Unselected, Missing(string), Bound(ToolInfo) }` + `InlineConsoleState { Ready, Running { run_id, cts, timer, dirty, truncated }, Settled { truncated } }` + `s_argumentsByDepth` | `_flushTimer` exists iff `Running`; stale `run_id` chunks/completions ignored; Back preserves `ArgumentsTextBox.Text` per depth without auto-rerunning. |
| **C10** | **Live Monitor Inline Process Inspector** *(TLC Model 4)*<br>`Services/ProcessInspectorService.cs:1-872` + `Controls/ProcessInspectorPanel.xaml.cs` + `src/{core,inspect}.rs` | Pre-Feature 2 absent | **Implemented:** Shell `ProcessInspectorState { Closed, Loading, Ready, AccessDenied, Exited, MissingTool, Error }` + Per-tab (`Signature`, `Dlls`, `Handles`) `ProcessInspectorTabState { Idle, Loading, Ready, TruncatedReady, AccessDenied, Exited, MissingTool, Error }` + monotonic `CurrentSessionId` + `IsSessionAcceptingReplies` | **`NoStaleReplyApplied`**; **`ClosedHasNoActiveTabLoads`**; **`KillOnlyWhenReadyAndUnprotected`** (`{0, 4, runner_pid, ui_pid}` + ancestor PIDs on `End tree`); **`ExitedIsAbsorbingUntilReset`** (ignores late same-session non-exit replies once `Exited`); **`UnloadAlwaysQuiesces`**. |

---

## 3. Model 1 - `RunnerClient` Connection & Reconnect Lifecycle

**In-repo specs:**
- Pre-fix `7d151d0`: [`RunnerClientBuggy.tla`](statecharts/model1-runner-client/RunnerClientBuggy.tla), [`RunnerClientBuggy.cfg`](statecharts/model1-runner-client/RunnerClientBuggy.cfg), [`RunnerClientBuggy.view.mjs`](statecharts/model1-runner-client/RunnerClientBuggy.view.mjs)
- Fixed Wave 6c: [`RunnerClientFixed.tla`](statecharts/model1-runner-client/RunnerClientFixed.tla), [`RunnerClientFixed.cfg`](statecharts/model1-runner-client/RunnerClientFixed.cfg), [`RunnerClientFixed.view.mjs`](statecharts/model1-runner-client/RunnerClientFixed.view.mjs)

**Code alignment (Wave 6c):** `Services/RunnerClient.cs:19-27, 200-351, 690-715, 1024-1216`.

### 3.1 Pre-Fix `7d151d0` Model (`RunnerClientBuggy`)

In `7d151d0`, `ConnectOnceAndHelloAsync` assigned `_pipe = pipe` and launched `ReadLoopAsync` *before* sending `hello`. On transient failure or fatal rejection (`unauthorized_role` / `protocol_mismatch`), `catch` ran `AbortPipe(pipe)`, waking `ReadLoopAsync`. Without `InitialConnecting` or `Terminated` states, `ReadLoopAsync` passed `!_intentionalClose && !_disposed` and launched `TryReconnectAsync` both **concurrently with `ConnectAndHelloAsync`** and **after fatal rejection**.

- **TLC stats:** 103 distinct states, 323 steps (chart: 11 states, 18 arrows; 46 intra-state steps omitted; 216 steps hidden by `--view`).
- **Broken rule 1 (`NoReconnectAfterFatalRejection`):** The client must never start `TryReconnectAsync` after the Runner fatally rejects `hello`.
  - **Shortest counterexample (3 steps):**
    0. `Disconnected`
    1. `start initial connect`: `Initial handshake`
    2. `runner fatally rejects hello`: `Fatal rejection`
    3. `reader exits and starts reconnect`: `Bug: Reconnecting after fatal rejection`
- **Broken rule 2 (`NoConcurrentReconnectDuringInitialConnect`):** `TryReconnectAsync` must never run concurrently while initial `ConnectAndHelloAsync` is still in flight.
  - **Shortest counterexample (3 steps):**
    0. `Disconnected`
    1. `start initial connect`: `Initial handshake`
    2. `initial hello fails transiently`: `Initial retrying`
    3. `reader exits and starts reconnect`: `Bug: Reconnect racing initial connect`
- **Per-state rule breakdown:**
  - `Bug: Reconnect racing initial connect` (`s8`): breaks `NoConcurrentReconnectDuringInitialConnect` only.
  - `Bug: Reconnecting after fatal rejection` (`s6`): breaks `NoReconnectAfterFatalRejection` only.
  - `Bug: Racing reconnect and fatal rejection` (`s10`): breaks both invariants.
- **Steps hidden by `--view` (`RunnerClientBuggy.view.mjs`):** Universal `CloseAndDispose -> Disposed` arrows from states other than `Connected`, and secondary post-bug churn arrows leaving `s6`/`s8`/`s10` (keeping one clean exit arrow per bug state).

```mermaid
---
title: "RunnerClient Lifecycle (Pre-Fix 7d151d0 - Implicit Booleans)"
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

### 3.2 Fixed Wave 6c Model (`RunnerClientFixed`)

Matches `Services/RunnerClient.cs` (Wave 6c):
1. Explicit `RunnerConnectionState` (`Disconnected`, `InitialConnecting`, `Connected`, `Reconnecting`, `Terminated`) with private `_handshakePipe` published to `_pipe` ONLY upon entering `Connected` (`C3`, lines 200-204, 1136-1140).
2. Stale-reader epoch guard (`C1`, lines 201, 295, 1024-1058, 1070, 1138): `_reconnectNeeded = false` is cleared inside `_stateLock` on every new pipe and transition to `Connected`, and stale readers (`pipeId != _activePipeId`) never mutate `_reconnectNeeded`.
3. One-shot liveness-fail termination (`C4`, lines 1200-1216): when `TryReconnectAsync` observes `!IsProcessAlive(RunnerPid)`, it sets `runnerExited = true` and transitions atomically to `Terminated` + fires `ConnectionLostPermanently` once without a racy second `IsProcessAlive` re-check.
4. Post-write reply timeouts (`C5`) fail only that RPC without tearing down a healthy pipe; aborted mid-writes (`C7`) and unexpected read cancellations tear down into `Reconnecting`.

- **TLC stats:** 37 distinct states, 94 steps (chart: 10 states, 20 arrows; 36 intra-state steps omitted; 6 steps hidden by `--view`).
- **Verdict:** **PASS** (exit 0) - 0 invariant violations, 0 deadlocks.
- **Rules proven:** `TypeOK`, `NoConcurrentReconnectDuringInitialConnect`, `NoReconnectAfterFatalRejection`, `HandshakePipeNeverPublishedEarly`, `ConnectedNeverHasStaleReconnectNeeded`, `TerminatedIsAbsorbingAndQuiet`, `PermanentLossOnlyWhenTerminated`, `FatalRejectionForcesTerminated`, `NoDeadlock`.
- **Steps hidden by `--view` (`RunnerClientFixed.view.mjs`):** Four pure universal `CloseOrDispose` arrows (`Disconnected -> Terminated`, `Disconnected -> Terminated (Stale reader pending)`, `InitialConnecting -> Terminated`, and `Connected (Stale reader pending) -> Terminated (Stale reader pending)`), keeping all `Stale` vs `Current` reader-pending states in `Connected`, `Reconnecting`, and `Terminated` visible within 20 arrows.

```mermaid
---
title: "RunnerClient Lifecycle (Fixed Wave 6c - C1/C3/C4/C5 Guarded Enum)"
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
  s1: Terminated
  s2: InitialConnecting (private handshake pipe)
  s3: Connected
  s4: Terminated (Stale reader pending)
  s5: Connected (Current reader drop pending)
  s6: Terminated (Current reader pending)
  s7: Connected (Stale reader pending)
  s8: Reconnecting (private handshake pipe)
  s9: Reconnecting (Stale reader pending)
  [*] --> s0
  s0 --> s2: start initial connect
  s2 --> s3: initial hello ok (publish pipe, clear C1 flag)
  s2 --> s4: close or dispose or fatal rejection during initial hello
  s3 --> s4: close or dispose
  s3 --> s5: runner exits (pipe drops) or pipe drops or write aborted
  s4 --> s1: stale reader ignored (no C1 mutation)
  s2 --> s0: runner dead, revert to disconnected
  s5 --> s6: close or dispose
  s5 --> s8: reader starts reconnect
  s2 --> s7: initial hello ok (publish pipe, clear C1 flag)
  s6 --> s1: reader drop ignored while terminated
  s7 --> s3: stale reader ignored (no C1 mutation)
  s7 --> s5: runner exits (pipe drops) or pipe drops or write aborted
  s8 --> s1: close or dispose or runner dead, one-shot terminate (C4)
  s8 --> s3: reconnect ok (publish pipe, clear C1 flag)
  s8 --> s4: close or dispose or fatal rejection during reconnect
  s8 --> s9: runner exits or retry reconnect attempt
  s9 --> s4: close or dispose or runner dead, one-shot terminate (C4) or fatal rejection during reconnect
  s9 --> s8: stale reader ignored (no C1 mutation)
  s9 --> s7: reconnect ok (publish pipe, clear C1 flag)
  class s0 blue
  class s1 tan
  class s2 purple
  class s3 teal
  class s4 tan
  class s5 teal
  class s6 tan
  class s7 teal
  class s8 orange
  class s9 orange
```

### 3.3 What Model 1 Abstracts Away

- Concrete backoff timer durations (`150/300/500 ms` initial, `250/500/1000/2000 ms` reconnect) and finite initial-retry counts are abstracted to nondeterministic retry/exit choices.
- Individual in-flight application RPCs (`_pending`), 64 KiB local frame-size rejection, and 5-consecutive-parse-failure thresholds are omitted; `ui.ready` and `monitor.set` replay are modeled in Models 2 and 5.

---

## 4. Model 2 - `LiveMonitor` Subscription, Pause & Reconnect Sync

**In-repo specs:**
- Pre-fix: [`LiveMonitorSyncBuggy.tla`](statecharts/model2-live-monitor-sync/LiveMonitorSyncBuggy.tla), [`LiveMonitorSyncBuggy.cfg`](statecharts/model2-live-monitor-sync/LiveMonitorSyncBuggy.cfg), [`LiveMonitorSyncBuggy.view.mjs`](statecharts/model2-live-monitor-sync/LiveMonitorSyncBuggy.view.mjs)
- Fixed Wave 6c: [`LiveMonitorSyncFixed.tla`](statecharts/model2-live-monitor-sync/LiveMonitorSyncFixed.tla), [`LiveMonitorSyncFixed.cfg`](statecharts/model2-live-monitor-sync/LiveMonitorSyncFixed.cfg), [`LiveMonitorSyncFixed.view.mjs`](statecharts/model2-live-monitor-sync/LiveMonitorSyncFixed.view.mjs)

**Code alignment (Wave 6c):** `Services/RunnerClient.cs:77, 91, 408-464, 1139`, `Services/SystemTelemetryService.cs:359-364, 507-595, 648-716`, `native/syshub-runner/src/monitor.rs:42-120`.

### 4.1 Pre-Fix Model (`LiveMonitorSyncBuggy` - Pre-Send Cache, `M2` Detach Race, `M3` Double-Fail)

Models all three pre-Wave-6c subscription sync hazards across `Modes = {"ProcRun", "ProcPause", "ConnRun"}`:
1. **`M2` Detach during Reconciling:** User detaches while `TryReconnectAsync` is replaying its snapshotted `monitor.set`, and `ReconcileSubscriptionAfterReconnect` returns early on `_attachCount == 0` without sending stop.
2. **`M3` Double consecutive failed toggles:** Rapidly clicking `ProcRun -> ProcPause -> ConnRun` when both RPCs fail causes rollback to local `prev` (`ProcPause`, an unconfirmed intermediate click) instead of the last confirmed Runner mode (`ProcRun`).
3. **Pre-send cache poisoning (`7d151d0`):** `SetMonitorAsync` wrote `_lastMonitorPaused` before RPC ACK, so a failed toggle rolled back UI while reconnect replayed the rejected target mode.

- **TLC stats:** 150 distinct states, 265 steps (chart: 12 states, 20 arrows; 44 intra-state steps omitted; 114 steps hidden by `--view`).
- **Broken rule 1 (`DetachedImpliesRunnerStopped`, `M2`):** A detached Live Monitor page must never leave the Runner actively polling on a connected pipe.
  - **Shortest counterexample (4 steps):**
    0. `Synced (UI matches Runner)`
    1. `pipe drops (runner stops)`: `Disconnected`
    2. `reconnect opens pipe`: `Replaying`
    3. `leave Live Monitor`: `Detached during replay`
    4. `replay cached monitor.set`: `Bug M2: Runner polling after Detach`
- **Broken rule 2 (`RollbackRestoresConfirmedState`, `M3`):** When failed toggles roll back on a connected pipe, UI mode must return to the last Runner-confirmed mode (never an unconfirmed intermediate click).
  - **Shortest counterexample (4 steps):**
    0. `Synced (UI matches Runner)`
    1. `click 1: ProcRun to ProcPause`: `Toggle RPC in flight (connected)`
    2. `click 2: ProcPause to ConnRun`: `Two rapid toggles in flight`
    3. `click 1 fails (superseded)`: `Toggle RPC in flight (connected)`
    4. `monitor.set fails (rollback to local prev)`: `Bug M3: Rollback restored unconfirmed click`
- **Broken rule 3 (`RunnerAndUiPauseAgreeAfterReconnect`):** After reconnect settles on an attached page with no in-flight toggles, Runner and UI mode/pause must agree.
  - **Shortest counterexample (5 steps):**
    0. `Synced (UI matches Runner)`
    1. `pipe drops (runner stops)`: `Disconnected`
    2. `reconnect opens pipe`: `Replaying`
    3. `click 1: ProcRun to ProcPause`: `Toggle RPC in flight (not connected)`
    4. `replay cached monitor.set`: `Toggle RPC in flight (connected)`
    5. `monitor.set fails (rollback to local prev)`: `Bug: UI and Runner disagree after reconnect`
- **Per-state rule breakdown:**
  - `Bug M2: Runner polling after Detach` (`s10`): breaks `DetachedImpliesRunnerStopped` only.
  - `Bug M3: Rollback restored unconfirmed click` (`s9`): breaks `RollbackRestoresConfirmedState` only.
  - `Bug: UI and Runner disagree after reconnect` (`s11`): breaks `RunnerAndUiPauseAgreeAfterReconnect` only.
- **Steps hidden by `--view` (`LiveMonitorSyncBuggy.view.mjs`):** Secondary off-bug-path edges (`Synced -> Detached`, `Detached <-> Detached during replay`, `Disconnected -> Toggle not connected`, `Toggle connected -> Toggle not connected`, `Toggle not connected <-> Two rapid toggles`, `Replaying -> Synced`, and secondary recovery loops out of `Poisoned cache` and `Bug*` states), preserving all three shortest bug paths and valid exits for every chart state.

```mermaid
---
title: "LiveMonitor Sync (Pre-Fix - Pre-Send Cache, M2 Detach Race, M3 Double-Fail)"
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
  s9: Bug M3: Rollback restored unconfirmed click
  s10: Bug M2: Runner polling after Detach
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

### 4.2 Fixed Wave 6c Model (`LiveMonitorSyncFixed`)

Matches `Services/RunnerClient.cs` + `Services/SystemTelemetryService.cs` (Wave 6c):
1. `RunnerClient.SetMonitorAsync` confirms `_lastMonitorSection`/`_lastMonitorPaused` ONLY after `reply.Ok` (monotonic `_monitorSubSeq`).
2. `SysinternalsMonitorStore` tracks `(_lastConfirmedSection, _lastConfirmedPaused)` separately from desired state (`SystemTelemetryService.cs:359-364, 507-595`); on failed `SetPausedAsync`/`SetActiveSectionAsync` matching latest `_intentSeq`, rolls back BOTH section and pause strictly to `_lastConfirmed` (`M3`).
3. `Detach()` sets `_pendingDetachStop = true` and clears RunnerClient's cache; if the user detached during `Reconciling`, `ReconnectCompleted -> ReconcileSubscriptionAfterReconnect()` observes `_attachCount == 0` with `_pendingDetachStop || confirmed.HasSubscription || _runner.LastReconnectReplayedMonitor` (`SystemTelemetryService.cs:648-716`) and sends `SetMonitorAsync(null, false)` so Runner stops cleanly (`M2`).

- **TLC stats:** 66 distinct states, 148 steps (chart: 6 states, 14 arrows; 30 intra-state steps omitted; **0 steps hidden**).
- **Verdict:** **PASS** (exit 0) - 0 invariant violations, 0 deadlocks.
- **Rules proven:** `TypeOK`, `RunnerAndUiPauseAgreeAfterReconnect`, `SyncedImpliesRunnerMatchesUi`, `RollbackRestoresConfirmedState`, `DetachedImpliesRunnerStopped`, `NoDeadlock`.

```mermaid
---
title: "LiveMonitor Sync (Fixed Wave 6c - M2 Post-Detach Stop and M3 LastConfirmed Rollback)"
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
  s4 --> s5: leave during reconcile (arm M2 stop)
  s4 --> s0: reconcile authoritative state ACK
  s3 --> s1: monitor.set fails (rollback to lastConfirmed)
  s5 --> s2: pipe drops (runner stops) or ReconnectCompleted sends M2 stop
  class s0 teal
  class s1 orange
  class s2 tan
  class s3 purple
  class s4 blue
  class s5 blue
```

### 4.3 What Model 2 Abstracts Away

- Arbitrary combinations of `(MonitorSection, bool paused)` are abstracted to 3 distinct representative modes (`ProcRun`, `ProcPause`, `ConnRun`) sufficient to exercise 2 consecutive overlapping failed toggles (`M3`) and pause/section rollback.
- Section-bound one-shot paused refresh (`_pendingRefreshSection`) and partial-error (`PsInfo`/`pslist -t`) warning preservation are omitted.
- Reference-counted multi-page attach (`_attachCount > 1`) is abstracted to single-page `uiAttached`.

---

## 5. Model 3 - `PipeServer` Accept-Loop & Client Connect Churn

**In-repo specs:**
- Pre-fix `7d151d0`: [`PipeServerBuggy.tla`](statecharts/model3-pipe-server/PipeServerBuggy.tla), [`PipeServerBuggy.cfg`](statecharts/model3-pipe-server/PipeServerBuggy.cfg), [`PipeServerBuggy.view.mjs`](statecharts/model3-pipe-server/PipeServerBuggy.view.mjs)
- Fixed Wave 6c: [`PipeServerFixed.tla`](statecharts/model3-pipe-server/PipeServerFixed.tla), [`PipeServerFixed.cfg`](statecharts/model3-pipe-server/PipeServerFixed.cfg), [`PipeServerFixed.view.mjs`](statecharts/model3-pipe-server/PipeServerFixed.view.mjs)

**Code alignment (Wave 6c):** `native/syshub-runner/src/pipe.rs:418-545, 960-1045`.

### 5.1 Pre-Fix `7d151d0` Model (`PipeServerBuggy`)

In `7d151d0`, the `!connected` branch executed `drop(pipe); continue;` before calling `create_pipe_instance`. When 0 clients were connected, `\Device\NamedPipe\<name>` momentarily dropped to 0 open server handles and vanished from `npfs.sys`, causing concurrent `CreateFileW` callers to fail with `ERROR_FILE_NOT_FOUND` (reproduced live at 39.2% under concurrent connect/drop churn before Wave 4, reduced to 0.0% after Wave 4).

- **TLC stats:** 34 distinct states, 89 steps (chart: 9 states, 14 arrows; 38 intra-state steps omitted; 25 steps hidden by `--view`).
- **Broken rule 1 (`PipeAlwaysExistsWhileRunning`):** While `PipeServer` is running, at least one server pipe handle must remain open in the kernel.
  - **Shortest counterexample (3 steps):**
    0. `Ready (pending handle queued)`
    1. `take pending pipe handle`: `Listening on pipe instance`
    2. `client aborts before accept`: `Accept failed (handle still open)`
    3. `drop failed handle before creating next`: `Bug: Zero pipe instances while running`
- **Broken rule 2 (`NoClientFileNotFoundWhileRunning`):** No concurrent client calling `CreateFileW` while `PipeServer` is running may observe `ERROR_FILE_NOT_FOUND`.
  - **Shortest counterexample (4 steps):**
    0. `Ready (pending handle queued)`
    1. `take pending pipe handle`: `Listening on pipe instance`
    2. `client aborts before accept`: `Accept failed (handle still open)`
    3. `drop failed handle before creating next`: `Bug: Zero pipe instances while running`
    4. `client probe hits ERROR_FILE_NOT_FOUND`: `Bug: Pipe vanished and client got NOT FOUND`
- **Per-state rule breakdown:**
  - `Bug: Zero pipe instances while running` (`s5`): breaks `PipeAlwaysExistsWhileRunning` only.
  - `Bug: Pipe vanished and client got NOT FOUND` (`s7`): breaks both invariants.
  - `Bug: Client already saw NOT FOUND` (`s8`): breaks `NoClientFileNotFoundWhileRunning` only.
- **Steps hidden by `--view` (`PipeServerBuggy.view.mjs`):** Universal `BeginShutdown -> Stopped` arrows from states other than `Listening on pipe instance`.

```mermaid
---
title: "PipeServer Accept Loop (Pre-Fix 7d151d0 - Drop Before Create)"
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

### 5.2 Fixed Wave 6c Model (`PipeServerFixed`)

Matches `native/syshub-runner/src/pipe.rs:418-545` verbatim using explicit `PipeAcceptState` (`Listening`, `Recovering`, `HandingOff`, `ShuttingDown`):
- In `Recovering` (`pipe.rs:501-517`): calls `create_pipe_instance` **before** dropping the failed handle; if `CreateNamedPipeW` fails transiently, calls `DisconnectNamedPipe(pipe.raw())` and **reuses** the still-open handle (`RecoverReuseViaDisconnect`).
- In `HandingOff` (`pipe.rs:519-539`): creates the next listening instance **before** handing off the connected pipe to `spawn_client_io`.

- **TLC stats:** 16 distinct states, 42 steps (chart: 6 states, 12 arrows; 11 intra-state steps omitted; **0 steps hidden**).
- **Verdict:** **PASS** (exit 0) - 0 invariant violations, 0 deadlocks.
- **Rules proven:** `TypeOK`, `PipeAlwaysExistsWhileRunning`, `AcceptLoopAlwaysHoldsHandle`, `NoClientFileNotFoundWhileRunning`, `ShuttingDownReleasesAcceptHandles`, `NoDeadlock`.

```mermaid
---
title: "PipeServer Accept Loop (Fixed 6d9a1a6 - PipeAcceptState Create Before Drop)"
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

### 5.3 What Model 3 Abstracts Away

- Concurrent active clients are bounded to `MaxClients = 2`; `AcceptLoopAlwaysHoldsHandle` holds independent of `MaxClients`.
- `HandingOff` models successful `CreateNamedPipeW` before `spawn_client_io` (whereas `Recovering` explicitly models both `CreateNamedPipeW` success and failure -> `DisconnectNamedPipe` reuse).
- Overlapped I/O (`OVERLAPPED`, `cancel_and_drain_overlapped`), SDDL ACL verification, and per-client reader/writer threads are omitted.

---

## 6. Model 4 - `ProcessInspectorSession` (Live Monitor Inline Process Inspector)

**In-repo specs:**
- Pre-guard: [`ProcessInspectorBuggy.tla`](statecharts/model4-process-inspector/ProcessInspectorBuggy.tla), [`ProcessInspectorBuggy.cfg`](statecharts/model4-process-inspector/ProcessInspectorBuggy.cfg), [`ProcessInspectorBuggy.view.mjs`](statecharts/model4-process-inspector/ProcessInspectorBuggy.view.mjs)
- Fixed Wave 6c: [`ProcessInspectorFixed.tla`](statecharts/model4-process-inspector/ProcessInspectorFixed.tla), [`ProcessInspectorFixed.cfg`](statecharts/model4-process-inspector/ProcessInspectorFixed.cfg), [`ProcessInspectorFixed.view.mjs`](statecharts/model4-process-inspector/ProcessInspectorFixed.view.mjs)

**Code alignment (Wave 6c):** `Services/ProcessInspectorService.cs:225-236, 363-373, 474-535, 672-765, 821-823`, `native/syshub-runner/src/core.rs:106-110, 1796-1968`, `native/syshub-runner/src/inspect.rs:1-800, 1062-1081`, `native/syshub-runner/src/win32.rs:412-455`.

### 6.1 Pre-Guard Model (`ProcessInspectorBuggy` - Missing `sessionId` Matching)

Without monotonic `CurrentSessionId` matching on every reply, closing, retargeting, or unloading `LiveMonitorPage` while `monitor.inspect` is in flight allows an already-queued reply to mutate the new session or resurrect an unloaded inspector.

- **TLC stats:** 296 distinct states, 1,637 steps (chart: 10 states, 20 arrows; 109 intra-state steps omitted; 1,254 steps hidden by `--view`).
- **Broken rule 1 (`UnloadAlwaysQuiesces`):** Once `LiveMonitorPage` unloads, the inspector must stay `Closed` with all tabs `Idle` and no active kill.
  - **Shortest counterexample (3 steps):**
    0. `Closed`
    1. `inspect process`: `Loading`
    2. `unload Live Monitor`: `Unloaded (stale reply in flight)`
    3. `stale reply arrives (no sessionId check)`: `Bug: Stale reply resurrected unloaded inspector`
- **Broken rule 2 (`NoStaleReplyApplied`):** No reply from a superseded or cancelled session may mutate shell or tab state.
  - **Shortest counterexample (3 steps):**
    0. `Closed`
    1. `inspect process`: `Loading`
    2. `retarget process`: `Loading (stale reply in flight)`
    3. `stale reply arrives (no sessionId check)`: `Bug: Stale reply corrupted inspector state`
- **Per-state rule breakdown:**
  - `Bug: Stale reply corrupted inspector state` (`s8`): breaks `NoStaleReplyApplied` only.
  - `Bug: Stale reply resurrected unloaded inspector` (`s9`): breaks both `NoStaleReplyApplied` and `UnloadAlwaysQuiesces`.
- **Steps hidden by `--view` (`ProcessInspectorBuggy.view.mjs`):** Universal `UnloadPage` arrows except from `Closed`/`Loading`, `PipeDisconnects` except from `Loading`, `ClosePanel`/`Inspect*` from terminal states, and post-bug churn arrows leaving `s8` except `s8 -> s9`.

```mermaid
---
title: "ProcessInspectorSession (Pre-Guard - Missing sessionId Matching)"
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

### 6.2 Fixed Wave 6c Model (`ProcessInspectorFixed`)

Matches `Services/ProcessInspectorService.cs` + `native/syshub-runner/src/{core,inspect,win32}.rs` (Wave 6c):
1. `IsSessionAcceptingReplies` (`IsSessionStillCurrent && State != ProcessInspectorState.Exited`, `ProcessInspectorService.cs:225-236, 363-373, 821-823`) drops both cross-session stale replies AND late same-session non-exit replies once `Exited` is reached (`ExitedIsAbsorbingUntilReset`).
2. `HandleTelemetryUpdated`, `KillTargetAsync`, and `HandleRunnerDisconnected` preserve `Exited` instead of regressing (`ProcessInspectorService.cs:474-535, 672-765`).
3. Runner tracks per-facet `ActiveInspectJob { job_id, cancel: CancelSignal }` inside `active_inspect_sessions[sessionId]` (`core.rs:1796-1884`) so `monitor.inspect.cancel` kills active nested Job Objects immediately.
4. `KillTargetAsync`, `start_process_kill`, and `run_process_kill` reject `{0, 4, runner_pid, ui_pid}` plus any Runner/UI ancestor PID on `End tree` (`is_ancestor_pid_of_any`, `win32.rs:412-455`), and model all four kill failure outcomes (`AccessDenied`, `MissingTool`, `Exited`, `Error`).

- **TLC stats:** 141 distinct states, 898 steps (chart: 11 states, 20 arrows; 250 intra-state steps omitted; 466 steps hidden by `--view`).
- **Verdict:** **PASS** (exit 0) - 0 invariant violations, 0 deadlocks.
- **Rules proven:** `TypeOK`, `NoStaleReplyApplied`, `ClosedHasNoActiveTabLoads`, `KillOnlyWhenReadyAndUnprotected`, `ExitedIsAbsorbingUntilReset`, `UnloadAlwaysQuiesces`, `NoDeadlock`.
- **Steps hidden by `--view` (`ProcessInspectorFixed.view.mjs`):** Secondary cross-state arrows outside the 20-arrow primary lifecycle allowlist (`VISIBLE_ARROWS`) - duplicate `UnloadPage`/`ClosePanel`/retarget/`PipeDisconnects` shortcuts from `Ready`, `Ready (Kill in flight)`, `Exited`, `Non-Ready`, and stale-in-flight states, plus secondary stale-reply fan-out out of `Loading or Active (stale reply in flight)` into `Ready`/`Ready (Kill in flight)`/`Non-Ready` - while preserving all 11 states, all four `" (stale reply in flight)"` drain arrows, and every primary lifecycle transition.

```mermaid
---
title: "ProcessInspectorSession (Fixed Wave 6c - Absorbing Exited, sessionId, Kill Guard)"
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
  s1: Loading (Overview and Signature)
  s2: Unloaded (Quiesced)
  s3: Non-Ready (AccessDenied, MissingTool, or Error)
  s4: Ready (Lazy tabs enabled)
  s5: Closed (stale reply in flight)
  s6: Loading or Active (stale reply in flight)
  s7: Exited (Absorbing, kill disabled)
  s8: Unloaded (stale reply in flight)
  s9: Ready (Kill in flight)
  s10: Exited (stale reply in flight)
  [*] --> s0
  s0 --> s1: inspect process
  s0 --> s2: unload page (cancel and quiesce)
  s1 --> s3: access denied, missing tool, or error or pipe disconnects
  s1 --> s4: overview and signature ok
  s1 --> s5: close drawer (cancel jobs)
  s1 --> s6: retarget process (bump sessionId)
  s1 --> s7: process exited
  s1 --> s8: unload page (cancel and quiesce)
  s3 --> s0: close drawer (cancel jobs)
  s4 --> s0: close drawer (cancel jobs)
  s4 --> s7: target exited (live row or facet reply)
  s4 --> s9: confirm monitor.kill [unprotected PID]
  s5 --> s0: stale or post-Exited reply ignored or pipe disconnects
  s6 --> s1: stale or post-Exited reply ignored
  s7 --> s0: close drawer (cancel jobs)
  s8 --> s2: stale or post-Exited reply ignored or pipe disconnects
  s4 --> s10: target exited (live row or facet reply)
  s9 --> s3: kill denied, missing tool, or error or pipe disconnects
  s9 --> s7: kill succeeds or kill target already exited
  s10 --> s7: stale or post-Exited reply ignored or pipe disconnects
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
  class s10 blue
```

### 6.3 What Model 4 Abstracts Away

- Concrete per-tab terminal outcomes (`Ready`, `TruncatedReady` at `maxHandleRows = 4000`, `AccessDenied`, `Exited`, `MissingTool`, `Error`) are abstracted in `tabSig`, `tabDlls`, `tabHandles` to `Idle | Loading | Loaded` while the shell preserves all 7 explicit `ProcessInspectorState` values verbatim.
- Arbitrary distinct `(Pid, Gen)` values are abstracted to `targetKind \in {"None", "User", "Protected"}` (`Protected` covers `{0, 4, runner_pid, ui_pid}` and Runner/UI ancestors on `End tree`) plus `staleReplyPending` modeling cancelled, retargeted, or post-`Exited` in-flight replies.
- Subprocess timeouts (`15s` `sigcheck`, `30s` `Listdlls`, `60s` `handle`, `15s` `pskill`), CSV/text parsing, and `ContentDialog` UX are abstracted to nondeterministic outcomes.

---

## 7. Model 5 - `RehydrateWireOrdering` (First-Connect & Reconnect FIFO Ordering)

**In-repo specs:**
- Pre-fix: [`RehydrateWireOrderingBuggy.tla`](statecharts/model5-rehydrate-wire-ordering/RehydrateWireOrderingBuggy.tla), [`RehydrateWireOrderingBuggy.cfg`](statecharts/model5-rehydrate-wire-ordering/RehydrateWireOrderingBuggy.cfg), [`RehydrateWireOrderingBuggy.view.mjs`](statecharts/model5-rehydrate-wire-ordering/RehydrateWireOrderingBuggy.view.mjs)
- Fixed Wave 6c: [`RehydrateWireOrderingFixed.tla`](statecharts/model5-rehydrate-wire-ordering/RehydrateWireOrderingFixed.tla), [`RehydrateWireOrderingFixed.cfg`](statecharts/model5-rehydrate-wire-ordering/RehydrateWireOrderingFixed.cfg), [`RehydrateWireOrderingFixed.view.mjs`](statecharts/model5-rehydrate-wire-ordering/RehydrateWireOrderingFixed.view.mjs)

**Code alignment (Wave 6c):** `App.xaml.cs:60-78`, `Services/RunnerClient.cs:70-76, 95, 200-213, 251-351, 1259-1305, 1414-1443`, `Services/SettingsService.cs:29-43`, `Services/SysinternalsDiscoveryService.cs:44-50`, `Services/ToolLauncherService.cs:143-157`, `Services/SystemTelemetryService.cs:433-440`.

### 7.1 Pre-Fix Model (`RehydrateWireOrderingBuggy` - First-Connect Drop & Async Hello Hop)

Models BOTH pre-Wave-6c `A1`/`ST1` defects without any fictitious wire revision field:
1. **First-connect event drop (`8a90cb0`, Opus #6):** `App.xaml.cs` called `await Runner.ConnectAndHelloAsync()` (starting `ReadLoopAsync`) *before* constructing and subscribing `Settings`, `Discovery`, `Launcher`, `MonitorStore`, and `Inspector`, so post-hello `acquire.exit`/`settings.changed` frames arriving before subscription were silently dropped (`0` subscribers).
2. **Reconnect async TCS hop (`893d601`, Opus A1/ST1):** `TryReconnectAsync` dispatched `SnapshotRehydrated(hello)` asynchronously after `ReadLoopAsync` already forwarded newer wire events, overwriting newer state.

- **TLC stats:** 78 distinct states, 128 steps (chart: 13 states, 15 arrows; 76 intra-state steps omitted; **0 steps hidden**).
- **Broken rule 1 (`NoFirstConnectEventDropped`):** No wire event arriving after initial `hello` may be dispatched before services have subscribed.
  - **Shortest counterexample (4 steps):**
    0. `FirstConnect (services not subscribed)`
    1. `runner serializes hello snapshot`: `Hello on wire (first connect)`
    2. `reader resolves hello TCS (async hop)`: `Streaming first connect (unsubscribed)`
    3. `runner sends acquire.exit`: `Streaming first connect (unsubscribed)`
    4. `reader dispatches event to 0 subscribers`: `Bug: First-connect wire event dropped (no subscriber)`
- **Broken rule 2 (`NoStaleHelloOverwrite`):** A delayed `hello` snapshot must never overwrite a newer post-hello wire event.
  - **Shortest counterexample (5 steps):**
    0. `Reconnect (services subscribed)`
    1. `runner serializes hello snapshot`: `Hello on wire (reconnect)`
    2. `reader resolves hello TCS (async hop)`: `Streaming reconnect (hello hop pending)`
    3. `runner sends acquire.exit`: `Streaming reconnect (hello hop pending)`
    4. `reader dispatches wire event directly`: `Wire event applied before pending hello hop`
    5. `delayed TCS hop applies stale hello`: `Bug: Delayed hello overwrote newer wire event`
- **Broken rule 3 (`UiMatchesRunnerAtQuiescence`):** Once wire and queues drain, UI acquire and settings state must match the Runner.
  - **Shortest counterexample (6 steps):**
    0. `FirstConnect (services not subscribed)`
    1. `runner serializes hello snapshot`: `Hello on wire (first connect)`
    2. `reader resolves hello TCS (async hop)`: `Streaming first connect (unsubscribed)`
    3. `runner sends acquire.exit`: `Streaming first connect (unsubscribed)`
    4. `reader dispatches event to 0 subscribers`: `Bug: First-connect wire event dropped (no subscriber)`
    5. `services subscribe and apply hello`: `Bug: First-connect wire event dropped (no subscriber)`
    6. `wire and queues drain`: `Bug: Quiescent UI missed dropped first-connect event`
- **Per-state rule breakdown:**
  - `Bug: First-connect wire event dropped (no subscriber)` (`s9`): breaks `NoFirstConnectEventDropped` only.
  - `Bug: Delayed hello overwrote newer wire event` (`s10`): breaks `NoStaleHelloOverwrite` only.
  - `Bug: Quiescent UI missed dropped first-connect event` (`s11`): breaks `NoFirstConnectEventDropped` and `UiMatchesRunnerAtQuiescence`.
  - `Bug: Quiescent UI overwritten by stale hello` (`s12`): breaks `NoStaleHelloOverwrite` and `UiMatchesRunnerAtQuiescence`.

```mermaid
---
title: "RehydrateWireOrdering (Pre-Fix - First-Connect Drop and Async Hello Hop)"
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

### 7.2 Fixed Wave 6c Model (`RehydrateWireOrderingFixed`)

Matches `App.xaml.cs:60-78` + `Services/RunnerClient.cs:1259-1305, 1414-1443` (Wave 6c), using purely FIFO wire ordering and connection-epoch gating (no wire revision counter):
1. **Pre-connect subscription (`App.xaml.cs:60-78`):** `Runner.SetDispatcher(uiDispatcher)` and all five service constructors (`Settings`, `Discovery`, `Launcher`, `MonitorStore`, `Inspector`) subscribe to `InitialHelloReceived` and wire events **before** `await Runner.ConnectAndHelloAsync()` starts `ReadLoopAsync`.
2. **Synchronous FIFO `hello` enqueue (`RunnerClient.cs:1259-1305`):** `ProcessInboundLine` dispatches `InitialHelloReceived` (epoch 1) or `SnapshotRehydrated` (epoch 2) via `DispatchForEpoch` **before** reading the next wire line, and `ConnectAndHelloAsync` awaits `_initialHelloAppliedTcs`.
3. **Epoch drop (`RunnerClient.cs:1414-1443`):** `DispatchForEpoch(pipeId, ...)` drops any stale queued callback from superseded epoch 1 when a reconnect bumps `ConnectionEpoch` to 2, and `ReconnectCompleted(pipeId)` fires strictly after `hello`.

- **TLC stats:** 320 distinct states, 584 steps (chart: 8 states, 15 arrows; 303 intra-state steps omitted; **0 steps hidden**).
- **Verdict:** **PASS** (exit 0) - 0 invariant violations, 0 deadlocks.
- **Rules proven:** `TypeOK`, `NoFirstConnectEventDropped`, `HelloStrictlyBeforePostHelloEvents`, `ReconnectCompletedOnlyAfterHello`, `UiMatchesRunnerAtQuiescence`, `NoDeadlock`.

```mermaid
---
title: "RehydrateWireOrdering (Fixed Wave 6c - Pre-Connect Subscribe, FIFO Hello, Epoch Guard)"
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
  s2: Reconnecting (epoch 2, no stale items)
  s3: Hello queued on FIFO before post-hello events
  s4: Reconnecting (stale epoch items still queued)
  s5: Streaming (caught up)
  s6: Hello applied, draining wire events
  s7: Quiescent (UI matches Runner)
  [*] --> s0
  s0 --> s1: runner serializes hello snapshot
  s1 --> s2: pipe drops (bump ConnectionEpoch 1 to 2)
  s1 --> s3: ProcessInboundLine enqueues hello on FIFO first
  s2 --> s1: runner serializes hello snapshot
  s3 --> s4: pipe drops (bump ConnectionEpoch 1 to 2)
  s3 --> s5: DispatchForEpoch applies hello snapshot first
  s4 --> s2: DispatchForEpoch drops stale epoch item
  s4 --> s1: runner serializes hello snapshot
  s3 --> s6: DispatchForEpoch applies hello snapshot first
  s5 --> s2: pipe drops (bump ConnectionEpoch 1 to 2)
  s5 --> s6: runner sends acquire.exit or runner sends settings.changed
  s5 --> s7: ReconnectCompleted fires and queues drain
  s6 --> s2: pipe drops (bump ConnectionEpoch 1 to 2)
  s6 --> s5: DispatchForEpoch applies wire event
  s6 --> s4: pipe drops (bump ConnectionEpoch 1 to 2)
  class s0 blue
  class s1 purple
  class s2 blue
  class s3 purple
  class s4 blue
  class s5 orange
  class s6 orange
  class s7 teal
```

### 7.3 What Model 5 Abstracts Away

- Concrete payload fields (`catalog.changed`, `monitor.hardware`, `HubSettings` fields, `AcquireExitEvent` text) are abstracted to `runnerAcquireActive: BOOLEAN` and `runnerSettingsVal \in {"v1", "v2"}` with no wire revision counter.
- Reconnect churn is bounded to one mid-stream connection drop (`activeEpoch: 1 -> 2`, enabled unconditionally in epoch 1 including from the 3-item FIFO-full state `<<hello, acquire_exit, settings_changed>>`) and the UI `DispatcherQueue` FIFO buffer is bounded to `Len(uiQueue) <= 6` so leftover epoch-1 items plus epoch-2 hello and events fit without artificial queue blocking.
- Outbound `ui.ready` and `monitor.set` replay timing are abstracted because `ProcessInboundLine` enqueues `InitialHelloReceived`/`SnapshotRehydrated` on `hello` receipt before reading subsequent wire lines.

---

## 8. Regenerating All Formal Models (Native Windows, Repo-Relative)

Run from the repository root (`SysinternalsHub\`). All 10 models live directly under [`docs/statecharts/`](statecharts/); output goes to a fresh `%TEMP%\syshub-tlc-verify` folder so the working tree stays clean:

```powershell
$Statechart = "$env:USERPROFILE\.gemini\config\skills\statechart\scripts\statechart.ts"
$OutRoot = Join-Path $env:TEMP "syshub-tlc-verify"
Remove-Item -Recurse -Force $OutRoot -ErrorAction SilentlyContinue

# Model 1: RunnerClient Lifecycle (Buggy -> exit 1; Fixed -> exit 0)
node --disable-warning=ExperimentalWarning $Statechart `
  docs\statecharts\model1-runner-client\RunnerClientBuggy.tla `
  --config docs\statecharts\model1-runner-client\RunnerClientBuggy.cfg `
  --view docs\statecharts\model1-runner-client\RunnerClientBuggy.view.mjs `
  --out "$OutRoot\m1-buggy"

node --disable-warning=ExperimentalWarning $Statechart `
  docs\statecharts\model1-runner-client\RunnerClientFixed.tla `
  --config docs\statecharts\model1-runner-client\RunnerClientFixed.cfg `
  --view docs\statecharts\model1-runner-client\RunnerClientFixed.view.mjs `
  --out "$OutRoot\m1-fixed"

# Model 2: LiveMonitor Pause & Reconnect Sync (Buggy -> exit 1; Fixed -> exit 0)
node --disable-warning=ExperimentalWarning $Statechart `
  docs\statecharts\model2-live-monitor-sync\LiveMonitorSyncBuggy.tla `
  --config docs\statecharts\model2-live-monitor-sync\LiveMonitorSyncBuggy.cfg `
  --view docs\statecharts\model2-live-monitor-sync\LiveMonitorSyncBuggy.view.mjs `
  --out "$OutRoot\m2-buggy"

node --disable-warning=ExperimentalWarning $Statechart `
  docs\statecharts\model2-live-monitor-sync\LiveMonitorSyncFixed.tla `
  --config docs\statecharts\model2-live-monitor-sync\LiveMonitorSyncFixed.cfg `
  --view docs\statecharts\model2-live-monitor-sync\LiveMonitorSyncFixed.view.mjs `
  --out "$OutRoot\m2-fixed"

# Model 3: PipeServer Accept Loop (Buggy -> exit 1; Fixed -> exit 0)
node --disable-warning=ExperimentalWarning $Statechart `
  docs\statecharts\model3-pipe-server\PipeServerBuggy.tla `
  --config docs\statecharts\model3-pipe-server\PipeServerBuggy.cfg `
  --view docs\statecharts\model3-pipe-server\PipeServerBuggy.view.mjs `
  --out "$OutRoot\m3-buggy"

node --disable-warning=ExperimentalWarning $Statechart `
  docs\statecharts\model3-pipe-server\PipeServerFixed.tla `
  --config docs\statecharts\model3-pipe-server\PipeServerFixed.cfg `
  --view docs\statecharts\model3-pipe-server\PipeServerFixed.view.mjs `
  --out "$OutRoot\m3-fixed"

# Model 4: ProcessInspectorSession (Buggy -> exit 1; Fixed -> exit 0)
node --disable-warning=ExperimentalWarning $Statechart `
  docs\statecharts\model4-process-inspector\ProcessInspectorBuggy.tla `
  --config docs\statecharts\model4-process-inspector\ProcessInspectorBuggy.cfg `
  --view docs\statecharts\model4-process-inspector\ProcessInspectorBuggy.view.mjs `
  --out "$OutRoot\m4-buggy"

node --disable-warning=ExperimentalWarning $Statechart `
  docs\statecharts\model4-process-inspector\ProcessInspectorFixed.tla `
  --config docs\statecharts\model4-process-inspector\ProcessInspectorFixed.cfg `
  --view docs\statecharts\model4-process-inspector\ProcessInspectorFixed.view.mjs `
  --out "$OutRoot\m4-fixed"

# Model 5: RehydrateWireOrdering (Buggy -> exit 1; Fixed -> exit 0)
node --disable-warning=ExperimentalWarning $Statechart `
  docs\statecharts\model5-rehydrate-wire-ordering\RehydrateWireOrderingBuggy.tla `
  --config docs\statecharts\model5-rehydrate-wire-ordering\RehydrateWireOrderingBuggy.cfg `
  --view docs\statecharts\model5-rehydrate-wire-ordering\RehydrateWireOrderingBuggy.view.mjs `
  --out "$OutRoot\m5-buggy"

node --disable-warning=ExperimentalWarning $Statechart `
  docs\statecharts\model5-rehydrate-wire-ordering\RehydrateWireOrderingFixed.tla `
  --config docs\statecharts\model5-rehydrate-wire-ordering\RehydrateWireOrderingFixed.cfg `
  --view docs\statecharts\model5-rehydrate-wire-ordering\RehydrateWireOrderingFixed.view.mjs `
  --out "$OutRoot\m5-fixed"
```
