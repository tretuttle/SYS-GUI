# Testing and Headless Demo Capture

This guide explains how to run the Rust Runner test suites, the C# xUnit test suite, the fast local staging loop, and zero-focus-theft headless Dark/Light still and video capture.

## Rust Runner Test Suites (`native/syshub-runner`)

The Rust Runner crate contains 62 automated tests (1 library unit test plus two test targets under `native/syshub-runner/tests/`; the 32 `parsers_and_decode` tests also run cleanly in parallel under `--features test-elevated-custom-dir`, synchronized by `ENV_LOCK`):

- **`parsers_and_decode.rs` (32 tests)**: Verifies the embedded 76-tool `catalog.json` (including `EXPECTED_CATALOG_SCHEMA_VERSION = 1`), real captured binary fixtures (`tests/fixtures/pslist_real.bin`, `pslist_tree_real.bin`, `tcpvcon_real.bin`, `psinfo_utf16_real.bin`), streaming UTF-16LE/UTF-8/OEM+DBCS decoding (including CP932 and CP936 multi-byte splits), PID reuse and PID 4 elapsed-time math, settings migration (`SettingsLoadState::StartupReadBlocked` / `LegacyMigrationBlocked` fail-safe `autoAcceptEula = false`, non-overwriting `.N.bad` quarantine), trusted `ProfileList` LocalAppData resolution and discovery trust tiers, `wt.exe`/`cmd.exe /d /k` quoting, WinGet acquisition planning, fail-closed unbounded ancestor-PID walks (`is_self_or_ancestor_pid_of_any`), and Process Inspector `sigcheck`/`Listdlls`/`handle` parsers (last `Base Size Path` header `rposition` injection defense, strict ASCII hex validation, error-substring preservation, facet-isolated spawn errors, and `classify_process` liveness re-checks).
- **`runner_integration.rs` (29 tests)**: Spawns real `SysHub.exe` and `examples/fake_tool.rs` processes to test nested Win32 Job Object orphan cleanup, Store MSIX AppX concurrent/sequential job isolation, the `0xC0070005` detached Store GUI tool fallback (`PROC_THREAD_ATTRIBUTE_HANDLE_LIST`-only + `FallbackSpawnGuard` + `run_job`, including staggered mid-inspect `app.quit` proving zero suspended orphans while external Store processes survive), `WM_CLOSE` shutdown, 10-way single-instance mutex races, `ui.open` non-`quitting` error exit-1 handling, `TaskbarCreated` tray recovery, 5-second `hello_timeout`, 1 MiB stream backpressure with contiguous `seq` ordering before `run.exit`, duplicate `runId` rejection (`busy`) and single-exit cancellation, PID-bound `ui` role enforcement, `ui.open` -> `ui.ready` target queuing, single-flight monitor backoff, EULA enforcement, rapid pipe connect/drop churn, and Process Inspector `monitor.inspect` / `monitor.inspect.cancel` / `monitor.kill` (`CancelSignal`-tracked per-facet job cancellation, protected PIDs + `End tree` ancestor rejection, confirmation gate, and EULA honesty).

### Standard (Unelevated) Run

Always build the `fake_tool` example alongside `SysHub` before running `runner_integration`, and pass `--test-threads=1` so timing-sensitive pipe, tray, and process-count checks do not contend with one another:

```powershell
Push-Location native\syshub-runner
cargo clippy --all-targets -- -D warnings
cargo clippy --all-targets --features test-elevated-custom-dir -- -D warnings
cargo build --release --locked --example fake_tool --bin SysHub
cargo test --release --locked -- --test-threads=1
Pop-Location
```

### Isolated `--target-dir`

When running tests alongside another build, editor rust-analyzer session, or staging script, redirect Cargo output to a temporary `--target-dir` so build locks and binaries stay isolated:

```powershell
$testTarget = Join-Path $env:TEMP 'syshub-cargo-test'
Push-Location native\syshub-runner
cargo build --release --locked --target-dir $testTarget --example fake_tool --bin SysHub
cargo test --release --locked --target-dir $testTarget -- --test-threads=1
Pop-Location
Remove-Item $testTarget -Recurse -Force
```

