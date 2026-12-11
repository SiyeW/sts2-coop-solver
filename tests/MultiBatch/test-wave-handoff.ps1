# Run in a fresh pwsh process. Exercise the production dispatcher and lease
# without booting Godot, the search worker or the game.
$ErrorActionPreference = 'Stop'
$source = Join-Path $PSScriptRoot '../../src/Planning/Search'
$capacity = Get-Content -Raw -LiteralPath "$source/SearchCapacity.cs"
$dispatcher = Get-Content -Raw -LiteralPath "$source/InteractiveSearch.cs"
$lease = Get-Content -Raw -LiteralPath "$source/PackedWorkLease.cs"
$code = @"
#nullable enable
using System;
using System.Linq;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
namespace CoopSolver;
static class Godot { public static class GD { public static void PrintErr(string msg)=>Console.Error.WriteLine(msg); } }
static class RouteTrace { public static void Write(string kind,object detail) {} }
sealed class SearchTreeMemory { public void WorkerReleased() {} }
static class SimulationMeter { public const int RateWindowMs=2000; }
$($capacity.Substring($capacity.IndexOf('internal static class SearchCapacity'),$capacity.IndexOf('    internal static void SetAndSave')-$capacity.IndexOf('internal static class SearchCapacity')))
    internal static int OpeningPercent=50;
$($capacity.Substring($capacity.IndexOf('    // Opening and live workers')))
$($dispatcher.Substring($dispatcher.IndexOf('internal sealed class InteractiveSearch'),$dispatcher.IndexOf('    internal sealed record Line')-$dispatcher.IndexOf('internal sealed class InteractiveSearch')))
}
$($lease.Substring($lease.IndexOf('internal sealed class PackedWorkLease')))
public static class WaveTest
{
    static void Run(bool holderLive,bool cancel,int cores)
    {
        SearchCapacity.Limit=cores;
        InteractiveSearch.Dispatcher.Split(true);
        using var timeout=new CancellationTokenSource(5000);
        using var attempted=new ManualResetEventSlim();
        var holder=new PackedWorkLease(holderLive,_=>true,new());
        var other=new PackedWorkLease(!holderLive,_=>{attempted.Set();return true;},new());
        var clock=new Stopwatch();
        holder.EnterWave(clock,timeout.Token);
        var request=Task.Run(()=>{try{other.EnterWave(new Stopwatch(),timeout.Token);return true;}
            catch(OperationCanceledException){return false;} finally{other.Finish();}});
        try
        {
            if(!attempted.Wait(1500))throw new Exception("No other request");
            if(cores==1 && request.Wait(75))throw new Exception("CPU overcommitted");
            if(cancel)timeout.Cancel();
            if(cores==1)holder.Finish();
            if(!request.Wait(1200))throw new Exception("Pending side never scheduled after release, live="+!holderLive);
            if(request.Result==cancel)throw new Exception("Wrong cancellation result");
            if(!cancel && other.Grants!=1)throw new Exception("Missing or duplicated grant");
        }
        finally{timeout.Cancel();if(cores!=1)holder.Finish();request.Wait(1000);}
    }

    static void Continuous(int percent)
    {
        SearchCapacity.Limit=1;
        SearchCapacity.OpeningPercent=percent;
        InteractiveSearch.Dispatcher.Split(false);
        InteractiveSearch.Dispatcher.Split(true);
        using var stop=new CancellationTokenSource(6000);
        int count=0,active=0;
        int[] samples=new int[2];
        long[] elapsed=new long[2];
        Task Pump(int side)=>Task.Factory.StartNew(()=>{
            var lease=new PackedWorkLease(side==1,_=>true,new());
            var clock=new Stopwatch();
            try
            {
                while(!stop.IsCancellationRequested)
                {
                    lease.EnterWave(clock,stop.Token,samples[side]%3==0?null:"expand");
                    if(Interlocked.Increment(ref active)!=1)throw new Exception("Reservation overlap");
                    long began=Stopwatch.GetTimestamp();
                    Thread.Sleep(6);
                    elapsed[side]+=Stopwatch.GetTimestamp()-began;
                    samples[side]++;
                    Interlocked.Decrement(ref active);
                    if(Interlocked.Increment(ref count)>=120)stop.Cancel();
                }
            }
            catch(OperationCanceledException) when(stop.IsCancellationRequested){}
            finally{lease.Finish();}
        },TaskCreationOptions.LongRunning);
        Task.WaitAll(Pump(0),Pump(1));
        double actual=100.0*elapsed[0]/(elapsed[0]+elapsed[1]);
        Console.WriteLine($"requested {percent}% opening, measured {actual:F1}%, slices {samples[0]} + {samples[1]}");
        if(count<120 || Math.Abs(percent-actual)>7)throw new Exception("Starved or incorrect share");
    }

    static void ResumeInFlight()
    {
        SearchCapacity.Limit=1;
        using var timeout=new CancellationTokenSource(5000);
        bool allowNew=true;
        var lease=new PackedWorkLease(false,resume=>resume||allowNew,new());
        var clock=new Stopwatch();
        try
        {
            lease.EnterWave(clock,timeout.Token);
            allowNew=false;
            lease.EnterWave(clock,timeout.Token,"restore");
            if(lease.Grants!=2)throw new Exception("Suspended work did not resume");
        }
        finally{lease.Finish();}
    }

    public static void Check()
    {
        ResumeInFlight();
        Run(false,false,1);
        Run(true,false,1);
        Run(false,true,1);
        Run(false,false,1);
        if(SearchCapacity.Available>=2)Run(true,false,2);
        Continuous(50);Continuous(85);Continuous(15);
        Console.WriteLine("PASS: both directions, cancellation, reuse, parallel lanes when available");
    }
}
"@
Add-Type -TypeDefinition $code -Language CSharp
[CoopSolver.WaveTest]::Check()
