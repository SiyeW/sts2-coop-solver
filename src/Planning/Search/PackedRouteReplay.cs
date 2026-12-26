using System;
using System.Collections.Generic;
using System.Linq;
using CoopBots.Kernel;
using CoopBots.Kernel.Vendor;
using CoopBots.Kernel.Vendor.Engine.Common;
using CoopBots.Kernel.Vendor.Engine.InCombat.Simulation;
using Hot = CoopBots.Kernel.ReferenceHot;

namespace CoopSolver;

// Translates materialized packed actions at the existing CoopSolver replay
// boundary. Rule execution and search remain in their respective built kernels.
internal static class PackedRouteReplay
{
    private static int choiceMismatchSamples;
    private static readonly bool BatchDiagnostics=Environment.GetEnvironmentVariable("COOP_BATCH_EVENTS")!=null;
    // A recovered ending comes entirely from replay. The mismatch is still
    // reported and the line carries no compact continuation or search proof.
    internal static InteractiveSearch.Line? Convert(KernelSession root, Hot.SolverResult result,out string? failure,
        Action<int,KernelSession>? observeAction = null, Action<KernelSession>? observeOpening = null,
        Action<IReadOnlyList<KernelChoice>>? observeOpeningChoices = null, bool keepReplayedEnding = false,
        PreviewCheckpoint? verifiedPrefix = null)
    {
        var route=ConvertCore(root,result,false,keepReplayedEnding,out failure,observeAction,observeOpening,observeOpeningChoices,
            verifiedPrefix,out _);
        if(failure!=null && RouteTrace.SampleReplayError(root,failure))
        {
            var steps=result.BestNode.Actions.Where(action=>action.Turn>=result.StartTurnNumber).ToArray();
            // Keep the failing action even in a long battle, without growing the trace.
            const string marker="Packed route step ";
            int offset=failure.Contains("Replay end:",StringComparison.Ordinal) ? Math.Max(0,steps.Length-80) : 0;
            int end=failure.IndexOf(',');
            if(failure.StartsWith(marker,StringComparison.Ordinal) &&
               end>marker.Length && int.TryParse(failure.AsSpan(marker.Length,end-marker.Length),out int failedStep))
                offset=Math.Clamp(failedStep-72,0,Math.Max(0,steps.Length-80));
            RouteTrace.Write("packed_replay_error",new {
                root=RouteTrace.RootId(root),replayRound=root.TurnNumber,packedRound=result.StartTurnNumber,
                failure,recovered=route!=null,stepCount=steps.Length,result.CombatOutcome,result.PartyCombatEndHp,result.Snapshot.EnemyHp,
                firstStep=offset+1,steps=steps.Skip(offset).Take(80).Select(action=>new {
                    round=action.Turn,seat=action.PlayerSeat+1,kind=action.Kind.ToString(),
                    cardOrPotion=action.Kind==Hot.PlanActionKind.UsePotion?action.PotionId:action.CardId,
                    action.TargetCombatId,action.TargetIndex,action.TargetPlayerSeat,action.PotionSlot,
                    action.CardUpgradeLevel,action.CardEnchantmentId,action.ReplayCount
                }).ToArray()
            });
        }
        return route;
    }

    internal sealed record PreviewCheckpoint(KernelSession Root,KernelSession End,InteractiveSearch.Line Line,
        Hot.SelectedSearchPlan Plan,int[] StepIndices,IReadOnlyList<Hot.PredictedPotionUse> Potions,
        IReadOnlyList<Hot.PredictedRevival> Revivals);

    internal static InteractiveSearch.Line? VerifyPrefix(KernelSession root,Hot.SolverResult result,
        PreviewCheckpoint? previous,out PreviewCheckpoint? checkpoint,
        Action<IReadOnlyList<KernelChoice>>? observeOpeningChoices=null)
        => ConvertCore(root,result,true,false,out _,null,null,observeOpeningChoices,previous,out checkpoint);

