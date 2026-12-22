# Usage: .\Register-ContextMenu.ps1 -Exe "C:\path\AirBridge.exe"   (add -Remove to undo)
param([string]$Exe, [switch]$Remove)
$lnk = Join-Path ([Environment]::GetFolderPath('SendTo')) 'AirBridge LAN.lnk'
$keys = 'Software\Classes\*\shell\AirBridge', 'Software\Classes\Directory\shell\AirBridge'
if ($Remove) {
    Remove-Item -LiteralPath $lnk -ErrorAction SilentlyContinue
    foreach ($k in $keys) { [Microsoft.Win32.Registry]::CurrentUser.DeleteSubKeyTree($k, $false) }
    return
}
if (-not $Exe -or -not (Test-Path -LiteralPath $Exe)) { throw 'Pass -Exe with the full path to AirBridge.exe' }
$Exe = (Resolve-Path -LiteralPath $Exe).Path
$s = (New-Object -ComObject WScript.Shell).CreateShortcut($lnk); $s.TargetPath = $Exe; $s.Save()
foreach ($k in $keys) {
    $key = [Microsoft.Win32.Registry]::CurrentUser.CreateSubKey($k)
    $key.SetValue('', 'Send with AirBridge'); $key.SetValue('Icon', $Exe); $key.SetValue('MultiSelectModel', 'Single')
    $key.CreateSubKey('command').SetValue('', "`"$Exe`" `"%1`"")
}
