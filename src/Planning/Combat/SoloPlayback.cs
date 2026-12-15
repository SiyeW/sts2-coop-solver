using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using CoopBots.Kernel;
using CoopBots.Kernel.Vendor;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Actions;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.Screens;
using MegaCrit.Sts2.Core.Nodes.Screens.Capstones;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Runs;

namespace CoopSolver;

internal sealed partial class Advisor
{
    private static readonly bool capturePlaybackBoards=Environment.GetEnvironmentVariable("COOP_BATCH_EVENTS")!=null;
    private sealed record AutoStep(SavedStep Input,KernelTeamSearch.Action Action,string Witness,int Loss,string[] Spent,string? WitnessText);
    private sealed class AutoLine(OpeningResult result)
    {
        internal readonly OpeningResult Result=result;
        internal readonly List<AutoStep> Steps=new();
        internal int Index;
        internal InteractiveSearch.Line? Verified;
        internal HudPlan? Plan;
        internal int RemainingLoss=>Steps.Skip(Index).Sum(step=>step.Loss);
        internal string[] RemainingItems=>Steps.Skip(Index).SelectMany(step=>step.Spent).ToArray();
    }
    private sealed class Playback(CombatState room,int ceiling)
    {
        internal readonly CombatState Room=room;
        internal readonly int Ceiling=ceiling;
        internal AutoLine? Line,Checking;
        internal IEnumerator<bool>? Replay;
        internal GameAction? Pending;
        internal readonly Queue<KernelChoice> Choices=new();
        internal NativeAutoMenu? Menu;
        internal int AnsweredRound;
        internal PendingHand? Joining;
        internal object? JoiningMenu;
        internal long SentAt,PausedAt;
        internal readonly HashSet<SeedRoute> Tried=new(ReferenceEqualityComparer.Instance);
    }
    private Playback? playback;
    // Stopping disables dispatch immediately. The executor can still finish
    // the one action already sent. Keep no menu automation or replay iterator.
    private (CombatState Room,GameAction Action,AutoLine Line)? stoppedAction;
    private OpeningResult? playbackCandidate;
    private string? playbackNotice;
    private Advisor LiveSource=>sharedOpening?this:liveAdvisor!;
    internal static bool PlaybackCanUse(OpeningResult? result)=>
        result is {Ending.Verified:true,Seed:{Terminal:true,Steps.Length:>0},Hud:{Party.Length:1,Risks.Length:0}};

    private OpeningResult? PlaybackSelection()
    {
        if(resultsHidden || SelectingHand)return null;
        var result=playbackCandidate;
        return PlaybackCanUse(result)?result:null;
    }
    private void StopPlayback(string? reason=null,bool manual=false)
    {
        stoppedAction=manual && playback is {Pending:{} sent,Line:{Verified:not null} active} current
            ?(current.Room,sent,active):null;
        if(playback is {} run)
        {
            TraceRoute(run.Room,"auto_play_stopped",new {reason,step=run.Line?.Index,pending=run.Pending?.Id});
            foreach(var pending in PendingChoices)
                if(pending.AutoMenus!=null)
                {
                    pending.AutoMenus=null;
                    pending.Display=null;
                    pending.ActiveRecommendations=[];
                }
            nextChoicePaint=0;
        }
        playback?.Replay?.Dispose();playback=null;
        playbackNotice=reason;nextHud=0;
    }

