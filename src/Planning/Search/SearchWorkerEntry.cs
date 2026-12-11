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
    // Completed transitions are a cache for later roots. Keep their live
    // object count bounded separately from the active search frontier.
    private static readonly bool shortWaves=
        Environment.GetEnvironmentVariable("COOP_BATCH_SHORT_WAVES")!="0";
    private static readonly long RetainedTransitionLimit=(shortWaves?128L:640L)*1024*1024;
    private static readonly int waveMilliseconds=shortWaves?30:75;

    private sealed class Layout(Hot.HotRootBundle root,long limit)
    {
        internal readonly Hot.HotRootBundle Basis=root;
        internal readonly Hot.HotExecutionGraph Graph=new(root.Rules,()=>Volatile.Read(ref limit),
            ()=>Math.Min(Volatile.Read(ref limit),RetainedTransitionLimit));
        internal void SetLimit(long value)=>Volatile.Write(ref limit,value);
        internal void MakeCacheRoom()
        {
            long retained=Graph.RetainedBytes;
            long cap=Math.Min(Volatile.Read(ref limit),RetainedTransitionLimit);
            if(retained>=cap*95/100)Graph.Reclaim(retained-cap*85/100);
        }
        internal int Active;
        internal bool Retired;
    }

    private sealed class Job
    {
        internal readonly CancellationTokenSource Stop=new();
        internal readonly ConcurrentDictionary<long,TaskCompletionSource<Wire.Message>> Replies=new();
        internal long NextReply;
    }

    internal sealed class Worker(Action<Wire.Message> send)
    {
        private readonly ConcurrentDictionary<long,Job> jobs=new();
        private readonly object graphsGate=new();
        private readonly Dictionary<Guid,(Guid Battle,Layout Layout)> graphs=new();
        private long newestBattle=0;
        private Guid activeBattle;

        private void Send(Wire.Message message)=>send(message);

        private static void RunInBackground(Action run)
        {
            _=Task.Factory.StartNew(()=>{
                Thread.CurrentThread.Priority=ThreadPriority.BelowNormal;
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
                case "start" when message.Search is {} command:
                    var job=new Job();
                    if(!jobs.TryAdd(message.Job,job))throw new InvalidDataException("Duplicate search job");
                    RunInBackground(()=>RunSearch(message.Job,job,command));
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
            // Keep dispatch free for grants, cancellation and new roots.
            RunInBackground(()=>
            {
                try
                {
                    long bytes=current.Sum(layout=>layout.Graph.PackedBytes);
                    // Bring the tree below the high-water mark in one worker-side
                    // pass, leaving room for the next search expansions.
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
                var basis=entry.Layout.Basis;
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
                entry.Layout.SetLimit(command.MemoryLimit);
                Interlocked.Increment(ref entry.Layout.Active);
                return(entry.Layout,root);
            }
        }

        private Wire.Message Ask(long id,Job job,Wire.Message request)
        {
            long reply=Interlocked.Increment(ref job.NextReply);
            var receipt=new TaskCompletionSource<Wire.Message>(TaskCreationOptions.RunContinuationsAsynchronously);
            job.Replies.TryAdd(reply,receipt);
            try
            {
                Send(request with {Job=id,Reply=reply});
                return receipt.Task.WaitAsync(job.Stop.Token).GetAwaiter().GetResult();
            }
            finally{job.Replies.TryRemove(reply,out _);}
        }

        private void RunSearch(long id,Job job,Wire.Search command)
        {
            Layout? layout=null;
            var token=job.Stop.Token;
            try
            {
                token.ThrowIfCancellationRequested();
                var bound=FindLayout(id,command);
                layout=bound.Layout;
                layout?.MakeCacheRoom();
                var bundle=bound.Root;
                var root=Hot.CombatRootSnapshot.FromWire(command.Root,bundle);
                var names=Hot.SolverDisplayNames.FromWire(command.Names);
                var reader=layout?.Graph.Open();
                long lastFrame=0,expanded=0,lookahead=0,transitions=0;
                int workers=1;
                Wire.Work CurrentWork()=>new(Interlocked.Read(ref transitions),reader?.ReusedCalls??0,
                    reader?.InheritedTransitions??0,Interlocked.Read(ref expanded),Interlocked.Read(ref lookahead));
                int coordinator=Environment.CurrentManagedThreadId;
                long grantedAt=0;
                TimeSpan gcAtGrant=default;
                Stopwatch? activeClock=null;
                bool countRetained=command.Policy.First==null && reader!=null;
                void Reserve(string kind)
                {
                    token.ThrowIfCancellationRequested();
                    if(RouteTrace.Detailed && grantedAt!=0 && Stopwatch.GetElapsedTime(grantedAt).TotalSeconds>=1)
                        RouteTrace.Write("search_long_grant",new {id,kind,ms=Stopwatch.GetElapsedTime(grantedAt).TotalMilliseconds,
                            gcMs=(GC.GetTotalPauseDuration()-gcAtGrant).TotalMilliseconds});
                    int available=Ask(id,job,new(kind,Work:countRetained?null:CurrentWork(),Footprints:Footprints())).Workers;
                    Volatile.Write(ref workers,available);
                    gcAtGrant=GC.GetTotalPauseDuration();
                    grantedAt=Stopwatch.GetTimestamp();
                }
                void YieldIfDue(string stage)
                {
                    if(Environment.CurrentManagedThreadId!=coordinator || grantedAt==0 ||
                        Stopwatch.GetElapsedTime(grantedAt).TotalMilliseconds<waveMilliseconds)return;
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
                    lastFrame=now;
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
