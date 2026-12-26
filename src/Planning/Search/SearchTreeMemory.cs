using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using CoopBots.Kernel;
using Wire=CoopBots.Kernel.ReferenceHot.SearchProcessWire;

namespace CoopSolver;

// Census of search-owned storage, on the owning dispatcher. Native game assets,
// unrelated mods and the cumulative traffic of discarded simulation objects are excluded.
internal sealed class SearchTreeMemory
{
    private readonly object gate=new();
    private readonly List<WeakReference<PackedGameplaySearch.RetainedBattle>> packedExecutions=new();

    internal void TrackPackedExecution(PackedGameplaySearch.RetainedBattle graph)
    {
        lock(gate)
        {
            packedExecutions.RemoveAll(entry=>!entry.TryGetTarget(out _));
            foreach(var entry in packedExecutions)
                if(entry.TryGetTarget(out var existing) && ReferenceEquals(existing,graph))return;
            packedExecutions.Add(new(graph));
            Invalidate(false);
        }
    }
    private WeakReference<BattleExchange>? battle;
    private Survey? survey;
    private long bytes,next,estimateRevision;
    internal readonly record struct WorkPoint(SimulationMeter? Meter,long Visits);
    internal readonly record struct Estimate(long Revision,long Bytes,WorkPoint Opening,WorkPoint Live);
    private readonly Queue<Estimate> publishedEstimates=new(16);
    private (SimulationMeter? Opening,BattleExchange? Exchange,SimulationMeter? Live) workSources;
    private const int SurveySliceMs=3,SurveyContinueMs=12,SurveyIntervalMs=180;
    private bool scheduled,idleMeasured,reclaimScheduled,recountAfterReclaim;
    private long nextReclaim,blockedLimit,blockedBytes;
    private Guid remoteBattle;
    private Guid[] remoteLayouts=[];
    private long remoteLimit=long.MinValue;
    private int blockedGeneration;
    private int generation;
    private long forkBytes,forkCount;
    internal sealed class Lane {internal KernelSession? Current;}
    private readonly System.Collections.Concurrent.ConcurrentDictionary<int,Lane> lanes=new();
    internal volatile bool AtLimit;
    internal void WorkerReleased()
    {
        if(AtLimit)lock(gate)Invalidate(false);
    }
    internal Lane Worker()=>lanes.GetOrAdd(Environment.CurrentManagedThreadId,static _=>new());
    internal void SampleBoard(long size)
    {
        if(size<=0)return;
        Interlocked.Add(ref forkBytes,size);Interlocked.Increment(ref forkCount);
    }
    private long BoardBytes=>Interlocked.Read(ref forkBytes)/Math.Max(1,Interlocked.Read(ref forkCount));

    internal void TrackBattle(BattleExchange exchange)
    {lock(gate){battle=new(exchange);Invalidate(false);}}
    internal void Reset()
    {
        Wire.Memory? clear;
        lock(gate)
        {
            clear=remoteBattle==Guid.Empty?null:new(remoteBattle,[],SearchMemoryBudget.ConfiguredLimit,false);
            remoteBattle=Guid.Empty;remoteLayouts=[];remoteLimit=long.MinValue;
            packedExecutions.Clear();
            Invalidate(true);nextReclaim=blockedLimit=0;recountAfterReclaim=false;
        }
        if(clear!=null)SearchWorkerClient.UpdateMemory(clear);
    }
    internal bool ReclamationBlocked(long limit)
    {
        lock(gate)
            return limit>0 && bytes>=limit && blockedLimit==limit && blockedBytes==bytes &&
                blockedGeneration==generation && !reclaimScheduled && !recountAfterReclaim;
    }

    internal void RequestReclamation(long limit)
    {
        lock(gate)
        {
            if(reclaimScheduled || recountAfterReclaim || bytes<limit || Environment.TickCount64<nextReclaim ||
                blockedLimit==limit && blockedBytes==bytes && blockedGeneration==generation)return;
            reclaimScheduled=true;
        }
        InteractiveSearch.Dispatcher.Post(Reclaim);
    }

