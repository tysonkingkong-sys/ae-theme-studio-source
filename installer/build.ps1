<#
.SYNOPSIS
Builds the self-contained Windows user installer (dist\AE-Theme-Studio-<version>-Setup.exe).
#>
param(
    [switch]$KeepStage
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $PSScriptRoot
$csproj = Join-Path $root 'src\AeThemeStudio\AeThemeStudio.csproj'
$stageDir = Join-Path $PSScriptRoot 'stage'
$issFile = Join-Path $PSScriptRoot 'AeThemeStudio.iss'
$distDir = Join-Path $root 'dist'

# Locate Inno Setup 6 compiler
$isccCandidates = @(
    "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
    "${env:ProgramFiles}\Inno Setup 6\ISCC.exe",
    "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe"
)
$iscc = $isccCandidates | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $iscc) {
    $cmd = Get-Command iscc -ErrorAction SilentlyContinue
    if ($cmd) { $iscc = $cmd.Source }
}
if (-not $iscc) {
    throw "Inno Setup 6 (ISCC.exe) was not found. Install Inno Setup 6 and re-run installer\build.ps1."
}

# Read version from AeThemeStudio.csproj
[xml]$projXml = Get-Content -Path $csproj -Raw
$version = ($projXml.Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1)
if (-not $version) { $version = '4.0.0' }
Write-Host "Building AE Theme Studio $version installer..."

# Clean stage directory
if (Test-Path $stageDir) { Remove-Item -Recurse -Force $stageDir }
New-Item -ItemType Directory -Force -Path $stageDir | Out-Null
New-Item -ItemType Directory -Force -Path $distDir | Out-Null

# Publish self-contained win-x64 app (zero .NET prerequisite for end users, fast startup without temp extraction)
& dotnet publish $csproj `
    -c Release `
    -r win-x64 `
    --self-contained true `
    -p:PublishSingleFile=false `
    -p:SatelliteResourceLanguages=en `
    -p:DebugSymbols=false `
    -p:DebugType=none `
    -o $stageDir
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE" }

# Remove any leftover symbol/XML doc files to keep installer compact
Get-ChildItem -Path $stageDir -Include *.pdb,*.xml -Recurse -File | Remove-Item -Force

# The license travels with the app (the GPL asks for that)
Copy-Item -Path (Join-Path $root 'LICENSE') -Destination (Join-Path $stageDir 'LICENSE.txt') -Force

# Bundle community.json next to AeThemeStudio.exe so Community themes work immediately on first launch
$communityJson = Join-Path $distDir 'community.json'
if (Test-Path $communityJson) {
    Copy-Item -Path $communityJson -Destination (Join-Path $stageDir 'community.json') -Force
    Write-Host "Included dist\community.json"
} else {
    Write-Warning "dist\community.json not found — the installed app's Community section will start disconnected."
}

# Generate HiDPI wizard artwork
& (Join-Path $PSScriptRoot 'make-assets.ps1')
if ($LASTEXITCODE -ne 0) { throw "make-assets.ps1 failed with exit code $LASTEXITCODE" }

# Compile Inno Setup installer
& $iscc "/DAppVersion=$version" "/DStageDir=$stageDir" $issFile
if ($LASTEXITCODE -ne 0) { throw "ISCC.exe failed with exit code $LASTEXITCODE" }

if (-not $KeepStage) {
    Remove-Item -Recurse -Force $stageDir
}

$setupExe = Join-Path $distDir "AE-Theme-Studio-$version-Setup.exe"
$sizeMb = [Math]::Round((Get-Item $setupExe).Length / 1MB, 1)
Write-Host "Done: $setupExe ($sizeMb MB)"
