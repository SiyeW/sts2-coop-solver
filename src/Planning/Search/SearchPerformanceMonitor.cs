using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace CoopSolver;

internal static class SearchPerformanceMonitor
{
    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        internal uint Size,Load;
        internal ulong Total,Available,Pagefile,AvailablePagefile,Virtual,AvailableVirtual,ExtendedVirtual;
    }

    [DllImport("kernel32.dll")]
    private static extern int GlobalMemoryStatusEx(ref MemoryStatus status);

    private static long lastFrame,lastPauseTicks;
    private static bool active;

    internal static void ObserveFrame(bool searching)
    {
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
                availableBytes=AvailablePhysicalBytes(),
                heapBytes=heap.HeapSizeBytes,committedBytes=heap.TotalCommittedBytes
            });
        }
        lastPauseTicks=pauseTicks;
        active=true;
    }

    private static long? AvailablePhysicalBytes()
    {
        if(!OperatingSystem.IsWindows())return null;
        var status=new MemoryStatus{Size=(uint)Marshal.SizeOf<MemoryStatus>()};
        return GlobalMemoryStatusEx(ref status)!=0?(long)status.Available:null;
    }
}
