using System;
using System.Collections.Generic;
using System.Linq;
using CoopBots.Kernel;
using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes.Rooms;

namespace CoopSolver;
internal sealed partial class Advisor
{
    private InteractiveSearch? engine;
    private KernelSession? boundRoot;
    private string? CurrentWorkerError=>SearchPresentation?.Error??pausedRoute?.SuffixIssue;
    private int generation;
    private InteractiveSearch.Output? presentedSearch;
    private InteractiveSearch.Output? SearchPresentation =>
        engine!=null && root!=null && ReferenceEquals(boundRoot,root) && presentedSearch?.Generation==generation
            ? presentedSearch : null;
    private InteractiveSearch.Line? shownLine,lastPublication,pendingSuffix;
    // Keep displayed wins for immediate handoff, including lines with the same first input.
    // The battle exchange retains the compact recipes across later live positions.
    private readonly List<InteractiveSearch.Line> previousRecommendations=new();
    private sealed record DisplayedRound(HudPlan Plan,InteractiveSearch.Line Line,RouteGraphBook.VerifiedRound Proof);
    private readonly List<DisplayedRound> displayedRounds=new();
    private readonly Dictionary<ulong,DisplayedRound?> displayedAutomatic=new();
    private KernelSession? recommendationsRoot;
    private void ClearRecommendations()
    {
        previousRecommendations.Clear();
        displayedRounds.Clear();
        displayedAutomatic.Clear();
        recommendationsRoot=null;
    }

    private void TrackRecommendationRoot()
    {
        if(ReferenceEquals(recommendationsRoot,root))return;
        ClearRecommendations();
        recommendationsRoot=root;
    }

    private void RememberDisplayedRound(HudPlan plan,HudGraph graph,ulong viewer,bool automatic)
    {
        if(root==null || (owner??this).dependencyGraphs.PublishedRound(plan,root,graph) is not {} record)return;
        TrackRecommendationRoot();
        var shown=displayedRounds.Find(item=>ReferenceEquals(item.Proof,record.Proof));
        if(shown==null)
        {
            shown=new(plan,record.Line with {Trail=Array.Empty<KernelPlanningState>()},record.Proof);
            displayedRounds.Add(shown);
        }
        if(automatic)displayedAutomatic[viewer]=shown;
    }

    private void RememberRecommendation(InteractiveSearch.Line line)
    {
        if(!Follow && !sharedOpening)return;
        TrackRecommendationRoot();
        if(root==null || line.Ending is not {Verified:true} || line.Steps.Length<2)return;
        if(!line.Ending.Victory){
            if(root.Party.Count()<2)return;
            // Retain only a bounded set of fallback lines for in-flight team inputs.
            if(previousRecommendations.Count(x=>x.Ending?.Victory==false)>=6)
                previousRecommendations.RemoveAt(previousRecommendations.FindIndex(x=>x.Ending?.Victory==false));
        }
        previousRecommendations.Add(line with {Trail=Array.Empty<KernelPlanningState>()});
    }

    private bool MatchesInputPrefix(InteractiveSearch.Line line,KernelSession? origin)
    {
        if(completedInputs.Count==0 || completedInputs.Count>=line.Steps.Length)return false;
        for(int i=0;i<completedInputs.Count;i++)
            if(!completedInputs[i].Matches(line.Steps[i],origin))return false;
        return true;
    }

    private int[] startHp=Array.Empty<int>();
    private int startBottles;
    private Dictionary<uint,string> battleTargetNames=new();
    private Dictionary<uint,HudTargetLabel> battleTargetLabels=new();
    private readonly Dictionary<uint,Vector2> observedEnemyPositions=new();
    private CombatState? targetLabelBattle;
    private Dictionary<uint,string> targetNames=>(owner??this).battleTargetNames;
    private Dictionary<uint,HudTargetLabel> targetLabels=>(owner??this).battleTargetLabels;
    private string liveMessage="",lastTrim="";
    private bool pendingCheckVisible,routeDiverged,pendingInputMatched;
    private HudPlan? transitionPlan;

    private void RejectLiveRoute(bool deviated=true)
    {
        if(deviated && transitionPlan is {} prior)
        {
            var controller=owner??this;
            controller.StopPlaybackForDeparture();
            if(prior.Outcome is "胜" or "败")controller.liveChanges.Depart(prior.TeamLoss,prior.Outcome);
            controller.ClearLiveHistory();
        }
        routeDiverged|=deviated && transitionPlan!=null;
        (owner??this).presentedRoute=null;
        transitionPlan=null;pendingCheckVisible=false;shownLine=pendingSuffix=null;orderedMove=null;savedResult=null;
        pendingInputMatched=false;
        liveMessage=deviated?"实战偏离原路线":"正在搜索当前盘面";
        if(owner!=null)owner.nextHud=0;
    }

    private void CaptureLabels(CombatState state)
    {
        var controller=owner??this;
        if(!ReferenceEquals(controller.targetLabelBattle,state))
        {
            controller.targetLabelBattle=state;
            controller.observedEnemyPositions.Clear();
        }

        var ordered=state.Enemies.Where(enemy=>enemy.IsAlive)
            .Select(enemy=>(enemy,point:NCombatRoom.Instance?.GetCreatureNode(enemy)?.Hitbox.GetGlobalRect().GetCenter()))
            .OrderBy(item=>item.point?.X).ThenBy(item=>item.point?.Y).ToArray();
        foreach(var (enemy,point) in ordered)
            if(enemy.CombatId is uint id && point.HasValue)controller.observedEnemyPositions[id]=point.Value;
        bool positioned=ordered.All(item=>item.point.HasValue);
        var names=new Dictionary<uint,string>();
        var labels=new Dictionary<uint,HudTargetLabel>();
        for(int i=0;i<ordered.Length;i++)
        {
            var (enemy,point)=ordered[i];
            if(enemy.CombatId is not uint id)continue;
            string name=enemy.Name.ToString();
            if(ordered.Length==1){names[id]=name;labels[id]=new(null,name);continue;}
            if(!positioned){names[id]=name+"（站位待确认）";continue;}
            bool left=i+1<=ordered.Length-i;
            int rank=left?i+1:ordered.Length-i;
            var column=ordered.Where(item=>Math.Abs(item.point!.Value.X-point!.Value.X)<20)
                .OrderBy(item=>item.point!.Value.Y).ToArray();
            int? row=column.Length>1?Array.FindIndex(column,item=>item.enemy==enemy)+1:null;
            var position=new HudPosition(left,rank,row);
            names[id]=$"{name}（{(left?"左":"右")}{rank}{(row is int n?$"上{n}":"")}）";
            labels[id]=new(position.Label(),name);
        }
        if(!Ui.SameTargetNames(names,targetNames))controller.battleTargetNames=names;
        if(!Ui.SameTargetNames(labels,targetLabels))controller.battleTargetLabels=labels;
    }

    private sealed record OrderedMove(HudPlan Plan,InteractiveSearch.Line Original,KernelSession Origin,
        RouteGraphBook.VerifiedRound? Turn,int[] Consumed,InteractiveSearch.Line Tail,KernelSession Observed);
    private OrderedMove? orderedMove;
    private sealed record OpeningCursor(InteractiveSearch.Line Line,KernelSession At,int Used);
    private OpeningCursor? openingCursor;
    private KernelSession? openingGuideRoot;
    private readonly List<InteractiveSearch.Line> openingGuides=new();

    private void RememberOpeningGuide(InteractiveSearch.Line line)
    {
        if(Follow || root==null)return;
        if(!ReferenceEquals(openingGuideRoot,root))
        {openingGuides.Clear();openingGuideRoot=root;}
        openingGuides.Add(line);
        if(openingGuides.Count>6)openingGuides.RemoveAt(0);
    }
    private OrderedMove? ConfirmedOrder=>orderedMove is {} order && ReferenceEquals(order.Observed,root) &&
        (pausedRoute?.OrderConfirmed==true ||
            SearchPresentation is {OrderConfirmed:true})?order:null;

    private static int[]? ConsumeOrder(InteractiveSearch.Line original,RouteGraphBook.VerifiedRound turn,
        IReadOnlyList<int> previous,IEnumerable<Played> played,KernelSession origin)
    {
        var used=new HashSet<int>(previous);var next=previous.ToList();
        var actions=turn.View.Actions;
        foreach(var input in played)
        {
            HudGraphAction? candidate=null;
            foreach(var a in actions)
                if(!used.Contains(a.Step) && original.Steps[a.Step].Player.NetId==input.Seat)
                {candidate=a;break;}
            if(candidate==null || !input.Matches(original.Steps[candidate.Step],origin))return null;
            var step=original.Steps[candidate.Step];
            // The recorded closer's incoming edges represent the side barrier.
            // A readiness click is legal earlier once that seat's actions are done.
            if(!(step.EndTurn && StartsTurn(step)) &&
                turn.Entry.Graph.Dependencies.Any(edge=>edge.After==candidate.Step && !used.Contains(edge.Before)))return null;
            used.Add(candidate.Step);next.Add(candidate.Step);
        }
        return next.Count>previous.Count?next.ToArray():null;
    }

