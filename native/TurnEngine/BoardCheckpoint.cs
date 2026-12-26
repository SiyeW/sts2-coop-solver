using System.Reflection;
using System.Reflection.Emit;

// Test process only. At a settled boundary, retain identities and copy instance data.
// Does not attempt to roll back pending tasks, native handles or global statics.
sealed partial class BoardCheckpoint
{
    public static (int, int) Paid(Task<(int, int)> task) => task.GetAwaiter().GetResult();
    sealed class Slot(object live, object saved, Action<object, object> copy, FieldInfo[] fields, Func<object,object,bool> changed)
    {
        public readonly object Live=live;
        public object Saved=saved;
        public readonly Action<object,object> Copy=copy;
        public readonly FieldInfo[] Fields=fields;
        public readonly Func<object,object,bool> Changed=changed;
    }
    readonly List<Slot> slots = new();
    static readonly Dictionary<Type, (Action<object, object> Copy, FieldInfo[] Fields, Func<object,object,bool> Changed)> layout = new();
    readonly HashSet<object> seen = new(ReferenceEqualityComparer.Instance);
    static readonly MethodInfo clone = typeof(object).GetMethod("MemberwiseClone", BindingFlags.NonPublic | BindingFlags.Instance);
    // MemberwiseClone also registers finalizable objects. Snapshot images own no
    // resources or subscriptions and must never run the live object's finalizer.
    static object Image(object live)
    {
        var image=clone.Invoke(live,null);
        GC.SuppressFinalize(image);
        return image;
    }
    public int Count => slots.Count;
    List<Slot> rngSlots;
    public string RandomStamp(){
        var values=new List<string>();
        foreach(var s in (ImportedFight.Fast ? (rngSlots??=slots.Where(x=>IsRng(x.Live)).ToList()) : slots.Where(x=>IsRng(x.Live)))){
            foreach(var f in s.Fields){
                var value=f.GetValue(s.Live);
                if(value is Array array && array.GetType().GetElementType().IsPrimitive)
                    values.Add(string.Join(",",array.Cast<object>()));
                else if(value!=null && (f.FieldType.IsPrimitive || f.FieldType.IsEnum))values.Add(value.ToString());
            }
        }
        return string.Join("/",values);
    }
    public int RngCount => slots.Count(s => IsRng(s.Live));
    public static bool IsRng(object o) => o.GetType().Name.Contains("Rng") || o is Random || o.GetType().DeclaringType == typeof(Random);
    public BoardCheckpoint(params object[] roots)
    {
        foreach (object root in roots) Visit(root);
    }
    static IEnumerable<FieldInfo> Fields(Type type)
    {
        for (; type != null; type = type.BaseType)
            foreach (var field in type.GetFields(BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public))
                yield return field;
    }
    void Register(object obj)
    {
        rngSlots=null;
        if (!seen.Add(obj) || seen.Count>30000) throw new Exception("Invalid checkpoint graph");
    }
    internal static readonly HashSet<Assembly> ModAssemblies=new();
    static readonly Dictionary<Type, FieldInfo[]> valueFields=new();
    void Visit(object obj)
    {
        if (obj == null || obj is string or Type or MemberInfo or Delegate or Task or System.Threading.WaitHandle) return;
        var type = obj.GetType();
        if (type.IsPrimitive || type.IsEnum || type.IsPointer || type == typeof(decimal)) return;
        if (type.IsValueType)
        {
            if(!valueFields.TryGetValue(type,out var members))
                valueFields[type]=members=Fields(type).ToArray();
            foreach (var f in members) Visit(f.GetValue(obj));
            return;
        }
        if (seen.Contains(obj)) return;
        if (obj is Array a)
        {
            Register(obj);
            slots.Add(new(obj, a.Clone(), (x, y) => Array.Copy((Array)x, (Array)y, ((Array)x).Length), [], ArrayTest(type)));
            if (!type.GetElementType().IsPrimitive) foreach (var element in a) Visit(element);
            return;
        }
        var ns = type.Namespace ?? "";
        if (!(ModAssemblies.Contains(type.Assembly) || ns.StartsWith("MegaCrit.") || ns.StartsWith("System.Collections") ||
              ns.StartsWith("System.Runtime.CompilerServices") && type.Name.Contains("ReadOnly") ||
              IsRng(obj) || type.Name.StartsWith("<>z__ReadOnly"))) return;
        Register(obj);
        if (!layout.TryGetValue(type, out var spec))
        {
            var fields = Fields(type).Where(f => !f.FieldType.IsPointer).ToArray();
            var copy = new DynamicMethod("Restore", typeof(void), [typeof(object), typeof(object)], typeof(BoardCheckpoint).Module, true);
            var il = copy.GetILGenerator();
            foreach (var f in fields)
            {
                il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Castclass, type);
                il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Castclass, type);
                il.Emit(OpCodes.Ldfld, f); il.Emit(OpCodes.Stfld, f);
            }
            il.Emit(OpCodes.Ret);
            layout[type] = spec = (copy.CreateDelegate<Action<object, object>>(), fields, MakeTest(type,fields));
        }
        slots.Add(new(obj, Image(obj), spec.Copy, spec.Fields, spec.Changed));
        foreach(var field in spec.Fields)Visit(field.GetValue(obj));
    }
    // Any unsupported value layout is copied conservatively. Compare reference slots by
    // identity: game model equality can consider two distinct card instances equivalent.
    static bool ArrayChanged(object a,object b)
    {
        if(a is not object[] x || b is not object[] y)return ((Array)a).Length!=0;
        for(int i=0;i<x.Length;i++)if(!ReferenceEquals(x[i],y[i]))return true;
        return false;
    }
    static readonly Dictionary<Type,Func<object,object,bool>> arrayTests=new();
    static Func<object,object,bool> ArrayTest(Type type)
    {
        if(!type.IsSZArray || !type.GetElementType().IsValueType)return ArrayChanged;
        if(!arrayTests.TryGetValue(type,out var test))
            arrayTests[type]=test=MakeTest(type,[]);
        return test;
    }
    // Generate one comparator per layout. Dictionary entry arrays often contain
    // nested structs and model references; EqualityComparer would lose identity.
    static Func<object,object,bool> MakeTest(Type type,FieldInfo[] fields)
    {
        var method=new DynamicMethod("Changed",typeof(bool),[typeof(object),typeof(object)],typeof(BoardCheckpoint).Module,true);
        var il=method.GetILGenerator();
        var changed=il.DefineLabel();
        var start=il.DefineLabel();
        var check=il.DefineLabel();
        var element=type.GetElementType();
        var index=il.DeclareLocal(typeof(int));
        if(type.IsArray){
            il.Emit(OpCodes.Ldc_I4_0);il.Emit(OpCodes.Stloc,index);
            il.Emit(OpCodes.Br,check);
            il.MarkLabel(start);
        }
        var path=new List<FieldInfo>();
        bool Compare(Type t)
        {
            if(t.IsPointer||t.IsFunctionPointer||t.IsByRef||t.IsByRefLike)return false;
            if(t.IsValueType&&!t.IsPrimitive&&!t.IsEnum){
                if(t.IsExplicitLayout||t.IsDefined(typeof(System.Runtime.CompilerServices.InlineArrayAttribute),false))return false;
                foreach(var f in Fields(t)){
                    if(f.IsDefined(typeof(System.Runtime.CompilerServices.FixedBufferAttribute),false))return false;
                    path.Add(f);
                    if(!Compare(f.FieldType))return false;
                    path.RemoveAt(path.Count-1);
                }
                return true;
            }
            foreach(var arg in new[]{OpCodes.Ldarg_0,OpCodes.Ldarg_1}){
                il.Emit(arg);il.Emit(OpCodes.Castclass,type);
                if(type.IsArray){
                    il.Emit(OpCodes.Ldloc,index);
                    il.Emit(path.Count==0?OpCodes.Ldelem:OpCodes.Ldelema,element);
                }
                for(int i=0;i<path.Count;i++)
                    il.Emit(i==path.Count-1?OpCodes.Ldfld:OpCodes.Ldflda,path[i]);
                if(t==typeof(float))il.Emit(OpCodes.Call,typeof(BitConverter).GetMethod(nameof(BitConverter.SingleToInt32Bits)));
                if(t==typeof(double))il.Emit(OpCodes.Call,typeof(BitConverter).GetMethod(nameof(BitConverter.DoubleToInt64Bits)));
            }
            il.Emit(OpCodes.Bne_Un,changed);
            return true;
        }
        if(type.IsArray){
            if(!Compare(element))return ArrayChanged;
            il.Emit(OpCodes.Ldloc,index);il.Emit(OpCodes.Ldc_I4_1);il.Emit(OpCodes.Add);il.Emit(OpCodes.Stloc,index);
            il.MarkLabel(check);
            il.Emit(OpCodes.Ldloc,index);il.Emit(OpCodes.Ldarg_0);il.Emit(OpCodes.Castclass,type);
            il.Emit(OpCodes.Ldlen);il.Emit(OpCodes.Conv_I4);il.Emit(OpCodes.Blt,start);
        }else foreach(var field in fields){
            path.Add(field);
            if(!Compare(field.FieldType))return (_,_)=>true;
            path.Clear();
        }
        il.Emit(OpCodes.Ldc_I4_0);il.Emit(OpCodes.Ret);
        il.MarkLabel(changed);il.Emit(OpCodes.Ldc_I4_1);il.Emit(OpCodes.Ret);
        return method.CreateDelegate<Func<object,object,bool>>();
    }

    // Private to a single forward simulation. Root and replay checkpoints never
    // advance. Register newly reachable objects before the next speculative move.
    public void Advance()
    {
        int count=slots.Count;
        for(int i=0;i<count;i++){
            var s=slots[i];
            if(!s.Changed(s.Live,s.Saved))continue;
            s.Copy(s.Live,s.Saved);
            if(s.Live is Array array){
                if(!array.GetType().GetElementType().IsPrimitive)
                    foreach(var item in array)Visit(item);
            }else foreach(var f in s.Fields)Visit(f.GetValue(s.Live));
        }
    }

    // Each image covers one object only. Copies write its own fields or array
    // elements, so restoring a later image cannot invalidate an earlier check.
    bool[] flags;
    public void RestoreChecked()
    {
        // Each object has exactly one slot. Parallelize only the generated
        // comparisons, never callbacks, writes or game/mod execution.
        int lanes=slots.Count>=8192?Math.Min(slots.Count/4096,Preview.Cores?.Invoke()??1):1;
        if(lanes>1){
            if(flags==null||flags.Length<slots.Count)flags=new bool[slots.Count+1024];
            Parallel.For(0,lanes,new ParallelOptions{MaxDegreeOfParallelism=lanes},part=>{
                int last=slots.Count*(part+1)/lanes;
                for(int i=slots.Count*part/lanes;i<last;i++){
                    var slot=slots[i];
                    flags[i]=slot.Changed(slot.Live,slot.Saved);
                }
            });
        }
        for(int i=0;i<slots.Count;i++){
            var s=slots[i];
            if(!(lanes>1?flags[i]:s.Changed(s.Live,s.Saved)))continue;
            s.Copy(s.Saved,s.Live);
            if(s.Changed(s.Live,s.Saved)&&!Matches(s))
                throw new InvalidOperationException("rollback drift "+s.Live.GetType().Name);
        }
    }
    static bool Matches(Slot s){
        if(s.Live is Array a){
            var other=((Array)s.Saved).GetEnumerator();
            foreach(var item in a)if(!other.MoveNext()||!Same(item,other.Current))return false;
        }
        foreach(var f in s.Fields)if(!Same(f.GetValue(s.Live),f.GetValue(s.Saved)))return false;
        return true;
    }

    public void Restore()
    {
        foreach (var slot in slots) slot.Copy(slot.Saved, slot.Live);
    }
    static bool Same(object a, object b) => ReferenceEquals(a, b) || a != null && a.GetType().IsValueType && a.Equals(b);
    public List<string> Diff(bool useGenerated=false)
    {
        List<string> changed = new();
        for (int i = 0; i < slots.Count; i++)
        {
            var s = slots[i];
            // Unsupported layouts return true, falling through to the full check.
            if(useGenerated&&!s.Changed(s.Live,s.Saved))continue;
            string Name(string f, object x) => $"{i}/{s.Live.GetType().Name}.{f}=" + (x is null ? "null" : x is string || x.GetType().IsValueType ? x.ToString() : x.GetType().Name);
            if (s.Live is Array a)
            {
                var other = ((Array)s.Saved).GetEnumerator();
                int n = 0;
                foreach (var e in a)
                {
                    other.MoveNext();
                    if (!Same(e, other.Current)) changed.Add(Name($"[{n}]", e));
                    n++;
                }
            }
            foreach (var f in s.Fields)
            {
                var value = f.GetValue(s.Live);
                if (!Same(value, f.GetValue(s.Saved))) changed.Add(Name(f.Name, value));
            }
        }
        return changed;
    }
}
