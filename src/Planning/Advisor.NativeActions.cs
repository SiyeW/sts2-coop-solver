using System.Linq;
using System.Collections.Generic;
using CoopBots.Kernel;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Actions;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using System.Threading.Tasks;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Nodes.Combat;

namespace CoopSolver;
internal sealed partial class Advisor
{
    internal sealed record Played(ulong Seat,string Kind,string Id,uint? Target,int Slot,CardModel? Physical,CardCopy? Copy=null)
    {
        internal InteractiveSearch.Line? ConfirmedMenu {get;init;}
        internal bool FollowedShownGuide {get;init;}

        internal bool Matches(KernelTeamSearch.Action expected,KernelSession? origin)
        {
            if(expected.Player.NetId!=Seat || expected.Target?.CombatId!=Target)return false;
            // Matching inputs can propose a suffix; the new root must replay it before confirmation.
            if(Kind=="end")return expected.EndTurn;
            if(Kind=="potion")return expected.Potion is {} bottle && bottle.Id.Entry==Id && origin!=null && CapturedBelt.Slot(origin,bottle)==Slot;
            if(expected.Card?.Id.Entry!=Id)return false;
            if(Copy!=null && expected.CardStateKey==Copy.Key)return true;
            // Both sides of this comparison use the same frozen board. A native card
            // key can differ from its simulated snapshot even for the exact physical card.
            if(Physical!=null && origin!=null && origin.Hand(expected.Player).Contains(Physical) &&
                origin.Hand(expected.Player).Contains(expected.Card!))
                return origin.CardStateKey(Physical)==origin.CardStateKey(expected.Card!) &&
                    (ReferenceEquals(Physical,expected.Card) || origin.CardStateKey(Physical)==expected.CardStateKey);
            return Copy==null && origin!=null && origin.Hand(expected.Player).Where(c=>c.Id.Entry==Id)
                .Select(origin.CardStateKey).Distinct().SequenceEqual(new[]{expected.CardStateKey});
        }
    }
    private readonly List<Played> completedInputs=new();
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<GameAction,InteractiveSearch.Line> confirmedMenus=new();
    private sealed record PresentedRoute(HudPlan Plan,KernelSession Origin,HudExecuted Progress,
        InteractiveSearch.Line? Line=null,RouteGraphBook.VerifiedRound? Proof=null);
    private PresentedRoute? presentedRoute,startingRoute;
    private GameAction? routeInputInFlight;
    private readonly HashSet<GameAction> rejectedRouteChoices=new();

    private static bool CompletesRound(PresentedRoute? route)=>
        route is {Proof:{} proof} && proof.Entry.Round.Transition.HasValue &&
        route.Progress.Steps.Length==proof.View.Actions.Length;

    private PresentedRoute? CompletedRoundFor(int nextRound)=>
        (owner??this).presentedRoute is {} progress && progress.Progress.Round+1==nextRound &&
        CompletesRound(progress)?progress:null;

    private void ClearRouteCarry()
    {
        startingRoute=presentedRoute=null;
        startingSharedProgress=sharedProgress=null;
        sharedPresentation=null;
    }

    private void ObservePresentedStep(Played input)
    {
        if(FollowingHost){ObserveSharedStep(input);return;}
        presentedRoute=MatchPresentedStep(input);
    }

    private PresentedRoute? MatchPresentedStep(Played input)
    {
        var prior=presentedRoute;
        bool readiness=input.Kind is "end" or "undo";
        if(!readiness && input.Kind is not ("card" or "potion"))return null;
        var advisor=sharedOpening?this:liveAdvisor!;
        if(advisor.root is not {} origin)return null;
        var potion=ReferenceEquals(advisor.potionRoot,origin)?advisor.displayedPotion:null;
        var chosen=potion?.Result??advisor.savedResult;
        int[] Used(HudPlan plan,KernelSession root)=>ReferenceEquals(prior?.Plan,plan) && ReferenceEquals(prior.Origin,root)
            ?prior.Progress.Steps:System.Array.Empty<int>();
        PresentedRoute? Match(HudPlan plan,KernelSession root,InteractiveSearch.Line line,RouteGraphBook.VerifiedRound proof)
        {
            if(proof.Entry is not {Graph.Verified:true,Round.Start:0})return null;
            int[] used=Used(plan,root);
            if(readiness)
            {
                int seat=System.Array.FindIndex(proof.View.Party,p=>p.Id==input.Seat);
                if(seat<0 || SharedReadyProgress(proof.View,new(root.TurnNumber,used),seat,input.Kind=="undo") is not {} ready)
                    return null;
                return new(plan,root,ready,line,proof);
            }
            return ConsumeOrder(line,proof,used,new[]{input},root) is {} consumed
                ?new(plan,root,new(root.TurnNumber,consumed),line,proof):null;
        }
        // Exact order needs no dependency certificate. Never treat this progress as
        // proof that any other permutation is legal.
        if(serialView && hudFrame is {Live:true,Plan:{Party.Length:>1} serialPlan} &&
            serialPlan.Start==origin.TurnNumber && ReferenceEquals(chosen?.Hud,serialPlan) &&
            (potion?.Line??advisor.shownLine) is {} serialLine)
        {
            var used=Used(serialPlan,origin);
            if(used.Where((value,index)=>value!=index).Any())return null;
            if(input.Kind=="undo")
            {
                if(used.Length==0 || serialLine.Steps.ElementAtOrDefault(used[^1]) is not {EndTurn:true} end ||
                    end.Player.NetId!=input.Seat)return null;
                return new(serialPlan,origin,new(origin.TurnNumber,used[..^1]),serialLine);
            }
            if(serialLine.Steps.ElementAtOrDefault(used.Length) is {} expected && input.Matches(expected,origin))
                return new(serialPlan,origin,new(origin.TurnNumber,used.Append(used.Length).ToArray()),serialLine);
            return null;
        }
        if(hudFrame is {Live:true,Plan:{} visible} visibleFrame &&
            VerifiedSharedGraph(visibleFrame,origin.TurnNumber) is {} visibleGraph &&
            dependencyGraphs.PublishedRound(visible,origin,visibleGraph) is {} published &&
            Match(visible,origin,published.Line,published.Proof) is {} visibleMatch)return visibleMatch;

        // A replacement line is visible before its dependency graph finishes.
        // The exact first move already fixes all its picks. Do not bind it to
        // an older graph for the same card with a different discard.
        if(!readiness && hudFrame is {Live:true,Hidden:false,LiveHold:LiveRouteHold.None,RouteDiverged:false,
                Plan:{} headPlan} frame && headPlan.Start==origin.TurnNumber &&
            frame.Executed?.Steps is not {Length:>0} && Used(headPlan,origin).Length==0 &&
            dependencyGraphs.LineAtRoot(headPlan,origin) is {Ending.Verified:true,Steps:[var first,..]} exact &&
            input.Matches(first,origin))
            return new(headPlan,origin,new(origin.TurnNumber,[0]),exact);

        if(chosen?.Hud is {} plan && (potion?.Line??advisor.shownLine) is {} current &&
            dependencyGraphs.TryGet(plan,origin,current,origin.TurnNumber,out var proof) && proof!=null &&
            Match(plan,origin,current,proof) is {} matched)return matched;
        if(!readiness && chosen?.Hud is {} linear &&
            chosen.Seed?.Steps.ElementAtOrDefault(Used(linear,origin).Length) is {} next &&
            next.Seat==input.Seat && next.Id==input.Id && next.Target==input.Target &&
            (input.Kind=="potion"?next.Slot==input.Slot:next.Slot<0 && input.Copy?.Key==next.Key))
        {
            var used=Used(linear,origin);
            return new(linear,origin,new(origin.TurnNumber,used.Append(used.Length).ToArray()));
        }
        if(ReferenceEquals(advisor.recommendationsRoot,origin))
            for(int i=advisor.displayedRounds.Count-1;i>=0;i--)
            {
                var shown=advisor.displayedRounds[i];
                if(Match(shown.Plan,origin,shown.Line,shown.Proof) is {} displayed)return displayed;
            }

        if(prior is {Line:{} old,Proof:{} retained} && prior.Origin.TurnNumber==origin.TurnNumber &&
            Match(prior.Plan,prior.Origin,old,retained) is {} continuation)return continuation;

        return null;
    }

