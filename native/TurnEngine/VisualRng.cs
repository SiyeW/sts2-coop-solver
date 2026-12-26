using System.Reflection;
using System.Reflection.Emit;
static partial class NativeEffects
{
    // Only plain, straight-line skin assembly is supported. Preserve the
    // original RNG call and actual option array. Discard only Spine calls.
    static readonly Dictionary<Type,Action<object>> skins=new();
    public static void OnSpawn(object __0){
        var monster=__0.GetType().GetProperty("Monster")?.GetValue(__0);
        if(monster!=null&&skins.TryGetValue(monster.GetType(),out var run))run(monster);
    }
    public static void ScanVisual(Assembly game,bool install=false){
        skins.Clear();
        foreach(var t in game.GetTypes().Where(t=>game.GetType("MegaCrit.Sts2.Core.Models.MonsterModel").IsAssignableFrom(t)))
        foreach(var m in t.GetMethods(AllMethods|BindingFlags.DeclaredOnly).Where(m=>m.Name is "SetupSkins" or "GenerateAnimator" or "CreateVisuals" or "SetupVisuals")){
            if(m.GetMethodBody()==null)continue;
            var code=Decode(m).ToArray();
            if(!code.Any(i=>i.Arg is MethodInfo f && f.DeclaringType.Name=="Rng"))continue;
            if(install){
                if(!code.Any(i=>i.Arg is MethodInfo f && f.Name=="get_Rng"))continue;
                if(m.Name!="SetupSkins"||m.GetMethodBody().ExceptionHandlingClauses.Count!=0)
                    throw new NotSupportedException(m.ToString());
                var copy=new DynamicMethod("OfflineSkin",typeof(void),new[]{typeof(object)},t,true);
                var il=copy.GetILGenerator();
                foreach(var loc in m.GetMethodBody().LocalVariables)il.DeclareLocal(loc.LocalType);
                foreach(var ins in code){
                    var op=ins.Code;
                    if(op==OpCodes.Ldarg_0){il.Emit(op);il.Emit(OpCodes.Castclass,t);}
                    else if(op==OpCodes.Ldarg_1||op==OpCodes.Ldarg_2)il.Emit(OpCodes.Ldnull);
                    else if(op==OpCodes.Ldstr)il.Emit(op,(string)ins.Arg);
                    else if(op==OpCodes.Ldsfld)il.Emit(op,(FieldInfo)ins.Arg);
                    else if(ins.Arg is MethodInfo f && (op==OpCodes.Call||op==OpCodes.Callvirt)){
                        if(f.DeclaringType.Namespace=="MegaCrit.Sts2.Core.Bindings.MegaSpine" &&
                            (!f.ReturnType.IsValueType || f.ReturnType==typeof(void))){
                            for(int i=0;i<f.GetParameters().Length+(f.IsStatic?0:1);i++)il.Emit(OpCodes.Pop);
                            if(f.ReturnType!=typeof(void))il.Emit(OpCodes.Ldnull);
                        }else if(f.Name=="get_Rng"||f.DeclaringType.Name=="Rng")il.Emit(op,f);
                        else throw new NotSupportedException(f.ToString());
                    }else if(op.Name is "stloc.0" or "stloc.1" or "stloc.2" or "ldloc.0" or "ldloc.1" or "ldloc.2" or "ret" or "nop")il.Emit(op);
                    else throw new NotSupportedException(t.Name+" "+ins);
                }
                skins.Add(t,copy.CreateDelegate<Action<object>>());
                continue;
            }

        }
    }
}
