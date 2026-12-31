param(
    [string]$Configuration = "Release",
    [string]$Platform = "x64"
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$proj = Join-Path $root "driver\build\SoundShareAudio\SoundShareAudio.vcxproj"

if (-not (Test-Path -LiteralPath $proj)) {
    throw "Driver tree not found. Run scripts\fetch-driver.ps1 first."
}

$kitsRoot = $null
$keys = Get-ItemProperty -Path "HKLM:\SOFTWARE\Microsoft\Windows Kits\Installed Roots" -ErrorAction SilentlyContinue
if ($keys) { $kitsRoot = $keys.KitsRoot10 }

if (-not $kitsRoot -or -not (Test-Path -LiteralPath (Join-Path $kitsRoot "build\Microsoft.WindowsDriver.props"))) {
    throw @"
Windows Driver Kit (WDK) not found.

Install it from an ADMIN PowerShell with winget (matches your installed 10.0.22621 SDK):

  winget install --id Microsoft.WindowsWDK.10.0.22621 -e --accept-source-agreements --accept-package-agreements

(or Microsoft.WindowsWDK.10.0.26100 if you build against the 26100 SDK). Then close and reopen
the terminal so the new environment is picked up, and run this script again.

Manual download: https://learn.microsoft.com/windows-hardware/drivers/download-the-wdk

The WDK provides the kernel headers, portcls.lib, stampinf, inf2cat and devcon. Without it the
driver cannot be built - there is no user-mode alternative for creating a Windows audio endpoint.
"@
}

$vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
if (-not (Test-Path -LiteralPath $vswhere)) { throw "vswhere.exe not found. Install Visual Studio with the C++ workload." }
$msbuild = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -find "MSBuild\**\Bin\MSBuild.exe" | Select-Object -First 1
if (-not $msbuild) { throw "MSBuild with C++ tools not found." }

Write-Host "Building $Platform / $Configuration with $msbuild"
& $msbuild $proj /m /nologo /v:minimal "/p:Configuration=$Configuration" "/p:Platform=$Platform" /p:SignMode=Off

if ($LASTEXITCODE -ne 0) { throw "Driver build failed (exit $LASTEXITCODE)" }

$sys = Get-ChildItem -LiteralPath (Join-Path $root "driver\build\SoundShareAudio") -Filter "SoundShareAudio.sys" -Recurse |
    Where-Object { $_.FullName -match [regex]::Escape($Platform) } |
    Select-Object -First 1

if (-not $sys) { throw "Build finished but SoundShareAudio.sys was not found under the driver tree." }

Copy-Item -LiteralPath $sys.FullName -Destination (Join-Path $root "driver\build\SoundShareAudio\SoundShareAudio.sys") -Force
Write-Host "Built: $($sys.FullName)"
Write-Host "Next: scripts\install-driver.ps1 -EnableTestSigning  (as Administrator)"
