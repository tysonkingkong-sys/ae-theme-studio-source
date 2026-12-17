<#
.SYNOPSIS
End-to-end automated verification of the AE Theme Studio Windows installer:
  1. Fresh per-user install (no UAC, shortcuts, community.json, file association, Add/Remove Programs)
  2. Zero-.NET-runtime launch test (stripped PATH + DOTNET_MULTILEVEL_LOOKUP=0 + --snapshot)
  3. Upgrade/reinstall while AE Theme Studio is actively running
  4. Clean uninstall (all files, shortcuts, registry keys removed; user AE backups preserved)
#>
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $PSScriptRoot
$csproj = Join-Path $root 'src\AeThemeStudio\AeThemeStudio.csproj'
[xml]$projXml = Get-Content -Path $csproj -Raw
$version = ($projXml.Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1)
if (-not $version) { $version = '4.0.0' }

$setupExe = Join-Path $root "dist\AE-Theme-Studio-$version-Setup.exe"
if (-not (Test-Path $setupExe)) {
    throw "Installer not found at $setupExe. Run installer\build.ps1 first."
}

function Assert($Condition, [string]$Message) {
    if (-not $Condition) { throw "ASSERTION FAILED: $Message" }
    Write-Host "  [PASS] $Message" -ForegroundColor Green
}

$runId = [Guid]::NewGuid().ToString('N').Substring(0, 8)
$tempBase = (Get-Item $env:TEMP).FullName
$testRoot = Join-Path $tempBase "aetheme-installer-test-$runId"
$installDir = Join-Path $testRoot 'App'
$installedUninst = Join-Path $installDir 'unins000.exe'
$snapDir = Join-Path $testRoot 'Snap'
$backupDir = Join-Path $env:APPDATA 'AeThemeStudio\backups'
$sentinel = Join-Path $backupDir ".installer-test-$runId"
$startMenuLnk = Join-Path ([Environment]::GetFolderPath('Programs')) 'AE Theme Studio.lnk'
$desktopLnk = Join-Path ([Environment]::GetFolderPath('Desktop')) 'AE Theme Studio.lnk'
$uninstReg = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\{8E9D5C4A-4B27-4F76-9D31-6A5F4AE74001}_is1'
$extReg = 'HKCU:\Software\Classes\.aethemepack'
$progIdReg = 'HKCU:\Software\Classes\AeThemeStudio.Pack'

