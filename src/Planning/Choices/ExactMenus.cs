using System;
using System.Collections.Generic;
using System.Linq;
using CoopBots.Kernel;
using CoopBots.Kernel.Vendor;
using CoopBots.Kernel.Vendor.Engine.Common;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Models;

namespace CoopSolver;



internal delegate IReadOnlyList<int> NativeMenuRank(KernelSession state,Player? owner,TurnStartChoiceRequest request,
    IReadOnlyList<PredictedCard> options,int minimum,int maximum);

internal sealed class NativeMenuPlan(NativeMenuRank rank,bool record=true)
{
    private List<int>? digits;
    internal NativeMenuRank Rank { get; } = rank;
    internal void Add(int digit)
    {
        if(record)(digits??=new()).Add(digit);
    }
    internal int[] Digits() => digits?.ToArray()??[];
}

internal sealed class ExactMenus : IDisposable
{
    private readonly KernelSession session;
    private readonly int[] digits;
    private readonly bool opening;
    private readonly NativeMenuPlan? guide;
    private List<int>? radices;
    private int RadixCount => radices?.Count??0;
    private List<KernelChoice>? observed;
    internal ExactMenus(KernelSession session,int[] digits,bool opening=false,NativeMenuPlan? guide=null)
    {
        if(session.MenuSelector!=null) throw new InvalidOperationException("Overlapping menu enumeration");
        this.session=session;
        this.digits=digits;this.opening=opening;this.guide=guide;
        session.MenuSelector=Select;
    }
    public void Dispose()=>session.MenuSelector=null;
    internal IReadOnlyList<KernelChoice> Observed => observed??(IReadOnlyList<KernelChoice>)Array.Empty<KernelChoice>();


    internal double ChoiceShare { get; private set; } = 1;
    internal bool Consumed => digits.Length<=RadixCount;

    private int Digit(int count)
    {
        if(count<=0) throw new InvalidOperationException("Invalid choice range");
        int pos=RadixCount;
        (radices??=new()).Add(count);
        ChoiceShare/=count;
        int value=pos<digits.Length?digits[pos]:0;
        if(value<0 || value>=count) throw new InvalidOperationException("Choice no longer exists");
        return value;
    }
    private PlanCardChoice Select(TurnStartChoiceRequest request,Player? owner,KernelMenuKind kind)
    {
        if(kind==KernelMenuKind.TurnStart && owner==null && request.Spec?.Options.Count!=0)
            throw new InvalidOperationException("Unknown turn-start menu owner");
        var spec=request.Spec??TurnStartChoiceSupport.BuildSpec(session.Simulator,owner!,request);
        var options=spec.Options;
        var min=Math.Min(spec.MinCount,options.Count);
        var max=Math.Min(spec.MaxCount,options.Count);
        IReadOnlyList<PredictedCard> selection;
        bool openingCombination=opening && request.SourceId==OpeningChoiceProbe.GamblingChip;
        if(spec.IsImplicitAllSelection) selection=options;
        else if(guide!=null)
        {
            var indices=guide.Rank(session,owner,request,options,min,max);
            if(indices.Count<min || indices.Count>max)
                throw new InvalidOperationException("Rollout selection count does not match the native choice.");
            var remaining=Enumerable.Range(0,options.Count).ToList();
            var chosen=new List<PredictedCard>(indices.Count);
            guide.Add(openingCombination?indices.Count-min:max-indices.Count);
            int nextIndex=0;
            IEnumerable<int> visit=openingCombination?indices.OrderBy(index=>index):indices;
            foreach(int index in visit)
            {
                int position=remaining.IndexOf(index);
                if(position<0)
                    throw new InvalidOperationException("Rollout selection is absent from the native choice.");
                guide.Add(openingCombination?index-nextIndex:position);
                nextIndex=index+1;
                remaining.RemoveAt(position);
                chosen.Add(options[index]);
            }
            selection=chosen;
        }
        else if(openingCombination)
        {


            int take=min+Digit(max-min+1),first=0;
            var chosen=new List<PredictedCard>(take);
            for(int i=0;i<take;i++)
            {
                int at=first+Digit(options.Count-first-(take-i)+1);
                chosen.Add(options[at]);first=at+1;
            }
            selection=chosen;
        }
        else
        {

            int take=max-Digit(max-min+1);
            var remaining=options.ToList();
            var chosen=new List<PredictedCard>(take);
            for(int i=0;i<take;i++)
            {
                int at=Digit(remaining.Count);
                chosen.Add(remaining[at]);
                remaining.RemoveAt(at);
            }
            selection=chosen;
        }
        var tokens=CardChoiceSupport.ToTokens(selection,options,spec.SourceCards,c=>c.Id.Entry);
        var plan=new PlanCardChoice(request.Effect,request.SourcePile,tokens,request.SourceId,request.ContextId,request.Timing);
        var actor=options.FirstOrDefault()?.Preview.Owner??owner;
        if(actor!=null)
        {
            var choice=new KernelChoice(actor.NetId,request.SourceId,request.Effect.ToString(),request.SourcePile,
                request.ContextId,min,max,tokens.Select(t=>new KernelChoiceCard(t.CardId,t.UpgradeLevel,t.StateKey,t.OptionOccurrence)).ToArray())
            {
                Options=KernelChoice.MenuTokens(options),
                RequestedMinimum=spec.MinCount,RequestedMaximum=spec.MaxCount,MenuSource=request.MenuSource,Timing=request.Timing.ToString()
            };
            ChoiceLayout.Record(spec,choice.Options);
            (observed??=new()).Add(choice);
            if(kind==KernelMenuKind.Action)session.RecordActionChoice(choice);
        }
        return plan;
    }

    internal IReadOnlyList<int[]> Alternatives()
    {



        if(radices==null)return [];
        List<int[]>? children=null;
        for(int i=Math.Max(0,digits.Length-1);i<radices.Count;i++)
        {
            int previous=i<digits.Length?digits[i]:0;
            if(previous+1>=radices[i]) continue;
            var next=new int[i+1];
            Array.Copy(digits,next,Math.Min(i,digits.Length));
            next[i]=previous+1;
            (children??=new()).Add(next);
        }
        return children??(IReadOnlyList<int[]>)Array.Empty<int[]>();
    }
}
