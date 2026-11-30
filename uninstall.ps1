#Requires -Version 5.1
$ErrorActionPreference = 'Stop'
$version = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'bin/current.txt')).Trim()
if ($version -notmatch '^[0-9a-f]{64}$') { throw 'Invalid installed version' }
& (Join-Path $PSScriptRoot "versions/$version/install.ps1") -InstallDirectory $PSScriptRoot -Uninstall
