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
#define AppVer  "1.6.0"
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
; The only per-user item is the optional start-with-Windows entry, which the app sets as the original user (see [Run]).
UsedUserAreasWarning=no

[Tasks]
Name: "desktopicon"; Description: "Create a &desktop shortcut"; GroupDescription: "Shortcuts:"
Name: "firewall"; Description: "&Allow AirBridge in Windows Firewall, for local networks only (recommended: other devices then find this PC, and no permission question appears each time)"; GroupDescription: "Receiving:"
Name: "contextmenu"; Description: "Add ""Send with &AirBridge"" to the right-click menu of files and folders, and AirBridge to the Share window (Windows 11)"; GroupDescription: "Quick sending:"
Name: "autostart"; Description: "&Start with Windows, hidden in the notification area (Ctrl+Alt+B opens it)"; GroupDescription: "Quick sending:"

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Excludes: "AirBridge.ShellExt.dll"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#SourceDir}\AirBridge.ShellExt.dll"; DestDir: "{app}"; Flags: ignoreversion restartreplace uninsrestartdelete skipifsourcedoesntexist

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\{#AppExe}"; AppUserModelID: "AirBridgeLAN.App"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; AppUserModelID: "AirBridgeLAN.App"; Tasks: desktopicon

[Run]
; Setup already has administrator rights, so nobody has to be asked again later.
Filename: "{app}\{#AppExe}"; Parameters: "--firewall add"; Flags: runhidden waituntilterminated; StatusMsg: "Allowing AirBridge in Windows Firewall..."; Tasks: firewall
Filename: "{app}\{#AppExe}"; Parameters: "--firewall remove"; Flags: runhidden waituntilterminated; Tasks: not firewall
Filename: "{#PS}"; Parameters: "{#Integration}InstallMenu"; Flags: runhidden waituntilterminated; StatusMsg: "Adding the right-click menu entry..."; Tasks: contextmenu
Filename: "{#PS}"; Parameters: "{#Integration}RemoveMenu"; Flags: runhidden waituntilterminated; Tasks: not contextmenu
; Version 1.1 started itself through an elevated scheduled task: always remove that.
Filename: "{#PS}"; Parameters: "{#Integration}RemoveOldAutoStart"; Flags: runhidden waituntilterminated
; For the signed-in user, with that user's rights - not for the administrator who may have typed a password for Setup.
Filename: "{app}\{#AppExe}"; Parameters: "--autostart on"; Flags: runasoriginaluser waituntilterminated; Tasks: autostart
; "postinstall" programs start with the user's normal rights, not with Setup's.
Filename: "{app}\{#AppExe}"; Description: "Start {#AppName}"; Flags: nowait postinstall skipifsilent

[InstallDelete]
; Libraries of 1.1 that 1.2 no longer uses. The database one is not maintained any more, so do not leave it lying around.
Type: files; Name: "{app}\e_sqlcipher.dll"
Type: files; Name: "{app}\SQLitePCLRaw.batteries_v2.dll"
Type: files; Name: "{app}\SQLitePCLRaw.provider.e_sqlcipher.dll"
Type: files; Name: "{app}\Microsoft.Win32.SystemEvents.dll"

[Registry]
; Only removes the entry on uninstall; it is created by the app for the user who wants it.
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueName: "AirBridge LAN"; ValueType: none; Flags: uninsdeletevalue
; Name and icon that Windows keeps for our notifications.
Root: HKCU; Subkey: "Software\Classes\AppUserModelId\AirBridgeLAN.App"; ValueType: none; Flags: uninsdeletekey dontcreatekey

[UninstallRun]
Filename: "{app}\{#AppExe}"; Parameters: "--firewall remove"; Flags: runhidden waituntilterminated; RunOnceId: "AirBridgeFirewall"
Filename: "{#PS}"; Parameters: "{#Integration}RemoveAll"; Flags: runhidden waituntilterminated; RunOnceId: "AirBridgeIntegration"
