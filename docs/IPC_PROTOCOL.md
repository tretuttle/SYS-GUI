# SysHub IPC Protocol (NDJSON v1)

`SysHub.exe` (Rust Runner) and `SysHub.UI.exe` (WinUI 3 client) communicate over a local duplex Win32 Named Pipe using newline-delimited JSON (NDJSON). Source of truth: `native/syshub-runner/src/protocol.rs`, `native/syshub-runner/src/pipe.rs`, `native/syshub-runner/src/core.rs`, `Services/RunnerProtocol.cs`, and `Services/RunnerClient.cs`.

## Transport and Pipe Naming

- **Protocol version**: `1` (`PROTOCOL_VERSION = 1`).
- **Pipe mode**: `PIPE_ACCESS_DUPLEX | FILE_FLAG_OVERLAPPED`, `PIPE_TYPE_BYTE | PIPE_READMODE_BYTE | PIPE_WAIT | PIPE_REJECT_REMOTE_CLIENTS`, 64 KiB inbound and outbound kernel buffers, `PIPE_UNLIMITED_INSTANCES`. The first instance uses `FILE_FLAG_FIRST_PIPE_INSTANCE`.
- **Pipe path format** (`win32.rs`):
  - Default: `\\.\pipe\SysHub.v1.<userSid>.s<sessionId>.<medium|high>`
  - Isolated instance (`--instance <name>`): `\\.\pipe\SysHub.v1.<userSid>.s<sessionId>.<medium|high>.<instance>`
  - `<userSid>` is the current token's string SID (for example `S-1-5-21-...`).
  - `<sessionId>` is the Windows Terminal Services session ID from `ProcessIdToSessionId`.
  - `<medium|high>` is `high` when `TokenElevation` is non-zero and `medium` otherwise.
  - `<instance>` retains only ASCII alphanumeric characters, `-`, and `_`.
- **Single-instance mutex**: `Local\SysHub.v1.<userSid>.<medium|high>[.<instance>]`.
- **UI startup arguments**: `SysHub.exe` spawns `SysHub.UI.exe` with:
  ```text
  SysHub.UI.exe --pipe "\\.\pipe\SysHub.v1.<sid>.s<session>.<medium|high>[.<instance>]" --runner-pid <pid> [--open-target "<target>"] [--headless-demo <mode> <outPath>]
  ```

## Framing, Limits, Timeouts, and Backpressure

Each frame is a single UTF-8 JSON object terminated by `\n` (readers strip an optional trailing `\r` and ignore empty lines). All JSON property names use `camelCase`.

| Limit / Timeout | Value | Constant / Location | Behavior on Violation |
| --- | --- | --- | --- |
| Inbound line cap (Client -> Runner) | 64 KiB (`65,536` bytes) | `MAX_INBOUND_LINE_BYTES` (`protocol.rs`), `MaxClientToRunnerFrameBytes` (`RunnerProtocol.cs`) | C# client rejects >= 64 KiB payloads locally with `frame_too_large` without dropping the pipe; Runner returns `frame_too_large` (`re: 0`), flushes, and disconnects |
| Outbound frame cap (Runner -> Client) | 4 MiB (`4,194,304` bytes) | `MAX_OUTBOUND_FRAME_BYTES` (`protocol.rs`), `MaxRunnerToClientFrameBytes` (`RunnerProtocol.cs`) | Runner sends fallback `frame_too_large` error reply; C# reader aborts pipe at >= 4 MiB |
| Hello handshake deadline | 5 s | `HELLO_HANDSHAKE_TIMEOUT` (`pipe.rs`) | Runner sends `hello_timeout` (`re: 0`), flushes, and disconnects |
| Stalled write timeout (Runner -> Client) | 10 s | `STALLED_WRITE_TIMEOUT_MS` (`pipe.rs`) | Runner closes pipe and disconnects stalled peer |
| Flush-before-disconnect budget | 1.5 s | `FLUSH_BEFORE_DISCONNECT_TIMEOUT` (`pipe.rs`) | Cancels synchronous `FlushFileBuffers` via `CancelSynchronousIo` |
| C# default request / hello timeout | 10 s | `DefaultRequestTimeout`, `HelloTimeout` (`RunnerClient.cs`) | Removes pending TCS and returns local `timeout` without tearing down the pipe (`C5` reply-timeout isolation); pipe teardown occurs only on write failure/cancellation (`C7`) or read-loop breakage |
| C# shell/launch request timeout | 90 s | `ShellExecRequestTimeout` (`RunnerClient.cs`) | Allows interactive UAC prompt dwell time for `tool.launch` and `shell.open` |
| C# process inspect / kill timeouts | 75 s inspect / 20 s kill | `InspectRequestTimeout`, `KillRequestTimeout` (`RunnerClient.cs`) | Bounds `monitor.inspect` (covering 60 s `handle.exe`) and `monitor.kill` (covering 15 s `pskill.exe`) |
| Runner inspect / kill per-CLI timeouts | 15 s `sigcheck`, 30 s `Listdlls`, 60 s `handle`, 15 s `pskill` | `inspect.rs` | Terminates per-run job and returns facet/top-level `timeout` |
| C# closing / quit request timeout | 1.5 s | `SendUiClosingAsync`, `QuitAppAsync` (`RunnerClient.cs`) | Best-effort shutdown notification |
| C# malformed inbound frame cap | 5 consecutive frames | `MaxConsecutiveParseFailures` (`RunnerClient.cs`) | Aborts pipe and fails pending requests with `disconnected` |
| C# connect / reconnect backoff | `[150, 300, 500]` ms initial; `[250, 500, 1000, 2000]` ms reconnect | `RunnerClient.cs` | Uses private `_handshakePipe` (`C3`) until `Connected`, pins a kernel `SafeProcessHandle` (`IsTrackedProcessAlive` via `WaitForSingleObject(handle, 0)`) to avoid PID-reuse races, dispatches first-connect `InitialHelloReceived` and reconnect `hello` synchronously in `ReadLoopAsync` before reading the next frame (`A1/ST1`), tags events with monotonic `ConnectionEpoch` (`C2`), and exposes `IsTerminated`/`TerminalReason` (`C4`) |