    private bool PrepareOrderedMove(KernelSession actual,KernelSession previous,HudPlan? earlierPlan,OrderedMove? active,bool terminal)
    {
        if(completedInputs.Count==0 || owner==null)return false;
        bool Eligible(InteractiveSearch.Line candidate)=>(candidate.Ending is {Verified:true})==terminal;
        // A cached graph can predate a better line that was displayed before
        // its graph finished. Compare compatible lines once, on a departure
        // only. Without a graph only accept exact order or a ready click by
        // someone whose first remaining move was already EndTurn.
        if(terminal && active==null && earlierPlan!=null && previous.Party.Count()>1 &&
            owner.livePotion.Manual==null && ReferenceEquals(recommendationsRoot,previous) &&
            completedInputs.Any(input=>!input.FollowedShownGuide) &&
            (shownLine==null || !MatchesInputPrefix(shownLine,previous)))
        {
            InteractiveSearch.Line? best=null;
            RouteGraphBook.VerifiedRound? proof=null;
            var plan=earlierPlan;
            foreach(var prior in displayedRounds)
            {
                if(prior.Line.Ending is not {Verified:true} || prior.Proof.Entry.Round.Start!=0 ||
                    best!=null && RouteComparison.CompareRecommendedLines(prior.Line,best)<=0 ||
                    ConsumeOrder(prior.Line,prior.Proof,Array.Empty<int>(),completedInputs,previous)==null)continue;
                best=prior.Line;proof=prior.Proof;plan=prior.Plan;
            }
            foreach(var prior in previousRecommendations)
            {
                if(prior.Ending is not {Verified:true} || best!=null && RouteComparison.CompareRecommendedLines(prior,best)<=0)
                    continue;
                if(!MatchesInputPrefix(prior,previous) && !(completedInputs is [{Kind:"end"}] &&
                    ConsumeLanePrefixes(prior,previous,Array.Empty<int>(),completedInputs)!=null))continue;
                best=prior;proof=null;plan=earlierPlan;
            }
            if(best!=null && (shownLine?.Ending is not {Verified:true} ||
                ConsumeLanePrefixes(shownLine,previous,Array.Empty<int>(),completedInputs)==null ||
                RouteComparison.CompareRecommendedLines(best,shownLine)>0) &&
                ContinueOrderedMove(actual,plan,best,previous,proof,Array.Empty<int>()))return true;
        }
        // A carried graph may be from an older recommendation with the same
        // first move. Never replace a matching winning line with that suffix.
        if(terminal && active==null && shownLine is {Ending.Verified:true,Ending.Victory:true} winner &&
            MatchesInputPrefix(winner,previous) && owner.presentedRoute is {Line:{} carried} &&
            !ReferenceEquals(carried,winner) && RouteComparison.CompareRecommendedLines(winner,carried)>0)
            return false;
        if(owner.presentedRoute is {Line:{} displayed,Proof:{} certificate} presented &&
            Eligible(displayed) && ReferenceEquals(presented.Origin,previous) &&
            ContinueOrderedMove(actual,presented.Plan,displayed,previous,certificate,Array.Empty<int>()))return true;
        if(active!=null && Eligible(active.Original) && ReferenceEquals(active.Observed,previous) && ReferenceEquals(active.Tail,shownLine) &&
            ContinueOrderedMove(actual,active.Plan,active.Original,active.Origin,active.Turn,active.Consumed,
                active.Tail.OrderProof?.PlayedCards))return true;
        if(earlierPlan!=null && shownLine!=null && Eligible(shownLine) &&
            owner.dependencyGraphs.TryGet(earlierPlan,previous,shownLine,previous.TurnNumber,out var found) &&
            found is {Entry:{Graph:{Verified:true},Round:{Start:0}}} &&
            ContinueOrderedMove(actual,earlierPlan,shownLine,previous,found,Array.Empty<int>()))return true;
        // A prior plan can share the same first card but have a worse ending.
        // Preserve the current verified prefix even when its graph is unavailable.
        if(terminal && shownLine is {HasVerifiedRoute:true} current)
        {
            if(MatchesInputPrefix(current,previous))return false;
            if(earlierPlan!=null &&
                ContinueOrderedMove(actual,earlierPlan,current,previous,null,Array.Empty<int>()))return true;
        }
        if(ReferenceEquals(recommendationsRoot,previous))
            for(int i=displayedRounds.Count-1;i>=0;i--)
            {
                var prior=displayedRounds[i];
                if(Eligible(prior.Line) && prior.Proof.Entry.Round.Start==0 &&
                    ContinueOrderedMove(actual,prior.Plan,prior.Line,previous,prior.Proof,Array.Empty<int>()))return true;
            }
        if(earlierPlan!=null && ReferenceEquals(recommendationsRoot,previous))
        {
            for(int i=previousRecommendations.Count-1;i>=0;i--)
            {
                var prior=previousRecommendations[i];
                if(Eligible(prior) && !ReferenceEquals(prior,shownLine) &&
                    ContinueOrderedMove(actual,earlierPlan,prior,previous,null,Array.Empty<int>()))return true;
            }
        }
        return false;
    }

    private bool ContinueOrderedMove(KernelSession actual,HudPlan plan,InteractiveSearch.Line line,KernelSession origin,
        RouteGraphBook.VerifiedRound? round,int[] consumed,InteractiveSearch.PlayedCopy?[]? previousCopies=null)
    {
        var used=round!=null ? ConsumeOrder(line,round,consumed,completedInputs,origin)
            : ConsumeLanePrefixes(line,origin,consumed,completedInputs);
        if(used==null || used.Length>=line.Steps.Length)return false;
        var taken=used.ToHashSet();
        var keep=Enumerable.Range(0,line.Steps.Length).Where(i=>!taken.Contains(i)).ToArray();
        var steps=BindTurnBoundary(line,used,keep,out var recipes);
        var copies=(previousCopies??new InteractiveSearch.PlayedCopy?[consumed.Length])
            .Concat(completedInputs.Select(input=>input.Kind=="card"?new InteractiveSearch.PlayedCopy(input.Physical,input.Copy):null))
            .ToArray();
        var proof=new InteractiveSearch.OrderedPrefixProof(origin,used.Select(i=>steps[i]).ToArray(),
            used.Select(i=>recipes.ElementAtOrDefault(i)).ToArray(),copies);
        var tail=line with {Steps=keep.Select(i=>steps[i]).ToArray(),
            Recipes=keep.Select(i=>recipes.ElementAtOrDefault(i)).ToArray(),
            Trail=Array.Empty<KernelPlanningState>(),Kills=null,Rounds=null,FirstHp=null,
            BridgeAfter=0,JoinProof=null,RequireJoin=false,OrderProof=proof,
            RequireSameEnding=round==null && line.Ending is {Verified:true}};
        if(RouteTrace.Detailed)TraceRoute(board,"ordered_replay_input",new {
            used,expected=line.Ending?.PostCombatHp,current=shownLine?.Ending?.PostCombatHp,
            carried=owner?.presentedRoute?.Line?.Ending?.PostCombatHp,active=consumed.Length,
            matched=ReferenceEquals(line,shownLine),steps=tail.Steps.Length});
        orderedMove=new(plan,line,origin,round,used,tail,actual);
        transitionPlan=plan;
        ClearRecommendations();
        shownLine=pendingSuffix=tail;savedResult=null;pendingCheckVisible=true;
        pendingInputMatched=true;
        lastTrim=liveMessage="正在核对实际操作后的余线";
        return true;
    }

    private static int[]? ConsumeLanePrefixes(InteractiveSearch.Line line,KernelSession origin,
        IReadOnlyList<int> consumed,IReadOnlyList<Played> inputs)
    {
        int boundary=Array.FindIndex(line.Steps,StartsTurn);
        int length=boundary<0?line.Steps.Length:boundary+1;
        var remaining=Enumerable.Range(0,length).Except(consumed).ToList();
        var used=consumed.ToList();
        foreach(var input in inputs)
        {
            int index=remaining.FindIndex(i=>line.Steps[i].Player.NetId==input.Seat);
            if(index<0 || !input.Matches(line.Steps[remaining[index]],origin))return null;
            used.Add(remaining[index]);
            remaining.RemoveAt(index);
        }
        return used.ToArray();
    }

    private static KernelTeamSearch.Action[] BindTurnBoundary(InteractiveSearch.Line line,
        int[] used,int[] remaining,out TreeStep?[] recipes)
    {
        var original=line.Steps;
        recipes=line.Recipes;
        int boundary=Array.FindIndex(original,StartsTurn);
        if(boundary<0 || !original[boundary].EndTurn || !used.Contains(boundary))return original;
        // The same side transition belongs to the last actual readiness input,
        // including a teammate whose input has yet to happen.
        int closing=used.Concat(remaining).Last(i=>i<=boundary && original[i].EndTurn);
        if(closing==boundary)return original;
        var steps=(KernelTeamSearch.Action[])original.Clone();
        recipes=(TreeStep?[])recipes.Clone();
        steps[boundary]=original[boundary] with {TurnStartChoices=original[closing].TurnStartChoices};
        steps[closing]=original[closing] with {TurnStartChoices=original[boundary].TurnStartChoices};
        if(boundary<recipes.Length)recipes[boundary]=null;
        if(closing<recipes.Length)recipes[closing]=null;
        return steps;
    }

