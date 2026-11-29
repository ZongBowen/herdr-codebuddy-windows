$ErrorActionPreference = 'Stop'
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
Push-Location $PSScriptRoot
try {
    [void](New-Item -ItemType Directory -Force 'plugin/bin', 'bin')
    & $compiler /nologo /optimize+ /platform:x64 /r:System.Web.Extensions.dll /out:plugin\bin\herdr-event.exe native\Wire.cs native\Reporter.cs
    if ($LASTEXITCODE -ne 0) { throw 'Could not build pipe client' }
    & $compiler /nologo /optimize+ /platform:x64 /r:System.Web.Extensions.dll /out:bin\herdr-codebuddy.exe native\Wire.cs native\Launcher.cs native\Server.cs native\Status.cs
    if ($LASTEXITCODE -ne 0) { throw 'Could not build launcher' }
} finally { Pop-Location }
