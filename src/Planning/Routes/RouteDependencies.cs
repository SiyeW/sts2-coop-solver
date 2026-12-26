using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using CoopBots.Kernel;
using CoopBots.Kernel.Vendor;
using CoopBots.Kernel.Vendor.Engine.InCombat.Simulation;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Models;

namespace CoopSolver;

// Analyze a fixed sequence from a verified route. Equivalent states share a
// node. Distinct arrivals keep their own continuations until the round settles.
internal static class RouteDependencies
{
    internal readonly record struct Edge(int Before,int After);
    internal sealed record OriginalOrder(KernelSession End,KillPath[] Kills,KernelSession? Settled=null);
    internal delegate bool SettleRound(KernelSession end,out KernelSession settled,out string reason);
    internal readonly record struct ActionReading(ulong Before,int Energy,int Damage);
    internal readonly record struct ReadingPoint(ulong Progress,int Id);
    internal readonly record struct DamageTransition(ReadingPoint Before,ReadingPoint After,int[] BySeat);
    internal readonly record struct ActionDisplay(int? Energy,int? Damage,int[]? EnergyValues=null,int[]? DamageValues=null);
    internal sealed record ActionReadings(ulong[] Radix,int[] LaneLengths,int[] Consumed,ActionReading[][] Actions,
        DamageTransition[]? DamageTransitions=null)
    {
        internal ActionReadings Retain(IEnumerable<int> steps,int[] consumed)
            =>this with {Actions=steps.Select(step=>Actions.ElementAtOrDefault(step)??Array.Empty<ActionReading>()).ToArray(),
                Consumed=Consumed.Zip(consumed,(prior,added)=>prior+added).ToArray()};

        internal ActionDisplay At(int step)
        {
            if((uint)step>=(uint)Actions.Length || Actions[step].Length==0)return default;
            var readings=Actions[step];
            if(readings.Length==1)return new(readings[0].Energy,readings[0].Damage);
            var energy=new SortedSet<int>();
            var damage=new SortedSet<int>();
            foreach(var reading in readings)
                if(ExtendsConsumed(reading.Before))
                {energy.Add(reading.Energy);damage.Add(reading.Damage);}
            if(energy.Count==0)return default;
            return new(energy.Min,damage.Min,
                energy.Count>1?energy.ToArray():null,damage.Count>1?damage.ToArray():null);
        }

        private bool ExtendsConsumed(ulong progress)
        {
            for(int seat=0;seat<Consumed.Length;seat++)
                if(progress/Radix[seat]%((ulong)LaneLengths[seat]+1)<(ulong)Consumed[seat])return false;
            return true;
        }

        // Each transition is in increasing progress order. Propagate each
        // player's attainable totals along complete, legal paths from the
        // actual prefix. Values for different players are not independent.
        internal HudDamageOptions[]? RoundDamageValues(int[]? closing=null)
        {
            if(DamageTransitions==null)return null;
            // Keep one additional value to detect a longer list. Since
            // each edge adds a fixed amount, later paths cannot promote
            // an omitted value ahead of the retained values on that path.
            const int shown=5;
            ulong begin=0,end=0;
            for(int i=0;i<Radix.Length;i++)
            {
                begin+=Radix[i]*(ulong)Consumed[i];
                end+=Radix[i]*(ulong)LaneLengths[i];
            }
            var totals=new Dictionary<ReadingPoint,SortedSet<int>[]>();
            foreach(var edge in DamageTransitions)
            {
                if(!totals.TryGetValue(edge.Before,out var previous))
                {
                    if(edge.Before.Progress!=begin)continue;
                    totals.Add(edge.Before,previous=Radix.Select(_=>new SortedSet<int>{0}).ToArray());
                }
                if(!totals.TryGetValue(edge.After,out var next))
                    totals.Add(edge.After,next=Radix.Select(_=>new SortedSet<int>()).ToArray());
                for(int i=0;i<next.Length;i++)
                {
                    int amount=edge.BySeat.ElementAtOrDefault(i);
                    foreach(int value in previous[i])
                        if(next[i].Add(value+amount) && next[i].Count>shown+1)next[i].Remove(next[i].Max);
                }
            }
            var final=Radix.Select(_=>new SortedSet<int>()).ToArray();
            foreach(var (point,values) in totals)
                if(point.Progress==end)
                    for(int seat=0;seat<final.Length;seat++)
                        foreach(int value in values[seat])
                            if(final[seat].Add(value) && final[seat].Count>shown+1)final[seat].Remove(final[seat].Max);
            if(final.All(values=>values.Count<=1))return null;
            return final.Select((values,seat)=>new HudDamageOptions(values.Take(shown)
                .Select(value=>value+(closing?.ElementAtOrDefault(seat)??0)).ToArray(),values.Count>shown)).ToArray();
        }
    }
    internal sealed record KillPath(int Step,[property:System.Text.Json.Serialization.JsonIgnore] Creature Enemy,int[] Before);
    internal sealed record Result(bool Verified,Edge[] Dependencies,int SimulatedActions,int Checks,string? Reason,
        KillPath[]? Kills=null,ActionReadings? Readings=null,bool OriginalOrderVerified=false);