    // A teammate can reopen an already ready player as a side effect of a
    // recommended action. Repair the missing ready input, then verify the
    // entire remainder on the captured board. Never reuse the old proof.
    private InteractiveSearch.Line? ReopenedSuffix(KernelSession previous,KernelSession fresh)
    {
        if(previous.TurnNumber!=fresh.TurnNumber || previous.Party.Count<2 ||
            shownLine is not {Ending:{Verified:true,Victory:true}} line ||
            !completedInputs.Any(x=>x.Kind=="undo"))return null;
        var moves=completedInputs.Where(x=>x.Kind!="undo").ToArray();
        if(moves.Length==0 || moves.Any(x=>x.Kind is not ("card" or "potion")))return null;
        var used=ConsumeLanePrefixes(line,previous,[],moves);
        if(used==null || used.Length>=line.Steps.Length || !used.Order().SequenceEqual(Enumerable.Range(0,used.Length)))return null;
        var reopened=previous.Party.Where(p=>previous.IsReady(p) && !fresh.IsReady(p)).ToArray();
        if(reopened.Length==0 || !reopened.Select(p=>p.NetId).ToHashSet().SetEquals(
            completedInputs.Where(x=>x.Kind=="undo").Select(x=>x.Seat)))return null;
        var rest=TrimRoundSuffix(line,used.Length,requireSameEnding:false);
        // These ready inputs must not advance the turn. The original closing
        // action retains all of its draw/selection evidence.
        if(!fresh.Party.Any(p=>!fresh.IsReady(p) && !reopened.Contains(p) && fresh.Hp(p.Creature)>0))return null;
        int round=((CoopBots.Kernel.Vendor.SimulatedCombatState)fresh.Simulator.State.CombatState).RoundNumber;
        var stay=new KernelTurnStartChoiceContract(round,round,new Dictionary<ulong,int>(),true,[]);
        var ready=reopened.Select(p=>new KernelTeamSearch.Action(p,null,null,EndTurn:true){TurnStartChoices=stay}).ToArray();
        return rest with {Steps=[..ready,..rest.Steps],Recipes=[..new TreeStep?[ready.Length],..rest.Recipes],VerifiedPrefix=false};
    }

    private void ReconcileLive(KernelSession fresh,KernelSession? previousRoot)
    {
        var current=shownLine;
        ReconcileInputs(fresh,previousRoot);
        // A still-visible older graph can match the physical copy just played,
        // while a better line on this same board named another copy. Only the
        // observed action is final. Try the better continuation independently.
        if(previousRoot==null || fresh.TurnNumber!=previousRoot.TurnNumber ||
            owner?.livePotion.Manual!=null || routeDiverged || !pendingInputMatched ||
            completedInputs is not [{Kind:"card",FollowedShownGuide:true} input] ||
            current is not {Ending:{Verified:true,Victory:true}} ||
            pendingSuffix is not {Ending.Verified:true,MenuAlternative:null} tail ||
            RouteComparison.CompareRecommendedLines(current,tail)<=0 ||
            ReferenceEquals(current.Ending,tail.Ending))return;
        var alternate=ObservedCardSuffix(current,input,fresh);
        if(alternate==null)return;
        var combined=tail with {MenuAlternative=alternate};
        if(orderedMove is {} move && ReferenceEquals(move.Tail,tail))orderedMove=move with {Tail=combined};
        if(ReferenceEquals(shownLine,tail))shownLine=combined;
        pendingSuffix=combined;
        if(RouteTrace.Detailed)TraceRoute(board,"observed_card_suffix",new {
            primary=tail.Ending.PostCombatHp,alternative=current.Ending.PostCombatHp});
    }

    private static InteractiveSearch.Line? ObservedCardSuffix(InteractiveSearch.Line line,Played input,KernelSession fresh)
    {
        int index=Array.FindIndex(line.Steps,s=>s.Player.NetId==input.Seat || StartsTurn(s));
        if(index<0 || line.Steps.Length<2)return null;
        var step=line.Steps[index];
        if(step.Player.NetId!=input.Seat || step.Card?.Id.Entry!=input.Id || step.Target?.CombatId!=input.Target)return null;
        var rest=TrimRoundSuffix(line,0,false);
        var steps=rest.Steps.Where((_,i)=>i!=index).ToArray();
        var recipes=rest.Recipes.Where((_,i)=>i!=index).ToArray();
        // If the next action was going to use the copy actually consumed,
        // propose the remaining copy instead. Never infer its cost or effect.
        int next=Array.FindIndex(steps,s=>s.Player.NetId==input.Seat || StartsTurn(s));
        if(next>=0 && steps[next].Player.NetId==input.Seat && steps[next].Card?.Id.Entry==input.Id &&
            input.Copy is {} copy && steps[next].CardStateKey==copy.Key && copy.Key!=step.CardStateKey &&
            fresh.FindSimulatedCardByKey(step.Player,copy.Key,0)==null &&
            fresh.Hand(step.Player).FirstOrDefault(c=>fresh.CardStateKey(c)==step.CardStateKey) is {} remaining)
        {
            steps[next]=steps[next] with {Card=remaining,CardStateKey=step.CardStateKey,CardStateOccurrence=0};
            if(next<recipes.Length && recipes[next] is {Move.Kind:MoveKind.Card} recipe)
                recipes[next]=recipe with {Move=recipe.Move with {Key=step.CardStateKey}};
        }
        return rest with {Steps=steps,Recipes=recipes};
    }

