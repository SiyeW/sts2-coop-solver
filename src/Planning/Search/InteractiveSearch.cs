using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using CoopBots.Kernel;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;

namespace CoopSolver;

// One below-normal CPU lane for the host. UI ticks only post/coalesce work and
// read immutable publications; a slow native card effect cannot block a frame.
internal sealed class InteractiveSearch
{
    internal static class Dispatcher
    {
        private static readonly Queue<Action> utility=new(),graphs=new(),replays=new();
        private static bool yieldedReplay;
        // A winning line yields to one normal work item per burst, not
        // the entire queue of per-player graph requests.
        internal static void ResumeReplay(Action work)
        {
            lock(utility)replays.Enqueue(work);
            wake.Set();
        }
        private static readonly Queue<(Action Work,long QueuedAt)> opening=new(),live=new();
        private static readonly AutoResetEvent wake=new(false);
        private static long balance,openingTicks,liveTicks;
        internal static (long Opening,long Live) Times=>(Interlocked.Read(ref openingTicks),Interlocked.Read(ref liveTicks));
        internal static void Charge(bool follow,long elapsed)
        {
            if(follow)Interlocked.Add(ref liveTicks,elapsed);else Interlocked.Add(ref openingTicks,elapsed);
            lock(utility)if(split)balance+=elapsed*(follow?-SearchCapacity.OpeningPercent:100-SearchCapacity.OpeningPercent);
        }
        private static volatile bool split;
        internal static bool IsSplit=>split;
        private static bool preferLive=true,preferGraph=true;
        internal static void Split(bool active){lock(utility){if(split!=active)balance=0;split=active;}}
        static Dispatcher()
        {
            var thread=new Thread(Run){Name="CoopSolver simulation",IsBackground=true,Priority=ThreadPriority.BelowNormal};
            if(ExecutionContext.IsFlowSuppressed())thread.Start();else using(ExecutionContext.SuppressFlow())thread.Start();
        }
        internal static void Post(Action work,bool? follow=null,long? queuedSince=null)
        {
            lock(utility)
            {
                if(!follow.HasValue)utility.Enqueue(work);
                else (follow.Value?live:opening).Enqueue((work,queuedSince??Stopwatch.GetTimestamp()));
            }
            wake.Set();
        }
        // A displayed round is interactive work, independent of the
        // opening/live search allocation. It still uses the same simulation lane.
        internal static void PostGraph(Action work)
        {
            lock(utility)graphs.Enqueue(work);
            wake.Set();
        }
        private static void Run()
        {
            while(true)
            {
                Action? work;bool? follow=null;
                lock(utility)
                {
                    bool resume=replays.Count>0 && (yieldedReplay ||
                        utility.Count==0 && graphs.Count==0 && live.Count==0 && opening.Count==0);
                    yieldedReplay=!resume && replays.Count>0;
                    if(resume)
                    {
                        work=replays.Dequeue();
                    }
                    else if(!utility.TryDequeue(out work))
                    {
                        if(graphs.Count>0 && (preferGraph || live.Count==0 && opening.Count==0))
                        {
                            work=graphs.Dequeue();preferGraph=false;
                        }
                        else
                        {
                            // Bound scheduling latency separately from the HUD's
                            // rate window. A long pause must not starve either queue.
                            bool takeLive=live.Count!=0 && (opening.Count==0 || (split?balance>0:preferLive));
                            if(split && opening.TryPeek(out var first) && live.TryPeek(out var second) &&
                                Stopwatch.GetElapsedTime(Math.Min(first.QueuedAt,second.QueuedAt)).TotalMilliseconds>=200)
                                takeLive=second.QueuedAt<first.QueuedAt;
                            follow=takeLive;
                            if(takeLive)work=live.Dequeue().Work;
                            else if(opening.TryDequeue(out var queued))work=queued.Work;
                            preferLive=!takeLive;
                            preferGraph=true;
                        }
                    }
                }
                if(work==null)
                {
                    wake.WaitOne();
                    continue;
                }
                long begin=Stopwatch.GetTimestamp();
                try{work();}
                catch(Exception error) when(error is not OutOfMemoryException)
                {
                    // Utility callbacks also share this thread. A failed cache,
                    // memory measurement or cleanup must not terminate the game.
                    Godot.GD.PrintErr("[CoopSolver] Simulation dispatcher: "+error);
                }
                long after=Stopwatch.GetTimestamp();
                if(follow.HasValue)Charge(follow.Value,after-begin);
                // The worker already runs below normal priority. Ready work
                // can advance in the next slice without a fixed pause.
                Thread.Yield();
            }
        }
    }

