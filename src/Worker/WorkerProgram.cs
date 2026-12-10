using System;
using System.IO;
using System.Reflection;

internal static class WorkerProgram
{
    public static int Main(string[] args)
    {
        try
        {
            Environment.SetEnvironmentVariable("SENTRY_GODOT_LIB_PATH",null);
            var path=Path.Combine(Path.GetDirectoryName(typeof(WorkerProgram).Assembly.Location)!,"CoopSolver.Planning.dll");
            var worker=Assembly.LoadFrom(path).GetType("CoopSolver.SearchWorkerEntry",throwOnError:true)!;
            return (int)worker.GetMethod("Run",BindingFlags.Static|BindingFlags.Public)!.Invoke(null,new object[]{args[0]})!;
        }
        catch(Exception error)
        {
            Console.Error.WriteLine(error.GetBaseException());
            return 1;
        }
    }
}
