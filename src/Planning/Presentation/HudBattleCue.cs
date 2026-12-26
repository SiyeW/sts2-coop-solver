using CoopBots.Kernel;
using MegaCrit.Sts2.Core.Combat;
using System;
using System.Linq;

namespace CoopSolver;

// A single local instruction on the current certified board. No scene objects travel on the wire.
internal sealed record HudBattleCue(ulong Player,HudMoveKind Kind,string? SourceId=null,int Slot=-1,
    string? CardDigest=null,int Occurrence=0,uint? TargetId=null,
    [property:System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    NativeOffer[]? Offers=null)
{
    internal static HudBattleCue? From(KernelTeamSearch.Action action,KernelSession origin)
    {
        if(action.EndTurn)return new(action.Player.NetId,HudMoveKind.EndTurn);
        uint? target=action.Target?.CombatId;
        if(action.Target!=null && target==null)return null;
        if(action.Card is {} card && !string.IsNullOrEmpty(action.CardStateKey))
            return new(action.Player.NetId,HudMoveKind.Card,card.Id.Entry,
                CardDigest:HudGraphAction.DigestCardState(action.CardStateKey),Occurrence:action.CardStateOccurrence,TargetId:target);
        if(action.Potion is {} potion && CapturedBelt.Slot(origin,potion) is >=0 and var slot)
            return new(action.Player.NetId,HudMoveKind.Potion,potion.Id.Entry,Slot:slot,TargetId:target);
        return null;
    }

    internal static HudGraphAction? NextGraphAction(HudFrame frame,HudGraph graph,ulong viewer,int? inFlight=null)
    {
        if(frame.Plan==null || graph.Conservative || graph.Round!=frame.Round ||
            frame.ReadyRound==frame.Round && frame.ReadyEnds?.Contains(viewer)==true ||
            frame.PotionMenu?.Prompts.Any(prompt=>prompt.Chooser==viewer)==true)return null;
        int seat=Array.FindIndex(graph.Party,player=>player.Id==viewer);
        var projection=HudRouteProjection.Create(graph,frame.Plan,frame.Executed,frame.ReadyRound,
            frame.ReadyEnds??Array.Empty<ulong>(),frame.PotionMenu);
        var next=projection.Actions.FirstOrDefault(action=>action.Seat==seat);
        if(next==null || projection.Waits.Contains(next.Step) ||
            frame.Executed?.PendingChoiceSteps?.Contains(next.Step)==true ||
            inFlight is int step && graph.Dependencies.Any(edge=>edge.Before==step && edge.After==next.Step))
            return null;
        return next;
    }

    internal static HudBattleCue? FromGraph(CombatState room,HudGraph graph,HudGraphAction action,ulong viewer)
    {
        if(action.Move is not {} move)return null;
        uint? target=action.EnemyTargetId;
        if(move.Target is {Seat:>0} ally && ally.Seat<=graph.Party.Length)
            target=room.Players.FirstOrDefault(player=>player.NetId==graph.Party[ally.Seat-1].Id)?.Creature.CombatId;
        if(move.Target!=null && target==null)return null;
        return move.Kind switch
        {
            HudMoveKind.EndTurn=>new(viewer,HudMoveKind.EndTurn),
            HudMoveKind.Card when move.Card is {} card && action.CardStateDigest is {} digest &&
                action.CardOccurrence is int occurrence=>new(viewer,HudMoveKind.Card,card.Id,
                    CardDigest:digest,Occurrence:occurrence,TargetId:target),
            HudMoveKind.Potion when move.Potion is {Key:{} key} && key.EndsWith(".title",StringComparison.Ordinal) &&
                ResolvePotionSlot(room,viewer,key[..^6],move.PotionSlot) is int slot=>
                new(viewer,HudMoveKind.Potion,key[..^6],Slot:slot,TargetId:target),
            _=>null
        };
    }

    private static int? ResolvePotionSlot(CombatState room,ulong viewer,string id,int? displayed)
    {
        if(displayed is int slot)return slot-1;
        var player=room.Players.FirstOrDefault(seat=>seat.NetId==viewer);
        if(player==null)return null;
        var matches=Enumerable.Range(0,player.PotionSlots.Count)
            .Where(i=>player.GetPotionAtSlotIndex(i)?.Id.Entry==id).Take(2).ToArray();
        return matches.Length==1?matches[0]:null;
    }
}