    private static InteractiveSearch.Line? ConvertCore(KernelSession root, Hot.SolverResult result,
        bool allowPrefix, bool keepReplayedEnding, out string? failure, Action<int,KernelSession>? observeAction,
        Action<KernelSession>? observeOpening,Action<IReadOnlyList<KernelChoice>>? observeOpeningChoices,
        PreviewCheckpoint? previous,out PreviewCheckpoint? replayCheckpoint)
    {
        failure=null;replayCheckpoint=null;
        bool openingSetup=!result.WasReused && result.TurnSetupPlayState!=null;
        bool prefix = result.CombatOutcome == Hot.HotCombatOutcome.Ongoing;
        if (prefix && !allowPrefix)
        {
            failure = "Packed route has no terminal outcome yet.";
            return null;
        }
        int potionCursor=0, revivalCursor=0;
        string? difference=null,replayFailure=null;
        if (result.PartyCombatEndHp?.Length != root.Party.Count ||
            result.PartyPostCombatHp?.Length != root.Party.Count ||
            result.PartyCombatEndMaxHp?.Length != root.Party.Count)
        {
            failure=$"Packed ending health lengths do not match the captured party ({root.Party.Count} seats; "+
                $"combat {result.PartyCombatEndHp?.Length}, run {result.PartyPostCombatHp?.Length}, maximum {result.PartyCombatEndMaxHp?.Length}).";
            return null;
        }
        if (openingSetup)
        {
            var prepared = root.ForkForReplay();
            var pending = new Queue<Hot.PlanCardChoice>(result.TurnSetupChoices);
            IReadOnlyList<KernelChoice> choices;
            try
            {
                using var menus = new ExactMenus(prepared,[],opening:true,guide:Guide(prepared,pending));
                if (!prepared.ForecastOpeningSetup(out choices) || pending.Count != 0)
                {
                    failure = "原生开局选牌未能完成复核。";
                    return null;
                }
            }
            catch (InvalidOperationException error)
            {
                failure = error.GetBaseException().Message;
                return null;
            }
            if (!prepared.HasTerminal && result.BestNode.ReplayStates != null)
            {
                if (result.BestNode.PreparedReplayState is not {} checkpoint)
                {
                    difference = "Packed route has no post-opening observation.";
                }
                else if (checkpoint.FirstDifference(prepared) is {} mismatch)
                    difference = "Packed route post-opening state differs: " + mismatch;
            }
            if (difference==null && !ResourcesMatch(root,prepared,-1))
                difference = "Packed route opening resource events differ.";
            if (difference!=null && !keepReplayedEnding)
            {
                failure = difference;
                return null;
            }
            root = prepared;
            observeOpening?.Invoke(root);
            observeOpeningChoices?.Invoke(choices);
        }

        var plan = result.BestNode;
        var stepIndices=Enumerable.Range(0,plan.Actions.Count)
            .Where(index=>plan.Actions[index].Turn>=result.StartTurnNumber).ToArray();
        InteractiveSearch.Line? route = null;
        KernelSession? replayEnd = null;
        KernelSession? beforeLastStep = null;
        KernelSession? lastObservedStep = null;
        (InteractiveSearch.Line,KernelSession)? known=null;
        if(!openingSetup && observeAction==null && previous!=null &&
            ReusesPrefix(previous,root,result,stepIndices))
        {
            known=(previous.Line,previous.End);
            potionCursor=previous.Potions.Count;
            revivalCursor=previous.Revivals.Count;
            if(prefix && previous.StepIndices.Length==stepIndices.Length)
            {
                route=previous.Line;
                replayEnd=previous.End;
            }
        }
        if(route==null)
            foreach (var _ in InteractiveSearch.ReplayRoute(root,stepIndices.Length,ApplyStep,
                (found,end)=>{route=found;replayEnd=end;},allowUnfinished:prefix,verifiedPrefix:known)) { }

        if (prefix)
        {
            if (route is { VerifiedPrefix:true, Ending:null, Risks.Length:0 } && route.Steps.Length == stepIndices.Length &&
                potionCursor == result.PotionUses.Count && revivalCursor == result.Revivals.Count &&
                route.Hp.SequenceEqual(result.PartyCombatEndHp) && route.EnemyHp == result.Snapshot.EnemyHp)
            {
                if(!openingSetup && replayEnd!=null && route.Steps[^1].TurnStartChoices is {StartsPlayerPhase:true})
                    replayCheckpoint=new(root,replayEnd,route,plan,stepIndices,result.PotionUses,result.Revivals);
                return route;
            }

            failure = FirstReplayFailure("Packed prefix does not match the replayed position.");
            return null;
        }

        bool trainingTimedOut=result.CombatOutcome==Hot.HotCombatOutcome.EventDefeat;
        bool partySurvived=result.CombatOutcome is Hot.HotCombatOutcome.Victory or Hot.HotCombatOutcome.EventDefeat;
        int expectedEnemies=partySurvived?0:result.Snapshot.EnemyHp;
        if (route?.Ending is not { Verified:true } ending)
        {
            string fallback="Route ended before native combat settled.";
            if (BatchDiagnostics && lastObservedStep!=null)
                fallback+=$" Packed: {result.CombatOutcome}, party HP=[{string.Join(",",result.PartyCombatEndHp)}], enemy HP={expectedEnemies}. "+
                    "Replay end: "+BoardEvidence(lastObservedStep);
            failure=FirstReplayFailure(fallback);
            return null;
        }
        if (difference!=null)
            failure=difference;
        else if (
            ending.TrainingTimedOut!=trainingTimedOut ||
            ending.Victory!=partySurvived ||
            route.Steps.Length != stepIndices.Length ||
            // The scoring summary can retain HP from an opponent that already left.
            route.EnemyHp != expectedEnemies ||
            !ending.PostCombatHp.SequenceEqual(result.PartyCombatEndHp))
        {
            string predicted=$"{result.CombatOutcome}, steps={stepIndices.Length}, party HP=[{string.Join(",",result.PartyCombatEndHp)}], enemy HP={expectedEnemies}";
            string observed=$"{(ending.Victory?"victory":ending.TrainingTimedOut?"timeout":"defeat")}, steps={route.Steps.Length}, party HP=[{string.Join(",",ending.PostCombatHp)}], enemy HP={route.EnemyHp}";
            string diagnostic=$"Packed: {predicted}. Replay: {observed}.";
            if(BatchDiagnostics && replayEnd!=null)
                diagnostic+=(beforeLastStep!=null?" Replay before last step: "+BoardEvidence(beforeLastStep):"")+
                    " Replay end: "+BoardEvidence(replayEnd);
            failure=ending.TrainingTimedOut==trainingTimedOut &&
                ending.Victory==partySurvived && route.Steps.Length==stepIndices.Length &&
                ending.PostCombatHp.SequenceEqual(result.PartyCombatEndHp) && route.EnemyHp!=expectedEnemies
                ?$"compact:enemy_hp:{expectedEnemies}:{route.EnemyHp}|{diagnostic}"
                :diagnostic;
        }
        else if (!(ending.AfterVictoryHp??ending.PostCombatHp).SequenceEqual(result.PartyPostCombatHp))
            failure="CoopSolver route post-victory health differs from the packed search.";
        else if (!ending.CombatEndMaxHp!.SequenceEqual(result.PartyCombatEndMaxHp))
            failure=$"CoopSolver route ending max HP differs. Packed: [{string.Join(",",result.PartyCombatEndMaxHp)}]. Replay: [{string.Join(",",ending.CombatEndMaxHp!)}].";
        else if (ending.UnrecoveredGold!=(result.Snapshot.UnrecoveredGold??0) ||
            ending.UnrecoveredCards!=(result.Snapshot.UnrecoveredCards??0) ||
            ending.TheftCarrierEscaped!=result.TheftCarrierEscaped ||
            ending.EncounterGoldPercent!=result.EncounterGoldPercent)
            failure=$"CoopSolver route ending loot differs from the packed search. "+
                $"Packed (gold/cards/carrier escaped/reward percent): {result.Snapshot.UnrecoveredGold??0}/"+
                $"{result.Snapshot.UnrecoveredCards??0}/{result.TheftCarrierEscaped}/{result.EncounterGoldPercent}. "+
                $"Replay: {ending.UnrecoveredGold}/{ending.UnrecoveredCards}/{ending.TheftCarrierEscaped}/{ending.EncounterGoldPercent}.";
        else if (potionCursor!=result.PotionUses.Count || revivalCursor!=result.Revivals.Count)
            failure = "Packed route has extra resource events.";
        return failure==null ? route with { PackedResult = result }
            : keepReplayedEnding && route.Risks.Length==0 ? route : null;

        string FirstReplayFailure(string fallback)=>difference==null?replayFailure??fallback:
            replayFailure==null?difference:difference+" Later failure: "+replayFailure;

        bool ResourcesMatch(KernelSession before,KernelSession after,int step)
        {
            var initial=(SimulatedCombatState)before.Simulator.State.CombatState;
            var current=(SimulatedCombatState)after.Simulator.State.CombatState;
            var used=current.PotionUses;
            var expected=result.PotionUses;
            for (int i=initial.PotionUses.Count;i<used.Count;i++)
            {
                if (potionCursor>=expected.Count)
                    return false;
                var projected=expected[potionCursor++];
                var actual=used[i];
                if (projected.StepIndex!=step || projected.PlayerSeat>=after.Party.Count ||
                    after.Party[projected.PlayerSeat].NetId!=actual.Seat || projected.Slot!=actual.Slot ||
                    projected.PotionId!=actual.PotionId || projected.Automatic!=actual.Automatic)
                    return false;
            }
            if (potionCursor<expected.Count && expected[potionCursor].StepIndex==step)
                return false;

            var startRevival=DeathSaves.Read(before);
            var revival=DeathSaves.Read(after);
            var expectedRevivals=result.Revivals;
            int end=revivalCursor;
            while (end<expectedRevivals.Count && expectedRevivals[end].StepIndex==step)
                end++;
            for (int i=end-1;i>=revivalCursor;i--)
            {
                if (revival==null || ReferenceEquals(revival,startRevival))
                    return false;
                var projected=expectedRevivals[i];
                var actual=revival.Event;
                if (projected.PlayerSeat>=after.Party.Count || after.Party[projected.PlayerSeat].NetId!=actual.Seat ||
                    projected.SourceId!=actual.Source || projected.Potion!=actual.Potion || projected.Hp!=actual.Hp)
                    return false;
                revival=revival.Previous;
            }
            revivalCursor=end;
            return ReferenceEquals(revival,startRevival);
        }

        bool ApplyStep(KernelSession parent, ref KernelSession child, int index,
            out KernelTeamSearch.Action? played, out TreeStep? recipe)
        {
            int step=stepIndices[index];
            if(BatchDiagnostics && index==stepIndices.Length-1)
                beforeLastStep=parent;
            var action=plan.Actions[step];
            string model=action.Kind==Hot.PlanActionKind.UsePotion?action.PotionId:action.CardId;
            played = null;
            recipe = null;
            ReplayCoverage.Begin(child);
            try
            {
                var move = Bind(parent, action);
                var pending = new Queue<Hot.PlanCardChoice>(action.GetActionChoicesInExecutionOrder()
                    .Concat(action.TurnStartChoices ?? Array.Empty<Hot.PlanCardChoice>()));
                var guide = Guide(parent,pending);

                if (!ActionFrontier.Apply(child, move, [], out played, out var receipt, null, out var error, guide: guide)
                    || played is null)
                    throw new InvalidOperationException(error);
                if (pending.Count != 0)
                    throw new InvalidOperationException("Packed route left an unconsumed choice: "+
                        string.Join(", ",pending.Select(choice=>$"{choice.SourceId}/{choice.Effect}/{choice.Timing}"))+
                        (BatchDiagnostics?". Replay before: "+BoardEvidence(parent)+"; replay after: "+BoardEvidence(child):""));
                if (BatchDiagnostics) lastObservedStep=child;
                observeAction?.Invoke(index,child);
                var checkpoint = plan.ReplayStates?[step];
                if(difference==null)
                {
                    string? mismatch=!ResourcesMatch(parent,child,step)?"resource events":
                        prefix && checkpoint==null?"missing exact observation":checkpoint?.FirstDifference(child);
                    if(mismatch!=null)
                    {
                        difference=$"Packed route step {index + 1}, turn {action.Turn}, {action.Kind}/{model}: {mismatch}.";
                        if(!BatchDiagnostics && mismatch.Contains(" count (",StringComparison.Ordinal) &&
                            (uint)move.Seat<(uint)parent.Party.Count)
                        {
                            var actor=parent.Party[move.Seat];
                            difference+=" Exhaust before: "+string.Join(",",parent.Exhaust(actor).Take(20).Select(c=>c.Id.Entry))+
                                "; replay plays: "+string.Join(",",child.Simulator.History.Entries.Skip(parent.Simulator.History.Entries.Count)
                                    .OfType<CombatPredictionCardPlayStartedEntry>().Take(16).Select(e=>e.Card.Id));
                        }
                        if(BatchDiagnostics)
                            difference+=" Replay before: "+BoardEvidence(parent)+"; replay after: "+BoardEvidence(child)+
                                "; replay plays: "+string.Join(", ",child.Simulator.History.Entries.Skip(parent.Simulator.History.Entries.Count)
                                    .OfType<CombatPredictionCardPlayStartedEntry>().Take(16).Select(entry=>
                                        $"{entry.Card.Id}+{entry.Card.UpgradeLevel}({entry.CardPlay.Resources.EnergyValue})"))+
                                "; drawn for autoplay: "+string.Join(", ",child.Simulator.History.Entries.Skip(parent.Simulator.History.Entries.Count)
                                    .OfType<CombatPredictionAutoPlayFromDrawPileEntry>().Take(16).Select(entry=>entry.Card.Id))+
#if !COOPSOLVER_GAME_STABLE
                                "; skipped: "+(child.Simulator.LastAutoSkip ?? "-")+
#endif
                                "; replay damage: "+string.Join(", ",child.Simulator.History.Entries.Skip(parent.Simulator.History.Entries.Count)
                                    .OfType<CombatPredictionDamageReceivedEntry>().Take(16).Select(hit=>
                                        $"{hit.Dealer?.Monster?.Id.Entry??hit.Source.Id??"-"}→{hit.Receiver.Monster?.Id.Entry??"player"} "+
                                        $"{hit.Result.BlockedDamage} blocked/{hit.Result.UnblockedDamage} HP"));
                        if(!keepReplayedEnding)return false;
                    }
                }
                recipe = new TreeStep(move, guide.Digits(), receipt);
                return true;
            }
            catch (Exception error) when (error is InvalidOperationException or ArgumentException or NotSupportedException)
            {
                replayFailure = $"Packed route step {index + 1}, turn {action.Turn}, {action.Kind}/{model}: {error.Message}"+(BatchDiagnostics ? " before="+BoardEvidence(parent)+" after="+BoardEvidence(child) : "");
                return false;
            }
            finally
            {
                ReplayCoverage.End(played);
            }
        }
    }

