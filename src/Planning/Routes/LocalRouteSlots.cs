using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using CoopBots.Kernel;
using Mutex=System.Threading.Mutex;
using Godot;

namespace CoopSolver;

// Each result belongs to the machine that searched it. HUD packets never enter this store.
internal enum LocalRouteRole { Solo, Host, Guest }
internal sealed record LocalBattleRoutes(string Battle,string? OpeningWitness=null,OpeningResult? Opening=null,
    string? LiveWitness=null,OpeningResult? Live=null,string? RunKey=null,double[]? Weights=null)
{
    internal OpeningResult? ForPosition(string? witness)=>witness==null?null:
        witness==OpeningWitness?Opening:witness==LiveWitness?Live:null;
}

internal static class LocalRouteSlots
{
    private sealed record Slots(LocalBattleRoutes? Solo=null,LocalBattleRoutes? Host=null,LocalBattleRoutes? Guest=null)
    {
        internal LocalBattleRoutes? Get(LocalRouteRole role)=>role switch {
            LocalRouteRole.Solo=>Solo,LocalRouteRole.Host=>Host,LocalRouteRole.Guest=>Guest,_=>throw new ArgumentOutOfRangeException(nameof(role))};
        internal Slots With(LocalRouteRole role,LocalBattleRoutes routes)=>role switch {
            LocalRouteRole.Solo=>this with {Solo=routes},LocalRouteRole.Host=>this with {Host=routes},
            LocalRouteRole.Guest=>this with {Guest=routes},_=>throw new ArgumentOutOfRangeException(nameof(role))};
    }

    internal static string FilePath=>ProjectSettings.GlobalizePath("user://coop-solver-routes.json");
    private static Slots Read(string path,bool restoreCaptions=true)
    {
        if(!File.Exists(path))return new();
        var slots=JsonSerializer.Deserialize<Slots>(File.ReadAllBytes(path))??throw new JsonException();
        if(!restoreCaptions)return slots;
        LocalBattleRoutes? Restore(LocalBattleRoutes? battle)=>battle==null?null:battle with {
            Opening=RestoreChoiceCaptions(battle.Opening),Live=RestoreChoiceCaptions(battle.Live)
        };
        return new(Restore(slots.Solo),Restore(slots.Host),Restore(slots.Guest));
    }

    private static OpeningResult? RestoreChoiceCaptions(OpeningResult? result)
    {
        if(result is not {Hud:{Moves:{} original} plan,Seed:{Steps:{} steps}} ||
            original.Length!=steps.Length || !steps.Any(step=>step.Menus.Any(choice=>HudPick.Describe(choice)!=HudChoiceIntent.Choose)))return result;

        HudPick[]? Restore(HudPick[]? picks,IEnumerable<KernelChoice> choices)
        {
            if(picks is not {Length:>0})return picks;
            var intents=choices.Select(HudPick.Describe).ToArray();
            if(picks.Length!=intents.Length || !picks.Where((pick,index)=>pick.Intent!=intents[index]).Any())
                return picks;
            return picks.Select((pick,index)=>pick with {
                Intent=intents[index],Discard=intents[index]==HudChoiceIntent.Discard
            }).ToArray();
        }

        var starts=new Dictionary<int,int>{{plan.Start,0}};
        var moves=original.Select((move,index)=>{
            if(move.NextRound is int round)starts[round]=index+1;
            var transition=steps[index].Turn?.Choices??Array.Empty<KernelChoice>();
            var picks=Restore(move.Picks,(steps[index].Choices??Array.Empty<KernelChoice>()).Concat(transition.Where(Advisor.IsEndChoice)));
            var next=Restore(move.NextPicks,transition.Where(choice=>!Advisor.IsEndChoice(choice)));
            return ReferenceEquals(move.Picks,picks) && ReferenceEquals(move.NextPicks,next)?move:move with {Picks=picks,NextPicks=next};
        }).ToArray();
        if(moves.Zip(original,ReferenceEquals).All(same=>same))return result;
        var graphs=result.RoundGraphs?.Select(graph=>starts.TryGetValue(graph.Round,out int first)?graph with {
            Actions=graph.Actions.Select(action=>{
                int index=first+action.Step;
                if((uint)index>=(uint)moves.Length || ReferenceEquals(moves[index],original[index]))return action;
                var move=moves[index];
                return action with {Move=move,Choices=string.Join("、",move.InlinePicks().Select(pick=>pick.Text(legacy:true)))};
            }).ToArray()
        }:graph).ToArray();
        return result with {Hud=plan with {Moves=moves},RoundGraphs=graphs};
    }
    internal static LocalBattleRoutes? Load(string path,LocalRouteRole role,string battle)=>
        Read(path).Get(role) is {} entry && entry.Battle==battle?entry:null;

