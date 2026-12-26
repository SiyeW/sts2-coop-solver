param(
    [Parameter(Mandatory)][string]$BuildDir,
    [string]$OutputDir,
    [switch]$ModSupport
)

$ErrorActionPreference = 'Stop'
$project = Split-Path -Parent $PSScriptRoot
$info = Get-Content -Raw -LiteralPath (Join-Path $BuildDir 'build-info.json') | ConvertFrom-Json
if ($info.localNativePreview -ne [bool]$ModSupport) { throw "Build and requested package variants do not match." }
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

$suffix = ''
$engine = Join-Path $root 'native/Engine.dll'
if ($ModSupport) {
    $compiled = Join-Path $BuildDir 'turn-engine/Engine.dll'
    if (!(Test-Path -LiteralPath $engine -PathType Leaf) -or
        (Get-FileHash -LiteralPath $engine).Hash -ne (Get-FileHash -LiteralPath $compiled).Hash) {
        throw 'Missing or stale gameplay engine. Build both packages again.'
    }
    $entries['native/Engine.dll'] = $engine
    $suffix = '-ModSupport'
} elseif (Test-Path -LiteralPath "$root/native") {
    throw 'Unexpected gameplay engine folder in standard build.'
}
$target = Join-Path $output "CoopSolver-$($manifest.version)$suffix.zip"
$temporary = "$target.$([guid]::NewGuid().ToString('N')).tmp"
try {
    $zip = [IO.Compression.ZipFile]::Open($temporary, [IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($entry in $entries.GetEnumerator()) {
            [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $entry.Value, "CoopSolver/$($entry.Key)")
        }
    } finally {
        $zip.Dispose()
    }
    [IO.File]::Move($temporary, $target, $true)
} finally {
    if (Test-Path -LiteralPath $temporary) { Remove-Item -LiteralPath $temporary }
}
Get-Item -LiteralPath $target