### Outbound Writer Priority and Queue Policy

Each connected client writer thread (`pipe.rs`) drains four logical lanes in strict priority order:

1. **Control FIFO (`control`)**: Replies and control/state events (`settings.changed`, `catalog.changed`, `tool.launched`, `monitor.hardware`, `monitor.status`, `ui.activate`, `app.quitting`).
2. **Stream FIFO (`stream`, bounded to 1 MiB)**: `run.output`, `acquire.output`, and terminal `StreamExit` frames (`run.exit`, `acquire.exit`). When queued stream bytes exceed `MAX_STREAM_QUEUE_BYTES` (`1 MiB`), producer threads block with 20 ms condvar waits until drained, cancelled, or disconnected. Zero stream frames are dropped, and `run.exit` / `acquire.exit` always queues strictly after all output frames for the same run. Calling `run.cancel` purges unsent `run.output` frames for that `runId` while keeping exit frames intact.
3. **Latest-wins monitor processes (`latest_processes`)**: Overwrites any unsent `monitor.processes` frame.
4. **Latest-wins monitor endpoints (`latest_endpoints`)**: Overwrites any unsent `monitor.endpoints` frame.

## Wire Envelopes

### Request (Client -> Runner)

```json
{"id": 12, "type": "settings.patch", "data": {"theme": "Dark"}}
```

- `id` (`u64`): Client-assigned request identifier echoed as `re` in the reply.
- `type` (`string`): RPC method name.
- `data` (`object | null`, optional): Method-specific payload. Defaults to `null`.

### Reply (Runner -> Client)

Success:

```json
{"re": 12, "ok": true, "data": {}}
```

Error:

```json
{"re": 12, "ok": false, "error": {"code": "bad_request", "message": "Invalid runId"}}
```

Frame-level errors detected before parsing a request envelope (`hello_timeout`, `invalid_json`, `frame_too_large`) emit `"re": 0`.

### Event (Runner -> Client)

```json
{"type": "tool.launched", "data": {"toolId": "procexp", "displayName": "Process Explorer", "message": "Launched Process Explorer."}}
```

## Client Roles and Authorization

A newly connected pipe client starts in the `unauthenticated` state and must send `hello` within 5 seconds.

| Role | Who Can Claim It | Allowed RPCs | `hello` State Payload | Receives Broadcast Events |
| --- | --- | --- | --- | --- |
| `unauthenticated` | Initial state before `hello` | `hello` only | None | No |
| `activator` | Any authorized local process (default if `role` is omitted); used by secondary `SysHub.exe` instances | `hello`, `ui.open`, `app.quit` | `protocolVersion`, `runnerPid`, `role`, `isElevated` only | No |
| `ui` | Strictly the exact PID of the Runner-spawned `SysHub.UI.exe` (`GetNamedPipeClientProcessId` check) | All 19 RPCs | Full state (`settings`, `catalog`, `hardware`, `acquireActive`) | Yes |
| `client` | Allowed only when `SysHub.exe` was started with `--no-ui` (tests and headless drivers) | All 19 RPCs | Full state (`settings`, `catalog`, `hardware`, `acquireActive`) | Yes |