    private void Reclaim()
    {
        PackedGameplaySearch.RetainedBattle[] packed;
        long before,other,limit;
        int version;
        lock(gate)
        {
            limit=SearchMemoryBudget.ConfiguredLimit;
            packed=PackedLayouts();
            if(bytes<limit || packed.Length==0){reclaimScheduled=false;return;}
            var room=packed[^1].BattleId;
            packed=packed.Where(graph=>graph.BattleId==room).ToArray();
            before=packed.Sum(graph=>graph.PackedBytes);
            other=Math.Max(0,bytes-before);
            Invalidate(false);
            version=generation;
        }
        long started=Stopwatch.GetTimestamp();
        var memory=new Wire.Memory(packed[0].BattleId,packed.Select(graph=>graph.LayoutId).ToArray(),limit,true,other);
        SearchWorkerClient.UpdateMemory(memory,success=>{
            long freed=success?Math.Max(0,before-packed.Sum(graph=>graph.PackedBytes)):0;
            lock(gate)
            {
                reclaimScheduled=false;
                bool changed=version!=generation;
                recountAfterReclaim=freed>0 || changed;
                nextReclaim=recountAfterReclaim?0:Environment.TickCount64+2000;
                blockedLimit=!recountAfterReclaim?limit:0;
                blockedBytes=bytes;blockedGeneration=generation;
                if(!success){remoteLimit=long.MinValue;Invalidate(false);}
            }
            double elapsed=Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            if(elapsed>=20)RouteTrace.Write("search_worker_reclaim",new {elapsedMs=elapsed,beforeBytes=before,limitBytes=limit,freedBytes=freed});
        });
    }

    private PackedGameplaySearch.RetainedBattle[] PackedLayouts()
    {
        packedExecutions.RemoveAll(entry=>!entry.TryGetTarget(out _));
        var target=new List<PackedGameplaySearch.RetainedBattle>(packedExecutions.Count);
        foreach(var entry in packedExecutions)
            if(entry.TryGetTarget(out var graph))target.Add(graph);
        return target.ToArray();
    }

    private void UpdateWorkerBudget(PackedGameplaySearch.RetainedBattle[] packed)
    {
        if(packed.Length==0)return;
        var room=packed[^1].BattleId;
        long limit=SearchMemoryBudget.ConfiguredLimit;
        var layouts=packed.Where(layout=>layout.BattleId==room).Select(layout=>layout.LayoutId).ToArray();
        if(room==remoteBattle && limit==remoteLimit && layouts.SequenceEqual(remoteLayouts))return;
        remoteBattle=room;remoteLimit=limit;remoteLayouts=layouts;
        SearchWorkerClient.UpdateMemory(new(room,layouts,limit,false));
    }

    private void Invalidate(bool zero)
    {
        survey=null;next=0;idleMeasured=false;generation++;
        if(zero){bytes=0;publishedEstimates.Clear();workSources=default;}
    }

    internal void ObserveWork(SimulationMeter? opening,BattleExchange? exchange,SimulationMeter? live)
    {
        lock(gate)workSources=(opening,exchange,live);
    }

    internal void CopyEstimatesAfter(long revision,List<Estimate> target)
    {
        target.Clear();
        lock(gate)
        {
            if(publishedEstimates.Count==0 || revision==estimateRevision)return;
            foreach(var estimate in publishedEstimates)
                if(estimate.Revision>revision)target.Add(estimate);
        }
    }

    private void PublishEstimate(long used,WorkPoint opening,WorkPoint live)
    {
        bytes=used;
        if(publishedEstimates.Count==16)publishedEstimates.Dequeue();
        publishedEstimates.Enqueue(new(++estimateRevision,used,opening,live));
    }

    internal long Read(bool active)
    {
        lock(gate)
        {
            if(battle==null && packedExecutions.Count==0)return 0;
            if(active)idleMeasured=false;
            ScheduleSample(active);
            return bytes;
        }
    }

