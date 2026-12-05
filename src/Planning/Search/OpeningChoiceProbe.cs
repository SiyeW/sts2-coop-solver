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
    private sealed record Branch(KernelChoice[] Choices,KernelSession Opening,AnytimeSearch Search)
    {
        internal object? ReviewedBest;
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

    internal OpeningChoiceProbe(KernelSession root,SearchMemoryBudget memory,FightEvaluation evaluation,
        IReadOnlyList<Resolved> alreadyChosen,((ulong Owner,string Source) Key,NativeAutoMenu.Offer Offer)? localOffer,
        PackedGameplaySearch.Input? packedInput=null)
    {
        this.memory=memory;
        work=(packedInput is { } input ? RunPacked(root,input,evaluation,alreadyChosen,localOffer)
            : Run(root,evaluation,alreadyChosen,localOffer)).GetEnumerator();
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
            finished=true;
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
            AnytimeSearch.ComparePlans(quality,line.Steps.Length,previous.OpeningQuality,previous.Line.Steps.Length,
                line.Rounds,previous.Line.Rounds)<=0)
            return false;
        VerifiedOpening? verified=prepared?.PlanningState(players) is {Reusable:true} position
            ? new(line,position,priorCards,choices) : null;
        if(verified==null && previous?.Verified!=null)return false;
        Volatile.Write(ref publication,new(choices,line,quality,verified));
        return true;
    }

    private IEnumerable<bool> RunPacked(KernelSession root,PackedGameplaySearch.Input input,FightEvaluation evaluation,
        IReadOnlyList<Resolved> alreadyChosen,((ulong Owner,string Source) Key,NativeAutoMenu.Offer Offer)? localOffer)
    {
        var search = new PackedGameplaySearch(input,lease:new PackedWorkLease(true,
            ()=>!cancelled && !memory.Waiting(active:true)));
        Meter.BeginRoot(root);
        var players=root.Party.Select(player=>player.NetId).ToArray();
        var priorCards=root.PlanningState(players).CardIdentities();
        Hot.SolverResult? inspected = null;
        bool validCandidate=false,useNative=false;
        try
        {
            while (!cancelled)
            {
                bool done = search.Read(out var result,out useNative);
                search.ReportWork(root,Meter);
                if (result is { } candidate && !ReferenceEquals(candidate,inspected))
                {
                    inspected = candidate;
                    KernelChoice[] opening = [];
                    KernelSession? prepared = null;
                    var line = PackedRouteReplay.Convert(root,candidate,out _,observeOpening:position=>prepared=position,
                        observeOpeningChoices:choices=>opening=OpeningMenus(choices));
                    validCandidate=line is {Ending.Verified:true} && Accepts(opening,alreadyChosen,localOffer);
                    if (validCandidate && line!=null)
                        Publish(line,prepared,priorCards,opening,players);
                }
                if (done)
                    break;
                yield return false;
            }
        }
        finally
        {
            search.Stop();
        }
        if(!cancelled && (useNative || !validCandidate))
            foreach(var step in Run(root,evaluation,alreadyChosen,localOffer))
                yield return step;
    }

    private IEnumerable<bool> Run(KernelSession root,FightEvaluation evaluation,IReadOnlyList<Resolved> alreadyChosen,
        ((ulong Owner,string Source) Key,NativeAutoMenu.Offer Offer)? localOffer)
    {
        var vectors=new Queue<int[]>();
        vectors.Enqueue(Array.Empty<int>());
        var branches=new List<Branch>();
        var active=new Queue<Branch>();
        var players=root.Party.Select(player=>player.NetId).ToArray();
        var priorCards=root.PlanningState(players).CardIdentities();
        int tested=0;
        try
        {
            while(true)
            {
                // Search the available options while the remaining setup branches are generated.
                bool expanded=false;
                if(tested<64 && vectors.TryDequeue(out var digits))
                {
                    tested++;
                    var state=root.ForkForReplay();
                    IReadOnlyList<KernelChoice> choices;
                    bool settled;
                    using(var menus=new ExactMenus(state,digits,opening:true))
                    {
                        settled=state.ForecastOpeningSetup(out choices) && menus.Consumed;
                        foreach(var next in menus.Alternatives())vectors.Enqueue(next);
                    }
                    if(settled)
                    {
                        var openings=OpeningMenus(choices);
                        if(Accepts(openings,alreadyChosen,localOffer))
                        {
                            Meter.BeginRoot(state);
                            var search=new AnytimeSearch(state){Evaluation=evaluation,HelperMeter=Meter};
                            search.TrackTree(memory.Trees);
                            var branch=new Branch(openings,state,search);
                            branches.Add(branch);
                            active.Enqueue(branch);
                        }
                    }
                    expanded=true;
                    yield return false;
                }
                if(active.TryDequeue(out var candidate))
                {
                    candidate.Search.Advance(TimeSpan.FromMilliseconds(2));
                    if(!candidate.Search.Finished)active.Enqueue(candidate);
                    if(candidate.Search.Best is {} result && !ReferenceEquals(candidate.ReviewedBest,result))
                    {
                        candidate.ReviewedBest=result;
                        if(InteractiveSearch.VerifiedBestLine(candidate.Search,Meter.Actions) is {} line)
                            Publish(line,candidate.Opening,priorCards,candidate.Choices,players);
                    }
                    yield return false;
                }
                else if(!expanded)break;
            }
        }
        finally{foreach(var branch in branches)branch.Search.Dispose();}
    }
}