    private HudExecuted? PresentedSteps(HudPlan? plan)=>(startingRoute??presentedRoute) is {} shown &&
        ReferenceEquals(shown.Plan,plan)?ChoiceAwareProgress(plan,shown.Progress):null;

    private HudExecuted? ChoiceAwareProgress(HudPlan? plan,HudExecuted? progress)
    {
        if(plan==null || progress==null)return progress;
        var pending=PendingChoices.Where(choice=>ReferenceEquals(choice.PresentationPlan,plan) &&
                choice.PresentationStep.HasValue && progress.Steps.Contains(choice.PresentationStep.Value) &&
                (choice.AnsweredMenus.Count<choice.PresentationChoices ||
                 choice.ObservedMenus.Any(menu=>nativeChoices.TryGetValue(menu,out var owner) && ReferenceEquals(owner,choice))))
            .Select(choice=>choice.PresentationStep!.Value).Distinct().ToArray();
        return pending.Length==0?progress:progress with {PendingChoiceSteps=pending};
    }
    // AfterFinished can remove the choice prompt before the executor publishes AfterActionExecuted.
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<PlayCardAction,Played> startedCards=new();
    private Played CapturePlay(PlayCardAction play)
    {
        var card=play.NetCombatCard.ToCardModelOrNull() ?? AccessTools.Field(typeof(PlayCardAction),"_card")?.GetValue(play) as CardModel;
        CardCopy? copy=null;
        if(card?.Owner?.PlayerCombatState?.Hand.Cards is {} hand && hand.Contains(card))
        {
            string key=KernelSession.LiveCardStateKey(card);
            int occurrence=hand.TakeWhile(c=>!ReferenceEquals(c,card)).Count(c=>KernelSession.LiveCardStateKey(c)==key);
            copy=new(key,occurrence);
        }
        return new(play.OwnerId,"card",play.CardModelId.Entry,play.TargetId,-1,card,copy);
    }
    private readonly Dictionary<UsePotionAction,(string Id,uint? Target)> startedPotions=new();
    private static uint? NativePotionTarget(UsePotionAction action,PotionModel? potion)=>
        action.TargetId??(potion?.TargetType.IsSingleTarget()==true?potion.Owner.Creature.CombatId:null);
    private readonly Dictionary<ulong,int> endActionRounds=new();
    private sealed record ReadyCheckpoint(KernelSession Root,OpeningResult Result,InteractiveSearch.Line? Line);
    private readonly Dictionary<ulong,ReadyCheckpoint> beforeReady=new();
    private ActionExecutor? observedExecutor;
    private void WatchNativeInput(CombatState? combat)
    {
        var executor=combat==null ? null : RunManager.Instance.ActionExecutor;
        if(ReferenceEquals(observedExecutor,executor))return;
        if(observedExecutor!=null)
        {
            observedExecutor.BeforeActionExecuted-=OnNativeBegin;
            observedExecutor.AfterActionExecuted-=OnNativeAction;
        }
        if(observedChoiceSync!=null)observedChoiceSync.PlayerChoiceReceived-=OnNativeChoiceReceived;
        observedChoiceSync=combat==null?null:RunManager.Instance.PlayerChoiceSynchronizer;
        if(observedChoiceSync!=null)observedChoiceSync.PlayerChoiceReceived+=OnNativeChoiceReceived;
        ResetNativeChoices();startedPotions.Clear();observedExecutor=executor;liveAdvisor!.completedInputs.Clear();
        if(executor!=null)
        {
            executor.BeforeActionExecuted+=OnNativeBegin;
            executor.AfterActionExecuted+=OnNativeAction;
        }
    }
    private void ResetNativeChoices()
    {
        foreach(var (action,pending) in openChoices)
        {
            action.BeforePausedForPlayerChoice-=OnChoiceWaiting;
            action.AfterFinished-=FinishChoice;
            action.BeforeCancelled-=FinishChoice;
            pending.Probe?.Cancel();
        }
        openChoices.Clear();
        routeInputInFlight=null;rejectedRouteChoices.Clear();
        ClearNativeChoices();
        nextHud=0;
    }
    private sealed class PendingHand(GameAction action,KernelSession? root,Move? move,KernelChoice[] choices)
    {
        internal GameAction Action=action;
        internal HudBattleCue? NativeCue;
        internal HudFrame? NativeRoute;
        internal HudPick[] NativePicks=[];
        internal int LossAtStart;
        internal KernelSession? Root=root;
        internal Move? Move=move;
        internal KernelChoice[] Choices=choices;
        internal PackedGameplaySearch.Input? Compact;
        internal string? CompactError;
        internal readonly SimulationMeter MenuMeter=new();
        internal HandChoiceProbe? Probe;
        internal bool CheckingForecast;
        internal InteractiveSearch.Line? LastMenuLine;
        internal PotionRoute<DisplayedPotion>[] PotionRows=System.Array.Empty<PotionRoute<DisplayedPotion>>();
        internal object? LastOptions;
        private readonly Dictionary<(ulong Owner,int Ordinal,bool End),
            (NativeAutoMenu.Offer Offer,NativeAutoMenu.ConfirmedAnswer? Answer)> observedMenus=new();
        internal BattleExchange? Battle;
        internal BattleExchange.Position? Before;
        internal void UpdateProbe(bool enabled,SearchMemoryBudget memory)
        {
            if(enabled && Probe==null && Root!=null && Move!=null)
            {
                Before=Battle?.Current(SlCache.Witness(Root));
                var known=observedMenus.ToArray();
                if(System.Environment.GetEnvironmentVariable("COOP_BATCH_EVENTS")!=null)
                    RouteTrace.Write("menu_search_root",new {
                        move=Move.Key,Move.Seat,Move.Slot,Move.Target,compact=Compact!=null,CompactError,inherited=Inherited!=null,PresentationStep,
                        menus=known.Select(x=>new {x.Key.Owner,x.Key.Ordinal,x.Key.End,slots=x.Value.Answer?.Slots,x.Value.Offer.Min,x.Value.Offer.Max,x.Value.Offer.Options}).ToArray()
                    });
                Probe=new(Root,Move,MenuMeter,memory,Compact,CompactError,
                    known.Length==0?null:choices=>MatchesObservedMenus(known,choices),Battle,Before,Rendered);
            }
            else Probe?.SetPaused(!enabled);
        }
        internal InteractiveSearch.Line? Rendered;
        internal HudPlan? Display;
        internal (InteractiveSearch.Line Line,HudPlan Plan)? Inherited;
        internal HudPlan? PresentationPlan;
        internal int? PresentationStep;
        internal int PresentationChoices;
        internal HudPick[]? PresentedPicks;
        internal readonly HashSet<(ulong Owner,uint Id)> AnsweredMenus=new();
        internal bool Waiting;
        internal PotionModel? Potion;
        internal readonly List<(ulong Owner,uint Id)> ObservedMenus=new();
        internal readonly HashSet<(ulong Owner,uint Id)> EndMenus=new();
        internal Played? CompletedInput;
        internal InteractiveSearch.Line? MatchingMenuRoute;
        internal readonly HashSet<(ulong Owner,uint Id)> MatchingMenuReceipts=new();
        internal bool Accepts(IEnumerable<KernelChoice> choices)=>MatchesObservedMenus(observedMenus,choices);