    private void StopPlaybackForDeparture()
    {
        if(playback!=null)StopPlayback("自动打牌已停止：实战偏离原路线");
    }
    private PendingHand? PlaybackMenu()
    {
        if(resultsHidden || !showLive || playback!=null || hudRoom==null || !ReferenceEquals(hudRoom,turnStartRoom) ||
            turnStartPending is not {Waiting:true,Root:not null,Rendered:{HasVerifiedRoute:true} line,
                Display:not null,Action:EndPlayerTurnAction} pending ||
            !ReferenceEquals(hudFrame?.Plan,pending.Display) || pending.Display.Risks.Length!=0 ||
            !line.Steps[0].EndTurn || !pending.Accepts(HandChoiceProbe.FirstChoices(line)) ||
            !nativeChoices.Any(entry=>ReferenceEquals(entry.Value,pending) && !pending.EndMenus.Contains(entry.Key)) ||
            NativeAutoMenu.Current()==null)return null;
        return pending;
    }
    private void TogglePlayback()
    {
        if(playback!=null){StopPlayback(manual:true);return;}
        stoppedAction=null;
        var room=hudRoom;var source=LiveSource;
        if(hudNet?.Type==NetGameType.Singleplayer && room?.Players.Count==1 &&
            PlaybackMenu() is {} pending && NativeAutoMenu.Current() is {} menu)
        {
            var line=pending.Rendered!;
            var candidate=new OpeningResult(line.Ending,line.Steps.Length,line.Score,"","",line.Risks,
                pending.Display,SeedRoute.FromLine(pending.Root!,line),ResourceScoreVersion:4);
            if(!PlaybackCanUse(candidate))return;
            playbackNotice=null;
            playback=new(room,pending.LossAtStart+SavedCost(candidate).Loss){Joining=pending,JoiningMenu=menu.Identity};
            BeginPlaybackCheck(playback,candidate,pending.Root!);
            nextHud=0;
            return;
        }
        if(hudNet?.Type!=NetGameType.Singleplayer || room?.Players.Count!=1 || !canSolve ||
            PlaybackSelection() is not {} result || !ReferenceEquals(source.board,room) || source.root==null ||
            BoardStamp(room)!=source.stamp)return;
        if(!showLive){showLive=true;switchRequested=true;}
        playbackNotice=null;
        var run=new Playback(room,PastLoss(room.Players[0].NetId)+SavedCost(result).Loss);
        playback=run;
        BeginPlaybackCheck(run,result,source.root);
        nextHud=0;
    }
    internal static bool AllowedItems(IEnumerable<string> remaining,IEnumerable<string> proposed)
    {
        var counts=remaining.GroupBy(s=>s).ToDictionary(g=>g.Key,g=>g.Count());
        foreach(var item in proposed)
        {
            if(counts.GetValueOrDefault(item)<=0)return false;
            counts[item]--;
        }
        return true;
    }
    private static string[] RouteItems(OpeningResult r)=>SavedCost(r).Bottles.Select(b=>"p:"+b.Id)
        .Concat(DeathSaves.Events(r.Hud!.Rounds,r.Hud.Party[0].Id).Where(e=>!e.Potion).Select(e=>"r:"+e.Source)).ToArray();
    internal static bool CanReplacePlayback(int paid,int ceiling,int remainingLoss,string[] remaining,
        int newLoss,string[] proposed,bool currentStillValid,bool preferred)
    {
        if(paid+newLoss>ceiling || !AllowedItems(remaining,proposed))return false;
        return !currentStillValid || newLoss<remainingLoss || newLoss==remainingLoss &&
            (proposed.Length<remaining.Length || preferred);
    }