    private static string BoardEvidence(KernelSession position)
    {
        var party=string.Join(" | ",position.Party.Select(player=>
            $"{position.Hp(player.Creature)} HP, {position.Simulator.State.GetCreature(player.Creature).Block} block, "+
            $"sandpit {position.SandpitTurnsRemaining(player.Creature)} "+
            $"[{string.Join(", ",position.Hand(player).Select(card=>card.Id.Entry))}] "+
            $"draw [{string.Join(", ",position.Simulator.State.GetPlayerCombatState(player).DrawPile.Cards.Take(8).Select(c=>c.Preview.Id.Entry))}]"));
        var enemies=string.Join(", ",position.Enemies.Select(enemy=>
            $"{enemy.Monster?.Id.Entry}#{enemy.CombatId}={position.Hp(enemy)}"));
        return $"turn {position.TurnNumber}: {party}; enemies [{enemies}]";
    }

    private static bool ReusesPrefix(PreviewCheckpoint previous,KernelSession root,Hot.SolverResult result,int[] steps)
    {
        int length=previous.StepIndices.Length;
        if(!ReferenceEquals(previous.Root,root) || length==0 || length>steps.Length)return false;
        var plan=result.BestNode;
        for(int i=0;i<length;i++)
            if(!SameAction(previous.Plan.Actions[previous.StepIndices[i]],plan.Actions[steps[i]]))return false;
        int last=steps[length-1];
        return plan.ReplayStates?[last] is {} boundary && boundary.FirstDifference(previous.End)==null &&
            previous.Potions.SequenceEqual(result.PotionUses.TakeWhile(item=>item.StepIndex<=last)) &&
            previous.Revivals.SequenceEqual(result.Revivals.TakeWhile(item=>item.StepIndex<=last));
    }

