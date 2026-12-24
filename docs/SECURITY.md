# SysHub Security Model

SysHub launches diagnostic and administrative utilities from a user's local Microsoft Sysinternals Suite installation. Because users may run SysHub unelevated, request per-tool UAC elevation (`runas`), or run `SysHub.exe` elevated as Administrator, SysHub enforces explicit kernel ACLs, privilege boundaries, and strict input validation across both processes.

## Threat Model and Trust Boundaries

| Boundary | Threat | Primary Controls |
| --- | --- | --- |
| Network / SMB -> Named Pipe | Remote client connects to `\\host\pipe\SysHub.v1.*` | `PIPE_REJECT_REMOTE_CLIENTS` on `CreateNamedPipeW` |
| Other local users / sessions -> Named Pipe | Cross-user or cross-session IPC injection | Session-scoped pipe name + protected DACL (`D:P`) granting access only to current user SID |
| Medium-IL process -> High-IL Runner | Same-user Medium-IL malware hijacks elevated Runner IPC, mutex, binary discovery, or file writes | High-IL Mandatory Integrity Label (`S:(ML;;NWNR;;;HI)`), PID-bound `ui` role, cross-IL server token verification, `SHGetKnownFolderPath` trusted roots, NTFS reparse-point checks |
| Unelevated `SysHub.UI.exe` -> `SysHub.exe` | Compromised UI requests arbitrary executable launch, URL open, or NUL-byte bypass | Catalog ID allowlist, named `shell.open` allowlist, NUL-byte rejection, strict `runId` regex, enum validation |
| User-writable folders -> Elevated execution | Tampered `settings.json`, `PATH`, or `customToolsDirectory` executes untrusted code under Administrator token | Elevated Runner ignores user-writable tiers; unelevated `runas` restricts targets to admin-protected roots |
| Hidden CLI children -> Runner handles / lifetime | Child inherits IPC/mutex handles or leaves orphan background processes | `PROC_THREAD_ATTRIBUTE_HANDLE_LIST` (3 handles only) + nested `KILL_ON_JOB_CLOSE` Job Objects |
| Sysinternals EULA consent | Silent license acceptance when user disables `AutoAcceptEula` | Zero registry writes by SysHub; strict `HKCU\Software\Sysinternals` checks before hidden execution |

## Named Pipe and Kernel Object Hardening

### Protected DACL and Mandatory Integrity Labels

`RunnerIdentity::pipe_sddl()` (`native/syshub-runner/src/win32.rs`) constructs an explicit SDDL string passed to `ConvertStringSecurityDescriptorToSecurityDescriptorW`:

- **Medium IL (unelevated)**:
  ```text
  D:P(A;;GA;;;<userSid>)S:(ML;;NW;;;ME)
  ```
- **High IL (elevated)**:
  ```text
  D:P(A;;GA;;;<userSid>)S:(ML;;NWNR;;;HI)
  ```

When applied to a Win32 Named Pipe object, Windows maps Generic All (`GA`) to File All Access (`FA`), yielding a live kernel security descriptor of `D:P(A;;FA;;;<userSid>)S:AI(ML;;NW;;;ME)` (or `NWNR;;;HI` when elevated):

- `D:P` (`SE_DACL_PROTECTED`) blocks inherited ACEs.
- Only `<userSid>` has access; there are zero ACEs for `Everyone`, `Authenticated Users`, `Administrators`, or `Anonymous`.
- When elevated, `S:(ML;;NWNR;;;HI)` enforces No-Write-Up and No-Read-Up at High Mandatory Integrity Level, blocking Medium-IL processes in the same user session from opening the elevated pipe.

### Remote Rejection, Anti-Squatting, and Impersonation Caps

