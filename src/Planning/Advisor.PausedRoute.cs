using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using CoopBots.Kernel;

namespace CoopSolver;

internal sealed partial class Advisor
{
    private PausedRoute? pausedRoute,retainedLiveRoute;
    private SeedRoute? earlyOpeningSeed;

    private void CheckRetainedLiveRoute()
    {
        if(owner is not {searchEnabled:true} controller || root==null || capturedWitness==null ||
            pendingSuffix!=null || pendingCheckVisible || savedResult!=null)return;
        var seed=earlyOpeningSeed??controller.localRoutes?.ForPosition(capturedWitness)?.Seed;
        if(livePosition==null && seed?.Terminal!=true)return;
        retainedLiveRoute=new PausedRoute(root,null,controller.exchange,livePosition,controller.SeedDirectory,
            capturedWitness,localSeed:seed);
    }

    private void ReadRetainedLiveRoute()
    {
        if(retainedLiveRoute is not {} lookup)return;
        if(!ReferenceEquals(root,lookup.Root) || owner?.searchEnabled!=true)
        {
            CancelRetainedLiveRoute();
            return;
        }
        if(lookup.Done)
        {
            retainedLiveRoute=null;
            if(earlyOpeningSeed!=null)
                TraceRoute(board,"opening_choice_suffix_checked",new {accepted=lookup.Result?.Ending?.Verified==true,
                    steps=lookup.Result?.Steps.Length});
        }
        if(lookup.Result is {} result && !ReferenceEquals(result,lookup.Published))
        {
            lookup.Published=result;
            RenderLine(result);
        }
    }

    private void CancelRetainedLiveRoute()
    {
        if(retainedLiveRoute!=null)retainedLiveRoute.Cancelled=true;
        retainedLiveRoute=null;
    }

    private bool pausedRouteRead;
    private SeedRoute? checkedOpeningSeed;

    // A paused root may already have a verified suffix, independently of the
    // worker graph. Count the graph once per position, even in that case.
    private sealed class PausedWork
    {
        internal readonly System.Threading.CancellationTokenSource Stop=new();
        internal readonly PackedGameplaySearch.Input? Input;
        internal volatile int Count=-1;

        internal PausedWork(SimulationMeter position,PackedGameplaySearch.Input? input)
        {
            Input=input;
            if(input==null){Count=0;return;}
            var token=Stop.Token;
            System.Threading.Tasks.Task.Run(()=>{
                try
                {
                    int inherited=SearchWorkerClient.CountRetained(input,token);
                    token.ThrowIfCancellationRequested();
                    // The meter belongs to this position, including after resume.
                    position.ObserveInherited(inherited);
                    Count=inherited;
                }
                catch(OperationCanceledException) when(token.IsCancellationRequested){}
                catch(Exception error) when(error is not OutOfMemoryException)
                {
                    Count=0;
                    RouteTrace.Write("paused_count_error",new {error=error.Message});
                }
            },token);
        }
    }
    private PausedWork? pausedWork;

    private void CancelPausedRoute()
    {
        pausedWork?.Stop.Cancel();
        pausedWork=null;
        if(pausedRoute!=null)pausedRoute.Cancelled=true;
        pausedRoute=null;pausedRouteRead=false;
        checkedOpeningSeed=null;
    }

    private void UpdatePausedRoute()
    {
        if(root==null || capturedWitness==null)return;
        var suffix=pendingSuffix??(pendingCheckVisible?shownLine:null);
        if(!ReferenceEquals(boundRoot,root) && pausedWork==null)
            pausedWork=new(meter,PackedGameplaySearch.Capture(board,root,suffix,memory:owner?.Memory,
                battle:owner?.packedBattle,retainedOnly:true));
        if(savedResult?.Ending?.Verified==true)return;
        if(pausedRouteRead)
        {
            // The opening worker can find a continuation after the live
            // position's first lookup, even without a new player action.
            if(owner is not {searchEnabled:true,exchange:{} battle} || SearchCapacity.OpeningPercent!=100 ||
                livePosition is not {} position || battle.OpeningRoute is not {Terminal:true} seed ||
                ReferenceEquals(checkedOpeningSeed,seed))return;
            checkedOpeningSeed=seed;
            int used=battle.MatchedPrefix(position,seed);
            if(used<0 || used>=seed.Steps.Length)return;
            // Only the seed changed. Keep the same root count and packed input.
            pausedRoute=null;
            pausedRouteRead=false;
        }
        if(pausedRoute==null)
        {
            checkedOpeningSeed=owner?.exchange?.OpeningRoute;
            var packed=pausedWork?.Input;
            pausedRoute=new PausedRoute(root,suffix,owner?.exchange,livePosition,owner?.SeedDirectory,capturedWitness,
                earlyOpeningSeed??owner?.localRoutes?.ForPosition(capturedWitness)?.Seed,packed);
        }
        var verified=pausedRoute.Result;
        ReadRequestedSuffixFailure(pausedRoute.RequestedSuffixFailed);
        if(verified!=null && !ReferenceEquals(verified,pausedRoute.Published))
        {
            pausedRoute.Published=verified;
            RenderLine(verified);pendingSuffix=verified;
            pendingCheckVisible=false;lastTrim=liveMessage="";
            owner!.nextHud=0;
        }
        if(!pausedRoute.Done)return;
        // Acquire the final publication even if the worker finished between reads.
        if(!ReferenceEquals(verified,pausedRoute.Result))return;
        pausedRouteRead=true;
        ReadRequestedSuffixFailure(pausedRoute.RequestedSuffixFailed);
        pendingCheckVisible=false;
        if(verified==null)
        {
            if(!pausedRoute.RequestedSuffixFailed)RejectLiveRoute(deviated:!pendingInputMatched);
            liveMessage="当前盘面没有已核实的路线";
        }
        TraceRoute(board,"retained_route_check",new {hasRoute=verified!=null,
            requestedSuffixFailed=pausedRoute.RequestedSuffixFailed,openingPercent=SearchCapacity.OpeningPercent});
        owner!.nextHud=0;
    }

