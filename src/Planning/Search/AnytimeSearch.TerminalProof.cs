using System;
using System.Collections.Generic;
using System.Linq;
using CoopBots.Kernel;

namespace CoopSolver;

internal sealed partial class AnytimeSearch
{
    private bool attemptedTerminalHorizon;

    internal IEnumerable<bool> CloseTerminalHorizon(KernelSession state,int terminalTurn,long? remaining,
        Action<ProofPosition>? retain=null,Func<bool>? withinBudget=null)
    {
        if(attemptedTerminalHorizon || terminalTurn<state.TurnNumber || AllTerminals || RequiredFirst!=null)yield break;
        attemptedTerminalHorizon=true;

        // Search only within a verified terminal route's horizon. A branch
        // beyond it or beyond the shared request budget stays unproved.
        bool Current()=>withinBudget?.Invoke()??true;
        var closedPositions=new Dictionary<string,ProofPosition>(StringComparer.Ordinal);
        var closedBounds=new HashSet<Node>(ReferenceEqualityComparer.Instance);
        bool Closed(Node node)
        {
            var evidence=Facts(node);
            return evidence.Full || closedBounds.Contains(node) ||
                Target is {} target && evidence.Upper is {} upper && Compare(upper,target)<=0;
        }
        IEnumerable<bool> Close(Node node,KernelSession board)
        {
            if(!Current())yield break;
            ReadState(node,board);
            var facts=Facts(node);
            if(!facts.Qualified || Closed(node) || board.TurnNumber>terminalTurn ||
                !ProofEvidence.Supported(root,board))yield break;

            int proofRound=scopeRound+board.RoundsAdvanced-root.RoundsAdvanced;
            KernelPlanningState? proofState=null;
            if (closedPositions.Count>0 && ProofResourcesUnchanged(board))
            {
                proofState=board.PlanningState(controlled);
                if (closedPositions.TryGetValue(proofState.Semantics,out var prior) &&
                    prior.ScopeRound==proofRound && prior.State.Matches(proofState) &&
                    Facts(prior.Node).Upper is {} upper)
                {
                    facts.CompactedUpper=upper;
                    facts.Upper=facts.LocalUpper;
                    closedBounds.Add(node);
                    yield break;
                }
            }
            if(remaining is <=0)yield break;

            OpenMenu(node,board,preferEnd:true);
            int index=0;
            bool closedMenu=false;
            while (Current())
            {
                var menu=ReadMenu(node,board,index);
                if (menu.Finished)
                {
                    closedMenu=!node.MenuGap && index>0;
                    break;
                }
                if (index<node.Legal!.Count && Closed(node.Legal[index]))
                {
                    index++;
                    continue;
                }
                if (remaining is <=0)break;

                var next=board.ForkForReplay();
                long before=SimulationMeter.ThreadActions;
                TreeStep? step=null;
                bool expanded=ProofEvidence.Apply(root,next,menu,ref step,null,out _);
                long simulated=SimulationMeter.ThreadActions-before;
                remaining-=Math.Max(1,simulated);
                if(!expanded)
                {
                    CreditWork(node,simulated);
                    break;
                }

                var child=node.Legal![index++];
                CreditWork(child,simulated);
                yield return true;
                foreach(var tick in Close(child,next))yield return tick;
                if (!Current())yield break;
                bool closed=Closed(child);
                if (retain!=null && !next.HasTerminal && Facts(child).Qualified &&
                    (closed || child.Legal is { Count:>0 }) &&
                    ProofResourcesUnchanged(next))
                {
                    var position=next.PlanningState(controlled);
                    if (position.Reusable)
                        retain(new(position,child,scope,scopeRound+next.RoundsAdvanced-root.RoundsAdvanced));
                }
                if (!closed)break;
            }
            if(!Current())yield break;
            RefreshBounds(node);
            if(closedMenu && facts.Upper!=null)
                closedBounds.Add(node);
            if(closedBounds.Contains(node) && ProofResourcesUnchanged(board))
            {
                proofState??=board.PlanningState(controlled);
                if(proofState.Reusable)
                    closedPositions[proofState.Semantics]=new(proofState,node,scope,proofRound);
            }
        }
        foreach(var tick in Close(top,state))yield return tick;
    }

    internal sealed record ProofPosition(KernelPlanningState State,Node Node,EvidenceScope Scope,int ScopeRound);

    internal TerminalRecord InEvidenceScope(TerminalRecord record)
        => scopeRound==root.RoundsAdvanced?record
            :record with { RoundsSurvived=record.RoundsSurvived-root.RoundsAdvanced+scopeRound };

    private bool ProofResourcesUnchanged(KernelSession state)
        => DeathSaves.UsedBottles(root)==DeathSaves.UsedBottles(state) &&
            DeathSaves.Restored(root)==DeathSaves.Restored(state) && DeathSaves.RecoverySince(root,state)==0 &&
            root.Party.All(player=>root.MaxHp(player.Creature)==state.MaxHp(player.Creature) &&
                root.CapturedPotions(player).Where(root.HoldsPotion)
                    .SequenceEqual(state.CapturedPotions(player).Where(state.HoldsPotion)));

    internal bool BindProofPosition(IEnumerable<ProofPosition> positions,KernelSession actual)
    {
        var observed=actual.PlanningState(controlled);
        foreach(var position in positions)
        {
            if (!position.State.Matches(observed))continue;
            var known=Facts(position.Node,position.Scope);
            if (!known.Qualified || !known.Full && known.CompactedUpper==null &&
                known.CompactedCoverageTarget==null && position.Node.Legal is not { Count:>0 })continue;
            top=position.Node;
            scope=position.Scope;
            scopeRound=position.ScopeRound;
            recordedSolution=null;
            // The proof point may be available even when the route tape did
            // not independently attach an anchor for this real input.
            comparablePrefix=null;
            focusCursor=false;
            battle=null;
            return true;
        }
        return false;
    }
}
