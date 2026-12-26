using System;
using System.Collections.Generic;
using System.Linq;
using CoopBots.Kernel;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Combat.History.Entries;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Entities.Players;

namespace CoopSolver;

internal sealed record HudRecordedAction(HudMove Move,int Damage,int? Energy,int? Loss,HudGraphAction? Expected,uint? ActionId=null);
internal sealed record HudRecordedDeviation(uint ActionId,HudGraphAction Expected);
internal sealed record HudBattleRound(int Number,HudRoundHp Report,HudRecordedAction[] Actions);
internal sealed record HudBattleRecord(HudSeat[] Party,HudBattleRound[] Rounds);

internal sealed partial class Advisor
{
    private sealed class RecordedRound(int number,int partySize)
    {
        internal readonly int Number=number;
        internal readonly List<RecordedEntry> Actions=new();
        internal readonly int[] Loss=new int[partySize],Damage=new int[partySize];
        internal int UnassignedDamage;
        internal int[]? Hp;
        internal int EnemyHp;
    }

    private sealed record RecordedGuide(HudGraphAction[] Actions,RouteDependencies.Edge[] Dependencies,int[] Used);
    private sealed class RecordedEntry(HudRecordedAction view,Played? played=null,RecordedGuide? beforeReady=null)
    {
        internal HudRecordedAction View=view;
        internal Played? Played=played;
        internal RecordedGuide? BeforeReady=beforeReady;
    }
    private sealed record RecordedInput(int Round,HudMove Move,HudGraphAction? Expected,bool Followed,RecordedGuide? BeforeReady)
    {
        internal int? PriorLoss;
        internal string? PriorOutcome;
        internal readonly List<HudPick> Picks=new();
    }

    private CombatState? recordRoom;
    private int recordHistory;
    private readonly List<RecordedRound> recordedRounds=new();
    private readonly Dictionary<GameAction,RecordedInput> recordedInputs=new();
    private HudBattleRecord? battleRecord;
    private HudRecordedDeviation[]? battleRecordAuthority;
    private readonly HashSet<ulong> earlyEndSeats=new();
    private int earlyEndRound;

    private void EnsureBattleRecord(CombatState room)
    {
        if(ReferenceEquals(recordRoom,room))return;
        recordRoom=room;
        recordHistory=0;
        roundClosed=null;
        recordedRounds.Clear();recordedInputs.Clear();battleRecord=null;
        earlyEndSeats.Clear();
        earlyEndRound=0;
    }

    private (HudGraphAction? Expected,bool Followed,RecordedGuide? BeforeReady) RecordedRecommendation(CombatState room,int number,Played actual,int seat)
    {
        if(hudFrame is not {Live:true,Hidden:false,RouteDiverged:false,Plan:{} plan} visible)return (null,true,null);
        // The host may have already published and acted on the next board
        // while this client still carries the previous graph for display.
        // Keep the remote action, but do not grade it against a stale guide.
        if(FollowingHost && actual.Seat!=hudNet?.NetId && startingSharedProgress==null &&
            (visible.BattleDeviations!=null || visible.LiveHold!=LiveRouteHold.None || visible.LiveSettling))
            return (null,true,null);
        var graph=VerifiedSharedGraph(visible,number)??(visible.OpeningChoiceRoute?OpeningGraph(plan):null);
        // The dependency graph may still be computing or the viewer may
        // be inspecting a different round. The displayed route itself
        // already identifies the next card and target for each player.
        if((uint)seat>=(uint)plan.Party.Length || plan.Party[seat].Id!=actual.Seat)return (null,true,null);
        if(graph==null && plan.Party.Length>1)
            graph=RouteGraphBook.OrderedView(plan,number);
        if(graph==null)
        {
            if(plan.Party.Length!=1 || plan.Start!=number || plan.Moves is not {} moves)return (null,true,null);
            var prior=presentedRoute;
            var progress=ReferenceEquals(prior?.Plan,plan)?prior.Progress:visible.Executed;
            int step=progress?.Round==number?progress.Steps.Length:0;
            if(moves.ElementAtOrDefault(step) is not {} next)return (null,true,null);
            var hp=plan.Rounds?.FirstOrDefault(r=>r.Round==number);
            var expected=new HudGraphAction(step,seat,next.Text(),null,null,Damage:hp?.CardDamage?.GetValueOrDefault(step)??0,
                Energy:hp?.EnergyAfter?.TryGetValue(step,out int energy)==true?energy:null,Move:next,
                EnemyTargetId:plan.EnemyTargets?.TryGetValue(step,out uint target)==true?target:null);
            return (expected,MatchesRecordedMove(room,actual,expected),null);
        }

        var displayed=presentedRoute;
        var used=visible.OpeningChoiceRoute?OpeningProgress(room,graph):FollowingHost?
            visible.ProgressFor(sharedPresentation?.Plan,sharedProgress):
            visible.ProgressFor(displayed?.Plan,displayed?.Progress);
        int[] steps=graph.Actions.Where(a=>used?.Includes(number,a.Step)==true || a.EndTurn &&
            visible.ReadyRound==number && visible.ReadyEnds?.Contains(graph.Party[a.Seat].Id)==true)
            .Select(a=>a.Step).ToArray();
        // Display waits protect the original order. They do not establish
        // that playing in another seat's lane is itself a deviation.
        var dependencies=graph.Conservative?Array.Empty<RouteDependencies.Edge>():graph.Dependencies;
        var (action,followed)=MatchRecordedGuide(room,graph.Actions,dependencies,steps.ToHashSet(),actual,seat);
        if(graph.Conservative && (action?.Seat!=seat ||
            action.Move?.Target is {Seat:0} && action.EnemyTargetId==null))return (null,true,null);
        return (action,followed,actual.Kind=="end" && !followed?new(graph.Actions,dependencies,steps):null);
    }

