using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Combat.History;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Ftue;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Random;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Entities.Actions;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Models;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Settings;
using MegaCrit.Sts2.Core.Unlocks;
using Environment=System.Environment;
using System.Runtime.Loader;
using System.Collections.Concurrent;
using File=System.IO.File;
using Path=System.IO.Path;
using System.Threading;
using System.Threading.Tasks;
using CoopBots.Kernel;
namespace CoopSolver;
#nullable disable
internal static class NativeBridge {
 static CombatState tracked;
 static int phase,id,step;
 static volatile bool enabled;
 static bool tested,available;
 static volatile string failure;
 static int failedJob=-1;
 static string[] initial;
 static readonly List<string> transcript=new();
 static int transcriptBytes;
 static bool canRestart;
 static bool JobFailed=>Volatile.Read(ref failedJob)==id;
 static void StopBattle(Exception ex,bool incomplete=false){
    if(incomplete)canRestart=false;
    if(Interlocked.Exchange(ref failedJob,id)==id)return;
    events?.CompleteAdding();
    GD.PrintErr("[NativePreview] battle "+id+" stopped: "+ex.GetBaseException().Message);
 }
 static long retry;
 static Result cached;
 static readonly System.Collections.Concurrent.ConcurrentQueue<Result> alternatives=new();
 static readonly PotionFront<Result> initialOptions=new(),liveOptions=new();
 static int optionId=-1,optionStep=-1;
 static void RefreshOptions(CombatState room){
    if(optionId!=id){initialOptions.Clear();optionId=id;optionStep=-1;}
    if(optionStep!=step){liveOptions.Clear();optionStep=step;}
    while(alternatives.TryDequeue(out var route)){
        if(route.Id!=id||route.Step>0&&route.Step!=step)continue;
        using var doc=JsonDocument.Parse(route.Line);
        var root=doc.RootElement;
        int loss=root.GetProperty("spent").GetInt32();
        var bottles=new List<SpentPotion>();
        var party=root.GetProperty("partySpent").Deserialize<int[]>();
        foreach(var m in root.GetProperty("moves").EnumerateArray()){
            loss+=m.GetProperty("loss").GetInt32();
            int k=0;
            foreach(var delta in m.GetProperty("losses").EnumerateArray())party[k++]+=delta.GetInt32();
            if(m.GetProperty("slot").GetInt32()<=-3)
                bottles.Add(new(room.Players[m.GetProperty("seat").GetInt32()].NetId,m.GetProperty("id").GetString()));
        }
        var cost=new PotionCost(loss,0,0,bottles.OrderBy(b=>b.Seat).ThenBy(b=>b.Id,StringComparer.Ordinal).ToArray()){SeatLoss=party};
        if(route.Step<=0)initialOptions.Offer(cost,route with {Step=-1},(_,_)=>-1);
        if(route.Step==step)liveOptions.Offer(cost,route,(_,_)=>-1);
    }
 }
 static HudFrame frame;
 static readonly BlockingCollection<(int id,string[] input,BlockingCollection<string> actions)> jobs=new(2);
 static BlockingCollection<string> events;
 record Result(int Id,int Step,string State,string Line,long Count);
 record Progress(int Id,int Step,long Opening,long Live,double OpeningRate,double LiveRate,long Updated,long Bytes,long LiveTrials);
 static volatile Progress progress;
 // Each window measures newly attempted candidates, excluding inherited work.
 sealed class Meter {
    readonly Queue<(long At,long Count)> samples=new();
    int job=-1,position=-1;
    public double Sample(int ticket,int index,long count,long now,bool active){
        if(!active||ticket!=job||position!=index||samples.Count>0&&count<samples.Peek().Count)
            samples.Clear();
        job=ticket;position=index;
        while(samples.Count>1 && now-samples.Peek().At>8000)samples.Dequeue();
        if(!active)return 0;
        samples.Enqueue((now,count));
        var first=samples.Peek();
        return active && now>first.At ? Math.Round((count-first.Count)*1000.0/(now-first.At),3):0;
    }
 }
 static volatile Result result,opening;
 static volatile Result pendingResult;
 static GameAction pendingAction;
 static Result displayedPending;
 static HudFrame pendingFrame;
 static Result shownOpening;
 static HudFrame openingFrame;
 internal static int? OpeningEnemyHp=>openingFrame?.Plan?.EndEnemyHp;
 internal static int? LiveEnemyHp=>frame?.Plan?.EndEnemyHp;
 static object Read(object o,string name)=>o.GetType().GetField(name,BindingFlags.Instance|BindingFlags.NonPublic|BindingFlags.Public)?.GetValue(o);
 static void Trace(object data){
   var text=JsonSerializer.Serialize(data);
   if(canRestart){
      // No disk journal. Limit the extra retained UTF-16 data to 16 MiB per battle.
      if(text.Length>8388608-transcriptBytes){canRestart=false;transcript.Clear();}
      else{transcript.Add(text);transcriptBytes+=text.Length;}
   }
   if(!JobFailed&&!events.TryAdd(text))StopBattle(new Exception("queue full"));
 }
 static void Fail(Exception ex){
    if(System.Threading.Interlocked.CompareExchange(ref failure,"原生搜索启动失败，请查看游戏日志",null)==null)
        GD.PrintErr("[NativePreview] "+ex.GetBaseException().ToString()[..Math.Min(1400,ex.GetBaseException().ToString().Length)]);
 }

