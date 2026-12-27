<#
.SYNOPSIS
    Reads the text in images with the offline Windows OCR engine and writes it as JSON.
.DESCRIPTION
    Capture-Demos.ps1 runs this file in Windows PowerShell 5.1, because PowerShell 7 cannot call Windows
    Runtime APIs. Each image is read at three times its size, because the engine misses the 11 pixel
    text of the app at its own size.
.PARAMETER ListPath
    A text file with one image path on each line.
.PARAMETER OutPath
    The JSON file to write: an array of objects with a Path and the text Lines found in it.
#>
param(
    [Parameter(Mandatory)] [string]$ListPath,
    [Parameter(Mandatory)] [string]$OutPath
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Runtime.WindowsRuntime
$null = [Windows.Media.Ocr.OcrEngine, Windows.Foundation, ContentType = WindowsRuntime]
$null = [Windows.Graphics.Imaging.BitmapDecoder, Windows.Foundation, ContentType = WindowsRuntime]
$null = [Windows.Storage.StorageFile, Windows.Foundation, ContentType = WindowsRuntime]

$asTask = [System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object {
    $_.Name -eq 'AsTask' -and $_.GetParameters().Count -eq 1 -and $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1'
} | Select-Object -First 1
function Wait-Operation($Operation, [type]$ResultType) {
    $asTask.MakeGenericMethod($ResultType).Invoke($null, @($Operation)).GetAwaiter().GetResult()
}

$engine = [Windows.Media.Ocr.OcrEngine]::TryCreateFromUserProfileLanguages()
if (-not $engine) { throw 'Windows has no OCR language installed.' }

$scale = 3
$results = foreach ($path in [IO.File]::ReadAllLines($ListPath)) {
    $file = Wait-Operation ([Windows.Storage.StorageFile]::GetFileFromPathAsync($path)) ([Windows.Storage.StorageFile])
    $stream = Wait-Operation ($file.OpenAsync([Windows.Storage.FileAccessMode]::Read)) ([Windows.Storage.Streams.IRandomAccessStream])
    $decoder = Wait-Operation ([Windows.Graphics.Imaging.BitmapDecoder]::CreateAsync($stream)) ([Windows.Graphics.Imaging.BitmapDecoder])
    $transform = New-Object Windows.Graphics.Imaging.BitmapTransform
    $transform.ScaledWidth = $decoder.PixelWidth * $scale
    $transform.ScaledHeight = $decoder.PixelHeight * $scale
    $transform.InterpolationMode = [Windows.Graphics.Imaging.BitmapInterpolationMode]::Cubic
    $bitmap = Wait-Operation ($decoder.GetSoftwareBitmapAsync(
            [Windows.Graphics.Imaging.BitmapPixelFormat]::Bgra8,
            [Windows.Graphics.Imaging.BitmapAlphaMode]::Premultiplied,
            $transform,
            [Windows.Graphics.Imaging.ExifOrientationMode]::IgnoreExifOrientation,
            [Windows.Graphics.Imaging.ColorManagementMode]::DoNotColorManage)) ([Windows.Graphics.Imaging.SoftwareBitmap])
    $text = Wait-Operation ($engine.RecognizeAsync($bitmap)) ([Windows.Media.Ocr.OcrResult])
    $bitmap.Dispose()
    $stream.Dispose()
    [pscustomobject]@{ Path = $path; Lines = @($text.Lines | ForEach-Object { $_.Text }) }
}
[IO.File]::WriteAllText($OutPath, (ConvertTo-Json @($results) -Depth 4))