    // Both results belong to one search root. Match executable instructions
    // and the checked outcome separately from mutable search telemetry.
    internal static bool SameTerminal(Hot.SolverResult a,Hot.SolverResult b)
    {
        if(ReferenceEquals(a,b))return true;
        if(a.TurnSetupPlayState!=null || b.TurnSetupPlayState!=null || a.StartTurnNumber!=b.StartTurnNumber ||
            a.CombatOutcome!=b.CombatOutcome || a.Snapshot.Turn!=b.Snapshot.Turn || a.Snapshot.EnemyHp!=b.Snapshot.EnemyHp ||
            a.Snapshot.UnrecoveredGold!=b.Snapshot.UnrecoveredGold || a.Snapshot.UnrecoveredCards!=b.Snapshot.UnrecoveredCards ||
            a.TheftCarrierEscaped!=b.TheftCarrierEscaped || a.EncounterGoldPercent!=b.EncounterGoldPercent ||
            !SameHealth(a.PartyCombatEndHp,b.PartyCombatEndHp) || !SameHealth(a.PartyPostCombatHp,b.PartyPostCombatHp) ||
            !SameHealth(a.PartyCombatEndMaxHp,b.PartyCombatEndMaxHp) ||
            !a.PotionUses.SequenceEqual(b.PotionUses) || !a.Revivals.SequenceEqual(b.Revivals))
            return false;
        var prior=a.BestNode.Actions;
        var next=b.BestNode.Actions;
        if(prior.Count!=next.Count)return false;
        for(int i=0;i<prior.Count;i++)
            if(!SameAction(prior[i],next[i]))return false;
        return true;
    }

