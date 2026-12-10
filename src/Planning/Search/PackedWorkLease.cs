using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace CoopSolver;

// The dispatcher grants a CPU reservation without waiting for the worker.
// With one CPU its weighted queue alternates waves between the two searches.
internal sealed class PackedWorkLease(bool follow, Func<bool> canRun, SearchTreeMemory memory)
{
    private sealed class Slice
    {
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
    private int grants;
    internal long QueuedTicks=>Interlocked.Read(ref queuedTicks);
    internal int Grants=>Volatile.Read(ref grants);
    private int workers=1;
    internal int Workers=>Volatile.Read(ref workers);

    internal void EnterWave(Stopwatch activeTime,CancellationToken token)
    {
        activeTime.Stop();
        Release();
        token.ThrowIfCancellationRequested();

        var slice=new Slice();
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
                if(!ReferenceEquals(waiting,slice) || !canRun())return;
                int capacity=SearchCapacity.ReservePackedWave(follow,InteractiveSearch.Dispatcher.IsSplit);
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
        memory.WorkerReleased();
    }

    private void Release()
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
                RouteTrace.Write("search_long_wave",new {live=follow,elapsedMs=elapsed*1000d/Stopwatch.Frequency,workers=ended.Workers});
        }
    }
}
