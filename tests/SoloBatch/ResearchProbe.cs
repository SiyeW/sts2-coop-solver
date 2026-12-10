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
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Settings;
using MegaCrit.Sts2.Core.Unlocks;
using Environment=System.Environment;

[ModInitializer(nameof(Initialize))]
public static class ResearchProbe
{
    private static readonly object LogLock=new();
    private static string output="";
    private static object? advisor;
    private static object? aiLoop;
    private static CombatState? tracked;
    private static int battle;
    private static volatile int phase;
    private static int completed, failed, errors;
    private static bool won;
    private static volatile bool ended;

    private static string Setting(string name)=>Environment.GetEnvironmentVariable("COOP_BATCH_"+name)??
        throw new InvalidOperationException("Missing batch setting "+name);
    private static object? Read(object? value,string name)=>value==null?null:
        AccessTools.Property(value.GetType(),name)?.GetValue(value)??AccessTools.Field(value.GetType(),name)?.GetValue(value);
    private static object? Invoke(object value,string name,params object?[] args)=>
        AccessTools.Method(value.GetType(),name).Invoke(value,args);
    private static void Log(string kind,object detail)
    {
        lock(LogLock)File.AppendAllText(output,JsonSerializer.Serialize(new{
            time=DateTimeOffset.UtcNow,kind,battle,phase,detail
        })+"\n");
    }

    private static void ObserveAdvisor(object __instance)=>advisor=__instance;
    private static void AllowHud(ref bool __result)=>__result=true;
    private static bool OwnsCombat()
    {
        var combat=CombatManager.Instance;
        return combat.IsStarting || combat.IsInProgress || combat.IsEnding;
    }

    private static bool GateAi(object __0)
    {
        aiLoop=__0;
        return !OwnsCombat();
    }

    private static void WatchTrace(string kind,object data)
    {
        if(kind is "packed_replay_error" or "search_error" or "auto_play_position_mismatch" or
            "auto_play_choice_departure" or "opening_promotion_failed")
        {
            System.Threading.Interlocked.Increment(ref errors);
            Log(kind,data);
        }
        else if(kind is "action" or "auto_play_committed" or "live_reconcile" or "battle_start" or
            "opening_choice_search_started" or "opening_choice_search_finished" or "search_wave_wait" or "worker_diagnostic")
            Log(kind,data);
    }

    private static void EndRun(bool isVictory)
    {
        won=isVictory;
        ended=true;
    }

    private static void RecordStun(Creature __instance,string? nextMoveId)
    {
        if(__instance.Monster is {} monster)
            Log("native-stun",new {round=tracked?.RoundNumber,enemy=monster.Id.Entry,
                current=monster.NextMove?.Id,next=nextMoveId,offBalance=Read(monster,"IsOffBalance")});
    }

    private static void RecordIntent(MonsterModel __instance)
    {
        if(__instance.NextMove is {} move)
            Log("native-intent",new {round=tracked?.RoundNumber,enemy=__instance.Id.Entry,
                move=move.Id,followUp=move.FollowUpState?.Id??move.FollowUpStateId,
                offBalance=Read(__instance,"IsOffBalance")});
    }

    public static void Initialize()
    {
        output=Setting("EVENTS");
        _=Run((SceneTree)Engine.GetMainLoop());
    }

