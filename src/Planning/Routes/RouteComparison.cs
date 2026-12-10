using System;
using System.Collections.Generic;
using System.Linq;
using CoopBots.Kernel;
namespace CoopSolver;

internal static class RouteComparison
{
    internal static double HealthValue(TerminalRecord ending)
        => ending.PostCombatHp.Sum()+ending.RankedVictoryRelicHeal-ending.ConsumablePreservationPremium;
    internal static int Compare(TerminalRecord a,TerminalRecord b)
    {
        if(a is {Victory:false,Verified:true} && b is {Victory:false,Verified:true} && a.RemainingEnemyHp!=b.RemainingEnemyHp)
            return b.RemainingEnemyHp.CompareTo(a.RemainingEnemyHp);
        if(a is not {Victory:true,Verified:true} || b is not {Victory:true,Verified:true})
            return TerminalComparer.Compare(a,b,KernelPotionPolicy.Objective);
        int theft=b.OutstandingStolenResource.CompareTo(a.OutstandingStolenResource);
        if(theft!=0)return theft;
        int hp=HealthValue(a).CompareTo(HealthValue(b));
        if(hp!=0)return hp;
        int bottles=b.ResourcesConsumed.CompareTo(a.ResourcesConsumed);
        return bottles!=0?bottles:a.PostCombatHp.Sum().CompareTo(b.PostCombatHp.Sum());
    }

    internal static int ComparePlans(TerminalRecord a,int stepsA,TerminalRecord b,int stepsB,HudRoundHp[]? roundsA=null,HudRoundHp[]? roundsB=null)
    {
        int primary=Compare(a,b);
        if(primary!=0 || !a.Victory || !b.Victory || a.ResourcesConsumed!=b.ResourcesConsumed ||
            a.ConsumablePreservationPremium!=b.ConsumablePreservationPremium || !a.PostCombatHp.SequenceEqual(b.PostCombatHp))
            return primary;
        int rounds=b.RoundsSurvived.CompareTo(a.RoundsSurvived);
        if(rounds!=0)return rounds;
        if(roundsA!=null && roundsB!=null && roundsA.Length==roundsB.Length)
        {
            for(int i=0;i<roundsA.Length;i++)
            {
                var x=roundsA[i];var y=roundsB[i];
                if(x.Round!=y.Round || x.EnemyHp==null || y.EnemyHp==null)break;
                int progress=y.EnemyHp.Value.CompareTo(x.EnemyHp.Value);
                if(progress!=0)return progress;
            }
        }
        return stepsB.CompareTo(stepsA);
    }

    internal static int CompareLines(InteractiveSearch.Line a,InteractiveSearch.Line b)=>
        ComparePlans(a.Ending!,a.Steps.Length,b.Ending!,b.Steps.Length,a.Rounds,b.Rounds);

    internal static int CompareRecommendations(TerminalRecord a,int stepsA,TerminalRecord b,int stepsB,
        HudRoundHp[]? roundsA=null,HudRoundHp[]? roundsB=null,GoalResult? goalA=null,GoalResult? goalB=null)
    {
        if(!SearchCapacity.KeepEqualRecommendations)return ComparePlans(a,stepsA,b,stepsB,roundsA,roundsB);
        int primary=Compare(a,b);
        if(primary!=0 || !a.Victory || !b.Victory)return primary;
        goalA??=GoalResult.For(a);goalB??=GoalResult.For(b);
        if(goalA!=null && goalB!=null && goalA.Kind==goalB.Kind)
        {
            int objective=goalB.CompareLoss(goalA);
            if(objective!=0)return objective;
        }
        if(roundsA!=null && roundsB!=null && a.PostCombatHp.SequenceEqual(b.PostCombatHp))
        {
            int lossA=roundsA.Sum(round=>round.Loss.Sum()),lossB=roundsB.Sum(round=>round.Loss.Sum());
            if(lossA!=lossB)return ComparePlans(a,stepsA,b,stepsB,roundsA,roundsB);
        }
        return 0;
    }

    internal static int CompareRecommendedLines(InteractiveSearch.Line a,InteractiveSearch.Line b)=>
        CompareRecommendations(a.Ending!,a.Steps.Length,b.Ending!,b.Steps.Length,a.Rounds,b.Rounds);

    private static bool SameList<T>(IReadOnlyList<T>? a,IReadOnlyList<T>? b)=>
        ReferenceEquals(a,b) || a!=null && b!=null && a.SequenceEqual(b);
    internal static bool SameChoices(IReadOnlyList<KernelChoice>? a,IReadOnlyList<KernelChoice>? b)
    {
        if(ReferenceEquals(a,b))return true;
        if(a==null || b==null || a.Count!=b.Count)return false;
        for(int i=0;i<a.Count;i++)
        {
            var x=a[i];var y=b[i];
            if(ReferenceEquals(x,y))continue;
            if(x.Owner!=y.Owner || x.Source!=y.Source || x.Effect!=y.Effect || x.Pile!=y.Pile || x.Context!=y.Context ||
                x.Minimum!=y.Minimum || x.Maximum!=y.Maximum || x.RequestedMinimum!=y.RequestedMinimum ||
                x.RequestedMaximum!=y.RequestedMaximum || x.MenuSource!=y.MenuSource || x.Timing!=y.Timing ||
                x.NativeRound!=y.NativeRound || x.PlayerTurnNumber!=y.PlayerTurnNumber ||
                !SameList(x.Cards,y.Cards) || !SameList(x.Options,y.Options))return false;
        }
        return true;
    }
    private static bool SameTurn(KernelTurnStartChoiceContract? a,KernelTurnStartChoiceContract? b)=>
        ReferenceEquals(a,b) || a!=null && b!=null && a.FromRound==b.FromRound && a.ToRound==b.ToRound &&
        a.Complete==b.Complete && a.OwnersTurnNumbers.Count==b.OwnersTurnNumbers.Count &&
        a.OwnersTurnNumbers.All(p=>b.OwnersTurnNumbers.TryGetValue(p.Key,out int n) && n==p.Value) && SameChoices(a.Choices,b.Choices);
    internal static bool SameAction(KernelTeamSearch.Action? a,KernelTeamSearch.Action? b)
    {
        if(a==null || b==null)return false;
        return ReferenceEquals(a,b) || ReferenceEquals(a.Player,b.Player) && ReferenceEquals(a.Card,b.Card) &&
            ReferenceEquals(a.Target,b.Target) && (ReferenceEquals(a.Potion,b.Potion) || CapturedBelt.SameGenerated(a.Potion,b.Potion)) && a.EndTurn==b.EndTurn &&
            a.CardStateKey==b.CardStateKey && a.CardStateOccurrence==b.CardStateOccurrence &&
            SameList(a.ChoiceOrdinals,b.ChoiceOrdinals) && SameChoices(a.Choices,b.Choices) && SameTurn(a.TurnStartChoices,b.TurnStartChoices);
    }
}
