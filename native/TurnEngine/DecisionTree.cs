using Edge=OriginalSearch.Edge;
using Move=OriginalSearch.Move;

// Nodes contain decisions and statistics only. Never keep game objects or checkpoints here.
sealed class DecisionTree(long budget=32L*1024*1024)
{
    public readonly record struct Value(int Outcome,int Enemy,int Loss,int Potions,int Length)
        : IComparable<Value>
    {
        public int CompareTo(Value other) =>
            (-Outcome,Enemy,Loss,Potions,Length).CompareTo((-other.Outcome,other.Enemy,other.Loss,other.Potions,other.Length));
        public double Reward => Outcome switch {
            1 => 0.65+0.34/(1+Loss/20.0+Potions/80.0),
            0 => 0.35+0.2/(1+Enemy/50.0),
            _ => 0.3/(1+Enemy/50.0)
        };
    }
    public sealed class Node(Edge edge)
    {
        public readonly Edge Edge=edge;
        public Node[] Children;
        public OriginalSearch.Page Pending;
        public bool NeedsPage=>Pending!=null&&(Children==null||Children.All(c=>c.Closed||c.Visits>0));
        public int Visits;
        // Trials performed from this board. Visits remains the UCT sample count.
        public long Work;
        public void RetainPath(int length)=>Work=Math.Max(Work,length);
        double total;
        public bool Closed;
        public Edge[] Best;
        Value bestValue;

        public Node Fork(){
            // Decisions are immutable, visit counters and the expanding frontier are not.
            var copy=(Node)MemberwiseClone();
            copy.Children=Children?.Select(c=>c.Fork()).ToArray();
            return copy;
        }
        public Node Select(){
            double factor=Math.Log(Visits+1)*0.45;
            Node choice=null;
            double high=double.NegativeInfinity;
            foreach(var n in Children){
                if(n.Closed)continue;
                if(n.Visits==0)return n;
                double uct=n.total/n.Visits+Math.Sqrt(factor/n.Visits);
                if(uct>high){high=uct;choice=n;}
            }
            return choice;
        }
        public void Record(Value value,Func<Edge[]> suffix){
            Visits++;
            total+=value.Reward;
            if(suffix!=null&&(Best==null||value.CompareTo(bestValue)<0)){
                Best=suffix();bestValue=value;
            }
            if(Pending==null&&Children!=null&&Children.All(c=>c.Closed))Closed=true;
        }
        public bool Matches(Move action,BranchSelector.Pick[] picks,string after){
            if(Edge.Action!=action||Edge.After!=after||Edge.Picks.Length!=picks.Length)return false;
            for(int i=0;i<picks.Length;i++){
                if(Edge.Picks[i].Seat!=picks[i].Seat||Edge.Picks[i].Menu!=picks[i].Menu||!Edge.Picks[i].Slots.SequenceEqual(picks[i].Slots))return false;
            }
            return true;
        }
    }
    // No ancestor walk in the candidate loop. Before the first new tree
    // expansion we only replay existing edges. The newly selected child
    // inherits work below it, never its siblings' candidate trials.
    public static void Credit(List<Node> path,int trials,int beforeChild){
        for(int i=0;i<path.Count;i++)
            path[i].Work+=trials-(i==path.Count-1?beforeChild:0);
    }
    public Node Root=new(null);
    long bytes;
    // Bound retained decisions independently of temporary execution state.
    bool blocked;
    static long Cost(Edge e)=>256L+2L*e.After.Length+e.Picks.Sum(p=>96L+2L*p.Menu.Length+4L*p.Slots.Length);
    public long Bytes=>bytes;
    public void Configure(long value){
        if(value==budget)return;
        budget=value;blocked=false;
    }
    public bool Full=>bytes>=budget;
    public void Inherit(DecisionTree source){
        Root=source.Root;
        bytes=source.bytes;
        blocked=source.blocked;
    }
    public bool MakeRoom(){
        if(!Full)return true;
        if(blocked)return false;
        // Rollouts charge temporary paths conservatively. Only walk the tree at the limit.
        Recount();
        if(bytes<budget*9/10)return true;
        static long Trim(Node n,int depth,int visits){
            if(n.Children==null)return 0;
            long prior=n.Work;
            if(depth>=2&&(n.Closed||n.Visits<=visits)){
                // Keep the decision, statistics and verified suffix for reuse on advance.
                n.Children=null;n.Pending=null;
                n.Work=n.Best?.Length??0;
            }else{
                long dropped=0;
                foreach(var child in n.Children)dropped+=Trim(child,depth+1,visits);
                // The current board's displayed total remains cumulative.
                if(depth!=0)n.Work=Math.Max(n.Best?.Length??0,n.Work-dropped);
            }
            return prior-n.Work;
        }
        for(int cutoff=0;bytes>=budget*4/5;cutoff=cutoff==0?1:cutoff*4){
            Trim(Root,0,cutoff);
            Recount();
            if(cutoff>=Root.Visits||cutoff>=1<<28)break;
        }
        blocked=Full;
        return !blocked;
    }
    public void Expand(Node n,Edge[] options,OriginalSearch.Page more=null){
        n.Pending=more;
        var added=options.OrderByDescending(e=>e.Rank+(e.Action.Slot>=0?1:e.Action.Slot<=-3?-2:0))
            .Select(e=>new Node(e)).ToArray();
        n.Children=n.Children==null?added:[..n.Children,..added];
        bytes+=options.Sum(Cost);
        if(more!=null)Recount();
    }
    public void Remember(IEnumerable<Edge> path)=>bytes+=path.Sum(Cost);
    public void RememberReferences(int length)=>bytes+=32L+8L*length;
    public void Advance(Move action,BranchSelector.Pick[] picks,string after,bool fork=false){
        Root=Root.Children?.FirstOrDefault(n=>n.Matches(action,picks,after))??new(null);
        if(fork)Root=Root.Fork();
        blocked=false;
        Recount();
    }
    void Recount(){
        var seen=new HashSet<Edge>(ReferenceEqualityComparer.Instance);
        long Unique(Edge e)=>seen.Add(e)?Cost(e):0;
        long Cursor(OriginalSearch.Page page){
            long size=0;
            for(;page!=null;page=page.Tail)
                size+=256L+page.Prefix.Sum(p=>96L+p.Menu.Length*2L+4L*p.Slots.Length);
            return size;
        }
        long Size(Node n)=>Cursor(n.Pending)+(n.Edge==null?0:Unique(n.Edge))+(n.Best==null?0:32L+8L*n.Best.Length+n.Best.Sum(Unique))+(n.Children?.Sum(Size)??0);
        bytes=Size(Root);
    }
}
