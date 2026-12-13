#define AppName      "WinIsland"
#define AppVersion   GetEnv("APP_VERSION")
#define AppPublisher "zHeuzy"
#define AppURL       "https://github.com/zHeuzy2/WinIsland"
#define AppExeName   "WinIsland.exe"
#define BuildDir     GetEnv("BUILD_DIR")

[Setup]
AppId={{A3F1B2C4-7E8D-4F9A-B0C1-2D3E4F5A6B7C}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher={#AppPublisher}
AppPublisherURL={#AppURL}
AppSupportURL={#AppURL}/issues
AppUpdatesURL={#AppURL}/releases
VersionInfoVersion={#AppVersion}
DefaultDirName={autopf}\{#AppName}
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
OutputDir=..\dist
OutputBaseFilename=WinIsland-{#AppVersion}-Setup
SetupIconFile=..\WinIsland\logo.ico
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
; Require Windows 10 2004+
MinVersion=10.0.19041
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
; Require elevation (writes to Program Files)
PrivilegesRequired=admin
PrivilegesRequiredOverridesAllowed=dialog
UninstallDisplayIcon={app}\{#AppExeName}
; Close a running WinIsland (files are in use) and don't restart it from here;
; the [Run] entry below relaunches the new version.
CloseApplications=force
RestartApplications=no
; The startup entry intentionally goes to HKCU (see [Registry]).
UsedUserAreasWarning=no

[Languages]
Name: "portuguese"; MessagesFile: "compiler:Languages\BrazilianPortuguese.isl"
Name: "english";    MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "startup";     Description: "{cm:AutoStartProgram,{#AppName}}"; GroupDescription: "{cm:AdditionalIcons}"
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}";           GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "{#BuildDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[InstallDelete]
; Remove files from older versions that no longer ship (stale DLLs).
Type: filesandordirs; Name: "{app}\*.dll"

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\{#AppExeName}"
Name: "{autodesktop}\{#AppName}";  Filename: "{app}\{#AppExeName}"; Tasks: desktopicon

[Registry]
; Same per-user Run key the app's "Start with Windows" switch manages, so the
; two always agree (the app can't edit the machine-wide key without admin).
Root: HKCU; Subkey: "SOFTWARE\Microsoft\Windows\CurrentVersion\Run"; \
  ValueType: string; ValueName: "{#AppName}"; \
  ValueData: """{app}\{#AppExeName}"""; \
  Flags: uninsdeletevalue; Tasks: startup
; Clean up the machine-wide entry written by installers before 1.1.0.
Root: HKLM; Subkey: "SOFTWARE\Microsoft\Windows\CurrentVersion\Run"; \
  ValueName: "{#AppName}"; Flags: deletevalue dontcreatekey

[Run]
; Relaunch after install, as the signed-in user (not elevated). Also runs after
; a silent in-app update (no skipifsilent) so the updated app comes back.
Filename: "{app}\{#AppExeName}"; Description: "{cm:LaunchProgram,{#AppName}}"; \
  Flags: nowait postinstall runasoriginaluser

[UninstallRun]
; Kill the running instance before uninstalling so files aren't locked.
Filename: "taskkill.exe"; Parameters: "/f /im {#AppExeName}"; \
  Flags: runhidden skipifdoesntexist; RunOnceId: "KillApp"