    internal static Result Analyze(KernelSession root,IReadOnlyList<KernelTeamSearch.Action> actions,
        IReadOnlyList<TreeStep?> recipes,int actionBudget)
    {
        Result? value=null;
        foreach(var _ in new Analysis(root,actions,recipes,actionBudget).Run(result=>value=result)){}
        return value!;
    }

    internal static IEnumerable<bool> AnalyzeSteps(KernelSession root,IReadOnlyList<KernelTeamSearch.Action> actions,
        IReadOnlyList<TreeStep?> recipes,int actionBudget,Action<Result> complete,SettleRound? settleRound=null,
        OriginalOrder? verifiedOriginal=null,Action<int>? progress=null)=>
        new Analysis(root,actions,recipes,actionBudget,settleRound).Run(complete,verifiedOriginal,progress);

    internal static bool HasReplayRisk(KernelSession state)=>
        state.LastActionHadEnvironmentalRisk && !string.IsNullOrWhiteSpace(state.LastActionRiskDetail);

    internal static bool ReplayAction(KernelSession from,KernelTeamSearch.Action action,TreeStep? recipe,
        out KernelSession to,out string reason)
    {
        to=from;
        if(from.HasTerminal){reason="动作执行前战斗已结束";return false;}
        to=from.ForkForReplay();
        if(recipe!=null)recipe=ActionFrontier.RebindEquivalent(to,recipe,action.CardStateOccurrence);
        if(!ActionFrontier.ReplayRecorded(from,ref to,action,ref recipe,out _,out reason))return false;
        // A later, settled snapshot cannot certify an earlier unsupported effect.
        if(HasReplayRisk(to))
        {
            reason=to.LastActionRiskDetail;
            return false;
        }
        return true;
    }

    internal static void RecordOriginalKills(KernelSession before,KernelSession after,int step,int[] progress,
        List<KillPath> kills)=>Analysis.RecordKills(before,after,step,progress,
            ((SimulatedCombatState)after.Simulator.State.CombatState).KnownEnemies,kills);

    private sealed record Trace(int Action,Trace? Previous);
    private sealed record Point(KernelSession State,Trace? Path,ReadingPoint Position,Point? Alternate=null)
    {
        internal KernelPlanningState? Evidence;
    }
    private sealed record Conflict(Trace Path,Trace? Other,string Reason);

