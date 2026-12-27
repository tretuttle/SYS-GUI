# Capture the demo media

One command regenerates every still and clip under `docs/media/screens/` and `docs/media/clips/`. Run it after a change to the UI, then commit the files it replaced. The capture finds the elements of a page by name. If a page renamed or removed one, first update the name in `Scripts/demo/shots.json` or `Services/HeadlessDemoRecorder.cs`. Until then, each shot that uses the old name fails, and the script replaces no file.

The media show the real app with curated data. The stills and clips come from a real SysHub build with its real runner, IPC, and parsers. The Sysinternals tools that would report on your computer are replaced by stand-ins that describe a fictional computer named `DEMO-PC`. That keeps your user name, computer name, processes, and network addresses out of a public repository.

## Before you start

You need:

- Windows 11 with PowerShell 7.6 or later. Earlier versions lack a .NET library that the script loads.
- Visual Studio, the .NET SDK, and Rust, as [CONTRIBUTING.md](../CONTRIBUTING.md#set-up) describes.
- `ffmpeg` and `ffprobe` on `PATH`.
- Microsoft Sysinternals Suite from the Microsoft Store or WinGet. The script copies its tools to a scratch folder and shows them in the catalog. The Store package lacks `dbgviewcli` and `procmonc`, and the script then warns that the captures lack them too. It stops if any other tool is missing. The media in this repository show them. To get the same result, add the two files from Microsoft's ZIP to a copy of the Store package, and pass that folder with `-SysinternalsDirectory`.

Then check the desktop:

- Use a display at 100% scaling. The recorder stops if the window opens on a display with another scale.
- Keep the display on and the session unlocked. The script does not start otherwise, because Windows may stop drawing.
- Use a normal shell, not an elevated one. An elevated SysHub ignores the demo tool folder, so the script stops in an elevated shell.

The script starts SysHub on a private Windows desktop that you do not see, so its windows do not appear in front of yours. It starts SysHub with `--no-tray`, so no icon appears in the notification area. If SysHub takes the focus from your windows anyway, the script fails. So far the capture has run on one PC only, so run your first one when an interruption does no harm. Do not start heavy work, such as a build, because the clips record in real time.

## Capture everything

```powershell
pwsh Scripts/Capture-Demos.ps1
```

The script prints a table of the files it checked and exits with code 0. Look at every picture before you commit it, because no check can judge whether a picture looks good.

When a check fails, the script names the file and the check, exits with a nonzero code, and leaves `docs/media` as it was. The rejected files are in `%TEMP%\syshub-demo-rejected`.

The README hero and the social preview are made from the `home` stills. When those stills change, make both images again. This needs Microsoft Edge or Google Chrome:

```powershell
pwsh Scripts/brand/Build-BrandAssets.ps1
```

## Parameters

| Parameter | Effect |
| --- | --- |
| `-Shot home,settings` | Captures only these shots. The ids are in `Scripts/demo/shots.json`. |
| `-VerifyOnly` | Checks the media folder and captures nothing. |
| `-MediaRoot <folder>` | Uses another media folder instead of `docs/media`. |
| `-SysinternalsDirectory <folder>` | Copies the suite from this folder instead of the installed package. |

## What the script checks

| Check | A file fails when |
| --- | --- |
| `exists` | It is missing. |
| `size` | It is larger than the budget for its type in `shots.json`. |
| `pixels` | Its width or height differs from the window size in `shots.json`. |
| `blank` | One flat color fills more than 93% of the page area. |
| `theme` | A dark picture is light, or a light picture is dark. |
| `frames` and `duration` | A clip does not have the length that `shots.json` declares. |
| `motion` | A clip shows fewer than four different pictures, sampled once a second. |
| `png` | A PNG still is truncated or has a corrupted chunk. |
| `privacy` | The text that Windows reads in a still or sampled frame, or the window element text written beside the media during capture, matches your user name, the name of your profile folder, your computer name, domain, local IP addresses, or any user profile path. A picture in which Windows reads no text fails too. |

The script also fails when the files it checked are together larger than `maxTotalBytes` in `shots.json`. That message names no file.

To prove that `exists`, `blank`, `theme`, and `privacy` reject bad stills, run `pwsh Scripts/demo/Test-MediaChecks.ps1`. It plants faults in copies of the stills and expects a failure for each one. It prints `miss` for a planted computer name, path, or address that the check does not find, and such a line does not fail the run. Most often Windows did not read the text, but a rule that does not match looks the same. If Windows does not read the planted user name, the run fails. The other checks have no such test.

## How private data stays out

The control is at the source. The names, private paths, and addresses of your computer never reach the window. Other values are real, such as the clock, the regional formats, the accent color, the path of the Windows folder, and the process ID of one helper process. These measures keep the private data out:

- `Scripts/demo/demo_tool.rs` stands in for `pslist`, `PsInfo`, `tcpvcon`, `sigcheck`, `Listdlls`, and `handle`. It prints the files in `Scripts/demo/machine/` in the format of the real tools. No real Sysinternals tool runs during a capture, and the script refuses a shot that opens the page of a tool without a stand-in or presses any button other than `RunButton` on a stand-in tool page.
- The addresses in `connections.csv` come from the ranges that RFC 5737 and RFC 3849 reserve for documentation, apart from `0.0.0.0` and `::`, which mean any address.
- The Process Inspector needs a live process, so the script starts a hidden Windows PowerShell for it and stops it afterward. Its image path is under `C:\Windows`.
- The app shows the path of its tools folder. The script keeps the demo tools in `%ProgramData%\syshub-demo-drive` under a `Global\` cross-session mutex and maps that folder to a free drive letter from `S:` to `W:`, so the app shows a path such as `S:\Sysinternals`. One notice on the Settings page shows the real folder behind the letter. That is why the folder is not in your profile. The script removes the folder, any dead `syshub-demo-scan-*` folders, and the drive letter when it ends, failing if `subst /D` exits nonzero. If it is killed, or if a file is still in use, the next run removes what is left.
- The recorder paints an opaque background behind the app, because Mica takes its tint from your wallpaper.
- Each shot reports the tools folder that SysHub used. The script stops when that is not the folder with the stand-ins. Without this check, a SysHub that cannot read its settings file would use your installed suite and could show your real processes and connections.

The recorder writes the visible text of the window's elements beside each still and clip during a capture, and the script scans that exact text as well as the pixels. The OCR `privacy` check alone is weak on small text. It reads the finished files with the OCR engine that is built into Windows, and nothing leaves your computer. On the PC where this was measured, that engine did not read a planted UNC name, a profile path, or an IPv6 address. It read one digit of an IPv4 address wrong, and it lost the dots of one address in a dark picture. So look at every picture yourself before you commit it.

A clip has hundreds of frames, and the `privacy` check reads one frame per second. To look at all of them, write the frames of every clip as contact sheets into a new folder:

```powershell
pwsh Scripts/demo/New-ReviewSheets.ps1 -OutPath $env:TEMP\syshub-review
```

The script keeps a frame only when it differs from the last frame that it kept, and it prints how many frames each clip has. It stops if a kept frame is missing from the sheets. It judges nothing, so look at every sheet. Delete the folder afterward, because it holds the same pictures as the clips.

## Add a shot

1. Add an entry to `shots` in `Scripts/demo/shots.json`. Give it an `id`, the `steps` that reach the page, and the output files under `stills` or `clip`.
2. Add an `await` step that names the condition for a finished page. Without it, the picture can show a page that is still loading. A step that only moves the view, such as `reveal`, can follow it.
3. Run `pwsh Scripts/Capture-Demos.ps1 -Shot <id>` and look at the result.

These verbs are available in `steps` and in the `beats` of a clip:

| Verb | `target` | `value` |
| --- | --- | --- |
| `navigate` | `home`, `all`, `monitor`, `settings`, or a tool, such as `tool:PsInfo` | Arguments to run the tool with |
| `choose` | The name of a segmented control | The tag of the item |
| `press` | The name of a button | |
| `type` | The name of a text box | The text |
| `scroll` | | Page heights to scroll the current page by |
| `reveal` | The name of an element to scroll into view | |
| `sample` | | The number of samples that the Live Monitor charts need |
| `inspect` | `powershell`, the only live process in the demo data. The process ID of any other one can belong to a real process on your computer. | |
| `await` | `catalog`, `connections`, `console-full`, `run-finished`, `inspection`, or `modules` | |

An element name is its `x:Name` in the XAML. When a page no longer has the element, the capture fails and names it. To add a verb or a condition, extend the tables in the `ShotDirector` constructor in `Services/HeadlessDemoRecorder.cs`.

A beat starts at its `at` time in seconds, or when the beat before it ends if that is later. The clip always has the length in `seconds`, and the capture fails when the beats take longer.

## Fix common problems

| Message | Do this |
| --- | --- |
| `The display is off` | Wake the display and run the script again. It keeps the display on while it captures. |
| `The session is locked` | Unlock the session. A disconnected remote desktop session cannot capture either. |
| `ffmpeg is not on PATH` | Run `winget install Gyan.FFmpeg`, then open a new shell. |
| `the display is at 150% scaling` | Set the main display to 100% scaling while you capture. |
| `the computer is too busy to record` | Close heavy work, such as a build, and run the script again. |
| `element '<name>' is missing` | A page renamed or removed the element. Update the step in `shots.json`. If no step has that name, update `Services/HeadlessDemoRecorder.cs`. |
| `Another capture is running` | Wait for the other run. Two runs cannot share the instance names. |

The script keeps its build in `%TEMP%\syshub-demo-build-<id>`, so the next run compiles only what changed. Delete that folder to build from the start.
