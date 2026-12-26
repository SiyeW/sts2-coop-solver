using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
var dir=Path.GetFullPath(args[0]);
AssemblyLoadContext.Default.Resolving+=(c,n)=>{
 foreach(string d in args){string path=Path.GetFullPath(Path.Combine(d,n.Name+".dll"));if(File.Exists(path))return c.LoadFromAssemblyPath(path);}
 return null;
};
var asm=Assembly.LoadFrom(Path.Combine(dir,!File.Exists(Path.Combine(dir,"CoopSolver.Planning.dll"))?"CoopSolver.dll":"CoopSolver.Planning.dll"));
CheckReplayHealth.Run(asm.GetName().Name=="CoopSolver.Planning"
    ?Assembly.LoadFrom(Path.Combine(dir,"CoopBots.Kernel.dll")):asm);
if(Environment.ExitCode!=0)return;
Type T(string name)=>asm.GetType("CoopSolver."+name,true);
object Run(string t,string m,params object[] input)=>T(t).GetMethod(m,BindingFlags.Static|BindingFlags.NonPublic).Invoke(null,input);
{
    const BindingFlags flags=BindingFlags.NonPublic|BindingFlags.Instance;
    var type=T("SimulationMeter");
    var meter=Activator.CreateInstance(type,true);
    var current=type.GetField("currentBook",flags);
    var book=current.FieldType;
    (long,bool) Sample()=>((long,bool))type.GetMethod("ReadWork",flags).Invoke(meter,null);
    foreach(long count in new long[]{15,0})
    {
        var next=Activator.CreateInstance(book,true);
        book.GetField("WorkPending",flags).SetValue(next,true);
        current.SetValue(meter,next);
        if(Sample()!=(0L,true))throw new Exception("Uncounted branch reported as zero");
        book.GetMethod("PublishPacked",flags).Invoke(next,[0L,count]);
        if(Sample()!=(count,false))throw new Exception("Incorrect retained branch count");
    }
    Console.WriteLine("PASS pending recount, retained work and confirmed empty branch");
}
{
    int[]? Map(string menu,int[] picks,string[] visible,string[] states)=>
        (int[]?)Run("NativeAutoMenu","MapCombatSlots","1-1:",menu,picks,visible,states);
    const string offer="1-1:Coolheaded@0,Hologram@1,Shame@0";
    if(Map(offer,[2],["Hologram@1","Shame@0","Coolheaded@0"],["h","s","c"]) is not [1] ||
       Map(offer,[2],["Hologram@0","Shame@0","Coolheaded@0"],["h","s","c"])!=null ||
       Map("1-1:A,B,A",[2],["A","A","B"],["a","a","b"]) is not [1] ||
       Map("1-1:A,B,A",[2],["A","A","B"],["a","different","b"])!=null)
        throw new Exception("Combat pile selection order changed the chosen card");
    Console.WriteLine("PASS combat pile reordering and ambiguous duplicates");
}
{
    var kernel=asm.GetName().Name=="CoopSolver.Planning"
        ?Assembly.LoadFrom(Path.Combine(dir,"CoopBots.Kernel.dll")):asm;
    var select=kernel.GetType("CoopBots.Kernel.KernelChoice",true)
        .GetMethod("SelectedTokens",BindingFlags.Static|BindingFlags.NonPublic);
    var types=select.GetParameters().Select(p=>p.ParameterType.GetGenericArguments()[0]).ToArray();
    var menu=Array.CreateInstance(types[0],4);
    var picks=Array.CreateInstance(types[1],2);
    menu.SetValue(Activator.CreateInstance(types[0],"A",0,"temporary",0),0);
    menu.SetValue(Activator.CreateInstance(types[0],"A",1,"upgraded",0),1);
    menu.SetValue(Activator.CreateInstance(types[0],"A",0,"deck",0),2);
    menu.SetValue(Activator.CreateInstance(types[0],"A",0,"temporary",1),3);
    picks.SetValue(Activator.CreateInstance(types[1],"A",0,"temporary",0,2,"A"),0);
    picks.SetValue(Activator.CreateInstance(types[1],"A",0,"deck",1,1,"A"),1);
    var chosen=(Array)select.Invoke(null,[menu,picks]);
    var choiceType=select.DeclaringType;
    var pile=choiceType.GetProperty("Pile").PropertyType;
    var choice=Activator.CreateInstance(choiceType,1UL,"test","test",Activator.CreateInstance(pile),"",0,2,chosen);
    choiceType.GetProperty("Options").SetValue(choice,menu);
    choiceType.GetProperty("Timing").SetValue(choice,"Action");
    choiceType.GetProperty("RequestedMinimum").SetValue(choice,0);
    var remote=Activator.CreateInstance(types[0],"A",0,"deck",0);
    if((int)Run("CardPresentation","MenuIndex",choice,remote,menu)!=2)
        throw new Exception("Guest could not resolve deserialized permanent copy");
    if(!Equals(chosen.GetValue(0),menu.GetValue(3)) || !Equals(chosen.GetValue(1),menu.GetValue(2)))
        throw new Exception("Selection did not preserve card identity across menu ordinals");
    Console.WriteLine("PASS mixed temporary and permanent cards in reverse selection order");
}
var frame=T("HudFrame");
var prop=frame.GetProperty("SerialPartyMoves");
foreach(bool serial in new[]{false,true,false})
foreach(bool structured in new[]{false,true})
foreach(bool hidden in new[]{false,true}){
 var src=JsonSerializer.Deserialize("{\"State\":\"\",\"Choice\":\"\",\"Live\":true,\"Hidden\":"+JsonSerializer.Serialize(hidden)+",\"SerialPartyMoves\":"+JsonSerializer.Serialize(serial)+"}",frame);
 var wire=JsonSerializer.Serialize(Run("HudWire","Send",src,structured),frame);
 var recv=Run("HudWire","Receive",JsonSerializer.Deserialize(wire,frame));
 if((bool)prop.GetValue(recv)!=serial||(bool)frame.GetProperty("Hidden").GetValue(recv)!=hidden||wire.Contains("SerialPartyMoves")!=serial)throw new Exception("bad mode");
}
Console.WriteLine("PASS "+dir+" 12 frames");
var planFrame=JsonSerializer.Deserialize("""{"SerialPartyMoves":true,"State":"","Choice":"","Live":true,"Round":1,"Plan":{"Start":1,"End":1,"Party":[{"Id":10,"Name":"P1"},{"Id":11,"Name":"P2"}],"Moves":[{"Seat":1},{"Seat":0},{"Seat":1}]}}""",frame);
var priorFrame=JsonSerializer.Deserialize("""{"State":"","Live":true,"Round":1,"Graphs":[{"Round":1,"Computing":true}]}""",frame);
var merged=Run("RouteShare","CompleteFrame",planFrame,priorFrame);
if(frame.GetProperty("Graphs").GetValue(merged)!=null)throw new Exception("stale graph");
var encoded=JsonSerializer.Serialize(Run("HudWire","Send",merged,true),frame);
var result=Run("HudWire","Receive",JsonSerializer.Deserialize(encoded,frame));
var plan=frame.GetProperty("Plan").GetValue(result);
var moves=(Array)plan.GetType().GetProperty("Moves").GetValue(plan);
if(string.Join(",",moves.Cast<object>().Select(m=>m.GetType().GetProperty("Seat").GetValue(m)))!="1,0,1")throw new Exception("order");
Console.WriteLine("PASS no stale graph, order P2 P1 P2");
{
    var progress=JsonSerializer.Deserialize("""{"Round":1,"Steps":[0,1,2]}""",T("HudExecuted"));
    var other=frame.GetProperty("Plan").GetValue(planFrame);
    var select=frame.GetMethod("ProgressFor",BindingFlags.Instance|BindingFlags.NonPublic);
    if(select.Invoke(result,[plan,progress])!=progress || select.Invoke(result,[other,progress])!=null)
        throw new Exception("Guest skipped the start of a replacement route");
    Console.WriteLine("PASS progress belongs to the displayed route only");
}
var graph=T("HudGraph");
{
    var waiting=JsonSerializer.Deserialize("""{"Live":true,"Round":3,"State":"","Realtime":{"Visits":721,"End":5,"Outcome":"胜","MinimumLossProven":true,"Party":[{"ToEnd":13}]},"Plan":{"Start":3,"End":5,"Steps":"胜利","Party":[{"ToEnd":13}]},"Graphs":[{"Round":3,"Computing":true}]}""",frame);
    var recent=JsonSerializer.Deserialize("""{"Start":3,"End":6,"Steps":"胜利","Party":[{"ToEnd":14}]}""",T("HudPlan"));
    var view=JsonSerializer.Deserialize("""{"Round":3,"Actions":[],"Dependencies":[],"Party":[]}""",graph);
    var carry=frame.GetMethod("CarryPendingRounds",BindingFlags.Instance|BindingFlags.NonPublic);
    var held=carry.Invoke(waiting,[recent,view,null,"board",new int[]{3},Array.CreateInstance(graph,0),null]);
    var row=JsonSerializer.SerializeToElement(held,frame).GetProperty("Realtime");
    if(frame.GetProperty("Plan").GetValue(held)!=recent || row.GetProperty("Visits").GetInt64()!=721 ||
        row.GetProperty("End").GetInt32()!=6 || row.GetProperty("Party")[0].GetProperty("ToEnd").GetInt32()!=14 ||
        row.GetProperty("MinimumLossProven").GetBoolean() || frame.GetProperty("Executed").GetValue(held)!=null)
        throw new Exception("Pending graph mixed route, loss, proof or progress");
    Console.WriteLine("PASS pending graph keeps the visible loss with current search work");
    var latest=JsonSerializer.Deserialize("""{"Live":true,"Round":6,"Plan":{"Start":6,"End":7,"Steps":"胜利","Party":[],"Moves":[{"Seat":3,"Kind":1,"CardStateDigest":"same","Picks":[{"Seat":3,"Cards":[{"Id":"SHIV"}]}]}]},"Graphs":[{"Round":6,"Computing":true}]}""",frame);
    var older=JsonSerializer.Deserialize("""{"Start":6,"End":7,"Steps":"胜利","Party":[],"Moves":[{"Seat":3,"Kind":1,"CardStateDigest":"same","Picks":[{"Seat":3,"Cards":[{"Id":"NEUTRALIZE"}]}]}]}""",T("HudPlan"));
    var stale=JsonSerializer.Deserialize("""{"Round":6,"Actions":[],"Dependencies":[],"Party":[]}""",graph);
    var updated=carry.Invoke(latest,[older,stale,null,"board",new int[]{6},Array.CreateInstance(graph,0),null]);
    if(!ReferenceEquals(updated,latest))throw new Exception("Previous graph replaced the new first card's discard");
    Console.WriteLine("PASS first action retains the latest choice during graph rebuild");
}
var ordered=JsonSerializer.Deserialize("""{"Round":1,"Party":[{"Id":1},{"Id":2}],"Actions":[{"Step":0,"Seat":0},{"Step":1,"Seat":1},{"Step":2,"Seat":0}],"Dependencies":[{"Before":0,"After":1},{"Before":1,"After":2}],"Conservative":true}""",graph);
for(int i=0;i<=4;i++){
 var slice=Run("RouteGraphBook","Prefix",ordered,i);
 if(i is 0 or 4){if(slice!=null)throw new Exception("bounds");continue;}
 var arr=Array.CreateInstance(graph,1);arr.SetValue(slice,0);
 if((int)Run("RouteGraphBook","VerifiedGraphCount",(object)arr)!=0)throw new Exception("verified");
 var read=JsonSerializer.Deserialize("{\"State\":\"\",\"Choice\":\"\",\"Live\":true,\"Graphs\":"+JsonSerializer.Serialize(new[]{new{Round=1,Graph=slice,Computing=true}})+"}",frame);
 var received=Run("HudWire","Receive",JsonSerializer.Deserialize(JsonSerializer.Serialize(Run("HudWire","Send",read,true),frame),frame));
 var part=JsonSerializer.SerializeToElement(received).GetProperty("Graphs")[0].GetProperty("Graph");
 if(!part.GetProperty("Conservative").GetBoolean()||part.GetProperty("Actions").GetArrayLength()!=i||part.GetProperty("Dependencies").GetArrayLength()!=i-1)throw new Exception("slice");
}
var best=JsonSerializer.Deserialize("""{"Visits":333,"Party":[],"MinimumLossProven":true,"ZeroLossProven":true,"HpLossProven":true,"ProofPercent":100}""",T("HudBest"));
var cleared=JsonSerializer.SerializeToElement(Run("CombatRuleScope","WithoutProof",best));
if(cleared.GetProperty("Visits").GetInt64()!=333||cleared.GetProperty("MinimumLossProven").GetBoolean()||cleared.GetProperty("ZeroLossProven").GetBoolean()||cleared.GetProperty("ProofPercent").ValueKind!=JsonValueKind.Null)throw new Exception("proof");
Console.WriteLine("PASS transmitted prefixes and proof");
var choiceGraph=JsonSerializer.Deserialize("""
{"Round":1,"Party":[{"Id":1},{"Id":2}],"Actions":[
 {"Step":1,"Seat":1,"Name":"选择","Move":{"Seat":1,"Kind":3}},
 {"Step":2,"Seat":0,"Name":"结束回合"}],"Dependencies":[{"Before":1,"After":2}]}
""",T("HudGraph"));
string WaitForChoice(object g,object menu){
 var projection=Run("HudRouteProjection","Create",g,null,null,1,Array.Empty<ulong>(),menu);
 var waits=projection.GetType().GetProperty("Waits").GetValue(projection);
 var sources=waits.GetType().GetProperty("Item").GetValue(waits,new object[]{2});
 var fields=(string[])Run("HudRouteProjection","WaitFields",sources);
 if(string.Join(" ",fields)!="等 P2 选牌")throw new Exception(string.Join(" ",fields));
 if(menu!=null){
  var prompts=(Array)projection.GetType().GetProperty("Prompts").GetValue(projection);
  var prompt=prompts.Cast<object>().Single();
  var detail=(string)prompt.GetType().GetProperty("Text").GetValue(prompt);
  if((int)prompt.GetType().GetProperty("Seat").GetValue(prompt)!=1||!detail.Contains("+2")||!detail.Contains("+3"))throw new Exception(detail);
 }
 return string.Join(" ",fields);
}
Console.WriteLine("PASS "+WaitForChoice(choiceGraph,null));

