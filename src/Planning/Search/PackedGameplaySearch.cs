using System;
using System.Linq;
using System.Diagnostics;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using CoopBots.Kernel;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Players;
using Hot = CoopBots.Kernel.ReferenceHot;

namespace CoopSolver;

internal sealed class PackedGameplaySearch
{

    internal sealed record RetainedBattle(CombatState Room,Hot.HotExecutionGraph Graph,Hot.HotRules Rules,Hot.HotTeamState? Basis);

    private static Hot.PotionStrategySnapshot CapturePotions(KernelSession native,Player player)
    {
        if (!native.CanUsePotions(player))
            return new(Hot.SolverPotionPolicy.Disabled,[]);
        var usable=native.UsablePotions(player);
        var disabled=new List<Hot.PotionSlotDirective>();
        for (int slot=0;slot<player.PotionSlots.Count;slot++)
            if (player.GetPotionAtSlotIndex(slot) is {} potion &&
                (!usable.Contains(potion) ||
                 !KernelSession.CanModelPotion(potion) && !KernelSession.SupportsPotionSelection(potion)))
                disabled.Add(new(slot,potion.Id.Entry,Hot.SolverPotionDirective.Disabled));
        return new(Hot.SolverPotionPolicy.Smart,disabled);
    }

    internal sealed record Input(Hot.CombatRootSnapshot Root,Hot.SolverDisplayNames Names,Hot.SearchPolicySnapshot Policy,
        Hot.BattleDamageSnapshot Damage, Hot.SolverResult? Continuation,
        RetainedBattle? Battle,Hot.HotExecutionGraph? Graph,bool Rebound,long[] RetainedRootWork)
    {
        internal string? UnsupportedAction {get;init;}
    }

    internal static Input? Capture(CombatState? room,KernelSession native,InteractiveSearch.Line? previous,
        Player? beforeOpeningSetup = null,SearchMemoryBudget? memory = null,RetainedBattle? battle = null,
        bool retainedOnly = false,Action<string>? onUnavailable=null)
    {
        try
        {
            return CaptureSupported(room,native,previous,beforeOpeningSetup,memory,battle,retainedOnly);
        }
        catch (Exception error) when (CannotRepresent(error))
        {
            onUnavailable?.Invoke(RepresentationError(error));
            return null;
        }
    }

    private static bool CannotRepresent(Exception error)
        => error is Hot.HotCapacityExceededException or Hot.HotUnsupportedEffectException
            || error is AggregateException nested && nested.Flatten().InnerExceptions is {Count:>0} reasons
                && reasons.All(CannotRepresent);

    private static string RepresentationError(Exception error)
    {
        if(error is AggregateException nested)
        {
            var causes=nested.Flatten().InnerExceptions;
            var first=causes.FirstOrDefault(cause=>cause is Hot.HotCapacityExceededException)??causes[0];
            return RepresentationError(first);
        }
        return (error is Hot.HotCapacityExceededException?"compact:capacity:":"compact:effect:")+error.Message;
    }

