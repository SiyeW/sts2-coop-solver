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
        private static readonly Queue<Action> utility=new(),opening=new(),live=new(),graphs=new();
        private static readonly AutoResetEvent wake=new(false);
        private static long balance,openingTicks,liveTicks;
        internal readonly record struct NativeTiming(long Busy,long Graph,long Pacing,long Idle)
        {
            public static NativeTiming operator -(NativeTiming a,NativeTiming b)
                => new(a.Busy-b.Busy,a.Graph-b.Graph,a.Pacing-b.Pacing,a.Idle-b.Idle);
        }
        internal static NativeTiming Timing => default;
        internal static (long Opening,long Live) Times=>(Interlocked.Read(ref openingTicks),Interlocked.Read(ref liveTicks));
        internal static void Charge(bool follow,long elapsed)
        {
            if(follow)Interlocked.Add(ref liveTicks,elapsed);else Interlocked.Add(ref openingTicks,elapsed);
            lock(utility)if(split)balance+=elapsed*(follow?-SearchCapacity.OpeningPercent:100-SearchCapacity.OpeningPercent);
        }
        private static volatile bool split;
        private static bool preferLive=true,preferGraph=true;
        internal static void Split(bool active){lock(utility){if(split!=active)balance=0;split=active;}}
        static Dispatcher()
        {
            var thread=new Thread(Run){Name="CoopSolver simulation",IsBackground=true,Priority=ThreadPriority.BelowNormal};
            if(ExecutionContext.IsFlowSuppressed())thread.Start();else using(ExecutionContext.SuppressFlow())thread.Start();
        }
        internal static void Post(Action work,bool? follow=null)
        {
            lock(utility)(follow==null?utility:follow.Value?live:opening).Enqueue(work);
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
                    if(!utility.TryDequeue(out work))
                    {
                        if(graphs.Count>0 && (preferGraph || live.Count==0 && opening.Count==0))
                        {
                            work=graphs.Dequeue();preferGraph=false;
                        }
                        else
                        {
                            bool takeLive=live.Count!=0 && (opening.Count==0 || (split?balance>0:preferLive));
                            follow=takeLive;(takeLive?live:opening).TryDequeue(out work);preferLive=!takeLive;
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
        internal bool VerifiedPrefix {get;init;}
        internal RouteDependencySession.Replay? RoundReplay {get;init;}
        internal bool HasVerifiedRoute=>VerifiedPrefix || Ending is {Verified:true};
        internal CoopBots.Kernel.ReferenceHot.SolverResult? PackedResult { get; init; }
    }
    internal sealed record PlayedCopy(CardModel? Physical,CardCopy? Selector);
    internal sealed record OrderedPrefixProof(KernelSession Origin,KernelTeamSearch.Action[] Actions,TreeStep?[] Recipes,
        PlayedCopy?[]? PlayedCards=null);
    internal sealed record Stats(int Nodes,int Evaluations,int ReusedNodes,int ReusedJobs,bool Recovering,int Rotations,int[]? PassHp=null,int[]? DefendedHp=null,int LoadedSeeds=0,int HumanSteps=0,int Joined=0,int LiveInputs=0,int LivePlans=0,int LiveBranches=0,int OpeningContinuations=0,int SharedDepth=0,long SharedBackups=0,long InheritedWork=0)
    { internal int? ProvenTurnLoss {get;init;} internal VerifiedRouteJoins.Count? VerifiedJoins {get;init;} }
    internal sealed record Output(int Generation,Line? Result,Stats Metrics,string? Error,bool SuffixFailed=false,bool Exhausted=false)
    { internal Line? Preview {get;init;} public PotionRoute<Line>[]? Options {get;init;} public bool MinimumLossProven {get;init;} public int? ProofPercent {get;init;} public double? ProofCoverage {get;init;} public int ProofDone {get;init;} public int ProofTotal {get;init;} public bool ProofBlocked {get;init;} public bool OrderConfirmed {get;init;} public bool RequestedSuffixVerified {get;init;} internal bool PackedProofReused {get;init;} internal double? InheritedProofCoverage {get;init;} }
    private sealed record Request(int Generation,KernelSession Root,Player[] Actors,bool Follow,SimulationMeter Meter,Line? Suffix,string? SeedDir,string Attempt,SeedRoute? Seed,BattleExchange? Exchange,BattleExchange.Position? Position,SearchMemoryBudget Memory,FightEvaluation Evaluation,PackedGameplaySearch.Input? Packed);
    private Request? wanted,owned,exhausted,memoryParked,packedFinished;
    private PackedGameplaySearch? packed;
    private SharedTreeWalk? proof;
    private IEnumerator<bool>? packedProof;
    private bool packedProofAttempted,lastPackedCandidateVerified;
    private Line? previewLine;
    private bool chosenByCurrentPackedSearch;
    private Line? lastOfferedPackedLine;
    private readonly PotionFront<Line> packedOptions=new();
    private PotionRoute<Line>[]? continuedOptions;
    private int packedNodes;
    private bool retainedPackedProof;
    private double? retainedPackedCoverage;
    private double? packedProofStartCoverage;
    private bool tryHeuristic=true;
    // Before the first win, keep enumerating legal prefixes but reserve most
    // simulated actions for searches that can actually reach a terminal.
    private long preWinWalkDebt;
    internal long LossWalkSlices {get;private set;}
    internal bool IsExhausted=>Volatile.Read(ref wanted) is {} request && ReferenceEquals(request,Volatile.Read(ref exhausted));
    private Output? output;
    private int scheduled;
    private volatile bool paused;
    private AnytimeSearch? planner;
    // Read only on the search dispatcher, including the tree left by a finished worker.
    private AnytimeSearch.Node? stoppedTree;
    internal AnytimeSearch.Node? CurrentTree(KernelSession board)=>ReferenceEquals(owned?.Root,board)?planner?.MemoryRoot??stoppedTree:null;
    private TournamentRun? reference;
    private IEnumerator<bool>? warmup,checkSuffix;
    private object? lastSeed,lastResult;
    private bool potionPhase,suffixFailed,orderConfirmed,requestedSuffixVerified;
    private int slices;
    private bool attachmentChecked;
    private long lastSnapshot;
    private readonly SearchMemoryBudget fallbackMemory=new();
    private Line? line;
    private int[]? passHp,defendedHp;
    internal Output? Latest=>Volatile.Read(ref output);
    internal FightEvaluation Evaluation {get;set;}=new();
    internal void Bind(int generation,KernelSession root,Player[] actors,bool follow,SimulationMeter meter,Line? suffix,string? seedDir,string attempt,SeedRoute? seed,BattleExchange? exchange,BattleExchange.Position? position,SearchMemoryBudget? memory=null,PackedGameplaySearch.Input? packedInput=null,KernelSession? samePosition=null)
    {
        meter.BeginRoot(root,samePosition);
        if (packedInput?.RetainedRootWork is { Length: > 0 } retained)
            meter.SetPackedTransitions(root,0,retained.Length);
        Volatile.Write(ref wanted,new(generation,root,actors,follow,meter,suffix,seedDir,attempt,seed,exchange,position,exchange?.Memory??memory??fallbackMemory,Evaluation,packedInput));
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
        ReleaseWorkers();
        Volatile.Write(ref exhausted,null);Volatile.Write(ref memoryParked,null);
        owned=null;stoppedTree=null;line=null;lastResult=lastSeed=null;
        chosenByCurrentPackedSearch=false;lastOfferedPackedLine=null;previewLine=null;packedOptions.Clear();
        packedFinished=null;continuedOptions=null;packedNodes=0;retainedPackedProof=false;retainedPackedCoverage=null;
    }
    private void ReleaseWorkers()
    {
        packed?.Stop();packed=null;
        packedProof?.Dispose();packedProof=null;
        packedProofAttempted=false;packedProofStartCoverage=null;
        reference?.Dispose();reference=null;warmup?.Dispose();warmup=null;checkSuffix?.Dispose();checkSuffix=null;
        proof?.Dispose();proof=null;
        planner?.Dispose();planner=null;
    }
    private bool ProofMatchesLine()=>
        proof is {AtCurrentRoot:true,Complete:true} && planner?.Best is {Record:{} ending,Script:{} script} && line?.Ending is {} selected &&
        AnytimeSearch.ComparePlans(selected,line.Steps.Length,ending,script.Count,line.Rounds,planner.BestRoundHp)==0;
    private void Work()
    {
        var request=Volatile.Read(ref wanted);
        bool waitingForFrame=false;
        long nativeStart=0;
        try
        {
            if(request==null){TearDown();return;}
            if(paused || ReferenceEquals(request,Volatile.Read(ref exhausted)))return;
            // The previous packed worker cannot resume once its request is obsolete.
            // Retire it before testing the shared memory limit for the new root.
            if(owned!=request && packed!=null)TearDown();
            if(request.Memory.Waiting(active:true))
            {
                // Complete an already-started ownership transfer before a
                // reclamation job can mutate either of its graphs.
                if(planner?.Recovering==true && owned==request)
                {
                    using var recoveryWork=request.Meter.Enter();
                    planner.ResumeRecovery(Stopwatch.StartNew(),TimeSpan.FromMilliseconds(4));
                    return;
                }
                // An abandoned transfer cannot be used by the next request and
                // would otherwise keep reclamation waiting indefinitely.
                if(owned!=request && (planner?.Recovering==true || request.Follow && planner?.InSharedTree==true))
                    TearDown();
                Volatile.Write(ref memoryParked,request);
                return;
            }
            Volatile.Write(ref memoryParked,null);
            using var count=request.Meter.Enter();
            bool continued=ReferenceEquals(request,packedFinished);
            if(!continued && request.Packed is {} input)
            {
                RunPacked(request,input);
                return;
            }
            if(!SearchFramePacing.TryStart())
            {
                waitingForFrame=true;
                return;
            }
            nativeStart=Stopwatch.GetTimestamp();
            if(request.Follow)request.Exchange?.Prepare(request.Position);
            if(request!=owned ||
                !continued && request.Follow && planner?.InSharedTree==false && request.Position?.Anchor!=null && !attachmentChecked)
            {
                bool sameRoot=owned!=null && ReferenceEquals(request.Root,owned.Root);
                var previous=planner;planner=null;
                TearDown();
                owned=request;passHp=defendedHp=null;slices=0;potionPhase=false;suffixFailed=orderConfirmed=requestedSuffixVerified=false;
                attachmentChecked=request.Position?.Anchor!=null;
                proof=null;tryHeuristic=true;preWinWalkDebt=0;
                try
                {
                    planner=CreatePlanner(request);
                    if(request.SeedDir!=null || request.Seed!=null)planner.LoadSeeds(request.SeedDir,request.Attempt,request.Seed);
                    if(previous!=null && sameRoot)planner.KeepBestFromSameRoot(previous);
                    if(previous!=null && !sameRoot && request.Follow && !previous.InSharedTree && !planner.InSharedTree && !previous.Recovering)
                    {
                        planner.InheritCompatibleWork(previous);
                        previous=null;
                    }
                }
                finally {previous?.Dispose();}
                if(request.Suffix!=null || request.Follow && (planner.MemoryRoot.BestTerminal!=null || request.Position?.Anchor?.BestTerminal!=null))
                    checkSuffix=CheckCached(request).GetEnumerator();
                warmup=Warmup(request,planner).GetEnumerator();
            }
            var p=planner!;
            // Recovery rebases the tree across slices. Searches that retain a
            // node between slices must start after the new root is settled.
            if(p.Recovering && !p.ResumeRecovery(Stopwatch.StartNew(),TimeSpan.FromMilliseconds(5)))return;
            p.AdvanceBridge();p.AdvanceJoin();
            p.VerifyPendingWin(TimeSpan.FromMilliseconds(2));
            if(!request.Follow && request.Exchange?.ConfirmedOpening is {} promoted)Consider(promoted);
            var target=line?.Ending is {Verified:true} incumbent?incumbent:null;
            bool winning=target?.Victory==true;
            var proofTarget=target==null?null:p.InEvidenceScope(target);
            bool resourceDone=winning && (p.Proves(proofTarget!) || p.MeetsOpeningBound(target!));
            bool goals=GoalResult.KindAt(request.Root)!=CombatGoal.None;
            if(goals)resourceDone=false;
            p.Simplifying=resourceDone;
            p.Target=resourceDone || goals?null:proofTarget;
            bool finalize=p.AllTerminals;
            if(proof==null || !proof.AtCurrentRoot || finalize!=proof.ComparingKnownRoutes)
            {
                proof?.Dispose();proof=new(p,request.Root,exhaustive:true,comparingKnownRoutes:finalize);
            }
            // Both selectors grow the same graph. Prefer the current unexplored
            // branch while it rules out alternatives. Once certified, this root
            // runs only ordinary route search until every legal ending is known.
            bool seekingWin=!winning && !finalize && !p.Finished;
            long beforeSlice=SimulationMeter.ThreadActions;
            bool useWalk=(!seekingWin || preWinWalkDebt==0) && proof is {Finished:false} && (!tryHeuristic || finalize) && !p.Recovering && checkSuffix==null && warmup==null;
            if(useWalk)
            {
                if(winning && !finalize)LossWalkSlices++;
                proof!.Advance(TimeSpan.FromMilliseconds(5));
            }
            tryHeuristic=useWalk;
            bool finished=checkSuffix==null && ProofMatchesLine();
            if(!finished && !useWalk)
            {
                if(checkSuffix!=null)
                {
                    long start=Stopwatch.GetTimestamp();
                    do
                    {
                        if(checkSuffix.MoveNext())continue;
                        checkSuffix.Dispose();checkSuffix=null;lastSnapshot=0;break;
                    }while(Stopwatch.GetElapsedTime(start).TotalMilliseconds<4);
                }
                else if(warmup!=null)
                {
                    long start=Stopwatch.GetTimestamp();
                    do
                    {
                        if(warmup.MoveNext())continue;
                        warmup.Dispose();warmup=null;break;
                    }while(Stopwatch.GetElapsedTime(start).TotalMilliseconds<4);
                }
                else
                {
                    if(++slices%3==0 && (!potionPhase || reference!=null))
                    {
                        try{ReferenceSlice(request);}
                        catch(Exception e) when(e is IndexOutOfRangeException or ArgumentOutOfRangeException)
                        {
                            // Discard only the optional reference job for this root.
                            Godot.GD.PrintErr("[CoopSolver] Reference candidate rejected: "+e);
                            reference?.Dispose();reference=null;potionPhase=true;
                        }
                    }
                    else if(resourceDone || !p.AdvancePrefix(TimeSpan.FromMilliseconds(5)))
                    {
                        long before=SimulationMeter.ThreadActions;
                        p.Advance(TimeSpan.FromMilliseconds(5));
                        p.ChargeUnrestricted(SimulationMeter.ThreadActions-before);
                    }
                }
            }
            long spent=SimulationMeter.ThreadActions-beforeSlice;
            if(!seekingWin || spent==0)preWinWalkDebt=0;
            else if(useWalk)preWinWalkDebt=4*spent;
            else preWinWalkDebt=Math.Max(0,preWinWalkDebt-spent);
            if(checkSuffix==null && p.Best is {} best && !ReferenceEquals(best,lastResult))
            {
                lastResult=best;
                if(VerifiedBestLine(p,DisplayVisits(request)) is {} candidate)
                    Consider(candidate);
            }
            finished=finished && ProofMatchesLine();
            if(finished || Environment.TickCount64>=lastSnapshot || Latest?.Result!=line || Latest?.Generation!=request.Generation)
            {
                lastSnapshot=Environment.TickCount64+220;
                passHp??=p.PassHp;defendedHp??=p.DefendedHp;
                bool optimal=(!goals || finished) && line is {Ending:{Verified:true} result,Risks.Length:0} &&
                    (finished || p.Proves(p.InEvidenceScope(result)) || result.Victory && p.MeetsOpeningBound(result));
                if(optimal)p.RecordSolution(line!);
                if(optimal && !request.Follow)request.Exchange?.CertifyOpening(line!.Ending!);
                var confirmed=line?.Ending is {Verified:true} ending?ending:null;
                double? coverage=optimal?1d:confirmed!=null?p.Coverage(p.InEvidenceScope(confirmed)):null;
                var options=p.PotionRoutes.Rows;
                if(continued)
                {
                    if(!ReferenceEquals(options,continuedOptions))
                    {
                        continuedOptions=options;
                        foreach(var route in options)packedOptions.Offer(route.Cost,route.Value,AnytimeSearch.CompareLines);
                    }
                    options=packedOptions.Rows;
                    if(options.Length==1 && ReferenceEquals(options[0].Value,line))options=[];
                }
                int nodes=(int)Math.Min(int.MaxValue,(long)p.Nodes+packedNodes);
                Volatile.Write(ref output,new Output(request.Generation,line,new(nodes,p.SettledPlans,p.ReusedNodes,p.ReusedRoundRows,p.Recovering,0,passHp,defendedHp,p.LoadedSeeds,p.LoadedHumanSteps,p.JoinedContinuations,p.LiveInputs,p.LivePlans,p.LiveBranches,p.OpeningContinuations,p.SharedDepth,p.SharedBackups,request.Meter.Inherited){ProvenTurnLoss=p.HeadComplete?p.MinimumHeadLoss:null,VerifiedJoins=p.JoinStats},null,suffixFailed,Exhausted:finished)
                {Preview=line==null?previewLine:null,Options=options,MinimumLossProven=optimal,ProofCoverage=coverage,
                    ProofBlocked=!optimal && proof?.Blocked==true,OrderConfirmed=orderConfirmed,RequestedSuffixVerified=requestedSuffixVerified,
                    PackedProofReused=retainedPackedProof,InheritedProofCoverage=retainedPackedCoverage});
                if(finished)
                {
                    Volatile.Write(ref exhausted,request);
                    if(ReferenceEquals(request,Volatile.Read(ref wanted)))Dispatcher.Split(false);
                    stoppedTree=p.MemoryRoot;ReleaseWorkers();
                    return;
                }

            }
        }
        catch(Exception ex)
        {
            Godot.GD.PrintErr("[CoopSolver] Search worker: "+ex);
            var incumbent=ReferenceEquals(request,owned) && line is {Ending.Verified:true} ? line : null;
            TearDown();
            if(request!=null && ReferenceEquals(request,Volatile.Read(ref wanted)))
            {
                Volatile.Write(ref exhausted,request);
                Volatile.Write(ref output,new(request.Generation,incumbent,new(0,0,0,0,false,0),ex.GetBaseException().Message));
            }
        }
        finally
        {
            if(nativeStart!=0)SearchFramePacing.Finish(nativeStart);
            Interlocked.Exchange(ref scheduled,0);
            var next=Volatile.Read(ref wanted);
            if(next==null?owned!=null:!waitingForFrame && !paused && (next.Packed==null
                || ReferenceEquals(next,packedFinished) || !ReferenceEquals(next,request)))Schedule();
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
                    Consider(verified with { PackedResult = suffix.PackedResult });
                },CompleteRequestedSuffix,()=>orderConfirmed=true)){}
            if (input.Continuation is {} continuation &&
                PackedRouteReplay.Convert(request.Root,continuation,out _) is {} retained)
            {
                // The upstream continuation supplies a verified route, not search nodes.
                line ??= retained;
                if (requestedSuffixVerified && line.PackedResult == request.Suffix?.PackedResult)
                    line = line with { PackedResult = continuation };
            }
            var lease=new PackedWorkLease(request.Follow,
                ()=>!paused && ReferenceEquals(request,Volatile.Read(ref wanted)) && !request.Memory.Waiting(active:true),request.Memory.Trees);
            packed=new PackedGameplaySearch(input,request.Root,request.Meter,captureAlternatives:true,lease:lease);
        }
        var work=packed!;
        var completed=work.Read(out var result);
        var previousPrimary=line;
        if(result!=null && !ReferenceEquals(lastResult,result))
        {
            lastResult=result;
            bool unfinished = result.CombatOutcome == CoopBots.Kernel.ReferenceHot.HotCombatOutcome.Ongoing;
            if (unfinished && line == null && previewLine == null)
                previewLine = PackedRouteReplay.VerifyPrefix(request.Root, result);

            var candidate = unfinished ? null : PackedRouteReplay.Convert(request.Root, result, out _);
            lastPackedCandidateVerified=candidate!=null;
            if(candidate!=null)
            {
                var counted=work.CountWork(result);
                candidate=candidate with {FoundAt=request.Meter.ActionsWithPacked(counted.NewTransitions,counted.InheritedTransitions),
                    FoundNodes=result.TotalExpandedNodes};
                // The coordinator has already compared the winners of this
                // request. Keep its ordering instead of reranking those winners
                // with the native planner's different economy.
                if(chosenByCurrentPackedSearch) SetLine(candidate);
                else
                {
                    Consider(candidate);
                    chosenByCurrentPackedSearch=ReferenceEquals(line,candidate);
                }
            }
        }

        if(!ReferenceEquals(request,Volatile.Read(ref wanted)))return;
        if(line!=null && !ReferenceEquals(lastOfferedPackedLine,line))
        {
            lastOfferedPackedLine=line;
            OfferPackedOption(request.Root,line);
        }
        // A completed canonical winner must reach the current frame before
        // the worker starts replaying optional phase routes.
        bool initialPassDone=completed || result?.DeferredSearchRunning==true;
        if(initialPassDone && ReferenceEquals(previousPrimary,line) && work.TakeAlternative() is {} alternative &&
            PackedRouteReplay.Convert(request.Root,alternative,out _) is {} verifiedAlternative)
            OfferPackedOption(request.Root,verifiedAlternative);
        bool optimal=false,reusedProof=false;
        double? inheritedProofCoverage=null,coverage=null;
        if (line is { Ending:{Verified:true} ending,Risks.Length:0 } certified &&
            GoalResult.KindAt(request.Root)==CombatGoal.None)
        {
            // Keep proof evidence attached to the exact native battle branch.
            // It is neither the packed beam's exhaustion flag nor its cache hits.
            if (request.Follow)request.Exchange?.Prepare(request.Position);
            bool matched=request.Position?.Anchor!=null;
            var savedProof=input.Battle?.ProofPositions;
            bool terminalTurn=initialPassDone && certified.EndTurn>=request.Root.TurnNumber && work.WithinProofBudget;
            bool proofReady=!request.Follow || request.Exchange==null || request.Position==null ||
                matched || request.Exchange.MatchingFailed;
            if (planner==null && (proofReady && (terminalTurn || request.Position?.Anchor?.Evidence!=null) ||
                savedProof is { Count:>0 }))
            {
                var evidence=CreatePlanner(request,creditSharedWork:false);
                bool connected=savedProof is { Count:>0 } && !evidence.AllTerminals &&
                    evidence.BindProofPosition(savedProof.Values,request.Root);
                if (proofReady || connected)planner=evidence;
                else evidence.Dispose();
            }
            if (planner is {} verifier)
            {
                var proofTarget=verifier.InEvidenceScope(ending);
                verifier.Target=proofTarget;
                reusedProof=!packedProofAttempted && verifier.Proves(proofTarget);
                inheritedProofCoverage=packedProofAttempted?packedProofStartCoverage:verifier.Coverage(proofTarget);
                bool alreadyOptimal=verifier.Proves(proofTarget) || ending.Victory && verifier.MeetsOpeningBound(ending);
                if (terminalTurn && result!=null && !alreadyOptimal && !packedProofAttempted)
                {
                    packedProofAttempted=true;
                    packedProofStartCoverage=inheritedProofCoverage;
                    long revision=verifier.TreeRevision;
                    Action<AnytimeSearch.ProofPosition>? retain=savedProof==null?null:
                        position=>savedProof[position.State.Semantics]=position;
                    // A completed compact frontier may have fewer moves
                    // than native proof because it can merge equal cards and
                    // states. Still verify the native frontier independently.
                    long? proofWork=result.WasLosslesslyExhausted?null:work.CountWork(result).NewTransitions;
                    packedProof=verifier.CloseTerminalHorizon(request.Root,certified.EndTurn,proofWork,
                        retain,()=>work.WithinProofBudget && verifier.TreeRevision==revision &&
                            ReferenceEquals(request,Volatile.Read(ref wanted))).GetEnumerator();
                }
                if (packedProof!=null)
                {
                    long begin=Stopwatch.GetTimestamp();
                    do
                    {
                        if(!alreadyOptimal && packedProof.MoveNext())continue;
                        packedProof.Dispose();packedProof=null;break;
                    }while(Stopwatch.GetElapsedTime(begin).TotalMilliseconds<4);
                }
                optimal=alreadyOptimal || verifier.Proves(proofTarget);
                coverage=optimal?1d:verifier.Coverage(proofTarget);
                if (optimal)
                {
                    verifier.RecordSolution(certified);
                    if (!request.Follow)request.Exchange?.CertifyOpening(ending);
                }
            }
            if (terminalTurn && !proofReady && planner==null || packedProof!=null)completed=false;
        }
        completed &= !work.HasAlternatives;
        var options=packedOptions.Rows;
        if(options.Length==1 && ReferenceEquals(options[0].Value,line))options=[];
        int nodes=(int)Math.Min(int.MaxValue,Math.Max(result?.TotalExpandedNodes??0,work.Expanded));
        var metrics=new Stats(nodes,0,0,0,false,0,InheritedWork:request.Meter.Inherited);
        bool compactComplete=completed && input.Policy.ContinueFrontier && lastPackedCandidateVerified &&
            result is {WasLosslesslyExhausted:true,HadCapacityRejection:false};
        Volatile.Write(ref output,new Output(request.Generation,line,metrics,null,suffixFailed,Exhausted:compactComplete)
        {Preview=line==null?previewLine:null,OrderConfirmed=orderConfirmed,
            RequestedSuffixVerified=requestedSuffixVerified,Options=options,
            MinimumLossProven=optimal,ProofCoverage=coverage,PackedProofReused=reusedProof,InheritedProofCoverage=inheritedProofCoverage});
        if(compactComplete)
        {
            Volatile.Write(ref exhausted,request);
            stoppedTree=planner?.MemoryRoot;
            ReleaseWorkers();
        }
        else if(completed)
        {
            // Keep the verified routes when an action falls outside the compact model.
            packedFinished=request;
            packedNodes=nodes;
            retainedPackedProof=reusedProof;
            retainedPackedCoverage=inheritedProofCoverage;
            work.Stop();packed=null;
            planner??=CreatePlanner(request,creditSharedWork:false);
            if(request.SeedDir!=null || request.Seed!=null)planner.LoadSeeds(request.SeedDir,request.Attempt,request.Seed);
            checkSuffix=CheckCached(request,line,checkRequested:false).GetEnumerator();
            potionPhase=line?.Ending?.Victory==true;
            lastResult=null;
        }
    }

    private AnytimeSearch CreatePlanner(Request request,bool creditSharedWork=true)
    {
        var next=new AnytimeSearch(request.Root,roundSeed:171){Evaluation=request.Evaluation,FollowEnabled=request.Follow,TrackEvidence=true,HelperMeter=request.Meter,HelperCharge=t=>Dispatcher.Charge(request.Follow,t),HelpersAllowed=()=>!paused && !request.Memory.Waiting() && Volatile.Read(ref wanted)==request && !ReferenceEquals(request,Volatile.Read(ref exhausted))};
        next.Connect(request.Exchange,request.Position,request.Follow);next.TrackTree(request.Memory.Trees);
        if(creditSharedWork && request.Follow && next.InSharedTree)request.Meter.InheritGraphWork(next.FocusWork);return next;
    }
    private static long DisplayVisits(Request request)=>request.Meter.Actions+(request.Follow?0:request.Exchange?.ConnectedWork??0);
    internal static Line? VerifiedBestLine(AnytimeSearch search,long visits)
    {
        if(search.Best is not {Record:{Verified:true} ending,Script:{} script})return null;
        var roundReplay=search.BestRoundReplay;
        return new(roundReplay?.Steps??script.ToArray(),search.BestTrail,ending,search.BestTurnNumber,ending.PostCombatHp.ToArray(),
            ending.RemainingEnemies,ending.RemainingEnemyHp,search.BestBottlesLeft,search.BestRisks,0,
            visits,search.Nodes,search.BestFirstHp,search.BestRecipes,Kills:search.BestKills,
            Rounds:search.BestRoundHp,Formations:search.BestFormations){RoundReplay=roundReplay};
    }

    private void Consider(Line candidate)
    {
        if(candidate.VerifiedPrefix)
        {
            previewLine??=candidate;
            return;
        }
        if(candidate.Ending is not {Verified:true})return;
        if(line!=null)
        {
            if(candidate.Ending==null && (line.Ending!=null || candidate.Score<=line.Score))return;
            if(candidate.Ending!=null && line.Ending!=null)
            {
                int rank=AnytimeSearch.ComparePlans(candidate.Ending,candidate.Steps.Length,line.Ending,line.Steps.Length,candidate.Rounds,line.Rounds);
                if(rank<=0)return;
            }
        }
        SetLine(candidate);
    }

    private void SetLine(Line candidate)
    {
        line=candidate;
        planner?.RememberJoinRoute(candidate);
    }

    private void OfferPackedOption(KernelSession root,Line candidate)
    {
        if(candidate.Ending is not {Verified:true} || candidate.Risks.Length!=0 ||
            packedOptions.Rows.Any(row=>ReferenceEquals(row.Value,candidate)))
            return;
        packedOptions.Offer(PotionCost.From(root,candidate),candidate,
            (left,right)=>AnytimeSearch.ComparePlans(left.Ending!,left.Steps.Length,right.Ending!,right.Steps.Length,
                left.Rounds,right.Rounds));
    }
    private void ReferenceSlice(Request request)
    {
        TournamentOptions Options(bool potions,TournamentResult? seed)=>new(Policy:RolloutPolicyKind.Defend,EnableJointSearch:true,
            IncludePotions:potions,ContinuationActors:request.Root.Party,MaxDegreeOfParallelism:1){ReferenceResult=seed};
        reference??=new TournamentRun(request.Root,request.Root.Party,request.Actors,Options(false,null),40000);
        bool done=reference.Advance(TimeSpan.FromMilliseconds(4));
        var candidate=done?reference.Result:reference.BestCompleted;
        if(candidate?.Script!=null && !ReferenceEquals(candidate.Script,lastSeed))
        {lastSeed=candidate.Script;planner!.OfferReference(candidate);}
        if(!done)return;
        reference.Dispose();reference=null;
        if(!potionPhase)
        {potionPhase=true;reference=new TournamentRun(request.Root,request.Root.Party,request.Actors,Options(true,candidate),80000);}
    }
    private IEnumerable<bool> Warmup(Request request,AnytimeSearch search)
    {
        if(line==null && previewLine==null && GoalResult.KindAt(request.Root)==CombatGoal.None)
        {
            var root=request.Root;
            var trial=new RolloutRun(root.ForkForReplay(),root.Party,request.Actors,
                new RolloutOptions(RolloutPolicyKind.Defend){InvestmentLookahead=false,SequenceLookahead=false});
            while(!trial.Done && trial.State.RoundsAdvanced==root.RoundsAdvanced)
            {
                trial.Step();
                yield return false;
            }
            var outcome=trial.Result??trial.SettledPrefix();
            if((trial.State.RoundsAdvanced>root.RoundsAdvanced || trial.State.HasTerminal) && outcome.Actions.Count>0)
            {
                var path=outcome.Actions.Select(action=>new AnytimeSearch.Edge(null,action)).ToArray();
                foreach(var tick in ReplayKnown(root,null,null,(verified,_)=>Consider(verified),
                    path,allowUnfinished:true))yield return tick;
            }
        }
        foreach(var tick in search.DefensiveOpening())yield return tick;
    }

    private void CompleteRequestedSuffix(bool verified)
    {
        requestedSuffixVerified=verified;
        suffixFailed=!verified;
        lastSnapshot=0;
    }

    internal static IEnumerable<bool> CheckRequestedSuffix(KernelSession root,Line suffix,
        Action<Line,KernelSession> accept,Action<bool> complete,Action checkedOrder)
    {
        bool verified=false,order=false;
        foreach(var tick in ReplayKnown(root,suffix,null,(line,state)=>{
            verified=true;
            if(order)checkedOrder();
            accept(line,state);
        },checkedOrder:()=>order=true))yield return tick;
        complete(verified);
    }

    private IEnumerable<bool> CheckCached(Request request,Line? incumbent=null,bool checkRequested=true)
    {
        void Accept(Line verified,KernelSession state)
        {
            var verifier=planner!;
            Consider(verified with {Score=verifier.Estimate(state)});
            planner!.ReuseVerifiedLine(verified.Steps,verified.Recipes,state);
        }
        if(checkRequested && request.Suffix is {} suffix)
            foreach(var tick in CheckRequestedSuffix(request.Root,suffix,Accept,
                CompleteRequestedSuffix,()=>orderConfirmed=true))yield return tick;
        if(incumbent!=null)
            foreach(var tick in ReplayKnown(request.Root,incumbent,null,Accept))yield return tick;
        if(request.Follow)
        {
            foreach(var node in new[]{planner!.MemoryRoot,request.Position?.Anchor,request.Position?.FromPreviousLive}.Distinct())
                if(node?.BestTerminal is {} leaf && AnytimeSearch.ToTerminal(node,leaf) is {Length:>0} steps)
                    foreach(var tick in ReplayKnown(request.Root,null,null,Accept,steps))yield return tick;
        }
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

    internal static IEnumerable<bool> ReplayKnown(KernelSession root,Line? suffix,SeedRoute? seed,Action<Line,KernelSession> accept,IReadOnlyList<AnytimeSearch.Edge>? edges=null,Action? checkedOrder=null,bool allowUnfinished=false)
    {
        int length=suffix?.Steps.Length??edges?.Count??seed!.Steps.Length;
        return ReplayRoute(root,length,ReplaySaved,accept,suffix,checkedOrder,allowUnfinished:allowUnfinished || suffix?.VerifiedPrefix==true);

        bool ReplaySaved(KernelSession state, ref KernelSession child, int index,
            out KernelTeamSearch.Action? action, out TreeStep? recipe)
        {
            var edge=edges?[index];
            var saved=seed?.Steps[index]??edge?.Saved;
            recipe=suffix?.Recipes.ElementAtOrDefault(index)??edge?.Exact??saved?.Recipe;
            var step=suffix?.Steps[index]??edge?.Prior??(recipe==null?saved?.Bind(child):null);
            if(recipe!=null)recipe=ActionFrontier.RebindEquivalent(child,recipe,step?.CardStateOccurrence??saved?.Occurrence??0);
            var input=step;
            if(recipe==null && step?.Card!=null && !string.IsNullOrEmpty(step.CardStateKey) &&
                child.FindSimulatedCardByKey(step.Player,step.CardStateKey,step.CardStateOccurrence)==null)
                input=step with {CardStateOccurrence=0};
            if(recipe==null && input?.Card!=null && !string.IsNullOrEmpty(input.CardStateKey) &&
                child.FindSimulatedCardByKey(input.Player,input.CardStateKey,input.CardStateOccurrence)==null)
            {
                action=null;
                return false;
            }
            return ActionFrontier.ReplayRecorded(state,ref child,input,ref recipe,out action,out _);
        }
    }

    internal static IEnumerable<bool> ReplayRoute(KernelSession root, int length, ReplayStep replay,
        Action<Line,KernelSession> accept, Line? suffix=null, Action? checkedOrder=null, bool allowUnfinished=false)
    {
        bool cardsRebound=false,orderMatches=false;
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
                var controlled=root.Party.Select(p=>p.NetId).ToArray();
                var expectedPrefix=simulated.PlanningState(controlled);var observed=root.PlanningState(controlled);
                if(expectedPrefix.Reusable && observed.Reusable)
                {
                    if(!expectedPrefix.Matches(observed))
                    {
                        var existing=proof.Origin.PlanningState(controlled).CardIdentities();
                        orderMatches=expectedPrefix.Matches(observed,existing);
                        if(orderMatches)cardsRebound=true;
                        else Godot.GD.Print("[CoopSolver] Matched route input, observed state differs: "+
                            expectedPrefix.FirstMismatch(observed));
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
        var state=root.ForkForReplay();var deaths=new RouteDeaths(state);var actual=new List<KernelTeamSearch.Action>();
        var rebound=new List<TreeStep?>();var states=new List<KernelPlanningState>();var risks=new HashSet<string>();
        var seats=state.Party.Select(p=>p.NetId).ToArray();
        RouteDependencySession.ReplayRecorder? roundReplay=seats.Length>1?new(root):null;
        bool joined=false;int[]? firstHp=null;
        for(int index=0;index<length;index++)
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
            if(suffix.RequireSameEnding && (state.TurnNumber!=suffix.EndTurn ||
                !record.MatchesEndingFacts(expected) ||
                record.ResourcesConsumed!=expected.ResourcesConsumed ||
                record.ConsumablePreservationPremium!=expected.ConsumablePreservationPremium ||
                record.OutstandingStolenResource!=expected.OutstandingStolenResource ||
                GoalResult.For(record)!=GoalResult.For(expected)))yield break;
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
