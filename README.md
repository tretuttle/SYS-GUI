<p align="center">
	<img src="Assets/SysHubLogo.png" width="96" height="96" alt="SysHub logo">
</p>

<h1 align="center">SysHub</h1>

<p align="center">
	<strong>Find and run your Sysinternals tools from one window.</strong><br>
	SysHub is an unofficial launcher and console for the Microsoft Sysinternals Suite. It runs CLI tools in its window, shows live processes and connections, and uses the copy of the suite that you already have.
</p>

<p align="center">
	<a href="https://github.com/tretuttle/SYS-GUI/actions/workflows/ci.yml"><img src="https://github.com/tretuttle/SYS-GUI/actions/workflows/ci.yml/badge.svg?branch=main" alt="CI status"></a>
	<a href="LICENSE"><img src="https://img.shields.io/badge/license-MIT-blue" alt="MIT license"></a>
	<a href="#requirements"><img src="https://img.shields.io/badge/Windows-10%20%7C%2011%20x64-blue" alt="Windows 10 and Windows 11, x64"></a>
</p>

<p align="center">
	<img src="docs/media/brand/hero-split.png" alt="The SysHub window, half in the light theme and half in the dark theme, with pinned Sysinternals tools and one-click commands">
</p>

<p align="center">
	<a href="#install">Install SysHub</a> or <a href="docs/media/clips/tour.gif">watch the tour</a>.
</p>

## What SysHub adds

SysHub adds search, command presets, output that you can read and copy in the window, and a live view of processes and connections. Without it, you have to know which tool you need and what to type.

SysHub works with the copy of the Sysinternals Suite that you already use:

