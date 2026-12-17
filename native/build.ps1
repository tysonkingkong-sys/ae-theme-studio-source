# Builds AeInterfaceTint.dll (x64, static CRT) and copies it into the app project, where it is embedded.
# Needs Visual Studio with the C++ desktop workload.
$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
$vs = if (Test-Path $vswhere) { & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath } else { $null }
if (-not $vs) { $vs = (Get-ChildItem 'C:\Program Files\Microsoft Visual Studio' -Directory | Sort-Object Name -Descending | ForEach-Object { Get-ChildItem $_.FullName -Directory } | Where-Object { Test-Path "$($_.FullName)\VC\Auxiliary\Build\vcvars64.bat" } | Select-Object -First 1).FullName }
if (-not $vs) { throw 'Visual Studio C++ build tools not found.' }
$vcvars = Join-Path $vs 'VC\Auxiliary\Build\vcvars64.bat'

$src = Join-Path $here 'AeInterfaceTint'
$out = Join-Path $here 'build'
New-Item -ItemType Directory -Force $out | Out-Null
cmd /c "`"$vcvars`" >nul 2>&1 && cd /d `"$out`" && cl /nologo /O2 /EHa /LD /MT /W4 `"$src\AeInterfaceTint.cpp`" /Fe:AeInterfaceTint.dll /link /NOLOGO"
if ($LASTEXITCODE -ne 0) { throw "cl failed ($LASTEXITCODE)" }

$dest = Join-Path $here '..\src\AeThemeStudio\Native'
New-Item -ItemType Directory -Force $dest | Out-Null
Copy-Item (Join-Path $out 'AeInterfaceTint.dll') $dest -Force
Write-Host "Built and copied to $((Resolve-Path $dest).Path)"
