using System;
using Environment = System.Environment;
using System.Linq;
using System.IO;
using System.Text;
using System.Diagnostics;
using System.Text.Json;
using Godot;
using CoopBots.Kernel;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Runs;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("CoopSolver")]

namespace CoopSolver;

internal sealed partial class Advisor(SceneTree tree)
{
    public static void Attach()
    {
        RouteTrace.Install(ProjectSettings.GlobalizePath("user://logs/coop-solver-route.jsonl"));
        CoopBots.Kernel.ReferenceHot.HotPackedStateRelocation.ThresholdBytes=128L*1024;
        if(RouteTrace.Detailed)
        {
            if(int.TryParse(Environment.GetEnvironmentVariable("COOP_BATCH_PACKED_COMPACTION_KIB"),out int kib) && kib is >=128 and <=262144)
                CoopBots.Kernel.ReferenceHot.HotPackedStateRelocation.ThresholdBytes=kib*1024L;
            CoopBots.Kernel.ReferenceHot.HotPackedStateRelocation.Compacted=(before,after,slab)=>
                RouteTrace.Write("search_packed_compaction",new {before,after,reclaimed=before-after,slab,moved=slab-(before-after)});
            CoopBots.Kernel.ReferenceHot.HotPackedStateRelocation.PassPeak=peak=>
                RouteTrace.Write("search_packed_pass_peak",new {peak});
        }
        SearchCapacity.Load();
        RouteTurnClock.Install();
        SimulationMeter.Install();
        ChoiceLayout.Install();
        ContinuationHistory.Install();
        DamageAttribution.Install();
        DeathSaves.Install();
        TransformScope.Install();
        GoalResult.Install();
        RetrievalChoices.Install();
        var tree=(SceneTree)Engine.GetMainLoop();
        var advisor=new Advisor(tree);
        advisor.liveAdvisor=new Advisor(tree){owner=advisor};
        advisor.share=new RouteShare();advisor.share.Install();
        advisor.InstallNativeMenus();
        tree.ProcessFrame+=advisor.Tick;
        OpeningWarmup.Start();
        GD.Print("[CoopSolver] Ready");
    }
    private RouteWindow? window;
    private Advisor? owner,liveAdvisor;
    private bool resultsHidden,searchEnabled,manuallyPaused;
    private bool showLive=true,switchRequested,followWanted,openingWanted;
    private bool Follow=>owner!=null;
    private bool sharedOpening;
    private Advisor Selected=>showLive && !sharedOpening?liveAdvisor!:this;
    private bool canSolve;
    private bool NativeUi=>DisplayServer.GetName()!="headless";

    private void OpenRoute(bool automatic=false)
    {
        if(owner!=null){owner.OpenRoute(automatic);return;}
        if(!NativeUi)return;
        window??=new RouteWindow(tree,CreateHud);
        bool keepFocus=automatic && tree.Root.HasFocus();
        if(!automatic || !window.IsShown)window.Open();
        if(window.Panel is {} detached && hudFrame!=null && hudRoom!=null && hudNet!=null)
            detached.Update(hudFrame,hudNet.NetId,!FollowingHost,canSolve,RouteTurnClock.Current(hudRoom),
                hudNet.Type==MegaCrit.Sts2.Core.Multiplayer.Game.NetGameType.Client,
                hudNet.Type==MegaCrit.Sts2.Core.Multiplayer.Game.NetGameType.Host?broadcastRoutes:null,targetLabels,
                (RunManager.Instance.ActionQueueSet.NextActionId,KernelSession.LiveRevision),
                BattleRecord(hudRoom,RouteTurnClock.Current(hudRoom),NativeInputSettled(hudRoom),
                    FollowingHost?hudFrame.BattleDeviations:null),resultsHidden);
        if(keepFocus)tree.Root.GrabFocus();
    }

    private int ViewPercent=>showLive?100-SearchCapacity.OpeningPercent:SearchCapacity.OpeningPercent;
    private bool requested;
    private CombatState? board;
    private Player[] participants = Array.Empty<Player>();
    private KernelSession? root;
    private string stamp = "";
    private long nextCheck;

