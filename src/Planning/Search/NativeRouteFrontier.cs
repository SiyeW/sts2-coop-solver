using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using CoopBots.Kernel.ReferenceHot;

namespace CoopSolver;

// The isolated simulator owns game objects. Only value snapshots and action receipts cross this boundary.
// Retention can rank a candidate, never certify a win or a minimum loss.
internal sealed class NativeRouteFrontier : IDisposable
{
    private readonly HotNodeArena arena=new();
    private readonly HotBeamRetention retention=new(128);
    private readonly Dictionary<int,string> steps=new();
    private bool disposed;
    public int Cuts {get;private set;}
    public int Expanded {get;private set;}

    public int Add(int parent,string receipt,int hp,int enemy,int alive,int block,int energy,int turn,int lost,long score,bool terminal)
    {
        ObjectDisposedException.ThrowIf(disposed,this);
        if(parent<0?steps.Count!=0:!steps.ContainsKey(parent))throw new ArgumentException("Invalid parent");
        int split=receipt.IndexOf(' ');
        if(split<=0 || split==receipt.Length-1)throw new ArgumentException("Missing action or snapshot");
        var hash=SHA256.HashData(Encoding.UTF8.GetBytes(receipt[(split+1)..]));
        var node=new HotSearchNode {
            Hash=new(BinaryPrimitives.ReadUInt64LittleEndian(hash),BinaryPrimitives.ReadUInt64LittleEndian(hash.AsSpan(8))),
            Flags=parent<0?HotNodeFlags.IsRoot:terminal?HotNodeFlags.IsTerminal:
                receipt.StartsWith("END ",StringComparison.Ordinal)?HotNodeFlags.EndedTurn:HotNodeFlags.None,
            ParentId=parent,ChoiceOffset=-1,Score=score,PlayerHp=hp,EnemyHp=enemy,
            AliveEnemyCount=(byte)Math.Clamp(alive,0,255),HpLost=lost,
            PlayerBlock=(short)Math.Clamp(block,0,short.MaxValue),EffectiveDefense=(short)Math.Clamp(block,0,short.MaxValue),
            Energy=(byte)Math.Clamp(energy,0,255),OptionalityScore=(short)Math.Clamp(energy,0,short.MaxValue),
            Turn=(byte)Math.Clamp(turn,0,255),
            Outcome=!terminal?HotCombatOutcome.Ongoing:hp>0?HotCombatOutcome.Victory:HotCombatOutcome.Defeat
        };
        int id=arena.AddNode(node);
        steps.Add(id,receipt);
        if(parent>=0)Expanded++;
        return id;
    }

    public int[] Keep(int[] candidates,int width)
    {
        ObjectDisposedException.ThrowIf(disposed,this);
        if(width<1 || candidates.Length==0 || candidates.Any(id=>!steps.ContainsKey(id)))
            throw new ArgumentException("Invalid candidates");
        var output=new int[Math.Min(width,candidates.Length)];
        int kept=retention.PruneLayer(candidates,arena,output.Length,output,false,true,false,0,false);
        if(kept<1 || kept>output.Length)throw new InvalidOperationException("Invalid frontier");
        Cuts+=candidates.Length-kept;
        return output[..kept];
    }

    public string[] Route(int id)
    {
        ObjectDisposedException.ThrowIf(disposed,this);
        if(!steps.ContainsKey(id))throw new ArgumentOutOfRangeException(nameof(id));
        return arena.ExtractActionNodePath(id).Select(index=>steps[index]).ToArray();
    }
    public void Dispose()
    {
        if(disposed)return;
        disposed=true;
        steps.Clear();
        retention.Dispose();
        arena.Dispose();
    }
}
