using System;
using System.Collections.Generic;
using System.Linq;
using CoopBots.Kernel;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Creatures;

namespace CoopSolver;

internal sealed partial class Advisor
{
    private readonly Dictionary<Creature,Action<int,int>> hpObservers=new();
    private readonly Dictionary<ulong,int> lostHp=new(),healedHp=new(),battleStartMaxHp=new();
    private int PastLoss(ulong seat)=>lostHp.GetValueOrDefault(seat);
    private (int Lost,int Recovered) ReadObservedHealth(ulong seat)
        => (PastLoss(seat),healedHp.GetValueOrDefault(seat));
    private void WatchHealth(CombatState? room)
    {
        foreach(var (creature,handler) in hpObservers)creature.CurrentHpChanged-=handler;
        hpObservers.Clear();lostHp.Clear();healedHp.Clear();battleStartMaxHp.Clear();
        if(room==null)return;
        foreach(var player in room.Players)
        {
            battleStartMaxHp[player.NetId]=player.Creature.MaxHp;
            void Change(int before,int after)
            {
                if(after<before)lostHp[player.NetId]=PastLoss(player.NetId)+before-after;
                if(after>before)healedHp[player.NetId]=healedHp.GetValueOrDefault(player.NetId)+after-before;
            }
            hpObservers.Add(player.Creature,Change);player.Creature.CurrentHpChanged+=Change;
        }
    }

    private sealed record DisplayedPotion(OpeningResult Result,InteractiveSearch.Line? Line);
    private readonly PotionFront<DisplayedPotion> potions=new();
    private readonly PotionSelection openingPotion=new(),livePotion=new();
    private object? potionRoot,lastOffers,lastPromotions,lastSaved;
    private DisplayedPotion? displayedPotion;
    private static int CompareDisplay(DisplayedPotion a,DisplayedPotion b)=>ComparePotionResults(a.Result,b.Result);
    internal static int ComparePotionResults(OpeningResult a,OpeningResult b)=>RouteComparison.CompareRecommendations(
        a.Ending!,a.Steps,b.Ending!,b.Steps,a.Hud?.Rounds,b.Hud?.Rounds,
        a.Hud?.BattleGoal??a.Hud?.Goal,b.Hud?.BattleGoal??b.Hud?.Goal);

    internal static PotionCost SavedCost(OpeningResult result)
    {
        var plan=result.Hud!;var steps=result.Seed!.Steps;
        var bottles=steps.Where(s=>s.Slot>=0).Select(s=>new SpentPotion(s.Seat,s.Id))
            .Concat(plan.Party.SelectMany(s=>DeathSaves.Events(plan.Rounds,s.Id).Where(e=>e.Potion).Select(e=>new SpentPotion(e.Seat,e.Source))))
            .OrderBy(b=>b.Seat).ThenBy(b=>b.Id,StringComparer.Ordinal).ToArray();
        return new(plan.Party.Sum(s=>s.ToEnd??0),result.Ending!.IrreversibleLoss,result.Ending.OutstandingStolenResource,bottles,plan.Goal){EnemyHp=result.Ending.Victory?null:result.Ending.RemainingEnemyHp};
    }
    private OpeningResult[] PotionSnapshot()=>root!=null && ReferenceEquals(potionRoot,root)
        ?potions.Rows.Select(row=>row.Value.Result).Where(result=>result.IsPotionRoute).ToArray()
        :Array.Empty<OpeningResult>();

    private readonly List<(OpeningResult Route,PausedRoute Job)> potionReplays=new();
    private readonly Dictionary<OpeningResult,int> nextPotionStep=new(ReferenceEqualityComparer.Instance);
    private (OpeningResult Source,PausedRoute Job)? omittedPotion;
    private object? checkedPotionRows;

