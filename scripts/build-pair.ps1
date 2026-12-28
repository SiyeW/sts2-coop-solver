param(
    [Parameter(Mandatory)][string]$BuildDir,
    [string]$GameData,
    [string]$StableGameData,
    [string]$RitsuLibRoot,
    [string]$UpstreamSource,
    [string]$Dotnet = 'dotnet',
    [switch]$PackageOnly,
    [switch]$WithProcess
)

$ErrorActionPreference = 'Stop'
if (!$PackageOnly -and (!$GameData -or !$StableGameData)) {
    throw 'Provide both -GameData (beta) and -StableGameData.'
}
$dist = Join-Path $BuildDir 'dist'
$dir = Join-Path $BuildDir 'standard'
if (!$PackageOnly) {
    & "$PSScriptRoot/build.ps1" -BuildDir $dir -GameData $GameData -StableGameData $StableGameData `
        -RitsuLibRoot $RitsuLibRoot -UpstreamSource $UpstreamSource -Dotnet $Dotnet
    & "$PSScriptRoot/build-extension.ps1" -BuildDir $BuildDir -GameData $GameData -StableGameData $StableGameData -Dotnet $Dotnet
}
& "$PSScriptRoot/package.ps1" -BuildDir $dir -OutputDir $dist
& "$PSScriptRoot/package.ps1" -BuildDir $dir -OutputDir $dist -ModSupport
if ($WithProcess) {
    if (!$GameData -or !$StableGameData) { throw 'Provide both game data directories for process checks.' }
    & "$PSScriptRoot/build-process.ps1" -BuildDir $BuildDir -GameData $GameData -StableGameData $StableGameData
}
