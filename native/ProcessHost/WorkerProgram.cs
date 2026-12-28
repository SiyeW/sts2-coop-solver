using System;
using System.IO;
using System.IO.Pipes;
using System.Reflection;

internal static class WorkerProgram
{
    public static int Main(string[] args)
    {
        try
        {
            var path=Environment.GetEnvironmentVariable("COOPSOLVER_PLANNER_PATH")!;
            if(!Path.IsPathFullyQualified(path) || Path.GetFileName(path) is not ("CoopSolver.dll" or "CoopSolver.Planning.dll"))return 2;
            var planner=Assembly.LoadFrom(path);
            var serve=planner.GetType("CoopSolver.SearchWorkerEntry",true)!.GetMethod("Serve",BindingFlags.Public|BindingFlags.Static)!
                .CreateDelegate<Action<Stream>>();
            using var pipe=new NamedPipeClientStream(".",args[0],PipeDirection.InOut,PipeOptions.Asynchronous);
            pipe.Connect(6000);
            pipe.Write(planner.ManifestModule.ModuleVersionId.ToByteArray());
            pipe.Write(BitConverter.GetBytes(Environment.ProcessId));
            serve(pipe);
            return 0;
        }
        catch(Exception error){Console.Error.WriteLine(error);return 1;}
    }
}
