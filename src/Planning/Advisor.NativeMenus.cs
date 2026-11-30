using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using CoopBots.Kernel;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Models;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Monsters;
using MegaCrit.Sts2.Core.Models.Relics;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Actions;
using MegaCrit.Sts2.Core.Runs;

namespace CoopSolver;

internal sealed partial class Advisor
{
    private PlayerChoiceSynchronizer? observedChoiceSync;
    private static Advisor? menuObserver;
    private readonly Dictionary<(ulong Owner,uint Choice),PendingHand> nativeChoices=new();
    private readonly Dictionary<GenericHookGameAction,PendingHand> potionHooks=new();
    private PendingHand? turnStartPending;
    private CombatState? turnStartRoom;
    private CombatState? openingMenuRoom;
    private KernelSession? openingMenuRoot;
    private OpeningChoiceProbe? openingMenuProbe;
    private readonly Dictionary<ulong,string> reservingOpeningChoice=new();
    private readonly Dictionary<(ulong Owner,uint Id),string> openingMenuIds=new();
    private readonly List<OpeningChoiceProbe.Resolved> openingMenuAnswers=new();
    private ((ulong Owner,string Source) Key,NativeAutoMenu.Offer Offer)? openingOffer;
    private bool openingAnswerUnverified;

    private void InstallNativeMenus()
    {
        menuObserver=this;
        var harmony=new Harmony("coopsolver.native-choice-observation");
        harmony.Patch(AccessTools.DeclaredMethod(typeof(CombatManager),"SetupPlayerTurn"),
            prefix:new HarmonyMethod(typeof(Advisor),nameof(OnBeforePlayerSetup)));
        harmony.Patch(AccessTools.Method(typeof(CardSelectCmd),nameof(CardSelectCmd.FromChooseACardScreen)),
            prefix:new HarmonyMethod(typeof(Advisor),nameof(OnChooseOneStarted)),
            postfix:new HarmonyMethod(typeof(Advisor),nameof(OnChooseOneReserved)));
        harmony.Patch(AccessTools.Method(typeof(CardSelectCmd),nameof(CardSelectCmd.FromHandForDiscard)),
            prefix:new HarmonyMethod(typeof(Advisor),nameof(OnOpeningDiscardStarted)),
            postfix:new HarmonyMethod(typeof(Advisor),nameof(OnOpeningDiscardReserved)));
        harmony.Patch(AccessTools.Method(typeof(PlayerChoiceSynchronizer),nameof(PlayerChoiceSynchronizer.ReserveChoiceId)),
            postfix:new HarmonyMethod(typeof(Advisor),nameof(OnChoiceReserved)));
        harmony.Patch(AccessTools.Method(typeof(PlayerChoiceSynchronizer),nameof(PlayerChoiceSynchronizer.WaitForRemoteChoice)),
            postfix:new HarmonyMethod(typeof(Advisor),nameof(OnRemoteChoiceWaiting)));
    }
    // The choice ID is reserved synchronously by FromChooseACardScreen. Keep the
    // call's actual offers so a first-turn relic's selector cannot claim this ID.
    private static void OnChooseOneStarted(IReadOnlyList<CardModel> __1,Player __2,out bool __state)
    {
        var advisor=menuObserver;
        __state=advisor?.openingMenuRoot!=null && __1.Count==2 &&
            __1.Any(card=>card.Id.Entry=="SLOTH") && __1.Any(card=>card.Id.Entry=="AMNESIA") &&
            advisor.reservingOpeningChoice.TryAdd(__2.NetId,OpeningChoiceProbe.Dominion);
    }

    private static void OnChooseOneReserved(Player __2,bool __state)
    {
        if(__state)menuObserver?.reservingOpeningChoice.Remove(__2.NetId);
    }

    private static void OnOpeningDiscardStarted(Player __1,AbstractModel __4,out bool __state)
    {
        var advisor=menuObserver;
        __state=__4 is GamblingChip && advisor?.openingMenuRoot!=null &&
            ReferenceEquals(advisor.openingMenuRoom,CombatManager.Instance.DebugOnlyGetState()) &&
            advisor.reservingOpeningChoice.TryAdd(__1.NetId,OpeningChoiceProbe.GamblingChip);
    }

