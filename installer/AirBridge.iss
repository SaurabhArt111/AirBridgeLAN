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
#define AppVer  "1.1.0"
#define PS "{sys}\WindowsPowerShell\v1.0\powershell.exe"
#define Integration "-NoProfile -ExecutionPolicy Bypass -File """"{app}\AirBridge-Integration.ps1"""" -Action "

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
; Ask to quit AirBridge first (it may be hidden in the notification area), so it can put the network settings back itself.
AppMutex=Global\AirBridgeLAN.SingleInstance
CloseApplications=yes
; Explorer may have the menu DLL loaded: never offer to close Explorer for that.
CloseApplicationsFilter=*.exe
RestartApplications=no

[Tasks]
Name: "desktopicon"; Description: "Create a &desktop shortcut"; GroupDescription: "Shortcuts:"
Name: "contextmenu"; Description: "Add ""Send with &AirBridge"" to the right-click menu of files and folders"; GroupDescription: "Quick sending:"
Name: "autostart"; Description: "&Start with Windows, hidden in the notification area (Transfer Mode stays off)"; GroupDescription: "Quick sending:"; Flags: unchecked

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Excludes: "AirBridge.ShellExt.dll"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#SourceDir}\AirBridge.ShellExt.dll"; DestDir: "{app}"; Flags: ignoreversion restartreplace uninsrestartdelete skipifsourcedoesntexist

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\{#AppExe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon

[Run]
Filename: "{#PS}"; Parameters: "{#Integration}InstallMenu"; Flags: runhidden waituntilterminated; StatusMsg: "Adding the right-click menu entry..."; Tasks: contextmenu
Filename: "{#PS}"; Parameters: "{#Integration}RemoveMenu"; Flags: runhidden waituntilterminated; Tasks: not contextmenu
Filename: "{#PS}"; Parameters: "{#Integration}EnableAutoStart"; Flags: runhidden waituntilterminated; StatusMsg: "Setting up start with Windows..."; Tasks: autostart
Filename: "{#PS}"; Parameters: "{#Integration}DisableAutoStart"; Flags: runhidden waituntilterminated; Tasks: not autostart
; shellexec so Windows shows the normal UAC prompt (the app requires administrator rights)
Filename: "{app}\{#AppExe}"; Description: "Start {#AppName}"; Flags: nowait postinstall skipifsilent shellexec

[UninstallRun]
Filename: "{#PS}"; Parameters: "{#Integration}RemoveAll"; Flags: runhidden waituntilterminated; RunOnceId: "AirBridgeIntegration"
