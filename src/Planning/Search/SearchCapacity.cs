using System;
using System.Collections.Generic;
using System.Threading;
using System.Linq;

namespace CoopSolver;

// One serial coordinator is shared by both modes. Additional lanes only own
// private simulation forks; their completed proposals return to the owner.
internal static class SearchCapacity
{
    private sealed class Lane
    {
        internal readonly AutoResetEvent Wake=new(false);
        internal Action<int>? Job;
        internal Lane(int id)
        {
            var thread=new Thread(()=>
            {
                while(true)
                {
                    Wake.WaitOne();
                    try{Job!(id);}
                    catch(Exception error) when(error is not OutOfMemoryException)
                    {Godot.GD.PrintErr("[CoopSolver] Parallel rollout worker: "+error);}
                    finally
                    {
                        PackedWorkLease[] wake;
                        lock(lanes){Job=null;wake=TakeWaiters();}
                        foreach(var lease in wake)lease.Wake();
                    }
                }
            }){Name="CoopSolver rollout "+(id+2),IsBackground=true,Priority=ThreadPriority.BelowNormal};
            if(ExecutionContext.IsFlowSuppressed())thread.Start();
            else using(ExecutionContext.SuppressFlow())thread.Start();
        }
    }
    private static readonly List<Lane> lanes=new();
    internal static readonly int Available=Math.Max(1,Environment.ProcessorCount);
    private const int DefaultCores=1;
    private static int limit=DefaultCores;
    internal static long Started;
    internal static int Limit{get=>Volatile.Read(ref limit);set=>Volatile.Write(ref limit,Math.Clamp(value,1,Available));}
    internal static void SetAndSave(int limit)
    {
        Limit=limit;var cfg=new Godot.ConfigFile();cfg.Load("user://coop-solver-window.cfg");
        cfg.SetValue("search","cores",Limit);cfg.Save("user://coop-solver-window.cfg");
    }
    internal const int MinimumLimitMb=100;
    private static readonly int[] memoryLimits={0,MinimumLimitMb,250,500,750,1000,2500,5000};
    private const int DefaultLimitMb=1000;
    private static int memoryLimitMb=DefaultLimitMb;
    internal static int MemoryLimitMb=>Volatile.Read(ref memoryLimitMb);
    internal static void SetMemoryLimit(int mb)
    {
        if(!memoryLimits.Contains(mb))throw new ArgumentOutOfRangeException(nameof(mb));
        Volatile.Write(ref memoryLimitMb,mb);
        var cfg=new Godot.ConfigFile();cfg.Load("user://coop-solver-window.cfg");
        cfg.SetValue("search","tree_limit_mb",mb);cfg.Save("user://coop-solver-window.cfg");
    }
    internal static void BindMemory(InlineMenus menus,Godot.Button memory)
    {
        var items=memoryLimits.Select(mb=>new InlineMenus.Item(mb,mb==0?Ui.Text("ui.107"):
            mb<1000?$"{mb} MB":(mb/1000d).ToString("0.0",System.Globalization.CultureInfo.InvariantCulture)+" GB")).ToArray();
        menus.Bind(memory,memory.Name+"Menu",items,()=>MemoryLimitMb,SetMemoryLimit);
    }
    private const int DefaultOpeningPercent=50;
    private static int openingPercent=DefaultOpeningPercent;
    internal static int LiveOpeningPercent {get;private set;}=DefaultOpeningPercent;
    internal static int OpeningPercent=>Volatile.Read(ref openingPercent);
    internal static bool SerialPartyMoves {get;private set;}
    internal static void SetSerialPartyMoves(bool enabled)
    {
        SerialPartyMoves=enabled;
        var cfg=new Godot.ConfigFile();cfg.Load("user://coop-solver-window.cfg");
        cfg.SetValue("hud","serial_party_moves",enabled);cfg.Save("user://coop-solver-window.cfg");
    }
    private static volatile bool keepEqualRecommendations;
    internal static bool KeepEqualRecommendations=>keepEqualRecommendations;

