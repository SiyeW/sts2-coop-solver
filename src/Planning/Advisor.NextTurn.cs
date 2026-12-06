using System;
using System.Linq;
using CoopBots.Kernel;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Actions;

namespace CoopSolver;

internal sealed partial class Advisor
{
    private sealed class NextTurnSearch(PendingHand boundary)
    {
        internal readonly PendingHand Boundary=boundary;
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

    private void StartNextTurnSearch(PendingHand boundary)
    {
        ClearNextTurnSearch();
        if(owner is not {} controller || controller.FollowingHost || !controller.searchEnabled ||
            SearchCapacity.OpeningPercent==100 || controller.Memory.Waiting(active:true) ||
            boundary.Root is not {} source || boundary.Move is not {Kind:MoveKind.End} move)return;
        var search=new NextTurnSearch(boundary);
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
                null,null,controller.attempt,null,null,null,controller.Memory);
            next.Worker=worker;
        }
        next.Worker.Pump(true);
        if(forecast.Party.Count>1 &&
            next.Worker.Latest is {Error:null} update &&
            (update.Result??update.Preview) is {Steps.Length:>0} candidate &&
            !ReferenceEquals(candidate,next.PreparedLine))
        {
            next.PreparedLine=candidate;
            next.Plan=MakeHud(candidate,FormatSteps(room,candidate.Steps,forecast.TurnNumber,forecast,targetNames),"",forecast);
            controller.dependencyGraphs.Request(NextRoundGraphWorker,next.Plan,forecast.TurnNumber,out _,interactive:false);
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

        // Exact equality also checks the identity of the physical cards. Keep the
        // worker's frozen root so its tree, accumulated work and replay are usable.
        nextTurnSearch=null;
        engine?.Release();
        engine=worker;root=boundRoot=forecast;generation=next.Generation;meter=next.Meter;
        if(livePosition!=null)controller.exchange?.Track(livePosition,meter);
        if(next.Plan!=null){preparedNextPlan=next.Plan;preparedNextRound=forecast.TurnNumber;}
        presentedSearch=null;lastPublication=null;pendingSuffix=null;
        if(worker.Latest?.Result==null && pendingCheckVisible)
            RejectLiveRoute(deviated:!pendingInputMatched);
        controller.nextHud=0;
    }
}