    private static Input? CaptureSupported(CombatState? room,KernelSession native,InteractiveSearch.Line? previous,
        Player? beforeOpeningSetup,SearchMemoryBudget? memory,RetainedBattle? battle,bool retainedOnly)
    {
        if (room == null ||
            native.HasTerminal || native.ObservedBattleActivity is not {} activity ||
            !room.Players.Select(player => player.NetId).SequenceEqual(native.Party.Select(player => player.NetId)))
            return null;
        var retained=ReferenceEquals(battle?.Room,room) ? battle : null;
        if (retainedOnly && retained==null)
            return null;
        Hot.HotTeamState? team = room.Players.Count <= 1 ? null
            : beforeOpeningSetup is { } first ? Hot.HotTeamState.CaptureBeforeOpeningSetup(room, first)
            : Hot.HotTeamState.Capture(room,retained?.Basis);
        if (beforeOpeningSetup == null && team?.HasPendingSetup == true)
            return null;
        bool qualified=retained!=null && beforeOpeningSetup==null &&
            native.PlanningState(native.Party.Select(player=>player.NetId)).Reusable;
        long[] retainedRootWork=[];
        var matched=team!=null && qualified ? retained!.Graph.MatchLiveTeam(team,out retainedRootWork) : null;
        team=matched??team;
        bool rebound=matched!=null;
        Hot.HotExecutionGraph? graph=null;
        Hot.HotRootBundle? prepared=null;
        if (team!=null)
        {
            Hot.CombatHotState primary=default;
            var rules=team.ReadForSearch(ref primary,out var cold);
            prepared=new Hot.HotRootBundle(rules,primary,cold);
        }
        else
        {
            prepared=Hot.HotRootBuilder.BuildFromLive(room,room.Players[0],retained?.Rules);
            if (qualified)
            {
                var state=prepared.RootState;
                rebound=retained!.Graph.MatchLiveSolo(in state,prepared.RootCold,prepared.Rules,out retainedRootWork);
            }
        }

        if (retainedOnly && (!rebound || retainedRootWork.Length==0))
            return null;

        Hot.CapturedHotRoot? prebuilt=null;
        if (prepared!=null)
        {
            if (retained==null || beforeOpeningSetup!=null || qualified)
            {
                var rules=prepared.Rules;
                bool compatible = retained!=null && ReferenceEquals(rules,retained.Rules) &&
                    (team==null ? retained.Basis==null : retained.Basis is {} basis && team.SharesRuleTables(basis));
                if (!compatible)
                {
                    if (retainedOnly)
                        return null;
                    retained=new RetainedBattle(room,new Hot.HotExecutionGraph(rules,
                        static ()=>SearchCapacity.MemoryLimitMb is >0 and var limit ? limit*1_000_000L : long.MaxValue),rules,team);
                    rebound=false;
                }
                graph=retained!.Graph;
            }
            var state=prepared.RootState;
            prebuilt=new Hot.CapturedHotRoot(prepared,
                Hot.ContinuationStamp.CaptureFromHot(in state,prepared.RootCold,prepared.Rules),0);
        }
        var root=Hot.CombatRootSnapshot.Capture(room,potionThresholds:Hot.PotionHpThresholds.Default,
            prebuiltRoot:prebuilt,actingPlayer:team!=null?room.Players[0]:null);
        var coverage=root.HotRoot.Rules.CoverageManifest;
        if(!coverage.CanSearch)
            throw new Hot.HotUnsupportedEffectException(string.Join(", ",coverage.UnsupportedReasons));
        bool pendingSetup = Hot.HotCombatEngine.HasPendingTurnSetup(root.HotRoot.RootState);
        if (pendingSetup != (beforeOpeningSetup != null))
            return null;
        var strategies=room.Players.Select(player=>CapturePotions(native,player)).ToArray();
        var potions=strategies[0];
        var bossStrategy=Hot.BossHpStrategy.MinimizeHpLoss;
        var policy=new Hot.SearchPolicySnapshot(
            Hot.SolverSearchProfile.Default,potions.DefaultPolicy,potions,
            false,false,false,false,1,null,pendingSetup,
            Hot.TheftEncounterStrategy.IsApplicable(room)?Hot.SolverTheftPolicy.PreserveResources:null,
            bossStrategy,bossStrategy,0,
            new Hot.SearchDiagnosticsSink(_=>{},_=>{}))
        {
            Interaction=new Hot.SearchInteractionState(),
            IgnoreLongTermRewards=true,
            StopAtAcceptableBattleHpLoss=false,
            CaptureReplayState=true,
            UseNodeBudgets=team!=null,
            ContinueFrontier=beforeOpeningSetup==null && graph!=null,
            Act3BossStrategy=Hot.SearchPolicySnapshot.IsAct3BossEncounter(room.RunState.CurrentActIndex,room.Encounter?.Id.Entry),
        };
        var damage = activity.Total;
        Hot.SolverResult? continuation = null;
        if (team != null)
        {
            policy = policy with
            {
                PotionPolicy = strategies[0].DefaultPolicy,
                PotionStrategy = strategies[0],
                TeamPotions = Hot.HotTeamPotionPolicies.Capture(room,team,policy,strategies,activity.BySeat)
            };
        }
        else if (previous?.PackedResult is { } source && source.StartTurnNumber < native.TurnNumber)
            source.TryCreateContinuation(root.ContinuationStamp,native.Hp(native.Party[0].Creature),
                damage,out continuation);
        if (retained!=null)memory?.Trees.TrackPackedExecution(retained);
        return new(root,Hot.SolverDisplayNames.Capture(room),policy,damage,continuation,retained,graph,rebound,
            rebound ? retainedRootWork : [])
        {UnsupportedAction=team?.UnsupportedAction??coverage.UnsupportedReasons.FirstOrDefault()};
    }

