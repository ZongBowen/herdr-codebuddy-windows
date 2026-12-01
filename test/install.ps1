$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$base = Join-Path $root ('.tmp/install path-' + [guid]::NewGuid())
$dir = Join-Path $base 'package'
$app = Join-Path $base 'app'
$install = Join-Path $root 'install.ps1'
foreach ($shell in 'powershell','pwsh') {
    & $shell -NoProfile -ExecutionPolicy Bypass -File $install -InstallDirectory $dir -AppDirectory $app -NoPath
    if ($LASTEXITCODE) { throw "$shell install failed" }
}
& (Join-Path $dir 'bin/herdr-codebuddy.exe') doctor --json
if ($LASTEXITCODE) { throw 'Installed doctor failed' }
$pointer = Join-Path $dir 'bin/current.txt'
$old = [IO.File]::ReadAllText($pointer)
$release = Join-Path $base 'release'
[void][IO.Directory]::CreateDirectory($release)
$payload = Join-Path $dir "versions/$old"
Get-ChildItem -Force -LiteralPath $payload | Copy-Item -Destination $release -Recurse
$manifest = Join-Path $release 'plugin/.codebuddy-plugin/plugin.json'
$json = Get-Content -Raw -LiteralPath $manifest | ConvertFrom-Json
$json.version = '0.1.1'
[IO.File]::WriteAllText($manifest, ($json | ConvertTo-Json))
$lease = [IO.File]::Open((Join-Path $dir 'bin/install.lock'),'Open','Read','Read')
try {
    & (Join-Path $release 'install.ps1') -InstallDirectory $dir -AppDirectory $app -NoPath
    if ([IO.File]::ReadAllText($pointer) -eq $old) { throw 'Upgrade did not switch version' }
    if (!(Test-Path -LiteralPath (Join-Path $payload 'plugin/hooks/register.ts'))) { throw 'Active version removed' }
    try { & (Join-Path $dir 'uninstall.ps1'); throw 'Uninstall accepted active lease' }
    catch { if ($_.Exception.Message -notlike '*entry is active*') { throw } }
} finally { $lease.Dispose() }
$file = Join-Path $app 'programs.json'
$table = Get-Content -Raw $file | ConvertFrom-Json
$table.programs.codebuddy.name = 'Custom CodeBuddy'
[IO.File]::WriteAllText($file, ($table | ConvertTo-Json -Depth 10))
& powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $dir 'uninstall.ps1')
if ($LASTEXITCODE) { throw 'Uninstall failed' }
$table = Get-Content -Raw $file | ConvertFrom-Json
if ($table.programs.codebuddy.name -ne 'Custom CodeBuddy' -or $table.programs.'codebuddy-resume') { throw 'Config ownership' }
if (Test-Path (Join-Path $dir 'bin/herdr-codebuddy.exe')) { throw 'Entry still installed' }
$relative = Join-Path $base 'relative-package'
$relativeApp = Join-Path $base 'relative-app'
Push-Location $base
try {
    & $install -InstallDirectory '.\relative-package' -AppDirectory '.\relative-app' -NoPath
    if (!(Test-Path (Join-Path $relative 'installation.json'))) { throw 'Relative install path was not resolved from PowerShell location' }
} finally { Pop-Location }
& (Join-Path $relative 'uninstall.ps1')
$failed = Join-Path $base 'failed'
$failedApp = Join-Path $base 'failed-app'
[void][IO.Directory]::CreateDirectory($failedApp)
$custom = @{programs=@{codebuddy=@{name='User CodeBuddy'; icon='icons/agent.svg'; run=@('custom','run')}}}
[IO.File]::WriteAllText((Join-Path $failedApp 'programs.json'), ($custom | ConvertTo-Json -Depth 10))
try {
    & $install -InstallDirectory $failed -AppDirectory $failedApp -NoPath
    throw 'Conflicting first install unexpectedly succeeded'
} catch {}
if (!(Test-Path (Join-Path $failed 'uninstall.ps1'))) { throw 'Failed install left no recovery entry' }
& (Join-Path $failed 'uninstall.ps1')
if (Test-Path (Join-Path $failed 'installation.json')) { throw 'Failed install was not recoverable' }
$legacy = [ordered]@{ name='CodeBuddy'; icon='icons/agent.svg'; run=@((Join-Path $root 'bin/herdr-codebuddy.exe'),'run')
    match=@('herdr-codebuddy','cbc'); tint=$true }
[IO.File]::WriteAllText($file, (@{programs=@{codebuddy=$legacy}} | ConvertTo-Json -Depth 10))
& $install -InstallDirectory $dir -AppDirectory $app -NoPath
$migrated = (Get-Content -Raw $file | ConvertFrom-Json).programs.codebuddy
if ($migrated.run[0] -ne (Join-Path $dir 'bin/herdr-codebuddy-app.exe')) { throw 'Legacy migration failed' }
& (Join-Path $dir 'uninstall.ps1')
$restored = (Get-Content -Raw $file | ConvertFrom-Json).programs.codebuddy
if ($restored.run[0] -ne $legacy.run[0] -or $restored.match.Count -ne 2) { throw 'Legacy rollback failed' }
