using System.Collections.Generic;
using System;
using System.IO;
using Environment=System.Environment;
using System.Linq;
using CoopBots.Kernel;
using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Combat.History.Entries;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Runs;

namespace CoopSolver;

internal sealed partial class Advisor
{
    private CombatState? observedBoard;
    private bool openingChecked,waitingForStable;
    private int rootRound;
    private long nextStampCheck;
    internal string? ReplayDirectory {get;set;}
    private bool reuseSavedSearch=true,clearSavedRoutesOnWrite;
    private string? SeedDirectory=>reuseSavedSearch?ReplayDirectory:null;
    private string? openingKey,battleKey;
    private LocalRouteRole routeRole;
    private string? runKey;
    private LocalBattleRoutes? localRoutes;
    private static readonly System.Reflection.FieldInfo? runStart=HarmonyLib.AccessTools.Field(typeof(RunManager),"_startTime");
    private void OpenLocalSlot(CombatState live)
    {
        routeRole=hudNet?.Type switch {
            MegaCrit.Sts2.Core.Multiplayer.Game.NetGameType.Host=>LocalRouteRole.Host,
            MegaCrit.Sts2.Core.Multiplayer.Game.NetGameType.Client=>LocalRouteRole.Guest,_=>LocalRouteRole.Solo};
        var party=string.Join(",",live.Players.Select(p=>$"{p.NetId}/{p.Character.Id.Entry}"));
        battleKey=OpeningArchive.Key(live,$"{runStart?.GetValue(RunManager.Instance)}|{party}");
        var started=runStart?.GetValue(RunManager.Instance);
        runKey=started is long time && time>0?$"v1/{time}/{live.RunState.Rng.StringSeed}/{party}":null;
        try
        {
            var slot=LocalRouteSlots.Last(LocalRouteSlots.FilePath,routeRole);
            localRoutes=slot?.Battle==battleKey?slot:null;
        }
        catch(Exception e) when(e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {RecordArchiveError("本机路线读取失败：",e);}
    }
    private BattleExchange? exchange;
    private sealed record RetainedOpening(string Key,string Witness,BattleExchange Battle,long Visits,
        LocalRouteRole Role,string? BattleKey,OpeningResult? Result,OpeningResult[] Options);
    private RetainedOpening? retainedOpening;
    private SearchMemoryBudget localMemory=new();
    private SearchMemoryBudget Memory=>exchange?.Memory??localMemory;
    private BattleExchange.Position? livePosition;
    private string attempt="";
    private string? openingWitness,capturedWitness;
    private readonly System.Collections.Generic.List<TapeAction> tapeInputs=new();
    private string? archiveError;
    private void RecordArchiveError(string prefix,Exception error)
    {
        string message=prefix+error.Message;
        if(archiveError!=message)Godot.GD.PrintErr("[CoopSolver] "+message);
        archiveError=message;
    }
    private OpeningResult? savedResult;
    private SeedRoute? archivedSeed;
    private SimulationMeter meter=new();

    private static string BoardStamp(CombatState state)=>KernelSession.CaptureLiveStamp(state)+"|ready:"+
        string.Join(",",state.Players.Where(CombatManager.Instance.IsPlayerReadyToEndTurn).Select(p=>p.NetId));

    private void ObserveOpening(CombatState? live,bool stable)
    {
        if(!ReferenceEquals(live,observedBoard))
        {
            frozenOpeningInput=null;rebuildOpeningGraph=false;
            runKey=null;
            CancelArchivedRoute();reuseSavedSearch=true;clearSavedRoutesOnWrite=false;
            if(exchange!=null && openingKey!=null && openingWitness!=null)
                retainedOpening=new(openingKey,openingWitness,exchange,meter.Actions+exchange.ConnectedWork,
                    routeRole,battleKey,VerifiedRestartResult(),PotionSnapshot());
            WatchHealth(live);ClearTree();sharedOpening=false;localMemory=new();
            liveAdvisor?.DropInactiveBattle(live);
            liveAdvisor?.completedInputs.Clear();
            if(packedBattle is {} finished && !ReferenceEquals(finished.Room,live))
            {
                SearchWorkerClient.UpdateMemory(new(finished.BattleId,[],SearchMemoryBudget.ConfiguredLimit,false));
                packedBattle=null;
            }
            observedBoard=live;savedResult=null;archivedSeed=null;openingKey=null;openingChecked=false;battleKey=null;localRoutes=null;exchange=null;openingWitness=null;tapeInputs.Clear();attempt=Guid.NewGuid().ToString("N");
            openingDeferredForLive=triedPressureRelief=null;
            if(live==null)return;
        }
        if(live==null || !stable || openingChecked)return;
        if(battleKey==null)OpenLocalSlot(live);
        if(live.RoundNumber==1 && live.Players.Any(p=>p.Creature.IsAlive &&
            p.PlayerCombatState?.Phase!=PlayerTurnPhase.Play))return;
        openingChecked=true;
        bool openingAlreadyPlayed=live.RoundNumber!=1 || live.Players.Any(CombatManager.Instance.IsPlayerReadyToEndTurn) ||
            CombatManager.Instance.History.Entries.Any(e=>e is PotionUsedEntry ||
                e is CardPlayStartedEntry card && !card.CardPlay.IsAutoPlay);
        var confirmed=confirmedOpeningSetup;
        confirmedOpeningSetup=null;
        if(openingAlreadyPlayed && confirmed is {} setup && ReferenceEquals(setup.Room,live))
        {
            BindObservedOpening(live,setup.Root,setup.Input);
            return;
        }
        if(openingAlreadyPlayed)
        {
            retainedOpening=null;openingKey=null;
            savedResult=localRoutes?.Opening is {Ending:{Verified:true},Seed:{Terminal:true}} archived?archived:null;
            if(savedResult?.Hud is {} plan)
            {
                dependencyGraphs.Restore(plan,savedResult.RoundGraphs);
                board=live;rootRound=plan.Start;openingWitness=localRoutes!.OpeningWitness;
            }
            TraceRoute(live,"opening_capture_missed",new {archived=savedResult!=null});
            nextHud=0;return;
        }
        if(!Capture(live)){root=null;board=null;openingChecked=false;return;}
        string key=OpeningArchive.Key(live,stamp);
        openingWitness=SlCache.Witness(live);
        var retained=retainedOpening;
        if(retained?.Key!=key || retained.Witness!=openingWitness || retained.Role!=routeRole ||
            retained.BattleKey!=battleKey)retained=null;
        retainedOpening=null;
        exchange=new(openingWitness,root!,ReplayDirectory,retained?.Battle);sharedOpening=true;
        if(key!=openingKey){savedResult=null;openingKey=key;}
        try
        {
            var disk=localRoutes?.OpeningWitness==openingWitness?localRoutes.Opening:null;
            if(disk is {ResourceScoreVersion:<3} || disk?.Seed!=null && GoalResult.KindAt(root!)!=CombatGoal.None && disk.Hud?.Goal==null)
            {
                archivedSeed=disk.Seed;
                disk=null;
            }
            // An SL can start while the asynchronous write is still pending.
            // Retain immutable steps only, never replay against the old session.
            var memory=retained?.Result;
            bool useMemory=memory?.CanReplaceOpening(disk)==true;
            TraceRoute(live,"opening_restore",new {witness=openingWitness,
                disk=ArchiveSummary(disk),retained=ArchiveSummary(memory),useMemory});
            if(useMemory)disk=memory;
            if(disk!=null)disk=RefreshArchivedDisplay(disk);
            if(disk?.Ending?.Verified==true && disk.Improves(savedResult,recommending:true))
            {
                savedResult=disk;
                RestorePotionOptions(openingWitness,retained?.Options);
                if(useMemory || retained?.Options.Length>0)QueueRouteArchive(disk,openingWitness,true);
                if(disk.Hud is {} archivedPlan)dependencyGraphs.Restore(archivedPlan,disk.RoundGraphs);
                if(disk.Seed!=null)
                {
                    // A restored solo plan needs the same verified action bindings
                    // as a fresh search for highlights and continuation after a play.
                    var origin=root!;
                    if(origin.Party.Count==1 && disk.Seed.Steps.Any(NeedsArchivedChoiceRepair))
                        archiveChoices=RecoverArchivedChoices(disk,origin).GetEnumerator();
                    else if(disk.Hud!=null)
                        archivedRoute=new(disk,origin,new PausedRoute(origin,null,null,null,null,openingWitness,localSeed:disk.Seed));
                }
            }
        }
        catch(Exception e) when(e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {RecordArchiveError("开局路线读取失败：",e);}
        exchange?.PublishOpening(savedResult?.Seed);
        pendingSuffix=TakeOpeningRoute(live,root!);
        FreezeOpeningInput(live);
        meter=new();
        // TakeOpeningRoute accepts only a verified line with the exact post-menu
        // position and physical cards. Keep that line visible during tree binding.
        if(pendingSuffix is {Ending.Verified:true,Steps.Length:>0} carried)
        {
            RenderLine(carried);
            if(ReferenceEquals(shownLine,carried))
                meter.ObserveInherited(carried.Steps.Length);
        }
        if(retained!=null)
        {
            meter.ObserveInherited(retained.Visits);
            // Retained work predates this battle's fresh meter and its memory samples.
            liveHistory.Record(retained,retained.Visits,null,null);
        }
        nextHud=0;
    }

    private void BindObservedOpening(CombatState live,KernelSession before,PackedGameplaySearch.Input input)
    {
        // Another seat may have played while the opening menu was still open.
        // The live board cannot replace the pre-setup capture in that case.
        var choices=string.Join("|",input.Policy.OpeningMenus!.Select(menu=>
            $"{menu.PlayerSeat}/{menu.SourceId}/{string.Join(",",menu.Options)}/{string.Join(",",menu.Answer!)}"));
        var witness=OpeningArchive.Key(live,SlCache.Witness(before)+"|"+choices);
        SetCapturedRoot(live,before,witness);
        openingWitness=witness;
        openingKey=witness;
        // The ordinary action tape begins after the opening selections.
        // Restore their observed answers before replaying any of its cards.
        exchange=new(witness,ReplayObservedSetup(before,input.Policy.OpeningMenus!),ReplayDirectory);
        sharedOpening=false;
        frozenOpeningInput=(before,input);
        var prior=retainedOpening;
        if(prior?.Witness!=witness || prior.BattleKey!=battleKey || prior.Role!=routeRole)prior=null;
        if(localRoutes?.ForPosition(witness) is {IsPotionRoute:true} saved)
            savedResult=RefreshArchivedDisplay(saved);
        if(prior?.Result is {} held && held.CanReplaceOpening(savedResult))savedResult=RefreshArchivedDisplay(held);
        if(savedResult?.Seed is {} route)
        {
            RestorePotionOptions(witness,prior?.Options);
            exchange.PublishOpening(route);
            archivedRoute=new(savedResult,before,new PausedRoute(before,null,null,null,null,witness,localSeed:route));
        }
        retainedOpening=null;
        meter=new();
        TraceRoute(live,"opening_setup_recovered",new {choices=input.Policy.OpeningMenus!.Length});
        nextHud=0;
    }

    private static KernelSession ReplayObservedSetup(KernelSession before,
        CoopBots.Kernel.ReferenceHot.HotOpeningMenu[] observedMenus)
    {
        var prepared=before.ForkForReplay();
        var pending=observedMenus.ToList();
        var selections=new NativeMenuPlan((_,owner,request,options,min,max)=>
        {
            var source=request.MenuSource??request.SourceId;
            int seat=prepared.Party.ToList().FindIndex(player=>player.NetId==owner?.NetId);
            var menu=pending.SingleOrDefault(entry=>entry.PlayerSeat==seat && entry.SourceId==source);
            var keys=options.Select(card=>CoopBots.Kernel.ReferenceHot.HotImportSupport.FormatLiveChoiceCardKey(card.Preview)).ToArray();
            if(menu?.Answer==null || menu.Minimum!=min || menu.Maximum!=max || !keys.SequenceEqual(menu.Options))
                throw new InvalidOperationException("Observed opening selection does not match the replay: "+source);
            pending.Remove(menu);
            return menu.Answer;
        },record:false);
        try
        {
            using var exact=new ExactMenus(prepared,[],opening:true,guide:selections);
            if(prepared.ForecastOpeningSetup(out _) && pending.Count==0)return prepared;
        }
        catch(InvalidOperationException error)
        {
            RouteTrace.Write("opening_setup_replay_failed",new {reason=error.Message});
        }
        return before;
    }

    private void FreezeOpeningInput(CombatState live)
    {
        if(PackedGameplaySearch.Capture(live,root!,pendingSuffix,memory:Memory,battle:packedBattle) is {} input)
        {
            frozenOpeningInput=(root!,input);
            packedBattle=input.Battle;
        }
    }

    // Earlier archives have choice tokens but no mapping from the sampled offer to the pile.
    // Replay only the necessary prefix, one action per frame; do not expand the search tree.
    private IEnumerator<bool>? archiveChoices;
    private sealed record ArchivedRoute(OpeningResult Saved,KernelSession Root,PausedRoute Replay);
    private ArchivedRoute? archivedRoute;

    private void CancelArchivedRoute()
    {
        if(archivedRoute is {} archive)archive.Replay.Cancelled=true;
        archivedRoute=null;archiveChoices?.Dispose();archiveChoices=null;
    }

    private void AdvanceArchivedChoices()
    {
        if(archivedRoute is {} pending)
        {
            if(!ReferenceEquals(pending.Saved,savedResult) || !ReferenceEquals(pending.Root,root))CancelArchivedRoute();
            else if(pending.Replay.Done)
            {
                archivedRoute=null;
                if(pending.Replay.Result is {Ending.Verified:true} recovered && pending.Saved.Seed is {} seed &&
                    recovered.Ending.Victory==seed.Won && recovered.EnemyHp==seed.EnemyHp &&
                    recovered.EnemyCount==seed.EnemyCount && recovered.Bottles==seed.Bottles &&
                    recovered.Hp.SequenceEqual(seed.Hp) && recovered.Steps.Length==seed.Steps.Length)
                {
                    shownLine=recovered;
                    potions.ReplaceDisplay(value=>ReferenceEquals(value.Result,pending.Saved)?value with {Line=recovered}:value);
                    if(pending.Root.Party.Count==1)
                    {
                        RememberRecommendation(recovered);
                        RememberOpeningGuide(recovered);
                    }
                    dependencyGraphs.Track(pending.Saved.Hud!,pending.Root,recovered);
                    if(openingWitness is {} witness)QueueRouteArchive(pending.Saved,witness,true);
                }
                nextHud=0;
            }
        }
        if(archiveChoices==null)return;
        try{if(archiveChoices.MoveNext())return;}
        catch(Exception e){GD.PrintErr("[CoopSolver] Cached choice layout: "+e.Message);}
        archiveChoices.Dispose();archiveChoices=null;
    }
    private static bool NeedsArchivedChoiceRepair(SavedStep step)=>
        step.Fee==null && step.Slot<0 && step.Id!="end" || step.ChoiceLayouts==null && step.Menus.Any(ChoiceLayout.Ambiguous);

    private IEnumerable<bool> RecoverArchivedChoices(OpeningResult original,KernelSession origin)
    {
        var seed=original.Seed!;
        int last=Array.FindLastIndex(seed.Steps,NeedsArchivedChoiceRepair);
        if(last<0)yield break;
        var state=origin.ForkForReplay();
        var steps=(SavedStep[])seed.Steps.Clone();bool changed=false;
        for(int i=0;i<=last;i++)
        {
            if(!ReferenceEquals(root,origin) || !ReferenceEquals(savedResult,original))yield break;
            var input=steps[i];KernelTeamSearch.Action? resolved=null;
            ReplayCoverage.Begin(state);
            try
            {
                if(input.Recipe!=null){if(!ActionFrontier.Replay(state,input.Recipe,out resolved,out _))yield break;}
                else if(input.Bind(state) is not {} move || !state.ReplayPlanned(move,int.MaxValue,out _,out resolved))yield break;
            }finally{ReplayCoverage.End(resolved);}
            if(resolved!=null && (resolved.Card!=null && input.Fee==null || input.Menus.Any(ChoiceLayout.Ambiguous)))
            {
                var fresh=SavedStep.From(origin,resolved,input.Recipe);
                steps[i]=input with {Fee=fresh.Fee,ChoiceLayouts=fresh.ChoiceLayouts??input.ChoiceLayouts};
                changed=true;
            }
            if(i<last)yield return true;
        }
        if(!changed)yield break;
        savedResult=RefreshArchivedDisplay(original with {Seed=seed with {Steps=steps}});
        var replacement=savedResult;
        if(replacement.Hud!=null && openingWitness!=null)
            archivedRoute=new(replacement,origin,new PausedRoute(origin,null,null,null,null,openingWitness,localSeed:replacement.Seed));
        potions.ReplaceDisplay(d=>ReferenceEquals(d.Result,original)?d with {Result=replacement}:d);
        nextHud=0;
    }

    private void SeparateLiveSearch(CombatState live)
    {
        sharedOpening=false;nextHud=0;
        var side=liveAdvisor!;
        side.board=live;side.root=root;side.rootRound=rootRound;side.shownLine=shownLine;
        side.ClearRecommendations();
        side.previousRecommendations.AddRange(previousRecommendations);
        side.displayedRounds.AddRange(displayedRounds);
        side.recommendationsRoot=recommendationsRoot;
        side.displayedPotion=displayedPotion;side.potionRoot=potionRoot;
        ClearRecommendations();
        side.savedResult=savedResult;side.meter=meter;
        // Force capture even if the visible stamp happened to cycle back.
        side.stamp="";
    }

    private void UpdateFollow(CombatState? live,bool stable,bool start,bool switched,bool advancing=false)
    {
        if(!ReferenceEquals(board,live) && live!=null || live==null && board!=null)
        {
            ClearTree();savedResult=null;meter=new();
            board=live;
        }
        if(!stable || live==null)
        {
            waitingForStable=true;
            if(advancing && live!=null)
            {
                if(AdvanceLiveRound(live))return;
                if(followWanted && running && root!=null && ReferenceEquals(boundRoot,root) &&
                    owner?.Memory.Waiting()!=true)
                {
                    activeTime.Start();
                    engine?.Pump(true);
                }
                else
                {
                    activeTime.Stop();
                    engine?.Pump(false);
                }
                PrepareNextRound();
                return;
            }
            ForecastMenu?.Probe?.SetPaused(true);
            activeTime.Stop();engine?.Pump(false);
            return;
        }
        long now=Environment.TickCount64;
        var actionId=RunManager.Instance.ActionQueueSet.NextActionId;
        bool inspect=root==null || completedInputs.Count!=0 || waitingForStable || start || switched ||
            initialActionId!=actionId || revision!=KernelSession.LiveRevision || now>=nextStampCheck;
        if(inspect)
        {
            nextStampCheck=now+500;
            string next=BoardStamp(live);
            if(root==null || next!=stamp)
            {
                engine?.Pump(false);
                if(!CaptureLivePosition(live,next))
                {waitingForStable=true;if(!captureDeferred)root=null;return;}
                if(owner?.sharedOpening==true)return;
                if(followWanted && !start){running=true;activeTime.Start();}
            }
            completedInputs.Clear();initialActionId=actionId;revision=KernelSession.LiveRevision;
        }
        bool wasWaiting=waitingForStable;waitingForStable=false;
        if(running && (wasWaiting || switched))activeTime.Start();
        bool begin=followWanted && !running;
        UpdateTree(true,start || begin);
    }

    private bool CaptureLivePosition(CombatState live,string? observedStamp=null)
    {
        var previousRoot=root;
        if(!Capture(live,observedStamp))return false;
        livePressureSince=0;

        if(owner is {} controller && previousRoot!=null)
        {
            if(previousRoot.TurnNumber!=root!.TurnNumber)controller.beforeReady.Clear();
            else
            {
                var selected=ReferenceEquals(potionRoot,previousRoot)?displayedPotion:null;
                var result=selected?.Result??savedResult;
                foreach(var player in root.Party)
                {
                    var earlier=previousRoot.Party.First(p=>p.NetId==player.NetId);
                    var lastReady=completedInputs.LastOrDefault(input=>input.Seat==player.NetId &&
                        input.Kind is "end" or "undo");
                    bool wasReady=previousRoot.IsReady(earlier),nowReady=root.IsReady(player);
                    if(!nowReady && (wasReady || lastReady?.Kind=="end") && lastReady?.Kind!="undo")
                        completedInputs.Add(new(player.NetId,"undo","",null,-1,null));
                    if(!wasReady && nowReady && result?.Ending?.Verified==true)
                        controller.beforeReady[player.NetId]=new(previousRoot,result,selected?.Line??shownLine);
                }
            }
        }
        capturedWitness=SlCache.Witness(live);livePosition=owner?.exchange?.Current(capturedWitness);
        if(ConfirmRoundAdvance(live,root!,previousRoot))
        {
            TraceRoute(live,"live_reconcile",new {previousRound=previousRoot?.TurnNumber,
                rootRound=root?.TurnNumber,forecastReused=true,inputs=completedInputs.Select(input=>TraceInput(live,input)).ToArray(),
                hasSuffix=engine?.HasRequestedSuffix(root!)==true,diverged=routeDiverged,visits=meter.Actions});
            completedInputs.Clear();
            return true;
        }
        ConnectLivePosition(root!);
        ClearRoundAdvance();
        if(previousRoot!=null)owner?.liveHistory.Record(meter,meter.NewActions,null,null);
        meter=new SimulationMeter();
        CancelRetainedLiveRoute();
        earlyOpeningSeed=previousRoot==null?owner?.openingChoiceLiveSeed:null;
        if(owner!=null)owner.openingChoiceLiveSeed=null;
        ReconcileLive(root!,previousRoot);boundRoot=null;
        TraceRoute(live,"live_reconcile",new {
            previousRound=previousRoot?.TurnNumber,rootRound=root!.TurnNumber,forecastReused=false,
            inputs=completedInputs.Select(input=>TraceInput(live,input)).ToArray(),
            followedShownGuide=completedInputs.Count>0 && completedInputs.All(input=>input.FollowedShownGuide),
            matchedInputs=pendingInputMatched,suffixSteps=pendingSuffix?.Steps.Length,
            diverged=routeDiverged,reason=liveMessage,
            board=previousRoot?.TurnNumber!=root.TurnNumber || routeDiverged?TraceBoardState(live):null
        });
        if(owner?.sharedOpening!=true)CheckRetainedLiveRoute();
        completedInputs.Clear();
        return true;
    }

    private const ulong NextRoundGraphWorker=ulong.MaxValue-2;
    private HudPlan? preparedNextPlan;
    private int preparedNextRound;
    private IReadOnlySet<CardModel>? preparedNextPriorCards;

    private void PrepareNextRound()
    {
        if(owner==null || root==null || root.Party.Count<2)return;
        var plan=CompletedRoundFor(rootRound+1)?.Plan??(ReferenceEquals(potionRoot,root)
            ?displayedPotion?.Result.Hud??savedResult?.Hud:savedResult?.Hud);
        if(plan==null || plan.End<=rootRound)return;
        preparedNextPlan=plan;
        preparedNextRound=rootRound+1;
        preparedNextPriorCards=null;
        owner.dependencyGraphs.Request(NextRoundGraphWorker,plan,preparedNextRound,out _,interactive:false);
    }

    private void ConnectLivePosition(KernelSession actual)
    {
        if(owner is not {} controller || controller.exchange is not {} battle)return;
        battle.ObserveLive(livePosition,actual,root!);
        if(livePosition?.Incoming!=null)
            battle.PumpPromotions(controller.searchEnabled?controller.meter:null);
    }

    private void ClearPreparedRound()
    {
        if(preparedNextPlan==null)return;
        preparedNextPlan=null;
        preparedNextPriorCards=null;
        owner?.dependencyGraphs.Cancel(NextRoundGraphWorker);
    }

    private void DropInactiveBattle(CombatState? current)
    {
        if(board==null || ReferenceEquals(board,current))return;
        ClearTree();savedResult=null;
    }

    private void Publish(OpeningResult result,bool repair=false)
    {
        if(result.Ending is not {Verified:true} || (!repair && !result.Improves(savedResult,recommending:true)))return;
        savedResult=result;
        var local=owner??this;
        string? witness=Follow?capturedWitness:openingWitness;
        if(result.Seed is {Terminal:true} seed && witness!=null && local.battleKey!=null && !local.FollowingHost)
        {
            if(Follow && local.exchange is {} battle)
            {
                var current=livePosition??battle.Current(witness);
                if(current!=null)
                {
                    battle.PublishLive(current,seed,shownLine,root);
                    // Dispatch on acceptance, not one frame after displaying the winner.
                    if(seed.Won)battle.PumpPromotions(local.searchEnabled?local.meter:null);
                }
                else if(seed.Won)battle.Failure("No recorded position for live victory at "+witness);
            }
            bool opening=!Follow || witness==local.openingWitness;
            if(opening)
            {
                if(result.Improves(local.savedResult,recommending:true))local.savedResult=result;
                local.exchange?.PublishOpening(local.savedResult?.Seed);
            }
            if(!opening)QueueRouteArchive(result,witness,false);
            else if(local.savedResult is {Ending.Verified:true,Seed.Terminal:true} best)
                local.QueueRouteArchive(best,witness,true);
        }
        local.nextHud=0;
    }

    private sealed record PendingRouteArchive(OpeningResult Result,string Battle,string Witness,bool Opening,int GraphCount,OpeningResult[] Options);
    private sealed record RouteArchiveWrite(string Battle,string? RunKey,LocalRouteRole Role,
        System.Threading.Tasks.Task<LocalBattleRoutes> Task);
    private PendingRouteArchive? pendingRouteArchive;
    private RouteArchiveWrite? archiveWrite;
    private const ulong ArchiveGraphViewer=ulong.MaxValue-1;

    private static object? ArchiveSummary(OpeningResult? result)=>result?.Hud is {} plan
        ? new {result.Steps,plan.Start,plan.End,loss=plan.Party.Select(p=>p.ToEnd).ToArray(),
            potions=plan.Party.Select(p=>p.Potions).ToArray(),verified=result.Ending?.Verified}
        : null;

    private void QueueRouteArchive(OpeningResult result,string witness,bool opening)
    {
        var local=owner??this;
        if(local.battleKey is not {} battle)return;
        if(opening)TraceRoute(board,"opening_archive_queued",new {witness,route=ArchiveSummary(result)});
        // Save the route as soon as it is published. The multiplayer graph
        // can take longer and is only an optional enrichment of that entry.
        pendingRouteArchive=new(result,battle,witness,opening,-1,PotionSnapshot());
        FlushRouteArchive();
    }

    private void FlushRouteArchive()
    {
        var local=owner??this;
        local.CompleteRouteArchiveWrite();
        if(pendingRouteArchive is not {} pending || local.archiveWrite!=null)return;
        if(local.battleKey!=pending.Battle || local.FollowingHost)
        {
            pendingRouteArchive=null;
            return;
        }
        var result=pending.Result;
        var plan=result.Hud;
        bool hasRoundGraphs=!SearchCapacity.SerialPartyMoves && plan?.Party.Length>1;
        if(pending.GraphCount>=0 && hasRoundGraphs)
        {
            if(local.dependencyGraphs.Request(ArchiveGraphViewer,plan!,plan!.Start,out _,pending.Opening?0:1,interactive:false)==null)return;
            var graphs=local.dependencyGraphs.Snapshot(plan);
            if(RouteGraphBook.VerifiedGraphCount(graphs)<=pending.GraphCount)return;
            result=result with {RoundGraphs=graphs};
        }
        pendingRouteArchive=hasRoundGraphs
            ? pending with {GraphCount=RouteGraphBook.VerifiedGraphCount(result.RoundGraphs)} : null;
        try
        {
            if(local.clearSavedRoutesOnWrite)local.ClearSavedRoutes();
            string path=LocalRouteSlots.FilePath;
            var role=local.routeRole;
            var run=local.runKey;
            var replaced=pending.Opening?local.exchange?.Superseded.ToArray():null;
            local.archiveWrite=new(pending.Battle,run,role,System.Threading.Tasks.Task.Run(()=>
                LocalRouteSlots.Save(path,role,pending.Battle,pending.Witness,result,opening:pending.Opening,runKey:run,options:pending.Options,superseded:replaced)));
        }
        catch(Exception e) when(e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {local.RecordArchiveError("本机路线未写入：",e);}
    }

    private void CompleteRouteArchiveWrite(bool wait=false)
    {
        if(archiveWrite is not {} write || !wait && !write.Task.IsCompleted)return;
        archiveWrite=null;
        bool current=write.Battle==battleKey && write.RunKey==runKey && write.Role==routeRole && !FollowingHost;
        try
        {
            var routes=write.Task.GetAwaiter().GetResult();
            if(current)
            {
                localRoutes=routes;archiveError=null;
                TraceRoute(hudRoom,"route_archive_saved",new {opening=routes.Opening!=null,live=routes.Live!=null,
                    openingWitness=routes.OpeningWitness,openingRoute=ArchiveSummary(routes.Opening),
                    openingAlternatives=routes.OpeningOptions?.Length??0,liveAlternatives=routes.LiveOptions?.Length??0,
                    openingGraphs=RouteGraphBook.VerifiedGraphCount(routes.Opening?.RoundGraphs),
                    liveGraphs=RouteGraphBook.VerifiedGraphCount(routes.Live?.RoundGraphs)});
            }
        }
        catch(Exception e) when(e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {if(current)RecordArchiveError("本机路线未写入：",e);}
    }

}
