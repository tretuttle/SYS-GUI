#Requires -Version 7.0

<#
.SYNOPSIS
    Installs, upgrades, repairs, runs, and removes SysHub with the MSI and then with SysHub Setup.
.DESCRIPTION
    Run this only on a disposable machine, such as a GitHub Actions runner, in an elevated shell.
    Tests clean install, starting the installed SysHub.exe with --no-ui --no-tray, upgrading from -PreviousDistDir
    (preserving the desktop shortcut without passing it again, removing it when Setup is told to, and leaving no old
    MSI in Package Cache), repair, and full removal with nothing left behind.
.PARAMETER DistDir
    The folder with the target SysHub-x64.msi and SysHubSetup-x64.exe.
.PARAMETER PreviousDistDir
    Optional folder with older SysHub-x64.msi and SysHubSetup-x64.exe to test upgrading into DistDir.
.PARAMETER Force
    Runs outside GitHub Actions.
.PARAMETER Traces
    Files, folders, registry keys, and registry values that must exist after install/upgrade/repair and be gone after uninstall.
.PARAMETER AbsentTraces
    The same kinds of path that must never exist after any step (for example per-user HKCU keys).
.PARAMETER DisableRunnerCheck
    Skips starting the installed SysHub.exe over IPC. Used only by harness tests with stand-in installers.
#>
[CmdletBinding(SupportsShouldProcess)]
param(
    [string]$DistDir = (Join-Path (Split-Path -Parent (Split-Path -Parent $PSScriptRoot)) 'dist'),
    [string]$PreviousDistDir,
    [switch]$Force,
    [string[]]$Traces,
    [string[]]$AbsentTraces = @(),
    [switch]$DisableRunnerCheck
)

$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true' -and -not $Force) {
    throw 'This script installs and removes SysHub for all users. Run it on a disposable machine, with -Force.'
}

$desktopShortcut = @(
    'HKLM:\Software\SysHub\DesktopShortcut'
    (Join-Path $env:PUBLIC 'Desktop\SysHub.lnk')
)
if (-not $Traces) {
    $Traces = @(
        (Join-Path $env:ProgramFiles 'SysHub\SysHub.exe')
        (Join-Path $env:ProgramFiles 'SysHub\DISCLAIMER.md')
        'HKLM:\Software\SysHub'
        'HKCU:\Software\SysHub'
        (Join-Path $env:ProgramData 'Microsoft\Windows\Start Menu\Programs\SysHub\SysHub.lnk')
    ) + $desktopShortcut
}

$msi = (Resolve-Path (Join-Path $DistDir 'SysHub-x64.msi')).Path
$setup = (Resolve-Path (Join-Path $DistDir 'SysHubSetup-x64.exe')).Path
$prevMsi = if ($PreviousDistDir) { (Resolve-Path (Join-Path $PreviousDistDir 'SysHub-x64.msi')).Path } else { $null }
$prevSetup = if ($PreviousDistDir) { (Resolve-Path (Join-Path $PreviousDistDir 'SysHubSetup-x64.exe')).Path } else { $null }

$logDir = Join-Path ([IO.Path]::GetTempPath()) 'syshub-installer-logs'
$null = [IO.Directory]::CreateDirectory($logDir)

# Test-Path finds a registry key, but not a value in one.
function Test-Trace([string]$Path) {
    if (Test-Path $Path) { return $true }
    if ($Path -notmatch '^HK\w+:') { return $false }
    $key = Get-Item (Split-Path $Path) -ErrorAction Ignore
    [bool]$key -and $key.GetValueNames() -contains (Split-Path $Path -Leaf)
}

$existing = @($Traces + $AbsentTraces | Where-Object { Test-Trace $_ })
if ($existing) {
    throw "SysHub is installed already ($($existing -join ', ')). This check needs a clean machine."
}

function Get-MsiProductVersion([string]$MsiPath) {
    $installer = New-Object -ComObject WindowsInstaller.Installer
    $db = $installer.OpenDatabase($MsiPath, 0)
    $view = $db.OpenView("SELECT ``Value`` FROM ``Property`` WHERE ``Property``='ProductVersion'")
    $null = $view.Execute()
    $version = $view.Fetch().StringData(1).Trim()
    $null = $view.Close()
    if (-not $version) { throw "$MsiPath has no ProductVersion, so the upgrade cannot be checked." }
    $version
}

function Get-InstalledSysHubVersions {
    $roots = @(
        'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*'
        'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\*'
    )
    @(Get-ItemProperty $roots -ErrorAction Ignore |
        Where-Object { $_.PSObject.Properties['DisplayName'] -and $_.DisplayName -eq 'SysHub' } |
        ForEach-Object { $_.DisplayVersion })
}