    private static void OnOpeningDiscardReserved(Player __1,bool __state)
    {
        if(__state)menuObserver?.reservingOpeningChoice.Remove(__1.NetId);
    }

    private static void OnBeforePlayerSetup()
    {
        var advisor=menuObserver;
        if(advisor==null || CombatManager.Instance.DebugOnlyGetState() is not {} room ||
            room.RoundNumber!=1 || ReferenceEquals(advisor.openingMenuRoom,room) ||
            !KernelSession.HasOpeningChoice(room) && !room.Players.Any(player=>player.Relics.Any(relic=>relic is GamblingChip)))return;
        advisor.ClearOpeningMenu();
        advisor.openingMenuRoom=room;
        advisor.WatchNativeInput(room);
        try{advisor.openingMenuRoot=KernelSession.Capture(room);}
        catch(Exception error) when(error is not OutOfMemoryException)
        {Godot.GD.PrintErr("[CoopSolver] Opening choice capture: "+error.GetBaseException().Message);}
    }

    private void ClearOpeningMenu()
    {
        openingMenuProbe?.Cancel();openingMenuProbe=null;openingMenuRoot=null;
        reservingOpeningChoice.Clear();openingMenuIds.Clear();openingMenuAnswers.Clear();
        openingOffer=null;openingAnswerUnverified=false;
    }

    private bool CanSearchOpeningMenu(CombatState? room)=>
        room!=null && ReferenceEquals(room,openingMenuRoom) && openingMenuRoot!=null &&
        openingMenuIds.Count!=0 && !openingAnswerUnverified;

    private void RefreshOpeningMenu(CombatState room)
    {
        if(openingMenuRoom!=null && !ReferenceEquals(openingMenuRoom,room))
        {ClearOpeningMenu();openingMenuRoom=null;}
        if(!ReferenceEquals(openingMenuRoom,room) || openingMenuRoot is not {} before)return;
        if(room.RoundNumber!=1 || room.Players.All(player=>!player.Creature.IsAlive ||
            player.PlayerCombatState?.Phase==PlayerTurnPhase.Play) && !NativeAutoMenu.SelectionVisible())
        {ClearOpeningMenu();nextHud=0;return;}
        if(resultsHidden || manuallyPaused || FollowingHost || openingAnswerUnverified ||
            !ReferenceEquals(observedBoard,room) || openingMenuIds.Count==0 ||
            !searchEnabled && openingMenuIds.Values.Contains(OpeningChoiceProbe.GamblingChip))return;

        ulong local=RunManager.Instance.NetService.NetId;
        var active=openingMenuIds.LastOrDefault(entry=>entry.Key.Owner==local);
        if(active.Key!=default && room.Players.FirstOrDefault(player=>player.NetId==local) is {} player)
        {
            if(NativeAutoMenu.ObserveOffer(player) is not {} offer)return;
            var key=(local,active.Value);
            if(openingOffer is not {} known || known.Key!=key || !known.Offer.Same(offer))
            {
                openingOffer=(key,offer);
                openingMenuProbe?.Cancel();openingMenuProbe=null;
            }
        }
        openingMenuProbe??=new(before,Memory,evaluation,openingMenuAnswers.ToArray(),openingOffer);
        openingMenuProbe.Pump();
    }

    private static void OnChoiceReserved(PlayerChoiceSynchronizer __instance,Player __0,uint __result)
    {
        var advisor=menuObserver;
        if(advisor?.observedChoiceSync==__instance)
            advisor.ObserveNativeChoice(__0,__result);
    }
    private static void OnRemoteChoiceWaiting(PlayerChoiceSynchronizer __instance,Player __0,uint __1,Task<PlayerChoiceResult> __result)
    {
        var advisor=menuObserver;
        if(advisor?.observedChoiceSync==__instance && !__result.IsCompleted)
            advisor.ObserveNativeChoice(__0,__1);
    }

