using System;
using System.Collections.Generic;
using System.Linq;
using CoopBots.Kernel;

namespace CoopSolver;

internal sealed record HudSeat(ulong Id,string Name,string Role,int? ThisTurn,int? ToEnd,bool DiesThisTurn,bool DiesAtEnd,int? Potions,int? Hp=null,string? Color=null,int RevivedHp=0,int Recovered=0);
internal enum TurnKillEffect { None, Orb, Poison, Doom }
internal sealed record HudKill(int Step,string Name,bool IsTarget,ulong? CreditedSeat=null,TurnKillEffect Effect=TurnKillEffect.None,
    uint? EnemyId=null,HudTarget? Target=null)
{
    internal HudTargetLabel? Label(HudPlan? plan,IReadOnlyDictionary<uint,HudTargetLabel>? names=null)=>
        EnemyId is uint id && names?.TryGetValue(id,out var live)==true?live:HudTargetLabel.For(Target,Name,plan);
    internal string Caption(HudPlan? plan,IReadOnlyDictionary<uint,HudTargetLabel>? names=null)=>
        Label(plan,names)?.Text()??"";
}
internal sealed record HudRoundHp(int Round,int[] Loss,int[] EndHp,int[]? Damage=null,Dictionary<int,int>? CardDamage=null,int? EnemyHp=null,Dictionary<int,int>? EnergyAfter=null,Dictionary<int,int[]>? StepDamage=null,Dictionary<int,string>? DamageNotes=null,Dictionary<int,int>? UnassignedDamage=null,Dictionary<int,int[]>? EndLoss=null,Dictionary<int,Revival[]>? Revives=null,int[]? Recovered=null,int[]? Potions=null,bool IncludesBlockDamage=false)
{
    internal Dictionary<int,int> DamageByAction((int Step,int Seat,bool End)[] moves)
    {
        var damage=new Dictionary<int,int>();
        if(!IncludesBlockDamage)return damage;
        if(StepDamage==null)
        {
            if(CardDamage!=null)
                foreach(var move in moves)if(CardDamage.TryGetValue(move.Step,out int amount))damage[move.Step]=amount;
            return damage;
        }

        foreach(var (step,_,end) in moves)
        {
            if(!StepDamage.TryGetValue(step,out var credited))continue;
            if(!end)
            {


                damage[step]=credited.Sum();
                continue;
            }
            for(int i=0;i<credited.Length;i++)
                if(credited[i]>0)
                {
                    int own=EndStep(moves,i,step)??SettlementStep(i);
                    damage[own]=damage.GetValueOrDefault(own)+credited[i];
                }
        }
        return damage;
    }

    internal Dictionary<int,int>? LossByAction((int Step,int Seat,bool End)[] moves)
    {
        if(EndLoss==null)return null;
        var result=new Dictionary<int,int>();
        foreach(var (settlement,losses) in EndLoss)
            for(int seat=0;seat<losses.Length;seat++)
                if(losses[seat]!=0)
                {
                    int step=EndStep(moves,seat,settlement)??SettlementStep(seat);
                    result[step]=result.GetValueOrDefault(step)+losses[seat];
                }
        return result;
    }



    internal static int SettlementStep(int seat)=>-2-seat;

    private static int? EndStep((int Step,int Seat,bool End)[] moves,int seat,int settlement)
    {
        int? first=null,latest=null;
        foreach(var move in moves)
        {
            if(!move.End || move.Seat!=seat)continue;
            first??=move.Step;
            if(move.Step<=settlement)latest=move.Step;
        }
        return latest??first;
    }