    // Keep the frame hook free of exception regions for Harmony instrumentation.
    public void Tick()=>TickCore();

    private void TickCore()
    {
        try
        {
            OpeningWarmup.PrepareIdleSlice();
            SearchPerformanceMonitor.ObserveFrame(searchEnabled);
            Update();AdvanceArchivedChoices();
            FlushRouteArchive();liveAdvisor?.FlushRouteArchive();AdvancePlayback();
            if(tickError!=null && Environment.TickCount64-tickErrorAt>2000){tickError=null;nextHud=0;}
        }
        catch (CoopBots.Kernel.ReferenceHot.IncompatibleGameplayModException e) when(hudRoom!=null)
        {
            // Some extensions are only seen when the packed tree is constructed.
            var room=hudRoom!;
            StopPlayback();ClearTree();liveAdvisor?.ClearTree();
            if(FollowingHost)remoteOnlyRoom=room;
            else if(!NativeBridge.Enter(room,searchEnabled))
            {
                rejectedPosition=(room,RunManager.Instance.ActionQueueSet.NextActionId,room.RoundNumber,KernelSession.LiveRevision);
                captureWarnings=new[]{"模组规则无法模拟："+e.PlayerFacingModName};
                GD.PrintErr("[CoopSolver] "+e.Message);
            }
            nextHud=0;
        }
        catch (Exception e)
        {
            combatHighlights?.Clear();
            StopPlayback();
            ClearTree();
            liveAdvisor?.ClearTree();
            var message="当前盘面搜索出错："+e.GetBaseException().Message;
            if(tickError!=message)
            {
                GD.PrintErr("[CoopSolver] "+e);
                TraceRoute(hudRoom,"advisor_error",new {error=e.ToString()});
            }
            tickError=message;tickErrorAt=Environment.TickCount64;nextHud=0;
        }
    }