## RPC Methods

### 1. `hello`

Authenticates the connection, validates `protocolVersion`, and returns initial Runner state for `ui` and `client` roles.

- **Allowed roles**: Any (must be first message).
- **Request `data`**:
  ```json
  {"role": "ui", "protocolVersion": 1, "version": "1.0.0"}
  ```
  - `role` (`string`, optional): `"ui"`, `"activator"` (default), or `"client"` (`--no-ui` only).
  - `protocolVersion` (`u32`, optional): Must equal `1` when provided.
  - `version` (`string`, optional): Informational UI client version (ignored by Runner).
- **Reply `data`** (`HelloReply`):
  ```json
  {
    "protocolVersion": 1,
    "runnerPid": 12340,
    "role": "ui",
    "isElevated": false,
    "settings": { "...": "HubSettings (ui/client only)" },
    "catalog": { "...": "DiscoverySnapshot (ui/client only)" },
    "hardware": { "...": "HardwareInfo or omitted if not yet sampled" },
    "acquireActive": false
  }
  ```

### 2. `ui.open`

Opens `SysHub.UI.exe` if absent, activates the existing window with `AllowSetForegroundWindow`, or queues `target` if the UI is `Starting`, `Reconnecting`, or `Closing`.

- **Allowed roles**: `activator`, `ui`, `client`.
- **Request `data`**: `{"target": "home"}` (`target` optional `string`, e.g. `"home"`, `"all"`, `"monitor"`, `"settings"`, `"tour"`, or tool ID).
- **Reply `data`**: `{}`.

### 3. `app.quit`

Initiates ordered Runner shutdown, stops Live Monitor, cancels inline runs, and broadcasts `app.quitting` (`reason: "ipc_quit"`).

- **Allowed roles**: `activator`, `ui`, `client`.
- **Request `data`**: `{}`.
- **Reply `data`**: `{}`.

### 4. `ui.ready`

Notifies Runner that `MainWindow` is created and subscribed to events. Transitions UI state to `Connected`, stores `hwnd` for UAC dialog ownership, and flushes any queued `pending_open_target` via `ui.activate`.

- **Allowed roles**: `ui`, `client`.
- **Request `data`**: `{"hwnd": 197184}` (`hwnd` optional `i64`).
- **Reply `data`**: `{}`.

### 5. `ui.closing`

Notifies Runner that the UI window is closing intentionally. Transitions UI state to `Closing`, stops `MonitorEngine`, cancels active inline CLI runs, and allows any in-progress WinGet `acquire` operation to continue.

- **Allowed roles**: `ui`, `client`.
- **Request `data`**: `{"reason": "user_close"}` (`reason` optional `string`).
- **Reply `data`**: `{}`.

### 6. `settings.patch`

Re-reads `settings.json`, applies a partial patch, writes atomically to disk, triggers dependent updates, and broadcasts `settings.changed`.

- **Allowed roles**: `ui`, `client`.
- **Request `data`** (`SettingsPatch`, all fields optional; accepts camelCase or legacy PascalCase aliases):
  ```json
  {
    "theme": "Dark",
    "backdrop": "MicaAlt",
    "autoAcceptEula": true,
    "defaultRunElevated": false,
    "preferWindowsTerminal": true,
    "minimizeToTray": false,
    "customToolsDirectory": "",
    "pinnedToolIds": ["procexp", "Procmon"],
    "recentToolIds": ["pslist"]
  }
  ```
- **Side effects**:
  - Changing `customToolsDirectory` rescans discovery and broadcasts `catalog.changed`.
  - Changing `autoAcceptEula` updates `MonitorEngine` config.
  - Changing `pinnedToolIds` updates `isPinned` flags in the snapshot and refreshes the Win32 tray menu.
- **Reply `data`**: Full updated `HubSettings` object. On the C# client (`Models/HubSettings.cs`), `Theme` and `Backdrop` remain wire JSON strings for unknown-value safety, while `[JsonIgnore]` typed accessors `ThemePreference` (`AppThemePreference`: `Default`, `Light`, `Dark`) and `BackdropPreference` (`AppBackdropPreference`: `MicaAlt`, `Mica`, `Acrylic`) reject numeric or invalid strings and fall back to `Default` / `MicaAlt`.

