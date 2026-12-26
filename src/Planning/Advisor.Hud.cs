using System.Collections.Generic;
using System;
using System.Linq;
using CoopBots.Kernel;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes.Screens;
using MegaCrit.Sts2.Core.Nodes.Screens.Capstones;
using MegaCrit.Sts2.Core.Platform;
using MegaCrit.Sts2.Core.Runs;
using Godot;

namespace CoopSolver;

internal sealed partial class Advisor
{
    private long TreeBytes=>System.Threading.Volatile.Read(ref restarting)!=0?0:Memory.Trees.Read(searchEnabled && !Memory.Waiting());
    private CombatHud? hud;
    private RouteShare? share;
    private CombatState? hudRoom;
    private static readonly Lazy<bool> foreignCombatRules=new(CombatRuleScope.Detect);
    private INetGameService? hudNet;
    private HudFrame? hudFrame;
    private long hudInputRevision=-1;
    private uint hudActionId;
    private bool hudNativeSettled;
    private int turnOpeningRound;
    private bool hudTurnOpening;
    private readonly RouteGraphBook dependencyGraphs=new();
    private bool serialView;
    private long sentGraphRevision;
    private int? localGraphRound,detachedGraphRound;
    private int sharedCueRound;
    private const ulong LiveGraphWorker=ulong.MaxValue;
    private static int[] GraphRounds(int? first,int? second)=>
        new[]{first,second}.OfType<int>().Where(round=>round>0).Distinct().ToArray();
    private int[] RequestedGraphRounds()=>serialView?Array.Empty<int>():GraphRounds(localGraphRound,detachedGraphRound);
    private void SelectGraphRound(int? round,bool detached)
    {
        if(detached)detachedGraphRound=round;else localGraphRound=round;
        RequestSharedGraphs(hudRoom==null?0:RouteTurnClock.Current(hudRoom));
        nextHud=0;
    }

    private void RequestSharedGraphs(int turn)
    {
        if(!FollowingHost)return;
        sharedCueRound=turn;
        var requested=RequestedGraphRounds();
        // The guest also uses the current certificate to advance action
        // marks locally, including when neither panel is showing the list.
        if(!serialView && turn>0 && requested.Length<2 && !requested.Contains(turn))
            requested=requested.Append(turn).ToArray();
        share?.ChooseGraphs(requested);
    }
    private long nextHud;
    private HudFrame? appliedRemote;
    private object? sentOpeningRoute,sentLiveRoute;
    private object? RouteSource=>savedResult?.Hud is {} plan ? plan : pausedRoute?.Result??SearchPresentation?.Preview;

    // The action queue can dispatch before the next UI tick. Only a host
    // recommendation for this exact pre-action position can replace the guide.
    private void RefreshBeforeAction(CombatState room,uint? actionId)
    {
        if(!FollowingHost || share==null || hudNet is not NetClientGameService client ||
            !ReferenceEquals(room,hudRoom) || !client.IsConnected)return;
        long now=System.Environment.TickCount64;
        share.ConsumePending(client.HostNetId,now);
        var remote=share.Remote;
        if(ReferenceEquals(remote,appliedRemote))return;
        nextHud=0;
        if(remote==null || remote.Hidden || remote.State=="主机已关闭广播"){
            hudFrame=remote;sharedPresentation=null;sharedProgress=startingSharedProgress=null;
            return;
        }
        int round=RouteTurnClock.Current(room);
        if(remote.Round!=round || remote.LiveBoard==null || remote.LiveSettling ||
            remote.LiveHold!=LiveRouteHold.None || remote.Plan==null)return;
        string board=ShareBoard(room,actionId);
        if(remote.LiveBoard!=board)return;
        hudFrame=WithReadyEnds(KeepSharedGraph(remote,round,board,now));
    }
    private static HudFrame AfterOpeningAnswer(HudFrame frame)=>frame with {
        LiveSettling=true,LiveHold=LiveRouteHold.Settling,ChoiceStatus=ChoiceAdvice.Unknown,
        PotionMenu=null,BattleCue=null,OpeningChoiceRoute=false};
    private bool guestLocal,resumeGuestSearch=true,broadcastRoutes=true;
    private HudFrame? sharedPresentation;
    private HudExecuted? sharedProgress,startingSharedProgress;
    private long sharedCarryAt;

    private static HudGraph? VerifiedSharedGraph(HudFrame? frame,int round)=>frame?.Graphs?
        .FirstOrDefault(report=>report.Round==round)?.Graph is {Conservative:false} graph?graph:null;

    private HudExecuted? MatchSharedStep(Played input)
    {
        if(sharedPresentation is not {Plan:not null,Live:true} shown || hudRoom==null || RouteTurnClock.Current(hudRoom)!=shown.Round ||
            VerifiedSharedGraph(shown,shown.Round) is not {} graph)return null;
        var progress=sharedProgress??shown.Executed;
        bool Used(int step)=>progress?.Includes(shown.Round,step)==true;
        int seat=System.Array.FindIndex(graph.Party,player=>player.Id==input.Seat);
        if(seat<0)return null;
        if(input.Kind is "end" or "undo")
            return SharedReadyProgress(graph,progress,seat,undo:input.Kind=="undo");
        var next=graph.Actions.FirstOrDefault(action=>action.Seat==seat && !Used(action.Step));
        if(next?.Move is not {} move ||
            graph.Dependencies.Any(edge=>edge.After==next.Step && !Used(edge.Before)))return null;
        bool matches=move.Kind switch
        {
            HudMoveKind.Card when input.Kind=="card" && input.Copy is {} copy && next.CardStateDigest is {} expected=>
                HudGraphAction.DigestCardState(copy.Key)==expected,
            HudMoveKind.Potion when input.Kind=="potion" && move.Potion is {} bottle=>
                bottle.Key==input.Id+".title" && (move.PotionSlot==null || move.PotionSlot==input.Slot+1),
            _=>false
        };
        if(!matches)return null;
        uint? target=next.EnemyTargetId;
        if(move.Target is {Seat:>0} player && player.Seat<=graph.Party.Length)
            target=hudRoom.Players.FirstOrDefault(member=>member.NetId==graph.Party[player.Seat-1].Id)?.Creature.CombatId;
        else if(move.Target!=null && target==null)return null;
        if(target!=input.Target)return null;
        int[] prior=progress?.Round==shown.Round?progress.Steps:System.Array.Empty<int>();
        return new(shown.Round,prior.Append(next.Step).ToArray());
    }

    internal static HudExecuted? SharedReadyProgress(HudGraph graph,HudExecuted? progress,int seat,bool undo)
    {
        int[] prior=progress?.Round==graph.Round?progress.Steps:Array.Empty<int>();
        var steps=graph.Actions.Where(action=>action.Seat==seat).ToArray();
        if(!undo && steps.Any(action=>!action.EndTurn && !prior.Contains(action.Step)))return null;
        var endSteps=steps.Where(action=>action.EndTurn).Select(action=>action.Step);
        return new(graph.Round,(undo?prior.Except(endSteps):prior.Union(endSteps)).ToArray());
    }

    private void ObserveSharedStep(Played input)
    {
        if(input.Kind is not ("card" or "potion" or "end" or "undo"))return;
        sharedProgress=MatchSharedStep(input);
        if(sharedProgress==null)sharedPresentation=null;
        else sharedCarryAt=System.Environment.TickCount64;
    }

    private HudFrame KeepSharedGraph(HudFrame frame,int round,string board,long now)
    {
        if(frame.SerialPartyMoves || !frame.CanCarryRoute || sharedPresentation is {} prior && prior.Round!=round)
        {
            sharedPresentation=null;sharedProgress=null;startingSharedProgress=null;
            return frame;
        }
        var old=sharedPresentation;
        var progress=startingSharedProgress??sharedProgress;
        if(frame.Plan!=null && frame.LiveHold==LiveRouteHold.None && !frame.LiveSettling)
        {
            // A host suffix starts numbering its own actions at zero. Once it
            // arrives, never apply the previous graph's progress to that suffix,
            // even while its independent action order is still being computed.
            sharedPresentation=VerifiedSharedGraph(frame,round)!=null?frame:null;
            sharedProgress=startingSharedProgress=null;
            return frame;
        }
        if(old is not {Plan:{} plan} || VerifiedSharedGraph(old,round) is not {} graph)return frame;
        // Same-board status updates do not invalidate a previously received graph.
        bool sameBoard=old.LiveBoard!=null && old.LiveBoard==board;
        if(!sameBoard && (progress?.Round!=round || startingSharedProgress==null && now-sharedCarryAt>=6000))return frame;
        return frame.CarryPendingRounds(plan,graph,ChoiceAwareProgress(plan,progress??old.Executed),board,RequestedGraphRounds(),
            old.Graphs?.Select(report=>report.Graph).OfType<HudGraph>()??Enumerable.Empty<HudGraph>(),
            old.ReadyRound==round?old.ReadyEnds:null);
    }
    private string? guestPauseReason;
    private void SetBroadcast(bool enabled)
    {
        broadcastRoutes=enabled;
        nextHud=0;
    }
    private string? pauseReason;
    private bool FollowingHost=>hudNet?.Type==NetGameType.Client && !guestLocal;
    private void SetGuestLocal(bool enabled)
    {
        if(guestLocal==enabled && (enabled || !searchEnabled))return;
        if(guestLocal)
        {
            resumeGuestSearch=searchEnabled;
            guestPauseReason=pauseReason;
        }
        guestLocal=enabled;
        presentedRoute=startingRoute=null;sharedPresentation=null;sharedProgress=startingSharedProgress=null;
        if(!enabled){dependencyGraphs.CancelPending();RequestSharedGraphs(hudRoom==null?0:RouteTurnClock.Current(hudRoom));}
        hudFrame=null;nextHud=nextCheck=0;requested=switchRequested=false;
        searchEnabled=enabled && resumeGuestSearch;
        manuallyPaused=!searchEnabled;
        pauseReason=enabled?guestPauseReason:null;
        openingMenuProbe?.SetEnabled(searchEnabled);
        foreach(var slot in PendingChoices)slot.Probe?.SetPaused(!searchEnabled);
        if(enabled)return;
        foreach(var side in new[]{this,liveAdvisor!})
        {
            side.running=false;side.activeTime.Stop();side.engine?.Pump(false);
        }
        InteractiveSearch.Dispatcher.Split(false);
    }
    private string[] playerNames=Array.Empty<string>();

