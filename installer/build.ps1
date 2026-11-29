# Builds dist\GigaChat-Setup.exe with the .NET Framework compiler that ships
# with Windows. No SDK, no NuGet, no network.
$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $PSScriptRoot
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $csc)) {
    $csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319\csc.exe'
}
if (-not (Test-Path $csc)) { throw 'csc.exe not found. Install .NET Framework 4.x.' }

$out = Join-Path $root 'GigaChat-Setup.exe'
New-Item -ItemType Directory -Force -Path (Split-Path $out) | Out-Null

$arguments = @(
    '/nologo'
    '/target:exe'
    '/platform:anycpu'
    '/optimize+'
    '/warn:4'
    "/out:$out"
    "/resource:$PSScriptRoot\resources\gigachat-index.ts,GigaChat.IndexTs"
    "/resource:$PSScriptRoot\resources\russian-trusted-ca.pem,GigaChat.CaPem"
    '/reference:System.dll'
    '/reference:System.Core.dll'
    '/reference:System.Security.dll'
    '/reference:System.Web.Extensions.dll'
    (Join-Path $PSScriptRoot 'Installer.cs')
)

Write-Host "Compiling $out"
& $csc $arguments
if ($LASTEXITCODE -ne 0) { throw "csc failed with exit code $LASTEXITCODE" }

$size = [math]::Round((Get-Item $out).Length / 1KB, 1)
Write-Host "Built $out ($size KB)"
