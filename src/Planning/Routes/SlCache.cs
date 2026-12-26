using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CoopBots.Kernel;
using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Runs;

namespace CoopSolver;

internal sealed record SavedStep(ulong Seat,string Id,int Slot,string Key,int Occurrence,uint? Target,
    KernelChoice[]? Choices,int[]? Ordinals,KernelTurnStartChoiceContract? Turn,TreeStep? Recipe)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Fee {get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ChoiceLayout?[]? ChoiceLayouts {get;init;}
    internal IEnumerable<KernelChoice> Menus=>(Choices??Array.Empty<KernelChoice>()).Concat(Turn?.Choices??Array.Empty<KernelChoice>());
    internal static ChoiceLayout?[]? Layouts(IEnumerable<KernelChoice> choices)
    {
        var layouts=choices.Select(ChoiceLayout.For).ToArray();
        return layouts.Any(l=>l!=null)?layouts:null;
    }
    internal void RestoreLayouts()
    {
        if(ChoiceLayouts!=null)foreach(var pair in Menus.Zip(ChoiceLayouts))ChoiceLayout.Attach(pair.First,pair.Second);
    }
    internal static SavedStep From(KernelSession origin,KernelTeamSearch.Action a,TreeStep? recipe)=>new(a.Player.NetId,
        a.EndTurn?"end":a.Card?.Id.Entry??a.Potion!.Id.Entry,a.Potion==null?-1:CapturedBelt.Slot(origin,a.Potion),
        a.CardStateKey,a.CardStateOccurrence,a.Target?.CombatId,a.Choices?.ToArray(),a.ChoiceOrdinals?.ToArray(),a.TurnStartChoices,recipe)
        {Fee=a.Card==null?null:CardPresentation.FeeFor(a),ChoiceLayouts=Layouts((a.Choices??Array.Empty<KernelChoice>()).Concat(a.TurnStartChoices?.Choices??Array.Empty<KernelChoice>()))};
    internal KernelTeamSearch.Action? Bind(KernelSession state)
    {
        RestoreLayouts();
        var p=state.Party.FirstOrDefault(p=>p.NetId==Seat);
        if(p==null)return null;
        if(Id=="end")return new(p,null,null,EndTurn:true){TurnStartChoices=Turn};
        var card=Slot<0?state.Hand(p).Where(c=>c.Id.Entry==Id && state.CardStateKey(c)==Key).Skip(Occurrence).FirstOrDefault():null;
        var potion=Slot>=0?CapturedBelt.At(state,p,Slot):null;
        if(card==null && (potion==null || potion.Id.Entry!=Id))return null;
        var targets=card!=null?state.Targets(card):state.PotionTargets(potion!);
        var target=targets.FirstOrDefault(t=>t?.CombatId==Target);
        if(Target!=null && target==null)return null;
        return new(p,card,target,potion,Choices,false,Ordinals,Key,Occurrence){TurnStartChoices=Turn};
    }
}
internal sealed record SeedRoute(SavedStep[] Steps,int Turn,int[] Hp,int EnemyCount,int EnemyHp,int Bottles,bool Terminal,bool Won)
{
    internal static SeedRoute FromLine(KernelSession root,InteractiveSearch.Line line)=>new(
        line.Steps.Select((a,i)=>SavedStep.From(root,a,i<line.Recipes.Length?line.Recipes[i]:null)).ToArray(),
        line.EndTurn,line.Hp,line.EnemyCount,line.EnemyHp,line.Bottles,line.Ending!=null,line.Ending?.Victory==true);
}
internal sealed record CardCopy(string Key,int Occurrence);
internal sealed record TapeAction(ulong Seat,string Kind,string Id,int Slot,uint? Target,CardCopy? Copy=null,int ReadyRound=0)
{
    [System.Text.Json.Serialization.JsonIgnore]
    internal SavedStep? MenuStep {get;init;}
}
internal sealed record TapeGroup(TapeAction[] Actions,string Witness)
{
    [System.Text.Json.Serialization.JsonIgnore]
    internal string? ObservedBoard {get;init;}
    [System.Text.Json.Serialization.JsonIgnore]
    internal MegaCrit.Sts2.Core.Models.CardModel[][]? Hands {get;init;}
}
internal static class SlCache
{
    internal static string FileId(SeedRoute route)=>Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(route)));
    private static string Digest(string text)=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    internal static string BoardText(CombatState live)=>KernelSession.CaptureLivePartyText(live)+"|"+
        string.Join(",",live.Players.Select(CombatManager.Instance.IsPlayerReadyToEndTurn));
    internal static string Witness(CombatState live)=>Digest(BoardText(live));
    internal static TapeGroup CaptureGroup(CombatState live,TapeAction[] actions)
    {
        string text=BoardText(live);
        // Capture before the background matcher starts. The live search
        // session can arrive later, or have advanced by the next frame.
        return new(actions,Digest(text)){ObservedBoard=text,
            Hands=live.Players.Select(p=>p.PlayerCombatState?.Hand.Cards.ToArray()??[]).ToArray()};
    }
    internal static string Difference(TapeGroup group,KernelSession state,string hash)
    {
        if(group.ObservedBoard is not {} expected)return "replayed board "+hash;
        return Difference(expected,BoardText(state));
    }
    internal static string Difference(string expected,string actual)
    {
        int i=0;
        while(i<expected.Length && i<actual.Length && expected[i]==actual[i])i++;
        int from=Math.Max(0,i-42);
        string Near(string value)=>value.Substring(from,Math.Min(100,value.Length-from));
        return $"board differs at {i}: expected [{Near(expected)}], replay [{Near(actual)}]";
    }
    internal static string BoardText(KernelSession state)=>state.PartyStateText()+"|"+string.Join(",",state.Party.Select(state.IsReady));
    internal static string Witness(KernelSession state)=>Digest(BoardText(state));
    internal static void SaveSeed(string dir,SeedRoute seed)
    {
        Directory.CreateDirectory(dir);
        var bytes=JsonSerializer.SerializeToUtf8Bytes(seed);
        var path=Path.Combine(dir,Convert.ToHexString(SHA256.HashData(bytes))+".route");
        if(File.Exists(path))return;
        var temp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try{File.WriteAllBytes(temp,bytes);File.Move(temp,path,true);}
        finally{if(File.Exists(temp))File.Delete(temp);}
    }
    internal static void Append(string dir,string attempt,TapeGroup group)
    {
        Directory.CreateDirectory(dir);
        File.AppendAllText(Path.Combine(dir,attempt+".human"),JsonSerializer.Serialize(group)+"\n");
    }
}