    // Only deliberate uses have a step to omit. Automatic revivals are outcomes:
    // let the game trigger them again, then compare the complete per-seat ledger.
    private static bool NoExtraResources(OpeningResult prior,OpeningResult candidate)
    {
        static IEnumerable<string> Items(OpeningResult route)
        {
            foreach(var step in route.Seed!.Steps)
                if(step.Slot>=0)yield return $"{step.Seat}:use:{step.Id}";
            foreach(var seat in route.Hud!.Party)
            {
                if(seat.DiesAtEnd)yield return $"{seat.Id}:dead";
                foreach(var e in DeathSaves.Events(route.Hud.Rounds,seat.Id))
                    yield return $"{seat.Id}:revive:{e.Potion}:{e.Source}";
            }
        }
        return AllowedItems(Items(prior),Items(candidate));
    }

    private void CheckPotionUses()
    {
        if(omittedPotion is {} pending)
        {
            var (previous,job)=pending;
            if(!job.Done)return;
            omittedPotion=null;
            if(ReferenceEquals(job.Root,root) && job.Result is {Ending:{Verified:true,Victory:true},Risks.Length:0} line &&
                potions.Rows.Any(row=>ReferenceEquals(row.Value.Result,previous)))
            {
                var original=SavedCost(previous);
                var result=RouteRecord(line);
                var cost=SavedCost(result);
                if(result.IsPotionRoute && cost.Goal==original.Goal && cost.Tier(original)==0 &&
                    cost.Loss<=original.Loss && cost.Count<original.Count &&
                    NoExtraResources(previous,result) && potions.Offer(cost,new(result,line),CompareDisplay))
                {
                    if((owner??this).exchange is {} battle && (Follow?livePosition:battle.At(0)) is {} position)
                        battle.OfferAlternative(position,result.Seed!);
                    (owner??this).nextHud=0;
                }
            }
        }
        if(ReferenceEquals(checkedPotionRows,potions.Rows))return;
        foreach(var prior in nextPotionStep.Keys.ToArray())
            if(!potions.Rows.Any(row=>ReferenceEquals(row.Value.Result,prior)))nextPotionStep.Remove(prior);
        foreach(var row in potions.Rows)
        {
            var result=row.Value.Result;
            if(row.Value.Line==null || row.Cost.EnemyHp!=null || row.Cost.Count==0 || !result.IsPotionRoute)continue;
            var seed=result.Seed!;
            int i=nextPotionStep.GetValueOrDefault(result);
            while(i<seed.Steps.Length && seed.Steps[i].Slot<0)i++;
            nextPotionStep[result]=i+1;
            if(i>=seed.Steps.Length || seed.Steps.Length<=1)continue;
            var shorter=seed with {Steps=seed.Steps.Where((_,index)=>index!=i).ToArray()};
            omittedPotion=(result,new PausedRoute(root!,null,null,null,null,"",localSeed:shorter));
            return;
        }
        checkedPotionRows=potions.Rows;
    }

    private void ResetPotionRoot()
    {
        foreach(var item in potionReplays)item.Job.Cancelled=true;
        if(omittedPotion is {} pending)pending.Job.Cancelled=true;
        omittedPotion=null;checkedPotionRows=null;nextPotionStep.Clear();
        potionReplays.Clear();
        potions.Clear();displayedPotion=null;potionRoot=root;lastOffers=lastPromotions=lastSaved=null;
    }

    private void RestorePotionOptions(string witness,OpeningResult[]? memory=null)
    {
        if(root==null || board==null)return;
        if(!ReferenceEquals(root,potionRoot))ResetPotionRoot();
        var local=owner??this;
        var disk=local.localRoutes?.OptionsFor(witness);
        if(disk==null && memory is not {Length:>0})return;
        if(savedResult is {IsPotionRoute:true} best)
            potions.Offer(SavedCost(best),new(best,shownLine),CompareDisplay);
        foreach(var row in (disk??Array.Empty<OpeningResult>()).Concat(memory??Array.Empty<OpeningResult>()))
        {
            if(!row.IsPotionRoute || row.Hud!.Start!=root.TurnNumber ||
                GoalResult.KindAt(root)!=CombatGoal.None && row.Hud.Goal==null)continue;
            var restored=RefreshArchivedDisplay(row);
            potions.Offer(SavedCost(restored),new(restored,null),CompareDisplay);
        }
        foreach(var option in potions.Rows)
        {
            var row=option.Value.Result;
            if(ReferenceEquals(row,savedResult) || option.Value.Line!=null)continue;
            local.dependencyGraphs.Restore(row.Hud!,row.RoundGraphs);
            potionReplays.Add((row,new PausedRoute(root,null,null,null,null,witness,localSeed:row.Seed)));
        }
    }