    private static (HudGraphAction? Expected,bool Followed) MatchRecordedGuide(CombatState room,HudGraphAction[] actions,
        RouteDependencies.Edge[] dependencies,HashSet<int> used,Played actual,int seat)
    {
        var remaining=actions.Where(a=>!used.Contains(a.Step)).ToArray();
        bool Ready(HudGraphAction a)=>ReferenceEquals(a,remaining.FirstOrDefault(next=>next.Seat==a.Seat)) &&
            dependencies.All(edge=>edge.After!=a.Step || used.Contains(edge.Before));
        var own=remaining.FirstOrDefault(a=>a.Seat==seat);
        if(actual.Kind=="end")return (own,own==null || own.EndTurn);
        if(own!=null && Ready(own) && MatchesRecordedMove(room,actual,own))return (own,true);
        var suggested=own!=null && Ready(own)?own:remaining.FirstOrDefault(Ready);
        return (suggested,suggested==null);
    }

    private static bool MatchesRecordedMove(CombatState room,Played actual,HudGraphAction expected)
    {
        if(expected.Move is not {} move)return false;
        uint? target=expected.EnemyTargetId;
        if(move.Target is {Seat:>0} teammate)
            target=room.Players.ElementAtOrDefault(teammate.Seat-1)?.Creature.CombatId;
        if(target!=actual.Target)return false;
        return move.Kind switch
        {
            HudMoveKind.EndTurn=>actual.Kind=="end",
            HudMoveKind.Card=>actual.Kind=="card" && move.Card?.Id==actual.Id &&
                (expected.CardStateDigest!=null && actual.Copy!=null
                    ?HudGraphAction.DigestCardState(actual.Copy.Key)==expected.CardStateDigest
                    :actual.Physical!=null && move.Card.Upgrade==(actual.Physical.IsUpgraded?1:0)),
            HudMoveKind.Potion=>actual.Kind=="potion" && move.Potion?.Key==actual.Id+".title" &&
                (move.PotionSlot==null || move.PotionSlot==actual.Slot+1),
            _=>false
        };
    }