### Elevated Hosts and `test-elevated-custom-dir`

Elevated `SysHub.exe` ignores `settings.customToolsDirectory` by design so an unelevated process cannot redirect High-IL tool launches (see [SECURITY.md](SECURITY.md)). On elevated hosts such as GitHub Actions `windows-latest`, `runner_integration.rs` needs `customToolsDirectory` to point at `fake_tool.exe`.

`Cargo.toml` defines an opt-in, CI-only feature `test-elevated-custom-dir` that compiles in an explicit check for `SYSHUB_TEST_ALLOW_ELEVATED_CUSTOM_DIR=1`. Always build this feature into a separate `--target-dir` (never default `target\release`):

```powershell
Push-Location native\syshub-runner
cargo build --release --locked --features test-elevated-custom-dir --target-dir target\ci-test --example fake_tool --bin SysHub
cargo test --release --locked --features test-elevated-custom-dir --target-dir target\ci-test -- --test-threads=1
Pop-Location
```

`Scripts/Build-Release.ps1` runs this elevated path automatically when launched from an Administrator shell and asserts that the production `publish\win-x64\SysHub.exe` does not contain the string `SYSHUB_TEST_ALLOW_ELEVATED_CUSTOM_DIR`.

### Isolated `--instance` Runs

Pass `--instance <name>` (and optionally `--no-ui`) when manually testing or scripting `SysHub.exe`:

```powershell
.\publish\win-x64\SysHub.exe --instance dev-probe --no-ui
```

Using `--instance dev-probe` isolates four resources from any live user instance:

