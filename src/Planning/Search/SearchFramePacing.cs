using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace CoopSolver;

// Under physical memory pressure, background GC can block allocations on
// the game thread. Keep the search below the physical headroom limit and
// prove the current rate across collections before trying to increase it.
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

    private const int TailWindowFrames=100;
    private const double MinimumShare=0.01;
    private static long nextCheck,nextWork,lastFrame,windowStart,lastCollection,collectionInterval;
    private static int frame,lastGrantedFrame=-1,samples,overdue,backgroundCollections;
    private static int completed,completedAtStart,granted,grantedAtStart,samplesAtTrial;
    private static double memoryShare=1,searchShare=1,stable,failed=1,headroomAtFailure,initial,worst;
    private static double frameTicks=Stopwatch.Frequency/60.0;
    private static bool pressure,active;
    private static BackgroundHeadroomTrend headroomTrend;

    internal static bool UnderPressure=>Volatile.Read(ref searchShare)<1;

    internal static void ObserveFrame(bool searching)
    {
        long now=Stopwatch.GetTimestamp();
        double elapsed=lastFrame==0?0:now-lastFrame;
        lastFrame=now;
        if(!searching)
        {
            active=false;
            return;
        }

        bool starting=!active;
        bool sampled=starting || now>=nextCheck;
        active=true;
        if(sampled)
        {
            nextCheck=now+Stopwatch.Frequency/8;
            memoryShare=ReadMemoryShare();
            int cap=Godot.Engine.MaxFps;
            double fps=cap>0?cap:Godot.DisplayServer.ScreenGetRefreshRate();
            if(fps>0)frameTicks=Stopwatch.Frequency/fps;
        }

        if(memoryShare>=1)
        {
            pressure=false;
            Volatile.Write(ref searchShare,1);
            return;
        }
        Interlocked.Increment(ref frame);
        if(starting || !pressure)
        {
            pressure=true;
            stable=0;
            failed=1;
            headroomAtFailure=0;
            headroomTrend.Reset(GC.GetGCMemoryInfo(GCKind.Background).Index);
            initial=memoryShare;
            backgroundCollections=GC.CollectionCount(2);
            lastCollection=0;
            collectionInterval=0;
            Interlocked.Exchange(ref nextWork,0);
            StartTrial(initial,now);
            return;
        }

        int collections=GC.CollectionCount(2);
        if(collections!=backgroundCollections)
        {
            if(lastCollection!=0)collectionInterval=now-lastCollection;
            lastCollection=now;
            backgroundCollections=collections;
        }

        bool backgroundSample=sampled &&
            headroomTrend.Observe(GC.GetGCMemoryInfo(GCKind.Background).Index,now,memoryShare);
        int work=Volatile.Read(ref completed);
        if(work==completedAtStart && Volatile.Read(ref granted)==grantedAtStart)
        {
            // Idle frames do not validate a search rate.
            windowStart=now;
            return;
        }

        double deadline=2*frameTicks;
        samples++;
        if(elapsed>deadline)
        {
            // A severe frame can miss several presentation slots.
            overdue+=(int)Math.Min(TailWindowFrames,Math.Floor(elapsed/frameTicks)-1);
            worst=Math.Max(worst,elapsed);
        }

        double share=Volatile.Read(ref searchShare);
        if(sampled && share>memoryShare)
        {
            stable=Math.Min(stable,memoryShare);
            StartTrial(memoryShare,now);
            return;
        }

        if(overdue>=2 && overdue*TailWindowFrames>samples)
        {
            double next=stable>0 && stable<share?stable:share*deadline/worst;
            if(share<=failed)
            {
                failed=share;
                headroomAtFailure=memoryShare;
            }
            stable=Math.Min(stable,next);
            StartTrial(next,now);
            return;
        }

        if(backgroundSample && headroomTrend.IsFalling)
        {
            double supported=Math.Max(MinimumShare,share*headroomTrend.SupportedFraction);
            if(supported<share)
            {
                stable=Math.Min(stable,supported);
                StartTrial(supported,now);
                return;
            }
        }

        if(work==completedAtStart || samples<TailWindowFrames || now-windowStart<collectionInterval)return;
        if(overdue>0 || share>=memoryShare || !headroomTrend.CanIncrease(memoryShare,samplesAtTrial))
        {
            RestartObservation(now);
            return;
        }

        stable=share;
        if(headroomAtFailure>0 && memoryShare>=headroomAtFailure+initial)
        {
            failed=1;
            headroomAtFailure=0;
        }
        double proposed=Math.Min(memoryShare,Math.Min(share+initial,(share+failed)*0.5));
        if(proposed>share)StartTrial(proposed,now);
        else RestartObservation(now);
    }

    private static void StartTrial(double share,long now)
    {
        // The frame-credit gate stays active throughout a pressure episode.
        Volatile.Write(ref searchShare,Math.Clamp(share,MinimumShare,Math.BitDecrement(1d)));
        samplesAtTrial=headroomTrend.Samples;
        RestartObservation(now);
    }

    private static void RestartObservation(long now)
    {
        windowStart=now;
        completedAtStart=Volatile.Read(ref completed);
        grantedAtStart=Volatile.Read(ref granted);
        samples=overdue=0;
        worst=0;
    }

    private static double ReadMemoryShare()
    {
        if(!OperatingSystem.IsWindows())return 1;
        long threshold=GC.GetGCMemoryInfo().HighMemoryLoadThresholdBytes;
        var status=new MemoryStatus{Size=(uint)Marshal.SizeOf<MemoryStatus>()};
        if(GlobalMemoryStatusEx(ref status)==0 || threshold<=0 || status.Total<=(ulong)threshold)return 1;
        return Math.Clamp((double)status.Available/(status.Total-(ulong)threshold),MinimumShare,1);
    }

    // The dispatcher serializes admission for both opening and live search.
    internal static bool TryStart()
    {
        if(!UnderPressure)return true;
        if(Stopwatch.GetTimestamp()<Interlocked.Read(ref nextWork))return false;
        int current=Volatile.Read(ref frame);
        if(Interlocked.Exchange(ref lastGrantedFrame,current)==current)return false;
        Interlocked.Increment(ref granted);
        return true;
    }

    internal static void Finish(long begin)
    {
        if(!UnderPressure)return;
        Interlocked.Increment(ref completed);
        double share=Volatile.Read(ref searchShare);
        if(share>=1)return;
        long now=Stopwatch.GetTimestamp();
        // Keep pressure-related breaks proportional to the batch duration.
        long idle=(long)Math.Min((now-begin)*(1/share-1),Stopwatch.Frequency);
        Interlocked.Exchange(ref nextWork,now+idle);
    }
}
