using System;
using System.Linq;
using CoopBots.Kernel;

namespace CoopSolver;

internal sealed class HandChoiceProbe
{
    internal sealed record Answer(KernelChoice[] Choices,InteractiveSearch.Line? Route=null);
    private readonly InteractiveSearch engine=new();
    private readonly KernelSession root;
    private readonly Move move;
    private readonly SimulationMeter meter;
    private readonly SearchMemoryBudget memory;
    private readonly Func<System.Collections.Generic.IReadOnlyList<KernelChoice>,bool>? accept;
    private readonly BattleExchange? battle;
    private readonly BattleExchange.Position? before;
    private InteractiveSearch.Line? offered;
    private PotionRoute<InteractiveSearch.Line>[]? offeredOptions;
    private InteractiveSearch.Line? menuPreview;
    private volatile bool previewScheduled,cancelled,paused;

    internal static KernelChoice[] FirstChoices(InteractiveSearch.Line? line)=>Choices(line?.Steps.FirstOrDefault());
    internal static KernelChoice[] Choices(KernelTeamSearch.Action? action)=>
        (action?.Choices??Array.Empty<KernelChoice>()).Concat(action?.TurnStartChoices?.Choices??Array.Empty<KernelChoice>()).ToArray();

    internal HandChoiceProbe(KernelSession root,Move move,SimulationMeter meter,SearchMemoryBudget memory,
        PackedGameplaySearch.Input? input,string? captureError,Func<System.Collections.Generic.IReadOnlyList<KernelChoice>,bool>? accept,
        BattleExchange? battle,BattleExchange.Position? before,InteractiveSearch.Line? inherited)
    {
        this.root=root;this.move=move;this.meter=meter;this.memory=memory;this.accept=accept;this.battle=battle;this.before=before;
        var constrained=input==null?null:PackedGameplaySearch.RequireAction(input,root,move,accept);
        var seed=inherited is {Ending.Verified:true,Risks.Length:0} &&
            inherited.Recipes.FirstOrDefault()?.Move==move && FirstChoices(inherited) is {Length:>0} picks &&
            accept?.Invoke(picks)!=false ? inherited with {PackedResult=null,MenuAlternative=null,OrderProof=null} : null;
        engine.Bind(1,root,true,meter,seed,memory,constrained,captureError??"compact:action:"+move.Key.Split('|')[0],
            menuFallback:ReplayMenu);
        Pump();
    }

    internal void SetPaused(bool paused)
    {
        this.paused=paused;
        engine.Pump(!paused);
        if(!paused && !cancelled && !previewScheduled && memory.Trees.AtLimit &&
            FirstChoices(engine.Latest?.Result??engine.Latest?.Preview).Length==0)
        {
            previewScheduled=true;
            InteractiveSearch.Dispatcher.Post(PreviewMenu,true);
        }
    }

    internal void Cancel(){cancelled=true;engine.Release();}
    internal void Pump()=>SetPaused(false);

    private void PreviewMenu()
    {
        if(ReplayMenu() is {} line)System.Threading.Volatile.Write(ref menuPreview,line);
    }

    private InteractiveSearch.Line? ReplayMenu()
    {
        var branch=new MoveFamily(move);
        using var count=meter.Enter();
        var owner=root.Party[move.Seat];
        double best=double.NegativeInfinity;
        InteractiveSearch.Line? winner=null;
        for(int i=0;i<24 && !cancelled && !paused && !branch.Finished;i++)
        {
            foreach(var tick in InteractiveSearch.ReplayRoute(root,1,
                (KernelSession parent,ref KernelSession child,int index,out KernelTeamSearch.Action? action,out TreeStep? recipe)
                    =>branch.Expand(child,out recipe,out action,out _),
                (line,child)=>{
                    var choices=FirstChoices(line);
                    if(choices.Length==0 || accept?.Invoke(choices)==false || line.Risks.Length!=0)return;
                    double score=KernelTacticalPolicy.ActionValue(root,child,child.ChoiceParty,[owner]);
                    if(winner==null || score>best){best=score;winner=line;}
                },allowUnfinished:true)) { }
        }
        if(paused){previewScheduled=false;return null;}
        if(cancelled || winner==null)return null;
        RouteTrace.Write("menu_replay_fallback",new {move=move.Key,move.Seat});
        return winner with {FoundAt=meter.Actions};
    }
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
                if(before!=null)battle.PublishLive(before,seed,line,root);
            }
        },true);
    }
    internal Answer? Latest
    {
        get
        {
            var line=engine.Latest?.Result??engine.Latest?.Preview;
            if(FirstChoices(line).Length==0)line=System.Threading.Volatile.Read(ref menuPreview);
            if(line!=null && !ReferenceEquals(line,offered))
            {
                offered=line;
                Remember(line);
            }
            return FirstChoices(line) is {Length:>0} choices?new(choices,line):null;
        }
    }
}