internal sealed partial class BattleExchange
{
    private IEnumerable<bool> MatchGroup(KernelSession state,TapeGroup group,Action<KernelSession,List<TreeStep>> accept,Action<string>? failure=null,Position? observed=null,
        Action<KernelSession,KernelTeamSearch.Action>? connected=null,
        HashSet<MegaCrit.Sts2.Core.Models.CardModel>? originals=null)
    {
        var branch=new List<(KernelSession State,KernelTeamSearch.Action? Input)>();
        var party=state.Party.ToArray();
        KernelSession? matched=null;var chosen=new List<TreeStep>();
        // Equal card names can conceal a different physical copy. Keep the
        // ordinary replay as a fallback, but try the other menu answers first.
        (KernelSession State,List<TreeStep> Steps,List<(KernelSession State,KernelTeamSearch.Action? Input)> Branch)? fallback=null;
        KernelPlanningState? expected=null;
        var seats=party.Select(p=>p.NetId).ToArray();
        int extra=0;
        (KernelSession State,TreeStep[] Steps,string Hash)? candidate=null;
        int farthest=-1;string reason="no matching legal action";
        IEnumerable<bool> Find(KernelSession start,int index,bool known=true)
        {
            if(index==group.Actions.Length)
            {
                var witness=SlCache.Witness(start);
                if(witness==group.Witness)
                {
                    if(chosen.Any(step=>step.Receipt!=null || step.Digits.Length>0) ||
                        group.Actions.Any(a=>a.MenuStep!=null))
                    {
                        // Independently generated cards need the same identity
                        // mapping as Attach, even several turns after generation.
                        originals??=Opening.PlanningState(seats).CardIdentities();
                        if(observed?.SearchRoot?.TryGetTarget(out var actual)==true)
                            expected??=actual.PlanningState(seats);
                        bool same=expected!=null?start.PlanningState(seats).Matches(expected,originals):
                            group.Hands==null || group.Hands.Length==party.Length &&
                            party.Select((p,i)=>start.Hand(p).Where(originals.Contains).SequenceEqual(
                                group.Hands[i].Where(originals.Contains),ReferenceEqualityComparer.Instance)).All(equal=>equal);
                        if(auditTree)RouteTrace.Write("tree_choice",new {same,full=expected!=null,extra});
                        if(!same)
                        {
                            fallback??=(start,new(chosen),new(branch));
                            yield return false;
                            yield break;
                        }
                    }
                    matched=start;
                }
                else if(observed!=null && known && index>0 && candidate==null)
                {
                    candidate=(start,chosen.ToArray(),witness);
                    farthest=index;reason=SlCache.Difference(group,start,witness);
                }
                else if(failure!=null && farthest<index){farthest=index;reason=SlCache.Difference(group,start,witness);}
                yield return false;yield break;
            }
            var want=group.Actions[index];
            if(failure!=null && index>farthest){farthest=index;reason=$"no legal match at action {index+1} ({want.Kind}/{want.Id}, target={want.Target}, slot={want.Slot})";}
            int seat=Array.FindIndex(party,player=>player.NetId==want.Seat);
            if(seat<0)yield break;
            var hand=want.Kind=="card"?start.Hand(party[seat]):Array.Empty<MegaCrit.Sts2.Core.Models.CardModel>();
            if(want.MenuStep is {} saved && saved.Seat==want.Seat && saved.Target==want.Target &&
                saved.Id==(want.Kind=="end"?"end":want.Id) && saved.Slot==want.Slot)
            {
                var child=start.ForkForReplay();
                var recipe=saved.Recipe==null?null:ActionFrontier.RebindEquivalent(child,saved.Recipe,saved.Occurrence);
                var input=recipe==null?saved.Bind(child):null;
                if(ActionFrontier.ReplayRecorded(start,ref child,input,ref recipe,out var played,out _,recoverKey:true) &&
                    recipe!=null && MatchesInput(recipe.Move))
                {
                    chosen.Add(recipe);
                    branch.Add((child,played));
                    foreach(var tick in Find(child,index+1,known))yield return tick;
                    if(matched!=null)yield break;
                    branch.RemoveAt(branch.Count-1);
                    chosen.RemoveAt(chosen.Count-1);
                }
                yield return false;
            }
            int recordedSlot=-1;
            if(want.Copy is {} copy)
            {
                int occurrence=0;
                for(int slot=0;slot<hand.Count;slot++)
                    if(start.CardStateKey(hand[slot])==copy.Key && occurrence++==copy.Occurrence)
                    {
                        recordedSlot=slot;
                        break;
                    }
            }
            var families=new ActionFrontier(start,_=>{},allowMove:MatchesInput).Families
                .Where(family=>MatchesInput(family.Move));
            // Textual board witnesses can be identical after playing either
            // copy. Start with the recorded occurrence; alternate candidates
            // still need the original replay and full board checks.
            if(recordedSlot>=0)families=families.OrderBy(family=>family.Move.Slot!=recordedSlot);
            foreach(var family in families)
            {
                while(!family.Finished)
                {
                    var next=start.ForkForReplay();
                    // The accepted child supplies the opening prefix, including
                    // indirect damage, menu identities and replay risk evidence.
                    KernelTeamSearch.Action? playedMove=null;
                    TreeStep? step;
                    bool expanded;
                    ReplayCoverage.Begin(next);
                    try{expanded=family.Expand(next,out step,out playedMove,out _);}
                    finally{ReplayCoverage.End(playedMove);}
                    if(expanded)
                    {
                        branch.Add((next,playedMove));
                        chosen.Add(step!);
                        foreach(var tick in Find(next,index+1,known && want.MenuStep==null && step!.Digits.Length==0 && (want.Copy==null || recordedSlot==family.Move.Slot)))yield return tick;
                        if(matched!=null)yield break;
                        branch.RemoveAt(branch.Count-1);
                        chosen.RemoveAt(chosen.Count-1);
                    }
                    yield return false;
                }
            }

            bool MatchesInput(Move move) => move.Seat==seat && move.Target==want.Target && (move.Kind switch
            {
                MoveKind.Card=>want.Kind=="card" && hand[move.Slot].Id.Entry==want.Id &&
                    (want.Copy==null || move.Key==want.Copy.Key),
                MoveKind.Potion=>want.Kind=="potion" && move.Slot==want.Slot && move.Key==want.Id,
                _=>want.Kind=="end"
            });
        }
        foreach(var tick in Find(state,0))
        {
            yield return tick;
            // Bound extra work on combinatorial menus. Attach still requires
            // exact identity before accepting a direct return.
            if(fallback!=null && matched==null && ++extra>=32)break;
        }
        if(matched==null && fallback is {} weak)
        {
            matched=weak.State;
            chosen=weak.Steps;
            branch=weak.Branch;
        }
        if(matched!=null)
        {
            if(connected!=null && branch.All(item=>item.Input!=null))
                foreach(var item in branch)connected(item.State,item.Input!);
            accept(matched,chosen);
        }
        else if(observed!=null && candidate is {} replay &&
            TryCorrect(observed,group,replay.State,replay.Hash,out var corrected))
            accept(corrected,replay.Steps.ToList());
        else failure?.Invoke(reason);
    }
}
