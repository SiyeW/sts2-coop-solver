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
    private sealed record Branch(KernelChoice[] Choices,AnytimeSearch Search);
    private readonly SearchMemoryBudget memory;
    private readonly IEnumerator<bool> work;
    private volatile bool cancelled,finished;
    private int queued;
    private KernelChoice[]? recommendation;
    internal KernelChoice[]? Recommendation=>Volatile.Read(ref recommendation);
    internal bool Finished=>finished && !cancelled;

    internal OpeningChoiceProbe(KernelSession root,SearchMemoryBudget memory,FightEvaluation evaluation,
        IReadOnlyDictionary<ulong,int> alreadyChosen)
    {
        this.memory=memory;
        work=Run(root,evaluation,alreadyChosen).GetEnumerator();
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
        try{finished=cancelled || !work.MoveNext();}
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

    private IEnumerable<bool> Run(KernelSession root,FightEvaluation evaluation,IReadOnlyDictionary<ulong,int> alreadyChosen)
    {
        var vectors=new Queue<int[]>();
        vectors.Enqueue(Array.Empty<int>());
        var branches=new List<Branch>();
        try
        {
            // The Dominion provides two options per living seat. Leave room
            // for other first-turn menus without starving a player's two options.
            for(int tested=0;tested<64 && vectors.TryDequeue(out var digits);tested++)
            {
                var state=root.ForkForReplay();
                IReadOnlyList<KernelChoice> choices;
                using(var menus=new ExactMenus(state,digits))
                {
                    bool settled=state.ForecastOpeningSetup(out choices);
                    foreach(var next in menus.Alternatives())vectors.Enqueue(next);
                    if(!settled || !menus.Consumed){yield return false;continue;}
                }
                var curse=choices.Where(choice=>choice.Source=="KNOWLEDGE_DEMON_DOMINION").ToArray();
                if(curse.Length>0 && alreadyChosen.All(pair=>curse.Any(choice=>choice.Owner==pair.Key &&
                    choice.Options is {} options && (uint)pair.Value<(uint)options.Count &&
                    choice.Cards.Count==1 && choice.Cards[0]==options[pair.Value])))
                {
                    var search=new AnytimeSearch(state){Evaluation=evaluation};
                    search.TrackTree(memory.Trees);
                    branches.Add(new(curse,search));
                }
                yield return false;
            }
            while(branches.Any(branch=>!branch.Search.Finished))
            {
                foreach(var branch in branches)
                {
                    if(!branch.Search.Finished)branch.Search.Advance(TimeSpan.FromMilliseconds(2));
                    yield return false;
                }
                Branch? best=null;
                foreach(var branch in branches)
                {
                    if(branch.Search.Best is not {Record:{Verified:true},Script:not null} result)continue;
                    if(best?.Search.Best is not {Record:{} previous,Script:{} moves} ||
                        AnytimeSearch.ComparePlans(result.Record,result.Script.Count,previous,moves.Count,
                            branch.Search.BestRoundHp,best.Search.BestRoundHp)>0)best=branch;
                }
                if(best!=null)Volatile.Write(ref recommendation,best.Choices);
            }
        }
        finally{foreach(var branch in branches)branch.Search.Dispose();}
    }
}