### 7. `pin.set`

Pins or unpins a single tool in `settings.json`, updates the tray menu, and broadcasts `settings.changed` (without broadcasting `catalog.changed` so UI sidebar state remains stable).

- **Allowed roles**: `ui`, `client`.
- **Request `data`**: `{"toolId": "procexp", "pinned": true}`.
- **Reply `data`**: Full updated `HubSettings` object.

### 8. `tools.rescan`

Re-runs Sysinternals discovery, clears cached `last_hardware`, updates the tray menu and `MonitorEngine` paths, and broadcasts `catalog.changed`.

- **Allowed roles**: `ui`, `client`.
- **Request `data`**: `{}`.
- **Reply `data`**: Full `DiscoverySnapshot` (`installInfo`, `categories`, `tools`).

### 9. `tool.launch`

Launches a cataloged Sysinternals tool asynchronously on a per-call STA thread via `ShellExecuteExW` (detached from `cli_root` and `ui_job`). Performs one automatic discovery rescan if the cached executable path is stale.

- **Allowed roles**: `ui`, `client`.
- **Request `data`**:
  ```json
  {"toolId": "procexp", "elevated": false, "arguments": "", "forceTerminal": false}
  ```
  - `toolId` (`string`, required): Catalog ID (Runner never accepts raw executable paths).
  - `elevated` (`bool`, optional): Overrides `settings.defaultRunElevated`.
  - `arguments` (`string`, optional): Extra arguments; `%VAR%` environment variables are expanded and `-accepteula` is prepended when `autoAcceptEula` is `true` and `skipEula` is `false`.
  - `forceTerminal` (`bool`, optional): Forces launch inside Windows Terminal (`wt.exe`) or `cmd.exe /d /k`. Non-GUI tools (except `regjump`) also launch in a terminal.
- **Side effects on success**: Records `toolId` in `recentToolIds` (max 12), broadcasts `settings.changed`, and broadcasts `tool.launched`.
- **Reply `data`**: `{"toolId": "procexp", "message": "Launched Process Explorer."}`.

### 10. `shell.open`

Opens one of seven strictly allowlisted Explorer or web targets asynchronously via STA `ShellExecuteExW`. Never accepts arbitrary URLs or filesystem paths from clients.

- **Allowed roles**: `ui`, `client`.
- **Request `data`**: `{"target": "tool_docs", "toolId": "procexp"}`.
- **Supported `target` values**:
  - `"tools_folder"`: Opens `installInfo.toolsDirectory` in `explorer.exe`.
  - `"tool_folder"` (requires `toolId`): Selects the tool executable in `explorer.exe /select,"<path>"`.
  - `"tool_docs"` (requires `toolId`): Opens `tool.docsUrl` (`https://learn.microsoft.com/en-us/sysinternals/downloads/<slug>`).
  - `"sysinternals_license"`: Opens `https://learn.microsoft.com/en-us/sysinternals/license-terms`.
  - `"sysinternals_docs"`: Opens `https://learn.microsoft.com/en-us/sysinternals/`.
  - `"microsoft_store"`: Opens `ms-windows-store://pdp/?productid=9P7KNL5RWT25` (with fallback to `https://apps.microsoft.com/detail/9P7KNL5RWT25`).
  - `"github_repo"`: Opens `https://github.com/tretuttle/SysHub`.
- **Reply `data`**: `{"message": "..."}`.

### 11. `run.start`

Starts a supervised inline CLI execution inside `cli_root` + per-run `run_job`, streaming decoded output in 50 ms / 16 KiB batches via `run.output` and concluding with a single `run.exit`. Arbitrary inline runs have no hard timeout.

- **Allowed roles**: `ui`, `client`.
- **Request `data`**:
  ```json
  {"runId": "detail-1", "toolId": "PsInfo", "arguments": "-nobanner"}
  ```
  - `runId` (`string`, optional): If omitted or empty, Runner generates `run-<seq>`. If supplied, must be 1 to 64 ASCII characters matching `[A-Za-z0-9_-]`.
  - `toolId` (`string`, required): Must resolve to an installed CLI tool (`isGui == false`).
  - `arguments` (`string`, optional): CLI arguments (`%VAR%` expanded).
