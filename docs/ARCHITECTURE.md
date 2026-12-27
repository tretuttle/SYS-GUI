# SysHub architecture

SysHub is two processes. `SysHub.exe` is a native Win32 host written in Rust, and these documents call it the Runner. `SysHub.UI.exe` is a WinUI 3 client that the Runner starts when it needs a window. The split follows PowerToys: the process that can stay resident is small, and the UI framework is in memory only while a window is open.

SysHub launches the Sysinternals tools that are installed on the PC. The repository and the installers contain no Sysinternals binaries.

## Process ownership

| Concern | `SysHub.exe` (Runner) | `SysHub.UI.exe` (client) |
| --- | --- | --- |
| Implementation | Rust 2024 in `native/syshub-runner`, linked with a static C runtime | C# on .NET 10 and WinUI 3 (`SysinternalsHub.csproj`), Windows App SDK `2.7.2` |
| Lifecycle | The entry point. Exits on tray **Exit**, `WM_CLOSE`, `WM_ENDSESSION`, or `app.quit`. Also exits when the user closes the window and `minimizeToTray` is `false`, which is the default. With `--no-tray`, it always exits when the window closes, and also when the client crashes or cannot start. | Started by the Runner with `--pipe` and `--runner-pid`. A direct launch starts the sibling `SysHub.exe` and exits. **Restart as administrator** in the Process Inspector starts an elevated `SysHub.exe` through a UAC prompt and then sends `app.quit`. |
| Single instance | Owns the `Local\SysHub.v1.<sid>.<medium\|high>[.<instance>]` mutex. A second launch connects as `activator` and sends `ui.open` (`instance.rs`). | None |
| System tray | A hidden top-level window (`tray.rs`) that lists up to 10 pinned tools and adds the icon again after Explorer restarts (`TaskbarCreated`). With `--no-tray`, the window has no icon. | None |
| Settings | One actor thread (`core.rs`) owns `settings.json` and replaces the file atomically with `MoveFileExW` (`settings.rs`) | Sends `settings.patch` and `pin.set` (`SettingsService.cs`). Keeps the window position and size, and whether the user closed the welcome banner, in `%LOCALAPPDATA%\SysHub\ui-state.json` (`UiLocalStateStore`). A named instance uses the folder `SysHub-inst-<name>`. |
| Discovery and catalog | Embedded catalog (`catalog.rs`) and Sysinternals Suite discovery (`discovery.rs`) | Displays the snapshot that the Runner sends. Checks a custom tools folder before it asks the Runner to save the folder (`SysinternalsDiscoveryService.cs`). |
| IPC | Named pipe server (`pipe.rs`) with newline-delimited JSON (`protocol.rs`) | Pipe client with an explicit connection state (`RunnerClient.cs`) |
| Tool execution | Runs hidden CLI tools in Win32 Job Objects (`supervise.rs`). Starts GUI tools, terminals, and links with `ShellExecuteExW` (`launch.rs`). | Starts no Sysinternals process. Sends requests through `ToolLauncherService.cs` and `ProcessInspectorService.cs`. |
| Live Monitor | One sampler thread (`monitor.rs`), strict parsers (`parse.rs`), and an output decoder (`decode.rs`) | Rows, history, and charts (`SysinternalsMonitorStore`, `LiveMonitorPage`) |
| Process Inspector | Runs `sigcheck`, `Listdlls`, `handle`, and `pskill`, and ends process trees, off the actor thread (`inspect.rs`) | Session state and panel (`ProcessInspectorService`, `ProcessInspectorPanel`) |
| Suite installation | Runs `winget` (`acquire.rs`). Also available as `SysHub.exe acquire`. | Shows the output and the result |

If the client process ends without closing its window normally, the Runner stops monitoring, cancels running CLI tools, and stays in the tray. With `--no-tray`, it quits instead.

## Startup order

The client needs longer to start than the Runner, so the Runner starts it first (`start_runner_actor` in `core.rs`):

