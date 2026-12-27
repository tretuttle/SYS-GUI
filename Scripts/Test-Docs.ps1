#Requires -Version 7.0

<#
.SYNOPSIS
    Checks every tracked Markdown file for broken links and anchors and stale counts, and every tracked text file for private profile paths.
.DESCRIPTION
    Link targets are resolved against the Git index, so a link with the wrong letter case or a link to an
    untracked file fails here the same way it fails on GitHub. Links to other sites are not checked.
    Expected counts are computed from the source.
    Test counts are not checked, because no pattern can count the rows of every xUnit theory. Do not state them.
    A digit before a tracked noun, as in "13 events", is checked as the total. Write a smaller number as a word.
    A profile path in Markdown must use a placeholder such as %USERPROFILE% or <user>, not a user name. Code and test
    data may also use one of the example names.
    Prints the computed counts, then one "file:line: problem" line per failure. Exits 1 on any failure.
.PARAMETER Root
    Repository root. Defaults to the parent of the Scripts folder.
.PARAMETER ExpectedMissing
    Repository-relative files or folders that links may point to before they exist, separated by commas.
.EXAMPLE
    pwsh Scripts/Test-Docs.ps1
.EXAMPLE
    pwsh Scripts/Test-Docs.ps1 -ExpectedMissing docs/RELEASING.md,docs/media/clips
