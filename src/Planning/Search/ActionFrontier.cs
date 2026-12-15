using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Text.Json;
using CoopBots.Kernel;
using CoopBots.Kernel.Vendor;
using CoopBots.Kernel.Vendor.Engine.Common;
using CoopBots.Kernel.Vendor.Engine.InCombat.Simulation;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;

namespace CoopSolver;

internal enum MoveKind { Card, Potion, End }
internal sealed record Move(int Seat,MoveKind Kind,int Slot,string Key,uint? Target,int PotionChoice=-1);
internal sealed record TreeStep
{
    public Move Move { get; init; }
    public int[] Digits { get; init; }
    internal MenuReceipt? Receipt { get; }
    internal string? SerializedEvidence => serialized;
    private string? serialized;
    public string MenuEvidence => serialized ??= Receipt?.Render() ?? string.Empty;

    internal bool MatchesReceipt(MenuReceipt? current)
    {
        if (Receipt is { } saved)
            return current is not null && saved.Matches(current);
        if (current is null)
            return string.IsNullOrEmpty(serialized);
        return !string.IsNullOrEmpty(serialized)
            && string.Equals(serialized, current.Render(), StringComparison.Ordinal);
    }

    internal bool MatchesEvidence(TreeStep other)
    {
        if (Receipt is { } saved) return other.MatchesReceipt(saved);
        if (other.Receipt is { } current) return MatchesReceipt(current);
        return string.Equals(MenuEvidence, other.MenuEvidence, StringComparison.Ordinal);
    }

    [System.Text.Json.Serialization.JsonConstructor]
    public TreeStep(Move move,int[] digits,string menuEvidence)
    {
        Move=move;
        Digits=digits;
        serialized=menuEvidence ?? string.Empty;
    }
    internal TreeStep(Move move,int[] digits,MenuReceipt? receipt)
    {
        Move=move;
        Digits=digits;
        Receipt=receipt;
    }
}

internal sealed record MenuReceipt(IReadOnlyList<KernelChoice> Answers,IReadOnlyList<KernelChoice>? Choices,
    KernelTurnStartChoiceContract? TurnStartChoices)
{
    internal string Render()=>JsonSerializer.Serialize(new {answers=Answers,Choices,TurnStartChoices});

    internal bool Matches(MenuReceipt other)
    {
        if (ReferenceEquals(this, other)) return true;
        bool same = RouteComparison.SameChoices(Answers, other.Answers)
            && RouteComparison.SameChoices(Choices, other.Choices)
            && SameOrderedTurn(TurnStartChoices, other.TurnStartChoices);
        return same;
    }

    private static bool SameOrderedTurn(KernelTurnStartChoiceContract? left, KernelTurnStartChoiceContract? right)
        => ReferenceEquals(left, right) || left is not null && right is not null
            && left.FromRound == right.FromRound && left.ToRound == right.ToRound && left.Complete == right.Complete
            // The old writer emitted this map in iteration order. Preserve that
            // part of the strict route evidence at the in-memory boundary too.
            && left.OwnersTurnNumbers.SequenceEqual(right.OwnersTurnNumbers)
            && RouteComparison.SameChoices(left.Choices, right.Choices);
}

internal sealed class MoveFamily(Move move)
{
    private readonly Queue<int[]> pending=new(new[]{Array.Empty<int>()});
    internal void Enqueue(int[] digits)=>pending.Enqueue(digits);
    internal Move Move=>move;
    internal bool Finished=>pending.Count==0;
    internal bool Expand(KernelSession state,out TreeStep? step,out KernelTeamSearch.Action? shown,out string reason)
    {
        var digits=pending.Dequeue();
        bool ok=ActionFrontier.Apply(state,move,digits,out shown,out var receipt,this,out reason);
        step=ok?new TreeStep(move,digits,receipt):null;
        return ok;
    }


}

