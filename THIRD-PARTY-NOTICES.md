# Third-party notices

SysHub's own source is under the [MIT License](LICENSE). This file lists the third-party software that a self-contained SysHub release redistributes, with the version and license of each part. Tools and packages that only build or test SysHub are not listed.

## Windows App SDK license

SysHub builds against Windows App SDK `2.7.2`. The `license.txt` in those packages is titled "Microsoft Software License Terms, Microsoft Windows App SDK". Section 3 makes every file that the Windows App SDK NuGet packages place next to an application distributable code, for self-contained deployments too. A release that carries it must add significant primary functionality, must require distributors and end users to accept terms that protect the code and Microsoft at least as much as that license, and must not use Microsoft's trademarks in a way that suggests Microsoft made or endorses SysHub. The distributor also indemnifies Microsoft against claims about the distribution, except claims about the unmodified distributable code alone.

## .NET and Windows components

These files are in the application folder. The installers and the portable ZIP all carry them.

| Component | Version | Files | License | Source |
| --- | --- | --- | --- | --- |
| `Microsoft.NETCore.App.Runtime.win-x64` | 10.0.16 | .NET runtime and class libraries | MIT | [dotnet/runtime](https://github.com/dotnet/runtime/tree/v10.0.16) |
| `Microsoft.NETCore.App.Host.win-x64` | 10.0.16 | The native host inside `SysHub.UI.exe` | MIT | [dotnet/runtime](https://github.com/dotnet/runtime/tree/v10.0.16) |
| `System.Numerics.Tensors` | 9.0.0 | `System.Numerics.Tensors.dll` | MIT | [dotnet/runtime](https://github.com/dotnet/runtime) |
| `Microsoft.Windows.SDK.NET.Ref` | 10.0.22621.87 | `Microsoft.Windows.SDK.NET.dll`, `WinRT.Runtime.dll` | [Windows SDK license terms](https://aka.ms/WinSDKLicenseURL) | [NuGet package](https://www.nuget.org/packages/Microsoft.Windows.SDK.NET.Ref/10.0.22621.87), [C#/WinRT](https://github.com/microsoft/CsWinRT) |
| `Microsoft.WindowsAppSDK.WinUI` | 2.7.2 | WinUI 3 | Windows App SDK license terms | [NuGet package](https://www.nuget.org/packages/Microsoft.WindowsAppSDK.WinUI/2.7.2) |
| `Microsoft.WindowsAppSDK.Foundation` | 2.7.2 | App lifecycle, resources, and notifications | Windows App SDK license terms | [NuGet package](https://www.nuget.org/packages/Microsoft.WindowsAppSDK.Foundation/2.7.2) |
| `Microsoft.WindowsAppSDK.InteractiveExperiences` | 2.7.2 | Windowing, input, and composition | Windows App SDK license terms | [NuGet package](https://www.nuget.org/packages/Microsoft.WindowsAppSDK.InteractiveExperiences/2.7.2) |
| `Microsoft.Web.WebView2` | 1.0.3719.77 | `WebView2Loader.dll`, `Microsoft.Web.WebView2.Core.dll`, `Microsoft.Web.WebView2.Core.Projection.dll` | BSD-3-Clause | [NuGet package](https://www.nuget.org/packages/Microsoft.Web.WebView2/1.0.3719.77) |
| `Microsoft.Graphics.Win2D` | 1.3.2 | `Microsoft.Graphics.Canvas.dll`, `Microsoft.Graphics.Canvas.Interop.dll` | MIT for the source. The NuGet package names separate Microsoft Win2D terms. | [microsoft/Win2D](https://github.com/microsoft/Win2D), [NuGet package](https://www.nuget.org/packages/Microsoft.Graphics.Win2D/1.3.2) |
| `CommunityToolkit.Common` | 8.2.1 | `CommunityToolkit.Common.dll` | MIT | [CommunityToolkit/dotnet](https://github.com/CommunityToolkit/dotnet) |
| `CommunityToolkit.WinUI.Controls.Primitives` | 8.2.250402 | One DLL of the same name | MIT | [CommunityToolkit/Windows](https://github.com/CommunityToolkit/Windows) |
| `CommunityToolkit.WinUI.Controls.Segmented` | 8.3.261208 | One DLL of the same name | MIT | [CommunityToolkit/Windows](https://github.com/CommunityToolkit/Windows) |
| `CommunityToolkit.WinUI.Controls.SettingsControls` | 8.2.250402 | One DLL of the same name | MIT | [CommunityToolkit/Windows](https://github.com/CommunityToolkit/Windows) |
| `CommunityToolkit.WinUI.Extensions` | 8.3.261208 | One DLL of the same name | MIT | [CommunityToolkit/Windows](https://github.com/CommunityToolkit/Windows) |
| `CommunityToolkit.WinUI.Helpers` | 8.2.250402 | One DLL of the same name | MIT | [CommunityToolkit/Windows](https://github.com/CommunityToolkit/Windows) |
| `CommunityToolkit.WinUI.Triggers` | 8.2.250402 | One DLL of the same name | MIT | [CommunityToolkit/Windows](https://github.com/CommunityToolkit/Windows) |
| `WinUI.TableView` | 2.0.0 | `WinUI.TableView.dll` | MIT | [w-ahmad/WinUI.TableView](https://github.com/w-ahmad/WinUI.TableView/tree/2e044cbe7955cce9c2dad76009f32956427c43d1) |

The .NET SDK that builds a release chooses the .NET runtime version. Version 10.0.16 is what .NET SDK 11.0.101 resolves.

Some of these packages contain third-party code of their own. `Scripts/Build-Release.ps1` copies their notices from the NuGet packages into the `notices` folder next to `SysHub.exe`:

- `CommunityToolkit.Common/ThirdPartyNotices.txt`
- `Microsoft.NETCore.App.Runtime.win-x64/THIRD-PARTY-NOTICES.TXT`
- `Microsoft.Web.WebView2/NOTICE.txt`
- `Microsoft.WindowsAppSDK.Runtime/NOTICE.txt`
- `Microsoft.WindowsAppSDK.WinUI/NOTICE.txt`
- `System.Numerics.Tensors/THIRD-PARTY-NOTICES.TXT`

`Microsoft.WindowsAppSDK.Foundation` and `Microsoft.WindowsAppSDK.InteractiveExperiences` have no notice file. The notice file is the only file that SysHub takes from `Microsoft.WindowsAppSDK.Runtime` 2.7.2, so the table does not list that package.

## Code linked into `SysHub.exe`

`SysHub.exe` is one statically linked file. Where a crate offers a choice of licenses, SysHub uses it under the MIT License.

| Component | Version | License | Source |
| --- | --- | --- | --- |
| `cfg-if` | 1.0.5 | MIT OR Apache-2.0 | [rust-lang/cfg-if](https://github.com/rust-lang/cfg-if) |
| `core_detect` | 1.0.0 | MIT OR Apache-2.0 | [thomcc/core_detect](https://github.com/thomcc/core_detect) |
| `encoding_rs` | 0.8.44 | (Apache-2.0 OR MIT) AND BSD-3-Clause | [hsivonen/encoding_rs](https://github.com/hsivonen/encoding_rs) |
| `itoa` | 1.0.19 | MIT OR Apache-2.0 | [dtolnay/itoa](https://github.com/dtolnay/itoa) |
| `memchr` | 2.8.4 | Unlicense OR MIT | [BurntSushi/memchr](https://github.com/BurntSushi/memchr) |
| `roxmltree` | 0.21.3 | MIT OR Apache-2.0 | [RazrFalcon/roxmltree](https://github.com/RazrFalcon/roxmltree) |
| `scopeguard` | 1.2.0 | MIT OR Apache-2.0 | [bluss/scopeguard](https://github.com/bluss/scopeguard) |
| `serde` | 1.0.230 | MIT OR Apache-2.0 | [serde-rs/serde](https://github.com/serde-rs/serde) |
| `serde_core` | 1.0.230 | MIT OR Apache-2.0 | [serde-rs/serde](https://github.com/serde-rs/serde) |
| `serde_json` | 1.0.157 | MIT OR Apache-2.0 | [serde-rs/json](https://github.com/serde-rs/json) |
| `simdutf8` | 0.1.5 | MIT OR Apache-2.0 | [rusticstuff/simdutf8](https://github.com/rusticstuff/simdutf8) |
| `windows-link` | 0.2.1 | MIT OR Apache-2.0 | [microsoft/windows-rs](https://github.com/microsoft/windows-rs) |
| `windows-sys` | 0.61.2 | MIT OR Apache-2.0 | [microsoft/windows-rs](https://github.com/microsoft/windows-rs) |
| `zmij` | 1.0.23 | MIT | [dtolnay/zmij](https://github.com/dtolnay/zmij) |
| Rust standard library, with `hashbrown` 0.17.1 and `rustc-demangle` 0.1.28 | 1.100.0 | MIT OR Apache-2.0, and Unicode-3.0 for the Unicode tables in `core` | [rust-lang/rust](https://github.com/rust-lang/rust/tree/1.100.0) |
| `compiler_builtins`, part of the Rust standard library | 0.1.160 | MIT AND Apache-2.0 WITH LLVM-exception AND (MIT OR Apache-2.0) | [rust-lang/rust](https://github.com/rust-lang/rust/tree/1.100.0) |
| Microsoft C and C++ runtime, static libraries | MSVC 14.52 | [Visual Studio license terms](https://visualstudio.microsoft.com/license-terms/) | Visual Studio |
| Universal C Runtime, static library | 10.0.28000.0 | [Windows SDK license terms](https://aka.ms/WinSDKLicenseURL) | Windows SDK |

The Rust toolchain, the Visual Studio installation, and the Windows SDK that build a release choose the last four versions.

The LLVM exception allows SysHub to redistribute the compiled `compiler_builtins` code without a copy of the Apache License.

## Installer components

`SysHubSetup-x64.exe` and `SysHub-x64.msi` contain code from the WiX Toolset. The portable ZIP does not.

| Component | Version | Where it is | License | Source |
| --- | --- | --- | --- | --- |
| Burn engine, `burn.exe` (`WixToolset.Sdk`) | 5.0.2 | `SysHubSetup-x64.exe` | MS-RL | [wixtoolset/wix](https://github.com/wixtoolset/wix/tree/v5.0.2) |
| WiX standard bootstrapper application, `wixstdba.exe` (`WixToolset.Bal.wixext`) | 5.0.2 | `SysHubSetup-x64.exe` | MS-RL | [wixtoolset/wix](https://github.com/wixtoolset/wix/tree/v5.0.2) |
| Utility custom actions, `Wix4UtilCA_X64` (`WixToolset.Util.wixext`) | 5.0.2 | `SysHub-x64.msi` | MS-RL | [wixtoolset/wix](https://github.com/wixtoolset/wix/tree/v5.0.2) |

`SysHubTheme.xml` and `SysHubTheme.wxl` are modified copies of `HyperlinkLargeTheme.xml` and `HyperlinkTheme.wxl` from WiX Toolset 5.0.2. They are under MS-RL, not the SysHub MIT License. Their source and a copy of the license are in `Installer/SysHub.Bootstrapper/Theme` in the SysHub repository.

## License texts

### MIT License

The MIT License below applies to each component that the tables mark as MIT or that offers MIT as a choice. The copyright notices are:

- Copyright (c) .NET Foundation and Contributors (.NET runtime, .NET host, `System.Numerics.Tensors`, and the Community Toolkit packages)
- Copyright (C) 2017 Pedro Lamas (DeferredEvents, in `CommunityToolkit.Common`)
- Copyright (c) Microsoft Corporation (Win2D, C#/WinRT, `windows-link`, `windows-sys`)
- Copyright (c) 2024 w-ahmad (`WinUI.TableView`)
- Copyright (c) 2014 Alex Crichton (`cfg-if`, `rustc-demangle`, and `backtrace` in the Rust standard library)
- Copyright (c) 2017-2020 The Rust Project Developers (`core_detect`)
- Copyright Mozilla Foundation (`encoding_rs`)
- Copyright (c) 2015 Andrew Gallant (`memchr`)
- Copyright (c) 2018 Yevhenii Reizner (`roxmltree`)
- Copyright (c) 2016-2019 Ulrik Sverdrup "bluss" and scopeguard developers (`scopeguard`)
- Copyright (c) The Rust Project Contributors (Rust standard library)
- Copyright (c) 2019 The Crossbeam Project Developers (channels in the Rust standard library)
- Copyright (c) 2016 Amanieu d'Antras (`hashbrown`)
- Copyright (c) 2009-2016 by the contributors listed in [CREDITS.TXT](https://github.com/llvm/llvm-project/blob/main/compiler-rt/CREDITS.TXT) (LLVM compiler-rt, in `compiler_builtins`)
- Copyright (c) 2018 Jorge Aparicio (`libm`, in `compiler_builtins`)
- Copyright © 2005-2020 Rich Felker, et al. (musl libc, in `libm`)
- Copyright © 1993,2004 Sun Microsystems, 2003-2011 David Schultz, 2003-2009 Steven G. Kargl, 2003-2009 Bruce D. Evans, 2008 Stephen L. Moshier, and 2017-2018 Arm Limited (single source files in `libm`)

The license files of `itoa`, `serde`, `serde_core`, `serde_json`, `simdutf8`, and `zmij` name no copyright holder.

```text
Permission is hereby granted, free of charge, to any
person obtaining a copy of this software and associated
documentation files (the "Software"), to deal in the
Software without restriction, including without
limitation the rights to use, copy, modify, merge,
publish, distribute, sublicense, and/or sell copies of
the Software, and to permit persons to whom the Software
is furnished to do so, subject to the following
conditions:

The above copyright notice and this permission notice
shall be included in all copies or substantial portions
of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF
ANY KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED
TO THE WARRANTIES OF MERCHANTABILITY, FITNESS FOR A
PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT
SHALL THE AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY
CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION
OF CONTRACT, TORT OR OTHERWISE, ARISING FROM, OUT OF OR
IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER
DEALINGS IN THE SOFTWARE.
```

### BSD 3-Clause License for `encoding_rs`

This license covers the data that `encoding_rs` takes from the WHATWG Encoding Standard.

```text
Copyright © WHATWG (Apple, Google, Mozilla, Microsoft).

Redistribution and use in source and binary forms, with or without
modification, are permitted provided that the following conditions are met:

1. Redistributions of source code must retain the above copyright notice, this
   list of conditions and the following disclaimer.

2. Redistributions in binary form must reproduce the above copyright notice,
   this list of conditions and the following disclaimer in the documentation
   and/or other materials provided with the distribution.

3. Neither the name of the copyright holder nor the names of its
   contributors may be used to endorse or promote products derived from
   this software without specific prior written permission.

THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS "AS IS"
AND ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT LIMITED TO, THE
IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE ARE
DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT HOLDER OR CONTRIBUTORS BE LIABLE
FOR ANY DIRECT, INDIRECT, INCIDENTAL, SPECIAL, EXEMPLARY, OR CONSEQUENTIAL
DAMAGES (INCLUDING, BUT NOT LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR
SERVICES; LOSS OF USE, DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER
CAUSED AND ON ANY THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY,
OR TORT (INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE
OF THIS SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.
```

### Unicode License v3 for the Rust standard library

This license covers the Unicode data tables in `core`, a part of the Rust standard library.

```text
UNICODE LICENSE V3

COPYRIGHT AND PERMISSION NOTICE

Copyright © 1991-2024 Unicode, Inc.

NOTICE TO USER: Carefully read the following legal agreement. BY
DOWNLOADING, INSTALLING, COPYING OR OTHERWISE USING DATA FILES, AND/OR
SOFTWARE, YOU UNEQUIVOCALLY ACCEPT, AND AGREE TO BE BOUND BY, ALL OF THE
TERMS AND CONDITIONS OF THIS AGREEMENT. IF YOU DO NOT AGREE, DO NOT
DOWNLOAD, INSTALL, COPY, DISTRIBUTE OR USE THE DATA FILES OR SOFTWARE.

Permission is hereby granted, free of charge, to any person obtaining a
copy of data files and any associated documentation (the "Data Files") or
software and any associated documentation (the "Software") to deal in the
Data Files or Software without restriction, including without limitation
the rights to use, copy, modify, merge, publish, distribute, and/or sell
copies of the Data Files or Software, and to permit persons to whom the
Data Files or Software are furnished to do so, provided that either (a)
this copyright and permission notice appear with all copies of the Data
Files or Software, or (b) this copyright and permission notice appear in
associated Documentation.

THE DATA FILES AND SOFTWARE ARE PROVIDED "AS IS", WITHOUT WARRANTY OF ANY
KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF
MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT OF
THIRD PARTY RIGHTS.

IN NO EVENT SHALL THE COPYRIGHT HOLDER OR HOLDERS INCLUDED IN THIS NOTICE
BE LIABLE FOR ANY CLAIM, OR ANY SPECIAL INDIRECT OR CONSEQUENTIAL DAMAGES,
OR ANY DAMAGES WHATSOEVER RESULTING FROM LOSS OF USE, DATA OR PROFITS,
WHETHER IN AN ACTION OF CONTRACT, NEGLIGENCE OR OTHER TORTIOUS ACTION,
ARISING OUT OF OR IN CONNECTION WITH THE USE OR PERFORMANCE OF THE DATA
FILES OR SOFTWARE.

Except as contained in this notice, the name of a copyright holder shall
not be used in advertising or otherwise to promote the sale, use or other
dealings in these Data Files or Software without prior written
authorization of the copyright holder.
```

### BSD 3-Clause License for `Microsoft.Web.WebView2`

```text
Copyright (C) Microsoft Corporation. All rights reserved.

Redistribution and use in source and binary forms, with or without
modification, are permitted provided that the following conditions are
met:

   * Redistributions of source code must retain the above copyright
notice, this list of conditions and the following disclaimer.
   * Redistributions in binary form must reproduce the above
copyright notice, this list of conditions and the following disclaimer
in the documentation and/or other materials provided with the
distribution.
   * The name of Microsoft Corporation, or the names of its contributors
may not be used to endorse or promote products derived from this
software without specific prior written permission.

THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS
"AS IS" AND ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT
LIMITED TO, THE IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS FOR
A PARTICULAR PURPOSE ARE DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT
OWNER OR CONTRIBUTORS BE LIABLE FOR ANY DIRECT, INDIRECT, INCIDENTAL,
SPECIAL, EXEMPLARY, OR CONSEQUENTIAL DAMAGES (INCLUDING, BUT NOT
LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR SERVICES; LOSS OF USE,
DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER CAUSED AND ON ANY
THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY, OR TORT
(INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE
OF THIS SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.
```

### Microsoft Reciprocal License for the WiX Toolset

Copyright (c) .NET Foundation and contributors.

```text
Microsoft Reciprocal License (MS-RL)

This license governs use of the accompanying software. If you use the software, you accept this
license. If you do not accept the license, do not use the software.

1. Definitions
 The terms "reproduce," "reproduction," "derivative works," and "distribution" have the same meaning
 here as under U.S. copyright law.
 A "contribution" is the original software, or any additions or changes to the software.
 A "contributor" is any person that distributes its contribution under this license.
 "Licensed patents" are a contributor's patent claims that read directly on its contribution.

2. Grant of Rights
 (A) Copyright Grant- Subject to the terms of this license, including the license conditions and
 limitations in section 3, each contributor grants you a non-exclusive, worldwide, royalty-free
 copyright license to reproduce its contribution, prepare derivative works of its contribution, and
 distribute its contribution or any derivative works that you create.
 (B) Patent Grant- Subject to the terms of this license, including the license conditions and
 limitations in section 3, each contributor grants you a non-exclusive, worldwide, royalty-free
 license under its licensed patents to make, have made, use, sell, offer for sale, import, and/or
 otherwise dispose of its contribution in the software or derivative works of the contribution in
 the software.

3. Conditions and Limitations
 (A) Reciprocal Grants- For any file you distribute that contains code from the software (in source
 code or binary format), you must provide recipients the source code to that file along with a copy
 of this license, which license will govern that file. You may license other files that are entirely
 your own work and do not contain code from the software under any terms you choose.
 (B) No Trademark License- This license does not grant you rights to use any contributors' name,
 logo, or trademarks.
 (C) If you bring a patent claim against any contributor over patents that you claim are infringed
 by the software, your patent license from such contributor to the software ends automatically.
 (D) If you distribute any portion of the software, you must retain all copyright, patent,
 trademark, and attribution notices that are present in the software.
 (E) If you distribute any portion of the software in source code form, you may do so only under
 this license by including a complete copy of this license with your distribution. If you distribute
 any portion of the software in compiled or object code form, you may only do so under a license
 that complies with this license.
 (F) The software is licensed "as-is." You bear the risk of using it. The contributors give no
 express warranties, guarantees or conditions. You may have additional consumer rights under your
 local laws which this license cannot change. To the extent permitted under your local laws, the
 contributors exclude the implied warranties of merchantability, fitness for a particular purpose
 and non-infringement.
```