    private void BeginBattleRecord(GameAction action,CombatState? room,Played? played)
    {
        if(room==null || played==null || played.Kind=="undo" || recordedInputs.ContainsKey(action))return;
        EnsureBattleRecord(room);
        int seat=room.Players.ToList().FindIndex(p=>p.NetId==played.Seat);
        if(seat<0)return;
        int round=Math.Max(1,RouteTurnClock.Current(room));
        CloseRecordedRound(room,round);
        var (expected,followed,beforeReady)=RecordedRecommendation(room,round,played,seat);
        // The current guide grades the action. A cached continuation only
        // tells us how to recover after it, even if a peer saw it earlier.
        var target=room.Creatures.FirstOrDefault(c=>c.CombatId.HasValue && c.CombatId==played.Target);
        int targetSeat=target?.Player is {} player?room.Players.ToList().FindIndex(p=>p==player)+1:0;
        var caption=target==null?null:HudTarget.Of(target,targetSeat,
            target.CombatId is uint enemyId?targetNames.GetValueOrDefault(enemyId):null);
        if(caption!=null)caption=caption with {PositionAtAction=true};
        var card=played.Physical;
        var move=played.Kind switch
        {
            "end"=>new HudMove(seat,HudMoveKind.EndTurn),
            "potion"=>new HudMove(seat,HudMoveKind.Potion,Potion:new("potions",played.Id+".title"),Target:caption),
            _=>new HudMove(seat,HudMoveKind.Card,card==null?new(played.Id,0):
                CardPresentation.Capture(card,played.Copy?.Key??KernelSession.LiveCardStateKey(card)),Target:caption)
        };
        var guide=hudFrame?.Live==true?hudFrame.Plan:null;
        var party=guide?.BattleParty??guide?.Party;
        recordedInputs.Add(action,new(round,move,expected,followed,beforeReady){
            PriorLoss=party is {Length:>0} && party.All(p=>p.ToEnd.HasValue)
                ?party.Sum(p=>p.ToEnd!.Value):guide?.TeamLoss??lastDisplayedLoss,
            PriorOutcome=guide?.Outcome
        });
    }

    private void RecordBattlePick(PendingHand source,uint id,Player player,IEnumerable<MegaCrit.Sts2.Core.Models.CardModel> selected,KernelChoice? choice)
    {
        if(recordRoom==null)return;
        int seat=recordRoom.Players.ToList().FindIndex(p=>p==player)+1;
        if(seat<=0)return;
        var cards=selected.Select(card=>
            CardPresentation.Capture(card,KernelSession.LiveCardStateKey(card))).ToArray();
        var pick=new HudPick(seat,cards,HudPick.IsDiscard(choice),HudPick.Describe(choice));
        // Turn-start receipts arrive after EndTurn was removed from recordedInputs.
        // nativeChoices.Remove consumes each receipt exactly once, even on autoplay.
        if(ReferenceEquals(source,turnStartPending) && ReferenceEquals(recordRoom,turnStartRoom) &&
            !source.EndMenus.Contains((player.NetId,id)) && source.Root is {} before)
        {
            int number=Math.Max(before.TurnNumber+1,RouteTurnClock.Current(recordRoom));
            CloseRecordedRound(recordRoom,number);
            var round=recordedRounds.LastOrDefault(r=>r.Number==number);
            if(round==null)
            {
                round=new(number,recordRoom.Players.Count);
                recordedRounds.Add(round);
            }
            round.Actions.Add(new(new(new(seat-1,HudMoveKind.Choice,Picks:[pick]),0,null,null,null)));
            ReadRecordedHp(recordRoom,round);
        }
        else if(recordedInputs.TryGetValue(source.Action,out var pending))pending.Picks.Add(pick);
        else return;
        battleRecord=null;
    }

    private void FinishBattleRecord(GameAction action,Played actual,bool rejected)
    {
        if(recordRoom is not {} room)return;
        if(actual.Kind=="undo")
        {
            int number=RouteTurnClock.Current(room);
            int seat=room.Players.ToList().FindIndex(p=>p.NetId==actual.Seat);
            if(number==earlyEndRound)earlyEndSeats.Remove(actual.Seat);
            TraceRoute(room,"action",new {actionId=action.Id,actionRound=number,actual=TraceInput(room,actual),rejected});
            if(recordedRounds.LastOrDefault() is {} old && old.Number==number && UndoRecordedEnd(room,old,seat))battleRecord=null;
            return;
        }
        if(!recordedInputs.Remove(action,out var input))return;
        var round=recordedRounds.LastOrDefault();
        if(round==null || round.Number!=input.Round)
        {
            round=new(input.Round,room.Players.Count);recordedRounds.Add(round);
        }
        var beforeLoss=round.Loss[input.Move.Seat];
        int damage=AccumulateRecordedDamage(room,round,input.Move.Seat);
        var move=input.Picks.Count==0?input.Move:input.Move with {Picks=input.Picks.ToArray()};
        int? energy=move.EndTurn?null:room.Players[move.Seat].PlayerCombatState?.Energy;
        TraceRoute(room,"action",new {
            actionId=action.Id,actionRound=input.Round,actual=TraceInput(room,actual),
            expected=input.Expected is {} expected?TraceGuide(expected):null,
            followed=input.Expected==null?(bool?)null:input.Followed && !rejected,rejected,
            picks=input.Picks.Select(pick=>pick.Cards.Select(card=>card.Id).ToArray()).ToArray(),
            board=!input.Followed || rejected || traceActionBoards?TraceBoardState(room):null
        });
        round.Actions.Add(new(new(move,damage,energy,round.Loss[move.Seat]-beforeLoss,
            !input.Followed || rejected?input.Expected:null,action.Id),actual with {ConfirmedMenu=null},input.BeforeReady));
        // A confirmed deviation changes the baseline even if the next plan
        // arrives before a single frame can show the intervening wait.
        if(!FollowingHost && input.Expected!=null && (!input.Followed||rejected))
        {
            liveChanges.Depart(input.PriorLoss,input.PriorOutcome);
            lastDisplayedLoss=null;
            StopPlaybackForDeparture();
            ClearLiveHistory();
        }
        if(!FollowingHost && move.EndTurn && !input.Followed && input.Expected is {EndTurn:false} skipped)
        {
            if(earlyEndRound!=input.Round)earlyEndSeats.Clear();
            earlyEndRound=input.Round;
            earlyEndSeats.Add(actual.Seat);
            TraceRoute(room,"early_end_departure",new {actionId=action.Id,round=input.Round,seat=actual.Seat,
                skipped=TraceGuide(skipped)});
        }
        ReadRecordedHp(room,round);
        battleRecord=null;
    }

