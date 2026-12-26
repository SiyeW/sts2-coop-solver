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

[ModInitializer(nameof(Initialize))]
public static class ResearchProbe
{
    static string? traceDir=Environment.GetEnvironmentVariable("COOP_NATIVE_TRACE");
    static void Trace(object data){
        if(!string.IsNullOrEmpty(traceDir))
            File.AppendAllText(Path.Combine(traceDir,$"{battle}.native.jsonl"),JsonSerializer.Serialize(data)+"\n");
    }
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<GameAction,object> seenNative=new();
    static int potionBattle;
    static void NativeAnswer(Player player,uint id,NetPlayerChoiceResult answer){
        if(phase==0)return;
        try{

            Trace(new {kind="pick",type=answer.type.ToString(),indexes=answer.indexes?.ToArray(),
                cards=answer.combatCards?.Select(c=>{var m=c.ToCardModelOrNull();
                var pc=player.PlayerCombatState!;
                var pile=new[]{pc.Hand,pc.DrawPile,pc.DiscardPile,pc.ExhaustPile,pc.PlayPile}.FirstOrDefault(z=>z.Cards.Contains(m!));
                return new {slot=pile?.Cards.ToList().IndexOf(m!)??-1,zone=pile==pc.Hand?"Hand":pile==pc.DrawPile?"DrawPile":pile==pc.DiscardPile?"DiscardPile":pile==pc.ExhaustPile?"ExhaustPile":"PlayPile",name=m?.GetType().Name,upgrade=m?.CurrentUpgradeLevel};}).ToArray()});
        }catch(Exception ex){Trace(new {kind="error",error=ex.ToString()});}
    }
    static void BeforeNative(GameAction action){
        if(phase==0||!seenNative.TryAdd(action,new object()))return;
        if(tracked==null||action is not (PlayCardAction or EndPlayerTurnAction or UsePotionAction))return;
        try{
            var play=action as PlayCardAction;
            var player=tracked.Players.Single();
            var card=play?.NetCombatCard.ToCardModelOrNull() ?? (play==null?null:Read(play,"_card") as CardModel);
            int slot=card==null?-1:player.PlayerCombatState!.Hand.Cards.ToList().IndexOf(card);
            var use=action as UsePotionAction;
            if(use!=null)slot=checked((int)use.PotionIndex);
            var potion=use==null?null:player.GetPotionAtSlotIndex(slot);
            var targetId=play?.TargetId??use?.TargetId;
            int target=targetId==null?-1:tracked.Players.Select(p=>p.Creature).Concat(tracked.Enemies).ToList().FindIndex(c=>c.CombatId==targetId);
            var state=NativeFields.Read(tracked);
            var draws=RngAudit.Boundary(tracked,state);
            Trace(new {draws,kind=action.GetType().Name,slot,target,name=card?.GetType().Name??potion?.GetType().Name,state});
        }catch(Exception ex){Trace(new {kind="error",error=ex.ToString()});}
    }
    private static readonly object LogLock=new();
    private static string output="";
    private static object? advisor;
    private static object? aiLoop;
    private static CombatState? tracked;
    private static object? frozenState;
    private static readonly Dictionary<Creature,bool> frozenTargets=new();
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