// One queue entry per physical action/target. Taking one branch rotates that
// action to the back so a large multi-select cannot monopolize this position.
internal sealed class ActionFrontier
{
    private readonly Queue<MoveFamily> queue = new();
    internal IEnumerable<MoveFamily> Families => queue;

    internal ActionFrontier(KernelSession state, Action<string> unsupported,
        Func<Move,bool>? allowMove=null,bool preferEnd=false)
    {
        var moves=LegalMoves(state,unsupported,allowMove);
        if(preferEnd)moves=moves.OrderBy(move=>move.Kind==MoveKind.End?0:1);
        foreach(var move in moves)
            queue.Enqueue(new MoveFamily(move));
    }

    // Discovery keeps a persistent menu cursor for each legal action. The
    // deterministic, no-potion pilots can read the same order without opening
    // cursors for every card they end up not playing.
    internal static IEnumerable<Move> LegalMoves(KernelSession state,Action<string> unsupported,
        Func<Move,bool>? allowMove=null,bool includePotions=true,bool interleave=true,Func<int,bool>? allowCards=null)
    {
        var lanes=new List<Queue<Move>>();
        for(int seat=0;seat<state.Party.Count;seat++)
        {
            var player=state.Party[seat];
            if(!state.CanAct(player))continue;
            var cards=new Queue<Move>();
            var hand=allowCards?.Invoke(seat)==false?Array.Empty<PredictedCard>():state.SimulatedHand(player);
            for(int index=0;index<hand.Count;index++)
            {
                var card=hand[index];
                if(!state.CanPlay(card))continue;
                string? key=null;
                foreach(var target in state.CardTargets(card))
                    cards.Enqueue(new(seat,MoveKind.Card,index,key??=CardChoiceSupport.ChoiceCardKey(card),target?.CombatId));
            }
            lanes.Add(cards);
            if(includePotions)
                lanes.Add(LegalPotionMoves(state,player,seat,unsupported,allowMove));
            lanes.Add(new Queue<Move>(new[]{new Move(seat,MoveKind.End,-1,"",null)}));
        }
        if(!interleave)
        {
            foreach(var lane in lanes)
                foreach(var move in lane)yield return move;
            yield break;
        }
        while(lanes.Count>0)
        {
            foreach(var lane in lanes)
                if(lane.TryDequeue(out var move))yield return move;
            lanes.RemoveAll(lane=>lane.Count==0);
        }
    }

    private static Queue<Move> LegalPotionMoves(KernelSession state,Player player,int seat,
        Action<string> unsupported,Func<Move,bool>? allowMove)
    {
        var potions=new Queue<Move>();
        foreach(var bottle in state.UsablePotions(player))
        {
            if(!KernelSession.CanModelPotion(bottle) && !KernelSession.SupportsPotionSelection(bottle))
            {unsupported(bottle.Id.Entry);continue;}
            int slot=CapturedBelt.Slot(state,bottle);
            if(slot<0){unsupported(bottle.Id.Entry+"：缺少实体药水槽");continue;}
            foreach(var target in state.PotionTargets(bottle))
            {
                var move=new Move(seat,MoveKind.Potion,slot,bottle.Id.Entry,target?.CombatId);
                if(allowMove?.Invoke(move)==false)continue;
                if(!KernelSession.RequiresPotionChoiceContract(bottle))potions.Enqueue(move);
                else
                {
                    var picks=state.PotionActions(bottle,target,int.MaxValue,state.Party);
                    if(picks.Count==0)unsupported(bottle.Id.Entry+":menu");
                    for(int i=0;i<picks.Count;i++)potions.Enqueue(move with {PotionChoice=i});
                }
            }
        }
        return potions;
    }