function Get-PackageCacheEntries {
    $machineCache = Join-Path $env:ProgramData 'Package Cache'
    $userCache = Join-Path $env:LOCALAPPDATA 'Package Cache'
    [pscustomobject]@{
        MachineMsis = @(if (Test-Path $machineCache) { Get-ChildItem $machineCache -Recurse -File -Filter 'SysHub-x64.msi' -ErrorAction Ignore })
        MachineBundles = @(if (Test-Path $machineCache) { Get-ChildItem $machineCache -Recurse -File -Filter 'SysHubSetup*.exe' -ErrorAction Ignore })
        UserEntries = @(if (Test-Path $userCache) { Get-ChildItem $userCache -Recurse -File -Filter 'SysHub*' -ErrorAction Ignore })
    }
}

# The runner may send events before the reply.
function Read-Reply([IO.StreamReader]$Reader, [int]$Id) {
    while ($line = $Reader.ReadLine()) {
        $message = $line | ConvertFrom-Json
        if ($message.re -eq $Id) { return $message }
    }
}

function Test-InstalledRunner([string]$StepName) {
    if ($DisableRunnerCheck) { return }
    $exe = Join-Path $env:ProgramFiles 'SysHub\SysHub.exe'
    if (-not (Test-Path $exe)) { throw "$StepName`: installed runner missing at $exe." }

    $instance = "ci-inst-$PID-$(Get-Random)"
    $sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
    $sessionId = [Diagnostics.Process]::GetCurrentProcess().SessionId
    $isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
        [Security.Principal.WindowsBuiltInRole]::Administrator)
    $integrity = if ($isAdmin) { 'high' } else { 'medium' }
    $pipeName = "SysHub.v1.$sid.s$sessionId.$integrity.$instance"

    $psi = [Diagnostics.ProcessStartInfo]::new($exe)
    foreach ($arg in '--no-ui', '--no-tray', '--instance', $instance) { $psi.ArgumentList.Add($arg) }
    $psi.UseShellExecute = $false
    $proc = [Diagnostics.Process]::Start($psi)
    try {
        $pipe = [System.IO.Pipes.NamedPipeClientStream]::new('.', $pipeName, [System.IO.Pipes.PipeDirection]::InOut)
        try {
            $deadline = [Diagnostics.Stopwatch]::StartNew()
            $connected = $false
            while (-not $connected) {
                if ($proc.HasExited) {
                    throw "$StepName`: installed SysHub.exe exited early with code $($proc.ExitCode)."
                }
                if ($deadline.Elapsed.TotalSeconds -gt 15) {
                    throw "$StepName`: timed out waiting for runner pipe '$pipeName'."
                }
                try {
                    $pipe.Connect(250)
                    $connected = $true
                }
                catch [TimeoutException] { }
            }

            $utf8NoBom = [System.Text.UTF8Encoding]::new($false)
            $writer = [System.IO.StreamWriter]::new($pipe, $utf8NoBom, 4096, $true)
            $reader = [System.IO.StreamReader]::new($pipe, $utf8NoBom, $false, 4096, $true)
            $writer.AutoFlush = $true

            $hello = @{ id = 1; type = 'hello'; data = @{ protocolVersion = 1; role = 'client'; version = '1.0.0' } } | ConvertTo-Json -Compress
            $writer.WriteLine($hello)
            $helloReply = Read-Reply $reader 1
            if (-not $helloReply) { throw "$StepName`: runner closed pipe before replying to hello." }
            if (-not $helloReply.ok) {
                throw "$StepName`: hello failed: $($helloReply.error.code) $($helloReply.error.message)"
            }
            if ($helloReply.data.runnerPid -ne $proc.Id) {
                throw "$StepName`: hello runnerPid ($($helloReply.data.runnerPid)) did not match process $($proc.Id)."
            }
            # The tools are the installed ones, and a clean machine has none.
            if ($helloReply.data.catalog.categories.Count -lt 1) {
                throw "$StepName`: hello returned an empty catalog."
            }

            $quit = @{ id = 2; type = 'app.quit'; data = @{} } | ConvertTo-Json -Compress
            $writer.WriteLine($quit)
            $quitReply = Read-Reply $reader 2
            if (-not $quitReply) { throw "$StepName`: runner closed pipe before replying to app.quit." }
            if (-not $quitReply.ok) {
                throw "$StepName`: app.quit failed: $($quitReply.error.code) $($quitReply.error.message)"
            }
        }
        finally {
            $pipe.Dispose()
        }

        if (-not $proc.WaitForExit(15000)) {
            throw "$StepName`: installed SysHub.exe did not exit within 15s after app.quit."
        }
        if ($proc.ExitCode -ne 0) {
            throw "$StepName`: installed SysHub.exe exited with code $($proc.ExitCode)."
        }
    }
    catch {
        if (-not $proc.HasExited) {
            try { $proc.Kill($true) } catch { }
        }
        $instLog = Join-Path $env:LOCALAPPDATA "SysHub-inst-$instance\runner-error.log"
        if (Test-Path $instLog) {
            Write-Host "::group::$StepName runner-error.log"
            Get-Content $instLog | Write-Host
            Write-Host '::endgroup::'
        }
        throw
    }
    finally {
        $proc.Dispose()
        foreach ($appDataRoot in @($env:LOCALAPPDATA, [Environment]::GetFolderPath('LocalApplicationData')) | Select-Object -Unique) {
            if ($appDataRoot) {
                $instDir = Join-Path $appDataRoot "SysHub-inst-$instance"
                if (Test-Path $instDir) { Remove-Item $instDir -Recurse -Force -ErrorAction Ignore }
            }
        }
    }
}

