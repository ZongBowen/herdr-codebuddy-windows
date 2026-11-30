#Requires -Version 5.1
param([string]$AppDirectory, [string]$BinDirectory = (Join-Path $PSScriptRoot 'bin'), [switch]$UsePath,
      [switch]$Unregister, [string[]]$Keys = @('codebuddy', 'codebuddy-resume'), [switch]$Plan,
      [string]$LegacyExecutable = (Join-Path $PSScriptRoot 'bin/herdr-codebuddy.exe'), [switch]$RestoreLegacy)
$ErrorActionPreference = 'Stop'
if (!$AppDirectory) { $AppDirectory = $env:HERDR_APP_HOME }
if (!$AppDirectory) {
    $config = $env:XDG_CONFIG_HOME
    if (!$config) { $config = Join-Path $env:USERPROFILE '.config' }
    $AppDirectory = Join-Path $config 'herdr-app'
}
function Read-Table([string]$Json) {
    if ($PSVersionTable.PSVersion.Major -ge 6) { return ConvertFrom-Json -InputObject $Json -AsHashtable }
    Add-Type -AssemblyName System.Web.Extensions
    return (New-Object System.Web.Script.Serialization.JavaScriptSerializer).DeserializeObject($Json)
}
function SameEntry($Old, $Expected) {
    if ($Old -isnot [System.Collections.IDictionary] -or $Old.Count -ne $Expected.Count) { return $false }
    foreach ($field in $Expected.Keys) {
        if ((ConvertTo-Json -InputObject $Old[$field] -Compress) -cne
            (ConvertTo-Json -InputObject $Expected[$field] -Compress)) { return $false }
    }
    return $true
}
$exe = [IO.Path]::GetFullPath((Join-Path $BinDirectory 'herdr-codebuddy-app.exe'))
if (!$Unregister -and ![IO.File]::Exists($exe)) { throw "Build or install $exe first" }
$entries = (Read-Table ([IO.File]::ReadAllText((Join-Path $PSScriptRoot 'integration/programs.json')))).programs
$file = Join-Path $AppDirectory 'programs.json'
$exists = [IO.File]::Exists($file)
$content = if ($exists) { [IO.File]::ReadAllText($file) }
$table = if ($exists) { Read-Table $content } else { @{} }
if ($table -isnot [System.Collections.IDictionary]) { throw "Expected a JSON object in $file" }
if ($null -eq $table['programs']) { $table['programs'] = @{} }
if ($table.programs -isnot [System.Collections.IDictionary]) { throw "Expected programs object in $file" }
$changed = @()
$legacy = @{ name='CodeBuddy'; icon='icons/agent.svg'; run=@($LegacyExecutable,'run')
    match=@('herdr-codebuddy','cbc'); tint=$true }
$migrated = $false
foreach ($key in $Keys) {
    $entry = $entries[$key]
    $entry.run[0] = if ($UsePath) { 'herdr-codebuddy-app.exe' } else { $exe }
    $old = $table.programs[$key]
    if ($null -ne $old) {
        if (!(SameEntry $old $entry)) {
            if (!$Unregister -and $key -eq 'codebuddy' -and (SameEntry $old $legacy)) {
                $table.programs[$key] = $entry
                $changed += $key
                $migrated = $true
                continue
            }
            if ($Unregister) { Write-Warning "Preserved customized $key in $file"; continue }
            throw "Conflicting $key in $file"
        }
        if (!$Unregister) { continue }
        if ($RestoreLegacy -and $key -eq 'codebuddy') { $table.programs[$key] = $legacy }
        else { [void]$table.programs.Remove($key) }
    } elseif ($Unregister) { continue }
    else { $table.programs[$key] = $entry }
    $changed += $key
}
if ($Plan) { return [pscustomobject]@{ keys=$changed; migrated=$migrated } }
if ($changed.Count) {
    [void][IO.Directory]::CreateDirectory($AppDirectory)
    $temp = Join-Path $AppDirectory ([Guid]::NewGuid().ToString('N') + '.tmp')
    try {
        $json = ConvertTo-Json -InputObject $table -Depth 100 -WarningAction Stop
        [IO.File]::WriteAllText($temp, $json + [Environment]::NewLine)
        if ($exists) {
            if ([IO.File]::ReadAllText($file) -cne $content) { throw "Concurrent edit to $file" }
            [IO.File]::Replace($temp, $file, $temp + '.bak')
            [IO.File]::Delete($temp + '.bak')
        } else { [IO.File]::Move($temp, $file) }
    } finally { [IO.File]::Delete($temp) }
}
$changed