    private static object? checkedMenuFrame;
    private static object? checkedWork;
    private static readonly bool nativePlayback=Environment.GetEnvironmentVariable("COOP_TEST_TURN_ENGINE")=="1";
    private static readonly bool pausePlayback=Environment.GetEnvironmentVariable("COOP_BATCH_PAUSE_PLAYBACK")=="1";
    private static bool testedMeter;
    private static void CheckPositionMeter(object side)
    {
        if(testedMeter || Read(side,"root") is not {} root || Read(side,"meter") is not {} actual)return;
        testedMeter=true;
        object NewMeter()
        {
            var m=Activator.CreateInstance(actual.GetType(),true)!;
            Invoke(m,"BeginRoot",root,null,false);
            return m;
        }
        var first=NewMeter();
        Invoke(first,"ObserveInherited",100L);
        Invoke(first,"SetPackedTransitions",root,25L,20L);
        long before=(long)Read(first,"Actions")!;
        Invoke(first,"SetPackedTransitions",root,30L,0L);
        long after=(long)Read(first,"Actions")!;
        var next=NewMeter();
        Invoke(next,"ObserveInherited",4L);
        Invoke(next,"SetPackedTransitions",root,3L,4L);
        long advanced=(long)Read(next,"Actions")!;
        Log("meter-reclamation",new {before,after,advanced});
        if(before!=125 || after!=130 || advanced!=7)System.Threading.Interlocked.Increment(ref errors);
    }
    private static void ObserveAdvisor(object __instance)
    {
        advisor=__instance;
        // Sample the rendered data together, before the next native receipt
        // invalidates the battle record. Keep this check in the test mod only.
        if(phase!=2 || Read(advisor,"hudFrame") is not {} frame || ReferenceEquals(frame,checkedMenuFrame))return;
        checkedMenuFrame=frame;
        if(pausePlayback && Read(advisor,"searchEnabled") is false &&
            Read(advisor,"sharedOpening") is false && Read(frame,"Live") is true &&
            Read(frame,"Plan")!=null && Read(frame,"RouteDiverged") is not true &&
            Read(frame,"Realtime") is {} liveRow && Read(liveRow,"WorkPending") is false &&
            Read(liveRow,"Visits") is long visible && Read(advisor,"liveAdvisor") is {} side &&
            Read(side,"pausedWork") is {} sample && Read(sample,"Count") is int retained && retained>=0 &&
            Read(advisor,"playback") is {} run &&
            Read(run,"Line") is {} route && Read(route,"Verified")!=null &&
            Read(route,"Steps") is ICollection steps && Read(route,"Index") is int index && index<steps.Count &&
            Read(side,"waitingForStable") is false && Read(side,"ForecastMenu")==null)
        {
            CheckPositionMeter(side);
            bool firstSample=!ReferenceEquals(checkedWork,sample);
            checkedWork=sample;
            int suffixLength=steps.Count-index;
            long measured=(long)Read(Read(side,"meter"),"Actions")!;
            if(firstSample || Read(frame,"PotionMenu")!=null)
                Log("paused-route",new {round=Read(frame,"Round"),index,visible,retained,suffixLength,
                    menu=Read(frame,"PotionMenu")!=null,chart=Read(frame,"LiveChartVisits"),rate=Read(liveRow,"Rate")});
            if(visible!=measured || visible!=retained || Read(liveRow,"Rate") is not 0L)
            {
                System.Threading.Interlocked.Increment(ref errors);
                Log("paused-count-error",new {visible,measured,retained,suffixLength});
            }
        }
        if(Read(frame,"Live") is not true || Read(frame,"RouteDiverged") is true ||
            Read(advisor,"openChoices") is not IDictionary open || open.Count==0)return;
        foreach(DictionaryEntry entry in open)
        {
            if(Read(entry.Value,"Sequence") is not Array {Length:>1} choices ||
                Read(entry.Key,"CardModelId") is not {} card)continue;
            int total=choices.Cast<object>().Count(c=>Read(c,"Options") is ICollection {Count:>0});
            if(total<2 || Read(Read(entry.Value,"AnsweredMenus"),"Count") is not int done)continue;
            var id=Read(card,"Entry") as string;
            var prompt=(Read(Read(frame,"PotionMenu"),"Prompts") as Array)?.Cast<object>()
                .FirstOrDefault(p=>Equals(Read(p,"CardId"),id));
            int remaining=(Read(prompt,"QueuedPicks") as Array)?.Length ??
                (Read(prompt,"Cards")==null?0:1+((Read(prompt,"FollowingPicks") as Array)?.Length??0));
            var round=(Read(Read(advisor,"battleRecord"),"Rounds") as Array)?.Cast<object>().LastOrDefault();
            var move=Read((Read(round,"Actions") as Array)?.Cast<object>().LastOrDefault(),"Move");
            int recorded=Equals(Read(Read(move,"Card"),"Id"),id)?(Read(move,"Picks") as Array)?.Length??0:-1;
            if(remaining+done!=total || recorded!=done)
            {
                System.Threading.Interlocked.Increment(ref errors);
                Log("choice-progress-error",new {id,total,done,remaining,recorded});
            }
        }
    }
    private static void AllowHud(ref bool __result)=>__result=true;
    private static bool OwnsCombat()
    {
        var combat=CombatManager.Instance;
        return combat.IsStarting || combat.IsInProgress || combat.IsEnding;
    }

    private static bool GateAi(object __0)
    {
        aiLoop=__0;
        return !OwnsCombat() && ShopAnimationGate.Ready();
    }

