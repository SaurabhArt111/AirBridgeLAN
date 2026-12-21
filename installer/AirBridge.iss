; Inno Setup script - turns the 100+ file publish folder into ONE Setup.exe.
; Built by Publish-AirBridge.bat, which passes: SourceDir, OutDir, Arch (x64 / ARM64), ArchAllowed.

#ifndef SourceDir
  #error SourceDir was not defined. Build this through Publish-AirBridge.bat
#endif
#ifndef OutDir
  #define OutDir "..\dist"
#endif
#ifndef Arch
  #define Arch "x64"
#endif
#ifndef ArchAllowed
  #define ArchAllowed "x64compatible"
#endif

#define AppName "AirBridge LAN"
#define AppExe  "AirBridge.exe"
#define AppVer  "1.0.0"

[Setup]
AppId={{B7A4D9E2-58C3-4E1F-8D26-0F9A7B3C4D12}
AppName={#AppName}
AppVersion={#AppVer}
AppPublisher=AirBridge LAN
DefaultDirName={autopf}\{#AppName}
DisableProgramGroupPage=yes
OutputDir={#OutDir}
OutputBaseFilename=AirBridgeLAN-Setup-{#Arch}
SetupIconFile=..\src\AirBridge.App\Assets\AirBridge.ico
UninstallDisplayIcon={app}\{#AppExe}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
PrivilegesRequired=admin
ArchitecturesAllowed={#ArchAllowed}
ArchitecturesInstallIn64BitMode={#ArchAllowed}
CloseApplications=yes
RestartApplications=no

[Tasks]
Name: "desktopicon"; Description: "Create a &desktop shortcut"; GroupDescription: "Shortcuts:"

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\{#AppExe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon

[Run]
; shellexec so Windows shows the normal UAC prompt (the app requires administrator rights)
Filename: "{app}\{#AppExe}"; Description: "Start {#AppName}"; Flags: nowait postinstall skipifsilent shellexec