    private void ReconcileInputs(KernelSession fresh,KernelSession? previousRoot)
    {
        CancelPausedRoute();
        var earlierPlan=savedResult?.Hud??transitionPlan;
        if(displayedPotion?.Line is {} selected && ReferenceEquals(potionRoot,previousRoot))
        {shownLine=selected;earlierPlan=displayedPotion.Result.Hud;}
        var activeOrder=orderedMove;orderedMove=null;
        RouteDependencies.Edge[]? dependencies=null;
        if(previousRoot!=null && earlierPlan!=null && shownLine!=null &&
            (owner??this).dependencyGraphs.TryGet(earlierPlan,previousRoot,shownLine,previousRoot.TurnNumber,out var verifiedRound) &&
            verifiedRound?.Entry.Round.Start==0)
            dependencies=verifiedRound.Entry.Graph.Dependencies;
        bool canDeviate=HasDepartureEvidence(shownLine,previousRoot,completedInputs,dependencies);
        pendingSuffix=null;lastPublication=null;pendingCheckVisible=false;pendingInputMatched=!canDeviate;lastTrim="";
        transitionPlan=earlierPlan;
        var actual=fresh.PlanningState(fresh.Party.Select(p=>p.NetId));
        AdvanceOpeningCursor(fresh,previousRoot,actual);
        if(owner is {} controller)
        {
            foreach(var undo in completedInputs.Where(input=>input.Kind=="undo"))
            {
                if(!controller.beforeReady.Remove(undo.Seat,out var before) ||
                    before.Root.TurnNumber!=fresh.TurnNumber ||
                    !before.Root.PlanningState(fresh.Party.Select(p=>p.NetId)).Matches(actual))continue;
                // Restore the verified route and its graph at the exact board
                // that was active before the reversible ready action.
                root=before.Root;
                savedResult=before.Result;shownLine=pendingSuffix=before.Line;
                if(before.Result.Hud is {} restoredPlan && before.Line is {} restored &&
                    controller.dependencyGraphs.TryGet(restoredPlan,before.Root,restored,
                    fresh.TurnNumber,out var verified) && verified!=null)
                    controller.presentedRoute=new(restoredPlan,before.Root,new(fresh.TurnNumber,Array.Empty<int>()),restored,verified);
                foreach(var reopened in completedInputs.Where(input=>input.Kind=="undo"))
                    controller.beforeReady.Remove(reopened.Seat);
                transitionPlan=null;routeDiverged=false;liveMessage="";
                if(ReferenceEquals(before.Root,controller.root) && stamp==controller.stamp &&
                    capturedWitness==controller.openingWitness)
                {
                    // Undo returned to the opening position, whose worker
                    // already owns the matching graph and its current count.
                    controller.sharedOpening=true;
                    controller.initialActionId=MegaCrit.Sts2.Core.Runs.RunManager.Instance.ActionQueueSet.NextActionId;
                    controller.revision=KernelSession.LiveRevision;
                    running=followWanted=false;
                    activeTime.Stop();
                    engine?.Release();
                    engine=null;
                }
                controller.nextHud=0;
                return;
            }
        }
        if(!canDeviate && previousRoot!=null && ReopenedSuffix(previousRoot,fresh) is {} reopenedLine)
        {
            ClearRecommendations();
            shownLine=pendingSuffix=reopenedLine;
            savedResult=null;
            pendingCheckVisible=pendingInputMatched=true;
            lastTrim=liveMessage="正在核对重新行动后的路线";
            TraceRoute(board,"reopened_suffix",new {turn=fresh.TurnNumber,steps=reopenedLine.Steps.Length});
            return;
        }
        var menuCandidate=capturedWitness==null?null:owner?.exchange?.MenuSuffix(capturedWitness,owner.livePotion.Manual?.Key);
        // An in-order solo prefix needs no multiplayer reordering proof.
        // Replay the remaining steps at the observed root, without the old
        // graph, inventory baseline, or packed result from before the input.
        if(fresh.Party.Count==1 && previousRoot!=null && completedInputs.Count>0 && owner?.livePotion.Manual==null)
        {
            var solo=owner?.presentedRoute is {Line:{} visible} view && ReferenceEquals(view.Origin,previousRoot)
                && visible.Ending is {Verified:true,Victory:true} && MatchesInputPrefix(visible,previousRoot)
                ? visible : shownLine;
            InteractiveSearch.Line? remainder=null;
            if(solo is {Ending:{Verified:true,Victory:true}} && MatchesInputPrefix(solo,previousRoot))
                remainder=TrimRoundSuffix(solo,completedInputs.Count,requireSameEnding:false);
            else if(openingCursor is {} cursor && ReferenceEquals(cursor.At,fresh) &&
                cursor.Line.Ending is {Verified:true,Victory:true} && cursor.Used<cursor.Line.Steps.Length)
                remainder=TrimRoundSuffix(cursor.Line,cursor.Used,requireSameEnding:false);
            if(remainder!=null)
            {
                ClearRecommendations();
                // The menu search may have only found a defeat. Compare both
                // after replay, never let the first cached answer erase a win.
                var alternative=menuCandidate??(completedInputs is [{ConfirmedMenu:{} receipt}] &&
                    receipt.Steps.Length>1 ? TrimRoundSuffix(receipt,1,false) : null);
                shownLine=pendingSuffix=remainder with {MenuAlternative=alternative};
                savedResult=null;
                pendingCheckVisible=pendingInputMatched=true;
                lastTrim=liveMessage="正在核对实际操作后的余线";
                return;
            }
        }
        // A menu result is a second candidate, even when the chosen action
        // was played ahead of independent teammate actions. Replay both.
        if(fresh.Party.Count>1 && previousRoot!=null && completedInputs.Count>0 &&
            (menuCandidate!=null || completedInputs is [{ConfirmedMenu:not null}]))
        {
            var alternative=menuCandidate??(completedInputs is [{ConfirmedMenu:{} receiptLine}] &&
                receiptLine.Steps.Length>1 ? TrimRoundSuffix(receiptLine,1,false) : null);
            if(PrepareOrderedMove(fresh,previousRoot,earlierPlan,activeOrder,terminal:true))
            {
                if(orderedMove is {} move && alternative!=null)
                {
                    var combined=move.Tail with {MenuAlternative=alternative};
                    orderedMove=move with {Tail=combined};
                    shownLine=pendingSuffix=combined;
                }
                TraceRoute(board,"menu_ordered_suffix",new {steps=pendingSuffix?.Steps.Length,other=alternative?.Steps.Length});
                return;
            }
            if(shownLine is {Ending:{Verified:true,Victory:true}} priorWin && MatchesInputPrefix(priorWin,previousRoot))
            {
                ClearRecommendations();
                shownLine=pendingSuffix=TrimRoundSuffix(priorWin,completedInputs.Count,false) with {MenuAlternative=alternative};
                savedResult=null;pendingCheckVisible=pendingInputMatched=true;
                lastTrim=liveMessage="正在核对选牌后的余线";
                return;
            }
        }
        if(menuCandidate is {} chosen)
        {
            ClearRecommendations();
            shownLine=pendingSuffix=chosen;savedResult=null;pendingCheckVisible=true;
            pendingInputMatched=true;
            liveMessage="正在核对选牌后的余线";return;
        }
        if(completedInputs is [{ConfirmedMenu:{} confirmed}])
        {
            // A selection receipt identifies the chosen option. A teammate
            // can still have acted since this route's menu was evaluated.
            var afterChoice=confirmed.Trail.FirstOrDefault();
            // A potion or discovery creates new native card objects. Check the
            // identities of pre-existing cards and all card states, then replay
            // the continuation on the real board with its newly created cards.
            if(afterChoice!=null && (afterChoice.Matches(actual) || previousRoot!=null &&
                afterChoice.Matches(actual,previousRoot.PlanningState(fresh.Party.Select(p=>p.NetId)).CardIdentities())))
            {
                ClearRecommendations();
                pendingSuffix=shownLine=TrimRoundSuffix(confirmed,1,requireSameEnding:false);
                savedResult=null;routeDiverged=false;pendingCheckVisible=pendingInputMatched=true;
                liveMessage="正在核对选牌后的余线";
                return;
            }
            TraceRoute(board,"menu_route_position_changed",new {difference=afterChoice?.FirstMismatch(actual)});
        }
        if(previousRoot!=null)
        {
            if(TryReadyBeforeVictory(fresh,previousRoot,earlierPlan))
            {
                routeDiverged=false;
                return;
            }
            if(PrepareOrderedMove(fresh,previousRoot,earlierPlan,activeOrder,terminal:true))return;
        }
        int used=0;
        if(shownLine!=null && activeOrder==null)
            for(int i=0;i<shownLine.Trail.Length && i+1<shownLine.Steps.Length;i++)
                if(shownLine.Trail[i].Matches(actual)){used=i+1;break;}
        if(used==0 && ReferenceEquals(recommendationsRoot,previousRoot) &&
            (shownLine is not {Ending.Verified:true} || !MatchesInputPrefix(shownLine,previousRoot)))
        {
            var earlier=previousRecommendations.LastOrDefault(line=>line.Ending?.Victory==true && MatchesInputPrefix(line,previousRoot))
                ??previousRecommendations.LastOrDefault(line=>MatchesInputPrefix(line,previousRoot));
            if(earlier!=null)shownLine=earlier;
        }
        // Try the verified opening win before accepting a speculative prefix.
        if(shownLine is not {Ending.Verified:true} && TryContinueOpeningRoute())return;
        if(shownLine==null)
        {
            if(previousRoot!=null && PrepareOrderedMove(fresh,previousRoot,earlierPlan,activeOrder,terminal:false))return;
            ClearRecommendations();
            if(transitionPlan!=null)RejectLiveRoute(deviated:false);
            else {savedResult=null;liveMessage="正在搜索当前盘面";}
            return;
        }
        bool exact=used>0;
        if(!exact && activeOrder==null && MatchesInputPrefix(shownLine,previousRoot))
        {
            used=completedInputs.Count;
            if(used<=shownLine.Trail.Length && shownLine.Trail[used-1].FirstMismatch(actual) is {} difference)
            {
                TraceRoute(board,"route_state_mismatch",new {difference,matchedSteps=used});
                if(owner?.ReplayDirectory is {} directory)RecordDrift(directory,difference);
            }
        }
        if(used>0)
        {
            ClearRecommendations();
            var rest=shownLine with {Kills=null,Rounds=null,Steps=shownLine.Steps.Skip(used).ToArray(),Trail=shownLine.Trail.Skip(used).ToArray(),Recipes=shownLine.Recipes.Skip(used).ToArray(),FirstHp=null};
            savedResult=null;shownLine=rest;pendingSuffix=rest;pendingCheckVisible=true;
            pendingInputMatched=true;
            lastTrim=liveMessage=$"已执行 {used} 步，"+(exact?"盘面匹配，复核余线":"动作匹配，复核余线");
            return;
        }
        if(TryContinueOpeningRoute())return;
        if(previousRoot!=null && PrepareOrderedMove(fresh,previousRoot,earlierPlan,activeOrder,terminal:false))return;
        ClearRecommendations();
        // Test one nearby alternative only when the player actually deviates.
        // No end-turn, forced choice or potion is crossed, and an ambiguous
        // duplicate is never removed by guessing. All remaining steps are replayed.
        if(completedInputs.Count==1 && completedInputs[0].Kind=="card")
        {
            int at=-1;
            for(int i=0;i<shownLine.Steps.Length;i++)
            {
                var step=shownLine.Steps[i];
                if(step.Card==null || step.Choices is {Count:>0} || step.TurnStartChoices is { } t &&
                    (t.StartsPlayerPhase || t.Choices.Count!=0))break;
                if(!completedInputs[0].Matches(step,previousRoot))continue;
                if(at>=0){at=-1;break;}
                at=i;
            }
            if(at>0)
            {
                var original=shownLine;
                var keep=Enumerable.Range(0,original.Steps.Length).Where(i=>i!=at).ToArray();
                pendingSuffix=original with {Steps=keep.Select(i=>original.Steps[i]).ToArray(),
                    Recipes=keep.Select(i=>i<original.Recipes.Length?original.Recipes[i]:null).ToArray(),
                    Trail=Array.Empty<KernelPlanningState>(),FirstHp=null,BridgeAfter=at,
                    JoinProof=at<original.Trail.Length?original.Trail[at]:null};
                shownLine=pendingSuffix;savedResult=null;pendingCheckVisible=true;
                lastTrim=liveMessage=$"提前执行第 {at+1} 步，正在从现盘试接余线";
                // Keep the previous line marked as reference until the bridge
                // succeeds; its old endpoint is not a prediction for the deviation.
                return;
            }
        }
        var readyOnly=shownLine is {Ending:{Verified:true,Victory:true}} candidate && previousRoot?.TurnNumber==fresh.TurnNumber &&
            GoalResult.For(candidate.Ending) is {Kind:CombatGoal.Training,Escaped:false} &&
            completedInputs is [{Kind:"card"}] && candidate.Steps.All(step=>step.EndTurn)?candidate:null;
        RejectLiveRoute(deviated:canDeviate);
        if(readyOnly!=null)
        {
            pendingSuffix=readyOnly with {Trail=Array.Empty<KernelPlanningState>(),RoundReplay=null,FirstHp=null,
                Kills=null,Rounds=null,Formations=null,BridgeAfter=0,JoinProof=null,RequireJoin=false,
                OrderProof=null,RequireSameEnding=true,PackedResult=null};
            pendingCheckVisible=true;
        }
    }

    internal static bool HasDepartureEvidence(InteractiveSearch.Line? line,KernelSession? origin,IReadOnlyList<Played> inputs,
        IReadOnlyList<RouteDependencies.Edge>? dependencies=null)
    {
        if(origin==null || line is not {HasVerifiedRoute:true} || inputs.All(input=>input.FollowedShownGuide))
            return false;

        // Compare the executed prefix within each player's lane. A missing
        // graph leaves inter-player order for replay to verify.
        int closing=Array.FindIndex(line.Steps,StartsTurn);
        int length=closing<0?line.Steps.Length:closing+1;
        var readySeats=new HashSet<ulong>();
        var required=new List<int>();
        var readySteps=new Dictionary<ulong,int>();
        for(int i=0;i<length;i++)
        {
            var move=line.Steps[i];
            if(move.EndTurn)
            {
                readySeats.Add(move.Player.NetId);
                readySteps.TryAdd(move.Player.NetId,i);
            }
            else if(!readySeats.Contains(move.Player.NetId))required.Add(i);
        }
        var skipped=new HashSet<ulong>();
        var consumed=new HashSet<int>();
        foreach(var input in inputs)
        {
            bool readyStep=readySteps.TryGetValue(input.Seat,out int end);
            if(input.Kind=="end")
            {
                if(required.Any(index=>line.Steps[index].Player.NetId==input.Seat))skipped.Add(input.Seat);
                else if(readyStep)consumed.Add(end);
            }
            else if(input.Kind=="undo")
            {
                skipped.Remove(input.Seat);
                if(readyStep)consumed.Remove(end);
            }
            else
            {
                int at=required.FindIndex(index=>line.Steps[index].Player.NetId==input.Seat);
                if(at<0 || !input.Matches(line.Steps[required[at]],origin))return true;
                int next=required[at];
                if(dependencies?.Any(edge=>edge.After==next && !consumed.Contains(edge.Before))==true)return true;
                consumed.Add(next);required.RemoveAt(at);
            }
        }
        return skipped.Count!=0;
    }

