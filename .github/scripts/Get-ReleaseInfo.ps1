<#
.SYNOPSIS
    Reads the Windows version, the prerelease flag, and the release notes for a tag.
.DESCRIPTION
    The notes are the CHANGELOG.md section headed "## [<version>] - <yyyy-mm-dd>".
    The script throws when the tag is not a version or when that section is missing or has no date.
.EXAMPLE
    .\.github\scripts\Get-ReleaseInfo.ps1 -Tag v1.0.0
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string]$Tag,
    [string]$ChangelogPath = (Join-Path $PSScriptRoot '../../CHANGELOG.md')
)

$ErrorActionPreference = 'Stop'

$parsed = [regex]::Match($Tag, '^v(?<version>(?<core>\d+\.\d+\.\d+)(?<prerelease>-[0-9A-Za-z.-]+)?)\z')
if (-not $parsed.Success) {
    throw "'$Tag' is not a release tag. Use v<major>.<minor>.<patch>, for example v1.0.0 or v1.1.0-rc.1."
}
$version = $parsed.Groups['version'].Value

$heading = "^## \[$([regex]::Escape($version))\] - \d{4}-\d{2}-\d{2}[ \t]*\r?\n"
$nextSectionOrLinks = '(?=^## |^\[[^\]\r\n]+\]: |\z)'
$section = [regex]::Match((Get-Content -Raw $ChangelogPath), "(?ms)$heading(?<notes>.*?)$nextSectionOrLinks")
$notes = $section.Groups['notes'].Value.Trim()
if (-not $notes) {
    throw "CHANGELOG.md has no notes under a heading like '## [$version] - 2026-01-31'. Add the release date and commit it before you tag."
}

[pscustomobject]@{
    Version      = "$($parsed.Groups['core'].Value).0"
    IsPrerelease = $parsed.Groups['prerelease'].Success
    Notes        = $notes
}
