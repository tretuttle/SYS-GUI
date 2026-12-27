# Testing and demo capture

SysHub has Rust tests for the Runner and xUnit tests for the C# client. `cargo test` and `dotnet test` print how many. This page does not state the numbers, because they change with most changes to the code.

## Rust tests

The tests are in `native/syshub-runner`:

- `tests/parsers_and_decode.rs` tests parsers, decoding, discovery, settings, command-line quoting, the installation plan, and the JSON of the events. The sample tool output in `tests/fixtures` is invented. `generate_fixtures.py` in that folder writes it.
- `tests/runner_integration.rs` starts the real `SysHub.exe` and tests it over its pipe. It covers the single instance, roles, opening the window, output order under load, cancellation, Live Monitor, the Process Inspector, refused requests, Job Objects, shutdown, and the tray icon.
- `tests/ux_inspect_acquire.rs` tests what the Process Inspector reads and refuses, the result of an installation, and how arguments reach a tool in a terminal.
- `tests/trust_rule.rs` tests which programs SysHub may start as administrator, and what it says when it refuses one. Most of these tests answer the questions about permissions and signatures themselves. They never request elevation.
- `tests/perf_regressions.rs` fails when decoding, parsing, or building an event makes more heap allocations than its limit.
- `src/core.rs` has unit tests for what the Runner does when its window closes, crashes, or cannot start. `src/main.rs` has unit tests for the command line, `src/monitor.rs` for the first samples of Live Monitor, and `src/supervise.rs` for the environment and the pipes of child processes.

Run lint and tests from the repository root:

```powershell
Push-Location native\syshub-runner
cargo clippy --locked --all-targets -- -D warnings
cargo clippy --locked --all-targets --features test-elevated-custom-dir -- -D warnings
cargo build --release --locked --example fake_tool --bin SysHub
cargo test --release --locked -- --test-threads=1
Pop-Location
```

- Build `fake_tool` first. The integration tests start it in place of a Sysinternals tool.
- Keep `--test-threads=1`. The integration tests measure time and count processes, so they disturb each other when they run in parallel.
- The integration tests start real Runners without a tray icon. Only `tray_taskbar_created_readds_icon_successfully` shows an icon and a notification. It needs a taskbar, so it does nothing unless `SYSHUB_TEST_TRAY` is `1`.
- `cargo test` skips `runner_reports_command_line_and_restriction_over_its_pipe`. To run it, use `cargo test --release --locked --test ux_inspect_acquire -- --ignored` in `native\syshub-runner`.
- `cargo test` also skips 6 tests in `tests/trust_rule.rs`. The reason next to each `#[ignore]` says what the test needs, such as administrator rights, the Microsoft Store package, or an installed SysHub.
- Some integration tests also run tools from the installed Sysinternals Suite. `live_protocol_smoke_and_ui_role_pid_enforcement` accepts any copy of the suite. The others need the Microsoft Store package and accepted tool licenses. Without what they need, these tests skip those parts and pass. Set `SYSHUB_REQUIRE_LIVE_SUITE` to any value to make them fail instead.

### Use a separate target folder

A second Cargo process that uses the same target folder waits for the first one. To run tests next to another build, use a temporary folder:

```powershell
$testTarget = Join-Path $env:TEMP 'syshub-cargo-test'
Push-Location native\syshub-runner
cargo build --release --locked --target-dir $testTarget --example fake_tool --bin SysHub
cargo test --release --locked --target-dir $testTarget -- --test-threads=1
Pop-Location
Remove-Item $testTarget -Recurse -Force
```

### Run the tests elevated

