using System;
using System.Linq;
using System.Runtime.CompilerServices;
using CoopBots.Kernel;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Runs;

namespace CoopSolver;

internal sealed partial class Advisor
{
    private static readonly bool traceActionBoards=Environment.GetEnvironmentVariable("COOP_BATCH_EVENTS")!=null;
    private CombatState? traceBoard;
    private string? traceBattle;
    private sealed record RouteTraceId(int Id);
    private sealed record TracedRecommendation(HudPlan Plan,int Id,int? Loss,string? PotionKey);
    private readonly ConditionalWeakTable<HudPlan,RouteTraceId> tracePlanIds=new();
    private int nextTracePlan;
    private TracedRecommendation? tracedOpening,tracedLive;
    private (int Round,bool Live,bool Hidden,int? SelectedRound,int? Start,int? End,LiveRouteHold Hold,bool Pending,
        bool Diverged,bool EarlyEndDeparture,bool Running,int OpeningShare,bool OpeningChoiceWork,bool OpeningChoiceFinished,string? Error)? lastRouteTrace;

    private void TraceRoute(CombatState? room,string kind,object detail)
    {
        if(!RouteTrace.Records(kind))return;
        var controller=owner??this;
        if(room!=null && !ReferenceEquals(room,controller.traceBoard))
        {
            controller.traceBoard=room;
            controller.traceBattle=Guid.NewGuid().ToString("N");
            controller.lastRouteTrace=null;
            controller.tracedOpening=controller.tracedLive=null;
            if(RouteTrace.Detailed)RouteTrace.Write("battle_start",new {
                battle=controller.traceBattle,role=RunManager.Instance.NetService.Type.ToString(),
                seed=RunManager.Instance.DebugOnlyGetState()?.Rng.StringSeed,
                encounter=room.Encounter?.Id.Entry,round=room.RoundNumber
            });
        }
        RouteTrace.Write(kind,new {battle=controller.traceBattle,round=room?.RoundNumber,
            openingSearch=!Follow,root=RouteTrace.RootId(root),detail});
    }

    private void TraceRecommendation(CombatState? room,bool live,HudPlan? plan,HudBest? summary)
    {
        if(!RouteTrace.Detailed || room==null)return;
        ref var previous=ref (live?ref tracedLive:ref tracedOpening);
        string mode=live?"live":"opening";
        int? previousId=ReferenceEquals(room,traceBoard)?previous?.Id:null;
        if(plan is not {Outcome:"胜" or "败"} || summary is not {Outcome:"胜" or "败"})
        {
            if(!previousId.HasValue)return;
            TraceRoute(room,"recommendation_changed",new {mode,previous=previousId,id=(int?)null});
            previous=null;
            return;
        }
        int? loss=summary.Party.Length!=0 && summary.Party.All(seat=>seat.ToEnd.HasValue)?
            summary.Party.Sum(seat=>seat.ToEnd!.Value):null;
        if(ReferenceEquals(room,traceBoard) && ReferenceEquals(previous?.Plan,plan) &&
            previous?.Loss==loss && previous?.PotionKey==summary.PotionKey)return;
        int id=tracePlanIds.GetValue(plan,_=>new(++nextTracePlan)).Id;
        int round=plan.Start;
        TraceRoute(room,"recommendation_changed",new {
            mode,previous=previousId,id,start=plan.Start,end=plan.End,summary.Visits,summary.Outcome,
            summary.PotionKey,loss,party=summary.Party.Select(seat=>new {seat.ToEnd,seat.Potions,seat.Hp}).ToArray(),
            steps=plan.Moves?.Select((move,index)=>{
                int at=round;
                if(move.NextRound is int next)round=next;
                return new {round=at,seat=move.Seat+1,kind=move.Kind.ToString(),
                    cardOrPotion=move.Card?.Id??move.Potion?.Key,move.PotionSlot,
                    target=plan.EnemyTargets?.TryGetValue(index,out uint enemy)==true?(uint?)enemy:null,
                    targetSeat=move.Target?.Seat,
                    picks=move.InlinePicks().Select(pick=>pick.Cards.Select(card=>card.Id).ToArray()).ToArray()};
            }).ToArray(),
            legacySteps=plan.Moves==null?plan.Steps:null
        });
        previous=new(plan,id,loss,summary.PotionKey);
    }