    // Keep a verified cached graph visible while its suffix is checked.
    // Every skipped lane must actually have ended in that graph.
    private bool HasConfirmedEndContinuation(int round)
    {
        if((startingRoute??presentedRoute) is not {Proof:{} proof,Line.HasVerifiedRoute:true} cached ||
            round!=earlyEndRound || cached.Progress.Round!=round || proof.View.Round!=round)return false;
        return earlyEndSeats.All(id=>proof.View.Actions.Any(a=>a.EndTurn &&
            proof.View.Party[a.Seat].Id==id && cached.Progress.Includes(round,a.Step)));
    }

    private static bool UndoRecordedEnd(CombatState room,RecordedRound round,int seat)
    {
        int at=round.Actions.FindLastIndex(item=>item.View.Move.Seat==seat &&
            item.View.Move.Kind is HudMoveKind.EndTurn or HudMoveKind.UndoEndTurn);
        if(at<0 || !round.Actions[at].View.Move.EndTurn)return false;
        var end=round.Actions[at];
        var later=round.Actions.Skip(at+1).Where(item=>item.View.Move.Kind is HudMoveKind.Card or HudMoveKind.Potion).ToArray();
        if(later.Length==0)
        {
            round.Actions.RemoveAt(at);
            return true;
        }

        if(end.BeforeReady is {} guide)
        {
            var used=guide.Used.ToHashSet();
            foreach(var receipt in later)
            {
                if(receipt.Played is not {} played)break;
                var (expected,followed)=MatchRecordedGuide(room,guide.Actions,guide.Dependencies,used,played,receipt.View.Move.Seat);
                if(expected==null)break;
                if(!followed || !CompatibleRecordedPicks(expected.Move,receipt.View.Move))
                {
                    receipt.View=receipt.View with {Expected=expected};
                    break;
                }
                receipt.View=receipt.View with {Expected=null};
                used.Add(expected.Step);
            }
        }
        end.View=end.View with {Expected=null};
        end.BeforeReady=null;
        round.Actions.Add(new(new(new(seat,HudMoveKind.UndoEndTurn),0,null,null,null)));
        return true;
    }

    private static bool CompatibleRecordedPicks(HudMove? planned,HudMove actual)
    {
        if(planned==null || actual.Picks is not {Length:>0} choices)return true;
        var expected=planned.InlinePicks().ToArray();
        return choices.Length==expected.Length && choices.Zip(expected).All(pair=>pair.First.Seat==pair.Second.Seat &&
            pair.First.Cards.Select(card=>(card.Id,card.Upgrade)).SequenceEqual(pair.Second.Cards.Select(card=>(card.Id,card.Upgrade))));
    }

    private int AccumulateRecordedDamage(CombatState room,RecordedRound round,int actor=-1)
    {
        var entries=CombatManager.Instance.History.Entries;
        int dealt=0;
        foreach(var hit in entries.Skip(recordHistory).OfType<DamageReceivedEntry>())
        {
            var owner=hit.Dealer?.Player??hit.Dealer?.PetOwner??hit.CardSource?.Owner;
            int damage=hit.Result.BlockedDamage+hit.Result.UnblockedDamage;
            bool credited=false;
            for(int seat=0;seat<room.Players.Count;seat++)
            {
                var player=room.Players[seat];
                if(hit.Receiver==player.Creature)round.Loss[seat]+=hit.Result.UnblockedDamage;
                if(hit.Receiver.Side!=CombatSide.Enemy || owner!=player)continue;
                credited=true;
                round.Damage[seat]+=damage;
                if(seat==actor)dealt+=damage;
            }
            if(!credited && hit.Receiver.Side==CombatSide.Enemy && damage>0)round.UnassignedDamage+=damage;
        }
        recordHistory=entries.Count();
        return dealt;
    }

