using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Threading;
using Wire=CoopBots.Kernel.ReferenceHot.SearchProcessWire;

namespace CoopSolver;

internal static class SearchWorkerClient
{
    internal sealed class Failed(string message):IOException(message);
    private static readonly object startup=new();
    private static Connection? current;

    internal static long PackedBytes(Guid layout)
        =>Volatile.Read(ref current)?.PackedBytes(layout)??0;

    // Run on the planning dispatcher. A hash hit is only a candidate:
    // require a complete native replay against the actual new position.
    internal static InteractiveSearch.Line? BranchWin(PackedGameplaySearch.Input input,CoopBots.Kernel.KernelSession board)
    {
        if(input.Battle==null || input.Policy.RequiredFirst!=null || input.Policy.RootChoiceFilter!=null ||
            Volatile.Read(ref current) is not {Active:true} connection)return null;
        try
        {
            var result=connection.BranchWin(input);
            if(result?.CombatOutcome!=CoopBots.Kernel.ReferenceHot.HotCombatOutcome.Victory)return null;
            var line=PackedRouteReplay.Convert(board,result,out var failure);
            bool accepted=failure==null && line is {Ending:{Verified:true,Victory:true},Risks.Length:0};
            if(Environment.GetEnvironmentVariable("COOP_BATCH_EVENTS")!=null)
                RouteTrace.Write("branch_win",new {accepted,failure,steps=line?.Steps.Length});
            return accepted?line:null;
        }
        catch(Exception error) when(error is not OutOfMemoryException)
        {
            RouteTrace.Write("branch_win_rejected",new {reason=error.GetBaseException().Message});
            return null;
        }
    }

    internal static int CountRetained(PackedGameplaySearch.Input input,CancellationToken stop)
        =>Volatile.Read(ref current) is {Active:true} connection?connection.CountRetained(input,stop):0;

    internal static void UpdateMemory(Wire.Memory memory,Action<bool>? complete=null)
    {
        var worker=Volatile.Read(ref current);
        if(worker==null || !worker.Active){complete?.Invoke(false);return;}
        worker.UpdateMemory(memory,complete);
    }

    internal static Wire.Message Run(Wire.Search request,Func<Wire.Message,Wire.Message?> consume,CancellationToken stop)
    {
        Connection connection;
        lock(startup)
        {
            if(current is not {Active:true})
                Volatile.Write(ref current,new Connection());
            connection=current!;
        }
        return connection.Search(request,consume,stop);
    }

    private sealed class Connection
    {
        private readonly SearchWorkerEntry.Worker worker;
        private readonly BlockingCollection<Wire.Message> outgoing=new();
        private readonly ConcurrentDictionary<long,BlockingCollection<Wire.Message>> jobs=new();
        private readonly ConcurrentDictionary<long,Action<bool>> memoryRequests=new();
        private Wire.Footprint[] footprints=[];
        private long nextId;
        private int closed;
        internal bool Active=>Volatile.Read(ref closed)==0;

        internal Connection()
        {
            worker=new(Receive);
            var thread=new Thread(Dispatch){Name="CoopSolver search dispatch",IsBackground=true,Priority=ThreadPriority.BelowNormal};
            if(ExecutionContext.IsFlowSuppressed())thread.Start();
            else using(ExecutionContext.SuppressFlow())thread.Start();
        }

        internal CoopBots.Kernel.ReferenceHot.SolverResult? BranchWin(PackedGameplaySearch.Input input)
            =>worker.BranchWin(input);

        internal int CountRetained(PackedGameplaySearch.Input input,CancellationToken stop)
            =>worker.CountRetained(input,stop);

        internal long PackedBytes(Guid layout)
            =>Volatile.Read(ref footprints).FirstOrDefault(item=>item.Layout==layout)?.Bytes??0;

        private bool Queue(Wire.Message message)
        {
            if(!Active)return false;
            try{outgoing.Add(message);return true;}
            catch(InvalidOperationException){return false;}
        }

        internal void UpdateMemory(Wire.Memory memory,Action<bool>? complete)
        {
            long id=Interlocked.Increment(ref nextId);
            if(complete!=null)memoryRequests.TryAdd(id,complete);
            if(!Queue(new("memory",id,Memory:memory)) && memoryRequests.TryRemove(id,out var discarded))
                discarded(false);
        }

        internal Wire.Message Search(Wire.Search request,Func<Wire.Message,Wire.Message?> consume,CancellationToken stop)
        {
            stop.ThrowIfCancellationRequested();
            long id=Interlocked.Increment(ref nextId);
            var inbox=new BlockingCollection<Wire.Message>();
            jobs.TryAdd(id,inbox);
            try
            {
                if(!Queue(new("start",id,Search:request)))throw new Failed("Search worker disconnected");
                using var cancel=stop.Register(()=>Queue(new("cancel",id)));
                foreach(var message in inbox.GetConsumingEnumerable(stop))
                {
                    if(message.Kind is "done" or "error" or "cancelled")return message;
                    if(consume(message) is {} reply && !Queue(reply with {Job=id,Reply=message.Reply}))
                        throw new Failed("Search worker disconnected");
                }
                throw new Failed("Search worker disconnected");
            }
            finally
            {
                jobs.TryRemove(id,out _);
                Queue(new("cancel",id));
            }
        }

        private void Dispatch()
        {
            try
            {
                foreach(var message in outgoing.GetConsumingEnumerable())
                {
                    // An action can retire a board before its search starts.
                    if(!Active)break;
                    if(message.Kind=="start" && !jobs.ContainsKey(message.Job))continue;
                    worker.Dispatch(message);
                }
            }
            catch(Exception error){Fail(error.GetBaseException().Message);}
        }

        private void Receive(Wire.Message message)
        {
            if(!Active)return;
            if(message.Footprints!=null)Volatile.Write(ref footprints,message.Footprints);
            if(message.Kind is "footprints" or "memory_error")
            {
                if(memoryRequests.TryRemove(message.Job,out var complete))complete(message.Kind=="footprints");
            }
            else if(jobs.TryGetValue(message.Job,out var inbox))inbox.Add(message);
        }

        private void Fail(string reason)
        {
            if(Interlocked.Exchange(ref closed,1)!=0)return;
            outgoing.CompleteAdding();
            worker.CancelAll();
            foreach(var pair in jobs)pair.Value.Add(new("error",pair.Key,Error:reason));
            foreach(var pair in memoryRequests)
                if(memoryRequests.TryRemove(pair.Key,out var complete))complete(false);
            Volatile.Write(ref footprints,[]);
            RouteTrace.Write("search_worker_disconnected",new {reason});
        }
    }
}
