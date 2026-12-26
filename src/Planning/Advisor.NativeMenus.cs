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
    private bool restartOpeningMenu;
    private OpeningChoiceProbe.Display? openingMenuDisplay;
    private HudPlan? openingMenuPlan;
    private readonly List<Played> openingMenuActions=new();
    private GameAction? openingMenuActionInFlight;
    private SeedRoute? openingChoiceLiveSeed;
    private OpeningChoiceProbe.VerifiedOpening? openingRouteHandoff;
    // A peer may still be submitting the answer to a previously displayed offer.
    private readonly List<(OpeningChoiceProbe.VerifiedOpening Route,HudPlan Plan)> shownOpeningRoutes=new();
    private HudPlan? settlingOpeningPlan;
    private PackedGameplaySearch.Input? packedOpeningInput;
    private (CombatState Room,KernelSession Root,PackedGameplaySearch.Input Input)? confirmedOpeningSetup;
    private PackedGameplaySearch.RetainedBattle? packedBattle;
    private readonly Dictionary<(ulong Owner,string Source),(Hot.HotOpeningMenu Menu, CardModel[] Cards)> packedOpeningMenus=new();
    private readonly Dictionary<ulong,string> reservingOpeningChoice=new();
    private readonly Dictionary<ulong,NativeAutoMenu.Offer> reservingOffers=new();
    private readonly Dictionary<(ulong Owner,uint Id),NativeAutoMenu.Offer> openingOffers=new();
    private readonly Dictionary<(ulong Owner,uint Id),string> openingMenuIds=new();
    private readonly List<OpeningChoiceProbe.Resolved> openingMenuAnswers=new();
    private readonly Dictionary<string,HudFrame> guestOpeningRoutes=new();
    private (CombatState Room,string Receipt,string Board,long Until,HudFrame Frame)? guestOpeningAnswer;
    private (CombatState Room,int Before,int? After,string? Outcome,long Revision)? openingDeparture;
    private void OpeningDeparture(CombatState room,HudBest previous,HudPlan next)
    {
        var party=next.BattleParty??next.Party;
        if(previous.Party.Length==0 || party.Length!=previous.Party.Length ||
            previous.Party.Any(s=>s.ToEnd==null) || party.Any(s=>s.ToEnd==null))return;
        int before=previous.Party.Sum(s=>s.ToEnd!.Value);
        openingDeparture=(room,before,party.Sum(s=>s.ToEnd!.Value),next.Outcome,previous.LossRevision);
        if(!FollowingHost)liveChanges.Depart(before,previous.Outcome);
    }
    private static string Receipt(ulong owner,uint id,string source,IEnumerable<int> slots)
        => $"{owner}/{id}/{source}/"+string.Join(",",slots);

    private string? SharedOpeningReceipt()
    {
        if(openingMenuIds.Count!=1 || openingMenuActions.Count!=0 || openingMenuActionInFlight!=null ||
            openingMenuDisplay is not {} display || openingMenuPlan==null ||
            !shownOpeningRoutes.Any(item=>ReferenceEquals(item.Plan,openingMenuPlan)))return null;
        var (key,source)=openingMenuIds.Single();
        if(!openingOffers.TryGetValue(key,out var offer))return null;
        var match=display.Menus.Where(c=>c.Owner==key.Owner && OpeningChoiceProbe.ChoiceSource(c)==source &&
            offer.Matches(c)).Take(2).ToArray();
        if(match.Length!=1)return null;
        var slots=match[0].Cards.Select(c=>Array.IndexOf(offer.Options,c)).ToArray();
        return slots.Contains(-1)?null:Receipt(key.Owner,key.Id,source,slots);
    }
    private ((ulong Owner,string Source) Key,NativeAutoMenu.Offer Offer)? openingOffer;
    private bool openingAnswerUnverified;

    private void InstallNativeMenus()
    {
        menuObserver=this;
        var harmony=new Harmony("coopsolver.native-choice-observation");
        harmony.Patch(AccessTools.DeclaredMethod(typeof(CombatManager),"SetupPlayerTurn"),
            prefix:new HarmonyMethod(typeof(Advisor),nameof(OnBeforePlayerSetup)));
        harmony.Patch(AccessTools.Method(typeof(CardSelectCmd),nameof(CardSelectCmd.FromCombatPile),
            new[]{typeof(PlayerChoiceContext),typeof(CardPile),typeof(Player),typeof(CardSelectorPrefs),typeof(Func<CardModel,bool>)}),
            prefix:new HarmonyMethod(typeof(Advisor),nameof(ObserveFilteredPile)));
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
    // Both peers enumerate the native filter after reserving the choice. Observe
    // that pass without calling the filter a second time or consuming extra RNG.
    private static void ObserveFilteredPile(CardPile __1,Player __2,CardSelectorPrefs __3,ref Func<CardModel,bool>? __4)
    {
        if(__4 is not {} filter || menuObserver is not {observedChoiceSync:not null} advisor)return;
        var owner=__2.NetId;
        int remaining=__1.Cards.Count;
        var offered=new List<CardModel>();
        __4=card=>
        {
            bool include=filter(card);
            if(remaining<=0)return include;
            if(include)offered.Add(card);
            if(--remaining==0 && offered.Count>0)
            {
                var active=advisor.nativeChoices.Where(pair=>pair.Key.Owner==owner).Take(2).ToArray();
                if(active.Length==1)
                    active[0].Value.ObserveOffer(active[0].Key,
                        NativeAutoMenu.CaptureOffer(offered,__3.MinSelect,__3.MaxSelect));
            }
            return include;
        };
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
        if(advisor?.openingMenuRoot==null || OpeningChoiceProbe.Source(__4,__1) is not {} source ||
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
            !KernelSession.HasOpeningChoice(room) && !room.Players.Any(player=>player.Deck.Cards.Any(
                card=>card.Enchantment is MegaCrit.Sts2.Core.Models.Enchantments.Imbued)) &&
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
        if (!retainHandoff)
        {
            openingRouteHandoff=null;
            settlingOpeningPlan=null;
            guestOpeningAnswer=null;
            guestOpeningRoutes.Clear();
            openingDeparture=null;
            confirmedOpeningSetup=null;
            openingChoiceLiveSeed=null;
        }
        ResetOpeningMenuProbe();openingMenuRoot=null;
        shownOpeningRoutes.Clear();
        reservingOpeningChoice.Clear();openingMenuIds.Clear();openingMenuAnswers.Clear();
        openingOffer=null;openingAnswerUnverified=false;
        openingMenuActions.Clear();openingMenuActionInFlight=null;
        packedOpeningInput=null;
        packedOpeningMenus.Clear();
        openingOffers.Clear();
    }

    private void ResetOpeningMenuProbe()
    {
        openingMenuProbe?.Cancel();
        openingMenuProbe=null;openingMenuDisplay=null;openingMenuPlan=null;
        restartOpeningMenu=false;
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
        {
            if(openingMenuActionInFlight!=null && openingMenuIds.Count==0 && RouteTurnClock.Current(room)==1)return;
            if(openingChoiceLiveSeed==null && openingMenuIds.Count==0)RememberEarlyOpeningSuffix(room);
            if(!openingChecked && !openingAnswerUnverified && packedOpeningInput is {} input &&
                openingMenuIds.Count==0 && packedOpeningMenus.Count>0 &&
                packedOpeningMenus.Values.All(row=>row.Menu.Answer!=null))
            {
                var menus=packedOpeningMenus.Values.Select(row=>row.Menu).ToArray();
                confirmedOpeningSetup=(room,before,input with {Policy=input.Policy with {OpeningMenus=menus}});
            }
            ClearOpeningMenu(retainHandoff:true);nextHud=0;return;
        }
        if(FollowingHost || openingAnswerUnverified || !ReferenceEquals(observedBoard,room) || openingMenuIds.Count==0)return;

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
                ResetOpeningMenuProbe();
            }
        }
        if (openingMenuProbe==null || restartOpeningMenu)
        {
            var packed = packedOpeningInput is {} input && packedOpeningMenus.Count>0
                ? input with {Policy=input.Policy with {OpeningMenus=packedOpeningMenus.Values.Select(row=>row.Menu).ToArray()}}
                : null;
            OpeningChoiceProbe.CachedOpening? saved=null;
            if(openingMenuAnswers.Count==0 && openingMenuIds.Count==1)
            {
                var pending=openingMenuIds.Single();
                if(pending.Value==OpeningChoiceProbe.ChoicesParadox &&
                    openingOffers.TryGetValue(pending.Key,out var offered) && offered.Min==1 && offered.Max==1)
                {
                    if(battleKey==null)OpenLocalSlot(room);
                    if(localRoutes is {OpeningWitness:{} witness,Opening:{Ending:{Verified:true},Seed:{Terminal:true},Hud:not null} route})
                        saved=new(route,witness,pending.Key.Owner,offered);
                }
            }
            if(!searchEnabled && saved==null)return;
            var previous=openingMenuProbe;
            previous?.Cancel();
            openingMenuProbe = new(before,Memory,openingMenuAnswers.ToArray(),openingOffer,packed,saved,searchEnabled,previous);
            restartOpeningMenu=false;
        }
        openingMenuProbe.SetEnabled(searchEnabled);
        var display=openingMenuProbe.ReadDisplay(out var verifiedDisplay);
        // Keep a route that already accounts for real moves while another seat still has its opening choice.
        if(openingMenuPlan is {} shown && (openingMenuActionInFlight!=null ||
            openingMenuActions.Count!=0 && OpeningGraph(shown) is {} graph && OpeningProgress(room,graph)!=null))return;
        if(!ReferenceEquals(openingMenuDisplay,display))
        {
            openingMenuDisplay=display;
            openingMenuPlan=display?.Archive?.Hud;
            if(display?.Route is {} route)
            {
                var (line,origin)=route;
                string label=line.Ending!.Victory?"模拟胜利":"全队倒下";
                string steps=FormatSteps(room,line.Steps,origin.TurnNumber,origin,targetNames);
                openingMenuPlan=MakeHud(line,label+"\n"+steps,$"{label}，发现时搜索 {Compact(line.FoundAt)} 次",origin);
                if(verifiedDisplay!=null)
                {
                    if(shownOpeningRoutes.Count>=16)shownOpeningRoutes.RemoveAt(0);
                    shownOpeningRoutes.Add((verifiedDisplay,openingMenuPlan));
                }
                TraceRoute(room,"opening_choice_route_shown",new {
                    visits=openingMenuProbe.Meter.Actions,steps=line.Steps.Length,endRound=line.EndTurn,
                    victory=line.Ending.Victory,menus=display.Menus.Select(choice=>new {choice.Owner,choice.Source}).ToArray()});
            }
            else if(openingMenuPlan!=null)
                dependencyGraphs.Restore(openingMenuPlan,display?.Archive?.RoundGraphs);
            nextHud=0;
            share?.RefreshGraph();
        }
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
        if(advisor==null || advisor.observedChoiceSync!=__instance)return;
        if(!__result.IsCompleted)
            advisor.ObserveNativeChoice(__0,__1);
        else if(__result.IsCompletedSuccessfully &&
            (advisor.nativeChoices.ContainsKey((__0.NetId,__1)) || advisor.openingMenuIds.ContainsKey((__0.NetId,__1))))
        {
            // The packet may precede local reservation. Consume the game's buffered
            // result only for a still-open receipt. The normal path removes its key.
            try{advisor.OnNativeChoiceReceived(__0,__1,__result.Result.ToNetData());}
            catch(Exception e) when(e is not OutOfMemoryException)
            {Godot.GD.PrintErr("[CoopSolver] Buffered choice: "+e);}
        }
    }

    private void ObserveNativeChoice(Player player,uint id)
    {
        var key=(player.NetId,id);
        if(hudRoom is {} startRoom && RouteTurnClock.Current(startRoom)==1 && player.PlayerCombatState?.Phase==PlayerTurnPhase.Start &&
            foreignCombatRules.Value && (FollowingHost || NativeBridge.Enter(startRoom,searchEnabled,planSetup:true))){
            openingMenuIds.TryAdd(key,"StartTurn");
            nextHud=0;
            return;
        }
        if(openingMenuRoot!=null && reservingOpeningChoice.TryGetValue(player.NetId,out string? openingSource))
        {
            if(openingMenuIds.TryAdd(key,openingSource))
            {
                if (reservingOffers.TryGetValue(player.NetId,out var offer))
                    openingOffers[key]=offer;
                RememberOpeningRoute();
                ResetOpeningMenuProbe();nextHud=0;share?.RefreshGraph();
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
        if(ReferenceEquals(pending,turnStartPending))liveAdvisor?.ClearRoundAdvance(handingOffMenu:true);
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
            guestOpeningAnswer=null;
            if (openingOffers.Remove(key,out var offer) && NativeAutoMenu.ReadAnswer(offer,result) is {} answer)
            {
                if(FollowingHost && openingMenuIds.Count==0 && hudRoom is {} guestRoom &&
                    hudFrame is {Live:true,Hidden:false,OpeningChoiceRoute:true,LiveBoard:{} priorBoard,OpeningReceipt:{} expected})
                {
                    var keyUsed=Receipt(player.NetId,id,source,answer.Slots);
                    var saved=keyUsed==expected?hudFrame:guestOpeningRoutes.GetValueOrDefault(keyUsed);
                    if(saved==null && hudFrame.Realtime is {Party.Length:>0} prior && prior.Party.All(s=>s.ToEnd.HasValue))
                        openingDeparture=(guestRoom,prior.Party.Sum(s=>s.ToEnd!.Value),null,null,prior.LossRevision);
                    if(saved is {Plan:{} next,RouteDiverged:false} && saved.LiveBoard==priorBoard)
                    {
                        if(keyUsed!=expected && hudFrame.Realtime is {} before)
                        {
                            OpeningDeparture(guestRoom,before,next);
                            if(openingDeparture is {} change && saved.Realtime is {} row)
                                saved=saved with {Realtime=row with {LossRevision=before.LossRevision+1,
                                    LossIncreased=change.After>change.Before}};
                        }
                        // Input callbacks may run before the next HUD tick. Retire
                        // the previous menu and its cue at the same instant.
                        hudFrame=AfterOpeningAnswer(saved);
                        guestOpeningAnswer=(guestRoom,keyUsed,priorBoard,System.Environment.TickCount64+3000,hudFrame);
                    }
                }
                guestOpeningRoutes.Clear();
                RecordPackedOpeningAnswer(player,source,answer);
                openingMenuAnswers.Add(new(player.NetId,source,answer));
            }
            else openingAnswerUnverified=true;
            openingOffer=null;
            RememberOpeningRoute();
            if(!FollowingHost && openingMenuIds.Count==0 && openingMenuActions.Count==0 && openingMenuActionInFlight==null)
            {
                settlingOpeningPlan=openingRouteHandoff is {} accepted
                    ?shownOpeningRoutes.FindLast(item=>ReferenceEquals(item.Route,accepted)).Plan:null;
                // An older suggestion may have reached the guest before the current one.
                // Compare against the visible total even when the handoff has no empty frame.
                if(openingMenuDisplay is {} shown && openingMenuAnswers.Any(a=>!shown.Menus.Any(a.Matches)) &&
                    hudFrame?.Realtime is {Outcome:"胜" or "败",Party.Length:>0} previous &&
                    previous.Party.All(p=>p.ToEnd.HasValue))
                {
                    if(hudRoom is {} current && settlingOpeningPlan is {} selectedPlan)
                        OpeningDeparture(current,previous,selectedPlan);
                    else if(hudRoom is {} activeRoom)
                    {
                        int prior=previous.Party.Sum(p=>p.ToEnd!.Value);
                        openingDeparture=(activeRoom,prior,null,null,previous.LossRevision);
                        liveChanges.Depart(prior,previous.Outcome);
                    }
                }
            }
            if(RouteTrace.Detailed && hudRoom is {} observed)
                TraceRoute(observed,"opening_answer",new {
                    source,player.NetId,openingAnswerUnverified,
                    answers=openingMenuAnswers.Count,verified=openingMenuProbe?.VerifiedRoute!=null,
                    shown=openingMenuDisplay?.Menus.Any(c=>c.Owner==player.NetId && openingMenuAnswers.Any(a=>a.Matches(c))),
                    retained=openingRouteHandoff!=null,played=openingMenuActions.Count,
                    history=shownOpeningRoutes.Count,
                    selected=openingMenuAnswers.LastOrDefault()?.Answer.Slots,
                    recommended=openingMenuDisplay?.Menus.Where(c=>c.Owner==player.NetId)
                        .Select(c=>c.Cards.Select(card=>card.Id).ToArray()).ToArray()});
            if(openingMenuIds.Count==0 && openingMenuActionInFlight!=null)
            {
                openingMenuProbe?.Cancel();openingMenuProbe=null;restartOpeningMenu=false;
            }
            else
            {
                if(openingMenuIds.Count==0 && hudRoom is {} room)RememberEarlyOpeningSuffix(room);
                ResetOpeningMenuProbe();
            }
            nextHud=0;share?.RefreshGraph();
            return;
        }
        if(!nativeChoices.Remove(key,out var pending))return;
        var observedAnswer=pending.ReadAnswer(key,result);
        // Peers receive the selected combat cards without opening the owner's native menu.
        if(observedAnswer==null && result.type==PlayerChoiceType.CombatCard &&
            VisibleChoice(pending,player,id) is {Pile:PileType.Hand} hand &&
            ReceiptCards(player,hand) is {} offered)
            observedAnswer=NativeAutoMenu.ReadAnswer(NativeAutoMenu.CaptureOffer(offered,hand.Minimum,hand.Maximum),result);
        CheckVisibleChoice(pending,player,id,result,observedAnswer);
        if(ReferenceEquals(nativeSelection,pending) && pending.NativeCue?.Offers is {} offers)
        {
            int i=pending.ObservedMenus.IndexOf(key);
            int[]? slots=observedAnswer?.Slots;
            if(result.type==PlayerChoiceType.Index && result.indexes is {} indices)
                slots=NativeAutoMenu.IndexSlots(indices);
            var expected=(uint)i>=(uint)offers.Length?null:observedAnswer is {} confirmed
                ?NativeAutoMenu.VisibleSlots(confirmed.Offered,offers[i]):offers[i].Slots;
            if(expected==null || slots==null || !slots.SequenceEqual(expected))
            {
                pending.NativeRoute=null;
                pending.NativeCue=null;
                nativeSelection=null;
            }
            selectionChangedAt=System.Environment.TickCount64;
        }
        pending.AnsweredMenus.Add(key);
        RecordConfirmedMenu(pending,key,player,result,observedAnswer);
        // Future prompts in this same action can only use the choices already made.
        // The completed action is still eligible for its existing route receipt.
        if(observedAnswer!=null && (nativeChoices.Values.Any(waiting=>ReferenceEquals(waiting,pending)) ||
            openChoices.ContainsKey(pending.Action) || ReferenceEquals(turnStartPending,pending)))
            pending.ConfirmOffer(key,observedAnswer);
        FinishSettledChoice(pending);
    }

    private KernelChoice? VisibleChoice(PendingHand pending,Player player,uint id)
    {
        // Preserve a confirmed action through its menu only when this answer
        // agrees with the route that was being shown.
        var menu=hudFrame?.PotionMenu??share?.Remote?.PotionMenu;
        var candidates=menu?.Prompts.Where(prompt=>prompt.Chooser==player.NetId &&
            (prompt.NativeChoiceId==null || prompt.NativeChoiceId==id) && prompt.Actor==pending.Action.OwnerId && (pending.Action switch
            {
                PlayCardAction card=>prompt.CardId==card.CardModelId.Entry,
                EndPlayerTurnAction=>prompt.Contract?.Timing=="PlayerTurnStart",
                UsePotionAction potion=>prompt.Potion==HudName.From(pending.Potion?.Title) &&
                    prompt.Slot==checked((int)potion.PotionIndex),
                _=>false
            })).Take(2).ToArray();
        var expected=candidates is {Length:1}?candidates[0].Contract:null;
        // A remote chooser never opens the native grid here. Restore the host's
        // pile indices on receipt as well as when highlighting a local choice.
        if(expected!=null && ChoiceLayout.For(expected)==null)
            ChoiceLayout.Attach(expected,candidates![0].Layout);
        return expected??pending.Remaining((player.NetId,id)).FirstOrDefault();
    }

    private void CheckVisibleChoice(PendingHand pending,Player player,uint id,NetPlayerChoiceResult result,
        NativeAutoMenu.ConfirmedAnswer? answer)
    {
        var expected=VisibleChoice(pending,player,id);
        try
        {
            // The remote hand may have no visible guide yet. A combat receipt
            // identifies real cards directly, without reconstructing a menu.
            if(answer!=null)
                RecordBattlePick(pending,id,player,answer.Slots.Select(i=>answer.Offered.Cards[i]),expected);
            else if(result.type==PlayerChoiceType.CombatCard && result.combatCards is {} selected)
            {
                var cards=selected.Select(c=>c.ToCardModelOrNull()).ToArray();
                if(cards.Length>0 && cards.All(c=>c!=null && c.Owner==player))
                    RecordBattlePick(pending,id,player,cards.OfType<CardModel>(),expected);
            }
        }
        catch(System.Exception e) when(e is not System.OutOfMemoryException)
        {Godot.GD.PrintErr("[CoopSolver] Combat record choice: "+e);}
        if(expected==null)return;
        var receipt=playback is {Pending:{} action,Menu:{} bound} && ReferenceEquals(action,pending.Action) &&
            ReferenceEquals(expected,bound.BoundChoice)
            ? bound.MatchesReceipt(result,answer) : MatchChoiceReceipt(player,expected,result,answer);
        if(receipt!=false)return;
        if(hudRoom is {} room)
            TraceRoute(room,playback!=null?"auto_play_choice_departure":"choice_departure",new {
                actionId=pending.Action.Id,choiceId=id,receipt=result.type.ToString(),
                pile=expected.Pile.ToString(),plannedCount=expected.Options?.Count,offeredCount=answer?.Offered.Options.Length,
                source=ChoiceLayout.For(expected)?.Source,slots=answer?.Slots,
                expected=expected.Cards.Select(card=>card.Id).ToArray(),
                actual=answer?.Slots.Select(slot=>answer.Offered.Options[slot].Id).ToArray()
            });
        pending.NativeRoute=null;
        pending.NativeCue=null;
        StopPlaybackForDeparture();
        if(openChoices.ContainsKey(pending.Action))rejectedRouteChoices.Add(pending.Action);
        ClearRouteCarry();
    }

    internal static bool? MatchChoiceReceipt(Player player,KernelChoice choice,NetPlayerChoiceResult result,
        NativeAutoMenu.ConfirmedAnswer? answer)
    {
        if(choice.Owner!=player.NetId)return false;
        if(result.type==PlayerChoiceType.CombatCard && result.combatCards is {} cards &&
            choice.Pile is PileType.Hand or PileType.Draw or PileType.Discard or PileType.Exhaust)
        {
            // The menu can be a filtered subset of its pile. Use the captured
            // offer when the choice is unambiguous, even if the pile has changed.
            if(answer!=null && !ChoiceLayout.Ambiguous(choice))
                return answer.Matches(choice);
            return MatchesCombatCardReceipt(player,choice,cards);
        }
        return answer?.Matches(choice);
    }

    private void RecordConfirmedMenu(PendingHand pending,(ulong Owner,uint Id) key,Player player,NetPlayerChoiceResult result,
        NativeAutoMenu.ConfirmedAnswer? answer)
    {
        confirmedMenus.Remove(pending.Action);
        if(pending.Rendered is not {HasVerifiedRoute:true,Steps.Length:>1} line ||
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

    private static CardModel[]? ReceiptCards(Player player,KernelChoice choice)
    {
        if(player.PlayerCombatState==null || choice.Owner!=player.NetId || choice.Options is not {} options)return null;
        var pile=choice.Pile.GetPile(player).Cards;
        var layout=ChoiceLayout.For(choice);
        if(layout==null && choice.Pile==PileType.Draw && ChoiceLayout.Ambiguous(choice))return null;
        if(layout!=null && layout.Source.Any(index=>index<0 || index>=pile.Count))return null;
        var offered=layout==null?pile.ToArray():layout.Source.Select(index=>pile[index]).ToArray();
        var tokens=KernelChoice.MenuTokens(offered);
        if(layout==null && choice.Pile==PileType.Hand && options.Count<tokens.Count)
        {
            var indices=UniqueHandIndices(tokens,options);
            if(indices==null)return null;
            offered=indices.Select(index=>pile[index]).ToArray();
            tokens=KernelChoice.MenuTokens(offered);
        }
        return tokens.SequenceEqual(options)?offered:null;
    }

    // The earliest and latest subsequence must agree on every physical card.
    // Occurrences are numbered inside the filtered menu and checked after projection.
    internal static int[]? UniqueHandIndices(IReadOnlyList<KernelChoiceCard> pile,IReadOnlyList<KernelChoiceCard> options)
    {
        bool Same(int i,int j)=>pile[i].Id==options[j].Id && pile[i].Upgrade==options[j].Upgrade &&
            pile[i].StateKey==options[j].StateKey;
        var indices=new int[options.Count];
        int left=0,right=pile.Count-1;
        for(int j=0;j<options.Count;j++)
        {
            while(left<pile.Count && !Same(left,j))left++;
            if(left==pile.Count)return null;
            indices[j]=left++;
        }
        for(int j=options.Count-1;j>=0;j--)
        {
            while(right>=0 && !Same(right,j))right--;
            if(indices[j]!=right--)return null;
        }
        return indices;
    }

    internal static bool MatchesCombatCardReceipt(Player player,KernelChoice choice,IReadOnlyList<NetCombatCard> selected)
    {
        if(player.PlayerCombatState==null || choice.Owner!=player.NetId || choice.Options is not {} options ||
            selected.Count!=choice.Cards.Count || choice.Pile is not (PileType.Hand or PileType.Draw or PileType.Discard or PileType.Exhaust))
            return false;
        if(ReceiptCards(player,choice) is not {} offered)return false;
        var layout=ChoiceLayout.For(choice);
        var tokens=options;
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
        else if(shownOpeningRoutes.FindLast(item=>Fits(item.Route)).Route is {} earlier)
            openingRouteHandoff=earlier;
        else if (openingRouteHandoff is {} retained && !Fits(retained))
            openingRouteHandoff=null;
    }

    private InteractiveSearch.Line? TakeOpeningRoute(CombatState room,KernelSession actual)
    {
        var route=openingRouteHandoff;
        openingRouteHandoff=null;
        settlingOpeningPlan=null;
        bool matches=route!=null && ReferenceEquals(room,openingMenuRoom) && route.Matches(actual);
        if(RouteTrace.Detailed && route!=null)
            TraceRoute(room,"opening_handoff",new {matches,roomMatches=ReferenceEquals(room,openingMenuRoom),steps=route.Line.Steps.Length});
        return matches && route!=null
            ? route.Line with { FoundAt=-1,FoundNodes=0,RequireSameEnding=true } : null;
    }

    private HudGraph? OpeningGraph(HudPlan plan)=>dependencyGraphs.Snapshot(plan)
        .FirstOrDefault(graph=>graph.Round==plan.Start && !graph.Conservative);

    private HudExecuted? OpeningProgress(CombatState room,HudGraph graph)
    {
        var progress=new HudExecuted(graph.Round,Array.Empty<int>());
        foreach(var input in openingMenuActions)
        {
            int seat=Array.FindIndex(graph.Party,player=>player.Id==input.Seat);
            if(seat<0)return null;
            if(input.Kind is "end" or "undo")
            {
                var ready=SharedReadyProgress(graph,progress,seat,input.Kind=="undo");
                if(ready==null)return null;
                progress=ready;
                continue;
            }
            var (step,followed)=MatchRecordedGuide(room,graph.Actions,graph.Dependencies,progress.Steps.ToHashSet(),input,seat);
            if(!followed || step==null)return null;
            progress=progress with {Steps=progress.Steps.Append(step.Step).ToArray()};
        }
        return progress;
    }

    private void RememberEarlyOpeningSuffix(CombatState room)
    {
        if(openingAnswerUnverified || openingMenuActions.Count==0 || openingMenuPlan is not {} plan ||
            openingMenuDisplay is not {} display ||
            !openingMenuAnswers.All(answer=>display.Menus.Any(answer.Matches)) ||
            OpeningGraph(plan) is not {} graph || OpeningProgress(room,graph) is not {} progress)return;
        var seed=display.Archive?.Seed;
        if(seed==null && display.Route is {} route)seed=SeedRoute.FromLine(route.Origin,route.Line);
        if(seed is not {Terminal:true} || progress.Steps.Length==0 ||
            progress.Steps.Any(step=>(uint)step>=(uint)seed.Steps.Length))return;
        var played=progress.Steps.ToHashSet();
        var actions=seed.Steps.Select((step,index)=>(step,index)).Where(item=>!played.Contains(item.index)).ToArray();
        if(actions.Length==0)return;
        var steps=actions.Select(action=>action.step).ToArray();
        int closer=Array.FindIndex(seed.Steps,step=>step.Turn?.StartsPlayerPhase==true);
        if(closer>=0 && played.Contains(closer))
        {
            int remainingCloser=Array.FindLastIndex(actions,action=>action.index<closer && action.step.Id=="end");
            if(remainingCloser<0)return;
            steps[remainingCloser]=steps[remainingCloser] with {Turn=seed.Steps[closer].Turn,Recipe=null};
        }
        openingChoiceLiveSeed=seed with {Steps=steps};
        TraceRoute(room,"opening_choice_suffix_ready",new {played=progress.Steps.Length,steps=steps.Length,seed.Won});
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

    private PendingHand? nativeSelection;
    private long selectionChangedAt;
    private HudFrame WithNativeChoices(CombatState room,HudFrame current)
    {
        if(current.Hidden || !current.Live || current.RouteDiverged || current.SearchError!=null ||
            current.State is "主机已关闭广播" or "等待房主共享" || !FollowingHost && NativeBridge.Failed)
            return current;
        if(current.Plan!=null)
        {
            if(current.BattleCue!=null && !current.LiveSettling)nativeSelection=null;
            return current;
        }
        if(!FollowingHost && NativeBridge.Owns(room)){
            foreach(var pendingMove in nativeChoices.Values){
                if(pendingMove.AnsweredMenus.Count!=0 ||
                   NativeBridge.PendingBranch(room,pendingMove.Action) is not
                   {BattleCue:{Offers:{Length:>0} answers} active,Plan:{Moves:[{Picks:{} choices},..]}} branch ||
                   choices.Length!=answers.Length || active.Player!=pendingMove.Action.OwnerId)continue;
                if(!ReferenceEquals(pendingMove.NativeRoute,branch)){
                    pendingMove.NativeRoute=branch;
                    pendingMove.NativeCue=active;
                    pendingMove.NativePicks=choices;
                    nativeSelection=pendingMove;
                    selectionChangedAt=Environment.TickCount64;
                }
                break;
            }
        }
        var menu=NativePrompts(room);
        if(menu!=null)current=current with {PotionMenu=menu};
        if(nativeSelection is not {NativeCue:{} cue,NativeRoute:{Plan:{Moves:[var first,..]} plan} prior} pending ||
            prior.Round!=RouteTurnClock.Current(room) || plan.Start!=RouteTurnClock.Current(room))return current;
        // Keep the same step identity through the animation, successive menus
        // and the short interval before the verified suffix arrives.
        int i=pending.AnsweredMenus.Count;
        bool choosing=i<pending.NativePicks.Length;
        if(menu==null)
        {
            if(System.Environment.TickCount64-selectionChangedAt>2000)return current;
            if(choosing)
            {
                var seat=pending.NativePicks[i].Seat-1;
                if((uint)seat>=(uint)plan.Party.Length)return current;
                menu=new(RouteTurnClock.Current(room),plan.Party,[new(cue.Player,plan.Party[seat].Id,first.Potion,
                    cue.Slot,null,false,true,CardId:first.Card?.Id,QueuedPicks:pending.NativePicks[i..])]);
            }
        }
        if(menu!=null && (menu.Prompts.Length!=1 || !menu.Prompts[0].Matches(first,plan.Party)))return current;
        return current with {Plan=plan,Graphs=prior.Graphs,PotionMenu=menu,
            Realtime=choosing&&prior.Realtime!=null?prior.Realtime:current.Realtime,
            Executed=new(RouteTurnClock.Current(room),[0],choosing?[0]:null),LiveHold=LiveRouteHold.Settling,
            LiveSettling=true,BattleCue=null};
    }

    private HudPotionMenu? NativePrompts(CombatState room)
    {
        if(nativeChoices.Count==0)return null;
        var prompts=new List<HudPotionPrompt>();
        foreach(var (key,pending) in nativeChoices)
        {
            if(pending.NativeCue is not {Offers:{} offers} cue)continue;
            int i=pending.ObservedMenus.IndexOf(key);
            if((uint)i>=(uint)offers.Length)continue;
            var pick=pending.NativePicks[i];
            if(room.Players.ElementAtOrDefault(pick.Seat-1)?.NetId!=key.Owner)continue;
            var potion=cue.Kind==HudMoveKind.Potion;
            prompts.Add(new(cue.Player,key.Owner,potion?new HudName("potions",cue.SourceId+".title"):null,
                cue.Slot,pick.Cards,false,true,CardId:potion?null:cue.SourceId,NativeChoiceId:key.Choice,
                FollowingPicks:pending.NativePicks.Skip(i+1).ToArray(),NativeOffer:offers[i]));
        }
        return prompts.Count==0?null:new(RouteTurnClock.Current(room),room.Players.Select((p,i)=>
            new HudSeat(p.NetId,$"P{i+1}",p.Character.Id.Entry,null,null,false,false,null)).ToArray(),prompts.ToArray());
    }

    private void BindNativePrompts(CombatState room,ulong local)
    {
        if(hudFrame==null || hudFrame.Hidden || nativeChoices.Count==0 && openingMenuIds.Count==0)return;
        var menu=hudFrame.PotionMenu;
        if(menu==null || !menu.Prompts.Any(p=>p.NativeOffer!=null))menu=NativePrompts(room);
        if(menu==null || !menu.Prompts.Any(p=>p.NativeOffer!=null))return;
        var actor=room.Players.First(p=>p.NetId==local);
        var prompts=menu.Prompts.Select(p=>{
            if(p.Chooser!=local || p.NativeOffer is not {} offer)return p;
            var choice=p.BeforeCombatActions && openingMenuIds.Any(x=>x.Key.Owner==local && x.Value=="StartTurn")
                ? NativeAutoMenu.NativeContract(actor,"StartTurn",offer)
                : p.NativeChoiceId is uint id && nativeChoices.TryGetValue((local,id),out var pending) &&
                pending.Action.OwnerId==p.Actor ? NativeAutoMenu.NativeContract(actor,p.CardId??p.Potion?.Key??"",offer):null;
            return p with {Contract=choice,Cards=choice==null?null:ChoiceCards(choice,live:true)};
        }).ToArray();
        hudFrame=hudFrame with {PotionMenu=menu with {Prompts=prompts}};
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
            // Keep the same action in the list before, between and after its menus.
            // An empty suffix still masks the parent until its action finishes.
            bool inline=action is PlayCardAction or UsePotionAction;
            void Queue(ulong owner,int seat,bool mismatch=false)
            {
                int done=pending.AnsweredMenus.Count(k=>k.Owner==owner);
                var planned=pending.Sequence.Where(c=>c.Owner==owner && c.Options is {Count:>0})
                    .Skip(done).Select(c=>HudPick.From(seat,c)).ToArray();
                if(planned.Length==0 && done==0)
                    planned=pending.PresentedPicks?.Where(p=>p.Seat==seat).ToArray()??Array.Empty<HudPick>();
                if(planned.Length==0 && done==0 && !mismatch)return;
                prompts.Add(new(action.OwnerId,owner,potionName,potion==null?-1:checked((int)potion.PotionIndex),
                    null,false,true,CardId:(action as PlayCardAction)?.CardModelId.Entry,
                    QueuedPicks:mismatch || rejectedRouteChoices.Contains(action)?Array.Empty<HudPick>():planned));
            }
            if(inline && (pending.HasChoiceSequence || pending.AnsweredMenus.Count>0))
                for(int i=0;i<room.Players.Count;i++)
                {
                    ulong owner=room.Players[i].NetId;
                    if(!active.Any(k=>k.Owner==owner))Queue(owner,i+1);
                }
            foreach(var menu in active)
            {
                var remaining=pending.Remaining(menu).ToArray();
                var choice=remaining.FirstOrDefault();
                if(choice!=null && !NativeAutoMenu.MatchesVisibleOffer(choice))choice=null;
                if(inline && choice==null)
                {
                    // The ID can be reserved before the grid is mounted. Never
                    // issue a highlight or autopick for an unverified offer.
                    Queue(menu.Owner,room.Players.ToList().FindIndex(p=>p.NetId==menu.Owner)+1,
                        NativeAutoMenu.Current()!=null);
                    continue;
                }
                if(choice==null && potionName==null && action is not PlayCardAction)continue;
                // Only the first choice is actionable. Keep the rest of this player's
                // sequence visible until the corresponding native menus are answered.
                HudPick[]? following=null;
                if(choice!=null && remaining.Length>1)
                {
                    int seat=room.Players.ToList().FindIndex(p=>p.NetId==menu.Owner)+1;
                    following=remaining.Skip(1).Select(pick=>HudPick.From(seat,pick)).ToArray();
                }
                prompts.Add(new(action.OwnerId,menu.Owner,potionName,potion==null?-1:checked((int)potion.PotionIndex),
                    choice==null?null:ChoiceCards(choice,live:true),HudPick.IsDiscard(choice),
                    potion?.State==GameActionState.Finished || action is PlayCardAction && ReferenceEquals(routeInputInFlight,action),
                    choice,(action as PlayCardAction)?.CardModelId.Entry,
                    choice==null?null:ChoiceLayout.For(choice),NativeChoiceId:menu.Id,FollowingPicks:following));
            }
        }
        if(openingMenuDisplay?.Menus is {} opening)
            foreach(var choice in opening)
            {
                if(!openingMenuIds.Any(menu=>menu.Key.Owner==choice.Owner && menu.Value==OpeningChoiceProbe.ChoiceSource(choice)) ||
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
        nativeSelection=null;
        foreach(var (hook,pending) in potionHooks)
        {
            hook.AfterFinished-=FinishPotionHook;
            hook.BeforeCancelled-=FinishPotionHook;
            pending.Probe?.Cancel();
        }
        potionHooks.Clear();
        foreach(var pending in nativeChoices.Values.Distinct())pending.Probe?.Cancel();
        turnStartPending?.Probe?.Cancel();
        liveAdvisor?.ClearRoundAdvance();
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
