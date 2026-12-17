; AE Theme Studio Windows Installer (Inno Setup 6.7+)
; Built by installer\build.ps1 — self-contained (zero .NET prerequisite), per-user (zero UAC prompt).

#ifndef AppVersion
  #define AppVersion "4.0.0"
#endif

#ifndef StageDir
  #define StageDir "stage"
#endif

[Setup]
AppId={{8E9D5C4A-4B27-4F76-9D31-6A5F4AE74001}
AppName=AE Theme Studio
AppVersion={#AppVersion}
AppVerName=AE Theme Studio {#AppVersion}
AppPublisher=AE Theme Studio
DefaultDirName={autopf}\AE Theme Studio
PrivilegesRequired=lowest
DisableDirPage=yes
DisableProgramGroupPage=yes
DisableReadyPage=yes
DisableWelcomePage=no
UsePreviousAppDir=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
CloseApplications=force
CloseApplicationsFilter=*.exe
RestartApplications=no
ChangesAssociations=yes
SetupIconFile=..\src\AeThemeStudio\app.ico
UninstallDisplayIcon={app}\AeThemeStudio.exe
UninstallDisplayName=AE Theme Studio
WizardStyle=modern dark windows11 hidebevels
WizardBackColor=#16171C
WizardImageBackColor=#16171C
WizardSmallImageBackColor=#16171C
WizardImageFile=assets\wizard-side.png
WizardSmallImageFile=assets\wizard-small.png
WizardImageStretch=yes
Compression=lzma2/max
SolidCompression=yes
OutputDir=..\dist
OutputBaseFilename=AE-Theme-Studio-{#AppVersion}-Setup
VersionInfoVersion={#AppVersion}.0
VersionInfoProductName=AE Theme Studio
VersionInfoDescription=AE Theme Studio Installer

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Messages]
SetupWindowTitle=Install AE Theme Studio
WelcomeLabel1=Welcome to AE Theme Studio
WelcomeLabel2=This installs AE Theme Studio {#AppVersion} on your PC so you can customize Adobe After Effects with new colors, backgrounds, sounds, and loading screens.%n%nEverything it needs is included — nothing else to download. Your After Effects settings won't change until you pick a theme and click Apply.
ClickNext=Click Next to continue.
WizardSelectTasks=Quick Options
SelectTasksDesc=Choose how you'd like to open AE Theme Studio.
SelectTasksLabel2=Pick the shortcuts you want, then click Install.
ButtonInstall=&Install
WizardInstalling=Installing AE Theme Studio
InstallingLabel=Putting everything in place — this only takes a few seconds.
FinishedHeadingLabel=AE Theme Studio is ready!
FinishedLabelNoIcons=AE Theme Studio has been installed on your PC. Click Finish to close this window.
FinishedLabel=AE Theme Studio has been installed on your PC. You can open it anytime from the Start menu or your Desktop.
ClickFinish=Click Finish to get started.
WinVersionTooLowError=AE Theme Studio requires 64-bit Windows 10 (version 1809 or newer) or Windows 11.
UninstallAppFullTitle=Uninstall AE Theme Studio
ConfirmUninstall=Remove AE Theme Studio from this PC?%n%nYour saved themes and After Effects backups will stay safe in case you install it again later.
UninstalledAll=AE Theme Studio has been removed from your PC.%n%nYour saved themes and After Effects backups were kept safe. If After Effects still has a theme applied, reinstall AE Theme Studio and use Backups > Back to stock After Effects.

[Tasks]
Name: "desktopicon"; Description: "Create a shortcut on my Desktop"; GroupDescription: "Shortcuts:"
Name: "associatepack"; Description: "Open .aethemepack theme files when I double-click them"; GroupDescription: "Theme files:"

[Files]
Source: "{#StageDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\AE Theme Studio"; Filename: "{app}\AeThemeStudio.exe"; Comment: "Customize Adobe After Effects colors, backgrounds, sounds, and loading screens"
Name: "{autodesktop}\AE Theme Studio"; Filename: "{app}\AeThemeStudio.exe"; Tasks: desktopicon; Comment: "Customize Adobe After Effects colors, backgrounds, sounds, and loading screens"

[Registry]
; Per-user file association for .aethemepack (no admin rights required, cleanly removed on uninstall)
Root: HKCU; Subkey: "Software\Classes\.aethemepack"; ValueType: string; ValueName: ""; ValueData: "AeThemeStudio.Pack"; Flags: uninsdeletekey; Tasks: associatepack
Root: HKCU; Subkey: "Software\Classes\AeThemeStudio.Pack"; ValueType: string; ValueName: ""; ValueData: "AE Theme Studio Pack"; Flags: uninsdeletekey; Tasks: associatepack
Root: HKCU; Subkey: "Software\Classes\AeThemeStudio.Pack\DefaultIcon"; ValueType: string; ValueName: ""; ValueData: """{app}\AeThemeStudio.exe"",0"; Flags: uninsdeletekey; Tasks: associatepack
Root: HKCU; Subkey: "Software\Classes\AeThemeStudio.Pack\shell\open\command"; ValueType: string; ValueName: ""; ValueData: """{app}\AeThemeStudio.exe"" ""%1"""; Flags: uninsdeletekey; Tasks: associatepack

[Run]
Filename: "{app}\AeThemeStudio.exe"; Description: "Open AE Theme Studio now"; Flags: nowait postinstall skipifsilent
; The app's own Update button installs silently and passes /REOPEN=1, so the new version opens when it's done.
Filename: "{app}\AeThemeStudio.exe"; Flags: nowait; Check: Reopen

[Code]
function Reopen: Boolean;
begin
  Result := ExpandConstant('{param:REOPEN|0}') = '1';
end;

procedure CloseRunningApp;
var
  ResultCode: Integer;
begin
  // Try a gentle close first, then force-close if it is sitting in the tray or blocked by a dialog.
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/IM AeThemeStudio.exe', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Sleep(400);
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /IM AeThemeStudio.exe', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Sleep(250);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  CloseRunningApp;
  Result := '';
end;

procedure CurPageChanged(CurPageID: Integer);
begin
  // Since the Ready page is skipped for a shorter flow, label the button "Install" on Quick Options.
  if CurPageID = wpSelectTasks then
    WizardForm.NextButton.Caption := SetupMessage(msgButtonInstall);
end;

function InitializeUninstall(): Boolean;
begin
  CloseRunningApp;
  Result := True;
end;