    internal sealed record Line(KernelTeamSearch.Action[] Steps,KernelPlanningState[] Trail,TerminalRecord? Ending,
        int EndTurn,int[] Hp,int EnemyCount,int EnemyHp,int Bottles,string[] Risks,double Score,long FoundAt,long FoundNodes,int[]? FirstHp,TreeStep?[] Recipes,int BridgeAfter=0,KernelPlanningState? JoinProof=null,RouteKill[]? Kills=null,HudRoundHp[]? Rounds=null,bool RequireJoin=false,OrderedPrefixProof? OrderProof=null,bool RequireSameEnding=false,EnemyFormation[]? Formations=null)
    {
        internal int CorrectedThrough {get;init;}
        internal Line? MenuAlternative {get;init;}
        // Until replay produces a new Line, Ending still includes potions
        // used before the first remaining step.
        internal int TrimmedPotionUses {get;init;}
        internal int TrimmedRecovery {get;init;}
        internal bool VerifiedPrefix {get;init;}
        internal RouteDependencySession.Replay? RoundReplay {get;init;}
        internal bool HasVerifiedRoute=>VerifiedPrefix || Ending is {Verified:true};
        internal bool HasActionablePreview
        {
            get
            {
                if(!VerifiedPrefix)return false;
                foreach(var step in Steps)
                {
                    if(!step.EndTurn)return true;
                    if(step.TurnStartChoices is {StartsPlayerPhase:true})break;
                }
                return false;
            }
        }
        internal CoopBots.Kernel.ReferenceHot.SolverResult? PackedResult { get; init; }
    }
    internal sealed record PlayedCopy(CardModel? Physical,CardCopy? Selector);
    internal sealed record OrderedPrefixProof(KernelSession Origin,KernelTeamSearch.Action[] Actions,TreeStep?[] Recipes,
        PlayedCopy?[]? PlayedCards=null);
    internal sealed record Stats(int Nodes,long InheritedWork=0);
    internal sealed record Output(int Generation,Line? Result,Stats Metrics,string? Error,bool SuffixFailed=false,bool Exhausted=false)
    {
        internal Line? Preview {get;init;}
        internal CoopBots.Kernel.ReferenceHot.HpLossProofBounds LossBounds {get;init;}
        public PotionRoute<Line>[]? Options {get;init;}
        public bool MinimumLossProven {get;init;}
        public int? ProofPercent {get;init;}
        public double? ProofCoverage {get;init;}
        public int ProofDone {get;init;}
        public int ProofTotal {get;init;}
        public bool ProofBlocked {get;init;}
        public bool OrderConfirmed {get;init;}
        public bool RequestedSuffixVerified {get;init;}
        internal bool PackedProofReused {get;init;}
        internal double? InheritedProofCoverage {get;init;}
    }
    private sealed record Request(int Generation,KernelSession Root,bool Follow,SimulationMeter Meter,Line? Suffix,
        SearchMemoryBudget Memory,PackedGameplaySearch.Input? Packed,string? CaptureError,Func<Line?>? MenuFallback);
    private Request? wanted,owned,exhausted,memoryParked;
    private PackedGameplaySearch? packed;
    private bool lastPackedCandidateVerified;
    private Line? previewLine,line,lastOfferedPackedLine;
    private PackedRouteReplay.PreviewCheckpoint? replayedPreview;
    private PackedGameplaySearch.ReplayedEnding? lastReplayedEnding;
    private string? suffixIssue;
    private Line? lastAdmitted;
    private readonly PotionFront<Line> packedOptions=new();
    private object? lastResult;
    private string? replayError;
    private bool suffixFailed,orderConfirmed,requestedSuffixVerified;
    private Output? output;
    private int scheduled;
    private volatile bool paused;

    internal bool IsExhausted=>Volatile.Read(ref wanted) is {} request && ReferenceEquals(request,Volatile.Read(ref exhausted));
    internal Output? Latest=>Volatile.Read(ref output);
    internal object WorkerStatus()
    {
        var request=Volatile.Read(ref wanted);
        var snapshot=Volatile.Read(ref packed)?.WaveSnapshot()??("unbound",0L,0);
        return new {generation=request?.Generation,paused,exhausted=IsExhausted,
            parked=request!=null && ReferenceEquals(request,Volatile.Read(ref memoryParked)),
            state=snapshot.Item1,elapsedMs=snapshot.Item2,waves=snapshot.Item3};
    }
    internal bool HasRequestedSuffix(KernelSession root)
        => Volatile.Read(ref wanted) is {Suffix:not null} request && ReferenceEquals(request.Root,root);
    internal PackedGameplaySearch.Input? InputFor(KernelSession root)
        =>Volatile.Read(ref wanted) is {} request && ReferenceEquals(request.Root,root)?request.Packed:null;

