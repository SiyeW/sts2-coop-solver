param(
    [Parameter(Mandatory)][string]$GameData,
    [Parameter(Mandatory)][string]$MonsterImporter,
    [string]$ReplayImporter
)

$ErrorActionPreference = 'Stop'
$gameDataPath = (Resolve-Path -LiteralPath $GameData).Path
$build = Get-Content -Raw -LiteralPath (Join-Path $gameDataPath '../release_info.json') | ConvertFrom-Json
$branch = switch -Regex ($build.version) {
    '^v?0\.111\.' { 1; break }
    '^v?0\.114\.' { 2; break }
    default { throw "Unsupported game version: $($build.version)" }
}
$library = [Reflection.Assembly]::LoadFrom([IO.Path]::Combine($gameDataPath, '0Harmony.dll'))
$reader = [Activator]::CreateInstance($library.GetType('Mono.Cecil.ReaderParameters'), $true)
$read = $library.GetType('Mono.Cecil.ModuleDefinition').GetMethod('ReadModule', [type[]]@([string], $reader.GetType()))
$module = $read.Invoke($null, @([IO.Path]::Combine($gameDataPath, 'sts2.dll'), $reader))

try {
    $types = @{}
    foreach ($type in $module.GetTypes()) {
        if ($type.Namespace -eq 'MegaCrit.Sts2.Core.Models.Monsters') { $types[$type.Name] = $type }
    }
    $tables = [ordered]@{ StaticMonsterIntMembers = $MonsterImporter }
    if ($ReplayImporter) { $tables.StaticIntMembers = $ReplayImporter }
    $rows = @(foreach ($table in $tables.GetEnumerator()) {
        $source = [IO.File]::ReadAllText((Resolve-Path -LiteralPath $table.Value).Path)
        $dictionary = [regex]::Match($source, '(?s)\b' + $table.Key + '\s*=\s*new.*?\{(.*?)\};')
        if (!$dictionary.Success) { throw "Missing $($table.Key) table." }
        $activeEntries = [regex]::Replace($dictionary.Groups[1].Value,
            '(?ms)^#if COOPSOLVER_GAME_STABLE\r?\n(.*?)^#else\r?\n(.*?)^#endif',
            { param($conditional) $conditional.Groups[$branch].Value })
        $entries = [regex]::Matches($activeEntries, '\["([^"]+)"\] = \[([^\]]+)\]')
        if (!$entries.Count) { throw "No required monster members found in $($table.Key)." }

        foreach ($entry in $entries) {
            $model = $entry.Groups[1].Value
            foreach ($column in [regex]::Matches($entry.Groups[2].Value, '"([^"]+)"')) {
                $name = $column.Groups[1].Value
                $member = $null
                for ($type = $types[$model]; $type -and !$member;) {
                    $member = $type.Fields | Where-Object Name -eq $name | Select-Object -First 1
                    if (!$member) { $member = $type.Properties | Where-Object Name -eq $name | Select-Object -First 1 }
                    if (!$type.BaseType -or $type.BaseType.Scope.Name -ne $module.Name) { break }
                    $type = $type.BaseType.Resolve()
                }
                [pscustomobject]@{
                    Table = $table.Key
                    Model = $model
                    Member = $name
                    Found = $null -ne $member
                    Type = if ($member) { ($member.FieldType ?? $member.PropertyType).FullName }
                }
            }
        }
    })
    $missing = @($rows | Where-Object { !$_.Found })
    [pscustomobject]@{ Game = $build.version; Count = $rows.Count; Missing = $missing; Rows = $rows } |
        ConvertTo-Json -Depth 5
    if ($missing.Count) { exit 1 }
}
finally {
    $module.Dispose()
}
