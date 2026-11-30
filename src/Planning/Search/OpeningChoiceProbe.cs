using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using CoopBots.Kernel;

namespace CoopSolver;

// Each option advances from the same captured pre-draw state. The work enters
// the normal combat search only after the native opening sequence has settled.
internal sealed class OpeningChoiceProbe
{
    internal const string Dominion="KNOWLEDGE_DEMON_DOMINION",GamblingChip="GAMBLING_CHIP";
    internal sealed record Resolved(ulong Owner,string Source,int? Index=null,KernelChoiceCard[]? Cards=null)
    {
        internal bool Matches(KernelChoice choice)=>choice.Owner==Owner && choice.Source==Source &&
            (Index is int index?choice.Options is {} options && (uint)index<(uint)options.Count &&
                choice.Cards.Count==1 && choice.Cards[0]==options[index]:
                Cards!=null && choice.Cards.SequenceEqual(Cards));
    }
    private sealed record Branch(KernelChoice[] Choices,AnytimeSearch Search);
    internal readonly SimulationMeter Meter=new();
    private readonly SearchMemoryBudget memory;
    private readonly IEnumerator<bool> work;
    private volatile bool cancelled,finished;
    private int queued;
    private KernelChoice[]? recommendation;
    internal KernelChoice[]? Recommendation=>Volatile.Read(ref recommendation);
    internal bool Finished=>finished && !cancelled;

    internal OpeningChoiceProbe(KernelSession root,SearchMemoryBudget memory,FightEvaluation evaluation,
        IReadOnlyList<Resolved> alreadyChosen,((ulong Owner,string Source) Key,NativeAutoMenu.Offer Offer)? localOffer)
    {
        this.memory=memory;
        work=Run(root,evaluation,alreadyChosen,localOffer).GetEnumerator();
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

    private IEnumerable<bool> Run(KernelSession root,FightEvaluation evaluation,IReadOnlyList<Resolved> alreadyChosen,
        ((ulong Owner,string Source) Key,NativeAutoMenu.Offer Offer)? localOffer)
    {
        var vectors=new Queue<int[]>();
        vectors.Enqueue(Array.Empty<int>());
        var branches=new List<Branch>();
        var active=new Queue<Branch>();
        Branch? best=null;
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
                        var openings=choices.Where(choice=>choice.Source is Dominion or GamblingChip).ToArray();
                        if(openings.Length>0 && alreadyChosen.All(answer=>openings.Any(answer.Matches)) &&
                            (localOffer is not {} menu || openings.Any(choice=>
                                (choice.Owner,choice.Source)==menu.Key && menu.Offer.Matches(choice))))
                        {
                            Meter.BeginRoot(state);
                            var search=new AnytimeSearch(state){Evaluation=evaluation,HelperMeter=Meter};
                            search.TrackTree(memory.Trees);
                            var branch=new Branch(openings,search);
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
                    if(candidate.Search.Best is {Record:{Verified:true} result,Script:{} script} &&
                        (best?.Search.Best is not {Record:{} previous,Script:{} moves} ||
                            AnytimeSearch.ComparePlans(result,script.Count,previous,moves.Count,
                                candidate.Search.BestRoundHp,best.Search.BestRoundHp)>0))
                    {
                        best=candidate;
                        Volatile.Write(ref recommendation,best.Choices);
                    }
                    yield return false;
                }
                else if(!expanded)break;
            }
        }
        finally{foreach(var branch in branches)branch.Search.Dispose();}
    }
}
