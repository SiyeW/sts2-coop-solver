using System;
using System.Collections.Generic;
using System.Linq;
using CoopBots.Kernel;

namespace CoopSolver;

internal sealed partial class BattleExchange
{
    private static readonly bool auditTree=Environment.GetEnvironmentVariable("COOP_AUDIT_TREE")=="1";
    private sealed record Branch(SeedRoute Seed,InteractiveSearch.Line Line,KernelSession Root);
    private Branch? pendingBranch;
    private Position? desiredPath;
    private sealed record PathSnapshot(Position Node,KernelSession? Root,KernelSession State,KernelTeamSearch.Action[] Actions,
        TreeStep?[] Recipes,KernelPlanningState[] Trail,RouteDeaths Events,string[] Risks);
    private PathSnapshot? connectedPath;

    // One cursor on the branch actually taken. MatchGroup calls Append only
    // after all inputs, targets and choices reached the observed position.
    private sealed class PathBuilder(KernelSession origin)
    {
        private readonly RouteDeaths deaths=new(origin);
        private readonly HashSet<string> risks=new();
        internal readonly HashSet<MegaCrit.Sts2.Core.Models.CardModel> PriorCards=
            origin.PlanningState(origin.Party.Select(p=>p.NetId)).CardIdentities();
        private readonly List<KernelTeamSearch.Action> actions=new();
        private readonly List<TreeStep?> recipes=new();
        internal readonly List<KernelPlanningState> Trail=new();
        private KernelSession? tip;
        internal void Append(KernelSession after,KernelTeamSearch.Action input)
        {
            deaths.Observe(after,actions.Count,input);
            ReplayCoverage.Collect(after,risks);
            actions.Add(input);
            Trail.Add(after.PlanningState(origin.Party.Select(p=>p.NetId)));
            tip=after;
        }
        internal bool Advance(TreeStep[] steps,KernelSession state)
        {
            if(!ReferenceEquals(tip,state) || actions.Count!=recipes.Count+steps.Length || steps.Length==0)return false;
            recipes.AddRange(steps);
            return true;
        }
        internal PathSnapshot Freeze(Position node,KernelSession? root)=>new(node,root,tip!,actions.ToArray(),
            recipes.ToArray(),Trail.ToArray(),new RouteDeaths(deaths),risks.ToArray());
    }

    // Both ordinary advancement and recovery across transient boards commit
    // the same edge. A single edge may cover several recorded inputs.
    private bool Attach(int parent,int index,Position node,KernelSession state,TreeStep[] steps,PathBuilder? path)
    {
        PathSnapshot? snapshot=null;
        if(path!=null && At(index+1)==null)
        {
            KernelSession? exact=null;
            if(node.SearchRoot?.TryGetTarget(out var actual)==true)
            {
                var captured=actual.PlanningState(actual.Party.Select(p=>p.NetId));
                if(path.Trail[^1].Matches(captured,path.PriorCards))exact=actual;
                else if(auditTree)RouteTrace.Write("tree_mismatch",new {index,why=path.Trail[^1].FirstMismatch(captured)});
            }
            snapshot=path.Freeze(node,exact);
        }
        lock(positions)
        {
            if(!ReferenceEquals(At(index),node) || parent<0 || parent>=index)return false;
            var previous=positions[parent];
            if(parent!=0 && previous.Parent==null)return false;
            node.Parent=previous;
            node.IncomingSteps=steps;
            node.Connected=true;
            Observe(node,state);
            if(!ReferenceEquals(positions[^1],node))return true;
            connectedPath=snapshot;
            // A winner can arrive before the receipt. Complete that handoff
            // here, even if another candidate is still being replayed.
            if(!auditTree && snapshot?.Root!=null && pendingBranch is {} branch &&
                ReferenceEquals(branch.Root,snapshot.Root) && priorityPromotion is {} waiting &&
                ReferenceEquals(waiting.Position,node) && ReferenceEquals(waiting.Route,branch.Seed) &&
                ReturnWin(snapshot,branch.Line) is {} winner)
            {
                PublishLine(winner);
                priorityPromotion=null;
                pendingBranch=null;
            }
            return true;
        }
    }