    private void BindPotionReplays()
    {
        for(int i=potionReplays.Count-1;i>=0;i--)
        {
            var (route,job)=potionReplays[i];
            if(!job.Done)continue;
            potionReplays.RemoveAt(i);
            if(!ReferenceEquals(job.Root,root) || !potions.Rows.Any(r=>ReferenceEquals(r.Value.Result,route)))continue;
            var seed=route.Seed!;
            if(job.Result is not {Ending.Verified:true} line || line.Ending.Victory!=seed.Won ||
                line.EnemyHp!=seed.EnemyHp || line.EnemyCount!=seed.EnemyCount || line.Bottles!=seed.Bottles ||
                !line.Hp.SequenceEqual(seed.Hp) || line.Steps.Length!=seed.Steps.Length)
            {
                potions.RemoveWhere(value=>ReferenceEquals(value.Result,route));
                continue;
            }
            potions.ReplaceDisplay(value=>ReferenceEquals(value.Result,route)?value with {Line=line}:value);
            (owner??this).dependencyGraphs.Track(route.Hud!,job.Root,line);
        }
    }

    private void SyncPotionRoutes()
    {
        if(!ReferenceEquals(root,potionRoot))
        {
            ResetPotionRoot();
            if(Follow && capturedWitness!=null)RestorePotionOptions(capturedWitness);
        }
        BindPotionReplays();
        if(root==null || board==null)return;
        if(!ReferenceEquals(lastSaved,savedResult))
        {
            lastSaved=savedResult;
            if(savedResult is {ResourceScoreVersion:>=3,Ending:{Verified:true},Hud:not null,Seed:{Terminal:true}} saved)
                potions.Offer(SavedCost(saved),new(saved,shownLine),CompareDisplay);
        }
        var before=potions.Rows;
        DisplayedPotion? upgrade=null;
        void Import(PotionRoute<InteractiveSearch.Line>[]? rows,ref object? seen,bool publish)
        {
            if(rows==null || ReferenceEquals(seen,rows))return;
            seen=rows;
            foreach(var row in rows)
            {
                if(!Follow && exchange?.Contradicted(row.Value)==true)continue;
                if(potions.Rows.Any(r=>ReferenceEquals(r.Value.Line,row.Value) || r.Cost.Dominates(row.Cost)))continue;
                var result=RouteRecord(row.Value);
                if(!potions.Offer(row.Cost,new(result,row.Value),CompareDisplay))continue;
                // Options are verified independently of the worker's primary.
                // A better opening must reach the same publication and save
                // path even while the panel is hidden or a live suffix is shown.
                if(!Follow && ReferenceEquals(board,hudRoom) && result.CanReplaceOpening(upgrade?.Result??savedResult))
                    upgrade=new(result,row.Value);
                if(publish && (owner??this).exchange is {} source && (Follow?livePosition:source.At(0)) is {} position)
                    source.OfferAlternative(position,result.Seed!);
            }
        }
        if(SearchPresentation is {} snapshot)
            Import(snapshot.Options,ref lastOffers,true);
        if(!Follow)Import(exchange?.OpeningOptions,ref lastPromotions,false);
        CheckPotionUses();
        if(upgrade is {Line:{} line})RenderLine(line,upgrade.Result);
        else if(!ReferenceEquals(before,potions.Rows) && savedResult is {IsPotionRoute:true} best &&
            (Follow?capturedWitness:openingWitness) is {} witness && !(owner??this).FollowingHost)
            QueueRouteArchive(best,witness,!Follow || witness==owner?.openingWitness);
    }

