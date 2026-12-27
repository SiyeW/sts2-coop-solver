using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using HarmonyLib;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Models;

namespace CoopSolverModSupport;

[ModInitializer(nameof(Initialize))]
public static class Extension
{
    public static void Initialize()
    {
        bool registered = CoopSolver.ModEntry.RegisterSolver(1, Create);
        Godot.GD.Print(registered ? "[CoopSolverModSupport] Registered v1" : "[CoopSolverModSupport] Registration rejected");
    }

    private static readonly SolverFactory Create = () =>
    {
      var mods=ModManager.GetLoadedMods().Where(m=>m.manifest?.affectsGameplay==true).SelectMany(m=>m.assemblies).ToHashSet();
      var patches=new List<int[]>();
      var sources=new List<Assembly>();
      var ordering=new List<object>();
      int Source(Assembly a){
          if(!sources.Contains(a))sources.Add(a);
          return sources.IndexOf(a);
      }
      var models=ModelDb.All.Where(m=>mods.Contains(m.GetType().Assembly))
          .Select(m=>new {index=Source(m.GetType().Assembly),type=m.GetType().FullName,id=m.Id.ToString()}).ToArray();
      var game=typeof(ModManager).Assembly;
      foreach(var method in Harmony.GetAllPatchedMethods().ToArray()){
        if(method.Module!=game.ManifestModule)continue;
        var p=Harmony.GetPatchInfo(method);if(p==null)continue;
        int group=0;
        foreach(var set in new[]{p.Prefixes,p.Postfixes,p.Transpilers,p.Finalizers}){
          group++;
          foreach(var a in set){
            var own=a.PatchMethod.Module.Assembly;
            if(!mods.Contains(own))continue;
            patches.Add([method.MetadataToken,a.PatchMethod.MetadataToken,group,Source(own),a.priority]);
            ordering.Add(new {owner=a.owner,before=a.before,after=a.after});
          }
        }
      }
      if(sources.Count==0 || sources.Any(a=>a.IsDynamic || !File.Exists(a.Location)))return null;
      var paths=sources.Select(a=>a.Location).ToArray();
      var origins=sources.Select(a=>{
          var m=ModManager.GetLoadedMods().First(x=>x.assemblies.Contains(a)).manifest!;
          return new {m.id,m.name,m.version};
      }).ToArray();
      var manifest=JsonSerializer.Serialize(new {models,ordering,origins});
      var data=Path.GetDirectoryName(game.Location);

      var lib=Path.Combine(Path.GetDirectoryName(typeof(Extension).Assembly.Location)!,"native");
      if(!File.Exists(Path.Combine(lib,"Engine.dll")))return null;
      return callbacks => {
        var alc=new AssemblyLoadContext("CoopSolverModSupport");

        var driver=alc.LoadFromAssemblyPath(Path.Combine(lib,"Engine.dll"));
        var api=driver.GetType("Preview",true)!;
        api.GetField("Flexible")!.SetValue(null,callbacks.Flexible);
        api.GetField("Memory")!.SetValue(null,callbacks.Memory);
        api.GetField("Cores")!.SetValue(null,callbacks.Cores);
        api.GetField("Alternative")!.SetValue(null,callbacks.Alternative);
        api.GetField("Metrics")!.SetValue(null,callbacks.Metrics);
        api.GetMethod("StartParty")!.Invoke(null,[data,paths,manifest,game,patches.ToArray(),
            callbacks.Next, callbacks.Take, callbacks.Show, callbacks.Info, callbacks.Enabled,
            callbacks.Stale, callbacks.OpeningPercent, callbacks.Reject, callbacks.Progress]);
      };
    };
}