    private void ObserveNativeChoice(Player player,uint id)
    {
        var key=(player.NetId,id);
        if(openingMenuRoot!=null && reservingOpeningChoice.TryGetValue(player.NetId,out string? openingSource))
        {
            if(openingMenuIds.TryAdd(key,openingSource))
            {openingMenuProbe?.Cancel();openingMenuProbe=null;nextHud=0;share?.RefreshGraph();}
            return;
        }
        if(openingMenuIds.ContainsKey(key) || nativeChoices.ContainsKey(key) || hudRoom==null)return;
        // The enemy/turn-start transition runs outside the EndPlayerTurnAction.
        // Replay it from the frozen board captured before the last player ended.
        PendingHand? pending=null;
        if(observedExecutor?.CurrentlyRunningAction is {} action)
            openChoices.TryGetValue(action,out pending);
        pending??=openChoices.Values.LastOrDefault(s=>s.Waiting && s.Action.OwnerId==player.NetId);
        bool enemyTurn=hudRoom.CurrentSide==CombatSide.Enemy;
        bool sideEnding=enemyTurn || player.PlayerCombatState?.Phase==PlayerTurnPhase.End;
        if(pending==null && ReferenceEquals(turnStartRoom,hudRoom) && turnStartPending?.Root is {} start &&
            (hudRoom.RoundNumber>start.TurnNumber ||
             hudRoom.RoundNumber==start.TurnNumber && sideEnding))
            pending=turnStartPending;
        if(pending==null)return;
        if(sideEnding && ReferenceEquals(pending,turnStartPending) &&
            hudRoom.RoundNumber==pending.Root?.TurnNumber)
            pending.EndMenus.Add(key);
        nativeChoices[key]=pending;
        if(!pending.ObservedMenus.Contains(key))pending.ObservedMenus.Add(key);
        OnChoiceWaiting(pending);
        nextHud=nextChoicePaint=0;share?.RefreshGraph();
    }
    private void OnNativeChoiceReceived(Player player,uint id,NetPlayerChoiceResult result)
    {
        var key=(player.NetId,id);
        if(openingMenuIds.Remove(key,out var source))
        {
            if(ReadOpeningAnswer(player,source,result) is {} answer)openingMenuAnswers.Add(answer);
            else openingAnswerUnverified=true;
            openingOffer=null;
            openingMenuProbe?.Cancel();openingMenuProbe=null;nextHud=0;share?.RefreshGraph();
            return;
        }
        if(!nativeChoices.Remove(key,out var pending))return;
        CheckVisibleChoice(pending,player,id,result);
        RecordConfirmedMenu(pending,key,player,result);
        if(pending.EndMenus.Contains(key) && result.type==PlayerChoiceType.Index &&
            result.indexes is {Count:1} indexes && hudRoom?.Enemies.Any(enemy=>
                enemy.Monster is KnowledgeDemon { NextMove.Id:"CURSE_OF_KNOWLEDGE_MOVE" })==true)
        {
            pending.ResolvedEnemyChoices[player.NetId]=indexes[0];
            if(nativeChoices.Keys.Any(pending.EndMenus.Contains))
            {
                pending.Probe?.Cancel();pending.Probe=null;
                pending.PotionRows=Array.Empty<PotionRoute<DisplayedPotion>>();pending.LastOptions=null;
                if(!pending.Accepts(pending.ActiveRecommendations))pending.ActiveRecommendations=Array.Empty<KernelChoice>();
                if(!pending.Accepts(pending.Choices))pending.Choices=Array.Empty<KernelChoice>();
                if(pending.Rendered!=null && !pending.Accepts(HandChoiceProbe.FirstChoices(pending.Rendered)))
                {pending.Rendered=null;pending.Display=null;}
            }
        }
        FinishSettledChoice(pending);
    }