    private void Update()
    {
        if(TickHud())return;
        window?.TickGeometry();
        if(hudRoom is {} room)
        {
            CloseImplicitBoundaryChoices(room);
            RefreshOpeningMenu(room);
        }
        if (openingChecked && observedBoard!=null && !running && liveAdvisor?.running!=true && !requested && !switchRequested && Environment.TickCount64<nextCheck)return;
        nextCheck = Environment.TickCount64 + 100;
        var manager = CombatManager.Instance;
        var live = hudRoom; // TickHud already selected the combat and handled remote clients.
        bool playing = live != null && !SelectingHand && !manager.IsPaused && !manager.IsEnding
            && NativeInputSettled(live)
            && live.Players.Any(p => p.Creature.IsAlive && p.PlayerCombatState?.Phase == PlayerTurnPhase.Play);
        if(playing)CloseSettledTurnStart(live!);
        canSolve=playing || CanSearchOpeningMenu(live) && !manager.IsPaused && !manager.IsEnding;
        if(liveAdvisor!=null)liveAdvisor.canSolve=playing;

        bool start=requested;
        requested=false;
        if(Environment.GetEnvironmentVariable("STS2_CASE_AUDIT_ONLY")=="1")return;
        WatchNativeInput(live);
        if(live==null || (!NativeBridge.Owns(live) && !(FollowingHost && ReferenceEquals(remoteOnlyRoom,live))))ObserveOpening(live,playing);
        if(sharedOpening && playing && live!=null && (tapeInputs.Count>0 || !CurrentInputRevision ||
            Environment.TickCount64>=nextStampCheck))
        {
            nextStampCheck=Environment.TickCount64+300;
            if(tapeInputs.Count>0 || BoardStamp(live)!=stamp)
                SeparateLiveSearch(live);
            else
            {
                initialActionId=RunManager.Instance.ActionQueueSet.NextActionId;
                revision=KernelSession.LiveRevision;
            }
        }
        if(playing && exchange!=null && tapeInputs.Count>0)
        {
            RecordInputGroup(SlCache.CaptureGroup(live!,tapeInputs.ToArray()));
        }
        if(FollowingHost)
        {
            if(playing && rejectedPosition.HasValue)CaptureStable(live!);
            return;
        }
        if(System.Threading.Volatile.Read(ref restarting)!=0)return;
        bool changedTab=switchRequested;
        switchRequested=false;
        if(changedTab)nextHud=0;
        if(start)
        {
            searchEnabled=!searchEnabled;manuallyPaused=!searchEnabled;
            pauseReason=null;
            openingMenuProbe?.SetEnabled(searchEnabled);
            if(manuallyPaused)
            {
                foreach(var slot in PendingChoices){slot.Probe?.Cancel();slot.Probe=null;}
            }
            nextHud=0;
        }
        if(live!=null && NativeBridge.Owns(live))return;
        var liveSide=liveAdvisor!;
        var phase=live==null?null:RunManager.Instance.ActionQueueSynchronizer?.CombatState;
        bool advancing=live!=null && !manager.IsEnding && !manager.IsPaused && !SelectingHand &&
            (live.CurrentSide==CombatSide.Enemy ||
             phase==MegaCrit.Sts2.Core.Entities.Multiplayer.ActionSynchronizerCombatState.EndTurnPhaseOne ||
             liveAdvisor!.completedInputs.Any(input=>input.Kind=="end") &&
             phase==MegaCrit.Sts2.Core.Entities.Multiplayer.ActionSynchronizerCombatState.NotPlayPhase);
        if(advancing && sharedOpening && liveSide.roundAdvance!=null)SeparateLiveSearch(live!);
        if(openingDeferredForLive!=null && (!ReferenceEquals(openingDeferredForLive,liveSide.root) ||
            liveSide.SearchPresentation is {Result:{HasVerifiedRoute:true}} or {Preview:{HasActionablePreview:true}} ||
            liveSide.engine?.IsExhausted==true || SearchCapacity.OpeningPercent==100))
            openingDeferredForLive=null;
        bool wantOpening=searchEnabled && openingDeferredForLive==null && (sharedOpening || SearchCapacity.OpeningPercent>0);
        bool wantLive=searchEnabled && !sharedOpening && SearchCapacity.OpeningPercent<100;
        bool liveHasWork=liveSide.roundAdvance is {Input:null} || liveSide.engine?.IsExhausted!=true;
        InteractiveSearch.Dispatcher.Split(wantOpening && root!=null && engine?.IsExhausted!=true && !Memory.Waiting() &&
             (wantLive && (playing || advancing) && liveHasWork || SelectingHand && SearchCapacity.OpeningPercent<100));
        openingWanted=wantOpening;
        exchange?.PumpPromotions(searchEnabled?meter:null);
        ConsumeVerifiedOpening();
        if(root!=null && ReferenceEquals(board,live))UpdateTree(playing,wantOpening!=running);
        wantLive &= searchEnabled;
        if(!wantLive)liveSide.ForecastMenu?.Probe?.SetPaused(true);
        if(!wantLive && liveSide.running)
        {
            liveSide.running=false;liveSide.activeTime.Stop();liveSide.engine?.Pump(false);
        }
        liveSide.followWanted=wantLive;
        if(!sharedOpening && (wantLive || showLive || manuallyPaused && SearchCapacity.OpeningPercent<100))
            liveSide.UpdateFollow(live,playing,false,changedTab,advancing);
        else liveSide.DropInactiveBattle(live);
    }

    private void ConsumeVerifiedOpening()
    {
        if(root!=null && exchange?.TakeLine() is {} promoted)
            RenderLine(promoted with {FoundAt=meter.Actions+exchange.ConnectedWork});
    }

    private bool captureDeferred;
    private static bool HasPendingPlayerSetup(CombatState room)
    {
        var extra=CombatManager.Instance.PlayersTakingExtraTurn;
        return room.Players.Any(p=>p.Creature.IsAlive && (extra.Count==0 || extra.Contains(p)) &&
            p.PlayerCombatState?.Phase is PlayerTurnPhase.Start or PlayerTurnPhase.AutoPrePlay);
    }
    private string[] captureWarnings=Array.Empty<string>();
    private (CombatState Room,uint Action,int Round,long Revision)? rejectedPosition;
    private string? tickError;
    private long tickErrorAt;