    internal static bool Replay(KernelSession state,TreeStep step,out KernelTeamSearch.Action? shown,out string reason)
    {
        if(step.Move is not {} move || (uint)move.Seat>=(uint)state.Party.Count || step.Digits==null ||
            move.Kind==MoveKind.Card && move.Slot<0 || move.Kind is not (MoveKind.Card or MoveKind.Potion or MoveKind.End))
        {shown=null;reason="动作记录无效";return false;}
        if(!Apply(state,step.Move,step.Digits,out shown,out var receipt,null,out reason)) return false;
        if(step.MatchesReceipt(receipt)) return true;
        reason="选牌菜单或选择已变化";
        return false;
    }
    // Preserve the result of an already playable recording. During import, a
    // native key can replace it only when it reproduces both the input and state.
    internal static bool ReplayRecorded(KernelSession parent,ref KernelSession child,KernelTeamSearch.Action? input,
        ref TreeStep? recipe,out KernelTeamSearch.Action? resolved,out string reason,bool recoverKey=false)
    {
        resolved=null;
        if(recipe==null && input==null){reason="保存的动作与当前盘面不符";return false;}
        bool ok;
        ReplayCoverage.Begin(child);
        try
        {
            if(recipe!=null)return Replay(child,recipe,out resolved,out reason);
            ok=child.ReplayPlanned(input!,int.MaxValue,out reason,out resolved);
        }
        finally{ReplayCoverage.End(resolved);}
        if(ok && !SameLayouts(input!,resolved!)){reason="选牌在原牌堆中的位置已变化";return false;}
        if((ok && !recoverKey) || (!ok && !Menus(input!).Any()))return ok;
        if(PortableMove(parent,input!) is not {} move || MenuDigits(input!) is not {} digits)return ok;

        var native=parent.ForkForReplay();
        KernelTeamSearch.Action? played=null;
        ReplayCoverage.Begin(native);
        try
        {
            if(!Apply(native,move,digits,out played,out var receipt,null,out _) ||
                !RouteComparison.SameAction(input,played) || !SameLayouts(input!,played!))return ok;
            if(ok)
            {
                var seats=parent.Party.Select(p=>p.NetId).ToArray();
                var expected=child.PlanningState(seats);var actual=native.PlanningState(seats);
                if(!expected.Matches(actual) || !expected.HasSameSearchMetadata(actual))return true;
            }
            child=native;recipe=new(move,digits,receipt);resolved=played;reason="";return true;
        }
        finally{ReplayCoverage.End(played);}
    }

    private static IEnumerable<KernelChoice> Menus(KernelTeamSearch.Action action)=>
        (action.Choices??Array.Empty<KernelChoice>()).Concat(action.TurnStartChoices?.Choices??Array.Empty<KernelChoice>());

    private static bool SameLayouts(KernelTeamSearch.Action input,KernelTeamSearch.Action resolved)
    {
        using var observed=Menus(resolved).GetEnumerator();
        foreach(var menu in Menus(input))
        {
            bool present=observed.MoveNext();
            if(ChoiceLayout.For(menu) is not {} saved || menu.Options is not {} options)continue;
            foreach(var card in menu.Cards)
            {
                int at=CardPresentation.MenuIndex(menu,card,options);
                if(at<0)return false;
                bool positional=Enumerable.Range(0,options.Count).Any(i=>options[i].Id==card.Id &&
                    options[i].Upgrade==card.Upgrade && options[i].StateKey==card.StateKey && saved.Runs[i]!=saved.Runs[at]);
                if(!positional)continue;
                if(!present || observed.Current.Options is not {} actualOptions ||
                    ChoiceLayout.For(observed.Current) is not {} actualLayout)return false;
                int actual=CardPresentation.MenuIndex(observed.Current,card,actualOptions);
                if(actual<0 || actualLayout.Source[actual]!=saved.Source[at])return false;
            }
        }
        return true;
    }