    private sealed class Analysis
    {
        private readonly KernelSession root;
        private readonly IReadOnlyList<KernelTeamSearch.Action> actions;
        private readonly IReadOnlyList<TreeStep?> recipes;
        private readonly int budget;
        private readonly SettleRound? settleRound;
        private readonly ulong[] seats;
        private readonly int[] lane,ordinal;
        private readonly int[][] queues;
        private readonly ulong[] radix;
        private readonly List<Edge> dependencies=new();
        private KernelPlanningState? expected,expectedSettled;
        private OriginalOrder? original;
        private int[]? expectedClosingDamage;
        private IReadOnlySet<CardModel>? originalCards;
        private Creature[] killTargets=Array.Empty<Creature>();
        private KillPath[] provedKills=Array.Empty<KillPath>();
        private ActionReadings? provedReadings;
        private int visited,spent,checks,visitLimit;
        private bool exhausted,tooLarge;
        // A candidate dependency changes which moves are permitted. It does not
        // change the result of replaying an identical move on the same frozen state.
        private const int RetainedReplays=384;
        private readonly Dictionary<(KernelSession State,int Action),(KernelSession? Result,string Reason)> replayCache=new();
        private readonly Queue<(KernelSession State,int Action)> replayOrder=new();
        private readonly ConditionalWeakTable<KernelSession,KernelPlanningState> evidenceCache=new();

        internal Analysis(KernelSession root,IReadOnlyList<KernelTeamSearch.Action> actions,
            IReadOnlyList<TreeStep?> recipes,int budget,SettleRound? settleRound=null)
        {
            this.root=root;this.actions=actions;this.recipes=recipes;this.budget=visitLimit=budget;this.settleRound=settleRound;
            seats=root.Party.Select(p=>p.NetId).ToArray();
            lane=new int[actions.Count];ordinal=new int[actions.Count];
            var lists=seats.Select(_=>new List<int>()).ToArray();
            for(int i=0;i<actions.Count;i++)
            {
                int actor=Array.IndexOf(seats,actions[i].Player.NetId);
                if(actor<0)throw new ArgumentException("Route actor is absent from the battle.",nameof(actions));
                var list=lists[actor];
                lane[i]=actor;ordinal[i]=list.Count;list.Add(i);
            }
            queues=lists.Select(p=>p.ToArray()).ToArray();radix=new ulong[seats.Length];
            ulong place=1;
            for(int i=0;i<queues.Length;i++)
            {
                radix[i]=place;
                ulong size=(ulong)queues[i].Length+1;
                if(place>ulong.MaxValue/size){tooLarge=true;break;}
                place*=size;
            }
        }

