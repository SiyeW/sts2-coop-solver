using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using CoopBots.Kernel;
using Hot=CoopBots.Kernel.ReferenceHot;
using HarmonyLib;
using MegaCrit.Sts2.Core.CardSelection;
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
    private OpeningChoiceProbe.VerifiedOpening? openingRouteHandoff;
    private PackedGameplaySearch.Input? packedOpeningInput;
    private PackedGameplaySearch.RetainedBattle? packedBattle;
    private readonly Dictionary<(ulong Owner,string Source),(Hot.HotOpeningMenu Menu, CardModel[] Cards)> packedOpeningMenus=new();
    private readonly Dictionary<ulong,string> reservingOpeningChoice=new();
    private readonly Dictionary<ulong,NativeAutoMenu.Offer> reservingOffers=new();
    private readonly Dictionary<(ulong Owner,uint Id),NativeAutoMenu.Offer> openingOffers=new();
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
        harmony.Patch(AccessTools.Method(typeof(CardSelectCmd),nameof(CardSelectCmd.FromSimpleGrid)),
            prefix:new HarmonyMethod(typeof(Advisor),nameof(OnChooseGridStarted)),
            postfix:new HarmonyMethod(typeof(Advisor),nameof(OnChooseOneReserved)));
        harmony.Patch(AccessTools.Method(typeof(CardSelectCmd),nameof(CardSelectCmd.FromHandForDiscard)),
            prefix:new HarmonyMethod(typeof(Advisor),nameof(OnOpeningHandStarted)),
            postfix:new HarmonyMethod(typeof(Advisor),nameof(OnOpeningHandReserved)));
        harmony.Patch(AccessTools.Method(typeof(CardSelectCmd),nameof(CardSelectCmd.FromHand)),
            prefix:new HarmonyMethod(typeof(Advisor),nameof(OnOpeningHandStarted)),
            postfix:new HarmonyMethod(typeof(Advisor),nameof(OnOpeningHandReserved)));
        harmony.Patch(AccessTools.Method(typeof(PlayerChoiceSynchronizer),nameof(PlayerChoiceSynchronizer.ReserveChoiceId)),
            postfix:new HarmonyMethod(typeof(Advisor),nameof(OnChoiceReserved)));
        harmony.Patch(AccessTools.Method(typeof(PlayerChoiceSynchronizer),nameof(PlayerChoiceSynchronizer.WaitForRemoteChoice)),
            postfix:new HarmonyMethod(typeof(Advisor),nameof(OnRemoteChoiceWaiting)));
    }
    private static void OnChooseOneStarted(PlayerChoiceContext __0,IReadOnlyList<CardModel> __1,Player __2,bool __3,out bool __state)
    {
        var advisor=menuObserver;
        if (advisor?.observedChoiceSync!=null && __1.Count>0)
            advisor.reservingOffers[__2.NetId]=NativeAutoMenu.CaptureOffer(__1,__3?0:1,1);
        var source=OpeningChoiceProbe.Source(__0.LastInvolvedModel);
        if(source==null && __1.Count==2 && __1.Any(card=>card.Id.Entry=="SLOTH") &&
            __1.Any(card=>card.Id.Entry=="AMNESIA") && advisor?.openingMenuRoom is {} room && KernelSession.HasOpeningChoice(room))
            source=OpeningChoiceProbe.Dominion;
        __state=advisor?.ObserveOpeningOffer(__2,source,__1,__3?0:1,1)==true;
    }

    private static void OnChooseGridStarted(PlayerChoiceContext __0,IReadOnlyList<CardModel> __1,Player __2,
        CardSelectorPrefs __3,out bool __state)
    {
        var source=OpeningChoiceProbe.Source(__0.LastInvolvedModel);
        __state=menuObserver?.ObserveOpeningOffer(__2,source,__1,__3.MinSelect,__3.MaxSelect)==true;
    }

    // The native selector reserves its choice ID before returning the task.
    private bool ObserveOpeningOffer(Player owner,string? source,IReadOnlyList<CardModel> offers,int min,int max)
    {
        if(source==null || openingMenuRoot==null || offers.Count==0 ||
            !ReferenceEquals(openingMenuRoom,CombatManager.Instance.DebugOnlyGetState()) ||
            !reservingOpeningChoice.TryAdd(owner.NetId,source))return false;
        reservingOffers[owner.NetId]=NativeAutoMenu.CaptureOffer(offers,min,max);
        CapturePackedOpeningMenu(owner,source,offers,min,max);
        return true;
    }

    private static void OnChooseOneReserved(Player __2,bool __state)
    {
        menuObserver?.reservingOffers.Remove(__2.NetId);
        if(__state)menuObserver?.reservingOpeningChoice.Remove(__2.NetId);
    }

    private static void OnOpeningHandStarted(Player __1,CardSelectorPrefs __2,Func<CardModel,bool>? __3,
        AbstractModel __4,out bool __state)
    {
        var advisor=menuObserver;
        __state=false;
        if(advisor?.openingMenuRoot==null || OpeningChoiceProbe.Source(__4) is not {} source ||
            __1.PlayerCombatState?.Hand.Cards is not {} hand)return;
        var cards=__3==null?hand.ToArray():hand.Where(__3).ToArray();
        __state=advisor.ObserveOpeningOffer(__1,source,cards,__2.MinSelect,Math.Min(__2.MaxSelect,cards.Length));
    }

    private static void OnOpeningHandReserved(Player __1,bool __state)
    {
        if (__state)
        {
            menuObserver?.reservingOffers.Remove(__1.NetId);
            menuObserver?.reservingOpeningChoice.Remove(__1.NetId);
        }
    }

    private static void OnBeforePlayerSetup(Player __1)
    {
        var advisor=menuObserver;
        if(advisor==null || CombatManager.Instance.DebugOnlyGetState() is not {} room ||
            RouteTurnClock.Current(room)!=1 || ReferenceEquals(advisor.openingMenuRoom,room) ||
            !KernelSession.HasOpeningChoice(room) &&
                !room.Players.Any(player=>player.Relics.Any(relic=>!relic.IsMelted && OpeningChoiceProbe.Source(relic)!=null)))return;
        advisor.ClearOpeningMenu();
        advisor.openingMenuRoom=room;
        advisor.WatchNativeInput(room);
        try
        {
            advisor.openingMenuRoot=KernelSession.CaptureObserved(room,
                ReferenceEquals(room,advisor.observedBoard)?advisor.ReadObservedHealth:null);
            if (ReferenceEquals(__1,room.Players[0]))
            {
                advisor.packedOpeningInput=PackedGameplaySearch.Capture(room,advisor.openingMenuRoot,null,__1,advisor.Memory,advisor.packedBattle);
                advisor.packedBattle=advisor.packedOpeningInput?.Battle;
            }
        }
        catch(Exception error) when(error is not OutOfMemoryException)
        {Godot.GD.PrintErr("[CoopSolver] Opening choice capture: "+error.GetBaseException().Message);}
    }

    private void ClearOpeningMenu(bool retainHandoff=false)
    {
        if (!retainHandoff)openingRouteHandoff=null;
        openingMenuProbe?.Cancel();openingMenuProbe=null;openingMenuRoot=null;
        reservingOpeningChoice.Clear();openingMenuIds.Clear();openingMenuAnswers.Clear();
        openingOffer=null;openingAnswerUnverified=false;
        packedOpeningInput=null;
        packedOpeningMenus.Clear();
        openingOffers.Clear();
    }

    private bool CanSearchOpeningMenu(CombatState? room)=>
        room!=null && ReferenceEquals(room,openingMenuRoom) && openingMenuRoot!=null &&
        openingMenuIds.Count!=0 && !openingAnswerUnverified;

    private void RefreshOpeningMenu(CombatState room)
    {
        if(openingMenuRoom!=null && !ReferenceEquals(openingMenuRoom,room))
        {ClearOpeningMenu();openingMenuRoom=null;}
        if(!ReferenceEquals(openingMenuRoom,room) || openingMenuRoot is not {} before)return;
        if(RouteTurnClock.Current(room)!=1 || room.Players.All(player=>!player.Creature.IsAlive ||
            player.PlayerCombatState?.Phase==PlayerTurnPhase.Play) && !NativeAutoMenu.SelectionVisible())
        {ClearOpeningMenu(retainHandoff:RouteTurnClock.Current(room)==1);nextHud=0;return;}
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
                RememberOpeningRoute();
                openingMenuProbe?.Cancel();openingMenuProbe=null;
            }
        }
        if (openingMenuProbe==null)
        {
            var packed = packedOpeningInput is {} input && packedOpeningMenus.Count>0
                ? input with {Policy=input.Policy with {OpeningMenus=packedOpeningMenus.Values.Select(row=>row.Menu).ToArray()}}
                : null;
            openingMenuProbe = new(before,Memory,evaluation,openingMenuAnswers.ToArray(),openingOffer,packed);
        }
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
            {
                if (reservingOffers.TryGetValue(player.NetId,out var offer))
                    openingOffers[key]=offer;
                RememberOpeningRoute();
                openingMenuProbe?.Cancel();openingMenuProbe=null;nextHud=0;share?.RefreshGraph();
            }
            return;
        }
        if(openingMenuIds.ContainsKey(key) || nativeChoices.ContainsKey(key) || hudRoom==null)return;
        // The enemy/turn-start transition runs outside the EndPlayerTurnAction.
        // Replay it from the frozen board captured before the last player ended.
        PendingHand? pending=null;
        if(observedExecutor?.CurrentlyRunningAction is {} action)
            openChoices.TryGetValue(action,out pending);
        pending??=openChoices.Values.LastOrDefault(s=>s.Waiting && s.Action.OwnerId==player.NetId);
        int routeTurn=RouteTurnClock.Current(hudRoom);
        bool enemyTurn=hudRoom.CurrentSide==CombatSide.Enemy;
        bool sideEnding=enemyTurn || player.PlayerCombatState?.Phase==PlayerTurnPhase.End;
        if(pending==null && ReferenceEquals(turnStartRoom,hudRoom) && turnStartPending?.Root is {} start &&
            (routeTurn>start.TurnNumber || routeTurn==start.TurnNumber && sideEnding))
            pending=turnStartPending;
        if(pending==null)return;
        if(sideEnding && ReferenceEquals(pending,turnStartPending) &&
            routeTurn==pending.Root?.TurnNumber)
            pending.EndMenus.Add(key);
        nativeChoices[key]=pending;
        if(ReferenceEquals(pending,turnStartPending))liveAdvisor?.ClearNextTurnSearch();
        if(!pending.ObservedMenus.Contains(key))pending.ObservedMenus.Add(key);
        if (reservingOffers.TryGetValue(player.NetId,out var observed))
            pending.ObserveOffer(key,observed);
        OnChoiceWaiting(pending);
        nextHud=nextChoicePaint=0;share?.RefreshGraph();
    }
    private void OnNativeChoiceReceived(Player player,uint id,NetPlayerChoiceResult result)
    {
        var key=(player.NetId,id);
        if(openingMenuIds.Remove(key,out var source))
        {
            if (openingOffers.Remove(key,out var offer) && NativeAutoMenu.ReadAnswer(offer,result) is {} answer)
            {
                RecordPackedOpeningAnswer(player,source,answer);
                openingMenuAnswers.Add(new(player.NetId,source,answer));
            }
            else openingAnswerUnverified=true;
            openingOffer=null;
            RememberOpeningRoute();
            openingMenuProbe?.Cancel();openingMenuProbe=null;nextHud=0;share?.RefreshGraph();
            return;
        }
        if(!nativeChoices.Remove(key,out var pending))return;
        var observedAnswer=pending.ReadAnswer(key,result);
        CheckVisibleChoice(pending,player,id,result,observedAnswer);
        RecordConfirmedMenu(pending,key,player,result,observedAnswer);
        // Future prompts in this same action can only use the choices already made.
        // The completed action is still eligible for its existing route receipt.
        if(observedAnswer!=null && (nativeChoices.Values.Any(waiting=>ReferenceEquals(waiting,pending)) ||
            openChoices.ContainsKey(pending.Action) || ReferenceEquals(turnStartPending,pending)))
            pending.ConfirmOffer(key,observedAnswer);
        FinishSettledChoice(pending);
    }

    private void CheckVisibleChoice(PendingHand pending,Player player,uint id,NetPlayerChoiceResult result,
        NativeAutoMenu.ConfirmedAnswer? answer)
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
        if(MatchChoiceReceipt(player,expected,result,answer)!=false)return;
        if(openChoices.ContainsKey(pending.Action))rejectedRouteChoices.Add(pending.Action);
        ClearRouteCarry();
    }

    internal static bool? MatchChoiceReceipt(Player player,KernelChoice choice,NetPlayerChoiceResult result,
        NativeAutoMenu.ConfirmedAnswer? answer)
    {
        if(choice.Owner!=player.NetId)return false;
        if(result.type==PlayerChoiceType.CombatCard && result.combatCards is {} cards &&
            choice.Pile is PileType.Hand or PileType.Draw or PileType.Discard or PileType.Exhaust)
            return MatchesCombatCardReceipt(player,choice,cards);
        return answer?.Matches(choice);
    }

    private void RecordConfirmedMenu(PendingHand pending,(ulong Owner,uint Id) key,Player player,NetPlayerChoiceResult result,
        NativeAutoMenu.ConfirmedAnswer? answer)
    {
        confirmedMenus.Remove(pending.Action);
        if(pending.Rendered is not {Ending.Verified:true,Steps.Length:>1} line ||
            pending.EndMenus.Contains(key))return;
        var menus=HandChoiceProbe.FirstChoices(line).Where(choice=>!IsEndChoice(choice) && choice.Options is {Count:>0}).ToArray();
        int ordinal=pending.ObservedMenus.TakeWhile(observed=>observed!=key)
            .Count(observed=>observed.Owner==player.NetId && !pending.EndMenus.Contains(observed));
        var choice=menus.Where(menu=>menu.Owner==player.NetId).ElementAtOrDefault(ordinal);
        bool matched=choice!=null && MatchChoiceReceipt(player,choice,result,answer)==true;
        if(!matched){pending.MatchingMenuReceipts.Remove(key);return;}
        if(!ReferenceEquals(pending.MatchingMenuRoute,line))
        {
            pending.MatchingMenuRoute=line;
            pending.MatchingMenuReceipts.Clear();
        }
        pending.MatchingMenuReceipts.Add(key);
        if(pending.MatchingMenuReceipts.Count!=menus.Length)return;
        if(pending.CompletedInput==null)
        {
            confirmedMenus.AddOrUpdate(pending.Action,line);
            return;
        }
        if(liveAdvisor?.completedInputs is not {} inputs)return;
        int index=inputs.FindIndex(input=>ReferenceEquals(input,pending.CompletedInput));
        if(index>=0)inputs[index]=pending.CompletedInput=pending.CompletedInput with {ConfirmedMenu=line};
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

    private void RememberOpeningRoute()
    {
        if (openingAnswerUnverified)
        {
            openingRouteHandoff=null;
            return;
        }

        bool Fits(OpeningChoiceProbe.VerifiedOpening route)
            => openingMenuAnswers.All(answer=>route.Menus.Any(answer.Matches));
        if (openingMenuProbe?.VerifiedRoute is {} candidate && Fits(candidate))
            openingRouteHandoff=candidate;
        else if (openingRouteHandoff is {} retained && !Fits(retained))
            openingRouteHandoff=null;
    }

    private InteractiveSearch.Line? TakeOpeningRoute(CombatState room,KernelSession actual)
    {
        var route=openingRouteHandoff;
        openingRouteHandoff=null;
        return route!=null && ReferenceEquals(room,openingMenuRoom) && route.Matches(actual)
            ? route.Line with { FoundAt=-1,FoundNodes=0,RequireSameEnding=true } : null;
    }

    private void CapturePackedOpeningMenu(Player owner,string source,IReadOnlyList<CardModel> options,int min,int max)
    {
        if (packedOpeningInput == null || openingMenuRoom is not { } room)
            return;
        int seat = Array.IndexOf(room.Players.ToArray(),owner);
        if (seat < 0)
            return;
        var cards = options.ToArray();
        var keys = cards.Select(card=>Hot.HotImportSupport.FormatLiveChoiceCardKey(card)).ToArray();
        packedOpeningMenus[(owner.NetId,source)] = (new Hot.HotOpeningMenu(seat,source,min,max,keys,null),cards);
    }

    private void RecordPackedOpeningAnswer(Player owner,string source,NativeAutoMenu.ConfirmedAnswer answer)
    {
        if (packedOpeningInput == null)
            return;
        var key=(owner.NetId,source);
        if (packedOpeningMenus.TryGetValue(key,out var observed) &&
            observed.Cards.SequenceEqual(answer.Offered.Cards))
            packedOpeningMenus[key]=(observed.Menu with {Answer=answer.Slots},observed.Cards);
        else
            packedOpeningInput=null;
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

    internal static bool IsEndChoice(KernelChoice choice)=>choice.Timing is "PlayerTurnEnd" or "EnemyTurn";

    private void RefreshVisibleOffer(PendingHand pending)
    {
        ulong local=RunManager.Instance.NetService.NetId;
        var latest=pending.ObservedMenus.LastOrDefault(menu=>menu.Owner==local &&
            nativeChoices.TryGetValue(menu,out var slot) && ReferenceEquals(slot,pending));
        if(latest==default || hudRoom?.Players.FirstOrDefault(player=>player.NetId==local) is not {} actor ||
            NativeAutoMenu.ObserveOffer(actor) is not {} offer)return;
        pending.ObserveOffer(latest,offer);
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
                    choice==null?null:ChoiceCards(choice,live:true),HudPick.IsDiscard(choice),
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
                    HudPick.IsDiscard(choice),Contract:choice,BeforeCombatActions:true));
            }
        if(prompts.Count==0)return null;
        var party=room.Players.Select((player,index)=>new HudSeat(player.NetId,playerNames.ElementAtOrDefault(index)??$"P{index+1}",
            "",null,null,false,false,null,Color:CharacterInk(player.Character))).ToArray();
        return new(RouteTurnClock.Current(room),party,prompts.ToArray());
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
        liveAdvisor?.ClearNextTurnSearch();
        turnStartPending=null;turnStartRoom=null;nativeChoices.Clear();reservingOffers.Clear();
    }
    private void CloseSettledTurnStart(CombatState room)
    {
        // One seat can enter Play before a teammate's turn-start selector has
        // opened. Keep the capture through that round; the next end input replaces it.
        if(turnStartPending?.Root is {} start && RouteTurnClock.Current(room)>start.TurnNumber+1 && nativeChoices.Count==0)
            ClearNativeChoices();
    }
}