    private void CheckVisibleChoice(PendingHand pending,Player player,uint id,NetPlayerChoiceResult result)
    {
        // Preserve a confirmed action through its menu only when this answer
        // agrees with the route that was being shown.
        var menu=hudFrame?.PotionMenu??share?.Remote?.PotionMenu;
        var candidates=menu?.Prompts.Where(prompt=>prompt.Chooser==player.NetId &&
            (prompt.NativeChoiceId==null || prompt.NativeChoiceId==id) && prompt.Actor==pending.Action.OwnerId && (pending.Action switch
            {
                PlayCardAction card=>prompt.CardId==card.CardModelId.Entry,
                UsePotionAction potion=>prompt.Potion==HudName.From(pending.Potion?.Title) &&
                    prompt.Slot==checked((int)potion.PotionIndex),
                _=>false
            })).Take(2).ToArray();
        var expected=candidates is {Length:1}?candidates[0].Contract:null;
        if(expected==null)
        {
            var active=pending.ActiveRecommendations.Where(choice=>choice.Owner==player.NetId && !IsEndChoice(choice)).ToArray();
            if(active.Length==1)expected=active[0];
        }
        if(expected==null)return;
        bool? matches=result.type switch
        {
            PlayerChoiceType.CombatCard when result.combatCards is {} cards=>MatchesCombatCardReceipt(player,expected,cards),
            PlayerChoiceType.Index when result.indexes is {} indexes && expected.Options is {} options=>
                indexes.All(index=>(uint)index<(uint)options.Count) &&
                indexes.Select(index=>options[index]).SequenceEqual(expected.Cards),
            _=>null
        };
        if(matches!=false)return;
        if(openChoices.ContainsKey(pending.Action))rejectedRouteChoices.Add(pending.Action);
        ClearRouteCarry();
    }

    private void RecordConfirmedMenu(PendingHand pending,(ulong Owner,uint Id) key,Player player,NetPlayerChoiceResult result)
    {
        confirmedMenus.Remove(pending.Action);
        if(pending.Rendered is not {Ending.Verified:true,Steps.Length:>1} line ||
            pending.EndMenus.Contains(key) || result.type!=PlayerChoiceType.CombatCard ||
            result.combatCards is not {} selected)return;
        var menus=HandChoiceProbe.FirstChoices(line).Where(choice=>!IsEndChoice(choice) && choice.Options is {Count:>0}).ToArray();
        int ordinal=pending.ObservedMenus.TakeWhile(observed=>observed!=key)
            .Count(observed=>observed.Owner==player.NetId && !pending.EndMenus.Contains(observed));
        var choice=menus.Where(menu=>menu.Owner==player.NetId).ElementAtOrDefault(ordinal);
        if(choice==null || !MatchesCombatCardReceipt(player,choice,selected))return;
        if(!ReferenceEquals(pending.MatchingMenuRoute,line))
        {
            pending.MatchingMenuRoute=line;
            pending.MatchingMenuReceipts.Clear();
        }
        pending.MatchingMenuReceipts.Add(key);
        if(pending.MatchingMenuReceipts.Count==menus.Length)confirmedMenus.AddOrUpdate(pending.Action,line);
    }

    internal static bool MatchesCombatCardReceipt(Player player,KernelChoice choice,IReadOnlyList<NetCombatCard> selected)
    {
        if(player.PlayerCombatState==null || choice.Owner!=player.NetId || choice.Options is not {} options ||
            selected.Count!=choice.Cards.Count || choice.Pile is not (PileType.Hand or PileType.Draw or PileType.Discard or PileType.Exhaust))
            return false;
        var pile=choice.Pile.GetPile(player).Cards;
        var layout=ChoiceLayout.For(choice);
        if(layout==null && choice.Pile==PileType.Draw && ChoiceLayout.Ambiguous(choice))return false;
        if(layout!=null && layout.Source.Any(index=>index<0 || index>=pile.Count))return false;
        var offered=layout==null?pile.ToArray():layout.Source.Select(index=>pile[index]).ToArray();
        var tokens=KernelChoice.MenuTokens(offered);
        if(!tokens.SequenceEqual(options))return false;
        for(int i=0;i<selected.Count;i++)
        {
            var card=selected[i].ToCardModelOrNull();
            int actual=Array.FindIndex(offered,option=>ReferenceEquals(option,card));
            int expected=CardPresentation.MenuIndex(choice,choice.Cards[i],options);
            if(actual<0 || expected<0 || tokens[actual].StateKey!=tokens[expected].StateKey ||
                layout!=null && layout.Runs[actual]!=layout.Runs[expected])return false;
        }
        return true;
    }