    internal static void SetKeepEqualRecommendations(bool enabled)
    {
        if(keepEqualRecommendations==enabled)return;
        keepEqualRecommendations=enabled;
        var cfg=new Godot.ConfigFile();cfg.Load("user://coop-solver-window.cfg");
        cfg.SetValue("search","keep_equal_recommendations",enabled);cfg.Save("user://coop-solver-window.cfg");
    }
    internal static void SetOpeningPercent(int value,bool persist=true)
    {
        Volatile.Write(ref openingPercent,Math.Clamp(value,0,100));
        if(OpeningPercent<100)LiveOpeningPercent=OpeningPercent;
        if(!persist)return;
        var cfg=new Godot.ConfigFile();cfg.Load("user://coop-solver-window.cfg");
        cfg.SetValue("search","live_opening_percent",LiveOpeningPercent);
        cfg.SetValue("search","opening_percent",OpeningPercent);cfg.Save("user://coop-solver-window.cfg");
    }
    internal static void Load()
    {
        var cfg=new Godot.ConfigFile();if(cfg.Load("user://coop-solver-window.cfg")==Godot.Error.Ok)
        {
            int initial=cfg.GetValue("search","memory_reserve_percent",1).AsInt32()==0?0:DefaultLimitMb;
            int mb=cfg.GetValue("search","tree_limit_mb",initial).AsInt32();
            if(mb is >0 and <MinimumLimitMb)mb=MinimumLimitMb;
            Volatile.Write(ref memoryLimitMb,memoryLimits.Contains(mb)?mb:DefaultLimitMb);
            Limit=cfg.GetValue("search","cores",DefaultCores).AsInt32();
            SerialPartyMoves=cfg.GetValue("hud","serial_party_moves",false).AsBool();
            keepEqualRecommendations=cfg.GetValue("search","keep_equal_recommendations",false).AsBool();
            openingPercent=Math.Clamp(cfg.GetValue("search","opening_percent",DefaultOpeningPercent).AsInt32(),0,100);
            LiveOpeningPercent=openingPercent<100?openingPercent:Math.Clamp(
                cfg.GetValue("search","live_opening_percent",DefaultOpeningPercent).AsInt32(),0,99);
        }
    }
    // Opening and live workers can each own a part of the core budget.
    private static int openingPacked,livePacked;
    // Failed reservations remain pending until capacity changes. Register in
    // the same critical section as the capacity test to avoid a lost wakeup.
    private static readonly HashSet<PackedWorkLease> waiting=new();
    private static PackedWorkLease[] TakeWaiters()
    {
        if(waiting.Count==0)return [];
        var leases=waiting.ToArray();
        waiting.Clear();
        return leases;
    }
    internal static void CancelWait(PackedWorkLease lease)
    {
        lock(lanes)waiting.Remove(lease);
    }
    internal static int ReservePackedWave(bool follow,bool split,PackedWorkLease lease)
    {
        lock(lanes)
        {
            int limit=Limit;
            int room=limit-openingPacked-livePacked-lanes.Count(lane=>lane.Job!=null);
            int allocation=limit*OpeningPercent;
            if(split && allocation%100==0 && allocation>0 && allocation<limit*100)
            {
                int opening=allocation/100;
                int sideRoom=follow?limit-opening-livePacked:opening-openingPacked;
                room=Math.Min(room,sideRoom);
            }
            else if(openingPacked+livePacked>0)room=0;
            if(room<=0){waiting.Add(lease);return 0;}
            waiting.Remove(lease);
            if(follow)livePacked+=room;else openingPacked+=room;
            return room;
        }
    }
    internal static void ReleasePackedWave(bool follow,int workers)
    {
        PackedWorkLease[] wake;
        lock(lanes)
        {
            if(follow)livePacked-=workers;else openingPacked-=workers;
            wake=TakeWaiters();
        }
        // Wake takes the lease gate, so never call it under the capacity lock.
        foreach(var lease in wake)lease.Wake();
    }

    internal static bool TryRun(Action<int> job)
    {
        int count=Limit-1;
        if(count==0)return false;
        lock(lanes)
        {
            if(openingPacked!=0 || livePacked!=0)return false;
            for(int i=0;i<count;i++)
            {
                if(i==lanes.Count)lanes.Add(new(i));
                if(lanes[i].Job!=null)continue;
                lanes[i].Job=job;Interlocked.Increment(ref Started);lanes[i].Wake.Set();return true;
            }
        }
        return false;
    }
}