    internal void Bind(int generation,KernelSession root,bool follow,SimulationMeter meter,Line? suffix,
        SearchMemoryBudget memory,PackedGameplaySearch.Input? packedInput,string? captureError=null,KernelSession? samePosition=null,Func<Line?>? menuFallback=null)
    {
        meter.BeginRoot(root,samePosition,awaitingPackedWork:packedInput!=null && (packedInput.Battle?.PackedBytes>0 || suffix!=null || packedInput.Continuation!=null));
        Volatile.Write(ref wanted,new(generation,root,follow,meter,suffix,memory,packedInput,captureError,menuFallback));
    }

    internal void Pump(bool run)
    {
        paused=!run;
        if(run)
        {
            Volatile.Read(ref packed)?.Wake();
            Schedule();
        }
    }

    internal void RetireForRestart()
    {
        Volatile.Write(ref wanted,null);paused=true;
        Dispatcher.Post(()=>{TearDown();Volatile.Write(ref output,null);});
    }

    internal void Release(){Volatile.Write(ref wanted,null);paused=true;Schedule();}

    private void Schedule()
    {
        var request=Volatile.Read(ref wanted);
        if(request!=null && (ReferenceEquals(request,Volatile.Read(ref exhausted)) ||
            ReferenceEquals(request,Volatile.Read(ref memoryParked)) && request.Memory.Waiting(!paused)))return;
        if(Interlocked.CompareExchange(ref scheduled,1,0)==0)Dispatcher.Post(Work,request?.Follow);
    }

    private void TearDown()
    {
        packed?.Stop();packed=null;
        lastReplayedEnding=null;
        replayedPreview=null;
        Volatile.Write(ref exhausted,null);Volatile.Write(ref memoryParked,null);
        owned=null;line=previewLine=lastOfferedPackedLine=null;lastResult=null;replayError=null;
        suffixIssue=null;lastAdmitted=null;packedOptions.Clear();
    }