        private static bool MatchesObservedMenus(
            IEnumerable<KeyValuePair<(ulong Owner,int Ordinal,bool End),
                (NativeAutoMenu.Offer Offer,NativeAutoMenu.ConfirmedAnswer? Answer)>> observed,
            IEnumerable<KernelChoice> choices)=>observed.All(menu=>
            choices.Where(choice=>choice.Owner==menu.Key.Owner && IsEndChoice(choice)==menu.Key.End &&
                choice.Options is {Count:>0}).ElementAtOrDefault(menu.Key.Ordinal) is {} match
            && (menu.Value.Answer?.Matches(match) ?? menu.Value.Offer.Matches(match)));

        private (ulong Owner,int Ordinal,bool End) MenuPosition((ulong Owner,uint Id) key)
        {
            bool end=EndMenus.Contains(key);
            int ordinal=ObservedMenus.TakeWhile(opened=>opened!=key).Count(opened=>
                opened.Owner==key.Owner && EndMenus.Contains(opened)==end);
            return (key.Owner,ordinal,end);
        }

        internal void ObserveOffer((ulong Owner,uint Id) key,NativeAutoMenu.Offer offer)
        {
            var menu=MenuPosition(key);
            if(observedMenus.TryGetValue(menu,out var old) && (old.Answer!=null || old.Offer.Same(offer)))return;
            bool firstForecast=Action is EndPlayerTurnAction && observedMenus.Count==0 && Probe!=null;
            observedMenus[menu]=(offer,null);
            RefreshMenuSearch(firstForecast);
        }

        internal NativeAutoMenu.ConfirmedAnswer? ReadAnswer((ulong Owner,uint Id) key,NetPlayerChoiceResult result) =>
            observedMenus.TryGetValue(MenuPosition(key),out var known)?NativeAutoMenu.ReadAnswer(known.Offer,result):null;