- **Special cases**:
  - Rejects GUI tools with `bad_request`.
  - Rejects duplicate active `runId` with `busy` until its `run.exit` has been queued.
  - Rejects unaccepted tools when `autoAcceptEula == false` with `eula_required`.
  - `regjump` without `-?`/`/?` launches detached via `ShellExecuteExW` so `regedit.exe` is not killed by `run_job`.
  - Intentionally does not broadcast `tool.launched`.
- **Reply `data`**: `{"runId": "detail-1"}`.

### 12. `run.cancel`

Cancels an active inline CLI run by purging unsent `run.output` frames for `runId` and signaling `CancelSignal`, which terminates `run_job`. The run still emits one terminal `run.exit` with `cancelled: true`.

- **Allowed roles**: `ui`, `client`.
- **Request `data`**: `{"runId": "detail-1"}`.
- **Reply `data`**: `{"cancelled": true}` (`false` if `runId` is not active).

### 13. `monitor.set`

Sets the active Live Monitor section and pause state on `MonitorEngine`. Stopping, pausing, or switching sections cancels any in-flight sampler immediately.

- **Allowed roles**: `ui`, `client`.
- **Request `data`**: `{"section": "processes", "paused": false}`.
  - `section`: `"none"`, `"processes"`, `"connections"`, or `null` (treated as `"none"`).
  - `paused` (`bool`, optional, default `false`).
- **Reply `data`**: `{}`.

### 14. `monitor.refresh`

Triggers an immediate Live Monitor sample. When paused, runs exactly one sample on the active section and returns to the paused wait state without resuming continuous polling.

- **Allowed roles**: `ui`, `client`.
- **Request `data`**: `{}`.
- **Reply `data`**: `{}`.

### 15. `monitor.inspect`

Inspects a local process off the actor and monitor threads using `[cli_root]` + `CREATE_SUSPENDED` + fresh per-facet nested `run_job`s tracked by the session `CancelSignal` (avoiding Windows Desktop AppX container `0xC0070005` / `err=5` job conflicts on Store MSIX binaries). Runs `classify_process` preflight before spawning requested Sysinternals CLIs (`sigcheck`, `Listdlls`, `handle`).

- **Allowed roles**: `ui`, `client`.
- **Request `data`**:
  ```json
  {
    "sessionId": 4,
    "pid": 12340,
    "gen": 1,
    "facets": ["overview", "signature"],
    "maxHandleRows": 4000
  }
  ```
  - `sessionId` (`u64`, required, must be `> 0`): Monotonic client session identifier echoed in the reply for stale-reply discard and cancellation.
  - `pid` (`u32`, required, `> 0`): Target process ID (`pid == 0` returns top-level `invalid_pid`).
  - `gen` (`u32`, optional, default `0`): Process generation counter echoed in the reply.
  - `facets` (`string[]`, optional): Any subset of `"overview"`, `"signature"`, `"dlls"`, `"handles"`. Defaults to `["overview", "signature"]` when omitted or empty.
  - `maxHandleRows` (`usize`, optional): Clamped strictly to `1..=4000` (`MAX_HANDLE_ROWS = 4000`).
- **Reply `data`** (`MonitorInspectReply`):
  ```json
  {
    "sessionId": 4,
    "pid": 12340,
    "gen": 1,
    "processState": "alive",
    "isProtected": false,
    "imagePath": "C:\\Windows\\System32\\notepad.exe",
    "overview": {
      "imagePath": "C:\\Windows\\System32\\notepad.exe",
      "commandLine": "\"C:\\Windows\\System32\\notepad.exe\"",
      "isProtected": false
    },
    "signature": {
      "status": "ready",
      "verified": "Signed",
      "isSigned": true,
      "date": "2026-01-15",
      "publisher": "Microsoft Windows",
      "company": "Microsoft Corporation",
      "description": "Notepad",
      "product": "Microsoft Windows Operating System",
      "productVersion": "10.0.26100.1",
      "fileVersion": "10.0.26100.1",
      "machineType": "64-bit"
    },
    "dlls": {
      "status": "ready",
      "commandLine": "\"C:\\Windows\\System32\\notepad.exe\"",
      "totalCount": 42,
      "rows": [
        {"baseAddress": "0x00007ffbc7350000", "sizeBytes": 2539520, "sizeHex": "0x26c000", "path": "C:\\Windows\\SYSTEM32\\ntdll.dll"}
      ]
    },
    "handles": {
      "status": "truncated_ready",
      "totalCount": 5120,
      "returnedCount": 4000,
      "truncated": true,
      "typeCounts": {"File": 180, "Key": 410},
      "rows": [
        {"handle": "0x4C", "type": "File", "shareFlags": "RW-", "access": "0x0012019F", "name": "C:\\Users\\demo\\notes.txt"}
      ]
    },
    "cliCommands": {
      "signature": "sigcheck.exe -nobanner -accepteula -q -c -utf8 \"C:\\Windows\\System32\\notepad.exe\"",
      "dlls": "Listdlls.exe 12340 -nobanner -accepteula",
      "handles": "handle.exe -a -g -v -p 12340 -nobanner -accepteula",
      "kill": "pskill.exe -nobanner -accepteula 12340",
      "killTree": "pskill.exe -t -nobanner -accepteula 12340"
    }
  }
  ```
  - `processState`: `"alive"`, `"exited"`, or `"access_denied"`.
  - Per-facet `status`: `"ready"`, `"truncated_ready"`, `"access_denied"`, `"exited"`, `"missing_tool"`, `"eula_required"`, `"timeout"`, `"parse_error"`, or `"error"`.
  - Per-facet `errorCode` (present when `status` is non-ready): `"process_exited"`, `"access_denied"`, `"missing_tool"`, `"eula_required"`, `"timeout"`, `"parse_error"`, `"session_cancelled"`, or `"error"`.
