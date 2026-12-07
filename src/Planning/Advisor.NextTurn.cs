using System;
using System.Linq;
using CoopBots.Kernel;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Actions;

namespace CoopSolver;

internal sealed partial class Advisor
{
    private sealed class NextTurnSearch(PendingHand boundary,InteractiveSearch.Line? suffix)
    {
        internal readonly PendingHand Boundary=boundary;
        internal readonly InteractiveSearch.Line? Suffix=suffix;
        internal readonly SimulationMeter Meter=new();
        internal volatile KernelSession? Forecast;
        internal volatile bool Cancelled;
        internal InteractiveSearch? Worker;
        internal int Generation;
        internal InteractiveSearch.Line? PreparedLine;
        internal HudPlan? Plan;
    }

    private NextTurnSearch? nextTurnSearch;

    internal static KernelSession? ForecastNextTurn(KernelSession source,int seat,SimulationMeter meter)
    {
        using var counting=meter.Enter();
        var next=source.ForkForReplay();
        var end=new KernelTeamSearch.Action(source.Party[seat],null,null,EndTurn:true);
        if(!next.ForecastCausal(end,int.MaxValue,out _,out var resolved) ||
            resolved.TurnStartChoices is not {StartsPlayerPhase:true,Choices.Count:0} ||
            next.TurnNumber<=source.TurnNumber || next.HasTerminal || !next.CanFork ||
            next.LastActionHadEnvironmentalRisk && !string.IsNullOrEmpty(next.LastActionRiskDetail) ||
            next.ProjectionDifferences.Count!=0)return null;
        var state=next.PlanningState(next.Party.Select(player=>player.NetId));
        return state.Reusable?next:null;
    }

    private void StartNextTurnSearch(PendingHand boundary,PresentedRoute? route)
    {
        ClearNextTurnSearch();
        if(owner is not {} controller || controller.FollowingHost || !controller.searchEnabled ||
            SearchCapacity.OpeningPercent==100 || controller.Memory.Waiting(active:true) ||
            boundary.Root is not {} source || boundary.Move is not {Kind:MoveKind.End} move)return;
        InteractiveSearch.Line? suffix=null;
        if(CompletesRound(route) && route is {Line:{} line,Proof:{} proof})
        {
            int used=proof.View.Actions.Length;
            if(used<line.Steps.Length)
                suffix=line with {Steps=line.Steps[used..],Recipes=line.Recipes.Skip(used).ToArray(),
                    Trail=Array.Empty<KernelPlanningState>(),Kills=null,Rounds=null,FirstHp=null,Formations=null,
                    BridgeAfter=0,JoinProof=null,RequireJoin=false,OrderProof=null,RequireSameEnding=false};
        }
        var search=new NextTurnSearch(boundary,suffix);
        nextTurnSearch=search;
        InteractiveSearch.Dispatcher.Post(()=>{
            if(search.Cancelled)return;
            try{search.Forecast=ForecastNextTurn(source,move.Seat,search.Meter);}
            catch(Exception error) when(error is not OutOfMemoryException)
            {Godot.GD.PrintErr("[CoopSolver] Turn forecast: "+error.GetBaseException().Message);}
        },true);
    }

    private void ClearNextTurnSearch()
    {
        if(nextTurnSearch is not {} search)return;
        nextTurnSearch=null;
        search.Cancelled=true;
        search.Worker?.Release();
        if(search.Plan!=null)(owner??this).dependencyGraphs.Cancel(NextRoundGraphWorker);
    }

    private bool PumpNextTurnSearch(CombatState room)
    {
        if(nextTurnSearch is not {} next || owner is not {} controller)return false;
        if(!ReferenceEquals(controller.turnStartRoom,room) || next.Boundary.ObservedMenus.Count!=0 ||
            next.Boundary.Action.State==GameActionState.Canceled || next.Worker?.Latest?.Error!=null)
        {
            ClearNextTurnSearch();
            return false;
        }
        if(!followWanted || controller.Memory.Waiting(active:true))
        {
            next.Worker?.Pump(false);
            return false;
        }
        if(next.Forecast is not {} forecast)return false;
        if(next.Worker==null)
        {
            next.Generation=generation+1;
            var worker=new InteractiveSearch{Evaluation=controller.evaluation};
            worker.Bind(next.Generation,forecast,forecast.Party.Where(player=>
                forecast.Hp(player.Creature)>0 && !forecast.IsReady(player)).ToArray(),true,next.Meter,
                next.Suffix,null,controller.attempt,null,null,null,controller.Memory);
            next.Worker=worker;
        }
        next.Worker.Pump(true);
        if(next.Worker.Latest is {Error:null} update &&
            (update.Result??update.Preview) is {HasVerifiedRoute:true,Steps.Length:>0} candidate &&
            !ReferenceEquals(candidate,next.PreparedLine))
        {
            next.PreparedLine=candidate;
            next.Plan=MakeHud(candidate,FormatSteps(room,candidate.Steps,forecast.TurnNumber,forecast,targetNames),"",forecast);
            if(forecast.Party.Count>1)
                controller.dependencyGraphs.Request(NextRoundGraphWorker,next.Plan,forecast.TurnNumber,out _,interactive:false);
            controller.nextHud=0;
        }
        return true;
    }

    private void AdoptNextTurnSearch(KernelSession actual)
    {
        if(nextTurnSearch is not {} next || owner is not {} controller)return;
        if(!followWanted || next.Boundary.ObservedMenus.Count!=0 || next.Worker is not {} worker ||
            worker.Latest?.Error!=null || next.Forecast is not {} forecast || forecast.TurnNumber!=actual.TurnNumber)
        {
            ClearNextTurnSearch();
            return;
        }
        var seats=actual.Party.Select(player=>player.NetId).ToArray();
        if(!forecast.PlanningState(seats).Matches(actual.PlanningState(seats)))
        {
            ClearNextTurnSearch();
            return;
        }

        var packed=PackedGameplaySearch.Capture(board,actual,pendingSuffix,memory:controller.Memory,
            battle:controller.packedBattle);
        if(packed==null && pendingSuffix is {} pending &&
            (next.Suffix==null || !pending.Steps.SequenceEqual(next.Suffix.Steps)))
        {
            ClearNextTurnSearch();
            return;
        }

        // Exact equality includes physical card identities. Keep the work
        // from the transition even when the actual board can use compact search.
        nextTurnSearch=null;
        if(next.Plan!=null){preparedNextPlan=next.Plan;preparedNextRound=forecast.TurnNumber;}
        meter=next.Meter;
        if(packed!=null)
        {
            var update=worker.Latest;
            if(pendingSuffix==null && update?.Result is {Ending.Verified:true} result)
                RenderLine(result);
            pendingSuffix??=update?.Result??update?.Preview;
            worker.Release();
            BindInteractive(actual,packed,forecast);
            if(update?.Preview is {VerifiedPrefix:true} preview)
                presentedSearch=new(generation,null,update.Metrics,null){Preview=preview};
            controller.nextHud=0;
            return;
        }
        engine?.Release();
        engine=worker;root=boundRoot=forecast;generation=next.Generation;
        if(livePosition!=null)controller.exchange?.Track(livePosition,meter);
        presentedSearch=null;lastPublication=null;pendingSuffix=null;
        controller.nextHud=0;
    }
}
