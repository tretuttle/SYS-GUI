# SysHub Architecture

SysHub uses a PowerToys-style two-process split that separates a resident Win32 native host (`SysHub.exe`) from an on-demand WinUI 3 client (`SysHub.UI.exe`). The repository and release installers bundle zero Microsoft Sysinternals binaries and zero Microsoft Sysinternals icons.

## Process Ownership Split

| Concern | `SysHub.exe` (Native Rust Runner) | `SysHub.UI.exe` (WinUI 3 Frontend) |
| --- | --- | --- |
| Implementation | Rust 2024 (`native/syshub-runner`), `+crt-static`, LTO, `windows_subsystem = "windows"` | C# / .NET 10 (`SysinternalsHub.csproj`), WinUI 3 on `Windows App SDK 2.7.1-experimental` |
| Binary size (`publish\win-x64`) | 1.21 MiB (`1,268,224` bytes), zero MSVC CRT DLL dependencies | 0.31 MiB apphost (`SysHub.UI.exe`) + 0.76 MiB (`SysHub.UI.dll`) |
| Typical footprint | ~2.5 to 2.6 MiB private bytes idle in system tray | ~125 to 130 MiB private bytes while open; 0 MiB when closed to tray |
| Lifecycle | Resident primary entry point; exits cleanly on Tray Exit, `WM_CLOSE`, `WM_ENDSESSION`, `app.quit`, or UI close when `minimizeToTray` is `false` | Spawned on demand by `SysHub.exe` with `--pipe` and `--runner-pid`; exits cleanly on close to tray; bare launches redirect to sibling `SysHub.exe` and exit |
| Single instance | Owns `Local\SysHub.v1.<sid>.<medium\|high>[.<instance>]` mutex; secondary instances connect as `activator` and send `ui.open` (`instance.rs`) | Never owns single-instance state |
| System tray | Hidden top-level Win32 window (`tray.rs`), `NOTIFYICON_VERSION_4`, up to 10 pinned tools, `TaskbarCreated` Explorer recovery | None |
| State & settings | Single-threaded actor loop (`core.rs`); atomic `settings.json` persistence via `MoveFileExW` (`settings.rs`, with `SettingsLoadState::StartupReadBlocked` / `LegacyMigrationBlocked` fail-safe `autoAcceptEula = false` and non-destructive `.N.bad` quarantine) | Thin IPC proxy (`SettingsService.cs`) serializing `settings.patch` and `pin.set`; `HubSettings` exposes `[JsonIgnore]` typed `AppThemePreference` / `AppBackdropPreference` over wire JSON strings |
| Discovery & catalog | Embedded 76-tool `catalog.json` (`catalog.rs`, validating `EXPECTED_CATALOG_SCHEMA_VERSION = 1`) and multi-tier Sysinternals Suite discovery (`discovery.rs`) | Thin IPC proxy (`SysinternalsDiscoveryService.cs`) mutating `ToolInfo` rows in place (`SettingsService` is single pin authority) |
| IPC transport | Duplex overlapped Named Pipe server (`pipe.rs`), NDJSON v1 (`protocol.rs`) | Async `NamedPipeClientStream` client (`RunnerClient.cs`) with explicit `RunnerConnectionState`, pinned kernel `SafeProcessHandle` liveness checks (`IsTrackedProcessAlive`), monotonic connection epoch, wire-ordered `hello` dispatch, and reply-timeout isolation |
| Tool execution | Nested Win32 Job Object supervision (`supervise.rs`) for hidden CLIs and per-session process inspection; per-call STA `ShellExecuteExW` (`launch.rs`) for detached GUIs, terminals, and allowlisted `shell.open` targets | Zero direct subprocess spawning for Sysinternals tools; delegates via `ToolLauncherService.cs` and `ProcessInspectorService.cs` |
| Live Monitor & Inspector | Single-flight monitor thread (`monitor.rs`) invoking `psinfo`, `pslist`, `pslist -t`, and `tcpvcon`; off-thread Process Inspector (`inspect.rs`) invoking `sigcheck`, `Listdlls`, `handle`, and `pskill`; strict parsers (`parse.rs`, `inspect.rs`) and UTF-16LE/UTF-8/OEM+DBCS streaming decoder (`decode.rs`) | Presentation stores (`SysinternalsMonitorStore`, `ProcessInspectorService`) with 30-point history, `(Pid, Gen)` table rows, cycle-safe tree links, native WinUI vector `Canvas` charts, adaptive `Controls/ProcessInspectorPanel`, cached `LiveMonitorPage` (`NavigationCacheMode="Required"`), and lazily loaded `InkCanvas` scratchpad |
| Icon extraction | Resolves Store `Resources\*.png` and bundled `Assets\CliIcons\*.png` paths | Off-UI-thread `NativeIconExtractor.cs` extracts 32-bit BGRA BMPs from local GUI EXEs into `%LOCALAPPDATA%\SysHub\icon-cache` when Store PNGs are absent |
| Suite acquisition | Official WinGet install/upgrade runner (`acquire.rs`), also callable standalone as `SysHub.exe acquire` | Streams `acquire.output` into shared 64 KiB log buffer and displays completion toasts |