        internal IEnumerable<bool> Run(Action<Result> complete,OriginalOrder? verifiedOriginal=null,Action<int>? progress=null)
        {
            bool originalVerified=false;
            Result Fallback(string reason)=>new(false,Array.Empty<Edge>(),spent,checks,reason,OriginalOrderVerified:originalVerified);
            if(verifiedOriginal==null)
            {
                var original=root;
                var kills=new List<KillPath>();
                var counts=new int[seats.Length];
                for(int i=0;i<actions.Count;i++)
                {
                    if(!Replay(original,i,out var next,out var reason))
                    {
                        var action=actions[i];
                        string move=action.Card?.Id.Entry??action.Potion?.Id.Entry??"结束回合";
                        complete(Fallback(exhausted?"达到验证预算":
                            $"原路线未通过复核：#{i+1} P{lane[i]+1} {move}，{reason}"));
                        yield break;
                    }
                    RecordOriginalKills(original,next,i,counts,kills);
                    counts[lane[i]]++;original=next;progress?.Invoke(i+1);yield return false;
                }
                verifiedOriginal=new(original,kills.ToArray());
            }
            else
            {
                // Retain the same logical validation budget for imported proofs.
                if(actions.Count>budget){complete(Fallback("达到验证预算"));yield break;}
                visited=actions.Count;
            }
            if(settleRound!=null && verifiedOriginal.Settled==null)
            {
                if(!Replay(verifiedOriginal.End,-1,out var settled,out var reason))
                {complete(Fallback("原路线未通过复核："+reason));yield break;}
                verifiedOriginal=verifiedOriginal with {Settled=settled};
                yield return false;
            }
            originalVerified=true;
            progress?.Invoke(actions.Count+(settleRound==null?0:1));
            if(queues.Count(queue=>queue.Length>0)<2)
            {complete(new(true,Array.Empty<Edge>(),spent,checks,null,verifiedOriginal.Kills));yield break;}
            killTargets=verifiedOriginal.Kills.Select(kill=>kill.Enemy).Distinct().ToArray();
            original=verifiedOriginal;
            expected=Evidence(verifiedOriginal.End);
            if(verifiedOriginal.Settled is {} settledRound)expectedSettled=Evidence(settledRound);
            if(tooLarge || !expected.Reusable)
            {
                if(tooLarge)complete(Fallback("动作进度组合超出验证范围"));
                else
                {
                    string detail=expected.FirstMismatch(expected)??"";
                    Godot.GD.Print("[CoopSolver] Round endpoint comparison: "+detail);
                    var reason=System.Text.RegularExpressions.Regex.Match(detail,@"expectedReason=(?<reason>\S+)").Groups["reason"].Value;
                    complete(Fallback("原路线终点缺少可比较的盘面"+(reason.Length==0?"":"，"+reason)));
                }
                yield break;
            }
            originalCards=root.PlanningState(seats).CardIdentities();
            // Reserve part of a large action budget for proving a narrower graph.
            // The original order still needs a complete validation pass to collect
            // damage, kills, readings and the settled endpoint.
            if(budget>=512 && actions.Count+1<=budget/4)
                visitLimit=budget-budget/4;
            for(;;)
            {
                Conflict? conflict=null;
                foreach(var tick in Validate(value=>conflict=value))yield return tick;
                if(exhausted && visitLimit<budget)
                {
                    visitLimit=budget;
                    exhausted=false;
                    dependencies.Clear();
                    // Each lane is ordered already. Edges at every lane change
                    // therefore admit exactly the original sequence. Relax() below
                    // removes constraints only after all new orders pass Validate.
                    for(int i=1;i<lane.Length;i++)
                        if(lane[i-1]!=lane[i])dependencies.Add(new Edge(i-1,i));
                    conflict=null;
                    foreach(var tick in Validate(value=>conflict=value))yield return tick;
                    if(conflict!=null){complete(Fallback(conflict.Reason));yield break;}
                }
                if(exhausted){complete(Fallback("达到换序验证预算"));yield break;}
                if(conflict==null)break;
                if(ChooseDependency(conflict) is not {} edge){complete(Fallback(conflict.Reason));yield break;}
                dependencies.Add(edge);
            }
            visitLimit=budget;
            // Lane order already holds. An edge may be necessary while its
            // endpoints are unnecessarily restrictive. Widen the allowed
            // schedules only after verifying the resulting graph.
            foreach(var edge in dependencies.OrderBy(e=>ordinal[e.After]).ThenByDescending(e=>ordinal[e.Before])
                .ThenBy(e=>e.Before).ThenBy(e=>e.After).ToArray())
            {
                Edge? retained=edge;
                foreach(var tick in Relax(edge,EarlySources(edge).Prepend(null),value=>retained=value))
                    yield return tick;
                if(exhausted)break;
                if(retained is {} remaining)
                    foreach(var tick in Relax(remaining,LateTargets(remaining),_=>{}))
                        yield return tick;
                if(exhausted)break;
            }
            complete(new(true,dependencies.OrderBy(e=>e.After).ThenBy(e=>e.Before).ToArray(),spent,checks,
                exhausted?"已验证，箭头简化达到预算":null,provedKills,provedReadings));
        }

        private IEnumerable<Edge?> EarlySources(Edge edge)=>queues[lane[edge.Before]]
            .Take(ordinal[edge.Before]).Select(step=>(Edge?)new Edge(step,edge.After));

        private IEnumerable<Edge?> LateTargets(Edge edge)=>queues[lane[edge.After]]
            .Skip(ordinal[edge.After]+1).Reverse().Select(step=>(Edge?)new Edge(edge.Before,step));

        private IEnumerable<bool> Relax(Edge edge,IEnumerable<Edge?> candidates,Action<Edge?> retain)
        {
            int index=dependencies.IndexOf(edge);
            dependencies.RemoveAt(index);
            foreach(var candidate in candidates)
            {
                if(candidate is {} replacement)
                {
                    if(dependencies.Contains(replacement))continue;
                    dependencies.Insert(index,replacement);
                }
                Conflict? conflict=null;
                foreach(var tick in Validate(value=>conflict=value))yield return tick;
                if(!exhausted && conflict==null){retain(candidate);yield break;}
                if(candidate.HasValue)dependencies.RemoveAt(index);
                if(exhausted)break;
            }
            dependencies.Insert(index,edge);
            retain(edge);
        }

