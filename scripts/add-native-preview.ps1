param(
    [Parameter(Mandatory)][string]$BuildDir,
    [string]$Dotnet = 'dotnet'
)
# Opt in after a normal dual-version build, only in a dedicated local test directory.
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath $BuildDir).Path
$info = Get-Content -Raw -LiteralPath "$root/build-info.json" | ConvertFrom-Json
if (!$info.localNativePreview) { throw "Rebuild with -LocalNativePreview in a separate test folder." }
if (!$info.stableVersion -or !$info.gameVersion) { throw 'Both game branches are required.' }
$entry = Join-Path $root 'CoopSolver/CoopSolver.dll'
if ((Get-FileHash -LiteralPath $entry).Hash -ne $info.entryHash) { throw 'Unexpected game entry assembly.' }
$out = Join-Path $root 'turn-engine'
& $Dotnet build "$PSScriptRoot/../native/TurnEngine/Engine.csproj" -c Release -o $out -p:NuGetAudit=false
if ($LASTEXITCODE) { throw 'Could not compile turn engine.' }
$dest = New-Item -ItemType Directory -Force "$root/CoopSolver/native"
Copy-Item -LiteralPath "$out/Engine.dll" -Destination $dest.FullName -Force
