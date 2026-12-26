[CmdletBinding(DefaultParameterSetName = 'Build')]
param(
    [Parameter(Mandatory, ParameterSetName = 'Build')][string]$GameData,
    [Parameter(Mandatory, ParameterSetName = 'Build')][string]$RitsuLibDir,
    [Parameter(Mandatory, ParameterSetName = 'Source')][switch]$StageOnly,
    [string]$RitsuLibSharedDir,
    [string]$UpstreamSource,
    [ValidateSet('stable', 'beta')][string]$Profile = 'beta',
    [string]$CompatibilityPatch,
    [string]$Dotnet = 'dotnet',
    [string]$OutputDir,
    [switch]$ExperimentalSnapshotSharing
)

$ErrorActionPreference = 'Stop'
$project = Split-Path -Parent $PSScriptRoot
if (!$UpstreamSource) { $UpstreamSource = Join-Path $project 'vendor/CoopBots' }

function Invoke-KernelGit([string]$Repository, [string[]]$CommandArgs) {
    $result = & git -c core.longpaths=true -C $Repository @CommandArgs
    if ($LASTEXITCODE -ne 0) { throw "Git failed in $Repository ($($CommandArgs[0]))." }
    $result
}

$patchDirectory = Join-Path $project 'vendor/patches'
$extraPatch = if ($CompatibilityPatch) { (Resolve-Path -LiteralPath $CompatibilityPatch).Path }
$patches = @(Join-Path $patchDirectory 'coopbots-common.patch')
if ($Profile -eq 'beta') { $patches += Join-Path $patchDirectory 'coopbots-beta-0.114.patch' }
$patches += Join-Path $patchDirectory 'coopbots-compact-only.patch'
$patches += Join-Path $patchDirectory 'coopbots-progressive-preview.patch'
$patches += Join-Path $patchDirectory 'coopbots-combat-equivalence.patch'
$patches += Join-Path $patchDirectory 'coopbots-advance-live-root.patch'
$patches += Join-Path $patchDirectory 'coopbots-retain-rule-layouts.patch'
$patches += Join-Path $patchDirectory 'coopbots-exact-hit-replay.patch'
$patches += Join-Path $patchDirectory 'coopbots-compact-deferred-paths.patch'
$patches += Join-Path $patchDirectory 'coopbots-remaining-opposition.patch'
$patches += Join-Path $patchDirectory 'coopbots-live-burrow-ready.patch'
$patches += Join-Path $patchDirectory 'coopbots-osty-replay-guard.patch'
$patches += Join-Path $patchDirectory 'coopbots-downed-debuff-target.patch'
$patches += Join-Path $patchDirectory 'coopbots-voltaic-captured-history.patch'
$patches += Join-Path $patchDirectory 'coopbots-branch-potion-target.patch'
$patches += Join-Path $patchDirectory 'coopbots-observed-opening-choice.patch'
$patches += Join-Path $patchDirectory 'coopbots-party-reflection-hit.patch'
$patches += Join-Path $patchDirectory 'coopbots-search-process.patch'
$patches += Join-Path $patchDirectory 'coopbots-bowlbug-stun.patch'
if ($Profile -eq 'beta') { $patches += Join-Path $patchDirectory 'coopbots-bowlbug-stun-beta.patch' }
$patches += Join-Path $patchDirectory 'coopbots-required-choice-identity.patch'
$patches += Join-Path $patchDirectory 'coopbots-frozen-turn-modifiers.patch'
$patches += Join-Path $patchDirectory 'coopbots-draw-orb-replay.patch'
$patches += Join-Path $patchDirectory 'coopbots-all-for-one-overflow.patch'
$patches += Join-Path $patchDirectory 'coopbots-passive-hp-loss-proof.patch'
$patches += Join-Path $patchDirectory 'coopbots-passive-hp-loss-frontier.patch'
$patches += Join-Path $patchDirectory 'coopbots-thievery-living-target.patch'
$patches += Join-Path $patchDirectory 'coopbots-explicit-duration-tick.patch'
$patches += Join-Path $patchDirectory 'coopbots-graveblast-terminal-and-frozen-osty.patch'
$patches += Join-Path $patchDirectory 'coopbots-pre-attack-debuff-roster.patch'
$patches += Join-Path $patchDirectory 'coopbots-waterfall-eruption-settlement.patch'
$patches += Join-Path $patchDirectory 'coopbots-bowlbug-stun-callback.patch'
$patches += Join-Path $patchDirectory 'coopbots-post-attack-debuff-target.patch'
$patches += Join-Path $patchDirectory 'coopbots-terminal-combat-pile-choice.patch'
$patches += Join-Path $patchDirectory 'coopbots-toasty-mittens-opening.patch'
$patches += Join-Path $patchDirectory 'coopbots-knowledge-demon-choice-source.patch'
$patches += Join-Path $patchDirectory 'coopbots-waterfall-post-hit-effects.patch'
$patches += Join-Path $patchDirectory 'coopbots-entropy-and-putback-settlement.patch'
$patches += Join-Path $patchDirectory 'coopbots-enemy-start-late-sandpit.patch'
$patches += Join-Path $patchDirectory 'coopbots-bytecode-live-card-values.patch'
$patches += Join-Path $patchDirectory 'coopbots-materialize-consumed-menus.patch'
$patches += Join-Path $patchDirectory 'coopbots-immediate-replacement-spawns.patch'
$patches += Join-Path $patchDirectory 'coopbots-predicted-orb-listeners-and-selection.patch'
$patches += Join-Path $patchDirectory 'coopbots-make-it-so-finished-skills.patch'
$patches += Join-Path $patchDirectory 'coopbots-bone-shards-live-block.patch'
$patches += Join-Path $patchDirectory 'coopbots-late-card-listener-order.patch'
$patches += Join-Path $patchDirectory 'coopbots-finish-acting-enemy-death.patch'
$patches += Join-Path $patchDirectory 'coopbots-dampen-all-upgrade-levels.patch'
$patches += Join-Path $patchDirectory 'coopbots-pending-party-defeat.patch'
$patches += Join-Path $patchDirectory 'coopbots-music-box-keyword-source.patch'
$patches += Join-Path $patchDirectory 'coopbots-refund-possessed-stats-on-death.patch'
$patches += Join-Path $patchDirectory 'coopbots-post-hit-card-values.patch'
$patches += Join-Path $patchDirectory 'coopbots-predicted-back-attack-powers.patch'
$patches += Join-Path $patchDirectory 'coopbots-before-hand-draw-returning-cards.patch'
$patches += Join-Path $patchDirectory "coopbots-returning-card-history-$Profile.patch"
$patches += Join-Path $patchDirectory 'coopbots-replay-combat-predicates.patch'
if ($Profile -eq 'beta') { $patches += Join-Path $patchDirectory 'coopbots-captured-party-evidence.patch' }
else { $patches += Join-Path $patchDirectory 'coopbots-captured-party-evidence-stable.patch' }
$patches += Join-Path $patchDirectory 'coopbots-departed-slow-counter.patch'
$patches += Join-Path $patchDirectory 'coopbots-rally-party-block.patch'
$patches += Join-Path $patchDirectory 'coopbots-cacophony-draw-reset.patch'
$patches += Join-Path $patchDirectory 'coopbots-team-cacophony.patch'
if ($Profile -eq 'beta') { $patches += Join-Path $patchDirectory 'coopbots-beta-0.115.patch' }
$patches += Join-Path $patchDirectory 'coopbots-batch-transform-order.patch'
$patches += Join-Path $patchDirectory 'coopbots-foul-potion-combat.patch'
$patches += Join-Path $patchDirectory 'coopbots-one-for-all-downed.patch'
$patches += Join-Path $patchDirectory 'coopbots-inactive-player-powers.patch'
$patches += Join-Path $patchDirectory 'coopbots-party-vital-spark.patch'
$patches += Join-Path $patchDirectory 'coopbots-reattach-batch-death.patch'
if ($Profile -eq 'beta') { $patches += Join-Path $patchDirectory 'coopbots-calamity-card-state.patch' }
$patches += Join-Path $patchDirectory 'coopbots-paused-menu-keys.patch'
if ($Profile -eq 'beta') { $patches += Join-Path $patchDirectory 'coopbots-115-mechanics.patch' }
$patches += Join-Path $patchDirectory 'coopbots-toolbox-menu.patch'
if ($Profile -eq 'beta') { $patches += Join-Path $patchDirectory 'coopbots-115-storm-state.patch' }
$patches += Join-Path $patchDirectory 'coopbots-search-time-slices.patch'
if ($Profile -eq 'beta') { $patches += Join-Path $patchDirectory 'coopbots-115-turn-selections.patch' }
$patches += Join-Path $patchDirectory 'coopbots-frost-party.patch'
$patches += Join-Path $patchDirectory 'coopbots-illusion-revive.patch'
if ($Profile -eq 'beta') { $patches += Join-Path $patchDirectory 'coopbots-115-opening-menu.patch' }
$patches += Join-Path $patchDirectory 'coopbots-tag-team.patch'
if ($Profile -eq 'beta') { $patches += Join-Path $patchDirectory 'coopbots-glitterstream-play.patch' }
$patches += Join-Path $patchDirectory 'coopbots-managed-workshop.patch'
$patches += Join-Path $patchDirectory 'coopbots-between-wave-compaction.patch'
if ($Profile -eq 'stable') { $patches += Join-Path $patchDirectory 'coopbots-stable-block-handler.patch' }
$patches += Join-Path $patchDirectory 'coopbots-enemy-status-draw.patch'
$patches += Join-Path $patchDirectory 'coopbots-release-retired-turn-states.patch'
$patches += Join-Path $patchDirectory 'coopbots-plating-decrement.patch'
if ($Profile -eq 'beta') { $patches += Join-Path $patchDirectory 'coopbots-blitz-generation.patch' }
$patches += Join-Path $patchDirectory 'coopbots-detached-source.patch'
$patches += Join-Path $patchDirectory 'coopbots-setup-checkpoint.patch'
$patches += Join-Path $patchDirectory 'coopbots-detached-poison.patch'
$patches += Join-Path $patchDirectory 'coopbots-graph-allocations.patch'
$patches += Join-Path $patchDirectory 'coopbots-share-seat-bytes.patch'
$patches += Join-Path $patchDirectory 'coopbots-reuse-frozen-state.patch'
$patches += Join-Path $patchDirectory 'coopbots-graph-images.patch'
$patches += Join-Path $patchDirectory 'coopbots-graph-arena.patch'
$patches += Join-Path $patchDirectory 'coopbots-edge-pool.patch'
$patches += Join-Path $patchDirectory "coopbots-seat-type-$Profile.patch"
$patches += Join-Path $patchDirectory 'coopbots-seat-pages.patch'
$patches += Join-Path $patchDirectory 'coopbots-reuse-search-temporaries.patch'
if ($Profile -eq 'beta') { $patches += Join-Path $patchDirectory 'coopbots-stretch-receipt.patch' }
if ($Profile -eq 'stable') {
    $patches += Join-Path $patchDirectory 'coopbots-batch-pile-details.patch'
    $patches += Join-Path $patchDirectory 'coopbots-stable-tyranny.patch'
    $patches += Join-Path $patchDirectory 'coopbots-stable-suck.patch'
}
$patches += Join-Path $patchDirectory 'coopbots-count-rounds.patch'
$patches += Join-Path $patchDirectory 'coopbots-retained-count.patch'
$patches += Join-Path $patchDirectory 'coopbots-branch-wins.patch'
$patches += Join-Path $patchDirectory 'coopbots-cumulative-loss.patch'
$patches += Join-Path $patchDirectory 'coopbots-blood-cost-order.patch'
$patches += Join-Path $patchDirectory 'coopbots-effect-order.patch'
$patches += Join-Path $patchDirectory 'coopbots-party-explosion.patch'
$patches += Join-Path $patchDirectory 'coopbots-sloth-counter.patch'
$patches += Join-Path $patchDirectory 'coopbots-steam-eruption-root.patch'
$patches += Join-Path $patchDirectory 'coopbots-observed-counters.patch'
$patches += Join-Path $patchDirectory 'coopbots-observed-effects.patch'
$patches += Join-Path $patchDirectory 'coopbots-player-poison-window.patch'
if ($Profile -eq 'beta') { $patches += Join-Path $patchDirectory 'coopbots-empty-arrow-stack.patch' }
if ($Profile -eq 'stable') { $patches += Join-Path $patchDirectory 'coopbots-stable-primal-force.patch' }
$patches += Join-Path $patchDirectory 'coopbots-action-state.patch'
if ($Profile -eq 'stable') { $patches += Join-Path $patchDirectory 'coopbots-stable-series-count.patch' }
$patches += Join-Path $patchDirectory 'coopbots-remove-card-bonuses.patch'
$patches += Join-Path $patchDirectory 'coopbots-living-summons.patch'
$patches += Join-Path $patchDirectory "coopbots-per-applier-$Profile.patch"
$patches += Join-Path $patchDirectory 'coopbots-prevented-autoplay.patch'
$patches += Join-Path $patchDirectory "coopbots-observed-effects-$Profile.patch"
if ($Profile -eq 'stable') { $patches += Join-Path $patchDirectory 'coopbots-stable-vigor.patch' }
$patches += Join-Path $patchDirectory 'coopbots-turn-start-terminal.patch'
$patches += Join-Path $patchDirectory 'coopbots-intercept-facts.patch'
$patches += Join-Path $patchDirectory 'coopbots-projection-rules.patch'
$patches += Join-Path $patchDirectory 'coopbots-revival-cleanup.patch'
$patches += Join-Path $patchDirectory 'coopbots-feral-owner.patch'
$patches += Join-Path $patchDirectory 'coopbots-downed-duration.patch'
$patches += Join-Path $patchDirectory 'coopbots-spawn-relics.patch'
if ($Profile -eq 'stable') { $patches += Join-Path $patchDirectory 'coopbots-stable-reflected-death.patch' }
if ($Profile -eq 'stable') { $patches += Join-Path $patchDirectory 'coopbots-stable-storm-state.patch' }
$patches += Join-Path $patchDirectory 'coopbots-extra-turn-participants.patch'
$patches += Join-Path $patchDirectory 'coopbots-party-turn-hit-history.patch'
$patches += Join-Path $patchDirectory 'coopbots-ritual-order.patch'
$patches += Join-Path $patchDirectory 'coopbots-party-effect-owner.patch'
$patches += Join-Path $patchDirectory "coopbots-card-pairs-$Profile.patch"
if ($Profile -eq 'stable') { $patches += Join-Path $patchDirectory 'coopbots-stable-tempstat-order.patch' }
$patches += Join-Path $patchDirectory 'coopbots-intangible-order.patch'
$patches += Join-Path $patchDirectory 'coopbots-generated-exhaust-cost.patch'
$patches += Join-Path $patchDirectory 'coopbots-party-power-targets.patch'
$patches += Join-Path $patchDirectory 'coopbots-deferred-power-cleanup.patch'
$patches += Join-Path $patchDirectory 'coopbots-party-simulated-life.patch'
$patches += Join-Path $patchDirectory 'coopbots-party-hit-order.patch'
$patches += Join-Path $patchDirectory 'coopbots-menu-selection-identity.patch'
$patches += Join-Path $patchDirectory 'coopbots-fallen-party-powers.patch'
$patches += Join-Path $patchDirectory 'coopbots-rupture-facts.patch'
$patches += Join-Path $patchDirectory 'coopbots-card-damage-deaths.patch'
$patches += Join-Path $patchDirectory 'coopbots-cacophony-counter.patch'
$patches += Join-Path $patchDirectory 'coopbots-cacophony-import.patch'
$patches += Join-Path $patchDirectory 'coopbots-lethal-energy.patch'
$patches += Join-Path $patchDirectory 'coopbots-effect-death-piles.patch'
$patches += Join-Path $patchDirectory 'coopbots-shared-tree.patch'
$patches += Join-Path $patchDirectory 'coopbots-planning-storage.patch'
$patches += Join-Path $patchDirectory $(if ($Profile -eq 'stable') { 'coopbots-planning-blocks-stable.patch' } else { 'coopbots-planning-blocks.patch' })