    private void Work()
    {
        var request=Volatile.Read(ref wanted);
        try
        {
            if(request==null){TearDown();return;}
            if(paused || ReferenceEquals(request,Volatile.Read(ref exhausted)))return;
            if(owned!=request && packed!=null)TearDown();
            if(request.Packed is not {} input)
            {
                TearDown();
                Volatile.Write(ref exhausted,request);
                Volatile.Write(ref output,new Output(request.Generation,null,new(0),
                    request.CaptureError??"compact:position:"));
                return;
            }
            if(request.Memory.Waiting(active:true))
            {
                Volatile.Write(ref memoryParked,request);
                return;
            }
            Volatile.Write(ref memoryParked,null);
            using var count=request.Meter.Enter();
            RunPacked(request,input);
        }
        catch(Exception ex) when(ex is not OutOfMemoryException)
        {
            if(RouteTrace.Detailed)RouteTrace.Write("worker_exception",new {exception=ex.ToString()});
            Godot.GD.PrintErr("[CoopSolver] Search worker: "+ex);
            var incumbent=ReferenceEquals(request,owned) && line is {Ending.Verified:true}?line:null;
            TearDown();
            if(request!=null && ReferenceEquals(request,Volatile.Read(ref wanted)))
            {
                Volatile.Write(ref exhausted,request);
                Volatile.Write(ref output,new(request.Generation,incumbent,new(0),ex.GetBaseException().Message));
            }
        }
        finally
        {
            Interlocked.Exchange(ref scheduled,0);
            var next=Volatile.Read(ref wanted);
            if(next==null?owned!=null:!paused && !ReferenceEquals(next,request))Schedule();
        }
    }
    private void RunPacked(Request request,PackedGameplaySearch.Input input)
    {
        if(!ReferenceEquals(owned,request))
        {
            TearDown();
            owned=request;
            suffixFailed=requestedSuffixVerified=orderConfirmed=false;
            lastPackedCandidateVerified=false;
            if(request.Suffix is {} suffix)
                foreach(var _ in CheckRequestedSuffix(request.Root,suffix,(verified,_)=>{
                    Consider(verified with { PackedResult = suffixIssue==null && suffix.MenuAlternative==null ? suffix.PackedResult : null });
                },CompleteRequestedSuffix,()=>orderConfirmed=true,reason=>suffixIssue=reason)){}
            string? continuationError=null;
            if (input.Continuation is {} continuation &&
                PackedRouteReplay.Convert(request.Root,continuation,out continuationError,keepReplayedEnding:true)
                    is {Risks.Length:0} retained)
            {
                // The upstream continuation supplies a verified route, not search nodes.
                Consider(retained);
                if(suffixIssue==null && requestedSuffixVerified && line is {} kept && kept!=retained &&
                    retained.PackedResult!=null && kept.Steps.Length==retained.Steps.Length &&
                    kept.Steps.Zip(retained.Steps,RouteComparison.SameAction).All(same=>same))
                    line=kept with {PackedResult=continuation};
            }
            if(request.Follow && (line?.Ending?.Victory!=true || suffixIssue!=null) &&
                SearchWorkerClient.BranchWin(input,request.Root) is {} cached)
            {
                Consider(cached);
                OfferPackedOption(request.Root,cached);
            }
            // A suspended partial wave still owns its working set. Let it
            // finish to a trimmable boundary, respecting pause and cancellation.
            var lease=new PackedWorkLease(request.Follow,
                resume=>!paused && ReferenceEquals(request,Volatile.Read(ref wanted)) &&
                    (resume || !request.Memory.Waiting(active:true)),request.Memory.Trees);
            packed=new PackedGameplaySearch(input,request.Root,request.Meter,captureAlternatives:true,lease:lease);
            if(continuationError!=null)packed.ReportBranchError(PackedGameplaySearch.ReplayError(continuationError));
        }
        var work=packed!;
        var completed=work.Read(out var result);
        var previousPrimary=line;
        if(result!=null && !ReferenceEquals(lastResult,result))
        {
            lastResult=result;
            bool unfinished = result.CombatOutcome == CoopBots.Kernel.ReferenceHot.HotCombatOutcome.Ongoing;
            if (unfinished && line == null &&
                (previewLine==null || result.Snapshot.Turn>=previewLine.EndTurn) &&
                PackedRouteReplay.VerifyPrefix(request.Root,result,replayedPreview,out var checkpoint) is {} preview &&
                preview.HasActionablePreview)
            {
                replayedPreview=checkpoint??replayedPreview;
                if(!ReferenceEquals(previewLine,preview))Consider(preview);
            }

            var candidate = unfinished ? null : work.ReplayTerminal(request.Root,result,replayedPreview,out replayError);
            if(candidate is {Risks.Length:>0} risky)
            {
                replayError="compact:effect:"+risky.Risks[0];
                candidate=null;
            }
            lastPackedCandidateVerified=candidate?.PackedResult!=null;
            if(!unfinished && replayError!=null)work.ReportBranchError(PackedGameplaySearch.ReplayError(replayError));
            if(candidate!=null)
            {
                var counted=work.CountWork(result);
                candidate=candidate with {FoundAt=request.Meter.ActionsWithPacked(counted.NewTransitions,counted.InheritedTransitions),
                    FoundNodes=result.TotalExpandedNodes};
                // Compare verified outcomes, including a win inherited from the previous board.
                Consider(candidate);
            }
        }

        if(!ReferenceEquals(request,Volatile.Read(ref wanted)))return;
        // A winning terminal can pass native replay long before the current pass ends.
        if(work.AdmittedRoute is {} admitted && !ReferenceEquals(admitted,lastAdmitted))
        {
            lastAdmitted=admitted;
            Consider(admitted);
        }
        if(work.Recovered is {} replayed && !ReferenceEquals(replayed,lastReplayedEnding))
        {
            lastReplayedEnding=replayed;
            OfferPackedOption(request.Root,replayed.Line);
            Consider(replayed.Line);
        }
        if(line!=null && !ReferenceEquals(lastOfferedPackedLine,line))
        {
            lastOfferedPackedLine=line;
            OfferPackedOption(request.Root,line);
        }
        // A completed canonical winner must reach the current frame before
        // the worker starts replaying optional phase routes.
        bool initialPassDone=completed || result?.DeferredSearchRunning==true;
        if(initialPassDone && ReferenceEquals(previousPrimary,line) && work.TakeAlternative() is {} alternative)
        {
            var verifiedAlternative=PackedRouteReplay.Convert(request.Root,alternative,out var alternativeError,keepReplayedEnding:true);
            if(alternativeError!=null)work.ReportBranchError(PackedGameplaySearch.ReplayError(alternativeError));
            if(verifiedAlternative is {Ending.Verified:true,Risks.Length:0})
            {
                OfferPackedOption(request.Root,verifiedAlternative);
                Consider(verifiedAlternative);
            }
            else if(verifiedAlternative is {Risks.Length:>0} risky)
                work.ReportBranchError("compact:effect:"+risky.Risks[0]);
        }
        completed &= !work.HasAlternatives;
        var options=packedOptions.Rows;
        if(options.Length==1 && ReferenceEquals(options[0].Value,line))options=[];
        int nodes=(int)Math.Min(int.MaxValue,Math.Max(result?.TotalExpandedNodes??0,work.Expanded));
        var metrics=new Stats(nodes,request.Meter.Inherited);
        string? error=work.TerminalError??work.BranchError;
        if(error==null && work.CapacityError is {} capacity)error="compact:capacity:"+capacity;
        if(completed && error==null && result!=null)
        {
            if(result.HadCapacityRejection)
                error="compact:capacity:"+work.CapacityError;
            else if(result.Snapshot.PredictionGaps.FirstOrDefault(gap=>!gap.Compensated) is {} gap)
                error="compact:effect:"+gap.SourceId+" / "+gap.Reason;
            else if(result.BoundaryReason==CoopBots.Kernel.ReferenceHot.SearchBoundaryReason.UnsupportedEffect)
                error="compact:effect:";
            else if(result.CombatOutcome!=CoopBots.Kernel.ReferenceHot.HotCombatOutcome.Ongoing && !lastPackedCandidateVerified)
                error=replayError?.StartsWith("compact:",StringComparison.Ordinal)==true?replayError:"compact:replay:"+replayError;
            else if(line==null && previewLine==null && input.Policy.RequiredFirst is {} action)
            {
                // A constrained expansion can finish without producing a route.
                // Replay the observed action against the native offer before giving up.
                if(request.MenuFallback?.Invoke() is {} fallback)Consider(fallback);
                if(line==null && previewLine==null)error="compact:action:"+action.Kind;
            }
        }
        bool exhaustedCompact=error==null && completed && input.Policy.ContinueFrontier &&
            result is {WasLosslesslyExhausted:true,HadCapacityRejection:false};
        bool minimumLossProven=exhaustedCompact && lastPackedCandidateVerified &&
            line is {Ending.Verified:true,Risks.Length:0} && ReferenceEquals(line.PackedResult,result);
        Volatile.Write(ref output,new Output(request.Generation,line,metrics,error??suffixIssue,suffixFailed,Exhausted:exhaustedCompact)
        {
            Preview=line==null?previewLine:null,OrderConfirmed=orderConfirmed,
            RequestedSuffixVerified=requestedSuffixVerified,Options=options,
            MinimumLossProven=minimumLossProven,ProofCoverage=minimumLossProven?1d:null,
            LossBounds=error==null?work.LossBounds:default
        });
        if(completed)
        {
            Volatile.Write(ref exhausted,request);
            work.Stop();
            packed=null;
        }
    }

