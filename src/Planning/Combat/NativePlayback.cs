using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Actions;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Runs;

namespace CoopSolver;

internal sealed partial class Advisor
{
    // The executor owns only the outstanding action. Ask the visible, verified
    // search result for the next input after every settled board.
    private sealed class NativePlayback(string route,int loss)
    {
        internal int Index=NativeBridge.ActionIndex;
        internal int Ceiling=loss;
        internal string? Expected;
        internal readonly Queue<(string Menu,int[] Slots)> Picks=new();
        internal string[] Budget=ReadItems(route);
        private static string[] ReadItems(string route){
            using var doc=JsonDocument.Parse(route);
            return Items(doc.RootElement);
        }
        internal static string[] Items(JsonElement line)=>line.GetProperty("moves").EnumerateArray()
            .Where(x=>x.GetProperty("slot").GetInt32()<=-3)
            .Select(x=>x.GetProperty("id").GetString()!).ToArray();
    }

    private void AdvanceNativePlayback(Playback run,NativePlayback auto,long now)
    {
        var room=run.Room;
        var actor=room.Players.Single();
        if(!NativeBridge.Owns(room)||NativeBridge.Failed||tickError!=null){
            StopPlayback("自动打牌已停止：无法核实当前局面");return;
        }
        if(!searchEnabled||resultsHidden){StopPlayback(manual:true);return;}
        if(CombatManager.Instance.IsEnding)return;
        if(now-run.SentAt>30000){StopPlayback("自动打牌已停止：动作或路线复核超时");return;}
        if(run.Pending is {} pending){
            if(pending.Exception!=null||pending.State==GameActionState.Canceled){
                StopPlayback("自动打牌已停止：动作未完成");return;
            }
            if(NativeAutoMenu.Current() is {} prompt){
                if(!ReferenceEquals(run.Menu?.Identity,prompt.Identity)){
                    if(!auto.Picks.TryDequeue(out var pick)){
                        StopPlayback("自动打牌已停止：意外的选牌");return;
                    }
                    prompt.BindNative(pick.Menu,pick.Slots,actor);
                    run.Menu=prompt;
                }
                run.Menu!.Advance();return;
            }
            run.Menu=null;
            if(pending.State!=GameActionState.Finished||!NativeInputSettled(room))return;
            if(auto.Picks.Count!=0||auto.Index!=NativeBridge.ActionIndex||
                auto.Expected==null||NativeBridge.Snapshot(room)!=auto.Expected){
                StopPlaybackForDeparture();return;
            }
            run.Pending=null;auto.Expected=null;run.SentAt=now;
        }
        if(!NativeInputSettled(room)||CombatManager.Instance.PlayerActionsDisabled||
           NOverlayStack.Instance?.Peek()!=null||SelectingHand)return;
        if(auto.Index!=NativeBridge.ActionIndex){StopPlaybackForDeparture();return;}
        if(NativeBridge.Playable(room,hudFrame!) is not {} route)return;
        if(!NativeBridge.CurrentMatches(room)){StopPlaybackForDeparture();return;}
        using var doc=JsonDocument.Parse(route);
        var line=doc.RootElement;
        var items=NativePlayback.Items(line);
        if(hudFrame?.Plan?.TeamLoss is not int loss){StopPlayback("自动打牌已停止：无法核实当前局面");return;}
        if(loss>auto.Ceiling){StopPlayback("自动打牌已停止：当前局面无法沿原损失路线继续");return;}
        if(!AllowedItems(auto.Budget,items)){StopPlayback("自动打牌已停止：需要使用计划外的药水");return;}
        var first=line.GetProperty("moves")[0];
        int slot=first.GetProperty("slot").GetInt32();
        var id=first.GetProperty("id").GetString();
        uint? targetId=first.GetProperty("targetId").ValueKind==JsonValueKind.Number?first.GetProperty("targetId").GetUInt32():null;
        var target=room.Creatures.FirstOrDefault(c=>targetId.HasValue&&c.CombatId==targetId);
        if(targetId.HasValue&&target==null){StopPlaybackForDeparture();return;}
        GameAction move;
        if(slot==-1)move=new EndPlayerTurnAction(actor,actor.PlayerCombatState!.TurnNumber);
        else if(slot<=-3){
            var potion=actor.GetPotionAtSlotIndex(-3-slot);
            if(potion==null||potion.Id.Entry!=id||!potion.IsValidTarget(target)){StopPlaybackForDeparture();return;}
            move=new UsePotionAction(potion,target,true);
        }else{
            var card=actor.PlayerCombatState!.Hand.Cards.ElementAtOrDefault(slot);
            if(card==null||card.Id.Entry!=id||card.CurrentUpgradeLevel!=first.GetProperty("up").GetInt32()||
                !card.CanPlayTargeting(target)){StopPlaybackForDeparture();return;}
            move=new PlayCardAction(card,target);
        }
        foreach(var pick in line.GetProperty("menus").EnumerateArray())
            auto.Picks.Enqueue((pick.GetProperty("Menu").GetString()!,pick.GetProperty("Slots").Deserialize<int[]>()!));
        auto.Expected=line.GetProperty("expected").GetString();
        auto.Index++;auto.Ceiling=loss;auto.Budget=slot<=-3?items.Skip(1).ToArray():items;
        run.SentAt=now;run.Pending=move;
        RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(move);
    }
}
