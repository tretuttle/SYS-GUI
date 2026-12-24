# SysHub

A PowerToys-style launcher and inline console for Microsoft Sysinternals Suite.

SysHub is an independent, unofficial open-source project and is not affiliated with Microsoft Corporation. No Microsoft Sysinternals binaries or Microsoft Sysinternals icons are included in this repository or its installers. Self-contained releases bundle only SysHub's own binaries, the .NET and Windows App SDK runtimes, and original MIT-licensed CLI icons in `Assets/CliIcons`. See [DISCLAIMER.md](DISCLAIMER.md).

## Architecture

SysHub uses a PowerToys-style two-process split:

- **`SysHub.exe` (native Rust Runner)**: Primary entry point and lightweight resident host (~1.2 MiB CRT-static binary, ~2.5 to 2.6 MiB private bytes idle in the system tray). Owns single-instance activation, the Win32 tray icon with `TaskbarCreated` recovery, atomic `settings.json` persistence, 5-tier Sysinternals discovery, duplex NDJSON v1 Named Pipe IPC, nested Win32 Job Object CLI and Process Inspector supervision (zero orphaned CLI processes while detached GUI tools survive Runner exit), single-flight Live Monitor sampling and parsing, and `SysHub.exe acquire`.
- **`SysHub.UI.exe` (thin WinUI 3 client)**: Built on .NET 10 and `Windows App SDK 2.7.1-experimental` (dieted to 184.97 MiB without AI, ML, ONNX, DirectML, Search, Widgets, or DWrite sub-packages). Spawned on demand by `SysHub.exe` and exits cleanly when closed to tray, freeing WinUI 3 memory until reopened.

## Features

- Single dashboard, categorized sidebar, and Cards or grouped `TableView` views for all 76 Sysinternals utilities (26 GUI apps and 50 CLI tools), with pinned Quick Access and a Win32 tray menu.
- CLI-backed Live Monitor powered directly by locally installed Sysinternals utilities (`pslist`, `pslist -t`, `psinfo`, and `tcpvcon -a -n -c`) with zero-leak native WinUI vector CPU and private memory charts, a collapsible process tree with `(Pid, Gen)` reuse tracking, active IPv4/IPv6 endpoints aggregated under `Count` alongside a quick button to launch [TCPView](https://learn.microsoft.com/en-us/sysinternals/downloads/tcpview) for full port inspection, and a lazily loaded `InkCanvas` scratchpad.
- Inline Live Monitor Process Inspector (`Controls/ProcessInspectorPanel`) backed by `sigcheck`, `Listdlls`, `handle`, and `pskill`: inspect Authenticode signatures, loaded DLLs, and open handles (up to 4,000 rows with type counts and filtering), copy exact CLI commands, or terminate non-protected processes/trees behind explicit confirmation dialogs.
- Interactive icon tour and per-tool detail pages with 106 curated command presets.
- Inline CLI runner that streams decoded UTF-16LE, UTF-8, and Windows OEM/DBCS output with bounded backpressure and instant cancellation, or launches tools in Windows Terminal or Command Prompt (normal or elevated).
- Automatic 5-tier discovery of Microsoft Store MSIX installs (tracking Store updates automatically), machine and user WinGet portable installs, local ZIP folders, and `PATH`, plus optional one-click install or update of the official Microsoft Sysinternals Suite via WinGet or Microsoft Store.

## Documentation

- [Architecture](docs/ARCHITECTURE.md): Process ownership split, 5-tier discovery waterfall, embedded 76-tool catalog, Live Monitor and Process Inspector pipelines, native vector charts, and payload dieting.
- [IPC Protocol (NDJSON v1)](docs/IPC_PROTOCOL.md): Named Pipe naming, framing limits, roles, all 19 RPC methods (including `monitor.inspect`, `monitor.inspect.cancel`, and `monitor.kill`), all 13 events, and error codes.
- [Security Model](docs/SECURITY.md): Threat model, SDDL protected DACLs, cross-IL mutex and token checks, trusted roots, NTFS reparse-point guards, unelevated `runas` rules, protected PID enforcement, and EULA honesty.
- [State Machines](docs/STATE_MACHINES.md): Lifecycle state-machine catalog and 5 TLC-verified formal models (specs in [docs/statecharts/](docs/statecharts/)).
- [Testing and Demos](docs/TESTING_AND_DEMOS.md): Rust (62 tests) and C# xUnit (`tests/SysinternalsHub.Tests`, 91 tests) suites (153 automated tests total), in-repo TLA+ model specs, isolated `--instance` and `--target-dir` runs, and zero-focus-theft headless capture.

## Install

Download from [GitHub Releases](https://github.com/tretuttle/SYS-GUI/releases):

- **`SysHubSetup-x64.exe`**: WiX v5 Burn installer. Installs the self-contained MSI and optionally runs `SysHub.exe acquire` to install the official Sysinternals Suite via WinGet if missing. Uninstalling SysHub leaves Sysinternals untouched.
- **`SysHub-x64.msi`**: Per-machine MSI (`msiexec /i SysHub-x64.msi /qn`).
- **`SysHub-portable-x64.zip`**: Self-contained portable archive (run `SysHub.exe`).

Releases are currently unsigned, so SmartScreen may prompt on first run. Verify downloads using `SHA256SUMS.txt` and GitHub build provenance attestations:

```powershell
# Verify SHA-256 hash against SHA256SUMS.txt
Get-FileHash .\SysHubSetup-x64.exe -Algorithm SHA256

# Verify GitHub Artifact Build Provenance Attestation (requires GitHub CLI)
gh attestation verify .\SysHubSetup-x64.exe --repo tretuttle/SYS-GUI
```

## Build and Test

Requires Windows 10 (19041+) or Windows 11 x64, Visual Studio 2022+ (.NET desktop workload / MSBuild), the .NET 10 SDK, and the stable Rust toolchain (`x86_64-pc-windows-msvc`).

```powershell
# Full release build (MSI, Burn installer, portable ZIP, SHA256SUMS.txt in dist\)
.\Scripts\Build-Release.ps1 -Version 1.0.0.0

# Fast local dev loop (stages SysHub.exe + SysHub.UI.exe into publish\win-x64)
.\Scripts\Build-Release.ps1 -SkipInstaller

# Fast UI-only staging loop (skips Rust tests)
.\Scripts\Build-Release.ps1 -SkipInstaller -SkipTests
```

Run the automated test suites directly:

```powershell
# Rust Runner lint, parser/fixture tests, and live integration tests
Push-Location native\syshub-runner
cargo clippy --all-targets -- -D warnings
cargo clippy --all-targets --features test-elevated-custom-dir -- -D warnings
cargo build --release --locked --example fake_tool --bin SysHub
cargo test --release --locked -- --test-threads=1
Pop-Location

# C# xUnit protocol, state-machine, telemetry, launcher, and model tests
dotnet test tests\SysinternalsHub.Tests\SysinternalsHub.Tests.csproj
```

See [docs/TESTING_AND_DEMOS.md](docs/TESTING_AND_DEMOS.md) for elevated CI runs (`test-elevated-custom-dir`), isolated `--target-dir` and `--instance` flags, and headless Dark/Light still and video recording.

## Legal

- SysHub source and original artwork (`Assets/CliIcons`, logo, icons): [MIT License](LICENSE)
- Third-party libraries and runtimes: [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)
- Microsoft, Windows, Sysinternals, PowerToys, and all Microsoft Sysinternals tool names and icons are property of Microsoft Corporation ([Sysinternals License Terms](https://learn.microsoft.com/en-us/sysinternals/license-terms)).
