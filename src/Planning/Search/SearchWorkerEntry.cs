using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Hot=CoopBots.Kernel.ReferenceHot;
using Wire=CoopBots.Kernel.ReferenceHot.SearchProcessWire;

namespace CoopSolver;

internal static class SearchWorkerEntry
{
    public static void Serve(Stream pipe)
    {
        var gate=new object();
        void Send(Wire.Message message)
        {
            lock(gate)
            {
                try{SearchWorkerProtocol.Send(pipe,message);}
                catch{pipe.Dispose();throw;}
            }
        }
        var worker=new Worker(Send,true);
        try
        {
            while(SearchWorkerProtocol.Receive(pipe) is {} message)worker.Dispatch(message);
        }
        finally{worker.CancelAll();}
    }


    private const int waveMilliseconds=30;

    private sealed class Layout(Hot.HotRootBundle root,long limit)
    {
        internal readonly Hot.HotRootBundle Basis=root;


        internal readonly Hot.HotExecutionGraph Graph=new(root.Rules,()=>Volatile.Read(ref limit));
        internal void SetLimit(long value)=>Volatile.Write(ref limit,value);
        internal int Active;
        internal bool Retired;
    }

    private sealed class Job
    {
        internal readonly CancellationTokenSource Stop=new();
        internal readonly ConcurrentDictionary<long,TaskCompletionSource<Wire.Message>> Replies=new();
        internal long NextReply;
        internal int Recall;
        internal long ScheduleTicks,ValidationTicks,Grants;
    }

    internal sealed class Worker(Action<Wire.Message> send,bool isolated=false)
    {
        private readonly ConcurrentDictionary<long,Job> jobs=new();
        private readonly object graphsGate=new();
        private readonly Dictionary<Guid,(Guid Battle,Layout Layout)> graphs=new();
        private long newestBattle=0;
        private Guid activeBattle;

        private void Send(Wire.Message message)=>send(message);

        private void RunInBackground(Action run)
        {
            _=Task.Factory.StartNew(()=>{
                if(!isolated)Thread.CurrentThread.Priority=ThreadPriority.BelowNormal;
                run();
            },CancellationToken.None,TaskCreationOptions.LongRunning,TaskScheduler.Default);
        }

        internal void CancelAll()
        {
            foreach(var job in jobs.Values)job.Stop.Cancel();
        }

        internal void Dispatch(Wire.Message message)
        {
            switch(message.Kind)
            {
                case "start" or "branch-query" or "count-query" when message.Search is {} command:
                    var job=new Job();
                    if(!jobs.TryAdd(message.Job,job))throw new InvalidDataException("Duplicate search job");
                    RunInBackground(()=>RunSearch(message.Job,job,command,message.Kind));
                    break;
                case "recall" or "boundary":
                    if(jobs.TryGetValue(message.Job,out var active))
                        Interlocked.Or(ref active.Recall,message.Kind=="recall"?PackedWorkLease.YieldNow:PackedWorkLease.AtBoundary);
                    break;
                case "cancel":
                    if(jobs.TryGetValue(message.Job,out var cancelling))cancelling.Stop.Cancel();
                    break;
                case "reply":
                    if(jobs.TryGetValue(message.Job,out var pending) &&
                        pending.Replies.TryGetValue(message.Reply,out var reply))reply.TrySetResult(message);
                    break;
                case "memory" when message.Memory is {} memory:
                    try{UpdateMemory(message.Job,memory);}
                    catch(Exception error){Send(new("memory_error",message.Job,Error:error.GetBaseException().Message));}
                    break;
                default:throw new InvalidDataException("Unknown search worker message");
            }
        }

        private void UpdateMemory(long request,Wire.Memory memory)
        {
            Layout[] current;
            lock(graphsGate)
            {
                var keep=memory.Layouts.ToHashSet();
                foreach(var id in graphs.Keys.Where(id=>!keep.Contains(id) &&
                    (graphs[id].Battle==memory.Battle || graphs[id].Battle!=activeBattle)).ToArray())
                {
                    var old=graphs[id].Layout;
                    if(Volatile.Read(ref old.Active)==0)graphs.Remove(id);
                    else if(memory.Layouts.Length==0 || graphs[id].Battle!=activeBattle)old.Retired=true;
                }
                current=graphs.Values.Where(entry=>entry.Battle==memory.Battle).Select(entry=>entry.Layout).ToArray();
                foreach(var layout in current)layout.SetLimit(memory.Limit);
            }
            if(!memory.Reclaim || memory.Limit==long.MaxValue)
            {
                Send(new("footprints",request,Footprints:Footprints()));
                return;
            }

            RunInBackground(()=>
            {
                try
                {
                    long bytes=current.Sum(layout=>layout.Graph.PackedBytes);


                    long target=bytes>=memory.Limit-memory.OtherBytes?
                        bytes-Math.Max(0,memory.Limit*85/100-memory.OtherBytes):0;
                    foreach(var layout in current)
                        if(target>0)target-=layout.Graph.Reclaim(target);
                    foreach(var layout in current)
                        if(target>0)target-=layout.Graph.ReclaimFrontiers(target);
                    Send(new("footprints",request,Footprints:Footprints()));
                }
                catch(Exception error) when(error is not OutOfMemoryException)
                {Send(new("memory_error",request,Error:error.GetBaseException().Message));}
            });
        }