    // Start from the state before the observed action. The compact engine
    // expands its real choices and keeps the same retained execution graph.
    internal static Input? RequireAction(Input input,KernelSession native,Move move,
        Func<IReadOnlyList<KernelChoice>,bool>? accept=null)
    {
        var snapshot=input.Root.HotRoot;
        var state=snapshot.RootState;
        if((uint)move.Seat>=(uint)native.Party.Count || move.Slot>byte.MaxValue)return null;
        if(move.Target is uint target &&
            !native.Party.Any(player=>player.Creature.CombatId==target))
        {
            bool found=false;
            for(int i=0;i<state.EnemyCount;i++)
                if(state.Enemies[i].Vital.CombatId==target){found=true;break;}
            if(!found)return null;
        }
        int slot=-1;
        if(move.Target is uint targetId)
        {
            int seat=native.Party.ToList().FindIndex(player=>player.Creature.CombatId==targetId);
            if(seat>=0)slot=Hot.HotAction.EncodePlayerTarget(checked((byte)seat));
            else for(int i=0;i<state.EnemyCount;i++)
                if(state.Enemies[i].Vital.CombatId==targetId){slot=i;break;}
        }
        byte actor=checked((byte)move.Seat);
        var action=move.Kind switch {
            MoveKind.Card=>Hot.HotAction.PlayCard(move.Slot,slot,actor),
            MoveKind.Potion=>Hot.HotAction.UsePotion(move.Slot,slot,actor),
            MoveKind.End=>Hot.HotAction.EndTurn(actor),
            _=>throw new ArgumentOutOfRangeException(nameof(move))
        };
        Hot.HotRootChoiceFilter? filter=null;
        if(accept!=null)
        {
            var gate=new object();
            var checkedChoices=new List<(Hot.HotChoiceSelection[] Picks,bool Matches)>();
            filter=(in Hot.CombatHotState parent,Hot.HotColdSidecar? cold,Hot.HotRules rules,
                Hot.HotAction first,ReadOnlySpan<Hot.HotChoiceSelection> choices)=>{
                lock(gate)
                {
                    foreach(var checkedChoice in checkedChoices)
                        if(choices.SequenceEqual(checkedChoice.Picks))return checkedChoice.Matches;
                    var materialized=Hot.HotPlanMaterializer.MaterializeChoicesForAction(
                        in parent,cold,rules,input.Names,first,choices,null);
                    bool matches=PackedRouteReplay.CheckActionChoices(native,move,materialized,accept);
                    checkedChoices.Add((choices.ToArray(),matches));
                    return matches;
                }
            };
        }
        return input with {Continuation=null,RetainedRootWork=[],Policy=input.Policy with {RequiredFirst=action,RootChoiceFilter=filter}};
    }

