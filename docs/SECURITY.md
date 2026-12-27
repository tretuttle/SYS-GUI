# SysHub threat model

SysHub starts administrative tools, and it can run elevated. This document describes what SysHub trusts, which attacks it blocks, which it does not block, and where the code is. To report a vulnerability, follow the [security policy](../SECURITY.md).

`SysHub.exe` (the Runner) and `SysHub.UI.exe` (the client) both start with the rights of the user who starts them. Their manifests request `asInvoker`. SysHub installs no service, no driver, and no scheduled task. Some Sysinternals tools [load a driver of their own](#hidden-cli-tools).

## Trust boundaries

| Boundary | Threat | Control |
| --- | --- | --- |
| Network to pipe | A remote computer opens the pipe | `PIPE_REJECT_REMOTE_CLIENTS` |
| Other users to pipe | Another user sends commands | A pipe ACL with one entry, for the current user |
| Unelevated process to elevated Runner | Malware of the same user controls an elevated Runner through its pipe, mutex, files, or tool folders | A high integrity label on the pipe and mutex, server checks, fixed trusted folders, and reparse point checks. [Some inputs stay trusted](#what-an-elevated-syshub-still-trusts). |
| Client to Runner | The client asks the Runner to start any program or open any URL | Tool IDs instead of paths, a fixed list of link targets, and input validation. These stop a faulty client, not a malicious one. |
| User-writable folder to elevated tool | A replaced tool runs as administrator | SysHub starts a program as administrator only from four places in `Program Files` and `Program Files (x86)`, and only if the user cannot change the files there. Outside the Store package, Microsoft must have signed every program file in the folder. An elevated Runner applies the same rule to each tool that it starts. The rule [has limits](#which-programs-syshub-starts-as-administrator). It does not cover a normal start of a tool that requests elevation itself. |
| Hidden CLI tool to Runner | A tool inherits handles or keeps running | Three inherited handles, and Job Objects that end the tool |

SysHub does not defend against a process that already runs as the same user at the same integrity level. Such a process can connect as `activator`, which can open the window and quit SysHub. It can also edit `settings.json` or replace tools in the user's own folders.

SysHub does not defend against a malicious client either. Such a client can set `customToolsDirectory` to a folder with its own programs, which an unelevated Runner then starts.

## Pipe and mutex

`RunnerIdentity::pipe_sddl` (`win32.rs`) builds the security descriptor for both objects:

| Runner | Security descriptor |
| --- | --- |
| Unelevated | `D:P(A;;GA;;;<userSid>)S:(ML;;NW;;;ME)` |
| Elevated | `D:P(A;;GA;;;<userSid>)S:(ML;;NWNR;;;HI)` |

- `D:P` blocks inherited entries. The single entry grants access to the current user. Administrators and other users have no entry.
- The label on the elevated objects blocks processes with a lower integrity level from reading or writing them.

Other pipe controls:

- **First instance.** The Runner creates the pipe with `FILE_FLAG_FIRST_PIPE_INSTANCE`. If another process already owns the name, startup fails.
- **Impersonation.** The client and the second Runner instance connect at the identification level, so a pipe server cannot act as the user.
- **Handshake.** The Runner disconnects a client that does not complete `hello` within 5 seconds.
- **Client identity.** The Runner accepts the `ui` role only from the process ID of the `SysHub.UI.exe` that it started. Release builds also accept two startup options that change this rule. With `--ui-exe <path>`, the Runner starts that program instead and gives it the `ui` role. An [elevated Runner](#when-the-runner-is-elevated) refuses this option. With `--no-ui`, the Runner accepts the `client` role from every process that can open the pipe. That role has the same rights as `ui`.
- **Server identity.** The client requires `--runner-pid` and compares it with the process ID of the pipe server before it sends `hello`. It then holds a handle to that process, so Windows cannot give the process ID to another process unnoticed.

### Second launch

An elevated and an unelevated SysHub can run side by side, because the mutex and pipe names contain `high` or `medium`. An unelevated process could create objects with the `high` names in advance. Before a second launch sends `ui.open`, `instance.rs` therefore reads the token of the pipe server process. The user SID and the elevation must match its own, and the `runnerPid` in the `hello` reply must be the ID of that process. An unelevated process that holds one of these names can still stop an elevated SysHub from starting.

## Trusted folders

An unelevated Runner can find a tool or `winget.exe` through `PATH`. It [checks the tool](#which-programs-syshub-starts-as-administrator) before it requests elevation for it. SysHub does not use `PATH`, the current directory, or `%ProgramFiles%` to find these programs and folders:

- `cmd.exe` and `explorer.exe` come from `GetSystemDirectoryW` and `GetWindowsDirectoryW`.
- The Program Files folders come from `SHGetKnownFolderPath`.
- The local AppData folder of an elevated Runner comes from `ProfileImagePath` in the current user's entry under the `ProfileList` key of `HKEY_LOCAL_MACHINE`. The `USERPROFILE` and `LOCALAPPDATA` variables do not affect that value.

When `ProfileImagePath` is missing, the Runner calls `SHGetKnownFolderPath` for the AppData folder, and the result follows `USERPROFILE`. The client always uses this call. `USERPROFILE` therefore decides where the client writes `ui-error.log`, `ui-state.json`, and `icon-cache`, even when it is elevated.

### When the Runner is elevated

- It ignores `customToolsDirectory`.
- It skips the user's WinGet folder, `C:\Sysinternals`, `C:\SysinternalsSuite`, `C:\Tools\Sysinternals`, `%USERPROFILE%\Sysinternals`, and `PATH`.
- It accepts a Store package only under `<ProgramFiles>\WindowsApps`. A package that a developer registered from another folder does not count.
- It never opens Windows Terminal. Every terminal that it opens is [Command Prompt](#terminals-that-run-as-administrator).
- It uses `winget.exe` only from a package under `<ProgramFiles>\WindowsApps`, not the alias in the user's profile.
- It refuses the startup options `--ui-exe` and `--headless-demo`, and exits before it opens a window.
- It starts a tool or `winget.exe`, with or without a window, only if the program passes [the rule for elevated programs](#which-programs-syshub-starts-as-administrator).
- It keeps only the [environment variables that it knows](#environment-variables-of-an-elevated-runner).

The Cargo feature `test-elevated-custom-dir` lets elevated CI tests use a custom folder and start an unsigned stand-in tool when `SYSHUB_TEST_ALLOW_ELEVATED_CUSTOM_DIR=1` is set. Release builds do not enable the feature. `Scripts/Build-Release.ps1` fails if the variable name appears in the staged `SysHub.exe`.

#### Environment variables of an elevated Runner

A program without administrator rights can set environment variables for the user. Some of them, such as `DOTNET_STARTUP_HOOKS`, tell .NET to load a DLL. When an elevated Runner starts, it therefore removes every variable that is not in a fixed list (`ELEVATED_ENV_ALLOWLIST` in `supervise.rs`). The client, the tools, and `winget` get the same list.

- **From Windows.** The Runner asks Windows for the Windows folder, the Program Files folders, `ProgramData`, and `PATHEXT`, and ignores the values that it inherited. `PATH` contains only folders of Windows.
- **Temporary files.** `TEMP` and `TMP` are `C:\Windows\SystemTemp`, or `C:\Windows\Temp` on a PC without that folder. A preset that writes to `%TEMP%` writes there.
- **From the user.** `USERPROFILE`, `APPDATA`, `LOCALAPPDATA`, the names of the user and the PC, and a few others keep the values that the Runner inherited.
- **Not passed on.** Everything else, such as `_NT_SYMBOL_PATH`. To use symbols in an elevated Process Explorer or VMMap, set the symbol path in the tool.

### What an elevated SysHub still trusts

An elevated SysHub relies on these inputs. A program without administrator rights can change some of them.

- **Its own folder.** The Runner starts `SysHub.UI.exe` from the folder of `SysHub.exe` and does not check who can change that folder. SysHub Setup always installs in `<ProgramFiles>\SysHub`. The MSI accepts another folder, and the portable version runs from any folder. Before you run SysHub as administrator, make sure that its folder requires administrator rights to change.
- **The tool folders.** The Runner checks each tool before it starts it. The [known gaps](#which-programs-syshub-starts-as-administrator) of these checks also apply here.
- **`settings.json`.** An elevated and an unelevated Runner of the same user read and write the same file. The elevated Runner ignores only `customToolsDirectory`.
- **Web links.** SysHub opens a link with its own rights, so the browser can start as administrator.
- **The user's registry.** SysHub starts GUI tools and terminals, and opens links, through the Windows shell. For the shell, the file types and link types in the user's registry take priority. A changed entry can make the shell start another program as administrator.
- **`USERPROFILE`.** This variable sets the folder in which inline runs start. SysHub does not check who can change that folder.
- **Settings of the tools.** A tool that an elevated SysHub starts runs as administrator, and some tools load a DLL from a path in the user's registry. The [next section](#which-programs-syshub-starts-as-administrator) has an example.
- **Terminals.** Every terminal that an elevated SysHub opens runs as administrator and has [its own limits](#terminals-that-run-as-administrator).
- **`icon-cache` and `ui-state.json`.** The client shows images from the folder and takes the window position from the file. It does not check who wrote them.
- **Package names.** To find the Sysinternals Suite and `winget`, the Runner first asks the Windows package API. If that finds no usable package, the Runner searches `<ProgramFiles>\WindowsApps` for a folder of the expected package family. It reads the family from the name of the folder and does not check a signature.

### Which programs SysHub starts as administrator

A UAC prompt for `cmd.exe` shows Microsoft as the publisher, even when the tool inside comes from a folder that any program can change. An elevated Runner starts its tools without a prompt. SysHub therefore applies one rule (`TrustRule` in `trust.rs`) in both cases: before it requests elevation for a tool, and before an elevated Runner starts a tool or `winget.exe`. This includes the hidden tools of Live Monitor and the Process Inspector.

SysHub first resolves junctions and links in the path of the program. The result must be in one of these places:

- `<ProgramFiles>\WindowsApps`, in a package of the family `Microsoft.SysinternalsSuite_8wekyb3d8bbwe`, or for `winget.exe` of the family `Microsoft.DesktopAppInstaller_8wekyb3d8bbwe`
- `<ProgramFiles>\WinGet\Packages\Microsoft.Sysinternals.Suite_*`
- `<ProgramFiles>\Sysinternals`
- `<ProgramFiles(x86)>\Sysinternals`

More checks follow:

- **Permissions.** The user must not be able to change or replace the program, or any folder above it up to and including the Program Files folder. SysHub asks Windows for seven rights, one at a time, such as the rights to write, to delete, and to change permissions (`RIGHTS_TO_CHANGE`). It refuses the program if Windows grants one of them or gives no clear answer. An elevated Runner asks with the rights that the user's other programs have, and not with its own.
- **Files in the same folder.** Windows can load a DLL from the folder of a program, and `cmd.exe` can start a program from it by name. Every program file in the folder, such as an `.exe`, `.dll`, or `.sys` file, must therefore pass the check of the permissions, and Microsoft must have signed it. SysHub refuses every tool in a folder that contains a script, such as a `.cmd` or `.js` file, a `.manifest` or `.local` file, or a program file that is a link.
- **Signature.** The signature must be valid, the certificate must name the organization "Microsoft Corporation", and its chain must end at a root key of Microsoft that Windows knows. SysHub does not use the network for this, so a revoked certificate counts only after Windows has heard of it. The Runner keeps the answer until the file changes or the Runner ends.

The last two checks do not apply in `WindowsApps`. Windows protects the folders there and checks the signature of a package when it installs it. SysHub reads the family from the name of the package folder. The last part of that name is an ID that comes from the certificate of the publisher.

If a check fails, the launch fails with `untrusted_elevation_path`, and no UAC prompt appears. A hidden tool does not start either, and SysHub shows the reason. If the Program Files folder is itself a link to another folder, every tool in it fails. The Runner also checks all installed tools when it starts and after each scan, and sends the results with the catalog. The page of a tool then turns off a start that would fail and gives the reason. The Runner still makes its own check before each start. Only for a hidden start, and for RegJump when you run it inside SysHub, does it reuse an answer that allowed the same program in the last 10 seconds, because Live Monitor starts tools every few seconds. Only an administrator can make a folder that passed the checks changeable.

The rule applies to a request for elevation and to the `defaultRunElevated` setting, for a GUI tool and for a tool in a terminal. After the checks, SysHub starts the program by the resolved path and not by the path that it found. A junction that changes while the UAC prompt is open therefore does not change which program starts.

If UAC is off, or if the user is the built-in Administrator, all programs of the user already have administrator rights. An elevated Runner then skips the check of the permissions.

Nobody has run a complete start through a UAC prompt with these checks yet. The automated tests check what SysHub accepts, what it refuses, and which program it would start. They never request elevation.

A program without administrator rights can still get around the checks. These ways are known:

- **Other accounts.** SysHub asks Windows only about the user who runs SysHub. If an administrator has given another user write access to one of these folders, a program of that user can replace a tool there with another program that Microsoft signed.
- **Other files.** SysHub does not check the subfolders of the tool's folder, or files of other types, such as help files.
- **Earlier changes.** SysHub asks what the user can change now, not who changed a file before. A program that had write access earlier may have replaced a tool with another program that Microsoft signed, such as an old version with a known fault. The checks accept that program.
- **Settings of the tool.** SysHub does not check what the tool reads after it starts. A program can change the user's registry and environment variables, and some tools load a DLL from a path that they find there. For example, Process Explorer loads `dbghelp.dll` from a path in the user's registry.
- **The user's registry.** SysHub requests elevation through the Windows shell. For the shell, the file types in the user's registry [take priority](#what-an-elevated-syshub-still-trusts). A changed entry for `.exe` files can make the shell request elevation for another program. Nobody has tested this with SysHub.
- **Drive letters.** A program can make `C:` lead to a folder of its own for all programs of its user. The checks use the real drive, but the path that SysHub then passes to Windows starts with the drive letter. If a program changes the letter after the checks, Windows may start another program. Nobody has tested this with SysHub.
- **Terminals.** A terminal that SysHub elevates has [its own limits](#terminals-that-run-as-administrator).

An unelevated Runner makes none of these checks on a normal start. Windows then shows a UAC prompt for a tool that requests elevation in its own manifest, from any folder. In version 2026.12.0.0 of the suite, Autologon, CacheSet, Disk2vhd, DiskView, NotMyFault, and RAMMap request `requireAdministrator`. TCPView requests `highestAvailable`, which elevates it when the user is an administrator.

### When SysHub restarts as administrator

**Restart as administrator** in the Process Inspector starts an elevated copy of SysHub and then closes the running one. The client requests this elevation (`RestartAsAdministratorAsync` in `Services/ToolLauncherService.cs`), but the Runner decides whether it may. The Runner makes that check when it starts and after each scan, and sends the result with the catalog.

The Runner resolves junctions and links in the path of the running `SysHub.exe`. The result must be in `<ProgramFiles>\SysHub`. The user must not be able to change `SysHub.exe`, a folder above it, or a program file next to it, and the folder must not contain scripts, `.manifest` files, or `.local` files. SysHub has no signature, so only the permissions of the folder protect it. If a check fails, SysHub gives the reason, and no UAC prompt appears. Otherwise the client starts the resolved path.

A changed entry for `.exe` files in the user's registry can make the shell request elevation for another program. The elevated copy [trusts the same inputs](#what-an-elevated-syshub-still-trusts) as every elevated SysHub, such as the user's registry. When you start SysHub with "Run as administrator" in Windows, SysHub does not check its folder.

### Terminals that run as administrator

This section covers a terminal that an unelevated Runner elevates, and every terminal that an elevated Runner opens. SysHub protects them in these ways (`prepare_terminal_launch` in `launch.rs`):

- **Variables.** `cmd.exe` replaces variables before it reads escapes, and a program without administrator rights can create a variable with any name. A `&` in its value would start a second program as administrator. SysHub first replaces the variables that it knows. If text between two percent signs is then left in the command, SysHub opens no terminal and reports `launch_failed`. This also refuses harmless text, such as `%CD%`, `%%`, and `50% of 100%`, and every tool in a folder with a percent sign in its path, because the command names the folder twice.
- **Start folder.** `cmd.exe` looks for a program in its current folder first, and a program that runs as the user can add files to `%USERPROFILE%`. After a UAC prompt, Windows may start `cmd.exe` in the system folder, whatever folder SysHub requests. The command itself therefore changes to the tool's folder, which has passed the [checks](#which-programs-syshub-starts-as-administrator), before it starts the tool. A tool that writes a file without a path, such as `procdump -ma <pid>`, writes there. The folder of the Store package is read-only, also for an administrator, so such a command probably fails. Nobody has tried that.
- **Command Prompt only.** A terminal that runs as administrator is always Command Prompt, also when the settings prefer Windows Terminal. The source code of Windows Terminal 1.25 shows that it reads its `settings.json` from the user's profile, also when it runs as administrator, and that it reads the file again while it runs. A program that runs as the user can bind a key there to a command of its own. That command would then run as administrator. An elevated SysHub therefore reports that Windows Terminal is not available.

Nobody has opened a terminal as administrator with this code yet. For such a terminal, the automated tests check only the command and the folder that SysHub would pass to Windows.

A program without administrator rights can still get a program of its own to run in such a terminal. These ways are known:

- **The default terminal app.** Windows can open console programs in Windows Terminal, and a program can make that the default in the user's registry. The developers of Windows Terminal state that Windows does not do this for a program that runs as administrator, and that this comes from a limit of the platform ([issue 10276](https://github.com/microsoft/terminal/issues/10276) of `microsoft/terminal`). Nobody has measured it with SysHub. If a later version of Windows changes it, Command Prompt opens in Windows Terminal, and the settings file of Windows Terminal again decides what a key starts. A comment on that issue links a guide that registers an unpackaged copy of Windows Terminal, so that console programs that run as administrator open in it. Nobody here has tested that guide. It needs administrator rights, because a program that runs as administrator [ignores COM classes that are registered for one user only](https://learn.microsoft.com/en-us/windows/win32/com/the-com-elevation-moniker). On a PC that is set up that way, the same holds.
- **`PATH`.** If the current folder does not contain a program that you type without a path, `cmd.exe` searches the folders in `PATH`. A program that runs as the user can add a folder to the user's `PATH`.

## Files and reparse points

A user can create a directory junction in `%LOCALAPPDATA%` without administrator rights. An elevated process that follows the junction could overwrite a protected file. SysHub therefore checks for reparse points before it writes, replaces, renames, or appends to a file in its data folder. The check covers the file, every folder up to the local AppData folder, and that folder itself. SysHub also resolves the final path and requires it to stay inside that folder. It refuses a path that fails and does not follow it.

The check and the write are separate steps. A program that replaces a folder with a junction between the two steps can still redirect the write.

The Runner checks `settings.json`, its backups, and `runner-error.log` (`settings.rs`, `win32.rs`). The client checks `ui-error.log`, `ui-state.json`, and `icon-cache` (`Services/LocalPathSafety.cs`). After the client opens `ui-error.log`, it also checks that the opened file is in the expected folder before it writes.

### Settings that cannot be read

The user may have turned `autoAcceptEula` off in a file that SysHub cannot read. The setting is therefore `false` in all of these cases, until the user turns it on again or SysHub can read the file:

- **Locked, or behind a reparse point.** At startup, the Runner uses the defaults for the other settings. It does not replace the file until a read succeeds. If the file no longer exists, SysHub writes a new one the next time that it saves a setting, a pin, or a recent tool.
- **Not valid JSON.** The Runner renames the file to `settings.json.bad`, or to `settings.json.<n>.bad` if that name exists. Earlier backups are kept. It then writes a new `settings.json`. At startup, the other settings get their defaults. Later, they keep the values that they had.
- **Missing, next to a `settings.json.bad`.** SysHub may have stopped before it wrote the new file. To get the settings of a first start, delete both files.
- **A value other than `true`.** Only the JSON value `true` turns the setting on. `"true"`, `1`, and `null` turn it off.

The first two cases also apply to the settings file in the older `SysinternalsSuiteHub` folder, which SysHub reads when it has no `settings.json`. SysHub does not rename or change that file.

## Discovery

- SysHub adds an executable from a folder only when its name matches an ID in the embedded 78-tool catalog. The manifest of a Store package can add a tool that the catalog does not know.
- It reads `AppxManifest.xml` only from a Store package. An executable path in the manifest must be relative, must not contain `..`, and must resolve to a file inside the package.

## Input validation

- **NUL characters.** The Runner rejects a request whose text fields contain a NUL character with `bad_request`. Windows APIs stop reading at a NUL, so the license check and the started process could otherwise see different arguments.
- **Values.** `theme` and `backdrop` accept fixed values. `runId` accepts 1 to 64 characters from `[A-Za-z0-9_-]`.
- **Programs.** `tool.launch` and `run.start` accept catalog IDs, not paths. `shell.open` accepts seven fixed target names.
- **Quoting.** `quote_windows_arg` (`launch.rs`) escapes quotes and backslashes for the Windows command-line rules. For terminals, SysHub also escapes `;` in the command and the window title for Windows Terminal. It protects `%` and other special characters in the tool path from `cmd.exe`.
- **AutoRun.** SysHub starts `cmd.exe` with `/d`, which disables the `AutoRun` registry commands of the user. Without it, those commands would run in an elevated terminal.

Apart from NUL characters, SysHub does not restrict the arguments of a GUI tool or an inline run, elevated or not. It replaces `%NAME%` with the value of that environment variable and passes the arguments to the tool without `cmd.exe`.

In a terminal, `cmd.exe` reads the arguments before the tool does. `escape_cmd_arguments` (`launch.rs`) therefore escapes the characters that `cmd.exe` acts on: `&`, `|`, `<`, `>`, `^`, `%`, and double quotes. It runs after SysHub has replaced the variables, so their values are escaped too. The arguments reach the tool as text, with one exception for variables at the end of this section. `> out.txt` writes no file, `&` starts no second program, and `cmd.exe` replaces no variable of its own, such as `%DATE%`. When the command contains `!`, SysHub also starts `cmd.exe` with `/v:off`, which turns off delayed expansion.

SysHub opens no terminal and reports `launch_failed` in these cases:

- A line break or another control character, except a tab, is inside the arguments. `cmd.exe` has no escape for a line break. A NUL character fails earlier, with `bad_request`.
- The command line has more than 8,191 UTF-16 units, counted with the escapes, the change to the tool's folder, and the path of `cmd.exe`. `cmd.exe` starts nothing from a longer line.
- The terminal will run as administrator, and [text between two percent signs](#terminals-that-run-as-administrator) is left.

A terminal without administrator rights has one exception for variables. When a `%NAME%` has no value, SysHub passes it on with the name `^NAME^`, which `cmd.exe` normally does not find. A program can create a variable with that name, and a `&` in its value then starts a second program. SysHub replaces variables only once, so the value of a variable can also contain such a `%NAME%`. The second program has no administrator rights.

## Hidden CLI tools

A hidden tool inherits three handles only: `NUL` for input, and one pipe each for output and errors. It cannot inherit the Runner's pipe, mutex, or job handles. [ARCHITECTURE.md](ARCHITECTURE.md#process-supervision-and-shutdown) describes how Job Objects end these tools when a run is cancelled or SysHub exits.

Some Sysinternals tools load their own kernel driver when they run as administrator. `handle.exe`, which SysHub runs for the **Handles** tab, contains the Sysinternals driver `PROCEXP152.SYS` and the code to load it. An elevated SysHub runs `handle.exe` elevated.

## Ending a process

**End process** runs `pskill.exe`. **End tree** starts no tool, because the Runner ends each process of the tree itself. These rules apply in the Runner (`core.rs`, `inspect.rs`), and the client also checks the first two:

- The request must contain `confirmed: true`. The client sends it only after the user confirms a dialog.
- PIDs `0` and `4`, the Runner, and the client are refused. Other Windows processes, such as `winlogon.exe`, are not.
- **End tree** also refuses every ancestor of the Runner and the client, such as Explorer. The check reads a snapshot of all processes and refuses the request if it cannot take one.
- The Runner passes a number to `pskill.exe`, never a computer name, so the action is always local.

Windows gives the ID of a process that has exited to a new one. To end only the process that the user selected, the request carries the time at which Windows created it. The client gets this time with the first details that it reads for the panel. The Runner opens the process, compares the time, and keeps the process open until it has ended. While the process is open, Windows gives its ID to no other process. If the time differs, or if the client or the Runner cannot read it, SysHub ends nothing.

Windows also keeps the parent ID of a process after the parent has exited. A process can therefore name a parent that is a different, newer process. For **End tree**, the Runner counts a process as a child only if it started after its parent. It checks this for every process of the tree on an open handle and ends the process through that handle. The dialog lists the tree from the latest process list and leaves out processes that are more than a second older than their parent. The Runner takes its own list, so it can also end a child that started after the dialog opened. It repeats this until a new list shows no other process of the tree, because a process can start another one until it ends. After 50 lists it stops and reports `kill_failed`.

SysHub ends the process that the panel shows. The process list can be older than the panel, for example while Live Monitor is paused. If Windows has given the ID to another process since then, the panel shows that process if its file name fits the name in the list, and otherwise says that the process has exited. SysHub skips this comparison for file names with characters outside ASCII, because the lists may not print them correctly.

`Listdlls.exe` prints the file name and the command line of the inspected process, and `handle.exe` starts each row with the file name. The process controls both texts, so they can imitate the table of the tool. SysHub therefore asks Windows for the command line and the file name right before it runs the tool, and compares them with the output (`inspect.rs`):

- **DLLs.** SysHub reads only the rows after the last table header. It lists no DLLs if that header can come from the command line, or if Windows does not report the command line.
- **Handles.** SysHub leaves out each row in which it cannot tell where the file name ends and the process ID starts. The tab reports this only if no row is left.

A program can still make these tabs show false values. It can change its command line or rename its file after SysHub has asked Windows. It also chooses the names of its handles and the paths of its DLLs. SysHub reads the output line by line, so a line break in such a name can look like the start of another row.

## Signature of an inspected process

The **Overview** tab of the Process Inspector shows a verdict from `sigcheck.exe`. That tool checks the file at a path, not a process. A program can make the path of its process lead to another file. For example, it can rename its own folder and put a signed file at the old path. Before the Runner starts the tool, it therefore opens the file at the path for reading and keeps it open. It then asks Windows whether the process runs the file at that path (`check_image_file` in `inspect.rs`):

- If Windows confirms it, SysHub shows the verdict.
- If Windows says that the process runs another file, SysHub shows no verdict.
- If Windows gives no answer, or if the process ended while the Runner asked, SysHub shows the verdict. For a signed file it then shows no check mark, says that the publisher signed the file at the program's path, and adds the notice "Signed file, not confirmed for this process". For an unsigned file, or a signature that Windows did not confirm, the notice also says that the process may run another file. Windows gives no answer for an elevated process when SysHub is not elevated, for a protected process, and for nearly every Store app.
- If SysHub cannot open the file for reading, it shows no verdict. If it can read the file but cannot open it for the question, it shows no verdict either, unless Windows says that the user cannot change the file. A program decides who may open a file that it wrote itself.

A program could still make the path lead to a signed file at the moment when `sigcheck.exe` reads it. The Runner therefore copies the file that it holds open, and gives the tool the path of the copy (`HeldCopy`). While the tool runs, nobody can change, rename, or delete the copy. The Runner keeps it open and shares it only for reading, and its permissions let its owner only read it. SysHub accepts the row that `sigcheck.exe` prints only when the row names the copy.

- **Where.** The copy has a random name in `%TEMP%\syshub-sigcheck`. An elevated Runner uses `%LOCALAPPDATA%\Temp\syshub-sigcheck` and refuses links on the way there.
- **How long.** The Runner deletes the copy when the check ends. If the Runner ends first, the next check deletes the copy.
- **The program's own file.** The Runner holds it only while it copies it, which is usually less than a second and at most 15 seconds. During that time, on a local drive, no program can change, rename, or delete the file, or rename a folder above it. On a network share the server decides that.

These limits are known:

- A program that rewrites its own file after it started may get the verdict of the new content, while it still runs the old content. Nobody has measured that.
- A program whose file another program holds open for writing or deleting gets no verdict. An installer that runs from a temporary folder can be such a program.
- If the file cannot be copied, for example because the disk is full, SysHub shows no verdict.
- If a later check of the same process fails, the verdict of the earlier check stays next to the error.
- A program can cause the notice on purpose. It can refuse the question for its process, or take away its own rights to a file that it put at the path. The verdict then describes a file that the process may not run, and the notice says so.
- The verdict is what `sigcheck.exe` reports about the file. SysHub does not check the signature itself.

## Sysinternals license

SysHub never writes to `HKCU\Software\Sysinternals`, where the tools record that a user accepted their license.

By default, `autoAcceptEula` is `true`, and SysHub passes `-accepteula` to every tool that it starts except RDCMan and Process Monitor CLI (`procmonc`). The tool then records the acceptance. When the user turns the setting off:

- SysHub adds `-accepteula` to a command only when the user selects **Accept and run**. The tool's page offers this button when an inline run fails with `eula_required`.
- Before it starts a hidden tool, it reads the tool's `EulaAccepted` value. Without an accepted license it returns `eula_required` and does not start the tool, because the license dialog would wait where the user cannot see it.
- A GUI tool, or a CLI tool in a terminal, shows its license dialog itself.

An inline run skips the check when its arguments already contain `accepteula`.

An elevated and an unelevated SysHub of the same user share this setting. SysHub reads the file again when the user starts a tool, opens a section of Live Monitor, opens a tab of the Process Inspector, or ends a process. A change in one SysHub therefore applies to the next of these actions in the other one. If Live Monitor is already open there, its samples pass `-accepteula` until then.

An installation or an update of the suite in SysHub runs `winget` with `--accept-package-agreements` and `--accept-source-agreements`. SysHub Setup does not install the suite.

## SysHub Setup

SysHub Setup installs SysHub for all users of the PC, so it requests administrator rights. It keeps a copy of itself in `C:\ProgramData\Package Cache`, which Windows starts when you repair or uninstall SysHub. A program without administrator rights cannot change that copy. SysHub Setup is not signed, so its UAC prompt shows an unknown publisher.

## Release builds

- A version tag starts the release workflow (`.github/workflows/release.yml`). The workflow builds and tests the files, installs and removes SysHub with both installers on its runner, and attaches the files to a draft release, which a maintainer checks and publishes. A manual run uploads nothing.
- The workflow stops before it uploads a file if SysHub uses a prerelease version of a Windows App SDK package. [RELEASING.md](RELEASING.md#check-that-you-may-ship-the-windows-app-sdk) describes this check.
- The workflow uses `actions/attest` to create a GitHub build provenance attestation for the installer, the MSI, the portable ZIP, and `SHA256SUMS.txt`. It does not code sign them. The [FAQ](FAQ.md#how-do-i-verify-a-download) explains how to check a download.
- Default release builds do not contain `HeadlessDemoRecorder`, which captures the SysHub window and starts `ffmpeg`. It is compiled only in debug builds or with `/p:EnableHeadlessCapture=true`.
