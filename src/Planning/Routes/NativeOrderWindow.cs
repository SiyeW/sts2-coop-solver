using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace CoopSolver;

// A window belongs to one independently replayed native route and must not span rounds.
// verify replays the proposed order and all remaining moves on an isolated board.
internal sealed class NativeOrderWindow(int start,Func<int,int> seat,Func<int[],bool> verify)
{
    private const int Limit=24;
    private int fixedMask;
    private readonly List<int> ancestors=new();
    private List<int[]> orders=[Array.Empty<int>()];
    public int Played {get;private set;}
    public int Count=>orders.Count;
    public int Next(bool reverse)=>reverse?orders.Max(o=>o[Played]):orders[0][Played];
    public int[] Preferred(bool reverse)=>reverse
        ?orders.MaxBy(o=>o.Select((id,k)=>Math.Abs(id-start-k)).Sum())!.ToArray()
        :orders[0].ToArray();

    public void Consume(int id)
    {
        var retained=orders.Where(o=>o.Length>Played && o[Played]==id).ToList();
        if(retained.Count==0)throw new InvalidOperationException("Unexpected native action");
        orders=retained;
        fixedMask|=1<<(id-start);
        Played++;
    }

    public bool Append(int id,out int[] waits)
    {
        waits=Array.Empty<int>();
        int n=ancestors.Count;
        if(id!=start+n)throw new ArgumentException("Non-contiguous route action");
        if(n>=8)return false;
        int own=fixedMask;
        for(int a=0;a<n;a++)if(seat(start+a)==seat(id))own|=1<<a;
        int all=(1<<n)-1;
        var tested=new Dictionary<int,bool>();
        // A predecessor set includes its own prerequisites. Prefer fewer waits.
        foreach(int mask in Enumerable.Range(0,all+1).Where(m=>(m&own)==own)
            .OrderBy(m=>BitOperations.PopCount((uint)m)))
        {
            if(Enumerable.Range(0,n).Any(a=>(mask&(1<<a))!=0 && (ancestors[a]&~mask)!=0))continue;
            if(n>0 && mask==all && own!=all)return false;
            var next=new List<int[]>();
            foreach(var old in orders)
            {
                int pos=n;
                do
                {
                    next.Add([..old.Take(pos),id,..old.Skip(pos)]);
                    if(next.Count>Limit)break;
                }while(pos>0 && (mask&(1<<(old[--pos]-start)))==0);
                if(next.Count>Limit)break;
            }
            if(next.Count>Limit)continue;
            bool valid=true;
            foreach(var order in next)
            {
                if(order[^1]==id)continue; // this suffix was already checked
                // Eight distinct action indices fit in 24 bits. All keys here have equal length.
                int key=0;
                foreach(int index in order)key=(key<<3)|(index-start);
                if(!tested.TryGetValue(key,out bool ok))
                {
                    if(tested.Count>=Limit)return false;
                    tested[key]=ok=verify(order);
                }
                if(!ok){valid=false;break;}
            }
            if(!valid)continue;
            int direct=mask;
            for(int a=0;a<n;a++)if((mask&(1<<a))!=0)direct&=~ancestors[a];
            waits=Enumerable.Range(0,n).Where(a=>(direct&(1<<a))!=0).Select(a=>a+start).ToArray();
            ancestors.Add(mask);
            orders=next;
            return true;
        }
        return false;
    }

    public int[] Ends()=>Enumerable.Range(0,ancestors.Count)
        .Where(a=>!ancestors.Any(mask=>(mask&(1<<a))!=0)).Select(a=>a+start).ToArray();
}