An elevated `SysHub.exe` ignores `customToolsDirectory`, as [SECURITY.md](SECURITY.md) explains. It also starts no tool that fails the [checks for a start as administrator](SECURITY.md#which-programs-syshub-starts-as-administrator), and `fake_tool.exe` fails them. An elevated shell or CI runner must therefore enable the Cargo feature `test-elevated-custom-dir`. With the feature and `SYSHUB_TEST_ALLOW_ELEVATED_CUSTOM_DIR=1`, an elevated SysHub accepts the setting and the unsigned stand-in. The integration tests set the variable for each `SysHub.exe` that they start. Tests that start a stand-in from the test program itself need it in the shell too.

Build the feature into its own folder, so that it never reaches a release build:

```powershell
Push-Location native\syshub-runner
cargo build --release --locked --features test-elevated-custom-dir --target-dir target\ci-test --example fake_tool --bin SysHub
$env:SYSHUB_TEST_ALLOW_ELEVATED_CUSTOM_DIR = '1'
cargo test --release --locked --features test-elevated-custom-dir --target-dir target\ci-test -- --test-threads=1
Remove-Item Env:SYSHUB_TEST_ALLOW_ELEVATED_CUSTOM_DIR
Pop-Location
```

`Scripts/Build-Release.ps1` does this when you start it from an elevated shell.

## C# tests

The tests in `tests/SysinternalsHub.Tests` compile the client's services and models directly and connect them to a mock pipe server. They open no window and show no UAC prompt.

```powershell
dotnet test tests\SysinternalsHub.Tests\SysinternalsHub.Tests.csproj
```

| Test file | Coverage |
| --- | --- |
| `RunnerProtocolTests.cs` | JSON names and shapes of requests, replies, and events, checked against samples written by hand from `protocol.rs`. A change in `protocol.rs` alone does not fail these tests. The tests write most request payloads themselves, so they do not check what `RunnerClient.cs` sends. |
| `RunnerClientStateMachineTests.cs` | Connecting, reconnecting, rejection, timeouts, frame limits, malformed frames, event order, and command-line validation |
| `TelemetryAndCycleTests.cs` | Live Monitor rows, process ID reuse, parent loops, table order, pause and refresh, and rollback of failed changes |
| `LiveMonitorPresentationTests.cs` | Chart axes, filters, sort order, column widths, and number formats in Live Monitor |
| `LauncherAndSettingsTests.cs` | The installation log, settings changes, and catalog rescans |
| `UxWorkflowTests.cs` | Inline runs, which tools may start as administrator, the restart as administrator, installation states, and the custom tools folder |
| `ModelsAndFormattingTests.cs` | Settings values, version text, categories, tool search, `ui-state.json`, icon extraction, and refusal of NTFS junctions |
| `UiVisualSystemTests.cs` | Transparency and size of extracted icons, the text for the installed suite, copied commands, and shared styles in the XAML files |
| `ProcessInspectorTests.cs` | Sessions, late replies, tab loading, refresh, notices, ended processes, protected processes, and the check before a process is ended |
| `PerfBenchmarkTests.cs` | Memory allocations and change events in the data path of Live Monitor. `SYSHUB_PERF_ITERATIONS=300` turns on a run that also records times. |

## Regression gate

`docs/perf/Invoke-Gate.ps1` runs lint, tests, and the builds of both programs with one command, and prints one table of the results. Run it from the repository root:

```powershell
# Level Unit is the default. It starts no SysHub.exe
pwsh docs\perf\Invoke-Gate.ps1

# Level Full also runs the integration tests and a benchmark, which start real Runners
pwsh docs\perf\Invoke-Gate.ps1 -Level Full -RequireLiveSuite
```

`-RequireLiveSuite` sets `SYSHUB_REQUIRE_LIVE_SUITE`. No level runs the elevated tests or the tests that `cargo test` skips. [BENCHMARKS.md](perf/BENCHMARKS.md#run-the-regression-gate) describes the levels and the benchmarks.

## TLA+ models

[statecharts](statecharts/) contains 10 specifications for five parts of SysHub. [STATE_MACHINES.md](STATE_MACHINES.md) presents the results and the command that checks them.

## Isolated instances

Use `--instance <name>` when you start `SysHub.exe` for a manual test. The instance gets its own mutex, pipe, and settings, so it runs next to an installed SysHub.

```powershell
.\publish\win-x64\SysHub.exe --instance dev-probe --no-ui
```

| Resource | Name |
| --- | --- |
| Mutex | `Local\SysHub.v1.<sid>.<medium\|high>.dev-probe` |
| Pipe | `\\.\pipe\SysHub.v1.<sid>.s<session>.<medium\|high>.dev-probe` |
| Settings, `ui-state.json`, and Runner log | `%LOCALAPPDATA%\SysHub-inst-dev-probe\` |
| Tray window class | `SysHubTrayHostClass_dev-probe` |

- `--no-ui` starts the Runner without a window and enables the `client` role for scripts.
- `--no-tray` starts the Runner without a tray icon, for automated runs. The Runner then also quits when its window closes, crashes, or cannot start. If it is installing the suite, it finishes that first.
- The client saves `ui-state.json` in the folder of the instance. The file holds the size and position of the window and whether you closed the welcome banner. The client writes `ui-error.log` and `icon-cache` to `%LOCALAPPDATA%\SysHub` for every instance.
- If the Runner cannot start, it writes the reason to `%LOCALAPPDATA%\SysHub\runner-error.log` for every instance.
- Delete `%LOCALAPPDATA%\SysHub-inst-<name>` after the test.

## Build and stage locally

`Scripts/Build-Release.ps1` builds both programs and copies them to `publish\win-x64`. It first deletes `obj`, `bin\x64\Release`, `publish\win-x64`, `dist`, and the `bin` and `obj` folders of both installer projects.

```powershell
# Lint, build, run the Rust tests, and stage
.\Scripts\Build-Release.ps1 -SkipInstaller

# Lint, build, and stage, without the Rust tests
.\Scripts\Build-Release.ps1 -SkipInstaller -SkipTests
```

The script fails unless `publish\win-x64` meets these conditions:

- It contains `SysHub.exe`, `SysHub.UI.exe`, `LICENSE`, `DISCLAIMER.md`, and `THIRD-PARTY-NOTICES.md`.
- Its `notices` folder contains the notices of `Microsoft.WindowsAppSDK.Runtime`, `Microsoft.WindowsAppSDK.WinUI`, `Microsoft.Web.WebView2`, and, in a self-contained build, `Microsoft.NETCore.App.Runtime.win-x64`.
- It contains no `SysHub.dll`, `SysHub.pri`, `docs` folder, or `.pdb` file.
- It contains no `onnxruntime.dll` or `DirectML.dll`.
- `SysHub.exe` does not contain the text `SYSHUB_TEST_ALLOW_ELEVATED_CUSTOM_DIR`.

## Refresh after UI or performance changes

1. If the UI changed, first update the element names that `Scripts/demo/shots.json` and `Services/HeadlessDemoRecorder.cs` use. Then regenerate the stills and clips under `docs/media/screens` and `docs/media/clips`:

	```powershell
	pwsh Scripts/Capture-Demos.ps1
	pwsh Scripts/brand/Build-BrandAssets.ps1
	```

	The second command renders the social preview and the README hero from the new stills.

	[DEMO_CAPTURE.md](DEMO_CAPTURE.md) describes the requirements and the privacy checks.

2. If the memory use or the size of the payload changed, measure them again with the commands in [ARCHITECTURE.md](ARCHITECTURE.md#payload-size). Update the numbers in `README.md` and in [FAQ.md](FAQ.md#what-keeps-running-after-i-close-the-window).

3. Check links, anchors, and counts, and correct each line that the script reports:

	```powershell
	pwsh Scripts/Test-Docs.ps1
	```

## Demo capture

`Services/HeadlessDemoRecorder.cs` opens the pages and captures the stills and clips for the documentation. It is compiled only in debug builds or with `/p:EnableHeadlessCapture=true`, so a default release build does not contain it. CI compiles that configuration, so a change to a page cannot break the code of the recorder unnoticed. The recorder finds elements by name when it runs, so CI does not notice when a page renames an element that the recorder or `Scripts/demo/shots.json` names.

[DEMO_CAPTURE.md](DEMO_CAPTURE.md) explains how to capture, what the script checks, and how private data stays out of the pictures.
