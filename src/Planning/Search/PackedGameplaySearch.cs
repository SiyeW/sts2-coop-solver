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
using Wire = CoopBots.Kernel.ReferenceHot.SearchProcessWire;

namespace CoopSolver;

internal sealed class PackedGameplaySearch
{

    private const bool IgnoreLongTermRewards=true;

    internal sealed record RetainedBattle(CombatState Room,Hot.HotRules Rules,Hot.HotTeamState? Basis)
    {
        internal Guid LayoutId {get;}=Guid.NewGuid();
        internal Guid BattleId=>BattleIdentities.GetValue(Room,static _=>new()).Id;
        internal long PackedBytes=>SearchWorkerClient.PackedBytes(LayoutId);
        // A room can revisit a former rule layout, for example after undoing
        // an input. Its cached transitions remain available within the same budget.
        internal List<RetainedBattle> RuleLayouts {get;init;}=new();
    }

    private sealed class BattleIdentity {internal readonly Guid Id=Guid.NewGuid();}
    private static readonly ConditionalWeakTable<CombatState,BattleIdentity> BattleIdentities=new();

    private static Hot.PotionStrategySnapshot CapturePotions(KernelSession native,Player player)
    {
        if (!native.CanUsePotions(player))
            return new(Hot.SolverPotionPolicy.Disabled,[]);
        var usable=native.UsablePotions(player);
        var disabled=new List<Hot.PotionSlotDirective>();
        for (int slot=0;slot<player.PotionSlots.Count;slot++)
            if (CapturedBelt.At(native,player,slot) is {} potion &&
                (!usable.Contains(potion) ||
                 !KernelSession.CanModelPotion(potion) && !KernelSession.SupportsPotionSelection(potion)))
                disabled.Add(new(slot,potion.Id.Entry,Hot.SolverPotionDirective.Disabled));
        return new(Hot.SolverPotionPolicy.Smart,disabled);
    }

    internal sealed record Input(Hot.CombatRootSnapshot Root,Hot.SolverDisplayNames Names,Hot.SearchPolicySnapshot Policy,
        Hot.BattleDamageSnapshot Damage, Hot.SolverResult? Continuation,
        RetainedBattle? Battle)
    {
        internal string? UnsupportedAction {get;init;}
    }

    internal static Input RestartFrom(Input opening,SearchMemoryBudget memory)
    {
        if(opening.Battle is not {} old)
            return opening with {Continuation=null};
        var root=opening.Root.HotRoot;
        var fresh=new RetainedBattle(old.Room,root.Rules,root.RootCold?.Team);
        fresh.RuleLayouts.Add(fresh);
        memory.Trees.TrackPackedExecution(fresh);
        return opening with {Continuation=null,Battle=fresh};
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
            : beforeOpeningSetup is { } first
                ?Hot.HotTeamState.CaptureBeforeOpeningSetup(room,first,IgnoreLongTermRewards,activity.BySeat)
                :Hot.HotTeamState.Capture(room,retained?.Basis,IgnoreLongTermRewards,activity.BySeat);
        if (beforeOpeningSetup == null && team?.HasPendingSetup == true)
            return null;
        bool qualified=retained!=null && beforeOpeningSetup==null &&
            native.PlanningState(native.Party.Select(player=>player.NetId)).Reusable;
        Hot.HotRootBundle prepared;
        if(team!=null)
        {
            Hot.CombatHotState primary=default;
            var rules=team.ReadForSearch(ref primary,out var cold);
            prepared=new(rules,primary,cold);
        }
        else prepared=Hot.HotRootBuilder.BuildFromLive(room,room.Players[0],retained?.Rules,
            IgnoreLongTermRewards,activity.BySeat[0]);

        if(retained==null || beforeOpeningSetup!=null || qualified)
        {
            bool compatible=retained!=null && ReferenceEquals(prepared.Rules,retained.Rules) &&
                (team==null?retained.Basis==null:retained.Basis is {} basis && team.SharesRuleTables(basis));
            if(!compatible && qualified && retained!=null &&
                FindRetainedLayout(retained,prepared,out var restored) is {} previousLayout)
            {
                retained=previousLayout;
                prepared=restored;
                compatible=true;
            }
            if(!compatible)
            {
                if(retainedOnly)return null;
                var layouts=retained?.RuleLayouts??new List<RetainedBattle>();
                layouts.RemoveAll(layout=>layout.PackedBytes==0);
                retained=new RetainedBattle(room,prepared.Rules,prepared.RootCold?.Team){RuleLayouts=layouts};
                layouts.Add(retained);
            }
        }
        else retained=null;

        if(retainedOnly && retained?.PackedBytes is not >0)return null;
        var state=prepared.RootState;
        var captured=new Hot.CapturedHotRoot(prepared,
            Hot.ContinuationStamp.CaptureFromHot(in state,prepared.RootCold,prepared.Rules),0);
        return BuildInput(room,native,activity,previous,captured,retained,beforeOpeningSetup!=null,memory);
    }

