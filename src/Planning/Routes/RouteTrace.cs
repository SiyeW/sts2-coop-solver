using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using CoopBots.Kernel;

namespace CoopSolver;

internal static class RouteTrace
{
    private const int FileLimit=2*1024*1024,QueueLimit=512;
    private const int EntryLimit=32*1024;
    internal static readonly bool Detailed=Environment.GetEnvironmentVariable("COOP_BATCH_EVENTS")!=null ||
        Environment.GetEnvironmentVariable("COOP_ROUTE_TRACE")=="1";
    private static readonly ConcurrentQueue<object> queue=new();
    private static readonly ConditionalWeakTable<KernelSession,TraceRoot> roots=new();
    private static readonly string session=Guid.NewGuid().ToString("N");
    private static int sequence,nextRoot,pending,writing,dropped,ioReported;
    private static string? file;

    private sealed class TraceRoot(int id)
    {
        internal readonly int Id=id;
        internal readonly HashSet<string> ReplayErrors=new(StringComparer.Ordinal);
    }

    internal static void Install(string path)
    {
        file=path;
        if(File.Exists(path) || File.Exists(path+".previous"))Schedule();
    }
    internal static bool Records(string kind)=>Detailed ||
        kind is "advisor_error" or "search_error" or "search_worker_disconnected" or "retained_route_error" or "live_suffix_difference" or "live_loss_increase" or "opening_promotion_failed";
    private static TraceRoot Root(KernelSession root)=>roots.GetValue(root,_=>new(Interlocked.Increment(ref nextRoot)));
    internal static int? RootId(KernelSession? root)=>root==null?null:Root(root).Id;
    internal static bool SampleReplayError(KernelSession root,string reason)
    {
        var errors=Root(root).ReplayErrors;
        lock(errors)return errors.Count<6 && errors.Add(reason);
    }

    internal static void Write(string kind,object data)
    {
        if(file==null || !Records(kind))return;
        if(Interlocked.Increment(ref pending)>QueueLimit)
        {
            Interlocked.Decrement(ref pending);
            Interlocked.Increment(ref dropped);
            return;
        }
        queue.Enqueue(new {session,seq=Interlocked.Increment(ref sequence),time=DateTimeOffset.UtcNow,kind,data});
        Schedule();
    }

    private static void Schedule()
    {
        if(Interlocked.CompareExchange(ref writing,1,0)==0)_=Task.Run(Drain);
    }

    private static void Drain()
    {
        try
        {
            string path=file!;
            string previous=path+".previous";
            using var mutex=new Mutex(false,"CoopSolver.RouteTrace");
            try {mutex.WaitOne();}
            catch(AbandonedMutexException){}
            try
            {
                // Older builds could write a whole batch after checking the file length.
                if(new FileInfo(path) is {Exists:true,Length:>FileLimit})File.Delete(path);
                if(new FileInfo(previous) is {Exists:true,Length:>FileLimit})File.Delete(previous);
                if(queue.IsEmpty)return;

                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                FileStream? output=null;
                try
                {
                    void Append(byte[] line)
                    {
                        output??=new FileStream(path,FileMode.Append,FileAccess.Write,FileShare.Read);
                        if(output.Position+line.Length+1>FileLimit)
                        {
                            output.Dispose();
                            output=null;
                            File.Move(path,previous,overwrite:true);
                            output=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.Read);
                        }
                        output.Write(line);
                        output.WriteByte((byte)'\n');
                    }
                    int missed=Interlocked.Exchange(ref dropped,0);
                    if(missed>0 && Detailed)
                        Append(JsonSerializer.SerializeToUtf8Bytes(new {session,kind="trace_queue_full",dropped=missed}));
                    for(int i=0;i<QueueLimit && queue.TryDequeue(out var entry);i++)
                    {
                        Interlocked.Decrement(ref pending);
                        var line=JsonSerializer.SerializeToUtf8Bytes(entry);
                        if(line.Length<=EntryLimit || Detailed && line.Length<FileLimit)Append(line);
                    }
                }
                finally{output?.Dispose();}
            }
            finally{mutex.ReleaseMutex();}
        }
        catch(Exception error) when(error is IOException or UnauthorizedAccessException)
        {
            while(queue.TryDequeue(out _))Interlocked.Decrement(ref pending);
            if(Interlocked.Exchange(ref ioReported,1)==0)
                Godot.GD.PrintErr("[CoopSolver] Route trace: "+error.Message);
        }
        finally
        {
            Volatile.Write(ref writing,0);
            if(!queue.IsEmpty)Schedule();
        }
    }
}