    private void Consider(Line candidate)
    {
        if(candidate.VerifiedPrefix)
        {
            if(candidate.HasActionablePreview)previewLine=candidate;
            return;
        }
        if(candidate.Ending is not {Verified:true})return;
        if(line!=null)
        {
            if(candidate.Ending==null && (line.Ending!=null || candidate.Score<=line.Score))return;
            if(candidate.Ending!=null && line.Ending!=null)
            {
                int rank=RouteComparison.ComparePlans(candidate.Ending,candidate.Steps.Length,line.Ending,line.Steps.Length,candidate.Rounds,line.Rounds);
                if(rank<=0)return;
            }
        }
        SetLine(candidate);
    }

    private void SetLine(Line candidate)=>line=candidate;

    private void OfferPackedOption(KernelSession root,Line candidate)
    {
        if(candidate.Ending is not {Verified:true} || candidate.Risks.Length!=0 ||
            packedOptions.Rows.Any(row=>ReferenceEquals(row.Value,candidate)))
            return;
        packedOptions.Offer(PotionCost.From(root,candidate),candidate,
            (left,right)=>RouteComparison.ComparePlans(left.Ending!,left.Steps.Length,right.Ending!,right.Steps.Length,
                left.Rounds,right.Rounds));
    }
    private void CompleteRequestedSuffix(bool verified)
    {
        requestedSuffixVerified=verified;
        suffixFailed=!verified;
    }

