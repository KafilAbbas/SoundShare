param(
    [switch]$Audible,
    [switch]$Idle,
    [switch]$Trace,
    [double]$Seconds = 4
)

$root = Split-Path -Parent $PSScriptRoot
$dotnet = Join-Path $root ".dotnet\dotnet.exe"
if (-not (Test-Path -LiteralPath $dotnet)) {
    $dotnet = "dotnet"
}

$project = Join-Path $root "tools\SoundShare.SelfTest\SoundShare.SelfTest.csproj"
$args = @("run", "--project", $project, "--", "--seconds", "$Seconds")
if ($Audible) { $args += "--audible" }
if ($Idle) { $args += "--idle" }
if ($Trace) { $args += "--trace" }

& $dotnet @args