#>
[CmdletBinding()]
param(
    [string]$Root = (Split-Path -Parent $PSScriptRoot),
    [string[]]$ExpectedMissing = @()
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# `pwsh -File` passes "a,b" as one string, so split here instead of relying on array binding.
$ExpectedMissing = @($ExpectedMissing -split ',' | ForEach-Object { $_.Trim().Replace('\', '/').TrimEnd('/') } | Where-Object { $_ })

$tracked = @((git -C $Root ls-files -z) -split "`0" | Where-Object { $_ })
if ($LASTEXITCODE -ne 0 -or $tracked.Count -eq 0) { throw "No tracked files found in '$Root'." }

$linkable = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
foreach ($path in $tracked) {
    while ($path -and $linkable.Add($path)) { $path = [IO.Path]::GetDirectoryName($path).Replace('\', '/') }
}

$landed = @($ExpectedMissing | Where-Object { $linkable.Contains($_) })
if ($landed) { throw "These -ExpectedMissing entries exist now. Remove them: $($landed -join ', ')" }

function Read-Tracked([string]$Path) { [IO.File]::ReadAllText((Join-Path $Root $Path)) }

function Select-Tracked([string]$Pattern) { $tracked | Where-Object { $_ -cmatch $Pattern } }

function Get-MatchCount([string]$Text, [string]$Pattern) { [regex]::Matches($Text, $Pattern).Count }

function Get-LineNumber([string]$Text, [int]$Index) { (Get-MatchCount $Text.Substring(0, $Index) "`n") + 1 }

# Blanks matches but keeps their line breaks, so line numbers stay correct.
function Hide-Match([string]$Text, [string]$Pattern) {
    [regex]::Replace($Text, $Pattern, { param($m) $m.Value -replace '[^\n]', ' ' })
}

# Hides fenced code, also inside a block quote, and then HTML comments.
function Hide-CodeBlock([string]$Text) {
    Hide-Match (Hide-Match $Text '(?ms)^[ \t>]*(`{3,}|~{3,}).*?^[ \t>]*\1[ \t]*\r?$') '(?s)<!--.*?-->'
}

function Get-Anchors([string]$Text) {
    $anchors = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $prose = Hide-CodeBlock $Text
    foreach ($heading in [regex]::Matches($prose, '(?m)^#{1,6}[ \t]+(.+?)[ \t]*#*\r?$')) {
        $label = $heading.Groups[1].Value -replace '!?\[([^\]]*)\]\([^)]*\)', '$1'
        $slug = $label.ToLowerInvariant() -replace '[^\p{L}\p{N}\p{M}_\- ]', '' -replace ' ', '-'
        $unique = $slug
        for ($i = 1; -not $anchors.Add($unique); $i++) { $unique = "$slug-$i" }
    }
    foreach ($tag in [regex]::Matches($prose, '<[^>]+\s(?:id|name)="([^"]+)"')) { [void]$anchors.Add($tag.Groups[1].Value) }
    , $anchors
}

# Returns $null when the link leaves the repository.
function Resolve-RepoPath([string]$FromFile, [string]$Target) {
    $base = $Target.StartsWith('/') ? '' : [IO.Path]::GetDirectoryName($FromFile).Replace('\', '/')
    $segments = [System.Collections.Generic.List[string]]::new()
    foreach ($segment in "$base/$Target".Split('/')) {
        if ($segment -in '', '.') { continue }
        if ($segment -ne '..') { $segments.Add($segment); continue }
        if ($segments.Count -eq 0) { return $null }
        $segments.RemoveAt($segments.Count - 1)
    }
    $segments -join '/'
}

function Test-ExpectedMissing([string]$Path) {
    foreach ($entry in $ExpectedMissing) {
        if ($Path -ceq $entry -or $Path.StartsWith("$entry/", [StringComparison]::Ordinal)) { return $true }
    }
    $false
}

function Get-RpcMethodCount {
    $core = Read-Tracked 'native/syshub-runner/src/core.rs'
    $dispatch = [regex]::Match($core, '(?s)fn dispatch_request\(.*?\n    \}\r?\n').Value
    $arms = [regex]::Matches($dispatch, '(?m)msg_type == ("[^"]+")|^ {12}("[^"]+"(?:\s*\|\s*"[^"]+")*) =>').Value
    $names = [regex]::Matches($arms -join "`n", '"([^"]+)"') | ForEach-Object { $_.Groups[1].Value }
    if (-not $names) { throw 'core.rs: found no method in dispatch_request. Update Get-RpcMethodCount.' }
    @($names | Sort-Object -Unique).Count
}

# The Runner names an event where it builds the frame. Both functions take the name as their first argument.
function Get-EventCount {
    $build = '(?<!fn )(?:EventEnvelope::new|encode_event_frame)'
    $names = foreach ($file in Select-Tracked '^native/syshub-runner/src/.*\.rs$') {
        $text = Read-Tracked $file
        if ($text -match "$build(?:::<|\(\s*[^`"\s])") { throw "${file}: an event name is not a string literal. Extend Get-EventCount." }
        [regex]::Matches($text, "$build\(\s*`"([^`"]+)`"") | ForEach-Object { $_.Groups[1].Value }
    }
    if (-not $names) { throw 'Found no event in the Runner source. Update Get-EventCount.' }
    @($names | Sort-Object -Unique).Count
}

$catalog = Read-Tracked 'native/syshub-runner/assets/catalog.json' | ConvertFrom-Json
$specs = @(Select-Tracked '^docs/statecharts/.*\.tla$')

# {n} is the number under test. A space matches any whitespace, so a claim may wrap across lines.
$currentDocs = '^(?!CHANGELOG)(?:docs/)?[^/]+\.md$'
$claims = @(
    @{ Claim = 'tools'; Files = $currentDocs; Expected = $catalog.entries.Count
        Patterns = '{n}-tool\b', 'all {n} (?:\w+ )?(?:tools|utilities)', '{n} (?:Microsoft )?Sysinternals (?:tools|utilities)' }
    @{ Claim = 'GUI tools'; Files = $currentDocs; Expected = @($catalog.entries | Where-Object isGui).Count
        Patterns = , '{n} GUI (?:apps|tools|utilities)' }
    @{ Claim = 'CLI tools'; Files = $currentDocs; Expected = @($catalog.entries | Where-Object { -not $_.isGui }).Count
        Patterns = , '{n} CLI (?:apps|tools|utilities)' }
    @{ Claim = 'tools that recommend elevation'; Files = $currentDocs; Expected = @($catalog.entries | Where-Object requiresAdminRecommended).Count
        Patterns = , '{n} tools set requiresAdminRecommended' }
    @{ Claim = 'command presets'; Files = $currentDocs; Expected = @($catalog.entries.presets).Count
        Patterns = , '{n} (?:curated )?(?:command )?presets' }
    @{ Claim = 'RPC methods'; Files = $currentDocs; Expected = Get-RpcMethodCount
        Patterns = , '{n} RPC(?: methods| requests|s\b)' }
    @{ Claim = 'events'; Files = $currentDocs; Expected = Get-EventCount
        Patterns = , '{n} (?:outbound )?events\b' }
    @{ Claim = 'TLA+ models'; Files = $currentDocs; Expected = @($specs | ForEach-Object { $_.Split('/')[2] } | Sort-Object -Unique).Count
        Patterns = , '{n} (?:TLC-verified |formal |TLA\+ )+models' }
    @{ Claim = 'TLA+ specifications'; Files = $currentDocs; Expected = $specs.Count
        Patterns = '{n} (?:TLA\+ )?specifications', '{n} TLC (?:verification )?verdicts' }
)

$failures = [System.Collections.Generic.List[string]]::new()
$anchorsByFile = @{}
$linkCount = 0
$linkPattern = @(
    '\]\(\s*(?:<(?<url>[^<>\n]+)>|(?<url>(?:[^()\s<>]|\([^()\s]*\))+))(?:\s+(?:"[^"]*"|''[^'']*''|\([^()]*\)))?\s*\)'
    '(?m:^ {0,3}\[(?!\^)[^\]\n]+\]:\s*(?:<(?<url>[^<>\n]+)>|(?<url>[^\s<>]+)))'
    '(?i:\s(?:src|href)\s*=\s*(?:"(?<url>[^"]+)"|''(?<url>[^'']+)''|(?<url>[^\s"''<>]+)))'
    '(?i:\ssrcset\s*=\s*["'']\s*(?<url>[^\s"'',]+)(?:[^"'',]*,\s*(?<url>[^\s"'',]+))*)'
) -join '|'
$markdown = @(Select-Tracked '\.md$')

# A user name cannot start with the characters that open a placeholder (%, <, $, {) or an ellipsis.
# Public and Default exist on every PC, and the test data uses the example names.
$profilePathPattern = '(?i)(?<!https?://\S*)(?:[\\/]Users|(?<![\w.~-])/home)[\\/]+(?!\.\.|(?:Public|Default)(?![\w-]|\.\w))[^\\/\s%<>${}*"''`|()\[\],;:]+'
$exampleNames = 'user', 'Test', 'Émile'

foreach ($file in Select-Tracked '(?i)(?<!\.(?:bin|gif|ico|mp4|png))$') {
    $raw = Read-Tracked $file
    foreach ($match in [regex]::Matches($raw, $profilePathPattern)) {
        if (-not $file.EndsWith('.md') -and ($match.Value -split '[\\/]')[-1] -in $exampleNames) { continue }
        $failures.Add("${file}:$(Get-LineNumber $raw $match.Index): private path '$($match.Value)': use %USERPROFILE% or <user>")
    }
}

foreach ($file in $markdown) {
    $raw = Read-Tracked $file
    $text = Hide-Match (Hide-CodeBlock $raw) '(`+)(?!`).+?(?<!`)\1(?!`)'
    foreach ($link in [regex]::Matches($text, $linkPattern) | ForEach-Object { $_.Groups['url'].Captures }) {
        $url = $link.Value
        if ($url -match '^(?:[a-z][a-z0-9+.-]*:|//)') { continue }
        $linkCount++
        $where = "${file}:$(Get-LineNumber $text $link.Index)"
        $target, $anchor = $url.Split('#', 2) | ForEach-Object { [uri]::UnescapeDataString($_) }
        $path = $target ? (Resolve-RepoPath $file $target) : $file

        if ($null -eq $path) { $failures.Add("${where}: broken link '$url': the path leaves the repository"); continue }
        if ($path -and -not $linkable.Contains($path)) {
            if (-not (Test-ExpectedMissing $path)) { $failures.Add("${where}: broken link '$url': '$path' is not a tracked file or folder") }
            continue
        }
        if ($anchor -and $path.EndsWith('.md')) {
            $anchorsByFile[$path] ??= Get-Anchors (Read-Tracked $path)
            if (-not $anchorsByFile[$path].Contains($anchor)) { $failures.Add("${where}: broken anchor '$url': '$path' has no heading '#$anchor'") }
        }
    }
}

$plainText = @{}
foreach ($file in $markdown) { $plainText[$file] = (Read-Tracked $file) -replace '[*`]', '' }

$report = foreach ($claim in $claims) {
    $checked = 0
    foreach ($file in $markdown | Where-Object { $_ -cmatch $claim.Files }) {
        foreach ($pattern in $claim.Patterns) {
            $regex = '(?i)' + $pattern.Replace('{n}', '(?<![\d.,])(?<n>\d[\d,]*)').Replace(' ', '\s+')
            foreach ($match in [regex]::Matches($plainText[$file], $regex)) {
                $checked++
                $found = [int]($match.Groups['n'].Value -replace ',', '')
                if ($found -ne $claim.Expected) {
                    $line = Get-LineNumber $plainText[$file] $match.Groups['n'].Index
                    $failures.Add("${file}:${line}: stale count '$($match.Value -replace '\s+', ' ')': the source has $($claim.Expected) $($claim.Claim)")
                }
            }
        }
    }
    if ($checked -eq 0) { $failures.Add("Scripts/Test-Docs.ps1: claim '$($claim.Claim)' matches no document. Update its patterns or delete it.") }
    [pscustomobject]@{ Claim = $claim.Claim; Source = $claim.Expected; 'Mentions checked' = $checked }
}

$report | Format-Table -AutoSize | Out-String | ForEach-Object Trim
''
foreach ($problem in & (Join-Path $PSScriptRoot 'Assert-Versions.ps1') -Root $Root) {
    $failures.Add($problem)
}
$failures
"$($markdown.Count) Markdown files, $linkCount relative links, $($failures.Count) failure(s)."
exit ($failures.Count -gt 0 ? 1 : 0)
