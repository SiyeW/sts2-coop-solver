using System;
using System.Linq;
using CoopBots.Kernel;
using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Screens.Capstones;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;

namespace CoopSolver;

internal sealed partial class Advisor
{
    private CombatHighlights? combatHighlights;
    private bool combatHighlightErrorLogged;

    private void UpdateCombatHighlights(CombatState room,ulong local,int turn,bool nativeSettled)
    {
        try { ShowCombatHighlights(room,local,turn,nativeSettled); }
        catch(Exception error) when(error is not OutOfMemoryException)
        {
            combatHighlights?.Clear();
            if(!combatHighlightErrorLogged)
            {
                combatHighlightErrorLogged=true;
                GD.PrintErr("[CoopSolver] Combat highlight: "+error.GetBaseException().Message);
            }
        }
    }

    private void ShowCombatHighlights(CombatState room,ulong local,int turn,bool nativeSettled)
    {
        if(resultsHidden || hudFrame is not {Hidden:false} frame || frame.Round!=turn || CombatManager.Instance.IsPaused ||
            CombatManager.Instance.IsEnding || NCapstoneContainer.Instance?.InUse==true ||
            NModalContainer.Instance?.OpenModal!=null || NMapScreen.Instance?.IsOpen==true ||
            room.Players.FirstOrDefault(player=>player.NetId==local && player.Creature.IsAlive) is not {} actor)
        {
            combatHighlights?.Clear();
            return;
        }

        if(NativeAutoMenu.SelectionVisible())
        {
            var prompt=frame.PotionMenu?.Round==turn
                ?frame.PotionMenu.Prompts.Where(item=>IsCurrentCuePrompt(item,local)).OrderByDescending(item=>item.NativeChoiceId).FirstOrDefault():null;
            if(prompt!=null && NativeAutoMenu.Current() is {} menu)
            {
                (combatHighlights??=new(tree)).ShowChoice(actor,menu,prompt);
                return;
            }
        }
        else if(NOverlayStack.Instance?.Peek()==null && frame.Live && !frame.RouteDiverged &&
            room.CurrentSide==CombatSide.Player &&
            !CombatManager.Instance.PlayerActionsDisabled && !CombatManager.Instance.IsPlayerReadyToEndTurn(actor) &&
            (CombatManager.Instance.PlayersTakingExtraTurn.Count==0 || CombatManager.Instance.PlayersTakingExtraTurn.Contains(actor)) &&
            CueForNativePosition(room,frame,local,nativeSettled) is {} cue)
        {
            CardModel? leaving=routeInputInFlight is PlayCardAction play && play.OwnerId==local &&
                startedCards.TryGetValue(play,out var input)?input.Physical:null;
            (combatHighlights??=new(tree)).ShowMove(room,actor,cue,leaving);
            return;
        }
        combatHighlights?.Clear();
    }

    private HudBattleCue? CueForNativePosition(CombatState room,HudFrame frame,ulong local,bool nativeSettled)
    {
        if(NativeBridge.Owns(room))return nativeSettled && routeInputInFlight==null && frame.BattleCue?.Player==local?frame.BattleCue:null;
        if(frame.LiveHold==LiveRouteHold.Unverified)return null;
        if(frame.SerialPartyMoves && frame.Plan is {Party.Length:>1} serialPlan)
        {
            if(!nativeSettled || routeInputInFlight!=null || frame.LiveSettling || frame.LiveHold!=LiveRouteHold.None ||
                frame.OpeningChoiceRoute || frame.TurnOpeningRoute ||
                RouteGraphBook.OrderedView(serialPlan,frame.Round) is not {} ordered)return null;
            var projection=HudRouteProjection.Create(ordered,serialPlan,frame.Executed,frame.ReadyRound,
                frame.ReadyEnds??Array.Empty<ulong>(),frame.PotionMenu);
            var first=projection.Actions.FirstOrDefault();
            if(first==null || ordered.Party[first.Seat].Id!=local || projection.Waits.Contains(first.Step) ||
                frame.Executed?.PendingChoiceSteps?.Contains(first.Step)==true)return null;
            return HudBattleCue.FromGraph(room,ordered,first,local);
        }
        if(frame.OpeningChoiceRoute)
        {
            if(routeInputInFlight!=null || frame.Plan is not {} plan ||
                room.Players.FirstOrDefault(player=>player.NetId==local)?.PlayerCombatState?.Phase!=PlayerTurnPhase.Play ||
                (VerifiedSharedGraph(frame,frame.Round)??OpeningGraph(plan)) is not {} graph ||
                OpeningProgress(room,graph) is not {} progress)return null;
            return HudBattleCue.NextGraphAction(frame with {Executed=progress},graph,local) is {} move
                ?HudBattleCue.FromGraph(room,graph,move,local):null;
        }
        if(frame.TurnOpeningRoute || nativeSettled && frame.LiveHold==LiveRouteHold.None && !frame.LiveSettling)
            return frame.BattleCue is {} cue && cue.Player==local?cue:null;

        // A matched action has started, so it no longer needs a mark. A
        // teammate who needs its effect must still wait for it to finish.
        bool executing=routeInputInFlight!=null;
        if(FollowingHost)
        {
            var progress=executing?startingSharedProgress:sharedProgress;
            if(progress?.Round!=frame.Round || sharedPresentation is not {} shared ||
                VerifiedSharedGraph(shared,frame.Round) is not {} graph)return null;
            var localFrame=frame with {Plan=shared.Plan,Executed=ChoiceAwareProgress(shared.Plan,progress)};
            int? pending=executing && progress.Steps.Length>0?progress.Steps[^1]:null;
            return HudBattleCue.NextGraphAction(localFrame,graph,local,pending) is {} action?
                HudBattleCue.FromGraph(room,graph,action,local):null;
        }

        var known=executing?startingRoute:presentedRoute;
        if(known?.Progress.Round!=frame.Round)return null;
        var view=frame with {Plan=known.Plan,Executed=ChoiceAwareProgress(known.Plan,known.Progress)};
        if(known.Proof?.View is {} proof)
        {
            int? pending=executing && known.Progress.Steps.Length>0?known.Progress.Steps[^1]:null;
            return HudBattleCue.NextGraphAction(view,proof,local,pending) is {} action?
                HudBattleCue.FromGraph(room,proof,action,local):null;
        }
        return room.Players.Count==1?dependencyGraphs.NextBattleCue(
            view with {LiveHold=LiveRouteHold.None,LiveSettling=false},local):null;
    }

    private bool IsCurrentCuePrompt(HudPotionPrompt prompt,ulong local)
    {
        if(prompt.Chooser!=local || prompt.Cards==null || prompt.Contract is not {} contract || contract.Owner!=local)
            return false;
        if(prompt.BeforeCombatActions)
            return openingMenuIds.Any(entry=>entry.Key.Owner==local && entry.Value==contract.Source);
        return prompt.NativeChoiceId is uint id && nativeChoices.TryGetValue((local,id),out var pending) &&
            pending.Action.OwnerId==prompt.Actor;
    }
}
