using System;
using System.Collections.Generic;
using System.Linq;
using CoopBots.Kernel;

namespace CoopSolver;

// Build only the round requested by the view. The route is fixed for this
// session; a replacement PV or a new observed root starts a new session.
internal sealed class RouteDependencySession
{
    internal sealed record Round(int Number,int Start,int End,int? Transition);
    internal sealed record Entry(Round Round,RouteDependencies.Result Graph,int PrefixActions,
        bool ReusedOriginal=false,KernelSession? Start=null);
    internal sealed record ReplayedRound(int End,KernelSession Start,RouteDependencies.OriginalOrder Original,
        int? ClosingTurn);
    internal sealed record Replay(KernelSession Origin,KernelTeamSearch.Action[] Steps,TreeStep?[] Recipes,
        Dictionary<int,ReplayedRound> Rounds);
    // Records only the exact tape just checked by the simulator. The caller
    // keeps these snapshots frozen before advancing to the next action.
    internal sealed class ReplayRecorder
    {
        private readonly KernelSession origin;
        private readonly Dictionary<int,ReplayedRound> rounds=new();
        private readonly List<RouteDependencies.KillPath> kills=new();
        private readonly int[] counts;
        private KernelSession start;
        private int index;

        internal ReplayRecorder(KernelSession origin,KernelSession start,InteractiveSearch.Line? completedPrefix)
        {
            this.origin=origin;
            this.start=start;
            counts=new int[origin.Party.Count];
            index=completedPrefix?.Steps.Length??0;
            if(completedPrefix?.RoundReplay is {} previous)
                foreach(var (offset,round) in previous.Rounds)
                    rounds.Add(offset,round);
        }

        internal void Observe(KernelSession before,KernelSession after,int step,KernelTeamSearch.Action action)
        {
            if(action.TurnStartChoices is {StartsPlayerPhase:true})
            {
                rounds.Add(index,new(step,start,new(before,kills.ToArray(),after),after.TurnNumber));
                index=step+1;
                start=after;
                kills.Clear();
                Array.Clear(counts);
                return;
            }
            RouteDependencies.RecordOriginalKills(before,after,step-index,counts,kills);
            for(int seat=0;seat<counts.Length;seat++)
                if(origin.Party[seat].NetId==action.Player.NetId)
                {
                    counts[seat]++;
                    break;
                }
        }

        internal Replay? Complete(KernelTeamSearch.Action[] steps,TreeStep?[] recipes,KernelSession end,
            bool includeFinal=true)
        {
            if(includeFinal && index<steps.Length)
                rounds.Add(index,new(steps.Length,start,new(end,kills.ToArray()),null));
            return rounds.Count>0?new(origin,steps,recipes,rounds):null;
        }

        internal void Measure(SearchTreeMemory.Survey survey)
        {
            survey.Board(start);
            survey.Numbers(counts);
            survey.Owned(SearchTreeMemory.Survey.Buffer(kills.Capacity,8));
            foreach(var kill in kills)survey.Numbers(kill.Before);
            survey.ReplayedRounds(rounds);
        }
    }

    private readonly KernelSession root;
    private readonly InteractiveSearch.Line route;
    private readonly Dictionary<int,Entry> analyzed=new();
    private readonly Dictionary<int,KernelSession> checkpoints=new();
    private readonly Replay? replay;
    internal IReadOnlyList<Round> Rounds {get;}
    internal int ComputedRounds=>analyzed.Count;

    internal RouteDependencySession(KernelSession root,InteractiveSearch.Line route)
    {
        if(!route.HasVerifiedRoute)throw new ArgumentException("A verified route is required.",nameof(route));
        this.root=root;this.route=route;
        checkpoints.Add(0,root);
        if(route.RoundReplay is {} captured && ReferenceEquals(captured.Origin,root) &&
            ReferenceEquals(captured.Steps,route.Steps) && ReferenceEquals(captured.Recipes,route.Recipes))
            replay=captured;
        var rounds=new List<Round>();
        int turn=root.TurnNumber,start=0;
        for(int i=0;i<route.Steps.Length;i++)
        {
            if(route.Steps[i].TurnStartChoices is not {StartsPlayerPhase:true})continue;
            // The action that advances the side stays at the end of this round.
            // Dependency inference covers only the actions before it.
            rounds.Add(new(turn,start,i,i));
            turn++;start=i+1;
        }
        if(start<route.Steps.Length)rounds.Add(new(turn,start,route.Steps.Length,null));
        Rounds=rounds;
    }

