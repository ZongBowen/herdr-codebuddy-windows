#Requires -Version 7.0
param([string]$AppDirectory)
$ErrorActionPreference = 'Stop'
if (!$AppDirectory) {
    $AppDirectory = $env:HERDR_APP_HOME
    if (!$AppDirectory) {
        $config = $env:XDG_CONFIG_HOME ?? (Join-Path $env:USERPROFILE '.config')
        $AppDirectory = Join-Path $config 'herdr-app'
    }
}
$exe = (Get-Item -LiteralPath (Join-Path $PSScriptRoot 'bin/herdr-codebuddy.exe')).FullName
$entry = (Get-Content -LiteralPath (Join-Path $PSScriptRoot 'integration/programs.json') -Raw |
    ConvertFrom-Json -AsHashtable).programs.codebuddy
$entry.run[0] = $exe
$file = Join-Path $AppDirectory 'programs.json'
$exists = [IO.File]::Exists($file)
$content = if ($exists) { [IO.File]::ReadAllText($file) }
$table = if ($exists) { ConvertFrom-Json -InputObject $content -AsHashtable -ErrorAction Stop } else { @{} }
if ($table -isnot [System.Collections.IDictionary]) { throw "Expected a JSON object in $file" }
if (!$table.Contains('programs')) { $table['programs'] = @{} }
if ($table.programs -isnot [System.Collections.IDictionary]) { throw "Expected programs to be an object in $file" }
if ($table.programs.Contains('codebuddy')) {
    if (($table.programs.codebuddy | ConvertTo-Json -Compress) -ceq ($entry | ConvertTo-Json -Compress)) {
        Write-Output "CodeBuddy is already registered in $file"
        return
    }
    throw "An existing CodeBuddy entry differs. Review $file before merging integration/programs.json."
}
$table.programs['codebuddy'] = $entry
[void][IO.Directory]::CreateDirectory($AppDirectory)
$temp = Join-Path $AppDirectory ("programs." + [Guid]::NewGuid().ToString('N') + '.tmp')
try {
    $json = ConvertTo-Json -InputObject $table -Depth 100 -WarningAction Stop
    [IO.File]::WriteAllText($temp, $json + [Environment]::NewLine)
    if ($exists -and [IO.File]::ReadAllText($file) -cne $content) { throw "Concurrent edit to $file" }
    [IO.File]::Move($temp, $file, $exists)
} finally {
    if ([IO.File]::Exists($temp)) { [IO.File]::Delete($temp) }
}
Write-Output "Registered CodeBuddy in $file"