        private bool Replay(KernelSession from,int i,out KernelSession to,out string reason)
        {
            if(visited>=visitLimit){to=from;exhausted=true;reason="达到验证预算";return false;}
            visited++;
            var key=(from,i);
            if(replayCache.TryGetValue(key,out var saved))
            {
                to=saved.Result??from;reason=saved.Reason;
                return saved.Result!=null;
            }
            spent++;
            bool ok=i<0?settleRound!(from,out to,out reason):
                ReplayAction(from,actions[i],recipes.ElementAtOrDefault(i),out to,out reason);
            if(replayOrder.Count==RetainedReplays)replayCache.Remove(replayOrder.Dequeue());
            replayOrder.Enqueue(key);
            replayCache.Add(key,(ok?to:null,reason));
            return ok;
        }

        private IEnumerable<bool> Validate(Action<Conflict?> complete)
        {
            checks++;
            var requirements=Enumerable.Range(0,actions.Count).Select(_=>new List<int>()).ToArray();
            foreach(var edge in dependencies)requirements[edge.After].Add(edge.Before);
            var kills=new List<KillPath>();
            var readings=new List<ActionReading>?[actions.Count];
            var transitions=new List<DamageTransition>();
            var knownDamage=new int[]?[actions.Count];
            bool variableDamage=false;
            var active=new Dictionary<ulong,Point>{{0,new(root,null,new(0,0))}};
            var progress=new int[seats.Length];
            int nextId=1;
            for(int depth=0;depth<actions.Count;depth++)
            {
                var next=new Dictionary<ulong,Point>();
                foreach(var (key,points) in active)
                {
                    for(int actor=0;actor<seats.Length;actor++)
                        progress[actor]=(int)(key/radix[actor]%((ulong)queues[actor].Length+1));
                    for(Point? point=points;point!=null;point=point.Alternate)
                    for(int actor=0;actor<seats.Length;actor++)
                    {
                        if(progress[actor]>=queues[actor].Length)continue;
                        int action=queues[actor][progress[actor]];
                        if(requirements[action].Any(before=>progress[lane[before]]<=ordinal[before]))continue;
                        var trace=new Trace(action,point.Path);
                        if(!Replay(point.State,action,out var state,out var reason))
                        {complete(new(trace,null,reason));yield break;}
                        var bySeat=DamageAfter(point.State,state);
                        if(knownDamage[action] is not {} known)knownDamage[action]=bySeat;
                        else if(!variableDamage)variableDamage=!known.SequenceEqual(bySeat);
                        ulong target=key+radix[actor];
                        if(!actions[action].EndTurn)
                            (readings[action]??=new()).Add(new(key,state.Energy(actions[action].Player),
                                bySeat.Sum()));
                        RecordKills(point.State,state,action,progress,killTargets,kills);
                        next.TryGetValue(target,out var prior);
                        var equivalent=prior;
                        KernelPlanningState? evidence=null;
                        if(prior!=null)
                        {
                            evidence=Evidence(state);
                            while(equivalent!=null && !Same(equivalent.Evidence??=Evidence(equivalent.State),evidence))
                                equivalent=equivalent.Alternate;
                            if(equivalent==null && (!evidence.Reusable || !prior.Evidence!.Reusable))
                            {
                                complete(new(trace,prior.Path,"换序后缺少可比较的盘面"));
                                yield break;
                            }
                        }
                        if(equivalent==null)
                            next[target]=equivalent=new(state,trace,new(target,nextId++),prior){Evidence=evidence};
                        transitions.Add(new(point.Position,equivalent.Position,bySeat));
                        yield return false;
                    }
                }
                active=next;
            }
            if(active.Count==0)
                throw new InvalidOperationException("No complete action order reaches the end of the round.");
            foreach(var points in active.Values)
            for(Point? point=points;point!=null;point=point.Alternate)
            {
                var actual=point.Evidence??=Evidence(point.State);
                if(Same(expected!,actual) || point.Path==null)continue;
                // Distinct ordered effects sometimes expire on turn end. Play
                // the real closing action on this branch before ruling it out.
                if(expectedSettled is {Reusable:true} settledEvidence &&
                    actual.Reusable && SameClosingInputs(original!.End,point.State))
                {
                    if(!Replay(point.State,-1,out var settled,out var reason))
                    {complete(new(point.Path,null,reason));yield break;}
                    yield return false;
                    expectedClosingDamage??=DamageAfter(original.End,original.Settled!);
                    if(Same(settledEvidence,Evidence(settled)) &&
                        expectedClosingDamage.SequenceEqual(DamageAfter(point.State,settled)))continue;
                }
                complete(new(point.Path,null,actual.Reusable?"重排后的段末与原路线不同":"换序后缺少可比较的盘面"));
                yield break;
            }
            provedKills=kills.ToArray();
            provedReadings=new(radix,queues.Select(queue=>queue.Length).ToArray(),new int[seats.Length],
                readings.Select(CompactReadings).ToArray(),variableDamage?transitions.ToArray():null);
            complete(null);
        }

