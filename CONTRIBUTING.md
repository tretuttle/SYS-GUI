# Contributing to SysHub

Bug reports, fixes, and focused features are welcome. Open an issue or a [discussion](https://github.com/tretuttle/SYS-GUI/discussions) before you start a large change, so that you do not build something that will not be merged. Report a vulnerability [privately](SECURITY.md), not in an issue.

SysHub is two programs. `SysHub.exe` is a Rust runner in `native/syshub-runner`. `SysHub.UI.exe` is a WinUI 3 client in C#, in the repository root. [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) explains which one owns what.

## Set up

You need x64 Windows 10 build 19041 or later, and:

- Visual Studio 2026 with the .NET desktop and C++ desktop workloads. `Build-Release.ps1` builds the WinUI 3 client with the MSBuild of Visual Studio. Rust needs the C++ linker and the Windows SDK. `Build-Release.ps1` also finds the Build Tools for Visual Studio, but nobody has tested a build with them.
- The .NET 10 SDK. A newer SDK can build SysHub, but the tests still need the .NET 10 runtime.
- Stable Rust for `x86_64-pc-windows-msvc`, with clippy.

Visual Studio 2026 (18.13), .NET SDK 11.0.101 with the .NET 10 runtime, and Rust 1.100 are known to work together.

You do not need the Sysinternals Suite to build or test. Install it to use the app.

## Build and run

Run the commands in this guide from the repository root in PowerShell 7.

```powershell
.\Scripts\Build-Release.ps1 -SkipInstaller -SkipTests
```

The script lints the runner, builds both programs, and stages them in `publish\win-x64`. It deletes that folder, `dist`, and the old build output first.

Do not share the result. A local build contains the path of your Windows profile folder.

Start your build with its own instance name. It then keeps its settings, pipe, and tray icon apart from an installed SysHub:

```powershell
.\publish\win-x64\SysHub.exe --instance dev
```

Delete `%LOCALAPPDATA%\SysHub-inst-dev` when you are done. The window keeps its icon cache and `ui-error.log` in `%LOCALAPPDATA%\SysHub` for every instance.

## Test

Run the checks that cover your change. CI runs all of them on every pull request and on every push to `main`. It also builds both installers, and installs and removes SysHub with them.

For a change to the C# client:

```powershell
dotnet test tests\SysinternalsHub.Tests\SysinternalsHub.Tests.csproj
```

For a change to the Rust runner, from a terminal that is not elevated:

```powershell
Push-Location native\syshub-runner
cargo clippy --locked --all-targets -- -D warnings
cargo clippy --locked --all-targets --features test-elevated-custom-dir -- -D warnings
cargo build --release --locked --example fake_tool --bin SysHub
cargo test --release --locked -- --test-threads=1
Pop-Location
```

Build `fake_tool` first, because the integration tests start it. Keep `--test-threads=1`, because those tests depend on timing. [docs/TESTING_AND_DEMOS.md](docs/TESTING_AND_DEMOS.md) has the commands for an elevated terminal.

For a change to the documentation:

```powershell
pwsh Scripts/Test-Docs.ps1
```

If you change a dependency in `Cargo.toml`, run `cargo check` in `native\syshub-runner` and commit `Cargo.lock` too. The commands above use `--locked` and fail when the two files disagree.

## Send a pull request

1. Create a branch from `main`.
2. Add a test that fails without your change, when a test can show it.
3. Add a line to `CHANGELOG.md` for anything that a user will notice. Put it in the top section.
4. Open the pull request against `main` and fill in the template.

Keep one change in each pull request. Do not add Microsoft binaries, icons, or logos to the repository. They belong to Microsoft, which [offers no licenses to distribute the Sysinternals tools](https://learn.microsoft.com/en-us/sysinternals/license-faq).

SysHub uses the [MIT License](LICENSE), and your contribution is released under it too.
