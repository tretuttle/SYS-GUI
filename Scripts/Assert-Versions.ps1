#Requires -Version 7.0

<#
.SYNOPSIS
    Checks that the application version matches across the project files, runner resources, protocol, tests, and installers.
.PARAMETER Root
    Repository root. Defaults to the parent of the Scripts folder.
.PARAMETER ExpectedVersion
    Optional 4-part version (for example 1.0.0.0) to check every file against. Defaults to FileVersion in SysinternalsHub.csproj.
.PARAMETER ThrowOnError
    Throws when any file differs or is missing a version declaration.
#>
[CmdletBinding()]
param(
    [string]$Root = (Split-Path -Parent $PSScriptRoot),
    [string]$ExpectedVersion,
    [switch]$ThrowOnError
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Get-Line([string]$Text, [int]$Index) {
    ([regex]::Matches($Text.Substring(0, $Index), "`n").Count) + 1
}

function Read-VersionField([string]$RelPath, [string]$Name, [string]$Pattern, [scriptblock]$Normalize = { param($v) $v }) {
    $full = Join-Path $Root $RelPath
    if (-not (Test-Path $full)) {
        return [pscustomobject]@{ File = $RelPath; Line = 1; Name = $Name; Found = $null; Error = "missing file '$RelPath'" }
    }
    $text = [IO.File]::ReadAllText($full)
    $match = [regex]::Match($text, $Pattern, [System.Text.RegularExpressions.RegexOptions]::Multiline)
    if (-not $match.Success) {
        return [pscustomobject]@{ File = $RelPath; Line = 1; Name = $Name; Found = $null; Error = "version field '$Name' not found" }
    }
    $value = & $Normalize $match.Groups[1].Value
    [pscustomobject]@{
        File  = $RelPath
        Line  = Get-Line $text $match.Groups[1].Index
        Name  = $Name
        Found = $value
        Error = $null
    }
}

$fields = @(
    Read-VersionField 'SysinternalsHub.csproj' 'Version' '<Version>([^<]+)</Version>'
    Read-VersionField 'SysinternalsHub.csproj' 'AssemblyVersion' '<AssemblyVersion>([^<]+)</AssemblyVersion>'
    Read-VersionField 'SysinternalsHub.csproj' 'FileVersion' '<FileVersion>([^<]+)</FileVersion>'
    Read-VersionField 'native/syshub-runner/Cargo.toml' 'package.version' '^version\s*=\s*"([^"]+)"'
    Read-VersionField 'native/syshub-runner/resources/syshub.rc' 'FILEVERSION' '^\s*FILEVERSION\s+(\d+,\d+,\d+,\d+)' { param($v) $v -replace ',', '.' }
    Read-VersionField 'native/syshub-runner/resources/syshub.rc' 'PRODUCTVERSION' '^\s*PRODUCTVERSION\s+(\d+,\d+,\d+,\d+)' { param($v) $v -replace ',', '.' }
    Read-VersionField 'native/syshub-runner/resources/syshub.rc' 'FileVersion string' 'VALUE\s+"FileVersion",\s*"([^"]+)"'
    Read-VersionField 'native/syshub-runner/resources/syshub.rc' 'ProductVersion string' 'VALUE\s+"ProductVersion",\s*"([^"]+)"'
    Read-VersionField 'native/syshub-runner/resources/syshub.manifest' 'assemblyIdentity.version' '<assemblyIdentity[^>]*\bversion="([^"]+)"'
    Read-VersionField 'app.manifest' 'assemblyIdentity.version' '<assemblyIdentity[^>]*\bversion="([^"]+)"'
    Read-VersionField 'Services/RunnerProtocol.cs' 'UiVersion' 'public\s+const\s+string\s+UiVersion\s*=\s*"([^"]+)"'
    Read-VersionField 'tests/SysinternalsHub.Tests/RunnerProtocolTests.cs' 'Hello test version' 'Assert\.Equal\(\s*"([^"]+)"\s*,\s*data\.GetProperty\("version"\)\.GetString\(\)\)'
    Read-VersionField 'Installer/SysHub.Msi/SysHub.Msi.wixproj' 'AppVersion' '<AppVersion[^>]*>([^<]+)</AppVersion>'
    Read-VersionField 'Installer/SysHub.Bootstrapper/SysHub.Bootstrapper.wixproj' 'AppVersion' '<AppVersion[^>]*>([^<]+)</AppVersion>'
)

if (-not $ExpectedVersion) {
    $fileVersion = $fields | Where-Object { $_.File -eq 'SysinternalsHub.csproj' -and $_.Name -eq 'FileVersion' } | Select-Object -First 1
    $ExpectedVersion = $fileVersion.Found
}

if ($ExpectedVersion -notmatch '^\d+\.\d+\.\d+\.\d+$') {
    $problems = @("Expected 4-part version like '1.0.0.0', got '$ExpectedVersion'.")
} else {
    $expected3 = ($ExpectedVersion -split '\.')[0..2] -join '.'
    $threePartFields = @('Version', 'package.version', 'UiVersion', 'Hello test version')
    $problems = @(foreach ($field in $fields) {
        if ($field.Error) {
            "$($field.File):$($field.Line): $($field.Error)"
            continue
        }
        $target = ($field.Name -in $threePartFields) ? $expected3 : $ExpectedVersion
        if ($field.Found -ne $target) {
            "$($field.File):$($field.Line): version mismatch in $($field.Name): found '$($field.Found)', expected '$target'"
        }
    })
}

if ($ThrowOnError -and $problems) {
    throw "Version check failed:`n  $($problems -join "`n  ")"
}

$problems