    private void ToggleResults()
    {
        resultsHidden=!resultsHidden;nextHud=0;
    }
    internal static string CharacterInk(MegaCrit.Sts2.Core.Models.CharacterModel character)
    {
        var source=character.Id.Entry switch
        {
            "NECROBINDER"=>new Color("#766b92"),
            "REGENT"=>new Color("#ef762c"),
            _=>character.NameColor
        };
        return source.ToHtml(false);
    }
    private InteractiveSearch.Line? lastPreviewLine;
    private HudPlan? lastPreviewPlan;

    private HudPlan? VerifiedPreviewPlan()
    {
        var preview=pausedRoute?.Result??SearchPresentation?.Preview;
        if(root==null || board==null || preview is not {HasActionablePreview:true})
        {
            lastPreviewLine=null;
            lastPreviewPlan=null;
            return null;
        }
        if(!ReferenceEquals(lastPreviewLine,preview))
        {
            lastPreviewLine=preview;
            lastPreviewPlan=MakeHud(preview,FormatSteps(board,preview.Steps,rootRound,root,targetNames),"");
            ReuseConfirmedRound(lastPreviewPlan,preview);
        }
        return lastPreviewPlan;
    }

    private HudSeat[] BattleParty(HudSeat[] party,DeathSaves.Entry? revivals,
        CoopBots.Kernel.ReferenceHot.BattleActivity? forecast=null)=>
        party.Select((seat,i)=>seat with {
            ToEnd=seat.ToEnd+(forecast?.BySeat[i].HpLostSoFar??PastLoss(seat.Id)),
            Potions=seat.Potions+(forecast?.BySeat[i].PotionsUsedSoFar??
                ((exchange?.UsedPotions(seat.Id)??0)+DeathSaves.AutomaticBottles(revivals,seat.Id)))
        }).ToArray();

    private HudPlan MakeHud(InteractiveSearch.Line line,string route,string summary,CoopBots.Kernel.KernelSession? choiceOrigin=null,
        CoopBots.Kernel.ReferenceHot.BattleActivity? forecast=null)
    {
        int firstRound=choiceOrigin?.TurnNumber??rootRound;
        var party=choiceOrigin?.Party??participants;
        var actors=party.Select((player,index)=>(player.NetId,index)).ToDictionary(item=>item.NetId,item=>item.index);
        var origin=choiceOrigin??root;
        var seats=party.Select((p,i)=>{
            var events=DeathSaves.Events(line.Rounds,p.NetId);
            int restored=events.Sum(e=>e.Hp);
            int start=choiceOrigin?.Hp(p.Creature)??startHp[i];
            var settled=line.Rounds?.Where(r=>r.Loss.Length>i).ToArray();
            int loss=settled is {Length:>0}?settled.Sum(r=>r.Loss[i]):start-line.Hp[i]+restored;
            int recovered=settled?.Sum(r=>r.Recovered?.ElementAtOrDefault(i)??0)??0;
            string playerName=i<playerNames.Length?playerNames[i]:(owner??this).playerNames.ElementAtOrDefault(i)??$"P{i+1}";
            return new HudSeat(p.NetId,playerName,p.Character.Title.GetFormattedText(),
                line.FirstHp==null?null:settled?.FirstOrDefault(r=>r.Round==firstRound)?.Loss[i]??start-line.FirstHp[i]+DeathSaves.Events(line.Rounds,p.NetId,firstRound).Sum(e=>e.Hp),
                loss,line.FirstHp!=null && line.FirstHp[i]<=0,line.Hp[i]<=0,
                line.Steps.Count(a=>a.Player.NetId==p.NetId && a.Potion!=null)+events.Count(e=>e.Potion),
                line.Hp[i],CharacterInk(p.Character),restored,recovered);
        }).ToArray();
        string? Position(Creature target)=>target.CombatId is uint id?targetNames.GetValueOrDefault(id):null;
        var kills=(line.Kills??Array.Empty<RouteKill>()).Select(k=>new HudKill(k.Step,
            Position(k.Enemy)??k.Enemy.Name.ToString(),ReferenceEquals(k.Enemy,line.Steps[k.Step].Target),
            k.CreditedSeat,k.Effect,k.Enemy.CombatId,HudTarget.Of(k.Enemy,position:Position(k.Enemy)))).ToArray();
        var targets=line.Steps.Select((action,step)=>(action.Target,step))
            .Where(item=>item.Target is {Monster:not null,CombatId:not null})
            .ToDictionary(item=>item.step,item=>item.Target!.CombatId!.Value);
        HudPick[]? Picks(System.Collections.Generic.IEnumerable<CoopBots.Kernel.KernelChoice>? list)=>
            list?.Select(choice=>HudPick.From(actors.GetValueOrDefault(choice.Owner,-1)+1,choice)).ToArray();
        var formations=line.Formations;
        var positions=(owner??this).observedEnemyPositions;
        int formationIndex=0;
        int routeTurn=choiceOrigin?.TurnNumber??rootRound;
        var moves=line.Steps.Select((action,step)=>
        {
            var potion=action.Potion;
            int? slot=potion==null?null:CapturedBelt.DisplaySlot(origin,potion);
            var target=action.Target;
            var caption=target==null?null:HudTarget.Of(target,
                target.Player is {} teammate?actors.GetValueOrDefault(teammate.NetId,-1)+1:0,Position(target));
            if(caption!=null && target is {Monster:not null,CombatId:uint enemyId} && formations is {Length:>0})
            {
                while(formationIndex+1<formations.Length && formations[formationIndex+1].Start<=step)formationIndex++;
                var roster=formations[formationIndex].Enemies;
                if(roster.Contains(enemyId))
                    caption=caption with {Position=FormationPosition(roster,enemyId,positions),PositionAtAction=true};
            }
            var transition=action.TurnStartChoices;
            return new HudMove(actors[action.Player.NetId],action.EndTurn?HudMoveKind.EndTurn:action.Card!=null?
                HudMoveKind.Card:potion!=null?HudMoveKind.Potion:HudMoveKind.Choice,
                action.Card is {} card?CardPresentation.Capture(card,action.CardStateKey,CardPresentation.FeeFor(action)):null,
                HudName.From(potion?.Title),slot,caption,
                Picks((action.Choices??Array.Empty<KernelChoice>()).Concat(
                    transition?.Choices.Where(IsEndChoice)??Enumerable.Empty<KernelChoice>())),
                transition is {StartsPlayerPhase:true}?++routeTurn:null,
                Picks(transition?.Choices.Where(choice=>!IsEndChoice(choice))),
                actors.Count>1 && action.Card!=null && !string.IsNullOrEmpty(action.CardStateKey)
                    ?HudGraphAction.DigestCardState(action.CardStateKey):null,
                actors.Count>1 && action.Card!=null?action.CardStateOccurrence:null);
        }).ToArray();
        var outcome=line.Ending is {Verified:true} record?(record.Victory?HudOutcome.Win:HudOutcome.Loss):HudOutcome.Unknown;
        var goal=GoalResult.For(line.Ending);
        var battleGoal=origin!=null?goal?.FromBattleStart(origin,(owner??this).battleStartMaxHp):null;
        var battleParty=outcome!=HudOutcome.Unknown && (Follow || choiceOrigin!=null)
            ?(owner??this).BattleParty(seats,(Follow?livePosition:liveAdvisor?.livePosition)?.PastRevives,forecast??origin?.ObservedBattleActivity):null;
        var model=new HudPlan(choiceOrigin?.TurnNumber??rootRound,line.EndTurn,seats,route,summary,string.Join("\n",line.Risks),
            kills,line.Rounds,line.EnemyHp,(battleParty??seats).Sum(s=>s.ToEnd??0),Ui.Terms(line),Ui.Language,
            goal,targets,moves,outcome){BattleGoal=battleGoal==goal?null:battleGoal,VerifiedPrefix=line.VerifiedPrefix,
                BattleParty=battleParty!=null && !seats.SequenceEqual(battleParty)?battleParty:null};
        if(origin!=null)(owner??this).dependencyGraphs.Track(model,origin,line);
        return model;
    }
    internal static HudPosition? FormationPosition(uint[] roster,uint enemy,IReadOnlyDictionary<uint,Vector2> positions)
    {
        if(roster.Length<2)return null;
        bool positioned=roster.All(positions.ContainsKey);
        var ordered=positioned?roster.OrderBy(id=>positions[id].X).ThenBy(id=>positions[id].Y).ToArray():roster;
        int index=Array.IndexOf(ordered,enemy);
        if(index<0)return null;
        int? row=null;
        if(positioned)
        {
            var column=ordered.Where(id=>Math.Abs(positions[id].X-positions[enemy].X)<20)
                .OrderBy(id=>positions[id].Y).ToArray();
            if(column.Length>1)row=Array.IndexOf(column,enemy)+1;
        }
        bool left=index+1<=ordered.Length-index;
        return new(left,left?index+1:ordered.Length-index,row);
    }