    private void AdvanceOpeningCursor(KernelSession fresh,KernelSession? previous,KernelPlanningState actual)
    {
        var retained=openingCursor;
        openingCursor=null;
        if(previous==null || owner is not {root:{} openingRoot} controller ||
            !ReferenceEquals(controller.board,board))return;
        if(completedInputs.Count==0)
        {
            // The turn barrier and enemy actions can cause a second capture
            // without any new player command. Retain the command cursor;
            // compatibility of its suffix still requires a new replay.
            if(retained is {} quietCursor && ReferenceEquals(quietCursor.At,previous))
                openingCursor=quietCursor with {At=fresh};
            return;
        }

        bool Follow(InteractiveSearch.Line route,int start)
        {
            if(start<0 || start+completedInputs.Count>route.Steps.Length)return false;
            for(int i=0;i<completedInputs.Count;i++)
                if(!completedInputs[i].Matches(route.Steps[start+i],previous))return false;
            openingCursor=new(route,fresh,start+completedInputs.Count);
            return true;
        }
        if(retained is {} cursor && ReferenceEquals(cursor.At,previous) && Follow(cursor.Line,cursor.Used))return;
        IReadOnlySet<CardModel>? original=null;
        bool RestoreAtObservedState(InteractiveSearch.Line route)
        {
            if(route.Trail.Length==0)return false;
            original??=openingRoot.PlanningState(fresh.Party.Select(p=>p.NetId)).CardIdentities();
            int used=Array.FindIndex(route.Trail,state=>state.Matches(actual,original))+1;
            if(used<=0)return false;
            openingCursor=new(route,fresh,used);
            return true;
        }
        if(retained!=null && RestoreAtObservedState(retained.Line))return;

        var option=ReferenceEquals(controller.potionRoot,openingRoot)?controller.displayedPotion:null;
        var line=option?.Line??controller.shownLine;
        var opening=option?.Result??controller.savedResult;
        bool atOpening=ReferenceEquals(openingRoot,previous);
        if(line is {Ending.Verified:true})
        {
            if(atOpening && Follow(line,0) || RestoreAtObservedState(line))return;
            int used=livePosition is {} position && controller.exchange is {} exchange &&
                opening?.Seed is {} seed && seed.Steps.Length==line.Steps.Length?exchange.MatchedPrefix(position,seed):-1;
            if(used>0){openingCursor=new(line,fresh,used);return;}
        }
        if(!ReferenceEquals(controller.openingGuideRoot,openingRoot))return;
        for(int i=controller.openingGuides.Count-1;i>=0;i--)
        {
            var previousGuide=controller.openingGuides[i];
            if(ReferenceEquals(previousGuide,line) || ReferenceEquals(previousGuide,retained?.Line))continue;
            if(atOpening && Follow(previousGuide,0) || RestoreAtObservedState(previousGuide))return;
        }
    }

    private bool TryContinueOpeningRoute()
    {
        if(openingCursor is not {} cursor || !ReferenceEquals(cursor.At,root) || cursor.Used>=cursor.Line.Steps.Length)return false;

        // Live search may prefer a different route. Replay the still-valid
        // opening suffix from the native position before classifying departure.
        var (line,_,used)=cursor;
        ClearRecommendations();
        shownLine=pendingSuffix=TrimRoundSuffix(line,used,requireSameEnding:false);
        savedResult=null;pendingCheckVisible=pendingInputMatched=true;
        lastTrim=liveMessage="正在核对开局路线的余下步骤";
        return true;
    }

    private bool TryReadyBeforeVictory(KernelSession fresh,KernelSession previous,HudPlan? plan)
    {
        if(shownLine is not {} line || !completedInputs.Any(input=>input.Kind=="end"))return false;
        RouteGraphBook.VerifiedRound? round=null;
        if(plan!=null && (owner??this).dependencyGraphs.TryGet(plan,previous,line,previous.TurnNumber,out var found) &&
            found is {Entry:{Graph:{Verified:true},Round:{Start:0}}})round=found;
        if(ReadyBeforeVictoryContinuation(line,previous,fresh,completedInputs,round) is not {} tail)return false;
        ClearRecommendations();
        shownLine=pendingSuffix=tail;savedResult=null;pendingCheckVisible=true;
        pendingInputMatched=true;
        lastTrim=liveMessage="提前结束回合，正在复核余线";
        return true;
    }

    internal static InteractiveSearch.Line? ReadyBeforeVictoryContinuation(InteractiveSearch.Line line,
        KernelSession previous,KernelSession now,IReadOnlyList<Played> inputs,RouteGraphBook.VerifiedRound? round=null)
    {
        if(line.Ending is not {Verified:true,Victory:true} || line.EndTurn!=previous.TurnNumber ||
            now.TurnNumber!=previous.TurnNumber || line.Steps.Any(StartsTurn))return null;
        var remaining=Enumerable.Range(0,line.Steps.Length).ToList();
        var voluntaryReady=new HashSet<ulong>();
        var played=new List<KernelTeamSearch.Action>();
        var recipes=new List<TreeStep?>();
        var copies=new List<InteractiveSearch.PlayedCopy?>();
        foreach(var input in inputs)
        {
            int seatStep=remaining.FindIndex(i=>line.Steps[i].Player.NetId==input.Seat);
            if(input.Kind=="end" && seatStep<0)
            {
                var player=previous.Party.FirstOrDefault(p=>p.NetId==input.Seat);
                if(player==null || previous.IsReady(player) || !now.IsReady(player) ||
                    !voluntaryReady.Add(input.Seat))return null;
                played.Add(new(player,null,null,EndTurn:true));recipes.Add(null);copies.Add(null);
                continue;
            }
            int next=round==null?0:seatStep;
            if(next<0 || next>=remaining.Count)return null;
            int step=remaining[next];
            if(!input.Matches(line.Steps[step],previous) ||
                round?.Entry.Graph.Dependencies.Any(edge=>edge.After==step && remaining.Contains(edge.Before))==true)
                return null;
            played.Add(line.Steps[step]);recipes.Add(line.Recipes.ElementAtOrDefault(step));
            copies.Add(input.Kind=="card"?new(input.Physical,input.Copy):null);
            remaining.RemoveAt(next);
        }
        if(voluntaryReady.Count==0 || remaining.Count==0)return null;
        return line with {Steps=remaining.Select(i=>line.Steps[i]).ToArray(),
            Recipes=remaining.Select(i=>line.Recipes.ElementAtOrDefault(i)).ToArray(),
            OrderProof=new(previous,played.ToArray(),recipes.ToArray(),copies.ToArray()),
            Trail=Array.Empty<KernelPlanningState>(),Kills=null,Rounds=null,FirstHp=null,
            BridgeAfter=0,JoinProof=null,RequireJoin=false,RequireSameEnding=played.Count==voluntaryReady.Count};
    }

    private static bool StartsTurn(KernelTeamSearch.Action step)=>step.TurnStartChoices is {} t &&
        (t.ToRound!=t.FromRound || t.OwnersTurnNumbers.Count!=0 || t.Choices.Count!=0);

    private void RecordDrift(string directory,string? difference)
    {
        if(difference==null)return;
        try
        {
            System.IO.Directory.CreateDirectory(directory);
            var path=System.IO.Path.Combine(directory,"replay-differences.jsonl");
            var info=new System.IO.FileInfo(path);
            if(info.Exists && info.Length>=256*1024)return;
            var item=new {attempt=owner!.attempt,round=rootRound,actionId=MegaCrit.Sts2.Core.Runs.RunManager.Instance.ActionQueueSet.NextActionId,
                inputs=completedInputs.Select(a=>new {a.Seat,a.Kind,a.Id,a.Target,a.Slot}),difference};
            System.IO.File.AppendAllText(path,System.Text.Json.JsonSerializer.Serialize(item)+"\n");
        }
        catch(Exception e) when(e is System.IO.IOException or UnauthorizedAccessException){}
    }

    private int restarting;
    private KernelSession? openingDeferredForLive;
    private KernelSession? triedPressureRelief;
    private long livePressureSince;
    private (KernelSession Root,PackedGameplaySearch.Input Input)? frozenOpeningInput;
    private bool rebuildOpeningGraph;
    private void ClearSavedRoutes()
    {
        if(battleKey==null)return;
        // A manual reset must follow any write already started for this profile.
        CompleteRouteArchiveWrite(wait:true);
        localRoutes=LocalRouteSlots.ClearRoutes(LocalRouteSlots.FilePath,routeRole,battleKey,runKey,null);
        archiveError=null;
        clearSavedRoutesOnWrite=false;
    }

