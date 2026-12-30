param(
    [switch]$Demo,
    [switch]$NoBuild,
    [string[]]$ExtraArgs = @()
)

$root = Split-Path -Parent $PSScriptRoot
$dotnet = Join-Path $root ".dotnet\dotnet.exe"
if (-not (Test-Path -LiteralPath $dotnet)) {
    $dotnet = "dotnet"
}

$project = Join-Path $root "src\SoundShare.App\SoundShare.App.csproj"
$args = @("run", "--project", $project)
if ($NoBuild) { $args += "--no-build" }
$args += "--"
if ($Demo) { $args += "--demo" }

& $dotnet @args @ExtraArgs
