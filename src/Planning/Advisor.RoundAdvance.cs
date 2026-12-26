using System;
using System.Collections.Generic;
using System.Linq;
using CoopBots.Kernel;
using CoopBots.Kernel.Vendor;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Actions;
using MegaCrit.Sts2.Core.Models;
using Hot=CoopBots.Kernel.ReferenceHot;

namespace CoopSolver;

internal sealed partial class Advisor
{
    private sealed class RoundAdvance(PendingHand boundary)
    {
        internal readonly PendingHand Boundary=boundary;
        internal volatile RoundPosition? Position;
        internal volatile bool NeedsChoice;
        internal volatile bool Cancelled;
        internal PackedGameplaySearch.Input? Input;
        internal InteractiveSearch.Line? Displayed;
        internal HudPlan? Plan;
    }

    private sealed record RoundPosition(KernelSession Root,KernelPlanningState State,
        IReadOnlySet<CardModel> PriorCards,Hot.HotRootBundle Packed,Hot.BattleActivity Activity,
        InteractiveSearch.Line? Suffix,bool ExactSuffix);
    // A verified forecast can be displayed while the worker attaches to the
    // confirmed board. Never make an input-only tail a playable result.
    private (KernelSession Root,HudPlan Plan)? confirmedRound;
    private RoundAdvance? roundAdvance;

    private void PrepareRoundAdvance(PendingHand boundary,InteractiveSearch.Line? route,InteractiveSearch.Line? playedTail)
    {
        ClearRoundAdvance();
        if(owner is not {searchEnabled:true,FollowingHost:false} ||
            SearchCapacity.OpeningPercent==100 || boundary.Root is not {} source ||
            boundary.Compact is not {} input || boundary.Move is not {Kind:MoveKind.End} move)
            return;

        var advance=new RoundAdvance(boundary);
        roundAdvance=advance;
        InteractiveSearch.Dispatcher.Post(()=>{
            if(advance.Cancelled)return;
            try
            {
                var packed=PackedGameplaySearch.AdvanceRound(input,move.Seat,out bool needsChoice);
                if(needsChoice)
                {
                    advance.NeedsChoice=true;
                    return;
                }
                if(packed==null || advance.Cancelled)return;
                var next=source.ForkForReplay();
                var end=new KernelTeamSearch.Action(source.Party[move.Seat],null,null,EndTurn:true);
                if(!next.ForecastCausal(end,int.MaxValue,out _,out var resolved))return;
                if(resolved.TurnStartChoices is {Choices.Count:>0})
                {
                    advance.NeedsChoice=true;
                    return;
                }
                if(resolved.TurnStartChoices is not {StartsPlayerPhase:true} ||
                    next.TurnNumber<=source.TurnNumber || next.HasTerminal || !next.CanFork ||
                    RouteDependencies.HasReplayRisk(next) || next.ProjectionDifferences.Count!=0 ||
                    packed.RootState.PlayerTurnNumber!=next.TurnNumber || source.ObservedBattleActivity==null ||
                    PackedGameplaySearch.AdvancedPositionDifference(packed,next)!=null)
                    return;

                var seats=source.Party.Select(player=>player.NetId).ToArray();
                var position=next.PlanningState(seats);
                if(!position.Reusable || advance.Cancelled)return;
                var priorCards=source.PlanningState(seats).CardIdentities();
                var checkedTail=RoundSuffix(route,position,priorCards,seats);
                // An input-only match is a fallback, never a substitute for an
                // exact, verified continuation of the displayed plan.
                var suffix=checkedTail is {Ending.Verified:true}?checkedTail:playedTail??checkedTail;
                advance.Position=new(next,position,priorCards,packed,AdvanceActivity(source,next),suffix,
                    checkedTail is {Ending.Verified:true} && ReferenceEquals(checkedTail,suffix));
            }
            catch(Exception error) when(error is not OutOfMemoryException)
            {Godot.GD.PrintErr("[CoopSolver] Turn transition: "+error.GetBaseException().Message);}
        },true);
    }