    private static OpeningChoiceProbe.Resolved? ReadOpeningAnswer(Player player,string source,NetPlayerChoiceResult result)
    {
        if(source==OpeningChoiceProbe.Dominion && result.type==PlayerChoiceType.Index && result.indexes is {Count:1} indexes)
            return new(player.NetId,source,Index:indexes[0]);
        if(source!=OpeningChoiceProbe.GamblingChip || result.type!=PlayerChoiceType.CombatCard ||
            result.combatCards is not {} cards || player.PlayerCombatState?.Hand.Cards is not {} hand)return null;
        var options=hand.ToArray();
        var tokens=KernelChoice.MenuTokens(options);
        var picked=new List<KernelChoiceCard>(cards.Count);
        foreach(var id in cards)
        {
            int slot=Array.IndexOf(options,id.ToCardModelOrNull());
            if(slot<0)return null;
            picked.Add(tokens[slot]);
        }
        return new(player.NetId,source,Cards:picked.ToArray());
    }

    private void FinishSettledChoice(PendingHand pending)
    {
        if(!openChoices.ContainsKey(pending.Action) && !nativeChoices.Values.Contains(pending))
        {
            pending.Waiting=false;
            if(pending.Potion!=null)pending.Probe?.Cancel();else pending.Probe?.SetPaused(true);
        }
        nextHud=nextChoicePaint=0;share?.RefreshGraph();
    }

    private void CloseImplicitBoundaryChoices(CombatState room)
    {
        if(room.CurrentSide!=CombatSide.Player || turnStartPending is not {Waiting:true} boundary)return;
        // Some native commands reserve an ID before deciding there is nothing
        // to choose. That case never publishes a PlayerChoiceReceived event.
        foreach(var seat in room.Players)
        {
            if(seat.PlayerCombatState?.Phase!=PlayerTurnPhase.Play)continue;
            foreach(var entry in nativeChoices.Where(entry=>entry.Key.Owner==seat.NetId &&
                ReferenceEquals(entry.Value,boundary)).ToArray())
            {
                nativeChoices.Remove(entry.Key);
                FinishSettledChoice(boundary);
            }
        }
    }

    private PendingHand? ChoiceFor(ulong viewer)=>
        nativeChoices.LastOrDefault(p=>p.Key.Owner==viewer).Value??
        WaitingChoices.LastOrDefault(p=>p.Action.OwnerId==viewer)??
        WaitingChoices.LastOrDefault();

    private ChoiceAdvice ChoiceStatusFor(ulong viewer)
    {
        if(openingMenuIds.Keys.Any(menu=>menu.Owner==viewer))
            return openingMenuProbe?.Finished==true?ChoiceAdvice.NoRecommendation:ChoiceAdvice.Unavailable;
        var pending=nativeChoices.LastOrDefault(menu=>menu.Key.Owner==viewer).Value;
        if(pending?.Root==null || pending.Move==null)return ChoiceAdvice.Unknown;
        return pending.Probe?.Finished==true?ChoiceAdvice.NoRecommendation:ChoiceAdvice.Unavailable;
    }

    private static bool IsEndChoice(KernelChoice choice)=>choice.Timing is "PlayerTurnEnd" or "EnemyTurn";

    private void RefreshVisibleOffer(PendingHand pending)
    {
        ulong local=RunManager.Instance.NetService.NetId;
        var latest=pending.ObservedMenus.LastOrDefault(menu=>menu.Owner==local &&
            nativeChoices.TryGetValue(menu,out var slot) && ReferenceEquals(slot,pending));
        if(latest==default || hudRoom?.Players.FirstOrDefault(player=>player.NetId==local) is not {} actor ||
            NativeAutoMenu.ObserveOffer(actor) is not {} offer)return;
        bool end=pending.EndMenus.Contains(latest);
        int ordinal=pending.ObservedMenus.TakeWhile(opened=>opened!=latest).Count(opened=>
            opened.Owner==local && pending.EndMenus.Contains(opened)==end);
        pending.ObserveOffer(local,ordinal,end,offer);
    }

