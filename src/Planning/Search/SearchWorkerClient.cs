using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MegaCrit.Sts2.Core.Combat;
using Wire=CoopBots.Kernel.ReferenceHot.SearchProcessWire;

namespace CoopSolver;

internal static class SearchWorkerClient
{
    internal sealed class Failed(string message):IOException(message);
    private static readonly object startup=new();
    private static Connection? current;

    internal static long PackedBytes(Guid layout)
        =>Volatile.Read(ref current)?.PackedBytes(layout)??0;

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
        private readonly Process process;
        private readonly NamedPipeServerStream pipe;
        private readonly BlockingCollection<Wire.Message> outgoing=new();
        private readonly ConcurrentDictionary<long,BlockingCollection<Wire.Message>> jobs=new();
        private readonly ConcurrentDictionary<long,Action<bool>> memoryRequests=new();
        private readonly TaskCompletionSource started=new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Wire.Footprint[] footprints=[];
        private long nextId;
        private int closed;
        internal bool Active=>Volatile.Read(ref closed)==0;

        internal Connection()
        {
            var directory=Path.GetDirectoryName(typeof(SearchWorkerClient).Assembly.Location)!;
            var executable=Path.Combine(directory,"CoopSolver.SearchHost.exe");
            var data=Path.GetDirectoryName(typeof(CombatState).Assembly.Location)!;
            string name="CoopSolver-"+Guid.NewGuid().ToString("N");
            pipe=new(name,PipeDirection.InOut,1,PipeTransmissionMode.Byte,
                PipeOptions.CurrentUserOnly|PipeOptions.Asynchronous);
            var start=new ProcessStartInfo(executable){
                UseShellExecute=false,CreateNoWindow=true,
                RedirectStandardOutput=true,RedirectStandardError=true,WorkingDirectory=directory
            };
            // The game exports this after loading its Godot extension. A child
            // has no initialized Godot runtime for the extension to call.
            start.Environment.Remove("SENTRY_GODOT_LIB_PATH");
            start.ArgumentList.Add(data);
            start.ArgumentList.Add(name);
            try{process=Process.Start(start)??throw new InvalidOperationException("No search worker process");}
            catch(Exception error){pipe.Dispose();throw new Failed("Cannot start search worker: "+error.GetBaseException().Message);}
            try{process.PriorityClass=ProcessPriorityClass.BelowNormal;}
            catch(System.ComponentModel.Win32Exception){}
            catch(InvalidOperationException){}
            process.ErrorDataReceived+=(_,args)=>{
                if(args.Data is {Length:>0} line)RouteTrace.Write("worker_diagnostic",new {line});
            };
            process.OutputDataReceived+=(_,args)=>{
                if(args.Data is {Length:>0} line)RouteTrace.Write("worker_diagnostic",new {line});
            };
            process.BeginErrorReadLine();
            process.BeginOutputReadLine();
            process.EnableRaisingEvents=true;
            process.Exited+=(_,_)=>Fail("Search worker exited");
            _=Task.Factory.StartNew(Write,CancellationToken.None,TaskCreationOptions.LongRunning,TaskScheduler.Default);
            _=Task.Factory.StartNew(Read,CancellationToken.None,TaskCreationOptions.LongRunning,TaskScheduler.Default);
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

        internal Wire.Message Search(Wire.Search request,Func<Wire.Message,Wire.Message?> consume,CancellationToken stop)
        {
            try{started.Task.WaitAsync(TimeSpan.FromSeconds(15),stop).GetAwaiter().GetResult();}
            catch(TimeoutException){Fail("Search worker startup timed out");throw new Failed("Search worker startup timed out");}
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

        private void Write()
        {
            try
            {
                started.Task.GetAwaiter().GetResult();
                foreach(var message in outgoing.GetConsumingEnumerable())
                {
                    // A later action can retire a root before its large start
                    // payload reaches the writer. Never delay a cancellation
                    // or the current board by serializing an abandoned one.
                    if(message.Kind=="start" && !jobs.ContainsKey(message.Job))continue;
                    SearchWorkerProtocol.Send(pipe,message);
                }
            }
            catch(Exception error){Fail(error.GetBaseException().Message);}
        }

        private void Read()
        {
            try
            {
                pipe.WaitForConnection();
                var hello=SearchWorkerProtocol.Receive(pipe);
                if(hello==null)throw new Failed("Search worker exited before sending its handshake");
                if(hello.Kind!="hello" || hello.Reply!=Wire.Version)throw new Failed("Search worker version differs");
                started.TrySetResult();
                while(SearchWorkerProtocol.Receive(pipe) is {} message)
                {
                    if(message.Footprints!=null)Volatile.Write(ref footprints,message.Footprints);
                    if(message.Kind is "footprints" or "memory_error")
                    {
                        if(memoryRequests.TryRemove(message.Job,out var complete))complete(message.Kind=="footprints");
                    }
                    else if(jobs.TryGetValue(message.Job,out var inbox))inbox.Add(message);
                }
                Fail("Search worker exited");
            }
            catch(Exception error){Fail(error.GetBaseException().Message);}
        }

        private void Fail(string reason)
        {
            if(Interlocked.Exchange(ref closed,1)!=0)return;
            started.TrySetException(new Failed(reason));
            outgoing.CompleteAdding();
            pipe.Dispose();
            foreach(var pair in jobs)pair.Value.Add(new("error",pair.Key,Error:reason));
            foreach(var pair in memoryRequests)
                if(memoryRequests.TryRemove(pair.Key,out var complete))complete(false);
            Volatile.Write(ref footprints,[]);
            RouteTrace.Write("search_worker_disconnected",new {reason});
            try{if(!process.HasExited)process.Kill();}
            catch(System.ComponentModel.Win32Exception){}
            catch(InvalidOperationException){}
            process.Dispose();
        }
    }
}