    private static InteractiveSearch.Line? RoundSuffix(InteractiveSearch.Line? route,KernelPlanningState position,
        IReadOnlySet<CardModel> priorCards,ulong[] seats)
    {
        if(route is not {HasVerifiedRoute:true})return null;
        int end=Array.FindIndex(route.Steps,step=>step.TurnStartChoices is {StartsPlayerPhase:true});
        if(end<0 || end+1>=route.Steps.Length)return null;
        int start=end+1;
        var expected=route.Trail.ElementAtOrDefault(end);
        if(expected==null && route.RoundReplay?.Rounds.TryGetValue(start,out var round)==true)
            expected=round.Start.PlanningState(seats);
        if(expected==null || !expected.Matches(position,priorCards))return null;
        var suffix=TrimRoundSuffix(route,start,requireSameEnding:false);
        // Step indices in the reports are relative to the previous route.
        Dictionary<int,T>? Remaining<T>(Dictionary<int,T>? map)=>map?.Where(pair=>pair.Key>=start)
            .ToDictionary(pair=>pair.Key-start,pair=>pair.Value);
        var reports=route.Rounds?.Skip(1).Select(r=>r with {
            CardDamage=Remaining(r.CardDamage),EnergyAfter=Remaining(r.EnergyAfter),
            StepDamage=Remaining(r.StepDamage),DamageNotes=Remaining(r.DamageNotes),
            UnassignedDamage=Remaining(r.UnassignedDamage),EndLoss=Remaining(r.EndLoss),
            Revives=Remaining(r.Revives)}).ToArray();
        return suffix with {
            Rounds=reports,FirstHp=reports?.FirstOrDefault()?.EndHp,
            Kills=route.Kills?.Where(k=>k.Step>=start).Select(k=>k with {Step=k.Step-start}).ToArray(),
            Formations=route.Formations?.Where((formation,i)=>i+1==route.Formations.Length ||
                route.Formations[i+1].Start>start).Select(f=>f with {Start=Math.Max(0,f.Start-start)}).ToArray(),
            Trail=route.Trail.Skip(start).ToArray()
        };
    }

    private InteractiveSearch.Line? SuffixAfterObservedRound(Played closing,InteractiveSearch.Line? displayed)
    {
        // The following worker may still be checking a route after a group
        // of inputs. That route can have an empty Trail, but the remaining
        // actions for this round are still available to compare by seat.
        // A full trail can still fail identity matching across captures.
        // The lane match only proposes actions. The worker must replay them.
        var line=displayed is {Ending.Verified:true}?displayed:shownLine;
        if(root is not {} origin || line is not {Ending.Verified:true})return null;
        int end=Array.FindIndex(line.Steps,StartsTurn);
        if(end<0 || end+1>=line.Steps.Length || completedInputs.Count+1!=end+1)return null;
        var inputs=completedInputs.Append(closing).ToArray();
        if(ConsumeLanePrefixes(line,origin,Array.Empty<int>(),inputs)?.Length!=end+1)return null;
        // The terminal premium measures HP restored since the original root.
        // A fresh replay starts after this round's healing has already settled.
        var recovered=line.Rounds?.FirstOrDefault(r=>r.Round==origin.TurnNumber)?.Recovered?.Sum()??0;
        return TrimRoundSuffix(line,end+1,requireSameEnding:true) with
            {TrimmedRecovery=line.TrimmedRecovery+recovered};
    }

    private static InteractiveSearch.Line TrimRoundSuffix(InteractiveSearch.Line route,int start,bool requireSameEnding)
        => route with {MenuAlternative=null,Steps=route.Steps[start..],Recipes=route.Recipes.Skip(start).ToArray(),
            TrimmedPotionUses=route.TrimmedPotionUses+route.Steps.Take(start).Count(step=>step.Potion!=null),
            Kills=null,Rounds=null,Formations=null,FirstHp=null,RoundReplay=null,Trail=Array.Empty<KernelPlanningState>(),
            BridgeAfter=0,JoinProof=null,RequireJoin=false,OrderProof=null,RequireSameEnding=requireSameEnding,PackedResult=null};

