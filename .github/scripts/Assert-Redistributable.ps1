<#
.SYNOPSIS
    Fails while SysHub builds against a Windows App SDK that it may not redistribute.
.DESCRIPTION
    The installers and the ZIP contain Windows App SDK files. The license.txt in a prerelease package allows use only
    to develop and test applications (section 1(a)) and forbids sharing, publishing, or distributing it (section 5(e)).
    The check passes when NuGet resolves every Windows App SDK package, direct or transitive, to a stable version.
    It reads the assets file that the build wrote, because an Update item or a Directory.Build file can change a
    version that the project file shows as stable, and a new restore could resolve other versions than the build used.
#>
[CmdletBinding()]
param(
    [string]$ProjectPath = (Join-Path $PSScriptRoot '../../SysinternalsHub.csproj')
)

$ErrorActionPreference = 'Stop'

# The build wrote this file. A new restore here would replace it, with other properties than the build used.
$assetsPath = Join-Path (Split-Path -Parent $ProjectPath) 'obj/project.assets.json'
if (-not (Test-Path $assetsPath)) { throw "$assetsPath does not exist. Build or restore the project first." }
$packages = @((Get-Content -Raw $assetsPath | ConvertFrom-Json -AsHashtable).libraries.Keys -match '^Microsoft\.WindowsAppSDK(\.|/)')
if (-not $packages) {
    throw "$ProjectPath resolves no Windows App SDK package, so its license cannot be checked. Update this script."
}

$notStable = @($packages -notmatch '/\d+(\.\d+)+$' | Sort-Object)
if ($notStable) {
    throw @"
These files may not leave the build machine. SysHub bundles a Windows App SDK package that has no stable version:
  $($notStable -join "`n  ")
Its license.txt allows use only to develop and test applications (section 1(a)) and forbids sharing, publishing, or distributing it (section 5(e)).
Move SysinternalsHub.csproj to a stable Windows App SDK. See docs/RELEASING.md.
"@
}

Write-Host "Every Windows App SDK package has a stable version: $($packages -join ', ')"
