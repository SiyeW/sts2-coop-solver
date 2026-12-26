using System.Reflection;
using System.Reflection.Emit;

static partial class NativeEffects
{
    record Ins(int Offset, OpCode Code, object Arg)
    {
        public int? Constant => Code.Value switch {
            >= 0x15 and <= 0x1e => Code.Value-0x16,
            0x1f or 0x20 => (int)Arg, _ => null };
    }

    static List<Ins> Decode(MethodBase body)
    {
        var module=body.Module;
        var result=new List<Ins>();
        using var r=new BinaryReader(new MemoryStream(body.GetMethodBody().GetILAsByteArray()));
        int Pos()=>checked((int)r.BaseStream.Position);
        while(Pos()<r.BaseStream.Length)
        {
            int offset=Pos();
            ushort key=r.ReadByte();
            if(key==0xfe) key=(ushort)(0xfe00|r.ReadByte());
            var op=Opcodes[key];
            object arg=op.OperandType switch {
                OperandType.InlineNone=>null,
                OperandType.InlineString=>module.ResolveString(r.ReadInt32()),
                OperandType.InlineMethod=>module.ResolveMethod(r.ReadInt32(),body.DeclaringType.GetGenericArguments(),body.IsGenericMethod?body.GetGenericArguments():null),
                OperandType.InlineField=>module.ResolveField(r.ReadInt32(),body.DeclaringType.GetGenericArguments(),body.IsGenericMethod?body.GetGenericArguments():null),
                OperandType.ShortInlineBrTarget=>r.ReadSByte()+Pos(),
                OperandType.InlineBrTarget=>r.ReadInt32()+Pos(),
                OperandType.ShortInlineI=>(int)r.ReadSByte(),
                OperandType.ShortInlineVar=>(int)r.ReadByte(),
                OperandType.InlineVar=>(int)r.ReadUInt16(),
                OperandType.InlineI8 or OperandType.InlineR=>r.ReadInt64(),
                OperandType.InlineSwitch=>Enumerable.Range(0,r.ReadInt32()).Select(_=>r.ReadInt32()).ToArray(),
                _=>r.ReadInt32()
            };
            result.Add(new(offset,op,arg));
        }
        return result;
    }
    // Walk backwards over the inputs of a call, stopping at the instruction

    const BindingFlags AllMethods=BindingFlags.NonPublic|BindingFlags.Public|BindingFlags.Static|BindingFlags.Instance;
    static readonly Dictionary<ushort,OpCode> Opcodes=typeof(OpCodes).GetFields(BindingFlags.Public|BindingFlags.Static)
      .Where(f=>f.FieldType==typeof(OpCode)).Select(f=>(OpCode)f.GetValue(null)).ToDictionary(x=>unchecked((ushort)x.Value));
}