    internal static IEnumerable<bool> CheckRequestedSuffix(KernelSession root,Line suffix,
        Action<Line,KernelSession> accept,Action<bool> complete,Action checkedOrder,Action<string>? report=null)
    {
        bool verified=false,order=false;
        void Issue(string reason,Line? actual)
        {
            report?.Invoke("compact:replay:"+reason);
            if(RouteTrace.SampleReplayError(root,reason))
                RouteTrace.Write("live_suffix_difference",new {round=root.TurnNumber,reason,
                    steps=suffix.Steps.Length,expected=suffix.Ending?.PostCombatHp,
                    observed=actual?.Ending?.PostCombatHp,turn=actual?.EndTurn,expectedTurn=suffix.EndTurn});
        }
        foreach(var tick in ReplayKnown(root,suffix,null,(line,state)=>{
            verified=true;
            if(RouteTrace.Detailed)RouteTrace.Write("suffix_replayed",new {root=RouteTrace.RootId(root),
                expected=suffix.Ending?.PostCombatHp,result=line.Ending?.PostCombatHp,order,cards=line.Steps.Length});
            if(suffix.Ending is {Verified:true,Victory:true} expected && line.Ending is {} ending &&
                (!ending.Victory || !expected.PostCombatHp.SequenceEqual(ending.PostCombatHp)))
                Issue("live-ending-changed",line);
            else if(order)checkedOrder();
            accept(line,state);
        },checkedOrder:()=>order=true))yield return tick;
        if(!verified && suffix.Ending is {Verified:true,Victory:true} && suffix.Steps.Length>0)
        {
            // A strict replay may reject only the old endpoint. A fresh win
            // is still usable, without the old proof, graph or search result.
            if(!suffix.RequireJoin && (suffix.RequireSameEnding || order))
            {
                var retry=suffix with {OrderProof=null,RequireSameEnding=false,PackedResult=null};
                foreach(var tick in ReplayKnown(root,retry,null,(line,state)=>{
                    if(line is not {Ending:{Verified:true,Victory:true},Risks.Length:0})return;
                    Issue("live-ending-recovered",line);
                    verified=true;
                    accept(line,state);
                }))yield return tick;
            }
            if(!verified)Issue("live-suffix-rejected",null);
        }
        if(suffix.MenuAlternative is {} menu)
        {
            foreach(var tick in ReplayKnown(root,menu,null,(line,state)=>{
                if(line.Ending is not {Verified:true} || line.Risks.Length!=0)return;
                verified=true;
                if(RouteTrace.Detailed)RouteTrace.Write("alternate_replayed",new {root=RouteTrace.RootId(root),
                    expected=menu.Ending?.PostCombatHp,result=line.Ending.PostCombatHp});
                accept(line,state);
            }))yield return tick;
        }
        complete(verified);
    }

    private static bool RebindPlayedCopy(KernelSession state,PlayedCopy played,ref KernelTeamSearch.Action step,ref TreeStep? recipe)
    {
        if(step.Card==null)return false;
        var hand=state.Hand(step.Player).ToArray();
        string key=step.CardStateKey;
        if(string.IsNullOrEmpty(key))key=state.CardStateKey(step.Card);
        int slot=Array.FindIndex(hand,card=>ReferenceEquals(card,played.Physical) && state.CardStateKey(card)==key);
        var equivalent=Enumerable.Range(0,hand.Length).Where(i=>state.CardStateKey(hand[i])==key).ToArray();
        if(slot<0 && played.Selector is {} selector && selector.Key==key && (uint)selector.Occurrence<(uint)equivalent.Length)
            slot=equivalent[selector.Occurrence];
        if(slot<0)return false;
        int original=recipe?.Move.Kind==MoveKind.Card?ActionFrontier.RebindEquivalent(state,recipe,step.CardStateOccurrence).Move.Slot:
            (uint)step.CardStateOccurrence<(uint)equivalent.Length?equivalent[step.CardStateOccurrence]:-1;
        if(slot==original)return false;
        step=step with {Card=hand[slot],CardStateKey=key,CardStateOccurrence=Array.IndexOf(equivalent,slot)};
        if(recipe?.Move.Kind==MoveKind.Card)recipe=recipe with {Move=recipe.Move with {Slot=slot}};
        return true;
    }

    internal delegate bool ReplayStep(KernelSession parent, ref KernelSession child, int index,
        out KernelTeamSearch.Action? action, out TreeStep? recipe);