    private static object TraceInput(CombatState room,Played action)=>new {
        seat=room.Players.ToList().FindIndex(player=>player.NetId==action.Seat)+1,
        action.Kind,cardOrPotion=action.Id,action.Target,action.Slot,
        cardState=action.Copy is {} copy?HudGraphAction.DigestCardState(copy.Key):null
    };

    private static object TraceGuide(HudGraphAction step)=>new {
        seat=step.Seat+1,step=step.Step+1,action=step.Move?.Kind.ToString(),
        cardOrPotion=step.Move?.Card?.Id??step.Move?.Potion?.Key,target=step.EnemyTargetId,
        targetSeat=step.Move?.Target?.Seat,step.CardStateDigest,
        picks=step.Move?.InlinePicks().Select(pick=>pick.Cards.Select(card=>card.Id).ToArray()).ToArray()
    };

    private static object TraceBoardState(CombatState room)=>new {
        players=room.Players.Select(player=>new {
            hero=player.Character.Id.Entry,hp=player.Creature.CurrentHp,block=player.Creature.Block,
            phase=player.PlayerCombatState?.Phase.ToString(),energy=player.PlayerCombatState?.Energy,
            ready=CombatManager.Instance.IsPlayerReadyToEndTurn(player),
            hand=player.PlayerCombatState?.Hand.Cards.Select(card=>card.Id.Entry).ToArray()
        }).ToArray(),
        enemies=room.Enemies.Select(enemy=>new {
            id=enemy.CombatId,model=enemy.Monster?.Id.Entry,hp=enemy.CurrentHp,block=enemy.Block,
            intent=enemy.Monster?.NextMove?.Id,powers=enemy.Powers.Select(power=>new {id=power.Id.Entry,power.Amount}).ToArray()
        }).ToArray()
    };