        // The closing row still uses the original health changes and kill
        // markers. Its starting health and cumulative counters must agree.
        private static bool SameClosingInputs(KernelSession a,KernelSession b)
        {
            var before=(SimulatedCombatState)a.Simulator.State.CombatState;
            var after=(SimulatedCombatState)b.Simulator.State.CombatState;
            foreach(var player in a.Party)
            {
                var c=player.Creature;
                if(a.Hp(c)!=b.Hp(c) || before.GetCumulativeHpLost(c)!=after.GetCumulativeHpLost(c) ||
                    before.GetRecoveredHp(c)!=after.GetRecoveredHp(c))return false;
            }
            return a.Enemies.Select(enemy=>(enemy.CombatId,a.Hp(enemy)))
                .SequenceEqual(b.Enemies.Select(enemy=>(enemy.CombatId,b.Hp(enemy))));
        }

        private static ActionReading[] CompactReadings(List<ActionReading>? readings)
            =>readings is not {Count:>0}?Array.Empty<ActionReading>():
                readings.All(item=>item.Energy==readings[0].Energy && item.Damage==readings[0].Damage)
                    ?new[]{readings[0]}:readings.ToArray();

        private int[] DamageAfter(KernelSession before,KernelSession after)
        {
            int[]? bySeat=null;
            foreach(var hit in DamageAttribution.EnemyHits(after,before.Simulator.History.Entries.Count))
            {
                if(hit.Seat is not ulong seat)continue;
                int index=Array.IndexOf(seats,seat);
                if(index>=0)(bySeat??=new int[seats.Length])[index]+=hit.Amount;
            }
            return bySeat??Array.Empty<int>();
        }

        internal static void RecordKills(KernelSession before,KernelSession after,int step,int[] progress,
            IEnumerable<Creature> targets,List<KillPath> kills)
        {
            var first=(SimulatedCombatState)before.Simulator.State.CombatState;
            var last=(SimulatedCombatState)after.Simulator.State.CombatState;
            foreach(var enemy in targets)
            {
                if(!first.KnownEnemies.Contains(enemy) || !last.KnownEnemies.Contains(enemy) || last.EscapedCreatures.Contains(enemy))continue;
                var final=after.Simulator.State.GetCreature(enemy);
                if(final.CurrentHp>0 || last.EffectiveEnemyHp(enemy,final)>0 ||
                    first.EffectiveEnemyHp(enemy,before.Simulator.State.GetCreature(enemy))<=0)continue;
                // Keep the largest verified prefixes. Smaller points add no possible
                // last hitters when filtering this graph after more moves are played.
                bool Covers(int[] a,int[] b)
                {
                    for(int i=0;i<a.Length;i++)if(a[i]<b[i])return false;
                    return true;
                }
                if(kills.Any(k=>k.Step==step && ReferenceEquals(k.Enemy,enemy) && Covers(k.Before,progress)))continue;
                kills.RemoveAll(k=>k.Step==step && ReferenceEquals(k.Enemy,enemy) && Covers(progress,k.Before));
                kills.Add(new(step,enemy,(int[])progress.Clone()));
            }
        }

