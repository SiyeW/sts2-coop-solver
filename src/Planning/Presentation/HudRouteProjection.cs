using System;
using System.Collections.Generic;
using System.Linq;

namespace CoopSolver;

// A potion that still has a pending choice keeps its original step identity.
// Only its visible seat and label change. This projection never revises proof edges.
internal sealed record HudRouteProjection(HudGraphAction[] Actions,HudRouteProjection.Prompt[] Prompts,
    ILookup<int,HudRouteProjection.Source> Waits)
{
    internal readonly record struct Prompt(int? Step,int Seat,string Text);
    internal readonly record struct Source(int Step,int Seat,string Caption)
    {
        internal static Source Choice(int step,int seat)=>new(step,seat,Ui.Text("route.wait_choice"));
        internal static Source FromAction(HudGraphAction action,HudPlan? plan)=>
            action.Move?.Kind==HudMoveKind.Choice || (action.Move==null && action.Name=="选择")
                ?Choice(action.Step,action.Seat)
                :new(action.Step,action.Seat,action.Caption(plan));
    }

    internal static HudRouteProjection Create(HudGraph graph,HudPlan? plan,HudExecuted? progress,
        int readyRound,IReadOnlyCollection<ulong> ready,HudPotionMenu? menu)
    {
        var recorded=graph.Actions.Where(action=>(uint)action.Seat<(uint)graph.Party.Length)
            .DistinctBy(action=>action.Step).OrderBy(action=>action.Step).ToArray();
        var transferred=menu?.Round==graph.Round?menu.StartedSteps(recorded.Select(action=>(action.Step,action.Move)),
            graph.Party,progress):null;
        var actions=recorded.Where(action=>transferred?.ContainsKey(action.Step)!=true &&
            progress?.Includes(graph.Round,action.Step)!=true &&
            !(readyRound==graph.Round && action.EndTurn && ready.Contains(graph.Party[action.Seat].Id))).ToArray();
        var destinations=actions.ToDictionary(action=>action.Step);
        var sources=new Dictionary<int,Source>();
        var prompts=new List<Prompt>();
        if(menu?.Round==graph.Round)
        {
            var byPrompt=transferred!.ToDictionary(entry=>entry.Value,entry=>entry.Key);
            for(int i=0;i<menu.Prompts.Length;i++)
            {
                var hint=menu.Prompts[i];
                int seat=Array.FindIndex(graph.Party,member=>member.Id==hint.Chooser);
                if(seat<0)continue;
                int? step=byPrompt.TryGetValue(i,out int bound)?bound:null;
                if(hint.Text() is not {Length:>0} text)continue;
                prompts.Add(new(step,seat,text));
                if(step.HasValue)sources.Add(step.Value,Source.Choice(step.Value,seat));
            }
        }
        var waits=new List<(int Destination,Source Source)>();
        // A column normally supplies its own implicit order. When the chooser
        // changes columns, the original actor must still wait for that step.
        var edges=graph.Dependencies.AsEnumerable();
        if(transferred is {Count:>0})
        {
            var implicitEdges=new List<RouteDependencies.Edge>();
            foreach(var action in recorded)
                if(transferred.ContainsKey(action.Step) && sources.TryGetValue(action.Step,out var choice) &&
                    choice.Seat!=action.Seat && actions.FirstOrDefault(next=>next.Seat==action.Seat && next.Step>action.Step) is {} next)
                    implicitEdges.Add(new(action.Step,next.Step));
            edges=edges.Concat(implicitEdges);
        }
        foreach(var edge in edges.Distinct())
        {
            if(edge.Before>=edge.After || !destinations.TryGetValue(edge.After,out var target))continue;
            if(!sources.TryGetValue(edge.Before,out var source))
            {
                if(!destinations.TryGetValue(edge.Before,out var before) || before.Seat==target.Seat)continue;
                sources.Add(edge.Before,source=Source.FromAction(before,plan));
            }
            if(source.Seat!=target.Seat)waits.Add((edge.After,source));
        }
        return new(actions,prompts.ToArray(),waits.ToLookup(pair=>pair.Destination,pair=>pair.Source));
    }

    internal static string[] WaitFields(IEnumerable<Source> sources)
    {
        var moves=sources.ToArray();
        if(moves.Length==0)return Array.Empty<string>();
        const string argument="{0}";
        string template=Ui.Text("route.wait_for",argument);
        int at=template.IndexOf(argument,StringComparison.Ordinal);
        if(at<0)return new[]{template};
        var fields=new List<string>();
        void Add(string value){if(!string.IsNullOrWhiteSpace(value))fields.Add(value.Trim());}
        Add(template[..at]);
        string separator=Ui.Text("ui.044").TrimEnd();
        for(int i=0;i<moves.Length;i++)
        {
            Add($"P{moves[i].Seat+1}");
            Add(moves[i].Caption+(i+1<moves.Length?separator:""));
        }
        Add(template[(at+argument.Length)..]);
        return fields.ToArray();
    }
}