### Process Supervision and Teardown

`Supervisor` (`native/syshub-runner/src/supervise.rs`) creates two independent Win32 Job Objects configured with `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`:

- `cli_root`: Holds every hidden CLI process (`pslist`, `psinfo`, `tcpvcon`, inline `run.start` tools, `winget`, and Process Inspector CLIs). `spawn_hidden_child` passes only `[cli_root]` in `PROC_THREAD_ATTRIBUTE_JOB_LIST` with `CREATE_SUSPENDED` (plus a 50 ms cancel-aware retry on `0xC0070005`), then attaches a fresh per-run `run_job` via `AssignProcessToJobObject` before calling `ResumeThread`. When an external detached Microsoft Store GUI tool already owns the Desktop AppX container and `CreateProcessW` returns `0xC0070005` (`3221684229`), `spawn_hidden_child` falls back to a 1-attribute `ProcThreadAttrList` (`PROC_THREAD_ATTRIBUTE_HANDLE_LIST` only, no `JOB_LIST`) + `CREATE_SUSPENDED` gated by a per-`cli_root` `FallbackRegistry` (`shutting_down` + `in_flight` `Condvar` via RAII `FallbackSpawnGuard`), attaches a fresh per-run `KILL_ON_JOB_CLOSE` `run_job` via `AssignProcessToJobObject` before `ResumeThread`, and registers a `Weak<OwnedHandle>` in both `CancelSignal` and `Supervisor::terminate_all_cli()`. During shutdown, `Supervisor::terminate_all_cli()` sets `shutting_down = true`, waits for `in_flight == 0` before terminating fallback `run_job`s and `cli_root`, preserving external detached Store GUI processes while closing the `CREATE_SUSPENDED` shutdown orphan window completely.
- Per-session Process Inspector cancellation (`monitor.inspect`): Each inspection facet (`sigcheck`, `Listdlls`, `handle`) runs off the actor and monitor threads inside a fresh per-facet nested `run_job` (under `[cli_root]` or the `0xC0070005` fallback), registered with the session's `CancelSignal` (`RegisteredRunJob`). Calling `monitor.inspect.cancel`, closing/retargeting the inspector, disconnecting the UI, or shutting down immediately invokes `TerminateJobObject` on every active child inspection tree without stalling Live Monitor polling.
- `ui_job`: Holds only `SysHub.UI.exe`. If `SysHub.exe` terminates unexpectedly, Windows terminates `SysHub.UI.exe` automatically.
- `SysHub.exe` never joins either job. Detached GUI utilities launched through `ShellExecuteExW` (such as Process Explorer, Process Monitor, TCPView, and `regjump`) survive Runner exit.

During normal shutdown (`core.rs`), the Runner executes five ordered steps:

1. Stop `MonitorEngine`, cancel all active inline runs, cancel all active `monitor.inspect` session jobs, and cancel any active `acquire`. (When `minimizeToTray` is `false` and the UI closes during an in-flight WinGet `acquire`, Runner sets `quit_after_acquire` and waits for `AcquireFinished` before starting shutdown.)
2. Broadcast `app.quitting`, wait up to 3 seconds (`QUIT_UI_GRACE_PERIOD`) for `SysHub.UI.exe` to exit, and terminate `ui_job`.
3. Terminate `cli_root` to reap any remaining hidden CLI children or grandchildren.
4. Drain and flush queued control replies (up to 1.8 seconds) and shut down `PipeServer`.
5. Remove the Win32 tray icon and unregister the tray window class.

## Sysinternals Discovery Flow

`discover_in_env` (`native/syshub-runner/src/discovery.rs`) resolves the user's locally installed Microsoft Sysinternals Suite without bundling any binaries.

Before auto-discovery, unelevated instances check `settings.customToolsDirectory`. When set to a non-empty string, SysHub evaluates only that directory and never silently falls back to auto-detection if the folder is missing or contains zero matching executables. Elevated instances ignore `customToolsDirectory` (see [SECURITY.md](SECURITY.md)).

When no custom directory override applies, SysHub walks a 5-tier discovery waterfall and selects the first location that contains at least one executable matching `catalog.json` (`dir_has_catalog_tools`):

```text
Custom Directory Override (unelevated only, no silent fallback)
  |
  v (if empty or elevated)
Tier 1: Microsoft Store MSIX via AppModel API
        GetPackagesByPackageFamily("Microsoft.SysinternalsSuite_8wekyb3d8bbwe")
        Sorted numerically by version descending; elevated requires <ProgramFiles>\WindowsApps\
  |
  v
Tier 2: WindowsApps Directory Glob Fallback
        <ProgramFiles>\WindowsApps\Microsoft.SysinternalsSuite_*
        Sorted numerically by version descending; verified inside WindowsApps
  |
  v
Tier 3: Official WinGet Portable Packages (Microsoft.Sysinternals.Suite*)
        3a. Machine scope: <ProgramFiles>\WinGet\Packages (elevated and unelevated)
        3b. User scope:    %LOCALAPPDATA%\Microsoft\WinGet\Packages (unelevated only)
        Sorted by last-modified time descending
  |
  v
Tier 4: Fixed Local Folders
        4a. Admin roots: <ProgramFiles>\Sysinternals, <ProgramFiles(x86)>\Sysinternals (elevated and unelevated)
        4b. User roots:  C:\Sysinternals, C:\SysinternalsSuite, C:\Tools\Sysinternals,
                         %USERPROFILE%\Sysinternals (unelevated only)
  |
  v
Tier 5: PATH Scan (unelevated only)
        First PATH directory containing procexp[64].exe, pslist[64].exe, or procmon[64].exe
```

After selecting `install_root`, discovery populates the `DiscoverySnapshot`:

1. **Tools and resources directories**: Uses `<install_root>\Tools` when present, otherwise `<install_root>`. Store icons resolve from `<install_root>\Resources`.
2. **Store manifest resolution**: For verified Store packages, parses `AppxManifest.xml` with `roxmltree`, resolving `RunUnpackaged.exe` wrappers to direct `Tools\<alias>` executables and preferring `*64.exe` siblings on x64.
3. **Directory scan**: Scans `tools_dir` strictly against the `Catalog` ID allowlist, skipping `SysinternalsSuite.exe`, `RunUnpackaged.exe`, and ARM64 `*64a.exe` binaries, and preferring `*64.exe` over 32-bit siblings.
4. **Presence check**: Sets `installInfo.isFound = (installed_count > 0)` so empty or manifest-only directories never report as installed.
5. **Icon resolution waterfall**:
   - Store unplated PNG in `Resources\` (`<stem>.altform-unplated.png`, direct manifest PNG, or `<id>-AppIcon.altform-unplated.png`).
   - Extracted 32-bit BGRA BMP cached in `%LOCALAPPDATA%\SysHub\icon-cache` by `NativeIconExtractor` (for local GUI EXEs without Store PNGs).
   - Original MIT-licensed Fluent 2 PNGs in `Assets\CliIcons\<id>.png` (for CLI tools).
   - Segoe Fluent Icons `fallbackGlyph` from `catalog.json`.

## Embedded 76-Tool Catalog (`catalog.json`)

`native/syshub-runner/assets/catalog.json` (`schemaVersion: 1`) is embedded into `SysHub.exe` at compile time via `include_str!` and indexed once in `Catalog::global()` (`catalog.rs`) by case-insensitive tool ID. Startup asserts `RawCatalog::schema_version == EXPECTED_CATALOG_SCHEMA_VERSION` (`1`) so mismatched catalog schemas fail immediately.

- **76 total entries**: 26 GUI utilities and 50 CLI utilities.
- **106 curated command presets** using portable Windows environment variables (`%SystemRoot%\System32\notepad.exe`, `%USERPROFILE%`, `%TEMP%`) expanded at launch time by `expand_env_vars` (`launch.rs`).
- **30 tools** marked `requiresAdminRecommended: true`.
- **1 tool** (`RDCMan`) marked `skipEula: true` because Remote Desktop Connection Manager does not accept `-accepteula`.

| Category Key | Display Name | Tools |
| --- | --- | ---: |
| `process` | Process Utilities | 12 |
| `filedisk` | File & Disk Utilities | 17 |
| `networking` | Networking Utilities | 10 |
| `security` | Security Utilities | 12 |
| `sysinfo` | System Information | 12 |
| `misc` | Miscellaneous | 13 |
| **Total** | | **76** |

Each entry defines `id`, `displayName`, `isGui`, `skipEula`, `category`, `shortDescription`, `longDescription`, `howToUse`, `docsSlug` (mapping to `https://learn.microsoft.com/en-us/sysinternals/downloads/<docsSlug>`), `requiresAdminRecommended`, `fallbackGlyph`, and `presets` (`label`, `arguments`, `description`).

## Live Monitor Pipeline

`MonitorEngine` (`native/syshub-runner/src/monitor.rs`) runs a single-flight background thread (`syshub-monitor`) that stays parked at 0% CPU whenever `mode` is `none` or `paused`. All sampler processes execute inside `cli_root` with hidden windows and `NUL` stdin.

```text
Sysinternals CLI (inside cli_root)
  |-- psinfo -nobanner                  (once per discovery config, 10 s timeout, UTF-16LE)
  |-- pslist -nobanner                  (every tick, 5 s timeout)
  |-- pslist -t -nobanner               (tick 0 and every 3rd tick, 5 s timeout)
  |-- tcpvcon -a -n -c -nobanner        (Connections tab, 10 s timeout)
  v
decode.rs (UTF-16LE -> UTF-8 -> OEM/DBCS)
  v
parse.rs (strict ASCII durations, right-to-left column splits, endpoint count aggregation)
  v
ProcessMetricsState (PID 4 elapsed delta, Idle PID 0 CPU %, PID reuse gen counter, top-5 RAM)
  v
PipeServer latest-wins coalescing slots (monitor.processes / monitor.endpoints)
  v
SysinternalsMonitorStore (30-point rolling history, (Pid, Gen) table rows, cycle-safe tree)
```

### Sampler Rules and Metrics Invariants