var pendingGraph=JsonSerializer.Deserialize("""
{"Round":1,"Party":[{"Id":1},{"Id":2}],"Actions":[
 {"Step":1,"Seat":0,"Name":"药水","Move":{"Seat":0,"Kind":2,"Potion":{"Table":"potions","Key":"test"},"Picks":[{"Seat":2,"Cards":[]}]}},
 {"Step":2,"Seat":0,"Name":"结束回合"}],"Dependencies":[{"Before":1,"After":2}]}
""",T("HudGraph"));
var pendingMenu=JsonSerializer.Deserialize("""
{"Round":1,"Party":[{"Id":1},{"Id":2}],"Prompts":[{"Actor":1,"Chooser":2,"Potion":{"Table":"potions","Key":"test"},
 "Cards":[{"Id":"A","Upgrade":2}],"FollowingPicks":[{"Seat":2,"Cards":[{"Id":"B","Upgrade":3}]}]}]}
""",T("HudPotionMenu"));
Console.WriteLine("PASS pending multi-choice "+WaitForChoice(pendingGraph,pendingMenu));
var implicitOrder=JsonSerializer.Deserialize("""
{"Round":1,"Party":[{"Id":1},{"Id":2}],"Actions":[
 {"Step":0,"Seat":1,"Name":"技能药水","Move":{"Seat":1,"Kind":2,"Potion":{"Table":"potions","Key":"SKILL_POTION.title"},"Picks":[{"Seat":1,"Cards":[]}]}},
 {"Step":1,"Seat":1,"Name":"启动流程"},{"Step":2,"Seat":1,"Name":"闪亮登场"}],"Dependencies":[]}
""",T("HudGraph"));
var skipMenu=JsonSerializer.Deserialize("""
{"Round":1,"Party":[{"Id":1},{"Id":2}],"Prompts":[{"Actor":2,"Chooser":1,"Potion":{"Table":"potions","Key":"SKILL_POTION.title"},"Cards":[],"UseCompleted":true}]}
""",T("HudPotionMenu"));
foreach(bool waiting in new[]{true,false}){
 var progress=JsonSerializer.Deserialize(waiting?"""{"Round":1,"Steps":[0],"PendingChoiceSteps":[0]}""":"""{"Round":1,"Steps":[0]}""",T("HudExecuted"));
 var projected=Run("HudRouteProjection","Create",implicitOrder,null,progress,1,Array.Empty<ulong>(),waiting?skipMenu:null);
 var values=JsonSerializer.SerializeToElement(projected);
 if(values.GetProperty("Actions").GetArrayLength()!=2||values.GetProperty("Prompts").GetArrayLength()!=(waiting?1:0))throw new Exception("choice lost suffix");
 var waits=projected.GetType().GetProperty("Waits").GetValue(projected);
 var sources=waits.GetType().GetProperty("Item").GetValue(waits,new object[]{1});
 if(string.Join(" ",(string[])Run("HudRouteProjection","WaitFields",sources))!=(waiting?"等 P1 选牌":""))throw new Exception("missing transferred wait");
}
Console.WriteLine("PASS cross-player skip and remaining actions");