    private PotionRoute<DisplayedPotion>[] MenuWithPrefix(PotionRoute<DisplayedPotion>[] rows)
    {
        if(rows.Length==0)return rows;
        var prefix=(exchange?.SpentPotions??Array.Empty<SpentPotion>()).Concat(
            (root?.Party??Array.Empty<MegaCrit.Sts2.Core.Entities.Players.Player>()).SelectMany(p=>
                PrefixFairies(liveAdvisor?.livePosition?.PastRevives,p.NetId))).ToArray();

        if(prefix.Length==0 && rows.All(row=>row.Value.Result.Hud is {BattleGoal:null,BattleParty:null}))return rows;
        return rows.Select(row=>row with {Cost=row.Cost with {
            Loss=row.Value.Result.Hud?.BattleParty?.Sum(s=>s.ToEnd??0)??row.Cost.Loss,
            Goal=row.Value.Result.Hud?.BattleGoal??row.Cost.Goal,
            Bottles=prefix.Concat(row.Cost.Bottles).OrderBy(b=>b.Seat).ThenBy(b=>b.Id,StringComparer.Ordinal).ToArray()
        }}).OrderBy(r=>r.Cost,PotionCost.Priority).ToArray();
    }
    private static IEnumerable<SpentPotion> PrefixFairies(DeathSaves.Entry? entry,ulong id)
    {
        for(;entry!=null;entry=entry.Previous)
            if(entry.Event is {Potion:true} e && e.Seat==id)yield return new(id,e.Source);
    }

