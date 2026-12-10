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

    internal static void Install(string path)=>file=path;
    private static TraceRoot Root(KernelSession root)=>roots.GetValue(root,_=>new(Interlocked.Increment(ref nextRoot)));
    internal static int? RootId(KernelSession? root)=>root==null?null:Root(root).Id;
    internal static bool SampleReplayError(KernelSession root,string reason)
    {
        var errors=Root(root).ReplayErrors;
        lock(errors)return errors.Count<6 && errors.Add(reason);
    }

    internal static void Write(string kind,object data)
    {
        if(file==null)return;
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
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if(new FileInfo(path) is {Exists:true,Length:>=FileLimit})
                File.Move(path,path+".previous",overwrite:true);
            using var output=new StreamWriter(path,append:true);
            int missed=Interlocked.Exchange(ref dropped,0);
            if(missed>0)output.WriteLine(JsonSerializer.Serialize(new {session,kind="trace_queue_full",dropped=missed}));
            while(queue.TryDequeue(out var entry))
            {
                Interlocked.Decrement(ref pending);
                output.WriteLine(JsonSerializer.Serialize(entry));
            }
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