- **Mutex**: `Local\SysHub.v1.<sid>.<medium|high>.dev-probe`
- **Named Pipe**: `\\.\pipe\SysHub.v1.<sid>.s<session>.<medium|high>.dev-probe`
- **AppData folder**: `%LOCALAPPDATA%\SysHub-inst-dev-probe\` (never reads or migrates `%LOCALAPPDATA%\SysHub` or legacy `%LOCALAPPDATA%\SysinternalsSuiteHub`)
- **Tray window class**: `SysHubTrayHostClass_dev-probe`

Delete `%LOCALAPPDATA%\SysHub-inst-<name>` after manual test runs.

## C# Automated xUnit Test Suite (`tests/SysinternalsHub.Tests`)

`tests/SysinternalsHub.Tests` provides fast, deterministic unit and IPC contract tests for the C# client layer using in-process mock Named Pipes (excluded automatically from `SysHub.UI` builds by `SysinternalsHub.csproj`'s `tests\**` `<DefaultItemExcludes>`). It does not launch WinUI 3 windows, trigger UAC prompts, or modify `HKCU\Software\Sysinternals`.

Run the suite with:

```powershell
dotnet test tests\SysinternalsHub.Tests\SysinternalsHub.Tests.csproj
```

Test coverage is organized into six suites totaling **91 xUnit tests** (`TreatWarningsAsErrors=true`; combined with the 62 Rust tests, SysHub runs **153 automated tests**):

| Test File | Tests | Coverage |
| --- | ---: | --- |
| `RunnerProtocolTests.cs` | 9 | JSON camelCase round-trips for all 19 RPC requests, replies, and events (including `MaxClientToRunnerFrameBytes`, `MaxRunnerToClientFrameBytes`, `monitor.inspect`, `monitor.inspect.cancel`, `monitor.kill`, `monitor.status.section`, `isWingetPortable`, and all 6 additive DTO parity field groups) against `native/syshub-runner/src/protocol.rs` |
| `RunnerClientStateMachineTests.cs` | 26 | `RunnerConnectionState` transitions, retry without concurrent reconnect, fatal handshake rejection (`protocol_mismatch`, `unauthorized_role`) and throwing `InitialHelloReceived` subscriber propagation to `Terminated` (`initial_hello_failed`), first-connect and reconnect wire-ordered `hello` dispatch (`A1/ST1`), `64 KiB` client-side `frame_too_large` guard, reply-timeout isolation without pipe teardown (`C5`), stale-reader `_reconnectNeeded` isolation (`C1`), epoch-tagged `DisconnectedWithEpoch` (`C2`), private handshake pipe (`C3`), pinned `SafeProcessHandle` liveness and atomic dead-Runner `Terminated` (`C4`), malformed JSON / bad `re` error cap, >4 MiB frame abort, rollback-safe `SetMonitorAsync` reconnect replay, and fail-closed `--runner-pid` validation |
| `TelemetryAndCycleTests.cs` | 16 | `(Pid, Gen)` row updates and PID reuse replacement, `ResolveAcyclicParent` cycle breaking, late RAM arrival without fabricated history points, partial-error banner withholding and paused refresh preservation across `PsInfo` / `pslist -t` warnings, double-fail rollback to confirmed state (`M3`), post-reconnect stop on detach during reconnect (`M2`), section-scoped paused refresh (`M4`) and `monitor.status.section` routing (`M5`), default `Processes` and `Connections` ordering with strictly `Add`/`Remove` incremental `CollectionChanged` actions (0 `Reset`, 0 `Move`), static cached `PropertyChangedEventArgs` reuse across all 16 `LiveProcessRow` and 7 `LiveConnectionRow` properties, and persistent chart collection updates |
| `LauncherAndSettingsTests.cs` | 13 | `RunCliInlineAsync` out-of-order `seq` reordering, pre-cancelled token guard (`I3`), `CancelUnconfirmed` and `OutcomeUnknown` states (`I1/I2`), `run.start` timeout settlement to `OutcomeUnknown` plus best-effort `run.cancel` (`I5`), UTF-16 surrogate-safe `AcquireLog` trimming (64 KiB -> 48 KiB), `SettingsService` serialized mutations with `_appliedSeq` dedup, and `D1` single pin authority |
| `ModelsAndFormattingTests.cs` | 15 | `SuiteInstallInfo.FormattedVersion` numeric-only `v` prefix, `HubSettings` `[JsonIgnore]` `ThemePreference` / `BackdropPreference` safe parsing (rejecting numeric/invalid strings while preserving canonical JSON strings), `ToolInfo.ToString()`, `CategoryMeta.For` fallback, `NativeIconExtractor` corrupt BMP recovery, and `LocalPathSafety` NTFS reparse-point checks including zero-side-effect junction `trustedRoot` rejection |
| `ProcessInspectorTests.cs` | 12 | TLC Model 4 `ProcessInspectorService` invariants: monotonic `CurrentSessionId`, stale-reply discard, close/retarget/unload `monitor.inspect.cancel`, lazy `Dlls` and `Handles` loading with `TruncatedReady`, concurrent `Dlls`/`Handles` tab `Exited` propagation dropping late replies, live `(Pid, Gen)` disappearance -> absorbing `Exited`, and protected-PID plus confirmation kill guards |

## Formal TLA+ State-Machine Models (`docs/statecharts/`)

Five curated TLA+ model directories live in-repo under [docs/statecharts/](statecharts/) (30 source `.tla`, `.cfg`, and `.view.mjs` files covering both pre-fix counterexample models and verified fixed models):

- [model1-runner-client](statecharts/model1-runner-client/): `RunnerClient` connection, private handshake pipe, reply-timeout isolation, and `Terminated` lifecycle.
- [model2-live-monitor-sync](statecharts/model2-live-monitor-sync/): `LiveMonitor` ACK-only subscription cache, pause rollback, and post-reconnect reconciliation.
- [model3-pipe-server](statecharts/model3-pipe-server/): `PipeServer` create-before-drop accept loop and `DisconnectNamedPipe` handle-reuse recovery.
- [model4-process-inspector](statecharts/model4-process-inspector/): `ProcessInspectorService` monotonic session guards, unload quiescence, lazy tabs, and protected kill rules.
- [model5-rehydrate-wire-ordering](statecharts/model5-rehydrate-wire-ordering/): `ProcessInboundLine` synchronous wire-ordered `hello` rehydration and `ConnectionEpoch` filtering.

See [STATE_MACHINES.md](STATE_MACHINES.md) for all 10 TLC verification verdicts, state and arrow counts, Mermaid diagrams, and repo-relative regeneration commands.

## Fast Local Build and Staging Loop

Use `Scripts/Build-Release.ps1` with `-SkipInstaller` to build and stage `SysHub.exe` and `SysHub.UI.exe` into `publish\win-x64` without running WiX v5 MSI or Burn packaging:

```powershell
# Full local staging + Rust tests
.\Scripts\Build-Release.ps1 -SkipInstaller