- **Hardware info (`psinfo`)**: Runs once when entering `Processes` mode (per discovery config version). `decode_bytes` detects UTF-16LE without BOM; `parse_psinfo` extracts physical memory (`KB`, `MB`, `GB`, `TB`), logical core count, and processor model. Latches only after parsing at least one field, with exponential retry backoff (30 s up to 300 s) on failure. Cached in `HelloReply.hardware` and broadcast via `monitor.hardware`.
- **Process stats (`pslist`)**: Parsed right-to-left so process names containing spaces remain intact. Sample wall interval is computed strictly from PID 4 (`System`) elapsed time delta; if PID 4 is missing or the delta falls outside `0.15s..=30.0s`, CPU percentages emit as `null`. System CPU % derives from `1.0 - (delta_idle_cpu / (pid4_delta * logical_cores))`.
- **Process tree (`pslist -t`)**: Runs sequentially after `pslist` on tick 0 and every 3rd tick (or when the tree cache is empty). Skipped if `pslist` returns 0 parseable rows. Supplies `parentPid`, `depth` (`leading_spaces / 2`), and `workingSetKb`.
- **PID reuse tracking (`gen`)**: `ProcessMetricsState` compares each PID against its previous baseline. If the process name changes, elapsed time drops by more than 0.5 s, or CPU time drops by more than 0.01 s, `gen` increments and CPU % plus cached working set reset to `null` until fresh samples arrive. `SysinternalsMonitorStore` keys table rows by `(Pid, Gen)` and runs `ResolveAcyclicParent` (max depth 64) to break any cycles.
- **Network endpoints (`tcpvcon -a -n -c`)**: Accepts `TCP`, `UDP`, `TCPV6`, and `UDPV6`. Parses `Protocol` from the left and the last four fields (`PID`, `State`, `LocalAddress`, `RemoteAddress`) from the right so commas inside process names never corrupt columns. Because `tcpvcon` omits port numbers, identical `(protocol, processName, pid, state, localAddress, remoteAddress)` rows aggregate under `count`, while `totalRawRows`, `ipv4RawRows`, and `ipv6RawRows` preserve raw totals.
- **Adaptive cadence and on-demand refresh**:
  - Default polling interval: 2 seconds (`NORMAL_INTERVAL`).
  - Backoff interval: 5 seconds (`BACKOFF_INTERVAL`) whenever a sample takes longer than 1000 ms (`SLOW_SAMPLE_THRESHOLD_MS`).
  - Initial follow-up: 400 ms (`QUICK_FOLLOWUP_DELAY`) after the first successful `Processes` sample so delta-based CPU charts populate without fabricated seed points.
  - Paused refresh: `monitor.refresh` executes a single sample while paused without resuming continuous polling, preserves error/missing-tool/EULA status banners if that sample fails, and re-emits `paused` if it succeeds.
  - Section-scoped status routing (`M5`): `monitor.status` carries an optional `section` (`"processes"` or `"connections"`) so UI error banners route deterministically even while switching tabs.

### Zero-Leak Native Vector Charts and Cached Page Lifecycle

`Views/LiveMonitorPage.xaml` replaces the experimental `Windows App SDK 2.7.1-experimental` `Charts.Chart` widgets (which snapshotted `ItemsSource` without observing `ObservableCollection` updates and leaked native resources across page reloads) with native WinUI visuals and cached page reuse:

- **Native vector charts**: `TelemetryPlotCanvas` draws CPU % and Private Memory % using a gradient `Polygon` and dual `Polyline` elements whose `PointCollection` instances mutate in place on every tick, `SizeChanged`, and `ActualThemeChanged` (zero per-tick collection allocation and zero Dark-hex flash). `TopMemoryBarsPanel` updates five pre-allocated horizontal bar slots, skipping layout work when values and width are unchanged.
- **Cached page and lazy Scratchpad**: `LiveMonitorPage` sets `NavigationCacheMode="Required"` so a single page and `TableView` instance persist across navigations, while `OnNavigatedTo` and `OnNavigatedFrom` call `Attach()` and `Detach()` (guarded by `_isActive` across `await` boundaries) so Runner polling stops at 0% CPU when the user leaves the page. `ScratchpadHostGrid` (`InkCanvas` and `InkToolbar`) uses `x:Load="False"` and materializes only on the first visit to the Scratchpad tab.
- **Deliberate `IsLiveShaping = false` tradeoff and per-tick allocation hygiene**: `SysinternalsMonitorStore.EnsureTableSourcesInitialized()` keeps `IsLiveShaping = false` on both `ProcessTableSource` and `ConnectionsTableSource` and omits default `TableViewSource.Sort(...)` calls so default live views stay on `TableViewSource`'s O(1) incremental `OnVectorChanged` path instead of triggering `Microsoft.UI.Xaml.Controls.Tabular.dll` `Rebuild()` / `Clear()` / `CollectionChange.Reset` native leaks on every 2 s tick and every `Add`/`RemoveAt`. Toggling `Tree` off or jumping `Connections -> Inspect` in `LiveMonitorPage.ApplyProcessTreeMode` calls only `ClearParentBy()` and never re-arms `Sort("PrivateKb", Descending)`. Instead, `SysinternalsMonitorStore` maintains initial Private-descending / State-ascending order directly in C# (`Processes`: `PrivateKb` descending, `Name` ascending, `Pid` ascending, `Generation` ascending; `Connections`: `State` ascending, `ProcessName` ascending, `Pid` ascending, `Key` ascending) via batch-sorted initial loads, `RemoveAt` for exits, in-place `(Pid, Gen)` / key updates, and sorted `Insert` for new rows (emitting strictly `Add`/`Remove` `CollectionChanged` actions, never `Reset` or `Move`). Tradeoff: existing rows update their values in place without automatically re-sorting mid-stream unless the user explicitly clicks a column header to activate on-demand `TableView` sorting (interactive header sort, `Filter`, `ParentBy`, and `GroupBy` remain available on demand). `LiveProcessRow` caches formatted strings (`PrivateText`, `WorkingSetText`, `CpuText`), both row types reuse static cached `PropertyChangedEventArgs` across all 16 process and 7 connection properties, scratch buffers clear at end of tick, and `LiveMonitorPage` updates a single persistent `_liveStatsToolTip` only when summary text changes.

### Inline Process Inspector (`inspect.rs` and `Controls/ProcessInspectorPanel`)

Users can inspect any process directly from Live Monitor (`Processes` toolbar `Inspect` button, per-row `Inspect` button, row double-tap/Enter, or jumping from a `Connections` row) without leaving the window:

- **Preflight classification (`classify_process`)**: Before spawning any CLI, `inspect.rs` calls `OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION)`, `GetExitCodeProcess`, and `QueryFullProcessImageNameW` to classify the target PID as `Alive`, `Exited`, `AccessDenied`, `Invalid` (`PID 0`), or `Protected` (`{4, runner_pid, ui_pid}`).
- **Four Sysinternals CLI facets** (each spawned with `[cli_root]` + `CREATE_SUSPENDED` + a fresh per-facet nested `run_job`, or the `0xC0070005` `PROC_THREAD_ATTRIBUTE_HANDLE_LIST`-only fallback `run_job`, tracked by `CancelSignal` and `Supervisor::terminate_all_cli`):
  - `sigcheck.exe -nobanner [-accepteula] -q -c -utf8 "<imagePath>"` (15 s timeout): UTF-8 CSV signature, publisher, company, product/file version, and machine type (handles exit-1 unsigned rows cleanly).
  - `Listdlls.exe <pid> -nobanner [-accepteula]` (30 s timeout): Loaded module table (`Base`, `Size`, `Path`) matched from the last exact `Base Size Path` header via `rposition` (blocking command-line DLL row injection) and full multi-line `Command line:`; detects exit-0 `Access is denied` and re-verifies `classify_process` on `"No matching processes were found."` so live processes report `access_denied` rather than `exited`.
  - `handle.exe -a -g -v -p <pid> -nobanner [-accepteula]` (60 s timeout): Unquoted CSV handle inventory parsed with strict ASCII hex validation, hard-capped at `MAX_HANDLE_ROWS = 4000`, with per-type counts (`typeCounts`) and live re-classification on exit-1 `No matching handles found`.
  - `pskill.exe [-t] -nobanner [-accepteula] <pid>` (15 s timeout): Local numeric PID termination for `End process` and `End tree`.