 static void Initialize(){
#if COOPSOLVER_LOCAL_PREVIEW
      var mods=ModManager.GetLoadedMods().Where(m=>m.manifest?.affectsGameplay==true).SelectMany(m=>m.assemblies).ToHashSet();
      var patches=new List<int[]>();
      var sources=new List<Assembly>();
      var ordering=new List<object>();
      int Source(Assembly a){
          if(!sources.Contains(a))sources.Add(a);
          return sources.IndexOf(a);
      }
      var models=ModelDb.All.Where(m=>mods.Contains(m.GetType().Assembly))
          .Select(m=>new {index=Source(m.GetType().Assembly),type=m.GetType().FullName,id=m.Id.ToString()}).ToArray();
      var game=typeof(ModManager).Assembly;
      foreach(var method in Harmony.GetAllPatchedMethods().ToArray()){
        if(method.Module!=game.ManifestModule)continue;
        var p=Harmony.GetPatchInfo(method);if(p==null)continue;
        int group=0;
        foreach(var set in new[]{p.Prefixes,p.Postfixes,p.Transpilers,p.Finalizers}){
          group++;
          foreach(var a in set){
            var own=a.PatchMethod.Module.Assembly;
            if(!mods.Contains(own))continue;
            patches.Add([method.MetadataToken,a.PatchMethod.MetadataToken,group,Source(own),a.priority]);
            ordering.Add(new {owner=a.owner,before=a.before,after=a.after});
          }
        }
      }
      if(sources.Count==0 || sources.Any(a=>a.IsDynamic || !File.Exists(a.Location)))return;
      var paths=sources.Select(a=>a.Location).ToArray();
      var origins=sources.Select(a=>{
          var m=ModManager.GetLoadedMods().First(x=>x.assemblies.Contains(a)).manifest;
          return new {m.id,m.name,m.version};
      }).ToArray();
      var manifest=JsonSerializer.Serialize(new {models,ordering,origins});
      var data=Path.GetDirectoryName(game.Location);

      var lib=Path.Combine(Path.GetDirectoryName(typeof(NativeBridge).Assembly.Location),"native");
      if(!File.Exists(Path.Combine(lib,"Engine.dll")))return;
      available=true;
      Task.Factory.StartNew(()=>{
       try{
        var alc=new AssemblyLoadContext("native-preview");

        var driver=alc.LoadFromAssemblyPath(Path.Combine(lib,"Engine.dll"));
        int ticket=0;BlockingCollection<string> q=null;
        var api=driver.GetType("Preview",true);
        api.GetField("Flexible").SetValue(null,(Func<bool>)(()=>!SearchCapacity.SerialPartyMoves));
        api.GetField("Memory").SetValue(null,(Func<long>)(()=>SearchMemoryBudget.ConfiguredLimit));
        api.GetField("Cores").SetValue(null,(Func<int>)(()=>SearchCapacity.Limit));
        api.GetField("Alternative").SetValue(null,(Action<int,string,string>)((i,fields,line)=>{
            if(ticket==Volatile.Read(ref id))alternatives.Enqueue(new(ticket,i,fields,line,0));
        }));
        long nativeBytes=0,liveTrials=0;
        api.GetField("Metrics").SetValue(null,(Action<long,long>)((bytes,trials)=>{nativeBytes=bytes;liveTrials=trials;}));
        Func<string[]> next=()=>{var job=jobs.Take();q=job.actions;ticket=job.id;return job.input;};
        Func<string> take=()=>q.TryTake(out var item,Timeout.Infinite)?item:"{\"kind\":\"stop\"}";
        var startMeter=new Meter();
        var liveMeter=new Meter();
        Action<int,long,long,bool> report=(i,start,live,finished)=>{
            if(ticket!=Volatile.Read(ref id))return;
            long now=Environment.TickCount64;
            bool active=!finished&&enabled;
            double openingRate=startMeter.Sample(ticket,-1,start,now,active);
            double liveRate=liveMeter.Sample(ticket,i,live,now,active);
            progress=new Progress(ticket,i,start,live,openingRate,i==0?openingRate:liveRate,now,nativeBytes,liveTrials);
        };
        Action<int,string,string,long> show=(i,fields,line,n)=>{
            if(ticket!=Volatile.Read(ref id))return;
            if(i<=-2){pendingResult=new Result(ticket,-i-2,fields,line,n);return;}
            if(i<=0)opening=new Result(ticket,-1,fields,line,n);
            if(i>=0)result=new Result(ticket,i,fields,line,n);
        };
        Action<string> info=s=>GD.Print("[NativePreview] "+s);
        Action<string> reject=s=>{
            if(ticket!=Volatile.Read(ref id)||q.IsAddingCompleted)return;
            Volatile.Write(ref failedJob,ticket);
            GD.PrintErr("[NativePreview] battle "+ticket+" stopped: "+s[..Math.Min(1200,s.Length)]);
        };
        driver.GetType("Preview").GetMethod("StartParty").Invoke(null,[data,paths,manifest,game,patches.ToArray(),next,take,show,info,(Func<bool>)(()=>enabled||ticket!=Volatile.Read(ref id)),(Func<bool>)(()=>q.IsAddingCompleted||q.Count>0||ticket!=Volatile.Read(ref id)),(Func<int>)(()=>SearchCapacity.OpeningPercent),reject,report]);
       }catch(Exception ex){Fail(ex);}
      },CancellationToken.None,TaskCreationOptions.LongRunning,TaskScheduler.Default);
#else
      available=false;
      progress=null;
#endif
 }
 internal static bool Failed=>failure!=null||JobFailed;
 internal static bool Restart(CombatState state){
    if(!Owns(state)||failure!=null||!canRestart || initial==null)return false;
    var replay=new BlockingCollection<string>(transcript.Count+64);
    replay.Add(initial[1]);
    foreach(var item in transcript)replay.Add(item);
    var prior=events;
    Interlocked.Increment(ref id);
    prior.CompleteAdding();
    events=replay;shownOpening=opening=cached=result=null;openingFrame=frame=null;enabled=true;retry=0;
    if(jobs.TryAdd((id,[..initial,"restart"],replay)))return true;
    failedJob=id;return false;
 }
 internal static int ActionIndex=>step;
 internal static string Snapshot(CombatState state)=>JsonSerializer.Serialize(NativeFields.Read(state));
 internal static string Playable(CombatState room,HudFrame current){
    var r=cached;
    return Owns(room)&&enabled&&!Failed&&r!=null&&r.Id==id&&r.Step==step&&
        current?.Plan?.ResultKind==HudOutcome.Win&&current.BattleCue!=null&&ReferenceEquals(frame?.Plan,current.Plan)
        ?r.Line:null;
 }
 internal static bool CurrentMatches(CombatState room)=>cached?.State==Snapshot(room);
    // A guest can submit a previously broadcast move while a better line is
    // in flight. Keep only menu-bearing heads for this exact board.
    static readonly List<HudFrame> menuHeads=new();
    static Result menuRoot;
    static void RememberMenu(Result r,HudFrame view){
        if(menuRoot?.Id!=r.Id || menuRoot.Step!=r.Step || menuRoot.State!=r.State){
            menuHeads.Clear();
            menuRoot=r;
        }
        if(view.BattleCue is not {Offers.Length:>0} cue)return;
        menuHeads.RemoveAll(h=>h.BattleCue is {} c && c.Player==cue.Player && c.Kind==cue.Kind &&
            c.SourceId==cue.SourceId && c.TargetId==cue.TargetId && c.Slot==cue.Slot &&
            c.CardDigest==cue.CardDigest && c.Occurrence==cue.Occurrence);
        menuHeads.Insert(0,view);
        if(menuHeads.Count>16)menuHeads.RemoveAt(16);
    }
    internal static HudFrame PriorMenu(CombatState room,GameAction action,Func<HudFrame,bool> matches){
        if(!Owns(room)||menuHeads.Count==0||menuRoot?.Id!=id||
           menuRoot.Step!=step-(seenNative.TryGetValue(action,out _)?1:0))return null;
        var candidate=menuHeads.Find(h=>h.Round==RouteTurnClock.Current(room)&&matches(h));
        return candidate!=null&&menuRoot.State==Snapshot(room)?candidate:null;
    }
 internal static bool Owns(CombatState state)=>phase==1&&ReferenceEquals(state,tracked);
 internal static void Leave(){
   if(phase!=1)return;
   events.CompleteAdding();
   initial=null;canRestart=false;transcript.Clear();transcriptBytes=0;
   menuHeads.Clear();menuRoot=null;
   pendingResult=displayedPending=null;pendingFrame=null;pendingAction=null;
   phase=0;tracked=null;shownOpening=opening=cached=result=null;openingFrame=frame=null;enabled=true;retry=0;
 }
 static bool waitingSetup;
 static readonly Dictionary<int,int> setupAnswers=new();
 static Result setupRoute;
 internal static bool Enter(CombatState state,bool running,bool planSetup=false){
   if(Owns(state))return true;
   bool host=RunManager.Instance.NetService.Type.ToString()=="Host" && state.Players.Count is >=2 and <=4;
   if(!host && (state.Players.Count!=1||RunManager.Instance.NetService.Type.ToString()!="Singleplayer"))return false;
   try{
      if(!tested){tested=true;Initialize();}
      if(!available||failure!=null)return false;
      Leave();
      enabled=running;id++;step=0;
      var sm=SaveManager.Instance;
      var path=ProjectSettings.GlobalizePath(UserDataPathProvider.GetProfileScopedPath(sm.CurrentProfileId,host?"saves/current_run_mp.save":"saves/current_run.save",null,null));
      var encounter=state.Encounter.Id.Entry;
      waitingSetup=planSetup;
      setupAnswers.Clear();setupRoute=null;
      var header=JsonSerializer.Serialize(new{kind="start",encounter,planSetup});
      if(!Path.IsPathFullyQualified(path))path=ProjectSettings.GlobalizePath("user://"+path);
      GD.Print("[NativePreview] active "+encounter+" save="+File.Exists(path));
      if(!File.Exists(path)||new FileInfo(path).Length>8388608){return false;}
      events=new(64);events.Add(header);
      initial=[File.ReadAllText(path),header,encounter];canRestart=true;
      if(!jobs.TryAdd((id,initial,events)))throw new Exception("too many pending fights");
      seenNative.Clear();phase=1;
      var rm=RunManager.Instance;
      rm.PlayerChoiceSynchronizer.PlayerChoiceReceived-=NativeAnswer;rm.PlayerChoiceSynchronizer.PlayerChoiceReceived+=NativeAnswer;
      rm.ActionExecutor.BeforeActionExecuted-=BeforeNative;rm.ActionExecutor.BeforeActionExecuted+=BeforeNative;

      tracked=state;
      return true;
   }catch(Exception e){StopBattle(e,true);Leave();return false;}
 }
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<GameAction,object> seenNative=new();