    private static bool SameHealth(int[]? a,int[]? b)=>a!=null && b!=null && a.AsSpan().SequenceEqual(b);

    private static bool SameAction(Hot.PlanAction a,Hot.PlanAction b)=>
        a.Kind==b.Kind && a.Turn==b.Turn && a.PlayerSeat==b.PlayerSeat &&
        a.CardId==b.CardId && a.CardStateKey==b.CardStateKey && a.CardStateOccurrence==b.CardStateOccurrence &&
        a.TargetIndex==b.TargetIndex && a.TargetCombatId==b.TargetCombatId && a.TargetPlayerSeat==b.TargetPlayerSeat &&
        a.PotionSlot==b.PotionSlot && a.PotionId==b.PotionId &&
        a.NestedChoicesBeforePrimary==b.NestedChoicesBeforePrimary && SameChoice(a.Choice,b.Choice) &&
        SameChoices(a.NestedChoices,b.NestedChoices) && SameChoices(a.TurnStartChoices,b.TurnStartChoices);

    private static bool SameChoices(IReadOnlyList<Hot.PlanCardChoice>? a,IReadOnlyList<Hot.PlanCardChoice>? b)
    {
        int count=a?.Count??0;
        if(count!=(b?.Count??0))return false;
        for(int i=0;i<count;i++)
            if(!SameChoice(a![i],b![i]))return false;
        return true;
    }