$targetVersion = if (-not $DisableRunnerCheck) { Get-MsiProductVersion $msi } else { $null }
$damageFile = if (-not $DisableRunnerCheck) { Join-Path $env:ProgramFiles 'SysHub\DISCLAIMER.md' } else { $null }

$steps = [System.Collections.Generic.List[hashtable]]::new()
if ($prevMsi) {
    $steps.Add(@{ Name = 'MSI install previous'; File = 'msiexec.exe'; Arguments = "/i `"$prevMsi`" CREATE_DESKTOP_SHORTCUT=1 /qn /norestart /l*v `"{log}`""; Present = $true; CheckRunner = $true })
    $steps.Add(@{ Name = 'MSI upgrade'; File = 'msiexec.exe'; Arguments = "/i `"$msi`" /qn /norestart /l*v `"{log}`""; Present = $true; ExpectedVersion = $targetVersion; CheckRunner = $true })
} else {
    $steps.Add(@{ Name = 'MSI install'; File = 'msiexec.exe'; Arguments = "/i `"$msi`" CREATE_DESKTOP_SHORTCUT=1 /qn /norestart /l*v `"{log}`""; Present = $true; ExpectedVersion = $targetVersion; CheckRunner = $true })
}
$steps.Add(@{ Name = 'MSI repair'; File = 'msiexec.exe'; Arguments = "/f `"$msi`" /qn /norestart /l*v `"{log}`""; Present = $true; DamageFile = $damageFile; CheckRunner = $true })
$steps.Add(@{ Name = 'MSI uninstall'; File = 'msiexec.exe'; Arguments = "/x `"$msi`" /qn /norestart /l*v `"{log}`""; Present = $false; CheckEmptyDirs = $true })

if ($prevSetup) {
    $steps.Add(@{ Name = 'Setup install previous'; File = $prevSetup; Arguments = '/install /quiet /norestart CreateDesktopShortcutCheckbox=1 /log "{log}"'; Present = $true; CheckRunner = $true; CheckCache = 'install' })
    $steps.Add(@{ Name = 'Setup upgrade'; File = $setup; Arguments = '/install /quiet /norestart /log "{log}"'; Present = $true; ExpectedVersion = $targetVersion; CheckRunner = $true; CheckCache = 'upgrade' })
} else {
    $steps.Add(@{ Name = 'Setup install'; File = $setup; Arguments = '/install /quiet /norestart CreateDesktopShortcutCheckbox=1 /log "{log}"'; Present = $true; ExpectedVersion = $targetVersion; CheckRunner = $true; CheckCache = 'install' })
}
$steps.Add(@{ Name = 'Setup repair'; File = $setup; Arguments = '/repair /quiet /norestart /log "{log}"'; Present = $true; DamageFile = $damageFile; CheckRunner = $true; CheckCache = 'upgrade' })
$steps.Add(@{ Name = 'Setup uninstall'; File = $setup; Arguments = '/uninstall /quiet /norestart /log "{log}"'; Present = $false; CheckEmptyDirs = $true; CheckCache = 'uninstall' })

if ($prevSetup) {
    $steps.Add(@{ Name = 'Setup install previous again'; File = $prevSetup; Arguments = '/install /quiet /norestart CreateDesktopShortcutCheckbox=1 /log "{log}"'; Present = $true })
    $steps.Add(@{ Name = 'Setup upgrade without shortcut'; File = $setup; Arguments = '/install /quiet /norestart CreateDesktopShortcutCheckbox=0 /log "{log}"'; Present = $true; Without = $desktopShortcut; ExpectedVersion = $targetVersion })
    $steps.Add(@{ Name = 'Setup uninstall again'; File = $setup; Arguments = '/uninstall /quiet /norestart /log "{log}"'; Present = $false; CheckEmptyDirs = $true; CheckCache = 'uninstall' })
}

foreach ($step in $steps) {
    $log = Join-Path $logDir "$($step.Name -replace ' ', '-').log"
    $arguments = $step.Arguments.Replace('{log}', $log)
    if (-not $PSCmdlet.ShouldProcess($arguments, $step.File)) { continue }

    if ($step.DamageFile -and -not $DisableRunnerCheck -and (Test-Path $step.DamageFile)) {
        Remove-Item $step.DamageFile -Force
    }

    $process = Start-Process -FilePath $step.File -ArgumentList $arguments -Wait -PassThru

    $problems = [System.Collections.Generic.List[string]]::new()
    if ($process.ExitCode -ne 0) {
        $problems.Add("exited with code $($process.ExitCode)")
    }

    $expected = $step.Present ? @($Traces | Where-Object { $_ -notin $step.Without }) : @()
    $missing = @($expected | Where-Object { -not (Test-Trace $_) })
    if ($missing) { $problems.Add("did not create $($missing -join ', ')") }
    $left = @($Traces | Where-Object { $_ -notin $expected -and (Test-Trace $_) })
    if ($left) { $problems.Add("left behind $($left -join ', ')") }

    $unexpected = @($AbsentTraces | Where-Object { Test-Trace $_ })
    if ($unexpected) {
        $problems.Add("created forbidden per-user state: $($unexpected -join ', ')")
    }

    if ($step.CheckEmptyDirs -and -not $DisableRunnerCheck) {
        foreach ($dir in @(
            (Join-Path $env:ProgramFiles 'SysHub')
            (Join-Path $env:ProgramData 'Microsoft\Windows\Start Menu\Programs\SysHub')
        )) {
            if (Test-Path $dir) { $problems.Add("left directory behind: $dir") }
        }
    }

    if ($step.ExpectedVersion -and -not $DisableRunnerCheck) {
        $versions = Get-InstalledSysHubVersions
        if ($step.ExpectedVersion -notin $versions) {
            $problems.Add("expected installed version $($step.ExpectedVersion), found [$($versions -join ', ')]")
        }
    }

    if ($step.CheckCache -and -not $DisableRunnerCheck) {
        $cache = Get-PackageCacheEntries
        if ($cache.UserEntries.Count -gt 0) {
            $problems.Add("left per-user Package Cache files: $($cache.UserEntries.FullName -join ', ')")
        }
        switch ($step.CheckCache) {
            'install' {
                if ($cache.MachineMsis.Count -ne 1 -or $cache.MachineBundles.Count -ne 1) {
                    $problems.Add("expected 1 machine MSI and 1 bundle in Package Cache, found $($cache.MachineMsis.Count) MSI(s) and $($cache.MachineBundles.Count) bundle(s)")
                }
            }
            'upgrade' {
                if ($cache.MachineMsis.Count -ne 1) {
                    $problems.Add("expected 1 machine MSI in Package Cache after upgrade/repair (old MSI should be gone), found $($cache.MachineMsis.Count): $($cache.MachineMsis.FullName -join ', ')")
                }
                if ($cache.MachineBundles.Count -ne 1) {
                    $problems.Add("expected 1 machine bundle in Package Cache after upgrade/repair, found $($cache.MachineBundles.Count): $($cache.MachineBundles.FullName -join ', ')")
                }
            }
            'uninstall' {
                if ($cache.MachineMsis.Count -gt 0 -or $cache.MachineBundles.Count -gt 0) {
                    $problems.Add("left Package Cache files after uninstall: $(($cache.MachineMsis + $cache.MachineBundles).FullName -join ', ')")
                }
            }
        }
    }

    if ($problems.Count -gt 0) {
        foreach ($file in Get-ChildItem ($log -replace '\.log$', '*.log') -ErrorAction Ignore) {
            Write-Host "::group::$($file.Name)"
            Get-Content $file | Write-Host
            Write-Host '::endgroup::'
        }
        throw "$($step.Name) failed ($($problems -join '; ')). Logs are printed above."
    }

    if ($step.CheckRunner) {
        Test-InstalledRunner $step.Name
    }

    Write-Host "$($step.Name): ok"
}