    private static bool SamePlaybackStep(SavedStep first,SavedStep second)=>
        first.Seat==second.Seat && first.Id==second.Id && first.Target==second.Target &&
        first.Slot==second.Slot && first.Key==second.Key && first.Occurrence==second.Occurrence &&
        first.Menus.Select(menu=>(menu.Owner,menu.Source,menu.Timing)).SequenceEqual(
            second.Menus.Select(menu=>(menu.Owner,menu.Source,menu.Timing))) &&
        first.Menus.Zip(second.Menus,(a,b)=>a.Cards.SequenceEqual(b.Cards)).All(same=>same);
    private static bool CompatibleOutcome(OpeningResult prior,OpeningResult next)=>
        next.Ending is {Verified:true} end && (!prior.Ending!.Victory || end.Victory) &&
        end.IrreversibleLoss<=prior.Ending.IrreversibleLoss && end.OutstandingStolenResource<=prior.Ending.OutstandingStolenResource &&
        (prior.Hud?.Goal is not {} goal || next.Hud?.Goal is {} g && g.Kind==goal.Kind && g.CompareLoss(goal)<=0);
    private static IEnumerator<bool> CheckPlayback(AutoLine line,KernelSession root)
    {
        var seed=line.Result.Seed!;
        var state=root.ForkForReplay();var actor=state.Party.Single();
        var combat=(SimulatedCombatState)state.Simulator.State.CombatState;
        foreach(var input in seed.Steps)
        {
            if(state.HasTerminal || input.Seat!=actor.NetId)yield break;
            var witness=SlCache.Witness(state);
            string? witnessText=capturePlaybackBoards?SlCache.BoardText(state):null;
            var receipt=DeathSaves.Read(state);
            int hp=state.Hp(actor.Creature),damage=combat.GetCumulativeHpLost(actor.Creature),heal=combat.GetRecoveredHp(actor.Creature);
            KernelTeamSearch.Action? action=null;
            ReplayCoverage.Begin(state);
            try
            {
                if(input.Recipe is {} recipe)
                {
                    if(!ActionFrontier.Replay(state,recipe,out action,out _))yield break;
                }
                else if(input.Bind(state) is not {} bound || !state.ReplayPlanned(bound,int.MaxValue,out _,out action))yield break;
            }
            finally{ReplayCoverage.End(action);}
            if(action==null || action.Player.NetId!=input.Seat)yield break;
            var items=new List<string>();
            if(action.Potion!=null)items.Add("p:"+action.Potion.Id.Entry);
            for(var e=DeathSaves.Read(state);e!=null && !ReferenceEquals(e,receipt);e=e.Previous)
                items.Add((e.Event.Potion?"p:":"r:")+e.Event.Source);
            int lost=Math.Max(combat.GetCumulativeHpLost(actor.Creature)-damage,
                hp-state.Hp(actor.Creature)+Math.Max(0,combat.GetRecoveredHp(actor.Creature)-heal));
            line.Steps.Add(new(SavedStep.From(root,action,input.Recipe),action,witness,lost,items.ToArray(),witnessText));
            yield return true;
        }
        var ending=DeathSaves.WithInventory(TerminalRecord.Capture(state,state.Party,true,""),root,state);
        if(line.Steps.Count==seed.Steps.Length && state.HasTerminal && state.HasWon==seed.Won && state.TurnNumber==seed.Turn &&
            seed.Hp.SequenceEqual(new[]{state.Hp(actor.Creature)}) && state.RemainingOpposition()==(seed.EnemyCount,seed.EnemyHp) &&
            state.HeldPotionCount(actor)==seed.Bottles && ending.IrreversibleLoss==line.Result.Ending!.IrreversibleLoss &&
            GoalResult.For(ending)==line.Result.Hud!.Goal && line.RemainingLoss<=SavedCost(line.Result).Loss &&
            AllowedItems(RouteItems(line.Result),line.RemainingItems))
            line.Verified=new(line.Steps.Select(step=>step.Action).ToArray(),[],ending,seed.Turn,seed.Hp,
                seed.EnemyCount,seed.EnemyHp,seed.Bottles,[],line.Result.PartialScore,-1,0,null,
                line.Steps.Select(step=>step.Input.Recipe).ToArray());
    }
    private static void BeginPlaybackCheck(Playback run,OpeningResult candidate,KernelSession root)
    {
        run.Tried.Add(candidate.Seed!);run.Checking=new(candidate);run.Replay=CheckPlayback(run.Checking,root);
    }

    private InteractiveSearch.Line? PlaybackContinuation(KernelSession actual)
    {
        var handoff=stoppedAction;
        stoppedAction=null;
        var candidate=playback?.Line??(handoff is {} sent && ReferenceEquals(sent.Room,hudRoom)?sent.Line:null);
        if(candidate is not {Verified:{} route} run ||
            run.Index==0 || run.Index>=run.Steps.Count ||
            !string.Equals(SlCache.Witness(actual),run.Steps[run.Index].Witness,StringComparison.Ordinal))return null;
        return TrimRoundSuffix(route,run.Index,requireSameEnding:false);
    }

    private static HudBest PlaybackBest(HudBest realtime,HudPlan plan)
    {
        var party=plan.BattleParty??plan.Party;
        bool sameLoss=realtime.Outcome==plan.Outcome &&
            realtime.Party.Select(seat=>seat.ToEnd).SequenceEqual(party.Select(seat=>seat.ToEnd));
        return (sameLoss?realtime:realtime.WithoutRoute()) with {
            Party=party,Outcome=plan.Outcome,End=plan.End,Goal=plan.BattleGoal??plan.Goal
        };
    }