    internal static LocalBattleRoutes? Last(string path,LocalRouteRole role)=>Read(path).Get(role);

    internal static LocalBattleRoutes Save(string path,LocalRouteRole role,string battle,string witness,OpeningResult result,bool opening,string? runKey=null)
    {
        if(result.Ending is not {Verified:true} || result.Seed is not {Terminal:true})
            throw new ArgumentException("A complete local route is required.",nameof(result));
        return Change(path,role,battle,runKey,entry=>{
            var previous=entry.ForPosition(witness);
            if(previous!=null && !result.Improves(previous) &&
                !AddsRoundGraphs(result,previous))result=previous;
            var updated=opening
                ?entry with {OpeningWitness=witness,Opening=result,LiveWitness=witness,Live=null}
                :entry with {LiveWitness=witness,Live=result};
            if(opening && entry.LiveWitness!=null && entry.LiveWitness!=witness)
                updated=updated with {LiveWitness=entry.LiveWitness,Live=entry.Live};
            if(!opening && witness==entry.OpeningWitness)
                updated=updated with {Opening=result,Live=null};
            return updated;
        });
    }

    private static bool AddsRoundGraphs(OpeningResult result,OpeningResult previous)=>
        RouteGraphBook.VerifiedGraphCount(result.RoundGraphs)>RouteGraphBook.VerifiedGraphCount(previous.RoundGraphs) &&
        result.Route==previous.Route &&
        JsonSerializer.SerializeToUtf8Bytes(result.Seed).AsSpan()
            .SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(previous.Seed));

    internal static LocalBattleRoutes ClearRoutes(string path,LocalRouteRole role,string battle,string? runKey,double[]? weights)=>
        Change(path,role,battle,runKey,entry=>entry with {
            OpeningWitness=null,Opening=null,LiveWitness=null,Live=null,Weights=weights});

    internal static void SaveWeights(string path,LocalRouteRole role,string battle,string runKey,double[] weights)=>
        Change(path,role,battle,runKey,entry=>entry with {Weights=weights},replaceRoutes:false);

    private static LocalBattleRoutes Change(string path,LocalRouteRole role,string battle,string? runKey,Func<LocalBattleRoutes,LocalBattleRoutes> change,bool replaceRoutes=true)
    {
        // Test clients and two game windows can share a profile. Serialize the whole read-modify-replace.
        using var mutex=new Mutex(false,"CoopSolver.LocalRouteSlots");
        try { if(!mutex.WaitOne(TimeSpan.FromSeconds(1)))throw new IOException("路线文件正在使用"); }
        catch(AbandonedMutexException) {}
        try
        {
            Slots slots;
            bool recover=false;
            try{slots=Read(path,restoreCaptions:false);}
            catch(JsonException){slots=new();recover=true;}
            var entry=slots.Get(role);
            if(entry!=null && entry.RunKey==null && entry.Battle==battle)
                entry=entry with {RunKey=runKey};
            if(entry==null || entry.RunKey!=runKey || replaceRoutes && entry.Battle!=battle)
                entry=new(battle,RunKey:runKey,Weights:runKey!=null && entry?.RunKey==runKey?entry.Weights:null);
            var updated=change(entry);
            if(updated==entry && !recover)return entry;
            var temp=path+".tmp";
            try
            {
                File.WriteAllBytes(temp,JsonSerializer.SerializeToUtf8Bytes(slots.With(role,updated)));
                if(recover)File.Copy(path,path+".invalid",overwrite:true);
                File.Move(temp,path,true);
            }
            finally {if(File.Exists(temp))File.Delete(temp);}
            return updated;
        }
        finally {mutex.ReleaseMutex();}
    }
}
