param(
    [Parameter(Mandatory)][string]$BuildDir,
    [string]$GameData,
    [string]$StableGameData,
    [string]$RitsuLibRoot,
    [string]$UpstreamSource,
    [string]$Dotnet = 'dotnet',
    [switch]$PackageOnly
)

$ErrorActionPreference = 'Stop'
if (!$PackageOnly -and (!$GameData -or !$StableGameData)) {
    throw 'Provide both -GameData (beta) and -StableGameData.'
}
$dist = Join-Path $BuildDir 'dist'
foreach ($variant in 'standard','manual') {
    $manual = $variant -eq 'manual'
    $dir = Join-Path $BuildDir $variant
    if (!$PackageOnly) {
        & "$PSScriptRoot/build.ps1" -BuildDir $dir -GameData $GameData -StableGameData $StableGameData `
            -RitsuLibRoot $RitsuLibRoot -UpstreamSource $UpstreamSource -Dotnet $Dotnet -LocalNativePreview:$manual
        if ($manual) {
            & "$PSScriptRoot/add-native-preview.ps1" -BuildDir $dir -Dotnet $Dotnet
        }
    }
    $info = Get-Content "$dir/build-info.json" -Raw | ConvertFrom-Json
    $manifest = Get-Content "$dir/CoopSolver/CoopSolver.json" -Raw
    if (!$manual) {
        $standardInfo = $info
        $standardManifest = $manifest
    } elseif ($manifest -cne $standardManifest -or $info.gameVersion -ne $standardInfo.gameVersion -or
              $info.stableVersion -ne $standardInfo.stableVersion -or $info.entryHash -eq $standardInfo.entryHash) {
        throw 'Expected matching manifests and game versions with distinct entry assemblies.'
    }
    & "$PSScriptRoot/package.ps1" -BuildDir $dir -OutputDir $dist -ModSupport:$manual
}

# Keep the package difference limited to the two entry assemblies and the extra engine.
function Read-PackageHashes([string]$Path) {
    $zip = [IO.Compression.ZipFile]::OpenRead($Path)
    try {
        $files = @{}
        foreach ($entry in $zip.Entries) {
            $stream = $entry.Open()
            try {
                $files.Add($entry.FullName, [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($stream)))
            } finally { $stream.Dispose() }
        }
        return $files
    } finally { $zip.Dispose() }
}
$version = ($manifest | ConvertFrom-Json).version
$regular = Read-PackageHashes "$dist/CoopSolver-$version.zip"
$extended = Read-PackageHashes "$dist/CoopSolver-$version-ModSupport.zip"
if (!$extended.ContainsKey('CoopSolver/native/Engine.dll') -or $regular.Count + 1 -ne $extended.Count) {
    throw 'Unexpected ModSupport package contents.'
}
$changed = @('CoopSolver/CoopSolver.dll','CoopSolver/CoopSolver.Planning.dll')
foreach ($name in $regular.Keys) {
    if (!$extended.ContainsKey($name) -or (($regular[$name] -ne $extended[$name]) -ne ($name -in $changed))) {
        throw "Unexpected package difference for $name"
    }
}
