# Rewrite the observation calls in the isolated copy only. Never persist a
# modified advisor in Steam, the workshop, or the packaged solver.
param([Parameter(Mandatory)][string]$Sandbox)
$ErrorActionPreference = 'Stop'
$game = Join-Path $Sandbox 'game'
if (!(Test-Path -LiteralPath "$game/override.cfg") -or
    !(Test-Path -LiteralPath "$game/mods/ResearchProbe/ResearchProbe.dll")) {
    throw 'Expected an isolated regression game.'
}
$path = Join-Path $game 'mods/SpireAdvisor/SpireAdvisor.dll'
$library = [Reflection.Assembly]::LoadFrom("$game/data_sts2_windows_x86_64/0Harmony.dll")
$reader = [Activator]::CreateInstance($library.GetType('Mono.Cecil.ReaderParameters'), $true)
$read = $library.GetType('Mono.Cecil.ModuleDefinition').GetMethod('ReadModule', [type[]]@([string], $reader.GetType()))
$opcodes = $library.GetType('Mono.Cecil.Cil.OpCodes')
$call = $opcodes.GetField('Call').GetValue($null)
$immediate = $opcodes.GetField('Ldc_I4_1').GetValue($null)
$module = $read.Invoke($null, @([string]$path, $reader))
$probe = $read.Invoke($null, @("$game/mods/ResearchProbe/ResearchProbe.dll", $reader))
$runtime = $read.Invoke($null, @("$game/data_sts2_windows_x86_64/sts2.dll", $reader))
try {
    $bindings = @{}
    foreach ($method in $probe.GetType('AdvisorBindings').Methods) {
        $bindings[$method.Name] = $module.ImportReference($method)
    }
    $preview = $runtime.GetType('MegaCrit.Sts2.Core.Commands.CreatureCmd').Methods |
        Where-Object { $_.Name -eq 'GetDamageResultsPreview' -and $_.Parameters.Count -eq 8 }
    $count = 0
    foreach ($name in @('SpireHost.Obs.Encoding.ObsEncoder', 'SpireHost.Driver.HookCache')) {
        foreach ($method in $module.GetType($name).Methods) {
            if (!$method.HasBody) { continue }
            $il = $method.Body.GetILProcessor()
            foreach ($ins in @($method.Body.Instructions)) {
                $operand = $ins.Operand
                if (!$operand) { continue }
                $type = $operand.DeclaringType.Name
                if ($type -eq 'ConductorsBaton' -and $operand.Name -eq '_triggeredThisTurn') {
                    $ins.OpCode = $call
                    $ins.Operand = $bindings.BatonSpent
                } elseif ($type -eq 'MelodyCmd' -and $bindings.ContainsKey($operand.Name)) {
                    $ins.Operand = $bindings[$operand.Name]
                } elseif ($type -eq 'CreatureCmd' -and $operand.Name -eq 'GetDamageResultsPreview' -and $operand.Parameters.Count -eq 7) {
                    $il.InsertBefore($ins, $il.Create($immediate))
                    $ins.Operand = $module.ImportReference($preview)
                } else { continue }
                $count++
            }
        }
    }
    if ($count) { $module.Write("$path.tmp") }
} finally {
    $module.Dispose()
    $probe.Dispose()
    $runtime.Dispose()
}
if ($count) { [IO.File]::Move("$path.tmp", $path, $true) }