    internal void ContinueSurvey(bool active)
    {
        lock(gate)
        {
            // Finish a survey already in progress between HUD refreshes.
            if(survey!=null)ScheduleSample(active);
        }
    }

    private void ScheduleSample(bool active)
    {
        if(reclaimScheduled || scheduled || idleMeasured || Environment.TickCount64<next)return;
        scheduled=true;
        InteractiveSearch.Dispatcher.Post(()=>Sample(active),false);
    }
    private void Sample(bool active)
    {
        try{SampleCore(active);}
        catch(Exception error) when(error is not OutOfMemoryException)
        {
            lock(gate)
            {
                Invalidate(false);
                scheduled=false;
                recountAfterReclaim=false;
                next=Environment.TickCount64+500;
            }
            throw;
        }
    }

    private void SampleCore(bool active)
    {
        int version;bool recount;
        Survey? current;BattleExchange? exchange;
        (SimulationMeter? Opening,BattleExchange? Exchange,SimulationMeter? Live) work;
        lock(gate)
        {
            version=generation;recount=recountAfterReclaim;current=survey;exchange=null;battle?.TryGetTarget(out exchange);
            work=workSources;
        }
        if(current==null)
        {
            current=new Survey(BoardBytes);
            exchange?.MeasureRetained(current);
            foreach(var lane in lanes.Values)current.Board(Volatile.Read(ref lane.Current));
        }
        bool done=current.Advance(recount?4:SurveySliceMs);
        WorkPoint opening=default,live=default;
        if(done)
        {
            if(work.Opening is {} first)opening=new(first,first.Actions+(work.Exchange?.ConnectedWork??0));
            if(work.Live is {} second)live=new(second,second.NewActions);
        }
        lock(gate)
        {
            if(version==generation)
            {
                if(done)
                {
                    var packed=PackedLayouts();
                    UpdateWorkerBudget(packed);
                    PublishEstimate(current.Bytes+packed.Sum(graph=>graph.PackedBytes),opening,live);
                    survey=null;idleMeasured=!active;recountAfterReclaim=false;
                }
                else
                {
                    survey=current;
                    if(recount)
                    {
                        InteractiveSearch.Dispatcher.Post(()=>Sample(active));
                        return;
                    }
                }
                // A partial walk cannot tell how much was added or removed.
                // Publish its reconciled estimate only after the walk finishes.
                next=Environment.TickCount64+(done?SurveyIntervalMs:SurveyContinueMs);
            }
            scheduled=false;
        }
    }

