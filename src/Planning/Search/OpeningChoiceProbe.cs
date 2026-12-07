using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using MegaCrit.Sts2.Core.Models;
using CoopBots.Kernel;
using Hot=CoopBots.Kernel.ReferenceHot;

namespace CoopSolver;

// Each option advances from the same captured pre-draw state. The work enters
// the normal combat search only after the native opening sequence has settled.
internal sealed class OpeningChoiceProbe
{
    internal const string Dominion="KNOWLEDGE_DEMON_DOMINION",GamblingChip="GAMBLING_CHIP";
    private const string ChoicesParadox="CHOICES_PARADOX",Toolbox="TOOLBOX",ToastyMittens="TOASTY_MITTENS";
    private static bool IsOpeningSource(string? id)
        => id is Dominion or GamblingChip or ChoicesParadox or Toolbox or ToastyMittens;
    internal static string? Source(AbstractModel? model)
        => IsOpeningSource(model?.Id.Entry) ? model!.Id.Entry : null;
    internal sealed record Resolved(ulong Owner,string Source,NativeAutoMenu.ConfirmedAnswer Answer)
    {
        internal bool Matches(KernelChoice choice)=>choice.Owner==Owner && choice.Source==Source && Answer.Matches(choice);
    }
    internal readonly SimulationMeter Meter=new();
    private readonly SearchMemoryBudget memory;
    private readonly IEnumerator<bool> work;
    private volatile bool cancelled,finished;
    private int queued;
    internal sealed record VerifiedOpening(InteractiveSearch.Line Line,KernelPlanningState Position,
        IReadOnlySet<CardModel> PriorCards,KernelChoice[] Menus)
    {
        internal bool Matches(KernelSession actual)
            => Position.Matches(actual.PlanningState(actual.Party.Select(player=>player.NetId)),PriorCards);
    }

    private sealed record Publication(KernelChoice[] Menus,InteractiveSearch.Line Line,
        TerminalRecord OpeningQuality,VerifiedOpening? Verified);
    private Publication? publication;
    internal VerifiedOpening? VerifiedRoute=>Volatile.Read(ref publication)?.Verified;
    internal KernelChoice[]? Recommendation=>Volatile.Read(ref publication)?.Menus;
    internal bool Finished=>finished && !cancelled;
    internal string? Error {get;private set;}

    internal OpeningChoiceProbe(KernelSession root,SearchMemoryBudget memory,
        IReadOnlyList<Resolved> alreadyChosen,((ulong Owner,string Source) Key,NativeAutoMenu.Offer Offer)? localOffer,
        PackedGameplaySearch.Input? packedInput=null)
    {
        this.memory=memory;
        if(packedInput==null)Error="compact:action:";
        work=(packedInput is {} input?RunPacked(root,input,alreadyChosen,localOffer):Enumerable.Empty<bool>()).GetEnumerator();
        Pump();
    }

    internal void Cancel(){cancelled=true;Pump();}
    internal void Pump()
    {
        if(finished || !cancelled && memory.Waiting(active:true) || Interlocked.CompareExchange(ref queued,1,0)!=0)return;
        InteractiveSearch.Dispatcher.Post(Step,true);
    }

    private void Step()
    {
        try
        {
            using var count=Meter.Enter();
            finished=cancelled || !work.MoveNext();
        }
        catch(Exception error)
        {
            finished=true;Error=error.GetBaseException().Message;
            Godot.GD.PrintErr("[CoopSolver] Opening choice: "+error.GetBaseException().Message);
        }
        finally
        {
            if(finished)work.Dispose();
            Interlocked.Exchange(ref queued,0);
            if(cancelled && !finished)Pump();
        }
    }

    private static KernelChoice[] OpeningMenus(IReadOnlyList<KernelChoice> choices)
        => choices.Where(choice=>IsOpeningSource(choice.Source)).ToArray();

    private static bool Accepts(IReadOnlyList<KernelChoice> openings,IReadOnlyList<Resolved> alreadyChosen,
        ((ulong Owner,string Source) Key,NativeAutoMenu.Offer Offer)? localOffer)
        => openings.Count>0 && alreadyChosen.All(answer=>openings.Any(answer.Matches))
            && (localOffer is not {} menu || openings.Any(choice=>
                (choice.Owner,choice.Source)==menu.Key && menu.Offer.Matches(choice)));

    private bool Publish(InteractiveSearch.Line line,KernelSession? prepared,
        IReadOnlySet<CardModel> priorCards,KernelChoice[] choices,ulong[] players,TerminalRecord? openingQuality=null)
    {
        if(line.Ending is not {Verified:true} ending)return false;
        var quality=openingQuality??ending;
        var previous=Volatile.Read(ref publication);
        if(previous!=null &&
            RouteComparison.ComparePlans(quality,line.Steps.Length,previous.OpeningQuality,previous.Line.Steps.Length,
                line.Rounds,previous.Line.Rounds)<=0)
            return false;
        VerifiedOpening? verified=prepared?.PlanningState(players) is {Reusable:true} position
            ? new(line,position,priorCards,choices) : null;
        if(verified==null && previous?.Verified!=null)return false;
        Volatile.Write(ref publication,new(choices,line,quality,verified));
        return true;
    }

    private IEnumerable<bool> RunPacked(KernelSession root,PackedGameplaySearch.Input input,
        IReadOnlyList<Resolved> alreadyChosen,((ulong Owner,string Source) Key,NativeAutoMenu.Offer Offer)? localOffer)
    {
        Meter.BeginRoot(root);
        var search = new PackedGameplaySearch(input,root,Meter,lease:new PackedWorkLease(true,
            ()=>!cancelled && !memory.Waiting(active:true),memory.Trees),
            acceptOpening:choices=>Accepts(OpeningMenus(choices),alreadyChosen,localOffer));
        var players=root.Party.Select(player=>player.NetId).ToArray();
        var priorCards=root.PlanningState(players).CardIdentities();
        Hot.SolverResult? inspected = null;
        PackedGameplaySearch.ReplayedEnding? replayedEnding = null;
        try
        {
            while (!cancelled)
            {
                bool done = search.Read(out var result);
                if (result is { } candidate && !ReferenceEquals(candidate,inspected))
                {
                    inspected = candidate;
                    KernelChoice[] opening = [];
                    KernelSession? prepared = null;
                    var line = PackedRouteReplay.Convert(root,candidate,out var error,observeOpening:position=>prepared=position,
                        observeOpeningChoices:choices=>opening=OpeningMenus(choices),keepReplayedEnding:true);
                    if(error!=null && candidate.CombatOutcome!=Hot.HotCombatOutcome.Ongoing)
                        search.ReportBranchError(PackedGameplaySearch.ReplayError(error));
                    if (line is {Ending.Verified:true,Risks.Length:0} && Accepts(opening,alreadyChosen,localOffer))
                        Publish(line,prepared,priorCards,opening,players);
                }
                if(search.Recovered is {} replayed && !ReferenceEquals(replayed,replayedEnding))
                {
                    replayedEnding=replayed;
                    Publish(replayed.Line,replayed.Prepared,priorCards,OpeningMenus(replayed.Opening),players);
                    Error=search.BranchError;
                }
                if(done)
                {
                    Error=search.TerminalError??search.BranchError;
                    if(Error==null && result?.HadCapacityRejection==true)Error="compact:capacity:"+search.CapacityError;
                    break;
                }
                yield return false;
            }
        }
        finally
        {
            search.Stop();
        }
    }
}
