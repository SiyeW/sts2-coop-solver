param(
    [Parameter(Mandatory)][string]$StableGameData,
    [Parameter(Mandatory)][string]$BetaGameData,
    [Parameter(Mandatory)][string]$BuildDir,
    [Parameter(Mandatory)][string]$RitsuLibRoot,
    [Parameter(Mandatory)][string]$UpstreamSource,
    [string]$Dotnet = 'dotnet',
    [switch]$LocalNativePreview,
    [switch]$ExperimentalSnapshotSharing
)
$ErrorActionPreference = 'Stop'
$data = (Resolve-Path -LiteralPath $StableGameData).Path
$release = Join-Path (Split-Path -Parent $data) 'release_info.json'
$version = (Get-Content -Raw -LiteralPath $release | ConvertFrom-Json).version
if ($version -notmatch '^v?0\.111\.1$') { throw "Expected stable v0.111.1, got $version" }
$runtime = Join-Path $RitsuLibRoot 'compat/0.111.0'
if ([Reflection.AssemblyName]::GetAssemblyName("$runtime/STS2-RitsuLib.Runtime.dll").Version -lt [version]'0.6.19.0') {
    throw 'Install the RitsuLib 0.111 runtime (0.6.19 or later).'
}
$stableDir = Join-Path $BuildDir 'stable'
$source = Join-Path $stableDir ("source-" + [guid]::NewGuid().ToString('N'))
try {
    $null = & "$PSScriptRoot/build-kernel.ps1" -StageOnly -Profile stable -ExperimentalSnapshotSharing:$ExperimentalSnapshotSharing -UpstreamSource $UpstreamSource -OutputDir $source
    $project = Join-Path $source 'src/CoopBots.Kernel/CoopBots.Kernel.csproj'
    $symbols = 'COOPSOLVER_GAME_STABLE'
    if ($LocalNativePreview) { $symbols += '%3BCOOPSOLVER_LOCAL_PREVIEW' }
    $options = @("-p:STS2DataDir=$data", "-p:RitsuLibDir=$runtime", "-p:RitsuLibSharedDir=$RitsuLibRoot/shared",
        '-p:NuGetAudit=false', "-p:DefineConstants=$symbols", '-p:AssemblyName=CoopSolver',
        "-p:CustomAfterMicrosoftCommonTargets=$PSScriptRoot/StableHost.targets")
    & $Dotnet build $project -c Release @options -o $stableDir | Out-Host
    if ($LASTEXITCODE) { throw 'Stable host compilation failed.' }
} finally {
    if (Test-Path -LiteralPath $source) {
        $target = (Resolve-Path -LiteralPath $source).Path
        if ((Split-Path -Parent $target) -ne (Resolve-Path -LiteralPath $stableDir).Path -or
            (Split-Path -Leaf $target) -notmatch '^source-[0-9a-f]{32}$') { throw 'Unexpected build source directory.' }
        Remove-Item -LiteralPath $target -Recurse -Force
    }
}

. "$PSScriptRoot/check-game-members.ps1"
Test-GameMembers -GameData $data -Assemblies @("$stableDir/CoopSolver.dll") -Report "$BuildDir/stable-member-audit.json"

# The beta loader calls GetTypes on the entry assembly before the initializer
# can select a planner. Its ICombatState adds RunModels. Supply that interface
# slot at build time using the beta signature. The stable simulator is never
# instantiated on beta, where the game loads the actual beta simulator.
$cecil = [Reflection.Assembly]::LoadFrom("$data/0Harmony.dll")
$module = $cecil.GetType('Mono.Cecil.ModuleDefinition')
$reader = [Activator]::CreateInstance($cecil.GetType('Mono.Cecil.ReaderParameters'), $true)
$resolver = [Activator]::CreateInstance($cecil.GetType('Mono.Cecil.DefaultAssemblyResolver'), $true)
$resolver.AddSearchDirectory($data)
$reader.AssemblyResolver = $resolver
$hostAssembly = $module.GetMethod('ReadModule', [type[]]@([string], $reader.GetType())).Invoke(
    $null, @("$stableDir/CoopSolver.dll", $reader))
$beta = $module.GetMethod('ReadModule', [type[]]@([string])).Invoke($null, @("$BetaGameData/sts2.dll"))
try {
    $state = $hostAssembly.GetType('CoopBots.Kernel.Vendor.SimulatedCombatState')
    $getter = $beta.GetType('MegaCrit.Sts2.Core.Combat.ICombatState').Methods | Where-Object Name -eq 'get_RunModels'
    $legacy = $state.Methods | Where-Object Name -eq 'get_MultiplayerScalingModel'
    if (!$legacy -or $getter.ReturnType.FullName -cne 'System.Collections.Generic.IReadOnlyList`1<MegaCrit.Sts2.Core.Models.RunModel>' -or
        $state.Methods.Name -contains 'get_RunModels') { throw 'Unexpected ICombatState contract. Check both game profiles.' }
    # BaseLib reflects over every property of the entry assembly before startup.
    # On beta even reading its attributes resolves the stable-only return type.
    # Keep the getter (stable ICombatState dispatch and compiled calls use it),
    # but omit its Property row from the shared entry assembly.
    $scaling = $state.Properties | Where-Object Name -eq 'MultiplayerScalingModel'
    if (!$scaling -or $scaling.GetMethod -ne $legacy -or $scaling.SetMethod -or
        $scaling.PropertyType.FullName -cne 'MegaCrit.Sts2.Core.Models.Singleton.MultiplayerScalingModel' -or
        !$state.Properties.Remove($scaling)) { throw 'Unexpected stable scaling property.' }
    $type = $hostAssembly.ImportReference($getter.ReturnType)
    $method = [Activator]::CreateInstance($cecil.GetType('Mono.Cecil.MethodDefinition'), @($getter.Name, $legacy.Attributes, $type))
    $state.Methods.Add($method)
    $il = $method.Body.GetILProcessor()
    $op = $cecil.GetType('Mono.Cecil.Cil.OpCodes')
    $il.Emit($op.GetField('Ldstr').GetValue($null), 'The stable simulator cannot be used on the beta branch.')
    $ctor = $hostAssembly.GetMemberReferences() | Where-Object FullName -eq 'System.Void System.NotSupportedException::.ctor(System.String)' | Select-Object -First 1
    if (!$ctor) { throw 'Missing target framework NotSupportedException reference.' }
    $il.Emit($op.GetField('Newobj').GetValue($null), $ctor)
    $il.Emit($op.GetField('Throw').GetValue($null))
    $hostAssembly.Write("$BuildDir/CoopSolver/CoopSolver.dll")
} finally {
    $hostAssembly.Dispose()
    $beta.Dispose()
    $resolver.Dispose()
}
return $version
