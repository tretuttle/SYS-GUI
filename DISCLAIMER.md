# Legal Notice, Disclaimers & Trademark Attribution

## Non-Affiliation Disclaimer
**SysHub** is an independent, unofficial, open-source community launcher built with a native Rust runner (`SysHub.exe`) and a WinUI 3 frontend (`SysHub.UI.exe`) for launching the Microsoft Sysinternals Suite.

SysHub is **not** affiliated with, endorsed by, sponsored by, maintained by, or officially connected to **Microsoft Corporation**, **Mark Russinovich**, or the **Sysinternals** team.

## Trademarks & Ownership
- **Microsoft**, **Windows**, **Sysinternals**, **PowerToys**, **WinUI**, and the names, descriptions, and Microsoft icons of all individual Sysinternals utilities (such as Process Explorer, Process Monitor, Autoruns, TCPView, RAMMap, VMMap, WinObj, ZoomIt, Handle, Sigcheck, etc.) are trademarks and/or copyrighted property of **Microsoft Corporation**.
- All references to Microsoft products and utilities in SysHub are strictly descriptive (nominative) to identify compatibility with the user's own local installation.

## No Redistribution of Microsoft Sysinternals Binaries or Icons
- **No Sysinternals binaries or Microsoft Sysinternals icons are included** in this GitHub repository, its source code, `SysHub-x64.msi`, `SysHubSetup-x64.exe`, or portable archives.
- Self-contained releases bundle only SysHub's own binaries (`SysHub.exe`, `SysHub.UI.exe`), original MIT-licensed CLI icons (`Assets\CliIcons\*.png`), and the redistributable .NET / Windows App SDK runtime components listed in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
- When installed via the Burn bootstrapper (`SysHubSetup-x64.exe`, invoking `SysHub.exe acquire`) or from inside the app, the optional Sysinternals installation step strictly invokes Microsoft's own official distribution channels:
  - **Microsoft Store via WinGet**: `winget install --id 9P7KNL5RWT25 --source msstore`
  - **Official WinGet Package**: `winget install --id Microsoft.Sysinternals.Suite --source winget`
  - **Microsoft Store Listing**: `ms-windows-store://pdp/?productid=9P7KNL5RWT25`
- Official Microsoft tool icons displayed inside SysHub are loaded locally at runtime from your own installed Sysinternals Suite package (`Resources\*.png` or extracted from your local `.exe` binaries).

## Governing License Terms
- **SysHub code & original artwork**: Licensed under the [MIT License](LICENSE).
- **Microsoft Sysinternals Suite utilities**: Governed solely by the official [Microsoft Sysinternals Software License Terms](https://learn.microsoft.com/en-us/sysinternals/license-terms). By installing or launching any Sysinternals utility, you agree to Microsoft's license terms.
