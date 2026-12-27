# SysHub IPC protocol

`SysHub.exe` (the Runner) and `SysHub.UI.exe` (the client) communicate over a local Win32 named pipe. Each message is one JSON object on one line (NDJSON). The protocol version is `1`.

The protocol has 19 RPC methods and 14 events. The implementation is in `native/syshub-runner/src/protocol.rs`, `pipe.rs`, and `core.rs` for the Runner, and in `Services/RunnerProtocol.cs` and `Services/RunnerClient.cs` for the client.

## Pipe

| Property | Value |
| --- | --- |
| Name | `\\.\pipe\SysHub.v1.<userSid>.s<sessionId>.<medium\|high>` |
| Name with `--instance <name>` | `\\.\pipe\SysHub.v1.<userSid>.s<sessionId>.<medium\|high>.<instance>` |
| Mode | Duplex, overlapped, byte stream, `PIPE_REJECT_REMOTE_CLIENTS`, unlimited instances |
| Kernel buffers | 64 KiB in each direction |
| First instance | `FILE_FLAG_FIRST_PIPE_INSTANCE` |

- `<userSid>` is the string SID of the current user.
- `<sessionId>` is the Windows session ID.
- `<medium|high>` is `high` when the Runner is elevated and `medium` otherwise.
- `<instance>` keeps only ASCII letters, digits, `-`, and `_`.

The Runner starts the client with these arguments:

```text
SysHub.UI.exe --pipe "<pipe name>" --runner-pid <pid> [--open-target "<target>"] [--headless-demo <mode> <outPath>]
```

## Framing

A frame is one UTF-8 JSON object followed by `\n`. Readers remove an optional `\r` before the line break and ignore empty lines. Property names use `camelCase`.

### Request

```json
{"id": 12, "type": "settings.patch", "data": {"theme": "Dark"}}
```

- `id` (`u64`) identifies the request. The reply repeats it in `re`.
- `type` (`string`) is the method name.
- `data` (`object`) is the payload. Send `{}` when a method needs no fields. Without `data`, `hello`, `settings.patch`, `pin.set`, `tool.launch`, `shell.open`, `run.start`, `run.cancel`, `monitor.set`, `monitor.inspect`, and `monitor.kill` fail with `bad_request`.

### Reply

```json
{"re": 12, "ok": true, "data": {}}
```

```json
{"re": 12, "ok": false, "error": {"code": "bad_request", "message": "Invalid runId"}}
```

When the Runner rejects a frame before it can read a request `id`, `re` is `0`.

### Event

```json
{"type": "tool.launched", "data": {"toolId": "procexp", "displayName": "Process Explorer", "message": "Launched Process Explorer."}}
```

## Limits and timeouts

### Runner

| Limit | Value | Constant | When it is exceeded |
| --- | --- | --- | --- |
| Request size | 65,536 bytes | `MAX_INBOUND_LINE_BYTES` | Sends `frame_too_large` and disconnects |
| Reply or event size, with the line break | 4,194,304 bytes | `MAX_OUTBOUND_FRAME_BYTES` | Replaces a reply with a `frame_too_large` error. Drops an event. |
| Time to complete `hello` | 5 s | `HELLO_HANDSHAKE_TIMEOUT` | Sends `hello_timeout` and disconnects |
| One blocked write | 10 s | `STALLED_WRITE_TIMEOUT_MS` | Disconnects |
| Flush before a disconnect | 1.5 s | `FLUSH_BEFORE_DISCONNECT_TIMEOUT` | Cancels the flush and disconnects |
| `sigcheck`, `Listdlls`, `handle`, `pskill` | 15 s and 15 s for the copy of the file, 30 s, 60 s, 15 s | `SIGCHECK_TIMEOUT`, `LISTDLLS_TIMEOUT`, `HANDLE_TIMEOUT`, `PSKILL_TIMEOUT` | Ends the tool and reports `timeout` |
| `pslist`, `tcpvcon`, `PsInfo` | 15 s, 10 s, 10 s | `PSLIST_TIMEOUT`, `TCPVCON_TIMEOUT`, `PSINFO_TIMEOUT` | Ends the tool and sends `monitor.status` with `state` `error` |
| Time between Live Monitor samples | 2 s | `NORMAL_INTERVAL` | After a sample that took more than 1 s, 5 s (`BACKOFF_INTERVAL`). After a first process sample that succeeded within 1 s, 400 ms (`QUICK_FOLLOWUP_DELAY`). |
| Client start, up to `ui.ready` | 15 s | `UI_STARTING_TIMEOUT` | The next `ui.open` ends the client and starts a new one. While the Runner itself is still starting, it does this without a request. |
| Client reconnect, client exit after `ui.closing` | 5 s, 5 s | `UI_RECONNECT_TIMEOUT`, `UI_CLOSING_TIMEOUT` | The next `ui.open` ends the client and starts a new one |
| Client exit after `app.quitting` | 3 s | `QUIT_UI_GRACE_PERIOD` | Ends the client |