    private static bool SameChoice(Hot.PlanCardChoice? a,Hot.PlanCardChoice? b)=>
        ReferenceEquals(a,b) || (a!=null && b!=null && a.Effect==b.Effect && a.SourcePile==b.SourcePile &&
            a.SourceId==b.SourceId && a.ContextId==b.ContextId && a.Timing==b.Timing && a.PlayerSeat==b.PlayerSeat &&
            a.Cards.SequenceEqual(b.Cards));

    internal static bool CheckActionChoices(KernelSession root,Move move,IEnumerable<Hot.PlanCardChoice> choices,
        Func<IReadOnlyList<KernelChoice>,bool> accept)
    {
        try
        {
            var fork=root.ForkForReplay();
            var pending=new Queue<Hot.PlanCardChoice>(choices);
            var guide=Guide(root,pending);
            bool applied=ActionFrontier.Apply(fork,move,[],out var action,out _,null,out var error,guide:guide);
            bool matched=applied && pending.Count==0 && action!=null && accept(HandChoiceProbe.Choices(action));
            if(!matched && BatchDiagnostics)
                RouteTrace.Write("menu_branch_rejected",new {
                    move=move.Key,move.Seat,move.Slot,move.Target,applied,error,remaining=pending.Count,
                    choices=action==null?null:HandChoiceProbe.Choices(action).Select(c=>new {
                        c.Owner,c.Source,c.Pile,c.Minimum,c.Maximum,c.Options,c.Cards
                    }).ToArray()
                });
            return matched;
        }
        catch(Exception error) when(error is InvalidOperationException or ArgumentException or NotSupportedException)
        {
            if(BatchDiagnostics)RouteTrace.Write("menu_branch_rejected",new {move=move.Key,error=error.Message});
            return false;
        }
    }

