$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
Push-Location $root
try {
    & .\build.ps1
    $compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
    [void](New-Item -ItemType Directory -Force .tmp)
    & $compiler /nologo /platform:x64 /main:BridgeTests /r:System.Web.Extensions.dll /out:.tmp\bridge-tests.exe native\Wire.cs native\Diagnostics.cs native\Launcher.cs native\Server.cs native\Status.cs native\BridgeHost.cs test\BridgeTests.cs
    if ($LASTEXITCODE -ne 0) { throw 'Test compilation failed' }
    & .\.tmp\bridge-tests.exe
    if ($LASTEXITCODE -ne 0) { throw 'Bridge tests failed' }
    & .\bin\herdr-codebuddy.exe run unexpected 2>$null
    if ($LASTEXITCODE -ne 2) { throw 'Invalid argv accepted' }
    exit 0
} finally { Pop-Location }