    private void RestartSearch()
    {
        if(hudRoom==null || FollowingHost)return;
        if(NativeBridge.Owns(hudRoom)){
            StopPlayback();
            if(!NativeBridge.Restart(hudRoom)){
                tickError="原生试算无法恢复本场操作记录，请重新载入战斗";
                tickErrorAt=System.Environment.TickCount64;nextHud=0;return;
            }
            requested=false;searchEnabled=true;manuallyPaused=false;pauseReason=null;tickError=null;
            nextHud=nextCheck=0;openingHistory.Clear();ClearLiveHistory();hudFrame=null;return;
        }
        if(CanSearchOpeningMenu(hudRoom))
        {
            restartOpeningMenu=true;requested=false;searchEnabled=true;manuallyPaused=false;pauseReason=null;nextHud=0;
            TraceRoute(hudRoom,"opening_choice_restart",new {keptRoute=openingMenuPlan!=null});
            return;
        }
        if(System.Threading.Interlocked.Exchange(ref restarting,1)!=0)return;
        openingDeferredForLive=triedPressureRelief=null;
        var practical=liveAdvisor!;
        var openingIncumbent=ReferenceEquals(board,hudRoom) && root!=null?VerifiedRestartResult():null;
        var liveIncumbent=IsCurrentLivePosition(practical,hudRoom) && !practical.pendingCheckVisible && !practical.routeDiverged
            ? practical.VerifiedRestartResult():null;
        TraceRoute(hudRoom,"restart",new {openingRound=root?.TurnNumber,liveRound=practical.root?.TurnNumber,
            openingRoot=RouteTrace.RootId(root),liveRoot=RouteTrace.RootId(practical.root),
            keptOpening=openingIncumbent!=null,keptLive=liveIncumbent!=null});
        ClearCaptureWarnings();tickError=null;
        requested=false;searchEnabled=true;manuallyPaused=false;pauseReason=null;nextHud=nextCheck=0;
        StopPlayback();CancelArchivedRoute();beforeReady.Clear();dependencyGraphs.Clear();
        presentedRoute=startingRoute=null;
        openingHistory.Clear();ClearLiveHistory();
        openingChanges.Reset();liveChanges.Reset();
        openingRouteHandoff=null;packedBattle=null;
        rebuildOpeningGraph=true;
        openingPotion.Manual=livePotion.Manual=null;playbackCandidate=null;
        hud?.ResetLiveDisplay();window?.Panel.ResetLiveDisplay();
        reuseSavedSearch=openingIncumbent!=null || liveIncumbent!=null;
        if(reuseSavedSearch)clearSavedRoutesOnWrite=false;
        else localRoutes=null;
        if(battleKey!=null && !reuseSavedSearch)
        {
            clearSavedRoutesOnWrite=true;
            try{ClearSavedRoutes();}
            catch(Exception error) when(error is System.IO.IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
            {RecordArchiveError("本机旧路线未清除：",error);}
        }
        foreach(var side in new[]{this,liveAdvisor!})
        {
            side.ClearRoundAdvance();
            side.CancelPausedRoute();side.CancelRetainedLiveRoute();
            side.engine?.RetireForRestart();side.engine=null;side.boundRoot=null;side.meter=new SimulationMeter();
            var incumbent=ReferenceEquals(side,this)?openingIncumbent:liveIncumbent;
            var checkedLine=incumbent!=null && side.shownLine is {Ending:{Verified:true},Risks.Length:0} line &&
                ReferenceEquals(line.Ending,incumbent.Ending)?line:null;
            side.savedResult=incumbent;side.archivedSeed=null;side.pendingRouteArchive=null;
            side.shownLine=side.pendingSuffix=checkedLine;
            side.lastPublication=null;
            if(incumbent?.Hud is {} plan)
            {
                dependencyGraphs.Restore(plan,incumbent.RoundGraphs);
                if(checkedLine!=null && side.root!=null)dependencyGraphs.Track(plan,side.root,checkedLine);
            }
            side.presentedSearch=null;
            side.ClearRecommendations();side.orderedMove=null;side.openingCursor=null;
            side.openingGuides.Clear();side.openingGuideRoot=null;
            side.transitionPlan=null;side.routeDiverged=side.pendingCheckVisible=side.pendingInputMatched=false;side.lastTrim=side.liveMessage="";
            if(incumbent==null || !ReferenceEquals(side.potionRoot,side.root))side.ResetPotionRoot();
            else side.lastSaved=side.lastOffers=side.lastPromotions=null;
            side.running=false;side.activeTime.Stop();side.openingWanted=side.followWanted=false;
        }
        foreach(var slot in PendingChoices)
        {
            slot.Probe?.Cancel();slot.Probe=null;slot.Rendered=slot.LastMenuLine=null;
            slot.Display=null;slot.LastOptions=null;
            slot.PotionRows=Array.Empty<PotionRoute<DisplayedPotion>>();
            slot.Choices=Array.Empty<KernelChoice>();
            slot.ActiveRecommendations=Array.Empty<KernelChoice>();
        }
        retainedOpening=null;var battle=exchange;var budget=Memory;
        var practicalPosition=liveIncumbent!=null?practical.livePosition:null;
        InteractiveSearch.Dispatcher.Split(false);
        // Retire the old workers before clearing their tree and verified routes.
        // The real action tape and the evaluation weights remain available.
        InteractiveSearch.Dispatcher.Post(()=>{
            try
            {
                battle?.ReleaseSearchGraph();budget.Trees.Reset();
                if(openingIncumbent?.Seed is {} openingSeed)battle?.PublishOpening(openingSeed);
                if(practicalPosition!=null && liveIncumbent?.Seed is {} liveSeed)battle?.PublishLive(practicalPosition,liveSeed);
            }
            finally{System.Threading.Volatile.Write(ref restarting,0);}
        });
    }

    private OpeningResult? VerifiedRestartResult()
        => savedResult is {Ending:{Verified:true},Seed:{Terminal:true},Risks.Length:0}?savedResult:null;

    private bool RestartAtMemoryLimit()
    {
        if (owner is not {} controller || root is not {} liveRoot ||
            pausedRoute is not {Done:true,Result:null} || meter.NewActions!=0 ||
            ReferenceEquals(controller.triedPressureRelief,liveRoot))
            return false;
        long now=System.Environment.TickCount64;
        if(livePressureSince==0)livePressureSince=now;
        if(now-livePressureSince<5000 && !controller.Memory.ReclamationBlocked)return false;
        if(System.Threading.Interlocked.Exchange(ref controller.restarting,1)!=0)return false;

        // Neither worker can acquire a wave when a retained frontier pins
        // the whole budget. Preserve route receipts and discard search storage.
        controller.triedPressureRelief=controller.openingDeferredForLive=liveRoot;
        controller.TraceRoute(board,"live_memory_recovery",new {liveRoot=RouteTrace.RootId(liveRoot),
            openingVisits=controller.meter.Actions});
        controller.engine?.RetireForRestart();
        controller.engine=null;controller.boundRoot=null;controller.running=false;
        controller.activeTime.Stop();
        long priorVisits=controller.meter.Actions;
        controller.meter=new SimulationMeter();controller.meter.Retain(priorVisits);
        controller.packedBattle=null;controller.rebuildOpeningGraph=true;
        engine?.RetireForRestart();engine=null;boundRoot=null;
        CancelPausedRoute();
        controller.nextHud=0;
        InteractiveSearch.Dispatcher.Post(()=>{
            try{controller.Memory.Trees.Reset();}
            finally{System.Threading.Volatile.Write(ref controller.restarting,0);}
        });
        return true;
    }

    private void UpdateInteractive(bool start)
    {
        if(root==null)return;
        if(start)
        {
            running=!running;
            if(running)
            {
                activeTime.Start();
                if(engine?.IsExhausted==true && CurrentWorkerError!=null && engine.InputFor(root)==null)boundRoot=null;
            }
            else activeTime.Stop();
        }
        if(!running)
        {
            engine?.Pump(false);
            if(Follow && owner is {} controller &&
                (!controller.searchEnabled || SearchCapacity.OpeningPercent==100))
            {
                CancelRetainedLiveRoute();
                UpdatePausedRoute();
            }
            return;
        }
        if(Follow)ReadRetainedLiveRoute();
        if(Follow && earlyOpeningSeed!=null && retainedLiveRoute is {Done:false} &&
            savedResult?.Ending?.Verified!=true)return;
        bool memoryWaiting=Follow && owner?.Memory.Waiting(active:true)==true;
        if(memoryWaiting)
        {
            UpdatePausedRoute();
            if(RestartAtMemoryLimit())return;
        }
        else livePressureSince=0;
        var resumedInput=pausedRoute is {} paused && ReferenceEquals(paused.Root,root)?paused.Packed:null;
        if(!memoryWaiting)CancelPausedRoute();
        if(!ReferenceEquals(boundRoot,root))
        {
            var first=owner??this;
            string? captureError=null;
            var packed=resumedInput;
            if(!Follow && frozenOpeningInput is {} opening && ReferenceEquals(opening.Root,root))
            {
                packed=rebuildOpeningGraph?PackedGameplaySearch.RestartFrom(opening.Input,first.Memory):opening.Input;
                rebuildOpeningGraph=false;
            }
            else if(packed==null)
            {
                // A frozen native opening must never be paired with a fresh
                // packed capture of the room after its actions have changed.
                if(!Follow && board!=null && BoardStamp(board)!=stamp)return;
                packed=PackedGameplaySearch.Capture(board,root,pendingSuffix,
                    memory:first.Memory,battle:first.packedBattle,onUnavailable:error=>captureError=error);
                if(!Follow)rebuildOpeningGraph=false;
            }
            if(Follow && packed==null && captureError==null && board is {} unsettled &&
                (!NativeInputSettled(unsettled) || HasPendingPlayerSetup(unsettled)))
            {
                // A teammate's setup callback can arrive after another seat is
                // already playable. Retry capture once the setup publishes its state.
                waitingForStable=true;
                engine?.Pump(false);
                return;
            }
            BindInteractive(root,packed,captureError);
        }
        var update=engine!.Latest;
        if(update?.Generation==generation)
        {
            var previous=presentedSearch;
            if(update.Error!=previous?.Error)
            {
                if(update.Error!=null)
                {
                    GD.PrintErr("[CoopSolver] "+update.Error);
                    TraceRoute(board,"search_error",new {error=update.Error,generation,rootRound=root.TurnNumber,
                        visits=meter.Actions,hasResult=update.Result!=null,hasPreview=update.Preview!=null});
                }
                (owner??this).nextHud=0;
            }
            // All renderers run on this thread. Publish the exact output
            // applied here so a newer worker result cannot replace only its status.
            presentedSearch=update is {Result:null,Preview:null} && previous?.Generation==generation &&
                previous.Preview is {VerifiedPrefix:true} confirmed
                ? update with {Preview=confirmed}
                : update;
            if(previous?.Exhausted!=update.Exhausted || previous?.MinimumLossProven!=update.MinimumLossProven ||
                previous?.LossBounds!=update.LossBounds)
                (owner??this).nextHud=0;
            ReadRequestedSuffixFailure(update.SuffixFailed);
            if(update.Preview is {} preview && !ReferenceEquals(lastPreviewLine,preview))
                (owner??this).nextHud=0;
            if(update.Result is {} line && !ReferenceEquals(lastPublication,line))
            {
                lastPublication=line;
                RenderLine(line);
            }
            if(update.RequestedSuffixVerified && pendingCheckVisible)
            {
                pendingCheckVisible=false;
                if(lastTrim.Length>0)liveMessage=lastTrim.Split('，')[0]+"，已复核可继续执行的步骤";
                (owner??this).nextHud=0;
            }
        }
        // Don't queue work faster than the render loop can consume. Both
        // modes share one serial worker regardless of UI refresh frequency.
        engine.Pump(true);
    }

    private void BindInteractive(KernelSession current,PackedGameplaySearch.Input? packedInput,string? captureError=null)
    {
        BindSearchRoot(current,packedInput,pendingSuffix,captureError,attachWitness:true);
        pendingSuffix=null;
    }

    private void BindSearchRoot(KernelSession current,PackedGameplaySearch.Input? packedInput,
        InteractiveSearch.Line? suffix,string? captureError=null,bool attachWitness=false)
    {
        boundRoot=current;generation++;lastPublication=null;presentedSearch=null;
        engine??=new InteractiveSearch();
        var first=owner??this;
        if(attachWitness && Follow && livePosition!=null)first.exchange?.Track(livePosition,meter);
        if(!Follow && packedInput!=null)frozenOpeningInput=(current,packedInput);
        if(packedInput?.Battle is {} retained)first.packedBattle=retained;
        TraceRoute(board,"search_bind",new {
            generation,boundRoot=RouteTrace.RootId(current),replayRound=current.TurnNumber,
            packedRound=packedInput?.Root.HotRoot.RootState.PlayerTurnNumber,
            remoteLayout=packedInput?.Battle?.LayoutId,hasSuffix=suffix!=null,captureError
        });
        engine.Bind(generation,current,Follow,meter,suffix,first.Memory,packedInput,captureError);
    }

    private void ReadRequestedSuffixFailure(bool failed)
    {
        if(failed)confirmedRound=null;
        if(!failed || !pendingCheckVisible)return;
        TraceRoute(board,"route_suffix_rejected",new {matchedInputs=pendingInputMatched,
            steps=shownLine?.Steps.Length,reason=liveMessage,generation,board=board==null?null:TraceBoardState(board)});
        RejectLiveRoute(deviated:!pendingInputMatched);
    }

    private void RenderLine(InteractiveSearch.Line value,OpeningResult? preparedResult=null)
    {
        if(value.Ending is not {Verified:true})return;
        if(!Follow && exchange?.Contradicted(value)==true)return;
        bool repair=!Follow && exchange?.Contradicted(shownLine)==true;
        var record=preparedResult??RouteRecord(value);
        var model=record.Hud!;var seed=record.Seed;
        if(!repair && !record.Improves(savedResult,recommending:true))
        {
            if(shownLine==null && savedResult?.Seed!=null && seed!=null &&
                savedResult.Seed.Steps.Length==seed.Steps.Length && record.Route==savedResult.Route)
            {
                shownLine=value;RememberRecommendation(value);RememberOpeningGuide(value);
                if(savedResult.Hud is {} archived && root!=null)
                {
                    (owner??this).dependencyGraphs.Track(archived,root,value);
                    (owner??this).nextHud=0;
                }
            }
            return;
        }
        // An already queued input can still refer to the route shown just
        // before this position's pending suffix finished replaying.
        if(Follow && pendingCheckVisible && shownLine is {Ending.Verified:true} previous)
            RememberRecommendation(previous);
        RememberRecommendation(value);RememberOpeningGuide(value);
        ReuseConfirmedRound(model,value);
        if(preparedNextPlan is {} prepared && root!=null && root.TurnNumber>=preparedNextRound)
        {
            owner!.dependencyGraphs.ReusePreparedRound(model,prepared,root.TurnNumber,preparedNextPriorCards);
            ClearPreparedRound();
        }
        bool reconciled=pendingCheckVisible && lastTrim.Length>0;
        orderedMove=null;transitionPlan=null;routeDiverged=pendingCheckVisible=pendingInputMatched=false;
        shownLine=value;(owner??this).nextHud=0;
        liveMessage=Follow?(reconciled?lastTrim.Split('，')[0]+"，已复核可继续执行的步骤":"当前盘面已复核"):"";
        if(repair)
        {
            if(savedResult?.Seed is {} replaced)exchange!.Superseded.Add(replaced);
            potions.RemoveWhere(row=>{
                if(!exchange!.Contradicted(row.Line))return false;
                if(row.Result.Seed is {} stale)exchange.Superseded.Add(stale);
                return true;
            });
            RouteTrace.Write("opening_result_corrected",new {before=savedResult?.Hud?.Party.Sum(p=>p.ToEnd),after=record.Hud?.Party.Sum(p=>p.ToEnd)});
        }
        Publish(record,repair);
    }

    private void ReuseConfirmedRound(HudPlan model,InteractiveSearch.Line value)
    {
        if(ConfirmedOrder is {Turn:{} turn} confirmed && root!=null && value.Steps.Length==confirmed.Tail.Steps.Length &&
            value.Steps.Zip(confirmed.Tail.Steps,RouteComparison.SameAction).All(same=>same))
        {
            var removed=confirmed.Consumed.ToHashSet();
            var retained=Enumerable.Range(0,confirmed.Original.Steps.Length).Where(i=>!removed.Contains(i)).ToArray();
            if(value.Steps.Zip(retained,(step,index)=>RouteComparison.SameAction(step,confirmed.Original.Steps[index])).All(same=>same))
                (owner??this).dependencyGraphs.ReuseRound(model,root,value,turn,retained);
        }
    }

    private OpeningResult RouteRecord(InteractiveSearch.Line value)
    {
        string label=value.Ending?.Victory==true?"模拟胜利":"全队倒下";
        int rounds=Math.Max(0,value.EndTurn-rootRound);
        string health=string.Join("\n",participants.Select((p,i)=>
        {
            var revives=DeathSaves.Events(value.Rounds,p.NetId);
            int delta=value.Rounds?.Sum(r=>r.Loss.ElementAtOrDefault(i))??startHp[i]-value.Hp[i]+revives.Sum(e=>e.Hp);
            string change=delta<0?$"回复 {-delta}":$"损失 {delta}";
            int deltaTurn=value.FirstHp==null?0:value.Rounds?.FirstOrDefault(r=>r.Round==rootRound)?.Loss.ElementAtOrDefault(i)??startHp[i]-value.FirstHp[i]+DeathSaves.Events(value.Rounds,p.NetId,rootRound).Sum(e=>e.Hp);
            string turn=value.FirstHp==null?"":(deltaTurn>=0?$"本轮扣血 {deltaTurn}":$"本轮净回复 {-deltaTurn}")+"，";
            int recovered=value.Rounds?.Sum(r=>r.Recovered?.ElementAtOrDefault(i)??0)??0;
            bool onlyRevivedPoint=recovered==1 && revives.Any(e=>e.Hp==1);
            string recovery=recovered>0 && !onlyRevivedPoint?$"，回 {recovered} 血":"";
            string remaining=value.Ending?.Victory==true && participants.Length>1 && value.Hp[i]==0?"胜后复活":$"剩 {value.Hp[i]} 血";
            string revival=string.Concat(revives.Select(e=>$"，{DeathSaves.Name(e)}复活"+(e.Hp>1?$" +{e.Hp}":"")));
            return $"{p.Character.Title.GetFormattedText()}   {turn}至路线末{change}{recovery}，{remaining}{revival}";
        }));
        string summary=$"{label}，第 {value.EndTurn} 回合（距当前 {rounds} 回合）\n{health}\n"+
            $"用药 {value.Steps.Count(a=>a.Potion!=null)+participants.Sum(p=>DeathSaves.Events(value.Rounds,p.NetId).Count(e=>e.Potion))} 瓶，余 {value.Bottles} 瓶   |   {value.Steps.Length} 步"+
            (value.FoundAt>=0?$"   |   发现时搜索 {Compact(value.FoundAt)} 次":"   |   发现时搜索量未记录");
        if(value.Ending?.Victory!=true)summary+=$"\n剩 {value.EnemyCount} 名敌人，共 {value.EnemyHp} 血";
        string route=label+"\n"+FormatSteps(board!,value.Steps,rootRound,root,targetNames);
        var model=MakeHud(value,route,summary);
        var seed=SeedRoute.FromLine(root!,value);
        return new OpeningResult(value.Ending,value.Steps.Length,value.Score,route,model.Result,value.Risks,model,seed,ResourceScoreVersion:4);
    }

    private OpeningResult RefreshArchivedDisplay(OpeningResult saved)
    {
        string NormalizeCount(string text)=>System.Text.RegularExpressions.Regex.Replace(text,
            @"(发现时(?:搜索|模拟|计算) )([0-9]+(?:\.[0-9]+)?)([kMB])(?= 次)",m=>
                decimal.TryParse(m.Groups[2].Value,System.Globalization.NumberStyles.AllowDecimalPoint,System.Globalization.CultureInfo.InvariantCulture,out var n)
                ?m.Groups[1].Value+n.ToString("0.0",System.Globalization.CultureInfo.InvariantCulture)+m.Groups[3].Value:m.Value);
        saved=saved with {Summary=NormalizeCount(saved.Summary),Hud=saved.Hud is {} h?h with {Result=NormalizeCount(h.Result)}:null};
        var route=System.Text.RegularExpressions.Regex.Replace(saved.Route,@"(?<name>[^\s→]+) #(?<id>\d+)",m=>
            uint.TryParse(m.Groups["id"].Value,out var id) && targetNames.TryGetValue(id,out var label) ? label : m.Groups["name"].Value+"（历史站位未记录）");
        var enemies=board!.Enemies.Where(e=>e.CombatId.HasValue && targetNames.ContainsKey(e.CombatId.Value)).ToArray();
        string ResolveOldName(string name)
        {
            // A bare ordinal existed only when every enemy had the same name.
            if(System.Text.RegularExpressions.Regex.IsMatch(name,@"^[左右]\d+(?:上\d+)?$") &&
                enemies.Length>1 && enemies.All(e=>e.Name.ToString()==enemies[0].Name.ToString()))
                return enemies[0].Name+"（"+name+"）";
            var legacy=System.Text.RegularExpressions.Regex.Match(name,@"^(.+?)（(?:同列从上第 \d+ 只 · )?同名左起第 (\d+) 只，起点 \d+ 血）$");
            if(legacy.Success && int.TryParse(legacy.Groups[2].Value,out int index))
            {
                var siblings=targetNames.Where(k=>enemies.Any(e=>e.CombatId==k.Key && e.Name.ToString()==legacy.Groups[1].Value)).ToArray();
                if(index>0 && index<=siblings.Length)return siblings[index-1].Value;
            }
            var single=enemies.Where(e=>e.Name.ToString()==name).ToArray();
            return single.Length==1?targetNames[single[0].CombatId!.Value]:name;
        }
        string TargetAt(int step,string oldName)
        {
            var steps=saved.Seed?.Steps;
            return steps!=null && step>=0 && step<steps.Length && steps[step].Target is uint id && targetNames.TryGetValue(id,out var label)
                ?label:ResolveOldName(oldName);
        }
        string RefreshSteps(string text)
        {
            var lines=text.Split('\n');int step=-1;
            var steps=saved.Seed?.Steps;
            var pending=new Queue<KernelChoice>();
            for(int i=0;i<lines.Length;i++)
            {
                bool action=lines[i].StartsWith("P",StringComparison.Ordinal);
                if(action)
                {
                    step++;pending.Clear();
                    if(steps!=null && step<steps.Length)
                    {
                        var input=steps[step];input.RestoreLayouts();
                        foreach(var c in input.Menus)pending.Enqueue(c);
                        if(input.Slot>=0)
                        {
                            int colon=lines[i].IndexOf('：');
                            if(colon>=0 && !lines[i][(colon+1)..].StartsWith("用药 "))lines[i]=lines[i].Insert(colon+1,"用药 ");
                        }
                    }
                }
                if(pending.Count>0 && lines[i].Contains('〔'))
                    lines[i]=System.Text.RegularExpressions.Regex.Replace(lines[i],@"〔(P\d+ )[^〕]*〕",m=>{
                        if(pending.Count==0)return m.Value;
                        var c=pending.Dequeue();
                        return "〔"+m.Groups[1].Value+HudPick.Selection(ChoiceCards(c),HudPick.Describe(c),legacy:true)+"〕";
                    });
                if(!action)continue;
                if(steps!=null && step<steps.Length && steps[step] is {Slot:<0,Id:not "end"} play &&
                    !string.IsNullOrEmpty(play.Key) && ModelDb.GetByIdOrNull<CardModel>(new ModelId("CARD",play.Id)) is {} card)
                {
                    int colon=lines[i].IndexOf('：');
                    int stop=lines[i].IndexOfAny(new[]{'→','〔'},colon+1);
                    if(stop<0)stop=lines[i].Length;
                    if(colon>=0)
                    {
                        string oldTitle=lines[i][(colon+1)..stop].TrimEnd();
                        lines[i]=lines[i][..(colon+1)]+CardPresentation.PlayTitle(card,play.Key,play.Fee??"")+lines[i][(colon+1+oldTitle.Length)..];
                    }
                }
                int arrow=lines[i].IndexOf(" → ",StringComparison.Ordinal);
                if(arrow<0)continue;
                int start=arrow+3,end=lines[i].IndexOf('〔',start);
                if(end<0)end=lines[i].Length;
                lines[i]=lines[i][..start]+TargetAt(step,lines[i][start..end])+lines[i][end..];
            }
            return string.Join("\n",lines);
        }
        route=RefreshSteps(route);
        if(saved.Hud is {} historical)saved=saved with {Hud=historical with {Steps=RefreshSteps(historical.Steps),
            Kills=historical.Kills?.Select(k=>k with {Name=k.IsTarget?TargetAt(k.Step,k.Name):ResolveOldName(k.Name)}).ToArray()}};
        if(saved.Hud==null)
        {
            var hp=saved.Ending?.PostCombatHp;
            var seats=participants.Select((p,i)=>new HudSeat(p.NetId,playerNames[i],p.Character.Title.GetFormattedText(),null,
                hp?.Count==participants.Length?startHp[i]-hp[i]:null,false,hp?.Count==participants.Length && hp[i]<=0,null)).ToArray();
            int turn=System.Text.RegularExpressions.Regex.Matches(route,@"(?m)^第 (\d+) 回合").Select(m=>int.Parse(m.Groups[1].Value)).DefaultIfEmpty(rootRound).Last();
            saved=saved with {Hud=new HudPlan(rootRound,turn,seats,route,saved.Summary,string.Join("\n",saved.Risks))};
        }
        if(saved.Hud is {} oldHud && oldHud.Party.Length==participants.Length && oldHud.Party.Where((s,i)=>s.Color!=CharacterInk(participants[i].Character)).Any())
        {
            var party=oldHud.Party.Select((s,i)=>s with {Color=CharacterInk(participants[i].Character),
                Hp=s.Hp??(s.ToEnd is int loss?startHp[i]-loss:null)}).ToArray();
            saved=saved with {Hud=oldHud with {Party=party}};
        }
        if(saved.Hud is {EnemyTargets:null} original && saved.Seed is {Steps:{} actions})
        {
            var playerTargets=board!.Players.Select(p=>p.Creature.CombatId).ToHashSet();
            saved=saved with {Hud=original with {EnemyTargets=actions.Select((action,step)=>(action.Target,step))
                .Where(item=>item.Target.HasValue && !playerTargets.Contains(item.Target))
                .ToDictionary(item=>item.step,item=>item.Target!.Value)}};
        }
        if(saved.Hud is {EndEnemyHp:null} hud && saved.Ending is {} terminal)
            saved=saved with {Hud=hud with {EndEnemyHp=terminal.RemainingEnemyHp}};
        if(saved.Ending is not {} end || saved.Summary.Contains("发现时"))return saved with {Route=route};
        var health=participants.Select((p,i)=>$"{p.Character.Title.GetFormattedText()}  损失 {startHp[i]-end.PostCombatHp[i]+DeathSaves.Events(saved.Hud?.Rounds,p.NetId).Sum(e=>e.Hp)}，剩 {end.PostCombatHp[i]} 血");
        int last=System.Text.RegularExpressions.Regex.Matches(route,@"(?m)^第 (\d+) 回合").Select(m=>int.Parse(m.Groups[1].Value)).DefaultIfEmpty(rootRound).Last();
        string summary=(end.Victory?"模拟胜利":"全队倒下")+$"，第 {last} 回合（距当前 {last-rootRound} 回合）\n"+string.Join("\n",health)+"\n"+
            (saved.Summary.Split('\n').LastOrDefault(x=>x.Contains("用药"))??$"药水净消耗 {end.ResourcesConsumed}")+$"，{saved.Steps} 步，发现时搜索量未记录";
        if(!end.Victory)summary+=$"\n剩 {end.RemainingEnemies} 名敌人，共 {end.RemainingEnemyHp} 血";
        return saved with {Route=route,Summary=summary};
    }

    internal static string Compact(long value)=>value switch
    {
        >=1_000_000_000=>(value/1_000_000_000d).ToString("0.0",System.Globalization.CultureInfo.InvariantCulture)+"B",
        >=1_000_000=>(value/1_000_000d).ToString("0.0",System.Globalization.CultureInfo.InvariantCulture)+"M",
        >=1_000=>(value/1_000d).ToString("0.0",System.Globalization.CultureInfo.InvariantCulture)+"k",
        _=>value.ToString()
    };
}