    private static NativeMenuPlan Guide(KernelSession ownerRoot,Queue<Hot.PlanCardChoice> pending)
        => new NativeMenuPlan((_, owner, request, options, minimum, maximum) =>
        {
            string source = request.MenuSource ?? request.SourceId;
            if (!pending.TryPeek(out var choice))
            {
                if (options.Count==0) return [];
                throw new InvalidOperationException($"Unexpected native selection: {source} ({options.Count} options, take {minimum}–{maximum})");
            }
            bool matchesOwner=choice.PlayerSeat < 0 || ((uint)choice.PlayerSeat < (uint)ownerRoot.Party.Count &&
                (options.FirstOrDefault()?.Preview.Owner ?? owner)?.NetId == ownerRoot.Party[choice.PlayerSeat].NetId);
            bool matchesSource=choice.SourceId.Length==0 || choice.SourceId==request.SourceId || choice.SourceId==request.MenuSource;
            bool matches=matchesOwner && matchesSource && choice.Effect.ToString()==request.Effect.ToString() &&
                choice.SourcePile==request.SourcePile && choice.Timing.ToString()==request.Timing.ToString();
            // A native selector can have no options even when the compact route needs no choice.
            // Leave any decision for a later selector in the queue.
            if (options.Count==0 && (!matches || choice.Cards.Count!=0)) return [];
            if (!matches)
                throw new InvalidOperationException($"Selection {source}: expected {choice.SourceId}/{choice.Effect}/{choice.SourcePile}/{choice.Timing}, "
                    + $"observed {request.SourceId}/{request.Effect}/{request.SourcePile}/{request.Timing}.");
            pending.Dequeue();
            return Select(options, choice, request.PausedOptionKeys, request.Spec?.SourceCards);
        });

    private static Move Bind(KernelSession board, Hot.PlanAction action)
    {
        if (action.Turn != board.TurnNumber)
            throw new InvalidOperationException("Packed route turn differs from the replay turn.");
        if ((uint)action.PlayerSeat >= (uint)board.Party.Count)
            throw new InvalidOperationException("Packed action owner is outside the party.");
        var player = board.Party[action.PlayerSeat];
        uint? targetId = action.TargetCombatId;
        if (action.TargetPlayerSeat >= 0)
        {
            if (action.TargetPlayerSeat >= board.Party.Count ||
                board.Party[action.TargetPlayerSeat].Creature.CombatId is not {} playerTarget ||
                (targetId.HasValue && targetId.Value != playerTarget))
                throw new InvalidOperationException("Packed action player target does not match the party.");
            targetId = playerTarget;
        }

        // Compact actions omit a target only when it is redundant.
        bool implicitTarget=!targetId.HasValue && action.TargetIndex<0 && action.TargetPlayerSeat<0;
        if (action.Kind == Hot.PlanActionKind.UsePotion)
        {
            var bottle=CapturedBelt.At(board,player,action.PotionSlot);
            if (bottle==null || bottle.Id.Entry!=action.PotionId || !board.UsablePotions(player).Contains(bottle) ||
                !KernelSession.CanModelPotion(bottle) && !KernelSession.SupportsPotionSelection(bottle))
                throw new InvalidOperationException("Packed potion identity or availability changed.");
            if(implicitTarget)targetId=OnlyTarget(board.PotionTargets(bottle).Select(target=>target?.CombatId));
            return new Move(action.PlayerSeat,MoveKind.Potion,action.PotionSlot,action.PotionId,targetId);
        }

        if (action.Kind == Hot.PlanActionKind.EndTurn)
            return new Move(action.PlayerSeat,MoveKind.End,-1,"",null);
        if (action.Kind != Hot.PlanActionKind.PlayCard)
            throw new InvalidOperationException("Unsupported packed route action "+action.Kind);

        var hand = board.SimulatedHand(player);
        int slot = Enumerable.Range(0, hand.Count)
            .Where(index=>hand[index].Preview.Id.Entry==action.CardId && PackedKey(hand[index])==action.CardStateKey)
            .Skip(action.CardStateOccurrence).DefaultIfEmpty(-1).First();
        if (slot<0)
        {
            var available=hand.Where(card=>card.Preview.Id.Entry==action.CardId).Select(PackedKey);
            throw new InvalidOperationException($"No exact card identity in hand for {action.CardId} occurrence {action.CardStateOccurrence}: " +
                $"expected {action.CardStateKey}; available [{string.Join(", ",available)}]");
        }
        var card = hand[slot];
        if(implicitTarget)targetId=OnlyTarget(board.Targets(card).Select(target=>target?.CombatId));
        int matches = 0;
        foreach (var target in board.CardTargets(card))
            if (target?.CombatId==targetId) matches++;
        if (matches!=1)
            throw new InvalidOperationException("Packed card target is missing or ambiguous for " + action.CardId);
        return new Move(action.PlayerSeat,MoveKind.Card,slot,CardChoiceSupport.ChoiceCardKey(card),targetId);
    }