    internal Entry Request(int number,int actionBudget)
    {
        Entry? value=null;
        foreach(var _ in RequestSteps(number,actionBudget,entry=>value=entry)){}
        return value!;
    }

    internal IEnumerable<bool> RequestSteps(int number,int actionBudget,Action<Entry> complete,Action<int>? progress=null)
    {
        if(analyzed.TryGetValue(number,out var ready)){complete(ready with {PrefixActions=0});yield break;}
        var round=Rounds.First(r=>r.Number==number);
        ReplayedRound? original=null;
        if(replay?.Rounds.TryGetValue(round.Start,out var seen)==true && seen.End==round.End &&
            (round.Transition.HasValue?seen.ClosingTurn==round.Number+1:!seen.ClosingTurn.HasValue))
            original=seen;
        int start=original!=null?round.Start:checkpoints.Keys.Where(index=>index<=round.Start).Max();
        var state=original?.Start??checkpoints[start];
        int spent=0;
        var actions=route.Steps[round.Start..round.End];
        var recipes=route.Recipes.Skip(round.Start).Take(actions.Length).ToArray();
        string StepError(int index,string reason)
        {
            var action=route.Steps[index];
            int seat=Array.FindIndex(root.Party.ToArray(),player=>player.NetId==action.Player.NetId)+1;
            string move=action.Card?.Id.Entry??action.Potion?.Id.Entry??"结束回合";
            return $"#{index+1} P{seat} {move}，{reason}";
        }
        for(int i=start;i<round.Start;i++)
        {
            spent++;
            if(!RouteDependencies.ReplayAction(state,route.Steps[i],route.Recipes.ElementAtOrDefault(i),out var next,out var reason))
            {
                var graph=new RouteDependencies.Result(false,Array.Empty<RouteDependencies.Edge>(),0,0,
                    "无法恢复该回合起点："+StepError(i,reason));
                complete(analyzed[number]=new(round,graph,spent));yield break;
            }
            state=next;
            if(route.Steps[i].TurnStartChoices is {StartsPlayerPhase:true})checkpoints.TryAdd(i+1,state);
            yield return false;
        }
        checkpoints.TryAdd(round.Start,state);
        bool SettleRound(KernelSession end,out KernelSession settled,out string reason)
        {
            var i=round.Transition!.Value;
            if(!RouteDependencies.ReplayAction(end,route.Steps[i],route.Recipes.ElementAtOrDefault(i),out settled,out reason))
            {reason=StepError(i,reason);return false;}
            if(settled.TurnNumber==round.Number+1)return true;
            reason=StepError(i,"回合编号与记录不同");return false;
        }
        foreach(var tick in RouteDependencies.AnalyzeSteps(state,actions,recipes,actionBudget,result=>
            complete(analyzed[number]=WithTransition(round,result,spent) with {ReusedOriginal=original!=null,Start=state}),
            round.Transition.HasValue?SettleRound:null,original?.Original,progress))yield return tick;
    }

    private Entry WithTransition(Round round,RouteDependencies.Result graph,int spent)
    {
        if(!graph.Verified || round.Transition is not int advance)return new(round,graph,spent);
        var lastPerSeat=new Dictionary<ulong,int>();
        for(int i=round.Start;i<round.End;i++)lastPerSeat[route.Steps[i].Player.NetId]=i;
        var before=lastPerSeat.Where(p=>p.Key!=route.Steps[advance].Player.NetId)
            .Select(p=>new RouteDependencies.Edge(p.Value-round.Start,advance-round.Start));
        return new(round,graph with {Dependencies=graph.Dependencies.Concat(before).ToArray()},spent);
    }
}