    private HudFrame WithPlaybackRoute(HudFrame frame,int round)
    {
        if(frame.Hidden || frame.RouteDiverged || frame.LiveHold==LiveRouteHold.Unverified ||
            playback?.Line is not {Plan:{} plan} line || frame.Realtime==null)return frame;
        var party=plan.BattleParty??plan.Party;
        var row=PlaybackBest(frame.Realtime,plan);
        // The playback plan may still start several rounds ago. Already lost
        // HP is a lower bound for this position, even when the search has moved on.
        if(party is [{ToEnd:int total} seat] && total==PastLoss(seat.Id) && line.RemainingLoss==0 &&
            plan.Party is [{ToEnd:int planned}] && line.Verified is {Ending:{Victory:true,Verified:true}} &&
            ProvesHpLoss(line.Result.Ending,plan,planned))
            row=row with {ZeroLossProven=true};
        frame=frame with {VerifiedPlayback=line.Verified!=null};
        if(!frame.Live)return frame with {Realtime=row};
        int at=plan.Start,first=0,count=0;
        if(plan.Moves is {} moves)
            for(int i=0;i<line.Index && i<moves.Length;i++)
            {
                if(at==round)count++;
                if(moves[i].NextRound is int next){at=next;if(at==round)first=i+1;}
            }
        int? pending=playback.Pending!=null && ChoiceFor(party[0].Id)?.Action==playback.Pending &&
            line.Index>first?line.Index-first-1:null;
        return frame with {Plan=plan,Realtime=row,TurnOpeningRoute=false,
            Executed=new(round,Enumerable.Range(0,count).ToArray(),PendingChoiceSteps:pending is int index?[index]:null)
                {TurnStartAnswered=playback.AnsweredRound==round || first>0 && playback.Pending is not EndPlayerTurnAction}};
    }
    private void AdvancePlayback()
    {
        if(playback is not {} run)return;
        if(hudNet?.Type!=NetGameType.Singleplayer || !ReferenceEquals(hudRoom,run.Room) || !CombatManager.Instance.IsInProgress)
        {StopPlayback();return;}
        if(LiveSource.routeDiverged){StopPlaybackForDeparture();return;}
        try{AdvancePlayback(run);}
        catch(NativeAutoMenu.SelectionChangedException){StopPlayback("自动打牌已停止：选牌与路线不符");}
        catch(Exception e){Godot.GD.PrintErr("[CoopSolver] Auto play: "+e);StopPlayback("自动打牌已停止："+e.GetBaseException().Message);}
    }
    private void AdvancePlayback(Playback run)
    {
        long now=Environment.TickCount64;
        if(CombatManager.Instance.IsPaused || NCapstoneContainer.Instance?.CurrentCapstoneScreen is NCapstoneSubmenuStack)
        {
            if(run.PausedAt==0)run.PausedAt=now;
            return;
        }
        if(run.PausedAt!=0)
        {
            if(run.Pending!=null)run.SentAt+=now-run.PausedAt;
            run.PausedAt=0;
        }
        var room=run.Room;var actor=room.Players.Single();
        int paid=PastLoss(actor.NetId);
        if(paid>run.Ceiling){StopPlayback("自动打牌已停止：扣血超过起始路线");return;}
        if(run.Joining is {} boundary)
        {
            // Replay from before EndTurn, then attach to its existing native menu.
            // The next ordinary action still has to match the post-choice witness.
            if(!ReferenceEquals(boundary,turnStartPending) || !boundary.Waiting ||
                !ReferenceEquals(NativeAutoMenu.Current()?.Identity,run.JoiningMenu))
            {StopPlayback("自动打牌已停止：选牌已变化");return;}
            var started=Stopwatch.GetTimestamp();
            while(run.Replay!.MoveNext())
                if(Stopwatch.GetElapsedTime(started).TotalMilliseconds>=3)return;
            run.Replay.Dispose();run.Replay=null;
            var checkedLine=run.Checking!;
            if(checkedLine.Verified==null || checkedLine.Steps.Count==0 || !checkedLine.Steps[0].Action.EndTurn ||
                !boundary.Accepts(checkedLine.Steps[0].Input.Menus))
            {StopPlayback("自动打牌已停止：无法复核起始路线");return;}
            var menus=checkedLine.Steps[0].Input.Menus.ToArray();
            foreach(var pick in menus.Where(p=>!IsEndChoice(p) && p.Options is {Count:>0})
                .Skip(boundary.ObservedMenus.Count(key=>!boundary.EndMenus.Contains(key))-1))
                run.Choices.Enqueue(pick);
            if(run.Choices.Count==0){StopPlayback("自动打牌已停止：选牌已变化");return;}
            checkedLine.Index=1;
            var selected=checkedLine.Result.Hud!;
            var party=BattleParty(selected.Party,LiveSource.livePosition?.PastRevives);
            party[0]=party[0] with {ToEnd=selected.Party[0].ToEnd+boundary.LossAtStart};
            checkedLine.Plan=selected with {BattleParty=party,TeamLoss=party[0].ToEnd??0};
            run.Line=checkedLine;run.Checking=null;run.Joining=null;run.JoiningMenu=null;
            run.Pending=boundary.Action;run.SentAt=now;
            boundary.Probe?.SetPaused(true);boundary.AutoMenus=menus;boundary.ActiveRecommendations=menus;
            nextHud=0;
        }
        if(run.Pending is {} pending)
        {
            if(pending.Exception!=null || pending.State==GameActionState.Canceled){StopPlayback("自动打牌已停止：动作未完成");return;}
            if(run.Choices.Count>0 || NPlayerHand.Instance?.IsInCardSelection==true || NOverlayStack.Instance?.Peek()!=null)
            {
                var menu=NativeAutoMenu.Current();
                if(menu!=null)
                {
                    if(!ReferenceEquals(run.Menu?.Identity,menu.Identity))
                    {
                        if(run.Choices.Count==0){StopPlayback("自动打牌已停止：意外的选牌");return;}
                        var planned=run.Choices.Dequeue();
                        menu.Bind(planned,actor);
                        var observed=nativeChoices.FirstOrDefault(entry=>entry.Key.Owner==actor.NetId &&
                            ReferenceEquals(entry.Value.Action,pending));
                        if(observed.Value!=null && VisibleChoice(observed.Value,actor,observed.Key.Choice) is {} advised &&
                            menu.MatchesPicks(advised,actor)==false)
                        {
                            TraceRoute(room,"auto_play_choice_departure",new {
                                actionId=pending.Id,planned=planned.Cards.Select(card=>card.Id).ToArray(),
                                recommended=advised.Cards.Select(card=>card.Id).ToArray()
                            });
                            StopPlaybackForDeparture();
                            return;
                        }
                        run.Menu=menu;
                    }
                    if(Environment.TickCount64-run.SentAt>30000){StopPlayback("自动打牌已停止：选牌未完成");return;}
                    run.Menu!.Advance();return;
                }
                if(pending.State==GameActionState.GatheringPlayerChoice && NOverlayStack.Instance?.Peek()!=null)
                {StopPlayback(NativeAutoMenu.SelectionVisible()?"自动打牌已停止：意外的选牌":"自动打牌已停止：选牌未完成");return;}
                run.Menu=null;
            }
            if(pending.State!=GameActionState.Finished || !canSolve)
            {
                if(!CombatManager.Instance.IsPaused && Environment.TickCount64-run.SentAt>30000)
                    StopPlayback("自动打牌已停止：动作未完成");
                return;
            }
            run.Pending=null;run.Menu=null;run.Choices.Clear();
        }
        if(!canSolve || CombatManager.Instance.IsPaused || CombatManager.Instance.IsEnding ||
            RunManager.Instance.ActionExecutor.CurrentlyRunningAction!=null || !RunManager.Instance.ActionQueueSet.IsEmpty ||
            NOverlayStack.Instance?.Peek()!=null || NPlayerHand.Instance?.IsInCardSelection==true)return;
        if(captureWarnings.Length!=0 || tickError!=null)
        {StopPlayback("自动打牌已停止：无法核实当前局面");return;}
        bool accepted=false;
        if(run.Replay!=null)
        {
            long start=Stopwatch.GetTimestamp();
            do{if(!run.Replay.MoveNext())break;if(Stopwatch.GetElapsedTime(start).TotalMilliseconds>=3)return;}while(true);
            var next=run.Checking!;run.Checking=null;run.Replay.Dispose();run.Replay=null;
            if(next.Verified!=null && next.Steps.Count>0 && paid+next.RemainingLoss<=run.Ceiling &&
                next.Steps[0].Witness==SlCache.Witness(room) &&
                (run.Line==null || AllowedItems(run.Line.RemainingItems,next.RemainingItems)))
            {
                var selected=next.Result.Hud!;
                var party=BattleParty(selected.Party,LiveSource.livePosition?.PastRevives);
                next.Plan=selected with {BattleParty=party,TeamLoss=party.Sum(seat=>seat.ToEnd??0)};
                run.Line=next;
                accepted=true;
                nextHud=0;
                TraceRoute(room,"auto_play_committed",new {round=selected.Start,
                    remainingLoss=next.RemainingLoss,steps=next.Steps.Count});
            }
        }
        var current=run.Line;
        if(current==null){StopPlayback("自动打牌已停止：无法复核起始路线");return;}
        var witness=SlCache.Witness(room);
        bool matches=current.Index<current.Steps.Count && witness==current.Steps[current.Index].Witness;
        var source=LiveSource;
        bool currentBoard=source.root!=null && ReferenceEquals(source.board,room) && source.stamp==BoardStamp(room) &&
            SlCache.Witness(source.root)==witness;
        if(!accepted && currentBoard)
        {
            var recommended=playbackCandidate;
            var offers=source.potions.Rows.Select(r=>r.Value.Result).Append(source.savedResult).Prepend(recommended);
            foreach(var route in offers)
            {
                if(route==null || !PlaybackCanUse(route) || run.Tried.Contains(route.Seed!) ||
                    !CompatibleOutcome(current.Result,route))continue;
                var steps=route.Seed!.Steps;
                if(matches && steps.Length==current.Steps.Count-current.Index &&
                    current.Steps.Skip(current.Index).Zip(steps,(a,b)=>SamePlaybackStep(a.Input,b)).All(same=>same))
                    continue;
                var cost=SavedCost(route);var items=RouteItems(route);var remain=current.RemainingItems;
                if(!matches && cost.Loss>current.RemainingLoss)continue;
                if(!CanReplacePlayback(paid,run.Ceiling,current.RemainingLoss,remain,cost.Loss,items,matches,
                    ReferenceEquals(route,recommended) || !current.Result.Ending!.Victory && route.Ending!.Victory))continue;
                BeginPlaybackCheck(run,route,source.root!);return;
            }
        }
        if(!matches)
        {
            if((!currentBoard || source.pendingCheckVisible) && run.SentAt!=0 && now-run.SentAt<=30000)return;
            var next=current.Steps.ElementAtOrDefault(current.Index);
            TraceRoute(room,"auto_play_position_mismatch",new {
                step=current.Index+1,action=next?.Input.Id,round=RouteTurnClock.Current(room),
                expected=next?.Witness,actual=witness,
                difference=next?.WitnessText is {} expected?SlCache.Difference(expected,SlCache.BoardText(room)):null,
                captured=source.root?.TurnNumber,hasVerifiedCandidate=playbackCandidate!=null
            });
            StopPlayback("自动打牌已停止：当前盘面没有已核实的路线");return;
        }
        if(paid+current.RemainingLoss>run.Ceiling)
        {StopPlayback("自动打牌已停止：当前局面无法沿原损失路线继续");return;}
        var input=current.Steps[current.Index].Input;
        var target=room.Creatures.FirstOrDefault(c=>input.Target.HasValue && c.CombatId==input.Target);
        if(input.Target.HasValue && target==null){StopPlayback("自动打牌已停止：目标已变化");return;}
        GameAction move;
        if(input.Id=="end")move=new EndPlayerTurnAction(actor,actor.PlayerCombatState!.TurnNumber);
        else if(input.Slot>=0)
        {
            var potion=actor.GetPotionAtSlotIndex(input.Slot);
            if(potion?.Id.Entry!=input.Id){StopPlayback("自动打牌已停止：药水槽已变化");return;}
            move=new UsePotionAction(potion,target,true);
        }
        else
        {
            var card=actor.PlayerCombatState!.Hand.Cards.Where(c=>c.Id.Entry==input.Id && KernelSession.LiveCardStateKey(c)==input.Key)
                .Skip(input.Occurrence).FirstOrDefault();
            if(card==null){StopPlayback("自动打牌已停止：手牌已变化");return;}
            move=new PlayCardAction(card,target);
        }
        foreach(var pick in input.Menus)run.Choices.Enqueue(pick);
        current.Index++;run.Tried.Clear();run.Pending=move;run.SentAt=Environment.TickCount64;
        RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(move);
    }
}
