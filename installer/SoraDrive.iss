; Normal Windows Inno Setup script for Sora Drive (per-user install, no Developer Mode or MSIX needed)
#define MyAppName "Sora Drive"
#define MyAppVersion "2.1.0"
#define MyAppPublisher "Sora Drive"
#define MyAppExeName "SoraDrive.UI.exe"
#define PublishDir "..\dist\SoraDrive-win-x64"

[Setup]
AppId={{8F2C1B4E-7D3A-4E91-9A2F-5E6C1D4B8A10}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppMutex=Local\SoraDrive_UnifiedTrayApp_Mutex
CloseApplications=force
CloseApplicationsFilter=*.exe
DefaultDirName={localappdata}\Programs\{#MyAppName}
DefaultGroupName={#MyAppName}
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir=..\dist
OutputBaseFilename=SoraDriveSetup-{#MyAppVersion}
SetupIconFile=..\src\SoraDrive.UI\Assets\soradrive.ico
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
UninstallDisplayIcon={app}\{#MyAppExeName}

[Tasks]
Name: "desktopicon"; Description: "Create a &Desktop shortcut"; GroupDescription: "Additional shortcuts:"
Name: "startupicon"; Description: "Start {#MyAppName} minimized on Windows login"; GroupDescription: "Startup:"
Name: "explorer"; Description: "Pin {#MyAppName} to File Explorer sidebar and right-click menu"; GroupDescription: "Explorer Integration:"

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
; Rust sidecar engine (optional, opt-in via UseRustEngine in config; .NET engine serves when absent)
Source: "{#PublishDir}\sora-engine.exe"; DestDir: "{app}"; Flags: ignoreversion skipifsourcedoesntexist

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{group}\Uninstall {#MyAppName}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "SoraDrive"; ValueData: """{app}\{#MyAppExeName}"" --minimized"; Tasks: startupicon; Flags: uninsdeletevalue

[UninstallRun]
Filename: "{app}\{#MyAppExeName}"; Parameters: "--unregister-explorer"; Flags: runhidden; RunOnceId: "UnregisterExplorer"

[UninstallDelete]
Type: files; Name: "{localappdata}\SoraDrive\uploads.json"

[Run]
Filename: "{app}\{#MyAppExeName}"; Parameters: "--register-explorer"; Tasks: explorer; Flags: runhidden waituntilterminated
Filename: "{app}\{#MyAppExeName}"; Description: "Launch {#MyAppName}"; Flags: nowait postinstall skipifsilent