    static void NativeAnswer(Player player,uint id,NetPlayerChoiceResult answer){
        if(phase==0||failure!=null)return;
        try{

            if(waitingSetup){
                int seat=tracked.Players.ToList().IndexOf(player);
                setupAnswers[seat]=setupAnswers.GetValueOrDefault(seat)+1;
                // StartTurn can ask several players, in any reply order. Keep
                // the same recommendation for those who have yet to answer.
                setupRoute??=cached?.Id==NativeBridge.id && cached.Step==0?cached:result;
                bool more=false;
                if(setupRoute is {Step:0} route){
                    using var doc=JsonDocument.Parse(route.Line);
                    var owners=doc.RootElement.GetProperty("moves")[0].GetProperty("choosers").Deserialize<int[]>();
                    more=owners.GroupBy(x=>x).Any(g=>g.Count()>setupAnswers.GetValueOrDefault(g.Key));
                }
                if(!more){waitingSetup=false;step++;result=null;setupRoute=null;}
                frame=null;retry=0;
            }
            Trace(new {kind="pick",seat=tracked.Players.ToList().IndexOf(player),type=answer.type.ToString(),indexes=answer.indexes?.ToArray(),
                cards=answer.combatCards?.Select(c=>{var m=c.ToCardModelOrNull();
                var pc=player.PlayerCombatState!;
                var pile=new[]{pc.Hand,pc.DrawPile,pc.DiscardPile,pc.ExhaustPile,pc.PlayPile}.FirstOrDefault(z=>z.Cards.Contains(m!));
                return new {slot=pile?.Cards.ToList().IndexOf(m!)??-1,zone=pile==pc.Hand?"Hand":pile==pc.DrawPile?"DrawPile":pile==pc.DiscardPile?"DiscardPile":pile==pc.ExhaustPile?"ExhaustPile":"PlayPile",name=m?.GetType().Name,upgrade=m?.CurrentUpgradeLevel};}).ToArray()});
        }catch(Exception ex){StopBattle(ex,true);}
    }
    static void BeforeNative(GameAction action){
        if(phase==0||failure!=null||!seenNative.TryAdd(action,new object()))return;
        if(tracked==null||action is not (PlayCardAction or EndPlayerTurnAction or UsePotionAction))return;
        try{
            var play=action as PlayCardAction;
            var player=tracked.Players.Single(p=>p.NetId==action.OwnerId);
            var card=play?.NetCombatCard.ToCardModelOrNull() ?? (play==null?null:Read(play,"_card") as CardModel);
            int slot=card==null?-1:player.PlayerCombatState!.Hand.Cards.ToList().IndexOf(card);
            var use=action as UsePotionAction;
            if(use!=null)slot=checked((int)use.PotionIndex);
            var potion=use==null?null:player.GetPotionAtSlotIndex(slot);
            var targetId=play?.TargetId??use?.TargetId;
            int target=targetId==null?-1:tracked.Players.Select(p=>p.Creature).Concat(tracked.Enemies).ToList().FindIndex(c=>c.CombatId==targetId);
            var state=NativeFields.Read(tracked);
            pendingAction=action;pendingResult=displayedPending=null;pendingFrame=null;
            step++;result=null;frame=null;retry=0;
            Trace(new {seat=tracked.Players.ToList().IndexOf(player),kind=action.GetType().Name,slot,target,name=card?.GetType().Name??potion?.GetType().Name,state});
        }catch(Exception ex){StopBattle(ex,true);}
    }
    internal static HudFrame Display(CombatState room,bool run,bool hide,long now,bool settled,bool live,PotionSelection firstChoice,PotionSelection secondChoice){
        RefreshOptions(room);
        var a=firstChoice.Pick(initialOptions.Rows,true);
        var b=secondChoice.Pick(liveOptions.Rows,true);
        var o=opening;
        var r=setupRoute??result;
        if(a!=null&&o?.Id==id)o=a.Value with {Count=o.Count};
        if(b!=null&&r?.Id==id&&r.Step==step)r=b.Value with {Count=r.Count};
        var view=DisplayPlan(room,run,hide,now,settled,live,o,r);
        var sample=progress;
        bool valid=sample!=null && sample.Id==id;
        bool fresh=valid && run && !Failed && Environment.TickCount64-sample.Updated<1500;
        HudBest Row(HudBest best,bool first){
            bool matching=valid && (first||sample.Step==step);
            var n=matching?(first?sample.Opening:sample.Live):0;
            double rate=fresh && matching?(first?sample.OpeningRate:sample.LiveRate):0;
            // An action clears the previous live row before its new root is ready.
            // A missing sample is not a measured zero. A verified result may
            // arrive before the first progress update for the new step.
            bool pending=!matching&&best==null;
            best??=new(0,null,0,RouteTurnClock.Current(room),null,Array.Empty<HudSeat>(),"");
            return best with {Visits=Math.Max(n,best.Visits),Rate=(long)Math.Round(rate),NativeRate=rate,WorkPending=pending,
                Options=hide?null:(first?initialOptions:liveOptions).Rows.Select(x=>x.Cost).ToArray(),
                PotionKey=(first?a:b)?.Cost.Key};
        }
        var start=Row(view.Opening,true);
        var actual=Row(view.Realtime,false);
        var selected=view.Live?actual:start;
        return view with {Opening=start,Realtime=actual,Visits=selected.Visits,Rate=selected.Rate,NativeSearch=!Failed,
            TreeBytes=valid?sample.Bytes:null,LiveChartVisits=valid?sample.LiveTrials:null};
    }
    static HudFrame DisplayPlan(CombatState room,bool run,bool hide,long now,bool settled,bool live,Result o,Result r){
        var current=DisplayCurrent(room,run,hide,now,settled,r);
        if(hide||Failed||o==null||o.Id!=id)return current;
        try{
            if(!ReferenceEquals(shownOpening?.Line,o.Line)||openingFrame==null)
                openingFrame=Build(room,o);
            shownOpening=o;
            var row=openingFrame.Realtime with {Visits=o.Count,Round=RouteTurnClock.Current(room)};
            if(live)return current with {Opening=row};
            return openingFrame with {Live=false,Running=run,Round=RouteTurnClock.Current(room),Visits=o.Count,
                Opening=row,Realtime=current.Realtime,BattleCue=null};
        }catch(Exception e){StopBattle(e);return current with {Plan=null,BattleCue=null,Running=false};}
    }
    static HudFrame DisplayCurrent(CombatState room,bool run,bool hide,long now,bool settled,Result r){
        enabled=run;
        int round=RouteTurnClock.Current(room);
        HudFrame Wait(string message=null)=>new(0,null,round,"","",true,run,null,hide,Warnings:message==null?null:[message]);
        if(Failed)return Wait(failure??"原生试算与当前战斗不一致，已停止推荐") with {Running=false};
        if(hide||(!settled&&!waitingSetup)||room.CurrentSide!=CombatSide.Player)return Wait();
        if(r==null||r.Id!=id||r.Step!=step)return Wait();
        try{
            bool newLine=!ReferenceEquals(r.Line,cached?.Line);
            if(newLine||now>=retry){
                retry=now+250;
                if(!waitingSetup && JsonSerializer.Serialize(NativeFields.Read(room))!=r.State){
                    frame=null;cached=r;return Wait();
                }
                if(frame==null||newLine){
                    frame=Build(room,r);cached=r;
                    RememberMenu(r,frame);
                }
            }
            if(frame==null)return Wait();
            if(cached!=r||frame.Running!=run){
                cached=r;
                frame=frame with {Running=run,Visits=r.Count,Realtime=frame.Realtime with {Visits=r.Count}};
            }
            return frame;
        }catch(Exception e){StopBattle(e);return Wait("原生试算与当前战斗不一致，已停止推荐") with {Running=false};}
    }
    internal static HudFrame PendingBranch(CombatState room,GameAction action){
        var next=pendingResult;
        if(!Owns(room)||!ReferenceEquals(pendingAction,action)||next==null||next.Id!=id||next.Step!=step)
            return null;
        if(!ReferenceEquals(next,displayedPending)){
            displayedPending=next;
            pendingFrame=null;
            try{pendingFrame=Build(room,next,true);}
            catch(Exception ex){StopBattle(ex);}
        }
        return pendingFrame;
    }
    static HudFrame Build(CombatState room,Result data,bool resolving=false){
        int count=room.Players.Count;
        int round=RouteTurnClock.Current(room);
        var moves=new List<HudMove>();
        var targets=new Dictionary<int,uint>();
        var damage=new Dictionary<int,int>();
        var energy=new Dictionary<int,int>();
        var losses=new Dictionary<int,int[]>();
        int[] loss=new int[count],hp=new int[count],dealt=new int[count];
        int enemyHp=0;
        HudBattleCue cue=null;
        using var doc=JsonDocument.Parse(data.Line);
        var root=doc.RootElement;
        var line=root.GetProperty("moves").EnumerateArray().ToArray();
        if(data.Step<0)round=line[0].GetProperty("turn").GetInt32();
        var reports=new List<HudRoundHp>();
        var outcome=root.GetProperty("outcome").GetInt32() switch {1=>HudOutcome.Win,-1=>HudOutcome.Loss,_=>HudOutcome.Unknown};
        int[] total=root.GetProperty("partySpent").Deserialize<int[]>(),potions=root.GetProperty("partyUsed").Deserialize<int[]>();
        if(total.Length!=count||potions.Length!=count)throw new InvalidDataException("party changed");
        foreach(var m in line){
            int turn=m.GetProperty("turn").GetInt32();
            int k=moves.Count;
            int Number(string key)=>m.GetProperty(key).GetInt32();
            int slot=Number("slot"),seat=Number("seat");
            var player=room.Players[seat];
            var id=m.GetProperty("id").GetString();
            uint? target=m.GetProperty("targetId").ValueKind==JsonValueKind.Number?m.GetProperty("targetId").GetUInt32():null;
            if(target.HasValue)targets[k]=target.Value;
            var body=target.HasValue?room.Creatures.FirstOrDefault(x=>x.CombatId==target):null;
            if(!resolving && data.Step>=0 && k==0 && target.HasValue && body==null)throw new Exception("target no longer present");
            HudCardLabel card=slot<0?null:new(id,Number("up"));
            // Parse already verified this action on its pre-play board. The
            // physical card or bottle is no longer in the live hand or belt.
            if(resolving && k==0)
                cue=new(player.NetId,slot<=-3?HudMoveKind.Potion:HudMoveKind.Card,id,
                    Slot:slot<=-3?-3-slot:-1,TargetId:target);
            else if(data.Step>=0 && k==0 && slot!=-2){
                if(slot<=-3){
                    if(player.GetPotionAtSlotIndex(-3-slot)?.Id.Entry!=id)throw new Exception("potion changed");
                    cue=new(player.NetId,HudMoveKind.Potion,id,Slot:-3-slot,TargetId:target);
                }else if(slot<0)cue=new(player.NetId,HudMoveKind.EndTurn);
                else{
                    var hand=player.PlayerCombatState.Hand.Cards;
                    var c=hand[slot];
                    if(c.Id.Entry!=id||c.CurrentUpgradeLevel!=Number("up"))throw new Exception("hand changed");
                    var key=KernelSession.LiveCardStateKey(c);
                    card=CardPresentation.Capture(c,key);
                    cue=new(player.NetId,HudMoveKind.Card,id,CardDigest:HudGraphAction.DigestCardState(key),
                        Occurrence:hand.Take(slot).Count(x=>KernelSession.LiveCardStateKey(x)==key),TargetId:target);
                }
            }
            var choosers=m.GetProperty("choosers").Deserialize<int[]>();
            var picks=m.GetProperty("picks").EnumerateArray().Select((group,index)=>new HudPick(choosers[index]+1,group.EnumerateArray()
                .Select(x=>new HudCardLabel(x.GetProperty("id").GetString(),x.GetProperty("up").GetInt32())).ToArray())).ToArray();
            int? next=k+1<line.Length?line[k+1].GetProperty("turn").GetInt32():null;
            if(next==turn)next=null;
            if(slot<=-3)potions[seat]++;
            if(slot==-2 && picks.Length>0)seat=picks[0].Seat-1;
            moves.Add(new(seat,slot==-2?HudMoveKind.Choice:slot<=-3?HudMoveKind.Potion:slot<0?HudMoveKind.EndTurn:HudMoveKind.Card,card,
                Potion:slot<=-3?new HudName("potions",id+".title"):null,PotionSlot:slot<=-3?-2-slot:null,NextRound:next,
                Target:body==null?null:HudTarget.Of(body,body.Player!=null?room.Players.ToList().IndexOf(body.Player)+1:0,null),Picks:picks.Length==0?null:picks)
            {
                // Keep the exact slot for execution and matching, even when the title alone is unambiguous.
                HidePotionSlot=slot<=-3 && !player.Potions.Where(p=>p.Id.Entry==id).Skip(1).Any()
            });
            hp=m.GetProperty("remaining").Deserialize<int[]>();enemyHp=Number("foe");
            damage[k]=Math.Max(0,Number("damage"));if(slot>=0)energy[k]=Number("energy");
            dealt[seat]+=damage[k];
            var hit=m.GetProperty("losses").Deserialize<int[]>();
            for(int n=0;n<count;n++){loss[n]+=hit[n];total[n]+=hit[n];}
            if(hit.Any(x=>x>0))losses[k]=hit;
            if(next.HasValue||k==line.Length-1){
                reports.Add(new(turn,loss,hp,dealt,damage,enemyHp,energy,EndLoss:losses,IncludesBlockDamage:true));
                loss=new int[count];dealt=new int[count];damage=new();energy=new();losses=new();
            }
        }
        if(cue!=null && moves[0].Picks is {Length:>0} selections){
            var offers=root.GetProperty("menus").Deserialize<NativeOffer[]>();
            if(offers.Length!=selections.Length)throw new InvalidDataException("native choice count");
            cue=cue with {Offers=offers};
        }
        HudPotionMenu setupMenu=null;
        if(data.Step==0 && waitingSetup && moves[0] is {Kind:HudMoveKind.Choice,Picks:{Length:>0} choices}){
            var offers=root.GetProperty("menus").Deserialize<NativeOffer[]>();
            var pending=new List<HudPotionPrompt>();
            var remaining=new List<HudPick>();
            var consumed=new Dictionary<int,int>(setupAnswers);
            for(int i=0;i<choices.Length;i++){
                var pick=choices[i];
                int seat=pick.Seat-1;
                if(consumed.GetValueOrDefault(seat)>0){consumed[seat]--;continue;}
                remaining.Add(pick);
                var owner=room.Players[seat].NetId;
                if(!pending.Any(p=>p.Chooser==owner))
                    pending.Add(new(owner,owner,null,-1,pick.Cards,false,true,BeforeCombatActions:true,NativeOffer:offers[i]));
            }
            if(remaining.Count>0)moves[0]=moves[0] with {Seat=remaining[0].Seat-1,Picks=remaining.ToArray()};
            setupMenu=new(RouteTurnClock.Current(room),room.Players.Select((p,i)=>new HudSeat(p.NetId,$"P{i+1}",p.Character.Id.Entry,null,null,false,false,null)).ToArray(),
                pending.ToArray());
        }
        var first=reports[0];
        var seats=room.Players.Select((player,i)=>new HudSeat(player.NetId,$"P{i+1}",player.Character.Id.Entry,first.Loss[i],
            outcome==HudOutcome.Unknown?null:total[i],first.EndHp[i]<=0,hp[i]<=0,potions[i],hp[i])).ToArray();
        HudPlan plan=new(round,reports[^1].Round,seats,"","","",Rounds:reports.ToArray(),EndEnemyHp:enemyHp,
            EnemyTargets:targets,TeamLoss:outcome==HudOutcome.Unknown?null:total.Sum(),Moves:moves.ToArray(),ResultKind:outcome);
        HudBest row=new(data.Count,null,0,round,plan.End,seats,plan.Outcome);
        HudGraph free=null;
        if(count>1&&root.TryGetProperty("freePair",out var pair)&&pair.GetBoolean()&&
            RouteGraphBook.OrderedView(plan,round) is {Actions.Length:>=2} ordered){
            // Both first actions must still precede the third, even when
            // one of these constraints is implicit within a player column.
            var edges=ordered.Dependencies.Skip(1).ToList();
            if(ordered.Actions.Length>2 && moves[0].Seat!=moves[2].Seat)edges.Add(new(0,2));
            free=ordered with {Dependencies=edges.ToArray(),Conservative=false};
        }
        var graphs=count==1?null:reports.Select(r=>new HudRoundGraph(r.Round,r.Round==round?free:null,false,OriginalOrderVerified:true)).ToArray();
        return new(data.Count,null,round,"","",true,true,plan,Realtime:row,Graphs:graphs,
            BattleCue:cue,PotionMenu:setupMenu);
    }
}
