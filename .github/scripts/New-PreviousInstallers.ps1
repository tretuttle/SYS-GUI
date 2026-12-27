#Requires -Version 7.0

<#
.SYNOPSIS
    Builds an older version of the MSI and Setup installer from an already-staged publish folder for upgrade tests.
#>
[CmdletBinding()]
param(
    [string]$Version = '1.0.0.0',
    [Parameter(Mandatory)]
    [string]$OutDir,
    [string]$PublishDir = (Join-Path (Split-Path -Parent (Split-Path -Parent $PSScriptRoot)) 'publish\win-x64')
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if ($Version -notmatch '^(\d+)\.(\d+)\.(\d+)\.(\d+)$') {
    throw "Expected 4-part version like '1.0.0.0', got '$Version'."
}
$major, $minor, $build = [int]$Matches[1], [int]$Matches[2], [int]$Matches[3]
$prevVersion = if ($major -gt 0) { "$($major - 1).9.0.0" }
elseif ($minor -gt 0) { "0.$($minor - 1).0.0" }
elseif ($build -gt 0) { "0.0.$($build - 1).0" }
else { throw "Cannot compute an older 3-part MSI version below '$Version'." }

$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$publishFull = (Resolve-Path $PublishDir).Path.TrimEnd('\') + '\'
$msiProj = Join-Path $root 'Installer\SysHub.Msi\SysHub.Msi.wixproj'
$bundleProj = Join-Path $root 'Installer\SysHub.Bootstrapper\SysHub.Bootstrapper.wixproj'

Write-Host "Building previous-version installers ($prevVersion) for upgrade testing..." -ForegroundColor Cyan
dotnet build $msiProj -c Release `
    --no-incremental `
    -p:Platform=x64 `
    -p:AppVersion=$prevVersion `
    "-p:PublishDir=$publishFull" `
    --nologo -v minimal
if ($LASTEXITCODE -ne 0) { throw "Previous-version MSI build ($prevVersion) failed." }

$prevMsi = Get-ChildItem (Join-Path $root 'Installer\SysHub.Msi\bin') -Recurse -Filter 'SysHub-x64.msi' |
    Select-Object -First 1 -ExpandProperty FullName
if (-not $prevMsi) { throw "Previous-version SysHub-x64.msi not found after build." }

dotnet build $bundleProj -c Release `
    --no-incremental `
    -p:Platform=x64 `
    -p:AppVersion=$prevVersion `
    "-p:MsiPath=$prevMsi" `
    --nologo -v minimal
if ($LASTEXITCODE -ne 0) { throw "Previous-version Burn Bootstrapper build ($prevVersion) failed." }

$prevBundle = Get-ChildItem (Join-Path $root 'Installer\SysHub.Bootstrapper\bin') -Recurse -Filter 'SysHubSetup-x64.exe' |
    Select-Object -First 1 -ExpandProperty FullName
if (-not $prevBundle) { throw "Previous-version SysHubSetup-x64.exe not found after build." }

$null = New-Item -ItemType Directory -Path $OutDir -Force
Copy-Item $prevMsi (Join-Path $OutDir 'SysHub-x64.msi') -Force
Copy-Item $prevBundle (Join-Path $OutDir 'SysHubSetup-x64.exe') -Force
Write-Host "Previous-version installers ($prevVersion) ready in $OutDir." -ForegroundColor Green
