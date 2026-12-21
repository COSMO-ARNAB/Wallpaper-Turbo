; installer.iss - Inno Setup Script for Wallpaper Turbo
; Packages the self-contained WPF UI & background AppRunner.

#define MyAppName "Wallpaper Turbo"
#ifndef MyAppVersion
  #error MyAppVersion must be supplied by the release build from Directory.Build.props
#endif
#define MyAppPublisher "COSMO-ARNAB"
#define MyAppExeName "WallpaperTurbo.UI.exe"
#ifndef PublishRoot
  #define PublishRoot "..\..\publish"
#endif

[Setup]
AppId={{C7D4F608-9486-486A-BA60-DAFF6C2B3381}}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={autopf}\{#MyAppName}
DefaultGroupName={#MyAppName}
AllowNoIcons=yes
; Notify Explorer to refresh cached icons when an upgrade replaces the executable.
ChangesAssociations=yes
OutputDir=..\..\setup
OutputBaseFilename=Wallpaper_Turbo_Setup
Compression=lzma2/ultra
SolidCompression=yes
WizardStyle=modern dark includetitlebar hidebevels
WizardBackColor=#021629
WizardImageFile=Assets\WizardWelcomeOcean.png
WizardSmallImageFile=
SetupIconFile=..\WallpaperTurbo.UI\Assets\Branding\wallpaper-turbo.ico
UninstallDisplayIcon={app}\{#MyAppExeName}
ArchitecturesInstallIn64BitMode=x64
CloseApplications=yes
RestartApplications=no
VersionInfoDescription=Wallpaper Turbo Setup/Uninstaller
VersionInfoProductName=Wallpaper Turbo
VersionInfoCompany={#MyAppPublisher}
VersionInfoProductVersion={#MyAppVersion}
VersionInfoCopyright=Copyright (C) 2026 {#MyAppPublisher}
#ifdef UseSignTool
SignTool=mysigntool
#endif

; Prevent installation if the app is already running
AppMutex=WallpaperTurbo_AppRunner_Mutex,WallpaperTurbo_Supervisor_Mutex

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked
Name: "startup"; Description: "Start {#MyAppName} automatically on Windows startup"; GroupDescription: "Startup Options:"; Flags: unchecked

[Files]
Source: "..\WallpaperTurbo.UI\Assets\Branding\wallpaper-turbo.ico"; DestDir: "{app}"; Flags: ignoreversion
Source: "Assets\MidnightOceanSetupBack.png"; Flags: dontcopy noencryption
; Explicit entries make an incomplete hybrid publish fail at compile time.
Source: "{#PublishRoot}\{#MyAppExeName}"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#PublishRoot}\WallpaperTurbo.AppRunner.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#PublishRoot}\turbo-daemon.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#PublishRoot}\turbo-supervisor.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#PublishRoot}\*"; Excludes: "\WallpaperTurbo.UI.exe,\WallpaperTurbo.AppRunner.exe,\turbo-daemon.exe,\turbo-supervisor.exe"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; IconFilename: "{app}\wallpaper-turbo.ico"
Name: "{group}\{cm:UninstallProgram,{#MyAppName}}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; IconFilename: "{app}\wallpaper-turbo.ico"; Tasks: desktopicon

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "WallpaperTurbo"; ValueData: """{app}\{#MyAppExeName}"""; Flags: uninsdeletevalue; Tasks: startup

[Run]
Filename: "{app}\{#MyAppExeName}"; Flags: nowait runasoriginaluser; Check: IsAppUpdate
; Standard finish-page launch checkbox. Checked by default, user can untick it.
Filename: "{app}\{#MyAppExeName}"; Description: "Launch {#MyAppName} after setup"; Flags: nowait postinstall skipifsilent; Check: not IsAppUpdate

[Code]
function IsAppUpdate: Boolean;
begin
  // v1.5.2 passed /LOG alone and used this exact versioned cache filename.
  Result := (ExpandConstant('{param:UPDATE|0}') = '1') or
    (CompareText(ExtractFileName(ExpandConstant('{srcexe}')),
      'WallpaperTurbo_Update_{#MyAppVersion}.exe') = 0);
end;

function ShouldSkipPage(PageID: Integer): Boolean;
begin
  Result := IsAppUpdate and (PageID < wpInstalling);
end;

var
  OceanBackImages: array of TGraphic;

procedure InitializeWizard;
var
  Png: TPngImage;
begin
  ExtractTemporaryFile('MidnightOceanSetupBack.png');
  Png := TPngImage.Create;
  Png.LoadFromFile(ExpandConstant('{tmp}\MidnightOceanSetupBack.png'));
  OceanBackImages := [Png];
  WizardForm.ReadyMemo.Color := $00361E06;
  WizardForm.ReadyMemo.Font.Color := $00E8DCD0;
  WizardForm.ReadyMemo.StyleElements := [seBorder];
end;

procedure CurPageChanged(CurPageID: Integer);
begin
  if (CurPageID = wpWelcome) or (CurPageID = wpFinished) then
    WizardSetBackImage([], True, False, 255)
  else
    WizardSetBackImage(OceanBackImages, True, False, 255);

  if IsAppUpdate and (not WizardSilent) and
     ((CurPageID = wpReady) or (CurPageID = wpFinished)) then
    PostMessage(WizardForm.NextButton.Handle, $00F5, 0, 0); // BM_CLICK after page initialization
end;

function OpenStopEvent(Access: LongWord; Inherit: Boolean; Name: String): THandle;
  external 'OpenEventW@kernel32.dll stdcall';
function SignalStopEvent(EventHandle: THandle): Boolean;
  external 'SetEvent@kernel32.dll stdcall';
function CloseStopEvent(EventHandle: THandle): Boolean;
  external 'CloseHandle@kernel32.dll stdcall';

function StopSupervisor: Boolean;
var
  StopHandle: THandle;
  Attempt: Integer;
begin
  Result := True;
  if not CheckForMutexes('WallpaperTurbo_Supervisor_Mutex') then Exit;
  Result := False;
  StopHandle := OpenStopEvent(2, False, 'WallpaperTurbo_Supervisor_Stop');
  if StopHandle = 0 then Exit;
  try
    if not SignalStopEvent(StopHandle) then Exit;
  finally
    CloseStopEvent(StopHandle);
  end;
  for Attempt := 1 to 100 do
  begin
    Result := not CheckForMutexes('WallpaperTurbo_Supervisor_Mutex,WallpaperTurbo_AppRunner_Mutex');
    if Result then Exit;
    Sleep(100);
  end;
end;

function ConfirmEngineStopped: Boolean;
begin
  Result := StopSupervisor;
  if not Result then
  begin
    Log('Wallpaper Turbo supervisor shutdown failed.');
    SuppressibleMsgBox('Wallpaper Turbo could not stop its background engine. Close Wallpaper Turbo or restart Windows, then try again.', mbError, MB_OK, IDOK);
  end;
end;

function InitializeUninstall: Boolean;
begin
  Result := ConfirmEngineStopped;
end;

function InitializeSetup: Boolean;
var
  Attempt: Integer;
begin
  Result := ConfirmEngineStopped;
  if not Result or not IsAppUpdate then Exit;
  for Attempt := 1 to 150 do
  begin
    if not CheckForMutexes('WallpaperTurbo_UI_Mutex,WallpaperTurbo_AppRunner_Mutex,WallpaperTurbo_Supervisor_Mutex') then Exit;
    Sleep(100);
  end;
  MsgBox('Wallpaper Turbo is still running. Close it and try the update again.', mbError, MB_OK);
  Result := False;
end;
