using System;
using System.Collections.Generic;
using System.Linq;
using CoopBots.Kernel;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Actions;
using MegaCrit.Sts2.Core.Models;

namespace CoopSolver;

internal sealed partial class Advisor
{
    private sealed class NextTurnSearch(PendingHand boundary,PackedGameplaySearch.Input input)
    {
        internal readonly PendingHand Boundary=boundary;
        internal readonly PackedGameplaySearch.Input Input=input;
        internal readonly SimulationMeter Meter=new();
        internal volatile TurnForecast? Forecast;
        internal volatile bool Cancelled;
        internal InteractiveSearch? Worker;
        internal InteractiveSearch.Line? Observed;
        internal volatile InteractiveSearch.Line? Verified;
        internal InteractiveSearch.Line? PreparedLine;
        internal HudPlan? Plan;
    }

    private sealed record TurnForecast(KernelSession Root,KernelPlanningState Position,IReadOnlySet<CardModel> PriorCards);
    private NextTurnSearch? nextTurnSearch;

    private static TurnForecast? ForecastNextTurn(KernelSession source,int seat,SimulationMeter meter)
    {
        using var counting=meter.Enter();
        var next=source.ForkForReplay();
        var end=new KernelTeamSearch.Action(source.Party[seat],null,null,EndTurn:true);
        if(!next.ForecastCausal(end,int.MaxValue,out _,out var resolved) ||
            resolved.TurnStartChoices is not {StartsPlayerPhase:true,Choices.Count:0} ||
            next.TurnNumber<=source.TurnNumber || next.HasTerminal || !next.CanFork ||
            next.LastActionHadEnvironmentalRisk && !string.IsNullOrEmpty(next.LastActionRiskDetail) ||
            next.ProjectionDifferences.Count!=0)return null;
        var seats=source.Party.Select(player=>player.NetId).ToArray();
        var position=next.PlanningState(seats);
        return position.Reusable?new(next,position,source.PlanningState(seats).CardIdentities()):null;
    }

    private void StartNextTurnSearch(PendingHand boundary,InteractiveSearch.Line? knownRoute)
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
            try
            {
                if(ForecastNextTurn(source,move.Seat,search.Meter) is not {} forecast)return;
                search.Forecast=forecast;
                if(knownRoute!=null)VerifyNextTurnTail(search,forecast,knownRoute);
            }
            catch(Exception error) when(error is not OutOfMemoryException)
            {Godot.GD.PrintErr("[CoopSolver] Turn replay: "+error.GetBaseException().Message);}
        },true);
    }

    private static void VerifyNextTurnTail(NextTurnSearch search,TurnForecast forecast,InteractiveSearch.Line candidate)
    {
        if(search.Cancelled || !candidate.HasVerifiedRoute)return;
        int boundary=Array.FindIndex(candidate.Steps,step=>step.TurnStartChoices is {StartsPlayerPhase:true});
        if(boundary<0 || boundary+1>=candidate.Steps.Length)return;
        int from=boundary+1;
        var expected=candidate.Trail.ElementAtOrDefault(boundary);
        if(expected==null && candidate.RoundReplay?.Rounds.TryGetValue(from,out var round)==true)
            expected=round.Start.PlanningState(forecast.Root.Party.Select(player=>player.NetId));
        if(expected==null || !expected.Matches(forecast.Position,forecast.PriorCards))return;

        var rest=candidate with {Steps=candidate.Steps[from..],Recipes=candidate.Recipes.Skip(from).ToArray(),
            Kills=null,Rounds=null,Formations=null,FirstHp=null,RoundReplay=null,Trail=Array.Empty<KernelPlanningState>(),
            BridgeAfter=0,JoinProof=null,RequireJoin=false,OrderProof=null,RequireSameEnding=false,PackedResult=null};
        foreach(var _ in InteractiveSearch.CheckRequestedSuffix(forecast.Root,rest,(verified,_)=>{
            if(!search.Cancelled && verified.Risks.Length==0 &&
                !(search.Verified?.Ending is {Verified:true} && verified.VerifiedPrefix))
                search.Verified=verified;
        },_=>{},()=>{}))
            if(search.Cancelled)break;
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
            next.Boundary.Action.State==GameActionState.Canceled)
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
            InteractiveSearch.Dispatcher.Post(()=>VerifyNextTurnTail(next,forecast,candidate),true);
        }
        if(next.Verified is {} verified && !ReferenceEquals(verified,next.PreparedLine))
        {
            next.PreparedLine=verified;
            var origin=forecast.Root;
            next.Plan=MakeHud(verified,FormatSteps(room,verified.Steps,origin.TurnNumber,origin,targetNames),"",origin);
            if(origin.Party.Count>1)
                controller.dependencyGraphs.Request(NextRoundGraphWorker,next.Plan,origin.TurnNumber,out _,interactive:false);
            controller.nextHud=0;
        }
        return true;
    }

    private void AdoptNextTurnSearch(KernelSession actual)
    {
        if(nextTurnSearch is not {} next || owner is not {} controller)return;
        if(!followWanted || next.Boundary.ObservedMenus.Count!=0 ||
            next.Forecast is not {} forecast || forecast.Root.TurnNumber!=actual.TurnNumber ||
            !forecast.Position.Matches(actual.PlanningState(actual.Party.Select(player=>player.NetId)),forecast.PriorCards))
        {
            ClearNextTurnSearch();
            return;
        }

        // The packed worker just searched the only legal first action in this
        // request. Retained transitions attach to the observed child root.
        string? captureError=null;
        var packed=PackedGameplaySearch.Capture(board,actual,pendingSuffix,memory:controller.Memory,
            battle:next.Input.Battle??controller.packedBattle,onUnavailable:error=>captureError=error);
        if(next.Plan!=null)
        {
            preparedNextPlan=next.Plan;
            preparedNextRound=actual.TurnNumber;
            preparedNextPriorCards=forecast.PriorCards;
        }
        var verified=next.Verified;
        meter.PreserveVerifiedReadyWork(next.Meter.Actions);
        if(verified is {HasVerifiedRoute:true})
        {
            if(verified.Ending?.Verified==true)
            {
                if(pendingSuffix is not {Ending.Verified:true})pendingSuffix=verified;
                RenderLine(verified);
            }
            else
            {
                pendingSuffix??=verified;
                pendingCheckVisible=false;
                routeDiverged=false;
            }
        }
        ClearNextTurnSearch();
        BindInteractive(actual,packed,captureError);
        if(verified is {VerifiedPrefix:true})
            presentedSearch=new(generation,null,new(0),null){Preview=verified};
        controller.nextHud=0;
    }
}