- **Top-level errors**: `bad_request` (`sessionId == 0`, unknown facet, or NUL byte), `invalid_pid` (`pid == 0`), `session_cancelled`.

### 16. `monitor.inspect.cancel`

Cancels one active `monitor.inspect` session or all active inspection sessions, immediately triggering `CancelSignal` to terminate every active per-facet nested `run_job` and its child CLI tree.

- **Allowed roles**: `ui`, `client`.
- **Request `data`**: `{"sessionId": 4}` (or `{}` / `null` to cancel all active inspect sessions).
- **Reply `data`**: `{"cancelled": true}` (`false` if no matching session was active).

### 17. `monitor.kill`

Terminates a local non-protected process (or process tree) via `pskill.exe [-t] -nobanner [-accepteula] <pid>` with a 15-second timeout. Never accepts remote computer names.

- **Allowed roles**: `ui`, `client`.
- **Request `data`**: `{"pid": 12340, "tree": false, "confirmed": true}`.
  - `confirmed` must be `true`; otherwise Runner rejects immediately with `bad_request`.
  - Rejects `pid == 0` with `invalid_pid`, `{4, runner_pid, ui_pid}` with `protected_pid`, and (when `tree == true`) any ancestor PID of `runner_pid` or `ui_pid` with `protected_pid`.
- **Reply `data`** (`MonitorKillReply`):
  ```json
  {"pid": 12340, "tree": false, "exitCode": 0, "cliCommand": "pskill.exe -nobanner -accepteula 12340", "message": "Terminated process PID 12340."}
  ```
- **Top-level errors**: `bad_request`, `invalid_pid`, `protected_pid`, `process_exited`, `access_denied`, `missing_tool`, `eula_required`, `timeout`, `session_cancelled`, `kill_failed`.

### 18. `acquire.start`

Starts an official WinGet installation or upgrade of Microsoft Sysinternals Suite inside `cli_root` (15-minute timeout). Streams `acquire.output`, rescans discovery on completion, and emits `acquire.exit`. Only one acquisition may run at a time.

- **Allowed roles**: `ui`, `client`.
- **Request `data`**: `{"edition": "auto", "upgrade": false}` (or `null` for defaults).
  - `edition`: `"auto"` (default), `"store"` / `"msstore"`, or `"portable"` / `"winget"`.
  - `upgrade` (`bool`, optional, default `false`).
- **Reply `data`**: `{}`.

### 19. `acquire.cancel`

Signals cancellation of an active WinGet acquisition.

- **Allowed roles**: `ui`, `client`.
- **Request `data`**: `{}`.
- **Reply `data`**: `{"cancelled": true}` (`false` if no acquisition is active).

## Outbound Events

Events broadcast only to authenticated `ui` and `client` connections (never to `activator`).