    private static uint? OnlyTarget(IEnumerable<uint?> allowed)=>
        allowed.Distinct().Take(2).ToArray() is [var only]?only:null;

    private static string PackedKey(PredictedCard card)
        => Hot.HotImportSupport.FormatLiveChoiceCardKey(card.Preview);

    internal static int[] Select(IReadOnlyList<PredictedCard> options, Hot.PlanCardChoice choice,
        string[]? pausedKeys = null,IReadOnlyList<PredictedCard>? sourceCards = null)
    {
        var result = new int[choice.Cards.Count];
        var booked = new HashSet<int>();
        for (int i = 0; i < result.Length; i++)
        {
            var token = choice.Cards[i];
            // Draw options in the packed plan follow the sorted game grid.
            // The simulator keeps pile order, including for filtered offers.
            // Locate the original physical copy before mapping it to the menu.
            bool draw=choice.SourcePile==MegaCrit.Sts2.Core.Entities.Cards.PileType.Draw && sourceCards!=null;
            var source=draw?sourceCards!:options;
            int occurrence=draw?token.SourceOccurrence:token.OptionOccurrence;
            int slot=-1;
            foreach(var card in source)
            {
                if(card.Preview.Id.Entry!=token.CardId || card.Preview.CurrentUpgradeLevel!=token.UpgradeLevel)continue;
                if(occurrence--!=0)continue;
                for(int j=0;j<options.Count;j++)
                    if(ReferenceEquals(options[j],card)){slot=j;break;}
                break;
            }
            // Search records the menu at its pause. Side-start hooks can
            // subsequently forge the same physical card before we resume.
            if (slot < 0 || !booked.Add(slot) ||
                (pausedKeys != null && slot < pausedKeys.Length ? pausedKeys[slot] : PackedKey(options[slot])) != token.StateKey)
                {
                if(BatchDiagnostics && System.Threading.Interlocked.Increment(ref choiceMismatchSamples)<=12)RouteTrace.Write("packed_choice_mismatch",new {
                    choice.SourceId,choice.SourcePile,token.CardId,token.UpgradeLevel,token.StateKey,
                    token.SourceOccurrence,token.OptionOccurrence,slot,pausedKeys,
                    options=options.Select(PackedKey).ToArray()});
                throw new InvalidOperationException("Packed selection cannot be bound for " + token.CardId +
                    (BatchDiagnostics ? $" source {token.SourceOccurrence}, option {token.OptionOccurrence}, expected {token.StateKey}, " +
                        $"available [{string.Join(", ", options.Where(c => c.Preview.Id.Entry == token.CardId).Select(PackedKey))}], " +
                        $"menu [{string.Join(", ", options.Select(c => c.Preview.Id.Entry))}]" : ""));
            }
            result[i]=slot;
        }
        return result;
    }
}