    // Run only retained scripts against a frozen board. No planner, new moves,
    // visits or estimates. The published result is consumed on the game thread.
    internal sealed class PausedRoute
    {
        internal readonly KernelSession Root;
        internal readonly PackedGameplaySearch.Input? Packed;
        internal volatile bool Cancelled,Done,OrderConfirmed,RequestedSuffixVerified,RequestedSuffixFailed;
        internal volatile InteractiveSearch.Line? Result;
        internal InteractiveSearch.Line? Published;
        private readonly IEnumerator<bool> job;
        internal PausedRoute(KernelSession board,InteractiveSearch.Line? line,BattleExchange? battle,
            BattleExchange.Position? position,string? directory,string witness,SeedRoute? localSeed=null,PackedGameplaySearch.Input? packed=null)
        {
            Root=board;Packed=packed;
            job=Check(board,line,battle,position,directory,witness,localSeed).GetEnumerator();
            InteractiveSearch.Dispatcher.Post(Slice,true);
        }
        private void Slice()
        {
            try
            {
                var clock=Stopwatch.StartNew();
                while(!Cancelled)
                {
                    if(!job.MoveNext())break;
                    if(clock.ElapsedMilliseconds<3)continue;
                    InteractiveSearch.Dispatcher.Post(Slice,true);return;
                }
            }
            catch(Exception e)
            {
                Godot.GD.PrintErr("[CoopSolver] Cached route: "+e.GetBaseException().Message);
                RouteTrace.Write("retained_route_error",new {
                    root=RouteTrace.RootId(Root),replayRound=Root.TurnNumber,error=e.ToString()
                });
            }
            job.Dispose();Done=true;
        }
        private IEnumerable<bool> Check(KernelSession board,InteractiveSearch.Line? line,BattleExchange? battle,
            BattleExchange.Position? position,string? directory,string witness,SeedRoute? localSeed)
        {
            void Keep(InteractiveSearch.Line value,KernelSession state)
            {
                if(value.VerifiedPrefix)
                {
                    Result??=value;
                    return;
                }
                if(value.Ending is not {Verified:true})return;
                if(Result?.Ending==null || RouteComparison.CompareLines(value,Result)>0)Result=value;
            }
            if(line!=null)
            {
                // Preserve the selected route, including a manual potion choice.
                foreach(var tick in InteractiveSearch.CheckRequestedSuffix(board,line,Keep,verified=>{
                    RequestedSuffixVerified=verified;
                    RequestedSuffixFailed=!verified;
                },()=>OrderConfirmed=true))yield return tick;
            }
            if(RequestedSuffixVerified && Result?.Ending is {Verified:true})yield break;
            if(Packed!=null && SearchWorkerClient.BranchWin(Packed,board) is {} cached)
            {
                Keep(cached,board);
                yield return true;
            }
            if(position!=null && battle!=null)
            {
                int seen=0;
                foreach(var saved in battle.NewContinuations(position,ref seen))
                {
                    if(!saved.Route.Terminal)continue;
                    var suffix=saved.Route with {Steps=saved.Route.Steps[saved.Used..]};
                    foreach(var tick in InteractiveSearch.ReplayKnown(board,null,suffix,Keep))yield return tick;
                }
            }
            if(localSeed is {Terminal:true})
                foreach(var tick in InteractiveSearch.ReplayKnown(board,null,localSeed,Keep))yield return tick;
            if(directory==null)yield break;
            string file=Path.Combine(directory,witness+".continuation");
            if(!File.Exists(file))yield break;
            var disk=JsonSerializer.Deserialize<OpeningResult>(File.ReadAllBytes(file));
            if(disk?.Seed is {Terminal:true} seed)
                foreach(var tick in InteractiveSearch.ReplayKnown(board,null,seed,Keep))yield return tick;
        }
    }
}