    private long traceLastProgressAt,traceLastVisitCount,traceLastStallAt;
    private int? traceLastLiveRoot;
    private CombatState? lossRoom;
    private int? lastDisplayedLoss;
    private int increasesRecorded;
    private void ObserveDisplayedLoss(CombatState room,HudFrame frame)
    {
        if(!ReferenceEquals(lossRoom,room))
        {
            lossRoom=room;lastDisplayedLoss=null;increasesRecorded=0;
        }
        if(frame.RouteDiverged || frame.EarlyEndDeparture || livePotion.Manual!=null)
        {
            lastDisplayedLoss=null;
            return;
        }
        if(increasesRecorded>=8 || frame.Hidden || frame.Realtime is not {Outcome:"胜" or "败",Checking:false,Party.Length:>0} row)return;
        int loss=0;
        foreach(var seat in row.Party)
        {
            if(seat.ToEnd is not int n)return;
            loss+=n;
        }
        var departure=openingDeparture;
        if(departure is {} pendingAnswer && (pendingAnswer.Revision!=row.LossRevision ||
            pendingAnswer.Before!=loss || frame.Round!=1))openingDeparture=null;
        if(lastDisplayedLoss is int prior && (row.Outcome=="败" || loss>prior))
        {
            increasesRecorded++;
            var source=sharedOpening?this:liveAdvisor;
            bool answered=departure is {} answer && ReferenceEquals(answer.Room,room) &&
                answer.Before==prior && row.LossRevision!=answer.Revision && row.LossIncreased &&
                (answer.After==null || answer.After==loss && answer.Outcome==row.Outcome);
            TraceRoute(room,answered?"opening_choice_departure":"live_loss_increase",new {
                encounter=room.Encounter?.Id.Entry,prior,loss,row.Outcome,row.End,row.Round,
                bySeat=row.Party.Select(s=>new {s.ToEnd,past=PastLoss(s.Id),s.Potions}).ToArray(),
                generation=source?.generation,pending=source?.pendingCheckVisible,
                failed=source?.SearchPresentation?.SuffixFailed,verified=source?.SearchPresentation?.RequestedSuffixVerified,
                error=source?.CurrentWorkerError,frame.LiveSettling
            });
        }
        lastDisplayedLoss=row.Outcome=="胜"?loss:null;
    }
    private void TraceHud(CombatState room,HudFrame frame)
    {
        ObserveDisplayedLoss(room,frame);
        if(!RouteTrace.Detailed)return;
        var side=sharedOpening?this:liveAdvisor!;
        long now=Environment.TickCount64;
        var liveRoot=RouteTrace.RootId(side.root);
        long liveCount=frame.Realtime?.Visits??0;
        if(sharedOpening || !searchEnabled || SearchCapacity.OpeningPercent==100 ||
           room.CurrentSide!=CombatSide.Player || liveRoot==null || liveRoot!=traceLastLiveRoot ||
           liveCount!=traceLastVisitCount || frame.Hidden || frame.Realtime?.MinimumLossProven==true)
        {
            traceLastProgressAt=now;traceLastLiveRoot=liveRoot;traceLastVisitCount=liveCount;
        }
        else if(now-traceLastProgressAt>=3000 && now-traceLastStallAt>=5000)
        {
            traceLastStallAt=now;
            TraceRoute(room,"live_progress_wait",new {liveRoot,liveCount,elapsedMs=now-traceLastProgressAt,
                openingVisits=frame.Opening?.Visits,SearchCapacity.Limit,SearchCapacity.OpeningPercent,
                frame.LiveHold,frame.MemoryWaiting,side.running,side.waitingForStable,
                live=side.engine?.WorkerStatus(),opening=engine?.WorkerStatus()});
        }
        int? selectedRound=(window is {IsShown:true,Panel:{} detached}?detached:hud)?.SelectedRouteRound;
        bool openingChoiceWork=frame.Opening?.Visits>0 &&
            frame.PotionMenu?.Prompts.Any(prompt=>prompt.BeforeCombatActions)==true;
        bool openingChoiceFinished=frame.State=="本次搜索已结束";
        var state=(frame.Round,frame.Live,frame.Hidden,selectedRound,frame.Plan?.Start,frame.Plan?.End,frame.LiveHold,
            side.pendingCheckVisible,frame.RouteDiverged,frame.EarlyEndDeparture,frame.Running,SearchCapacity.OpeningPercent,openingChoiceWork,openingChoiceFinished,frame.SearchError);
        if(lastRouteTrace==state && ReferenceEquals(room,traceBoard))return;
        TraceRoute(room,"live_display",new {
            frameRound=frame.Round,selectedRound,start=frame.Plan?.Start,end=frame.Plan?.End,hold=frame.LiveHold.ToString(),
            mode=frame.Live?"live":"opening",frame.Hidden,pending=side.pendingCheckVisible,diverged=frame.RouteDiverged,frame.EarlyEndDeparture,frame.Running,
            battleDeviations=frame.EarlyEndDeparture?frame.BattleDeviations:null,
            openingPercent=SearchCapacity.OpeningPercent,openingChoiceWork,openingChoiceFinished,frame.OpeningChoiceRoute,frame.SearchError,
            liveRoot=RouteTrace.RootId(side.root),liveRootRound=side.root?.TurnNumber,
            liveVisits=frame.Realtime?.Visits,openingVisits=frame.Opening?.Visits,
            liveRate=frame.Realtime?.Rate,openingRate=frame.Opening?.Rate,frame.MemoryWaiting
        });
        lastRouteTrace=state;
    }
}