    internal static HudKill[] PlaceEndKills(HudKill[] kills,HudSeat[] party,(int Step,int Seat,bool End)[] moves)
    {
        var result=new List<HudKill>(kills.Length);
        foreach(var kill in kills)
        {
            if(kill.CreditedSeat is not ulong player || !moves.Any(m=>m.Step==kill.Step && m.End))
            {result.Add(kill);continue;}
            int seat=Array.FindIndex(party,s=>s.Id==player);
            if(seat>=0)result.Add(kill with {Step=EndStep(moves,seat,kill.Step)??SettlementStep(seat)});
        }
        return result.ToArray();
    }
}
internal sealed record HudPlan(int Start,int End,HudSeat[] Party,string Steps,string Result,string Risks,HudKill[]? Kills=null,HudRoundHp[]? Rounds=null,int? EndEnemyHp=null,int? TeamLoss=null,HudTerm[]? Terms=null,string? Language=null,GoalResult? Goal=null,Dictionary<int,uint>? EnemyTargets=null,
    HudMove[]? Moves=null,HudOutcome? ResultKind=null)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public GoalResult? BattleGoal {get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public HudSeat[]? BattleParty {get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool VerifiedPrefix {get;init;}
    [System.Text.Json.Serialization.JsonIgnore]
    internal string Outcome
    {
        get
        {
            if(ResultKind is {} result)return result switch {HudOutcome.Win=>"胜",HudOutcome.Loss=>"败",_=>""};
            string title=Steps.Split('\n',2)[0];
            return title.Contains("胜利")?"胜":title.Contains("倒下")?"败":"";
        }
    }
}
internal sealed record HudBest(long Visits,long? Pv,long Rate,int Round,int? End,HudSeat[] Party,string Outcome,string? Discovered=null,bool Checking=false,bool Exhausted=false,bool MinimumLossProven=false,int? ProofPercent=null,bool MemoryWaiting=false,int ProofDone=0,int ProofTotal=0,bool ProofBlocked=false,double? ProofCoverage=null,long LossRevision=0,PotionCost[]? Options=null,string? PotionKey=null,GoalResult? Goal=null,bool ZeroLossProven=false)
{
    public bool HpLossProven {get;init;}
    internal int AnyPotionLossFloor {get;init;}
    internal int NoPotionLossFloor {get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool LossIncreased {get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool WorkPending {get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public double NativeRate {get;init;}
    internal bool GoalPending=>End==null && PotionKey==null && Options is [{ManualOnly:true},..];
    internal HudBest ForExecutingPlan(HudPlan plan)=>WithoutRoute() with {
        Party=plan.BattleParty??plan.Party,End=plan.End,Outcome=plan.Outcome,Goal=plan.BattleGoal??plan.Goal,
        PotionKey=null,Exhausted=false,ProofDone=0,ProofTotal=0
    };
    internal HudBest WithoutRoute()=>this with {
        Party=System.Array.Empty<HudSeat>(),End=null,Outcome="",Discovered=null,Options=null,Pv=null,Goal=null,
        MinimumLossProven=false,ZeroLossProven=false,HpLossProven=false,AnyPotionLossFloor=0,NoPotionLossFloor=0,
        ProofPercent=null,ProofCoverage=null,ProofBlocked=false
    };
}
internal enum LiveRouteHold { None, Settling, Unverified, WaitingForHost, WaitingForPayload }
internal enum ChoiceAdvice { Unknown, Evaluating, Unavailable, NoRecommendation }

internal sealed record HudFrame(long Visits,long? Pv,int Round,string State,string Choice,bool Live,bool Running,HudPlan? Plan,bool Hidden=false,long Rate=0,int? ViewPercent=null,HudBest? Opening=null,HudBest? Realtime=null,int? OpeningShare=null,string? PauseReason=null,bool MemoryWaiting=false,long? TreeBytes=null,string? SearchError=null,string[]? Warnings=null,HudRoundGraph[]? Graphs=null,int ReadyRound=0,ulong[]? ReadyEnds=null,HudSearchHistory? History=null,bool RouteDiverged=false,long LiveHistoryRevision=0,HudExecuted? Executed=null,bool LiveSettling=false,HudSharedPhase Phase=HudSharedPhase.Unknown,HudPotionMenu? PotionMenu=null,
    string? LiveBoard=null,LiveRouteHold LiveHold=LiveRouteHold.None,ChoiceAdvice ChoiceStatus=ChoiceAdvice.Unknown,
    bool MemoryBlocked=false,
    [property:System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    bool OpeningChoiceRoute=false,
    [property:System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    bool TurnOpeningRoute=false,
    [property:System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    HudBattleCue? BattleCue=null,
    [property:System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    bool EarlyEndDeparture=false,
    HudRecordedDeviation[]? BattleDeviations=null,
    [property:System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    bool SerialPartyMoves=false)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool NativeSearch {get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? OpeningReceipt {get;init;}
    internal bool CanCarryRoute=>Live && !Hidden && !RouteDiverged && !OpeningChoiceRoute && LiveHold!=LiveRouteHold.Unverified &&
        State is not ("主机已关闭广播" or "等待房主共享" or "共享路线过大");

    [System.Text.Json.Serialization.JsonIgnore]
    internal HudFrame? CarriedRoutes {get;init;}

    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public long? LiveChartVisits {get;init;}

    internal bool NeedsRouteGraph(int round)=>Plan==null ||
        Graphs?.FirstOrDefault(report=>report.Round==round) is null or {GraphOmitted:true}
            or {Graph:null,Error:null,OriginalOrderVerified:false};

    internal bool HasPendingChoice(ulong chooser)
    {
        if(Plan is not {} plan || Executed is not {PendingChoiceSteps:{Length:>0} steps} progress)return false;
        var graph=Graphs?.FirstOrDefault(report=>report.Round==progress.Round)?.Graph;
        return steps.Any(step=>(graph?.Actions.FirstOrDefault(action=>action.Step==step)?.Move??
            (plan.Start==progress.Round?plan.Moves?.ElementAtOrDefault(step):null))?.InlinePicks()
            .Any(pick=>pick.Seat>0 && pick.Seat<=plan.Party.Length && plan.Party[pick.Seat-1].Id==chooser)==true);
    }

    private static bool HigherLoss(HudSeat[] prior,HudSeat[] current)
    {
        if(prior.Length!=current.Length)return false;
        int delta=0;
        for(int i=0;i<prior.Length;i++)
        {
            if(prior[i].Id!=current[i].Id || prior[i].ToEnd is not int oldLoss ||
                current[i].ToEnd is not int newLoss)return false;
            delta+=oldLoss-newLoss;
        }
        return delta>0;
    }

    internal HudFrame CarryPendingRounds(HudPlan plan,HudGraph graph,HudExecuted? progress,string? board,
        int[] requested,IEnumerable<HudGraph> certificates,ulong[]? readyEnds)
    {
        if(requested.Length==0 || !requested.Any(NeedsRouteGraph))return this;


        if(Live && !LiveSettling && LiveHold==LiveRouteHold.None &&
            Plan is {VerifiedPrefix:false,Outcome:"胜"} selected && !ReferenceEquals(selected,plan) &&
            Realtime is {Outcome:"胜",Checking:false} row &&
            (plan.Outcome=="败" || plan.Outcome=="胜" &&
                Equals(selected.BattleGoal??selected.Goal,plan.BattleGoal??plan.Goal) &&
                HigherLoss(plan.BattleParty??plan.Party,row.Party)))
            return this;



        if(progress==null && LiveHold==LiveRouteHold.None && !LiveSettling &&
            Plan is {VerifiedPrefix:false,Outcome:"胜",Moves:[{Picks:{Length:>0}} head,..]} current &&
            current.Start==Round && plan.Start==Round && !ReferenceEquals(current,plan) &&
            plan.Moves is [var old,..] && head.Seat==old.Seat && head.Kind==old.Kind &&
            head.Target==old.Target && (head.CardStateDigest!=null && head.CardStateDigest==old.CardStateDigest &&
                head.CardOccurrence==old.CardOccurrence || head.IsPotion && head.PotionSlot!=null &&
                head.PotionSlot==old.PotionSlot && head.Potion?.Key==old.Potion?.Key))
            return this;
        var carried=CarryRoute(plan,graph,progress,board,requested,certificates) with
            {ReadyRound=graph.Round,ReadyEnds=readyEnds};
        if(carried.Graphs?.Any(report=>report.Graph!=null && NeedsRouteGraph(report.Round))!=true)return this;
        return requested.All(NeedsRouteGraph)?carried:this with {CarriedRoutes=carried};
    }

    internal HudExecuted? ProgressFor(HudPlan? source,HudExecuted? progress)=>
        source!=null && ReferenceEquals(Plan,source) && progress?.Round==Round?progress:Executed;

    internal HudFrame CarryRoute(HudPlan plan,HudExecuted? progress)=>this with {
        Realtime=Live && Realtime!=null && !ReferenceEquals(Plan,plan) && !plan.VerifiedPrefix &&
            plan.Outcome is "胜" or "败" && Realtime.End!=null
            ?Realtime.ForExecutingPlan(plan):Realtime,
        Plan=plan,Executed=progress,LiveHold=LiveRouteHold.Settling,LiveSettling=true,BattleCue=null
    };

    internal HudFrame CarryRoute(HudPlan plan,HudGraph graph,HudExecuted? progress,string? board,
        IReadOnlyList<int> requested,IEnumerable<HudGraph> certificates)
    {


        var verified=certificates.Prepend(graph).Where(g=>!g.Conservative).DistinctBy(g=>g.Round)
            .ToDictionary(g=>g.Round);
        var reports=requested.Take(2).Select(round=>
        {
            var pending=Graphs?.FirstOrDefault(report=>report.Round==round);
            return new HudRoundGraph(round,verified.GetValueOrDefault(round),pending?.Updating==true,
                Computing:pending?.Computing==true);
        }).ToArray();
        return CarryRoute(plan,progress) with {Graphs=reports,LiveBoard=board,CarriedRoutes=null};
    }

    internal HudFrame HoldLive(LiveRouteHold reason)=>Hidden?this:this with {
        LiveHold=reason, TurnOpeningRoute=false, OpeningChoiceRoute=false, BattleCue=null, Realtime=Realtime?.WithoutRoute(), Plan=Live?null:Plan, Graphs=Live?null:Graphs,
        Pv=Live?null:Pv, Executed=Live?null:Executed
    };

    internal HudFrame ForLocalBoard(int round,string board)
    {
        if(Hidden)return this;
        if(LiveHold==LiveRouteHold.WaitingForPayload)
        {
            if(!Live || Round==round && LiveBoard==board)return this;
        }
        else
        {
            if(Plan==null && PotionMenu==null && Realtime?.End==null && ChoiceStatus==ChoiceAdvice.Unknown && !RouteDiverged)return this;
            if(Round==round && (LiveBoard==null || LiveBoard==board))return this;
        }
        return HoldLive(EarlyEndDeparture?LiveRouteHold.Settling:LiveRouteHold.WaitingForHost) with {
            PotionMenu=null,ChoiceStatus=ChoiceAdvice.Unknown,Warnings=null,SearchError=null,RouteDiverged=EarlyEndDeparture
        };
    }
}

internal sealed record NativeOffer(string Menu,int[] Slots);
internal sealed record HudPotionPrompt(ulong Actor,ulong Chooser,HudName? Potion,int Slot,HudCardLabel[]? Cards,bool Discard,
    bool UseCompleted=false,KernelChoice? Contract=null,string? CardId=null,ChoiceLayout? Layout=null,
    [property:System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    bool BeforeCombatActions=false,uint? NativeChoiceId=null,
    [property:System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    HudPick[]? FollowingPicks=null,
    [property:System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    HudPick[]? QueuedPicks=null,
    [property:System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    NativeOffer? NativeOffer=null)
{
    internal string? Text()
    {


        if(QueuedPicks!=null)return string.Join(Ui.Text("ui.086"),QueuedPicks.Select(p=>p.Text(p.Seat)));
        if(Cards==null)return null;
        var current=HudPick.Selection(Cards,Discard?HudChoiceIntent.Discard:HudPick.Describe(Contract));
        if(FollowingPicks is not {Length:>0})return current;
        return string.Join(Ui.Text("ui.086"),FollowingPicks.Select(pick=>pick.Text(pick.Seat)).Prepend(current));
    }

    internal bool Matches(HudMove? move,HudSeat[] party)=>move!=null &&
        (Potion!=null?move.IsPotion && move.Potion==Potion && (move.PotionSlot==null || move.PotionSlot==Slot+1):
            CardId!=null && move.Card?.Id==CardId) &&
        (uint)move.Seat<(uint)party.Length && party[move.Seat].Id==Actor &&
        move.InlinePicks().Any(pick=>pick.Seat>0 && pick.Seat<=party.Length && party[pick.Seat-1].Id==Chooser);
}
internal sealed record HudPotionMenu(int Round,HudSeat[] Party,HudPotionPrompt[] Prompts)
{
    internal bool HasHint(ulong chooser)=>Prompts.Any(prompt=>prompt.Chooser==chooser && prompt.Cards!=null);
    internal HudPotionMenu VerifyLocalMenu(ulong chooser)
    {
        var verified=new List<HudPotionPrompt>();
        foreach(var prompt in Prompts)
        {
            if(prompt.Chooser!=chooser || prompt.QueuedPicks!=null){verified.Add(prompt);continue;}
            if(prompt.Contract is not {} contract || contract.Owner!=chooser)
            {verified.Add(prompt with {Cards=null,Contract=null});continue;}
            ChoiceLayout.Attach(contract,prompt.Layout);
            if(NativeAutoMenu.MatchesVisibleOffer(contract))
                verified.Add(prompt with {Cards=Advisor.ChoiceCards(contract,live:true)});
            else verified.Add(prompt with {Cards=null,Contract=null});
        }
        return this with {Prompts=verified.ToArray()};
    }
    internal static bool Same(HudPotionMenu? left,HudPotionMenu? right)=>ReferenceEquals(left,right) ||
        left!=null && right!=null && left.Round==right.Round && left.Party.SequenceEqual(right.Party) &&
        left.Prompts.Length==right.Prompts.Length && left.Prompts.Zip(right.Prompts).All(pair=>
            (pair.First with {Cards=null,Contract=null,Layout=null,FollowingPicks=null,QueuedPicks=null})==
            (pair.Second with {Cards=null,Contract=null,Layout=null,FollowingPicks=null,QueuedPicks=null}) &&
            pair.First.Contract?.Timing==pair.Second.Contract?.Timing && pair.First.Text()==pair.Second.Text());

    internal Dictionary<int,int> StartedSteps(IEnumerable<(int Step,HudMove? Move)> moves,HudSeat[] seats,
        HudExecuted? progress)
    {
        var actions=moves.ToArray();
        var steps=new Dictionary<int,int>();
        for(int i=0;i<Prompts.Length;i++)
        {
            var prompt=Prompts[i];
            if(prompt.Cards==null && prompt.QueuedPicks==null)continue;
            var matched=actions.Where(action=>!steps.ContainsKey(action.Step) && prompt.Matches(action.Move,seats)).ToArray();
            int pending=progress?.Round==Round?progress.PendingChoiceSteps?
                .FirstOrDefault(step=>matched.Any(action=>action.Step==step),-1)??-1:-1;
            if(pending>=0){steps.Add(pending,i);continue;}
            if(prompt.UseCompleted && progress?.Round==Round)
            {
                int last=progress.Steps.LastOrDefault(step=>matched.Any(action=>action.Step==step),-1);
                if(last>=0){steps.Add(last,i);continue;}
            }
            foreach(var (step,_) in matched)
                if(progress?.Includes(Round,step)!=true){steps.Add(step,i);break;}
        }
        return steps;
    }
}
internal sealed record HudExecuted(int Round,int[] Steps,
    [property:System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    int[]? PendingChoiceSteps=null)
{
    internal bool TurnStartAnswered {get;init;}
    internal bool AnsweredFor(int round)=>TurnStartAnswered && Round==round;
    internal bool Includes(int round,int step)=>Round==round && Array.IndexOf(Steps,step)>=0 &&
        PendingChoiceSteps?.Contains(step)!=true;
    internal static bool Same(HudExecuted? a,HudExecuted? b)=>ReferenceEquals(a,b) ||
        a!=null && b!=null && a.Round==b.Round && a.TurnStartAnswered==b.TurnStartAnswered && a.Steps.SequenceEqual(b.Steps) &&
        (a.PendingChoiceSteps??Array.Empty<int>()).SequenceEqual(b.PendingChoiceSteps??Array.Empty<int>());
}
internal sealed record HudGraphAction(int Step,int Seat,string Name,string? Target=null,string? Choices=null,
    int Damage=0,int? Energy=null,int? EndLoss=null,bool TargetKilled=false,string? OtherKills=null,uint? EnemyTargetId=null,
    string? EnergyAlternatives=null,string? DamageAlternatives=null,HudMove? Move=null,HudTarget[]? Defeated=null,
    int[]? EnergyValues=null,int[]? DamageValues=null,string? CardStateDigest=null,int? CardOccurrence=null)
{
    internal static string DigestCardState(string key)=>System.Convert.ToBase64String(
        System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key)));
    internal string? DamageText()=>DamageValues is {Length:>0}
        ?string.Join("|",DamageValues.Select(value=>value.ToString(Ui.Culture)))
        :DamageAlternatives??(Damage>0?Damage.ToString(Ui.Culture):null);
    internal bool EndTurn=>Move?.EndTurn??Name=="结束回合";
    internal bool IsPotion=>Move?.IsPotion??Name.StartsWith("用药 ",System.StringComparison.Ordinal);
    internal string Caption(HudPlan? plan)=>Move?.Text()??Ui.Route(IsPotion?Name[3..]:Name,plan,cardCaption:!IsPotion && !EndTurn);
}
internal sealed record HudDamageOptions(int[] Values,bool More=false)
{
    internal string? Text()=>Values.Length<=1?null:
        string.Join("|",Values.Select(value=>value.ToString(Ui.Culture)))+(More?"|…":"");
}
internal sealed record HudGraph(int Round,HudSeat[] Party,HudGraphAction[] Actions,RouteDependencies.Edge[] Dependencies,
    bool Conservative=false,int VerificationVersion=0,HudDamageOptions[]? RoundDamageValues=null);
internal sealed record HudRoundGraph(int Round,HudGraph? Graph,bool Updating,string? Error=null,bool OriginalOrderVerified=false,
    [property:System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    bool Computing=false,
    [property:System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    bool GraphOmitted=false);
