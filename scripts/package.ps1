param(
    [Parameter(Mandatory)][string]$BuildDir,
    [string]$OutputDir,
    [switch]$ModSupport
)

$ErrorActionPreference = 'Stop'
$project = Split-Path -Parent $PSScriptRoot
$info = Get-Content -Raw -LiteralPath (Join-Path $BuildDir 'build-info.json') | ConvertFrom-Json
if ($info.localNativePreview) { throw "Legacy combined builds cannot be packaged." }
if ($info.gameVersion -notmatch '^v?0\.115\.') { throw "Expected a v0.115 build at $BuildDir." }
if ($info.stableVersion -notmatch '^v?0\.111\.1$') { throw 'Rebuild with -StableGameData before packaging.' }
if (!$OutputDir) { $OutputDir = Join-Path $project 'work/dist' }
$output = (New-Item -ItemType Directory -Force $OutputDir).FullName
$root = (Resolve-Path -LiteralPath (Join-Path $BuildDir 'CoopSolver')).Path
$manifest = Get-Content -LiteralPath "$root/CoopSolver.json" -Raw | ConvertFrom-Json
if ($manifest.id -ne 'CoopSolver' -or $manifest.min_game_version -ne '0.111.1' -or
    $info.entryHash -ne (Get-FileHash "$root/CoopSolver.dll").Hash) {
    throw 'Expected a verified dual-profile CoopSolver build.'
}
$entries = [ordered]@{}
foreach ($file in @('CoopSolver.dll','CoopSolver.json','CoopSolver-LICENSE.txt','LICENSE',
                    'THIRD_PARTY_NOTICES.md','CoopSolver-THIRD-PARTY-NOTICES.md') + $manifest.extra_dlls) {
    $entries[$file] = Join-Path $root $file
}
foreach ($file in Get-ChildItem -LiteralPath "$root/licenses" -File -Recurse | Where-Object {
    $_.Extension -in '.md','.txt' -or $_.Name -eq 'LICENSE'
}) {
    $name = [IO.Path]::GetRelativePath($root, $file.FullName).Replace('\','/')
    $entries[$name] = $file.FullName
}

if (Test-Path -LiteralPath "$root/native") { throw 'Unexpected engine in standard build.' }
if ($ModSupport) {
    $addon = Join-Path (Split-Path (Resolve-Path $BuildDir) -Parent) 'extension'
    $stamp = Get-Content "$addon/build-info.json" -Raw | ConvertFrom-Json
    $root = Join-Path $addon 'CoopSolverModSupport'
    $ext = Get-Content "$root/CoopSolverModSupport.json" -Raw | ConvertFrom-Json
    if ($ext.id -cne 'CoopSolverModSupport' -or $ext.dependencies[0].id -cne 'CoopSolver' -or
        [version]$manifest.version -lt [version]$ext.dependencies[0].min_version -or
        $info.solverProtocol -ne 1 -or $stamp.protocol -ne 1) { throw 'Incompatible extension.' }
    $manifest = $ext
    $entries = [ordered]@{}
    foreach ($file in 'CoopSolverModSupport.json','CoopSolverModSupport.dll','native/Engine.dll','LICENSE') {
        $entries[$file] = Join-Path $root $file
        if ((Get-FileHash -LiteralPath $entries[$file]).Hash -ne $stamp.hashes.$file) { throw "Stale extension file: $file" }
    }
}
$target = Join-Path $output "$($manifest.id)-$($manifest.version).zip"
$temporary = "$target.$([guid]::NewGuid().ToString('N')).tmp"
try {
    $zip = [IO.Compression.ZipFile]::Open($temporary, [IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($entry in $entries.GetEnumerator()) {
            [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $entry.Value, "$($manifest.id)/$($entry.Key)")
        }
    } finally {
        $zip.Dispose()
    }
    [IO.File]::Move($temporary, $target, $true)
} finally {
    if (Test-Path -LiteralPath $temporary) { Remove-Item -LiteralPath $temporary }
}
Get-Item -LiteralPath $target