    private HudPotionMenu? ChoiceMenu(CombatState room)
    {
        var prompts=new List<HudPotionPrompt>();
        foreach(var pending in PendingChoices)
        {
            var action=pending.Action;
            var potion=action as UsePotionAction;
            var potionName=potion==null?null:HudName.From(pending.Potion?.Title);
            var active=pending.ObservedMenus.Where(menu=>nativeChoices.TryGetValue(menu,out var owner) &&
                ReferenceEquals(owner,pending)).ToArray();
            var visible=active.Length>0?active:potionName!=null?pending.ObservedMenus.TakeLast(1):
                Enumerable.Empty<(ulong Owner,uint Id)>();
            foreach(var menu in visible)
            {
                bool beforeNextTurn=pending.EndMenus.Contains(menu);
                int ordinal=pending.ObservedMenus.TakeWhile(opened=>opened!=menu).Count(opened=>
                    opened.Owner==menu.Owner && pending.EndMenus.Contains(opened)==beforeNextTurn);
                var choice=active.Length==0?null:pending.ActiveRecommendations.Where(pick=>
                    pick.Owner==menu.Owner && IsEndChoice(pick)==beforeNextTurn && pick.Options is {Count:>0})
                    .ElementAtOrDefault(ordinal);
                if(choice!=null && !NativeAutoMenu.MatchesVisibleOffer(choice))choice=null;
                if(choice==null && potionName==null && action is not PlayCardAction)continue;
                prompts.Add(new(action.OwnerId,menu.Owner,potionName,potion==null?-1:checked((int)potion.PotionIndex),
                    choice==null?null:ChoiceCards(choice,live:true),choice?.Effect is "Discard" or "DiscardAndDraw",
                    potion?.State==GameActionState.Finished || action is PlayCardAction && ReferenceEquals(routeInputInFlight,action),
                    choice,(action as PlayCardAction)?.CardModelId.Entry,
                    choice==null?null:ChoiceLayout.For(choice),NativeChoiceId:menu.Id));
            }
        }
        if(openingMenuProbe?.Recommendation is {} opening)
            foreach(var choice in opening)
            {
                if(!openingMenuIds.Any(menu=>menu.Key.Owner==choice.Owner && menu.Value==choice.Source) ||
                    !NativeAutoMenu.MatchesVisibleOffer(choice))continue;
                prompts.Add(new(choice.Owner,choice.Owner,null,-1,ChoiceCards(choice,live:true),
                    choice.Effect=="DiscardAndDraw",Contract:choice,BeforeCombatActions:true));
            }
        if(prompts.Count==0)return null;
        var party=room.Players.Select((player,index)=>new HudSeat(player.NetId,playerNames.ElementAtOrDefault(index)??$"P{index+1}",
            "",null,null,false,false,null,Color:CharacterInk(player.Character))).ToArray();
        return new(room.RoundNumber,party,prompts.ToArray());
    }

    private void FinishPotionHook(GameAction action)
    {
        action.AfterFinished-=FinishPotionHook;
        action.BeforeCancelled-=FinishPotionHook;
        if(action is not GenericHookGameAction hook || !potionHooks.Remove(hook,out var source))return;
        foreach(var (key,pending) in nativeChoices.Where(pair=>pair.Key.Owner==action.OwnerId &&
            ReferenceEquals(pair.Value,source)).ToArray())
        {
            nativeChoices.Remove(key);
            pending.Probe?.Cancel();
        }
        nextHud=nextChoicePaint=0;share?.RefreshGraph();
    }

    private void ClearNativeChoices()
    {
        foreach(var (hook,pending) in potionHooks)
        {
            hook.AfterFinished-=FinishPotionHook;
            hook.BeforeCancelled-=FinishPotionHook;
            pending.Probe?.Cancel();
        }
        potionHooks.Clear();
        foreach(var pending in nativeChoices.Values.Distinct())pending.Probe?.Cancel();
        turnStartPending?.Probe?.Cancel();
        turnStartPending=null;turnStartRoom=null;nativeChoices.Clear();
    }
    private void CloseSettledTurnStart(CombatState room)
    {
        // One seat can enter Play before a teammate's turn-start selector has
        // opened. Keep the capture through that round; the next end input replaces it.
        if(turnStartPending?.Root is {} start && room.RoundNumber>start.TurnNumber+1 && nativeChoices.Count==0)
            ClearNativeChoices();
    }
}
