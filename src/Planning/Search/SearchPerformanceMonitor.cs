using System;
using System.Diagnostics;

namespace CoopSolver;

internal static class SearchPerformanceMonitor
{
    private static long lastFrame,lastPauseTicks;
    private static bool active;

    internal static void ObserveFrame(bool searching)
    {
        if(!RouteTrace.Detailed)return;
        long now=Stopwatch.GetTimestamp();
        long elapsed=now-lastFrame;
        lastFrame=now;
        if(!searching){active=false;return;}

        long pauseTicks=GC.GetTotalPauseDuration().Ticks;
        if(active && elapsed>=Stopwatch.Frequency/10)
        {
            var heap=GC.GetGCMemoryInfo();
            RouteTrace.Write("search_long_frame",new {
                frameMs=elapsed*1000d/Stopwatch.Frequency,
                gcPauseMs=(pauseTicks-lastPauseTicks)/(double)TimeSpan.TicksPerMillisecond,
                memoryLoadBytes=heap.MemoryLoadBytes,
                heapBytes=heap.HeapSizeBytes,committedBytes=heap.TotalCommittedBytes
            });
        }
        lastPauseTicks=pauseTicks;
        active=true;
    }

}
