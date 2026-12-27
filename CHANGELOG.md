# Changelog

This file lists the changes that a SysHub user will notice. It follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and versions follow [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [1.0.0] - Unreleased

The first release. SysHub needs x64 Windows 10 build 19041 or later. The installers are not code-signed, so SmartScreen may warn before the first run.

### Added

- Search, browse by category, pin, and launch the Microsoft Sysinternals tools from one window. Press `Ctrl+K` on any page to search. SysHub includes no Sysinternals tools. It uses the copy on your PC.
- Find that copy automatically when it comes from the Microsoft Store, WinGet, a standard Sysinternals folder, or `PATH`. You can also choose a folder.
- Install or update the Sysinternals Suite from Microsoft, through WinGet or the Microsoft Store.
- Run a command-line tool inside SysHub, read its output as it arrives, and cancel it. A run continues while you use other pages. Command presets fill in common arguments.
- Open a command-line tool in Windows Terminal or Command Prompt instead. With elevation, it always opens in Command Prompt.
- Watch processes and network endpoints in Live Monitor, with CPU and memory charts. The data comes from `pslist`, `psinfo`, and `tcpvcon`.
- Inspect a process from Live Monitor. SysHub shows its signature, loaded DLLs, and open handles with `sigcheck`, `Listdlls`, and `handle`. It can also end the process, or its whole tree, after you confirm. SysHub offers to restart as administrator when that may show more of the process.
- Keep SysHub in the system tray, with your pinned tools in the tray menu.
- Reopen the window at the size and position that it had when you closed it.
- Install with a setup program, a per-machine MSI, or a portable ZIP. Each release has SHA-256 checksums and build provenance attestations.

### Security

- SysHub elevates a tool only from the Microsoft Store package of the Sysinternals Suite, the WinGet folder for all users, or a folder named `Sysinternals` directly in `C:\Program Files` or `C:\Program Files (x86)`. It also refuses a tool that your account can change or replace there without administrator rights. Outside the Store package, Microsoft must have signed the tool and every other program file in its folder. A SysHub that runs as administrator makes the same checks before it starts any tool.
- SysHub refuses to open a terminal if the command is too long for Command Prompt, or if a line break or another control character, except a tab, is inside the arguments. For a terminal that runs as administrator, it also refuses a variable that it does not know, such as `%CD%`, and any other text between two percent signs.
- A terminal that runs as administrator is always Command Prompt. An elevated Windows Terminal would take key bindings from a settings file that any program of your account can change.
- Only your own Windows account can connect to the pipe between the two SysHub processes, and remote connections are refused.
- By default, SysHub passes `-accepteula` to every Sysinternals tool that it starts except RDCMan and Process Monitor CLI (`procmonc`). You can turn that off in Settings. A tool's page then offers **Accept and run**, which passes it for that one command.
- The Process Inspector checks the signature of a private copy of a program, so the file cannot change during the check. It first asks Windows whether the process runs the file at that path. It shows no verdict when the process runs another file. When Windows does not answer, a notice says that the verdict is about the file and not confirmed for the process.
- Before the Process Inspector ends a process, SysHub reads the process again. It ends nothing if the process has exited, or if it cannot confirm that it is still the same process that you selected.
- The Process Inspector can restart SysHub as administrator, but only from `C:\Program Files\SysHub`, and only if your account cannot change that folder without administrator rights.
- The Process Inspector leaves out DLL and handle rows that can come from a program's own command line or file name.
- When SysHub runs as administrator, it installs the WinGet edition of the suite for all users.

[1.0.0]: https://github.com/tretuttle/SYS-GUI/releases/tag/v1.0.0
