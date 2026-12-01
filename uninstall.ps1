#Requires -Version 5.1
$ErrorActionPreference = 'Stop'
$receiptPath = Join-Path $PSScriptRoot 'installation.json'
if (![IO.File]::Exists($receiptPath)) { throw 'Installation receipt is missing. Nothing can be safely uninstalled.' }
$receipt = ConvertFrom-Json -InputObject ([IO.File]::ReadAllText($receiptPath))
$installer = $null
foreach ($version in @($receipt.versions)) {
    if ($version.id -notmatch '^[0-9a-f]{64}$') { continue }
    $candidate = Join-Path $PSScriptRoot "versions/$($version.id)/install.ps1"
    if ([IO.File]::Exists($candidate)) { $installer = $candidate; break }
}
if (!$installer) { throw 'No installed version contains the uninstaller implementation.' }
& $installer -InstallDirectory $PSScriptRoot -Uninstall
exit $LASTEXITCODE
