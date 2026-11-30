function Test-GameMembers {
    param(
        [Parameter(Mandatory)][string]$GameData,
        [Parameter(Mandatory)][string[]]$Assemblies,
        [Parameter(Mandatory)][string]$Report
    )

    $cecil = [Reflection.Assembly]::LoadFrom((Join-Path $GameData '0Harmony.dll'))
    $reader = [Activator]::CreateInstance($cecil.GetType('Mono.Cecil.ReaderParameters'), $true)
    $resolver = [Activator]::CreateInstance($cecil.GetType('Mono.Cecil.DefaultAssemblyResolver'), $true)
    $reader.AssemblyResolver = $resolver
    $resolver.AddSearchDirectory($GameData)
    foreach ($file in $Assemblies) { $resolver.AddSearchDirectory((Split-Path -Parent $file)) }
    $read = $cecil.GetType('Mono.Cecil.ModuleDefinition').GetMethod('ReadModule', [type[]]@([string], $reader.GetType()))
    $typeReference = $cecil.GetType('Mono.Cecil.TypeReference')
    $methodReference = $cecil.GetType('Mono.Cecil.MethodReference')
    $missing = [Collections.Generic.List[object]]::new()
    $dynamic = [Collections.Generic.List[object]]::new()
    $gameTypes = [Collections.Generic.Dictionary[string,object]]::new([StringComparer]::Ordinal)

    function Test-GameType($Reference) {
        return $typeReference.IsInstanceOfType($Reference) -and
            $Reference.GetElementType().Scope.Name -cin @('sts2', 'sts2.dll')
    }

    function Find-NamedMember($NativeType, [string]$Kind, [string]$Name, [bool]$Declared) {
        for ($current = $NativeType; $current; $current = if ($Declared) { $null } else { $current.BaseType?.Resolve() }) {
            switch ($Kind) {
                'Field' { foreach ($member in $current.Fields) { if ($member.Name -ceq $Name) { return $true } } }
                'Method' { foreach ($member in $current.Methods) { if ($member.Name -ceq $Name) { return $true } } }
                'Property' { foreach ($member in $current.Properties) { if ($member.Name -ceq $Name) { return $true } } }
                'Event' { foreach ($member in $current.Events) { if ($member.Name -ceq $Name) { return $true } } }
                'NestedType' { foreach ($member in $current.NestedTypes) { if ($member.Name -ceq $Name) { return $true } } }
            }
        }
        return $false
    }

    function Get-Lookup($Call) {
        if (!$methodReference.IsInstanceOfType($Call)) { return }
        $owner = $Call.DeclaringType.FullName
        $name = $Call.Name
        if ($owner -ceq 'System.Type' -and $name -cmatch '^Get(Field|Method|Property|Event)$') {
            return $Matches[1]
        }
        if ($owner -ceq 'HarmonyLib.AccessTools' -and $name -ceq 'Inner' -or
            $owner -ceq 'System.Type' -and $name -ceq 'GetNestedType') { return 'NestedType' }
        if ($owner -cin @('HarmonyLib.AccessTools', 'HarmonyLib.Traverse') -and
            $name -cmatch '^(?:Declared)?(Field|Method|Property|Event)(?:Getter|Setter|RefAccess)?$') {
            return $Matches[1]
        }
        # Some callers use a wrapper to make a failed required lookup explicit.
        if ($name -cmatch '^Required(Field|Method|Property|Event)$' -and
            $Call.Parameters.Count -ge 2 -and $Call.Parameters[0].ParameterType.FullName -ceq 'System.Type' -and
            $Call.Parameters[1].ParameterType.FullName -ceq 'System.String') {
            return $Matches[1]
        }
    }

    function Read-StackValue($Instructions, [ref]$Cursor, [int]$Depth) {
        # Walk one straight-line IL value backwards. DBNull denotes a runtime
        # value with a known stack effect. Null means we could not follow it.
        if ($Cursor.Value -lt 0 -or $Depth -gt 12) { return }
        $instruction = $Instructions[$Cursor.Value]
        $Cursor.Value--
        $op = $instruction.OpCode.Name
        if ($op -ceq 'ldstr') { return $instruction.Operand }
        if ($op -ceq 'ldtoken' -and $typeReference.IsInstanceOfType($instruction.Operand)) {
            return $instruction.Operand
        }
        if ($op -cmatch '^(ldarg|ldloc|ldc\.|ldsfld|ldnull|ldtoken)') { return [DBNull]::Value }
        if ($op -ceq 'stelem.ref') {
            # An inline Type[] argument ends with stores into a duplicated array.
            # Consume each element and its index, then the original newarr value.
            do {
                $element = Read-StackValue $Instructions $Cursor ($Depth + 1)
                $index = Read-StackValue $Instructions $Cursor ($Depth + 1)
                if ($null -eq $element -or $null -eq $index -or $Cursor.Value -lt 1 -or
                    $Instructions[$Cursor.Value].OpCode.Name -cne 'dup') { return }
                $Cursor.Value--
                $previous = $Instructions[$Cursor.Value].OpCode.Name
                if ($previous -ceq 'stelem.ref') { $Cursor.Value-- }
            } while ($previous -ceq 'stelem.ref' -and $Cursor.Value -ge 0)
            if ($previous -ceq 'newarr') { return (Read-StackValue $Instructions $Cursor ($Depth + 1)) }
            return
        }
        if ($op -cin @('ldfld', 'newarr', 'box', 'castclass', 'isinst') -or $op -cmatch '^conv\.') {
            if ($null -ne (Read-StackValue $Instructions $Cursor ($Depth + 1))) { return [DBNull]::Value }
            return
        }
        if ($op -cnotin @('call', 'callvirt', 'newobj')) { return }
        $callee = $instruction.Operand
        if ($op -cne 'newobj' -and $callee.ReturnType.FullName -ceq 'System.Void') { return }
        $count = $callee.Parameters.Count + [int]($callee.HasThis -and $op -cne 'newobj')
        $value = $null
        for ($index = 0; $index -lt $count; $index++) {
            $value = Read-StackValue $Instructions $Cursor ($Depth + 1)
            if ($null -eq $value) { return }
            if ($index -eq 0) { $lastArgument = $value }
        }
        if ($callee.FullName -cin @(
            'System.Type System.Type::GetTypeFromHandle(System.RuntimeTypeHandle)',
            'HarmonyLib.Traverse HarmonyLib.Traverse::Create(System.Type)')) {
            return $value
        }
        if ($callee.FullName -cin @('System.Type HarmonyLib.AccessTools::Inner(System.Type,System.String)',
            'System.Type System.Type::GetNestedType(System.String)') -and
            (Test-GameType $value) -and $lastArgument -is [string]) {
            $nested = $gameTypes[$value.GetElementType().FullName + '/' + $lastArgument]
            if ($nested) { return $nested }
        }
        return [DBNull]::Value
    }

    function Get-LiteralLookup($Instructions, [int]$Index, $Call) {
        $cursor = $Index - 1
        $count = $Call.Parameters.Count + [int]$Call.HasThis
        if ($count -lt 1) { return }
        $values = [object[]]::new($count)
        for ($parameter = $count - 1; $parameter -ge 0; $parameter--) {
            $values[$parameter] = Read-StackValue $Instructions ([ref]$cursor) 0
            if ($null -eq $values[$parameter]) { return }
        }
        if ($Call.Name -cmatch 'FieldRefAccess$' -and $Call.IsGenericInstance -and
            $Call.GenericArguments.Count -ge 2 -and $values[0] -is [string]) {
            return @{ Owner = $Call.GenericArguments[0]; Name = $values[0] }
        }
        if ($count -ge 2 -and $typeReference.IsInstanceOfType($values[0]) -and $values[1] -is [string]) {
            return @{ Owner = $values[0]; Name = $values[1] }
        }
    }

    $game = $null
    try {
        $gamePath = [IO.Path]::Combine($GameData, 'sts2.dll')
        $game = $read.Invoke($null, @($gamePath, $reader))
        foreach ($native in $game.GetTypes()) { $gameTypes.Add($native.FullName, $native) }
        $totals = [ordered]@{ Types = 0; Direct = 0; Named = 0 }
        foreach ($file in $Assemblies) {
            $module = $read.Invoke($null, @([IO.Path]::GetFullPath($file), $reader))
            try {
                $category = $module.Assembly.Name.Name
                foreach ($reference in $module.GetTypeReferences()) {
                    if (!(Test-GameType $reference)) { continue }
                    $totals.Types++
                    if (!$gameTypes.ContainsKey($reference.FullName)) {
                        $missing.Add([pscustomobject]@{ Assembly = $category; Member = $reference.FullName;
                            Reason = 'Missing game type' })
                    }
                }
                foreach ($reference in $module.GetMemberReferences()) {
                    if (!(Test-GameType $reference.DeclaringType)) { continue }
                    $totals.Direct++
                    $reason = 'Missing member or incompatible signature'
                    try {
                        if ($reference.Resolve()) { continue }
                    } catch { $reason = $_.Exception.GetBaseException().Message }
                    $missing.Add([pscustomobject]@{ Assembly = $category; Member = $reference.FullName; Reason = $reason })
                }
                foreach ($type in $module.GetTypes()) {
                    foreach ($method in $type.Methods) {
                        if (!$method.HasBody) { continue }
                        $instructions = $method.Body.Instructions
                        for ($i = 0; $i -lt $instructions.Count; $i++) {
                            $instruction = $instructions[$i]
                            if ($instruction.OpCode.Name -cnotin @('call', 'callvirt')) { continue }
                            $call = $instruction.Operand
                            $kind = Get-Lookup $call
                            if (!$kind) { continue }
                            $target = Get-LiteralLookup $instructions $i $call
                            if (!$target) {
                                $dynamic.Add([pscustomobject]@{ Assembly = $category; Caller = $method.FullName;
                                    Offset = $instruction.Offset; Lookup = $call.FullName })
                                continue
                            }
                            if (!(Test-GameType $target.Owner)) { continue }
                            $totals.Named++
                            $native = $gameTypes[$target.Owner.GetElementType().FullName]
                            if (!$native) { continue } # The type reference is checked above.
                            if ($call.Name.EndsWith('Getter', [StringComparison]::Ordinal) -or
                                $call.Name.EndsWith('Setter', [StringComparison]::Ordinal)) {
                                $kind = 'Method'
                                $prefix = if ($call.Name.EndsWith('Getter', [StringComparison]::Ordinal)) { 'get_' } else { 'set_' }
                                $target.Name = $prefix + $target.Name
                            }
                            if (!(Find-NamedMember $native $kind $target.Name ($call.Name.StartsWith('Declared', [StringComparison]::Ordinal)))) {
                                $missing.Add([pscustomobject]@{ Assembly = $category; Caller = $method.FullName;
                                    Member = "$($native.FullName)::$($target.Name)"; Reason = "Missing reflected $kind" })
                            }
                        }
                    }
                }
            } finally { $module.Dispose() }
        }
        [pscustomobject]@{ typeReferences = $totals.Types; directReferences = $totals.Direct; namedLookups = $totals.Named;
            missing = $missing.ToArray(); unresolvedLookups = $dynamic.ToArray() } |
            ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $Report -Encoding utf8
        if ($missing.Count) {
            $summary = $missing | ForEach-Object { "$($_.Assembly): $($_.Member) ($($_.Reason))" }
            throw "Game member audit failed:`n$($summary -join "`n")`nReport: $Report"
        }
        Write-Host "Game member audit: $($totals.Direct) direct references, $($totals.Named) named lookups, $($dynamic.Count) unresolved lookups listed in $Report"
    } finally {
        if ($game) { $game.Dispose() }
        $resolver.Dispose()
    }
}
