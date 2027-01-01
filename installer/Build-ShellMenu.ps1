# Builds ShellMenu\AirBridge.ShellMenu.msix (identity-only package) + .cer into the publish folder. Called by Publish-AirBridge.bat.
# Signing uses a self-signed certificate that is created once on THIS PC. Its private key is marked non-exportable and never leaves it;
# only the public .cer goes into Setup.exe.
param([Parameter(Mandatory)][string]$PublishDir, [ValidateSet('x64', 'ARM64')][string]$Arch = 'x64')
$ErrorActionPreference = 'Stop'

function Find-SdkTool([string]$name) {
    $nuget = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { Join-Path $env:USERPROFILE '.nuget\packages' }
    $roots = (Join-Path $nuget 'microsoft.windows.sdk.buildtools'), (Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\bin')
    foreach ($r in $roots) {
        if (-not (Test-Path -LiteralPath $r)) { continue }
        $hit = Get-ChildItem -LiteralPath $r -Recurse -Filter $name -ErrorAction SilentlyContinue |
            Where-Object { $_.Directory.Name -eq 'x64' } | Sort-Object FullName | Select-Object -Last 1
        if ($hit) { return $hit.FullName }
    }
    throw "$name was not found (Windows SDK build tools)."
}

try {
    $makeappx = Find-SdkTool 'makeappx.exe'
    $signtool = Find-SdkTool 'signtool.exe'

    $subject = 'CN=AirBridge LAN (self-signed)'      # must equal Publisher in AppxManifest.xml and in ShellExt.manifest
    $cert = Get-ChildItem Cert:\CurrentUser\My -CodeSigningCert |
        Where-Object { $_.Subject -eq $subject -and $_.HasPrivateKey -and $_.NotAfter -gt (Get-Date).AddMonths(6) } |
        Sort-Object NotAfter | Select-Object -Last 1
    if (-not $cert) {
        $cert = New-SelfSignedCertificate -Type Custom -Subject $subject -FriendlyName 'AirBridge LAN right-click menu' `
            -KeyUsage DigitalSignature -KeyExportPolicy NonExportable -CertStoreLocation Cert:\CurrentUser\My -NotAfter (Get-Date).AddYears(5) `
            -TextExtension @('2.5.29.37={text}1.3.6.1.5.5.7.3.3', '2.5.29.19={text}')
    }

    $out = Join-Path $PublishDir 'ShellMenu'
    $tmp = Join-Path ([IO.Path]::GetTempPath()) ('airbridge-menu-' + [Guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Force -Path $out, $tmp | Out-Null
    try {
        Copy-Item -Path (Join-Path $PSScriptRoot 'ShellMenu\*') -Destination $tmp -Recurse
        $now = Get-Date                               # every build gets a higher version, so an upgrade is always accepted
        $version = '1.6.{0}.{1}' -f [int]($now.Date - [datetime]'2026-01-01').TotalDays, ($now.Hour * 60 + $now.Minute)
        $m = Join-Path $tmp 'AppxManifest.xml'
        $xml = [IO.File]::ReadAllText($m).Replace('__VERSION__', $version).Replace('__ARCH__', $Arch.ToLowerInvariant())
        [IO.File]::WriteAllText($m, $xml, (New-Object Text.UTF8Encoding $false))

        # Windows reads the pictures of such a package from the install folder, not from the package: without this copy the icon in Share is empty.
        New-Item -ItemType Directory -Force -Path (Join-Path $PublishDir 'Assets') | Out-Null
        Copy-Item -Path (Join-Path $PSScriptRoot 'ShellMenu\Assets\*') -Destination (Join-Path $PublishDir 'Assets') -Force

        $msix = Join-Path $out 'AirBridge.ShellMenu.msix'
        & $makeappx pack /o /nv /d $tmp /p $msix | Out-Null       # /nv: the exe and dll live in the install folder, not in the package
        if ($LASTEXITCODE -ne 0) { throw "makeappx failed ($LASTEXITCODE)." }
        & $signtool sign /q /fd SHA256 /sha1 $cert.Thumbprint $msix
        if ($LASTEXITCODE -ne 0) { throw "signtool failed ($LASTEXITCODE)." }
        Export-Certificate -Cert $cert -FilePath (Join-Path $out 'AirBridge.ShellMenu.cer') | Out-Null
    }
    finally { Remove-Item -LiteralPath $tmp -Recurse -Force -ErrorAction SilentlyContinue }
    Write-Output "      Right-click menu and Share package $version"
    exit 0
}
catch { Write-Output "      [WARNING] $($_.Exception.Message)"; exit 1 }
