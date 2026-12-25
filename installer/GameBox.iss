; GameBox Installer Script (Inno Setup 6)
; Compiles into GameBox-Setup-<version>.exe via publish.ps1 or Inno Setup Compiler.

#ifndef AppVersion
  #define AppVersion "1.1.0"
#endif

#ifndef PublishDir
  #define PublishDir "..\publish\app"
#endif

#ifndef OutputDir
  #define OutputDir "..\publish"
#endif

[Setup]
AppId={{7B6F8F2A-8C9E-4F3B-A42D-5D6E3B7C9F1A}
AppName=GameBox
AppVersion={#AppVersion}
AppVerName=GameBox {#AppVersion}
AppPublisher=yrrehsz
AppPublisherURL=https://github.com/yrrehsz/GameBox
AppSupportURL=https://github.com/yrrehsz/GameBox/issues
AppUpdatesURL=https://github.com/yrrehsz/GameBox/releases
DefaultDirName={autopf}\GameBox
DefaultGroupName=GameBox
AllowNoIcons=yes
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir={#OutputDir}
OutputBaseFilename=GameBox-Setup-{#AppVersion}
SetupIconFile=..\assets\icons\app\app_icon.ico
UninstallDisplayIcon={app}\GameBox.exe
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes
CloseApplicationsFilter=GameBox.exe
RestartApplications=no

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"
Name: "italian"; MessagesFile: "compiler:Languages\Italian.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Dirs]
; Shared machine-wide media cache & shared taskbar launcher directory writable by all Windows users
Name: "{commonappdata}\GameBox"; Permissions: users-modify
Name: "{commonappdata}\GameBox\Covers"; Permissions: users-modify
Name: "{commonappdata}\GameBox\Heroes"; Permissions: users-modify
Name: "{commonappdata}\GameBox\Icons"; Permissions: users-modify
Name: "{commonappdata}\GameBox\AchievementArt"; Permissions: users-modify

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\GameBox"; Filename: "{app}\GameBox.exe"
Name: "{autodesktop}\GameBox"; Filename: "{app}\GameBox.exe"; Tasks: desktopicon

[Run]
; Interactive install: let user choose to launch GameBox
Filename: "{app}\GameBox.exe"; Description: "{cm:LaunchProgram,GameBox}"; Flags: nowait postinstall skipifsilent
; Silent auto-update: automatically relaunch GameBox in background
Filename: "{app}\GameBox.exe"; Parameters: "--background"; Flags: nowait postinstall skipifnotsilent

[UninstallDelete]
Type: files; Name: "{commonappdata}\GameBox\GameBox.exe"

[Code]
// Gracefully signal any running GameBox background instance to exit before replacing files.
procedure CurStepChanged(CurStep: TSetupStep);
var
  ResultCode: Integer;
begin
  if CurStep = ssInstall then
  begin
    Exec('taskkill.exe', '/F /IM GameBox.exe', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  end;
end;
