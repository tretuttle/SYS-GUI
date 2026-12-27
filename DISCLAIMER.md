# Disclaimer

SysHub is an independent open-source project. It is not affiliated with or endorsed by Microsoft.

## What SysHub contains

The SysHub repository contains the source code, documentation, and artwork of SysHub. The build produces an installer, an MSI, and a portable ZIP. These packages contain:

- SysHub's programs, `SysHub.exe` and `SysHub.UI.exe`, and the artwork that SysHub displays
- The .NET runtime, the Windows App SDK runtime, and the libraries listed in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)

The repository and the packages contain no Sysinternals programs.

## Sysinternals icons and screenshots

While it runs, SysHub shows the icons of the Sysinternals GUI tools. It loads them from the Sysinternals installation on your PC. Icons that it extracts from a tool's `.exe` file are cached in your local AppData folder.

Screenshots and recordings in the SysHub documentation show the SysHub window, so Microsoft's tool icons are visible in them.

## Installing the Sysinternals Suite

SysHub can install the Sysinternals Suite for you when you ask it to. It runs Microsoft's package manager, `winget`, which gets the suite from the Microsoft Store or from the WinGet repository:

```text
winget install --id 9P7KNL5RWT25 --source msstore --accept-package-agreements --accept-source-agreements
winget install --id Microsoft.Sysinternals.Suite --source winget --accept-package-agreements --accept-source-agreements
```

The two `--accept` options accept the package and source agreements on your behalf. When SysHub runs as administrator, it adds `--scope machine` to the second command. WinGet then installs the suite for all users of the PC.

If you update the suite in SysHub, it runs `winget upgrade` with the same options. SysHub updates a WinGet edition that is installed for all users only when it runs as administrator.

SysHub Setup, the MSI, and the portable version do not install the suite.

To read the terms first, install the suite yourself. Run one of the `winget` commands without the two `--accept` options, or use the [Microsoft Store](https://apps.microsoft.com/detail/9p7knl5rwt25).

## Licenses

- SysHub's source code is under the [MIT License](LICENSE). Two files of the theme of SysHub Setup come from the WiX Toolset and are under the Microsoft Reciprocal License, as [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md) explains.
- The .NET runtime, the Windows App SDK, and the other third-party components have their own licenses, and SysHub's license does not cover them. [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md) lists them.
- The Sysinternals tools use the [Sysinternals Software License Terms](https://learn.microsoft.com/en-us/sysinternals/license-terms) from Microsoft. SysHub's license does not cover them either.
- By default, SysHub passes `-accepteula` to every Sysinternals tool that it starts except RDCMan and Process Monitor CLI (`procmonc`). This accepts those terms on your behalf. You can turn it off in **Settings**.

## Trademarks

Microsoft, Windows, Sysinternals, PowerToys, and the names and icons of the Sysinternals tools belong to Microsoft. SysHub uses the names to identify the tools that it starts.