    private static RetainedBattle? FindRetainedLayout(RetainedBattle current,Hot.HotRootBundle root,
        out Hot.HotRootBundle rebound)
    {
        rebound=root;
        var team=root.RootCold?.Team;
        foreach(var layout in current.RuleLayouts)
        {
            if(layout.PackedBytes==0)continue;
            if(team==null && layout.Basis==null && Hot.HotRuleLayout.FirstDifference(layout.Rules,root.Rules)==null)
            {
                rebound=root with {Rules=layout.Rules};
                return layout;
            }
            if(team!=null && layout.Basis is {} basis && team.RebindEquivalentRules(basis) is {} restored)
            {
                Hot.CombatHotState primary=default;
                var rules=restored.ReadForSearch(ref primary,out var cold);
                rebound=new(rules,primary,cold);
                return layout;
            }
        }
        return null;
    }

    private static Input? BuildInput(CombatState room,KernelSession native,Hot.BattleActivity activity,
        InteractiveSearch.Line? previous,Hot.CapturedHotRoot? prebuilt,RetainedBattle? retained,bool openingSetup,
        SearchMemoryBudget? memory,bool usePackedPosition=false)
    {
        var root=Hot.CombatRootSnapshot.Capture(room,potionThresholds:Hot.PotionHpThresholds.Default,
            prebuiltRoot:prebuilt,actingPlayer:room.Players.Count>1?room.Players[0]:null,usePackedPosition:usePackedPosition);
        var team=root.HotRoot.RootCold?.Team;
        var coverage=root.HotRoot.Rules.CoverageManifest;
        if(!coverage.CanSearch)
            throw new Hot.HotUnsupportedEffectException(string.Join(", ",coverage.UnsupportedReasons));
        bool pendingSetup = Hot.HotCombatEngine.HasPendingTurnSetup(root.HotRoot.RootState);
        if (pendingSetup != openingSetup)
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
            IgnoreLongTermRewards=IgnoreLongTermRewards,
            StopAtAcceptableBattleHpLoss=false,
            CaptureReplayState=true,
            UseNodeBudgets=team!=null,
            ContinueFrontier=!openingSetup && retained!=null,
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
                TeamPotions = Hot.HotTeamPotionPolicies.Capture(room,team,policy,strategies,activity.BySeat,usePackedPosition)
            };
        }
        else if (previous?.PackedResult is { } source && source.StartTurnNumber < native.TurnNumber)
            source.TryCreateContinuation(root.ContinuationStamp,native.Hp(native.Party[0].Creature),
                damage,out continuation);
        if (retained!=null)memory?.Trees.TrackPackedExecution(retained);
        return new(root,Hot.SolverDisplayNames.Capture(room),policy,damage,continuation,retained)
        {UnsupportedAction=team?.UnsupportedAction??coverage.UnsupportedReasons.FirstOrDefault()};
    }

    internal static Hot.HotRootBundle? AdvanceRound(Input input,int seat,out bool needsChoice)
    {
        var before=input.Root.HotRoot;
        var state=before.RootState;
        var cold=before.RootCold;
        var result=Hot.HotCombatEngine.Step(ref state,ref cold,before.Rules,new Hot.HotExecScratch(),
            Hot.HotAction.EndTurn(checked((byte)seat)));
        needsChoice=result.NeedsChoice;
        if(!result.Executed || needsChoice || result.Outcome!=Hot.HotCombatOutcome.Ongoing ||
            state.PlayerTurnNumber<=before.RootState.PlayerTurnNumber || Hot.HotCombatEngine.HasPendingTurnSetup(state))
            return null;
        if(cold?.Team is {} team && before.RootCold?.Team is {} original && team.HasPotionAccounting)
            team.WithPotionAccountingFrom(original).ReadForSearch(ref state,out cold);
        return new(before.Rules,state,cold);
    }

    internal static Input? CaptureAdvanced(CombatState room,KernelSession native,Hot.BattleActivity activity,
        Input previous,Hot.HotRootBundle advanced,SearchMemoryBudget memory)
    {
        var state=advanced.RootState;
        var captured=new Hot.CapturedHotRoot(advanced,Hot.ContinuationStamp.CaptureFromHot(in state,advanced.RootCold,advanced.Rules),0);
        try
        {
            return BuildInput(room,native,activity,null,captured,previous.Battle,false,memory,usePackedPosition:true);
        }
        catch(Exception error) when(CannotRepresent(error))
        {
            return null;
        }
    }

    internal static string? AdvancedPositionDifference(Hot.HotRootBundle packed,KernelSession native)
    {
        var state=packed.RootState;
        return Hot.PlanReplayState.Capture(in state,packed.RootCold,packed.Rules).FirstDifference(native);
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
        return input with {Continuation=null,Policy=input.Policy with {RequiredFirst=action,RootChoiceFilter=filter}};
    }

    private readonly CancellationTokenSource stop=new();
    private readonly Task<Hot.SolverResult> task;
    private readonly ConditionalWeakTable<Hot.SolverResult,Work> publishedWork=new();
    internal sealed record Work(long NewTransitions,long ReusedTransitions,long InheritedTransitions);
    private Work? latestWork;
    private int anyPotionLossFloor,noPotionLossFloor;
    internal Hot.HpLossProofBounds LossBounds =>
        new(Volatile.Read(ref anyPotionLossFloor),Volatile.Read(ref noPotionLossFloor));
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
    private sealed record AdmittedEnding(Hot.SolverResult Prediction,ReplayedEnding Replay);
    private AdmittedEnding? admittedEnding;
    internal ReplayedEnding? Recovered=>Volatile.Read(ref replayedEnding);
    internal InteractiveSearch.Line? AdmittedRoute=>Volatile.Read(ref admittedEnding)?.Replay.Line;

    internal ReplayedEnding? OpeningAdmission(Hot.SolverResult? result=null)
    {
        var admitted=Volatile.Read(ref admittedEnding);
        return admitted?.Replay.Prepared!=null &&
            (result==null || PackedRouteReplay.SameTerminal(admitted.Prediction,result))?admitted.Replay:null;
    }

    internal InteractiveSearch.Line? ReplayTerminal(KernelSession root,Hot.SolverResult result,
        PackedRouteReplay.PreviewCheckpoint? prefix,out string? failure)
    {
        if(Volatile.Read(ref admittedEnding) is {} known && PackedRouteReplay.SameTerminal(known.Prediction,result))
        {
            failure=null;
            return known.Replay.Line with {PackedResult=result};
        }
        return PackedRouteReplay.Convert(root,result,out failure,keepReplayedEnding:true,verifiedPrefix:prefix);
    }

    private bool ValidateTerminal(KernelSession origin,SimulationMeter meter,Hot.SolverResult result,
        Func<IReadOnlyList<KernelChoice>,bool>? acceptOpening)
    {
        using var count=meter.Enter();
        KernelSession? prepared=null;
        IReadOnlyList<KernelChoice> opening=[];
        var line=PackedRouteReplay.Convert(origin,result,out var error,
            observeOpening:acceptOpening==null?null:state=>prepared=state,
            observeOpeningChoices:acceptOpening==null?null:choices=>opening=choices,keepReplayedEnding:true);
        bool acceptableMenu=acceptOpening==null || acceptOpening(opening);
        if(error==null && line is {Ending.Verified:true,Risks.Length:0} && acceptableMenu)
        {
            if(Interlocked.Exchange(ref recordedTerminal,1)==0)
                RouteTrace.Write("packed_terminal_admitted",new {root=RouteTrace.RootId(origin),
                    round=origin.TurnNumber,end=line.EndTurn,visits=meter.Actions,
                    line.Ending.Victory,line.Ending.TrainingTimedOut});
            Volatile.Write(ref admittedEnding,new(result,new(line with {FoundAt=meter.Actions,FoundNodes=Expanded},prepared,opening)));
            return true;
        }
        if(error!=null || line is {Risks.Length:>0})
            ReportBranchError(line is {Risks.Length:>0} risky?"compact:effect:"+risky.Risks[0]:ReplayError(error));
        if(line is {Ending.Verified:true,Risks.Length:0} && acceptableMenu)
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
    private int recordedTerminal;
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
        var token=stop.Token;
        if(ExecutionContext.IsFlowSuppressed())task=Start();
        else using(ExecutionContext.SuppressFlow())task=Start();

        Task<Hot.SolverResult> Start()=>Task.Run(()=>
        {
            long lookahead=0;
            var clock=new Stopwatch();
            void Report(Wire.Message message)
            {
                if(message.Result!=null)message.Result.Forecast=input.Root.Forecast;
                if(message.Work is not {} metrics)return;
                Interlocked.Exchange(ref expanded,metrics.Expanded);
                var work=new Work(Math.Max(0,metrics.Transitions-metrics.Reused),metrics.Reused,metrics.Inherited);
                if(message.Result!=null)publishedWork.AddOrUpdate(message.Result,work);
                PublishWork(work,message.Kind=="done");
                if(metrics.Lookahead>lookahead)
                {
                    tracking.CountLookahead((int)Math.Min(int.MaxValue,metrics.Lookahead-lookahead));
                    lookahead=metrics.Lookahead;
                }
            }

            Wire.Message? Handle(Wire.Message message)
            {
                Report(message);
                long measured=message.Work is {} metrics?Math.Max(0,metrics.Transitions-metrics.Reused):0;
                switch(message.Kind)
                {
                    case "wave":
                        lease?.EnterWave(clock,token,newTransitions:measured);
                        return new("reply",Workers:lease?.Workers??1);
                    case string kind when kind.StartsWith("yield/",StringComparison.Ordinal):
                        lease?.EnterWave(clock,token,kind[6..],measured);
                        return new("reply",Workers:lease?.Workers??1);
                    case "validate" when message.Result is {} terminal:
                        return new("reply",Accepted:ValidateTerminal(origin,meter,terminal,acceptOpening));
                    case "choice" when message.Choice is {} choice && input.Policy.RootChoiceFilter is {} filter:
                        var state=choice.State;
                        return new("reply",Accepted:filter(in state,choice.Cold,choice.Rules,choice.Action,choice.Picks));
                    case "preview":Volatile.Write(ref partial,message.Result);break;
                    case "loss-proof" when message.LossBounds is {} bounds:
                        Volatile.Write(ref anyPotionLossFloor,bounds.AnyPotion);
                        Volatile.Write(ref noPotionLossFloor,bounds.NoPotion);
                        break;
                    case "alternative" when message.Result is {} alternative:alternatives.Enqueue(()=>alternative);break;
                    case "capacity":Interlocked.CompareExchange(ref capacityError,message.Error,null);break;
                    case "branch":ReportBranchError("compact:effect:"+message.Error);break;
                }
                return null;
            }

            try
            {
                var request=new Wire.Search(input.Battle?.BattleId??Guid.Empty,input.Battle?.LayoutId??Guid.Empty,
                    SearchMemoryBudget.ConfiguredLimit,input.Root.Freeze(),
                    input.Names.Freeze(),input.Damage,Wire.Policy.Capture(input.Policy with {MaxDegreeOfParallelism=SearchCapacity.Available}),
                    captureAlternatives,input.Policy.RootChoiceFilter!=null);
                var response=SearchWorkerClient.Run(request,Handle,token);
                token.ThrowIfCancellationRequested();
                if(response.Result is not {} result)throw new SearchWorkerClient.Failed(response.Error??"Search worker returned no result");
                Report(response);
                return result;
            }
            finally{lease?.Finish();}
        },token);
    }

    private void PublishWork(Work work,bool completed)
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
        // A wave reservation or an empty recount can precede the first search
        // sample. Only a final response can confirm zero for a carried route.
        if(completed || work.NewTransitions>0 || work.InheritedTransitions>0)
            publishPacked(work.NewTransitions,work.InheritedTransitions);
    }

    internal Work CountWork(Hot.SolverResult result)
        => publishedWork.TryGetValue(result,out var work) ? work : new(result.TotalTransitionCount,0,0);

    internal (string State,long ElapsedMs,int WaveCount) WaveSnapshot()
        => task.IsCompleted?("completed",0,workLease?.Grants??0):workLease?.Snapshot()??("no-lease",0,0);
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
        catch(Exception error) when(CannotRepresent(error) || error is SearchWorkerClient.Failed)
        {
            TerminalError=error is SearchWorkerClient.Failed?"compact:worker:"+error.Message:RepresentationError(error);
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