| Event `type` | Queue Lane | Payload Schema (`data`) |
| --- | --- | --- |
| `settings.changed` | Control FIFO | Full `HubSettings` object |
| `catalog.changed` | Control FIFO | Full `DiscoverySnapshot` (`installInfo`, `categories`, `tools`) |
| `tool.launched` | Control FIFO | `{ toolId, displayName, message }` (detached launches only) |
| `run.output` | Stream FIFO (1 MiB cap) | `{ runId, seq, stream: "stdout"\|"stderr", text }` (`seq` starts at 1) |
| `run.exit` | StreamExit FIFO | `{ runId, exitCode, timedOut, cancelled, durationMs }` |
| `acquire.output` | Stream FIFO (1 MiB cap) | `{ seq, stream: "stdout"\|"stderr", text }` (`seq` starts at 1) |
| `acquire.exit` | StreamExit FIFO | `{ exitCode, timedOut, cancelled, installed, message }` |
| `monitor.hardware` | Control FIFO | `{ physicalMemoryMb?, physicalMemoryGb?, logicalCores?, processorModel }` |
| `monitor.processes` | Latest-wins slot | `{ timestamp, systemCpuPercent?, totalPrivateGb, privateMemoryPercent?, physicalMemoryGb?, sampleDurationMs, intervalMs, treeRefreshed, topPrivateConsumers: [{ label, valueMb }], rows: [ProcessMonitorRow] }` |
| `monitor.endpoints` | Latest-wins slot | `{ timestamp, totalRawRows, ipv4RawRows, ipv6RawRows, sampleDurationMs, intervalMs, rows: [EndpointRow] }` |
| `monitor.status` | Control FIFO | `{ state: MonitorStatusState ("ok"\|"paused"\|"missing_tool"\|"eula_required"\|"error"), section?: MonitorStatusSection ("processes"\|"connections"), tool?, message }` (`pslist -t` partial warnings set `tool: "pslist -t"`) |
| `ui.activate` | Control FIFO | `{ target? }` (sent immediately after `AllowSetForegroundWindow(uiPid)`) |
| `app.quitting` | Control FIFO | `{ reason }` (`tray_exit`, `system_shutdown`, `ipc_quit`, `ui_closed`, or `headless_demo_done`) |

### C# DTO Parity with Rust `protocol.rs`

`Services/RunnerProtocol.cs` mirrors all Rust wire payloads in full, including the six additive parity field groups:

- `RunnerHelloReply.Role`
- `RunnerToolLaunchedEvent.ToolId`, `Message`
- `RunnerAcquireOutputEvent.Seq`
- `RunnerProcessRowDto.ElapsedSeconds`
- `RunnerMonitorProcessesEvent.SampleDurationMs`, `IntervalMs`, `TreeRefreshed`
- `RunnerMonitorEndpointsEvent.Timestamp`, `Ipv4RawRows`

### `ProcessMonitorRow` Fields

`pid` (`u32`), `gen` (`u32`, increments on PID reuse), `parentPid` (`u32 | null`), `depth` (`u32`), `name` (`string`), `priority` (`i32`), `threads` (`u32`), `handles` (`u32`), `privateKb` (`u64`), `workingSetKb` (`u64 | null`), `cpuPercent` (`f64 | null`), `cpuSeconds` (`f64`), `cpuTime` (`string`), `elapsedSeconds` (`f64`).

### `EndpointRow` Fields

`key` (`string`, `protocol|lower(processName)|pid|state|localAddress|remoteAddress`), `protocol` (`TCP`, `UDP`, `TCPV6`, `UDPV6`), `processName` (`string`), `pid` (`u32`), `state` (`string`; `"*"` or empty maps to `"UDP"` for UDP protocols or `U+2014` for TCP), `localAddress` (`string`), `remoteAddress` (`string`), `count` (`u32`).

## Error Codes

### Runner Wire Error Codes

