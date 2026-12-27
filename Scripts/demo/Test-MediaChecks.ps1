#Requires -Version 7.6

<#
.SYNOPSIS
    Proves that Capture-Demos.ps1 rejects bad media.
.DESCRIPTION
    Copies the stills of a few shots, plants one fault in each copy, and runs
    Capture-Demos.ps1 -VerifyOnly on it. Every planted fault must end in a nonzero exit code and a message
    that names the file and the check. The untouched copy must pass. Exits 1 if any case goes wrong.

    The OCR engine of Windows does not read every kind of text. On the PC where this was measured, it read a
    name in a sentence. It did not read a planted UNC name, a path, or an address with eight groups, and it
    read one digit of an IPv4 address wrong. A case of that kind prints "miss" when the engine does not read
    the planted text, and it does not fail the run. Each "miss" is something that the privacy check cannot see.
#>
param([string]$MediaRoot = (Join-Path (Split-Path -Parent (Split-Path -Parent $PSScriptRoot)) 'docs\media'))

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

function Edit-Picture([string]$Path, [scriptblock]$Paint) {
    $original = [Drawing.Image]::FromFile($Path)
    $picture = [Drawing.Bitmap]::new($original)
    $original.Dispose()
    $canvas = [Drawing.Graphics]::FromImage($picture)
    $canvas.TextRenderingHint = 'AntiAliasGridFit'
    & $Paint $canvas
    $canvas.Dispose()
    $picture.Save($Path, [Drawing.Imaging.ImageFormat]::Png)
    $picture.Dispose()
}

# Draws text the way the app draws a path: 12 pixel Cascadia Mono on the background color of the window.
function Add-Text([string]$Path, [string]$Text) {
    Edit-Picture $Path {
        param($canvas)
        $canvas.FillRectangle([Drawing.SolidBrush]::new([Drawing.Color]::FromArgb(39, 39, 39)), 300, 740, 700, 30)
        $font = [Drawing.Font]::new('Cascadia Mono', 12, [Drawing.GraphicsUnit]::Pixel)
        $canvas.DrawString($Text, $font, [Drawing.Brushes]::White, 310, 746)
    }
}

$addresses = [Net.NetworkInformation.NetworkInterface]::GetAllNetworkInterfaces() |
    Where-Object OperationalStatus -eq 'Up' |
    ForEach-Object { $_.GetIPProperties().UnicastAddresses.Address } |
    Where-Object { $_ -and -not [Net.IPAddress]::IsLoopback($_) }
$address = $addresses | Where-Object AddressFamily -eq 'InterNetwork' | Select-Object -First 1
$address6 = $addresses | Where-Object AddressFamily -eq 'InterNetworkV6' | Select-Object -First 1
$clear = { Edit-Picture $args[0] { param($canvas) $canvas.Clear([Drawing.Color]::FromArgb(32, 32, 32)) } }

