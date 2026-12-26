using System.Reflection;
using System.Runtime.Loader;
// Adapt only the isolated copies loaded into RuleContext. Never modify the host game.
// Rendering, timing, editor checks and audio names have no backing engine here.
static class Headless
{
    public static bool SkipRunFile(ref Task __result){__result=Task.CompletedTask;return false;}
    public static bool SkipReplayFile()=>false;
    public static bool PromptExists(ref bool __result){__result=true;return false;}
    public static bool Text(object __instance, ref string __result)
    {
        __result = (string)__instance.GetType().GetProperty("LocEntryKey").GetValue(__instance);
        return false;
    }
    public static Assembly Load(AssemblyLoadContext ctx, string root,bool offlinePlatform=false,bool noRendering=false,bool journal=false)
    {
        var lib = Assembly.LoadFrom(Path.Combine(root, "0Harmony.dll"));
        Type C(string n) => lib.GetType("Mono.Cecil." + n, true);
        var reader = Activator.CreateInstance(C("ReaderParameters"), true);
        if(offlinePlatform){
            var resolver=Activator.CreateInstance(C("DefaultAssemblyResolver"),true);
            resolver.GetType().GetMethod("AddSearchDirectory").Invoke(resolver,[root]);
            reader.GetType().GetProperty("AssemblyResolver").SetValue(reader,resolver);
        }
        var module = C("ModuleDefinition").GetMethod("ReadModule", new[] { typeof(string), reader.GetType() })
            .Invoke(null, new object[] { Path.Combine(root, offlinePlatform?"sts2.dll":"GodotSharp.dll"), reader });
        object Get(object obj, string name) => obj.GetType().GetProperty(name).GetValue(obj);
        string Name(object obj) => (string)Get(obj, "Name");
        var import = module.GetType().GetMethod("ImportReference", new[] { typeof(MethodBase) });
        object Constructor(ConstructorInfo ctor) => import.Invoke(module, new object[] { ctor });
        var unsupported = Constructor(typeof(NotSupportedException).GetConstructor(new[] { typeof(string) }));
        var baseCtor = Constructor(typeof(object).GetConstructor(Type.EmptyTypes));
        var code = C("Cil.OpCode");
        var op = C("Cil.OpCodes");
        var types = (System.Collections.IEnumerable)module.GetType().GetMethod("GetTypes").Invoke(module, null);
        foreach (object t in types)
        {
            var type = (string)Get(t, "FullName");
            if (!(noRendering&&type=="Godot.ResourceLoader") && (offlinePlatform?type!="MegaCrit.Sts2.Core.Platform.PlatformUtil":type is not ("Godot.StringName" or "Godot.Time" or "Godot.OS" or "Godot.Engine" or "Godot.GD" or "Godot.NativeInterop.NativeFuncs"))) continue;
            foreach (object m in (System.Collections.IEnumerable)Get(t, "Methods"))
            {
                if (!(bool)Get(m, "HasBody")) continue;
                var key = type + "." + Name(m);
                var ops = offlinePlatform ? Name(m) switch {
                    ".cctor"=>"Ret",
                    "GetPlayerName" or "GetPlayerNameRaw"=>"Ldarg_1 Box Callvirt Ret",
                    _=>null
                } : key switch
                {
                    "Godot.ResourceLoader..cctor" when noRendering=>"Ret",
                    "Godot.ResourceLoader.Load" when noRendering && (string)Get(Get(m,"ReturnType"),"FullName")=="Godot.Resource"=>"Ldnull Ret",
                    "Godot.StringName..ctor" when Get(m, "FullName").ToString().Contains("(System.String)") => "Ldarg_0 Call Ret",
                    "Godot.Time..cctor" or "Godot.OS..cctor" or "Godot.Engine..cctor" or "Godot.GD.Print" => "Ret",
                    "Godot.Time.GetTicksMsec" or "Godot.Time.GetTicksUsec" => "Ldc_I4_0 Conv_U8 Ret",
                    "Godot.OS.GetCmdlineArgs" or "Godot.OS.GetCmdlineUserArgs" => "Ldc_I4_0 Newarr Ret",
                    "Godot.OS.HasFeature" or "Godot.Engine.IsEditorHint" => "Ldc_I4_0 Ret",
                    _ when type == "Godot.NativeInterop.NativeFuncs" && Name(m).StartsWith("godotsharp_") => "Ldstr Newobj Throw",
                    _ => null
                };
                if (ops == null) continue;
                var body = Get(m, "Body");
                foreach (var n in new[] { "Instructions", "Variables", "ExceptionHandlers" })
                {
                    var list = Get(body, n); list.GetType().GetMethod("Clear").Invoke(list, null);
                }
                var il = body.GetType().GetMethod("GetILProcessor").Invoke(body, null);
                foreach (var name in ops.Split(' '))
                {
                    var value = op.GetField(name).GetValue(null);
                    if(name=="Box")il.GetType().GetMethod("Emit",new[]{code,C("TypeReference")}).Invoke(il,new[]{value,Get(Get(module,"TypeSystem"),"UInt64")});
                    else if(name=="Callvirt")il.GetType().GetMethod("Emit",new[]{code,C("MethodReference")}).Invoke(il,new[]{value,import.Invoke(module,new object[]{typeof(object).GetMethod("ToString")})});
                    else if (name == "Ldstr") il.GetType().GetMethod("Emit", new[] { code, typeof(string) }).Invoke(il, new[] { value, key });
                    else if (name == "Newobj" || name == "Call") il.GetType().GetMethod("Emit", new[] { code, C("MethodReference") }).Invoke(il, new[] { value, name == "Call" ? baseCtor : unsupported });
                    else if (name == "Newarr") il.GetType().GetMethod("Emit", new[] { code, C("TypeReference") }).Invoke(il, new[] { value, Get(Get(module, "TypeSystem"), "String") });
                    else il.GetType().GetMethod("Emit", new[] { code }).Invoke(il, new[] { value });
                }
            }
        }
        using var stream = new MemoryStream();
        module.GetType().GetMethod("Write", new[] { typeof(Stream) }).Invoke(module, new object[] { stream });
        ((IDisposable)module).Dispose();
        stream.Position = 0;
        return ctx.LoadFromStream(stream);
    }
}