if ($ExperimentalSnapshotSharing) {
    $patches += Join-Path $patchDirectory 'coopbots-snapshot-allocation.patch'
    $patches += Join-Path $patchDirectory "coopbots-snapshot-enemies-$Profile.patch"
}
$patches += Join-Path $patchDirectory 'coopbots-card-preparation.patch'
$patches += Join-Path $patchDirectory 'coopbots-reuse-seat-page.patch'
$patches += Join-Path $patchDirectory "coopbots-seat-image-$Profile.patch"
$patches += Join-Path $patchDirectory 'coopbots-shared-rng.patch'
if ($extraPatch) { $patches += $extraPatch }

$kernelProject = 'src/CoopBots.Kernel/CoopBots.Kernel.csproj'
if (!(Test-Path -LiteralPath (Join-Path $UpstreamSource $kernelProject))) {
    throw 'Initialize vendor/CoopBots or pass -UpstreamSource with the CoopBots source checkout.'
}
$UpstreamSource = (Resolve-Path -LiteralPath $UpstreamSource).Path
$revision = Invoke-KernelGit $project @('rev-parse', 'HEAD:vendor/CoopBots')

function Get-KernelTree([string]$Repository, [string]$Base, [string[]]$PatchFiles, [switch]$WorkingTree) {
    $index = Join-Path ([IO.Path]::GetTempPath()) "coopsolver-kernel-$([guid]::NewGuid()).index"
    $previousIndex = $env:GIT_INDEX_FILE
    try {
        $env:GIT_INDEX_FILE = $index
        Invoke-KernelGit $Repository @('read-tree', $Base)
        if ($WorkingTree) {
            Invoke-KernelGit $Repository @('add', '-A')
        } else {
            foreach ($file in $PatchFiles) {
                $apply = @('apply', '--cached')
                if ($Profile -eq 'stable' -and (Split-Path -Leaf $file) -eq 'coopbots-managed-workshop.patch') {
                    # CardInstanceState is part of the beta-only Calamity implementation.
                    $apply += '--exclude=src/CoopBots.Kernel/Vendor/Engine/Common/CardInstanceState.cs'
                }
                Invoke-KernelGit $Repository ($apply + $file)
            }
        }
        Invoke-KernelGit $Repository @('write-tree')
    } finally {
        $env:GIT_INDEX_FILE = $previousIndex
        if (Test-Path -LiteralPath $index) { Remove-Item -LiteralPath $index }
    }
}

