param([Parameter(Mandatory)][string]$BuildDir,[string]$GameData,[string]$StableGameData)
$ErrorActionPreference='Stop'
. "$PSScriptRoot/game-compiler.ps1"
. "$PSScriptRoot/build-search-host.ps1"
. "$PSScriptRoot/check-game-members.ps1"
$src="$PSScriptRoot/../native/ProcessHost"
$dir="$BuildDir/process/CoopSolverProcess"
$manifest=Get-Content "$src/CoopSolverProcess.json" -Raw|ConvertFrom-Json
$standard="$BuildDir/standard/CoopSolver"
$version=(Get-Content "$standard/CoopSolver.json" -Raw|ConvertFrom-Json).version
if([version]$version -lt [version]$manifest.dependencies[0].min_version){throw 'Incompatible base'}
[void][IO.Directory]::CreateDirectory("$dir/host")
$compiler=Get-GameCSharpCompiler
$dll="$dir/CoopSolverProcess.dll"
Compile-GameLibrary $compiler $StableGameData $dll @("$src/Extension.cs") @("$standard/CoopSolver.dll")
Compile-GameLibrary $compiler $StableGameData "$dir/host/CoopSolver.Worker.dll" @("$src/WorkerProgram.cs") -Target exe
Build-SearchHost "$src/SearchHost.c" "$BuildDir/process/CoopSolver.Host.exe"
Copy-Item "$BuildDir/process/CoopSolver.Host.exe" "$dir/host" -Force
Copy-Item "$src/CoopSolverProcess.json","$PSScriptRoot/../LICENSE" $dir -Force
Test-GameMembers $StableGameData @($dll) "$BuildDir/process/stable-members.json"
Test-GameMembers $GameData @($dll) "$BuildDir/process/beta-members.json"
[void][IO.Directory]::CreateDirectory("$BuildDir/dist")
$allowed=@('CoopSolverProcess.dll','CoopSolverProcess.json','LICENSE','host/CoopSolver.Host.exe','host/CoopSolver.Worker.dll')
$files=@(Get-ChildItem -LiteralPath $dir -File -Recurse -Force|ForEach-Object {
    [IO.Path]::GetRelativePath($dir,$_.FullName).Replace('\','/')
})
if (Compare-Object $allowed $files) { throw 'Unexpected or missing process package files' }
Compress-Archive -Path $dir -DestinationPath "$BuildDir/dist/CoopSolverProcess-$($manifest.version).zip" -Force