    private static Hot.BattleActivity AdvanceActivity(KernelSession before,KernelSession after)
    {
        var history=before.ObservedBattleActivity!;
        var initial=(SimulatedCombatState)before.Simulator.State.CombatState;
        var current=(SimulatedCombatState)after.Simulator.State.CombatState;
        var used=current.PotionUses.Skip(initial.PotionUses.Count).ToArray();
        var seats=new Hot.BattleDamageSnapshot[after.Party.Count];
        for(int i=0;i<seats.Length;i++)
        {
            var player=after.Party[i];
            var creature=player.Creature;
            var earlier=history.BySeat[i];
            var potions=earlier.PotionIdsUsedSoFar.Concat(used.Where(use=>use.Seat==player.NetId)
                .Select(use=>use.PotionId)).ToArray();
            seats[i]=earlier with {
                HpLostSoFar=earlier.HpLostSoFar+Math.Max(0,current.GetCumulativeHpLost(creature)-initial.GetCumulativeHpLost(creature)),
                HpRecoveredOrGainedSoFar=earlier.HpRecoveredOrGainedSoFar+Math.Max(0,current.GetRecoveredHp(creature)-initial.GetRecoveredHp(creature)),
                PotionsUsedSoFar=potions.Length,PotionIdsUsedSoFar=potions
            };
        }
        var allPotions=history.Total.PotionIdsUsedSoFar.Concat(used.Select(use=>use.PotionId)).ToArray();
        return new(history.Total with {
            HpLostSoFar=seats.Sum(seat=>seat.HpLostSoFar),HpRecoveredOrGainedSoFar=seats.Sum(seat=>seat.HpRecoveredOrGainedSoFar),
            PotionsUsedSoFar=allPotions.Length,PotionIdsUsedSoFar=allPotions},seats);
    }

    private PendingHand? ForecastMenu=>roundAdvance is {NeedsChoice:true} advance
        ?advance.Boundary:null;

    private void ClearRoundAdvance(bool handingOffMenu=false)
    {
        if(roundAdvance is not {} advance)return;
        roundAdvance=null;
        advance.Cancelled=true;
        if(!handingOffMenu && advance.NeedsChoice)
        {
            advance.Boundary.Probe?.Cancel();
            advance.Boundary.Probe=null;
        }
        if(advance.Input!=null && ReferenceEquals(boundRoot,advance.Position?.Root))
        {
            engine?.Pump(false);
            boundRoot=null;
        }
        if(advance.Plan!=null)owner?.dependencyGraphs.Cancel(NextRoundGraphWorker);
    }

    private bool AdvanceLiveRound(CombatState room)
    {
        if(roundAdvance is not {} advance || owner is not {} controller)return false;
        if(!ReferenceEquals(controller.turnStartRoom,room) || advance.Boundary.ObservedMenus.Count!=0 ||
            advance.Boundary.Action.State==GameActionState.Canceled)
        {
            ClearRoundAdvance();
            return false;
        }
        if(ForecastMenu is {} menu)
        {
            // Search only continuations of the committed end action. The actual
            // offer is checked before any of these choices reach the player.
            engine?.Pump(false);
            activeTime.Stop();
            menu.UpdateProbe(followWanted,controller.Memory);
            return true;
        }
        if(!followWanted || controller.Memory.Waiting(active:true) || advance.Position is not {} next)return false;

        if(advance.Input==null)
        {
            var input=PackedGameplaySearch.CaptureAdvanced(room,next.Root,next.Activity,
                advance.Boundary.Compact!,next.Packed,controller.Memory);
            if(input==null){ClearRoundAdvance();return false;}
            advance.Input=input;
            controller.liveHistory.Record(meter,meter.NewActions,null,null);
            meter=new SimulationMeter();
            BindSearchRoot(next.Root,input,next.Suffix);
        }
        running=true;
        activeTime.Start();
        engine!.Pump(true);
        var state=engine.Latest;
        var line=state?.Generation==generation?state.Result??state.Preview:null;
        if(next.ExactSuffix && next.Suffix is {Ending.Verified:true,Rounds.Length:>0} tail &&
            tail.Rounds[0].Round==next.Root.TurnNumber && line?.Ending?.Verified!=true &&
            state?.SuffixFailed!=true)line=tail;
        if(line is {HasVerifiedRoute:true} && !ReferenceEquals(advance.Displayed,line))
        {
            advance.Displayed=line;
            advance.Plan=MakeHud(line,FormatSteps(room,line.Steps,next.Root.TurnNumber,next.Root,targetNames),"",next.Root,next.Activity);
            if(next.Root.Party.Count>1)
                controller.dependencyGraphs.Request(NextRoundGraphWorker,advance.Plan,next.Root.TurnNumber,out _,interactive:false);
            controller.nextHud=0;
        }
        return true;
    }

