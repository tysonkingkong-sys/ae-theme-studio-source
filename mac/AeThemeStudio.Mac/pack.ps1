<#
.SYNOPSIS
Builds the Mac app (Apple silicon) on this PC and zips it as mac\dist\AE-Theme-Studio-Mac-<version>.zip.
#>
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem

$publish = Join-Path $PSScriptRoot 'bin\mac-app'
if (Test-Path $publish) { Remove-Item -Recurse -Force $publish }
# A PackageSource (say, the local package cache while offline) can be passed on: .\pack.ps1 --source <folder>
dotnet publish (Join-Path $PSScriptRoot 'AeThemeStudio.Mac.csproj') -c Release -r osx-arm64 --self-contained true -p:DebugType=none -o $publish --nologo -v q @args
if ($LASTEXITCODE -ne 0) { throw 'The Mac app did not build.' }

[xml]$project = Get-Content (Join-Path $PSScriptRoot 'AeThemeStudio.Mac.csproj') -Raw
$version = $project.Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
$dist = Join-Path (Split-Path -Parent $PSScriptRoot) 'dist'
New-Item -ItemType Directory -Force $dist | Out-Null
$zipPath = Join-Path $dist "AE-Theme-Studio-Mac-$version.zip"
if (Test-Path $zipPath) { Remove-Item $zipPath }

# Name in the zip -> file here. The app is a folder macOS shows as one icon.
$app = 'AE Theme Studio.app/Contents'
$files = [ordered]@{
    "$app/Info.plist"                    = Join-Path $PSScriptRoot 'Info.plist'
    "$app/Resources/AeThemeStudio.icns"  = Join-Path $PSScriptRoot 'AeThemeStudio.icns'
    'Fix if it will not open.command'    = Join-Path $PSScriptRoot 'Fix if it will not open.command'
    'LICENSE.txt'                        = Join-Path $PSScriptRoot '..\..\LICENSE'
}
Get-ChildItem $publish -Recurse -File | ForEach-Object {
    $files["$app/MacOS/" + $_.FullName.Substring($publish.Length + 1).Replace('\', '/')] = $_.FullName
}

$zip = [IO.Compression.ZipFile]::Open($zipPath, 'Create')
try {
    foreach ($name in $files.Keys) {
        $entry = [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $files[$name], $name, 'Optimal')
        # A Mac only runs what is marked as a program: 0755 for the app's programs and the .command, 0644 for the rest.
        $program = $name -like '*/MacOS/*' -or $name -like '*.command'
        $entry.ExternalAttributes = $(if ($program) { 0x81ED } else { 0x81A4 }) -shl 16
    }
} finally { $zip.Dispose() }

# Those marks only count when each entry says it was made on Unix (3), which a zip written on Windows does not.
$data = [IO.File]::ReadAllBytes($zipPath)
$end = $data.Length - 22
$at = [BitConverter]::ToInt32($data, $end + 16)
for ($i = [BitConverter]::ToUInt16($data, $end + 10); $i -gt 0; $i--) {
    $data[$at + 5] = 3
    $at += 46 + [BitConverter]::ToUInt16($data, $at + 28) + [BitConverter]::ToUInt16($data, $at + 30) + [BitConverter]::ToUInt16($data, $at + 32)
}
[IO.File]::WriteAllBytes($zipPath, $data)
Write-Host "Made $zipPath ($([math]::Round($data.Length / 1MB, 1)) MB, $($files.Count) files)"