        private Wire.Footprint[] Footprints()
        {
            lock(graphsGate)return graphs.Select(pair=>new Wire.Footprint(pair.Key,pair.Value.Layout.Graph.PackedBytes)).ToArray();
        }

        private (Layout? Layout,Hot.HotRootBundle Root) FindLayout(long id,Wire.Search command)
        {
            var root=command.Root.Bundle;
            if(root.RootCold?.Team is {} transferredTeam)
                root=root with {Rules=transferredTeam.PrimaryRules};
            if(command.Layout==Guid.Empty)return (null,root);
            lock(graphsGate)
            {
                if(command.Battle!=activeBattle && id>=newestBattle){activeBattle=command.Battle;newestBattle=id;}
                if(!graphs.TryGetValue(command.Layout,out var entry))
                {
                    entry=(command.Battle,new Layout(root,command.MemoryLimit));
                    graphs.Add(command.Layout,entry);
                }
                root=BindRules(entry.Layout.Basis,root);
                entry.Layout.SetLimit(command.MemoryLimit);
                Interlocked.Increment(ref entry.Layout.Active);
                return(entry.Layout,root);
            }
        }

        private static Hot.HotRootBundle BindRules(Hot.HotRootBundle basis,Hot.HotRootBundle root)
        {
            if(root.RootCold?.Team is {} team)
            {
                var rebound=basis.RootCold?.Team is {} prior?team.RebindEquivalentRules(prior):null;
                if(rebound==null)throw new InvalidDataException("Party rules changed for a retained search");
                var state=root.RootState;
                var rules=rebound.ReadForSearch(ref state,out var cold);
                root=new(rules,state,cold);
            }
            else if(Hot.HotRuleLayout.FirstDifference(basis.Rules,root.Rules)==null)
                root=root with {Rules=basis.Rules};
            else throw new InvalidDataException("Rules changed for a retained search");
            return root;
        }

        internal Hot.SolverResult? BranchWin(PackedGameplaySearch.Input input)
        {
            if(input.Battle is not {} battle)return null;
            Layout layout;
            lock(graphsGate)
            {
                if(!graphs.TryGetValue(battle.LayoutId,out var entry) || entry.Battle!=battle.BattleId ||
                    entry.Layout.Retired)return null;
                layout=entry.Layout;
            }
            var bundle=BindRules(layout.Basis,input.Root.HotRoot);
            return layout.Graph.FindWin(input.Root,input.Names,input.Damage,input.Policy,bundle);
        }



        internal int CountRetained(PackedGameplaySearch.Input input,CancellationToken stop)
        {
            if(input.Battle is not {} battle)return 0;
            Layout layout;
            lock(graphsGate)
            {
                if(!graphs.TryGetValue(battle.LayoutId,out var entry) || entry.Battle!=battle.BattleId ||
                    entry.Layout.Retired)return 0;
                layout=entry.Layout;
            }
            stop.ThrowIfCancellationRequested();
            var root=BindRules(layout.Basis,input.Root.HotRoot);
            var reader=layout.Graph.Open(record:false);
            reader.CountRetained(root,stop);
            return reader.InheritedTransitions;
        }

        private Wire.Message Ask(long id,Job job,Wire.Message request)
        {
            long reply=Interlocked.Increment(ref job.NextReply);
            var receipt=new TaskCompletionSource<Wire.Message>(TaskCreationOptions.RunContinuationsAsynchronously);
            long begin=isolated?Stopwatch.GetTimestamp():0;
            job.Replies.TryAdd(reply,receipt);
            try
            {
                Send(request with {Job=id,Reply=reply});
                return receipt.Task.WaitAsync(job.Stop.Token).GetAwaiter().GetResult();
            }
            finally
            {
                job.Replies.TryRemove(reply,out _);
                if(isolated)
                {
                    long ticks=Stopwatch.GetTimestamp()-begin;
                    if(request.Kind is "validate" or "choice")Interlocked.Add(ref job.ValidationTicks,ticks);
                    else {Interlocked.Add(ref job.ScheduleTicks,ticks);Interlocked.Increment(ref job.Grants);}
                }
            }
        }

