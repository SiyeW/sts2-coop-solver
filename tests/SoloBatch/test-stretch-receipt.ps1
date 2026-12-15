param([Parameter(Mandatory)][string]$KernelSource)
$ErrorActionPreference = 'Stop'
# Exercise the staged beta mirror, including the stale reference observed in Kaiser Crab.
$src = Get-Content -Raw (Join-Path $KernelSource 'src/CoopBots.Kernel/Vendor/Engine/InCombat/Mirrors/Hooks/Block/StretchPowerMirrors.cs')
$method = [regex]::Match($src,'(?ms)^    private static void Complete\(.*?^    \}').Value
if (!$method) { throw 'Missing StretchPowerMirrors.Complete' }
Add-Type @"
using System;
public static class StretchRegression {
    class CardPlay {}
    class StretchPower { public object Owner = new object(); public int Amount; }
    class State { public CardPlay Play; public bool GaveBlock; public int StartingAmount; }
    class SimulatedCombatState {
        public StretchPower Current;
        public T GetPower<T>(object owner) where T:class => Current?.Owner == owner ? Current as T : null;
        public void SetPowerAmount(StretchPower power, int amount) { Current.Amount = amount; }
    }
    class CombatPredictionSimulator {
        public CombatPredictionSimulator State => this;
        public SimulatedCombatState CombatState = new SimulatedCombatState();
    }
    $method
    public static void Check(int total, bool copied, bool completed, bool block, int expected) {
        var sim = new CombatPredictionSimulator();
        var play = new CardPlay();
        var state = new State { Play = play, StartingAmount = 10, GaveBlock = block };
        var old = new StretchPower { Amount = 10 };
        var active = copied ? new StretchPower { Owner = old.Owner } : old;
        active.Amount = total;
        sim.CombatState.Current = active;
        Complete(sim, old, state, new CardPlay(), true);
        if (state.Play != play || active.Amount != total) throw new Exception("Nested play consumed outer bonus");
        Complete(sim, old, state, play, completed);
        Complete(sim, old, state, play, completed);
        if (active.Amount != expected || state.Play != null || state.GaveBlock || state.StartingAmount != 0)
            throw new Exception("Expected " + expected + ", got " + active.Amount);
    }
}
"@
[StretchRegression]::Check(20,$true,$true,$true,10)
[StretchRegression]::Check(20,$false,$true,$true,10)
[StretchRegression]::Check(10,$false,$true,$true,0)
[StretchRegression]::Check(20,$true,$false,$true,20)
[StretchRegression]::Check(20,$true,$true,$false,20)
[StretchRegression]::Check(5,$true,$true,$true,0)
