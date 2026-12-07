using System;
using System.Linq;
using CoopBots.Kernel;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Actions;

namespace CoopSolver;

internal sealed partial class Advisor
{
    private sealed class NextTurnSearch(PendingHand boundary,PackedGameplaySearch.Input input)
    {
        internal readonly PendingHand Boundary=boundary;
        internal readonly PackedGameplaySearch.Input Input=input;
        internal readonly SimulationMeter Meter=new();
        internal volatile KernelSession? Forecast;
        internal volatile bool Cancelled;
        internal InteractiveSearch? Worker;
        internal InteractiveSearch.Line? Observed;
        internal volatile InteractiveSearch.Line? Verified;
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
            boundary.Root is not {} source || boundary.Compact is not {} input ||
            boundary.Move is not {Kind:MoveKind.End} move ||
            PackedGameplaySearch.RequireAction(input,source,move) is not {} constrained)return;
        var search=new NextTurnSearch(boundary,constrained);
        nextTurnSearch=search;
        InteractiveSearch.Dispatcher.Post(()=>{
            if(search.Cancelled)return;
            try{search.Forecast=ForecastNextTurn(source,move.Seat,search.Meter);}
            catch(Exception error) when(error is not OutOfMemoryException)
            {Godot.GD.PrintErr("[CoopSolver] Turn replay: "+error.GetBaseException().Message);}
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
        if(next.Worker==null)
        {
            var worker=new InteractiveSearch();
            worker.Bind(generation+1,next.Boundary.Root!,true,next.Meter,null,controller.Memory,next.Input);
            next.Worker=worker;
        }
        next.Worker.Pump(true);
        if(next.Forecast is not {} forecast)return true;
        var update=next.Worker.Latest;
        if((update?.Result??update?.Preview) is {HasVerifiedRoute:true,Steps.Length:>1} candidate &&
            !ReferenceEquals(candidate,next.Observed))
        {
            next.Observed=candidate;
            InteractiveSearch.Dispatcher.Post(()=>{
                if(next.Cancelled || candidate.Steps[0].TurnStartChoices is not {StartsPlayerPhase:true,Choices.Count:0} ||
                    candidate.Trail.Length==0 ||
                    !candidate.Trail[0].Matches(forecast.PlanningState(forecast.Party.Select(player=>player.NetId))))return;
                var rest=candidate with {Steps=candidate.Steps[1..],Recipes=candidate.Recipes.Skip(1).ToArray(),
                    Kills=null,Rounds=null,Formations=null,FirstHp=null,RoundReplay=null,Trail=candidate.Trail[1..]};
                foreach(var _ in InteractiveSearch.CheckRequestedSuffix(forecast,rest,
                    (verified,_)=>next.Verified=verified,_=>{},()=>{}))
                    if(next.Cancelled)break;
            },true);
        }
        if(next.Verified is {} verified && !ReferenceEquals(verified,next.PreparedLine))
        {
            next.PreparedLine=verified;
            next.Plan=MakeHud(verified,FormatSteps(room,verified.Steps,forecast.TurnNumber,forecast,targetNames),"",forecast);
            if(forecast.Party.Count>1)
                controller.dependencyGraphs.Request(NextRoundGraphWorker,next.Plan,forecast.TurnNumber,out _,interactive:false);
            controller.nextHud=0;
        }
        return true;
    }

    private void AdoptNextTurnSearch(KernelSession actual)
    {
        if(nextTurnSearch is not {} next || owner is not {} controller)return;
        if(!followWanted || next.Boundary.ObservedMenus.Count!=0 ||
            next.Forecast is not {} forecast || forecast.TurnNumber!=actual.TurnNumber ||
            next.Worker?.Latest?.Error!=null ||
            !forecast.PlanningState(actual.Party.Select(player=>player.NetId)).Matches(
                actual.PlanningState(actual.Party.Select(player=>player.NetId))))
        {
            ClearNextTurnSearch();
            return;
        }

        // The packed worker just searched the only legal first action in this
        // request. Retained transitions attach to the observed child root.
        string? captureError=null;
        var packed=PackedGameplaySearch.Capture(board,actual,pendingSuffix,memory:controller.Memory,
            battle:next.Input.Battle??controller.packedBattle,onUnavailable:error=>captureError=error);
        if(next.Plan!=null){preparedNextPlan=next.Plan;preparedNextRound=forecast.TurnNumber;}
        var verified=next.Verified;
        meter.PreserveVerifiedReadyWork(next.Meter.Actions);
        if(pendingSuffix==null && verified is {Ending.Verified:true})RenderLine(verified);
        pendingSuffix??=verified;
        ClearNextTurnSearch();
        BindInteractive(actual,packed,captureError);
        if(verified is {VerifiedPrefix:true})
            presentedSearch=new(generation,null,new(0),null){Preview=verified};
        controller.nextHud=0;
    }
}
