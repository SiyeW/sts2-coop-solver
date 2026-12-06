using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace CoopSolver;

// A background packed wave owns the same serial simulation lane as native
// search and graph replay. The dispatcher stays on its usual weighted queue.
internal sealed class PackedWorkLease(bool follow, Func<bool> canRun, SearchTreeMemory memory)
{
    private sealed class Slice
    {
        internal readonly TaskCompletionSource Granted=new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Released=new(TaskCreationOptions.RunContinuationsAsynchronously);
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
        Interlocked.Add(ref queuedTicks,Stopwatch.GetTimestamp()-queuedAt);
        Interlocked.Increment(ref grants);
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
            long start;
            lock(gate)
            {
                slice.Queued=false;
                if(!ReferenceEquals(waiting,slice) || !canRun())return;
                int capacity=SearchCapacity.ReservePackedWave();
                if(capacity==0)return;
                if(!SearchFramePacing.TryStart())
                {
                    SearchCapacity.ReleasePackedWave();
                    return;
                }
                Volatile.Write(ref workers,SearchFramePacing.UnderPressure?1:capacity);
                waiting=null;
                start=Stopwatch.GetTimestamp();
                slice.Granted.TrySetResult();
            }
            try
            {
                slice.Released.Task.GetAwaiter().GetResult();
            }
            finally
            {
                SearchFramePacing.Finish(start);
                SearchCapacity.ReleasePackedWave();
            }
        },follow);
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
        ended?.Released.TrySetResult();
    }
}
