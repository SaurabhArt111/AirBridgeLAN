# AirBridge LAN - Windows integration. Installed next to AirBridge.exe; used by Setup.exe and by the elevated helper (Settings > Quick sending).
#
#   powershell -NoProfile -ExecutionPolicy Bypass -File AirBridge-Integration.ps1 -Action InstallMenu
#
#   InstallMenu / RemoveMenu            "Send with AirBridge" in the File Explorer right-click menu
#   Status                              prints  menu=modern|classic|none  (needs no administrator rights)
#   RemoveOldAutoStart                  deletes the elevated "start with Windows" task of version 1.1
#   RemoveAll                           used by the uninstaller
#
# Start with Windows is not done here: AirBridge sets it for the signed-in user, without administrator rights.
# Changing the menu needs administrator rights. What InstallMenu changes, and RemoveMenu undoes:
#   * HKLM\Software\Classes : the COM class and the verb for files and folders (classic menu / "Show more options" / Windows 10)
#   * Windows 11 only: registers ShellMenu\AirBridge.ShellMenu.msix (an identity-only package, no program files) and, so that Windows
#     accepts it, adds its self-signed certificate to "Local Computer > Trusted People". That store only allows app packages signed
#     with this one key to be installed; it does not make Windows trust websites or programs signed with it.
param(
    [Parameter(Mandatory)]
    [ValidateSet('InstallMenu', 'RemoveMenu', 'RemoveOldAutoStart', 'Status', 'RemoveAll')]
    [string]$Action
)
$ErrorActionPreference = 'Stop'

$Dir      = $PSScriptRoot
$Exe      = Join-Path $Dir 'AirBridge.exe'
$Dll      = Join-Path $Dir 'AirBridge.ShellExt.dll'
$Msix     = Join-Path $Dir 'ShellMenu\AirBridge.ShellMenu.msix'
$Cer      = Join-Path $Dir 'ShellMenu\AirBridge.ShellMenu.cer'
$Package  = 'AirBridgeLAN.ShellMenu'
$Clsid    = '{6E1D9A52-3B7C-4C0E-9F4A-5D2C81B7E6A3}'
$ClsidKey = "Software\Classes\CLSID\$Clsid"
$Plain    = '{6E1D9A52-3B7C-4C0E-9F4A-5D2C81B7E6A4}'       # the same without the list of devices, for the classic menu
$PlainKey = "Software\Classes\CLSID\$Plain"
$Verbs    = 'Software\Classes\*\shell\AirBridge', 'Software\Classes\Directory\shell\AirBridge'
$Task     = 'AirBridge LAN (start with Windows)'
$Machine  = [Microsoft.Win32.Registry]::LocalMachine
$User     = [Microsoft.Win32.Registry]::CurrentUser

function Update-Explorer {
    # Tell Explorer that menu registrations changed (SHCNE_ASSOCCHANGED).
    Add-Type -Namespace AirBridge -Name Shell -MemberDefinition '[DllImport("shell32.dll")] public static extern void SHChangeNotify(int e, uint f, IntPtr a, IntPtr b);'
    [AirBridge.Shell]::SHChangeNotify(0x08000000, 0, [IntPtr]::Zero, [IntPtr]::Zero)
}

function Remove-Menu {
    Get-AppxPackage -Name $Package | Remove-AppxPackage -ErrorAction SilentlyContinue
    if (Test-Path -LiteralPath $Cer) {
        $thumb = (New-Object System.Security.Cryptography.X509Certificates.X509Certificate2 $Cer).Thumbprint
        Remove-Item -LiteralPath "Cert:\LocalMachine\TrustedPeople\$thumb" -ErrorAction SilentlyContinue
    }
    foreach ($k in $Verbs) { $Machine.DeleteSubKeyTree($k, $false) }
    $Machine.DeleteSubKeyTree($ClsidKey, $false)
    $Machine.DeleteSubKeyTree($PlainKey, $false)
    # Left behind by the older Register-ContextMenu.ps1 (it would show a second entry that asks for UAC every time).
    foreach ($k in $Verbs) { $User.DeleteSubKeyTree($k, $false) }
    Remove-Item -LiteralPath (Join-Path ([Environment]::GetFolderPath('SendTo')) 'AirBridge LAN.lnk') -ErrorAction SilentlyContinue
}

function Install-Menu {
    if (-not (Test-Path -LiteralPath $Dll)) { throw "AirBridge.ShellExt.dll is missing in $Dir. Build it with Publish-AirBridge.bat." }
    Remove-Menu

    # Classic menu: Windows 10, and "Show more options" on Windows 11.
    $c = $Machine.CreateSubKey($PlainKey); $c.SetValue('', 'AirBridge LAN right-click menu')
    $i = $c.CreateSubKey('InprocServer32'); $i.SetValue('', $Dll); $i.SetValue('ThreadingModel', 'Apartment')
    foreach ($k in $Verbs) {
        $v = $Machine.CreateSubKey($k)
        $v.SetValue('', 'Send with AirBridge'); $v.SetValue('Icon', "$Exe,0"); $v.SetValue('MultiSelectModel', 'Player')
        $v.SetValue('ExplorerCommandHandler', $Plain)
    }

    # New Windows 11 menu ("App extensions").
    if ([Environment]::OSVersion.Version.Build -ge 22000 -and (Test-Path -LiteralPath $Msix) -and (Test-Path -LiteralPath $Cer)) {
        try {
            Import-Certificate -FilePath $Cer -CertStoreLocation Cert:\LocalMachine\TrustedPeople | Out-Null
            Add-AppxPackage -Path $Msix -ExternalLocation $Dir -ForceUpdateFromAnyVersion
        }
        catch { Write-Output "note=The Windows 11 menu entry could not be added ($($_.Exception.Message)). Use 'Show more options' instead." }
    }
    Update-Explorer
}

function Remove-OldAutoStart {
    Unregister-ScheduledTask -TaskName $Task -Confirm:$false -ErrorAction SilentlyContinue
}

function Write-Status {
    $menu = 'none'
    $v = $Machine.OpenSubKey($Verbs[0])
    if ($v) { $menu = 'classic'; $v.Dispose() }
    if (Get-AppxPackage -Name $Package) { $menu = 'modern' }
    Write-Output "menu=$menu"
}

try {
    switch ($Action) {
        'InstallMenu'        { Install-Menu }
        'RemoveMenu'         { Remove-Menu; Update-Explorer }
        'RemoveOldAutoStart' { Remove-OldAutoStart }
        'RemoveAll'          { Remove-Menu; Remove-OldAutoStart; Update-Explorer; exit 0 }
    }
    Write-Status
    exit 0
}
catch {
    Write-Output "error=$($_.Exception.Message)"
    exit 1
}