- **Adaptive UI and state machine (`ProcessInspectorService` / `Controls/ProcessInspectorPanel`)**:
  - `ProcessesHostGrid` docks the panel as a `420 px` side drawer when `Width >= 1000` and stacks it in a bottom row below `1000 px`.
  - Loads `overview` + `signature` on open; loads `DLLs` and `Handles` lazily when the user switches to those tabs.
  - Provides a `Copy CLI` flyout exposing the exact Sysinternals commands Runner executes, `Esc` to close, and `End process` / `End tree` gated behind explicit `ContentDialog` confirmation.
  - `ProcessInspectorService` enforces monotonic `CurrentSessionId` staleness checks, sends `monitor.inspect.cancel` on close/retarget/unload, and transitions `Ready` -> `Exited` automatically when the inspected `(Pid, Gen)` disappears from live telemetry.

## Payload Dieting Summary

Self-contained WinUI 3 apps built against the umbrella `Microsoft.WindowsAppSDK` package normally pull in AI, Machine Learning, ONNX Runtime, DirectML, Search, and Widgets binaries. SysHub avoids that payload bloat in `SysinternalsHub.csproj` and verifies it during staging in `Scripts/Build-Release.ps1`:

- Direct package references only: `Microsoft.WindowsAppSDK.WinUI` (`2.7.1-experimental`) and `Microsoft.WindowsAppSDK.Runtime` (`2.7.1-experimental`).
- Explicit transitive exclusions (`ExcludeAssets="all"`):
  - `Microsoft.WindowsAppSDK` (`2.7.1-experimental`, overrides transitive `1.6.x` references from CommunityToolkit and Win2D)
  - `Microsoft.WindowsAppSDK.AI` (`2.7.1-experimental`)
  - `Microsoft.WindowsAppSDK.ML` (`2.7.1-experimental`)
  - `Microsoft.Windows.AI.MachineLearning` (`2.6.74-rc`)
  - `Microsoft.WindowsAppSDK.Search` (`2.7.1-experimental`)
  - `Microsoft.WindowsAppSDK.Widgets` (`2.7.1-experimental`)
  - `Microsoft.WindowsAppSDK.DWrite` (`2.7.1-experimental`)
- Staging hygiene (`Scripts/Build-Release.ps1`):
  - Excludes `*.pdb` and `*.xml` via `robocopy /MIR /XF '*.pdb' '*.xml'`.
  - Fails the build if `onnxruntime.dll`, `DirectML.dll`, `*.pdb`, `docs\`, stale `SysHub.dll`/`SysHub.pri`, or test-only Runner symbols appear in `publish\win-x64`.

### Measured `publish\win-x64` Footprint

- **Total staged payload**: **184.97 MiB** (`193,956,621` bytes across **532 files**).
- **SysHub binaries**: `SysHub.exe` (1.21 MiB), `SysHub.UI.exe` (0.31 MiB), `SysHub.UI.dll` (0.76 MiB).
- **Largest runtime components**:

| File | Size (MiB) |
| --- | ---: |
| `Microsoft.Windows.SDK.NET.dll` | 25.00 |
| `System.Private.CoreLib.dll` | 15.29 |
| `Microsoft.ui.xaml.dll` | 14.51 |
| `Microsoft.WinUI.dll` | 7.91 |
| `System.Private.Xml.dll` | 7.43 |
| `Microsoft.UI.Xaml.Controls.dll` | 7.21 |
| `coreclr.dll` | 4.40 |
| `System.Linq.Expressions.dll` | 3.47 |
| `dwmcorei.dll` | 3.27 |
| `WinUIEdit.dll` | 3.21 |

## Related Documents

- [IPC_PROTOCOL.md](IPC_PROTOCOL.md): Named Pipe NDJSON v1 protocol, methods, events, and error codes.
- [SECURITY.md](SECURITY.md): Threat model, kernel ACLs, privilege boundaries, and EULA enforcement.
- [STATE_MACHINES.md](STATE_MACHINES.md): Formal state-machine inventory and TLC-verified lifecycle models (with curated `.tla`, `.cfg`, and `.view.mjs` sources under [docs/statecharts/](statecharts/)).
- [TESTING_AND_DEMOS.md](TESTING_AND_DEMOS.md): Rust and C# test suites, isolated runs, and headless capture.