# Rapid UI iteration (skips Rust tests and installers)
.\Scripts\Build-Release.ps1 -SkipInstaller -SkipTests
```

Before finishing, `Build-Release.ps1` enforces hard staging assertions on `publish\win-x64`:

- `SysHub.exe`, `SysHub.UI.exe`, `LICENSE`, `DISCLAIMER.md`, and `THIRD-PARTY-NOTICES.md` exist.
- Stale `SysHub.dll`, `SysHub.pri`, `docs\`, and `*.pdb` files are absent.
- Dieted Windows App SDK binaries (`onnxruntime.dll`, `DirectML.dll`) are absent.
- Test-only `SYSHUB_TEST_ALLOW_ELEVATED_CUSTOM_DIR` is absent from `SysHub.exe`.

## Headless Dark/Light Stills and Demo Recording

`Services/HeadlessDemoRecorder.cs` captures PNG verification stills and 24 FPS H.264 MP4 walkthroughs from a live background `SysHub.UI.exe` window without stealing desktop focus or synthesizing mouse/keyboard input.

### Prerequisites

- **Windows 11 (build `20348+`)**: Required by `GraphicsCaptureItem.TryCreateFromWindowId`.
- **`ffmpeg` on `PATH`**: Required only for MP4 video modes (`dashboard-tour`, `inline-cli`, `experimental`). PNG still modes (`waves23-stills`, `phase2-stills`) encode directly through Win2D `CanvasBitmap.SaveAsync`.

### Zero-Focus-Theft Mechanism

When `SYSHUB_HEADLESS_NO_ACTIVATE=1` (or `SYSHUB_NO_ACTIVATE=1`, or `--headless-demo`) is active:

1. `App.xaml.cs` calls `MainWindow.ShowHeadlessBehindWindows()` instead of `MainWindow.Activate()`.
2. `ShowHeadlessBehindWindows()` adds `WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW` to the window extended style and calls `SetWindowPos(HWND_BOTTOM, ..., SWP_NOACTIVATE | SWP_SHOWWINDOW)` so DWM composites the full window behind active desktop apps without changing `GetForegroundWindow()`.
3. `HeadlessDemoRecorder` attaches `Direct3D11CaptureFramePool.CreateFreeThreaded` and `GraphicsCaptureSession` (`IsCursorCaptureEnabled = false`) to the background HWND and drives page navigation, theme switching (`ElementTheme.Dark` / `ElementTheme.Light`), and demo interactions strictly on the window's `DispatcherQueue`.
4. Fatal startup dialogs (`MessageBoxW`) are suppressed while `noActivate` is set; diagnostics write to `%LOCALAPPDATA%\SysHub\ui-error.log`.

### Building with `ENABLE_HEADLESS_CAPTURE`

`SysinternalsHub.csproj` defines `ENABLE_HEADLESS_CAPTURE` when `/p:EnableHeadlessCapture=true` is passed to MSBuild (or automatically in `Debug` builds):

```powershell
$vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
$msbuild = & $vswhere -latest -prerelease -requires Microsoft.Component.MSBuild -find 'MSBuild\**\Bin\MSBuild.exe' | Select-Object -First 1

# Build WinUI 3 frontend with headless capture enabled
& $msbuild SysinternalsHub.csproj /restore /t:Build /p:Configuration=Release /p:Platform=x64 /p:EnableHeadlessCapture=true /m /nologo /v:minimal

