#Requires -Version 7.6

<#
.SYNOPSIS
    Regenerates the stills and clips under docs\media\screens and docs\media\clips.
.DESCRIPTION
    Builds SysHub with its headless recorder, points isolated instances at a demo tool set, captures the
    shots listed in Scripts\demo\shots.json, checks every file, and then replaces the files in docs\media.
    docs\media changes only after every check passes. SysHub runs on a private Win32 desktop, so its windows
    never appear in front of you. docs\DEMO_CAPTURE.md explains the details.
.PARAMETER Shot
    The ids of the shots to capture or check. The default is every shot.
.PARAMETER VerifyOnly
    Checks a media folder against the shot table. Captures nothing and changes nothing.
.PARAMETER MediaRoot
    The media folder to check or replace. The default is docs\media.
.PARAMETER SysinternalsDirectory
    A folder with the Sysinternals Suite. The default is the installed Store or WinGet package.
.EXAMPLE
    pwsh Scripts/Capture-Demos.ps1
.EXAMPLE
    pwsh Scripts/Capture-Demos.ps1 -Shot home,settings
.EXAMPLE
    pwsh Scripts/Capture-Demos.ps1 -VerifyOnly
#>
[CmdletBinding()]
param(
    [string[]]$Shot,
    [switch]$VerifyOnly,
    [string]$MediaRoot,
    [string]$SysinternalsDirectory
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$demoDir = Join-Path $PSScriptRoot 'demo'
$runDir = Join-Path $env:TEMP 'syshub-demo'
# SysHub can show the real folder behind the drive letter, so the demo tools are kept out of the user profile.
$driveDir = Join-Path $env:ProgramData 'syshub-demo-drive'
$rejectedDir = Join-Path $env:TEMP 'syshub-demo-rejected'
$instancePrefix = 'gh-demo-'
$shotTimeout = [TimeSpan]::FromSeconds(180)
$MediaRoot = if ($MediaRoot) { $PSCmdlet.GetUnresolvedProviderPathFromPSPath($MediaRoot) } else { Join-Path $root 'docs\media' }

. (Join-Path $demoDir 'Import-CaptureHost.ps1')
$table = Get-Content (Join-Path $demoDir 'shots.json') -Raw | ConvertFrom-Json
$Shot = @($Shot -split ',' | Where-Object { $_ })  # pwsh -File passes a list as one string.
$unknown = $Shot | Where-Object { $_ -notin $table.shots.id }
if ($unknown) { throw "Scripts\demo\shots.json has no shot named $($unknown -join ', '). It has $($table.shots.id -join ', ')." }
$shots = $table.shots | Where-Object { -not $Shot -or $_.id -in $Shot }

function Write-Step([string]$Text) { Write-Host $Text -ForegroundColor Cyan }

function Invoke-Tool([string]$Command, [string[]]$Arguments) {
    $output = & $Command @Arguments 2>&1 | Out-String
    if ($LASTEXITCODE -ne 0) { throw "$Command exited with code $LASTEXITCODE.`n$output" }
    $output
}

#region Prerequisites and build

function Find-MSBuild {
    $vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
    if (Test-Path $vswhere) {
        # vswhere looks only for Community, Professional, and Enterprise unless -products names more.
        $query = '-latest', '-prerelease', '-requires', 'Microsoft.Component.MSBuild', '-find', 'MSBuild\**\Bin\MSBuild.exe'
        @(& $vswhere @query) + @(& $vswhere -products '*' @query) | Select-Object -First 1
    }
}

function Assert-CanCapture([string]$MSBuild) {
    $identity = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
    $problems = @(
        foreach ($command in 'ffmpeg', 'ffprobe', 'cargo', 'rustc', 'powershell.exe') {
            if (-not (Get-Command $command -ErrorAction Ignore)) { "$command is not on PATH." }
        }
        if (-not $MSBuild) { 'MSBuild is missing. Install Visual Studio 2026 with the .NET desktop and C++ desktop workloads.' }
        if ($identity.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
            'This shell is elevated, and an elevated SysHub ignores the demo tool folder. Use a normal shell.'
        }
        if (-not [SysHubDemo.Desktop]::IsDisplayOn()) { 'The display is off, and Windows may stop drawing. Wake it.' }
        if ([SysHubDemo.Desktop]::IsSessionLocked()) { 'The session is locked, and Windows may stop drawing. Unlock it.' }
    )
    if ($problems) { throw "Capture cannot run now.`n  $($problems -join "`n  ")" }
}

# Builds in a mirror of the sources, so the checkout never holds a binary with the recorder in it. The
# mirror stays in %TEMP% between runs, which makes the next build incremental.
function Build-CaptureApp([string]$MSBuild) {
    $key = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($root))).Substring(0, 8)
    $source = Join-Path $env:TEMP "syshub-demo-build-$key"
    robocopy $root $source /MIR /XD .git .github .vs bin obj target publish dist docs tests Installer /XF *.md *.log /NFL /NDL /NJH /NJS /NP | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "robocopy could not mirror the sources (exit code $LASTEXITCODE)." }

    $runnerDir = Join-Path $source 'native\syshub-runner'
    $standIn = Join-Path $source 'demo-tool.exe'
    $builds = @(
        @{ Name = 'SysHub.UI'; Path = $source; Command = $MSBuild; Arguments = @(
                'SysinternalsHub.csproj', '/restore', '/t:Build', '/p:Configuration=Release', '/p:Platform=x64'
                '/p:EnableHeadlessCapture=true', '/m', '/nologo', '/v:minimal') }
        @{ Name = 'SysHub runner'; Path = $runnerDir; Command = 'cargo'; Arguments = @(
                'build', '--release', '--locked', '--bin', 'SysHub', '--target-dir', 'target') }
        @{ Name = 'demo stand-in'; Path = $source; Command = 'rustc'; Arguments = @(
                '--edition', '2024', '-O', '-C', 'panic=abort', '-C', 'target-feature=+crt-static', '-D', 'warnings'
                '-o', $standIn, (Join-Path $source 'Scripts\demo\demo_tool.rs')) }
    )
    $builds | ForEach-Object -Parallel {
        Set-Location $_.Path
        $arguments = $_.Arguments
        $output = & $_.Command @arguments 2>&1 | Out-String
        if ($LASTEXITCODE -ne 0) { throw "The $($_.Name) build failed.`n$output" }
    }

    # The mirror keeps the output of an older target framework, so the newest build counts.
    $app = (Get-ChildItem (Join-Path $source 'bin\x64\Release') -Recurse -Filter SysHub.UI.exe |
        Sort-Object LastWriteTime | Select-Object -Last 1).DirectoryName
    Copy-Item (Join-Path $runnerDir 'target\release\SysHub.exe') $app -Force
    [pscustomobject]@{ Folder = $app; Runner = Join-Path $app 'SysHub.exe'; StandIn = $standIn }
}

#endregion
#region Demo tool set

function Find-SysinternalsSuite {
    $candidates = if ($SysinternalsDirectory) { $SysinternalsDirectory } else {
        powershell.exe -NoProfile -Command '(Get-AppxPackage Microsoft.SysinternalsSuite).InstallLocation'
        Get-Item "$env:LOCALAPPDATA\Microsoft\WinGet\Packages\Microsoft.Sysinternals.Suite*", "$env:ProgramFiles\WinGet\Packages\Microsoft.Sysinternals.Suite*" -ErrorAction Ignore |
            ForEach-Object FullName
    }
    foreach ($candidate in $candidates | Where-Object { $_ }) {
        foreach ($tools in (Join-Path $candidate 'Tools'), $candidate) {
            if (Test-Path (Join-Path $tools 'procexp*.exe')) {
                return [pscustomobject]@{ Tools = $tools; Icons = Join-Path $candidate 'Resources' }
            }
        }
    }
    throw 'The Sysinternals Suite was not found. Install it, or pass -SysinternalsDirectory.'
}

function Assert-SafeShots($TargetShots, [string[]]$StandIns) {
    foreach ($shot in $TargetShots) {
        $currentPage = $null
        $sequence = @($shot.steps)
        if ($shot.clip) { $sequence += @($shot.clip.beats) }
        foreach ($step in $sequence) {
            if ($step.do -eq 'navigate') {
                $currentPage = $step.target
                if ($currentPage -like 'tool:*') {
                    $toolId = $currentPage.Substring(5)
                    if ($toolId -notin $StandIns) {
                        throw "shots.json opens $toolId, which has no stand-in. A shot may open only $($StandIns -join ', ')."
                    }
                }
            } elseif ($step.do -eq 'press') {
                $toolId = if ($currentPage -like 'tool:*') { $currentPage.Substring(5) } else { $null }
                if (-not $toolId -or $toolId -notin $StandIns -or $step.target -ne 'RunButton') {
                    throw "shots.json presses '$($step.target)' on '$currentPage', which has no stand-in check. Only RunButton on a stand-in tool page may be pressed."
                }
            } elseif ($step.do -eq 'inspect' -and $step.target -ne 'powershell') {
                throw "shots.json inspects $($step.target). A shot may inspect only powershell, because the ID of any other process can belong to a real one on this computer."
            }
        }
    }
}

# The catalog shows the real suite. Every tool that would report on this machine is a stand-in with
# curated output, so private data never reaches the window.
function New-DemoToolSet([string]$StandIn, [string]$Drive) {
    Assert-SafeShots $shots $table.standIns
    $suite = Find-SysinternalsSuite
    $tools = New-Item -ItemType Directory (Join-Path $Drive 'Sysinternals\Tools')
    $icons = New-Item -ItemType Directory (Join-Path $Drive 'Sysinternals\Resources')
    $catalog = (Get-Content (Join-Path $root 'native\syshub-runner\assets\catalog.json') -Raw | ConvertFrom-Json).entries

    $copied = foreach ($id in $catalog.id) {
        $binary = if ($id -in $table.standIns) { $StandIn } else {
            "${id}64.exe", "$id.exe" | ForEach-Object { Join-Path $suite.Tools $_ } | Where-Object { Test-Path $_ } | Select-Object -First 1
        }
        if ($binary) { Copy-Item $binary (Join-Path $tools "$id.exe"); $id }
    }
    # The Store package lacks these two tools, which are in the ZIP of the suite.
    $storeLacks = 'dbgviewcli', 'procmonc'
    $missing = $catalog.id | Where-Object { $_ -notin $copied }
    $unexpected = $missing | Where-Object { $_ -notin $storeLacks }
    if ($unexpected) { throw "The suite in $($suite.Tools) lacks $($unexpected -join ', ')." }
    if ($missing) { Write-Warning "The suite in $($suite.Tools) lacks $($missing -join ', '), so the captures do not show them." }
    Get-ChildItem $suite.Icons -Filter '*-AppIcon.altform-unplated.png' -ErrorAction Ignore | Copy-Item -Destination $icons
    $copied.Count
}

# The app shows the path of its tools folder. A drive letter keeps that path short and the same on every computer.
function Mount-DemoDrive([string]$Folder) {
    $used = [IO.DriveInfo]::GetDrives().Name
    $letter = 'S:', 'T:', 'U:', 'V:', 'W:' | Where-Object { "$_\" -notin $used } | Select-Object -First 1
    if (-not $letter) { throw 'Drives S: to W: are all in use. Free one for the demo tool folder.' }
    $null = Invoke-Tool subst $letter, $Folder
    $letter
}

#endregion
#region Capture

function Start-InspectTarget([SysHubDemo.RunGuard]$Guard) {
    $start = [Diagnostics.ProcessStartInfo]::new("$env:SystemRoot\System32\WindowsPowerShell\v1.0\powershell.exe", '-NoLogo -NoProfile -Command Wait-Event')
    [pscustomobject]@{ Id = $Guard.Start($start).Id; CommandLine = "`"$($start.FileName)`" $($start.Arguments)" }
}

function Start-Shot([string]$Id, [string]$Runner, [string]$ToolsPath, $InspectTarget, [SysHubDemo.RunGuard]$Guard) {
    $instance = New-Item -ItemType Directory (Join-Path $env:LOCALAPPDATA "SysHub-inst-$instancePrefix$Id")
    @{
        theme                = 'Dark'
        autoAcceptEula       = $true
        customToolsDirectory = $ToolsPath
        recentToolIds        = @('pslist', 'sigcheck', 'tcpvcon')
    } | ConvertTo-Json | Set-Content (Join-Path $instance 'settings.json')

    $start = [Diagnostics.ProcessStartInfo]::new($Runner)
    # --no-tray keeps SysHub out of the notification area. A Runner that does not know the option ignores it.
    foreach ($argument in '--no-tray', '--instance', "$instancePrefix$Id", '--headless-demo', $Id, (Join-Path $runDir 'capture')) {
        $start.ArgumentList.Add($argument)
    }
    $start.Environment['SYSHUB_HEADLESS_NO_ACTIVATE'] = '1'
    $start.Environment['SYSHUB_DEMO_STARTED'] = [string]([DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds() / 1000)
    $start.Environment['SYSHUB_DEMO_INSPECT_PID'] = [string]$InspectTarget.Id
    $start.Environment['SYSHUB_DEMO_INSPECT_COMMAND'] = $InspectTarget.CommandLine
    [pscustomobject]@{ Id = $Id; Process = $Guard.Start($start); Clock = [Diagnostics.Stopwatch]::StartNew() }
}

function Complete-Shot($Running, [string]$ToolsPath, [int]$ToolCount) {
    while (-not $Running.Process.WaitForExit(250)) {
        if ($Running.Clock.Elapsed -gt $shotTimeout) { throw "Shot '$($Running.Id)' did not finish in $($shotTimeout.TotalSeconds) s." }
    }
    $resultPath = Join-Path $runDir "capture\$($Running.Id).result.json"
    if (-not (Test-Path $resultPath)) { throw "Shot '$($Running.Id)' ended without a result." }
    $result = Get-Content $resultPath -Raw | ConvertFrom-Json
    if ($result.error) { throw "Shot '$($Running.Id)' failed: $($result.error)" }
    # SysHub uses the installed suite when it cannot read its settings file, and that suite reports on this computer.
    if ($result.toolsDirectory -ne "$ToolsPath\Tools") { throw "Shot '$($Running.Id)' used the tools in '$($result.toolsDirectory)', not the stand-ins in '$ToolsPath\Tools'." }
    if ($result.toolCount -ne $ToolCount) { throw "Shot '$($Running.Id)' showed $($result.toolCount) tools, not $ToolCount." }
    $rate = if ($result.recording) { ", $($result.recording.PicturesPerSecond) pictures a second, longest gap $($result.recording.LongestGapMs) ms" }
    Write-Host ('  {0} captured in {1:N0} s{2}' -f $Running.Id, $Running.Clock.Elapsed.TotalSeconds, $rate)
}

#endregion
#region Encoding

function Export-Still([string]$Source, [string]$Destination) {
    $candidates = foreach ($predictor in 'none', 'mixed') {
        $candidate = "$Source.$predictor.png"
        $null = Invoke-Tool ffmpeg '-v', 'error', '-y', '-i', $Source, '-compression_level', '9', '-pred', $predictor, $candidate
        Get-Item $candidate
    }
    $best = $candidates | Sort-Object Length | Select-Object -First 1
    $hashes = $Source, $best.FullName | ForEach-Object { Invoke-Tool ffmpeg '-v', 'error', '-i', $_, '-pix_fmt', 'rgba', '-f', 'md5', '-' }
    if ($hashes[0] -ne $hashes[1]) { throw "Optimizing $Source changed its pixels." }
    Copy-Item $best.FullName $Destination
}

function Export-Clip([string]$Master, [string]$Destination) {
    $extension = [IO.Path]::GetExtension($Destination)
    $rate = "fps=$($table.formats.$extension.framesPerSecond)"
    $codec = switch ($extension) {
        '.mp4' {
            '-vf', "$rate,scale=out_color_matrix=bt709:out_range=tv,format=yuv420p", '-c:v', 'libx264', '-preset', 'slow', '-crf', '18'
            '-colorspace', 'bt709', '-color_primaries', 'bt709', '-color_trc', 'bt709', '-movflags', '+faststart'
        }
        '.gif' { '-vf', "$rate,split[a][b];[a]palettegen=stats_mode=full[p];[b][p]paletteuse=dither=none:diff_mode=rectangle" }
    }
    $null = Invoke-Tool ffmpeg (@('-v', 'error', '-y', '-i', $Master) + $codec + $Destination)
}

#endregion
#region Verification

function Get-ExpectedMedia($Shots) {
    foreach ($entry in $Shots) {
        foreach ($still in $entry.stills.PSObject.Properties) {
            [pscustomobject]@{ File = $still.Value; Theme = $still.Name; Seconds = 0; Source = $still.Value }
        }
        foreach ($file in $entry.clip.files) {
            [pscustomobject]@{ File = $file; Theme = $entry.clip.theme; Seconds = $entry.clip.seconds; Source = "$($entry.id).mkv" }
        }
    }
}

# Folds the characters that OCR confuses, so '0' matches 'O' and '1' matches 'l'. Accents go, because OCR can lose them.
function ConvertTo-Folded([string]$Text) {
    $Text.Normalize('FormD').ToLowerInvariant() -replace '\p{M}' -replace 'rn', 'm' -replace 'o', '0' -replace '[il|!]', '1' -replace 's', '5' -replace 'b', '8' -replace 'z', '2'
}

function Get-ForbiddenText {
    $names = [ordered]@{
        'the user name'      = $env:USERNAME
        'the profile folder' = [IO.Path]::GetFileName($env:USERPROFILE)
        'the computer name'  = $env:COMPUTERNAME
        'the domain'         = $env:USERDOMAIN
        'the DNS domain'     = $env:USERDNSDOMAIN
    }
    foreach ($name in $names.GetEnumerator() | Where-Object Value) {
        $pattern = ((ConvertTo-Folded $name.Value) -split '[^\p{L}\p{N}]+' | Where-Object { $_ }) -join '[^\p{L}\p{N}]{0,3}'
        # A short name is common inside longer words, so it counts only as a whole word.
        if ($name.Value.Length -lt 5) { $pattern = "(?<![\p{L}\p{N}])$pattern(?![\p{L}\p{N}])" }
        # Folding turns 'liz' into 112, so such a name does not count in a plain number. The number in 'PC-01' must count.
        $ignore = if ((ConvertTo-Folded $name.Value) -notmatch '\p{L}' -and $name.Value -notmatch '(?<![\p{L}\p{N}])\d+(?![\p{L}\p{N}])') { '\b\d+\b' }
        [pscustomobject]@{ Kind = $name.Key; Pattern = $pattern; Ignore = $ignore }
    }

    [pscustomobject]@{ Kind = 'a user profile path'; Pattern = 'u5er5\s?[\\/]\s?(?!pu811c)\w' }

    $addresses = [Net.NetworkInformation.NetworkInterface]::GetAllNetworkInterfaces() |
        ForEach-Object { $_.GetIPProperties().UnicastAddresses.Address } |
        Where-Object { $_ -and -not [Net.IPAddress]::IsLoopback($_) }
    foreach ($address in $addresses) {
        $parts = (ConvertTo-Folded ($address.ToString() -replace '%.*')) -split '[.:]+'
        # Tcpvcon writes out the zero groups that '::' stands for.
        $separator = '\s?[.,:]+\s?(?:0\s?[.,:]+\s?)*'
        [pscustomobject]@{ Kind = 'a local IP address'; Pattern = "(?<![0-9])$($parts -join $separator)(?![0-9])" }
    }
}

function Read-ImageText([string[]]$Path, [string]$WorkDir) {
    $workers = 4
    $chunk = [Math]::Max(1, [Math]::Ceiling($Path.Count / $workers))
    0..($workers - 1) | Where-Object { $_ * $chunk -lt $Path.Count } | ForEach-Object -ThrottleLimit $workers -Parallel {
        $list = Join-Path $using:WorkDir "list-$_.txt"
        $result = Join-Path $using:WorkDir "text-$_.json"
        [IO.File]::WriteAllLines($list, [string[]]($using:Path | Select-Object -Skip ($_ * $using:chunk) -First $using:chunk))
        $output = powershell.exe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $using:demoDir 'Read-ImageText.ps1') -ListPath $list -OutPath $result 2>&1 | Out-String
        if ($LASTEXITCODE -ne 0) { throw "The OCR scan failed.`n$output" }
        Get-Content $result -Raw | ConvertFrom-Json
    }
}

function Remove-DeadScanFolders {
    Get-ChildItem ([IO.Path]::GetTempPath()) -Directory -Filter 'syshub-demo-scan-*' -ErrorAction Ignore | ForEach-Object {
        if ($_.Name -match '^syshub-demo-scan-(\d+)$' -and -not (Get-Process -Id ([int]$Matches[1]) -ErrorAction Ignore)) {
            Remove-Item $_.FullName -Recurse -Force -ErrorAction Ignore
        }
    }
}

function Find-PrivateMatches([string[]]$Lines, $Forbidden) {
    foreach ($line in $Lines) {
        foreach ($rule in $Forbidden) {
            $cleaned = if ([string]::IsNullOrEmpty($rule.Ignore)) { $line } else { $line -replace $rule.Ignore }
            if ((ConvertTo-Folded $cleaned) -match $rule.Pattern) {
                $rule.Kind
            }
        }
    }
}

# Writes one row for each expected file. A row with an empty Problem passed every check.
function Test-Media([string]$Folder, $Expected) {
    Remove-DeadScanFolders
    $scanDir = New-Item -ItemType Directory -Force (Join-Path ([IO.Path]::GetTempPath()) "syshub-demo-scan-$PID")
    try {
        $rows = foreach ($item in $Expected) {
            $path = Join-Path $Folder $item.File
            $format = $table.formats.([IO.Path]::GetExtension($path))
            $row = [pscustomobject]@{ File = $item.File; Pixels = ''; Bytes = 0; Frames = ''; Seconds = ''; Problem = @(); Images = @(); Sidecar = "$path.txt" }
            if (-not (Test-Path $path)) { $row.Problem += 'exists: the file is missing'; $row; continue }

            $row.Bytes = (Get-Item $path).Length
            if ($row.Bytes -gt $format.maxBytes) { $row.Problem += "size: $($row.Bytes) bytes is over the budget of $($format.maxBytes)" }

            if ($item.Seconds) {
                $probe = Invoke-Tool ffprobe '-v', 'error', '-count_frames', '-select_streams', 'v:0', '-show_entries', 'stream=width,height,nb_read_frames:format=duration', '-of', 'json', $path | ConvertFrom-Json
                $row.Pixels = "$($probe.streams[0].width)x$($probe.streams[0].height)"
                $row.Frames = [int]$probe.streams[0].nb_read_frames
                $row.Seconds = [Math]::Round([double]$probe.format.duration, 2)
                $frames = [int]($item.Seconds * $format.framesPerSecond)
                if ($row.Frames -ne $frames) { $row.Problem += "frames: $($row.Frames), not $frames" }
                if ([Math]::Abs($row.Seconds - $item.Seconds) -gt 0.1) { $row.Problem += "duration: $($row.Seconds) s, not $($item.Seconds) s" }
                $samples = Join-Path $scanDir ($item.File -replace '[\\/.]', '-')
                $null = Invoke-Tool ffmpeg '-v', 'error', '-i', $path, '-vf', 'fps=1', "$samples-%02d.png"
                $row.Images = @(Get-ChildItem "$samples-*.png" | ForEach-Object FullName)
                $distinct = ($row.Images | Get-FileHash -Algorithm SHA256 | Group-Object Hash | Measure-Object).Count
                if ($distinct -lt 4) { $row.Problem += "motion: the clip shows $distinct different pictures" }
            }
            else {
                try { [SysHubDemo.ImageFacts]::AssertCompletePng($path) }
                catch { $row.Problem += "png: $($_.Exception.Message)" }
                $row.Images = @($path)
            }

            foreach ($image in $row.Images) {
                $facts = [SysHubDemo.ImageFacts]::Read($image)
                $row.Pixels = "$($facts.Width)x$($facts.Height)"
                if ($facts.FlatShare -gt 0.93) { $row.Problem += 'blank: the page area is one flat color' }
                if (($facts.Brightness -gt 0.5) -ne ($item.Theme -eq 'light')) { $row.Problem += "theme: the picture is not $($item.Theme)" }
            }
            if ($row.Pixels -ne "$($table.window.width)x$($table.window.height)") {
                $row.Problem += "pixels: $($row.Pixels), not $($table.window.width)x$($table.window.height)"
            }
            $row
        }

        $forbidden = @(Get-ForbiddenText)
        foreach ($row in $rows | Where-Object { Test-Path $_.Sidecar }) {
            $sidecarLines = [IO.File]::ReadAllLines($row.Sidecar)
            foreach ($kind in Find-PrivateMatches $sidecarLines $forbidden) {
                $row.Problem += "privacy: window text shows $kind"
            }
        }
        $images = @($rows.Images)
        if ($images) {
            foreach ($read in Read-ImageText $images $scanDir) {
                $owner = $rows | Where-Object { $read.Path -in $_.Images }
                if (-not $read.Lines) { $owner.Problem += 'privacy: OCR found no text, so nothing was checked' }
                foreach ($kind in Find-PrivateMatches $read.Lines $forbidden) {
                    $owner.Problem += "privacy: the picture shows $kind"
                }
            }
        }
        foreach ($row in $rows) { $row.Problem = ($row.Problem | Select-Object -Unique) -join '; ' }
        $rows
    }
    finally {
        Remove-Item $scanDir -Recurse -Force -ErrorAction Ignore
    }
}

function Assert-Media([string]$Folder, $Expected) {
    $rows = Test-Media $Folder $Expected
    $rows | Format-Table File, Pixels, Bytes, Frames, Seconds, @{ Name = 'Result'; Expression = { $_.Problem ? 'FAIL' : 'ok' } } | Out-String -Width 160 | Write-Host
    $failed = @($rows | Where-Object Problem)
    if ($failed) { throw "$($failed.Count) of $(@($rows).Count) files failed.`n$(($failed | ForEach-Object { "  $($_.File): $($_.Problem)" }) -join "`n")" }

    $total = ($rows | Measure-Object Bytes -Sum).Sum
    if ($total -gt $table.maxTotalBytes) { throw "The media take $total bytes, over the budget of $($table.maxTotalBytes)." }
}

#endregion

# Safe at any point: everything it removes carries a name that only this script uses.
function Remove-RunLeftovers {
    # An earlier version kept the drive folder in $runDir.
    foreach ($mapping in subst | Where-Object { $_ -like "*=> $driveDir" -or $_ -like "*=> $runDir\*" }) {
        $null = Invoke-Tool subst $mapping.Substring(0, 2), '/D'
    }
    foreach ($folder in $runDir, $driveDir) { if (Test-Path $folder) { Remove-Item $folder -Recurse -Force } }
    Remove-DeadScanFolders
    # These come last, because a file that is still in use here must not keep the drive letter mapped.
    Get-ChildItem $env:LOCALAPPDATA -Directory -Filter "SysHub-inst-$instancePrefix*" | Remove-Item -Recurse -Force
}

if ($VerifyOnly) {
    Assert-SafeShots $shots $table.standIns
    Assert-Media $MediaRoot (Get-ExpectedMedia $shots)
    Write-Host "Every file in $MediaRoot passed." -ForegroundColor Green
    return
}

$lock = [Threading.Mutex]::new($false, 'Global\SysHub.CaptureDemos')
try { $owned = $lock.WaitOne(0) }
catch [Threading.AbandonedMutexException] { $owned = $true }
catch [UnauthorizedAccessException] { $owned = $false }
if (-not $owned) { throw 'Another capture is running.' }

$guard = $watch = $rejected = $null
try {
    $msbuild = Find-MSBuild
    Assert-CanCapture $msbuild
    Remove-RunLeftovers
    if (Test-Path $rejectedDir) { Remove-Item $rejectedDir -Recurse -Force }

    Write-Step 'Building SysHub with the recorder and the demo stand-in'
    $app = Build-CaptureApp $msbuild

    Write-Step 'Preparing the demo tool set'
    $capture = New-Item -ItemType Directory (Join-Path $runDir 'capture')
    $staged = New-Item -ItemType Directory (Join-Path $runDir 'media')
    $drive = New-Item -ItemType Directory $driveDir
    Copy-Item (Join-Path $demoDir 'shots.json') $capture
    $toolCount = New-DemoToolSet $app.StandIn $drive
    $toolsPath = "$(Mount-DemoDrive $drive)\Sysinternals"

    Write-Step 'Capturing on a private desktop'
    $watch = [SysHubDemo.ForegroundWatch]::new($app.Folder)
    $guard = [SysHubDemo.RunGuard]::new()
    $target = Start-InspectTarget $guard
    # Stills can share the computer. A clip records in real time, so it runs alone.
    $running = foreach ($entry in $shots | Where-Object { -not $_.clip }) { Start-Shot $entry.id $app.Runner $toolsPath $target $guard }
    foreach ($entry in $running) { Complete-Shot $entry $toolsPath $toolCount }
    foreach ($entry in $shots | Where-Object clip) { Complete-Shot (Start-Shot $entry.id $app.Runner $toolsPath $target $guard) $toolsPath $toolCount }
    $guard.Dispose()
    $watch.Dispose()
    Write-Host "  SysHub took your foreground $($watch.Taken) times. The foreground changed $($watch.Changes) times in all."
    if ($watch.Taken) { throw 'SysHub took the foreground from the desktop you are using.' }
    if (-not [SysHubDemo.Desktop]::IsDisplayOn()) { throw 'The display went off during the capture.' }

    Write-Step 'Encoding'
    $expected = @(Get-ExpectedMedia $shots)
    foreach ($item in $expected) {
        $source = Join-Path $capture $item.Source
        $destination = Join-Path $staged $item.File
        $null = New-Item -ItemType Directory -Force (Split-Path $destination)
        if ($item.Seconds) { Export-Clip $source $destination } else { Export-Still $source $destination }
        if (Test-Path "$source.txt") { Copy-Item "$source.txt" "$destination.txt" -Force }
    }

    Write-Step 'Checking'
    $rejected = $staged
    Assert-Media $staged $expected
    $rejected = $null

    foreach ($item in $expected) {
        $destination = Join-Path $MediaRoot $item.File
        $null = New-Item -ItemType Directory -Force (Split-Path $destination)
        Copy-Item (Join-Path $staged $item.File) $destination -Force
    }
    Write-Host "Replaced $($expected.Count) files in $MediaRoot." -ForegroundColor Green
}
finally {
    if ($guard) { $guard.Dispose() }
    if ($watch) { $watch.Dispose() }
    if ($rejected) {
        Copy-Item $rejected $rejectedDir -Recurse
        Write-Host "The rejected files are in $rejectedDir."
    }
    # The next run removes what stays here, so a failed cleanup must not hide the error that ended this run.
    try { Remove-RunLeftovers } catch { Write-Warning "Some files of this run stay until the next run. $_" }
    $lock.ReleaseMutex()
    $lock.Dispose()
}