    private static void ReadRecordedHp(CombatState room,RecordedRound round)
    {
        round.Hp=room.Players.Select(p=>p.Creature.CurrentHp).ToArray();
        round.EnemyHp=room.Enemies.Sum(e=>e.CurrentHp);
    }

    private void CloseRecordedRound(CombatState room,int next)
    {
        if(recordedRounds.LastOrDefault() is not {} round || round.Number>=next ||
            recordedInputs.Values.Any(input=>input.Round==round.Number) ||
            round.Actions.LastOrDefault() is not {View:{Move.EndTurn:true} end} last || roundClosed==round)return;
        int actor=end.Move.Seat,before=round.Loss[actor];
        int damage=AccumulateRecordedDamage(room,round,actor);
        last.View=end with {Loss=(end.Loss??0)+round.Loss[actor]-before,Damage=end.Damage+damage};
        foreach(var entry in round.Actions){entry.Played=null;entry.BeforeReady=null;}
        ReadRecordedHp(room,round);roundClosed=round;battleRecord=null;
    }
    private RecordedRound? roundClosed;

    private HudRecordedDeviation[] BattleDeviations(CombatState room)=>
        !ReferenceEquals(recordRoom,room)?Array.Empty<HudRecordedDeviation>():recordedRounds
            .SelectMany(round=>round.Actions)
            .Where(entry=>entry.View is {ActionId:not null,Expected:not null})
            .Select(entry=>new HudRecordedDeviation(entry.View.ActionId!.Value,entry.View.Expected!)).ToArray();

    private HudBattleRecord? BattleRecord(CombatState room,int round,bool settled,HudRecordedDeviation[]? authority=null)
    {
        EnsureBattleRecord(room);
        if(settled)CloseRecordedRound(room,round);
        if(battleRecord!=null && ReferenceEquals(battleRecordAuthority,authority))return battleRecord;
        battleRecordAuthority=authority;
        var deviations=authority?.ToDictionary(entry=>entry.ActionId,entry=>entry.Expected);
        HudRecordedAction FromHost(HudRecordedAction action)=>deviations!=null && action.ActionId is uint id
            ?action with {Expected=deviations.GetValueOrDefault(id)}:action;
        var awaitingChoice=recordedInputs.Where(item=>openChoices.TryGetValue(item.Key,out var choice) &&
            (choice.Waiting || choice.HasChoiceSequence))
            .Select(item=>item.Value).ToLookup(input=>input.Round);
        var rounds=recordedRounds.Where(r=>r.Actions.Count>0).ToList();
        foreach(var pending in awaitingChoice)
        {
            if(rounds.Any(r=>r.Number==pending.Key))continue;
            var current=new RecordedRound(pending.Key,room.Players.Count);
            ReadRecordedHp(room,current);
            rounds.Add(current);
        }
        if(rounds.Count==0)return null;
        var party=room.Players.Select((player,i)=>new HudSeat(player.NetId,
            playerNames.ElementAtOrDefault(i)??$"P{i+1}",player.Character.Title.GetFormattedText(),null,null,false,false,null,
            Color:CharacterInk(player.Character))).ToArray();
        return battleRecord=new(party,rounds.OrderBy(r=>r.Number).Select(r=>new HudBattleRound(r.Number,
            new(r.Number,r.Loss.ToArray(),r.Hp??Array.Empty<int>(),r.Damage.ToArray(),EnemyHp:r.EnemyHp,IncludesBlockDamage:true,
                UnassignedDamage:r.UnassignedDamage>0?new Dictionary<int,int>{{-1,r.UnassignedDamage}}:null),
            r.Actions.Select(action=>FromHost(action.View)).Concat(awaitingChoice[r.Number].Select(input=>new HudRecordedAction(
                input.Picks.Count==0?input.Move:input.Move with {Picks=input.Picks.ToArray()},
                0,null,null,input.Followed?null:input.Expected))).ToArray())).ToArray());
    }
}