    internal static IEnumerable<bool> ReplayKnown(KernelSession root,Line? suffix,SeedRoute? seed,Action<Line,KernelSession> accept,Action? checkedOrder=null,bool allowUnfinished=false)
    {
        int length=suffix?.Steps.Length??seed!.Steps.Length;
        return ReplayRoute(root,length,ReplaySaved,accept,suffix,checkedOrder,allowUnfinished:allowUnfinished || suffix?.VerifiedPrefix==true);

        bool ReplaySaved(KernelSession state, ref KernelSession child, int index,
            out KernelTeamSearch.Action? action, out TreeStep? recipe)
        {
            var saved=seed?.Steps[index];
            recipe=suffix?.Recipes.ElementAtOrDefault(index)??saved?.Recipe;
            var step=suffix?.Steps[index]??(recipe==null?saved?.Bind(child):null);
            if(recipe!=null)recipe=ActionFrontier.RebindEquivalent(child,recipe,step?.CardStateOccurrence??saved?.Occurrence??0);
            var input=step;
            if(recipe==null && step?.Card!=null && !string.IsNullOrEmpty(step.CardStateKey) &&
                child.FindSimulatedCardByKey(step.Player,step.CardStateKey,step.CardStateOccurrence)==null)
                input=step with {CardStateOccurrence=0};
            if(recipe==null && input?.Card!=null && !string.IsNullOrEmpty(input.CardStateKey) &&
                child.FindSimulatedCardByKey(input.Player,input.CardStateKey,input.CardStateOccurrence)==null)
            {
                action=null;
                TraceFailure("当前手牌找不到该状态的卡牌");
                return false;
            }
            if(ActionFrontier.ReplayRecorded(state,ref child,input,ref recipe,out action,out string reason))return true;
            TraceFailure(reason);
            return false;

            void TraceFailure(string reason)
            {
                if(suffix==null)return;
                RouteTrace.Write("route_suffix_step_failed",new {
                    root=RouteTrace.RootId(root),replayRound=state.TurnNumber,step=index+1,
                    seat=state.Party.ToList().FindIndex(player=>player.NetId==step?.Player.NetId)+1,
                    cardOrPotion=step?.Card?.Id.Entry??step?.Potion?.Id.Entry,
                    endTurn=step?.EndTurn,target=step?.Target?.CombatId,reason
                });
            }
        }
    }

