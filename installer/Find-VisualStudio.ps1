param(
    [string]$Requires
)

$vswherePath = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
if (-not (Test-Path -LiteralPath $vswherePath)) {
    Write-Error "Visual Studio locator was not found at '$vswherePath'."
    exit 2
}

$arguments = @(
    '-latest'
    '-products'
    '*'
    '-version'
    '[18.0,)'
)

if ($Requires) {
    $arguments += '-requires'
    $arguments += $Requires.Split(' ', [StringSplitOptions]::RemoveEmptyEntries)
}

$arguments += @('-property', 'installationPath')
& $vswherePath @arguments
exit $LASTEXITCODE
