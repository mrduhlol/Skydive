param(
    [string]$Python = 'python',
    [string]$Dotnet = 'dotnet',
    [switch]$NoBrain,
    [switch]$NoMic
)

$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot 'Skydive.Windows.csproj'
& $Dotnet build $project -c Release
if ($LASTEXITCODE) { exit $LASTEXITCODE }

$env:SKYDIVE_WINDOWS_HUD = Join-Path $PSScriptRoot 'bin\Release\net10.0-windows\Skydive.Windows.exe'
if ([IO.Path]::IsPathRooted($Dotnet)) {
    $env:DOTNET_ROOT = Split-Path -Parent $Dotnet
}
$options = @()
if ($NoBrain) { $options += '--no-brain' }
if ($NoMic) { $options += '--no-mic' }
& $Python -m skydive.daemon @options
exit $LASTEXITCODE