        internal void ConfirmOffer((ulong Owner,uint Id) key,NativeAutoMenu.ConfirmedAnswer answer)
        {
            observedMenus[MenuPosition(key)]=(answer.Offered,answer);
            RefreshMenuSearch();
        }

        internal void RefreshMenuSearch(bool keepForecast=false)
        {
            CheckingForecast=keepForecast;
            if(!keepForecast){Probe?.Cancel();Probe=null;}
            PotionRows=System.Array.Empty<PotionRoute<DisplayedPotion>>();LastOptions=null;
            if(!Accepts(Choices))Choices=System.Array.Empty<KernelChoice>();
            if(Choices.Length==0)Inherited=null;
            if(!Accepts(ActiveRecommendations))ActiveRecommendations=System.Array.Empty<KernelChoice>();
            if(Rendered!=null && !Accepts(HandChoiceProbe.FirstChoices(Rendered)))
            {Rendered=null;Display=Inherited?.Plan;}
            if(Rendered==null && Choices.Length==0)Display=null;
        }

        internal bool KeepsBetterRoute(InteractiveSearch.Line? candidate)
        {
            var kept=Rendered??Inherited?.Line;
            if(Display==null || kept?.Ending is not {Verified:true})return false;
            if(candidate?.Ending is not {Verified:true})return true;
            int order=RouteComparison.CompareRecommendedLines(candidate,kept);
            return order<0 || order==0 && SearchCapacity.KeepEqualRecommendations;
        }
        internal KernelChoice[] ActiveRecommendations=System.Array.Empty<KernelChoice>();
        internal bool HasChoiceSequence=>PresentationChoices>0 || Choices.Length>0;
        internal KernelChoice[] Sequence=>Waiting?ActiveRecommendations:Choices;
        internal IEnumerable<KernelChoice> Remaining((ulong Owner,uint Id) key)
        {
            var position=MenuPosition(key);
            return Sequence.Where(c=>c.Owner==position.Owner && IsEndChoice(c)==position.End &&
                c.Options is {Count:>0}).Skip(position.Ordinal);
        }
    }
    private readonly Dictionary<GameAction,PendingHand> openChoices=new();
    private IEnumerable<PendingHand> PendingChoices=>
        openChoices.Values.Concat(nativeChoices.Values.Where(pending=>pending.Potion!=null)).Concat(potionHooks.Values)
            .Concat(turnStartPending==null?System.Array.Empty<PendingHand>():new[]{turnStartPending}).Distinct();
    private IEnumerable<PendingHand> WaitingChoices=>PendingChoices.Where(s=>s.Waiting);
    private bool SelectingHand=>WaitingChoices.Any() || NativeAutoMenu.SelectionVisible();
    private void RecordInputGroup(TapeGroup group)
    {
        exchange?.Append(group);
        tapeInputs.Clear();
    }
    private void OnNativeBegin(GameAction action)
    {
        if(action is GenericHookGameAction hook && hook.ChoiceContext?.Source is PotionModel potion &&
            nativeChoices.Values.FirstOrDefault(pending=>ReferenceEquals(pending.Potion,potion)) is {} queued &&
            potionHooks.TryAdd(hook,queued))
        {
            hook.AfterFinished+=FinishPotionHook;
            hook.BeforeCancelled+=FinishPotionHook;
        }
        if(action is EndPlayerTurnAction end && hudRoom!=null)
        {
            endActionRounds[end.OwnerId]=RouteTurnClock.Current(hudRoom);
            nextHud=0;share?.RefreshGraph();
        }
        else if(action is UndoEndPlayerTurnAction undo)
        {liveAdvisor?.ClearRoundAdvance();endActionRounds.Remove(undo.OwnerId);nextHud=0;share?.RefreshGraph();}

        // This observer runs inside the game's ActionExecutor. An optional
        // preview failing must not interrupt the actual multiplayer action.
        if(playback!=null && action is PlayCardAction or UsePotionAction or EndPlayerTurnAction &&
            !ReferenceEquals(playback.Pending,action))StopPlayback("自动打牌已停止：检测到其他操作");
        try{CaptureNativeBegin(action);}
        catch(System.Exception e) when(e is not System.OutOfMemoryException)
        {Godot.GD.PrintErr("[CoopSolver] Pre-action observation: "+e);}
    }
    private void CaptureNativeBegin(GameAction action)
    {
        if(action is not (PlayCardAction or UsePotionAction or EndPlayerTurnAction or UndoEndPlayerTurnAction))return;
        turnOpeningRound=0;
        bool resuming=openChoices.ContainsKey(action);
        // Completing the opening choice itself advances NextActionId. Only
        // a new combat input invalidates the accepted post-choice plan.
        if(!resuming){guestOpeningAnswer=null;openingDeparture=null;}
        if(!resuming)nativeSelection=null;
        if(resuming && ReferenceEquals(routeInputInFlight,action))return;
        routeInputInFlight=action;
        var room=CombatManager.Instance.DebugOnlyGetState();
        if(!resuming && openingMenuIds.Count!=0 && ReferenceEquals(openingMenuRoom,room))
            openingMenuActionInFlight=action;
        if(!resuming && action is not UndoEndPlayerTurnAction)
            CaptureQueuedTurnEntry(room);
        var played=action switch
        {
            PlayCardAction play=>startedCards.GetValue(play,CapturePlay),
            UsePotionAction potion when room?.Players.FirstOrDefault(p=>p.NetId==potion.OwnerId)?
                .GetPotionAtSlotIndex(checked((int)potion.PotionIndex)) is {} bottle=>
                new Played(potion.OwnerId,"potion",bottle.Id.Entry,NativePotionTarget(potion,bottle),checked((int)potion.PotionIndex),null),
            UsePotionAction potion when startedPotions.TryGetValue(potion,out var used)=>
                new Played(potion.OwnerId,"potion",used.Id,used.Target,checked((int)potion.PotionIndex),null),
            EndPlayerTurnAction end=>new Played(end.OwnerId,"end","",null,-1,null),
            UndoEndPlayerTurnAction undo=>new Played(undo.OwnerId,"undo","",null,-1,null),
            _=>null
        };
        bool usable=played!=null && !rejectedRouteChoices.Contains(action);
        if(!resuming && room!=null && played!=null && FollowingHost)
            RefreshBeforeAction(room,action.Id);
        if(!resuming && room!=null && played!=null)
            TraceRoute(room,"action_start",new {actionId=action.Id,actual=TraceInput(room,played),
                autoPlay=ReferenceEquals(playback?.Pending,action),
                openingRecommendation=ReferenceEquals(room,traceBoard)?tracedOpening?.Id:null,
                liveRecommendation=ReferenceEquals(room,traceBoard)?tracedLive?.Id:null,
                visible=hudFrame is {Hidden:false},viewingLive=hudFrame?.Live});
        startingRoute=usable && !FollowingHost?MatchPresentedStep(played!):null;
        startingSharedProgress=usable && FollowingHost?MatchSharedStep(played!):null;
        try{BeginBattleRecord(action,room,played);}
        catch(System.Exception e) when(e is not System.OutOfMemoryException)
        {Godot.GD.PrintErr("[CoopSolver] Combat record start: "+e);}
        if(startingSharedProgress!=null)sharedCarryAt=System.Environment.TickCount64;
        else if(FollowingHost)sharedProgress=null;
        if(startingRoute==null && !FollowingHost)presentedRoute=null;

        if(resuming || action is UndoEndPlayerTurnAction ||
            action is EndPlayerTurnAction && (room==null || room.Players.Any(p=>p.NetId!=action.OwnerId &&
                p.Creature.IsAlive && !CombatManager.Instance.IsPlayerReadyToEndTurn(p))))return;
        var view=sharedOpening?this:liveAdvisor!;
        var presented=startingRoute;
        var previous=presented?.Line??view.displayedPotion?.Line??view.shownLine;
        int step=presented?.Progress.Steps.LastOrDefault()??0;
        var planned=previous?.Steps.ElementAtOrDefault(step);
        bool same=false;
        var source=sharedOpening?root:(showLive || liveAdvisor?.running==true) && liveAdvisor!.completedInputs.Count==0 ? liveAdvisor.root : null;
        if(searchEnabled && !WaitingChoices.Any() && room is {} priorRoom &&
            (source==null || BoardStamp(priorRoom)!=view.stamp))
            source=CaptureStable(priorRoom);
        Move? move=null;
        if(source!=null)
        {
            int seat=source.Party.ToList().FindIndex(p=>p.NetId==action.OwnerId);
            if(seat>=0 && action is PlayCardAction card)
            {
                var physical=played?.Physical;
                var hand=source.Hand(source.Party[seat]);
                int slot=physical==null ? -1 : hand.ToList().IndexOf(physical);
                if(slot<0 && played?.Copy is {} copy)
                    slot=Enumerable.Range(0,hand.Count).Where(i=>source.CardStateKey(hand[i])==copy.Key)
                        .Skip(copy.Occurrence).FirstOrDefault(-1);
                if(slot<0 && hand.Count(c=>c.Id==card.CardModelId)==1)slot=hand.ToList().FindIndex(c=>c.Id==card.CardModelId);
                if(slot>=0)move=new(seat,MoveKind.Card,slot,source.CardStateKey(hand[slot]),card.TargetId);
                same=slot>=0 && planned!=null && played?.Matches(planned,source)==true;
            }
            else if(seat>=0 && action is UsePotionAction use && CapturedBelt.At(source,source.Party[seat],checked((int)use.PotionIndex)) is {} potion && (KernelSession.CanModelPotion(potion) || KernelSession.SupportsPotionSelection(potion)))
            {
                var target=NativePotionTarget(use,potion);
                move=new(seat,MoveKind.Potion,(int)use.PotionIndex,potion.Id.Entry,target);
                same=planned?.Player.NetId==action.OwnerId && planned.Potion==potion && planned.Target?.CombatId==target;
            }
            else if(seat>=0 && action is EndPlayerTurnAction)
            {
                move=new(seat,MoveKind.End,-1,"",null);
                same=planned?.EndTurn==true && planned.Player.NetId==action.OwnerId;
            }
        }
        PotionModel? nativePotion=null;
        if(action is UsePotionAction bottleAction)
        {
            var native=CombatManager.Instance.DebugOnlyGetState()?.Players.FirstOrDefault(p=>p.NetId==bottleAction.OwnerId);
            nativePotion=native?.GetPotionAtSlotIndex(checked((int)bottleAction.PotionIndex));
            var id=move?.Key??nativePotion?.Id.Entry;
            if(id!=null)startedPotions[bottleAction]=(id,move?.Target??NativePotionTarget(bottleAction,nativePotion));
        }
        // MatchPresentedStep has already checked the player, physical action,
        // target and dependency edges. Capturing a new board while the menu
        // opens must not discard that verified continuation. Only a first
        // step from the same root can seed the new search directly.
        bool sameRoot=same && ReferenceEquals(source,view.root);
        bool carry=sameRoot || presented is {Line:not null} &&
            (presented.Proof!=null || presented.Progress.Steps is [0] && ReferenceEquals(presented.Origin,view.root)) && planned!=null &&
            planned.Player.NetId==action.OwnerId && played?.Matches(planned,presented.Origin)==true;
        var pending=new PendingHand(action,source,move,carry?HandChoiceProbe.Choices(planned):System.Array.Empty<KernelChoice>());
        if(!FollowingHost && searchEnabled && SearchCapacity.OpeningPercent<100 && source!=null && move!=null && room!=null)
        {
            pending.Compact=ReferenceEquals(source,view.root)?view.engine?.InputFor(source):null;
            pending.Compact??=PackedGameplaySearch.Capture(room,source,previous,memory:Memory,battle:packedBattle,
                onUnavailable:error=>pending.CompactError=error);
            if(pending.Compact?.Battle is {} retained)packedBattle=retained;
        }
        pending.Potion=nativePotion;
        bool MatchesMenu(HudFrame? candidate)=>candidate is {Hidden:false,Live:true,BattleCue:{Offers:{Length:>0} offers} cue,Plan:{Moves:[{Picks:{} picks},..]}} &&
            played!=null && cue.Player==played.Seat && cue.SourceId==played.Id && cue.TargetId==played.Target &&
            offers.Length==picks.Length && (cue.Kind switch {
                HudMoveKind.Card=>played.Kind=="card" && played.Copy!=null &&
                    cue.CardDigest==HudGraphAction.DigestCardState(played.Copy.Key) && cue.Occurrence==played.Copy.Occurrence,
                HudMoveKind.Potion=>played.Kind=="potion" && cue.Slot==played.Slot,
                _=>false
            });
        // Record the departure against the current plan above. Recover only
        // the choice for the action actually submitted, not its old verdict.
        var guide=MatchesMenu(hudFrame)?hudFrame:
            !FollowingHost && usable && room!=null && hudFrame is {Hidden:false,Live:true}
                ?NativeBridge.PriorMenu(room,action,MatchesMenu):null;
        if(guide is {BattleCue:{} cue,Plan:{Moves:[{Picks:{} picks},..]}})
        {
            pending.NativeCue=cue;
            pending.NativePicks=picks;
            pending.NativeRoute=guide;
            nativeSelection=pending;
            selectionChangedAt=System.Environment.TickCount64;
        }
        pending.Battle=exchange;
        if(carry && previous?.Ending is {Verified:true} &&
            (presented?.Plan??view.displayedPotion?.Result.Hud??view.savedResult?.Hud) is {} current && pending.Choices.Length>0)
        {
            pending.Inherited=(previous,current);
            pending.Rendered=sameRoot && step==0?previous:null;pending.Display=current;
        }
        var progress=presented?.Progress??startingSharedProgress;
        var plan=presented?.Plan??sharedPresentation?.Plan;
        if(progress?.Steps.LastOrDefault(-1) is int started && started>=0 && plan!=null)
        {
            var graph=presented?.Proof?.View??VerifiedSharedGraph(sharedPresentation,progress.Round);
            var actionMove=graph?.Actions.FirstOrDefault(row=>row.Step==started)?.Move??
                (plan.Start==progress.Round?plan.Moves?.ElementAtOrDefault(started):null);
            if(actionMove?.InlinePicks().Count() is int count && count>0)
            {
                pending.PresentationPlan=plan;
                pending.PresentationStep=started;
                pending.PresentationChoices=count;
                pending.PresentedPicks=actionMove.InlinePicks().ToArray();
            }
        }
        if(tapeInputs.Count!=0 && exchange!=null && source!=null && !SelectingHand &&
            CombatManager.Instance.DebugOnlyGetState() is {} before)
        {
            var group=SlCache.CaptureGroup(before,tapeInputs.ToArray());
            if(group.Witness==SlCache.Witness(source))RecordInputGroup(group);
        }
        if(action is EndPlayerTurnAction)
        {
            if(System.Environment.GetEnvironmentVariable("STS2_TRANSFIGURE")=="1")
                Godot.GD.Print($"[ChoiceCheck] end capture round={room?.RoundNumber} seat={action.OwnerId} source={source?.TurnNumber} move={move?.Kind}");
            if(source!=null && move!=null && room!=null)
            {
                pending.LossAtStart=PastLoss(action.OwnerId);
                turnStartPending?.Probe?.Cancel();turnStartPending=pending;turnStartRoom=room;
                if(previous is not {Ending.Verified:true} && view.shownLine is {Ending.Verified:true} verified)
                    previous=verified;
                var nextRoute=previous??view.SearchPresentation?.Preview;
                var playedTail=played is {Kind:"end"} closing?view.SuffixAfterObservedRound(closing,nextRoute):null;
                liveAdvisor!.PrepareRoundAdvance(pending,nextRoute,playedTail);
            }
            else liveAdvisor?.ClearRoundAdvance();
            return;
        }
        openChoices.Add(action,pending);
        if(pending.HasChoiceSequence)
        {battleRecord=null;nextHud=0;}
        action.BeforePausedForPlayerChoice+=OnChoiceWaiting;
        action.AfterFinished+=FinishChoice;
        action.BeforeCancelled+=FinishChoice;
    }
    private void CaptureQueuedTurnEntry(CombatState? room)
    {
        if(FollowingHost || room==null || room.CurrentSide!=CombatSide.Player ||
            RunManager.Instance.ActionQueueSynchronizer.CombatState!=ActionSynchronizerCombatState.PlayPhase)return;
        // The dispatcher is about to execute the first input. The queue can
        // still be nonempty even though the opening board is fully dealt.
        if(!openingChecked && room.RoundNumber==1 && ReferenceEquals(observedBoard,room))
            ObserveOpening(room,stable:true);
        var active=sharedOpening?this:liveAdvisor;
        if(active?.root is not {} previous || !ReferenceEquals(active.board,room) ||
            RouteTurnClock.Current(room)<=previous.TurnNumber)return;

        // The game can start a queued input as soon as the next player
        // phase begins, before the normal update observes the draw.
        // Settle the turn boundary against the pre-input board first.
        if(sharedOpening)SeparateLiveSearch(room);
        var side=liveAdvisor!;
        if(side.CaptureLivePosition(room))side.engine?.Pump(false);
    }

