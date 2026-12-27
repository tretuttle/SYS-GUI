<#
.SYNOPSIS
    Builds the complete release-ready SysHub artifacts:
    1. Native Rust Runner (SysHub.exe, CRT-static) + Rust test suite
    2. Self-contained WinUI 3 x64 frontend (SysHub.UI.exe) staged into publish\win-x64
    3. WiX v5 Windows Installer MSI (dist\SysHub-x64.msi)
    4. WiX v5 PowerToys-style Burn Bootstrapper (dist\SysHubSetup-x64.exe)
    5. Portable ZIP (dist\SysHub-portable-x64.zip) + LF-only SHA256SUMS.txt
#>
[CmdletBinding()]
param(
    [string]$Version = '1.0.0.0',
    [switch]$FrameworkDependent,
    [switch]$SkipInstaller,
    [switch]$SkipTests
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
& (Join-Path $PSScriptRoot 'Assert-Versions.ps1') -Root $root -ExpectedVersion $Version -ThrowOnError | Out-Null
$rustCrateDir = Join-Path $root 'native\syshub-runner'
$objDir = Join-Path $root 'obj'
$binReleaseDir = Join-Path $root 'bin\x64\Release'
$publishDir = Join-Path $root 'publish\win-x64'
$distDir = Join-Path $root 'dist'

# Locate Visual Studio MSBuild (required for WinUI 3 PRI generation). vswhere looks only for Community, Professional,
# and Enterprise unless -products names more, so the second query adds the Build Tools.
$vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
$msbuild = $null
if (Test-Path $vswhere) {
    $query = '-latest', '-prerelease', '-requires', 'Microsoft.Component.MSBuild', '-find', 'MSBuild\**\Bin\MSBuild.exe'
    $msbuild = @(& $vswhere @query) + @(& $vswhere -products '*' @query) | Select-Object -First 1
}
if (-not $msbuild -or -not (Test-Path $msbuild)) {
    throw "Visual Studio MSBuild.exe not found. Install Visual Studio 2026 with the .NET desktop and C++ desktop workloads."
}

if (-not (Get-Command cargo -ErrorAction SilentlyContinue)) {
    throw "Rust toolchain (cargo) not found on PATH. Install rustup with the stable x86_64-pc-windows-msvc toolchain."
}

Write-Host "Using MSBuild: $msbuild" -ForegroundColor Cyan

# Clean every output folder so a stale SysHub.* file or MSI never reaches the staged payload or dist\
$installerOutputDirs = foreach ($project in @('SysHub.Msi', 'SysHub.Bootstrapper')) {
    Join-Path $root "Installer\$project\bin"
    Join-Path $root "Installer\$project\obj"
}
foreach ($dir in @($objDir, $binReleaseDir, $publishDir, $distDir) + $installerOutputDirs) {
    if (Test-Path $dir) {
        Remove-Item $dir -Recurse -Force
    }
}
New-Item -ItemType Directory -Path $publishDir, $distDir -Force | Out-Null

$selfContained = if ($FrameworkDependent) { 'false' } else { 'true' }

# 1. Lint, build (pure production features, +crt-static), and optionally test native Rust Runner (SysHub.exe)
Write-Host "`n[1/5] Building native Rust Runner (SysHub.exe, +crt-static)..." -ForegroundColor Cyan
Push-Location $rustCrateDir
try {
    & cargo clippy --locked --all-targets -- -D warnings
    if ($LASTEXITCODE -ne 0) { throw "Rust clippy check (default features) failed." }

    & cargo clippy --locked --all-targets --features test-elevated-custom-dir -- -D warnings
    if ($LASTEXITCODE -ne 0) { throw "Rust clippy check (test-elevated-custom-dir) failed." }

    & cargo build --release --locked --bin SysHub
    if ($LASTEXITCODE -ne 0) { throw "Rust Runner release build failed." }

    if (-not $SkipTests) {
        $isElevated = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
        if ($isElevated) {
            Write-Host "Running Rust Runner release test suite (elevated host -> isolated target\ci-test with test-elevated-custom-dir)..." -ForegroundColor Cyan
            & cargo build --release --locked --features test-elevated-custom-dir --target-dir 'target\ci-test' --example fake_tool --bin SysHub
            if ($LASTEXITCODE -ne 0) { throw "Rust elevated CI test build failed." }
            $env:SYSHUB_TEST_ALLOW_ELEVATED_CUSTOM_DIR = '1'
            try {
                & cargo test --release --locked --features test-elevated-custom-dir --target-dir 'target\ci-test' -- --test-threads=1
            }
            finally {
                Remove-Item Env:SYSHUB_TEST_ALLOW_ELEVATED_CUSTOM_DIR -ErrorAction SilentlyContinue
            }
            if ($LASTEXITCODE -ne 0) { throw "Rust Runner elevated CI tests failed." }
        } else {
            Write-Host "Running Rust Runner release test suite..." -ForegroundColor Cyan
            & cargo build --release --locked --example fake_tool
            if ($LASTEXITCODE -ne 0) { throw "Rust fake_tool example build failed." }
            & cargo test --release --locked -- --test-threads=1
            if ($LASTEXITCODE -ne 0) { throw "Rust Runner tests failed." }
        }
    }
}
finally {
    Pop-Location
}

$rustRunnerExe = Join-Path $rustCrateDir 'target\release\SysHub.exe'
if (-not (Test-Path $rustRunnerExe)) {
    throw "Expected Rust Runner binary not found at $rustRunnerExe"
}

# 2. Build thin WinUI 3 frontend (SysHub.UI.exe) with /restore /t:Build (works on clean checkouts)
Write-Host "`n[2/5] Building SysHub.UI WinUI 3 frontend (SelfContained=$selfContained, Version=$Version)..." -ForegroundColor Cyan
& $msbuild (Join-Path $root 'SysinternalsHub.csproj') `
    /restore `
    /t:Build `
    /p:Configuration=Release `
    /p:Platform=x64 `
    /p:SelfContained=$selfContained `
    /p:WindowsAppSDKSelfContained=$selfContained `
    /p:Version=$Version `
    /p:AssemblyVersion=$Version `
    /p:FileVersion=$Version `
    /m /nologo /v:minimal
if ($LASTEXITCODE -ne 0) { throw "SysHub.UI WinUI 3 build failed." }

# Stage WinUI 3 outputs first, THEN overlay Rust SysHub.exe and legal docs AFTER robocopy /MIR
Write-Host "`n[3/5] Staging publish\win-x64 and running staging assertions..." -ForegroundColor Cyan
$appBin = Join-Path $root 'bin\x64\Release\net10.0-windows10.0.22621.0\win-x64'
robocopy $appBin $publishDir /MIR /XF '*.pdb' '*.xml' /NFL /NDL /NJH /NJS | Out-Null
if ($LASTEXITCODE -ge 8) { throw "Failed to stage publish output (robocopy exit $LASTEXITCODE)." }
# Robocopy exits 1 when it copies files. A GitHub Actions pwsh step ends with "exit $LASTEXITCODE", so reset it.
$global:LASTEXITCODE = 0

$stagedRunnerExe = Join-Path $publishDir 'SysHub.exe'
Copy-Item -LiteralPath $rustRunnerExe -Destination $stagedRunnerExe -Force

foreach ($doc in @('LICENSE', 'DISCLAIMER.md', 'THIRD-PARTY-NOTICES.md')) {
    $srcDoc = Join-Path $root $doc
    if (-not (Test-Path $srcDoc)) { throw "Required legal document missing: $srcDoc" }
    Copy-Item -LiteralPath $srcDoc -Destination (Join-Path $publishDir $doc) -Force
}

# Copy the third-party notices of each package that puts files in the payload. SysHub.UI.deps.json lists those packages.
# The Windows App SDK Runtime package puts no file there. Its notice file is still needed, because the Foundation and
# InteractiveExperiences packages ship Windows App SDK files without a notice file of their own.
$noticesDir = Join-Path $publishDir 'notices'
$assets = Get-Content -Raw (Join-Path $objDir 'project.assets.json') | ConvertFrom-Json
$packageRoots = $assets.packageFolders.PSObject.Properties.Name
$deps = Get-Content -Raw (Join-Path $publishDir 'SysHub.UI.deps.json') | ConvertFrom-Json
$bundledLibraries = @(($deps.targets.($deps.runtimeTarget.name).PSObject.Properties | Where-Object { $_.Value.runtime -or $_.Value.native }).Name)
$bundledLibraries += @($assets.libraries.PSObject.Properties.Name -like 'Microsoft.WindowsAppSDK.Runtime/*')
foreach ($library in $bundledLibraries) {
    $packageId, $packageVersion = ($library -replace '^runtimepack\.', '') -split '/'
    foreach ($packageRoot in $packageRoots) {
        $notices = Get-ChildItem (Join-Path $packageRoot "$packageId\$packageVersion") -File -ErrorAction SilentlyContinue |
            Where-Object { $_.Name -match '^(NOTICE|THIRD-?PARTY-?NOTICES)\.txt$' }
        if ($notices) {
            $packageNoticesDir = New-Item -ItemType Directory -Path (Join-Path $noticesDir $packageId) -Force
            $notices | Copy-Item -Destination $packageNoticesDir -Force
        }
    }
}

# Hard staging assertions before packaging
$requiredNotices = @('Microsoft.WindowsAppSDK.Runtime\NOTICE.txt', 'Microsoft.WindowsAppSDK.WinUI\NOTICE.txt', 'Microsoft.Web.WebView2\NOTICE.txt')
if (-not $FrameworkDependent) { $requiredNotices += 'Microsoft.NETCore.App.Runtime.win-x64\THIRD-PARTY-NOTICES.TXT' }
foreach ($notice in $requiredNotices) {
    if (-not (Test-Path (Join-Path $noticesDir $notice))) { throw "Staging assertion failed: notices\$notice missing in $publishDir" }
}
$stagedUiExe = Join-Path $publishDir 'SysHub.UI.exe'
if (-not (Test-Path $stagedRunnerExe)) { throw "Staging assertion failed: SysHub.exe missing in $publishDir" }
if (-not (Test-Path $stagedUiExe)) { throw "Staging assertion failed: SysHub.UI.exe missing in $publishDir" }
if (Test-Path (Join-Path $publishDir 'SysHub.dll')) { throw "Staging assertion failed: stale SysHub.dll present in $publishDir" }
if (Test-Path (Join-Path $publishDir 'SysHub.pri')) { throw "Staging assertion failed: stale SysHub.pri present in $publishDir" }
if (Test-Path (Join-Path $publishDir 'docs')) { throw "Staging assertion failed: docs\ leaked into $publishDir" }
$leakedPdbs = Get-ChildItem -Path $publishDir -Recurse -File -Filter '*.pdb' -ErrorAction SilentlyContinue
if (($leakedPdbs | Measure-Object).Count -gt 0) {
    throw "Staging assertion failed: .pdb file(s) leaked into $publishDir"
}
# Payload diet assertion: unused Windows App SDK AI/ML binaries must remain absent
foreach ($forbiddenDll in @('onnxruntime.dll', 'DirectML.dll')) {
    $foundForbidden = Get-ChildItem -Path $publishDir -Recurse -File -Filter $forbiddenDll -ErrorAction SilentlyContinue
    if (($foundForbidden | Measure-Object).Count -gt 0) {
        throw "Staging assertion failed: unused Windows App SDK binary $forbiddenDll present in $publishDir"
    }
}
# Security assertion: confirm test-only elevated custom-dir opt-in string is NOT compiled into production SysHub.exe
$runnerAscii = [System.Text.Encoding]::ASCII.GetString([System.IO.File]::ReadAllBytes($stagedRunnerExe))
if ($runnerAscii.Contains('SYSHUB_TEST_ALLOW_ELEVATED_CUSTOM_DIR')) {
    throw "Staging assertion failed: production SysHub.exe contains test-only SYSHUB_TEST_ALLOW_ELEVATED_CUSTOM_DIR symbol!"
}

Write-Host "Staging verified: SysHub.exe + SysHub.UI.exe + legal docs ready in publish\win-x64." -ForegroundColor Green

if ($SkipInstaller) {
    Write-Host "`n-SkipInstaller specified; skipping WiX MSI, Burn Bootstrapper, and ZIP." -ForegroundColor Yellow
    return
}

# 4. Build WiX v5 MSI
Write-Host "`n[4/5] Building WiX v5 MSI (SysHub-x64.msi) and Burn Bootstrapper (SysHubSetup-x64.exe)..." -ForegroundColor Cyan
$msiProj = Join-Path $root 'Installer\SysHub.Msi\SysHub.Msi.wixproj'
dotnet build $msiProj -c Release `
    -p:Platform=x64 `
    -p:AppVersion=$Version `
    "-p:PublishDir=$publishDir\" `
    --nologo -v minimal
if ($LASTEXITCODE -ne 0) { throw "WiX MSI build failed." }

$builtMsi = Get-ChildItem (Join-Path $root 'Installer\SysHub.Msi\bin') -Recurse -Filter 'SysHub-x64.msi' | Select-Object -First 1 -ExpandProperty FullName
if (-not $builtMsi) { throw "SysHub-x64.msi not found after build." }
Copy-Item $builtMsi (Join-Path $distDir 'SysHub-x64.msi') -Force

$bundleProj = Join-Path $root 'Installer\SysHub.Bootstrapper\SysHub.Bootstrapper.wixproj'
dotnet build $bundleProj -c Release `
    -p:Platform=x64 `
    -p:AppVersion=$Version `
    "-p:MsiPath=$builtMsi" `
    --nologo -v minimal
if ($LASTEXITCODE -ne 0) { throw "WiX Burn Bootstrapper build failed." }

$builtBundle = Get-ChildItem (Join-Path $root 'Installer\SysHub.Bootstrapper\bin') -Recurse -Filter 'SysHubSetup-x64.exe' | Select-Object -First 1 -ExpandProperty FullName
if (-not $builtBundle) { throw "SysHubSetup-x64.exe not found after build." }
Copy-Item $builtBundle (Join-Path $distDir 'SysHubSetup-x64.exe') -Force

# 5. Package Portable ZIP & LF-only SHA256SUMS.txt
Write-Host "`n[5/5] Creating Portable ZIP and LF-only SHA256SUMS.txt..." -ForegroundColor Cyan
$portableZip = Join-Path $distDir 'SysHub-portable-x64.zip'
Compress-Archive -Path (Join-Path $publishDir '*') -DestinationPath $portableZip -Force

$checksums = Get-ChildItem $distDir -File | Where-Object { $_.Name -ne 'SHA256SUMS.txt' } | Sort-Object Name | ForEach-Object {
    $hash = (Get-FileHash $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    "$hash  $($_.Name)"
}
$shaPath = Join-Path $distDir 'SHA256SUMS.txt'
[System.IO.File]::WriteAllText($shaPath, ($checksums -join "`n") + "`n", [System.Text.UTF8Encoding]::new($false))

Write-Host "`n=== Release Artifacts Ready in dist\ ===" -ForegroundColor Green
Get-ChildItem $distDir | Sort-Object Name | Select-Object Name, Length, @{n='SizeMB';e={[math]::Round($_.Length / 1MB, 2)}} | Format-Table -AutoSize