### Client

| Limit | Value | Constant | When it is exceeded |
| --- | --- | --- | --- |
| Request size | 65,536 bytes | `MaxClientToRunnerFrameBytes` | Fails the request with `frame_too_large` without sending it |
| Inbound frame size, without the line break | 4,194,304 bytes | `MaxRunnerToClientFrameBytes` | Closes the pipe |
| Reply to most requests, and to `hello` | 10 s | `DefaultRequestTimeout`, `HelloTimeout` | Fails the request with `timeout` |
| Reply to `tool.launch` and `shell.open` | 90 s | `ShellExecRequestTimeout` | The same. The value leaves time for a UAC prompt. |
| Reply to `monitor.inspect` | 75 s | `InspectRequestTimeout` | The same |
| Reply to `monitor.kill` | 20 s | `KillRequestTimeout` | The same |
| Reply to the `monitor.inspect` after an unclear `monitor.kill` | 5 s | `KillCheckRequestTimeout` | The result stays unknown |
| Reply to `settings.patch` with a new `customToolsDirectory` | 5 min | `ToolsFolderSaveTimeout` | Waits for the next settings from the Runner, which show whether the folder was saved. The Runner reads the whole folder before it replies. |
| Reply to `tools.rescan` | None | `Timeout.InfiniteTimeSpan` | The client waits until the Runner replies or the connection is lost. A scan of a network folder can take minutes. |
| Reply to `ui.closing` and `app.quit` | 1.5 s | `LifecycleRequestTimeout` | Continues to close |
| Malformed frames in a row | 5 | `MaxConsecutiveParseFailures` | Closes the pipe |

A reply timeout fails that request only. The pipe stays open unless the write itself was interrupted.

### Connecting and reconnecting

The client makes up to four attempts to connect at startup and waits 150, 300, and 500 ms between them. After a lost connection it retries after 250, 500, 1,000, and then every 2,000 ms, for as long as the Runner process exists. Each attempt waits up to 5 seconds for the pipe. The client holds a handle to the Runner process, so a reused process ID cannot look like a live Runner.

After a successful reconnect the client sends `hello`, `ui.ready`, and the last confirmed `monitor.set`. `RunnerClient` handles the `hello` reply before it reads the next frame, so a snapshot never replaces a newer event. It increments `ConnectionEpoch` for each connection and discards callbacks that belong to an earlier one.

`protocol_mismatch`, `unauthorized_role`, and a wrong server process ID are permanent. The client does not retry after them.

## Send order

Each connection has one writer thread in the Runner. The thread sends the first available frame from these queues, in this order:

1. **Control.** Replies and all events that the other queues do not hold.
2. **Stream.** `run.output`, `acquire.output`, `run.exit`, and `acquire.exit`, in the order they were produced. The queue holds up to 1 MiB of output. When it is full, the Runner reads up to about 2 MiB more from the tool, and then stops reading until the client catches up. No output is dropped, and an exit event always follows the output of its run. `run.cancel` removes the unsent `run.output` frames of that run.
3. **Latest process sample.** One `monitor.processes` frame. A newer sample replaces an unsent one.
4. **Latest endpoint sample.** One `monitor.endpoints` frame, with the same rule.

## Roles

A connection must send `hello` first. The `role` field selects what the connection may do.

| Role | Who can use it | Methods | Receives state and events |
| --- | --- | --- | --- |
| `activator` (default) | Any process that can open the pipe. A second `SysHub.exe` uses it. | `hello`, `ui.open`, `app.quit` | No |
| `ui` | Only the `SysHub.UI.exe` process that this Runner started, checked by process ID | All | Yes |
| `client` | Any process that can open the pipe, only when the Runner was started with `--no-ui` | All | Yes |

[SECURITY.md](SECURITY.md) describes who can open the pipe.

## Methods

Every method below requires the `ui` or `client` role unless it says otherwise. A method without a listed reply returns `{}`.

### `hello`

Authenticates the connection. Allowed for every role, before any other method.

```json
{"role": "ui", "protocolVersion": 1, "version": "1.0.0"}
```

- `role` (`string`, optional): `ui`, `activator`, or `client`. The default is `activator`.
- `protocolVersion` (`u32`, optional): Must be `1` when present.
- `version`: The client sends its version here. The Runner ignores it.

Reply:

```json
{
	"protocolVersion": 1,
	"runnerPid": 12340,
	"role": "ui",
	"isElevated": false,
	"settings": {},
	"catalog": {},
	"hardware": {},
	"acquireActive": false
}
```

