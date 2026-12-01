#Requires -Version 5.1
param([string]$InstallDirectory = (Join-Path $env:LOCALAPPDATA 'Programs/herdr-codebuddy'),
      [string]$AppDirectory, [switch]$Uninstall, [switch]$NoPath)
$ErrorActionPreference = 'Stop'
function Resolve-FileSystemPath([string]$Path) {
    if ([string]::IsNullOrWhiteSpace($Path)) { throw 'Path cannot be empty' }
    return $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Path)
}
$root = Resolve-FileSystemPath $InstallDirectory
$bin = Join-Path $root 'bin'
$receipt = Join-Path $root 'installation.json'
if (!$AppDirectory) { $AppDirectory = $env:HERDR_APP_HOME }
if (!$AppDirectory) {
    $config = $env:XDG_CONFIG_HOME
    if (!$config) { $config = Join-Path $env:USERPROFILE '.config' }
    $AppDirectory = Join-Path $config 'herdr-app'
}
$AppDirectory = Resolve-FileSystemPath $AppDirectory
$payload = @('bin/herdr-codebuddy.exe','bin/herdr-bridge.exe','plugin/bin/herdr-event.exe',
    'plugin/hooks/register.ts','plugin/hooks/hooks.json','plugin/.codebuddy-plugin/plugin.json',
    'plugin/.codebuddy-plugin/compatibility.json','bin/herdr-codebuddy-app.exe',
    'install.ps1','register-app.ps1','integration/programs.json','uninstall.ps1')