    private HudFrame PotionView(HudFrame frame,bool live,PotionSelection first,PotionSelection second,bool saveSelection,
        PendingHand? choice,HudPlan? openingPlan,HudPlan? livePlan)
    {
        if(saveSelection){playbackCandidate=null;playbackRoot=null;}
        if(frame.Hidden)return frame;
        var side=liveAdvisor!;
        var liveSource=sharedOpening?this:side;
        var opening=frame.Opening;var realtime=frame.Realtime;var plan=frame.Plan;
        bool openingOnlyPlayback=sharedOpening && realtime?.End==null && opening?.End!=null;
        if(saveSelection && choice==null)playbackRoot=liveSource.root;
        if(saveSelection && (realtime?.End!=null || openingOnlyPlayback))playbackCandidate=liveSource.savedResult;
        void Apply(bool current,Advisor source,PotionSelection selection,ref HudBest? row)
        {
            if(row is not {Outcome:"胜" or "败"} || current && !sharedOpening && (source.waitingForStable || source.completedInputs.Count!=0) && choice==null)return;
            var rows=current && choice!=null?choice.PotionRows:source.potions.Rows;
            bool suffix=current && (!sharedOpening || choice!=null);
            if(row.Outcome=="胜" && rows.FirstOrDefault()?.Cost.EnemyHp!=null)return;
            if(suffix)rows=MenuWithPrefix(rows);
            PotionCost[] DisplayOptions()=>rows.Select(r=>r.Cost with {SeatLoss=((suffix?r.Value.Result.Hud!.BattleParty:null)??r.Value.Result.Hud!.Party)
                .Select(s=>s.ToEnd??0).ToArray()}).ToArray();
            bool preserveAutomatic=(!current || choice==null) && source.shownLine?.PackedResult!=null;
            // Never let a stale primary hide a better verified objective outcome.
            if(preserveAutomatic && row.Outcome=="胜" && rows.Length>0)
            {
                var best=rows[0].Cost;
                int objective=GoalResult.ComparePriority(best.Goal,row.Goal);
                if(objective!=0)preserveAutomatic=objective>0;
                else if(row.Party.Length>0 && row.Party.All(p=>p.ToEnd.HasValue))
                {
                    int loss=row.Party.Sum(p=>p.ToEnd!.Value);
                    preserveAutomatic=best.Loss>loss ||
                        best.Loss==loss && best.Count>=row.Party.Sum(p=>p.Potions);
                }
            }
            var picked=selection.Pick(rows,keepCurrentAutomatic:preserveAutomatic);
            if(picked==null)
            {
                if(selection.Manual==null && row.Goal is {Completed:false} &&
                    rows.Length>0 && rows[0].Cost.ManualOnly)
                {
                    var options=DisplayOptions();
                    var seats=row.Party.Select(s=>s with {ToEnd=null,Potions=null,DiesAtEnd=false}).ToArray();
                    row=row.WithoutRoute() with {Options=options,Party=seats,PotionKey=null};
                    if(current)livePlan=null;else openingPlan=null;
                    if(current==live)plan=null;
                    if(saveSelection && (current || openingOnlyPlayback))playbackCandidate=null;
                    if(saveSelection && (!current || !sharedOpening || live))source.displayedPotion=null;
                }
                else if(preserveAutomatic)
                {
                    // The head and plan already describe the solver's primary.
                    row=row with {Options=DisplayOptions(),PotionKey=null};
                    if(saveSelection && (!current || !sharedOpening || live))
                        source.displayedPotion=null;
                }
                return;
            }
            var entry=picked.Value;var hud=entry.Result.Hud!;
            if(current)livePlan=hud;
            else openingPlan=hud;
            if(saveSelection && (current || openingOnlyPlayback))playbackCandidate=entry.Result;
            if(saveSelection && (!current || !sharedOpening || live))source.displayedPotion=entry;
            var party=suffix?(hud.BattleParty??hud.Party).Select(s=>s with {
                Recovered=s.Recovered+healedHp.GetValueOrDefault(s.Id)}).ToArray():hud.Party;
            bool same=ReferenceEquals(hud,source.savedResult?.Hud) || choice!=null && ReferenceEquals(hud,choice.Display);
            var reference=current && choice!=null?choice.Rendered?.Ending:source.savedResult?.Ending;
            bool comparable=picked.Cost.Goal!=null?row.Exhausted:reference is {Verified:true} &&
                entry.Result.Ending is {Verified:true} outcome && outcome.Victory==reference.Victory &&
                RouteComparison.Compare(outcome,reference)==0;
            int lowerBound=selection.Manual!=null && hud.Party.All(seat=>seat.Potions==0)?
                Math.Max(row.AnyPotionLossFloor,row.NoPotionLossFloor):row.AnyPotionLossFloor;
            row=row with {Outcome=hud.Outcome,Party=party,End=hud.End,Pv=same?row.Pv:entry.Line?.Steps.Length>0 && source.root!=null && choice==null?source.meter.BranchVisits(source.root,entry.Line.Steps[0]):null,Discovered=entry.Line is {FoundAt:>=0}?Compact(entry.Line.FoundAt):same?row.Discovered:null,
                MinimumLossProven=comparable && hud is {Risks.Length:0} && row.MinimumLossProven,ZeroLossProven=HasZeroLossWin(entry.Result.Ending,hud),
                HpLossProven=choice==null && lowerBound>0 && ProvesHpLoss(entry.Result.Ending,hud,lowerBound),
                ProofCoverage=comparable?row.ProofCoverage:null,
                ProofPercent=comparable?row.ProofPercent:null,ProofBlocked=comparable && row.ProofBlocked,
                Options=DisplayOptions(),PotionKey=selection.Manual?.Key,Goal=picked.Cost.Goal};
            if(current==live)plan=hud;
        }
        Apply(false,this,first,ref opening);Apply(true,liveSource,second,ref realtime);
        if(sharedOpening && choice==null && opening!=null && realtime!=null && first.Manual?.Key==second.Manual?.Key)
            realtime=opening with {LossRevision=realtime.LossRevision,LossIncreased=realtime.LossIncreased};
        if(saveSelection)
        {
            TraceRecommendation(hudRoom,false,openingPlan,opening);
            TraceRecommendation(hudRoom,true,live?plan:livePlan,realtime);
        }
        var visible=live?realtime:opening;
        return frame with {Opening=opening,Realtime=realtime,Live=live,Plan=plan,Pv=visible?.Pv,Visits=visible?.Visits??frame.Visits,Rate=visible?.Rate??frame.Rate};
    }
    private void SelectPotion(bool live,PotionCost? cost)
    {
        if(FollowingHost)return;
        if(live && playback!=null)StopPlayback();
        (live?livePotion:openingPotion).Manual=cost;
        if(showLive!=live){showLive=live;switchRequested=true;}
        nextHud=0;
    }
}