    private InteractiveSearch.Line? ReturnWin(PathSnapshot path,InteractiveSearch.Line tail)
    {
        if(path.Root==null || path.Risks.Length!=0 || tail.Rounds is not {Length:>0} rounds || tail.Ending is not {} end ||
            tail.Steps.Length!=tail.Recipes.Length || tail.Trail.Length!=tail.Steps.Length ||
            path.State.TurnNumber!=rounds[0].Round || tail.TrimmedRecovery!=0 || tail.TrimmedPotionUses!=0 ||
            tail.CorrectedThrough!=0 || tail.VerifiedPrefix || !ReferenceEquals(positions[^1],path.Node) ||
            !GoalResult.TryConnect(Opening,path.State,path.Root,end,out var goal))return null;
        int n=path.Actions.Length;
        var prefix=path.Events.PrefixRounds();
        var all=new HudRoundHp[prefix.Length-1+rounds.Length];
        Array.Copy(prefix,all,prefix.Length-1);
        Dictionary<int,T>? Shift<T>(Dictionary<int,T>? prior,Dictionary<int,T>? next)
        {
            if(next==null || next.Count==0)return prior??next;
            var merged=prior==null?new Dictionary<int,T>():new(prior);
            foreach(var pair in next)merged.Add(pair.Key+n,pair.Value);
            return merged;
        }
        static int[]? Sum(int[]? x,int[]? y)=>x==null?y:y==null?x:x.Zip(y,(a,b)=>a+b).ToArray();
        for(int i=0;i<rounds.Length;i++)
        {
            var a=i==0?prefix[^1]:null;
            var b=rounds[i];
            if(b.Loss.Length!=Opening.Party.Count || b.EndHp.Length!=Opening.Party.Count)return null;
            all[prefix.Length-1+i]=b with {
                Loss=Sum(a?.Loss,b.Loss)!,Damage=Sum(a?.Damage,b.Damage),
                Recovered=Sum(a?.Recovered,b.Recovered),Potions=Sum(a?.Potions,b.Potions),
                CardDamage=Shift(a?.CardDamage,b.CardDamage),EnergyAfter=Shift(a?.EnergyAfter,b.EnergyAfter),
                StepDamage=Shift(a?.StepDamage,b.StepDamage),DamageNotes=Shift(a?.DamageNotes,b.DamageNotes),
                UnassignedDamage=Shift(a?.UnassignedDamage,b.UnassignedDamage),
                EndLoss=Shift(a?.EndLoss,b.EndLoss),Revives=Shift(a?.Revives,b.Revives)};
        }
        // Combine the same cumulative counters as DeathSaves.WithInventory.
        // Display rows need not attribute every potion or revival to a step.
        var ending=end with {
            ConsumablePreservationPremium=end.ConsumablePreservationPremium+
                Opening.Party.Sum(p=>path.State.Hp(p.Creature)-Opening.Hp(p.Creature))+
                DeathSaves.DamageSince(Opening,path.State),
            ResourcesConsumed=end.ResourcesConsumed+DeathSaves.UsedBottles(path.State)-DeathSaves.UsedBottles(Opening),
            RoundsSurvived=path.State.RoundsAdvanced+end.RoundsSurvived-path.Root.RoundsAdvanced};
        GoalResult.Tag(ending,goal);
        var formations=path.Events.Formations().ToList();
        foreach(var form in tail.Formations??[])
            if(formations.Count==0 || !formations[^1].Enemies.SequenceEqual(form.Enemies))
                formations.Add(form with {Start=form.Start+n});
        if(RouteTrace.Detailed)RouteTrace.Write("tree_return",new {prefix=n,suffix=tail.Steps.Length,auditTree});
        return new([..path.Actions,..tail.Steps],[..path.Trail,..tail.Trail],ending,tail.EndTurn,tail.Hp,
            tail.EnemyCount,tail.EnemyHp,tail.Bottles,[],0,ConnectedWork,0,all[0].EndHp,
            [..path.Recipes,..tail.Recipes],Kills:[..path.Events.Freeze(),..(tail.Kills??[]).Select(k=>k with {Step=k.Step+n})],
            Rounds:all,Formations:formations.ToArray());
    }

    private static void AuditReturn(InteractiveSearch.Line direct,InteractiveSearch.Line replayed)
    {
        var a=direct.Ending!;var b=replayed.Ending!;
        bool terminal=GoalResult.For(a)==GoalResult.For(b) && a.MatchesEndingFacts(b) && a.PostCombatHp.SequenceEqual(b.PostCombatHp) &&
            a.ResourcesConsumed==b.ResourcesConsumed && a.ConsumablePreservationPremium==b.ConsumablePreservationPremium &&
            a.RoundsSurvived==b.RoundsSurvived && direct.EndTurn==replayed.EndTurn && direct.Bottles==replayed.Bottles;
        bool actions=direct.Steps.Length==replayed.Steps.Length && direct.Steps.Zip(replayed.Steps,SameInput).All(v=>v);
        var x=System.Text.Json.JsonSerializer.Serialize(direct.Rounds);
        var y=System.Text.Json.JsonSerializer.Serialize(replayed.Rounds);
        bool rounds=x==y;
        int offset=0;
        if(!rounds)while(offset<Math.Min(x.Length,y.Length) && x[offset]==y[offset])offset++;
        string? Detail(string value)=>rounds?null:value[Math.Max(0,offset-36)..Math.Min(value.Length,offset+48)];
        RouteTrace.Write("tree_audit",new {terminal,actions,rounds,steps=direct.Steps.Length,left=Detail(x),right=Detail(y)});
    }
}