    private readonly CancellationTokenSource stop=new();
    private readonly Task<Hot.SolverResult> task;
    private readonly Hot.HotExecutionGraph.Reader? reader;
    private readonly ConditionalWeakTable<Hot.SolverResult,Work> publishedWork=new();
    internal sealed record Work(long NewTransitions,long ReusedTransitions,long InheritedTransitions);
    private Work? latestWork;
    private long lastWorkReport;
    private Hot.SolverResult? partial;
    private readonly ConcurrentQueue<Func<Hot.SolverResult>> alternatives=new();
    internal bool HasAlternatives=>!alternatives.IsEmpty;

    internal Hot.SolverResult? TakeAlternative()
    {
        if (!alternatives.TryDequeue(out var materialize))
            return null;
        try { return materialize(); }
        catch (Exception error) when (CannotRepresent(error) ||
            error is InvalidOperationException or ArgumentException or NotSupportedException)
        {
            ReportBranchError(CannotRepresent(error)?RepresentationError(error):ReplayError(error.GetBaseException().Message));
            return null;
        }
    }
    private long expanded;
    private string? capacityError,branchError;
    internal string? CapacityError=>Volatile.Read(ref capacityError);
    internal string? BranchError=>Volatile.Read(ref branchError);

    internal void ReportBranchError(string error)=>Interlocked.CompareExchange(ref branchError,error,null);

    internal static string ReplayError(string? detail)
        =>detail?.StartsWith("compact:",StringComparison.Ordinal)==true?detail:"compact:replay:"+detail;

    internal sealed record ReplayedEnding(InteractiveSearch.Line Line,KernelSession? Prepared,IReadOnlyList<KernelChoice> Opening);
    private ReplayedEnding? replayedEnding;
    internal ReplayedEnding? Recovered=>Volatile.Read(ref replayedEnding);

    private bool ValidateTerminal(KernelSession origin,SimulationMeter meter,Hot.SolverResult result,
        Func<IReadOnlyList<KernelChoice>,bool>? acceptOpening)
    {
        using var count=meter.Enter();
        KernelSession? prepared=null;
        IReadOnlyList<KernelChoice> opening=[];
        var line=PackedRouteReplay.Convert(origin,result,out var error,
            observeOpening:acceptOpening==null?null:state=>prepared=state,
            observeOpeningChoices:acceptOpening==null?null:choices=>opening=choices,keepReplayedEnding:true);
        if(error==null && line is {Ending.Verified:true,Risks.Length:0})return true;
        ReportBranchError(line is {Risks.Length:>0} risky?"compact:effect:"+risky.Risks[0]:ReplayError(error));
        if(line is {Ending.Verified:true,Risks.Length:0} && (acceptOpening==null || acceptOpening(opening)))
        {
            // Replay can supply a playable route without validating the predicted
            // score that the compact search would use to prune its frontier.
            var candidate=new ReplayedEnding(line with {FoundAt=meter.Actions},prepared,opening);
            ReplayedEnding? previous;
            do
            {
                previous=Recovered;
                if(previous!=null && RouteComparison.CompareLines(candidate.Line,previous.Line)<=0)break;
            }while(!ReferenceEquals(Interlocked.CompareExchange(ref replayedEnding,candidate,previous),previous));
        }
        return false;
    }
    internal string? TerminalError {get;private set;}
    private readonly PackedWorkLease? workLease;
    private readonly Action<long,long> publishPacked;

    internal long Expanded=>Interlocked.Read(ref expanded);

