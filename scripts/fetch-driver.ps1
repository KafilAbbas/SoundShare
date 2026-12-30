param(
    [switch]$Force,
    [string]$Upstream = ""
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$upstreamDir = if ($Upstream) { $Upstream } else { Join-Path $root "driver\upstream\scream" }
$buildDir = Join-Path $root "driver\build\SoundShareAudio"
$repoUrl = "https://github.com/duncanthrax/scream"

$upstreamCommit = "d789743c248b11d1df7e5ecc546b1bc60b90cd91"

if (-not (Test-Path -LiteralPath (Join-Path $upstreamDir "Scream\Scream.inf"))) {
    Write-Host "Fetching upstream driver sources from $repoUrl (pinned $upstreamCommit) ..."
    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $upstreamDir) | Out-Null
    New-Item -ItemType Directory -Force -Path $upstreamDir | Out-Null
    git -C $upstreamDir init | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "git init failed (exit $LASTEXITCODE)" }
    git -C $upstreamDir remote add origin $repoUrl
    if ($LASTEXITCODE -ne 0) { throw "git remote add failed (exit $LASTEXITCODE)" }
    git -C $upstreamDir fetch --depth 1 origin $upstreamCommit
    if ($LASTEXITCODE -ne 0) { throw "git fetch failed (exit $LASTEXITCODE)" }
    git -C $upstreamDir checkout --detach FETCH_HEAD
    if ($LASTEXITCODE -ne 0) { throw "git checkout failed (exit $LASTEXITCODE)" }
} else {
    Write-Host "Using cached upstream sources at $upstreamDir"
}

if (Test-Path -LiteralPath $buildDir) {
    if (-not $Force) {
        Write-Host "Generated tree already exists at $buildDir (use -Force to regenerate)"
        exit 0
    }
    Remove-Item -LiteralPath $buildDir -Recurse -Force
}

New-Item -ItemType Directory -Force -Path $buildDir | Out-Null
Copy-Item -Path (Join-Path $upstreamDir "Scream\*") -Destination $buildDir -Recurse -Force

Rename-Item -LiteralPath (Join-Path $buildDir "Scream.vcxproj") -NewName "SoundShareAudio.vcxproj"
Rename-Item -LiteralPath (Join-Path $buildDir "Scream.vcxproj.filters") -NewName "SoundShareAudio.vcxproj.filters"
Rename-Item -LiteralPath (Join-Path $buildDir "Scream.inf") -NewName "SoundShareAudio.inf"
Rename-Item -LiteralPath (Join-Path $buildDir "scream.rc") -NewName "SoundShareAudio.rc"

function Update-Text([string]$path, [hashtable]$replacements) {
    $text = Get-Content -LiteralPath $path -Raw
    foreach ($key in $replacements.Keys) {
        $text = $text.Replace($key, $replacements[$key])
    }
    Set-Content -LiteralPath $path -Value $text -NoNewline -Encoding UTF8
}

Update-Text (Join-Path $buildDir "SoundShareAudio.vcxproj") @{
    '<RootNamespace>Scream</RootNamespace>' = '<RootNamespace>SoundShareAudio</RootNamespace>'
    'Scream.inf'                            = 'SoundShareAudio.inf'
    'scream.rc'                             = 'SoundShareAudio.rc'
}

Update-Text (Join-Path $buildDir "SoundShareAudio.vcxproj.filters") @{
    'Scream.inf' = 'SoundShareAudio.inf'
    'scream.rc'  = 'SoundShareAudio.rc'
}

$infPairs = @(
    @('CatalogFile=scream.cat', 'CatalogFile=soundshare.cat'),
    @('scream.sys', 'SoundShareAudio.sys'),
    @('Scream.sys', 'SoundShareAudio.sys'),
    @('*Scream', '*SoundShareAudio'),
    @('%SCR%', '%Provider%'),
    @('SCR="Tom Kistner"', 'Provider="SoundShare"'),
    @('MfgName="Tom Kistner"', 'MfgName="SoundShare"'),
    @('Scream.Name="Scream"', 'Scream.Name="SoundShare Virtual Audio"'),
    @('Scream.DeviceDesc="Scream (WDM)"', 'Scream.DeviceDesc="SoundShare Virtual Audio"'),
    @('Scream.SvcDesc="Scream (WDM)"', 'Scream.SvcDesc="SoundShare Virtual Audio"'),
    @('Scream.Wave.szPname="Scream Wave"', 'Scream.Wave.szPname="SoundShare Virtual Audio"'),
    @('Scream.Topo.szPname="Scream Topology"', 'Scream.Topo.szPname="SoundShare Virtual Audio (Topology)"')
)

$infPath = Join-Path $buildDir "SoundShareAudio.inf"
$text = Get-Content -LiteralPath $infPath -Raw
foreach ($pair in $infPairs) {
    $text = $text.Replace($pair[0], $pair[1])
}
Set-Content -LiteralPath $infPath -Value $text -NoNewline -Encoding UTF8

Update-Text (Join-Path $buildDir "SoundShareAudio.rc") @{
    '"Scream Driver"'                = '"SoundShare"'
    '"Scream Device"'                = '"SoundShare Virtual Audio"'
    '"scream.sys"'                   = '"SoundShareAudio.sys"'
    'Copyright (C) Tom Kistner 2015' = 'Derived from Scream (C) Tom Kistner 2015, MS-PL'
}

$sys = Get-ChildItem -LiteralPath $buildDir -Filter *.sys -Recurse -ErrorAction SilentlyContinue
$stale = Get-ChildItem -LiteralPath $buildDir -Recurse -Include *.cat | Where-Object { $_.Name -like "*scream*" }
foreach ($item in $stale) { Remove-Item -LiteralPath $item.FullName -Force }

Copy-Item -LiteralPath (Join-Path $root "driver\SCREAM-LICENSE.txt") -Destination (Join-Path $buildDir "SCREAM-LICENSE.txt") -Force

$check = Get-Content -LiteralPath (Join-Path $buildDir "SoundShareAudio.inf") -Raw
if ($check -notmatch 'SoundShare Virtual Audio') { throw "Branding patch failed: device description missing" }
if ($check -match 'Scream\.sys') { throw "Branding patch failed: binary name not updated" }
if ($check -notmatch '\*SoundShareAudio') { throw "Branding patch failed: hardware id not updated" }

Write-Host "Driver tree prepared at $buildDir"
Write-Host "Next: scripts\build-driver.ps1  (requires the Windows Driver Kit)"