# Copy SysHub.exe alongside the capture-enabled UI build in a scratch folder
$captureDir = Join-Path $env:TEMP 'syshub-capture-bin'
robocopy 'bin\x64\Release\net10.0-windows10.0.22621.0\win-x64' $captureDir /MIR /XF '*.pdb' '*.xml' | Out-Null
Copy-Item 'native\syshub-runner\target\release\SysHub.exe' (Join-Path $captureDir 'SysHub.exe') -Force
```

Do not overwrite `publish\win-x64` with a capture-enabled build when staging release artifacts.

### Capture Modes and Commands

Launch `SysHub.exe` with an isolated `--instance`, `SYSHUB_HEADLESS_NO_ACTIVATE=1`, and `--headless-demo <mode> <outputPath>`. Runner forwards `--headless-demo` to `SysHub.UI.exe` and exits automatically once recording completes (`app.quit` / `headless_demo_done`).

| Mode | Output Target | Description |
| --- | --- | --- |
| `waves23-stills` | Directory (`<dir>\*.png` + `capture.log`) | 12 Dark and Light verification stills: Home (Dark/Light), All Tools Cards and TableView (Dark), Tool Detail PsInfo inline output, Live Monitor Processes (Dark/Light), Process Tree, Connections, Scratchpad, and Settings (Dark/Light) |
| `phase2-stills` | Directory (`<dir>\*.png` + `capture.log`) | 9 stills: Home, Live Monitor Processes, Tree, Connections, Connections IPv6 filter, Scratchpad, All Tools grouped TableView, and PsInfo UTF-16LE inline output |
| `dashboard-tour` | MP4 file (`<file>.mp4` + `.log`) | 24 FPS H.264 walkthrough of Home dashboard, Welcome Tour parallax sweep, and Process Explorer showcase |
| `inline-cli` | MP4 file (`<file>.mp4` + `.log`) | 24 FPS H.264 recording of ClockRes and PsList inline execution |
| `experimental` | MP4 file (`<file>.mp4` + `.log`) | 24 FPS H.264 showcase of Live Monitor Processes, Tree, Connections, grouped All Tools TableView, and Scratchpad |

Example commands:

```powershell
$env:SYSHUB_HEADLESS_NO_ACTIVATE = '1'

# Capture all 12 Dark/Light PNG stills without stealing focus
& (Join-Path $captureDir 'SysHub.exe') --instance demo-stills --headless-demo waves23-stills (Join-Path $env:TEMP 'syshub-stills')

# Capture 24 FPS MP4 demo video (requires ffmpeg on PATH)
& (Join-Path $captureDir 'SysHub.exe') --instance demo-video --headless-demo inline-cli (Join-Path $env:TEMP 'inline-cli.mp4')

# Clean up isolated instance AppData afterward
Remove-Item (Join-Path $env:LOCALAPPDATA 'SysHub-inst-demo-stills') -Recurse -Force -ErrorAction SilentlyContinue
Remove-Item (Join-Path $env:LOCALAPPDATA 'SysHub-inst-demo-video') -Recurse -Force -ErrorAction SilentlyContinue
```

### Why `HeadlessDemoRecorder` Is Excluded from Default Release Builds

Both `Services/HeadlessDemoRecorder.cs` and its startup hook in `App.xaml.cs` are wrapped in `#if DEBUG || ENABLE_HEADLESS_CAPTURE`. Default Release builds (`Build-Release.ps1`) omit `ENABLE_HEADLESS_CAPTURE` so shipped `SysHub.UI.dll` binaries contain zero `HeadlessDemoRecorder` types or strings. Excluding it from production builds:

- Removes `Windows.Graphics.Capture` screen-capture API imports from shipped binaries, avoiding unnecessary antivirus and EDR heuristics.
- Eliminates external `ffmpeg` subprocess spawning from `SysHub.UI.exe`.
- Prevents `--headless-demo` from triggering unattended window capture or UI automation in end-user installations.