    internal PackedGameplaySearch(Input input,KernelSession origin,SimulationMeter meter,bool captureAlternatives=false,
        PackedWorkLease? lease=null,Func<IReadOnlyList<KernelChoice>,bool>? acceptOpening=null)
    {
        if(input.UnsupportedAction is {} unmodeled)ReportBranchError("compact:effect:"+unmodeled);
        var tracking=meter.TrackPacked(origin);
        publishPacked=tracking.Publish;
        workLease=lease;
        reader=input.Graph?.Open(input.RetainedRootWork);
        var policy=input.Policy with
        {
            RetainedExecution=reader??input.Policy.RetainedExecution,
            ObservePhaseRoute=captureAlternatives?alternatives.Enqueue:input.Policy.ObservePhaseRoute,
            RequestWave=lease is null ? null : lease.EnterWave,
            ObserveTransitions=ObserveWork,
            ObserveRolloutSteps=tracking.CountLookahead,
            ObserveCapacityFailure=error=>Interlocked.CompareExchange(ref capacityError,error,null),
            ObserveBranchFailure=error=>ReportBranchError("compact:effect:"+error),
            AcceptTerminal=result=>ValidateTerminal(origin,meter,result,acceptOpening),
            AvailableWorkers=lease is null ? null : ()=>lease.Workers,
            MaxDegreeOfParallelism=lease is null ? input.Policy.MaxDegreeOfParallelism : SearchCapacity.Available,
        };
        var token=stop.Token;
        if(ExecutionContext.IsFlowSuppressed())task=Start();
        else using(ExecutionContext.SuppressFlow())task=Start();

        Task<Hot.SolverResult> Start() => Task.Run(()=>
        {
            try
            {
                var result=Hot.HotSearchCoordinator.Solve(input.Root,input.Names,input.Damage,policy,token,
                    progressCallback:progress=>
                    {
                        Interlocked.Exchange(ref expanded,progress.ReviewedWorldlines);
                        ObserveWork(progress.TotalTransitions);
                    },
                    onPreliminaryResult:result=>
                    {
                        CaptureWork(result);
                        Volatile.Write(ref partial,result);
                    });
                CaptureWork(result);
                return result;
            }
            finally
            {
                lease?.Finish();
            }
        },token);
    }

    private void CaptureWork(Hot.SolverResult result)
    {
        var work=ReadWork(result.TotalTransitionCount);
        publishedWork.AddOrUpdate(result,work);
        PublishWork(work);
    }

    private void ObserveWork(long transitions)
    {
        long now=Stopwatch.GetTimestamp();
        if(lastWorkReport!=0 && Stopwatch.GetElapsedTime(lastWorkReport,now).TotalMilliseconds<100)return;
        lastWorkReport=now;
        PublishWork(ReadWork(transitions));
    }

    private void PublishWork(Work work)
    {
        // Result announcements can describe an earlier point in the search.
        // Keep those counts on the result, rather than rewinding the live meter.
        var previous=Volatile.Read(ref latestWork);
        if(previous!=null)
            work=work with {
                NewTransitions=Math.Max(work.NewTransitions,previous.NewTransitions),
                ReusedTransitions=Math.Max(work.ReusedTransitions,previous.ReusedTransitions),
                InheritedTransitions=Math.Max(work.InheritedTransitions,previous.InheritedTransitions)
            };
        Volatile.Write(ref latestWork,work);
        publishPacked(work.NewTransitions,work.InheritedTransitions);
    }

    private Work ReadWork(long transitions)
    {
        long reused=reader?.ReusedCalls??0;
        return new(Math.Max(0,transitions-reused),reused,reader?.InheritedTransitions??0);
    }

    internal Work CountWork(Hot.SolverResult result)
        => publishedWork.TryGetValue(result,out var work) ? work : new(result.TotalTransitionCount,0,0);

    internal void Wake() => workLease?.Wake();

    internal bool Read(out Hot.SolverResult? result)
    {
        Wake();
        if(!task.IsCompleted)
        {
            result=Volatile.Read(ref partial);
            return false;
        }
        try
        {
            result=task.GetAwaiter().GetResult();
        }
        catch(Exception error) when(CannotRepresent(error))
        {
            TerminalError=RepresentationError(error);
            result=Volatile.Read(ref partial);
        }
        return true;
    }

    internal void Stop()
    {
        stop.Cancel();
        alternatives.Clear();
        _=task.ContinueWith(completed=>{_ = completed.Exception; stop.Dispose();},
            CancellationToken.None,TaskContinuationOptions.ExecuteSynchronously,TaskScheduler.Default);
    }
}