    internal sealed class LossUpdates
    {
        private object? position;
        private TerminalRecord? best;
        private int? departedLoss;
        private long revision;
        internal bool Increased {get;private set;}
        private string? departedOutcome;
        internal void Depart(int? loss,string? outcome=null)
        {
            if(departedLoss.HasValue || !loss.HasValue)return;
            departedLoss=loss;departedOutcome=outcome;
        }
        internal void Reset()
        {
            position=null;best=null;departedLoss=null;departedOutcome=null;
        }
        // Compare whole-battle numbers after potion selection and holds are applied.
        // A cached continuation may arrive without an intervening empty frame.
        internal HudFrame Display(HudFrame frame,bool local,bool confirmedOpening=false)
        {
            if(frame.Hidden || frame.Realtime is not {} row)return frame;
            if(local && departedLoss is int before && !frame.RouteDiverged && !frame.TurnOpeningRoute &&
                frame.LiveHold==LiveRouteHold.None && (!frame.LiveSettling || confirmedOpening) && !row.Checking &&
                row is {End:not null,Outcome:"胜" or "败",Party.Length:>0} &&
                row.Party.All(seat=>seat.ToEnd.HasValue))
            {
                int after=row.Party.Sum(seat=>seat.ToEnd!.Value);
                bool changed=departedOutcome is "胜" or "败" && row.Outcome!=departedOutcome;
                if(changed || after!=before){Increased=changed?row.Outcome=="败":after>before;revision++;}
                departedLoss=null;departedOutcome=null;
            }
            return row.LossRevision==revision && row.LossIncreased==Increased?frame:
                frame with {Realtime=row with {LossRevision=revision,LossIncreased=Increased}};
        }
        internal long Observe(object? scope,TerminalRecord? result)
        {
            if(!ReferenceEquals(scope,position)){position=scope;best=null;}
            if(scope==null || result is not {Verified:true} || ReferenceEquals(best,result))return revision;
            if(departedLoss.HasValue){best=result;return revision;}
            if(best==null){best=result;return revision;}
            if(RouteComparison.Compare(result,best)<=0)return revision;
            // Even two defeats can be ordered by enemy HP or by turns survived.
            // Flash only for improved player resources, independent of route length.
            if(result.IrreversibleLoss<best.IrreversibleLoss || result.OutstandingStolenResource<best.OutstandingStolenResource ||
                RouteComparison.HealthValue(result)>RouteComparison.HealthValue(best) ||
                result.Victory && best.Victory && result.ResourcesConsumed<best.ResourcesConsumed)
            {Increased=false;revision++;}
            best=result;return revision;
        }
    }
    private readonly LossUpdates openingChanges=new(),liveChanges=new();
    private readonly SearchHistory openingHistory=new(),liveHistory=new(continuous:true),
        guestOpeningHistory=new(),guestLiveHistory=new(continuous:true);
    private readonly object openingRemoteScope=new();
    private readonly object liveRemoteScope=new();
    private long liveHistoryRevision,remoteHistoryRevision=-1;
    private int battleStartHp;
    private bool remoteDiverged;
    private HudSearchHistory? lastSharedLiveHistory;
    private void ClearLiveHistory(){liveHistory.Clear();liveHistoryRevision++;}
    private bool WantsHistory=>hud?.WantsHistory==true || window?.Panel.WantsHistory==true;
    private void RefreshHistory()
    {
        if(FollowingHost)share?.ChooseHistory(WantsHistory);
        nextHud=0;
    }
    private bool CurrentInputRevision=>initialActionId==RunManager.Instance.ActionQueueSet.NextActionId &&
        revision==KernelSession.LiveRevision;

    private static bool NativeInputSettled(CombatState room)=>
        room.CurrentSide==CombatSide.Player &&
        RunManager.Instance.ActionQueueSynchronizer.CombatState==MegaCrit.Sts2.Core.Entities.Multiplayer.ActionSynchronizerCombatState.PlayPhase &&
        RunManager.Instance.ActionExecutor.CurrentlyRunningAction==null && RunManager.Instance.ActionQueueSet.IsEmpty;

    private static bool IsCurrentLivePosition(Advisor side,CombatState room)=>
        ReferenceEquals(side.board,room) && side.root!=null &&
        (side.sharedOpening || side.capturedWitness!=null) &&
        !side.waitingForStable && side.completedInputs.Count==0 && side.rootRound==RouteTurnClock.Current(room) &&
        side.CurrentInputRevision && NativeInputSettled(room);

