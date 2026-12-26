using System.Reflection;
using System.Runtime.Loader;

public static class Preview{
 public static Action<string> Trace;
 public static Func<long> Memory;
 public static Func<int> Cores;
 public static Func<bool> Flexible;
 public static Action<long,long> Metrics;
 public static Action<int,string,string> Alternative;
 public static bool Restart; public static string Save,Header; public static Func<bool> Enabled,Stale; public static Func<int> OpeningPercent;
 public static Action<int,string,string,long> Suggest;
 public static Action<int,long,long,bool> Progress;
 public static void Start(string directory,string path,Assembly host,int[][] patches,Func<string[]> next,Func<string> take,Action<int,string,string,long> show,Action<string> info,Func<bool> enabled,Func<bool> stale,Func<int> percent)=>
    StartParty(directory,path==null?[]:[path],null,host,patches,next,take,show,info,enabled,stale,percent);
 public static void StartParty(string directory,string[] paths,string manifest,Assembly host,int[][] patches,Func<string[]> next,Func<string> take,Action<int,string,string,long> show,Action<string> info,Func<bool> enabled,Func<bool> stale,Func<int> percent,Action<string> reject=null,Action<int,long,long,bool> onProgress=null){ Progress=onProgress; OpeningPercent=percent;Enabled=enabled;Stale=stale;
    Suggest=show; Trace=Environment.GetEnvironmentVariable("COOP_TEST_TURN_ENGINE")=="1"?info:null;


    var context=new RuleContext(paths.Select(Path.GetDirectoryName).Prepend(directory).Distinct().ToArray());
    using var scope=context.EnterContextualReflection();
    var harmonyLocal=context.LoadFromAssemblyPath(Path.Combine(directory,"0Harmony.dll"));
    Headless.Load(context, directory,noRendering:true);

    var assembly=Headless.Load(context,directory,true);
    if(AssemblyLoadContext.GetLoadContext(assembly)!=context)throw new Exception("isolation");
    Type T(string name) => assembly.GetType("MegaCrit.Sts2.Core." + name, true);
    const BindingFlags instance = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
    Dictionary<(string, string, bool, int), MethodInfo> cache = new();
    object Call(string type, string name, object target = null, params object[] values)
    {
        var flags = target == null ? BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public : instance;
        var key = (type, name, target == null, values.Length);
        if (!cache.TryGetValue(key, out var method))
            cache[key] = method = T(type).GetMethods(flags).Single(m => m.Name == name && m.GetParameters().Length >= values.Length);
        if (values.Length == method.GetParameters().Length) return method.Invoke(target, values);
        var parameters = method.GetParameters().Select((p, i) =>
            i < values.Length ? values[i] : p.HasDefaultValue ? p.DefaultValue : null).ToArray();
        return method.Invoke(target, parameters);
    }

    Call("TestSupport.TestMode", "TurnOnInternal");
    Call("Modding.ModManager", "set_State", null, Enum.Parse(T("Modding.ModManagerState"), "Skipped"));
    Call("Modding.AssemblyInfo", "Init");

    var mods=paths.Select(context.Copy).ToArray();
    foreach(var loaded in mods)BoardCheckpoint.ModAssemblies.Add(loaded);
    using var meta=manifest==null?null:System.Text.Json.JsonDocument.Parse(manifest);
    var models=meta==null?Array.Empty<System.Text.Json.JsonElement>():meta.RootElement.GetProperty("models").EnumerateArray().ToArray();
    var ordering=meta==null?Array.Empty<System.Text.Json.JsonElement>():meta.RootElement.GetProperty("ordering").EnumerateArray().ToArray();
    if(meta!=null){
        var map=(System.Collections.IDictionary)Call("Modding.AssemblyInfo","get_ModMap");
        var byId=new Dictionary<string,object>();
        int ordinal=0;
        // ContentSorter needs the same mod identity as the live network registry.
        foreach(var origin in meta.RootElement.GetProperty("origins").EnumerateArray()){
            string key=origin.GetProperty("id").GetString();
            if(!byId.TryGetValue(key,out var entry)){
                entry=Activator.CreateInstance(T("Modding.Mod"),true);
                var description=Activator.CreateInstance(T("Modding.ModManifest"),true);
                foreach(var member in new[]{"id","name","version"})
                    description.GetType().GetField(member,instance).SetValue(description,origin.GetProperty(member).GetString());
                description.GetType().GetField("affectsGameplay",instance).SetValue(description,true);
                entry.GetType().GetField("manifest",instance).SetValue(entry,description);
                byId.Add(key,entry);
            }
            map[mods[ordinal++]]=entry;
        }
    }
    var ht=harmonyLocal.GetType("HarmonyLib.Harmony",true);
    var hm=harmonyLocal.GetType("HarmonyLib.HarmonyMethod",true);
    int index=0;
    var fallback="coop.preview."+Guid.NewGuid().ToString("N");
    var patch=ht.GetMethods().Single(m=>m.Name=="Patch"&&m.GetParameters()[0].ParameterType==typeof(MethodBase));
    foreach(var pair in patches){
      var mod=mods[pair.Length>3?pair[3]:0];
      var orig=host.ManifestModule.ResolveMethod(pair[0]);
      var owner=assembly.GetType(orig.DeclaringType.FullName,true);
      var target=owner.GetMembers(BindingFlags.DeclaredOnly|BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Instance|BindingFlags.Static).OfType<MethodBase>().Single(m=>m.ToString()==orig.ToString()&&m.Name==orig.Name);
      var method=(MethodInfo)mod.ManifestModule.ResolveMethod(pair[1]);
      if(target.DeclaringType.Assembly!=assembly||method.DeclaringType.Assembly!=mod)throw new Exception("foreign target");
      var values=new object[patch.GetParameters().Length]; values[0]=target;
      values[pair[2]]=Activator.CreateInstance(hm,new object[]{method});
      string ownerId=fallback;
      if(meta!=null){
         var order=ordering[index++];
         ownerId=order.GetProperty("owner").GetString();
         hm.GetField("priority").SetValue(values[pair[2]],pair[4]);
         foreach(var fieldName in new[]{"before","after"})
            hm.GetField(fieldName).SetValue(values[pair[2]],order.GetProperty(fieldName).EnumerateArray().Select(x=>x.GetString()).ToArray());
      }
      patch.Invoke(Activator.CreateInstance(ht,ownerId),values);
    }
    var db=T("Models.ModelDb");
    var extra=models.Select(m=>mods[m.GetProperty("index").GetInt32()].GetType(m.GetProperty("type").GetString(),true)).ToArray();
    if(extra.Length>0){
        // The isolated game skips the mod loader. Restore its live model catalogue
        // before any save, network ID or card-pool lookup.
        var builtin=(Type[])Call("Models.ModelDb","get_AllAbstractModelSubtypes");
        db.GetField("_allAbstractModelSubtypes",BindingFlags.Static|BindingFlags.NonPublic)
            .SetValue(null,builtin.Concat(extra).Distinct().ToArray());
    }
    Call("Models.ModelDb", "Init");
    if(extra.Length>0){
        var all=((System.Collections.IEnumerable)Call("Models.ModelDb","get_All")).Cast<object>().ToDictionary(x=>x.GetType());
        for(int i=0;i<extra.Length;i++){
            if(!all.TryGetValue(extra[i],out var model) ||
               extra[i].GetProperty("Id").GetValue(model).ToString()!=models[i].GetProperty("id").GetString())
                throw new InvalidDataException("Model registry differs: "+extra[i]);
        }
    }
    info($"loaded assemblies={mods.Length} models={extra.Length}");
    var saves = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(T("Saves.SaveManager"));
    var field = saves.GetType().GetField("_progressSaveManager", instance);
    var progress = field.FieldType.GetConstructors(instance).Single(c => c.GetParameters()[0].ParameterType.Name == "ISaveStore");
    field.SetValue(saves, progress.Invoke(new object[progress.GetParameters().Length]));
    var prefsField = saves.GetType().GetField("_prefsSaveManager", instance);
    var prefs = prefsField.FieldType.GetConstructors(instance).Single(c => c.GetParameters()[0].ParameterType.Name == "ISaveStore").Invoke(new object[3]);
    prefsField.FieldType.GetProperty("Prefs", instance).SetValue(prefs, Activator.CreateInstance(T("Saves.PrefsSave")));
    prefsField.SetValue(saves, prefs);
    Call("Saves.SaveManager", "MockInstanceForTesting", null, saves);


    var service=new ImportedFight(assembly,harmonyLocal);
    LiveTrace.Queue=take;
    info("ready "+patches.Length);
    if(Environment.GetEnvironmentVariable("COOP_TEST_EXPORT_PATCHES")=="1")
        Trace?.Invoke("patches "+System.Text.Json.JsonSerializer.Serialize(patches));
    while(true){
      var session=next();Restart=session.Length>3&&session[3]=="restart";Save=session[0];Header=session[1];
      try{service.Run(session[2]);}
      catch(Exception ex)when(reject!=null && ex.GetBaseException() is not OutOfMemoryException){
        reject(ex.GetBaseException().ToString());
      }finally{Save=null;Header=null;Suggest=null;}
      Suggest=show; Trace=Environment.GetEnvironmentVariable("COOP_TEST_TURN_ENGINE")=="1"?info:null;
    }
 }
}