try {
    New-Item -ItemType Directory -Force -Path $testRoot | Out-Null

    Write-Host "`n=== 1. Installer binary metadata ===" -ForegroundColor Cyan
    $fileInfo = Get-Item $setupExe
    $vi = $fileInfo.VersionInfo
    Assert ($fileInfo.Length -gt 20MB) "Installer size looks valid ($([Math]::Round($fileInfo.Length / 1MB, 1)) MB)"
    Assert ($vi.ProductName.Trim() -eq 'AE Theme Studio') "PE ProductName is 'AE Theme Studio'"
    Assert ($vi.FileVersion.Trim() -like "$version*") "PE FileVersion matches $version ($($vi.FileVersion.Trim()))"

    Write-Host "`n=== 2. Fresh per-user silent install ===" -ForegroundColor Cyan
    $proc = Start-Process -FilePath $setupExe -ArgumentList "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /DIR=`"$installDir`" /TASKS=`"desktopicon,associatepack`"" -Wait -PassThru
    Assert ($proc.ExitCode -eq 0) "Fresh install exited cleanly (code $($proc.ExitCode))"

    $installedExe = Join-Path $installDir 'AeThemeStudio.exe'
    $installedUninst = Join-Path $installDir 'unins000.exe'
    Assert (Test-Path $installedExe) "AeThemeStudio.exe installed"
    Assert (Test-Path $installedUninst) "unins000.exe installed"
    Assert (Test-Path (Join-Path $installDir 'coreclr.dll')) "Self-contained .NET runtime bundled (coreclr.dll present)"
    Assert (Test-Path (Join-Path $installDir 'PresentationFramework.dll')) "Self-contained WPF runtime bundled"
    Assert (-not (Get-ChildItem -Path $installDir -Filter '*.pdb' -Recurse)) "No .pdb debug symbols shipped to end users"
    if (Test-Path (Join-Path $root 'dist\community.json')) {
        Assert (Test-Path (Join-Path $installDir 'community.json')) "community.json bundled beside AeThemeStudio.exe"
    }

    Assert (Test-Path $startMenuLnk) "Start Menu shortcut created"
    Assert (Test-Path $desktopLnk) "Desktop shortcut created"
    $wsh = New-Object -ComObject WScript.Shell
    Assert ($wsh.CreateShortcut($startMenuLnk).TargetPath -eq $installedExe) "Start Menu shortcut targets installed exe"
    Assert ($wsh.CreateShortcut($desktopLnk).TargetPath -eq $installedExe) "Desktop shortcut targets installed exe"

    Assert (Test-Path $uninstReg) "Add/Remove Programs entry registered (HKCU)"
    $regProps = Get-ItemProperty $uninstReg
    Assert ($regProps.DisplayName -eq 'AE Theme Studio') "Add/Remove Programs DisplayName is 'AE Theme Studio'"

    Assert (Test-Path $extReg) ".aethemepack extension registered"
    $openCmd = (Get-ItemProperty "$progIdReg\shell\open\command").'(default)'
    Assert ($openCmd -eq "`"$installedExe`" `"%1`"") ".aethemepack open command points to installed exe"

    Write-Host "`n=== 3. Zero-.NET-runtime isolated launch test ===" -ForegroundColor Cyan
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $installedExe
    $psi.Arguments = "--snapshot `"$snapDir`""
    $psi.WorkingDirectory = $installDir
    $psi.UseShellExecute = $false
    $psi.EnvironmentVariables['DOTNET_ROOT'] = ''
    $psi.EnvironmentVariables['DOTNET_MULTILEVEL_LOOKUP'] = '0'
    $psi.EnvironmentVariables['PATH'] = "$env:SystemRoot\system32;$env:SystemRoot"
    $appProc = [System.Diagnostics.Process]::Start($psi)
    if (-not $appProc.WaitForExit(45000)) {
        try { $appProc.Kill() } catch {}
        throw "Installed app timed out during --snapshot launch"
    }
    Assert ($appProc.ExitCode -eq 0) "Installed app launched and rendered cleanly with zero system .NET on PATH"
    Assert (Test-Path (Join-Path $snapDir 'library.png')) "Rendered Library screen (library.png)"
    Assert (Test-Path (Join-Path $snapDir 'tab0-Overview.png')) "Rendered Studio Overview tab"
    Assert (Test-Path (Join-Path $snapDir 'shared-preview.jpg')) "Rendered shared preview image"

    Write-Host "`n=== 4. Upgrade / reinstall while app is actively running ===" -ForegroundColor Cyan
    $running = Start-Process -FilePath $installedExe -PassThru
    Start-Sleep -Seconds 3
    Assert (-not $running.HasExited) "Installed app is running before upgrade test (PID $($running.Id))"
    $upProc = Start-Process -FilePath $setupExe -ArgumentList "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /DIR=`"$installDir`"" -Wait -PassThru
    Assert ($upProc.ExitCode -eq 0) "Reinstall over running app succeeded without file-lock errors (code $($upProc.ExitCode))"
    Assert ($running.HasExited) "Installer automatically closed the running app before upgrading"

    Write-Host "`n=== 5. Clean uninstall + user backups preserved ===" -ForegroundColor Cyan
    New-Item -ItemType Directory -Force -Path $backupDir | Out-Null
    Set-Content -Path $sentinel -Value 'keep-safe'
    $unProc = Start-Process -FilePath $installedUninst -ArgumentList "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART" -Wait -PassThru
    Assert ($unProc.ExitCode -eq 0) "Uninstaller exited cleanly (code $($unProc.ExitCode))"
    Start-Sleep -Seconds 2

    Assert (-not (Test-Path $installedExe)) "AeThemeStudio.exe removed"
    Assert (-not (Test-Path $installDir)) "Install directory removed completely"
    Assert (-not (Test-Path $startMenuLnk)) "Start Menu shortcut removed"
    Assert (-not (Test-Path $desktopLnk)) "Desktop shortcut removed"
    Assert (-not (Test-Path $uninstReg)) "Add/Remove Programs entry removed"
    Assert (-not (Test-Path $extReg)) ".aethemepack extension removed"
    Assert (-not (Test-Path $progIdReg)) "AeThemeStudio.Pack ProgID removed"
    Assert (Test-Path $sentinel) "User AE backups in %APPDATA%\AeThemeStudio\backups were preserved"

    Write-Host "`nALL INSTALLER TESTS PASSED!" -ForegroundColor Green
}
finally {
    if (Test-Path $installedUninst) {
        try { Start-Process -FilePath $installedUninst -ArgumentList "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART" -Wait | Out-Null } catch {}
    }
    if (Test-Path $sentinel) { Remove-Item -Force $sentinel -ErrorAction SilentlyContinue }
    if (Test-Path $testRoot) { Remove-Item -Recurse -Force $testRoot -ErrorAction SilentlyContinue }
}
