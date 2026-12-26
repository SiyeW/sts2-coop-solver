param(
    [Parameter(Mandatory)][string]$BuildDir,
    [Parameter(Mandatory)][string]$GameData
)

$ErrorActionPreference = 'Stop'
$root = Join-Path $BuildDir 'CoopSolver'
$manifest = Get-Content -LiteralPath "$root/CoopSolver.json" -Raw | ConvertFrom-Json
$cecil = [Reflection.Assembly]::LoadFrom((Join-Path $GameData '0Harmony.dll'))
$moduleType = $cecil.GetType('Mono.Cecil.ModuleDefinition')
$readModule = $moduleType.GetMethod('ReadModule', [type[]]@([string]))
$problems = [Collections.Generic.List[string]]::new()
$allowed = @('CoopSolver.dll') + $manifest.extra_dlls
foreach ($file in Get-ChildItem -LiteralPath $root -File -Recurse -Force) {
    if ($file.Extension -in '.dll','.exe' -and
        ($file.Directory.FullName -ne (Resolve-Path -LiteralPath $root).Path -or $file.Name -notin $allowed)) {
        $problems.Add("Unexpected binary: $($file.FullName)")
    }
}
foreach ($name in $allowed) {
    $path = [string](Join-Path $root $name)
    $module = $readModule.Invoke($null, @($path))
    try {
        if ($name -eq 'CoopBots.Kernel.dll' -or
            ($name -eq 'CoopSolver.dll' -and $module.GetType('CoopSolver.PackedWorkLease'))) {
            $team = $module.GetType('CoopBots.Kernel.ReferenceHot.HotTeamState')
            if (!$team -or $team.Methods.Name -notcontains 'PackSeat') {
                $problems.Add("$name lacks immutable seat snapshot sharing")
            }
            if (!$team -or $team.NestedTypes.Name -notcontains 'PilotBuffer' -or
                ($team.NestedTypes | Where-Object Name -eq 'RoundWorkspace').Fields.Name -notcontains 'SetupBuffer') {
                $problems.Add("$name lacks search workspace reuse")
            }
            $graph = $module.GetType('CoopBots.Kernel.ReferenceHot.HotExecutionGraph')
            if (!$graph -or $graph.Methods.Name -notcontains 'ReleaseImage' -or
                $graph.NestedTypes.Name -notcontains 'EdgePool' -or $team.Methods.Name -notcontains 'ReadSeat') {
                $problems.Add("$name lacks paged search storage")
            }
        }
        if ($name -eq 'CoopSolver.dll' -and $module.GetType('CoopSolver.PackedWorkLease')) {
            $state = $module.GetType('CoopBots.Kernel.Vendor.SimulatedCombatState')
            if (!$state -or $state.Methods.Name -notcontains 'get_RunModels' -or
                $state.Methods.Name -notcontains 'get_MultiplayerScalingModel' -or
                $state.Properties.Name -contains 'MultiplayerScalingModel') {
                $problems.Add("$name missing stable/beta interface bridge or exposing stable-only property")
            }
        }
        # Stable embeds the planner in the entry assembly. Beta-only builds
        # declare their minimum version and ship just the standalone planner.
        if ($name -eq 'CoopSolver.Planning.dll' -or
            ($name -eq 'CoopSolver.dll' -and ($manifest.min_game_version -ne '0.115.0' -or
            $module.GetType('CoopSolver.PackedWorkLease')))) {
            $lease = $module.GetType('CoopSolver.PackedWorkLease')
            $worker = $module.GetType('CoopSolver.SearchWorkerEntry')
            if (!$lease -or !$worker) { throw "Cannot verify search settings in $name" }
            if ($lease.Methods.Name -contains 'WaitForMeasuredRate' -or $lease.Fields.Name -contains 'measuredRate') {
                $problems.Add("$name includes benchmark rate pacing")
            }
            if ($worker.Fields.Name -contains 'RetainedTransitionLimit' -or
                $worker.NestedTypes.Methods.Name -contains 'MakeCacheRoom') {
                $problems.Add("$name includes an independent transition-cache ceiling")
            }
        }
        foreach ($type in $module.GetTypes()) {
            foreach ($method in $type.Methods) {
                if ($method.IsPInvokeImpl) { $problems.Add("$name uses native method $($method.FullName)") }
            }
        }
        foreach ($method in $module.GetMemberReferences()) {
            $typeName = $method.DeclaringType.FullName
            $member = $method.Name
            if (($typeName -eq 'System.Diagnostics.Process' -and $member -in 'Start','Kill') -or
                ($typeName -in 'System.Runtime.Loader.AssemblyLoadContext','System.Reflection.Assembly' -and $member -like 'Load*') -or
                ($typeName -eq 'System.Runtime.InteropServices.NativeLibrary') -or
                ($typeName -match '^System\.Reflection\.Emit\.(DynamicMethod|AssemblyBuilder|TypeBuilder)$' -and
                    $member -in '.ctor','DefineDynamicAssembly','DefineType') -or
                ($typeName -eq 'MonoMod.Utils.DynamicMethodDefinition') -or
                ($typeName -like 'System.Linq.Expressions.Expression`1*' -and $member -eq 'Compile') -or
                ($typeName -eq 'Godot.OS' -and $member -in 'ShellOpen','Execute','CreateProcess') -or
                ($typeName -eq 'Godot.ProjectSettings' -and $member -eq 'LoadResourcePack')) {
                $problems.Add("$name uses $($method.FullName)")
            }
        }
    }
    finally { $module.Dispose() }
}
if ($problems.Count) {
    throw ($problems -join [Environment]::NewLine)
}