    private void ClearCaptureWarnings()
    {
        rejectedPosition=null;captureWarnings=Array.Empty<string>();
    }
    private CombatState? remoteOnlyRoom;
    private KernelSession? CaptureStable(CombatState live)
    {
        var host=owner??this;
        var position=(live,RunManager.Instance.ActionQueueSet.NextActionId,live.RoundNumber,KernelSession.LiveRevision);
        if(host.FollowingHost && ReferenceEquals(host.remoteOnlyRoom,live))return null;
        host.remoteOnlyRoom=null;
        if(NativeBridge.Owns(live)||host.rejectedPosition==position)return null;
        if(host.rejectedPosition.HasValue)host.ClearCaptureWarnings();
        try
        {
            var captured=KernelSession.CaptureObserved(live,
                ReferenceEquals(live,host.observedBoard)?host.ReadObservedHealth:null);
            if(captured.ProjectionDifferences.Count==0){host.ClearCaptureWarnings();return captured;}
            host.captureWarnings=captured.ProjectionDifferences.Select(s=>"盘面与模拟不一致："+s).ToArray();
            GD.PrintErr("[CoopSolver] "+string.Join("\n",host.captureWarnings));
        }
        catch(CoopBots.Kernel.Vendor.IncompatibleGameplayModException e)
        {
            // A guest can still use the host plan when local simulation is unsupported.
            if(host.FollowingHost){
                host.remoteOnlyRoom=live;host.ClearCaptureWarnings();return null;
            }
            if(NativeBridge.Enter(live,host.searchEnabled)){
                host.ClearCaptureWarnings();host.nextHud=0;return null;
            }
            host.captureWarnings=new[]{"模组规则无法模拟："+e.PlayerFacingModName};
            GD.PrintErr("[CoopSolver] "+e.Message);
        }
        catch(Exception e) when(e is IndexOutOfRangeException or ArgumentOutOfRangeException ||
            e is InvalidOperationException && e.Message.Contains("Collection was modified",StringComparison.Ordinal))
        {return null;} // Retry after the native transition settles.
        host.rejectedPosition=position;host.nextHud=0;
        TraceRoute(live,"capture_rejected",new {warnings=host.captureWarnings,board=TraceBoardState(live)});
        return null;
    }

    private bool Capture(CombatState live,string? observedStamp=null)
    {
        var before=(KernelSession.LiveRevision,RunManager.Instance.ActionQueueSet.NextActionId,live.RoundNumber,live.CurrentSide);
        var captured=CaptureStable(live);
        captureDeferred=captured==null && (owner??this).rejectedPosition==null;
        if(captured==null)return false;
        var players=captured.Party.ToArray();
        var active=players.Where(p=>p.Creature.IsAlive && p.PlayerCombatState?.Phase==PlayerTurnPhase.Play &&
            !CombatManager.Instance.IsPlayerReadyToEndTurn(p)).ToArray();
        if(active.Length==0)return false;
        // Only reuse a full stamp taken by this synchronous observation.
        if(observedStamp==null || before!=(KernelSession.LiveRevision,RunManager.Instance.ActionQueueSet.NextActionId,live.RoundNumber,live.CurrentSide))
            observedStamp=BoardStamp(live);
        SetCapturedRoot(live,captured,observedStamp);
        return true;
    }

    private void SetCapturedRoot(CombatState live,KernelSession captured,string capturedStamp)
    {
        board=live;participants=captured.Party.ToArray();root=captured;
        stamp=capturedStamp;rootRound=captured.TurnNumber;
        initialActionId=RunManager.Instance.ActionQueueSet.NextActionId;
        revision=KernelSession.LiveRevision;
        playerNames=RunManager.Instance.NetService.Type==NetGameType.Singleplayer?new[]{Ui.Text("ui.001")}:participants.Select(p=>MegaCrit.Sts2.Core.Platform.PlatformUtil.GetPlayerName(RunManager.Instance.NetService.Platform,p.NetId)).ToArray();
        startHp=participants.Select(p=>root.Hp(p.Creature)).ToArray();
        startBottles=participants.Sum(root.HeldPotionCount);
        CaptureLabels(board);
    }