$cases = @(
    @{ Name = 'untouched copy'; Shot = 'home,connections,settings'; File = 'screens\home-dark.png'; Plant = {}; Expect = $null }
    @{ Name = 'blank picture'; Shot = 'home'; File = 'screens\home-dark.png'; Plant = $clear; Expect = 'blank' }
    @{ Name = 'no text'; Shot = 'home'; File = 'screens\home-dark.png'; Plant = $clear; Expect = 'OCR found no text' }
    @{ Name = 'missing file'; Shot = 'connections'; File = 'screens\connections-light.png'; Plant = { Remove-Item $args[0] }; Expect = 'exists' }
    @{ Name = 'wrong theme'; Shot = 'home'; File = 'screens\home-light.png'; Expect = 'theme'
        Plant = { Copy-Item ($args[0] -replace 'light', 'dark') $args[0] } }
    @{ Name = 'user name'; Shot = 'settings'; File = 'screens\settings-dark.png'; Plant = { Add-Text $args[0] "Owner: $env:USERNAME" }; Expect = 'the user name' }
    @{ Name = 'computer name'; Shot = 'settings'; File = 'screens\settings-dark.png'; Plant = { Add-Text $args[0] "\\$env:COMPUTERNAME" }; Expect = 'the computer name'; MayMiss = $true }
    @{ Name = 'profile path'; Shot = 'settings'; File = 'screens\settings-dark.png'; Plant = { Add-Text $args[0] "$env:USERPROFILE\Tools" }; Expect = 'a user profile path'; MayMiss = $true }
    @{ Name = 'window text computer'; Shot = 'settings'; File = 'screens\settings-dark.png'; Plant = { Set-Content "$($args[0]).txt" "\\$env:COMPUTERNAME" }; Expect = 'the computer name' }
    @{ Name = 'window text profile'; Shot = 'settings'; File = 'screens\settings-dark.png'; Plant = { Set-Content "$($args[0]).txt" "$env:USERPROFILE\Tools" }; Expect = 'a user profile path' }
    @{ Name = 'truncated png'; Shot = 'settings'; File = 'screens\settings-dark.png'; Plant = {
            $bytes = [IO.File]::ReadAllBytes($args[0])
            [IO.File]::WriteAllBytes($args[0], $bytes[0..($bytes.Length - 20)])
        }; Expect = 'png' }
    if ($address) {
        @{ Name = 'local address'; Shot = 'settings'; File = 'screens\settings-dark.png'; Plant = { Add-Text $args[0] "TCP $address ESTABLISHED" }; Expect = 'a local IP address'; MayMiss = $true }
        @{ Name = 'window text address'; Shot = 'settings'; File = 'screens\settings-dark.png'; Plant = { Set-Content "$($args[0]).txt" "TCP $address ESTABLISHED" }; Expect = 'a local IP address' }
    }
    if ($address6) {
        # Tcpvcon prints all eight groups.
        $bytes = $address6.GetAddressBytes()
        $groups = (0..7 | ForEach-Object { '{0:x}' -f ($bytes[2 * $_] * 256 + $bytes[2 * $_ + 1]) }) -join ':'
        @{ Name = 'IPv6 address'; Shot = 'settings'; File = 'screens\settings-dark.png'; Plant = { Add-Text $args[0] "TCP [$groups] ESTABLISHED" }; Expect = 'a local IP address'; MayMiss = $true }
        @{ Name = 'window text IPv6'; Shot = 'settings'; File = 'screens\settings-dark.png'; Plant = { Set-Content "$($args[0]).txt" "TCP [$groups] ESTABLISHED" }; Expect = 'a local IP address' }
    }
)

$work = New-Item -ItemType Directory (Join-Path ([IO.Path]::GetTempPath()) "syshub-demo-checks-$PID")
try {
    $runs = foreach ($case in $cases) {
        $copy = Join-Path $work ($case.Name -replace ' ', '-')
        Copy-Item (Join-Path $MediaRoot 'screens') (Join-Path $copy 'screens') -Recurse
        & $case.Plant (Join-Path $copy $case.File)
        [pscustomobject]@{ Case = $case.Name; Shot = $case.Shot; File = Split-Path $case.File -Leaf; Expect = $case.Expect; MayMiss = [bool]$case.MayMiss; Media = $copy; ExitCode = -1; Output = '' }
    }

    $script = Join-Path (Split-Path -Parent $PSScriptRoot) 'Capture-Demos.ps1'
    $results = $runs | ForEach-Object -ThrottleLimit 4 -Parallel {
        $_.Output = pwsh -NoProfile -File $using:script -VerifyOnly -Shot $_.Shot -MediaRoot $_.Media 2>&1 | Out-String
        $_.ExitCode = $LASTEXITCODE
        $_
    }

    $failed = 0
    foreach ($run in $results | Sort-Object { $runs.Case.IndexOf($_.Case) }) {
        # PowerShell joins the lines of an error message and wraps the result at the width of the console.
        $message = $run.Output -replace '\s*\n[\s|]*', ' '
        $named = [regex]::Match($message, "\S*$([regex]::Escape($run.File)): (?:(?!\.\w+: ).)*?$($run.Expect)").Value
        $good = if ($run.Expect) { $run.ExitCode -ne 0 -and $named } else { $run.ExitCode -eq 0 }
        # A clean pass of a planted picture means that the engine did not read the text, or that no rule matches it.
        $status = if ($good) { 'ok' } elseif ($run.MayMiss -and $run.ExitCode -eq 0) { 'miss' } else { 'FAIL' }
        if ($status -eq 'FAIL') { $failed++ }
        '{0,-4} {1,-15} exit {2}  {3}' -f $status, $run.Case, $run.ExitCode, $named
        if ($status -eq 'FAIL') { $run.Output }
    }
    exit [int]($failed -gt 0)
}
finally {
    Remove-Item $work -Recurse -Force
}
