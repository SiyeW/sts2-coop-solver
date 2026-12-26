using System.Collections;
using System.Reflection;
using System.Text.Json;

// A test-process implementation of the game's own selection interface.
// Never preserve suspended game tasks across branches.
public class BranchSelector : DispatchProxy
{
    public record Pick(string Menu,int[] Slots,int Seat=-1);
    public Func<object[],int> ResolveSeat;
    public int Seat=-1;
    public sealed class Pending : Exception {}
    public Action<int,object[],Action<int[]>> Live;
    public int Group;
    public List<List<Pick>> Answers=new();
    // Only the actual game journal can suspend a selection. Simulations always
    // rewind and replay a synchronous prefix, never a suspended task.
    Task<T> AwaitReply<T>(object[] options){
        var reply=new TaskCompletionSource<T>();
        int chooser=Seat,min=Min,max=Max,group=Group;
        string key=Menu;
        Live(chooser,options,slots=>{
            if(slots==null || slots.Length<min || slots.Length>max ||
                slots.Distinct().Count()!=slots.Length || slots.Any(i=>(uint)i>=(uint)options.Length))
                throw new InvalidDataException("invalid choice "+key);
            var pick=new Pick(key,slots,chooser);
            Answers[group].Add(pick);
            Prefix=[..Prefix,pick];
            Used++;
            var selected=Array.CreateInstance(typeof(T).GenericTypeArguments.Single(),slots.Length);
            for(int i=0;i<slots.Length;i++)selected.SetValue(options[slots[i]],i);
            int previous=Group;
            Group=group;
            try{reply.SetResult((T)(object)selected);}finally{Group=previous;}
        });
        return reply.Task;
    }
    public bool TakeFirstReward;public List<object[]> Captured=new();
    public Pick[] Prefix=[];
    public int Used;
    public string Menu;
    public int Total,Min,Max;
    public void Begin(Pick[] prefix){ Captured.Clear();Prefix=prefix;Used=0;Menu=null; }
    protected override object Invoke(MethodInfo method,object[] args)
    {
        if(TakeFirstReward&&method.Name=="GetSelectedCardReward"){
            var option=((IEnumerable)args[0]).Cast<object>().First();
            var result=Activator.CreateInstance(method.ReturnType);
            method.ReturnType.GetField("card").SetValue(result,option.GetType().GetProperty("Card").GetValue(option));
            return result;
        }
        if(method.Name!="GetSelectedCards")throw new NotSupportedException(method.ToString());
        var options=((IEnumerable)args[0]).Cast<object>().ToArray();
        Total=options.Length;Min=Math.Max(0,(int)args[1]);Max=Math.Min(Total,(int)args[2]);
        string Key(object c)=>c.GetType().Name+"@"+c.GetType().GetProperty("CurrentUpgradeLevel")?.GetValue(c);
        Menu=Min+"-"+Max+":"+string.Join(",",options.Select(Key));
        if(Max<Min)throw new Exception("empty menu "+Menu);
        Seat=ResolveSeat?.Invoke(options)??-1;
        if(Live!=null){
            Type collection=method.ReturnType.GenericTypeArguments.Single();
            return typeof(BranchSelector).GetMethod(nameof(AwaitReply),BindingFlags.Instance|BindingFlags.NonPublic)
                .MakeGenericMethod(collection).Invoke(this,[options]);
        }
        if(Used==Prefix.Length)throw new Pending();
        var p=Prefix[Used++];
        if(Live==null)Captured.Add(p.Slots.Select(slot=>{
            var card=options[slot];var id=card.GetType().GetProperty("Id").GetValue(card);
            return (object)new {id=id.GetType().GetProperty("Entry").GetValue(id).ToString(),up=(int)card.GetType().GetProperty("CurrentUpgradeLevel").GetValue(card)};
        }).ToArray());
        if(p.Seat!=Seat || p.Menu!=Menu || p.Slots.Length<Min || p.Slots.Length>Max || p.Slots.Distinct().Count()!=p.Slots.Length)
            throw new Exception("invalid choice "+Menu);
        Type cards=method.ReturnType.GenericTypeArguments.Single();
        var selected=Array.CreateInstance(cards.GenericTypeArguments.Single(),p.Slots.Length);
        for(int i=0;i<p.Slots.Length;i++)selected.SetValue(options[p.Slots[i]],i);
        return typeof(Task).GetMethod("FromResult").MakeGenericMethod(cards).Invoke(null,[selected]);
    }
    // Index the ordered selections directly, without materializing n! permutations.
    // Detached mixed-radix cursor. No game objects, suspended tasks or model
    // references are retained by a partially expanded node.
    public sealed class MenuIndex {
        readonly int n,min,max,seat;
        readonly string menu;
        readonly System.Numerics.BigInteger[] size;
        public System.Numerics.BigInteger Count=>size[0];
        public MenuIndex(BranchSelector source){
            n=source.Total;min=source.Min;max=source.Max;seat=source.Seat;menu=source.Menu;
            size=new System.Numerics.BigInteger[max+1];
            for(int k=max;k>=0;k--)
                size[k]=(k>=min?1:0)+(k<max?(n-k)*size[k+1]:0);
        }
        public Pick At(System.Numerics.BigInteger rank){
            if(rank<0||rank>=Count)throw new ArgumentOutOfRangeException(nameof(rank));
            var available=Enumerable.Range(0,n).ToList();
            var slots=new List<int>();
            for(int k=0;k<=max;k++){
                if(k>=min){
                    if(rank.IsZero)break;
                    rank--;
                }
                int index=(int)(rank/size[k+1]);
                rank%=size[k+1];
                slots.Add(available[index]);
                available.RemoveAt(index);
            }
            return new(menu,slots.ToArray(),seat);
        }
    }
    public IEnumerable<Pick> Sample(int limit,int offset=0){
        var menu=new MenuIndex(this);
        if(menu.Count<=limit)return Options();
        return Enumerable.Range(0,limit).Select(i=>menu.At(
            (offset+(limit==1?0:i*(menu.Count-1)/(limit-1)))%menu.Count));
    }
    public IEnumerable<Pick> Options()
    {
        // Preserve order and physical duplicates even for identical display names.
        int total=Total,min=Min,max=Max;
        string menu=Menu;int seat=Seat;
        IEnumerable<Pick> Walk(int[] path){
            if(path.Length>=min)yield return new(menu,path,seat);
            if(path.Length>=max)yield break;
            for(int i=0;i<total;i++)if(!path.Contains(i))
                foreach(var item in Walk([..path,i]))yield return item;
        }
        return Walk([]);
    }
}
sealed partial class OriginalSearch
{
    public record Move(int Slot,string Name,int Seat=0,int Target=-1);
    public record Edge(Move Action,BranchSelector.Pick[] Picks,string After,int Rank);
    public int MenuSample,Rotation;
    public sealed record Page(Move Move,BranchSelector.Pick[] Prefix,BranchSelector.MenuIndex Menu,
        System.Numerics.BigInteger Next,Page Tail);
    public Page More;
    public BranchSelector Selector;
    public Func<string> View;
    public Action<Move> Execute;
    public Func<int> Rank;
    public int Trials {get;private set;}
    public int TrialLimit=4096;
    int decisionAttempts;
    void Apply(Move move,BranchSelector.Pick[] picks){
        Selector.Begin(picks);
        Execute(move);
        if(Selector.Used!=picks.Length)throw new Exception("unused selection");
    }
    // Tree expansion and random exploration need all choices. A greedy
    // rollout only needs the first maximum, but still scores every candidate.
    public Edge[] Expand(BoardCheckpoint cp,string before,IEnumerable<Move> moves,bool greedy,bool tree=false,Page resume=null){
        decisionAttempts=0;
        var found=new List<Edge>();
        int high=int.MinValue;
        More=null;
        var todo=resume;
        if(todo==null)foreach(var m in moves.Reverse())todo=new(m,[],null,0,todo);
        while(todo!=null){
                FightPlanner.Poll();
                if(Trials>=TrialLimit||decisionAttempts>=1024){
                    if(!tree)throw new FightPlanner.Limit();
                    More=todo;
                    break;
                }
                var move=todo.Move;
                var prefix=todo.Prefix;
                if(todo.Menu!=null){
                    prefix=[..prefix,todo.Menu.At(todo.Next)];
                    todo=todo.Next.IsZero?todo.Tail:todo with {Next=todo.Next-1};
                }else todo=todo.Tail;
                decisionAttempts++;
                Trials++; // One actual attempt, including a suspended selection prefix.
                try {
                    Apply(move,prefix);
                    int rank=Rank();
                    if(greedy){
                        int score=rank+(move.Slot>=0?1:move.Slot<=-3?-2:0);
                        if(found.Count!=0&&score<=high)continue;
                        high=score;
                        found.Clear();
                    }
                    found.Add(new(move,prefix,View(),rank));
                }catch(Exception e)when(e.GetBaseException() is BranchSelector.Pending){
                    if(prefix.Length>=64)throw new Exception("choice cycle");
                    if(tree||MenuSample<=0){
                        var choices=new BranchSelector.MenuIndex(Selector);
                        todo=new(move,prefix,choices,choices.Count-1,todo);
                    }else foreach(var p in Selector.Sample(MenuSample,Rotation))
                        todo=new(move,[..prefix,p],null,0,todo);
                }finally{
                    cp.RestoreChecked();
                    if(View()!=before)throw new Exception("rollback drift");
                }
        }
        return found.ToArray();
    }
    public void BeginRollout()=>Trials=decisionAttempts=0;
}
