using System;
using System.Collections.Generic;
using System.Linq;
using CoopBots.Kernel;
using MegaCrit.Sts2.Core.Models;

namespace CoopSolver;

internal sealed record SpentPotion(ulong Seat,string Id);
internal sealed record PotionCost(int Loss,int Deaths,int Theft,SpentPotion[] Bottles,GoalResult? Goal=null)
{
    public int[]? SeatLoss {get;init;}
    public int? EnemyHp {get;init;}
    internal int Metric=>EnemyHp??Loss;
    internal bool ManualOnly=>EnemyHp==null && Goal is {Completed:false};
    internal int ComparePriority(PotionCost other)
    {
        int order=EnemyHp.HasValue.CompareTo(other.EnemyHp.HasValue);
        if(order==0 && !EnemyHp.HasValue)order=GoalResult.ComparePriority(Goal,other.Goal);
        if(order==0)order=Metric.CompareTo(other.Metric);
        return order!=0?order:Count.CompareTo(other.Count);
    }
    internal static readonly IComparer<PotionCost> Priority=Comparer<PotionCost>.Create((a,b)=>a.ComparePriority(b));
    internal int Count=>Bottles.Length;
    internal string Key=>(Goal==null?"":$"goal:{Goal.Kind}:{Goal.Lost}:{Goal.Escaped}/")+string.Join("/",Bottles.Select(b=>$"{b.Seat}:{b.Id}"));
    internal static PotionCost From(KernelSession root,InteractiveSearch.Line line)
    {
        var bottles=line.Steps.Where(a=>a.Potion!=null).Select(a=>new SpentPotion(a.Player.NetId,a.Potion!.Id.Entry)).ToList();
        foreach(var p in root.Party)
        {
            var events=DeathSaves.Events(line.Rounds,p.NetId);
            bottles.AddRange(events.Where(e=>e.Potion).Select(e=>new SpentPotion(p.NetId,e.Source)));
        }
        var end=line.Ending!;
        while(bottles.Count<(int)end.ResourcesConsumed)bottles.Add(new(0,""));
        return new(line.Rounds is {Length:>0}?line.Rounds.Sum(r=>r.Loss.Sum()):(int)(root.Party.Sum(p=>root.Hp(p.Creature))-RouteComparison.HealthValue(end)),end.IrreversibleLoss,end.OutstandingStolenResource,
            bottles.OrderBy(b=>b.Seat).ThenBy(b=>b.Id,StringComparer.Ordinal).ToArray(),GoalResult.For(end)){EnemyHp=end.Victory?null:end.RemainingEnemyHp};
    }
    internal int Tier(PotionCost other)=>Deaths!=other.Deaths?Deaths.CompareTo(other.Deaths):Theft.CompareTo(other.Theft);
    // Keep distinct bottle combinations of equal size. A strictly cheaper
    // combination eliminates one with equal or greater loss.
    internal bool Dominates(PotionCost other)
    {
        if(EnemyHp.HasValue!=other.EnemyHp.HasValue)return !EnemyHp.HasValue;
        if(EnemyHp.HasValue)return Count<other.Count && Metric<=other.Metric;
        if(Goal==null && other.Goal==null)return Tier(other)<0 || Tier(other)==0 && Count<other.Count && Loss<=other.Loss;
        if(Goal==null || other.Goal==null || Goal.Kind!=other.Goal.Kind || Goal.Completed!=other.Goal.Completed)return false;
        int objective=Goal.CompareLoss(other.Goal);
        return Deaths<other.Deaths || Deaths==other.Deaths && objective<=0 && Count<=other.Count && Loss<=other.Loss &&
            (Count<other.Count || objective<0 && Bottles.SequenceEqual(other.Bottles));
    }
}
internal sealed record PotionRoute<T>(PotionCost Cost,T Value);
internal sealed class PotionFront<T>
{
    internal PotionRoute<T>[] Rows {get;private set;}=Array.Empty<PotionRoute<T>>();
    internal void ReplaceDisplay(Func<T,T> replace)=>Rows=Rows.Select(r=>r with {Value=replace(r.Value)}).ToArray();
    internal void RemoveWhere(Predicate<T> remove)=>Rows=Rows.Where(r=>!remove(r.Value)).ToArray();
    internal void Clear()=>Rows=Array.Empty<PotionRoute<T>>();
    internal bool Offer(PotionCost cost,T value,Comparison<T> compare)
    {
        string key=cost.Key;
        foreach(var row in Rows)
        {
            if(row.Cost.Dominates(cost))return false;
            if(row.Cost.Key==key && row.Cost.EnemyHp.HasValue==cost.EnemyHp.HasValue && (cost.EnemyHp.HasValue || row.Cost.Tier(cost)==0) &&
                (row.Cost.Metric<cost.Metric || row.Cost.Metric==cost.Metric && compare(value,row.Value)<=0))return false;
        }
        Rows=Rows.Where(r=>r.Cost.Key!=key && !cost.Dominates(r.Cost)).Append(new(cost,value))
            .OrderBy(r=>r.Cost,PotionCost.Priority).ThenBy(r=>r.Cost.Key,StringComparer.Ordinal).ToArray();
        return true;
    }
}
internal sealed class PotionSelection
{
    internal PotionCost? Manual;
    internal PotionRoute<T>? Pick<T>(PotionRoute<T>[] rows,bool keepCurrentAutomatic=false)
    {
        if(rows.Length==0)return null;
        if(Manual?.EnemyHp!=null && rows[0].Cost.EnemyHp==null)Manual=null;
        if(Manual==null)return keepCurrentAutomatic || rows[0].Cost.ManualOnly?null:rows[0];
        var same=rows.FirstOrDefault(r=>r.Cost.Key==Manual.Key);
        if(same!=null){Manual=same.Cost;return same;}
        var next=rows.FirstOrDefault(r=>r.Cost.Dominates(Manual));
        if(next==null && Manual.Goal!=null)next=rows.FirstOrDefault(r=>r.Cost.Goal==Manual.Goal);
        if(next!=null){Manual=next.Cost;return next;}
        Manual=null;
        return keepCurrentAutomatic || rows[0].Cost.ManualOnly?null:rows[0];
    }
}