    private static Move? PortableMove(KernelSession state,KernelTeamSearch.Action action)
    {
        int seat=0;
        while(seat<state.Party.Count && !ReferenceEquals(state.Party[seat],action.Player))seat++;
        if(seat==state.Party.Count)return null;
        if(action.Card is {} card)
        {
            var hand=state.Hand(action.Player);int slot=-1;
            for(int i=0;i<hand.Count;i++)
                if(ReferenceEquals(hand[i],card)){if(slot>=0)return null;slot=i;}
            return slot<0 || state.CardStateKey(card)!=action.CardStateKey?null:new(seat,MoveKind.Card,slot,action.CardStateKey,action.Target?.CombatId);
        }
        if(action.Potion is {} potion)
        {
            int slot=CapturedBelt.Slot(state,potion);
            if(slot<0 || !state.HoldsPotion(potion))return null;
            return new(seat,MoveKind.Potion,slot,potion.Id.Entry,action.Target?.CombatId);
        }
        return action.EndTurn?new(seat,MoveKind.End,-1,"",null):null;
    }

    private static int[]? MenuDigits(KernelTeamSearch.Action action)
    {
        var digits=new List<int>();
        foreach(var menu in Menus(action))
        {
            if(menu.Options==null || menu.Cards.Count<menu.Minimum || menu.Cards.Count>menu.Maximum)return null;
            digits.Add(menu.Maximum-menu.Cards.Count);
            var remaining=Enumerable.Range(0,menu.Options.Count).ToList();
            foreach(var selected in menu.Cards)
            {
                int option=CardPresentation.MenuIndex(menu,selected,menu.Options);
                int at=remaining.IndexOf(option);
                if(at<0)return null;
                digits.Add(at);remaining.RemoveAt(at);
            }
        }
        int last=digits.FindLastIndex(i=>i!=0);
        return last<0?Array.Empty<int>():digits.GetRange(0,last+1).ToArray();
    }

    internal static TreeStep RebindEquivalent(KernelSession state,TreeStep step,int occurrence)
    {
        var move=step.Move;
        if(move==null || move.Kind!=MoveKind.Card || (uint)move.Seat>=(uint)state.Party.Count)return step;
        var hand=state.Hand(state.Party[move.Seat]);
        if(move.Slot>=0 && move.Slot<hand.Count && state.CardStateKey(hand[move.Slot])==move.Key)return step;
        int first=-1;
        for(int i=0;i<hand.Count;i++)
        {
            if(state.CardStateKey(hand[i])!=move.Key)continue;
            if(first<0)first=i;
            if(occurrence--==0)return step with {Move=move with {Slot=i}};
        }
        return first<0?step:step with {Move=move with {Slot=first}};
    }
    internal static bool TryBindAction(KernelSession state,Move move,bool continueTurnStart,
        out KernelTeamSearch.Action action,out PredictedCard? bound,out string reason)
    {
        action=null!; bound=null; reason="";
        if((uint)move.Seat>=(uint)state.Party.Count){reason="行动者已变化";return false;}
        var p=state.Party[move.Seat];
        if(!continueTurnStart && !state.CanAct(p)) { reason="玩家行动状态变化"; return false; }
        if(move.Kind==MoveKind.End) action=new(p,null,null,EndTurn:true);
        else if(move.Kind==MoveKind.Card)
        {
            var hand=state.SimulatedHand(p);
            if((uint)move.Slot>=(uint)hand.Count || CardChoiceSupport.ChoiceCardKey(hand[move.Slot])!=move.Key)
            { reason="手牌身份变化"; return false; }
            var card=hand[move.Slot];
            if(!state.CardTargets(card).TryResolve(move.Target,out var target)) {reason="卡牌目标变化";return false;}
            int occurrence = 0;
            for (int index = 0; index < move.Slot; index++)
                if (string.Equals(CardChoiceSupport.ChoiceCardKey(hand[index]), move.Key, StringComparison.Ordinal))
                    occurrence++;
            action=new(p,card.Original,target,CardStateKey:move.Key,CardStateOccurrence:occurrence);
            bound=card;
        }
        else
        {
            var bottle=CapturedBelt.At(state,p,move.Slot);
            if(bottle==null || bottle.Id.Entry!=move.Key || !state.HoldsPotion(bottle))
            {reason="药水槽变化";return false;}
            if(!TryTarget(state.PotionTargets(bottle),move.Target,out var target)) {reason="药水目标变化";return false;}
            if(move.PotionChoice<0) action=new(p,null,target,bottle);
            else
            {
                var picks=state.PotionActions(bottle,target,int.MaxValue,state.Party);
                if(move.PotionChoice>=picks.Count){reason="药水选牌变化";return false;}
                action=picks[move.PotionChoice];
            }
        }
        return true;
    }

