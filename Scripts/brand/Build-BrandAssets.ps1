#requires -Version 7.6

<#
.SYNOPSIS
    Renders the brand images of SysHub: the social preview and the README hero.
.DESCRIPTION
    Each image is an HTML page under Scripts\brand that the script fills with the SysHub logo and screenshots, and then
    photographs with headless Microsoft Edge or Google Chrome. The same inputs and browser version produce the same file.

    docs\media\social-preview.png is the image that GitHub shows when someone shares the repository.
    docs\media\brand\hero-split.png shows the window half in the light theme and half in the dark theme.
.PARAMETER Screenshot
    A dark screenshot of the SysHub window. Scripts\Capture-Demos.ps1 makes the default one.
.PARAMETER LightScreenshot
    The same view in the light theme, with the same size.
.EXAMPLE
    pwsh Scripts\brand\Build-BrandAssets.ps1
#>
[CmdletBinding()]
param(
    [string]$Screenshot = (Join-Path $PSScriptRoot '..\..\docs\media\screens\home-dark.png'),
    [string]$LightScreenshot = (Join-Path $PSScriptRoot '..\..\docs\media\screens\home-light.png')
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
. (Join-Path $PSScriptRoot '..\demo\Import-CaptureHost.ps1')

$pages = @(
    @{
        Template = 'social-preview.html'; Output = 'docs\media\social-preview.png'; Width = 1280; Height = 640
        Images = @{ LOGO = Join-Path $root 'Assets\SysHubLogo.png'; SCREENSHOT = $Screenshot }
    }
    @{
        Template = 'hero-split.html'; Output = 'docs\media\brand\hero-split.png'; Width = 1280; Height = 860
        Images = @{ DARK = $Screenshot; LIGHT = $LightScreenshot }
    }
)

$browser = @(
    "${env:ProgramFiles(x86)}\Microsoft\Edge\Application\msedge.exe"
    "$env:ProgramFiles\Microsoft\Edge\Application\msedge.exe"
    "$env:ProgramFiles\Google\Chrome\Application\chrome.exe"
) | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $browser) { throw 'Rendering needs Microsoft Edge or Google Chrome.' }

$work = (New-Item -ItemType Directory (Join-Path ([IO.Path]::GetTempPath()) "syshub-brand-$(New-Guid)")).FullName
try {
    foreach ($page in $pages) {
        $html = Get-Content (Join-Path $PSScriptRoot $page.Template) -Raw
        foreach ($name in $page.Images.Keys) {
            $imagePath = (Resolve-Path $page.Images[$name]).Path
            [SysHubDemo.ImageFacts]::AssertCompletePng($imagePath)
            $html = $html.Replace("{{$name}}", ([uri]$imagePath).AbsoluteUri)
        }
        $source = Join-Path $work $page.Template
        $shot = Join-Path $work ([IO.Path]::ChangeExtension($page.Template, '.png'))
        Set-Content $source $html

        # The private profile keeps the browser from handing the job to a window that is already open.
        # The color and font flags keep the result independent of the monitor that is attached.
        $flags = @(
            '--headless=new', '--disable-gpu', '--hide-scrollbars', '--no-first-run', '--disable-background-networking'
            '--force-device-scale-factor=1', '--force-color-profile=srgb', '--disable-lcd-text', '--host-resolver-rules="MAP * ~NOTFOUND"'
            "--user-data-dir=`"$(Join-Path $work 'profile')`"", "--window-size=$($page.Width),$($page.Height)", "--screenshot=`"$shot`""
            ([uri]$source).AbsoluteUri
        )
        $process = Start-Process $browser -ArgumentList $flags -PassThru
        if (-not $process.WaitForExit(120000)) { throw "$browser did not finish within 2 minutes." }
        if (-not (Test-Path $shot)) { throw "$browser did not write a picture of $($page.Template)." }

        [SysHubDemo.ImageFacts]::AssertCompletePng($shot)
        $png = [IO.File]::ReadAllBytes($shot)
        # A PNG file stores its width and height as big-endian integers at offsets 16 and 20.
        $size = 16, 20 | ForEach-Object { [BitConverter]::ToInt32($png[($_ + 3)..$_], 0) }
        if ("$size" -ne "$($page.Width) $($page.Height)") {
            throw "The browser rendered $($page.Template) at $($size -join ' by ') pixels instead of $($page.Width) by $($page.Height)."
        }

        # A page removes its whole body when one of its pictures does not load, so that also ends here.
        if ([SysHubDemo.ImageFacts]::Read($shot).FlatShare -gt 0.93) { throw "$browser drew nothing in $($page.Template)." }

        $output = Join-Path $root $page.Output
        $null = New-Item -ItemType Directory (Split-Path $output) -Force
        Move-Item $shot $output -Force
        Write-Host "Rendered $output ($($page.Width) by $($page.Height), $([math]::Round($png.Length / 1KB)) KB)."
    }
}
finally {
    # On a busy PC, the browser's helper processes can outlive it and keep the private profile locked.
    $helpers = Get-CimInstance Win32_Process -Filter "Name = '$(Split-Path $browser -Leaf)'" |
        Where-Object { $_.CommandLine -and $_.CommandLine.Contains($work) }
    if ($helpers) {
        Stop-Process -Id $helpers.ProcessId -Force -ErrorAction SilentlyContinue
        Wait-Process -Id $helpers.ProcessId -Timeout 30 -ErrorAction SilentlyContinue
    }
    Remove-Item $work -Recurse -Force
}
