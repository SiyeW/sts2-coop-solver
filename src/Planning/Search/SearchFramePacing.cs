using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace CoopSolver;

// On Windows, the runtime can make an allocating game thread wait for
// background GC when physical memory crosses its high-load threshold.
internal static class SearchFramePacing
{
    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        internal uint Size,Load;
        internal ulong Total,Available,Pagefile,AvailablePagefile,Virtual,AvailableVirtual,ExtendedVirtual;
    }

    [DllImport("kernel32.dll")]
    private static extern int GlobalMemoryStatusEx(ref MemoryStatus status);

    private static long nextCheck,nextWork;
    private static int frame,lastGrantedFrame=-1;
    private static double searchShare=1;

    internal static bool UnderPressure=>Volatile.Read(ref searchShare)<1;

    internal static void ObserveFrame()
    {
        long now=Environment.TickCount64;
        if(now>=nextCheck)
        {
            nextCheck=now+125;
            double share=1;
            if(OperatingSystem.IsWindows())
            {
                var info=GC.GetGCMemoryInfo();
                var memory=new MemoryStatus{Size=(uint)Marshal.SizeOf<MemoryStatus>()};
                if(GlobalMemoryStatusEx(ref memory)!=0 && info.HighMemoryLoadThresholdBytes>0 &&
                    memory.Total>(ulong)info.HighMemoryLoadThresholdBytes)
                {
                    ulong reserve=memory.Total-(ulong)info.HighMemoryLoadThresholdBytes;
                    share=Math.Clamp((double)memory.Available/reserve,0.01,1);
                }
            }
            Volatile.Write(ref searchShare,share);
        }
        if(UnderPressure)Interlocked.Increment(ref frame);
    }

    // The dispatcher serializes admission for both opening and live search.
    internal static bool TryStart()
    {
        if(!UnderPressure)return true;
        if(Stopwatch.GetTimestamp()<Interlocked.Read(ref nextWork))return false;
        int current=Volatile.Read(ref frame);
        return Interlocked.Exchange(ref lastGrantedFrame,current)!=current;
    }

    internal static void Finish(long begin)
    {
        double share=Volatile.Read(ref searchShare);
        if(share>=1)return;
        long now=Stopwatch.GetTimestamp();
        // Scale the break by the actual batch duration, and bound it so a
        // long GC pause cannot keep an otherwise runnable search idle.
        long idle=(long)Math.Min((now-begin)*(1/share-1),Stopwatch.Frequency);
        Interlocked.Exchange(ref nextWork,now+idle);
    }
}
