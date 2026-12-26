using Edge=OriginalSearch.Edge;
using Move=OriginalSearch.Move;
using Value=DecisionTree.Value;
static void Check(bool ok,string msg){if(!ok)throw new Exception(msg);}
var tree=new DecisionTree();
var move=new Move(1,"attack",0,2);
var a=new Edge(move,[new("two",[0,1])],"post",22);
var b=new Edge(new(-1,"end"),[],"next",0);
var win=new Value(1,0,9,1,4);
var loss=new Value(-1,12,54,1,6);
tree.Expand(tree.Root,[a,b]);
var x=tree.Root.Select();
Check(x.Edge==a,"priority");
x.Record(loss,null);
tree.Root.Record(loss,null);
var y=tree.Root.Select();
Check(y.Edge==b,"exploration");
y.Record(win,()=>[a]);
tree.Root.Record(win,null);
Check(tree.Root.Select()==y,"reward");
Check(!x.Matches(move with { Target=1 },a.Picks,"post"),"target");
Check(!x.Matches(move,[new("two",[1,0])],"post"),"pick order");
Check(!x.Matches(move,a.Picks,"changed"),"changed board");
Check(x.Matches(move,[new("two",[0,1])],"post"),"equivalent pick");
tree.Expand(y,[a]);
var z=y.Select();
z.Record(win,()=>[b]);
y.Record(loss,()=>[b]);
// Of 23 candidate attempts, 7 were siblings at the root, and 3 at y.
DecisionTree.Credit([tree.Root,y],13,7);
DecisionTree.Credit([tree.Root,y,z],10,3);
Check(tree.Root.Work==23&&y.Work==16&&z.Work==7&&x.Work==0,"branch counters");
Check(y.Visits==2&&z.Visits==1,"work does not change UCT visits");
tree.Advance(b.Action,[],"next");
Check(tree.Root.Work==16,"advance into alternate branch");
Check(tree.Root==y&&tree.Root.Visits==2&&tree.Root.Best[0]==a,"branch reuse");
tree.Advance(move,a.Picks,"post");
Check(tree.Root==z&&tree.Root.Visits==1&&tree.Root.Best[0]==b,"nested reuse");
Check(tree.Root.Work==7,"nested branch work");
tree.Advance(move,a.Picks,"different");
Check(tree.Root.Work==0,"no carry across mismatch");
tree.Root.RetainPath(4);
tree.Root.RetainPath(4);
Check(tree.Root.Work==4,"no double count on cached replay");
Check(tree.Root.Visits==0&&tree.Root.Best==null,"invalidation");
Check(win.CompareTo(win with {Potions=2})<0,"potion tie");
Check(win.CompareTo(win with {Loss=10,Potions=0})<0,"hp priority");
var split=new DecisionTree(2400);
split.Expand(split.Root,[a]);
var first=split.Root.Select();
split.Expand(first,[b]);
var cold=first.Select();
split.Expand(cold,[a with {After=new string('x',1300)}]);
cold.Record(win,()=>[b]);
first.Record(win,()=>[a]);
split.Root.Record(win,null);
DecisionTree.Credit([split.Root,first,cold],50,5);
var opening=new DecisionTree(2400);
opening.Inherit(split);
Check(opening.Full,"opening inherited memory");
split.Advance(move,a.Picks,"post",true);
Check(split.Root!=first&&split.Root.Select()!=cold,"independent subtree");
split.Root.Select().Record(loss,null);
Check(cold.Visits==1&&split.Root.Select().Visits==2,"independent counters");
Check(opening.MakeRoom()&&!opening.Full,"cold branch trimmed");
Check(opening.Root.Work==50&&first.Work==6&&cold.Work==1,"trim keeps current total and corrects children");
Check(split.Root.Work==50,"independent live work");
Check(cold.Children==null&&!cold.Closed&&cold.Best[0]==b&&cold.Visits==1,"cold frontier preserved");
Check(split.Root.Select().Children!=null,"independent frontier");
var duplicate=new DecisionTree(1100);
duplicate.Expand(duplicate.Root,[a]);
duplicate.Remember([a,a,a]);
Check(duplicate.Full&&duplicate.MakeRoom()&&duplicate.Root.Select()!=null,"shared references");
var tiny=new DecisionTree(128);
tiny.Expand(tiny.Root,[a]);
Check(!tiny.MakeRoom()&&!tiny.MakeRoom()&&tiny.Root.Select()!=null,"irreducible budget");
// Advancing the scratch image must preserve identity, even through collection
// growth, nested value types and array replacement. Keep a separate root image.
BoardCheckpoint.ModAssemblies.Add(typeof(TestBoard).Assembly);
var wide=Enumerable.Range(0,8300).Select(i=>new TestBoard{Health=i}).ToArray();
var image=new BoardCheckpoint((object)wide);
Check(image.Count>=8192,"large board reached parallel comparison threshold");
foreach(int lanes in new[]{1,2,4,1}){
    Preview.Cores=()=>lanes;
    for(int k=0;k<wide.Length;k+=3)wide[k].Health=-1;
    image.RestoreChecked();
    Check(wide.Select((item,k)=>item.Health==k).All(ok=>ok),"parallel restore");
}
Preview.Cores=null;
var board=new TestBoard();
var original=board.Piles;
var rootImage=new BoardCheckpoint(board);
var working=new BoardCheckpoint(board);
for(int turn=1;turn<=40;turn++){
    var added=new TestBoard{Health=turn};
    board.Piles.Add((turn,added));
    board.Selected=(turn,added);
    board.Ready=[true,false];
    working.Advance();
    var reference=new BoardCheckpoint(board);
    added.Health=-1;
    board.Piles.Clear();
    board.Piles=new();
    board.Selected=default;
    board.Ready[0]=false;
    working.RestoreChecked();
    Check(reference.Diff().Count==0&&board.Piles.Count==turn&&board.Selected.Card==added&&added.Health==turn,"incremental checkpoint");
}
rootImage.Restore();
Check(board.Piles==original&&board.Piles.Count==0&&board.Selected.Card==null&&rootImage.Diff().Count==0,"independent root");
// Greedy simulation must agree with a full expansion, including tie order,
// action bonuses, and the last rejected move being rolled back.
Preview.Enabled=()=>true;
Preview.Stale=()=>false;
var moves=new[]{new Move(-1,"end"), new Move(-3,"potion"),new Move(0,"card"),new Move(1,"tie"),new Move(2,"low")};
var scores=new Dictionary<int,int>{{-1,4},{-3,6},{0,4},{1,4},{2,-5}};
int attempts=0;
var search=new OriginalSearch{
    Selector=new BranchSelector(),
    Execute=m=>{attempts++;board.Health=m.Slot;},
    View=()=>board.Health.ToString(),
    Rank=()=>scores[board.Health]
};
var all=search.Expand(rootImage,"0",moves,false);
var greedy=search.Expand(rootImage,"0",moves,true);
Check(all.Length==moves.Length&&greedy.Length==1&&greedy[0].Action==moves[2]&&greedy[0].After==all[2].After,"greedy first maximum");
Check(attempts==2*moves.Length&&rootImage.Diff().Count==0,"all candidates executed and restored");
// An unresolved menu is expanded depth first. Losing picks must still be
// restored before the next pick and must not displace the winning prefix.
var selector=search.Selector;
int pickAttempts=0;
search.Execute=m=>{
    pickAttempts++;
    if(selector.Prefix.Length==0){
        selector.Min=selector.Max=1;
        selector.Total=3;
        selector.Menu="choose";
        board.Health=-99;
        throw new BranchSelector.Pending();
    }
    Check(board.Health==0,"menu reset");
    board.Health=selector.Prefix[selector.Used++].Slots[0]+1;
};
search.Rank=()=>board.Health==2?10:0;
var choices=search.Expand(rootImage,"0",[moves[2]],false);
var winner=search.Expand(rootImage,"0",[moves[2]],true).Single();
Check(search.Trials==18,"count menu prefixes and selections once");
search.BeginRollout();
try{
    search.Expand(rootImage,"0",Enumerable.Repeat(moves[2],257),true);
    throw new Exception("missing decision limit");
}catch(FightPlanner.Limit){}
Check(search.Trials==1024&&pickAttempts==1032,"excluded budget rejection");
Check(choices.Length==3&&winner.Picks.Single().Slots.Single()==1&&winner.After=="2"&&rootImage.Diff().Count==0,"menu maximum");
var unique=new HashSet<string>();
selector.Total=12;selector.Min=selector.Max=3;
search.Execute=m=>{
    if(selector.Prefix.Length==0)throw new BranchSelector.Pending();
    selector.Used=1;
    Check(unique.Add(string.Join(",",selector.Prefix[0].Slots)),"duplicate cursor");
};
search.BeginRollout();
var page1=search.Expand(rootImage,"0",[moves[2]],false,true);
Check(page1.Length==1023&&search.More!=null,"tree saved incomplete menu");
search.BeginRollout();
var page2=search.Expand(rootImage,"0",[moves[2]],false,true,search.More);
Check(unique.Count==1320&&page2.Length==297&&search.More==null,"tree resumed all ordered choices");
// Exercise the real receipt decoder, including the game's single -1 skip sentinel.
void TestReceipt(int min,int[] indexes,bool valid)
{
    var picker=System.Reflection.DispatchProxy.Create<ITestPick,BranchSelector>();
    var branch=(BranchSelector)picker;
    branch.ResolveSeat=_=>0;
    branch.Answers.Add([]);
    var messages=new Queue<string>([
        """{"kind":"start","encounter":"test"}""",
        System.Text.Json.JsonSerializer.Serialize(new {kind="pick",seat=0,type="Index",indexes}),
        """{"kind":"stop"}"""]);
    LiveTrace.Queue=messages.Dequeue;
    try{
        LiveTrace.Run("test",null,branch,2,(_,_)=>[],()=>[new Move(-2,"StartTurn")],_=>{
            var pending=picker.GetSelectedCards([new object(),new object()],min,1);
            Check(LiveTrace.Pump(),"dispatch choice");
            Check(pending.IsCompletedSuccessfully,"resolved choice");
        },_=>throw new Exception("extra action"),(_,run)=>run(),()=>0,_=>{},(_,_)=>throw new Exception("extra move"));
        Check(valid,"unexpected accepted choice");
        Check(branch.Answers[0].Single().Slots.SequenceEqual(indexes is [-1]?Array.Empty<int>():indexes),"choice slots");
    }catch(InvalidDataException e) when(!valid && e.Message.StartsWith("invalid choice ")){}
    finally{LiveTrace.Queue=null;}
}
TestReceipt(0,[-1],true);
TestReceipt(0,[],true);
TestReceipt(1,[0],true);
TestReceipt(1,[-1],false);
TestReceipt(0,[-2],false);
TestReceipt(0,[-1,0],false);
for(int size=2;size<=4;size++){
    var picker=System.Reflection.DispatchProxy.Create<ITestPick,BranchSelector>();
    var branch=(BranchSelector)picker;
    branch.Answers.Add([]);
    var messages=new Queue<string>();
    messages.Enqueue("""{"kind":"start","encounter":"test"}""");
    foreach(int seat in Enumerable.Range(0,size).Reverse())
        messages.Enqueue(System.Text.Json.JsonSerializer.Serialize(new {kind="pick",seat,type="Index",indexes=new[]{seat}}));
    messages.Enqueue("""{"kind":"stop"}""");
    LiveTrace.Queue=messages.Dequeue;
    try{
        LiveTrace.Run("test",null,branch,size,(_,_)=>[],()=>[new Move(-2,"StartTurn")],_=>{
            for(int seat=0;seat<size;seat++){
                branch.ResolveSeat=_=>seat;
                var pending=picker.GetSelectedCards([new object(),new object(),new object(),new object()],1,1);
                while(!pending.IsCompleted)Check(LiveTrace.Pump(),"missing opening choice");
                var reply=branch.Answers[0].Last();
                Check(pending.IsCompletedSuccessfully&&reply.Seat==seat&&reply.Slots.Single()==seat,"crossed opening replies");
            }
        },_=>throw new Exception("extra action"),(_,run)=>run(),()=>0,_=>{},(_,_)=>throw new Exception("extra move"));
        Check(messages.Count==0,"unread replies");
    }finally{LiveTrace.Queue=null;}
}
// No recommendation for the chosen card. Recover a legal menu and solve
// its continuation before the live game returns the player's answer.
{
    var state=new TestBoard();
    var planner=new FightPlanner();
    var branch=new BranchSelector();
    var card=new Move(1,"choose",1);
    var finish=new Move(-1,"EndTurn",1);
    planner.Record([0,0],0,false);
    int attemptsBeforeReply=0;
    void Play(Move m){
        if(m==finish){Check(state.Health>0,"suffix without choice");state.Health=10;return;}
        Check(m==card&&state.Health==0,"wrong restricted move");
        if(branch.Prefix.Length==0){
            attemptsBeforeReply++;
            branch.Seat=1;branch.Menu="choose";branch.Min=branch.Max=1;branch.Total=2;
            throw new BranchSelector.Pending();
        }
        state.Health=branch.Prefix[branch.Used++].Slots[0]+1;
        branch.Captured.Add([]);
    }
    var sent=new List<int>();
    Preview.Suggest=(step,fields,payload,work)=>{
        using var doc=System.Text.Json.JsonDocument.Parse(payload);
        Check(step==-3&&doc.RootElement.GetProperty("menus").GetArrayLength()==1,"pending step identity");
        sent.Add(doc.RootElement.GetProperty("moves").GetArrayLength());
    };
    void Resolve()=>planner.Run(1,branch,()=>new BoardCheckpoint(state),()=>state.Health.ToString(),
        Play,()=>[finish],()=>state.Health==10?1:0,()=>1,()=>new(),()=>[10,10],()=>10-state.Health,
        _=>1,()=>0,_=>null,_=>null,()=>[],[new(),new()],(_,key)=>key=="CurrentUpgradeLevel"?0:null,card);
    Resolve();
    Check(sent.SequenceEqual([1,2])&&state.Health==0,"fresh choice did not solve suffix");
    sent.Clear();
    Resolve();
    Check(sent.SequenceEqual([2])&&attemptsBeforeReply==1&&state.Health==0,"failed to reuse full issued branch");
    Preview.Suggest=null;
}
Console.WriteLine("Native decision tree checks passed.");

sealed class TestBoard{
    public int Health;
    public List<(int Id,TestBoard Card)> Piles=new();
    public (int Id,TestBoard Card) Selected;
    public bool[] Ready=[];
}

public interface ITestPick{
    Task<IReadOnlyList<object>> GetSelectedCards(object[] cards,int min,int max);
}