    internal static IEnumerable<bool> ReplayRoute(KernelSession root, int length, ReplayStep replay,
        Action<Line,KernelSession> accept, Line? suffix=null, Action? checkedOrder=null, bool allowUnfinished=false,
        (Line Line,KernelSession End)? verifiedPrefix=null)
    {
        bool cardsRebound=false,orderMatches=false;
        int? prefixRecovery=null;
        int prefixUses=0;
        if(suffix?.OrderProof is {} proof)
        {
            var simulated=proof.Origin;
            bool comparable=true;
            for(int i=0;i<proof.Actions.Length;i++)
            {
                var action=proof.Actions[i];var recipe=proof.Recipes[i];
                if(proof.PlayedCards?.ElementAtOrDefault(i) is {} played)
                    cardsRebound|=RebindPlayedCopy(simulated,played,ref action,ref recipe);
                if(!RouteDependencies.ReplayAction(simulated,action,recipe,out var after,out _))
                {comparable=false;break;}
                simulated=after;yield return false;
            }
            if(comparable)
            {
                // A new live capture resets its counters. Measure both intervals
                // against their own root, including overkill and death saves.
                prefixRecovery=simulated.Party.Sum(p=>simulated.Hp(p.Creature))-
                    proof.Origin.Party.Sum(p=>proof.Origin.Hp(p.Creature))+
                    DeathSaves.DamageSince(proof.Origin,simulated);
                prefixUses=DeathSaves.UsedBottles(simulated)-DeathSaves.UsedBottles(proof.Origin);
                var controlled=root.Party.Select(p=>p.NetId).ToArray();
                var expectedPrefix=simulated.PlanningState(controlled);var observed=root.PlanningState(controlled);
                if(expectedPrefix.Reusable && observed.Reusable)
                {
                    if(!expectedPrefix.Matches(observed))
                    {
                        var existing=proof.Origin.PlanningState(controlled).CardIdentities();
                        orderMatches=expectedPrefix.Matches(observed,existing);
                        if(orderMatches)cardsRebound=true;
                        else
                        {
                            string? difference=expectedPrefix.FirstMismatch(observed);
                            Godot.GD.Print("[CoopSolver] Matched route input, observed state differs: "+difference);
                            RouteTrace.Write("route_order_state_mismatch",new {
                                root=RouteTrace.RootId(root),replayRound=root.TurnNumber,difference
                            });
                        }
                    }
                    else orderMatches=true;
                    // An equivalent copy can leave a different hand order.
                    // In that case replay the suffix without inheriting the graph.
                    if(orderMatches && !cardsRebound)checkedOrder?.Invoke();
                    yield return false;
                }
            }
            // Without matching prefix evidence, use the observed board to
            // validate the remaining actions and their actual outcome afresh.
        }
        var prior=verifiedPrefix?.Line;
        var state=(verifiedPrefix?.End??root).ForkForReplay();
        var deaths=new RouteDeaths(state,prior);
        var actual=prior==null?new List<KernelTeamSearch.Action>():new(prior.Steps);
        var rebound=prior==null?new List<TreeStep?>():new(prior.Recipes);
        var states=prior==null?new List<KernelPlanningState>():new(prior.Trail);
        var risks=new HashSet<string>();
        var seats=state.Party.Select(p=>p.NetId).ToArray();
        RouteDependencySession.ReplayRecorder? roundReplay=seats.Length>1?new(root,state,prior):null;
        bool joined=false;int[]? firstHp=prior?.FirstHp;
        for(int index=actual.Count;index<length;index++)
        {
            if(state.HasTerminal)break;
            var child=state.ForkForReplay();
            if(!replay(state,ref child,index,out var action,out var recipe))break;
            if(roundReplay!=null && risks.Count==0 && !RouteDependencies.HasReplayRisk(child))
                roundReplay.Observe(state,child,index,action!);
            state=child;deaths.Observe(state,actual.Count,action);actual.Add(action!);rebound.Add(recipe);
            if(firstHp==null && (state.HasTerminal || state.RoundsAdvanced!=root.RoundsAdvanced))firstHp=state.Party.Select(p=>state.Hp(p.Creature)).ToArray();
            ReplayCoverage.Collect(state,risks);states.Add(state.PlanningState(seats));
            if(suffix!=null && actual.Count==suffix.BridgeAfter && suffix.JoinProof!=null)
            {
                joined=states[^1].Matches(suffix.JoinProof);
                if(suffix.RequireJoin && !joined)yield break;
            }
            yield return false;
        }
        var hp=state.Party.Select(p=>state.Hp(p.Creature)).ToArray();var enemies=state.RemainingOpposition();
        int bottles=state.Party.Sum(state.HeldPotionCount);
        if (actual.Count == 0 || !state.HasTerminal && !allowUnfinished ||
            suffix?.RequireJoin == true && !joined) yield break;
        if(allowUnfinished && (actual.Count!=length || risks.Count!=0))yield break;
        var record=state.HasTerminal?DeathSaves.WithInventory(TerminalRecord.Capture(state,state.Party,true,""),root,state):null;
        if((orderMatches || suffix?.RequireSameEnding==true) && suffix?.Ending is {} expected)
        {
            if(record is not {Verified:true} || record.Victory!=expected.Victory ||
                !record.PostCombatHp.SequenceEqual(expected.PostCombatHp) ||
                record.RemainingEnemyHp!=expected.RemainingEnemyHp || record.RemainingEnemies!=expected.RemainingEnemies)
                yield break;
            if(cardsRebound && (actual.Count!=length || state.TurnNumber!=suffix.EndTurn ||
                bottles!=suffix.Bottles || record.OutstandingStolenResource!=expected.OutstandingStolenResource))
                yield break;
            if(suffix.RequireSameEnding)
            {
                var compared=suffix.OrderProof is {} order ? DeathSaves.WithInventory(record,order.Origin,state) : record;
                if(prefixRecovery is int recovery)
                    compared=GoalResult.Tag(compared with {
                        ResourcesConsumed=prefixUses+record.ResourcesConsumed,
                        ConsumablePreservationPremium=recovery+record.ConsumablePreservationPremium
                    },GoalResult.For(compared));
                if(state.TurnNumber!=suffix.EndTurn || !compared.MatchesEndingFacts(expected) ||
                    compared.ResourcesConsumed+suffix.TrimmedPotionUses!=expected.ResourcesConsumed ||
                    compared.ConsumablePreservationPremium+suffix.TrimmedRecovery!=expected.ConsumablePreservationPremium ||
                    compared.OutstandingStolenResource!=expected.OutstandingStolenResource ||
                    GoalResult.For(compared)!=GoalResult.For(expected))
                {
                    if(RouteTrace.Detailed && RouteTrace.SampleReplayError(root,"suffix-facts"))
                        RouteTrace.Write("suffix_facts",new {expected,compared,prefixRecovery,prefixUses,
                            suffix.TrimmedPotionUses,suffix.TrimmedRecovery,turn=state.TurnNumber,suffix.EndTurn,
                            expectedGoal=GoalResult.For(expected),actualGoal=GoalResult.For(compared)});
                    yield break;
                }
            }
        }
        var steps=actual.ToArray();
        var recipes=rebound.ToArray();
        accept(new(steps,states.ToArray(),record,state.TurnNumber,hp,enemies.Count,enemies.Hp,bottles,ReplayCoverage.RouteDetails(risks.ToArray(),actual),
            suffix?.Score??0,suffix?.FoundAt??-1,suffix?.FoundNodes??0,firstHp,recipes,
            Kills:deaths.Freeze(),Rounds:deaths.Rounds(),Formations:deaths.Formations())
        {VerifiedPrefix=allowUnfinished && record==null,
            RoundReplay=roundReplay?.Complete(steps,recipes,state,includeFinal:risks.Count==0)},state);
    }
}