| Error `code` | Emitted By | Closes Pipe | Meaning |
| --- | --- | --- | --- |
| `hello_timeout` | `pipe.rs` (`re: 0`) | Yes | Client did not complete `hello` within 5 seconds |
| `invalid_json` | `pipe.rs` (`re: 0`) | Yes | Inbound line is invalid UTF-8, invalid JSON, or missing `id`/`type` |
| `frame_too_large` | `pipe.rs` (`re: 0`), `core.rs` | Yes (inbound) / No (outbound) | Inbound line exceeded 64 KiB or outbound reply exceeded 4 MiB |
| `protocol_mismatch` | `core.rs` (`hello`) | No (UI treats as fatal) | `hello.protocolVersion` does not equal `1` |
| `unauthorized_role` | `core.rs` (`hello`) | No (UI treats as fatal) | Non-spawned PID requested `"ui"`, `"client"` requested without `--no-ui`, or unknown role |
| `unauthenticated` | `core.rs` | No | Request sent before `hello` completed |
| `forbidden` | `core.rs` | No | `activator` role called a `ui`-only RPC method |
| `disconnected` | `core.rs` | No | Client record already removed during dispatch |
| `quitting` | `core.rs` | No | Runner is shutting down (secondary activators wait and retry or take over mutex) |
| `bad_request` | `core.rs` | No | Malformed payload, invalid `runId`, GUI tool in `run.start`, unknown `acquire.start` edition, embedded NUL byte, or invalid settings enum |
| `unknown_type` | `core.rs` | No | Unrecognized RPC method `type` |
| `settings_error` | `core.rs` | No | Atomic disk write or path safety check failed for `settings.patch` or `pin.set` |
| `ui_open_failed` | `core.rs` (`ui.open`) | No | Failed to locate or spawn `SysHub.UI.exe` |
| `launch_failed` | `launch.rs` / `core.rs` (`tool.launch`) | No | Unknown/missing tool or `ShellExecuteExW` error |
| `untrusted_elevation_path` | `launch.rs` / `core.rs` (`tool.launch`) | No | Unelevated `runas` target is outside admin-protected `Program Files` roots |
| `uac_cancelled` | `launch.rs` / `core.rs` | No | User dismissed the UAC consent prompt (`ERROR_CANCELLED`) |
| `shell_open_failed` | `launch.rs` / `core.rs` (`shell.open`) | No | Unsupported target name, missing path/tool, or `ShellExecuteExW` error |
| `eula_required` | `core.rs` / `inspect.rs` | No | `autoAcceptEula` is `false` and the tool's Sysinternals EULA is not accepted in `HKCU\Software\Sysinternals` |
| `invalid_pid` | `core.rs` / `inspect.rs` (`monitor.inspect`, `monitor.kill`) | No | Target PID is `0` (System Idle Process) |
| `protected_pid` | `core.rs` / `inspect.rs` (`monitor.kill`) | No | Refused termination of protected PID (`{4, runner_pid, ui_pid}`, or any ancestor of `runner_pid`/`ui_pid` when `tree == true`) |
| `process_exited` | `inspect.rs` (`monitor.kill`, facet error) | No | Target process already exited before or during operation |
| `access_denied` | `inspect.rs` (`monitor.kill`, facet error) | No | Insufficient privileges to open or terminate target process |
| `missing_tool` | `inspect.rs` (`monitor.kill`, facet error) | No | Required Sysinternals CLI (`sigcheck`, `Listdlls`, `handle`, or `pskill`) not installed |
| `timeout` | `inspect.rs` (`monitor.kill`, facet error) | No | Inspection or termination CLI exceeded its timeout |
| `parse_error` | `inspect.rs` (facet error) | No | Inspection CLI output did not match expected headers or row format |
| `session_cancelled` | `core.rs` / `inspect.rs` (`monitor.inspect`, `monitor.kill`) | No | Inspection session was cancelled by `monitor.inspect.cancel`, disconnect, or shutdown |
| `kill_failed` | `core.rs` / `inspect.rs` (`monitor.kill`) | No | `pskill.exe` failed to spawn or returned a non-zero exit code |
| `busy` | `core.rs` (`run.start`, `acquire.start`) | No | Duplicate active `runId` or concurrent acquisition already running |
| `run_failed` | `core.rs` (`run.start`) | No | Unknown/missing CLI executable or failure spawning run thread/process |
| `acquire_failed` | `core.rs` (`acquire.start`) | No | Failure creating cancel event or spawning acquire thread |
| `error` | `core.rs` / `inspect.rs` | No | Generic internal job-creation or facet execution error |

### Client-Synthesized Local Error Codes (`RunnerClient.cs`, `ToolLauncherService.cs`, `ProcessInspectorService.cs`)

When a request fails locally without a server reply, the C# client synthesizes an error code:

- `RunnerClient`: `disposed`, `disconnected`, `timeout`, `io_error`, `unauthorized`, `frame_too_large` (local 64 KiB outbound guard without dropping the pipe).
- `ToolLauncherService`: `cancel_unconfirmed` (`InlineRunState.CancelUnconfirmed`, `Cancelled = false` when the 2 s cancel grace expires without `run.exit`), `disconnected` (`InlineRunState.OutcomeUnknown`, `Cancelled = false` on connection loss), and `cancelled` (pre-cancelled `CancellationToken` before sending `run.start`).
- `ProcessInspectorService`: `invalid_state` (kill attempted when inspector is not in `Ready`).
