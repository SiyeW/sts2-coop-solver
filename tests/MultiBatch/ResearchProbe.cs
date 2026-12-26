using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Text.Json;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Actions;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Transport.ENet;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Screens.CharacterSelect;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Settings;
using MegaCrit.Sts2.Core.Unlocks;
using Environment=System.Environment;

[ModInitializer(nameof(Initialize))]
public static class ResearchProbe
{
    // Opt-in combat fixture. Compare an actual input against a single packed step,
    // even if the solver would never recommend the move.
    static readonly string? fixtureCard=Environment.GetEnvironmentVariable("COOP_TEST_FIRST_CARD");
    static int fixtureIssued,fixtureObserved;
    static volatile int fixtureConfirmed;
    static object? fixturePrediction;
    delegate bool Advance<T,A,X,D>(T team,A move,X scratch,ReadOnlySpan<D> choices,out T next);
    public static object PreviewStep<T,A,X,D>(object root,int slot,int seat)
    {
        var play=(A)typeof(A).GetMethod("PlayCard")!.Invoke(null,[slot,-1,(byte)seat])!;
        var step=AccessTools.Method(typeof(T),"TryPlay").CreateDelegate<Advance<T,A,X,D>>();
        if(!step((T)root,play,(X)Activator.CreateInstance(typeof(X),true)!,[],out var next))
            throw new InvalidOperationException("Fixture step incomplete");
        object?[] args=[seat,null,null];
        AccessTools.Method(typeof(T),"Read").Invoke(next,args);
        var s=args[1]!;
        return new {energy=Read(s,"Energy"),hp=Read(Read(s,"Player"),"CurrentHp"),hand=Read(s,"HandCount")};
    }
    static object PredictCard(CombatState room,Player actor,int slot)
    {
        Type Hot(string id)=>AccessTools.TypeByName("CoopBots.Kernel.ReferenceHot."+id);
        var team=Hot("HotTeamState");
        var root=AccessTools.Method(team,"Capture").Invoke(null,[room,null,false,null]);
        return typeof(ResearchProbe).GetMethod(nameof(PreviewStep))!.MakeGenericMethod(team,
            Hot("HotAction"),Hot("HotExecScratch"),Hot("HotChoiceSelection"))
            .Invoke(null,[root,slot,room.Players.ToList().IndexOf(actor)])!;
    }
    static string? traceDir=Environment.GetEnvironmentVariable("COOP_NATIVE_TRACE");
    static void Trace(object data){
        if(!string.IsNullOrEmpty(traceDir))
            File.AppendAllText(Path.Combine(traceDir,$"{battle}.{index}.native.jsonl"),JsonSerializer.Serialize(data)+"\n");
    }
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<GameAction,object> seenNative=new();