`settings`, `catalog`, `hardware`, and `acquireActive` are present for the `ui` and `client` roles only. `hardware` is absent until Live Monitor has run `PsInfo` for the `processes` section. A rescan clears it until `PsInfo` runs again.

### `ui.open`

Opens the window, or brings the existing window to the front. Also allowed for `activator`.

- `target` (`string`, optional): What to show. Examples are `home`, `all`, `monitor`, `settings`, `cat:<category key>`, and `tool:<tool ID>`.

If the client is still starting, reconnecting, or closing, the Runner keeps the target and delivers it when the client is ready. With `--no-ui`, the Runner broadcasts `ui.activate` instead of starting a client.

### `app.quit`

Starts the Runner shutdown. Also allowed for `activator`.

### `ui.ready`

Reports that the window exists and handles events.

- `hwnd` (`i64`, optional): The window handle. The Runner uses it as the owner of UAC prompts.

The Runner answers with a `ui.activate` event if it has a waiting target.

### `ui.closing`

Reports that the user is closing the window. The Runner stops Live Monitor and cancels inline runs and inspections. A `winget` operation continues.

- `reason` (`string`, optional)

### `settings.patch`

Reads `settings.json` again, applies the given fields, writes the file atomically, and broadcasts `settings.changed`.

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

- All fields are optional. PascalCase names from older settings files are also accepted.
- `theme` is `Default`, `Light`, or `Dark`. `backdrop` is `MicaAlt`, `Mica`, or `Acrylic`. Other values fail with `bad_request`.
- A new `customToolsDirectory` starts a rescan and a `catalog.changed` event.
- A new `autoAcceptEula` applies to the next Live Monitor sample.
- New `pinnedToolIds` update the tray menu.

Reply: the complete settings object.

### `pin.set`

Pins or unpins one tool, updates the tray menu, and broadcasts `settings.changed`.

```json
{"toolId": "procexp", "pinned": true}
```

Reply: the complete settings object.

### `tools.rescan`

Runs discovery again and broadcasts `catalog.changed`.

Reply: the `DiscoverySnapshot`, with `installInfo`, `categories`, `tools`, and `restartAsAdministrator`.

### `tool.launch`

Starts a tool with `ShellExecuteExW`, outside the Runner's Job Objects. If the stored path no longer exists, the Runner rescans once.

```json
{"toolId": "procexp", "elevated": false, "arguments": "", "forceTerminal": false}
```

