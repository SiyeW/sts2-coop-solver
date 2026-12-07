using System;
using System.Linq;
using CoopBots.Kernel;

namespace CoopSolver;

internal sealed class HandChoiceProbe
{
    internal sealed record Answer(KernelChoice[] Choices,InteractiveSearch.Line? Route=null);
    private readonly InteractiveSearch engine=new();
    private readonly KernelSession root;
    private readonly BattleExchange? battle;
    private readonly BattleExchange.Position? before;
    private InteractiveSearch.Line? offered;
    private PotionRoute<InteractiveSearch.Line>[]? offeredOptions;

    internal static KernelChoice[] FirstChoices(InteractiveSearch.Line? line)=>Choices(line?.Steps.FirstOrDefault());
    internal static KernelChoice[] Choices(KernelTeamSearch.Action? action)=>
        (action?.Choices??Array.Empty<KernelChoice>()).Concat(action?.TurnStartChoices?.Choices??Array.Empty<KernelChoice>()).ToArray();

    internal HandChoiceProbe(KernelSession root,Move move,SimulationMeter meter,SearchMemoryBudget memory,
        PackedGameplaySearch.Input? input,string? captureError,Func<System.Collections.Generic.IReadOnlyList<KernelChoice>,bool>? accept,
        BattleExchange? battle,BattleExchange.Position? before)
    {
        this.root=root;this.battle=battle;this.before=before;
        var constrained=input==null?null:PackedGameplaySearch.RequireAction(input,root,move,accept);
        engine.Bind(1,root,true,meter,null,memory,constrained,captureError??"compact:action:"+move.Key.Split('|')[0]);
        Pump();
    }

    internal void SetPaused(bool paused)=>engine.Pump(!paused);
    internal void Cancel()=>engine.Release();
    internal void Pump()=>engine.Pump(true);
    internal bool Finished=>engine.IsExhausted;
    internal string? Error=>engine.Latest?.Error;
    internal PotionRoute<InteractiveSearch.Line>[] Options
    {
        get
        {
            var options=engine.Latest?.Options;
            if(options!=null && !ReferenceEquals(options,offeredOptions))
            {
                var previous=offeredOptions;
                offeredOptions=options;
                foreach(var option in options)
                    if(previous==null || !previous.Any(item=>ReferenceEquals(item.Value,option.Value)))
                        Remember(option.Value,option.Cost);
            }
            return options??[];
        }
    }
    private void Remember(InteractiveSearch.Line line,PotionCost? cost=null)
    {
        if(battle==null || line.Ending is not {Verified:true} || line.Recipes.FirstOrDefault() is not {} step)return;
        InteractiveSearch.Dispatcher.Post(()=>{
            var after=root.ForkForReplay();
            if(!ActionFrontier.Replay(after,step,out _,out _))return;
            var witness=SlCache.Witness(after);
            var seed=SeedRoute.FromLine(root,line);
            if(cost!=null)
            {
                battle.RememberMenu(witness,line,battle.WithPrefix(before,cost));
                if(before!=null)battle.OfferAlternative(before,seed);
            }
            else
            {
                battle.RememberMenu(witness,line);
                if(before!=null)battle.PublishLive(before,seed);
            }
        },true);
    }
    internal Answer? Latest
    {
        get
        {
            var line=engine.Latest?.Result??engine.Latest?.Preview;
            if(line!=null && !ReferenceEquals(line,offered))
            {
                offered=line;
                Remember(line);
            }
            return FirstChoices(line) is {Length:>0} choices?new(choices,line):null;
        }
    }
}
