using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace CoopSolver;

// The dispatcher grants a CPU reservation without waiting for the worker.
// With one CPU its weighted queue alternates waves between the two searches.
internal sealed class PackedWorkLease(bool follow, Func<bool,bool> canRun, SearchTreeMemory memory)
{
#if COOP_BENCHMARK
    // Only opt-in benchmark runs may pace transitions across all workers.
    private static readonly int measuredRate=!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("COOP_BATCH_EVENTS"))
        && int.TryParse(
        Environment.GetEnvironmentVariable("COOP_BATCH_TRANSITIONS_PER_SECOND"),out int rate)?Math.Max(0,rate):0;
    private static readonly object measuredRateGate=new();
    private static long measuredNext;
#endif
    private sealed class Slice(string? checkpoint)
    {
        internal readonly string? Checkpoint=checkpoint;
        internal readonly TaskCompletionSource Granted=new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly long RequestedAt=Stopwatch.GetTimestamp();
        internal long StartedAt;
        internal int Workers;
        internal bool Queued;
    }

    private readonly object gate=new();
    private Slice? waiting;
    private Slice? current;
    private long queuedTicks;
#if COOP_BENCHMARK
    private long measuredWork;
#endif
    private int grants;
    internal (string State,long ElapsedMs,int WaveCount) Snapshot()
    {
        var slice=Volatile.Read(ref current);
        if(slice==null)return ("idle",0,Grants);
        long start=Volatile.Read(ref slice.StartedAt);
        return (start==0?"waiting":"granted",
            (long)Stopwatch.GetElapsedTime(start==0?slice.RequestedAt:start).TotalMilliseconds,Grants);
    }
    internal long QueuedTicks=>Interlocked.Read(ref queuedTicks);
    internal int Grants=>Volatile.Read(ref grants);
    private int workers=1;
    internal int Workers=>Volatile.Read(ref workers);

    internal void EnterWave(Stopwatch activeTime,CancellationToken token,string? checkpoint=null,long newTransitions=0)
    {
        activeTime.Stop();
        Release(checkpoint);
        token.ThrowIfCancellationRequested();
#if COOP_BENCHMARK
        WaitForMeasuredRate(newTransitions,token);
#endif
        var slice=new Slice(checkpoint);
        lock(gate)
        {
            current=waiting=slice;
            QueueWaiting();
        }
        long queuedAt=Stopwatch.GetTimestamp();
        slice.Granted.Task.Wait(token);
        long waited=Stopwatch.GetTimestamp()-queuedAt;
        Interlocked.Add(ref queuedTicks,waited);
        Interlocked.Increment(ref grants);
        if(waited>=Stopwatch.Frequency)
            RouteTrace.Write("search_wave_wait",new {live=follow,waitMs=waited*1000d/Stopwatch.Frequency,workers=slice.Workers});
        activeTime.Start();
    }

#if COOP_BENCHMARK
    private void WaitForMeasuredRate(long transitions,CancellationToken token)
    {
        long delta=transitions-measuredWork;
        if(measuredRate==0 || delta<=0)return;
        measuredWork=transitions;
        long now=Stopwatch.GetTimestamp(),next;
        lock(measuredRateGate)
        {
            // Charge the work already done. A new wave can use up to 30 ms
            // worth of unused budget before it waits for the next grant.
            measuredNext=Math.Max(measuredNext,now-Stopwatch.Frequency*30/1000)
                +(long)(delta*(double)Stopwatch.Frequency/measuredRate);
            next=measuredNext;
        }
        if(next<=now)return;
        int delayMs=(int)Math.Min(int.MaxValue,Math.Ceiling((next-now)*1000d/Stopwatch.Frequency));
        if(token.WaitHandle.WaitOne(delayMs))token.ThrowIfCancellationRequested();
    }
#endif
    internal void Wake()
    {
        lock(gate)QueueWaiting();
    }

    private void QueueWaiting()
    {
        if(waiting is not {} slice || slice.Queued)return;
        slice.Queued=true;
        InteractiveSearch.Dispatcher.Post(()=>
        {
            lock(gate)
            {
                slice.Queued=false;
                if(!ReferenceEquals(waiting,slice) || !canRun(slice.Checkpoint!=null))return;
                int capacity=SearchCapacity.ReservePackedWave(follow,InteractiveSearch.Dispatcher.IsSplit,this);
                if(capacity==0)return;
                slice.Workers=capacity;
                slice.StartedAt=Stopwatch.GetTimestamp();
                Volatile.Write(ref workers,capacity);
                waiting=null;
                slice.Granted.TrySetResult();
            }
        },follow,queuedSince:slice.RequestedAt);
    }

    internal void Finish()
    {
        Release();
        SearchCapacity.CancelWait(this);
        memory.WorkerReleased();
    }

    private void Release(string? checkpoint=null)
    {
        Slice? ended;
        lock(gate)
        {
            ended=current;
            current=null;
            if(ReferenceEquals(waiting,ended))waiting=null;
        }
        if(ended is {Workers:>0})
        {
            long elapsed=Stopwatch.GetTimestamp()-ended.StartedAt;
            InteractiveSearch.Dispatcher.Charge(follow,elapsed);
            SearchCapacity.ReleasePackedWave(follow,ended.Workers);
            if(elapsed>=Stopwatch.Frequency)
                RouteTrace.Write("search_long_wave",new {live=follow,elapsedMs=elapsed*1000d/Stopwatch.Frequency,
                    workers=ended.Workers,from=ended.Checkpoint??"wave",to=checkpoint??"boundary"});
        }
    }
}
