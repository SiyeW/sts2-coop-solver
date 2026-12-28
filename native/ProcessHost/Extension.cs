using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Threading;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Combat;

namespace CoopSolverProcess;

[ModInitializer(nameof(Initialize))]
public static class Extension
{
    public static void Initialize()
    {
        bool ok=CoopSolver.ModEntry.RegisterTransport(1,Open);
        Godot.GD.Print("[CoopSolverProcess] registered="+ok);
    }

    private static (Stream,Action) Open(string assembly,Guid module)
    {
        var dir=Path.Combine(Path.GetDirectoryName(typeof(Extension).Assembly.Location)!,"host");
        string name="CoopSolver-"+Guid.NewGuid().ToString("N");
        var start=new ProcessStartInfo(Path.Combine(dir,"CoopSolver.Host.exe")){
            UseShellExecute=false,CreateNoWindow=true,WorkingDirectory=dir,
            RedirectStandardError=true,RedirectStandardOutput=true
        };
        start.Environment.Remove("SENTRY_GODOT_LIB_PATH");
        start.Environment["DOTNET_TieredCompilation"]="1";
        start.Environment["DOTNET_TC_QuickJitForLoops"]="1";
        start.Environment["DOTNET_TieredPGO"]="0";
        start.Environment["COOPSOLVER_PLANNER_PATH"]=assembly;
        start.ArgumentList.Add(Path.GetDirectoryName(typeof(CombatState).Assembly.Location)!);
        start.ArgumentList.Add(name);
        var pipe=new NamedPipeServerStream(name,PipeDirection.InOut,1,PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous|PipeOptions.CurrentUserOnly,65536,65536);
        Process? child=null;
        void Close()
        {
            pipe.Dispose();
            if(child==null)return;
            try{if(!child.HasExited)child.Kill();}finally{child.Dispose();}
        }
        try
        {
            var timer=Stopwatch.StartNew();
            child=Process.Start(start)??throw new IOException("Search process unavailable");
            child.ErrorDataReceived+=(_,e)=>{if(e.Data!=null)Console.Error.WriteLine("[CoopSolverProcess] "+e.Data);};
            child.BeginErrorReadLine();child.BeginOutputReadLine();
            using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(12));
            child.Exited+=OnExit;
            void OnExit(object? _,EventArgs args){try{deadline.Cancel();}catch(ObjectDisposedException){}}
            child.EnableRaisingEvents=true;
            pipe.WaitForConnectionAsync(deadline.Token).GetAwaiter().GetResult();
            byte[] hello=new byte[20];
            pipe.ReadExactlyAsync(hello.AsMemory(),deadline.Token).AsTask().GetAwaiter().GetResult();
            child.Exited-=OnExit;
            if(new Guid(hello.AsSpan(0,16))!=module || BitConverter.ToInt32(hello,16)!=child.Id)
                throw new IOException("Search process version mismatch");
            if(Environment.GetEnvironmentVariable("COOP_BATCH_EVENTS")!=null)Console.Error.WriteLine("[CoopSolverProcess] connected pid="+child.Id+" module="+module+" ms="+timer.ElapsedMilliseconds);
            return (pipe,Close);
        }
        catch(Exception e)
        {
            var status=child==null?"spawn":child.HasExited?"exit="+child.ExitCode:pipe.IsConnected?"hello":"connect";
            Close();
            Console.Error.WriteLine("[CoopSolverProcess] using local search ("+status+"): "+e.Message);
            throw;
        }
    }
}
