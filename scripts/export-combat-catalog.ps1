param(
    [Parameter(Mandatory)][string]$GameData,
    [Parameter(Mandatory)][string]$Output,
    [switch]$Differential
)

$ErrorActionPreference = 'Stop'
$gameDataPath = (Resolve-Path -LiteralPath $GameData).Path
$build = Get-Content -LiteralPath (Join-Path $gameDataPath '../release_info.json') -Raw | ConvertFrom-Json
$library = [Reflection.Assembly]::LoadFrom((Join-Path $gameDataPath '0Harmony.dll'))
$reader = [Activator]::CreateInstance($library.GetType('Mono.Cecil.ReaderParameters'), $true)
$read = $library.GetType('Mono.Cecil.ModuleDefinition').GetMethod('ReadModule', [type[]]@([string], $reader.GetType()))
$methodReference = $library.GetType('Mono.Cecil.MethodReference')
$fieldReference = $library.GetType('Mono.Cecil.FieldReference')
$module = $read.Invoke($null, @([IO.Path]::Combine($gameDataPath, 'sts2.dll'), $reader))

function Read-Method($method) {
    $body = $method
    $stateMachine = $method.CustomAttributes | Where-Object {
        $_.AttributeType.Name -in 'AsyncStateMachineAttribute', 'IteratorStateMachineAttribute'
    } | Select-Object -First 1
    if ($stateMachine) {
        $stateType = $stateMachine.ConstructorArguments[0].Value.Resolve()
        $body = $stateType.Methods | Where-Object Name -eq 'MoveNext' | Select-Object -First 1
    }

    $calls = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $fields = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $strings = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $lines = [Collections.Generic.List[string]]::new()
    $moves = [Collections.Generic.List[object]]::new()
    $moveName = $moveMethod = $null
    $branches = 0
    if ($body.HasBody) {
        foreach ($instruction in $body.Body.Instructions) {
            $operand = $instruction.Operand
            $lines.Add($instruction.ToString())
            if ($instruction.OpCode.FlowControl.ToString() -eq 'Cond_Branch') { $branches++ }
            if ($methodReference.IsInstanceOfType($operand)) {
                $null = $calls.Add("$($operand.DeclaringType.FullName)::$($operand.Name)")
                if ($method.Name -eq 'GenerateMoveStateMachine') {
                    if (!$moveMethod -and $instruction.OpCode.Name -in 'ldftn', 'ldvirtftn') {
                        $moveMethod = "$($operand.DeclaringType.FullName)::$($operand.Name)"
                    }
                    if ($instruction.OpCode.Name -eq 'newobj' -and $operand.DeclaringType.Name -eq 'MoveState') {
                        $moves.Add([ordered]@{ id = $moveName; handler = $moveMethod; offset = $instruction.Offset })
                        $moveName = $moveMethod = $null
                    }
                }
            } elseif ($fieldReference.IsInstanceOfType($operand)) {
                $null = $fields.Add("$($instruction.OpCode.Name):$($operand.DeclaringType.FullName)::$($operand.Name)")
            } elseif ($instruction.OpCode.Name -eq 'ldstr') {
                $null = $strings.Add([string]$operand)
                if ($method.Name -eq 'GenerateMoveStateMachine') {
                    $moveName = [string]$operand
                    $moveMethod = $null
                }
            }
        }
    }
    $bytes = [Text.Encoding]::UTF8.GetBytes([string]::Join("`n", $lines))
    $record = [ordered]@{
        name = $method.Name
        signature = $method.FullName
        virtual = $method.IsVirtual
        abstract = $method.IsAbstract
        branches = $branches
        fingerprint = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes))
        calls = @($calls | Sort-Object)
        fields = @($fields | Sort-Object)
        strings = @($strings | Sort-Object)
        moveConstructors = @($moves)
    }
    if ($Differential) {
        $record.references = @([regex]::Matches([string]::Join(" ", $lines), 'MegaCrit\.Sts2\.Core\.Models\.(?:Cards|Potions|Powers|Relics|Orbs|Dread|Blitz|Enchantments|Afflictions)\.(?:Dominions\.)?\w+') | ForEach-Object Value | Sort-Object -Unique)
        if ($method.Name -eq 'get_MultiplayerConstraint') { $record.constraint = $lines -join ' ' }
    }
    $record
}

try {
    $rows = foreach ($type in $module.GetTypes()) {
        if ($type.IsNested -or $type.IsInterface -or !$type.IsClass) { continue }
        if ($Differential -and $type.FullName -match '^MegaCrit\.Sts2\.Core\.(Models\.Blitz\.|Entities\.Merchant\.Blitz|Map\.Blitz|Combat\.CombatManager$|Hooks\.Hook$|Commands\.\w+Cmd$|Runs\.RunState$)') {
            $kind = if ($type.Name -like 'Blitz*') { 'Blitz' } else { 'Runtime' }
        } elseif ($type.Namespace -notmatch '^MegaCrit\.Sts2\.Core\.Models(?:\.(Cards|Potions|Relics|Powers|Monsters|Encounters|Enchantments|Afflictions|Orbs|Dread|Modifiers|Events)(?:\.Dominions)?)?$') { continue }
        else { $kind = if ($Matches[1]) { $Matches[1] } else { 'Models' } }
        [ordered]@{
            type = $type.FullName
            kind = $kind
            name = $type.Name
            abstract = $type.IsAbstract
            baseType = $type.BaseType.FullName
            interfaces = @($type.Interfaces | ForEach-Object { $_.InterfaceType.FullName })
            fields = @($type.Fields | Where-Object { !$_.IsLiteral } | ForEach-Object {
                [ordered]@{ name = $_.Name; type = $_.FieldType.FullName; static = $_.IsStatic }
            })
            methods = @($type.Methods | Where-Object {
                $Differential -or $_.IsVirtual -or $_.Name -match 'Move|Damage|Turn|Choose|Play|Combat|Potion'
            } | ForEach-Object { Read-Method $_ })
        }
    }
    $catalog = [ordered]@{
        game = $build.version
        assemblySha256 = (Get-FileHash -LiteralPath (Join-Path $gameDataPath 'sts2.dll') -Algorithm SHA256).Hash
        models = @($rows)
    }
    $catalog | ConvertTo-Json -Depth 9 | Set-Content -LiteralPath $Output -Encoding utf8
    $rows | Where-Object { !$_.abstract } | Group-Object { $_['kind'] } | Select-Object Name, Count
}
finally {
    $module.Dispose()
}