- `toolId` (`string`): A catalog ID. The Runner does not accept a path.
- `elevated` (`bool`, optional): Replaces `defaultRunElevated` for this launch.
- `arguments` (`string`, optional): Environment variables such as `%TEMP%` are expanded. An elevated Runner has [fewer variables](SECURITY.md#environment-variables-of-an-elevated-runner). The Runner adds `-accepteula` when `autoAcceptEula` is `true` and the tool accepts that switch. For a terminal, the Runner then escapes the arguments for `cmd.exe`, so they reach the tool as text. A terminal without administrator rights has [one exception](SECURITY.md#input-validation) for variables. A NUL character in the arguments always fails with `bad_request`. The request fails with `launch_failed` if a line break or another control character, except a tab, is inside the arguments for a terminal. It also fails if the command line for `cmd.exe` has more than 8,191 UTF-16 units. For a terminal that runs as administrator, it also fails if [text between two percent signs](SECURITY.md#terminals-that-run-as-administrator), such as `%CD%`, is left after the expansion.
- `forceTerminal` (`bool`, optional): Runs the tool in Windows Terminal, or in Command Prompt when Windows Terminal is not available or not preferred. A terminal that runs as administrator is always Command Prompt. CLI tools always use a terminal, except `regjump`.

On success the Runner adds the tool to `recentToolIds`, which keeps 12 entries, and broadcasts `settings.changed` and `tool.launched`.

Reply: `{"toolId": "procexp", "message": "Launched Process Explorer."}`

### `shell.open`

Opens one of seven fixed targets. The Runner does not accept a URL or a path.

```json
{"target": "tool_docs", "toolId": "procexp"}
```

| `target` | Opens |
| --- | --- |
| `tools_folder` | The folder that contains the tools |
| `tool_folder` | The folder of `toolId`, with its executable selected |
| `tool_docs` | The Microsoft Learn page of `toolId` |
| `sysinternals_license` | `https://learn.microsoft.com/en-us/sysinternals/license-terms` |
| `sysinternals_docs` | `https://learn.microsoft.com/en-us/sysinternals/` |
| `microsoft_store` | The Store page of the Sysinternals Suite, or its web page if the Store does not open |
| `github_repo` | `https://github.com/tretuttle/SYS-GUI` |

Reply: `{"message": "..."}`

### `run.start`

Runs a CLI tool without a window and streams its output as `run.output` events, followed by one `run.exit`. The Runner sends collected output after 50 ms, or as soon as it holds 16 KiB of text. It reads up to 8 KiB at a time, so one event can be larger than 16 KiB. A run has no time limit. After the tool exits, the Runner waits up to 2 seconds for the rest of the output, and then ends every process that the tool left running.

```json
{"runId": "detail-1", "toolId": "PsInfo", "arguments": "-nobanner"}
```

- `runId` (`string`, optional): 1 to 64 characters from `[A-Za-z0-9_-]`. The Runner creates one when it is absent or empty.
- `toolId` (`string`): An installed CLI tool. A GUI tool fails with `bad_request`.
- `arguments` (`string`, optional): The same rules as `tool.launch`.

A `runId` that is still active fails with `busy`. The method fails with `eula_required` when `autoAcceptEula` is `false`, the arguments do not contain `accepteula`, and the user has not accepted the tool's license.

The Runner adds the tool to `recentToolIds` and broadcasts `settings.changed`, but not `tool.launched`. `regjump` starts Registry Editor and exits, so the Runner starts it outside the Job Objects unless the arguments contain `-?` or `/?`.

Reply: `{"runId": "detail-1"}`. The reply does not wait for the tool to start. If Windows cannot start it, the Runner sends the reason as `run.output` with `stream` `stderr`, and then `run.exit` with `exitCode` `-1`.

### `run.cancel`

Ends an inline run and the processes it started. The run still sends one `run.exit`, with `cancelled` set to `true`. Its `exitCode` is `-1`, unless the tool had already ended.

```json
{"runId": "detail-1"}
```

Reply: `{"cancelled": true}`, or `false` when the run is not active.

### `monitor.set`

Selects what Live Monitor samples. Pausing, stopping, or changing the section cancels the sample in progress.

```json
{"section": "processes", "paused": false}
```

- `section` (`string`, optional): `processes`, `connections`, or `none`. The default is `none`, and `null` means the same.
- `paused` (`bool`, optional): The default is `false`.

### `monitor.refresh`

Takes a sample now. When Live Monitor is paused, it takes one sample and stays paused. When the section is `none`, it does nothing.

### `monitor.inspect`

Reads details of one process.

```json
{
	"sessionId": 4,
	"pid": 12340,
	"gen": 1,
	"facets": ["overview", "signature", "dlls", "handles"],
	"maxHandleRows": 4000
}
```

- `sessionId` (`u64`): Greater than `0`. The reply repeats it, and `monitor.inspect.cancel` uses it.
- `pid` (`u32`): Greater than `0`.
- `gen` (`u32`, optional): The process generation. The reply repeats it.
- `facets` (`string[]`, optional): The default is `["overview", "signature"]`.
- `maxHandleRows` (`usize`, optional): Limited to the range 1 to 4,000.

Reply:

```json
{
	"sessionId": 4,
	"pid": 12340,
	"gen": 1,
	"processState": "alive",
	"isProtected": false,
	"imagePath": "C:\\Windows\\System32\\notepad.exe",
	"startImagePath": "\\Device\\HarddiskVolume3\\Windows\\System32\\notepad.exe",
	"creationTime": "134122031234567890",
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
			{"handle": "0x4C", "type": "File", "shareFlags": "RW-", "access": "0x0012019F", "name": "C:\\Windows\\System32\\en-US\\notepad.exe.mui"}
		]
	},
	"cliCommands": {
		"signature": "sigcheck.exe -nobanner -accepteula -q -c -utf8 \"C:\\Windows\\System32\\notepad.exe\"",
		"dlls": "Listdlls.exe 12340 -nobanner -accepteula",
		"handles": "handle.exe -a -g -v -p 12340 -nobanner -accepteula",
		"kill": "pskill.exe -nobanner -accepteula 12340"
	}
}
```

- The reply contains the requested facets only. `cliCommands` is always present.
- `overview.commandLine` is the command line that Windows reports for the process. It is absent when Windows does not report one.
- `startImagePath` is the path that the program's file had when the process started, in the device form in which Windows keeps it. `imagePath` follows the file when someone renames or moves it, and `startImagePath` does not. It is absent when Windows does not report it, and when the process had exited before the inspection started. When the client opens a process, it compares the file name in this path with the name from the list.
- `creationTime` is the time at which Windows created the process, in units of 100 ns since 1601. It is a string because the number is too large for some JSON readers. Two processes with the same ID never have the same time, so [`monitor.kill`](#monitorkill) uses it to identify the process. It is absent when Windows does not report it, and when the process has exited.
- `processState` is `alive`, `exited`, or `access_denied`. When the process has exited or the Runner cannot open it, the only facet in the reply is the overview, without a path or a command line. If the facet `dlls` or `handles` notices that the process ended during the inspection, `processState` is `exited`, and so is the status of the facet. A facet that Windows refused keeps the status `access_denied`, even when `processState` is `exited`.
- `restriction` says why Windows limits what SysHub can read about the process. It is `kernel` for PID `4`, `protected_process` when Windows reports that it protects the process even from administrators, `elevation_required` when the Runner is not elevated, or `access_denied` when it already is. It is absent when SysHub knows of no limit, and when the process has exited. A process with a `restriction` can still have the `processState` `alive`.
- `signature.runningFileNotConfirmed` is `true` when the reply has a verdict and Windows did not confirm that the process runs the file at `imagePath`. That is the case for an elevated process when the Runner is not elevated, for a protected process, for nearly every Store app, and for a process that ended while the Runner asked. The field is absent from every other reply. For a signed file with this field, the client shows the notice "Signed file, not confirmed for this process" and no check mark. For an unsigned file or a signature that Windows did not confirm, the notice also says that the process may run another file.
- A facet `status` is `ready`, `truncated_ready`, `access_denied`, `exited`, `missing_tool`, `eula_required`, `timeout`, `parse_error`, or `error`. A facet that is not ready also has `errorCode` and `errorMessage`. The `errorCode` for `exited` is `process_exited`. For the other statuses it repeats `status`.

### `monitor.inspect.cancel`

Cancels one inspection session, or all sessions when `sessionId` is absent. The cancelled `monitor.inspect` request fails with `session_cancelled`.

```json
{"sessionId": 4}
```

Reply: `{"cancelled": true}`, or `false` when no session matched.

### `monitor.kill`

Ends a local process, or a process and its descendants when `tree` is `true`.

```json
{"pid": 12340, "creationTime": "134122031234567890", "tree": false, "confirmed": true}
```

- `confirmed` must be `true`. Otherwise the method fails with `bad_request`.
- PID `0` fails with `invalid_pid`.
- PID `4`, the Runner, and the client fail with `protected_pid`. With `tree`, every ancestor of the Runner or the client fails too.
- `creationTime` is the value from the reply to `monitor.inspect`. Without a valid value, the method fails with `missing_creation_time`.

Windows reuses process IDs. So the Runner opens the process, compares its creation time, and keeps it open until the method ends. Windows gives the ID to no other process while it is open. If the time differs, the method fails with `pid_reused` and ends nothing.

The Runner ends a single process with `pskill.exe`. For a tree, it follows the parent IDs from the selected process and ends each process itself. A process belongs to the tree only if it started after its parent, because Windows keeps the ID of a parent that has exited. The Runner ends the selected process first, then its descendants, and then any child that started in the meantime. If Windows refuses access to one of them, the Runner ends the others and the method fails with `access_denied`.

If the client gets `timeout`, or `access_denied` for a tree, it sends `monitor.inspect` with the facet `overview` once and waits up to 5 seconds, to find out whether the selected process is gone.

Reply:

```json
{"pid": 12340, "tree": false, "exitCode": 0, "cliCommand": "pskill.exe -nobanner -accepteula 12340", "message": "Terminated process PID 12340."}
```

For a tree, `cliCommand` is empty, because the Runner starts no tool.

### `acquire.start`

Installs or updates the Sysinternals Suite with `winget`. The Runner streams `acquire.output`, runs discovery again, and sends `acquire.exit`. Each `winget` attempt may take up to 15 minutes.

```json
{"edition": "auto", "upgrade": false}
```

- `edition` (`string`, optional): `auto` (default), `store` or `msstore`, or `portable` or `winget`. With `auto`, an installation tries the Store package first and the WinGet package second. If the suite is already installed, it runs nothing and reports `exitCode` `0` and `installed` `true`. An update with `auto` applies to the installed edition. If no edition is installed, it tries both packages in the same order. For a suite in a local folder it runs nothing and reports `exitCode` `2`, and `message` says to update the folder by hand.
- `upgrade` (`bool`, optional): The default is `false`. When the edition to update is not installed, the Runner installs it.

An elevated Runner installs the WinGet package for all users (`--scope machine`). It does not use a copy in the user's profile and does not count it as installed. If the requested edition exists only as such a copy, an update runs nothing and reports `exitCode` `2`.

An unelevated Runner cannot update a WinGet package that is installed for all users. The update runs nothing and reports `exitCode` `2`, and `message` says to restart SysHub as administrator. An installation with `portable` also runs nothing, but it reports `exitCode` `0`.

Only one operation can run at a time. A second request fails with `busy`.

In `acquire.exit`, `exitCode` is `0` after a success and when nothing had to run, `2` when no usable `winget.exe` was found or SysHub cannot run the update, `-1` after a cancellation, and `-2` after a timeout. It is `1` when `winget` reported success but SysHub cannot find the requested edition. Otherwise it is the exit code of the last `winget` attempt, or `1` when `winget` could not start. `installed` says whether SysHub finds the requested edition. With `auto`, every edition counts.

### `acquire.cancel`

Cancels the active `winget` operation.

Reply: `{"cancelled": true}`, or `false` when none is active.

## Events

The Runner sends events to `ui` and `client` connections. A `?` marks a field that can be `null` or absent.

| Event | Queue | `data` |
| --- | --- | --- |
| `settings.changed` | Control | The complete settings object. Also sent when the Runner finds a changed `settings.json` before it starts a tool. |
| `catalog.changed` | Control | The `DiscoverySnapshot`. Sent after a scan, and again when the check of [starts as administrator](#starts-as-administrator) has ended. |
| `tool.launched` | Control | `string`: `toolId`, `displayName`, `message`. |
| `tool.launch_failed` | Control | `string`: `toolId`, `displayName`, `errorCode`, `message`. Sent when a start from the tray menu fails while a window is open. `toolId` is `tools_folder` when the tools folder did not open. Without a window, the tray icon shows a notification instead. |
| `run.output` | Stream | `string`: `runId`, `stream` (`stdout` or `stderr`), `text`. `u64`: `seq` (starts at 1). |
| `run.exit` | Stream | `string`: `runId`. `i32`: `exitCode`. `bool`: `timedOut`, `cancelled`. `u64`: `durationMs`. |
| `acquire.output` | Stream | `string`: `stream` (`stdout` or `stderr`), `text`. `u64`: `seq` (starts at 1). |
| `acquire.exit` | Stream | `i32`: `exitCode`. `bool`: `timedOut`, `cancelled`, `installed`. `string`: `message`. |
| `monitor.hardware` | Control | `u64`: `physicalMemoryMb?`. `f64`: `physicalMemoryGb?`. `u32`: `logicalCores?`. `string`: `processorModel`. |
| `monitor.processes` | Latest process sample | `string`: `timestamp` (local time, `HH:MM:SS`). `f64`: `systemCpuPercent?`, `totalPrivateGb`, `privateMemoryPercent?`, `physicalMemoryGb?`. `u64`: `sampleDurationMs`, `intervalMs`. `bool`: `treeRefreshed`. Lists: `topPrivateConsumers`, `rows`. |
| `monitor.endpoints` | Latest endpoint sample | `string`: `timestamp`. `usize`: `totalRawRows`, `ipv4RawRows`, `ipv6RawRows`. `u64`: `sampleDurationMs`, `intervalMs`. List: `rows`. |
| `monitor.status` | Control | `string`: `state` (`ok`, `paused`, `missing_tool`, `eula_required`, or `error`), `section?` (`processes` or `connections`), `tool?` (`PsInfo`, `pslist`, `PsList`, `pslist -t`, `tcpvcon`, or `TCPView`), `message`. After a status that names `PsInfo` or `pslist -t`, the process sample can still follow. |
| `ui.activate` | Control | `string`: `target?`. Sent to the client only, except with `--no-ui`. |
| `app.quitting` | Control | `string`: `reason` (`tray_exit`, `system_shutdown`, `ipc_quit`, `ui_closed`, `acquire_completed`, or `headless_demo_done`). |

### Process rows

| Field | Type | Meaning |
| --- | --- | --- |
| `pid` | `u32` | Process ID |
| `gen` | `u32` | Starts at 1. It increases when another process has the process ID in the next sample. After a sample without the process ID, it starts at 1 again. |
| `parentPid` | `u32` or `null` | Parent process, when it is still running |
| `depth` | `u32` | Depth in the process tree |
| `name` | `string` | Process name |
| `priority` | `i32` | Base priority |
| `threads`, `handles` | `u32` | Thread count and handle count |
| `privateKb` | `u64` | Private memory |
| `workingSetKb` | `u64` or `null` | Working set, from the last tree sample |
| `cpuPercent` | `f64` or `null` | Share of all processors since the previous sample |
| `cpuSeconds`, `cpuTime` | `f64`, `string` | Total CPU time |
| `elapsedSeconds` | `f64` | Time since the process started |

`topPrivateConsumers` lists the five process names that use the most private memory. Each entry has a `label` (`string`), which is the name shortened to 10 characters, and `valueMb` (`f64`), which is the total of all processes with that name.

### Endpoint rows

| Field | Type | Meaning |
| --- | --- | --- |
| `key` | `string` | The other fields except `count`, joined with `\|`, with the process name in lowercase |
| `protocol` | `string` | `TCP`, `UDP`, `TCPV6`, or `UDPV6` |
| `processName` | `string` | Process name |
| `pid` | `u32` | Process ID |
| `state` | `string` | Connection state. `UDP` for UDP endpoints. An em dash (U+2014) when `tcpvcon` prints no state for a TCP endpoint. |
| `localAddress`, `remoteAddress` | `string` | Addresses without port numbers |
| `count` | `u32` | Number of identical `tcpvcon` rows |

### Discovery snapshot

A discovery snapshot has these fields:

| Field | Contents |
| --- | --- |
| `installInfo` | `bool`: `isFound`, `isStorePackage`, `isWingetPortable`, `powerToysInstalled`, `windowsTerminalAvailable`, `isRunningElevated`. `string`: `packageFamilyName`, `packageFullName`, `version`, `installLocation`, `toolsDirectory`, `resourcesDirectory`, `signatureStatus`. `usize`: `totalToolsCount`, `guiToolsCount`, `cliToolsCount`. |
| `categories` | A list. `string`: `key`, `displayName`, `shortName`, `description`, `glyph`. The keys are `process`, `filedisk`, `networking`, `security`, `sysinfo`, and `misc`. |
| `tools` | A list. `string`: `id`, `displayName`, `executableName`, `fullExecutablePath`, `aliasName`, `category`, `shortDescription`, `longDescription`, `howToUse`, `docsUrl`, `fallbackGlyph`, `fileVersion`. `bool`: `isGui`, `skipEula`, `usesUnpackagedWrapper`, `requiresAdminRecommended`, `isInstalled`, `isPinned`. `u64`: `fileSizeBytes`. `string` or `null`: `iconPath`. `presets`: a list of `label`, `arguments`, and `description`. |
| `restartAsAdministrator` | An object that says whether SysHub may [restart as administrator](#starts-as-administrator) |

An elevated Runner reports `windowsTerminalAvailable` as `false`, because every terminal that it opens is Command Prompt.

#### Starts as administrator

Each entry in `tools` also has an object `elevation`. It says whether the Runner would start the tool as administrator. `restartAsAdministrator` says the same about SysHub itself. Both have these fields:

| Field | Type | Meaning |
| --- | --- | --- |
| `state` | `string` | `unchecked`, `allowed`, or `refused` |
| `path` | `string` | For `restartAsAdministrator` with the state `allowed`: the `SysHub.exe` to start, without links in its path |
| `reason` | `string` | With the state `refused`: a message for the user that says why, and what helps |

The check reads the signature of each program file in the tools folder, which can take seconds. The Runner therefore sends every catalog with the state `unchecked` first, and a new `catalog.changed` when the check has ended. A tool that is not installed keeps the state `unchecked`. [SECURITY.md](SECURITY.md#which-programs-syshub-starts-as-administrator) has the rule.

## Error codes

### From the Runner

The first three codes have `re` set to `0` and close the connection. The others leave it open, except that the client treats `protocol_mismatch` and `unauthorized_role` as permanent.

| Code | Returned by | Meaning |
| --- | --- | --- |
| `hello_timeout` | Pipe | No accepted `hello` within 5 seconds |
| `invalid_json` | Pipe | The frame is not valid UTF-8 or JSON, or has no `id` or `type` |
| `frame_too_large` | Pipe, any method | The request was too large. In a reply to a request, the reply was too large and the connection stays open. |
| `protocol_mismatch` | `hello` | `protocolVersion` is not `1` |
| `unauthorized_role` | `hello` | The connection may not use this role |
| `unauthenticated` | Any method | The connection has not sent `hello` |
| `forbidden` | Any method | The `activator` role may not use this method |
| `disconnected` | Any method | The connection has already ended |
| `quitting` | Any method except `hello` and `app.quit` | The Runner is shutting down |
| `unknown_type` | Any method | The method does not exist. An `activator` gets `forbidden` instead. |
| `bad_request` | Any method that reads its payload | The payload is malformed, contains a NUL character, or has an invalid value. `ui.open`, `ui.ready`, and `ui.closing` ignore a malformed payload. Unknown fields are ignored. |
| `settings_error` | `settings.patch`, `pin.set` | `settings.json` could not be read or written |
| `ui_open_failed` | `ui.open` | `SysHub.UI.exe` could not be started |
| `launch_failed` | `tool.launch` | The tool is unknown or missing, the Runner refused the [command for a terminal](#toollaunch), or Windows could not start it |
| `untrusted_elevation_path` | `tool.launch` | The Runner refused to start the tool as administrator, because the place, the permissions, or the signature of its files failed a [check](SECURITY.md#which-programs-syshub-starts-as-administrator) |
| `uac_cancelled` | `tool.launch`, `shell.open` | The user dismissed the UAC prompt |
| `shell_open_failed` | `shell.open` | The target is unknown or missing, or Windows could not open it |
| `run_failed` | `run.start` | The tool is unknown or missing, or the Runner could not prepare the run |
| `busy` | `run.start`, `acquire.start` | The run ID is active, or a `winget` operation is active |
| `eula_required` | `run.start`, `monitor.kill`, inspect facets | The license is not accepted and `autoAcceptEula` is `false` |
| `invalid_pid` | `monitor.inspect`, `monitor.kill` | The process ID is `0` |
| `protected_pid` | `monitor.kill` | SysHub refuses to end this process |
| `missing_creation_time` | `monitor.kill` | `creationTime` is absent or not a number |
| `process_exited` | `monitor.kill`, inspect facets | The process has ended |
| `pid_reused` | `monitor.kill` | The process has ended, and its ID now belongs to another process |
| `not_confirmed` | `monitor.kill` | Windows did not report when the process was created. The Runner ended nothing. |
| `access_denied` | `monitor.kill`, inspect facets | The Runner may not open or end the process. For a tree, this can be any process of the tree, and the others may have ended. |
| `missing_tool` | `monitor.kill`, inspect facets | The required Sysinternals tool is not installed |
| `timeout` | `monitor.kill`, inspect facets | The Sysinternals tool took too long |
| `parse_error` | Inspect facets | The output of the Sysinternals tool was not recognized, or SysHub cannot be sure that it is about this process |
| `kill_failed` | `monitor.kill` | `pskill.exe` did not start or reported a failure. For a tree, the Runner could not list the processes, Windows did not end one of them, or the tree kept starting new ones. |
| `session_cancelled` | `monitor.inspect` | The session was cancelled, or the Runner is shutting down |
| `acquire_failed` | `acquire.start` | The operation could not start |
| `error` | `monitor.inspect`, inspect facets | Another failure |

### From the client

The C# services create these codes themselves:

| Code | Returned by | Meaning |
| --- | --- | --- |
| `disconnected` | `RunnerClient`, `ToolLauncherService`, `ProcessInspectorService` | No connection. The outcome is unknown when the connection is lost during an inline run, during a request to start an installation or update, or during a request to end a process. Without a connection, `ToolLauncherService` starts no inline run, installation, or update. |
| `timeout` | `RunnerClient` | No reply in time |
| `io_error` | `RunnerClient`, `ToolLauncherService`, `ProcessInspectorService` | Writing to the pipe failed while it was still connected, or the request raised an exception. A failed read gives `disconnected`. So does a write that fails because the pipe has closed, and every failed write of a request to end a process. When a request to start an inline run, an installation, or an update gets this code, the outcome is unknown. For a change of the custom tools folder, the client waits for the next settings from the Runner, which show whether the folder was saved. |
| `unauthorized` | `RunnerClient` | The Runner rejected `hello`, or the pipe belongs to another process |
| `frame_too_large` | `RunnerClient` | The request exceeds 65,536 bytes |
| `disposed` | `RunnerClient` | `Dispose` was called. After `Close`, requests fail with `disconnected`. |
| `invalid_pid` | `ProcessInspectorService` | The process ID is `0` |
| `process_exited` | `ProcessInspectorService` | The process has exited, or it is no longer in the Live Monitor sample. SysHub then sends no request to end it. |
| `pid_reused` | `ProcessInspectorService` | The process ID now belongs to another process. The inspection ends. |
| `not_confirmed` | `ProcessInspectorService` | No reply contained the creation time of the process. No request to end it was sent. |
| `access_denied` | `ProcessInspectorService` | The reply to `monitor.inspect` has the `processState` `access_denied` or the `restriction` `kernel`. SysHub then requests no DLLs or handles. |
| `tree_incomplete` | `ProcessInspectorService` | A request to end a process tree failed with `access_denied`. Part of the tree may have ended. |
| `tree_protected` | `ProcessInspectorService` | A request to end a process tree failed with `protected_pid`. SysHub ended nothing. |
| `parse_error` | `ProcessInspectorService` | The reply to `monitor.inspect` does not match the request |
| `cancel_unconfirmed` | `ToolLauncherService` | No `run.exit` within 2 seconds after the reply to `run.cancel`, or after that request failed |
| `busy` | `ToolLauncherService`, `ProcessInspectorService` | The same operation is already active |
| `restart_pending` | `ToolLauncherService` | A restart as administrator waits for the UAC prompt, or its elevated copy has started and this window is closing. No installation or update can start. |
| `not_running` | `ToolLauncherService` | There is no installation or update to cancel |
| `bad_request`, `invalid_state`, `protected_pid` | `ProcessInspectorService` | The request to end a process was refused before it was sent |
| `session_cancelled` | `ProcessInspectorService` | The load of a tab was cancelled, or the caller stopped waiting for a request to end a process |
