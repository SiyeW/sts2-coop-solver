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
    private static long next, lastCommand, lastReport, menuOpened;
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
    private static long Now => Environment.TickCount64;
    private static object? Read(object? obj,string key) => obj==null ? null :
        AccessTools.Property(obj.GetType(),key)?.GetValue(obj) ?? AccessTools.Field(obj.GetType(),key)?.GetValue(obj);
    private static IEnumerable<object> Items(object? obj) => (obj as IEnumerable)?.Cast<object>() ?? [];
    private static void Log(string kind,object detail)
    {
        lock(logLock)
            File.AppendAllText(output,JsonSerializer.Serialize(new {time=DateTimeOffset.UtcNow,seat=index,battle,kind,detail})+"\n");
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
        if(sync?.CurrentRelics==null)return false;
        var actor=run.Players.FirstOrDefault(p=>p.NetId==local);
        if(actor==null || Read(sync.GetPlayerVote(actor),"voteReceived") is true)return true;
#if !COOPSOLVER_GAME_STABLE
        if(Read(sync,"_currentRound") is not int round || round<1)return false;
#endif
        if(tick)BatchMenu.Tick(seed+index,Log,true);
        return true;
    }

    private static bool GateDecision()
    {
        if(!joined || ended || InCombat() || !ShopAnimationGate.Ready() || HandleTreasure(false))return false;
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
    private static void StartTick(){cpuStart=ThreadCpu();tickStart=Stopwatch.GetTimestamp();}
    private static void EndTick(){solverMs+=Stopwatch.GetElapsedTime(tickStart).TotalMilliseconds;solverCpu+=ThreadCpu()-cpuStart;}
    private sealed class AllocationProbe : System.Diagnostics.Tracing.EventListener
    {
        private readonly Dictionary<string,long> totals=new();
        protected override void OnEventSourceCreated(System.Diagnostics.Tracing.EventSource source)
        {
            if(source.Name=="Microsoft-Windows-DotNETRuntime")
                EnableEvents(source,System.Diagnostics.Tracing.EventLevel.Verbose,(System.Diagnostics.Tracing.EventKeywords)1);
        }
        protected override void OnEventWritten(System.Diagnostics.Tracing.EventWrittenEventArgs data)
        {
            if(data.EventId!=10 || data.Payload is not { Count:>=6 } p || p[5] is not string name || totals==null)return;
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
        if(kind is "live_progress_wait" or "capture_rejected" or "choice_departure" or "packed_replay_error" or "search_error" or "opening_promotion_failed" or
           "auto_play_position_mismatch" or "auto_play_choice_departure" or "action" or "live_reconcile" or "battle_start" or
           "menu_search_root" or "menu_branch_rejected" or "menu_preview_at_memory_limit" or "live_memory_recovery" or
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
    private static void SampleFrame()
    {
        if(tracked==null || ended)return;
        long now=Stopwatch.GetTimestamp();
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
                    solverMs,solverCpuMs=solverCpu/10000d,frameCpuMs=(cpu-lastCpu)/10000d,gapMs,blockedSamples,lockDelta,
                    backgroundIndex=GC.GetGCMemoryInfo(GCKind.Background).Index,
                    beforeDrawMs=matched?Stopwatch.GetElapsedTime(lastFrameTick,pre).TotalMilliseconds:-1,
                    drawMs=matched?Stopwatch.GetElapsedTime(pre,post).TotalMilliseconds:-1,
                    afterDrawMs=matched?Stopwatch.GetElapsedTime(post,now).TotalMilliseconds:-1,
                    ms=(pause-previousPause).TotalMilliseconds,
                    gen0=gen0-previousGen0,gen1=gen1-previousGen1,gen2=gen2-previousGen2,
                    allocatedBytes=allocated-previousAllocated,mainAllocatedBytes=mainAllocated-previousMainAllocated,
                    gc.Index,gc.HeapSizeBytes,gc.FragmentedBytes,gc.PromotedBytes,gc.TotalCommittedBytes});
            }
            frameTimes.Add(duration);
        }
        solverMs=0;lastCpu=cpu;solverCpu=0;
        previousGen0=gen0;
        previousGen1=gen1;
        previousAllocated=allocated;
        previousMainAllocated=mainAllocated;
        previousPause=pause;
        previousGen2=gen2;
        lastFrameTick=now;
        if(frameSampleStart==0)
        {
            frameSampleStart=now;
            lastGcPause=pause;
        }
        if(Stopwatch.GetElapsedTime(frameSampleStart,now).TotalSeconds<2)return;
        var frame=Read(advisor,"hudFrame");
        Log("frame-samples",new {frames=frameTimes.ToArray(),pauses=pauses.ToArray(),gcPauseMs=(pause-lastGcPause).TotalMilliseconds,
            elapsedMs=Stopwatch.GetElapsedTime(frameSampleStart,now).TotalMilliseconds,
            visits=Read(Read(frame,"Opening"),"Visits"),treeBytes=Read(frame,"TreeBytes"),
            gcMode=System.Runtime.GCSettings.LatencyMode.ToString(),
            types=allocations?.Snapshot(),allocated,mainAllocated,workingSetBytes=Environment.WorkingSet});
        frameTimes.Clear();
        pauses.Clear();
        frameSampleStart=now;
        lastGcPause=pause;
    }
    private static void Tick()
    {
        if(sampleFrames)SampleFrame();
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
                patches.Patch(AccessTools.Method(type,"TickHud"),postfix:Hook(nameof(CaptureAdvisor)));
                if(sampleFrames && index==0)
                {
                    patches.Patch(AccessTools.Method(type,"Tick"),prefix:Hook(nameof(StartTick)),postfix:Hook(nameof(EndTick)));
                    if(Environment.GetEnvironmentVariable("COOP_FRAME_ALLOCATIONS")=="1")allocations=new();

                }
                patches.Patch(AccessTools.PropertyGetter(type,"NativeUi"),postfix:Hook(nameof(AllowHud)));
                patches.Patch(AccessTools.Method("CoopSolver.RouteTrace:Write"),prefix:Hook(nameof(WatchTrace)));
                patches.Patch(AccessTools.Method(typeof(RunManager),"OnEnded"),postfix:Hook(nameof(Finished)));
                menuType=AccessTools.TypeByName("CoopSolver.NativeAutoMenu");
                choiceType=AccessTools.TypeByName("CoopBots.Kernel.KernelChoice");
                layoutType=AccessTools.TypeByName("CoopSolver.ChoiceLayout");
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
                    tracked=null;
                    enabled=false;
                    Log("battle-end",new {hp=run.Players.Select(p=>p.Creature.CurrentHp).ToArray()});
                }
                if(!InCombat() && !HandleTreasure(true) && Setting("COMBAT_ONLY")=="1" &&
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
    private static long lastGuardedPlan;
    private static void Battle(CombatState room)
    {
        if(advisor==null || room.RoundNumber<1 || CombatManager.Instance.IsEnding)return;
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
        if (Read(advisor,"localGraphRound") as int? != room.RoundNumber)
            AccessTools.Method(advisor.GetType(),"SelectGraphRound").Invoke(advisor,[room.RoundNumber,false]);
        var frame=Read(advisor,"hudFrame");
        var opening=Read(frame,"Opening");
        long work=Read(opening,"Visits") is long visits?visits:0;
        bool idle=RunManager.Instance.ActionExecutor.CurrentlyRunningAction==null && RunManager.Instance.ActionQueueSet.IsEmpty;
        var prompt=Items(Read(Read(frame,"PotionMenu"),"Prompts")).FirstOrDefault(p=>Read(p,"Chooser") is ulong id && id==local);
        var current=AccessTools.Method(menuType,"Current").Invoke(null,null);
        var cue=Read(frame,"BattleCue");
        var choice=Read(prompt,"Contract");
        var graph=Items(Read(frame,"Graphs")).FirstOrDefault(g=>Read(g,"Round") as int? == room.RoundNumber);
        var view=Read(graph,"Graph");
        var graphAction=view==null ? null : nextGraphAction!.Invoke(null,[frame,view,local,null]);
        int? step=Read(graphAction,"Step") as int?;
        bool openingChoice=Read(prompt,"BeforeCombatActions") is true;
        if (frame!=null && cue==null && Read(frame,"OpeningChoiceRoute") is true)
            cue=AccessTools.Method(advisor.GetType(),"CueForNativePosition").Invoke(advisor,[room,frame,local,idle]);
        bool openingWindow=mode=="choice" && (openingChoice || Read(frame,"OpeningChoiceRoute") is true);
        bool canAct=(idle || openingWindow && current==null && Read(advisor,"routeInputInFlight")==null) && actor.Creature.IsAlive && room.CurrentSide==CombatSide.Player &&
            !CombatManager.Instance.PlayerActionsDisabled && !CombatManager.Instance.IsPlayerReadyToEndTurn(actor) &&
            actor.PlayerCombatState?.Phase==PlayerTurnPhase.Play && Read(frame,"Round") is int round && round==room.RoundNumber &&
            Read(frame,"RouteDiverged") is not true && Read(frame,"Hidden") is not true;
        string? board=(idle || openingWindow) && room.Players.All(p=>p.PlayerCombatState!=null) ? (string?)witness!.Invoke(null,[room]):null;
        var instruction=canAct && cue!=null && Read(cue,"Player") is ulong owner && owner==local ? FromCue(cue):null;
        var move=instruction;
        var first=VerifiedFirst(room,board,out var prompts);
        if(sent!=null && sent.State==GameActionState.Canceled)throw new InvalidOperationException("Game canceled "+sent);
        object? physical=recording && idle ? AccessTools.Method(advisor.GetType(),"TraceBoardState").Invoke(null,[room]) : null;
        var openingParty=sampleFrames?Items(Read(opening,"Party")).Select(seat=>new {
            loss=Read(seat,"ToEnd"),potions=Read(seat,"Potions"),hp=Read(seat,"Hp")
        }).ToArray():null;
        Report(new {round=room.RoundNumber,board,idle,move,moveKind=instruction?.Kind,step,first,prompts,canAct,openingChoice,openingWindow,
            disabled=CombatManager.Instance.PlayerActionsDisabled,hidden=Read(frame,"Hidden"),frameRound=Read(frame,"Round"),
            diverged=Read(frame,"RouteDiverged"),managedMiB=System.GC.GetTotalMemory(false)>>20,
            committedMiB=System.GC.GetGCMemoryInfo().TotalCommittedBytes>>20,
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
            if(mode=="choice" && openingChoice)
            {
                if(!ReferenceEquals(identity,delayedMenu))
                {
                    delayedMenu=identity;
                    menuOpened=Now;
                    Log("choice-wait",new {round=room.RoundNumber});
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
                var planned=PlannedChoice(request);
                if(planned!=null)choice=planned;
                if(choice==null || AccessTools.Method(menuType,"MatchesVisibleOffer").Invoke(null,[choice]) is not true)
                {
                    if(!ReferenceEquals(unmatchedMenu,identity))
                    {
                        unmatchedMenu=identity;
                        var offer=AccessTools.Method(menuType,"ObserveOffer").Invoke(null,[actor]);
                        Log("menu-offer-unmatched",new {
                            round=room.RoundNumber,expected=choice,
                            min=Read(offer,"Min"),max=Read(offer,"Max"),options=Read(offer,"Options")
                        });
                    }
                    return;
                }
                AccessTools.Method(menuType,"Bind").Invoke(current,[choice,actor,true]);
                menuIdentity=identity;
                menu=current;
                Log("pick",new {source=Read(choice,"Source"),round=room.RoundNumber,fromPlan=planned!=null,
                    cards=Items(Read(choice,"Cards")).Select(c=>Read(c,"Id")).ToArray()});
            }
            if(menu!=null)AccessTools.Method(menuType,"Advance").Invoke(menu,null);
            return;
        }
        menu=menuIdentity=null;
        long sequence=request.GetProperty("seq").GetInt64();
        if(sequence<=lastCommand || board==null || board!=request.GetProperty("board").GetString())return;
        if(!request.GetProperty("moves").TryGetProperty(index.ToString(),out var expected))return;
        var operation=request.GetProperty("operation").GetString();
        if(operation=="undo")
        {
            if(!idle || actor.PlayerCombatState==null || room.CurrentSide!=CombatSide.Player ||
                !CombatManager.Instance.IsPlayerReadyToEndTurn(actor))return;
            sent=new UndoEndPlayerTurnAction(actor,actor.PlayerCombatState.TurnNumber);
            lastCommand=sequence;
            RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(sent);
            Log("issued",new {sequence,move="undo",round=room.RoundNumber,operation});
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
            Log("issued",new {sequence,move="early-end",round=room.RoundNumber,operation,original=move});
            return;
        }
        lastCommand=sequence;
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
        RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(sent);
        Log("issued",new {sequence,move,round=room.RoundNumber,operation,step});
    }
}
