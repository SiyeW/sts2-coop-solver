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
foreach ($name in @('CoopSolver.dll') + $manifest.extra_dlls) {
    $path = [string](Join-Path $root $name)
    $module = $readModule.Invoke($null, @($path))
    try {
        foreach ($type in $module.GetTypes()) {
            foreach ($method in $type.Methods) {
                if ($method.IsPInvokeImpl) { $problems.Add("$name uses native method $($method.FullName)") }
            }
        }
        foreach ($method in $module.GetMemberReferences()) {
            $typeName = $method.DeclaringType.FullName
            $member = $method.Name
            if ($typeName -eq 'System.Diagnostics.Process' -and $member -in 'Start','Kill' -or
                $typeName -in 'System.Runtime.Loader.AssemblyLoadContext','System.Reflection.Assembly' -and $member -like 'Load*' -or
                $typeName -eq 'System.Runtime.InteropServices.NativeLibrary' -or
                $typeName -match '^System\.Reflection\.Emit\.(DynamicMethod|AssemblyBuilder|TypeBuilder)$' -and
                    $member -in '.ctor','DefineDynamicAssembly','DefineType' -or
                $typeName -eq 'MonoMod.Utils.DynamicMethodDefinition' -or
                $typeName -like 'System.Linq.Expressions.Expression`1*' -and $member -eq 'Compile' -or
                $typeName -eq 'Godot.OS' -and $member -in 'ShellOpen','Execute','CreateProcess' -or
                $typeName -eq 'Godot.ProjectSettings' -and $member -eq 'LoadResourcePack') {
                $problems.Add("$name uses $($method.FullName)")
            }
        }
    }
    finally { $module.Dispose() }
}
if ($problems.Count) {
    throw ($problems -join [Environment]::NewLine)
}