    private static string ShareBoard(CombatState room,uint? beforeAction=null)
    {
        // These are authoritative multiplayer combat values. Localized names
        // and the presentation order do not belong to the check.
        string Powers(Creature creature)=>string.Join(',',creature.Powers
            .Select(power=>$"{power.Id.Entry}={power.Amount}").Order(StringComparer.Ordinal));
        var seats=room.Players.OrderBy(seat=>seat.NetId).Select(seat=>
            $"{seat.NetId}/{seat.Creature.CurrentHp}/{seat.Creature.Block}/{seat.PlayerCombatState?.Energy}/"+
            $"{seat.PlayerCombatState?.Phase}/{CombatManager.Instance.IsPlayerReadyToEndTurn(seat)}/"+
            string.Join(',',seat.Potions.Select(potion=>potion.Id.Entry))+"/"+Powers(seat.Creature)+"/"+
            string.Join(',',seat.PlayerCombatState?.Hand.Cards.Select(KernelSession.LiveCardStateKey)
                ??Enumerable.Empty<string>())+"/"+
            $"{seat.PlayerCombatState?.DrawPile.Cards.Count}/{seat.PlayerCombatState?.DiscardPile.Cards.Count}");
        var enemies=room.Enemies.OrderBy(enemy=>enemy.CombatId).Select(enemy=>
            $"{enemy.CombatId}/{enemy.Monster?.Id.Entry}/{enemy.CurrentHp}/{enemy.Block}/{enemy.Monster?.NextMove?.Id}/"+Powers(enemy));
        string snapshot=$"{room.RoundNumber}/{room.CurrentSide}/{beforeAction??RunManager.Instance.ActionQueueSet.NextActionId}|"+
            string.Join(';',seats)+"|"+string.Join(';',enemies);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(snapshot)));
    }

    private readonly List<SearchTreeMemory.Estimate> observedMemory=new(16);
    private void CollectMemorySamples(CombatState room)
    {
        if(System.Threading.Volatile.Read(ref restarting)!=0)return;
        var tree=Memory.Trees;
        var opening=root!=null && ReferenceEquals(board,room)?meter:null;
        var side=sharedOpening?this:liveAdvisor;
        var live=side!=null && (sharedOpening?opening!=null:IsCurrentLivePosition(side,room) ||
            ReferenceEquals(side.board,room) && side.roundAdvance?.Input!=null)?side.meter:null;
        tree.ObserveWork(opening,opening!=null?exchange:null,live);
        tree.ContinueSurvey(searchEnabled && !tree.AtLimit);
        if(opening!=null)
        {
            tree.CopyEstimatesAfter(openingHistory.MemoryRevision(opening),observedMemory);
            foreach(var sample in observedMemory)
                if(ReferenceEquals(sample.Opening.Meter,opening))
                    openingHistory.RecordMemory(opening,sample.Opening.Visits,sample.Bytes,sample.Revision);
        }
        if(live!=null)
        {
            tree.CopyEstimatesAfter(liveHistory.MemoryRevision(live),observedMemory);
            foreach(var sample in observedMemory)
                if(ReferenceEquals(sample.Live.Meter,live))
                    liveHistory.RecordMemory(live,sample.Live.Visits,sample.Bytes,sample.Revision);
        }
    }

    private HudBest SummaryFor(Advisor side,CombatState room,long now,out TerminalRecord? ending)
    {
        // A captured live root can be valid even without the opening prefix.
        bool current=side.Follow?IsCurrentLivePosition(side,room):ReferenceEquals(side.board,room);
        var best=current?side.savedResult:null;
        if(current && side.Follow && side.capturedWitness!=null && side.capturedWitness==openingWitness &&
            !side.waitingForStable && side.completedInputs.Count==0 && savedResult?.Improves(best,recommending:true)==true)best=savedResult;
        ending=best?.Ending;
        var plan=ending?.Verified==true?best!.Hud:null;
        var line=side.shownLine;
        long? pv=current && ReferenceEquals(best,side.savedResult) && line?.Steps.Length>0 && side.root!=null?
            side.meter.BranchVisits(side.root,line.Steps[0]):null;
        var party=plan?.Party??Array.Empty<HudSeat>();
        if(side.Follow && party.Length!=0)
            // A plan already includes damage between its root and the next turn.
            // Reading the current HP ledger during animations would charge it twice.
            party=plan!.BattleParty??party;
        var forecast=side.Follow?side.ForecastMenu:null;
        // Read completion before the meter so a count published concurrently
        // cannot appear as a settled zero for a frame.
        int retained=side.Follow && forecast==null && ReferenceEquals(side.board,room)
            ?side.pausedWork?.Count??0:0;
        var sample=side.meter.ReadWork();
        long work=current || side.Follow && ReferenceEquals(side.board,room) && side.root!=null?sample.Count:0;
        if(current && !side.Follow)work+=exchange?.ConnectedWork??0;
        var snapshot=side.SearchPresentation;
        bool sameRoot=current && snapshot!=null &&
            (!side.Follow || !side.waitingForStable && side.completedInputs.Count==0);
        bool exhausted=sameRoot && snapshot!.Exhausted;
        bool waiting=searchEnabled && !exhausted && side.running && Memory.Waiting();
        bool sameResult=sameRoot && best is {Ending:{Verified:true} displayed} &&
            snapshot!.Result?.Ending is {Verified:true} evaluated && displayed.Victory==evaluated.Victory &&
            RouteComparison.Compare(displayed,evaluated)==0;
        bool supportedLoss=sameResult && plan is {Risks.Length:0};
        bool advancing=side.Follow && side.followWanted && side.activeTime.IsRunning &&
            ReferenceEquals(side.board,room) && !SelectingHand;
        // Separation can leave the opening meter attached until the first live
        // root is bound. A second, inactive sample would erase its rate window.
        long rate=side.Follow && ReferenceEquals(side.meter,meter)?0:
            side.meter.Rate(now,side.running && (current || advancing) &&
            side.engine?.IsExhausted!=true && !waiting);
        // A carried route still belongs to the board until the menu publishes work.
        long forecastWork=forecast?.MenuMeter.Actions??0;
        if(forecastWork>0 && forecast?.Probe is {} probe)
        {
            work=forecastWork;
            waiting=side.followWanted && Memory.Waiting();
            rate=forecast.MenuMeter.Rate(now,side.followWanted && !probe.Finished && !waiting);
        }
        var lossBounds=sameRoot?snapshot!.LossBounds:default;
        return new HudBest(work,pv,rate,
            RouteTurnClock.Current(room),plan?.End,party,
            best?.Ending is {} end?(end.Victory?"胜":"败"):side.pendingCheckVisible?"核对中":"",
            plan==null?null:System.Text.RegularExpressions.Regex.Match(plan.Result,@"发现时(?:搜索|模拟|计算) ([0-9.]+[kMB]?) 次").Groups[1].Value,
            side.Follow && side.engine?.IsExhausted!=true && !sharedOpening && searchEnabled && SearchCapacity.OpeningPercent<100 &&
            (!current || snapshot==null),Exhausted:exhausted,
            MinimumLossProven:supportedLoss && snapshot!.MinimumLossProven,ZeroLossProven:HasZeroLossWin(ending,plan),
            ProofPercent:sameResult?snapshot!.ProofPercent:null,MemoryWaiting:waiting,ProofDone:sameResult?snapshot!.ProofDone:0,
            ProofTotal:sameResult?snapshot!.ProofTotal:0,ProofBlocked:sameResult && snapshot!.ProofBlocked,
            ProofCoverage:sameResult?snapshot!.ProofCoverage:null,Goal:plan?.BattleGoal??plan?.Goal)
            {AnyPotionLossFloor=lossBounds.AnyPotion,NoPotionLossFloor=lossBounds.NoPotion,
                HpLossProven=lossBounds.AnyPotion>0 && ProvesHpLoss(ending,plan,lossBounds.AnyPotion),
                // Reclamation may pause execution, but it cannot confirm an empty subtree.
                WorkPending=retained<0 || !(forecastWork>0 && forecast?.Probe!=null) && side.Follow && side.engine?.IsExhausted!=true &&
                    (sample.Pending || searchEnabled && side.running && current && !ReferenceEquals(side.boundRoot,side.root))};
    }

    // Display proof for the HP-loss metric. This does not certify the worker's
    // broader score or stop it from looking for better potion/recovery outcomes.
    internal static bool HasZeroLossWin(TerminalRecord? ending,HudPlan? plan)=>ProvesHpLoss(ending,plan,0);

    internal static bool ProvesHpLoss(TerminalRecord? ending,HudPlan? plan,int lowerBound)
    {
        if(ending is not {Verified:true,Victory:true} ||
            plan is not {Goal:null,Risks.Length:0,Party.Length:>0,Rounds:{Length:>0} rounds})return false;
        int expected=plan.Start;
        long loss=0;
        foreach(var round in rounds)
        {
            if(round.Loss.Length==0)continue; // A trailing presentation row may have no settlement.
            if(round.Round!=expected++ || round.Loss.Length!=plan.Party.Length ||
                round.Loss.Any(amount=>amount<0))return false;
            foreach(int amount in round.Loss)loss+=amount;
            if(loss>lowerBound)return false;
        }
        // Equality also keeps a contradictory estimate from certifying a route
        // that replayed below the lower bound.
        return expected>plan.Start && expected>plan.End && loss==lowerBound;
    }
    private string? interfaceLanguage;
    private static HudFrame AddWarnings(HudFrame frame,string[] warnings,string? first=null,string? second=null)
    {
        if(warnings.Length==0 && first==null && second==null)return frame;
        var merged=(frame.Warnings??Array.Empty<string>()).Concat(warnings);
        if(first!=null)merged=merged.Append(first);
        if(second!=null)merged=merged.Append(second);
        return frame with {Warnings=merged.Distinct().ToArray()};
    }
    private CombatHud CreateHud(Window? nativeWindow)=>new(tree,()=>requested=true,()=>{showLive=!showLive;switchRequested=true;nextHud=0;},
        ()=>OpenRoute(),ToggleResults,SetGuestLocal,RestartSearch,SelectPotion,TogglePlayback,nativeWindow,SetBroadcast,round=>SelectGraphRound(round,nativeWindow!=null),RefreshHistory);
    private HudFrame WithReadyEnds(HudFrame frame)
    {
        if(hudRoom is not {} room)return frame;
        int round=RouteTurnClock.Current(room);
        var players=room.Players.Where(CombatManager.Instance.IsPlayerReadyToEndTurn)
            .Select(player=>player.NetId).OrderBy(id=>id).ToArray();
        HudFrame Apply(HudFrame view)
        {
            // A carried graph can omit the End Turn already consumed at its root.
            // Keep those seats ready until a graph from the reopened board replaces it.
            var ends=view.LiveHold==LiveRouteHold.Settling && view.ReadyRound==round && view.ReadyEnds is {Length:>0} prior
                ?players.Union(prior).OrderBy(id=>id).ToArray():players;
            return view with {ReadyRound=round,ReadyEnds=ends.Length>0?ends:null};
        }
        return Apply(frame) with {CarriedRoutes=frame.CarriedRoutes is {} carried?Apply(carried):null};
    }

    private bool TickHud()
    {
        string language=Ui.Language;
        if(interfaceLanguage!=language)
        {
            interfaceLanguage=language;
            hud?.Remove();hud=null;hudFrame=null;nextHud=0;
            bool reopen=window?.IsShown==true;
            window?.Remove();window=null;
            if(reopen)OpenRoute(automatic:true);
        }
        var rm=RunManager.Instance;
        var net=rm?.NetService;
        var room=CombatManager.Instance.IsInProgress?CombatManager.Instance.DebugOnlyGetState():null;
        bool eligible=net?.Type switch
        {
            NetGameType.Singleplayer=>room?.Players.Count==1,
            NetGameType.Host or NetGameType.Client=>net.IsConnected && room?.Players.Count>=2,
            _=>false
        };
        if(!eligible)room=null;
        if(!ReferenceEquals(room,hudRoom) || !ReferenceEquals(net,hudNet))
        {
            if(!ReferenceEquals(room,hudRoom))
                battleStartHp=room?.Players.Sum(player=>player.Creature.CurrentHp)??0;
            if(!ReferenceEquals(net,hudNet) && (guestLocal || net?.Type==NetGameType.Client))
                SetGuestLocal(false);
            if(openingMenuRoom!=null && room==null && ReferenceEquals(hudRoom,openingMenuRoom))
            {ClearOpeningMenu();openingMenuRoom=null;}
            remoteOnlyRoom=null;
            NativeBridge.Leave();
            ResetNativeChoices();dependencyGraphs.Clear();endActionRounds.Clear();beforeReady.Clear();
            turnOpeningRound=0;hudTurnOpening=false;
            presentedRoute=startingRoute=null;sharedPresentation=null;sharedProgress=startingSharedProgress=null;
            openingHistory.Clear();ClearLiveHistory();guestOpeningHistory.Clear();guestLiveHistory.Clear();remoteHistoryRevision=-1;remoteDiverged=false;
            lastSharedLiveHistory=null;
            StopPlayback();ClearCaptureWarnings();tickError=null;archiveError=null;liveAdvisor!.archiveError=null;
            openingChanges.Reset();liveChanges.Reset();lossRoom=null;
            openingPotion.Manual=livePotion.Manual=null;hudRoom=room;hudNet=net;hudFrame=null;pauseReason=null;nextHud=0;hud?.Hide();
            combatHighlights?.Clear();
            window?.Panel.ResetLiveDisplay();
            string battle=room==null?"":$"{room.RunState.Rng.StringSeed}/{room.RunState.TotalFloor}/{room.Encounter?.Id.Entry}/{string.Join(",",room.Players.Select(p=>p.NetId))}";
            appliedRemote=null;sentOpeningRoute=sentLiveRoute=null;
            share?.Reset(net,battle);
            RequestSharedGraphs(room==null?0:RouteTurnClock.Current(room));
        }
        if(room==null || net==null){window?.Panel.Hide();return false;}
        RefreshChoice();
        int routeTurn=RouteTurnClock.Current(room);
        if(FollowingHost && routeTurn!=sharedCueRound)RequestSharedGraphs(routeTurn);
        if(room.CurrentSide!=CombatSide.Player)turnOpeningRound=0;
        else if(RunManager.Instance.ActionQueueSynchronizer.CombatState!=
            MegaCrit.Sts2.Core.Entities.Multiplayer.ActionSynchronizerCombatState.PlayPhase &&
            room.Players.Any(player=>player.Creature.IsAlive && player.PlayerCombatState?.Phase==PlayerTurnPhase.Start))
            turnOpeningRound=routeTurn;
        bool turnOpening=turnOpeningRound>0 && turnOpeningRound==routeTurn && !SelectingHand && !NativeAutoMenu.SelectionVisible();
        bool guestClient=net.Type==NetGameType.Client;
        bool localSolver=!FollowingHost;
        if(localSolver)CollectMemorySamples(room);
        long now=System.Environment.TickCount64;
        if(net is NetClientGameService guest)share?.Guest(guest,now);
        if(window is {IsShown:false,Panel:{} detachedPanel})detachedPanel.SuspendGraphRequest();
        bool requestedSerial=FollowingHost?share?.Remote?.SerialPartyMoves==true:SearchCapacity.SerialPartyMoves;
        if(serialView!=requestedSerial)
        {
            serialView=requestedSerial;
            if(serialView)dependencyGraphs.CancelPending();
            RequestSharedGraphs(routeTurn);
            share?.RefreshGraph();
            nextHud=0;
        }
        long graphRevision=dependencyGraphs.Revision;
        long nativeRevision=KernelSession.LiveRevision;
        uint nativeAction=RunManager.Instance.ActionQueueSet.NextActionId;
        bool nativeSettled=NativeInputSettled(room);
        bool nativeChanged=nativeRevision!=hudInputRevision || nativeAction!=hudActionId ||
            nativeSettled!=hudNativeSettled || turnOpening!=hudTurnOpening || routeTurn!=hudFrame?.Round;
        // Only changed recommendations bypass the periodic statistics refresh.
        if(FollowingHost && !ReferenceEquals(appliedRemote,share?.Remote))nextHud=0;
        if(net is NetHostGameService && !NativeBridge.Owns(room))
        {
            var openingSource=RouteSource;
            var liveSource=sharedOpening?openingSource:liveAdvisor?.RouteSource;
            if(!ReferenceEquals(openingSource,sentOpeningRoute) || !ReferenceEquals(liveSource,sentLiveRoute))
            {
                sentOpeningRoute=openingSource;sentLiveRoute=liveSource;
                nextHud=0;share?.RefreshGraph();
            }
        }
        if(localSolver && NativeBridge.Owns(room))
        {
            hudFrame=NativeBridge.Display(room,searchEnabled,resultsHidden,now,nativeSettled && !SelectingHand,showLive||playback!=null,openingPotion,livePotion);
            if(ReferenceEquals(recordRoom,room)&&earlyEndSeats.Count!=0){
                if(hudFrame.Realtime is {Party.Length:>0})earlyEndSeats.Clear();
                else hudFrame=hudFrame with {RouteDiverged=true,EarlyEndDeparture=true};
            }
            hudFrame=liveChanges.Display(hudFrame with {LiveHistoryRevision=liveHistoryRevision},true);
            if(!hudFrame.Hidden){
                if(hudFrame.Opening is {WorkPending:false} nativeStart)
                    openingHistory.Record(room,nativeStart.Visits,nativeStart,NativeBridge.OpeningEnemyHp,hudFrame.TreeBytes);
                if(hudFrame.Realtime is {WorkPending:false} nativeLive && hudFrame.LiveChartVisits is long done)
                    liveHistory.Record(room,done,nativeLive,NativeBridge.LiveEnemyHp,hudFrame.TreeBytes);
            }
            HudSearchHistory? NativeHistory()=>hudFrame.Hidden?null:
                (hudFrame.Live?liveHistory:openingHistory).Snapshot(SearchCapacity.MemoryLimitMb,battleStartHp);
            if(WantsHistory)hudFrame=hudFrame with {History=NativeHistory()};
            if(playbackNotice!=null || tickError!=null)hudFrame=AddWarnings(hudFrame,Array.Empty<string>(),tickError,playbackNotice);
            hudFrame=WithNativeChoices(room,hudFrame);
            if(net is NetHostGameService nativeHost){
                hudFrame=hudFrame with {SerialPartyMoves=serialView,Graphs=serialView?null:hudFrame.Graphs,
                    LiveBoard=nativeSettled?ShareBoard(room):null,BattleDeviations=hudFrame.Hidden?null:BattleDeviations(room)};
                share?.Host(nativeHost,hudFrame,now,(_,hello)=>{
                    var shared=hudFrame with {History=hello.History?NativeHistory():null};
                    if(shared.Graphs is not {Length:>2} available)return shared;
                    var requested=hello.GraphRounds??Array.Empty<int>();
                    return shared with {Graphs=available.OrderByDescending(g=>requested.Contains(g.Round))
                        .ThenByDescending(g=>g.Round==hudFrame.Round).Take(2).ToArray()};
                },broadcast:broadcastRoutes);
            }
        }
        else if(hudFrame==null || now>=nextHud || graphRevision!=sentGraphRevision || nativeChanged && !hudFrame.Hidden)
        {
            if(graphRevision!=sentGraphRevision || nativeChanged)share?.RefreshGraph();
            hudInputRevision=nativeRevision;hudActionId=nativeAction;hudNativeSettled=nativeSettled;hudTurnOpening=turnOpening;
            sentGraphRevision=graphRevision;
            nextHud=now+250;
            if(NativeUi || localSolver)CaptureLabels(room);
            var a=Selected;
            if(localSolver)
            {
                if(System.Threading.Volatile.Read(ref restarting)==0)
                {
                    // A live update can finish verifying a better opening after the opening tick.
                    if(ReferenceEquals(board,room))ConsumeVerifiedOpening();
                    SyncPotionRoutes();
                    if(!sharedOpening)liveAdvisor!.SyncPotionRoutes();
                }
                var choice=ChoiceFor(net.NetId);
                var liveSide=sharedOpening?this:liveAdvisor!;
                // The HUD ticks before the settled game state can be captured.
                // Bridge that interval with the line for the submitted answer,
                // without issuing another instruction against the closed menu.
                var bridging=openingMenuIds.Count==0 && !openingChecked && ReferenceEquals(room,openingMenuRoom) &&
                    routeTurn==1 && openingRouteHandoff!=null && settlingOpeningPlan!=null;
                var choiceOpeningPlan=openingMenuIds.Count!=0?openingMenuPlan:bridging?settlingOpeningPlan:null;
                var openingPlan=choiceOpeningPlan;
                if(ReferenceEquals(board,room) && savedResult?.Ending?.Verified==true)
                    openingPlan??=savedResult.Hud;
                bool currentLive=IsCurrentLivePosition(liveSide,room) && !liveSide.pendingCheckVisible;
                var livePlan=currentLive && liveSide.savedResult?.Ending?.Verified==true?liveSide.savedResult.Hud:null;
                if(currentLive && !sharedOpening && liveSide.capturedWitness==openingWitness && openingWitness!=null &&
                    ReferenceEquals(liveSide.board,observedBoard) && !liveSide.waitingForStable && liveSide.completedInputs.Count==0 &&
                    savedResult?.Improves(liveSide.savedResult,recommending:true)==true)livePlan=openingPlan;
                var opening=SummaryFor(this,room,now,out var openingEnd);
                var liveEnd=openingEnd;
                var realtime=sharedOpening && SearchCapacity.OpeningPercent!=100?opening:SummaryFor(liveAdvisor!,room,now,out liveEnd);
                if(choiceOpeningPlan!=null)
                {
                    var choiceLine=bridging?openingRouteHandoff?.Line:openingMenuDisplay?.Route?.Line;
                    if(bridging && choiceLine!=null)
                        opening=opening with {Visits=choiceLine.Steps.Length,Rate=0,WorkPending=true};
                    openingEnd=choiceLine?.Ending??openingMenuDisplay?.Archive?.Ending;
                    opening=opening with {Party=choiceOpeningPlan.Party,End=choiceOpeningPlan.End,
                        Outcome=choiceOpeningPlan.Outcome,Goal=choiceOpeningPlan.BattleGoal??choiceOpeningPlan.Goal,
                        Discovered=choiceLine is {FoundAt:>=0}?Compact(choiceLine.FoundAt):null,
                        ZeroLossProven=HasZeroLossWin(openingEnd,choiceOpeningPlan)};
                }
                if (ReferenceEquals(board, room)) openingPlan ??= VerifiedPreviewPlan();
                if(liveSide.confirmedRound is {} handoff)
                {
                    if(livePlan!=null || !ReferenceEquals(liveSide.root,handoff.Root) || liveSide.routeDiverged ||
                        liveSide.completedInputs.Count>0 || liveSide.SearchPresentation?.SuffixFailed==true)
                        liveSide.confirmedRound=null;
                    else if(currentLive && choice==null && !sharedOpening && handoff.Plan.Start==routeTurn &&
                        tickError==null && captureWarnings.Length==0)
                    {
                        livePlan=handoff.Plan;
                        realtime=realtime.ForExecutingPlan(livePlan);
                    }
                }
                if(currentLive)livePlan ??= sharedOpening?openingPlan:liveSide.VerifiedPreviewPlan();
                if(currentLive && livePlan!=null)
                {
                    liveSide.routeDiverged=false;
                    if(ReferenceEquals(recordRoom,room))earlyEndSeats.Clear();
                }
                bool earlyEndDeparture=ReferenceEquals(recordRoom,room) && earlyEndSeats.Count!=0;
                if(!currentLive)realtime=realtime.WithoutRoute();
                // A publication for the pre-input board cannot replace the
                // action already being executed or its whole-battle summary.
                if(currentLive && choice==null && livePotion.Manual==null &&
                    (startingRoute??presentedRoute) is {Line.Ending.Verified:true} executing &&
                    ReferenceEquals(executing.Origin,liveSide.root) && executing.Progress.Round==routeTurn &&
                    !ReferenceEquals(livePlan,executing.Plan))
                {
                    livePlan=executing.Plan;
                    realtime=realtime.ForExecutingPlan(livePlan);
                    liveEnd=executing.Line.Ending;
                }
                object? liveScope=sharedOpening?root:liveAdvisor!.root;
                opening=opening with {LossRevision=openingChanges.Observe(root,openingEnd)};
                liveChanges.Observe(choice??liveScope,choice==null?liveEnd:choice.Rendered?.Ending);
                string state=a.waitingForStable?"等待实战结算":a.running?"搜索中":a.savedResult!=null?"已保留路线":"等待搜索";
                if(a.Follow && a.liveMessage.Length!=0)state+="，"+a.liveMessage;
                var selected=showLive?realtime:opening;
                hudFrame=new(selected.Visits,selected.Pv,routeTurn,state,"",showLive,
                    searchEnabled,showLive?livePlan:openingPlan,Rate:selected.Rate,ViewPercent:ViewPercent);
                bool openingActive=sharedOpening || SearchCapacity.OpeningPercent>0;
                bool liveActive=!sharedOpening && SearchCapacity.OpeningPercent<100;
                bool allWaiting=(opening.MemoryWaiting || realtime.MemoryWaiting) &&
                    (!openingActive || opening.Exhausted || opening.MemoryWaiting) &&
                    (!liveActive || realtime.Exhausted || realtime.MemoryWaiting);
                hudFrame=resultsHidden?hudFrame with {Hidden=true,Plan=null,Pv=null,State="",Choice="",Round=0,ViewPercent=null,MemoryWaiting=allWaiting,
                    Visits=sharedOpening?opening.Visits:opening.Visits+(exchange?.AdditionalWork(liveAdvisor!.livePosition,liveAdvisor.meter)??realtime.Visits),Rate=sharedOpening?opening.Rate:opening.Rate+realtime.Rate}:
                    hudFrame with {Opening=opening,Realtime=realtime,OpeningShare=SearchCapacity.OpeningPercent};
                if(!searchEnabled && !resultsHidden && pauseReason!=null)hudFrame=hudFrame with {PauseReason=pauseReason};
                long treeBytes=TreeBytes;
                hudFrame=hudFrame with {TreeBytes=treeBytes,MemoryBlocked=Memory.ReclamationBlocked,
                    SearchError=sharedOpening?CurrentWorkerError:a.CurrentWorkerError};
                if(!sharedOpening && (ReferenceEquals(a,this)?liveAdvisor!.CurrentWorkerError:CurrentWorkerError) is {} other)
                    hudFrame=AddWarnings(hudFrame,new[]{(ReferenceEquals(a,this)?"实战搜索出错：":"开局搜索出错：")+other});
                hudFrame=AddWarnings(hudFrame,captureWarnings,tickError,playbackNotice);
                string? shareBoard=net is NetHostGameService?ShareBoard(room):null;
                var raw=resultsHidden?hudFrame:hudFrame with {PotionMenu=ChoiceMenu(room),LiveBoard=shareBoard,
                    BattleDeviations=net is NetHostGameService?BattleDeviations(room):null};
                bool liveGraphSettled=currentLive;
                HudPlan? openingRoute=null;
                // A forecast has no board witness. On a team it can reach a guest
                // after the host has switched routes, so only preview it during the deal.
                bool previewTurn=turnOpening && (room.Players.Count==1 ||
                    RunManager.Instance.ActionQueueSynchronizer.CombatState!=
                        MegaCrit.Sts2.Core.Entities.Multiplayer.ActionSynchronizerCombatState.PlayPhase);
                if(previewTurn && livePlan==null && captureWarnings.Length==0 && tickError==null)
                {
                    var candidates=new[]{
                        liveSide.CompletedRoundFor(routeTurn)?.Plan,
                        liveSide.roundAdvance is {Plan:{} forecast} && forecast.Start==routeTurn
                            ?forecast:null
                    };
                    foreach(var candidate in candidates)
                    {
                        if(candidate==null)continue;
                        var openingGraph=dependencyGraphs.Snapshot(candidate)
                            .FirstOrDefault(graph=>graph.Round==routeTurn && !graph.Conservative);
                        if(candidate.Party.Length>1 && openingGraph==null)continue;
                        openingRoute=candidate;
                        break;
                    }
                }
                if(root!=null && ReferenceEquals(board,room))
                    openingHistory.Record(meter,opening.Visits,opening,openingEnd?.RemainingEnemyHp);
                if(liveSide.root!=null && ReferenceEquals(liveSide.board,room))
                {
                    liveHistory.Record(liveSide.meter,liveSide.meter.NewActions,realtime,liveEnd?.RemainingEnemyHp);
                }
                // A menu can have its own search while the board meter is idle.
                // Read it once per update, before rendering the host and guest views.
                if(liveSide.ForecastMenu is {} forecastChoice)
                    liveHistory.Record(forecastChoice.MenuMeter,forecastChoice.MenuMeter.NewActions,null,null);
                if(nativeChoices.Count!=0 || openChoices.Count!=0 || potionHooks.Count!=0 || turnStartPending!=null)
                    foreach(var player in room.Players)
                        if(ChoiceFor(player.NetId) is {} activeChoice)
                            liveHistory.Record(activeChoice.MenuMeter,activeChoice.MenuMeter.NewActions,null,null);
                var openingProbe=raw.Hidden || openingMenuIds.Count==0?null:openingMenuProbe;
                if(openingProbe!=null)
                {
                    // Before combat actions, both summaries report the same opening-choice search for the whole team.
                    long visits=openingProbe.Meter.Actions;
                    liveHistory.Record(openingProbe.Meter,openingProbe.Meter.NewActions,null,null);
                    long rate=openingProbe.Meter.Rate(now,searchEnabled && !openingProbe.Finished && !Memory.Waiting());
                    raw=raw with {
                        Opening=raw.Opening is {} firstRow?firstRow with {Visits=visits,Rate=rate,WorkPending=false}:null,
                        Realtime=raw.Realtime is {} secondRow?secondRow with {Visits=visits,Rate=rate,WorkPending=false}:null};
                }
                HudFrame? publishedLive=null;
                HudFrame ForViewer(ulong viewer,bool live,PotionSelection first,PotionSelection second,bool local,int[]? requestedRounds,bool history)
                {
                    var pending=ChoiceFor(viewer);
                    bool showOpeningChoice=!earlyEndDeparture && !raw.Hidden && pending==null && !currentLive && choiceOpeningPlan!=null &&
                        !liveSide.routeDiverged && captureWarnings.Length==0 && tickError==null;
                    var viewerLivePlan=pending!=null?pending.Display:showOpeningChoice?choiceOpeningPlan:livePlan;
                    var frame=raw.Hidden?raw:raw with {Live=live,Plan=live?viewerLivePlan:openingPlan,ChoiceStatus=ChoiceStatusFor(viewer)};
                    if(showOpeningChoice)
                        frame=frame with {Realtime=frame.Opening,OpeningChoiceRoute=true,
                            OpeningReceipt=local?null:SharedOpeningReceipt()};
                    bool choosingOpening=pending==null && openingMenuIds.Keys.Any(menu=>menu.Owner==viewer);
                    if(!live && !choosingOpening && openingMenuIds.Count==0)
                        frame=frame with {PotionMenu=null,ChoiceStatus=ChoiceAdvice.Unknown};
                    if(!frame.Hidden && pending!=null && frame.Realtime is {} liveRow)
                    {
                        var display=pending.Display;
                        var party=display?.BattleParty??display?.Party??Array.Empty<HudSeat>();
                        // An in-flight selection is still part of the current move.
                        // Without a menu search its empty meter has no new root to report.
                        long menuWork=pending.MenuMeter.Actions;
                        bool keepRoot=menuWork==0 && (display!=null || !searchEnabled && liveSide.pausedWork!=null);
                        liveRow=liveRow with {Visits=keepRoot?liveRow.Visits:menuWork,
                            WorkPending=keepRoot?liveRow.WorkPending || display!=null && liveRow.Visits==0:
                                menuWork==0 && pending.MenuMeter.WorkPending,
                            Rate=keepRoot?liveRow.Rate:pending.MenuMeter.Rate(now,searchEnabled && SearchCapacity.OpeningPercent<100 &&
                                pending.Probe is {Finished:false} && !Memory.Waiting()),
                            Party=party,Pv=null,Round=routeTurn,End=display?.End,Outcome=display?.Outcome??"",
                            Discovered=display!=null && pending.Rendered is {} line?Compact(line.FoundAt):null,
                            MemoryWaiting=searchEnabled && Memory.Waiting(),Checking=false,Exhausted=false,MinimumLossProven=false,ZeroLossProven=false,
                            ProofPercent=null,ProofDone=0,ProofTotal=0,ProofBlocked=false,ProofCoverage=null};
                        frame=frame with {Realtime=liveRow,Plan=live?display:frame.Plan,State=live?"正在评估当前选牌":frame.State};
                    }
                    if(live && pending?.Probe?.Error is {} choiceError)
                        frame=frame with {SearchError=choiceError};
                    else if(pending==null && openingProbe?.Error is {} openingError)
                        frame=frame with {SearchError=openingError};
                    else if(pending==null && openingProbe!=null)
                        frame=frame with {State=openingProbe.Finished?"本次搜索已结束":searchEnabled?"搜索中":"等待搜索"};
                    frame=PotionView(frame,live,first,second,local,pending,openingPlan,viewerLivePlan);
                    if(!currentLive && pending==null && !showOpeningChoice)
                    {
                        bool captureRejected=captureWarnings.Length!=0 || tickError!=null;
                        frame=frame.HoldLive(captureRejected?LiveRouteHold.Unverified:LiveRouteHold.Settling);
                    }
                    bool showTurnOpening=!earlyEndDeparture && live && !frame.Hidden && pending==null && openingRoute!=null &&
                        Equals(second.Manual,livePotion.Manual);
                    if(showTurnOpening)frame=frame with {Plan=openingRoute,LiveBoard=null,TurnOpeningRoute=true};
                    if(live && pending?.Root is {} choiceRoot && frame.Plan is {} menuPlan)
                    {
                        var line=ReferenceEquals(menuPlan,pending.Display)?pending.Rendered:
                            pending.PotionRows.FirstOrDefault(option=>ReferenceEquals(option.Value.Result.Hud,menuPlan))?.Value.Line;
                        if(line is {Ending.Verified:true})dependencyGraphs.Track(menuPlan,choiceRoot,line);
                    }
                    // The skipped action remains in the battle record. A verified
                    // continuation through the actual end-turn menu is already new.
                    bool awaitingReplacement=earlyEndDeparture && !HasConfirmedEndContinuation(routeTurn) &&
                        pending is not {Action:MegaCrit.Sts2.Core.GameActions.EndPlayerTurnAction,
                            Rendered.HasVerifiedRoute:true,Display:not null,ActiveRecommendations.Length:>0};
                    bool diverged=awaitingReplacement || liveSide.routeDiverged && livePlan==null && pending==null;
                    if(awaitingReplacement && !frame.Hidden)
                        frame=frame.HoldLive(LiveRouteHold.Settling) with {EarlyEndDeparture=true};
                    if(diverged && frame.Realtime is {} departed)
                        frame=frame with {Plan=live?null:frame.Plan,Realtime=departed.WithoutRoute()};
                    // Only the host chooses between a pending replacement and the
                    // last verified order. A graph may finish between two sends.
                    // Still request each peer's own rounds and compute their cue.
                    var shared=!local && live && !diverged && !frame.Hidden && pending==null &&
                        !showTurnOpening && !showOpeningChoice ? publishedLive : null;
                    if(shared!=null)
                        frame=frame with {Plan=shared.Plan,Realtime=shared.Realtime,LiveBoard=shared.LiveBoard,
                            LiveHold=shared.LiveHold,Pv=shared.Pv};
                    var rounds=frame.Hidden || serialView?Array.Empty<int>():requestedRounds??Array.Empty<int>();
                    if(!serialView && showTurnOpening && !rounds.Contains(routeTurn))rounds=rounds.Prepend(routeTurn).Take(2).ToArray();
                    if(frame.Plan is {} displayedPlan && rounds.Any(round=>!HudRouteView.HasRound(displayedPlan,round)))
                        rounds=rounds.Where(round=>HudRouteView.HasRound(displayedPlan,round)).ToArray();
                    var graphs=new HudRoundGraph[rounds.Length];
                    for(int slot=0;slot<rounds.Length;slot++)
                    {
                        int round=rounds[slot];
                        bool settled=!live || pending!=null || liveGraphSettled || showOpeningChoice;
                        var graph=dependencyGraphs.Request(viewer,frame.Plan,round,out bool waiting,slot,settled);
                        bool restoring=archivedRoute is {} cached && ReferenceEquals(frame.Plan,cached.Saved.Hud);
                        bool updating=waiting || restoring && graph==null;
                        var failure=graph==null && !updating && frame.Plan is {} selectedPlan && selectedPlan.Party.Length>1
                            ?dependencyGraphs.Failure(selectedPlan,round):null;
                        graphs[slot]=new(round,graph,updating,failure?.Reason,failure?.OriginalOrderVerified==true,
                            Computing:settled && waiting);
                        if(live && liveGraphSettled && pending==null && round==routeTurn &&
                            graph is {Conservative:false} && frame.Plan is {} publishedPlan)
                            liveSide.RememberDisplayedRound(publishedPlan,graph,viewer,second.Manual==null);
                        if(failure is {OriginalOrderVerified:false})
                            frame=AddWarnings(frame,new[]{$"第{round}回合路线图生成失败：{failure.Reason}"});
                    }
                    for(int slot=rounds.Length;slot<2;slot++)dependencyGraphs.Cancel(viewer,slot);
                    var historyView=history && !frame.Hidden?(live?liveHistory:openingHistory).Snapshot(SearchCapacity.MemoryLimitMb,battleStartHp):null;
                    frame=frame with {SerialPartyMoves=serialView,Graphs=graphs,History=historyView,RouteDiverged=diverged,LiveHistoryRevision=liveHistoryRevision,
                        LiveChartVisits=frame.Hidden?null:liveHistory.Visits,
                        Executed=live && showOpeningChoice && choiceOpeningPlan!=null && OpeningGraph(choiceOpeningPlan) is {} openingGraph
                            ?OpeningProgress(room,openingGraph):live?PresentedSteps(frame.Plan):null,
                        LiveSettling=!diverged && (!liveGraphSettled || frame.LiveHold==LiveRouteHold.Settling)};
                    // A graph replacement on this board supersedes the pre-input carry.
                    // Keep that older proof for matching delayed actions, not for display.
                    if(shared!=null)
                        frame=frame with {Executed=shared.Executed,LiveSettling=shared.LiveSettling};
                    else if(frame.CanCarryRoute && currentLive && pending==null && second.Manual==null &&
                        startingRoute==null && frame.Plan!=null &&
                        ReferenceEquals(liveSide.recommendationsRoot,liveSide.root) &&
                        liveSide.displayedAutomatic.TryGetValue(viewer,out var recent))
                    {
                        if(recent!=null && recent.Proof.View.Round==routeTurn && frame.NeedsRouteGraph(routeTurn))
                            frame=frame.CarryPendingRounds(recent.Plan,recent.Proof.View,null,shareBoard,rounds,
                                dependencyGraphs.Snapshot(recent.Plan),frame.ReadyEnds);
                    }
                    else if(frame.CanCarryRoute && (startingRoute??presentedRoute) is {} progress &&
                        progress.Progress.Round==routeTurn)
                    {
                        var shownProgress=ChoiceAwareProgress(progress.Plan,progress.Progress);
                        if((room.Players.Count==1 || serialView) && frame.Plan==null)
                            frame=frame.CarryRoute(progress.Plan,shownProgress);
                        else if(progress.Proof is {} carried)
                            frame=frame.CarryPendingRounds(progress.Plan,carried.View,shownProgress,shareBoard,rounds,
                                dependencyGraphs.Snapshot(progress.Plan),progress.Origin.Party.Where(progress.Origin.IsReady)
                                    .Select(player=>player.NetId).ToArray());
                    }
                    // A partial graph can already have exposed a new plan. Never fall
                    // back to an older complete graph on the next replacement.
                    if(live && currentLive && startingRoute==null && pending==null && frame.Plan!=null &&
                        frame.LiveHold==LiveRouteHold.None && !frame.RouteDiverged && liveSide.root!=null)
                    {
                        liveSide.TrackRecommendationRoot();
                        if(!liveSide.displayedAutomatic.TryGetValue(viewer,out var shown) ||
                            !ReferenceEquals(shown?.Plan,frame.Plan) || second.Manual!=null)
                            liveSide.displayedAutomatic[viewer]=null;
                    }
                    if(local && live && currentLive && pending==null && !showOpeningChoice && !showTurnOpening &&
                        !frame.Hidden && !frame.RouteDiverged && frame.Plan!=null)
                        publishedLive=frame;
                    frame=liveChanges.Display(WithReadyEnds(frame),local,bridging && showOpeningChoice);
                    if(foreignCombatRules.Value)
                        frame=frame with {Opening=CombatRuleScope.WithoutProof(frame.Opening),
                            Realtime=CombatRuleScope.WithoutProof(frame.Realtime)};
                    if(bridging)return frame with {LiveSettling=true,BattleCue=null};
                    return serialView && room.Players.Count>1?frame:frame with {BattleCue=dependencyGraphs.NextBattleCue(frame,viewer)};
                }
                hudFrame=ForViewer(net.NetId,showLive,openingPotion,livePotion,true,RequestedGraphRounds(),WantsHistory);
                // The background verifier is optional when following the exact action order.
                if(net.Type is NetGameType.Host or NetGameType.Client)
                    dependencyGraphs.Request(LiveGraphWorker,hudFrame.OpeningChoiceRoute?choiceOpeningPlan:showLive?hudFrame.Plan:livePlan,
                        routeTurn,out _,settled:liveGraphSettled || hudFrame.OpeningChoiceRoute,interactive:false);
                if(net is NetHostGameService server)share?.Host(server,hudFrame,now,(viewer,h)=>
                    ForViewer(viewer,showLive,new(){Manual=openingPotion.Manual},new(){Manual=livePotion.Manual},
                        false,h.GraphRounds,h.History),broadcastRoutes,viewer=>{
                            dependencyGraphs.Cancel(viewer);
                            dependencyGraphs.Cancel(viewer,1);
                        });
            }
            else
            {
                appliedRemote=share?.Remote;
                hudFrame=appliedRemote??new(0,null,routeTurn,"等待房主共享","",true,false,null);
                if(hudFrame.TurnOpeningRoute && (!turnOpening ||
                    RunManager.Instance.ActionQueueSynchronizer.CombatState==
                        MegaCrit.Sts2.Core.Entities.Multiplayer.ActionSynchronizerCombatState.PlayPhase))
                    hudFrame=hudFrame.HoldLive(LiveRouteHold.Settling);
                string localBoard=ShareBoard(room);
                var checkedFrame=hudFrame.ForLocalBoard(routeTurn,localBoard);
                if(openingMenuIds.Count==1 && checkedFrame is {Live:true,Hidden:false,OpeningChoiceRoute:true,
                    OpeningReceipt:{} receipt,Plan:not null,LiveHold:LiveRouteHold.None,RouteDiverged:false})
                {
                    if(guestOpeningRoutes.Count>=32 && !guestOpeningRoutes.ContainsKey(receipt))
                        guestOpeningRoutes.Remove(guestOpeningRoutes.Keys.First());
                    guestOpeningRoutes[receipt]=checkedFrame with {History=null,CarriedRoutes=null,BattleCue=null};
                }
                // This menu's plan starts after the pick. Keep the verified suffix visible,
                // but never issue input for the old board while the host catches up.
                if(guestOpeningAnswer is {} accepted)
                {
                    if(!ReferenceEquals(room,accepted.Room) || routeTurn!=1 || now>accepted.Until ||
                        openingMenuIds.Count!=0 ||
                        !hudFrame.Live || !hudFrame.OpeningChoiceRoute || hudFrame.OpeningReceipt==null ||
                        hudFrame.LiveBoard!=accepted.Board || hudFrame.Hidden || hudFrame.RouteDiverged)
                        guestOpeningAnswer=null;
                    else if(checkedFrame.LiveHold==LiveRouteHold.WaitingForHost || hudFrame.OpeningReceipt!=accepted.Receipt)
                        checkedFrame=hudFrame.OpeningReceipt==accepted.Receipt?AfterOpeningAnswer(hudFrame):accepted.Frame;
                }
                hudFrame=KeepSharedGraph(checkedFrame,routeTurn,localBoard,now);
                if(hudFrame.CanCarryRoute && hudFrame.LiveHold==LiveRouteHold.Settling && hudFrame.PotionMenu==null)
                    hudFrame=hudFrame with {PotionMenu=ChoiceMenu(room)};
                hudFrame=WithReadyEnds(AddWarnings(hudFrame,captureWarnings,tickError));
                if(!hudFrame.Hidden && hudFrame.State!="主机已关闭广播")
                {
                    if(hudFrame.Live && (hudFrame.LiveHistoryRevision!=remoteHistoryRevision ||
                        hudFrame.LiveChartVisits==null && hudFrame.RouteDiverged && !remoteDiverged))
                    {
                        // A guest can miss the intermediate empty frame. The host's
                        // new history still marks a different comparison baseline.
                        lastDisplayedLoss=null;
                        remoteHistoryRevision=hudFrame.LiveHistoryRevision;
                        guestLiveHistory.Clear();
                        lastSharedLiveHistory=null;
                    }
                    if(hudFrame.Live)
                    {
                        remoteDiverged=hudFrame.RouteDiverged;
                        lastSharedLiveHistory=hudFrame.History??lastSharedLiveHistory;
                    }
                    var observed=hudFrame.Live?guestLiveHistory:guestOpeningHistory;
                    var row=hudFrame.Live?hudFrame.Realtime:hudFrame.Opening;
                    if(hudFrame.Plan!=null && !hudFrame.TurnOpeningRoute)
                    {
                        row??=new(hudFrame.Visits,null,hudFrame.Rate,hudFrame.Round,hudFrame.Plan.End,hudFrame.Plan.Party,hudFrame.Plan.Outcome);
                        observed.Record(hudFrame.Live?liveRemoteScope:openingRemoteScope,
                            hudFrame.Live?hudFrame.LiveChartVisits??row.Visits:row.Visits,row,
                            hudFrame.Plan.EndEnemyHp,hudFrame.TreeBytes);
                    }
                    if(WantsHistory && hudFrame.History==null)
                        hudFrame=hudFrame with {History=(hudFrame.Live?lastSharedLiveHistory:null)??observed.Snapshot(0,battleStartHp)};
                }
            }
            if(localSolver && (archiveError!=null || liveAdvisor!.archiveError!=null))
                hudFrame=AddWarnings(hudFrame,Array.Empty<string>(),archiveError,liveAdvisor!.archiveError);
        }
        if(FollowingHost && nativeSelection!=null && hudFrame is {NativeSearch:true})
            hudFrame=WithNativeChoices(room,hudFrame);
        // Several host revisions can collapse into one update. An improvement
        // over an unseen result may still be worse than the guest's last offer.
        if(FollowingHost && openingDeparture is {} submitted && ReferenceEquals(room,submitted.Room) &&
            hudFrame is {Hidden:false,OpeningChoiceRoute:false,RouteDiverged:false,Round:1,
                Realtime:{Checking:false,Outcome:"胜",Party.Length:>0} received} &&
            received.LossRevision!=submitted.Revision && received.Party.All(s=>s.ToEnd.HasValue))
        {
            bool worse=received.Party.Sum(s=>s.ToEnd!.Value)>submitted.Before;
            if(worse!=received.LossIncreased)
                hudFrame=hudFrame with {Realtime=received with {LossIncreased=worse}};
        }
        BindNativePrompts(room,net.NetId);
        if(NativeUi)
        {
            UpdateCombatHighlights(room,net.NetId,routeTurn,nativeSettled);
            var record=BattleRecord(room,routeTurn,nativeSettled,FollowingHost?hudFrame.BattleDeviations:null);
            bool solo=net.Type==NetGameType.Singleplayer;
            bool available=solo && (NativeBridge.Owns(room)
                ? !resultsHidden && searchEnabled && nativeSettled && NativeBridge.Playable(room,hudFrame)!=null
                : canSolve && PlaybackSelection()!=null || PlaybackMenu()!=null);
            if(window is {IsShown:true,Panel:{} detached})
            {
                detached.SetPlayback(solo,playback!=null,available);
                detached.Update(hudFrame,net.NetId,localSolver,canSolve || root!=null && SearchCapacity.OpeningPercent>0,routeTurn,
                    guestClient,net.Type==NetGameType.Host?broadcastRoutes:null,targetLabels,(nativeAction,nativeRevision),record,resultsHidden);
            }
            if(NCapstoneContainer.Instance?.CurrentCapstoneScreen is NCapstoneSubmenuStack)
                hud?.HideOverlay();
            else
            {
                hud??=CreateHud(null);
                hud.SetPlayback(solo,playback!=null,available);
                hud.Update(hudFrame,net.NetId,localSolver,canSolve || root!=null && SearchCapacity.OpeningPercent>0,
                    routeTurn,guestClient,net.Type==NetGameType.Host?broadcastRoutes:null,targetLabels,(nativeAction,nativeRevision),record,resultsHidden);
            }
        }
        else if(hud?.Visible==true)hud.Hide();
        if(FollowingHost && hudFrame!=null)share?.TraceDisplay(appliedRemote,hudFrame);
        if(hudFrame!=null)TraceHud(room,hudFrame);
        return false;
    }
}
