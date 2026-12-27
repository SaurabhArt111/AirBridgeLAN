# Signs files with a code-signing certificate from your certificate store. Called by Publish-AirBridge.bat when AIRBRIDGE_SIGN is set.
param([Parameter(Mandatory)][string]$Thumbprint, [Parameter(Mandatory)][string[]]$Files, [string]$TimestampUrl = 'http://timestamp.digicert.com')
$ErrorActionPreference = 'Stop'
try {
    $cert = Get-ChildItem Cert:\CurrentUser\My, Cert:\LocalMachine\My -CodeSigningCert | Where-Object { $_.Thumbprint -eq $Thumbprint.Replace(' ', '') } | Select-Object -First 1
    if (-not $cert) { throw "No code-signing certificate with thumbprint $Thumbprint was found." }
    # "powershell -File" hands over a,b,c as one text.
    foreach ($f in ($Files -split ',')) {
        if (-not (Test-Path -LiteralPath $f)) { continue }
        $r = Set-AuthenticodeSignature -LiteralPath $f -Certificate $cert -HashAlgorithm SHA256 -TimestampServer $TimestampUrl
        if ($r.Status -ne 'Valid') { throw "$f : $($r.StatusMessage)" }
        Write-Output "      signed $(Split-Path $f -Leaf)"
    }
    exit 0
}
catch { Write-Output "      $($_.Exception.Message)"; exit 1 }
