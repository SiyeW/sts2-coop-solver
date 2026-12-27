param(
    [Parameter(Mandatory)][string]$BuildDir,
    [Parameter(Mandatory)][string]$GameData,
    [Parameter(Mandatory)][string]$StableGameData,
    [string]$Dotnet = 'dotnet'
)
$ErrorActionPreference = 'Stop'
$project = Split-Path -Parent $PSScriptRoot
$root = (Resolve-Path $BuildDir).Path
$info = Get-Content "$root/standard/build-info.json" -Raw | ConvertFrom-Json
$hostDll = "$root/standard/CoopSolver/CoopSolver.dll"
if ($info.solverProtocol -ne 1 -or $info.entryHash -ne (Get-FileHash $hostDll).Hash) { throw 'Build standard first.' }
$stage = "$root/extension"
$out = "$stage/CoopSolverModSupport"
[void][IO.Directory]::CreateDirectory("$out/native")
[IO.File]::Delete("$stage/build-info.json")
. "$PSScriptRoot/game-compiler.ps1"
. "$PSScriptRoot/check-game-members.ps1"
$dll = "$out/CoopSolverModSupport.dll"
Compile-GameLibrary (Get-GameCSharpCompiler) $StableGameData $dll @(
    "$project/src/Planning/ExtensionContract.cs", "$project/native/ModSupport/Extension.cs"
) @($hostDll)
Test-GameMembers $StableGameData @($dll) "$stage/stable-members.json"
Test-GameMembers $GameData @($dll) "$stage/beta-members.json"
& $Dotnet build "$project/native/TurnEngine/Engine.csproj" -c Release -o "$stage/engine" -p:NuGetAudit=false
if ($LASTEXITCODE) { throw 'Could not compile turn engine.' }
Copy-Item "$stage/engine/Engine.dll" "$out/native" -Force
Copy-Item "$project/native/ModSupport/CoopSolverModSupport.json","$project/LICENSE" $out -Force
$hashes = @{}
foreach ($file in 'CoopSolverModSupport.json','CoopSolverModSupport.dll','native/Engine.dll','LICENSE') {
    $hashes[$file] = (Get-FileHash "$out/$file").Hash
}
@{protocol=1; hashes=$hashes} | ConvertTo-Json | Set-Content "$stage/build-info.json" -Encoding utf8