    internal sealed class Survey
    {
        private readonly object stamp=new();
        private readonly Dictionary<object,long> payload=new(ReferenceEqualityComparer.Instance);
        // Always count unusually large strings/arrays exactly. The number of
        // these references is bounded by the amount of payload they represent.
        private readonly HashSet<object> large=new(ReferenceEqualityComparer.Instance);
        private uint mask;
        private long structuralBytes,sampleBytes,largeBytes;
        internal long Bytes=>structuralBytes+largeBytes+sampleBytes*(mask+1L);
        internal void Owned(long amount)=>structuralBytes+=amount;
        private readonly ConditionalWeakTable<KernelSession,object> sessions=new();
        internal int BoardCount {get;private set;}
        private readonly long boardBytes;
        private readonly HashSet<SeedRoute> seeds=new(ReferenceEqualityComparer.Instance);
        private readonly Queue<SeedRoute> pendingSeeds=new();
        internal void Seed(SeedRoute? seed){if(seed!=null && seeds.Add(seed))pendingSeeds.Enqueue(seed);}
        private readonly HashSet<InteractiveSearch.Line> lines=new(ReferenceEqualityComparer.Instance);
        private readonly Queue<InteractiveSearch.Line> pendingLines=new();
        internal void Line(InteractiveSearch.Line? line){if(line!=null && lines.Add(line))pendingLines.Enqueue(line);}
        private void ReadLine(InteractiveSearch.Line line)
        {
            Owned(144);
            if(List(line.Steps))foreach(var a in line.Steps)Action(a);
            if(List(line.Recipes))foreach(var step in line.Recipes)Step(step);
            if(List(line.Trail))foreach(var state in line.Trail)State(state);
            Ending(line.Ending);Numbers(line.Hp);Numbers(line.FirstHp);State(line.JoinProof);
            if(line.OrderProof is {} proof)
            {
                Board(proof.Origin);
                if(List(proof.Actions))foreach(var action in proof.Actions)Action(action);
                if(List(proof.Recipes))foreach(var recipe in proof.Recipes)Step(recipe);
            }
            if(List(line.Risks))foreach(string risk in line.Risks)Text(risk);
            if(line.Kills is {} kills && List(kills))foreach(var kill in kills)Include(kill,32);
            Rounds(line.Rounds);RoundReplay(line.RoundReplay);
        }
        private bool Map<T>(Dictionary<int,T>? values,int entryBytes)
        {
            if(values==null)return false;
            int capacity=values.EnsureCapacity(0);
            return Include(values,80+Buffer(capacity,4)+Buffer(capacity,entryBytes));
        }
        internal void Rounds(HudRoundHp[]? rounds)
        {
            if(rounds==null || !List(rounds))return;
            foreach(var r in rounds)
            {
                if(!Include(r,120))continue;
                Numbers(r.Loss);Numbers(r.EndHp);Numbers(r.Damage);Numbers(r.Recovered);Numbers(r.Potions);
                Map(r.CardDamage,16);Map(r.EnergyAfter,16);Map(r.UnassignedDamage,16);
                if(Map(r.StepDamage,24))foreach(var v in r.StepDamage!.Values)Numbers(v);
                if(Map(r.EndLoss,24))foreach(var v in r.EndLoss!.Values)Numbers(v);
                if(Map(r.DamageNotes,24))foreach(var v in r.DamageNotes!.Values)Text(v);
                if(Map(r.Revives,24))foreach(var v in r.Revives!.Values)
                    if(List(v))foreach(var item in v)if(Include(item,48))Text(item.Source);
            }
        }
        internal void RoundReplay(RouteDependencySession.Replay? replay)
        {
            if(replay==null || !Include(replay,48))return;
            Board(replay.Origin);
            ReplayedRounds(replay.Rounds);
        }
        internal void ReplayedRounds(Dictionary<int,RouteDependencySession.ReplayedRound> rounds)
        {
            if(!Map(rounds,24))return;
            foreach(var round in rounds.Values)
            {
                Owned(80);Board(round.Start);Board(round.Original.End);Board(round.Original.Settled);
                if(List(round.Original.Kills))
                    foreach(var kill in round.Original.Kills)
                        if(Include(kill,40))Numbers(kill.Before);
            }
        }
        internal void Board(KernelSession? state){if(state!=null && sessions.TryAdd(state,stamp)){BoardCount++;Owned(boardBytes);}}
        internal void State(KernelPlanningState? state)
        {
            if(state==null || !Include(state,80))return;
            Text(state.PlainText);
            if(state.PackedText is {} bytes)Include(bytes,Buffer(bytes.Length,1));
            Text(state.CachedSearchMetadata);
            Owned(state.SearchMetadataBytes);
        }
        internal Survey(long boardBytes)=>this.boardBytes=boardBytes;
        internal bool Advance(int milliseconds=1)
        {
            long start=Stopwatch.GetTimestamp();
            do
            {
                if(pendingLines.TryDequeue(out var line)){ReadLine(line);continue;}
                if(pendingSeeds.TryDequeue(out var seed))
                {
                    Owned(56);Numbers(seed.Hp);
                    if(seed.Steps is {} steps && List(steps))foreach(var step in steps)Saved(step);
                    continue;
                }
                return true;
            }while(Stopwatch.GetElapsedTime(start).TotalMilliseconds<milliseconds);
            return pendingSeeds.Count==0 && pendingLines.Count==0;
        }
        // x64 managed layouts, including alignment and allocated collection capacity.
        internal static long Buffer(int capacity,int elementSize)=>capacity==0?0:24+((capacity*(long)elementSize+7)&~7L);
        private static uint Hash(object o)
        {
            uint h=(uint)RuntimeHelpers.GetHashCode(o);
            h^=h>>16;h*=0x7feb352d;h^=h>>15;h*=0x846ca68b;return h^(h>>16);
        }
        // Count shared descriptors by reference. On large trees uniformly sample
        // their identities, keeping the meter's own memory bounded. Unsampled
        // containers still have their children surveyed. Node accounting stays exact.
        internal bool Include(object item,long size)
        {
            if(size>=16384)
            {
                if(!large.Add(item))return false;
                largeBytes+=size;return true;
            }
            if((Hash(item)&mask)!=0)return true;
            if(!payload.TryAdd(item,size))return false;
            sampleBytes+=size;
            if(payload.Count>=4096)
            {
                mask=(mask<<1)|1;
                foreach(var pair in payload)
                    if((Hash(pair.Key)&mask)!=0){sampleBytes-=pair.Value;payload.Remove(pair.Key);}
            }
            return true;
        }
        internal void Saved(SavedStep? s)
        {
            if(s==null || !Include(s,112))return;
            Text(s.Id);Text(s.Key);Text(s.Fee);Numbers(s.Ordinals);Choices(s.Choices);Turn(s.Turn);Step(s.Recipe);
            if(s.ChoiceLayouts is {} ls && Include(ls,Buffer(ls.Length,8)))foreach(var layout in ls)Layout(layout);
        }
        internal void Actions(IReadOnlyList<KernelTeamSearch.Action> list)
        {
            if(List(list))foreach(var action in list)Action(action);
        }
        private void Action(KernelTeamSearch.Action? a)
        {
            if(a==null || !Include(a,96))return;
            Text(a.CardStateKey);Numbers(a.ChoiceOrdinals);Choices(a.Choices);Turn(a.TurnStartChoices);
        }
        private void Ending(TerminalRecord? record)
        {
            if(record!=null && Include(record,96)){Numbers(record.PostCombatHp);Text(record.CutoffReason);}
        }
        internal void Text(string? v)
        {if(!string.IsNullOrEmpty(v))Include(v,(22L+v.Length*2L+7)&~7L);}
        internal void Numbers(IReadOnlyList<int>? v)
        {if(v is {Count:>0})Include(v,Buffer(v is List<int> l?l.Capacity:v.Count,4)+(v is int[]?0:32));}
        internal void Move(Move m){if(Include(m,56))Text(m.Key);}
        internal void Step(TreeStep? s)
        {
            if(s==null || !Include(s,48))return;
            Move(s.Move);
            Numbers(s.Digits);
            Text(s.SerializedEvidence);
            if(s.Receipt is {} receipt && Include(receipt,40))
            {
                Choices(receipt.Answers);
                Choices(receipt.Choices);
                Turn(receipt.TurnStartChoices);
            }
        }
        private bool List<T>(IReadOnlyList<T> list)=>
            Include(list,Buffer(list is List<T> l?l.Capacity:list.Count,8)+(list is T[]?0:32));
        private void Cards(IReadOnlyList<KernelChoiceCard>? list)
        {
            if(list==null || list.Count==0 || !List(list))return;
            foreach(var c in list)if(Include(c,40)){Text(c.Id);Text(c.StateKey);}
        }
        private void Layout(ChoiceLayout? layout)
        {
            if(layout!=null && Include(layout,32)){Numbers(layout.Source);Numbers(layout.Runs);}
        }
        private void Choices(IReadOnlyList<KernelChoice>? list)
        {
            if(list==null || list.Count==0 || !List(list))return;
            foreach(var c in list)if(Include(c,120))
            {Text(c.Source);Text(c.Context);Text(c.MenuSource);Text(c.Timing);Cards(c.Cards);Cards(c.Options);Layout(ChoiceLayout.For(c));}
        }
        private void Turn(KernelTurnStartChoiceContract? t)
        {
            if(t==null || !Include(t,48))return;
            Include(t.OwnersTurnNumbers,80+32L*t.OwnersTurnNumbers.Count);Choices(t.Choices);
        }
    }
}
