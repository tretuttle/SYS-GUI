# Frequently asked questions

SysHub is an independent open-source project. It is not affiliated with or endorsed by Microsoft.

## Download and installation

### Where can I get SysHub?

Published versions are on the [releases page](https://github.com/tretuttle/SYS-GUI/releases). If the page lists no version, build SysHub from source. [TESTING_AND_DEMOS.md](TESTING_AND_DEMOS.md#build-and-stage-locally) has the command.

The build produces three packages: an installer (`SysHubSetup-x64.exe`), an MSI, and a portable ZIP.

### Why does Windows SmartScreen warn about a downloaded package?

The build does not code sign the packages. SmartScreen warns about downloads that have no established reputation, and a new unsigned file starts with none. Verify a downloaded package before you run it.

### How do I verify a download?

Each release has a `SHA256SUMS.txt` file next to the packages. Put it in the same folder as the download and compare the hashes:

```powershell
$file = 'SysHubSetup-x64.exe'
$expected = (Select-String -Path SHA256SUMS.txt -SimpleMatch "  $file").Line.Split(' ')[0]
(Get-FileHash $file -Algorithm SHA256).Hash -eq $expected
```

`True` means that the file matches the published hash.

The release workflow also creates a GitHub build provenance attestation for each package. The attestation proves that a GitHub Actions workflow of this repository built the file. Check it with the GitHub CLI:

```powershell
gh attestation verify .\SysHubSetup-x64.exe --repo tretuttle/SYS-GUI
```

### Does SysHub include the Sysinternals tools?

No. The repository and the packages contain no Sysinternals programs. SysHub starts the tools that are installed on your PC, and it loads the icons of the GUI tools from there. If the suite is missing, the app can install it with `winget`. See the [disclaimer](../DISCLAIMER.md).

### Which Windows versions and processors work?

SysHub is an x64 program for Windows 10 version 2004 (build 19041) and later, and for Windows 11. The packages include the .NET and Windows App SDK runtimes, so SysHub needs no other runtime.

There is no ARM64 or 32-bit build, and the project runs no tests on ARM64.

### What does uninstalling remove?

Uninstalling closes SysHub and removes its program folder, its shortcuts, and its registry values under `Software\SysHub`. It removes the values under `HKCU` only for the account that runs the uninstall.

It leaves these things in place:

- **The Sysinternals Suite.** SysHub never removes it, even if SysHub installed it.
- **Your SysHub data** in `%LOCALAPPDATA%\SysHub`: settings, the window position, log files, and the icon cache. To remove it, run:

	```powershell
	Remove-Item "$env:LOCALAPPDATA\SysHub" -Recurse
	```

The portable version has no uninstaller. Quit SysHub, then delete the folder that you extracted and the data folder.

## Finding the tools

### Which Sysinternals installation does SysHub use?

SysHub uses the first location in this list that contains at least one Sysinternals tool:

1. The Microsoft Store package
2. The WinGet portable package, first the one for all users and then the one for your account
3. A folder from the Sysinternals ZIP file: `Sysinternals` in `Program Files` or `Program Files (x86)`, `C:\Sysinternals`, `C:\SysinternalsSuite`, `C:\Tools\Sysinternals`, or `%USERPROFILE%\Sysinternals`
4. The first `PATH` folder that contains Process Explorer, PsList, or Process Monitor

To use another folder, set it in **Settings**, which accepts only a folder that contains Sysinternals tools. SysHub then uses only that folder, even if you remove the tools from it later.

When you run SysHub as administrator, it uses only the Store package, the WinGet package for all users, and a `Sysinternals` folder in `Program Files` or `Program Files (x86)`. It skips the custom folder, the WinGet package of your account, all other folders, and `PATH`.

## Elevation and trust

### What runs as administrator?

SysHub itself runs with your normal rights. It installs no service, no driver, and no scheduled task. These actions need administrator rights:

- **Installing, repairing, or uninstalling SysHub.** The installer and the MSI change files in `Program Files`. The portable version does not need this.
- **A tool that you start as administrator.** Windows shows a UAC prompt for each start. You can make this the default in **Settings**. You can turn that switch on only if every installed tool passes [the checks for a start as administrator](#can-a-changed-tool-get-administrator-rights-through-syshub). SysHub checks them when it starts and after each scan. It checks a tool again at each start, so it can still refuse one.
- **A tool that always requests it.** Autologon, CacheSet, Disk2vhd, DiskView, NotMyFault, and RAMMap request administrator rights themselves, so a normal start also shows a UAC prompt. TCPView does this only when your account is an administrator.
- **SysHub started with "Run as administrator".** Every tool that it starts is then elevated too. The Process Inspector can offer **Restart as administrator**, which has the same effect.

Some Sysinternals tools, such as Handle, load [their own driver](SECURITY.md#hidden-cli-tools) when they run as administrator.

### Can a changed tool get administrator rights through SysHub?

SysHub prevents the common case. When you start a tool as administrator from SysHub, SysHub checks where the tool's path leads. It accepts only the Microsoft Store package of the Sysinternals Suite, the WinGet folder for all users, and a `Sysinternals` folder in `Program Files` or `Program Files (x86)`. By default, a program without administrator rights cannot change files there. SysHub also asks Windows whether your account can change or replace the tool there without administrator rights. Outside the Store package, it also checks that Microsoft signed the tool and every other program file in its folder. If a check fails, or if the tool is in another folder, such as `C:\Sysinternals`, SysHub refuses and shows no UAC prompt.

A SysHub that already runs as administrator makes the same checks before it starts any tool. The threat model lists [what it still trusts](SECURITY.md#what-an-elevated-syshub-still-trusts). A malicious program that already runs as you can still [get around these checks](SECURITY.md#which-programs-syshub-starts-as-administrator).

SysHub makes none of these checks on a normal start. The [tools that always request administrator rights](#what-runs-as-administrator) then show a UAC prompt from any folder. Before you accept that prompt, check the publisher and the program location in it.

The label on the home page and the **Install source** line in **Settings** describe where SysHub found the suite. Neither is the result of these checks. The tooltip of the label can say "Microsoft Store Signed". This means that the package folder contains a signature file, not that SysHub checked the signature.

[SECURITY.md](SECURITY.md) has the complete threat model, including what SysHub does not defend against.

### How does SysHub handle the Sysinternals license?

By default, SysHub passes `-accepteula` to every tool that it starts except RDCMan and Process Monitor CLI (`procmonc`). This accepts the [Sysinternals license terms](https://learn.microsoft.com/en-us/sysinternals/license-terms) for you, and the tool records it in your registry. SysHub does not write that registry value itself.

To accept each license yourself, turn off **Automatically pass -accepteula** in **Settings**. GUI tools then show their own license dialog. For a CLI tool that runs inside SysHub, SysHub checks whether you accepted the license, and it does not start the tool if you did not. The tool's page then offers **Accept and run**, which adds `-accepteula` to that one command.

If SysHub installs or updates the suite for you, it runs `winget` with `--accept-package-agreements` and `--accept-source-agreements`. To read the terms first, [install the suite yourself](../DISCLAIMER.md#installing-the-sysinternals-suite).

## Resource use and privacy

### What keeps running after I close the window?

By default, nothing. Closing the window also ends the background process. If an installation of the Sysinternals Suite is running, it finishes first.

If you turn on **Minimize to system tray on close** in **Settings**, `SysHub.exe` stays in the tray and the window process ends. It then uses 4 to 6 MiB of private bytes. The higher value appears after you use Live Monitor. It does not sample processes or connections while the window is closed.

GUI tools and terminals that you started keep running in both cases. SysHub does not start with Windows.

### Does SysHub send anything over the network?

SysHub's own code has no telemetry, no account, no update check, and no network client. The pipe between its two processes rejects remote connections.

The packages also include the Windows App SDK runtime from Microsoft. Section 2(a) of its `license.txt` says that the software may collect information about you and your use of it, and send that information to Microsoft. Section 7 says that the software may check for updates, and download and install them.

Network traffic can still come from other programs that SysHub starts:

- **`winget`** downloads the Sysinternals Suite when you install or update it in SysHub.
- **Your browser or the Microsoft Store** opens when you select a link.
- **Sysinternals tools** such as `whois` and `psping` use the network for their own work.
- **The Process Inspector** runs `sigcheck` to verify the signature of a program. Windows may contact the certificate authority to check whether the certificate was revoked. SysHub does not use the VirusTotal options of `sigcheck`.

Live Monitor runs `tcpvcon` with `-n`, so it does not look up host names.
