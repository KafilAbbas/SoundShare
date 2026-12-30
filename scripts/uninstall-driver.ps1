#requires -RunAsAdministrator
param(
    [string]$CertSubject = "CN=SoundShare Dev",
    [switch]$DisableTestSigning
)

$ErrorActionPreference = "Continue"

Write-Host "Removing SoundShare virtual audio driver packages"
$enum = pnputil /enum-drivers
$current = ""
foreach ($line in $enum) {
    if ($line -match "Published Name\s*:\s*(oem\d+\.inf)") { $current = $Matches[1] }
    if ($line -match "Provider Name\s*:\s*SoundShare\s*$") {
        Write-Host "  deleting $current"
        pnputil /delete-driver $current /uninstall /force
    }
}

$devconCandidates = Get-ChildItem "${env:ProgramFiles(x86)}\Windows Kits\10" -Recurse -Filter devcon.exe -ErrorAction SilentlyContinue |
    Where-Object { $_.FullName -match "\\x64\\" }
if ($devconCandidates) {
    & $devconCandidates[0].FullName remove "*SoundShareAudio" 2>$null
}

Get-ChildItem Cert:\LocalMachine\My | Where-Object { $_.Subject -eq $CertSubject } | Remove-Item -Force -ErrorAction SilentlyContinue
Get-ChildItem Cert:\LocalMachine\Root | Where-Object { $_.Subject -eq $CertSubject } | Remove-Item -Force -ErrorAction SilentlyContinue
Get-ChildItem Cert:\LocalMachine\TrustedPublisher | Where-Object { $_.Subject -eq $CertSubject } | Remove-Item -Force -ErrorAction SilentlyContinue

if ($DisableTestSigning) {
    bcdedit /set testsigning off | Out-Null
    Write-Host "Test signing disabled. Reboot to complete."
}

Write-Host "Done. A reboot may be required to fully unload the driver."
