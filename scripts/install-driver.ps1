param(
    [string]$CertSubject = "CN=SoundShare Dev",
    [switch]$EnableTestSigning,
    [switch]$SkipSigning
)

$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    Write-Host "Administrator rights are required to sign and install a kernel driver."
    Write-Host "Relaunching elevated (accept the UAC prompt)..."
    $elevated = @("-NoProfile", "-ExecutionPolicy", "Bypass", "-NoExit", "-File", "`"$PSCommandPath`"",
                  "-CertSubject", "`"$CertSubject`"")
    if ($EnableTestSigning) { $elevated += "-EnableTestSigning" }
    if ($SkipSigning) { $elevated += "-SkipSigning" }
    Start-Process -FilePath "powershell.exe" -ArgumentList $elevated -Verb RunAs
    exit
}
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$dir = Join-Path $root "driver\build\SoundShareAudio"
$sys = Join-Path $dir "SoundShareAudio.sys"
$inf = Join-Path $dir "SoundShareAudio.inf"
$cat = Join-Path $dir "soundshare.cat"

if (-not (Test-Path -LiteralPath $sys)) { throw "Missing $sys. Run scripts\build-driver.ps1 first." }
if (-not (Test-Path -LiteralPath $inf)) { throw "Missing $inf. Run scripts\fetch-driver.ps1 first." }

$secureBoot = $false
try { $secureBoot = Confirm-SecureBootUEFI } catch { $secureBoot = $false }

$testSigning = $false
try { $testSigning = (bcdedit /enum "{current}" | Select-String -SimpleMatch "testsigning" | Select-String -SimpleMatch "Yes") -ne $null } catch { }

if ($secureBoot -and -not $testSigning) {
    throw @"
Secure Boot is enabled, so a self-signed (test-signed) kernel driver cannot load.

Two supported options:
  1. Development: disable Secure Boot in the firmware (BIOS/UEFI), then rerun this script with
     -EnableTestSigning. This lowers boot security and requires a reboot.
  2. Production: sign with an EV code-signing certificate through the Microsoft Hardware Dev Center
     (attestation signing). No Secure Boot change is required for properly signed drivers.

Nothing has been installed. The SoundShare app still works without the driver by capturing the
default output device.
"@
}

if (-not $SkipSigning) {
    $cert = Get-ChildItem Cert:\LocalMachine\My | Where-Object { $_.Subject -eq $CertSubject } | Select-Object -First 1
    if (-not $cert) {
        Write-Host "Creating self-signed code signing certificate $CertSubject"
        $cert = New-SelfSignedCertificate `
            -Type CodeSigningCert `
            -Subject $CertSubject `
            -CertStoreLocation Cert:\LocalMachine\My `
            -KeyUsage DigitalSignature `
            -TextExtension @("2.5.29.37={text}1.3.6.1.5.5.7.3.3", "2.5.29.19={text}")
        Export-Certificate -Cert $cert -FilePath (Join-Path $dir "SoundShareDev.cer") | Out-Null
        Import-Certificate -FilePath (Join-Path $dir "SoundShareDev.cer") -CertStoreLocation Cert:\LocalMachine\Root | Out-Null
        Import-Certificate -FilePath (Join-Path $dir "SoundShareDev.cer") -CertStoreLocation Cert:\LocalMachine\TrustedPublisher | Out-Null
    }

    $signtool = Get-ChildItem "${env:ProgramFiles(x86)}\Windows Kits\10\bin" -Recurse -Filter signtool.exe |
        Where-Object { $_.FullName -match "\\x64\\" } | Select-Object -First 1
    if (-not $signtool) { throw "signtool.exe not found (install the Windows SDK)." }

    $certCommonName = $CertSubject -replace '^CN=', ''

    Write-Host "Signing SoundShareAudio.sys"
    & $signtool.FullName sign /v /fd SHA256 /s My /n $certCommonName $sys
    if ($LASTEXITCODE -ne 0) { throw "signtool failed for SoundShareAudio.sys (exit $LASTEXITCODE)" }

    $inf2cat = Get-ChildItem "${env:ProgramFiles(x86)}\Windows Kits\10\bin" -Recurse -Filter inf2cat.exe |
        Where-Object { $_.FullName -match "\\x86\\" } | Select-Object -First 1
    if ($inf2cat) {
        Write-Host "Generating and signing catalog"
        & $inf2cat.FullName /driver:$dir /os:10_X64
        if ($LASTEXITCODE -ne 0) { throw "inf2cat failed (exit $LASTEXITCODE)" }
        if (Test-Path -LiteralPath $cat) {
            & $signtool.FullName sign /v /fd SHA256 /s My /n $certCommonName $cat
            if ($LASTEXITCODE -ne 0) { throw "signtool failed for soundshare.cat (exit $LASTEXITCODE)" }
        }
    }
}

if ($EnableTestSigning) {
    Write-Host "Enabling test signing (reboot required before the driver can load)"
    bcdedit /set testsigning on | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "bcdedit /set testsigning on failed (exit $LASTEXITCODE)" }
}

Write-Host "Installing driver package"
pnputil /add-driver $inf /install
if ($LASTEXITCODE -ne 0) { throw "pnputil /add-driver failed (exit $LASTEXITCODE)" }

$devcon = Get-ChildItem "${env:ProgramFiles(x86)}\Windows Kits\10" -Recurse -Filter devcon.exe -ErrorAction SilentlyContinue |
    Where-Object { $_.FullName -match "\\x64\\" } | Select-Object -First 1

if ($devcon) {
    Write-Host "Creating the virtual audio device"
    & $devcon.FullName install $inf "*SoundShareAudio"
} else {
    Write-Host @"
DEVCON NOT FOUND - create the device manually:
  Device Manager -> Action -> Add legacy hardware -> Next -> Install the hardware that I
  manually select -> Sound, video and game controllers -> Have Disk -> browse to:
  $inf
"@
}

Write-Host @"

Done. If you enabled test signing for the first time, reboot now.
After that, "SoundShare Virtual Audio" appears in Windows sound output devices, and the app's
VIRTUAL OUTPUT panel switches to DRIVER READY with a "Use & set as default" button.
"@