- The [ZIP file](https://learn.microsoft.com/en-us/sysinternals/downloads/sysinternals-suite) is a folder of tools that you unpack yourself.
- The [Microsoft Store app](https://learn.microsoft.com/en-us/sysinternals/downloads/microsoft-store) adds the GUI tools to the Start menu and puts every tool on your `PATH`.
- The [WinGet package](https://github.com/microsoft/winget-pkgs/tree/master/manifests/m/Microsoft/Sysinternals/Suite) downloads the same ZIP file and installs the tools as portable programs.

SysHub does not replace the tools, and it does not include them. Microsoft [does not offer licenses to distribute them](https://learn.microsoft.com/en-us/sysinternals/license-faq), so SysHub finds your copy and runs it.

## Features

### Find a tool by what it does

<p align="center">
	<picture>
		<source media="(prefers-color-scheme: dark)" srcset="docs/media/screens/all-tools-dark.png">
		<source media="(prefers-color-scheme: light)" srcset="docs/media/screens/all-tools-light.png">
		<img src="docs/media/screens/all-tools-dark.png" alt="The SysHub catalog with a short description of each Sysinternals tool">
	</picture>
</p>

SysHub covers 78 Sysinternals tools: 26 GUI tools and 52 CLI tools. Search looks at the name, the file name, the category, and the description. Type `open file` to find Handle, or `startup` to find Autoruns.

Pin the tools that you use most to keep them on the home page. The tray menu shows the first 10.

### Run CLI tools in the window

<p align="center">
	<img src="docs/media/clips/inline-cli.gif" alt="A Sysinternals CLI tool printing its output inside the SysHub window">
</p>

SysHub has a box for your own arguments, and command presets for 48 of the 52 CLI tools. A preset fills in the box, and **Run** starts the tool. Of these presets, 37 only show a tool's help. One preset is `autorunsc -a l -m -nobanner`, which lists the programs that start when you sign in and leaves out Microsoft's own entries.

Output appears while the tool runs. You can copy it, or stop the tool along with its child processes. Some tools, such as `psinfo`, write UTF-16 when their output is redirected. SysHub detects the encoding, so the text stays readable.

You can also open the same command in Windows Terminal or Command Prompt. With administrator rights, it always opens in Command Prompt. A tool in the window always has the same rights as SysHub.

### Watch processes and connections

<p align="center">
	<img src="docs/media/clips/live-monitor.gif" alt="Live Monitor charts updating while processes run, then the Process Inspector opening">
</p>

Live Monitor runs `pslist`, `psinfo`, and `tcpvcon` from your copy of the suite and shows the results as charts and tables. It takes a new sample about 2 seconds after the last one, or after 5 seconds when sampling is slow, and it stops when you leave the page.

### Inspect a process

<p align="center">
	<picture>
		<source media="(prefers-color-scheme: dark)" srcset="docs/media/screens/process-inspector-dark.png">
		<source media="(prefers-color-scheme: light)" srcset="docs/media/screens/process-inspector-light.png">
		<img src="docs/media/screens/process-inspector-dark.png" alt="The Process Inspector showing the file details and signature of one process">
	</picture>
</p>

Pick a process to see its signature from `sigcheck`, its DLLs from `Listdlls`, and up to 4,000 of its handles from `handle`. You can also copy the command behind each view. It names the tool without its folder, so it runs in a terminal only if the tools are on your `PATH`.

SysHub asks you to confirm before it ends a process. It then checks the process again, and ends nothing unless it can confirm that the same program still has that process ID. It refuses to end the System process or itself.

## Requirements

SysHub needs x64 Windows 10 build 19041 or later, or Windows 11.

It also needs a copy of the Sysinternals Suite. SysHub looks for the Store app first, and then for the WinGet package. After that, it checks folders such as `C:\Program Files\Sysinternals` and `C:\Sysinternals`, and then your `PATH`. If your copy is somewhere else, set the folder in SysHub's settings. If you do not have a copy, SysHub can install one from the Microsoft Store or WinGet.

The Sysinternals tools have their own requirements. For the current [Process Explorer](https://learn.microsoft.com/en-us/sysinternals/downloads/process-explorer), [Process Monitor](https://learn.microsoft.com/en-us/sysinternals/downloads/procmon), and [Sigcheck](https://learn.microsoft.com/en-us/sysinternals/downloads/sigcheck), Microsoft lists Windows 11 or Windows Server 2019 and later. SysHub uses Sigcheck to show signatures, so that view may not work on Windows 10.

## Install

[![Latest release](https://img.shields.io/github/v/release/tretuttle/SYS-GUI)](https://github.com/tretuttle/SYS-GUI/releases)

Each release on the [Releases page](https://github.com/tretuttle/SYS-GUI/releases) has three downloads. Take one of them, and `SHA256SUMS.txt` with it. If the page is empty, [build SysHub from source](#build-from-source).

| File | Choose it when |
| --- | --- |
| `SysHubSetup-x64.exe` | You want a standard installer. |
| `SysHub-x64.msi` | You deploy software with a script or a management tool. To install it without prompts, run `msiexec /i SysHub-x64.msi /qn` as administrator. |
| `SysHub-portable-x64.zip` | You do not want an installer. Unpack it and run `SysHub.exe`. |

None of them installs the Sysinternals Suite. If your PC has no copy, SysHub offers to install one after it starts.

The checksum shows that the file arrived intact. Run these lines in the download folder, and look for `True`:

```powershell
$file = 'SysHubSetup-x64.exe'
$expected = (Select-String -Path SHA256SUMS.txt -SimpleMatch "  $file").Line.Split(' ')[0]
(Get-FileHash $file -Algorithm SHA256).Hash -eq $expected
```

The attestation shows that GitHub Actions built the file from this repository. To check it, you need the [GitHub CLI](https://cli.github.com/), signed in to a GitHub account:

```powershell
gh attestation verify .\SysHubSetup-x64.exe --repo tretuttle/SYS-GUI
```

The downloads are not code-signed, so SmartScreen may show **Windows protected your PC**. Select **More info**, and then select **Run anyway**. Your organization can turn that choice off. If Smart App Control is on, Windows 11 blocks an unsigned app that it does not recognize. It has [no exception for a single app](https://support.microsoft.com/en-us/windows/security/threat-malware-protection/smart-app-control-frequently-asked-questions).

To remove SysHub, uninstall it in Windows Settings. Your Sysinternals tools stay. The [FAQ](docs/FAQ.md#what-does-uninstalling-remove) covers the portable version and your settings.

## Build from source

You need these on Windows:

- Git and PowerShell 7
- Visual Studio 2026 with the .NET desktop and C++ desktop workloads
- The .NET 10 SDK, or a newer SDK with the .NET 10 runtime
- The stable Rust toolchain for `x86_64-pc-windows-msvc`, with clippy

These commands build SysHub and start it:

```powershell
git clone https://github.com/tretuttle/SYS-GUI.git
cd SYS-GUI
pwsh Scripts\Build-Release.ps1 -SkipInstaller -SkipTests
.\publish\win-x64\SysHub.exe
```

Close SysHub before you run the tests, because the second command below deletes `publish\win-x64` and builds it again. The Rust tests depend on timing and can fail on a busy PC. These commands run the C# tests, the Rust tests, and the documentation check:

```powershell
dotnet test tests\SysinternalsHub.Tests\SysinternalsHub.Tests.csproj
pwsh Scripts\Build-Release.ps1 -SkipInstaller
pwsh Scripts\Test-Docs.ps1
```

[CONTRIBUTING.md](CONTRIBUTING.md) covers the rest of the workflow.

## What SysHub does on your PC

SysHub is an unsigned program that starts administrator tools. Check these points before you trust it.

### Nothing runs as administrator until you ask

SysHub starts with your normal rights. When you run a GUI tool as administrator, the Windows prompt names that tool. When you run a CLI tool as administrator, the prompt is for Command Prompt (`cmd.exe`) and not for the tool. That window keeps its administrator rights until you close it. RegJump can also start without a terminal, and the prompt is then for RegJump. The Process Inspector can offer "Restart as administrator". That restarts SysHub itself, after a Windows prompt. Every tool that SysHub then starts runs as administrator too.

SysHub elevates a tool only from the Microsoft Store package of the Sysinternals Suite, the WinGet folder for all users, or a folder named `Sysinternals` directly in `C:\Program Files` or `C:\Program Files (x86)`. It refuses any other folder, even another one in Program Files. It also asks Windows whether your account can change or replace the tool there without administrator rights, and refuses if it can. Outside the Store package, Microsoft must have signed the tool and every other program file in its folder. A SysHub that already runs as administrator makes the same checks before it starts any tool. A malicious program that already runs as you can still get around these checks, and the [threat model](docs/SECURITY.md#which-programs-syshub-starts-as-administrator) says how. The checks are in [`trust.rs`](native/syshub-runner/src/trust.rs).

Seven tools, such as RAMMap, request administrator rights themselves, and Windows then prompts for them from any folder. The [FAQ](docs/FAQ.md#what-runs-as-administrator) lists them.

On a normal start, SysHub does not check the digital signature of a tool. The home page has a label for your copy of the suite, and the settings have an "Install source" row. Both show where SysHub found the suite, and neither is a signature check. For a Store copy, the tooltip of the label can say "Microsoft Store Signed". This means that the package contains a signature file, not that SysHub checked it.

### It adds no service, driver, or startup entry

SysHub runs as two processes, `SysHub.exe` and `SysHub.UI.exe`. Both exit when you close the window. If SysHub is installing the suite, the installation finishes first. If you choose to keep SysHub in the system tray, only `SysHub.exe` stays.

Some Sysinternals tools, such as Handle, load their own driver when they run as administrator.

SysHub writes its settings, the position of its window, an icon cache, and error logs to `%LOCALAPPDATA%\SysHub`. They stay there until you delete the folder. An installer also writes the registry keys `HKLM\Software\SysHub` and `HKCU\Software\SysHub`. Uninstalling SysHub removes them, but the `HKCU` key only for the account that runs the uninstall.

### Its own code does not use the network

SysHub has no telemetry and no update check. This search finds nothing in the source:

```powershell
git grep -nE "HttpClient|System\.Net|Windows\.Web|std::net|WinHttp|WinInet" -- "*.cs" "*.rs"
```

The software around it can still go online. WinGet goes online when SysHub installs or updates the suite. Some Sysinternals tools also go online, such as `sigcheck` when it checks whether a certificate was revoked. Microsoft's Windows App SDK, which draws the window, [may send usage data to Microsoft](https://github.com/microsoft/WindowsAppSDK#data-collection).

### It contains no Sysinternals programs

SysHub runs the tools from your copy of the suite, and it loads the icons of the GUI tools from there. A build contains SysHub's own programs and artwork, the .NET and Windows App SDK runtimes, and the libraries that [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md) lists.

### It accepts the Sysinternals license for you by default

SysHub passes `-accepteula` to every tool that it starts except RDCMan and Process Monitor CLI (`procmonc`), so those tools do not show their license prompt. RDCMan has no such switch. Process Monitor CLI has its own, `--accept-eula`, which you add yourself. The switch accepts [Microsoft's license terms](https://learn.microsoft.com/en-us/sysinternals/license-terms) for you. The tool records that in your registry, so turning the setting off later does not undo it. While the setting is off, SysHub checks your registry before it runs a tool in the window or in the background. It runs the tool only if the license was accepted, by you or by an earlier SysHub run. Otherwise, for a tool that you run in the window, SysHub offers "Accept and run", which adds `-accepteula` to that one command. The setting does not cover installing the suite. When SysHub installs or updates the suite, it always accepts the WinGet and Microsoft Store agreements for you.

### Tests check that tools in the window end with SysHub

SysHub has Rust tests for the Runner and xUnit tests for the client. One Rust test kills `SysHub.exe` while a stand-in for a CLI tool and its child process run. It checks that both are gone within 2 seconds, and that a stand-in for a GUI tool, started from SysHub, still runs.

The repository also has 5 TLA+ models of the parts that depend on timing, such as reconnecting. The models are written by hand, so they check the design and not the code. Each model has one version without the fix and one version with it. The TLC checker finds a bug in all 5 versions without the fix, and none in the other 5. [State machines](docs/STATE_MACHINES.md) has the results.

The [threat model](docs/SECURITY.md) covers the rest, including what changes when you run SysHub itself as administrator.

## Known limits

- There is no ARM64 build.
- A tool that you run in the window stops when you close the window. It cannot read typed input, and SysHub keeps only the last 256K characters of its output. For a long or interactive run, open the tool in a terminal.
- Without administrator rights, the Process Inspector cannot read the DLLs or handles of many system processes. To see them, run SysHub itself as administrator. Even then, Windows hides some details of protected processes. An elevated SysHub starts tools only from the folders that it [elevates tools from](#nothing-runs-as-administrator-until-you-ask). It ignores `C:\Sysinternals`, your `PATH`, and a folder that you set in the settings. The [threat model](docs/SECURITY.md#what-an-elevated-syshub-still-trusts) lists what an elevated SysHub trusts.
- `tcpvcon` does not report port numbers, so the connection list shows addresses and states. Use TCPView when you need ports.
- Security software may alert on Live Monitor. Live Monitor starts `pslist` about every 2 seconds, and Microsoft notes that [some antivirus scanners flag PsTools](https://learn.microsoft.com/en-us/sysinternals/downloads/pstools).
- If you use the ZIP file or the WinGet package, a tool that Microsoft added recently does not appear until SysHub's catalog includes it.

## How it works

SysHub is two programs. `SysHub.exe` is a small Rust runner in `native/syshub-runner`. It finds the suite, starts the tools, and keeps your settings. `SysHub.UI.exe` is the window, a C# project in the repository root. It sends requests to the runner over a named pipe and shows the replies.

```mermaid
flowchart TB
	window["SysHub.UI.exe<br>WinUI 3 window"]
	runner["SysHub.exe<br>Rust runner"]
	cli["CLI tools in the window<br>pslist, sigcheck, handle"]
	gui["GUI tools and terminals<br>Process Explorer, Autoruns"]
	window <-->|named pipe| runner
	runner -->|inside a job object| cli
	runner -->|outside the job object| gui
```

CLI tools that you run in the window stay hidden inside a Windows job object. A run continues when you open another page. When you stop the run or close the window, Windows ends the tool and its child processes. A service or driver that the tool installed, such as Sysmon's, stays on your PC. RegJump runs outside the job object, so Registry Editor stays open. GUI tools, and CLI tools that you open in a terminal, run outside the job object. They stay open after SysHub closes.

| Footprint | Measured |
| --- | --- |
| `SysHub.exe` on disk | ~1.4 MiB |
| `SysHub.exe` in the system tray, with the window closed | 4 to 6 MiB private bytes, highest after you use Live Monitor |
| All files in a build | ~180 MiB, mostly the .NET and Windows App SDK runtimes |

## Documentation

| Document | Use it to |
| --- | --- |
| [FAQ](docs/FAQ.md) | Get a short answer to a common question |
| [Changelog](CHANGELOG.md) | See what changed in each version |
| [Architecture](docs/ARCHITECTURE.md) | Learn how the runner and the window share the work |
| [Threat model](docs/SECURITY.md) | Review the pipe, elevation, and file checks |
| [IPC protocol](docs/IPC_PROTOCOL.md) | Look up a request, an event, or an error code |
| [State machines](docs/STATE_MACHINES.md) | Read the TLA+ models and their results |
| [Testing guide](docs/TESTING_AND_DEMOS.md) | Run the tests or an isolated copy of SysHub |
| [Demo capture](docs/DEMO_CAPTURE.md) | Make the screenshots and clips on this page again |
| [Release guide](docs/RELEASING.md) | Publish a release |

## Contributing

Read [CONTRIBUTING.md](CONTRIBUTING.md) before you open a pull request. Report security problems privately, as [SECURITY.md](SECURITY.md) describes.

## License

SysHub's source code is under the [MIT License](LICENSE). Two theme files of SysHub Setup come from the WiX Toolset and are under the Microsoft Reciprocal License. [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md) names them, and it lists the libraries and runtimes that SysHub uses.

SysHub is an independent open-source project. It is not affiliated with or endorsed by Microsoft. Microsoft, Windows, and Sysinternals are trademarks of the Microsoft group of companies. [Microsoft's license terms](https://learn.microsoft.com/en-us/sysinternals/license-terms) cover the Sysinternals tools. [DISCLAIMER.md](DISCLAIMER.md) has the full notice.
