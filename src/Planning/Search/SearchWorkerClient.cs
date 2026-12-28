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
    internal static Func<string,Guid,(Stream,Action)>? Open;
    private sealed class Disconnected(string message):IOException(message);
    private static Connection GetConnection()
    {
        lock(startup)
        {
            if(current is not {Active:true})Volatile.Write(ref current,new Connection());
            return current!;
        }
    }

    internal static long PackedBytes(Guid layout)
        =>Volatile.Read(ref current)?.PackedBytes(layout)??0;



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

    internal static Wire.Message Run(Wire.Search request,Func<Wire.Message,Wire.Message?> consume,CancellationToken stop,PackedWorkLease? lease)
    {
        var connection=GetConnection();
        try{return connection.Search(request,consume,stop,lease:lease);}
        catch(Disconnected) when(connection.External)
        {
            stop.ThrowIfCancellationRequested();
            return GetConnection().Search(request,consume,stop);
        }
    }

    private sealed class Connection
    {
        private readonly SearchWorkerEntry.Worker? worker;
        private readonly Stream? pipe;
        private readonly Action? close;
        internal bool External=>pipe!=null;
        private readonly BlockingCollection<Wire.Message> outgoing=new();
        private readonly ConcurrentDictionary<long,BlockingCollection<Wire.Message>> jobs=new();
        private readonly ConcurrentDictionary<long,Action<bool>> memoryRequests=new();
        private Wire.Footprint[] footprints=[];
        private long nextId;
        private int closed;
        internal bool Active=>Volatile.Read(ref closed)==0;

        internal Connection()
        {
            if(Open is {} open)
            {
                try
                {
                    var assembly=typeof(SearchWorkerClient).Assembly;
                    (pipe,close)=open(assembly.Location,assembly.ManifestModule.ModuleVersionId);
                }
                catch(Exception e)
                {
                    Open=null;
                    RouteTrace.Write("external_worker_unavailable",new {reason=e.GetBaseException().Message});
                }
            }
            if(pipe==null)worker=new(Receive);
            else new Thread(Read){Name="CoopSolver search results",IsBackground=true}.Start();
            var thread=new Thread(Dispatch){Name="CoopSolver search dispatch",IsBackground=true,Priority=ThreadPriority.BelowNormal};
            if(ExecutionContext.IsFlowSuppressed())thread.Start();
            else using(ExecutionContext.SuppressFlow())thread.Start();
        }

        internal CoopBots.Kernel.ReferenceHot.SolverResult? BranchWin(PackedGameplaySearch.Input input)
            =>worker!=null?worker.BranchWin(input):Probe(input,"branch-query",CancellationToken.None)?.Result;

        internal int CountRetained(PackedGameplaySearch.Input input,CancellationToken stop)
            =>worker!=null?worker.CountRetained(input,stop):checked((int)(Probe(input,"count-query",stop)?.Work?.Inherited??0));

        private Wire.Message? Probe(PackedGameplaySearch.Input input,string kind,CancellationToken stop)
        {
            if(input.Battle is not {} battle)return null;
            var request=new Wire.Search(battle.BattleId,battle.LayoutId,SearchMemoryBudget.ConfiguredLimit,
                input.Root.Freeze(),input.Names.Freeze(),input.Damage,Wire.Policy.Capture(input.Policy),false,false);
            try{return Search(request,_=>null,stop,kind);}
            catch(Disconnected){return null;}
        }

        private void Read()
        {
            try
            {
                while(SearchWorkerProtocol.Receive(pipe!) is {} message)Receive(message);
                Fail("Search process exited");
            }
            catch(Exception e){Fail(e.GetBaseException().Message);}
        }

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

        internal Wire.Message Search(Wire.Search request,Func<Wire.Message,Wire.Message?> consume,CancellationToken stop,string kind="start",PackedWorkLease? lease=null)
        {
            stop.ThrowIfCancellationRequested();
            long id=Interlocked.Increment(ref nextId);
            var inbox=new BlockingCollection<Wire.Message>();
            jobs.TryAdd(id,inbox);
            try
            {
                if(!Queue(new(kind,id,Search:request)))throw new Disconnected("Search worker disconnected");
                using var cancel=stop.Register(()=>Queue(new("cancel",id)));
                int recall=0;
                long nextCheck=0;
                int poll=External && lease!=null?20:Timeout.Infinite;
                while(true)
                {
                    if(poll!=Timeout.Infinite && Environment.TickCount64>=nextCheck)
                    {
                        nextCheck=Environment.TickCount64+poll;
                        int requested=lease!.Recall();
                        if((recall&requested)!=requested)
                        {
                            recall|=requested;
                            if(!Queue(new(requested==PackedWorkLease.YieldNow?"recall":"boundary",id)))
                                throw new Disconnected("Search worker disconnected");
                        }
                    }
                    if(!inbox.TryTake(out var message,poll,stop))continue;
                    if(message.Kind=="disconnect")throw new Disconnected(message.Error??"Worker stopped");
                    if(message.Kind is "done" or "error" or "cancelled")return message;
                    if(message.Kind=="wave")recall=0;
                    else if(message.Kind.StartsWith("yield/",StringComparison.Ordinal))recall&=~PackedWorkLease.YieldNow;
                    if(consume(message) is {} reply && !Queue(reply with {Job=id,Reply=message.Reply}))
                        throw new Disconnected("Search worker disconnected");
                }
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

                    if(!Active)break;
                    if(message.Kind=="start" && !jobs.ContainsKey(message.Job))continue;
                    if(pipe!=null)SearchWorkerProtocol.Send(pipe,message);
                    else worker!.Dispatch(message);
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
            if(External)Open=null;
            worker?.CancelAll();
            try{close?.Invoke();}catch{}
            foreach(var pair in jobs)pair.Value.Add(new("disconnect",pair.Key,Error:reason));
            foreach(var pair in memoryRequests)
                if(memoryRequests.TryRemove(pair.Key,out var complete))complete(false);
            Volatile.Write(ref footprints,[]);
            RouteTrace.Write("search_worker_disconnected",new {reason});
        }
    }
}
