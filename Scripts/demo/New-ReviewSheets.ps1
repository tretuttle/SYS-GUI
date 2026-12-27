#Requires -Version 7.6

<#
.SYNOPSIS
    Writes every frame of the demo clips that differs from the one before, so that a person can look at all of them.
.DESCRIPTION
    The privacy check of Capture-Demos.ps1 reads one frame per second, and its OCR engine misses paths and names.
    A clip has up to 30 frames per second, and most of them repeat the frame before. This script keeps a frame
    only when it differs from the last frame that it kept. It writes the kept frames as single pictures and as
    contact sheets, and prints how many frames each clip has. It judges nothing. Look at every sheet.

    The mpdecimate filter of ffmpeg decides which frames differ, with its default limits. It drops a frame when
    no block of 8 by 8 pixels differs from the last kept frame by more than 12 levels per pixel on average, and
    at most about 2% of the blocks differ by more than 5 levels. It never compares the 8 leftmost columns.

    Measured with ffmpeg 8.1.1 on a dark frame, with one planted line of text of 9 to 12 pixels in Segoe UI and
    in Cascadia Mono, encoded the way Capture-Demos.ps1 encodes both formats. The filter kept the frame whenever
    the text was 64 levels of 255 or more away from its background. It dropped some frames at 48 levels. The
    faintest text in the dark stills, on a disabled button, is 71 levels away from its background. A change of
    one character can stay below the limits. In two other measurements, one changed character of 9 pixels was
    dropped up to 128 and up to 184 levels.

    A sheet holds the frames row by row. Frame n of a clip is at place ((n - 1) mod (Columns * Rows)) + 1 of
    sheet ceiling(n / (Columns * Rows)). An empty place on the last sheet is gray.
.PARAMETER OutPath
    A folder that does not exist yet. The script refuses an existing folder, so that a sheet of an earlier run
    cannot be taken for a new one. The folder holds the same pictures as the clips, so keep it out of the
    repository.
.PARAMETER MediaRoot
    The media folder. The clips are in its "clips" folder.
.PARAMETER Columns
    Frames in one row of a sheet.
.PARAMETER Rows
    Rows in one sheet.
#>
param(
    [Parameter(Mandatory)][string]$OutPath,
    [string]$MediaRoot = (Join-Path (Split-Path -Parent (Split-Path -Parent $PSScriptRoot)) 'docs\media'),
    [ValidateRange(1, 6)][int]$Columns = 2,
    [ValidateRange(1, 6)][int]$Rows = 2
)

$ErrorActionPreference = 'Stop'

function Invoke-Tool([string]$Command, [string[]]$Arguments) {
    $output = & $Command @Arguments 2>&1 | Out-String
    if ($LASTEXITCODE -ne 0) { throw "$Command exited with code $LASTEXITCODE.`n$output" }
    $output
}

# One hash of the pixels for each picture that ffmpeg reads from the source, in order.
function Get-PixelHash([string[]]$Source) {
    $lines = (Invoke-Tool ffmpeg (@('-v', 'error') + $Source + @('-pix_fmt', 'rgb24', '-f', 'framemd5', '-'))) -split "`n"
    @($lines | Where-Object { $_.Trim() -and $_ -notmatch '^#' } | ForEach-Object { ($_ -split ',')[-1].Trim() })
}

foreach ($command in 'ffmpeg', 'ffprobe') {
    if (-not (Get-Command $command -ErrorAction SilentlyContinue)) { throw "$command is not on PATH." }
}
if (Test-Path $OutPath) {
    throw "$OutPath exists. Name a new folder, so that a sheet of an earlier run cannot be taken for a new one."
}

$clipFolder = Join-Path $MediaRoot 'clips'
$clips = @(Get-ChildItem $clipFolder -File -Recurse | Sort-Object Name)
if (-not $clips) { throw "No clip in $clipFolder." }

$layout = "${Columns}x${Rows}"
$perSheet = $Columns * $Rows
$report = foreach ($clip in $clips) {
    $folder = (New-Item -ItemType Directory (Join-Path $OutPath ($clip.Name -replace '\.', '-'))).FullName
    $frames = Join-Path (New-Item -ItemType Directory (Join-Path $folder 'frames')).FullName 'frame-%04d.png'
    $sheets = Join-Path $folder 'sheet-%03d.png'

    $all = [int](Invoke-Tool ffprobe '-v', 'error', '-count_frames', '-select_streams', 'v:0', '-show_entries', 'stream=nb_read_frames', '-of', 'csv=p=0', $clip.FullName).Trim()
    $null = Invoke-Tool ffmpeg '-v', 'error', '-i', $clip.FullName, '-vf', 'mpdecimate', '-fps_mode', 'vfr', $frames
    $null = Invoke-Tool ffmpeg '-v', 'error', '-framerate', '1', '-i', $frames, '-vf', "tile=${layout}:color=0x808080", $sheets

    # ffmpeg can drop or repeat a picture on the way to the sheets without an error, and the number of sheets can
    # still be right. So the sheets are cut into their places again, and each place must hold its frame, pixel for pixel.
    $frameHashes = @(Get-PixelHash '-framerate', '1', '-i', $frames)
    $placeHashes = @(Get-PixelHash '-framerate', '1', '-i', $sheets, '-vf', "untile=$layout")
    $kept = @(Get-ChildItem (Split-Path -Parent $frames) -Filter 'frame-*.png').Count
    if ($kept -lt 1) { throw "$($clip.Name) gave no frame." }
    if ($frameHashes.Count -ne $kept) { throw "$($clip.Name) has $kept frame files, but ffmpeg read $($frameHashes.Count) of them." }
    if ($placeHashes.Count -ne [Math]::Ceiling($kept / $perSheet) * $perSheet) {
        throw "$($clip.Name) has $kept different frames, but its sheets have $($placeHashes.Count) places."
    }
    foreach ($n in 1..$kept) {
        if ($placeHashes[$n - 1] -ne $frameHashes[$n - 1]) { throw "$($clip.Name): frame $n is not at its place on the sheets." }
    }
    [pscustomobject]@{ Clip = $clip.Name; Frames = $all; Different = $kept; Sheets = $placeHashes.Count / $perSheet }
}

$report | Format-Table -AutoSize | Out-String -Width 120 | Write-Host
Write-Host "Look at every sheet in $((Resolve-Path $OutPath).Path)."
Write-Host "Then look at every still picture under $((Resolve-Path $MediaRoot).Path)."