    private bool ConfirmRoundAdvance(CombatState room,KernelSession actual,KernelSession? previous)
    {
        if(roundAdvance is not {Position:{} next,Input:not null} advance || owner is not {} controller ||
            advance.Boundary.ObservedMenus.Count!=0 || actual.TurnNumber!=next.Root.TurnNumber ||
            !ReferenceEquals(boundRoot,next.Root))return false;
        var position=actual.PlanningState(actual.Party.Select(player=>player.NetId));
        if(!next.State.Matches(position,next.PriorCards) ||
            actual.ObservedBattleActivity is not {} activity ||
            !next.Activity.BySeat.Zip(activity.BySeat,(a,b)=>
                a.HpLostSoFar==b.HpLostSoFar && a.HpRecoveredOrGainedSoFar==b.HpRecoveredOrGainedSoFar &&
                a.PotionIdsUsedSoFar.SequenceEqual(b.PotionIdsUsedSoFar)).All(equal=>equal))
            return false;

        // The native board confirms the active search root. Keep its request,
        // work counters and frontier while attaching the native witness.
        bool departed=next.Suffix==null && HasDepartureEvidence(shownLine,previous,completedInputs);
        // Confirming the forecast board alone must not silently discard
        // the old win. Fall back to full input reconciliation in this case.
        if(!departed && next.Suffix?.Ending==null && shownLine is {Ending.Verified:true,Ending.Victory:true})
            return false;
        if(departed)
        {
            controller.liveChanges.Depart(controller.lastDisplayedLoss,"胜");
            controller.StopPlaybackForDeparture();
            controller.ClearLiveHistory();
        }
        roundAdvance=null;
        root=next.Root;
        root.RefreshObservedBattleActivity(actual);
        ConnectLivePosition(actual);
        AdvanceOpeningCursor(actual,previous,position);
        if(openingCursor is {} cursor)openingCursor=cursor with {At=root};
        CancelPausedRoute();CancelRetainedLiveRoute();
        ClearRecommendations();
        savedResult=null;shownLine=pendingSuffix=lastPublication=null;
        orderedMove=null;transitionPlan=null;routeDiverged=departed;pendingCheckVisible=pendingInputMatched=false;
        lastTrim=liveMessage="";
        if(livePosition!=null)controller.exchange?.Track(livePosition,meter);
        confirmedRound=null;
        if(advance.Plan!=null && advance.Displayed?.Ending?.Verified==true && !departed &&
            advance.Plan.Start==actual.TurnNumber && engine?.Latest?.SuffixFailed!=true)
            confirmedRound=(root,advance.Plan);
        if(advance.Plan!=null)
        {
            preparedNextPlan=advance.Plan;
            preparedNextRound=actual.TurnNumber;
            preparedNextPriorCards=next.PriorCards;
        }
        if(engine?.Latest is {} update && update.Generation==generation)
        {
            presentedSearch=update;
            if(update.Result is {} best){lastPublication=best;RenderLine(best);}
        }
        controller.nextHud=0;
        return true;
    }
}
