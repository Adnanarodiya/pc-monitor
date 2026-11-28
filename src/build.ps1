# Builds dist\PCMonitor.exe with the C# compiler that ships with Windows (.NET Framework 4.x).
# Usage:  powershell -ExecutionPolicy Bypass -File src\build.ps1 [-Package]
#   -Package  also creates dist\PC-Monitor.zip (exe + READ ME.txt) for sharing.
# Close PC Monitor before rebuilding, or the exe will be locked.
param([switch]$Package)
$ErrorActionPreference = 'Stop'
$src  = $PSScriptRoot
$root = Split-Path $src
$dist = Join-Path $root 'dist'
New-Item -ItemType Directory -Force $dist | Out-Null

& (Join-Path $src 'make-icon.ps1') -Out $dist | Out-Null

$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $csc)) { throw "C# compiler not found at $csc (.NET Framework 4.x is required)" }

Push-Location $src
try {
    & $csc /nologo /target:winexe /optimize+ /platform:x64 `
        "/out:$dist\PCMonitor.exe" "/win32icon:$dist\PCMonitor.ico" `
        /resource:index.html,index.html /resource:tray.png,tray.png /resource:favicon.png,favicon.png `
        /r:System.Web.Extensions.dll /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Management.dll `
        PCMonitor.cs
    if ($LASTEXITCODE -ne 0) { throw "Compile failed" }
    "Built $dist\PCMonitor.exe"
} finally { Pop-Location }

if ($Package) {
    $stage = Join-Path $dist 'PC Monitor'
    New-Item -ItemType Directory -Force $stage | Out-Null
    Copy-Item "$dist\PCMonitor.exe" $stage -Force
    Copy-Item (Join-Path $src 'READ ME.txt') $stage -Force
    $zip = Join-Path $dist 'PC-Monitor.zip'
    if (Test-Path $zip) { Remove-Item $zip }
    Compress-Archive -Path $stage -DestinationPath $zip
    Remove-Item $stage -Recurse -Force
    "Packaged $zip"
}