        private KernelPlanningState Evidence(KernelSession state)=>evidenceCache.GetValue(state,BuildEvidence);

        private KernelPlanningState BuildEvidence(KernelSession state)
        {
            var exact=state.PlanningState(seats);
            if(exact.Reusable || !state.HasWon || !state.CanFork || state.LastActionHadEnvironmentalRisk)return exact;
            var states=state.Party.Select(p=>state.Simulator.State.GetPlayerCombatState(p)).ToArray();
            var playing=states.SelectMany(p=>p.PlayPile.Cards).ToArray();
            if(playing.Length!=1)return state.PlanningState(seats,includeVictoryPlayPile:true);
            var attack=playing[0].Preview;
            if(attack.GetType().Assembly!=typeof(CardModel).Assembly || attack.Type!=CardType.Attack ||
                attack.Affliction!=null || attack.Enchantment!=null || attack.IsDupe ||
                attack.ExhaustOnNextPlay || attack.Keywords.Contains(CardKeyword.Exhaust))
                return state.PlanningState(seats,includeVictoryPlayPile:true);

            // Victory can stop AddToPile while leaving the winning attack in
            // PlayPile. Compare the otherwise complete board after normalizing
            // that placement in a detached copy. Live deaths keep exact rules.
            var normalized=state.ForkForReplay();
            var owner=normalized.Simulator.State.GetPlayerCombatState(attack.Owner);
            var card=owner.PlayPile.Cards.SingleOrDefault();
            if(card==null)return state.PlanningState(seats,includeVictoryPlayPile:true);
            owner.PlayPile.Remove(card);owner.DiscardPile.Add(card);
            var settled=normalized.PlanningState(seats);
            return settled.Reusable?settled:state.PlanningState(seats,includeVictoryPlayPile:true);
        }

        private bool Same(KernelPlanningState a,KernelPlanningState b)=>
            a.Matches(b,originalCards) && a.HasSameSearchMetadata(b);

        private Edge? ChooseDependency(Conflict conflict)
        {
            int[] Ranks(Trace? from)
            {
                var rank=Enumerable.Repeat(int.MaxValue,actions.Count).ToArray();
                int at=actions.Count;
                for(var t=from;t!=null;t=t.Previous)rank[t.Action]=--at;
                return rank;
            }
            var first=Ranks(conflict.Path);
            var other=conflict.Other==null?null:Ranks(conflict.Other);
            bool SplitsConflict(Edge edge)
            {
                bool violated=first[edge.After]<first[edge.Before];
                return other==null?violated:violated!=(other[edge.After]<other[edge.Before]);
            }
            Edge? best=null;
            int bestGap=int.MaxValue;
            for(int after=0;after<actions.Count;after++)
                for(int before=after-1;before>=0;before--)
                {
                    if(lane[before]==lane[after])continue;
                    var pair=new Edge(before,after);
                    if(dependencies.Contains(pair))continue;
                    if(!SplitsConflict(pair))continue;
                    int gap=after-before;
                    if(other==null && after==conflict.Path.Action)gap-=actions.Count;
                    if(gap<bestGap){best=pair;bestGap=gap;}
                }
            if(best is not {} chosen)return null;
            // If B already waits for A, try A -> C before serializing B -> C.
            // Only split the observed conflict. Validate still checks every allowed order.
            foreach(var prerequisite in dependencies)
            {
                if(lane[prerequisite.After]!=lane[chosen.Before] || prerequisite.After>chosen.Before ||
                    lane[prerequisite.Before]==lane[chosen.After])continue;
                var direct=new Edge(prerequisite.Before,chosen.After);
                if(!dependencies.Contains(direct) && SplitsConflict(direct))
                {
                    chosen=direct;
                    break;
                }
            }
            foreach(var earlier in EarlySources(chosen))
                if(earlier is {} edge && !dependencies.Contains(edge) && SplitsConflict(edge))
                    return edge;
            return chosen;
        }
    }
}