    internal static HudCardLabel[] ChoiceCards(KernelChoice choice,bool live=false)
    {
        return choice.Cards.Select(c=>{
            var model=ModelDb.GetById<CardModel>(new ModelId("CARD",c.Id));
            var label=CardPresentation.Capture(model,c.StateKey,CardPresentation.MenuFee(c,choice.Options),c.Upgrade);
            if(choice.Options is {} options)
            {
                var same=Enumerable.Range(0,options.Count).Where(i=>options[i].Id==c.Id && options[i].Upgrade==c.Upgrade &&
                    CardPresentation.Describe(options[i].StateKey,model,CardPresentation.MenuFee(options[i],choice.Options))==CardPresentation.Describe(c.StateKey,model,CardPresentation.MenuFee(c,choice.Options))).ToArray();
                int at=CardPresentation.MenuIndex(choice,c,options);
                var layout=ChoiceLayout.For(choice);
                bool stateDiff=same.Any(i=>!CardPresentation.SameDisplayedVariant(options[i].StateKey,c.StateKey));
                bool positionDiff=layout!=null && choice.Cards.Count<options.Count &&
                    same.Select(i=>layout.Runs[i]).Distinct().Count()>1;
                if(at>=0 && same.Length>1 && (stateDiff || positionDiff))
                {
                    var visible=live && layout!=null?NativeAutoMenu.VisibleOrder(choice,layout):null;
                    var order=(visible??layout?.DisplayOrder(choice)??Enumerable.Range(0,options.Count).ToArray()).Where(same.Contains).ToArray();
                    int ordinal=Array.IndexOf(order,at)+1;
                    if(ordinal>0)label=label with {Copy=ordinal};
                }
            }
            return label;
        }).ToArray();
    }

    private static string FormatSteps(CombatState board,System.Collections.Generic.IReadOnlyList<KernelTeamSearch.Action> route,int? startRound=null,KernelSession? frozen=null,System.Collections.Generic.IReadOnlyDictionary<uint,string>? positions=null)
    {
        var s=new StringBuilder("第 ").Append(startRound??RouteTurnClock.Current(board)).Append(" 回合");
        void AppendChoice(KernelChoice choice)
        {
            int seat=board.Players.ToList().FindIndex(p=>p.NetId==choice.Owner)+1;
            s.Append("〔").Append(HudPick.From(seat,choice).Text(legacy:true)).Append("〕");
        }
        for(int index=0;index<route.Count;index++)
        {
            var action=route[index];
            var who = $"P{board!.Players.ToList().FindIndex(p => p.NetId == action.Player.NetId) + 1} {action.Player.Character.Title.GetFormattedText()}";
            var move = action.EndTurn ? "结束回合" : action.Potion is {} used?"用药 "+used.Title.GetFormattedText():action.Card?.Title??"选择";
            if(action.Card is {} card)
                move=CardPresentation.PlayTitle(card,action.CardStateKey,CardPresentation.FeeFor(action));
            s.Append("\n").Append(who).Append("：").Append(move);
            if(action.Potion is {} potion && CapturedBelt.DisplaySlot(frozen,potion) is int slot)
                s.Append("（药水槽 ").Append(slot).Append("）");
            if(action.Target?.Player is {} teammate)
                s.Append(" → P").Append(board.Players.ToList().FindIndex(p=>p.NetId==teammate.NetId)+1)
                    .Append(' ').Append(teammate.Character.Title.GetFormattedText());
            else if(action.Target!=null)
                s.Append(" → ").Append(action.Target.CombatId is uint id && positions!=null && positions.TryGetValue(id,out var name)
                    ? name : action.Target.Name.ToString());
            if (action.Choices != null)
                foreach (var c in action.Choices) AppendChoice(c);
            if (action.TurnStartChoices is {} t)
            {
                foreach(var choice in t.Choices.Where(IsEndChoice))AppendChoice(choice);
                if (t.ToRound != t.FromRound) s.Append("\n第 ").Append(t.ToRound).Append(" 回合");
                foreach(var choice in t.Choices.Where(choice=>!IsEndChoice(choice)))AppendChoice(choice);
            }
        }
        return s.ToString();
    }


}