    private static volatile bool alternativeAccepted,offGuide;
    private static int omittedChecks;
    private static bool SkipOmission()
    {
        if(System.Threading.Interlocked.Increment(ref omittedChecks)==1)
            Log("omission-disabled",new {disabled=true});
        return false;
    }
    private static void WatchTrace(string kind,object data)
    {
        if(kind=="branch_win")
        {
            alternativeAccepted|=Read(data,"accepted") is true;
            Log(kind,data);
        }
        if(kind=="action" && Read(Read(data,"detail"),"followed") is false)offGuide=true;
        if(kind=="live_display" && Read(Read(data,"detail"),"SearchError") is string {Length:>0} error)
        {
            System.Threading.Interlocked.Increment(ref errors);
            Log("hud-search-error",new {error});
        }
        // A settled end result can hide a transient regression mid-action.
        if(phase==2 && kind is ("live_loss_increase" or "live_suffix_difference"))
        {
            System.Threading.Interlocked.Increment(ref errors);
            Log(kind,data);
        }
        if(kind=="live_display" && phase==2 && Read(Read(data,"detail"),"diverged") is true)
            kind="playback-route-departure";
        if(kind is "capture_rejected" or "choice_departure" or "packed_replay_error" or "search_error" or "auto_play_position_mismatch" or
            "auto_play_choice_departure" or "opening_promotion_failed" or "playback-route-departure")
        {
            System.Threading.Interlocked.Increment(ref errors);
            Log(kind,data);
        }
        else if(kind is "action" or "auto_play_committed" or "opening_step_corrected" or "opening_result_corrected" or "auto_play_stopped" or "live_reconcile" or "battle_start" or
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

    private static void CheckFrozenTarget(Creature receiver)
    {
        if(receiver.CurrentHp<=0 && frozenState!=null && frozenTargets.Remove(receiver,out var initial))
        {
            var simulatedHp=Read(Invoke(frozenState,"GetCreature",receiver),"CurrentHp");
            var stillTargetable=Invoke(frozenState,"IsHittable",receiver) is true;
            Log(initial==stillTargetable ? "snapshot-check" : "snapshot-target-changed",
                new {enemy=receiver.Monster?.Id.Entry,initial,stillTargetable,simulatedHp,liveHp=receiver.CurrentHp});
        }
    }

    private static void RecordDamage(ICombatState combatState,Creature receiver,Creature? dealer,
        DamageResult result,CardModel? cardSource)
    {
        CheckFrozenTarget(receiver);
        if (receiver.Player==null && cardSource==null) return;
        Log("native-damage",new
        {
            round=combatState.RoundNumber,
            dealer=dealer?.Monster?.Id.Entry,
            move=dealer?.Monster?.NextMove?.Id,
            card=cardSource?.Id.Entry,
            target=receiver.Monster?.Id.Entry??receiver.Player?.Character.Id.Entry,
            blocked=result.BlockedDamage,hpLoss=result.UnblockedDamage,
            hpAfter=receiver.CurrentHp,blockAfter=receiver.Block,
            dealerPowers=dealer?.Powers.Select(power=>new {id=power.Id.Entry,power.Amount}).ToArray(),
            receiverPowers=receiver.Powers.Select(power=>new {id=power.Id.Entry,power.Amount}).ToArray()
        });
    }

    private static void RecordCardPlay(ICombatState combatState,CardPlay cardPlay)
    {
        var player=cardPlay.Player;
        var id=cardPlay.Card.Id.Entry;
        Log("native-card-play",new {round=combatState.RoundNumber,card=id,
            upgrade=cardPlay.Card.CurrentUpgradeLevel,cardPlay.IsAutoPlay});
        if(Environment.GetEnvironmentVariable("COOP_BATCH_INTENTS")!="1" || player.PlayerCombatState==null)return;
        Log("effect",new {round=combatState.RoundNumber,card=id,upgrade=cardPlay.Card.CurrentUpgradeLevel,
            block=player.Creature.Block,hp=player.Creature.CurrentHp,energy=player.PlayerCombatState.Energy,
#if !COOPSOLVER_GAME_STABLE
            melodies=MegaCrit.Sts2.Core.Commands.MelodyCmd.MelodyCount(player),
#endif
            powers=player.Creature.Powers.Select(p=>new {id=p.Id.Entry,p.Amount}).ToArray(),
            hand=player.PlayerCombatState.Hand.Cards.Select(c=>c.Id.Entry+(c.IsUpgraded?"+":"")).ToArray(),
            enemies=combatState.Enemies.Select(e=>new {e.CombatId,hp=e.CurrentHp,
                powers=e.Powers.Select(p=>new {id=p.Id.Entry,p.Amount}).ToArray()}).ToArray()});
    }

    private static void RecordPower(ICombatState combatState,PowerModel power,decimal amount,Creature? applier)
    {
        if (power is VulnerablePower or WeakPower or FrailPower)
            Log("native-duration-power",new {round=combatState.RoundNumber,side=combatState.CurrentSide.ToString(),
                id=power.Id.Entry,delta=amount,total=power.Amount,power.SkipNextDurationTick,
                owner=power.Owner.Monster?.Id.Entry??power.Owner.Player?.Character.Id.Entry});
    }

    public static void Initialize()
    {
        output=Setting("EVENTS");
        if(!string.IsNullOrEmpty(traceDir))RngAudit.Install(typeof(Rng).Assembly,typeof(Harmony).Assembly);
        _=Run((SceneTree)Engine.GetMainLoop());
    }

    private static async System.Threading.Tasks.Task Run(SceneTree tree)
    {
        async System.Threading.Tasks.Task Frame()=>await tree.ToSignal(tree,SceneTree.SignalName.ProcessFrame);
        try
        {
            var scripted=(Environment.GetEnvironmentVariable("COOP_NATIVE_CARDS")??"").Split(',',StringSplitOptions.RemoveEmptyEntries).ToList();
            string role=Setting("ROLE"),seed=Setting("SEED");
            int ascension=int.Parse(Setting("ASCENSION")),budgetMin=int.Parse(Setting("MIN")),budgetMax=int.Parse(Setting("MAX"));
            int maxBattles=int.Parse(Setting("MAX_BATTLES"));
            bool instant=Setting("INSTANT")=="1";
            long startup=Environment.TickCount64;
            Type? advisorType=null;
            while(NGame.Instance?.GameStartupComplete.IsCompletedSuccessfully!=true ||
                (advisorType=AccessTools.TypeByName("CoopSolver.Advisor"))==null)
            {
                if(Environment.TickCount64-startup>(string.IsNullOrEmpty(traceDir)?45000:100000))throw new TimeoutException("Game or CoopSolver startup");
                await Frame();
            }
            var patch=new Harmony("local.coopsolver.solo-batch");
            HeadlessEventAnimation.Install(patch);
            if(Environment.GetEnvironmentVariable("COOP_BATCH_DISABLE_OMISSION")=="1")
                patch.Patch(AccessTools.Method(advisorType,"CheckPotionUses"),prefix:new HarmonyMethod(typeof(ResearchProbe),nameof(SkipOmission)));
            patch.Patch(AccessTools.Method(advisorType,"TickHud"),postfix:new HarmonyMethod(typeof(ResearchProbe),nameof(ObserveAdvisor)));
            patch.Patch(AccessTools.PropertyGetter(advisorType,"NativeUi"),postfix:new HarmonyMethod(typeof(ResearchProbe),nameof(AllowHud)));
            if(AccessTools.TypeByName("SpireAdvisor.Game.AutoPlay") is {} autoplayType)
            {
                ShopAnimationGate.Install(patch);
                patch.Patch(AccessTools.Method(autoplayType,"Tick"),prefix:new HarmonyMethod(typeof(ResearchProbe),nameof(GateAi)));
            }
            patch.Patch(AccessTools.Method("CoopSolver.RouteTrace:Write"),prefix:new HarmonyMethod(typeof(ResearchProbe),nameof(WatchTrace)));
            patch.Patch(AccessTools.Method(typeof(RunManager),"OnEnded"),postfix:new HarmonyMethod(typeof(ResearchProbe),nameof(EndRun)));
            patch.Patch(AccessTools.Method(typeof(CombatHistory),nameof(CombatHistory.CardPlayFinished)),
                postfix:new HarmonyMethod(typeof(ResearchProbe),nameof(RecordCardPlay)));
            int sampleInterval=Environment.GetEnvironmentVariable("COOP_BATCH_TREE_SAMPLES")=="1"?1000:10000;
            string? pressureFile=Environment.GetEnvironmentVariable("COOP_SOAK_PRESSURE");
            bool traceIntents=Environment.GetEnvironmentVariable("COOP_BATCH_INTENTS")=="1";
            if(traceIntents)
            {
                patch.Patch(AccessTools.Method(typeof(Creature),nameof(Creature.StunInternal)),
                    prefix:new HarmonyMethod(typeof(ResearchProbe),nameof(RecordStun)));
                patch.Patch(AccessTools.Method(typeof(MonsterModel),nameof(MonsterModel.RollMove)),
                    postfix:new HarmonyMethod(typeof(ResearchProbe),nameof(RecordIntent)));
                patch.Patch(AccessTools.Method(typeof(CombatHistory),nameof(CombatHistory.DamageReceived)),
                    postfix:new HarmonyMethod(typeof(ResearchProbe),nameof(RecordDamage)));
                patch.Patch(AccessTools.Method(typeof(CombatHistory),nameof(CombatHistory.PowerReceived)),
                    postfix:new HarmonyMethod(typeof(ResearchProbe),nameof(RecordPower)));
            }

            if(instant)SaveManager.Instance.PrefsSave.FastMode=FastModeType.Instant;
            var save=Setting("SAVE");
            if(File.Exists(save))
            {
                NMainMenu? menu=null;
                while((menu=NGame.Instance!.RootSceneContainer.CurrentScene as NMainMenu)==null ||
                    Read(Read(menu,"_readRunSaveResult"),"SaveData")==null)
                {
                    if(Environment.TickCount64-startup>(string.IsNullOrEmpty(traceDir)?45000:100000))throw new TimeoutException("Isolated saved run was not accepted");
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
                var start=AccessTools.Method(typeof(NGame),"StartNewSingleplayerRun");
                var actArray=acts.ToArray();
                object?[] arguments=start.GetParameters().Select<ParameterInfo,object?>(parameter=>parameter.Name switch
                {
                    "player"=>player,
                    "character"=>character,
                    "shouldSave"=>true,
                    "acts"=>actArray,
                    "modifiers"=>Array.Empty<ModifierModel>(),
                    "seed"=>seed,
                    "gameMode"=>Enum.Parse<GameMode>(Environment.GetEnvironmentVariable("COOP_BATCH_GAME_MODE")??"Standard"),
                    "isCustomGame"=>false,
                    "ascensionLevel"=>ascension,
                    _ when parameter.HasDefaultValue=>parameter.DefaultValue,
                    _=>throw new NotSupportedException("Unknown run-start parameter "+parameter.Name)
                }).ToArray();
                await (System.Threading.Tasks.Task)start.Invoke(NGame.Instance,arguments)!;
                int? actualAscension=RunManager.Instance.DebugOnlyGetState()?.AscensionLevel;
                var mode=RunManager.Instance.DebugOnlyGetState()?.GameMode.ToString();
                Log("run-start",new {role,seed,ascension,actualAscension,mode});
                if(mode!=(Environment.GetEnvironmentVariable("COOP_BATCH_GAME_MODE")??"Standard"))throw new InvalidOperationException("Wrong game mode");
                if(actualAscension!=ascension)
                    throw new InvalidOperationException($"Expected ascension {ascension}, found {actualAscension}");
            }

            long lastChange=Environment.TickCount64,searchStart=0,lastProgress=0;
            long work=0,target=0,lastPlaybackActivity=0,seenCount=0,lastWait=0,nextMemorySample=0;
            uint lastAction=0;
            bool switchTest=Environment.GetEnvironmentVariable("COOP_BATCH_SWITCH_PLAYBACK")=="1";
            int switchedRound=0;
            long resumeAfter=0;
            bool manualSent=false;
            int tracedRound=0;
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
                        RngAudit.Reset();Trace(new {kind="end",hp=run?.Players.Single().Creature.CurrentHp});
                        if(nativePlayback&&!attempted){failed++;Log("native-playback-not-started",new {work,target});}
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
                if(!active)BatchMenu.Tick(seed,Log);
                if(active && !ReferenceEquals(tracked,combat))
                {
                    tracked=combat;openingMenu=null;tracedRound=0;
                    frozenState=null;frozenTargets.Clear();
                    switchedRound=0;resumeAfter=0;manualSent=false;
                    battle++;phase=1;attempted=saved=false;work=seenCount=lastWait=0;lastProgress=searchStart=now;
                    if(!string.IsNullOrEmpty(traceDir)){
                        seenNative.Clear();
                        RunManager.Instance.PlayerChoiceSynchronizer.PlayerChoiceReceived-=NativeAnswer;
                        RunManager.Instance.PlayerChoiceSynchronizer.PlayerChoiceReceived+=NativeAnswer;
                        RunManager.Instance.ActionExecutor.BeforeActionExecuted-=BeforeNative;
                        RunManager.Instance.ActionExecutor.BeforeActionExecuted+=BeforeNative;
                        RngAudit.Reset();Trace(new {rngAudit=2,kind="start",point=run?.CurrentMapPointHistoryEntry?.MapPointType.ToString(),encounter=combat!.Encounter?.Id.Entry});
                        var file=Environment.GetEnvironmentVariable("COOP_BATCH_SAVE");
                        if(File.Exists(file))File.Copy(file,Path.Combine(traceDir,$"{battle}.save"),true);
                    }
                    int choiceSeed=unchecked((int)StringHelper.GetDeterministicHashCode(seed)*31+battle);
                    target=budgetMin==budgetMax?budgetMin:new System.Random(choiceSeed).NextInt64(budgetMin,(long)budgetMax+1);
                    Log("battle-start",new {floor=run?.TotalFloor,encounter=combat!.Encounter?.Id.Entry,ascension=run?.AscensionLevel,target});
                    if(aiLoop!=null)Invoke(Read(aiLoop,"_autoPlay")!,"ResetPending");
                }
                if(!active && phase!=0)
                {
                    foreach(var enemy in frozenTargets.Keys.ToArray())CheckFrozenTarget(enemy);
                    frozenState=null;frozenTargets.Clear();
                    completed++;phase=0;lastChange=now;
                    RngAudit.Reset();Trace(new {kind="end",hp=run?.Players.Single().Creature.CurrentHp});
                    if(nativePlayback&&!attempted){failed++;Log("native-playback-not-started",new {work,target});}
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
                    if(traceIntents && combat.RoundNumber!=tracedRound && actor.PlayerCombatState?.Phase==PlayerTurnPhase.Play)
                    {
                        // Check the identical, untouched branch before and after a
                        // real enemy death. A live hook must not change its targets.
                        if(frozenState==null)
                        {
                            var kernel=AccessTools.TypeByName("CoopBots.Kernel.KernelSession");
                            var snapshot=AccessTools.Method(kernel,"Capture",new[]{typeof(CombatState)}).Invoke(null,new object[]{combat});
                            frozenState=Read(Read(snapshot,"Simulator"),"State")!;
                            foreach(var enemy in combat.Enemies)
                                if(enemy.IsAlive)frozenTargets[enemy]=Invoke(frozenState,"IsHittable",enemy) is true;
                        }
                        tracedRound=combat.RoundNumber;
                        var creature=actor.Creature;
                        Log("native-player-turn",new {round=tracedRound,hp=creature.CurrentHp,block=creature.Block,
                            powers=creature.Powers.Select(power=>new {id=power.Id.Entry,power.Amount}).ToArray()});
                    }
                    var opening=Read(frame,"Opening");
                    // Only compare settled snapshots of the same position. The
                    // chart spans successive roots and cannot be the live counter.
                    var choiceProbe=Read(advisor,"openingMenuProbe");
                    long count=Read(nativePlayback?Read(frame,"Realtime"):opening,"Visits") is long visits?visits:0;
                    if(Read(Read(choiceProbe,"Meter"),"Actions") is long choosingVisits)
                        count=Math.Max(count,choosingVisits);
                    // After a choice, normal search may start with a smaller counter.
                    // Keep the high-water mark for budgeting, but measure activity on the current counter.
                    if(count>seenCount)lastProgress=now;
                    seenCount=count;
                    work=Math.Max(work,count);
                    if(!attempted && now>=nextMemorySample)
                    {
                        nextMemorySample=now+sampleInterval;
                        Log("search-sample",new {work,count,target,treeBytes=Read(frame,"TreeBytes"),managedMiB=System.GC.GetTotalMemory(false)>>20,
                            committedMiB=System.GC.GetGCMemoryInfo().TotalCommittedBytes>>20});
                    }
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
                        bool atMemory=Read(frame,"MemoryBlocked") is true || Read(opening,"MemoryWaiting") is true;
                        if(now-lastProgress>=5000 && now-lastWait>=5000)
                        {
                            lastWait=now;
                            Log("search-wait",new {count,work,exhausted,atMemory,
                                opening=Read(opening,"Visits"),phase=actor.PlayerCombatState?.Phase.ToString(),
                                engineDone=Read(Read(advisor,"engine"),"IsExhausted"),state=Read(frame,"State")});
                        }
                        bool stalled=work>0 && now-lastProgress>20000;
                        bool timedOut=work==0 && now-searchStart>90000;
                        bool playable=actor.PlayerCombatState?.Phase==PlayerTurnPhase.Play;
                        var queuedCard=playable && !string.IsNullOrEmpty(traceDir) && scripted.Count>0
                            ?actor.PlayerCombatState!.Hand.Cards.Where(c=>scripted.Contains(c.GetType().Name))
                                .OrderBy(c=>scripted.IndexOf(c.GetType().Name)).FirstOrDefault(c=>c.CanPlayTargeting(Aim(c)))
                            :null;
                        Creature? Aim(CardModel card)=>card.TargetType.ToString() switch{
                            "AnyEnemy"=>combat.Enemies.FirstOrDefault(e=>e.IsAlive && card.CanPlayTargeting(e)),
                            "AnyAlly" or "AnyPlayer"=>actor.Creature,
                            _=>null};
                        int testSlot=-1;
                        bool useBottle=playable && !string.IsNullOrEmpty(traceDir) && potionBattle!=battle &&
                            int.TryParse(Environment.GetEnvironmentVariable("COOP_NATIVE_SLOT"),out testSlot);
                        if(useBottle || queuedCard!=null){
                            if(!useBottle){
                                scripted.Remove(queuedCard!.GetType().Name);
                                RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(new PlayCardAction(queuedCard,Aim(queuedCard)));
                            }else{
                            if(Environment.GetEnvironmentVariable("COOP_NATIVE_SECOND")=="1"&&combat.RoundNumber==1){
                                RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(new EndPlayerTurnAction(actor,combat.RoundNumber));
                                for(int n=0;n<500 && combat.RoundNumber==1;n++)await Frame();
                                if(combat.RoundNumber==1)throw new TimeoutException("test turn did not advance");
                                continue;
                            }
                            var bottle=actor.GetPotionAtSlotIndex(testSlot)??throw new InvalidOperationException("empty test slot");
                            Creature? aim=bottle.TargetType.ToString() switch{
                                "AnyEnemy"=>combat.Enemies.First(e=>bottle.IsValidTarget(e)),
                                "Self" or "AnyPlayer"=>actor.Creature,
                                _=>null};
                            if(!bottle.IsValidTarget(aim))throw new InvalidOperationException("invalid potion target "+bottle.TargetType);
                            potionBattle=battle;
                            bottle.EnqueueManualUse(aim);
                            }
                            object? pending=null;
                            var menuApi=AccessTools.TypeByName("CoopSolver.NativeAutoMenu");
                            for(int wait=0;wait<500;wait++){
                                await Frame();
                                var visible=AccessTools.Method(menuApi,"Current").Invoke(null,null);
                                if(visible==null){
                                    if(wait>15 && actor.PlayerCombatState!.Phase==PlayerTurnPhase.Play)break;
                                    continue;
                                }
                                if(pending==null || !ReferenceEquals(Read(pending,"Identity"),Read(visible,"Identity"))){
                                    var offer=Invoke(visible,"ReadOffer",actor)!;
                                    var options=((IEnumerable<CardModel>)Read(offer,"Item1")!).ToArray();
                                    int take=Math.Min(options.Length,Math.Min((int)Read(offer,"Item3")!,Math.Max(1,(int)Read(offer,"Item2")!)));
                                    if(Environment.GetEnvironmentVariable("COOP_NATIVE_DUPLICATE")=="1"){
                                        var duplicate=options.GroupBy(x=>(x.Id,x.CurrentUpgradeLevel)).First(g=>g.Count()>1).Last();
                                        options=new[]{duplicate}.Concat(options.Where(x=>!ReferenceEquals(x,duplicate))).ToArray();
                                    }
                                    AccessTools.Field(menuApi,"picks").SetValue(visible,options.Take(take).ToArray());
                                    pending=visible;
                                }
                                Invoke(pending,"Advance");
                            }
                            continue;
                        }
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
                        bool lowCommit=work>0 && pressureFile!=null && File.Exists(pressureFile);
                        if(playable && (work>=target || exhausted || atMemory || lowCommit || stalled || timedOut))
                        {
                            if(nativePlayback?Read(Read(frame,"Plan"),"ResultKind")?.ToString()=="Win"&&Read(frame,"BattleCue")!=null:
                                Invoke(advisor,"PlaybackSelection")!=null)
                            {
                                // Optional deterministic branch test in a resumed solo battle.
                                // By default pause search before sending a non-recommended card.
                                if(Environment.GetEnvironmentVariable("COOP_BATCH_BRANCH_CARD") is {Length:>0} cardId)
                                {
                                    uint targetId=uint.Parse(Setting("BRANCH_TARGET"));
                                    bool running=Environment.GetEnvironmentVariable("COOP_BATCH_BRANCH_RUNNING")=="1";
                                    if(!running)
                                    {
                                        if(Read(advisor,"searchEnabled") is true)
                                            AccessTools.Field(advisorType,"requested").SetValue(advisor,true);
                                        long deadline=Environment.TickCount64+5000;
                                        while(Read(advisor,"searchEnabled") is true && Environment.TickCount64<deadline)await Frame();
                                        if(Read(advisor,"searchEnabled") is not false)throw new TimeoutException("Search did not pause");
                                    }
                                    var card=actor.PlayerCombatState!.Hand.Cards.First(c=>c.Id.Entry==cardId);
                                    var enemy=combat.Enemies.Single(e=>e.CombatId==targetId);
                                    alternativeAccepted=offGuide=false;
                                    long sent=Environment.TickCount64;
                                    RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(new PlayCardAction(card,enemy));
                                    bool found=false;
                                    long firstWin=-1;
                                    bool expect=Setting("BRANCH_EXPECT_WIN")=="1";
                                    long resumedAt=0;
                                    long atResume=-1,latest=-1;
                                    while(Environment.TickCount64-sent<5000)
                                    {
                                        await Frame();
                                        long tick=Environment.TickCount64;
                                        var shown=Read(advisor,"hudFrame");
                                        var live=Read(shown,"Realtime");
                                        if(Read(live,"WorkPending") is true || Read(live,"Visits") is not long branchVisits)continue;
                                        latest=branchVisits;
                                        bool won=Read(live,"Outcome") is "胜" && Read(shown,"Plan")!=null &&
                                            Read(shown,"RouteDiverged") is false;
                                        if(resumedAt==0)
                                        {
                                            if(!Equals(Read(advisor,"searchEnabled"),running))throw new Exception("Unexpected search state");
                                            if(offGuide && alternativeAccepted && won && !found)
                                            {
                                                found=true;firstWin=tick-sent;
                                                Log(running?"branch-active":"branch-before-resume",new {cardId,targetId,firstWin,branchVisits,rate=Read(live,"Rate"),
                                                    loss=Read((Read(live,"Party") as Array)?.Cast<object>().FirstOrDefault(),"ToEnd")});
                                            }
                                            if(tick-sent<1800)continue;
                                            if(!offGuide || found!=expect || (!expect && won) || (!running && !Equals(Read(live,"Rate"),0L)))
                                                throw new Exception($"Branch mismatch: offGuide={offGuide}, found={found}, won={won}");
                                            atResume=latest;resumedAt=tick;
                                            if(running)continue;
                                            AccessTools.Field(advisorType,"requested").SetValue(advisor,true);
                                        }
                                        else if(tick-resumedAt>=1800 && latest>atResume && won)break;
                                    }
                                    if(resumedAt==0 || latest<=atResume || Read(Read(Read(advisor,"hudFrame"),"Realtime"),"Outcome") is not "胜")
                                        throw new Exception("No winning continuation after resume");
                                    Log("run-end",new {outcome="branch",completed=1,failed,errors,offGuide,found,firstWin,atResume,latest});
                                    break;
                                }
                                Invoke(advisor,"TogglePlayback");
                                var started=Read(advisor,"playback");
                                attempted=started!=null;
                                if(nativePlayback&&attempted&&Read(started,"Native")==null)
                                    throw new InvalidOperationException("Expected native playback, got ordinary solver");
                                if(nativePlayback&&attempted)Log("native-playback",new {
                                    hp=actor.Creature.CurrentHp,loss=Read(Read(frame,"Plan"),"TeamLoss"),work});
                                if(attempted)
                                {
                                    phase=2;lastPlaybackActivity=now;
                                    checkedWork=null;
                                    if(pausePlayback && Read(advisor,"searchEnabled") is true)
                                        AccessTools.Field(advisorType,"requested").SetValue(advisor,true);
                                    lastAction=RunManager.Instance.ActionQueueSet.NextActionId;
                                    Log("playback-start",new {work,target,exhausted,atMemory,lowCommit,stalled,timedOut});
                                    if(work<target && !exhausted && !atMemory && (stalled || timedOut))
                                    {
                                        System.Threading.Interlocked.Increment(ref errors);
                                        Log("search-stalled",new {work,target,secondsWithoutProgress=(now-lastProgress)/1000});
                                    }
                                }
                            }
                        }
                        // The published choice is consumed as soon as the menu is bound.
                        // Allow the real hand selector to complete before judging an empty result.
                        bool emptyOpening=openingMenu==null && verified==null && now-lastProgress>2000 &&
                            Read(choiceProbe,"Finished") is true && Read(choiceProbe,"Recommendation")==null;
                        if(!attempted && (playable && (timedOut || stalled) ||
                            !playable && (emptyOpening || now-lastProgress>105000)))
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
                    if(switchTest && attempted && !CombatManager.Instance.IsOverOrEnding)
                    {
                        if(resumeAfter==0 && combat.RoundNumber>switchedRound &&
                            Read(advisor,"playback") is {} auto && (Read(auto,"Pending") is PlayCardAction ||
                             Read(auto,"Pending")==null && Read(Read(auto,"Line"),"Index") is int done && done>0) &&
                            Read(auto,"Choices") is ICollection {Count:0} && Read(auto,"Menu")==null)
                        {
                            switchedRound=combat.RoundNumber;
                            Invoke(advisor,"TogglePlayback");
                            resumeAfter=now+300;
                            manualSent=false;
                            Log("switch-off",new {round=switchedRound,loss=Read(Read(frame,"Plan"),"TeamLoss")});
                        }
                        if(resumeAfter>0)
                        {
                            if(now>=resumeAfter && RunManager.Instance.ActionQueueSet.IsEmpty &&
                                RunManager.Instance.ActionExecutor.CurrentlyRunningAction==null &&
                                Read(frame,"LiveSettling") is false && Invoke(advisor,"PlaybackSelection") is {} candidate)
                            {
                                var first=(Read(Read(candidate,"Seed"),"Steps") as IEnumerable)?.Cast<object>().FirstOrDefault();
                                if(!manualSent && first!=null && Read(first,"Id") is string id && id!="end" &&
                                    Read(first,"Slot") is int slot && slot<0 && Read(first,"Menus") is null or ICollection {Count:0})
                                {
                                    var key=AccessTools.Method("CoopBots.Kernel.KernelSession:LiveCardStateKey");
                                    var card=actor.PlayerCombatState!.Hand.Cards.Where(c=>c.Id.Entry==id &&
                                        Equals(key.Invoke(null,[c]),Read(first,"Key"))).Skip((int)Read(first,"Occurrence")!).First();
                                    var enemy=combat.Creatures.FirstOrDefault(c=>c.CombatId!=null && Equals(c.CombatId,Read(first,"Target")));
                                    RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(new PlayCardAction(card,enemy));
                                    manualSent=true;resumeAfter=now+300;
                                    Log("manual-follow",new {round=switchedRound,id});
                                }
                                else
                                {
                                    Invoke(advisor,"TogglePlayback");
                                    if(Read(advisor,"playback")!=null)
                                    {
                                        resumeAfter=0;
                                        Log("switch-on",new {round=switchedRound,loss=Read(Read(frame,"Plan"),"TeamLoss")});
                                    }
                                }
                            }
                            if(resumeAfter>0 && now-resumeAfter<15000){await Frame();continue;}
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
