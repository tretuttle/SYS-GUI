# Third-Party Notices

SysHub is built with open-source libraries, Rust crates, and redistributable Windows / .NET platform runtimes. All third-party components remain the property of their respective copyright holders and are governed by their respective licenses:

## .NET, WinUI 3 & Installer Components

1. **.NET 10 Runtime & SDK**
   - Copyright (c) .NET Foundation and Contributors
   - License: MIT License
   - https://github.com/dotnet/runtime

2. **Windows App SDK / WinUI 3** (`Microsoft.WindowsAppSDK.WinUI`, `Microsoft.WindowsAppSDK.Runtime` `2.7.1-experimental`)
   - Copyright (c) Microsoft Corporation
   - License: Microsoft Windows App SDK Experimental / Preview Software License Terms (and MIT License for open-source components)
   - Notice: `SysinternalsHub.csproj` currently references the `2.7.1-experimental` preview packages (`Microsoft.WindowsAppSDK.WinUI` and `Microsoft.WindowsAppSDK.Runtime`). Because Microsoft's experimental channel license terms restrict redistribution of experimental binaries, builds using `2.7.1-experimental` are local prototypes not licensed for public redistribution until migrated to a stable Windows App SDK release channel.
   - https://github.com/microsoft/WindowsAppSDK

3. **C#/WinRT (CsWinRT)** (`Microsoft.Windows.CsWinRT`)
   - Copyright (c) Microsoft Corporation
   - License: MIT License
   - https://github.com/microsoft/CsWinRT

4. **Microsoft Edge WebView2** (`Microsoft.Web.WebView2`, transitive via Windows App SDK)
   - Copyright (c) Microsoft Corporation
   - License: Microsoft Edge WebView2 License Terms
   - https://developer.microsoft.com/microsoft-edge/webview2/

5. **Windows Community Toolkit** (`CommunityToolkit.WinUI.Controls.SettingsControls`, `CommunityToolkit.WinUI.Controls.Segmented`, `CommunityToolkit.WinUI.Controls.Primitives`, `CommunityToolkit.WinUI.Lottie`)
   - Copyright (c) .NET Foundation and Contributors
   - License: MIT License
   - https://github.com/CommunityToolkit/Windows

6. **Win2D** (`Microsoft.Graphics.Win2D`)
   - Copyright (c) Microsoft Corporation
   - License: MIT License
   - https://github.com/microsoft/Win2D

7. **WiX Toolset v5** (`WixToolset.Sdk`, `WixToolset.Bal.wixext`, `WixToolset.Util.wixext`)
   - Copyright (c) .NET Foundation and Contributors
   - License: Microsoft Reciprocal License (MS-RL)
   - https://wixtoolset.org/

## Rust Crates (`native/syshub-runner`)

8. **windows-sys** (`windows-sys`, `windows-link`, `windows-targets`)
   - Copyright (c) Microsoft Corporation
   - License: MIT OR Apache-2.0
   - https://github.com/microsoft/windows-rs

9. **serde & serde_json** (`serde`, `serde_json`, `serde_core`, `serde_derive`, `itoa`, `zmij`)
   - Copyright (c) Erick Tryzelaar and David Tolnay
   - License: MIT OR Apache-2.0
   - https://github.com/serde-rs/serde

10. **roxmltree** (`roxmltree`)
    - Copyright (c) Yevhenii Reizner
    - License: MIT OR Apache-2.0
    - https://github.com/RazrFalcon/roxmltree

11. **encoding_rs** (`encoding_rs`, `cfg-if`)
    - Copyright (c) Mozilla Foundation and Contributors
    - License: Apache-2.0 OR MIT
    - https://github.com/hsivonen/encoding_rs

12. **embed-resource** (`embed-resource`, build-time resource compiler)
    - Copyright (c) nabijaczleweli and Contributors
    - License: MIT License
    - https://github.com/nabijaczleweli/rust-embed-resource

## External User-Installed Dependency

13. **Microsoft Sysinternals Suite** *(NOT distributed with SysHub)*
    - Copyright (c) Microsoft Corporation
    - License: [Microsoft Sysinternals Software License Terms](https://learn.microsoft.com/en-us/sysinternals/license-terms)
    - https://learn.microsoft.com/en-us/sysinternals/