    private static async System.Threading.Tasks.Task Run(SceneTree tree)
    {
        async System.Threading.Tasks.Task Frame()=>await tree.ToSignal(tree,SceneTree.SignalName.ProcessFrame);
        try
        {
            string role=Setting("ROLE"),seed=Setting("SEED");
            int ascension=int.Parse(Setting("ASCENSION")),budgetMin=int.Parse(Setting("MIN")),budgetMax=int.Parse(Setting("MAX"));
            int maxBattles=int.Parse(Setting("MAX_BATTLES"));
            bool instant=Setting("INSTANT")=="1";
            long startup=Environment.TickCount64;
            Type? advisorType=null;
            while(NGame.Instance?.GameStartupComplete.IsCompletedSuccessfully!=true ||
                (advisorType=AccessTools.TypeByName("CoopSolver.Advisor"))==null)
            {
                if(Environment.TickCount64-startup>45000)throw new TimeoutException("Game or CoopSolver startup");
                await Frame();
            }
            var patch=new Harmony("local.coopsolver.solo-batch");
            patch.Patch(AccessTools.Method(advisorType,"TickHud"),postfix:new HarmonyMethod(typeof(ResearchProbe),nameof(ObserveAdvisor)));
            patch.Patch(AccessTools.PropertyGetter(advisorType,"NativeUi"),postfix:new HarmonyMethod(typeof(ResearchProbe),nameof(AllowHud)));
            if(AccessTools.TypeByName("SpireAdvisor.Game.AutoPlay") is {} autoplayType)
                patch.Patch(AccessTools.Method(autoplayType,"Tick"),prefix:new HarmonyMethod(typeof(ResearchProbe),nameof(GateAi)));
            patch.Patch(AccessTools.Method("CoopSolver.RouteTrace:Write"),prefix:new HarmonyMethod(typeof(ResearchProbe),nameof(WatchTrace)));
            patch.Patch(AccessTools.Method(typeof(RunManager),"OnEnded"),postfix:new HarmonyMethod(typeof(ResearchProbe),nameof(EndRun)));
            if(Environment.GetEnvironmentVariable("COOP_BATCH_INTENTS")=="1")
            {
                patch.Patch(AccessTools.Method(typeof(Creature),nameof(Creature.StunInternal)),
                    prefix:new HarmonyMethod(typeof(ResearchProbe),nameof(RecordStun)));
                patch.Patch(AccessTools.Method(typeof(MonsterModel),nameof(MonsterModel.RollMove)),
                    postfix:new HarmonyMethod(typeof(ResearchProbe),nameof(RecordIntent)));
            }

            if(instant)SaveManager.Instance.PrefsSave.FastMode=FastModeType.Instant;
            var save=Setting("SAVE");
            if(File.Exists(save))
            {
                NMainMenu? menu=null;
                while((menu=NGame.Instance!.RootSceneContainer.CurrentScene as NMainMenu)==null ||
                    Read(Read(menu,"_readRunSaveResult"),"SaveData")==null)
                {
                    if(Environment.TickCount64-startup>45000)throw new TimeoutException("Isolated saved run was not accepted");
                    await Frame();
                }
                Log("resume",new {role,seed});
                await (System.Threading.Tasks.Task)Invoke(menu,"OnContinueButtonPressedAsync")!;
            }
            else
            {
                var character=ModelDb.AllCharacters.Single(c=>c.Id.Entry==role);
                var player=Player.CreateForNewRun(character,UnlockState.all,1);
                var acts=ActModel.GetRandomList(new Rng(StringHelper.GetDeterministicHashCode(seed),"act_selection"),UnlockState.all,false);
                Log("run-start",new {role,seed,ascension});
                var start=AccessTools.Method(typeof(NGame),"StartNewSingleplayerRun");
                object?[] arguments=start.GetParameters()[0].ParameterType==typeof(Player)
                    ?new object?[]{player,true,acts.ToArray(),Array.Empty<ModifierModel>(),seed,GameMode.Standard,false,ascension}
                    :new object?[]{character,true,acts.ToArray(),Array.Empty<ModifierModel>(),seed,GameMode.Standard,ascension,null};
                await (System.Threading.Tasks.Task)start.Invoke(NGame.Instance,arguments)!;
            }

            long lastChange=Environment.TickCount64,searchStart=0,lastProgress=0;
            long work=0,target=0,lastPlaybackActivity=0;
            uint lastAction=0;
            bool attempted=false,saved=false;
            object? openingMenu=null;
            string? lastRoom=null;
            while(true)
            {
                long now=Environment.TickCount64;
                var run=RunManager.Instance.DebugOnlyGetState();
                if(ended || Read(RunManager.Instance,"HasRunEnded") is true)
                {
                    if(phase!=0)
                    {
                        completed++;phase=0;
                        Log("battle-end",new {attempted,work,target,hp=run?.Players.Single().Creature.CurrentHp});
                    }
                    Log("run-end",new {outcome=won?"victory":"defeat",completed,failed,errors,
                        floor=run?.TotalFloor});
                    break;
                }
                var combat=CombatManager.Instance.DebugOnlyGetState();
                var room=run?.CurrentRoom;
                string roomLabel=$"{run?.TotalFloor}/{room?.GetType().Name}";
                if(roomLabel!=lastRoom)
                {
                    lastRoom=roomLabel;lastChange=now;
                    Log("room",new {floor=run?.TotalFloor,room=room?.GetType().Name});
                }
                bool active=combat!=null && OwnsCombat();
                if(active && !ReferenceEquals(tracked,combat))
                {
                    tracked=combat;openingMenu=null;
                    battle++;phase=1;attempted=saved=false;work=0;lastProgress=searchStart=now;
                    int choiceSeed=unchecked((int)StringHelper.GetDeterministicHashCode(seed)*31+battle);
                    target=budgetMin==budgetMax?budgetMin:new System.Random(choiceSeed).NextInt64(budgetMin,(long)budgetMax+1);
                    Log("battle-start",new {floor=run?.TotalFloor,encounter=combat!.Encounter?.Id.Entry,target});
                    if(aiLoop!=null)Invoke(Read(aiLoop,"_autoPlay")!,"ResetPending");
                }
                if(!active && phase!=0)
                {
                    completed++;phase=0;lastChange=now;
                    Log("battle-end",new {attempted,work,target,hp=run?.Players.Single().Creature.CurrentHp});
                    if(maxBattles>0 && completed>=maxBattles)
                    {
                        Log("run-end",new {outcome="battle-limit",completed,failed,errors,floor=run?.TotalFloor});
                        break;
                    }
                }

                if(active && advisor!=null)
                {
                    var frame=Read(advisor,"hudFrame");
                    var actor=combat!.Players.Single();
                    var opening=Read(frame,"Opening");
                    var choiceProbe=Read(advisor,"openingMenuProbe");
                    long count=Read(opening,"Visits") is long visits?visits:0;
                    if(Read(Read(choiceProbe,"Meter"),"Actions") is long choosingVisits)
                        count=Math.Max(count,choosingVisits);
                    if(count>work){work=count;lastProgress=now;}
                    if(!saved && File.Exists(save) && combat!.RoundNumber==1)
                    {
                        string snapshot=Path.Combine(Path.GetDirectoryName(output)!,"snapshots",battle+".save");
                        Directory.CreateDirectory(Path.GetDirectoryName(snapshot)!);
                        File.Copy(save,snapshot,true);saved=true;
                    }
                    if(!attempted)
                    {
                        if(Read(advisor,"searchEnabled") is false)
                            AccessTools.Field(advisorType,"requested").SetValue(advisor,true);
                        bool exhausted=Read(opening,"Exhausted") is true;
                        bool atMemory=Read(frame,"MemoryBlocked") is true;
                        bool stalled=work>0 && now-lastProgress>20000;
                        bool timedOut=now-searchStart>90000;
                        bool playable=actor.PlayerCombatState?.Phase==PlayerTurnPhase.Play;
                        var verified=Read(choiceProbe,"VerifiedRoute");
                        if(choiceProbe!=null && (work>=target || Read(choiceProbe,"Finished") is true || stalled || timedOut) &&
                            (Read(verified,"Menus")??Read(choiceProbe,"Recommendation")) is IEnumerable choices)
                        {
                            var menuType=AccessTools.TypeByName("CoopSolver.NativeAutoMenu");
                            var available=AccessTools.Method(menuType,"Current").Invoke(null,null);
                            if(available!=null)
                            {
                                if(openingMenu==null || !ReferenceEquals(Read(openingMenu,"Identity"),Read(available,"Identity")))
                                {
                                    var matches=AccessTools.Method(menuType,"MatchesVisibleOffer");
                                    var choice=choices.Cast<object>().FirstOrDefault(candidate=>
                                        Read(candidate,"Owner") is ulong owner && owner==actor.NetId &&
                                        matches.Invoke(null,[candidate]) is true);
                                    if(choice!=null)
                                    {
                                        Invoke(available,"Bind",choice,actor,true);
                                        openingMenu=available;
                                        Log("opening-pick",new {source=Read(choice,"Source"),work,target,verified=verified!=null});
                                    }
                                    else openingMenu=null;
                                }
                                if(openingMenu!=null)Invoke(openingMenu,"Advance");
                            }
                        }
                        if(playable && (work>=target || exhausted || atMemory || stalled || timedOut))
                        {
                            if(Invoke(advisor,"PlaybackSelection")!=null)
                            {
                                Invoke(advisor,"TogglePlayback");
                                attempted=Read(advisor,"playback")!=null;
                                if(attempted)
                                {
                                    phase=2;lastPlaybackActivity=now;
                                    lastAction=RunManager.Instance.ActionQueueSet.NextActionId;
                                    Log("playback-start",new {work,target,exhausted,atMemory,stalled,timedOut});
                                }
                            }
                        }
                        bool emptyOpening=Read(choiceProbe,"Finished") is true && Read(choiceProbe,"Recommendation")==null;
                        if(!attempted && (playable && (timedOut || stalled) ||
                            !playable && (emptyOpening || now-searchStart>105000)))
                        {
                            failed++;
                            Log("playback-unavailable",new {work,target,exhausted,atMemory,
                                playerPhase=actor.PlayerCombatState?.Phase.ToString(),
                                openingMenus=Read(Read(advisor,"openingMenuIds"),"Count"),
                                openingChoiceStarted=choiceProbe!=null,openingChoiceError=Read(choiceProbe,"Error"),
                                error=Read(frame,"SearchError")});
                            Log("run-end",new {outcome="solver-stopped",completed,failed,errors});
                            break;
                        }
                    }
                    if(attempted && !CombatManager.Instance.IsOverOrEnding && Read(advisor,"playback")==null)
                    {
                        failed++;
                        Log("playback-stopped",new {work,target,round=combat!.RoundNumber,notice=Read(advisor,"playbackNotice")});
                        Log("run-end",new {outcome="solver-stopped",completed,failed,errors});
                        break;
                    }
                    if(attempted && !CombatManager.Instance.IsOverOrEnding)
                    {
                        uint actionId=RunManager.Instance.ActionQueueSet.NextActionId;
                        if(actionId!=lastAction){lastAction=actionId;lastPlaybackActivity=now;}
                        if(now-lastPlaybackActivity>55000)
                        {
                            failed++;
                            Log("playback-stalled",new {work,target,round=combat!.RoundNumber,
                                actionId,notice=Read(advisor,"playbackNotice")});
                            Log("run-end",new {outcome="solver-stopped",completed,failed,errors});
                            break;
                        }
                    }
                }
                else if(!active && now-lastChange>90000)
                {
                    failed++;
                    var ai=Read(aiLoop,"_autoPlay");
                    Log("ai-stalled",new {room=roomLabel,enabled=Read(ai,"Enabled"),warning=Read(aiLoop,"_autoPlayWarning"),
                        mismatch=Read(aiLoop,"_autoPlayMismatchPaused")});
                    Log("run-end",new {outcome="ai-stopped",completed,failed,errors});
                    break;
                }
                await Frame();
            }
            tree.Quit(failed==0?0:2);
        }
        catch(Exception error)
        {
            Log("harness-error",new {error=error.ToString(),completed,failed,errors});
            tree.Quit(3);
        }
    }
}