1. The Runner reads the settings and starts `SysHub.UI.exe`.
2. It finds the Sysinternals tools, opens the pipe, creates the tray window, and starts the Live Monitor thread. The client retries until the pipe is open.
3. It answers the client. In the background, it checks which tools may [start as administrator](SECURITY.md#which-programs-syshub-starts-as-administrator), and sends the catalog again with the results.

If step 2 takes more than 15 seconds, for example because the tools folder is on a server that does not answer, the Runner ends the client that waits and starts a new one after the step.

## Process supervision and shutdown

`Supervisor` (`supervise.rs`) creates two Job Objects. Both set `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`, so Windows ends their processes when the Runner ends for any reason.

- `cli_root` holds the hidden CLI processes: Live Monitor samplers, inline runs, `winget`, and Process Inspector tools.
- `ui_job` holds `SysHub.UI.exe`.

The Runner joins neither job. GUI tools that it starts with `ShellExecuteExW` are outside both jobs and keep running after SysHub exits.

### How a hidden CLI process starts

1. `spawn_hidden_child` calls `CreateProcessW` with `CREATE_SUSPENDED`. The process is created inside `cli_root` through `PROC_THREAD_ATTRIBUTE_JOB_LIST`, and it can inherit three handles only: `NUL` as stdin, and the write ends of the stdout and stderr pipes.
2. The Runner assigns the suspended process to a new Job Object for that run and registers the job with the run's `CancelSignal`.
3. The Runner resumes the process.

Cancelling a run terminates its job, which ends the tool and every process the tool started.

Step 1 can fail with `0xC0070005` for a tool from the Microsoft Store package. This happens when a Store tool that runs outside `cli_root`, such as Process Explorer, already owns the package's shared container job. In that case the Runner creates the process without the job list and relies on the per-run job alone. If this attempt fails with the same code, the Runner waits 50 ms and tries once more. `FallbackSpawnGuard` tracks these processes so that shutdown can end them too.

### Shutdown order

When the Runner quits, `core.rs` does the following:

1. Stops Live Monitor, cancels inline runs and inspections, and broadcasts `app.quitting`.
2. Waits up to 3 seconds for `SysHub.UI.exe` to exit.
3. Cancels an active `winget` operation.
4. Terminates `ui_job`.
5. Waits up to 3 seconds for a fallback process that is still being created, then terminates the fallback CLI jobs and `cli_root`.
6. Sends queued replies for up to 1.8 seconds, then closes the pipe server.
7. Removes the tray icon.

Closing the window during a `winget` operation is a special case. If `minimizeToTray` is `false` or the Runner was started with `--no-tray`, the Runner enters `RunnerShutdownState::QuitAfterAcquire`, lets the installation finish, and then quits. With `--no-tray`, the same happens when the client crashes.

## Sysinternals discovery

`discover_in_env` (`discovery.rs`) finds the installed Sysinternals Suite. An unelevated Runner checks `settings.customToolsDirectory` first. When that setting is not empty, it is the only folder SysHub uses, even if the folder is missing or contains no tools. An elevated Runner ignores the setting. [SECURITY.md](SECURITY.md) explains why.

Without a custom folder, SysHub uses the first location in this list that contains at least one tool from the catalog:

| Tier | Location | Elevated Runner |
| ---: | --- | --- |
| 1 | Microsoft Store package `Microsoft.SysinternalsSuite_8wekyb3d8bbwe`, found through the Windows package API, newest version first | Yes, if the package is under `<ProgramFiles>\WindowsApps` |
| 2 | `<ProgramFiles>\WindowsApps\Microsoft.SysinternalsSuite_*`, newest version first | Yes |
| 3 | WinGet portable package in `<ProgramFiles>\WinGet\Packages`, then in `%LOCALAPPDATA%\Microsoft\WinGet\Packages`, most recently modified first | The first folder only |
| 4 | `<ProgramFiles>\Sysinternals`, `<ProgramFiles(x86)>\Sysinternals`, `C:\Sysinternals`, `C:\SysinternalsSuite`, `C:\Tools\Sysinternals`, `%USERPROFILE%\Sysinternals` | The two Program Files folders only |
| 5 | The first `PATH` folder that contains `procexp.exe`, `pslist.exe`, `procmon.exe`, or the 64-bit version of one of them | No |

After it selects a location, discovery builds the `DiscoverySnapshot`:

1. It uses the `Tools` subfolder when that folder contains a catalog tool, and otherwise the location itself.
2. For a Store package, it reads `AppxManifest.xml`. Entries that point to the `RunUnpackaged.exe` wrapper resolve to the executable in `Tools`. An entry that is not in the catalog appears with a generic description.
3. It scans the folder for executables whose name matches a catalog ID. It prefers `*64.exe` and skips the ARM64 `*64a.exe` files.
4. It sets `installInfo.isFound` only when at least one tool exists on disk.

### Tool icons

The icons of the GUI tools come from the user's own installation. The Runner looks for a PNG in the `Resources` folder of the Store package. For a GUI tool without one, `NativeIconExtractor` reads the icon from the local `.exe` and caches it in `%LOCALAPPDATA%\SysHub\icon-cache`. A tool without an icon shows a glyph.

## Tool catalog

`native/syshub-runner/assets/catalog.json` is compiled into `SysHub.exe` and describes 78 tools: 26 GUI tools and 52 CLI tools. The Runner refuses a catalog whose `schemaVersion` is not `1`.

| Category key | Display name | Tools |
| --- | --- | ---: |
| `process` | Process Utilities | 13 |
| `filedisk` | File & Disk Utilities | 17 |
| `networking` | Networking Utilities | 10 |
| `security` | Security Utilities | 12 |
| `sysinfo` | System Information | 12 |
| `misc` | Miscellaneous | 14 |

- The catalog has 111 command presets. Preset arguments may contain environment variables such as `%SystemRoot%` and `%TEMP%`, which `expand_env_vars` (`launch.rs`) expands when the tool starts. An elevated Runner has [fewer variables and its own `%TEMP%`](SECURITY.md#environment-variables-of-an-elevated-runner).
- 31 tools set `requiresAdminRecommended`.
- `RDCMan` and `procmonc` set `skipEula`, because they do not accept `-accepteula`. Process Monitor CLI (`procmonc`) has `--accept-eula` instead.

Each entry has these fields: `id`, `displayName`, `isGui`, `skipEula`, `category`, `shortDescription`, `longDescription`, `howToUse`, `docsSlug`, `requiresAdminRecommended`, `fallbackGlyph`, and `presets`. Each preset has a `label`, `arguments`, and a `description`. The documentation link for a tool is `https://learn.microsoft.com/en-us/sysinternals/downloads/<docsSlug>`.

## Live Monitor

`MonitorEngine` (`monitor.rs`) runs one background thread. The thread waits on a condition variable, and uses no CPU, until a client selects a section. It takes one sample at a time. A sample can run more than one command.

| Command | When it runs | Timeout |
| --- | --- | ---: |
| `psinfo -nobanner` | The first Processes sample, and again after a rescan or a change to `autoAcceptEula` | 10 s |
| `pslist -nobanner` | Every Processes sample | 15 s |
| `pslist -t -nobanner` | The first Processes sample, every third sample after it, and whenever no tree is cached | 15 s |
| `tcpvcon -a -n -c -nobanner` | Every Connections sample | 10 s |

The Runner adds `-accepteula` to these commands when `autoAcceptEula` is `true`.

Some commands of a Processes sample run at the same time, so that the sample is ready sooner:

- The first `psinfo` runs next to `pslist`. A retry after a failure runs alone, before `pslist`.
- `pslist -t` first runs after `pslist`. If both together take 15 seconds or less, the later ones run next to `pslist`. If such a sample fails, `pslist -t` runs after `pslist` again until the configuration changes. A refresh while Live Monitor is paused always runs them one after the other.

Output goes through `decode.rs`, which detects UTF-16LE, UTF-8, or the Windows OEM code page, and then through `parse.rs`. The Runner broadcasts the result as `monitor.processes` or `monitor.endpoints`. A client that reads slowly receives the newest sample, not a backlog.

### Sampling rules

- **Hardware.** The Runner accepts a `psinfo` result only when at least one field parses. After a failure it retries with a delay that grows from 30 to 300 seconds.
- **CPU.** `pslist` reports cumulative CPU time, so a percentage needs two samples. The Runner measures the time between samples from the elapsed time of PID 4 (`System`). When that interval is missing or outside 0.15 to 30 seconds, CPU values are `null`. System CPU is one minus the share of processor time that the idle process used.
- **Process identity.** Windows reuses process IDs. The Runner increments `gen` for a PID when the name changes, when the elapsed time drops by more than 0.5 seconds, or when the CPU time drops by more than 0.01 seconds. Clients identify a process by the pair of PID and `gen`.
- **Endpoints.** `tcpvcon` does not print port numbers, so several endpoints can look the same. The Runner merges identical rows and reports the number in `count`. The raw totals stay in `totalRawRows`, `ipv4RawRows`, and `ipv6RawRows`.
- **Cadence.** The Runner waits 2 seconds after each sample, or 5 seconds after a sample that took longer than one second. After a first Processes sample that succeeds within one second, it waits 400 ms, so the CPU chart starts early.
- **Pause.** `monitor.refresh` takes one sample while Live Monitor is paused and does not resume polling. If that sample reports an error, the error stays visible.

### Client rendering

`LiveMonitorPage` stays in memory while the window is open. It subscribes when the user opens the page and unsubscribes when the user leaves it, so sampling stops in the background.

The CPU and memory chart uses WinUI `Polyline` and `Polygon` shapes with 30 points of history. The five largest users of memory appear as bars.

All tables use the `TableView` control of the package `WinUI.TableView`. `Controls/HubTable.cs` adds what every table in SysHub shares, such as sorting with the keyboard from a column heading.

- **Processes.** `LiveMonitorPage` keeps the order itself. The default is private memory, largest first. When the user sorts by a column, the page cancels the sort of the table and uses its own. To change the order, it changes which process a row shows, so the table sees no move, and the scroll position stays. When a new sample arrives, it puts the rows back in order, but not more than once a second. A click on a row also holds the order for a second, so a double-click stays on the same process. A sample that arrives in that second updates the numbers, and the rows follow when the second is over. The table has no tree of its own, so for the tree view the page arranges the processes as lines with an indent and a button that opens or closes the branch.
- **Connections.** `SysinternalsMonitorStore` inserts new rows in order of state, updates existing rows in place, and removes rows that ended. A row keeps its position when its value changes. When the user sorts by a column, the table sorts itself. While the connections are grouped by state, the table rebuilds its view when a row comes or goes. The page then restores the selected row and the focus.

`pslist -t` output can contain parent links that form a loop after PID reuse. `ResolveAcyclicParent` drops a parent link that would create a loop or a chain deeper than 64.

## Process Inspector

The Process Inspector shows the signature, loaded DLLs, and open handles of one process, and it can end the process. Before it starts any tool, `classify_process` (`inspect.rs`) opens the process with `PROCESS_QUERY_LIMITED_INFORMATION` and classifies it as alive, exited, access denied, protected, or invalid.

| Facet | Command | Timeout |
| --- | --- | ---: |
| Signature | `sigcheck.exe -nobanner [-accepteula] -q -c -utf8 "<copy of the file>"` | 15 s, and 15 s for the copy |
| DLLs | `Listdlls.exe <pid> -nobanner [-accepteula]` | 30 s |
| Handles | `handle.exe -a -g -v -p <pid> -nobanner [-accepteula]` | 60 s |
| End process | `pskill.exe -nobanner [-accepteula] <pid>` | 15 s |
| End tree | None. The Runner ends the processes itself. | None |

- The overview loads first and shows the path and the command line that Windows reports. The open tab then loads its data, which is the signature for the **Overview** tab. DLLs and handles load when the user opens their tabs. A refresh loads the open tab again, and the other tabs when the user next opens them.
- The Runner returns at most 4,000 handle rows. The total and the counts per handle type cover all handles.
- `handle.exe` prints CSV without quotes, and a file name can look like a whole row. The parser counts a row only when it starts with the file name that Windows reports and the PID, or when the PID is in only one column and an account name with a backslash follows. Handle names may contain commas. If none of the printed rows qualifies, the result is `parse_error`.
- `Listdlls.exe` prints the target's command line before its module table. The parser starts at the last table header, so a command line that imitates a header cannot add false rows to a table that `Listdlls.exe` prints. The parser also compares that header with the command line that Windows reported just before the tool started. If the header can come from the command line, or Windows reported no command line, the result is `parse_error`.
- `sigcheck.exe` checks a path, not a process. Before the Runner starts it, `check_image_file` (`inspect.rs`) asks Windows whether the process runs the file at the image path. If Windows says that it runs another file, the facet fails and no tool starts. If Windows gives no answer, the result carries `runningFileNotConfirmed`. That is the case for an elevated process when the Runner is not elevated, for a protected process, for nearly every Store app, and for a process that ended while the Runner asked. If the Runner cannot open the file for reading, the facet fails. If it cannot open the file for the question, the facet fails too, unless Windows says that the user cannot change the file. The Runner then copies the file that it holds open and gives `sigcheck.exe` the copy, so that no program can put another file at the path in the meantime. [SECURITY.md](SECURITY.md#signature-of-an-inspected-process) describes the copy. A row of `sigcheck.exe` counts only when it names the copy. Any other row gives `parse_error`.
- Closing the panel, selecting another process, or losing the connection cancels the running tool. The user can also cancel the load of DLLs or handles. A request to end the process is not cancelled.
- The panel can copy each command. Ending a process requires a confirmation. The request carries the time at which Windows created the process, and the Runner ends the process only if that time still matches. [SECURITY.md](SECURITY.md#ending-a-process) describes this check and lists the processes that SysHub refuses to end.

## Payload size

The umbrella package `Microsoft.WindowsAppSDK` brings in AI, machine learning, search, and widget components that SysHub does not use. `SysinternalsHub.csproj` references `Microsoft.WindowsAppSDK.WinUI` and `Microsoft.WindowsAppSDK.Runtime` directly and excludes these packages with `ExcludeAssets="all"`:

- `Microsoft.WindowsAppSDK`, which CommunityToolkit and Win2D would otherwise bring in at an older version
- `Microsoft.WindowsAppSDK.AI`
- `Microsoft.WindowsAppSDK.ML`
- `Microsoft.Windows.AI.MachineLearning`
- `Microsoft.WindowsAppSDK.Search`
- `Microsoft.WindowsAppSDK.Widgets`
- `Microsoft.WindowsAppSDK.DWrite`

`Scripts/Build-Release.ps1` leaves out `*.pdb` and `*.xml` files. It fails the build if `onnxruntime.dll`, `DirectML.dll`, a `.pdb` file, or a test-only Runner feature reaches `publish\win-x64`.

To measure the staged payload and the memory of a running instance:

```powershell
Get-ChildItem publish\win-x64 -Recurse -File | Measure-Object Length -Sum
Get-Process SysHub, SysHub.UI | Select-Object Name, Id, PrivateMemorySize64
```

## Related documents

- [IPC_PROTOCOL.md](IPC_PROTOCOL.md) describes the pipe, the methods, the events, and the error codes.
- [SECURITY.md](SECURITY.md) describes the threat model and the privilege boundaries.
- [STATE_MACHINES.md](STATE_MACHINES.md) lists the state machines and the TLA+ results. The specifications are in [statecharts](statecharts/).
- [TESTING_AND_DEMOS.md](TESTING_AND_DEMOS.md) explains how to run the tests and capture demos.
- [FAQ.md](FAQ.md) answers questions about installation, elevation, and removal.
