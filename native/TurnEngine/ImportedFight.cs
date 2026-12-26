using System.Collections;
using System.Reflection;
using System.Text.Json;
using System.Runtime.CompilerServices;

sealed class ImportedFight(Assembly game,Assembly harmony)
{
    const BindingFlags All=BindingFlags.NonPublic|BindingFlags.Public|BindingFlags.Instance|BindingFlags.Static;
    Type T(string n)=>game.GetType("MegaCrit.Sts2.Core."+n,true);
    internal static readonly bool Fast=true;
    static readonly Dictionary<(Type,string),PropertyInfo> getters=new();
    static object Get(object o,string n){
        var t=o.GetType();
        if(!Fast)return t.GetProperty(n,All).GetValue(o);
        if(!getters.TryGetValue((t,n),out var p))getters.Add((t,n),p=t.GetProperty(n,All));
        return p.GetValue(o);
    }
    // Only cache unambiguous, instance-only calls of a fixed arity.
    static readonly Dictionary<(Type,string,int),MethodInfo> methods=new();
    static object[] Items(object o,string n)=>((IEnumerable)Get(o,n)).Cast<object>().ToArray();
    static object Invoke(Type t,object owner,string name,params object[] args){
        if(!Fast || owner==null || !methods.TryGetValue((t,name,args.Length),out var m)){
            m=t.GetMethods(All).Where(m=>m.Name==name&&!m.IsGenericMethod&&m.IsStatic==(owner==null)).Single(m=>m.GetParameters().Length==args.Length&&m.GetParameters().Select((p,i)=>args[i]==null||p.ParameterType.IsInstanceOfType(args[i])).All(x=>x));
            if(Fast && owner!=null && t.GetMethods(All).Count(x=>x.Name==name&&!x.IsGenericMethod&&!x.IsStatic&&x.GetParameters().Length==args.Length)==1)
                methods[(t,name,args.Length)]=m;
        }
        var result=m.Invoke(owner,args);
        if(result is Task task){
            while(!task.IsCompleted && LiveTrace.Pump?.Invoke()==true){}
            task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        }
        return result;
    }
    object Static(string t,string name,params object[] args)=>Invoke(T(t),null,name,args);
    static object Do(object o,string name,params object[] args)=>Invoke(o.GetType(),o,name,args);
    // Search evaluates pre-reward states and rewinds them. Live verification
    // instead runs the game's full end sequence with storage disabled.
    public static bool StopAfterCombat(ref Task __result){
        __result=Task.CompletedTask;
        return false;
    }
    // Let the game prepare its turn state. The caller owns the first draw
    // so a choice during that draw can be rewound like any other move.
    sealed class FirstDraw : Exception {}
    static bool preparing;
    public static bool BeforeDraw(ref Task __result){
        if(!preparing)return true;
        __result=Task.FromException(new FirstDraw());
        return false;
    }
    void OfflineHooks(bool live,bool omitSkin){
        var ht=harmony.GetType("HarmonyLib.Harmony");
        var h=Activator.CreateInstance(ht,"offline.import");
        var patch=ht.GetMethods().Single(m=>m.Name=="Patch"&&m.GetParameters()[0].ParameterType==typeof(MethodBase));
        var init=new object[patch.GetParameters().Length];
        init[0]=T("Runs.RunManager").GetMethod("InitializeNewRun",All);
        init[1]=Activator.CreateInstance(harmony.GetType("HarmonyLib.HarmonyMethod"),typeof(NativeBatch).GetMethod("Skip"));
        patch.Invoke(h,init);
        void Block(string type,string name){
            var method=game.GetTypes().Single(t=>t.Name==type).GetMethods(All).Single(m=>m.Name==name);
            init[0]=method;
            var prefix=method.ReturnType==typeof(void)?"Skip":method.ReturnType==typeof(Task)?"Done":throw new NotSupportedException(method.ToString());
            init[1]=Activator.CreateInstance(harmony.GetType("HarmonyLib.HarmonyMethod"),typeof(NativeBatch).GetMethod(prefix));
            patch.Invoke(h,init);
        }
        Block("RunManager","WriteReplay");
        Block("SaveManager","SaveRun");
        Block("SaveManager","SaveProgressFile");
        Block("CombatManager","AfterCombatRoomLoaded");
        Block("PreloadManager","LoadRoomCombatAssets");
        init[0]=T("Combat.CombatManager").GetMethods(All).Single(m=>m.Name=="StartTurn"&&m.GetParameters().Length==2);
        init[1]=Activator.CreateInstance(harmony.GetType("HarmonyLib.HarmonyMethod"),typeof(ImportedFight).GetMethod(nameof(BeforeDraw)));
        patch.Invoke(h,init);
        if(!omitSkin)NativeEffects.ScanVisual(game,true);
        init[0]=T("Combat.CombatManager").GetMethods(All).Single(m=>m.Name=="AfterCreatureAdded"&&m.GetParameters().Length==2);
        init[1]=Activator.CreateInstance(harmony.GetType("HarmonyLib.HarmonyMethod"),typeof(NativeEffects).GetMethod(nameof(NativeEffects.OnSpawn)));
        patch.Invoke(h,init);
        if(!live){
            var finish=T("Combat.CombatManager").GetMethods(All).Single(m=>m.Name=="EndCombatInternal"&&m.GetParameters().Length==1);
            if(finish.ReturnType!=typeof(Task))throw new NotSupportedException(finish.ToString());
            init[0]=finish;
            init[1]=Activator.CreateInstance(harmony.GetType("HarmonyLib.HarmonyMethod"),typeof(ImportedFight).GetMethod(nameof(StopAfterCombat)));
            patch.Invoke(h,init);
        }
        foreach(var (name,prefix,parameters) in new[]{("GetFormattedText","Text",Type.EmptyTypes),("Exists","PromptExists",new[]{typeof(string),typeof(string)})}){
            var a=new object[patch.GetParameters().Length];
            a[0]=T("Localization.LocString").GetMethod(name,All,null,parameters,null);
            a[1]=Activator.CreateInstance(harmony.GetType("HarmonyLib.HarmonyMethod"),typeof(Headless).GetMethod(prefix));
            patch.Invoke(h,a);
        }
    }
    bool initialized;
    public void Run(string encounter){


        if(!initialized){
        OfflineHooks(false,false);
        Static("Multiplayer.Serialization.ModelIdSerializationCache","Init");
        Static("Models.ModelDb","InitIds");initialized=true;}
        object saved;
        saved=JsonSerializer.Deserialize(Preview.Save,T("Saves.SerializableRun"),(JsonSerializerOptions)Static("Saves.JsonSerializationUtility","get_Options"));
        var run=Static("Runs.RunState","FromSerializable",saved);
        var players=Items(run,"Players");

        Static("Context.LocalContext","set_NetId",Get(players[0],"NetId"));
        var rm=Static("Runs.RunManager","get_Instance");
        Do(rm,"SetUpTest",run,RuntimeHelpers.GetUninitializedObject(T("Multiplayer.NetSingleplayerGameService")),false,false);
        Do(rm,"InitializeSavedRun",saved);
        Do(rm,"GenerateMap");
        Do(rm,"EnterMapCoordInternal",Get(run,"CurrentMapCoord"),null,false);
        var room=Get(run,"CurrentRoom");
        if(!T("Rooms.CombatRoom").IsInstanceOfType(room))throw new NotSupportedException($"map entered {room}, expected {encounter}");
        var state=Get(room,"CombatState");
        var point=Get(Get(run,"CurrentMapPointHistoryEntry"),"MapPointType").ToString();

        {
            var header=JsonSerializer.Deserialize<JsonElement>(Preview.Header);
            if(header.TryGetProperty("point",out var expected)&&expected.GetString() is string name&&name!=point)
                throw new Exception($"game entered {point}, expected {name}");
        }
        var observed=Get(Get(Get(room,"Encounter"),"Id"),"Entry").ToString();
        if(observed!=encounter)throw new Exception($"game generated {observed}, expected {encounter}");

        var manager=Static("Combat.CombatManager","get_Instance");
        var turn=manager.GetType().GetField("_turnState",All).GetValue(manager);
        preparing=true;
        try{
            Do(manager,"StartCombatInternal",turn);
            throw new Exception("game did not reach first draw");
        }catch(FirstDraw){}finally{preparing=false;}
        var opening=new[]{true};
        var extraTurns=new int[1];

        var selector=(BranchSelector)DispatchProxy.Create(T("TestSupport.ICardSelector"),typeof(BranchSelector));
        int actingSeat=0;
        selector.ResolveSeat=cards=>{
            // A menu may address a teammate's pile. Never infer the seat
            // from card identity or the order of players in the UI.
            int seat=-1;
            foreach(var card in cards){
                int owner=Array.IndexOf(players,Get(card,"Owner"));
                if(owner<0)continue;
                if(seat>=0 && seat!=owner)return actingSeat;
                seat=owner;
            }
            return seat>=0?seat:actingSeat;
        };
        object active=selector;
        using var installation=(IDisposable)(game.GetType("MegaCrit.Sts2.Core.CardSelection.CardSelectorStack")!=null
            ?Static("CardSelection.CardSelectorStack","SetTestSelector",active)
            // A relic or teammate can ask a different player to choose.
            // The isolated simulator must serve every seat.
            :Static("Commands.CardSelectCmd","UseSelector",active,false));
        var ctx=Activator.CreateInstance(T("GameActions.Multiplayer.BlockingPlayerChoiceContext"));
        // CardSelectCmd can undo another player's End Turn during a card or
        // potion effect. Use the same set it mutates, including on rollback.
        var ready=Get(turn,"PlayersReadyToEndTurn");
        bool Ready(int seat)=>(bool)Do(ready,"Contains",players[seat]);
        object Body(object player)=>Get(player,"Creature");
        object Pc(object player)=>Get(player,"PlayerCombatState");
        object[] Hand(int seat)=>Items(Get(Pc(players[seat]),"Hand"),"Cards");
        object[] Enemies()=>Items(state,"Enemies");
        int Hp(object entity)=>(int)Get(entity,"CurrentHp");
        int Round()=>(int)Get(state,"RoundNumber");
        int RouteTurn()=>Round()+extraTurns[0];
        // The game can keep a fight alive at zero enemy HP (revivals),
        // or end it with surviving minions. Respect the combat hooks.
        int End()=>players.All(p=>Hp(Body(p))<=0)||Get(turn,"PendingLoss")!=null
            ? -1 : (bool)Get(manager,"IsEnding") ? 1 : 0;
        object Target(int index)=>index<0?null:index<players.Length?Body(players[index]):Enemies()[index-players.Length];
        OriginalSearch.Move[] Moves(){
            if(opening[0])return [new(-2,"StartTurn")];
            var actions=new List<OriginalSearch.Move>();
            for(int seat=0;seat<players.Length;seat++){
                if(Ready(seat)||Hp(Body(players[seat]))<=0)continue;
                var hand=Hand(seat);
                for(int i=0;i<hand.Length;i++){
                    var card=hand[i];
                    IEnumerable<int> targets=Get(card,"TargetType").ToString() switch{
                        "AnyEnemy"=>Enumerable.Range(players.Length,Enemies().Length),
                        "AnyAlly" or "AnyPlayer"=>Enumerable.Range(0,players.Length),
                        "None" or "Self" or "AllEnemies" or "AllAllies" or "RandomEnemy"=>new[]{-1},
                        var other=>throw new NotSupportedException(other)};
                    foreach(int j in targets)
                        if((bool)Do(card,"CanPlayTargeting",Target(j)))actions.Add(new(i,card.GetType().Name,seat,j));
                }
                var slots=Items(players[seat],"PotionSlots");
                for(int i=0;i<slots.Length;i++){
                    var potion=slots[i];
                    if(potion==null||Get(potion,"Usage").ToString() is not ("CombatOnly" or "AnyTime")||(bool)Get(potion,"IsQueued"))continue;
                    IEnumerable<int> targets=Get(potion,"TargetType").ToString() switch{
                        "AnyEnemy"=>Enumerable.Range(players.Length,Enemies().Length),
                        "Self"=>new[]{seat},
                        "AnyPlayer" or "AnyAlly"=>Enumerable.Range(0,players.Length),
                        "None" or "AllEnemies" or "AllAllies" or "RandomEnemy"=>new[]{-1},
                        _=>Array.Empty<int>()};
                    foreach(int j in targets)
                        if((bool)Do(potion,"IsValidTarget",Target(j)))actions.Add(new(-3-i,potion.GetType().Name,seat,j));
                }
                actions.Add(new(-1,"EndTurn",seat));
            }
            return actions.ToArray();
        }
        void AsSeat(int seat,Action runAction){
            int prior=actingSeat;
            if(prior==seat){runAction();return;}
            Static("Context.LocalContext","set_NetId",Get(players[seat],"NetId"));
            actingSeat=seat;
            try{runAction();}
            finally{
                actingSeat=prior;
                Static("Context.LocalContext","set_NetId",Get(players[prior],"NetId"));
            }
        }
        void Step(OriginalSearch.Move move)=>AsSeat(move.Seat,()=>Execute(move));
        void Execute(OriginalSearch.Move move){
            if(move.Slot==-2){Do(manager,"StartTurn",turn,null);opening[0]=false;return;}
            if(move.Slot<=-3){
                var player=players[move.Seat];
                var potion=Do(player,"GetPotionAtSlotIndex",-3-move.Slot);
                if(potion?.GetType().Name!=move.Name)throw new Exception("wrong potion "+move);
                var target=Target(move.Target);
                if(target==null && Get(potion,"TargetType").ToString() is "Self" or "AnyPlayer")target=Body(player);
                if(!(bool)Do(potion,"IsValidTarget",target))throw new Exception("invalid potion target "+move);
                Do(potion,"OnUseWrapper",ctx,target);
                return;
            }
            if(move.Slot>=0){
                var c=Hand(move.Seat)[move.Slot];
                var target=Target(move.Target);
                var (energy,stars)=BoardCheckpoint.Paid((Task<(int,int)>)Do(c,"SpendResources"));
                var cost=Activator.CreateInstance(T("Entities.Cards.ResourceInfo"));
                Do(cost,"set_EnergyValue",energy);Do(cost,"set_EnergySpent",energy);
                Do(cost,"set_StarValue",stars);Do(cost,"set_StarsSpent",stars);
                Do(c,"OnPlayWrapper",ctx,target,false,cost,false);
                return;
            }
            Do(ready,"Add",players[move.Seat]);
            if(players.Where((p,i)=>!Ready(i)&&Hp(Body(p))>0).Any())return;
            var round=Round();
            Do(manager,"EndPlayerTurnPhaseOneInternal",turn);
            if(End()!=0)return;
            Do(manager,"EndPlayerTurnPhaseTwoInternal",turn);
            if(End()!=0)return;
            Do(manager,"SwitchFromPlayerToEnemySide",turn);
            var participants=Items(turn,"PlayersTakingExtraTurn");
            bool extra=participants.Length>0;
            if(extra)extraTurns[0]++;
            if(Get(state,"CurrentSide").ToString()=="Enemy")Do(manager,"StartTurn",turn,null);
            if(End()!=0)return;
            Do(manager,"StartTurn",turn,null);
            if(End()==0 && (Round()!=(extra?round:round+1)||Get(state,"CurrentSide").ToString()!="Player"))
                throw new Exception($"turn drift {round}->{Round()} side={Get(state,"CurrentSide")} extra={Items(turn,"PlayersTakingExtraTurn").Length} hp={string.Join(",",players.Select(p=>Hp(Body(p))))} enemies={string.Join(",",Enemies().Select(Hp))}");
            // The headless turn omits network SetReadyToEndTurn callbacks.
            // Mirror the game's automatic passes without inventing player moves.
            if(extra && End()==0)
                for(int i=0;i<players.Length;i++)
                    if(!participants.Contains(players[i])&&!Ready(i))Do(ready,"Add",players[i]);
        }
        string[] piles=["Hand","DrawPile","DiscardPile","ExhaustPile","PlayPile"];
        object[] Zone(object player,string pile)=>Items(Get(Pc(player),pile),"Cards");
        var initial=players.SelectMany(p=>piles.SelectMany(z=>Zone(p,z))).Select((x,i)=>(x,i)).ToDictionary(z=>z.x,z=>z.i,ReferenceEqualityComparer.Instance);
        BoardCheckpoint Save()=>new(state,run,manager,rm,ctx,ready,opening,extraTurns,null);
        var rng=Save();
        // Keep identical separators and physical card indices for replay and tree lookup.
        var text=new System.Text.StringBuilder(2048);
        string View(){
            var enemies=Enemies();
            text.Clear().Append(Round()).Append(':').Append(RouteTurn()).Append(':').Append(opening[0]).Append(':');
            for(int i=0;i<players.Length;i++){
                if(i!=0)text.Append(',');
                text.Append(Hp(Body(players[i])));
            }
            text.Append('/');
            for(int i=0;i<enemies.Length;i++){
                if(i!=0)text.Append(',');
                text.Append(Hp(enemies[i]));
            }
            for(int i=0;i<players.Length;i++){
                var p=players[i];var pc=Pc(p);
                text.Append('|').Append(NativeBatch.Unit(Body(p))).Append(':').Append(Get(pc,"Energy"))
                    .Append(':').Append(Get(pc,"Stars")).Append(':').Append(Ready(i)).Append(':');
                for(int j=0;j<piles.Length;j++){
                    if(j!=0)text.Append('/');
                    bool first=true;
                    foreach(var c in (IEnumerable)Get(Get(pc,piles[j]),"Cards")){
                        if(!first)text.Append(',');
                        first=false;
                        text.Append(c.GetType().Name).Append('@').Append(Get(c,"CurrentUpgradeLevel"))
                            .Append('#').Append(initial.GetValueOrDefault(c,-1));
                    }
                }
            }
            text.Append('|');
            for(int i=0;i<enemies.Length;i++){
                if(i!=0)text.Append(',');
                text.Append(Get(enemies[i],"Monster").GetType().Name).Append(':').Append(NativeBatch.Unit(enemies[i]));
            }
            return text.Append('|').Append(rng.RandomStamp()).ToString();
        }
        {
            {
                var planner=new FightPlanner();
                var bodies=players.Select(Body).ToArray();
                int[] Health()=>bodies.Select(Hp).ToArray();
                bool plannedSetup=false;
                void Plan(int i,OriginalSearch.Move selected=null){
                    if(opening[0]){
                        plannedSetup=true;
                        planner.Record(new int[players.Length],0,false);
                    }
                    planner.Run(i,selector,Save,View,Step,Moves,End,RouteTurn,
                        ()=>NativeFields.Read(state,true),
                        Health,()=>Enemies().Sum(Hp),
                        seat=>(int)Get(Pc(players[seat]),"Energy"),()=>bodies.Sum(b=>(int)Get(b,"Block")),
                        m=>m.Slot>=0?Hand(m.Seat)[m.Slot]:m.Slot<=-3?Do(players[m.Seat],"GetPotionAtSlotIndex",-3-m.Slot):null,
                        n=>Target(n),()=>Items(Get(manager,"History"),"Entries"),bodies,Get,selected);
                }
                if(players.Length is <1 or >4)throw new NotSupportedException("invalid party size");
                try{
                    var batch=new List<OriginalSearch.Move>();
                    void ApplyLive(OriginalSearch.Move move){
                        int previous=selector.Group;
                        selector.Group=batch.Count;
                        batch.Add(move);selector.Answers.Add(new());
                        try{Step(move);}finally{selector.Group=previous;}
                    }
                    // Never substitute a serialized order for the real state. Test it
                    // on the pre-action checkpoint and restore the settled live state.
                    bool TrySerial(BoardCheckpoint basis){
                        var result=Save();
                        string settled=View()+JsonSerializer.Serialize(NativeFields.Read(state));
                        var answer=selector.Live;
                        var edges=new List<OriginalSearch.Edge>();
                        try{
                            selector.Live=null;
                            basis.Restore();
                            for(int i=0;i<batch.Count;i++){
                                var m=batch[i];
                                if(!Moves().Contains(m))return false;
                                var picks=selector.Answers[i].ToArray();
                                selector.Begin(picks);
                                Step(m);
                                if(selector.Used!=picks.Length)return false;
                                edges.Add(new(m,picks,View(),0));
                            }
                            if(View()+JsonSerializer.Serialize(NativeFields.Read(state))!=settled)return false;
                        }catch(Exception ex)when(ex.GetBaseException() is BranchSelector.Pending or InvalidOperationException){
                            return false;
                        }finally{
                            selector.Live=answer;
                            result.Restore();
                            if(result.Diff(true).Count!=0||View()+JsonSerializer.Serialize(NativeFields.Read(state))!=settled)
                                throw new InvalidDataException("overlap restore drift");
                        }
                        foreach(var edge in edges)planner.Advance(edge.Action,edge.Picks,edge.After);
                        planner.ConsumeGroup(edges.Count);
                        return true;
                    }
                    void Overlap(OriginalSearch.Move a){

                        // Each simultaneous action has its own stack of resolving models.
                        var parent=ctx;
                        ctx=Activator.CreateInstance(T("GameActions.Multiplayer.BlockingPlayerChoiceContext"));
                        try{ApplyLive(a);}finally{ctx=parent;}
                        // The enclosing history range already includes this damage.
                        if(a.Slot<=-3)planner.Record(new int[players.Length],a.Seat,true);
                    }
                    void Actual(OriginalSearch.Move a){
                        batch.Clear();selector.Answers.Clear();
                        var basis=players.Length>1&&a.Slot!=-2?Save():null;
                        var history=Get(manager,"History");
                        int start=Items(history,"Entries").Length;
                        var previous=Health();
                        var trace=Preview.Trace;
                        var priorFoes=trace==null?null:Enemies().Select(Hp).ToArray();
                        ApplyLive(a);
                        if(trace!=null){
                            var foes=Enemies().Select(Hp).ToArray();
                            int outcome=End();
                            if(outcome!=0||a.Slot==-1||foes.All(h=>h<=0))
                                trace("route-boundary "+JsonSerializer.Serialize(new {
                                    move=a.Name,seat=a.Seat,turn=RouteTurn(),round=Round(),
                                    priorFoes,foes,outcome,ready=Enumerable.Range(0,players.Length).Where(Ready).ToArray(),
                                    extra=Items(turn,"PlayersTakingExtraTurn").Select(p=>Array.IndexOf(players,p)).ToArray()
                                }));
                        }
                        var (_,losses)=FightPlanner.Measure(Items(history,"Entries").Skip(start),bodies,previous,Health(),Get);
                        planner.Record(losses,a.Seat,a.Slot<=-3);
                        if(batch.Count>1){
                            bool matched=basis!=null&&End()==0&&TrySerial(basis);
                            Preview.Trace?.Invoke($"overlap steps={batch.Count} matched={matched}");
                            if(!matched)planner.Interleaved();
                        }
                        else if((a.Slot!=-2||plannedSetup)&&End()==0)planner.Advance(a,selector.Prefix,View());
                    }
                    LiveTrace.Run(encounter,state,selector,players.Length,(seat,zone)=>Zone(players[seat],zone),Moves,Actual,Overlap,AsSeat,End,i=>Plan(i),Plan);
                }finally{
                    selector.Live=null;
                    Do(rm,"CleanUp",false);
                }
            }
        }
    }
}