    private void OnChoiceWaiting(GameAction action)
    {
        if(!openChoices.TryGetValue(action,out var s))return;
        OnChoiceWaiting(s);
    }
    private void OnChoiceWaiting(PendingHand s)
    {
        if(s.Waiting)return;
        s.Waiting=true;nextChoicePaint=0;nextHud=0;battleRecord=null;
        s.ActiveRecommendations=(s.Display!=null || s.PresentationPlan!=null?s.Choices:System.Array.Empty<KernelChoice>());
    }
    private long nextChoicePaint;
    private void RefreshChoice()
    {
        if(System.Threading.Volatile.Read(ref restarting)!=0 || !WaitingChoices.Any() ||
            System.Environment.TickCount64<nextChoicePaint)return;
        nextChoicePaint=System.Environment.TickCount64+100;
        foreach(var s in WaitingChoices)
        {
            // The game keeps the action alive until its animation finishes. Once the last
            // receipt arrived, do not search the completed menu again. A chained prompt
            // registers its own native key and resumes with the confirmed prefix.
            if(s.ObservedMenus.Count>0 && !nativeChoices.Values.Any(p=>ReferenceEquals(p,s)) &&
                s.Action is PlayCardAction or UsePotionAction)continue;
            RefreshVisibleOffer(s);
            bool wantProbe=!FollowingHost && searchEnabled && SearchCapacity.OpeningPercent<100 && !manuallyPaused;
            s.UpdateProbe(wantProbe,Memory);
            var answer=s.Probe?.Latest;
            var menuSide=sharedOpening?this:liveAdvisor!;
            var offers=s.Probe?.Options??System.Array.Empty<PotionRoute<InteractiveSearch.Line>>();
            // A forecast has not seen the native offer yet. Check every publication,
            // including potion alternatives, before it can replace a displayed route.
            if(s.CheckingForecast && (answer!=null && !s.Accepts(answer.Choices) ||
                !ReferenceEquals(s.LastOptions,offers) && offers.Any(o=>!s.Accepts(HandChoiceProbe.FirstChoices(o.Value)))))
            {
                s.RefreshMenuSearch();
                s.UpdateProbe(wantProbe,Memory);
                continue;
            }
            if(s.Root!=null && (!ReferenceEquals(s.LastOptions,offers) || !ReferenceEquals(s.LastMenuLine,s.Rendered)) &&
                CombatManager.Instance.DebugOnlyGetState() is {} choiceRoom)
            {
                var previousRows=s.PotionRows;
                var front=new PotionFront<DisplayedPotion>();
                if(s.Rendered is {Ending:{Verified:true}} existingLine && s.Display is {} existingHud)
                {
                    var prior=new OpeningResult(existingLine.Ending,existingLine.Steps.Length,existingLine.Score,existingHud.Steps,existingHud.Result,
                        existingLine.Risks,existingHud,SeedRoute.FromLine(s.Root,existingLine),ResourceScoreVersion:4);
                    front.Offer(PotionCost.From(s.Root,existingLine),new(prior,existingLine),CompareDisplay);
                }
                foreach(var row in offers.Select(o=>{
                    var existing=previousRows.FirstOrDefault(r=>ReferenceEquals(r.Value.Line,o.Value));
                    if(existing!=null)return existing;
                    var v=o.Value;
                    var text=FormatSteps(choiceRoom,v.Steps,s.Root.TurnNumber,s.Root,menuSide.targetNames);
                    var outcome=v.Ending!.Victory?"模拟胜利":"全队倒下";
                    var model=menuSide.MakeHud(v,outcome+"\n"+text,$"{outcome}，当前选牌，发现时搜索 {Compact(v.FoundAt)} 次",s.Root);
                    return new PotionRoute<DisplayedPotion>(o.Cost,new(new OpeningResult(v.Ending,v.Steps.Length,v.Score,model.Steps,model.Result,v.Risks,model,
                        SeedRoute.FromLine(s.Root,v),ResourceScoreVersion:4),v));
                }))front.Offer(row.Cost,row.Value,CompareDisplay);
                s.PotionRows=front.Rows;s.LastOptions=offers;s.LastMenuLine=s.Rendered;
            }
            var preferred=livePotion.Pick(MenuWithPrefix(s.PotionRows));
            if(preferred?.Value.Line is {} chosen && !s.KeepsBetterRoute(chosen) &&
                (answer?.Route?.Ending is not {Verified:true} incoming || chosen.Ending!.Victory && !incoming.Victory ||
                 chosen.Ending!.Victory==incoming.Victory && (livePotion.Manual!=null || RouteComparison.CompareRecommendedLines(chosen,answer.Route)>=0)) && HandChoiceProbe.FirstChoices(chosen) is {Length:>0} picks)
            {
                answer=new(picks.ToArray(),chosen);
                s.Rendered=chosen;s.Display=preferred.Value.Result.Hud;
            }
            if(s.KeepsBetterRoute(answer?.Route))answer=null;
            var choices=answer?.Route?.HasVerifiedRoute==true?answer.Choices:
                s.Rendered?.Ending?.Verified==true?HandChoiceProbe.FirstChoices(s.Rendered):s.Display!=null || s.PresentationPlan!=null?s.Choices:System.Array.Empty<KernelChoice>();
            if(!s.Accepts(choices))choices=System.Array.Empty<KernelChoice>();
            s.ActiveRecommendations=choices;

            if(choices.Length==0)continue;
            var displaySide=sharedOpening?this:liveAdvisor!;
            if(answer?.Route is {HasVerifiedRoute:true} line && !ReferenceEquals(line,s.Rendered) && s.Root!=null &&
                CombatManager.Instance.DebugOnlyGetState() is {} room)
            {
                var text=FormatSteps(room,line.Steps,s.Root.TurnNumber,s.Root,displaySide.targetNames);
                var label=line.Ending==null?"胜负未定":line.Ending.Victory?"模拟胜利":"全队倒下";
                s.Display=displaySide.MakeHud(line,label+"\n"+text,$"{label}，当前选牌，发现时搜索 {Compact(line.FoundAt)} 次",s.Root);
                s.Rendered=line;nextHud=0;
            }
        }
        nextHud=0;
    }
    private void FinishChoice(GameAction action)
    {
        if(!openChoices.Remove(action,out var s))return;
        if(s.Waiting || s.HasChoiceSequence)battleRecord=null;
        action.BeforePausedForPlayerChoice-=OnChoiceWaiting;action.AfterFinished-=FinishChoice;action.BeforeCancelled-=FinishChoice;
        // Cross-player potion choices can outlive the throwing player's action.
        bool branched=s.Potion!=null && action.State==GameActionState.Finished;
        foreach(var key in nativeChoices.Where(p=>ReferenceEquals(p.Value,s) && (!branched || p.Key.Owner==action.OwnerId))
            .Select(p=>p.Key).ToArray())nativeChoices.Remove(key);
        if(!nativeChoices.Values.Contains(s))s.Probe?.Cancel();
        nextChoicePaint=0;
        nextHud=0;share?.RefreshGraph();
    }
    private void OnNativeAction(GameAction action)
    {
        if(action.State.ToString() is "GatheringPlayerChoice" or "ReadyToResumeExecuting")return;
        if(!openChoices.TryGetValue(action,out var input) && action is UsePotionAction)
            input=PendingChoices.FirstOrDefault(pending=>ReferenceEquals(pending.Action,action));
        FinishChoice(action);
        if(action.Exception!=null || action.State==GameActionState.Canceled)
        {
            recordedInputs.Remove(action);
            rejectedRouteChoices.Remove(action);
            if(ReferenceEquals(openingMenuActionInFlight,action))openingMenuActionInFlight=null;
            if(ReferenceEquals(routeInputInFlight,action))
            {startingRoute=null;startingSharedProgress=null;routeInputInFlight=null;nextHud=0;}
            return;
        }
        Played? observed=action switch
        {
            PlayCardAction c=>startedCards.TryGetValue(c,out var before)?before:new(c.OwnerId,"card",c.CardModelId.Entry,c.TargetId,-1,null),
            UsePotionAction p=>startedPotions.TryGetValue(p,out var bottle)?
                new(p.OwnerId,"potion",bottle.Id,bottle.Target,checked((int)p.PotionIndex),null):
                new(p.OwnerId,"potion",input?.Move?.Key??"",input?.Move?.Target??p.TargetId,checked((int)p.PotionIndex),null),
            EndPlayerTurnAction end=>new(end.OwnerId,"end","",null,-1,null),
            UndoEndPlayerTurnAction undo=>new(undo.OwnerId,"undo","",null,-1,null),
            _=>null
        };
        if(action is UsePotionAction finishedPotion)startedPotions.Remove(finishedPotion);
        if(observed!=null)
        {
            if(confirmedMenus.TryGetValue(action,out var confirmed))
            {
                confirmedMenus.Remove(action);
                observed=observed with {ConfirmedMenu=confirmed};
            }
            bool rejected=rejectedRouteChoices.Remove(action);
            if(stoppedAction is {} sent && (rejected || !ReferenceEquals(sent.Action,action) ||
                !ReferenceEquals(sent.Room,hudRoom)))stoppedAction=null;
            var dispatched=ReferenceEquals(playback?.Pending,action)?playback?.Line:stoppedAction?.Line;
            stoppedAction=null;
            observed=observed with {
                FollowedShownGuide=!rejected && recordedInputs.TryGetValue(action,out var record) &&
                    record is {Expected:not null,Followed:true}};
            try{FinishBattleRecord(action,observed,rejected);}
            catch(System.Exception e) when(e is not System.OutOfMemoryException)
            {Godot.GD.PrintErr("[CoopSolver] Combat record action: "+e);}
            try
            {
                if(rejected)ClearRouteCarry();
                else ObservePresentedStep(observed);
            }
            catch(System.Exception e) when(e is not System.OutOfMemoryException)
            {ClearRouteCarry();Godot.GD.PrintErr("[CoopSolver] Route display observation: "+e);}
            if(ReferenceEquals(routeInputInFlight,action))
            {startingRoute=null;startingSharedProgress=null;routeInputInFlight=null;}
            if(ReferenceEquals(openingMenuActionInFlight,action))
            {
                openingMenuActionInFlight=null;
                openingMenuActions.Add(observed);
            }
            nextHud=0;share?.RefreshGraph();
            if(sharedOpening || showLive || liveAdvisor?.running==true || manuallyPaused && SearchCapacity.OpeningPercent<100)
            {
                liveAdvisor!.completedInputs.Add(observed);
                if(input!=null)input.CompletedInput=observed;
            }
            if(exchange!=null || openingMenuRoot!=null && ReferenceEquals(openingMenuRoom,hudRoom))
            {
                int round=observed.Kind=="end"?endActionRounds.GetValueOrDefault(observed.Seat):
                    observed.Kind=="undo" && hudRoom!=null?RouteTurnClock.Current(hudRoom):0;
                var saved=!rejected && dispatched is {Index:>0} auto?
                    auto.Steps.ElementAtOrDefault(auto.Index-1)?.Input:null;
                if(saved==null && input?.Root is {} origin && observed.ConfirmedMenu is {Steps.Length:>0} confirmedLine)
                    saved=SavedStep.From(origin,confirmedLine.Steps[0],confirmedLine.Recipes.FirstOrDefault());
                tapeInputs.Add(new(observed.Seat,observed.Kind,observed.Id,observed.Slot,observed.Target,observed.Copy,round)
                    { MenuStep=saved?.Menus.Any()==true?saved:null });
            }
        }
    }
}