    static void NativeAnswer(Player player,uint id,NetPlayerChoiceResult answer){
        if(tracked==null)return;
        try{

            Trace(new {kind="pick",seat=tracked.Players.ToList().IndexOf(player),type=answer.type.ToString(),indexes=answer.indexes?.ToArray(),
                cards=answer.combatCards?.Select(c=>{var m=c.ToCardModelOrNull();
                var pc=player.PlayerCombatState!;
                var pile=new[]{pc.Hand,pc.DrawPile,pc.DiscardPile,pc.ExhaustPile,pc.PlayPile}.FirstOrDefault(z=>z.Cards.Contains(m!));
                return new {slot=pile?.Cards.ToList().IndexOf(m!)??-1,zone=pile==pc.Hand?"Hand":pile==pc.DrawPile?"DrawPile":pile==pc.DiscardPile?"DiscardPile":pile==pc.ExhaustPile?"ExhaustPile":"PlayPile",name=m?.GetType().Name,upgrade=m?.CurrentUpgradeLevel};}).ToArray()});
        }catch(Exception ex){Trace(new {kind="error",error=ex.ToString()});}
    }
    static void BeforeNative(GameAction action){
        if(tracked==null||!seenNative.TryAdd(action,new object()))return;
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

            Trace(new {seat=tracked.Players.ToList().IndexOf(player),kind=action.GetType().Name,slot,target,name=card?.GetType().Name??potion?.GetType().Name,state});
        }catch(Exception ex){Trace(new {kind="error",error=ex.ToString()});}
    }
    private static string Setting(string key) => Environment.GetEnvironmentVariable("COOP_BATCH_"+key)
        ?? throw new InvalidOperationException("Missing batch setting "+key);
    private static readonly object logLock = new();
    private static readonly Harmony patches = new("coopsolver.test.multiplayer");
    private static readonly int index = int.Parse(Setting("INDEX"));
    private static readonly string[] roles = Setting("TEAM").Split(',');
    private static readonly int level = int.Parse(Setting("ASCENSION"));
    private static readonly string seed = Setting("SEED");
    private static readonly string output = Setting("EVENTS");
    private static readonly string commandFile = Setting("COMMAND");
    private static readonly ushort port = ushort.Parse(Setting("PORT"));
    private static readonly ulong local = Account(index);
    private static ulong Account(int seat) => seat==0 ? 1UL : 999UL+(ulong)seat;
    private static bool selected, ready, joined, ended, enabled;
    private static long next, lastCommand, lastReport, menuOpened, submitOpeningAt;
    private static object? delayedMenu;
    private static readonly string mode=Setting("MODE");
    private static readonly bool recording=Environment.GetEnvironmentVariable("COOP_BATCH_REPLAY_INPUTS")=="1";
    private static long recordedMenuSeq=-1;
    private static int recordedPick;
    private static void BindRecordedPick(JsonElement request,object current,Player player)
    {
        long seq=request.GetProperty("seq").GetInt64();
        if(recordedMenuSeq!=seq){recordedMenuSeq=seq;recordedPick=0;}
        var offer=AccessTools.Method(menuType,"ObserveOffer").Invoke(null,[player]);
        if(offer==null)return;
        var choices=request.GetProperty("recordedPicks");
        if(recordedPick>=choices.GetArrayLength())throw new InvalidOperationException("Unexpected recorded choice");
        var ids=choices[recordedPick].EnumerateArray().Select(c=>c.GetString()).ToArray();
        var cards=Items(Read(offer,"Cards")).Cast<CardModel>().ToArray();
        if(ids.Length<(int)Read(offer,"Min")! || ids.Length>(int)Read(offer,"Max")!)
            throw new InvalidOperationException("Recorded selection size changed");
        var picks=new List<CardModel>(ids.Length);
        foreach(var id in ids)
        {
            var matching=cards.Where(card=>card.Id.Entry==id && !picks.Contains(card)).ToArray();
            if(matching.Length==0 || matching.Select(card=>liveKey!.Invoke(null,[card])).Distinct().Count()!=1)
                throw new InvalidOperationException("Recorded selection cannot identify a card: "+id);
            picks.Add(matching[0]);
        }
        AccessTools.Field(menuType,"picks").SetValue(current,picks.ToArray());
        recordedPick++;
        menu=current;
        menuIdentity=Read(current,"Identity");
        Log("pick",new {sequence=seq,cards=ids});
    }
    private static Func<CombatState,int> routeTurn=null!;
    private static Func<long> boardRevision=null!;
    private static (int Battle,int Turn,uint Action,long Revision) observedPosition;
    private static string? observedWitness;
    private static long witnessExpires;
    private static MethodInfo? graphCue,orderedView,nativeOwns;
    private static Type? nativeBridge;
    private static MethodInfo? nextGraphAction;
    private static Type? choiceType, layoutType;
    private static long menuSequence;
    private static int menuCursor;
    private static int battle, hudSeen;
    private static string lastRoom="", lastState="";
    private static CombatState? tracked;
    private static object? advisor, aiLoop, menu, menuIdentity;
    private static object? unmatchedMenu;
    private static Type? menuType;
    private static MethodInfo? liveKey, digest, witness, rootWitness;
    private static GameAction? sent;
    private static int restartBattle=-1, layoutBattle=-1, verifiedLayout=-1;
    private static readonly string? nativeLayout=Environment.GetEnvironmentVariable("COOP_TEST_NATIVE_LAYOUT");
    private static string? lastMiss;
    private static long Now => Environment.TickCount64;
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(Type type,string key),(PropertyInfo? prop,FieldInfo? field)> members=new();
    private static object? Read(object? obj,string key)
    {
        if(obj==null)return null;
        var pair=members.GetOrAdd((obj.GetType(),key),static k=>
            (AccessTools.Property(k.type,k.key),AccessTools.Field(k.type,k.key)));
        return pair.prop?.GetValue(obj) ?? pair.field?.GetValue(obj);
    }
    private static StreamWriter? eventLog;
    private static IEnumerable<object> Items(object? obj) => (obj as IEnumerable)?.Cast<object>() ?? [];
    private static void Log(string kind,object detail)
    {
        lock(logLock)
        {
            // The coordinator tails complete lines. Keep each receipt visible
            // immediately without reopening the same file for every event.
            eventLog??=new StreamWriter(new FileStream(output,FileMode.Append,System.IO.FileAccess.Write,
                FileShare.ReadWrite|FileShare.Delete),new System.Text.UTF8Encoding(false)){AutoFlush=true};
            eventLog.WriteLine(JsonSerializer.Serialize(new {time=DateTimeOffset.UtcNow,seat=index,battle,kind,detail}));
        }
    }
    [ThreadStatic] private static bool probingGuide;
    // Keep the real cached progress, but submit a different receipt to the
    // recorder in isolation. The cache must never excuse a skipped card.
    private static void CheckCurrentGuide(object __instance,GameAction __0,CombatState __1,object __2)
    {
        if(probingGuide || index!=0 || __0.OwnerId==local || __0 is not PlayCardAction ||
            Read(__instance,"startingRoute")==null)return;
        var inputs=(IDictionary)Read(__instance,"recordedInputs")!;
        var input=inputs[__0];
        if(Read(input,"Expected")==null || Read(input,"Followed") is not true)return;
        var begin=AccessTools.Method(__instance.GetType(),"BeginBattleRecord");
        probingGuide=true;
        try
        {
            bool Reject(string key,object value)
            {
                var other=AccessTools.Method(__2.GetType(),"<Clone>$").Invoke(__2,null);
                AccessTools.Property(__2.GetType(),key).SetValue(other,value);
                inputs.Remove(__0);
                begin.Invoke(__instance,[__0,__1,other]);
                return Read(inputs[__0],"Expected")!=null && Read(inputs[__0],"Followed") is false;
            }
            bool endRejected=Reject("Kind","end");
            bool targetRejected=Reject("Target",uint.MaxValue);
            var frame=Read(__instance,"hudFrame")!;
            bool flashChecked=false;
            if(Read(frame,"Realtime") is {} row && Read(row,"End")!=null &&
                Read(frame,"LiveSettling") is false && Read(frame,"LiveHold")?.ToString()=="None" &&
                Read(row,"Checking") is false && Read(row,"Outcome") is string outcome &&
                Items(Read(row,"Party")).All(p=>Read(p,"ToEnd") is int))
            {
                int total=Items(Read(row,"Party")).Sum(p=>(int)Read(p,"ToEnd")!);
                var tracker=Activator.CreateInstance(Read(__instance,"liveChanges")!.GetType(),true)!;
                var depart=AccessTools.Method(tracker.GetType(),"Depart");
                var display=AccessTools.Method(tracker.GetType(),"Display");
                void Check(object view,bool host,long revision,bool red)
                {
                    var result=Read(display.Invoke(tracker,[view,host]),"Realtime");
                    if(!Equals(Read(result,"LossRevision"),revision) || !Equals(Read(result,"LossIncreased"),red))
                        throw new InvalidOperationException("Wrong loss flash on recovered route");
                }
                var hold=AccessTools.Method(frame.GetType(),"<Clone>$").Invoke(frame,null)!;
                AccessTools.Property(frame.GetType(),"LiveSettling").SetValue(hold,true);
                depart.Invoke(tracker,[total-1,outcome]);
                Check(hold,true,0,false);
                Check(frame,true,1,true);
                Check(frame,false,1,true);
                Check(frame,true,1,true);
                depart.Invoke(tracker,[total,outcome]);
                Check(frame,true,1,true);
                depart.Invoke(tracker,[total+1,outcome]);
                Check(frame,true,2,false);
                flashChecked=true;
            }
            Log("guide-race-test",new {actionId=__0.Id,endRejected,targetRejected,flashChecked});
        }
        finally {inputs[__0]=input;probingGuide=false;}
    }
    private static HarmonyMethod Hook(string name) => new(typeof(ResearchProbe),name);
    private static IEnumerable<CodeInstruction> BindLocal(IEnumerable<CodeInstruction> instructions)
    {
        var code=instructions.ToArray();
        code.Single(i=>i.opcode==OpCodes.Ldstr && i.operand is "0.0.0.0").operand="127.0.0.1";
        return code;
    }
    private static void HostPort(ref ushort __0) => __0=port;
    private static void JoinPort(ref string __1,ref ushort __2)
    {
        __1="127.0.0.1";
        __2=port;
    }

    // Only the observer sees a single local seat. Game and network code keep the real roster.
    private static IReadOnlyList<Player> LocalPlayers(RunState run)
    {
        var player=run.Players.FirstOrDefault(p=>p.NetId==local);
        return player==null ? Array.Empty<Player>() : new[]{player};
    }
    private static IEnumerable<CodeInstruction> ProjectSeat(IEnumerable<CodeInstruction> instructions)
    {
        var players=AccessTools.PropertyGetter(typeof(RunState),nameof(RunState.Players));
        var localPlayers=AccessTools.Method(typeof(ResearchProbe),nameof(LocalPlayers));
        foreach(var instruction in instructions)
        {
            if(instruction.Calls(players))
            {
                instruction.opcode=OpCodes.Call;
                instruction.operand=localPlayers;
            }
            yield return instruction;
        }
    }

    private static RunState LocalRun(RunState run)
    {
        var view=(RunState)AccessTools.Method(typeof(object),"MemberwiseClone").Invoke(run,null)!;
        AccessTools.Field(typeof(RunState),"_players").SetValue(view,LocalPlayers(run).ToList());
        return view;
    }
    private static IEnumerable<CodeInstruction> ProjectEncoder(IEnumerable<CodeInstruction> instructions)
    {
        var run=AccessTools.PropertyGetter(AccessTools.TypeByName("SpireHost.Driver.RunContext"),"Run");
        foreach(var instruction in instructions)
        {
            yield return instruction;
            if(instruction.Calls(run))
                yield return CodeInstruction.Call(typeof(ResearchProbe),nameof(LocalRun));
        }
    }

    private static void InstallObserver()
    {
        var scanner=AccessTools.TypeByName("SpireAdvisor.Decisions.Scanner");
        var assembly=scanner.Assembly;
        var getter=AccessTools.PropertyGetter(typeof(RunState),nameof(RunState.Players));
        int patched=0;
        foreach(string name in new[]{"SpireAdvisor.Decisions.Scanner","SpireAdvisor.Advisor.AdvisorLoop",
            "SpireAdvisor.Game.AutoPlay","SpireAdvisor.Game.WinHistory","SpireAdvisor.Decisions.RoomDecisions",
            "SpireAdvisor.Decisions.CardSelectBuilder"})
        {
            var type=assembly.GetType(name,true)!;
            foreach(var method in AccessTools.GetDeclaredMethods(type))
            {
                if(method.ContainsGenericParameters || method.GetMethodBody()==null)continue;
                if(!PatchProcessor.GetOriginalInstructions(method).Any(ins=>ins.Calls(getter)))continue;
                patches.Patch(method,transpiler:Hook(nameof(ProjectSeat)));
                patched++;
            }
        }
        patches.Patch(AccessTools.Method("SpireHost.Obs.Encoding.ObsEncoder:Begin"),transpiler:Hook(nameof(ProjectEncoder)));
        ShopAnimationGate.Install(patches);
        patches.Patch(AccessTools.Method("SpireAdvisor.Game.AutoPlay:Tick"),prefix:Hook(nameof(GateAutoPlay)));
        patches.Patch(AccessTools.Method("SpireAdvisor.Advisor.AdvisorLoop:Step"),prefix:Hook(nameof(GateDecision)));
        patches.Patch(AccessTools.Method("SpireAdvisor.Game.SelectionCapture:Top"),postfix:Hook(nameof(LocalPrompt)));
        patches.Patch(AccessTools.Method("SpireAdvisor.Game.Assist:Apply"),prefix:Hook(nameof(ObserveDecision)));
        Log("projection",new {patched});
    }
    private static void LocalPrompt(ref object? __result)
    {
        if (__result==null || Read(__result,"Player") is Player player && player.NetId==local) return;
        var prompts=AccessTools.Field(AccessTools.TypeByName("SpireAdvisor.Game.SelectionCapture"),"_open");
        __result=Items(prompts.GetValue(null)).LastOrDefault(p=>Read(p,"Player") is Player owner && owner.NetId==local);
    }

    private static bool InCombat()
    {
        var combat=CombatManager.Instance;
        return combat.IsInProgress || combat.IsStarting || combat.IsEnding;
    }
    // Blitz can award multiple rounds of relics. The single-player advisor
    // retries against stale holders after the first round and then pauses.
    private static bool HandleTreasure(bool tick)
    {
        var manager=RunManager.Instance;
        var run=manager.DebugOnlyGetState();
        if(run?.CurrentRoom?.GetType().Name!="TreasureRoom" ||
           MegaCrit.Sts2.Core.Nodes.Screens.Map.NMapScreen.Instance?.IsOpen==true)return false;
        var sync=manager.TreasureRoomRelicSynchronizer;
        if(sync?.CurrentRelics==null || !sync.CurrentRelics.Any())return false;
        var actor=run.Players.FirstOrDefault(p=>p.NetId==local);
        if(actor==null || Read(sync.GetPlayerVote(actor),"voteReceived") is true)return true;
#if !COOPSOLVER_GAME_STABLE
        if(Read(sync,"_currentRound") is not int round || round<1)return false;
#endif
        if(tick)BatchMenu.Tick(seed+index,Log,true);
        return true;
    }

    private static readonly string? rewardGate=Environment.GetEnvironmentVariable("COOP_BATCH_REWARD_GATE");
    private static int releasedBattle;
    private static bool CanClaimRewards()
    {
        if(string.IsNullOrEmpty(rewardGate) || releasedBattle>=battle)return true;
        if(tracked!=null || !File.Exists(rewardGate+battle))return false;
        releasedBattle=battle;
        return true;
    }
    private static bool GateDecision()
    {
        if(!joined || ended || InCombat() || !CanClaimRewards() || !ShopAnimationGate.Ready() || HandleTreasure(false))return false;
        var manager=RunManager.Instance;
#if !COOPSOLVER_GAME_STABLE
        if(manager.IsChangingRooms)return false;
#endif
        var player=manager.DebugOnlyGetState()?.Players.FirstOrDefault(p=>p.NetId==local);
        // A native map vote is already a completed input. Further "Travel"
        // clicks while a peer finishes their room trip the solo retry limiter.
        return player!=null && manager.MapSelectionSynchronizer?.GetVote(player)==null;
    }
    private static bool GateAutoPlay(object __0)
    {
        aiLoop=__0;
        return GateDecision();
    }
    private static bool ObserveDecision(object __0,int __1)
    {
        if(!GateDecision())return false;
        var row=Items(Read(__0,"Actions")).ElementAt(__1);
        Log("decision",new {kind=Read(__0,"Kind")?.ToString(),row=__1,verb=Read(row,"Verb")?.ToString(),
            floor=RunManager.Instance.DebugOnlyGetState()?.TotalFloor});
        return true;
    }

    // Stall only the recommendation channel. Gameplay inputs and combat
    // synchronization keep running on the ordinary game connection.
    private static readonly int guideDelay=int.TryParse(Environment.GetEnvironmentVariable("COOP_BATCH_GUIDE_DELAY_MS"),out int delay)?Math.Clamp(delay,0,5000):0;
    private static long releaseGuide;
    private static bool HoldGuide(object __instance)
    {
        if(Read(__instance,"received")==null)return true;
        if(releaseGuide==0)releaseGuide=Now+guideDelay;
        if(Now<releaseGuide)return false;
        Log("guide-released",new {waitMs=Now-releaseGuide+guideDelay});
        releaseGuide=0;
        return true;
    }
    private static void CaptureAdvisor(object __instance) => advisor=__instance;
    private static long tickStart;
    private static double solverMs;
    // Diagnostic-only wall vs CPU time. Only the Windows frame probe calls these.
    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentThread();
    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern bool GetThreadTimes(IntPtr handle,out long created,out long exit,out long kernel,out long user);
    private static long ThreadCpu()=>OperatingSystem.IsWindows() &&
        GetThreadTimes(GetCurrentThread(),out _,out _,out long k,out long u)?k+u:0;
    private static long cpuStart,solverCpu,lastCpu;
    // Only in frame diagnostics. Includes soft faults, so a spike alone is
    // not evidence of disk I/O. Read directly to avoid allocating a Process.
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct ProcessMemory
    {
        public uint Size,Faults;
        public nuint PeakWorkingSet,WorkingSet,PeakPaged,Paged,PeakNonPaged,NonPaged,Pagefile,PeakPagefile;
    }
    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern bool K32GetProcessMemoryInfo(IntPtr process,out ProcessMemory counters,uint size);
    private static uint previousFaults;
    private static readonly uint memorySize=(uint)System.Runtime.InteropServices.Marshal.SizeOf<ProcessMemory>();
    private static class Pulse
    {
        internal static long Gap;
        internal static int Blocked;
        internal static long Contention;
        internal static void Start()
        {
            var main=System.Threading.Thread.CurrentThread;
            Contention=System.Threading.Monitor.LockContentionCount;
            new System.Threading.Thread(()=>
            {
                long prev=Stopwatch.GetTimestamp();
                while(!System.Threading.Volatile.Read(ref ended))
                {
                    System.Threading.Thread.Sleep(4);
                    long now=Stopwatch.GetTimestamp(),gap=now-prev;
                    if((main.ThreadState & System.Threading.ThreadState.WaitSleepJoin)!=0)
                        System.Threading.Interlocked.Increment(ref Blocked);
                    if(gap>System.Threading.Volatile.Read(ref Gap))System.Threading.Interlocked.Exchange(ref Gap,gap);
                    prev=now;
                }
            }){IsBackground=true,Name="Frame probe"}.Start();
        }
    }
    // Inclusive times. Keep fast calls too. Snapshot only long frames and 2s totals.
    private sealed class PhaseCounter
    {
        internal long Calls,Total,Peak,At1,At16,At50,At100;
        internal void Add(long ticks)
        {
            Calls++;
            Total+=ticks;
            Peak=Math.Max(Peak,ticks);
            long units=ticks*1000;
            if(units>=Stopwatch.Frequency)At1++;
            if(units>=16*Stopwatch.Frequency)At16++;
            if(units>=50*Stopwatch.Frequency)At50++;
            if(units>=100*Stopwatch.Frequency)At100++;
        }
        internal double Milliseconds=>Total*1000d/Stopwatch.Frequency;
        internal object Snapshot()=>new {calls=Calls,totalMs=Milliseconds,maxMs=Peak*1000d/Stopwatch.Frequency,
            atLeast1=At1,atLeast16=At16,atLeast50=At50,atLeast100=At100};
        internal void Reset()=>Calls=Total=Peak=At1=At16=At50=At100=0;
    }
    private sealed class Timings
    {
        internal readonly PhaseCounter Frame=new(),Window=new();
        internal void Add(long ticks){Frame.Add(ticks);Window.Add(ticks);}
    }
    [ThreadStatic] private static Dictionary<MethodBase,Timings>? methods;
    [ThreadStatic] private static Dictionary<string,Timings>? stats;
    private static Timings Counter(string key)
    {
        var map=stats??=new();
        if(!map.TryGetValue(key,out var c))map[key]=c=new();
        return c;
    }
    private static Dictionary<string,object>? SnapshotStats(bool window)
    {
        if(stats==null)return null;
        var result=new Dictionary<string,object>();
        foreach(var pair in stats){
            var c=window?pair.Value.Window:pair.Value.Frame;
            if(c.Calls!=0)result.Add(pair.Key,c.Snapshot());
            if(window)c.Reset();
        }
        return result;
    }
    private static Dictionary<string,double>? FrameTimes()
    {
        if(stats==null)return null;
        var result=new Dictionary<string,double>();
        foreach(var pair in stats)
            if(pair.Value.Frame.Calls!=0)result.Add(pair.Key,pair.Value.Frame.Milliseconds);
        return result;
    }
    private static void StartPhase(out long __state)=>__state=Stopwatch.GetTimestamp();
    private static void EndPhase(MethodBase __originalMethod,long __state)
    {
        long ticks=Stopwatch.GetTimestamp()-__state;
        var map=methods??=new();
        if(!map.TryGetValue(__originalMethod,out var c))
            map[__originalMethod]=c=Counter(__originalMethod.DeclaringType?.Name+"."+__originalMethod.Name);
        c.Add(ticks);
    }

    private static TimeSpan jitStart,solverJit;
    private static void StartTick()
    {
        jitStart=System.Runtime.JitInfo.GetCompilationTime(currentThread:true);
        cpuStart=ThreadCpu();
        tickStart=Stopwatch.GetTimestamp();
    }
    private static void EndTick()
    {
        solverMs+=Stopwatch.GetElapsedTime(tickStart).TotalMilliseconds;
        solverCpu+=ThreadCpu()-cpuStart;
        solverJit+=System.Runtime.JitInfo.GetCompilationTime(currentThread:true)-jitStart;
    }
    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
    private static RuntimeTimeline? timeline;
    private sealed class RuntimeTimeline : System.Diagnostics.Tracing.EventListener
    {
        private readonly uint main=GetCurrentThreadId();
        private readonly List<object> events=new();
        private DateTime suspended,stopped,restarting;
        private long lastBlocking,lastBackground;
        private static object? Completed(GCKind kind,ref long seen)
        {
            var info=GC.GetGCMemoryInfo(kind);
            if(info.Index==seen)return null;
            seen=info.Index;
            var gens=info.GenerationInfo;
            var sizes=new long[gens.Length*4];
            for(int i=0;i<gens.Length;i++){
                sizes[4*i]=gens[i].SizeBeforeBytes;
                sizes[4*i+1]=gens[i].FragmentationBeforeBytes;
                sizes[4*i+2]=gens[i].SizeAfterBytes;
                sizes[4*i+3]=gens[i].FragmentationAfterBytes;
            }
            return new {info.Index,info.Compacted,info.Concurrent,info.PromotedBytes,info.MemoryLoadBytes,
                info.HighMemoryLoadThresholdBytes,sizes,pauses=info.PauseDurations.ToArray().Select(d=>d.TotalMilliseconds).ToArray()};
        }
        public object? CompletedCollections()
        {
            var blocking=Completed(GCKind.FullBlocking,ref lastBlocking);
            var background=Completed(GCKind.Background,ref lastBackground);
            return blocking==null && background==null ? null : new {blocking,background};
        }
        private int reason,number;
        protected override void OnEventSourceCreated(System.Diagnostics.Tracing.EventSource source)
        {
            if(source.Name=="Microsoft-Windows-DotNETRuntime")
                EnableEvents(source,System.Diagnostics.Tracing.EventLevel.Verbose,(System.Diagnostics.Tracing.EventKeywords)17);
        }
        protected override void OnEventWritten(System.Diagnostics.Tracing.EventWrittenEventArgs e)
        {
            if(events==null || e.EventId is not (1 or 2 or 3 or 7 or 8 or 9 or 145 or 202 or 205))return;
            lock(events)
            {
                if(e.EventId==9 && e.Payload is {Count:>=2} start)
                {
                    stopped=restarting=default;suspended=e.TimeStamp;reason=Convert.ToInt32(start[0]);number=Convert.ToInt32(start[1]);
                }
                if(e.EventId==8)stopped=e.TimeStamp;
                if(e.EventId==7)restarting=e.TimeStamp;
                if(events.Count>=2048)return;
                if(e.EventId==3 && suspended!=default)
                {
                    double ms=(e.TimeStamp-suspended).TotalMilliseconds;
                    if(ms>=10){
                        bool valid=suspended<=stopped && stopped<=restarting && restarting<=e.TimeStamp;
                        events.Add(new {at=suspended.ToUniversalTime(),ms,reason,number,
                            stopMs=valid?(stopped-suspended).TotalMilliseconds:-1,
                            pausedMs=valid?(restarting-stopped).TotalMilliseconds:-1,
                            resumeMs=valid?(e.TimeStamp-restarting).TotalMilliseconds:-1});
                    }
                    suspended=default;
                }
                if(e.EventId==1 && e.Payload is {Count:>=4} gc && Convert.ToInt32(gc[1])==2)
                    events.Add(new {at=e.TimeStamp.ToUniversalTime(),id=gc[0],cause=gc[2],kind=gc[3]});
                if(e.EventId==2 && e.Payload is {Count:>=2} end && Convert.ToInt32(end[1])==2)
                    events.Add(new {at=e.TimeStamp.ToUniversalTime(),finished=end[0]});
                if((e.EventId==202 && suspended!=default && (e.TimeStamp-suspended).TotalMilliseconds>=15) ||
                   (e.EventId==205 && e.Payload is {Count:>=3} h && Convert.ToInt32(h[2])==2))
                    events.Add(new {at=e.TimeStamp.ToUniversalTime(),phase=e.EventName,fields=e.PayloadNames,values=e.Payload});
                if(e.EventId==145 && e.OSThreadId==main && e.Payload is {Count:>=6} method && method[4] is string ns && ns.StartsWith("Coop",StringComparison.Ordinal))
                    events.Add(new {at=e.TimeStamp.ToUniversalTime(),jit=$"{method[4]}.{method[5]}",size=method[3]});
            }
        }
        internal object[] Drain()
        {
            lock(events){var result=events.ToArray();events.Clear();return result;}
        }
    }
    private sealed class AllocationProbe : System.Diagnostics.Tracing.EventListener
    {
        private readonly Dictionary<string,long> totals=new();
        private readonly Queue<(int index,int reason,int kind)> full=new();
        internal object[] Collections()
        {
            lock(totals)
            {
                var result=full.Select(v=>(object)new{v.index,v.reason,v.kind}).ToArray();
                full.Clear();
                return result;
            }
        }
        protected override void OnEventSourceCreated(System.Diagnostics.Tracing.EventSource source)
        {
            if(source.Name=="Microsoft-Windows-DotNETRuntime")
                EnableEvents(source,System.Diagnostics.Tracing.EventLevel.Verbose,(System.Diagnostics.Tracing.EventKeywords)1);
        }
        protected override void OnEventWritten(System.Diagnostics.Tracing.EventWrittenEventArgs data)
        {
            if(data.EventId==1 && data.Payload is {Count:>=4} start && totals!=null && full!=null && Convert.ToInt32(start[1])==2)
            {
                lock(totals)
                {
                    if(full.Count>=64)full.Dequeue();
                    full.Enqueue((Convert.ToInt32(start[0]),Convert.ToInt32(start[2]),Convert.ToInt32(start[3])));
                }
            }
            if(data.EventId!=10 || data.Payload is not { Count:>=6 } p || p[5] is not string name || totals==null)return;
            if(Convert.ToInt32(p[1])==1 && p.Count>=9)name+=" large "+Convert.ToInt64(p[8])/1024+" KiB";
            lock(totals)totals[name]=totals.GetValueOrDefault(name)+Convert.ToInt64(p[3]);
        }
        internal object Snapshot()
        {
            lock(totals)return totals.OrderByDescending(t=>t.Value).Take(15).ToArray();
        }
    }
    private static AllocationProbe? allocations;
    private static void AllowHud(ref bool __result) => __result=true;
    private static void WatchTrace(string kind,object data)
    {
        // Guests enqueue a request. Only the synchronized action actually runs locally.
        if(kind=="action" && fixtureCard!=null && fixtureIssued==battle &&
            Read(Read(data,"detail"),"actual") is {} confirmation &&
            Read(confirmation,"cardOrPotion") is string name && name==fixtureCard &&
            Convert.ToInt32(Read(confirmation,"seat"))==index+1)
            fixtureConfirmed=battle;
        if(kind is "tree_perf" or "tree_match" or "recommendation_changed" or "opening_promotion_verified" or "opening_step_corrected" or "opening_result_corrected" or "live_loss_increase" or "live_suffix_difference" or "live_progress_wait" or "capture_rejected" or "choice_departure" or "packed_replay_error" or "search_error" or "opening_promotion_failed" or
           "auto_play_position_mismatch" or "auto_play_choice_departure" or "action" or "live_reconcile" or "battle_start" or
           "menu_search_root" or "menu_branch_rejected" or "menu_preview_at_memory_limit" or "live_memory_recovery" or
           "opening_answer" or "opening_choice_departure" or "opening_handoff" or "opening_setup_recovered" or "opening_choice_suffix_ready" or
           "early_end_departure" or "search_bind" or "search_packed_compaction" or "search_packed_pass_peak")
            Log(kind,data);
        if(kind=="action" && tracked is {} combat && Read(Read(data,"detail"),"actual") is {} move &&
            Read(move,"cardOrPotion") is string id && id is "ONE_FOR_ALL" or "FOUL_POTION" or "RALLY" or "COMPACT")
            Log("native-resolution",new {id,round=combat.RoundNumber,
                party=combat.Players.Select(p=>new {seat=p.NetId,hp=p.Creature.CurrentHp,block=p.Creature.Block,
                    powers=p.Creature.Powers.Select(effect=>new {id=effect.Id.Entry,effect.Amount}).ToArray()}).ToArray(),
                enemies=combat.Enemies.Select(e=>new {e.CombatId,hp=e.CurrentHp,block=e.Block}).ToArray()});
        if(kind=="live_display" && Read(data,"detail") is {} display)
        {
            if(enabled && Read(display,"diverged") is true)Log("route-departure",data);
            if(Read(display,"SearchError") is string { Length: >0 } error)
                Log("hud-search-error",new {error,frameRound=Read(display,"frameRound"),
                    root=Read(display,"liveRoot"),hold=Read(display,"hold"),
                    ongoing=RunManager.Instance.ActionExecutor.CurrentlyRunningAction?.GetType().Name});
        }
    }
    private static void Finished(bool isVictory)
    {
        ended=true;
        if(tracked!=null&&!string.IsNullOrEmpty(traceDir)){
            Trace(new {kind="stop",hp=tracked.Players.Select(p=>p.Creature.CurrentHp).ToArray()});
            tracked=null;
        }
        Log("terminal",new {outcome=isVictory?"victory":"defeat"});
    }
    public static void Initialize()
    {
        if(index==0)
            patches.Patch(AccessTools.Method(typeof(ENetHost),"StartHost"),prefix:Hook(nameof(HostPort)),transpiler:Hook(nameof(BindLocal)));
        else
            patches.Patch(AccessTools.Method(typeof(ENetClient),"ConnectToHost"),prefix:Hook(nameof(JoinPort)));
        var tree=(SceneTree)Engine.GetMainLoop();
        tree.ProcessFrame+=Tick;
        if(sampleFrames && index==0)
        {
            Pulse.Start();
            RenderingServer.FramePreDraw+=()=>System.Threading.Volatile.Write(ref preDraw, Stopwatch.GetTimestamp());
            RenderingServer.FramePostDraw+=()=>System.Threading.Volatile.Write(ref postDraw, Stopwatch.GetTimestamp());
        }
        Log("boot",new {index,local,seed,level});
    }
    private static void Lobby(SceneTree tree)
    {
        if(Setting("RESUME")=="1")
        {
            if(ready)return;
            var load=tree.Root.FindChildren("*","",true,false).OfType<NMultiplayerLoadGameScreen>()
                .LastOrDefault(node=>node.IsVisibleInTree());
            if(load==null)return;
            if(!selected)
            {
                selected=true;
                Log("listening",new {local});
            }
            var field=typeof(NMultiplayerLoadGameScreen).GetFields(BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Instance)
                .Single(f=>f.FieldType==typeof(LoadRunLobby));
            if(field.GetValue(load) is not LoadRunLobby loaded || loaded.Players.Count!=roles.Length)return;
            string folder=Path.GetDirectoryName(commandFile)!;
            string mark=Path.Combine(folder,$"ready-{index}");
            if(!File.Exists(mark))File.WriteAllText(mark,"ready");
            if(Enumerable.Range(0,roles.Length).Any(i=>!File.Exists(Path.Combine(folder,$"ready-{i}"))))return;
            ready=true;
            var embark=AccessTools.Method(typeof(NMultiplayerLoadGameScreen),"OnEmbarkPressed");
            embark.Invoke(load,new object[embark.GetParameters().Length]);
            return;
        }
        var screen=tree.Root.FindChildren("*","",true,false).OfType<NCharacterSelectScreen>().LastOrDefault(s=>s.IsVisibleInTree());
        if(screen==null || Read(screen,"_lobby") is not StartRunLobby lobby || lobby.Players.Count==0)return;
        if(!selected)
        {
            AccessTools.Method(typeof(NCharacterSelectScreen),"DebugUnlockAllCharacters").Invoke(screen,null);
            var character=ModelDb.AllCharacters.Single(c=>c.Id.Entry==roles[index]);
            lobby.SetLocalCharacter(character);
            selected=true;
            Log("listening",new {id=lobby.NetService.NetId,role=roles[index]});
        }
        if(ready || lobby.Players.Count!=roles.Length ||
           roles.Where((role,i)=>!lobby.Players.Any(p=>p.id==Account(i) && p.character?.Id.Entry==role)).Any())return;
        if(index==0)
        {
            NGame.Instance!.DebugSeedOverride=seed;
            for(int i=0;i<lobby.Players.Count;i++)
            {
                var slot=lobby.Players[i];
                slot.unlockState=UnlockState.all.ToSerializable();
                lobby.Players[i]=slot;
            }
            if(lobby.Ascension!=level)
            {
                AccessTools.Property(typeof(StartRunLobby),"MaxAscension").SetValue(lobby,level);
                lobby.SyncAscensionChange(level);
            }
        }
        if(lobby.Ascension!=level)return;
        AccessTools.Field(typeof(StartRunLobby),"<GameMode>k__BackingField").SetValue(lobby,
            Enum.Parse<GameMode>(Environment.GetEnvironmentVariable("COOP_BATCH_GAME_MODE")??"Standard"));
        ready=true;
        lobby.SetReady(true);
        Log("ready",new {lobby.Ascension,lobby.Seed});
    }

    private static bool installed;
    private static readonly bool sampleFrames=Environment.GetEnvironmentVariable("COOP_BATCH_FRAME_SAMPLES")=="1";
    private static readonly bool benchmarkIdle=Environment.GetEnvironmentVariable("COOP_BATCH_BENCH_IDLE")=="1";
    private static readonly List<double> frameTimes=new(350);
    private static long lastFrameTick,frameSampleStart,preDraw,postDraw;
    private static TimeSpan lastGcPause, previousPause;
    private static int previousGen0,previousGen1,previousGen2;
    private static long previousAllocated,previousMainAllocated;
    private static readonly List<object> pauses=new();
    private static FieldInfo? currentClient;
    private static object? CachedStates()
    {
        if(timeline==null || index!=0)return null;
        currentClient??=AccessTools.Field(AccessTools.TypeByName("CoopSolver.SearchWorkerClient"),"current");
        var worker=Read(currentClient?.GetValue(null),"worker");
        var sync=Read(worker,"graphsGate");
        if(sync==null || !System.Threading.Monitor.TryEnter(sync))return null;
        object?[] layouts;
        try {layouts=Items(Read(worker,"graphs")).Select(k=>Read(Read(Read(k,"Value"),"Item2"),"Graph")).ToArray();}
        finally {System.Threading.Monitor.Exit(sync);}
        var result=new List<object>();
        foreach(var graph in layouts){
            var gate=Read(graph,"gate");
            if(gate==null || !System.Threading.Monitor.TryEnter(gate))continue;
            try{
                result.Add(new {parents=Read(Read(graph,"retentionOrder"),"Count"),
                    buckets=Read(Read(graph,"continuationParents"),"Count"),
                    bytes=Read(graph,"bytes"),hint=Read(graph,"hintBytes"),
                    frontier=Read(graph,"activeFrontierBytes"),queue=Read(graph,"queueCharge")});
            }finally{System.Threading.Monitor.Exit(gate);}
        }
        return result;
    }
    private static void SampleFrame()
    {
        if(tracked==null || ended){
            // Never count the lobby or the gap between combats as one frame.
            if(lastFrameTick!=0){
                lastFrameTick=frameSampleStart=0;
                frameTimes.Clear();
                pauses.Clear();
            }
            return;
        }
        if(lastFrameTick==0 && stats!=null)
            foreach(var c in stats.Values)c.Window.Reset();
        long now=Stopwatch.GetTimestamp();
        bool readMemory=OperatingSystem.IsWindows() &&
            Environment.Is64BitProcess;
        ProcessMemory memory=default;
        if(readMemory) readMemory=K32GetProcessMemoryInfo(new IntPtr(-1),out memory,memorySize);
        var pause=GC.GetTotalPauseDuration();
        int gen0=GC.CollectionCount(0),gen1=GC.CollectionCount(1),gen2=GC.CollectionCount(2);
        long allocated=GC.GetTotalAllocatedBytes(false),mainAllocated=GC.GetAllocatedBytesForCurrentThread();
        long cpu=ThreadCpu();
        double gapMs=System.Threading.Interlocked.Exchange(ref Pulse.Gap,0)*1000d/Stopwatch.Frequency;
        int blockedSamples=System.Threading.Interlocked.Exchange(ref Pulse.Blocked,0);
        long contentions=System.Threading.Monitor.LockContentionCount;
        long lockDelta=contentions-Pulse.Contention;
        Pulse.Contention=contentions;
        if(lastFrameTick!=0)
        {
            double duration=Stopwatch.GetElapsedTime(lastFrameTick,now).TotalMilliseconds;
            if(duration>=50 || pause!=previousPause || gen0!=previousGen0 || gen1!=previousGen1 || gen2!=previousGen2)
            {
                // Process allocation totals are approximate, and include all game mods.
                // Heap metrics describe the last completed collection, not this exact instant.
                var gc=GC.GetGCMemoryInfo();
                long pre=System.Threading.Volatile.Read(ref preDraw), post=System.Threading.Volatile.Read(ref postDraw);
                bool matched=lastFrameTick<=pre && pre<=post && post<=now;
                pauses.Add(new {index=frameTimes.Count,
                    solverMs,phaseTimes=FrameTimes(),phaseCalls=duration>=50?SnapshotStats(false):null,frameStart=lastFrameTick,frameEnd=now,solverJitMs=solverJit.TotalMilliseconds,solverCpuMs=solverCpu/10000d,frameCpuMs=(cpu-lastCpu)/10000d,gapMs,blockedSamples,lockDelta,
                    fullInfo=timeline?.CompletedCollections(),backgroundIndex=GC.GetGCMemoryInfo(GCKind.Background).Index,
                    beforeDrawMs=matched?Stopwatch.GetElapsedTime(lastFrameTick,pre).TotalMilliseconds:-1,
                    drawMs=matched?Stopwatch.GetElapsedTime(pre,post).TotalMilliseconds:-1,
                    afterDrawMs=matched?Stopwatch.GetElapsedTime(post,now).TotalMilliseconds:-1,
                    ms=(pause-previousPause).TotalMilliseconds,
                    faults=readMemory?unchecked(memory.Faults-previousFaults):0,workingMiB=(long)(memory.WorkingSet>>20),
                    gc.MemoryLoadBytes,gc.HighMemoryLoadThresholdBytes,gc.Compacted,gc.Concurrent,
                    gen0=gen0-previousGen0,gen1=gen1-previousGen1,gen2=gen2-previousGen2,
                    allocatedBytes=allocated-previousAllocated,mainAllocatedBytes=mainAllocated-previousMainAllocated,
                    gc.Index,gc.HeapSizeBytes,gc.FragmentedBytes,gc.PromotedBytes,gc.TotalCommittedBytes});
            }
            frameTimes.Add(duration);
        }
        if(stats!=null)foreach(var c in stats.Values)c.Frame.Reset();
        solverJit=default;solverMs=0;lastCpu=cpu;solverCpu=0;
        previousGen0=gen0;
        previousGen1=gen1;
        previousAllocated=allocated;
        previousMainAllocated=mainAllocated;
        previousPause=pause;
        previousFaults=memory.Faults;
        previousGen2=gen2;
        lastFrameTick=now;
        if(frameSampleStart==0)
        {
            frameSampleStart=now;
            lastGcPause=pause;
        }
        if(Stopwatch.GetElapsedTime(frameSampleStart,now).TotalSeconds<2)return;
        var frame=Read(advisor,"hudFrame");
        Log("frame-samples",new {frames=frameTimes.ToArray(),phaseTotals=SnapshotStats(true),threadId=GetCurrentThreadId(),clockHz=Stopwatch.Frequency,pauses=pauses.ToArray(),gcPauseMs=(pause-lastGcPause).TotalMilliseconds,
            elapsedMs=Stopwatch.GetElapsedTime(frameSampleStart,now).TotalMilliseconds,
            visits=Read(Read(frame,"Opening"),"Visits"),treeBytes=Read(frame,"TreeBytes"),
            gcMode=System.Runtime.GCSettings.LatencyMode.ToString(),
            cache=CachedStates(),timeline=timeline?.Drain(),types=allocations?.Snapshot(),fullCollections=allocations?.Collections(),allocated,mainAllocated,workingSetBytes=Environment.WorkingSet});
        frameTimes.Clear();
        pauses.Clear();
        frameSampleStart=now;
        lastGcPause=pause;
    }
    private static void Tick()
    {
        if(sampleFrames)SampleFrame();
        if(!sampleFrames){RunProbe();return;}
        long started=Stopwatch.GetTimestamp();
        try{RunProbe();}
        finally{
            Counter("Batch.Tick").Add(Stopwatch.GetTimestamp()-started);
        }
    }
    private static void RunProbe()
    {
        if(ended || Now<next)return;
        next=Now+(joined?42:160);
        try
        {
            if(NGame.Instance?.GameStartupComplete.IsCompletedSuccessfully!=true)return;
            if(!installed)
            {
                if(Setting("COMBAT_ONLY")!="1")InstallObserver();
                var type=AccessTools.TypeByName("CoopSolver.Advisor");
                if(type==null)throw new InvalidOperationException("CoopSolver did not load. Check the startup log and game version.");
                HeadlessEventAnimation.Install(patches);
                if(Environment.GetEnvironmentVariable("COOP_BATCH_GUIDE_RACE")=="1")
                    patches.Patch(AccessTools.Method(type,"BeginBattleRecord"),postfix:Hook(nameof(CheckCurrentGuide)));
                if(index!=0 && guideDelay>0)
                    patches.Patch(AccessTools.Method("CoopSolver.RouteShare:ConsumePending"),prefix:Hook(nameof(HoldGuide)));
                patches.Patch(AccessTools.Method(type,"TickHud"),postfix:Hook(nameof(CaptureAdvisor)));
                if(sampleFrames && index==0)
                {
                    patches.Patch(AccessTools.Method(type,"Tick"),prefix:Hook(nameof(StartTick)),postfix:Hook(nameof(EndTick)));
                    foreach(string method in new[]{"TickHud","Capture","SetCapturedRoot","BoardStamp","FreezeOpeningInput",
                        "RefreshOpeningMenu","AdvanceArchivedChoices","UpdateTree","BindSearchRoot","ChoiceMenu","ShareBoard","BattleDeviations","VerifiedPreviewPlan"})
                    {
                        try { patches.Patch(AccessTools.Method(type,method),prefix:Hook(nameof(StartPhase)),postfix:Hook(nameof(EndPhase))); }
                        catch(Exception ex){ Log("phase-unavailable",new {method,error=ex.Message}); }
                    }
                    foreach(string method in new[]{"CoopSolver.RouteShare:Host","CoopSolver.PackedGameplaySearch:CaptureSupported",
                        "CoopBots.Kernel.ReferenceHot.HotTeamState:Capture","CoopBots.Kernel.ReferenceHot.HotRootBuilder:BuildFromLive"})
                    {
                        try { patches.Patch(AccessTools.Method(method),prefix:Hook(nameof(StartPhase)),postfix:Hook(nameof(EndPhase))); }
                        catch(Exception ex){ Log("phase-unavailable",new {method,error=ex.Message}); }
                    }
                    if(Environment.GetEnvironmentVariable("COOP_FRAME_TIMELINE")=="1")timeline=new();
                    if(Environment.GetEnvironmentVariable("COOP_FRAME_ALLOCATIONS")=="1")allocations=new();

                }
                patches.Patch(AccessTools.PropertyGetter(type,"NativeUi"),postfix:Hook(nameof(AllowHud)));
                patches.Patch(AccessTools.Method("CoopSolver.RouteTrace:Write"),prefix:Hook(nameof(WatchTrace)));
                patches.Patch(AccessTools.Method(typeof(RunManager),"OnEnded"),postfix:Hook(nameof(Finished)));
                menuType=AccessTools.TypeByName("CoopSolver.NativeAutoMenu");
                choiceType=AccessTools.TypeByName("CoopBots.Kernel.KernelChoice");
                layoutType=AccessTools.TypeByName("CoopSolver.ChoiceLayout");
                boardRevision=AccessTools.PropertyGetter(AccessTools.TypeByName("CoopBots.Kernel.KernelSession"),"LiveRevision").CreateDelegate<Func<long>>();
                routeTurn=AccessTools.Method("CoopBots.Kernel.RouteTurnClock:Current").CreateDelegate<Func<CombatState,int>>();
                nextGraphAction=AccessTools.Method("CoopSolver.HudBattleCue:NextGraphAction");
                liveKey=AccessTools.Method("CoopBots.Kernel.KernelSession:LiveCardStateKey");
                digest=AccessTools.Method("CoopSolver.HudGraphAction:DigestCardState");
                witness=AccessTools.Method(AccessTools.TypeByName("CoopSolver.SlCache"),"Witness",new[]{typeof(CombatState)});
                rootWitness=AccessTools.Method(AccessTools.TypeByName("CoopSolver.SlCache"),"Witness",
                    new[]{AccessTools.TypeByName("CoopBots.Kernel.KernelSession")});
                SaveManager.Instance.PrefsSave.FastMode=FastModeType.Instant;
                installed=true;
            }
            var run=RunManager.Instance.DebugOnlyGetState();
            if(!joined)
            {
                if(run==null || run.Players.Count!=roles.Length)
                {
                    Lobby((SceneTree)Engine.GetMainLoop());
                    return;
                }
                if(run.AscensionLevel!=level || run.Rng.StringSeed!=seed ||
                   roles.Where((role,i)=>!run.Players.Any(p=>p.NetId==Account(i) && p.Character.Id.Entry==role)).Any())
                    throw new InvalidOperationException($"Unexpected run {run.Rng.StringSeed}, A{run.AscensionLevel}");
                joined=true;
                if(run.GameMode.ToString()!=(Environment.GetEnvironmentVariable("COOP_BATCH_GAME_MODE")??"Standard"))throw new InvalidOperationException("Wrong game mode");
                Log("run-start",new {mode=run.GameMode.ToString(),seed=run.Rng.StringSeed,ascension=run.AscensionLevel,role=roles[index],party=run.Players.Select(p=>p.NetId)});
            }
            if(run==null)return;
            string room=$"{run.TotalFloor}/{run.CurrentRoom?.GetType().Name}";
            if(room!=lastRoom)
            {
                lastRoom=room;
                Log("room",new {room});
            }
            var combat=CombatManager.Instance.DebugOnlyGetState();
            if(combat!=null && InCombat())
            {
                if(!ReferenceEquals(tracked,combat))
                {
                    tracked=combat;
                    battle++;
                    if(!string.IsNullOrEmpty(traceDir)){
                        seenNative.Clear();
                        RunManager.Instance.PlayerChoiceSynchronizer.PlayerChoiceReceived-=NativeAnswer;
                        RunManager.Instance.PlayerChoiceSynchronizer.PlayerChoiceReceived+=NativeAnswer;
                        RunManager.Instance.ActionExecutor.BeforeActionExecuted-=BeforeNative;
                        RunManager.Instance.ActionExecutor.BeforeActionExecuted+=BeforeNative;
                        Trace(new {kind="start",point=run.CurrentMapPointHistoryEntry?.MapPointType.ToString(),encounter=combat.Encounter?.Id.Entry});
                    }
                    menu=menuIdentity=null;
                    enabled=false;
                    sent=null;
                    Log("battle-start",new {floor=run.TotalFloor,encounter=combat.Encounter?.Id.Entry,round=combat.RoundNumber});
                }
                Battle(combat);
            }
            else
            {
                if(tracked!=null)
                {
                    if(!string.IsNullOrEmpty(traceDir))Trace(new {kind="stop",hp=run.Players.Select(p=>p.Creature.CurrentHp).ToArray()});
                    tracked=null;
                    enabled=false;
                    Log("battle-end",new {hp=run.Players.Select(p=>p.Creature.CurrentHp).ToArray()});
                }
                if(!InCombat() && CanClaimRewards() && !HandleTreasure(true) && Setting("COMBAT_ONLY")=="1" &&
                    (MegaCrit.Sts2.Core.Nodes.Screens.Map.NMapScreen.Instance?.IsOpen!=true || GateDecision()))
                    BatchMenu.Tick(seed+index,Log);
                var scan=Read(aiLoop,"LastScan");
                Report(new {room,scan=Read(scan,"State")?.ToString(),note=Read(scan,"Note"),
                    kind=Read(Read(scan,"Decision"),"Kind")?.ToString(),warning=Read(aiLoop,"_autoPlayWarning"),
                    error=Read(aiLoop,"_lastError")});
            }
        }
        catch(Exception ex)
        {
            ended=true;
            Log("harness-error",new {error=ex.ToString()});
        }
    }
    private static (int battle,int round) powerSample;
    private static void Report(object state)
    {
        var value=JsonSerializer.Serialize(state);
        if(value==lastState && Now-lastReport<2000)return;
        lastState=value;
        lastReport=Now;
        Log("state",state);
    }
    private sealed record Instruction(ulong Owner,string Kind,string? Source,int Slot,string? Digest,int Occurrence,uint? Target);
    private static Instruction FromCue(object cue) => new((ulong)Read(cue,"Player")!,Read(cue,"Kind")!.ToString()!,
        Read(cue,"SourceId") as string,(int)Read(cue,"Slot")!,Read(cue,"CardDigest") as string,
        (int)Read(cue,"Occurrence")!,Read(cue,"TargetId") as uint?);

    private static Instruction FromStep(object step)
    {
        var id=(string)Read(step,"Id")!;
        int slot=(int)Read(step,"Slot")!;
        string kind=id=="end"?"EndTurn":slot>=0?"Potion":"Card";
        string? key=kind=="Card"?(string?)digest!.Invoke(null,[Read(step,"Key")]):null;
        return new((ulong)Read(step,"Seat")!,kind,id=="end"?null:id,slot,key,
            (int)Read(step,"Occurrence")!,Read(step,"Target") as uint?);
    }

    private static Instruction? VerifiedFirst(CombatState room,string? board,out List<object> prompts)
    {
        prompts=new();
        if(index!=0 || board==null || advisor==null)return null;
        var side=Read(advisor,"LiveSource");
        var result=Read(side,"savedResult");
        var root=Read(side,"root");
        if(root==null || !ReferenceEquals(Read(side,"board"),room) || Read(side,"pendingCheckVisible") is true ||
           Read(side,"routeDiverged") is true || Read(Read(result,"Ending"),"Verified") is not true ||
           Read(Read(result,"Hud"),"Risks") is not string {Length:0})return null;
        var steps=Items(Read(Read(result,"Seed"),"Steps"));
        if(!Equals(rootWitness!.Invoke(null,[root]),board))return null;
        Instruction? first=null;
        var seen=new HashSet<ulong>();
        foreach(var step in steps)
        {
            ulong seat=(ulong)Read(step,"Seat")!;
            if(!seen.Add(seat))continue;
            var instruction=FromStep(step);
            first??=instruction;
            var menus=Items(Read(step,"Menus")).ToArray();
            if(menus.Length>0)
                prompts.Add(new {instruction,menus,layouts=Read(step,"ChoiceLayouts")});
            if(seen.Count==roles.Length)break;
        }
        return first;
    }

    private static object? PlannedChoice(JsonElement request)
    {
        long sequence=request.GetProperty("seq").GetInt64();
        if(sequence!=menuSequence)
        {
            menuSequence=sequence;
            menuCursor=0;
        }
        int cursor=0;
        foreach(var planned in request.GetProperty("prompts").EnumerateArray())
        {
            int position=0;
            foreach(var token in planned.GetProperty("menus").EnumerateArray())
            {
                int offset=position++;
                if(cursor++<menuCursor || token.GetProperty("Owner").GetUInt64()!=local)continue;
                var candidate=token.Deserialize(choiceType!);
                var layouts=planned.GetProperty("layouts");
                if(layouts.ValueKind==JsonValueKind.Array && offset<layouts.GetArrayLength() &&
                   layouts[offset].ValueKind!=JsonValueKind.Null)
                    AccessTools.Method(layoutType,"Attach").Invoke(null,[candidate,layouts[offset].Deserialize(layoutType!)]);
                if(AccessTools.Method(menuType,"MatchesVisibleOffer").Invoke(null,[candidate]) is true)
                {
                    menuCursor=cursor;
                    return candidate;
                }
            }
        }
        return null;
    }

    private static readonly bool watchHeap=Environment.GetEnvironmentVariable("COOP_BATCH_WATCH_HEAP")=="1";
    private static int guardedBattle=-1;
    private static int inspectedSetup=-1;
    private static long setupSince;
    private static long lastGuardedPlan;
    private static void Battle(CombatState room)
    {
        if(advisor==null || room.RoundNumber<1 || CombatManager.Instance.IsEnding)return;
        int routeRound=routeTurn(room);
        if(layoutBattle!=battle && nativeLayout is "serial" or "graph")
        {
            layoutBattle=battle;
            AccessTools.Method("CoopSolver.SearchCapacity:SetSerialPartyMoves").Invoke(null,[(index==0)==(nativeLayout=="serial")]);
        }
        // Starting playback alone leaves both searches allocating. Use the
        // normal pause toggle until a missing plan actually needs a new search.
        if(index==0 && !benchmarkIdle)
        {
            var display=Read(advisor,"hudFrame");
            // The opening budget can be reached long before peak memory.
            // Keep checking during playback without replacing an in-flight input.
            if(watchHeap && guardedBattle!=battle && enabled && Read(display,"Plan")!=null)
            {
                var heap=GC.GetGCMemoryInfo();
                long limit=heap.TotalAvailableMemoryBytes;
                // A three- or four-seat replay can still grow substantially while
                // the last network commands and their route checks finish.
                bool largeParty=room.Players.Count>=3;
                if(limit>0 && (GC.GetTotalMemory(false)>=limit*(largeParty?0.58:0.70) ||
                    heap.TotalCommittedBytes>=limit*(largeParty?0.68:0.80)))
                {
                    guardedBattle=battle;
                    Log("heap-guard-pause",new {duringPlayback=true,limit,heap.TotalCommittedBytes});
                }
            }
            if(guardedBattle==battle && Read(display,"Plan")!=null && Read(display,"RouteDiverged") is not true)
            {
                lastGuardedPlan=Now;
            }
            bool pause=guardedBattle==battle && Now-lastGuardedPlan<3000;
            if(Read(advisor,"searchEnabled") is bool searching && searching==pause)
                AccessTools.Field(advisor.GetType(),"requested").SetValue(advisor,true);
        }
        if(hudSeen!=battle && Read(Read(advisor,"hud"),"bar") is Control bar &&
            bar.IsVisibleInTree() && bar.Size.X>0 && bar.Size.Y>0 && bar.GetGlobalRect().Intersects(bar.GetViewportRect()))
        {
            hudSeen=battle;
            Log("hud-visible",new {width=bar.Size.X,height=bar.Size.Y});
        }
        var actor=room.Players.First(p=>p.NetId==local);
        if(local==Account(0) && powerSample.battle!=battle && Environment.GetEnvironmentVariable("COOP_BATCH_REPLAY_INPUTS")=="1")
        {
            powerSample=(battle,-1);
            foreach(var hero in room.Players)
            {
                var body=hero.Creature;
                body.PowerApplied+=power=>{
                    if(body.CurrentHp==0)Log("fallen-power-added",new {hero.NetId,id=power.Id.Entry});
                };
                body.PowerRemoved+=power=>{
                    if(body.CurrentHp==0)Log("fallen-power-removed",new {hero.NetId,id=power.Id.Entry});
                };
            }
        }
        if(local==Account(0) && powerSample!=(battle,routeRound) &&
            room.Players.Any(p=>p.Creature.CurrentHp==0) && actor.PlayerCombatState?.Phase.ToString()=="Play")
        {
            powerSample=(battle,routeRound);
            Log("party-powers",new {round=routeRound,players=room.Players.Select(p=>new {
                hp=p.Creature.CurrentHp,canReceive=p.Creature.CanReceivePowers,
                powers=p.Creature.Powers.Select(v=>new {id=v.Id.Entry,v.Amount}).ToArray()
            }).ToArray()});
        }
        if (Read(advisor,"localGraphRound") as int? != routeRound)
            AccessTools.Method(advisor.GetType(),"SelectGraphRound").Invoke(advisor,[routeRound,false]);
        var frame=Read(advisor,"hudFrame");
        var opening=Read(frame,"Opening");
        long work=Read(opening,"Visits") is long visits?visits:0;
        bool idle=RunManager.Instance.ActionExecutor.CurrentlyRunningAction==null && RunManager.Instance.ActionQueueSet.IsEmpty;
        var prompt=Items(Read(Read(frame,"PotionMenu"),"Prompts")).FirstOrDefault(p=>Read(p,"Chooser") is ulong id && id==local);
        var current=AccessTools.Method(menuType,"Current").Invoke(null,null);
        var cue=Read(frame,"BattleCue");
        if(Environment.GetEnvironmentVariable("COOP_TEST_NATIVE_PARTY")=="1" && frame!=null){
            if(index==0 && AccessTools.Property((nativeBridge??=AccessTools.TypeByName("CoopSolver.NativeBridge")),"Failed").GetValue(null) is true)
                throw new InvalidOperationException("Native host stopped");
            if(index==0 && Read(frame,"Plan")!=null &&
                !(bool)(nativeOwns??=AccessTools.Method("CoopSolver.NativeBridge:Owns")).Invoke(null,[room])!)
                throw new InvalidOperationException("Expected native search on the host");
            if(Read(frame,"Plan")!=null && Read(frame,"SerialPartyMoves") is not true &&
                !Items(Read(frame,"Graphs")).Any(g=>Read(g,"OriginalOrderVerified") is true))
                throw new InvalidOperationException("Missing native route order");
            if(verifiedLayout!=battle && layoutBattle==battle && Read(frame,"Plan")!=null &&
                Read(frame,"SerialPartyMoves") is bool serial && serial==(nativeLayout=="serial")){
                verifiedLayout=battle;
                Log("native-layout",new {serial});
            }
            if(index==0 && idle && cue!=null && restartBattle!=battle &&
                Environment.GetEnvironmentVariable("COOP_TEST_NATIVE_RESTART")=="1" &&
                (int)AccessTools.Property((nativeBridge??=AccessTools.TypeByName("CoopSolver.NativeBridge")),"ActionIndex").GetValue(null)!>=2){
                restartBattle=battle;
                AccessTools.Method(advisor.GetType(),"RestartSearch").Invoke(advisor,null);
                if(Read(advisor,"hudFrame")!=null)throw new InvalidOperationException("Native restart did not invalidate previous plan");
                Log("native-restart",new {round=routeRound});
                return;
            }
        }
        var choice=Read(prompt,"Contract");
        var graph=Items(Read(frame,"Graphs")).FirstOrDefault(g=>Read(g,"Round") as int? == routeRound);
        var view=Read(graph,"Graph");
        var graphAction=view==null ? null : nextGraphAction!.Invoke(null,[frame,view,local,null]);
        int? step=Read(graphAction,"Step") as int?;
        bool openingChoice=Read(prompt,"BeforeCombatActions") is true;
        // Serial party views derive their next action from the visible plan,
        // exactly as the in-game highlight does, without a dependency graph.
        if (frame!=null && cue==null && (Read(frame,"OpeningChoiceRoute") is true ||
            Read(frame,"SerialPartyMoves") is true))
            cue=AccessTools.Method(advisor.GetType(),"CueForNativePosition").Invoke(advisor,[room,frame,local,idle]);
        bool openingWindow=mode=="choice" && (openingChoice || Read(frame,"OpeningChoiceRoute") is true);
        bool canAct=(idle || openingWindow && current==null && Read(advisor,"routeInputInFlight")==null) && actor.Creature.IsAlive && room.CurrentSide==CombatSide.Player &&
            !CombatManager.Instance.PlayerActionsDisabled && !CombatManager.Instance.IsPlayerReadyToEndTurn(actor) &&
            actor.PlayerCombatState?.Phase==PlayerTurnPhase.Play && Read(frame,"Round") is int round && round==routeRound &&
            Read(frame,"RouteDiverged") is not true && Read(frame,"Hidden") is not true;
        // Reuse only for idle polling. Recheck the full witness before issuing any cached command.
        var position=(battle,routeRound,RunManager.Instance.ActionQueueSet.NextActionId,boardRevision());
        bool reuse=idle && !openingWindow && current==null && sent==null && position==observedPosition &&
            observedWitness!=null && Now<witnessExpires;
        if(!reuse){
            observedWitness=(idle || openingWindow) && room.Players.All(p=>p.PlayerCombatState!=null)
                ? (string?)witness!.Invoke(null,[room]):null;
            observedPosition=position;
            witnessExpires=idle && !openingWindow && current==null && sent==null?Now+200:0;
        }
        string? board=observedWitness;
        if(fixtureCard!=null && actor.PlayerCombatState is {} fixtureState && idle)
        {
            // A forced deviation is meaningful only after a playable guide exists.
            if(fixtureIssued!=battle && canAct && routeRound==1 && work>=2000 &&
                Read(frame,"LiveSettling") is false && Read(frame,"Plan")!=null && cue!=null &&
                fixtureState.Hand.Cards.FirstOrDefault(c=>c.Id.Entry==fixtureCard) is {} testCard)
            {
                fixtureIssued=battle;
                fixturePrediction=PredictCard(room,actor,fixtureState.Hand.Cards.ToList().IndexOf(testCard));
                sent=new PlayCardAction(testCard,null);
                Log("fixture-input",new {fixtureCard,hp=actor.Creature.CurrentHp,energy=fixtureState.Energy,fixturePrediction});
                RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(sent);
                return;
            }
            if(fixtureIssued==battle && fixtureObserved!=battle && (!actor.Creature.IsAlive || fixtureConfirmed==battle))
            {
                fixtureObserved=battle;
                Log("fixture-result",new {fixtureCard,hp=actor.Creature.CurrentHp,energy=fixtureState.Energy,
                    hand=fixtureState.Hand.Cards.Count,fixturePrediction});
                if(Convert.ToInt32(Read(fixturePrediction,"energy"))!=fixtureState.Energy ||
                    Convert.ToInt32(Read(fixturePrediction,"hp"))!=actor.Creature.CurrentHp ||
                    Convert.ToInt32(Read(fixturePrediction,"hand"))!=fixtureState.Hand.Cards.Count)
                    throw new InvalidOperationException("Card effect differs from actual combat: "+fixtureCard);
            }
        }
        var instruction=canAct && cue!=null && Read(cue,"Player") is ulong owner && owner==local ? FromCue(cue):null;
        var move=instruction;
        if(canAct && move==null && Read(frame,"Plan") is {} shownPlan && Read(frame,"SerialPartyMoves") is true){
            var head=Items(Read(shownPlan,"Moves")).FirstOrDefault();
            var signature=$"{battle}/{routeRound}/{Read(head,"Seat")}/{Read(head,"Kind")}/{Read(Read(head,"Card"),"Id")}/{Read(cue,"Player")}/{Read(frame,"LiveSettling")}/{Read(advisor,"routeInputInFlight")!=null}";
            if(lastMiss!=signature){
                lastMiss=signature;
                Log("serial-head",new {signature,local,turn=Read(head,"Turn"),start=Read(shownPlan,"Start"),target=Read(head,"Target")?.ToString()});
            }
        }
        var first=VerifiedFirst(room,board,out var prompts);
        if(sent!=null && sent.State==GameActionState.Canceled)throw new InvalidOperationException("Game canceled "+sent);
        object? physical=recording && idle ? AccessTools.Method(advisor.GetType(),"TraceBoardState").Invoke(null,[room]) : null;
        var realtimeRow=Read(frame,"Realtime");
        int? TeamLoss(object? row){
            int sum=0, count=0;
            foreach(var seat in Items(Read(row,"Party"))){
                if(Read(seat,"ToEnd") is not int loss)return null;
                sum+=loss; count++;
            }
            return count==room.Players.Count && count>0 ? sum : null;
        }
        var openingParty=sampleFrames?Items(Read(opening,"Party")).Select(seat=>new {
            loss=Read(seat,"ToEnd"),potions=Read(seat,"Potions"),hp=Read(seat,"Hp")
        }).ToArray():null;
        var unmatched=current!=null && choice==null && Read(frame,"NativeSearch") is true
            ? AccessTools.Method(menuType,"ObserveOffer").Invoke(null,[actor]) : null;
        if(index==0 && work==0 && !idle && routeRound==1 && inspectedSetup!=battle){
            if(setupSince==0)setupSince=Now;
            if(Now-setupSince>6000){
                inspectedSetup=battle;
                var probe=Read(advisor,"openingMenuProbe");
                Log("opening-wait",new {enabled=Read(advisor,"searchEnabled"),root=Read(advisor,"openingMenuRoot")!=null,
                    tracked=ReferenceEquals(room,Read(advisor,"observedBoard")),packed=Read(advisor,"packedOpeningInput")!=null,
                    ids=Read(Read(advisor,"openingMenuIds"),"Count"),menus=Read(Read(advisor,"packedOpeningMenus"),"Count"),
                    probe=probe!=null,finished=Read(probe,"Finished"),error=Read(probe,"Error"),work=Read(Read(probe,"Meter"),"Actions"),
                    phases=room.Players.Select(p=>p.PlayerCombatState?.Phase.ToString()).ToArray()});
            }
        }else setupSince=0;
        Report(new {round=routeRound,board,idle,move,moveKind=instruction?.Kind,step,first,prompts,canAct,openingChoice,openingWindow,
            menuDebug=unmatched==null?null:new {expected=Read(prompt,"NativeOffer"),opening=Read(Read(advisor,"openingMenuIds"),"Count"),
                offers=Items(Read(Read(frame,"PotionMenu"),"Prompts")).Select(x=>new{owner=Read(x,"Chooser"),menu=Read(x,"NativeOffer")}).ToArray(),
                head=Read(Items(Read(Read(frame,"Plan"),"Moves")).FirstOrDefault(),"Kind")?.ToString(),
                min=Read(unmatched,"Min"),max=Read(unmatched,"Max"),actual=Items(Read(unmatched,"Cards")).Select(x=>x.GetType().Name).ToArray()},
            disabled=CombatManager.Instance.PlayerActionsDisabled,hidden=Read(frame,"Hidden"),frameRound=Read(frame,"Round"),
            diverged=Read(frame,"RouteDiverged"),managedMiB=System.GC.GetTotalMemory(false)>>20,
            committedMiB=System.GC.GetGCMemoryInfo().TotalCommittedBytes>>20,
            settling=Read(frame,"LiveSettling"),openingLoss=TeamLoss(opening),liveLoss=TeamLoss(realtimeRow),
            deviations=Items(Read(frame,"BattleDeviations")).Select(d=>Read(d,"ActionId")).ToArray(),
            lossRevision=Read(realtimeRow,"LossRevision"),lossIncreased=Read(realtimeRow,"LossIncreased"),
            receipt=Read(frame,"OpeningReceipt"),matchedOpening=Read(advisor,"guestOpeningAnswer")!=null,actionNumber=RunManager.Instance.ActionQueueSet.NextActionId,
            openingGoal=Read(opening,"Goal")?.ToString(),liveGoal=Read(realtimeRow,"Goal")?.ToString(),
            nativeSearch=Read(frame,"NativeSearch"),nativeWarnings=Read(frame,"Warnings"),
            openingPending=Read(opening,"WorkPending"),livePending=Read(Read(frame,"Realtime"),"WorkPending"),
            openingRate=Read(opening,"NativeRate"),liveRate=Read(realtimeRow,"NativeRate"),
            physical,liveVisits=Read(Read(frame,"Realtime"),"Visits"),
            openingOutcome=Read(opening,"Outcome"),liveOutcome=Read(Read(frame,"Realtime"),"Outcome"),openingParty,
            graphError=Read(graph,"Error"),conservative=Read(view,"Conservative"),alive=actor.Creature.IsAlive,work,exhausted=Read(opening,"Exhausted"),memory=Read(frame,"MemoryBlocked"),
            plan=Read(Read(frame,"Plan"),"Outcome"),hold=Read(frame,"LiveHold")?.ToString(),live=Read(frame,"Live"),choice=choice!=null,menu=current!=null,
            phase=actor.PlayerCombatState?.Phase.ToString(),ready=CombatManager.Instance.IsPlayerReadyToEndTurn(actor),
            sent=sent?.State.ToString(),state=Read(frame,"State"),error=Read(frame,"SearchError")});
        if(!File.Exists(commandFile))return;
        string input;
        // Allow the coordinator to atomically replace a command while a peer
        // still holds a handle to the previous complete file on Windows.
        try
        {
            using var stream=new FileStream(commandFile,FileMode.Open,System.IO.FileAccess.Read,FileShare.Read | FileShare.Delete);
            using var reader=new StreamReader(stream);
            input=reader.ReadToEnd();
        }
        catch(IOException) { return; }
        using var command=JsonDocument.Parse(input);
        var request=command.RootElement;
        if(request.GetProperty("battle").GetInt32()!=battle)return;
        if(index==0 && guardedBattle!=battle && request.TryGetProperty("heapGuard",out var guard) && guard.GetBoolean())
        {
            guardedBattle=battle;
            lastGuardedPlan=Now;
            Log("heap-guard-pause",new {work});
        }
        enabled=true;
        if(current!=null)
        {
            var identity=Read(current,"Identity");
            if(openingChoice && !ReferenceEquals(identity,menuIdentity) &&
                Environment.GetEnvironmentVariable("COOP_TEST_WAIT_FOR_SHARED_OFFER")=="1" &&
                (Read(frame,"OpeningReceipt")==null || choice==null || Read(frame,"Plan")==null))return;
            if(openingChoice && int.TryParse(Environment.GetEnvironmentVariable("COOP_TEST_OPENING_WAIT_MS"),out int holdMs))
            {
                if(!ReferenceEquals(identity,delayedMenu)){delayedMenu=identity;menuOpened=Now;}
                if(Now-menuOpened<holdMs)return;
            }
            if(mode=="choice" && openingChoice)
            {
                if(!ReferenceEquals(identity,delayedMenu))
                {
                    delayedMenu=identity;
                    menuOpened=Now;
                    Log("choice-wait",new {round=routeRound});
                }
                // Allow the peer's action to arrive before consuming the opening menu.
                bool peerActing=request.GetProperty("operation").GetString()=="while-choosing";
                if(Now-menuOpened<(peerActing?4000:12000))return;
            }
            if(recording && request.TryGetProperty("recordedPicks",out _))
            {
                if(!ReferenceEquals(identity,menuIdentity))BindRecordedPick(request,current,actor);
                if(menu!=null)AccessTools.Method(menuType,"Advance").Invoke(menu,null);
                return;
            }
            if(!ReferenceEquals(identity,menuIdentity))
            {
                // In a serial game the visible action and the solver's latest
                // seed may share a card and target but disagree on its picks.
                // Wait for the acting client's actual prompt in this mode.
                var planned=mode=="serial" && !recording ? null : PlannedChoice(request);
                if(Environment.GetEnvironmentVariable("COOP_TEST_NATIVE_PARTY")=="1" && choice!=null){
                    if(planned!=null || Read(prompt,"NativeOffer")==null ||
                        AccessTools.Method(advisor.GetType(),"IsCurrentCuePrompt").Invoke(advisor,[prompt,local]) is not true)
                        throw new InvalidOperationException("Native menu was not bound to this viewer and live choice");
                }
                // A synchronized prompt can supersede the choice bundled with the
                // command. Prefer what this player can actually see on the menu.
                if(choice!=null && AccessTools.Method(menuType,"MatchesVisibleOffer").Invoke(null,[choice]) is true)
                    planned=null;
                else if(planned!=null)choice=planned;
                if(choice==null || AccessTools.Method(menuType,"MatchesVisibleOffer").Invoke(null,[choice]) is not true)
                {
                    if(!ReferenceEquals(unmatchedMenu,identity))
                    {
                        unmatchedMenu=identity;
                        var offer=AccessTools.Method(menuType,"ObserveOffer").Invoke(null,[actor]);
                        Log("menu-offer-unmatched",new {
                            round=routeRound,expected=choice,
                            min=Read(offer,"Min"),max=Read(offer,"Max"),options=Read(offer,"Options")
                        });
                    }
                    return;
                }
                if(openingChoice && Environment.GetEnvironmentVariable("COOP_TEST_SKIP_OPENING")=="1")
                {
                    if(Read(choice,"Minimum") is not 0 || !Items(Read(choice,"Cards")).Any())return;
                    // Submit a legal empty selection without mutating the recommendation.
                    var copy=AccessTools.Method(typeof(object),"MemberwiseClone").Invoke(choice,null)!;
                    var cards=copy.GetType().GetProperty("Cards")!;
                    cards.SetValue(copy,Array.CreateInstance(cards.PropertyType.GetGenericArguments()[0],0));
                    choice=copy;
                }
                AccessTools.Method(menuType,"Bind").Invoke(current,[choice,actor,true]);
                menuIdentity=identity;
                menu=current;
                submitOpeningAt=openingChoice && int.TryParse(Environment.GetEnvironmentVariable("COOP_TEST_SUBMIT_DELAY_MS"),out int lagMs)
                    ? Now+lagMs : 0;
                Log("pick",new {source=Read(choice,"Source"),round=routeRound,fromPlan=planned!=null,
                    cards=Items(Read(choice,"Cards")).Select(c=>Read(c,"Id")).ToArray()});
            }
            if(Now<submitOpeningAt)return;
            if(menu!=null)AccessTools.Method(menuType,"Advance").Invoke(menu,null);
            return;
        }
        menu=menuIdentity=null;
        long sequence=request.GetProperty("seq").GetInt64();
        if(sequence<=lastCommand || board==null || board!=request.GetProperty("board").GetString())return;
        if(!request.GetProperty("moves").TryGetProperty(index.ToString(),out var expected))return;
        if(reuse && board!=(string?)witness!.Invoke(null,[room])){observedWitness=null;return;}
        var operation=request.GetProperty("operation").GetString();
        object? atIssue=null;
        if(!recording && move!=null && graphAction!=null && view!=null)
        {
            // The visible step may advance before the receipt of a card with a menu.
            // Keep the exact graph choice only when it produced this local cue.
            var issuedCue=(graphCue??=AccessTools.Method("CoopSolver.HudBattleCue:FromGraph")).Invoke(null,[room,view,graphAction,local]);
            if(issuedCue!=null && FromCue(issuedCue)==move)
                atIssue=AccessTools.Method(advisor.GetType(),"TraceGuide").Invoke(null,[graphAction]);
        }
        if(operation=="undo")
        {
            if(!idle || actor.PlayerCombatState==null || room.CurrentSide!=CombatSide.Player ||
                !CombatManager.Instance.IsPlayerReadyToEndTurn(actor))return;
            sent=new UndoEndPlayerTurnAction(actor,actor.PlayerCombatState.TurnNumber);
            lastCommand=sequence;
            RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(sent);
            Log("issued",new {sequence,move="undo",round=routeRound,operation});
            return;
        }
        if(recording && operation=="recorded")
        {
            if(!idle || !actor.Creature.IsAlive || room.CurrentSide!=CombatSide.Player ||
                CombatManager.Instance.IsPlayerReadyToEndTurn(actor) ||
                actor.PlayerCombatState?.Phase!=PlayerTurnPhase.Play)return;
            instruction=expected.Deserialize<Instruction>();
            if(instruction==null || instruction.Owner!=local)return;
            move=instruction;
        }
        else if(operation=="verified-order")
        {
            if(!canAct)return;
            instruction=expected.Deserialize<Instruction>();
            if(instruction==null || instruction.Owner!=local)return;
            // The board can stay identical while the solver replaces the route.
            // Recheck at enqueue time, including a cue that arrived after dispatch.
            if(index!=0 && move==null)
            {
                if(Read(frame,"Plan") is not {} plan || Read(frame,"LiveSettling") is true ||
                    Read(frame,"LiveHold")?.ToString()!="None")return;
                var order=(orderedView??=AccessTools.Method("CoopSolver.RouteGraphBook:OrderedView")).Invoke(null,[plan,routeRound]);
                var progress=Read(frame,"Executed");
                var done=Read(progress,"Round") as int?==routeRound?Read(progress,"Steps") as int[]:null;
                var head=Items(Read(order,"Actions")).FirstOrDefault(a=>Read(a,"Step") is int i && done?.Contains(i)!=true);
                if(Read(head,"Seat") is not int seat || seat!=index)return;
                var shown=(graphCue??=AccessTools.Method("CoopSolver.HudBattleCue:FromGraph")).Invoke(null,[room,order,head,local]);
                if(shown==null || FromCue(shown)!=instruction)return;
                atIssue=AccessTools.Method(advisor.GetType(),"TraceGuide").Invoke(null,[head]);
            }
            if(index==0 && first!=instruction || move!=null && move!=instruction)
                return;
            move=instruction;
        }
        else if(move==null || expected.Deserialize<Instruction>()!=move)return;
        if(operation is "early-end" or "early-end-last")
        {
            var teammates=room.Players.Where(p=>p!=actor && p.Creature.IsAlive).ToArray();
            if(teammates.Length==0)return;
            bool teammateStillPlaying=teammates.Any(p=>!CombatManager.Instance.IsPlayerReadyToEndTurn(p));
            if(teammateStillPlaying!=(operation=="early-end"))return;
            sent=new EndPlayerTurnAction(actor,actor.PlayerCombatState!.TurnNumber);
            lastCommand=sequence;
            RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(sent);
            Log("issued",new {sequence,move="early-end",round=routeRound,operation,original=move});
            return;
        }
        var targetId=instruction!.Target;
        var target=targetId==null?null:room.Creatures.Single(c=>c.CombatId==targetId);
        var source=instruction.Source;
        switch(instruction.Kind)
        {
            case "EndTurn":
                sent=new EndPlayerTurnAction(actor,actor.PlayerCombatState!.TurnNumber);
                break;
            case "Potion":
                var potion=actor.GetPotionAtSlotIndex(instruction.Slot);
                if(potion==null || potion.Id.Entry!=source)throw new InvalidOperationException("Potion changed");
                sent=new UsePotionAction(potion,target,true);
                break;
            case "Card":
                var card=actor.PlayerCombatState!.Hand.Cards.Where(c=>c.Id.Entry==source &&
                    Equals(digest!.Invoke(null,[liveKey!.Invoke(null,[c])]),instruction.Digest))
                    .Skip(instruction.Occurrence).FirstOrDefault();
                if(card==null && recording)throw new InvalidOperationException($"Missing recorded {source}, hand: "+
                    string.Join(",", actor.PlayerCombatState.Hand.Cards.Select(c=>c.Id.Entry)));
                if(card==null){ Log("stale-cue",new {move}); return; }
                sent=new PlayCardAction(card,target);
                break;
            default: throw new InvalidOperationException("Unsupported cue "+move);
        }
        lastCommand=sequence;
        RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(sent);
        Log("issued",new {sequence,move,round=routeRound,operation,step,atIssue});
    }
}