- **`PIPE_REJECT_REMOTE_CLIENTS`**: Set in `create_pipe_instance` (`pipe.rs`), blocking SMB pipe connections (`\\127.0.0.1\pipe\...` and remote hosts) in the kernel.
- **`FILE_FLAG_FIRST_PIPE_INSTANCE`**: Set on the initial `CreateNamedPipeW` call during `PipeServer::start`. If another process already created the pipe name, startup fails closed immediately.
- **Impersonation level cap**: Both `PipeClientConnection` (`SECURITY_SQOS_PRESENT | SECURITY_IDENTIFICATION` in `pipe.rs`) and `RunnerClient` (`TokenImpersonationLevel.Identification` in `Services/RunnerClient.cs`) cap server impersonation so a peer cannot impersonate the client's security token.
- **Handshake timeout**: Unauthenticated clients that fail to complete `hello` within 5 seconds (`HELLO_HANDSHAKE_TIMEOUT`) are terminated with `hello_timeout`, preventing slow-loris thread or handle exhaustion.
- **PID-pinned `ui` role and handle-pinned Runner liveness**: Runner calls `GetNamedPipeClientProcessId` and accepts `role: "ui"` strictly from the PID of the `SysHub.UI.exe` process it spawned (`expected_ui_pid`). Conversely, `SysHub.UI.exe` requires a positive numeric `--runner-pid` argument (failing closed if missing or zero), verifies `GetNamedPipeServerProcessId` matches `--runner-pid` before sending `hello`, and pins a kernel `SafeProcessHandle` (`SYNCHRONIZE | PROCESS_QUERY_LIMITED_INFORMATION`) for `RunnerPid` on connect so `IsTrackedProcessAlive` (`WaitForSingleObject(handle, 0)`) cannot be fooled by OS PID reuse after Runner exits.

## Cross-IL Single-Instance Mutex and Server Verification

Single-instance coordination (`native/syshub-runner/src/instance.rs`) isolates unelevated and elevated sessions by naming both the mutex and pipe with the integrity tag (`medium` vs `high`):

- Mutex: `Local\SysHub.v1.<userSid>.<medium|high>[.<instance>]`
- Pipe: `\\.\pipe\SysHub.v1.<userSid>.s<sessionId>.<medium|high>[.<instance>]`

To defeat cross-IL squatting by a Medium-IL process pre-creating `.high` objects:

1. `CreateMutexW` receives the same explicit `SecurityDescriptor` (`identity.pipe_sddl()`, including the High-IL mandatory label when elevated).
2. Before trusting an existing pipe server, calling `AllowSetForegroundWindow`, sending `ui.open`, or exiting `0`, the secondary activator queries `GetNamedPipeServerProcessId` and inspects the server's process token via `OpenProcessToken` (`TokenUser` SID must equal the current user's SID and `TokenElevation` must match `identity.is_elevated`).

## Trusted System and Program Files Roots

SysHub avoids trusting mutable environment variables (`PATH`, `CWD`, `%ProgramFiles%`, `%ProgramFiles(x86)%`) when locating binaries for privileged operations:

- **Windows system binaries**: `cmd.exe` and `explorer.exe` resolve exclusively through `GetSystemDirectoryW` and `GetWindowsDirectoryW` (`win32.rs`, `launch.rs`).
- **Program Files and LocalAppData trusted roots**: Admin-protected installation roots resolve via Win32 `SHGetKnownFolderPath` (`FOLDERID_ProgramFiles`, `FOLDERID_ProgramFilesX86`) rather than trusting `%ProgramFiles%` or `%ProgramFiles(x86)%` environment overrides. For elevated profile/AppData containment, `local_app_data_directory()` (`win32.rs`) resolves the user's real profile root from `HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\<SID>\ProfileImagePath` (expanding `%SystemDrive%` strictly from kernel `windows_directory()`), remaining immune to `USERPROFILE` and `LOCALAPPDATA` process environment spoofing.
- **Elevated discovery restrictions**: When `is_elevated == true`, `discovery.rs`, `launch.rs`, and `acquire.rs` refuse all user-writable locations:
  - `settings.customToolsDirectory` is ignored (compiled out of default release builds; only enabled in isolated CI test builds with `--features test-elevated-custom-dir` and `SYSHUB_TEST_ALLOW_ELEVATED_CUSTOM_DIR=1`, which `Build-Release.ps1` verifies is absent from `publish\win-x64\SysHub.exe`).
  - User-scope `%LOCALAPPDATA%\Microsoft\WinGet\Packages`, `C:\Sysinternals*`, `%USERPROFILE%\Sysinternals`, and `PATH` are skipped.
  - `%LOCALAPPDATA%\Microsoft\WindowsApps\wt.exe` and `%LOCALAPPDATA%\Microsoft\WindowsApps\winget.exe` are refused; only admin-protected `<ProgramFiles>\WindowsApps\Microsoft.WindowsTerminal_*` and `<ProgramFiles>\WindowsApps\Microsoft.DesktopAppInstaller_*` are eligible.
  - AppModel Store packages must canonicalize strictly inside `<ProgramFiles>\WindowsApps\` (`is_strictly_inside_windowsapps`), rejecting Developer Mode loose packages and symlink escapes.

## NTFS Reparse-Point Protection

A Medium-IL user can create an NTFS directory junction under `%LOCALAPPDATA%` without Administrator privileges. To prevent an elevated Runner or UI process from following a junction to overwrite or rename arbitrary protected files:

- Before creating, writing, atomically replacing (`MoveFileExW`), quarantining (`settings.json.bad`), or appending logs (`runner-error.log`, `ui-error.log`, `icon-cache\*.bmp`), SysHub checks `FILE_ATTRIBUTE_REPARSE_POINT` across the trusted root itself, the app data directory, its parent path chain under LocalAppData, and target files.
- In C# (`Services/LocalPathSafety.cs`), `EnsureSafeDirectory` verifies `trustedRoot` itself with `GetFileAttributesW` and `OpenDirectoryHandleNoFollow` (`FILE_FLAG_OPEN_REPARSE_POINT` + `GetFileInformationByHandle`) BEFORE creating any missing child directories, guaranteeing zero filesystem side effects even when `trustedRoot` itself is a junction. Final handles are also checked with `GetFinalPathNameByHandleW` for strict canonical containment.
- Any path containing a reparse point (junction or symbolic link) is refused cleanly.
- Elevated writes additionally verify the resolved canonical path remains inside the trusted `local_app_data_directory()` profile root without reparse-point traversal.
- Locked startup, junction refusal, and legacy migration safety (`SettingsLoadState`, `settings.rs`): If startup encounters a refused junction/symlink path, a transient `ReadSettingsError::Io` lock on existing `settings.json`, a locked legacy `%LOCALAPPDATA%\SysinternalsSuiteHub\settings.json`, or a deleted locked-legacy fallback, `SettingsStore` transitions to `SettingsLoadState::StartupReadBlocked` or `SettingsLoadState::LegacyMigrationBlocked`, fails safe to `auto_accept_eula = false` (never silently reverting to `true`), and refuses `save()`. While `LegacyMigrationBlocked` is active, subsequent `patch`, `set_pinned`, and `record_recent` calls re-attempt legacy migration before creating `settings.json`, failing cleanly while locked and merging on top of migrated legacy settings once unlocked. When quarantining corrupt JSON, `quarantine_corrupt` increments `.N.bad` suffixes without overwriting existing quarantined backups.

## Unelevated `runas` Root Restrictions

When `SysHub.exe` runs at Medium IL and a launch requests Administrator elevation (`elevated: true` or `settings.defaultRunElevated: true`), executing `ShellExecuteExW(verb="runas")` against a Microsoft-signed terminal (`wt.exe` or `System32\cmd.exe`) would show a trusted Microsoft UAC prompt even if the target tool lived in a user-writable folder.

SysHub closes this gap in `launch.rs`:

1. Terminal resolution passes `runner_is_elevated || run_elevated` to `find_windows_terminal_exe`, so `%LOCALAPPDATA%\Microsoft\WindowsApps\wt.exe` is never passed to `runas`.
2. When `run_elevated && !runner_is_elevated`, Runner verifies that `tool.full_executable_path` canonicalizes inside an admin-protected root before invoking `runas`:
   - `<ProgramFiles>\WindowsApps\`
   - `<ProgramFiles>\WinGet\Packages\`
   - `<ProgramFiles>\Sysinternals\`
   - `<ProgramFiles(x86)>\Sysinternals\`
3. Requests to elevate executables from user-writable locations (`customToolsDirectory`, user-scope WinGet, `C:\Sysinternals`, `%USERPROFILE%\Sysinternals`, or `PATH`) are rejected with `untrusted_elevation_path` instead of showing a UAC prompt.

## `AppxManifest.xml` Containment and Catalog Allowlist

- `parse_appx_manifest` (`discovery.rs`) runs only for verified Microsoft Store packages (`is_store == true`), never for arbitrary `customToolsDirectory` or local folders.
- Manifest `Executable` and `Alias` attributes must contain only normal relative path components (no `..` parent traversal, no drive prefixes, no rooted paths).
- Resolved executable paths are canonicalized and verified to stay strictly within `install_root` (and within `<ProgramFiles>\WindowsApps\` when elevated).
- Directory scanning (`scan_tools_directory`) imports only executables whose canonical stem exists in the embedded 76-tool `catalog.json`. Unrelated `.exe` files in custom or `PATH` directories are never imported or exposed over IPC.

## IPC Input Validation and Command Quoting

- **NUL-byte rejection**: All IPC string inputs (`arguments`, `customToolsDirectory`, `theme`, `backdrop`, `toolId`, `pinnedToolIds`, `recentToolIds`, `target`) reject embedded NUL characters (`\0` / `\u0000`) with `bad_request` before UTF-16 conversion, EULA inspection, or persistence. This prevents C-string truncation attacks such as passing `"\u0000accepteula"` to bypass EULA checks while passing empty arguments to `CreateProcessW`.
- **Settings enum validation**: `theme` (`Default`, `Dark`, `Light`) and `backdrop` (`MicaAlt`, `Mica`, `Acrylic`) are validated against their allowed value sets.
- **Identifier and tool-type checks**: `runId` must match `^[A-Za-z0-9_-]{1,64}$`. `run.start` rejects GUI tools (`isGui == true`) with `bad_request`. `shell.open` accepts only its seven hardcoded target names.
- **Strict quoting and AutoRun suppression**: `quote_windows_arg` (`launch.rs`) implements MSVCRT `CommandLineToArgvW` backslash and quote escaping. `format_wt_terminal_parameters` escapes semicolons (`\;`) for `wt.exe`, passes `/d /k` to `cmd.exe` so `HKCU\Software\Microsoft\Command Processor\AutoRun` cannot execute at High IL during elevated terminal launches, handles `cmd.exe` metacharacters (`&`, `|`, `^`, `(`, `)`, `<`, `>`, `%`, `!`, `;`, `,`, `=`) on spaceless paths, and neutralizes `%VAR%` expansion in executable paths.
- **Minimal handle inheritance**: Hidden CLI children spawned by `supervise.rs` use `PROC_THREAD_ATTRIBUTE_HANDLE_LIST` containing strictly `NUL` stdin, stdout write pipe, and stderr write pipe. Pipe server, mutex, and job handles are never inherited.

## Process Inspector and Termination Guardrails

The Live Monitor Inline Process Inspector (`monitor.inspect`, `monitor.inspect.cancel`, `monitor.kill` in `native/syshub-runner/src/inspect.rs` and `Services/ProcessInspectorService.cs`) enforces five defensive boundaries:

- **Preflight classification and parser injection hardening**: `classify_process` inspects the target via `OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION)`, `GetExitCodeProcess`, and `QueryFullProcessImageNameW` before spawning Sysinternals CLIs, classifying invalid (`PID 0`), exited, access-denied, and protected targets cleanly and re-verifying liveness on `handle.exe` empty exit-1 output and `Listdlls` `"No matching processes were found."` output (so live processes report `access_denied` instead of `exited`). `parse_listdlls_output` anchors on the last exact `Base Size Path` header via `rposition` to prevent spoofed DLL rows inside a process's command line, and `parse_handle_csv` validates handle fields with strict ASCII hex checks.
- **Protected PID deny-list and fail-closed `End tree` ancestor protection**: Both `ProcessInspectorService.IsProtectedPid` and Runner (`core.rs`, `inspect.rs`) block termination of `{0, 4, runner_pid, ui_pid}` (`PID 0` returns `invalid_pid`; `PID 4`, `SysHub.exe`, and `SysHub.UI.exe` return `protected_pid`). For `tree == true` (`End tree`), Runner additionally runs `is_self_or_ancestor_pid_of_any` (`CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS)` in `win32.rs`), which walks arbitrary ancestor depths using a cycle-safe `HashSet` (no 64-depth fail-open cap), fails closed (`true`) if the snapshot fails or is empty, and rejects any ancestor PID of `runner_pid` or `ui_pid` (such as the launching shell or Explorer) with `protected_pid` before spawning `pskill.exe`.
- **Explicit confirmation and local-only `pskill`**: `monitor.kill` rejects any request where `confirmed != true` with `bad_request`. The UI gates `End process` and `End tree` behind a `ContentDialog` confirmation and locks buttons during `IsKillInFlight`. Runner formats a local numeric `u32` PID directly (`pskill.exe [-t] -nobanner [-accepteula] <pid>`) and never passes remote `\\computer` targets or arbitrary strings.
- **Bounded output and nested Job Object supervision**: `maxHandleRows` is hard-capped at `4000`, per-CLI timeouts cap runaway samplers (15 s `sigcheck`, 30 s `Listdlls`, 60 s `handle`, 15 s `pskill`), and each facet runs under `[cli_root]` + `CREATE_SUSPENDED` + a fresh per-facet nested `run_job` (falling back on `0xC0070005` when an external detached Store GUI tool owns the AppX container to a `PROC_THREAD_ATTRIBUTE_HANDLE_LIST`-only `CREATE_SUSPENDED` spawn gated by `FallbackRegistry` / `FallbackSpawnGuard` with a fresh `KILL_ON_JOB_CLOSE` `run_job` tracked by `CancelSignal` and drained by `Supervisor::terminate_all_cli`) so cancel, close, retarget, unload, disconnect, or mid-spawn shutdown immediately terminates child trees with zero suspended orphans and without affecting external detached Store GUI processes.
- **EULA honesty**: `sigcheck`, `Listdlls`, `handle`, and `pskill` obey the same `autoAcceptEula` rule as inline runs and Live Monitor samplers, returning `eula_required` when `autoAcceptEula` is `false` and the corresponding `HKCU\Software\Sysinternals` subkey is absent.

## EULA Honesty (`AutoAcceptEula = false`)

SysHub never writes to `HKCU\Software\Sysinternals`. Only Microsoft's Sysinternals utilities record `EulaAccepted = 1` when invoked with `-accepteula` or accepted in their own UI.

When the user sets `autoAcceptEula` to `false`:

- `build_arguments` omits `-accepteula` on GUI launches, terminal launches, inline runs, Live Monitor samplers, and Process Inspector CLIs.
- Before spawning hidden Live Monitor samplers (`psinfo`, `pslist`, `tcpvcon`), `monitor.rs` checks `HKCU\Software\Sysinternals\<Key>\EulaAccepted == 1` (`PsInfo`, `PsList`, `TCPView`). If absent, it emits `monitor.status` with `state: "eula_required"` instead of hanging on a hidden dialog.
- Before spawning a hidden inline CLI run (`run.start`) or Process Inspector CLI (`monitor.inspect`, `monitor.kill`), Runner checks `is_tool_eula_accepted` (mapping tool IDs to their exact Sysinternals registry keys, including `TCPView` for `tcpvcon`, `Autoruns` for `autorunsc`, `Regsize` for `ru`, `PendMove` for `pendmoves`, `LoadOrder` for `LoadOrdC`, `NotMyFault` for `notmyfaultc`, `Handle` for `handle`, `ListDLLs` for `Listdlls`, `Sigcheck` for `sigcheck`, and `PsKill` for `pskill`). Unless `skipEula` is `true` (`RDCMan`) or the user explicitly included `-accepteula` in `arguments`, Runner returns `eula_required` without spawning the binary.

## Release Build and Supply Chain Controls

- Production `SysHub.exe` compiles without `test-elevated-custom-dir`, and `Build-Release.ps1` inspects the staged binary to assert `SYSHUB_TEST_ALLOW_ELEVATED_CUSTOM_DIR` is absent.
- Production `SysHub.UI.dll` compiles without `ENABLE_HEADLESS_CAPTURE`, excluding `HeadlessDemoRecorder` (screen capture and `ffmpeg` invocation) from shipped binaries.
- Release builds publish LF-only `SHA256SUMS.txt` and GitHub Artifact Build Provenance Attestations (`actions/attest-build-provenance@v2`) verifiable with `gh attestation verify`.
