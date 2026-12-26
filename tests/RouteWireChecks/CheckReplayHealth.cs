using System.Reflection;
using System.Reflection.Emit;

// A live Creature can die while a worker is replaying a much earlier turn.
// Scan the shipped effect registry, including compiler-generated predicates.
static class CheckReplayHealth
{
    internal static void Run(Assembly kernel)
    {
        var root=kernel.GetType("CoopBots.Kernel.Vendor.CardEffectSpecRegistry",true);
        const BindingFlags flags=BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Static|
            BindingFlags.Instance|BindingFlags.DeclaredOnly;
        var codes=typeof(OpCodes).GetFields(BindingFlags.Public|BindingFlags.Static)
            .Select(f=>(OpCode)f.GetValue(null)).ToDictionary(op=>unchecked((ushort)op.Value));
        var bad=new List<string>();
        int checkedReads=0;
        void Inspect(Type type)
        {
            foreach(var nested in type.GetNestedTypes(BindingFlags.NonPublic|BindingFlags.Public))Inspect(nested);
            foreach(var method in type.GetMethods(flags))
            {
                if(method.GetMethodBody()?.GetILAsByteArray() is not {} bytes)continue;
                using var reader=new BinaryReader(new MemoryStream(bytes));
                while(reader.BaseStream.Position<bytes.Length)
                {
                    ushort key=reader.ReadByte();
                    if(key==0xfe)key=(ushort)(0xfe00|reader.ReadByte());
                    var operand=codes[key].OperandType;
                    if(operand==OperandType.InlineMethod)
                    {
                        var callee=method.Module.ResolveMethod(reader.ReadInt32(),type.GetGenericArguments(),method.GetGenericArguments());
                        if(callee.Name is "get_IsAlive" or "get_IsDead" or "get_CurrentHp")
                        {
                            checkedReads++;
                            if(callee.DeclaringType?.FullName=="MegaCrit.Sts2.Core.Entities.Creatures.Creature")
                                bad.Add($"{type.Name}.{method.Name} -> {callee.Name}");
                        }
                        continue;
                    }
                    int length=operand switch {
                        OperandType.InlineNone=>0,
                        OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar=>1,
                        OperandType.InlineVar=>2,
                        OperandType.InlineI8 or OperandType.InlineR=>8,
                        OperandType.InlineSwitch=>4*reader.ReadInt32(),
                        _=>4
                    };
                    reader.BaseStream.Position+=length;
                }
            }
        }
        Inspect(root);
        if(checkedReads==0 || bad.Count>0)
        {
            Console.Error.WriteLine("Check live health reads: "+string.Join(", ",bad));
            Environment.ExitCode=1;
            return;
        }
        Console.WriteLine($"PASS {checkedReads} simulated health reads in card effects");
    }
}
