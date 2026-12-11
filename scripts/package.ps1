param(
    [Parameter(Mandatory)][string]$BuildDir,
    [string]$OutputDir
)

$ErrorActionPreference = 'Stop'
$project = Split-Path -Parent $PSScriptRoot
$info = Get-Content -Raw -LiteralPath (Join-Path $BuildDir 'build-info.json') | ConvertFrom-Json
if ($info.gameVersion -notmatch '^v?0\.115\.') { throw "Expected a v0.115 build at $BuildDir." }
if (!$OutputDir) { $OutputDir = Join-Path $project 'work/dist' }
$output = (New-Item -ItemType Directory -Force $OutputDir).FullName
$root = (Resolve-Path -LiteralPath (Join-Path $BuildDir 'CoopSolver')).Path
$manifest = Get-Content -LiteralPath "$root/CoopSolver.json" -Raw | ConvertFrom-Json
if ($manifest.id -ne 'CoopSolver' -or $manifest.min_game_version -ne '0.115.0') {
    throw 'Expected a CoopSolver manifest for game 0.115.'
}
$entries = [ordered]@{}
foreach ($file in @('CoopSolver.dll','CoopSolver.json','CoopSolver-LICENSE.txt','LICENSE',
                    'THIRD_PARTY_NOTICES.md','CoopSolver-THIRD-PARTY-NOTICES.md',
                    'embedded/STS2-RitsuLib.Shared.dll','embedded/STS2-RitsuLib.Ui.dll',
                    'embedded/STS2-RitsuLib.Settings.dll')) {
    $entries[$file] = Join-Path $root $file
}
foreach ($file in Get-ChildItem -LiteralPath "$root/licenses" -File -Recurse | Where-Object {
    $_.Extension -in '.md','.txt' -or $_.Name -eq 'LICENSE'
}) {
    $name = [IO.Path]::GetRelativePath($root, $file.FullName).Replace('\','/')
    $entries[$name] = $file.FullName
}
foreach ($file in @('CoopBots.Kernel.dll','CoopSolver.Planning.dll','CoopSolver.Worker.dll',
                    'CoopSolver.SearchHost.exe','embedded/STS2-RitsuLib.Runtime.dll')) {
    $entries["compat/0.115/$file"] = Join-Path $root "compat/0.115/$file"
}

$target = Join-Path $output "CoopSolver-$($manifest.version).zip"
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