        private void RunSearch(long id,Job job,Wire.Search command,string kind)
        {
            Layout? layout=null;
            var token=job.Stop.Token;
            try
            {
                token.ThrowIfCancellationRequested();
                if(kind!="start")
                {
                    Layout? retainedLayout;
                    lock(graphsGate)
                        retainedLayout=graphs.TryGetValue(command.Layout,out var item) && item.Battle==command.Battle &&
                            !item.Layout.Retired?item.Layout:null;
                    if(retainedLayout==null){Send(new("done",id));return;}
                    var boundRoot=BindRules(retainedLayout.Basis,command.Root.Bundle);
                    if(kind=="count-query")
                    {
                        var probe=retainedLayout.Graph.Open(record:false);
                        probe.CountRetained(boundRoot,token);
                        Send(new("done",id,Work:new(0,0,probe.InheritedTransitions,0,0)));
                    }
                    else
                    {
                        var snapshot=Hot.CombatRootSnapshot.FromWire(command.Root,boundRoot);
                        var win=retainedLayout.Graph.FindWin(snapshot,Hot.SolverDisplayNames.FromWire(command.Names),
                            command.Damage,command.Policy.Restore(boundRoot.RootCold?.Team),boundRoot);
                        Send(new("done",id,Result:win));
                    }
                    return;
                }
                var bound=FindLayout(id,command);
                layout=bound.Layout;
                var bundle=bound.Root;


                if(layout!=null && bundle.RootCold?.Team is {} live &&
                    layout.Graph.MatchLiveTeam(live) is {} retained)
                {
                    var current=bundle.RootState;
                    var resolved=retained.ReadForSearch(ref current,out var aux);
                    bundle=new(resolved,current,aux);
                }
                var root=Hot.CombatRootSnapshot.FromWire(command.Root,bundle);
                var names=Hot.SolverDisplayNames.FromWire(command.Names);
                var reader=layout?.Graph.Open();
                long lastFrame=0,expanded=0,lookahead=0,transitions=0;
                int workers=1;
                Wire.Work CurrentWork()=>new(Interlocked.Read(ref transitions),reader?.ReusedCalls??0,
                    reader?.InheritedTransitions??0,Interlocked.Read(ref expanded),Interlocked.Read(ref lookahead));
                int coordinator=Environment.CurrentManagedThreadId;
                bool profile=isolated && Environment.GetEnvironmentVariable("COOP_BATCH_EVENTS")!=null;
                long grantedAt=0,started=Stopwatch.GetTimestamp(),sample=0;
                long restoredAt=0,maxRestore=0;
                using var process=profile?Process.GetCurrentProcess():null;
                TimeSpan gcAtGrant=default;
                Stopwatch? activeClock=null;
                bool countRetained=command.Policy.First==null && reader!=null;
                void Reserve(string kind)
                {
                    token.ThrowIfCancellationRequested();
                    if(RouteTrace.Detailed && grantedAt!=0 && Stopwatch.GetElapsedTime(grantedAt).TotalSeconds>=1)
                        RouteTrace.Write("search_long_grant",new {id,kind,ms=Stopwatch.GetElapsedTime(grantedAt).TotalMilliseconds,
                            gcMs=(GC.GetTotalPauseDuration()-gcAtGrant).TotalMilliseconds});
                    if(isolated)
                    {
                        if(kind=="wave")Interlocked.Exchange(ref job.Recall,0);
                        else Interlocked.And(ref job.Recall,~PackedWorkLease.YieldNow);
                    }
                    int available=Ask(id,job,new(kind,Work:countRetained?null:CurrentWork(),Footprints:Footprints())).Workers;
                    Volatile.Write(ref workers,available);
                    gcAtGrant=GC.GetTotalPauseDuration();
                    grantedAt=Stopwatch.GetTimestamp();
                }
                void YieldIfDue(string stage)
                {
                    if(profile && Environment.CurrentManagedThreadId==coordinator)
                    {
                        long stamp=Stopwatch.GetTimestamp();
                        if(restoredAt!=0)maxRestore=Math.Max(maxRestore,stamp-restoredAt);
                        restoredAt=stage=="restore"?stamp:0;
                    }
                    if(Environment.CurrentManagedThreadId!=coordinator || grantedAt==0 ||
                        (isolated? (Volatile.Read(ref job.Recall)&PackedWorkLease.YieldNow)==0:
                        Stopwatch.GetElapsedTime(grantedAt).TotalMilliseconds<waveMilliseconds))return;
                    bool running=activeClock?.IsRunning==true;
                    if(running)activeClock!.Stop();
                    Reserve("yield/"+stage);
                    if(running)activeClock!.Start();
                }
                void Observe(long count)
                {
                    Interlocked.Exchange(ref transitions,count);
                    long now=Stopwatch.GetTimestamp();
                    if(lastFrame!=0 && Stopwatch.GetElapsedTime(lastFrame,now).TotalMilliseconds<100)return;

                    if(lastFrame==0 && count<=(reader?.ReusedCalls??0) && (reader?.InheritedTransitions??0)==0)return;
                    lastFrame=now;
                    if(profile && Stopwatch.GetElapsedTime(sample,now).TotalSeconds>=2)
                    {
                        sample=now;
                        double ms=1000d/Stopwatch.Frequency;
                        Console.Error.WriteLine($"perf t={(now-started)*ms:F0} work={count} cpu={process!.TotalProcessorTime.TotalMilliseconds:F0} gc={GC.GetTotalPauseDuration().TotalMilliseconds:F0} grants={job.Grants} wait={job.ScheduleTicks*ms:F0} verify={job.ValidationTicks*ms:F0} maxRestore={maxRestore*ms:F0} tree={layout?.Graph.PackedBytes/1000000}");
                        maxRestore=0;
                    }
                    Send(new("progress",id,Work:CurrentWork(),Footprints:Footprints()));
                }
                void Report(string kind,Hot.SolverResult result)
                {
                    Interlocked.Exchange(ref transitions,result.TotalTransitionCount);
                    Interlocked.Exchange(ref expanded,result.TotalExpandedNodes);
                    Send(new(kind,id,Result:result,Work:CurrentWork(),Footprints:Footprints()));
                }
                Hot.HotRootChoiceFilter? filter=null;
                if(command.ChoiceFilter)
                    filter=(in Hot.CombatHotState state,Hot.HotColdSidecar? cold,Hot.HotRules rules,
                        Hot.HotAction action,ReadOnlySpan<Hot.HotChoiceSelection> picks)=>
                        Ask(id,job,new("choice",Choice:new(state,cold,rules,action,picks.ToArray()))).Accepted;
                Hot.HpLossProofBounds publishedBounds=default;
                var policy=command.Policy.Restore(bundle.RootCold?.Team) with {
                    RetainedExecution=reader,RootChoiceFilter=filter,
                    YieldIfDue=YieldIfDue,
                    RequestWave=(clock,_)=>{
                        activeClock=clock;
                        if(isolated && grantedAt!=0 && Volatile.Read(ref job.Recall)==0 &&
                            (layout==null || layout.Graph.PackedBytes<command.MemoryLimit))
                        {
                            token.ThrowIfCancellationRequested();
                            clock.Start();
                            return;
                        }
                        clock.Stop();
                        Reserve("wave");
                        if(countRetained)
                        {
                            reader!.CountRetained(bundle,token,YieldIfDue);
                            countRetained=false;
                            Observe(0);
                        }
                        clock.Start();
                    },
                    AvailableWorkers=()=>Volatile.Read(ref workers),
                    ObserveTransitions=Observe,ObserveRolloutSteps=count=>Interlocked.Add(ref lookahead,count),
                    ObserveHpLossBounds=bounds=>{
                        var merged=publishedBounds.Merge(bounds);
                        if(merged==publishedBounds)return;
                        publishedBounds=merged;
                        Send(new("loss-proof",id,LossBounds:merged));
                    },
                    ObserveCapacityFailure=error=>Send(new("capacity",id,Error:error)),
                    ObserveBranchFailure=error=>Send(new("branch",id,Error:error)),
                    ObservePhaseRoute=command.Alternatives?materialize=>Report("alternative",materialize()):null,
                    AcceptTerminal=result=>{
                        YieldIfDue("before-replay");
                        bool accepted=Ask(id,job,new("validate",Result:result,Work:CurrentWork())).Accepted;
                        YieldIfDue("after-replay");
                        return accepted;
                    }
                };
                if(!countRetained)Send(new("progress",id,Work:CurrentWork(),Footprints:Footprints()));
                var result=Hot.HotSearchCoordinator.Solve(root,names,command.Damage,policy,token,
                    progressCallback:progress=>{
                        Interlocked.Exchange(ref expanded,progress.ReviewedWorldlines);
                        Observe(progress.TotalTransitions);
                    },onPreliminaryResult:route=>Report("preview",route));
                Report("done",result);
            }
            catch(OperationCanceledException) when(token.IsCancellationRequested){Send(new("cancelled",id));}
            catch(Exception error){Send(new("error",id,Error:error.ToString()));}
            finally
            {
                if(layout!=null)
                    lock(graphsGate)
                    {
                        if(Interlocked.Decrement(ref layout.Active)==0 && layout.Retired &&
                            graphs.TryGetValue(command.Layout,out var entry) && ReferenceEquals(entry.Layout,layout))
                            graphs.Remove(command.Layout);
                    }
                jobs.TryRemove(id,out _);
            }
        }
    }
}