    internal static bool Apply(KernelSession state,Move move,int[] digits,out KernelTeamSearch.Action? shown,
        out MenuReceipt? receipt,MoveFamily? pending,out string reason,NativeMenuPlan? guide=null,
        bool recordEvidence=true,bool continueTurnStart=false)
    {
        shown=null; receipt=null; reason="";
        if(!TryBindAction(state,move,continueTurnStart,out var action,out var bound,out reason))return false;
        using var menus=new ExactMenus(state,digits,guide:guide);
        bool recordAlternatives = !continueTurnStart;
        try
        {
            KernelTeamSearch.Action resolved;
            if (continueTurnStart)
            {
                if (!state.ContinueRecordedHorizon(int.MaxValue, out reason, out var contract)) return false;
                if (PredictionCoverage.HasUncompensated(state.Simulator))
                { reason = "顺延盘面存在未模拟的效果"; return false; }
                resolved = action with { TurnStartChoices = contract };
            }
            else
            {
                bool applied=bound==null
                    ?state.ForecastCausal(action,int.MaxValue,out reason,out resolved)
                    :state.ForecastBoundCard(action,bound,int.MaxValue,out reason,out resolved);
                if(!applied)return false;
            }
            // Setup and end-of-turn autoplay may request another player's forced
            // end after the normal card/potion completion hook has already run.
            var combat=(SimulatedCombatState)state.Simulator.State.CombatState;
            while(combat.PlayerTurnEndRequested)
            {
                var requested=combat.ConsumePlayerTurnEndRequests();
                if(state.HasTerminal)break;
                int turn=state.TurnNumber;
                foreach(var player in requested)
                {
                    if(state.HasTerminal || turn!=state.TurnNumber)break;
                    if(!state.CanAct(player))continue;
#if !COOPSOLVER_GAME_STABLE
                    combat.PreventTurnReopening(player);
#endif
                    if(!state.EndTurn(player,int.MaxValue,out reason))return false;
                }
                if(combat.PlayerTurnEndRequested && state.TurnNumber==turn)
                {reason="Forced turn end did not settle";return false;}
            }
            if(!menus.Consumed){reason="选牌步骤消失";return false;}
            if(move.PotionChoice<0 && resolved.Potion is {} potion && KernelSession.SupportsPotionSelection(potion))
                resolved=resolved with {Choices=menus.Observed.ToArray(),ChoiceOrdinals=guide?.Digits()??digits};
            shown=resolved;
            if(recordEvidence && (menus.Observed.Count!=0 || resolved.TurnStartChoices?.Choices.Count>0 || move.PotionChoice>=0))
            {
                receipt=new MenuReceipt(menus.Observed,resolved.Choices,resolved.TurnStartChoices);
            }
            recordAlternatives = true;
            return true;
        }
        catch(Exception e) when(e is InvalidOperationException or NotSupportedException or ArgumentException or IndexOutOfRangeException)
        {
            reason=move.Kind+"/"+(move.Key.Split('|')[0])+"："+e.GetBaseException().Message;
            return false;
        }
        finally
        {
            if(pending!=null && recordAlternatives)
                foreach(var next in menus.Alternatives()) pending.Enqueue(next);
        }
    }
    private static bool TryTarget(IReadOnlyList<Creature?> targets,uint? id,out Creature? target)
    {
        foreach(var candidate in targets)
            if(candidate?.CombatId==id) {target=candidate;return true;}
        target=null;
        return false;
    }
}