# Assemble the verified source as a Git tree before materializing it. The cache
# key identifies that exact tree, independent of patch formatting or file names.
$expectedTree = Get-KernelTree $UpstreamSource $revision $patches
$staged = Join-Path $project "work/kernel-source/$Profile-$($expectedTree.Substring(0,16))"
if ($StageOnly -and $OutputDir) {
    # A private snapshot per build keeps SDK intermediates out of the source tree.
    $snapshot = New-Item -ItemType Directory -Path $OutputDir -Force
    $archive = Join-Path $snapshot.FullName "kernel-$expectedTree.zip"
    Invoke-KernelGit $UpstreamSource @('archive', '--format=zip', "--output=$archive", $expectedTree)
    try { [IO.Compression.ZipFile]::ExtractToDirectory($archive, $snapshot.FullName) }
    finally { [IO.File]::Delete($archive) }
    return $snapshot
}
if (!(Test-Path -LiteralPath (Join-Path $staged '.git'))) {
    New-Item -ItemType Directory -Force (Split-Path -Parent $staged) | Out-Null
    $commit = Invoke-KernelGit $UpstreamSource @(
        '-c', 'user.name=CoopSolver Build', '-c', 'user.email=build@coopsolver.invalid',
        'commit-tree', $expectedTree, '-p', $revision, '-m', "Materialize CoopSolver kernel ($Profile)"
    )
    Invoke-KernelGit $UpstreamSource @('worktree', 'add', '--detach', $staged, $commit) | Out-Host
}
if ((Get-KernelTree $staged $expectedTree -WorkingTree) -ne $expectedTree) {
    throw "The materialized kernel source contains local changes at $staged."
}

if ($StageOnly) {
    Get-Item -LiteralPath $staged
    return
}

if (!$OutputDir) { $OutputDir = Join-Path $project 'work/build/kernel' }
$GameData = (Resolve-Path -LiteralPath $GameData).Path
$RitsuLibDir = (Resolve-Path -LiteralPath $RitsuLibDir).Path
$properties = @("-p:STS2DataDir=$GameData", "-p:RitsuLibDir=$RitsuLibDir", '-p:NuGetAudit=false')
if ($Profile -eq 'stable') { $properties += '-p:DefineConstants=COOPSOLVER_GAME_STABLE' }
if ($RitsuLibSharedDir) {
    $properties += "-p:RitsuLibSharedDir=$((Resolve-Path -LiteralPath $RitsuLibSharedDir).Path)"
}
& $Dotnet build (Join-Path $staged $kernelProject) -c Release @properties -o $OutputDir
if ($LASTEXITCODE -ne 0) { throw 'The CoopSolver kernel did not compile.' }
