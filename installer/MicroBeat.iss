; MicroBeat Windows Installer Script (Inno Setup 6)
; Compiles to MicroBeat-Setup.exe in the repository root.
; Registers Start Menu shortcut (Windows Search), App Paths (Win+R -> microbeat),
; Installed Apps uninstaller, optional Windows autostart, and graceful running-app shutdown.

#ifndef MyAppVersion
  #define MyAppVersion "2.0.0"
#endif

#ifndef MyExePath
  #define MyExePath "..\MicroBeat.exe"
#endif

#ifndef MyOutputName
  #define MyOutputName "MicroBeat-Setup"
#endif

[Setup]
AppId={{B6C4E8A1-4F7D-4C2B-9A3E-7D1F82C5E904}}
AppName=MicroBeat
AppVersion={#MyAppVersion}
AppVerName=MicroBeat {#MyAppVersion}
AppPublisher=MicroBeat
AppPublisherURL=https://github.com/Zfex/MicroBeat
AppSupportURL=https://github.com/Zfex/MicroBeat/issues
AppUpdatesURL=https://github.com/Zfex/MicroBeat/releases
DefaultDirName={autopf}\MicroBeat
DefaultGroupName=MicroBeat
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
DisableProgramGroupPage=yes
DisableDirPage=auto
#if FileExists("..\LICENSE")
LicenseFile=..\LICENSE
#endif
SetupIconFile=..\assets\MicroBeat.ico
UninstallDisplayIcon={app}\MicroBeat.exe
UninstallDisplayName=MicroBeat
OutputDir=..
OutputBaseFilename={#MyOutputName}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
AppMutex=MicroBeat_SingleInstance
CloseApplications=yes
RestartApplications=no

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"

[CustomMessages]
english.AutostartTask=Start MicroBeat automatically with Windows
russian.AutostartTask=Запускать MicroBeat вместе с Windows
english.LaunchAfterInstall=Launch MicroBeat
russian.LaunchAfterInstall=Запустить MicroBeat
english.AppComment=Lightweight Windows 11 taskbar media player
russian.AppComment=Мини-плеер для панели задач Windows 11

[Tasks]
Name: "autostart"; Description: "{cm:AutostartTask}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: checkedonce
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "{#MyExePath}"; DestDir: "{app}"; DestName: "MicroBeat.exe"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\MicroBeat"; Filename: "{app}\MicroBeat.exe"; Comment: "{cm:AppComment}"; AppUserModelID: "MicroBeat.TaskbarPlayer"
Name: "{autodesktop}\MicroBeat"; Filename: "{app}\MicroBeat.exe"; Comment: "{cm:AppComment}"; AppUserModelID: "MicroBeat.TaskbarPlayer"; Tasks: desktopicon

[Registry]
; Optional autostart (HKCU) + cleanup of legacy TaskbarPlayer entry
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "MicroBeat"; ValueData: """{app}\MicroBeat.exe"""; Tasks: autostart; Flags: uninsdeletevalue
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueName: "TaskbarPlayer"; Flags: deletevalue

; App Paths registration (enables Win+R -> "microbeat" and improves Windows Search discovery)
Root: HKA; Subkey: "Software\Microsoft\Windows\CurrentVersion\App Paths\MicroBeat.exe"; ValueType: string; ValueName: ""; ValueData: "{app}\MicroBeat.exe"; Flags: uninsdeletekey
Root: HKA; Subkey: "Software\Microsoft\Windows\CurrentVersion\App Paths\MicroBeat.exe"; ValueType: string; ValueName: "Path"; ValueData: "{app}"

[Run]
Filename: "{app}\MicroBeat.exe"; Description: "{cm:LaunchAfterInstall}"; Flags: nowait postinstall skipifsilent

[Code]
const
  EVENT_MODIFY_STATE = $0002;

function OpenEventW(dwDesiredAccess: Cardinal; bInheritHandle: Boolean; lpName: string): THandle;
  external 'OpenEventW@kernel32.dll stdcall';
function SetEvent(hEvent: THandle): Boolean;
  external 'SetEvent@kernel32.dll stdcall';
function CloseHandle(hObject: THandle): Boolean;
  external 'CloseHandle@kernel32.dll stdcall';

procedure StopRunningMicroBeat;
var
  H: THandle;
  I: Integer;
begin
  if not CheckForMutexes('MicroBeat_SingleInstance') then
    Exit;

  H := OpenEventW(EVENT_MODIFY_STATE, False, 'MicroBeat_ExitEvent');
  if H <> 0 then
  begin
    SetEvent(H);
    CloseHandle(H);
    for I := 1 to 25 do
    begin
      if not CheckForMutexes('MicroBeat_SingleInstance') then
        Break;
      Sleep(100);
    end;
  end;
end;

function PrepareToInstall(var NeedsRestart: Boolean): string;
begin
  StopRunningMicroBeat;
  Result := '';
end;

function InitializeUninstall: Boolean;
begin
  StopRunningMicroBeat;
  Result := True;
end;