$front = @('herdr-codebuddy.exe','herdr-codebuddy-app.exe')
function AtomicText($File, $Text) {
    $tmp = $File + '.' + [guid]::NewGuid().ToString('N') + '.tmp'
    try {
        [IO.File]::WriteAllText($tmp,$Text)
        if ([IO.File]::Exists($File)) {
            [IO.File]::Replace($tmp,$File,$tmp + '.bak')
            [IO.File]::Delete($tmp + '.bak')
        } else { [IO.File]::Move($tmp,$File) }
    } finally { [IO.File]::Delete($tmp) }
}
function Save-Receipt {
    AtomicText $receipt (ConvertTo-Json -InputObject $record -Depth 8)
}
function Update-UserPath([bool]$Remove) {
    $base = [Microsoft.Win32.RegistryKey]::OpenBaseKey(
        [Microsoft.Win32.RegistryHive]::CurrentUser, [Microsoft.Win32.RegistryView]::Default)
    try {
        $key = $base.OpenSubKey('Environment', $true)
        if ($null -eq $key) { throw 'Unable to open the user environment registry key' }
        try {
            $path = $key.GetValue('Path', '', [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames)
            try { $kind = $key.GetValueKind('Path') } catch [ArgumentException] {
                $kind = [Microsoft.Win32.RegistryValueKind]::String
            }
            $parts = @(([string]$path) -split ';' | Where-Object { $_ })
            $changed = $false
            $next = $parts
            if ($Remove) {
                if ($record.pathAdded -and $parts -contains $bin) {
                    $next = @($parts | Where-Object { $_ -ne $bin })
                    $changed = $true
                }
            } elseif (!$NoPath -and $parts -notcontains $bin) {
                $record.pathAdded = $true
                $next = @($parts + $bin)
                $changed = $true
            }
            if ($changed) { $key.SetValue('Path', ($next -join ';'), $kind) }
        } finally { $key.Close() }
    } finally { $base.Close() }
    if (!$Remove -and $record.pathAdded) { Save-Receipt }
}
if ($Uninstall -and ![IO.File]::Exists($receipt)) { return }
[void][IO.Directory]::CreateDirectory($root)
$mutex = New-Object Threading.Mutex($false,'Local\herdr-codebuddy-install')
$lease = $null
try {
    try { [void]$mutex.WaitOne() } catch [Threading.AbandonedMutexException] {}
    $existing = [IO.File]::Exists($receipt)
    if ($existing) {
        $record = ConvertFrom-Json -InputObject ([IO.File]::ReadAllText($receipt))
        if ($record.product -ne 'herdr-codebuddy' -or $record.root -ne $root) { throw "Invalid receipt $receipt" }
        if ($Uninstall) { $AppDirectory = $record.app }
        elseif ($record.app -ne $AppDirectory) { throw "Already registered for $($record.app)" }
    } else {
        foreach ($name in $front + 'current.txt' + 'install.lock') {
            if (Test-Path -LiteralPath (Join-Path $bin $name)) { throw "Existing unmanaged entry $bin/$name" }
        }
        if (Test-Path -LiteralPath (Join-Path $root 'uninstall.ps1')) { throw 'Existing unmanaged uninstall.ps1' }
        $record = [pscustomobject]@{ product='herdr-codebuddy'; root=$root; app=$AppDirectory; keys=@()
            versions=@(); pathAdded=$false; usePath=(!$NoPath); entryHash=$null; migrated=$false; entries=@{}
            legacyExecutable=(Join-Path $PSScriptRoot 'bin/herdr-codebuddy.exe') }
    }
    if ($Uninstall) {
        $lockFile = Join-Path $bin 'install.lock'
        if ([IO.File]::Exists($lockFile)) {
            try { $lease = [IO.File]::Open($lockFile,'Open','ReadWrite','None') }
            catch [IO.IOException] { throw 'An installed CodeBuddy entry is active. Close it before uninstalling.' }
        }
        # Check versioned processes as well, in case the stable entry was killed.
        foreach ($version in $record.versions) {
            if ($version.id -notmatch '^[0-9a-f]{64}$') { throw 'Invalid version in receipt' }
            foreach ($relative in $payload -like '*.exe') {
                $file = Join-Path (Join-Path (Join-Path $root 'versions') $version.id) $relative
                if ([IO.File]::Exists($file)) {
                    try { [IO.File]::Open($file,'Open','ReadWrite','None').Dispose() }
                    catch [System.IO.IOException] { throw 'An installed CodeBuddy version is still running. Close CodeBuddy before uninstalling.' }
                    catch [System.UnauthorizedAccessException] { throw 'An installed CodeBuddy version is still running. Close CodeBuddy before uninstalling.' }
                }
            }
        }
        if ($record.keys.Count) {
            $managed = if ($record.entries) { ConvertTo-Json -InputObject $record.entries -Compress -Depth 20 } else { $null }
            & (Join-Path $PSScriptRoot 'register-app.ps1') -Unregister -Keys $record.keys -BinDirectory $bin -AppDirectory $AppDirectory -UsePath:([bool]$record.usePath) -LegacyExecutable $record.legacyExecutable -RestoreLegacy:([bool]$record.migrated) -ManagedEntriesJson $managed
        }
        Update-UserPath $true
        foreach ($version in $record.versions) {
            if ($version.id -notmatch '^[0-9a-f]{64}$') { throw 'Invalid version in receipt' }
            $dir = Join-Path (Join-Path $root 'versions') $version.id
            foreach ($relative in $payload) {
                $file = Join-Path $dir $relative
                if ([IO.File]::Exists($file) -and (Get-FileHash -LiteralPath $file).Hash -eq $version.hashes.$relative) {
                    [IO.File]::Delete($file)
                }
            }
        }
        foreach ($name in $front) {
            $file = Join-Path $bin $name
            if ([IO.File]::Exists($file) -and (Get-FileHash -LiteralPath $file).Hash -eq $record.entryHash) {
                [IO.File]::Delete($file)
            }
        }
        $pointer = Join-Path $bin 'current.txt'
        if ([IO.File]::Exists($pointer) -and $record.versions.id -contains ([IO.File]::ReadAllText($pointer)).Trim()) {
            [IO.File]::Delete($pointer)
        }
        $uninstaller = Join-Path $root 'uninstall.ps1'
        if ([IO.File]::Exists($uninstaller) -and $record.uninstallHash -eq (Get-FileHash -LiteralPath $uninstaller).Hash) {
            [IO.File]::Delete($uninstaller)
        }
        if ($lease) { $lease.Dispose(); [IO.File]::Delete($lockFile) }
        [IO.File]::Delete($receipt)
        return
    }
    if (!(Test-Path -LiteralPath (Join-Path $PSScriptRoot 'bin/herdr-codebuddy-app.exe'))) { & (Join-Path $PSScriptRoot 'build.ps1') }
    $hashes = [ordered]@{}
    foreach ($relative in $payload) { $hashes[$relative] = (Get-FileHash -LiteralPath (Join-Path $PSScriptRoot $relative)).Hash }
    $sha = [Security.Cryptography.SHA256]::Create()
    try { $version = [BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::ASCII.GetBytes(($hashes.Values -join '')))).Replace('-','').ToLowerInvariant() }
    finally { $sha.Dispose() }
    $dir = Join-Path (Join-Path $root 'versions') $version
    if ($record.versions.id -notcontains $version) {
        $record.versions = @($record.versions) + [pscustomobject]@{id=$version; hashes=$hashes}
        Save-Receipt
    }
    foreach ($relative in $payload) {
        $file = Join-Path $dir $relative
        [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($file))
        if (![IO.File]::Exists($file)) { [IO.File]::Copy((Join-Path $PSScriptRoot $relative), $file) }
        if ((Get-FileHash -LiteralPath $file).Hash -ne $hashes[$relative]) { throw "Version verification failed for $file" }
    }
    [void][IO.Directory]::CreateDirectory($bin)
    $lockFile = Join-Path $bin 'install.lock'
    if (![IO.File]::Exists($lockFile)) { [IO.File]::Create($lockFile).Dispose() }
    $uninstaller = Join-Path $root 'uninstall.ps1'
    if (!$record.uninstallHash) {
        $record | Add-Member -Force -NotePropertyName uninstallHash -NotePropertyValue $hashes['uninstall.ps1']
        Save-Receipt
    }
    if (![IO.File]::Exists($uninstaller)) { [IO.File]::Copy((Join-Path $dir 'uninstall.ps1'), $uninstaller) }
    if ((Get-FileHash -LiteralPath $uninstaller).Hash -ne $record.uninstallHash) { throw "Modified $uninstaller" }
    $dispatch = Join-Path $PSScriptRoot 'bin/herdr-codebuddy-app.exe'
    $dispatchHash = (Get-FileHash -LiteralPath $dispatch).Hash
    if (!$record.entryHash) { $record.entryHash = $dispatchHash; Save-Receipt }
    foreach ($name in $front) {
        $file = Join-Path $bin $name
        if (![IO.File]::Exists($file)) {
            [IO.File]::Copy($dispatch,$file)
            if ($record.entryHash -ne $dispatchHash) { $record.entryHash = $dispatchHash; Save-Receipt }
        } elseif ((Get-FileHash -LiteralPath $file).Hash -ne $record.entryHash) {
            throw "Unexpected entry in $file"
        }
    }
    $register = Join-Path $PSScriptRoot 'register-app.ps1'
    $entries = (ConvertFrom-Json -InputObject ([IO.File]::ReadAllText(
        (Join-Path $PSScriptRoot 'integration/programs.json')))).programs
    $argsRegister = @{ AppDirectory=$AppDirectory; BinDirectory=$bin; UsePath=[bool]$record.usePath
        LegacyExecutable=$record.legacyExecutable; ManagedEntriesJson=if ($record.entries) {
            ConvertTo-Json -InputObject $record.entries -Compress -Depth 20 } else { $null } }
    $plan = & $register @argsRegister -Plan
    $record.keys = @(@($record.keys) + @($plan.keys) | Select-Object -Unique)
    if ($plan.migrated) { $record.migrated = $true }
    $newEntries = @{}
    foreach ($key in @('codebuddy','codebuddy-resume')) {
        $entry = $entries.PSObject.Properties[$key].Value
        $entry.run[0] = if ($record.usePath) { 'herdr-codebuddy-app.exe' } else { $exe }
        $newEntries[$key] = $entry
    }
    $record.entries = $newEntries
    Save-Receipt
    $null = & $register @argsRegister
    AtomicText (Join-Path $bin 'current.txt') $version
    Update-UserPath $false
    Write-Output "Installed $bin"
} finally { if ($lease) { $lease.Dispose() }; $mutex.ReleaseMutex(); $mutex.Dispose() }
