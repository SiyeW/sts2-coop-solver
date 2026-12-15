param([Parameter(Mandatory)][string]$Kernel, [switch]$Baseline)
$ErrorActionPreference='Stop'
Add-Type -TypeDefinition @'
using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
public static class TurnRetention {
    public static void Check(string path,bool baseline) {
        var lib=Assembly.LoadFrom(path);
        Type T(string name)=>lib.GetType("CoopBots.Kernel.ReferenceHot."+name,true);
        var arena=T("HotNodeArena");
        var node=T("HotSearchNode");
        var side=T("HotColdSidecar");
        var cold=node.GetField("Cold");
        var score=node.GetField("Score");
        var parent=node.GetField("ParentId");
        var add=arena.GetMethod("AddNode");
        var flags=BindingFlags.NonPublic|BindingFlags.Instance;
        var release=T("HotSearchCoordinator").GetMethod("ReleaseRetiredTurnStates",BindingFlags.NonPublic|BindingFlags.Static);
        var chunk=(int)arena.GetField("ChunkSize",BindingFlags.Public|BindingFlags.Static).GetRawConstantValue();
        var compact=T("HotSearchCoordinator").GetMethod("CompactFrontierStateArena",BindingFlags.NonPublic|BindingFlags.Static);
        if(!baseline && release==null)throw new Exception("missing release method");
        var handle=node.GetField("StateHandle");
        using var main=(IDisposable)Activator.CreateInstance(T("PackedStateArena"),65536);
        using var spare=(IDisposable)Activator.CreateInstance(T("PackedStateArena"),65536);
        var swap=new object[]{null,null,main,spare};
        using(var a=(IDisposable)Activator.CreateInstance(arena)) {
            var chunks=(IList)arena.GetField("_nodeChunks",flags).GetValue(a);
            object Node(int i)=>((Array)chunks[i/chunk]).GetValue(i%chunk);
            var prev=new List<int>();
            int first=1;
            var live=new Dictionary<int,object>();
            for(int turn=0;turn<4;turn++) {
                int start=turn*5000;
                for(int i=start;i<start+5000;i++){
                    object n=Activator.CreateInstance(node);
                    var c=RuntimeHelpers.GetUninitializedObject(side);
                    cold.SetValue(n,c);
                    handle.SetValue(n,Activator.CreateInstance(handle.FieldType,0,0,8));
                    score.SetValue(n,(long)i*37);
                    parent.SetValue(n,i-1);
                    add.Invoke(a,new[]{n});
                }
                var ids=new List<int>{start+4999,start+7,start+4096};
                if(turn==1)ids.Add(7);
                var args=new object[]{a,ids,prev,first};
                live.Clear();
                foreach(int j in ids)live[j]=cold.GetValue(Node(j))??throw new Exception("missing survivor");
                swap[0]=ids; swap[1]=a;
                compact.Invoke(null,swap);
                if(!baseline) release.Invoke(null,args);
                first=(int)args[3];
                int retained=0;
                for(int j=0;j<start+5000;j++){
                    var n=Node(j);
                    if((int)parent.GetValue(n)!=j-1 || (long)score.GetValue(n)!=j*37) throw new Exception("path changed");
                    var c=cold.GetValue(n);
                    if(c!=null)retained++;
                    if(live.TryGetValue(j,out var expected) && c!=expected)throw new Exception("lost survivor");
                    if(j==0 && c==null)throw new Exception("previous pass changed");
                }
                Console.WriteLine($"turn={turn+1} retained={retained} nodes={start+5000}");
                if(retained!=(baseline?start+5000:ids.Count+1)) throw new Exception("stale references");
            }
        }
    }
}
'@
[TurnRetention]::Check((Resolve-Path $Kernel).Path,[bool]$Baseline)
