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

// One action may open several dependent menus. Digits address individual
// choices, never a pre-ranked list of combinations. Each attempt runs on a fork.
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

internal sealed class ReferenceMenuSearch
{
    private Dictionary<string,int[]?>? classes;
    internal (int[] Representatives,int Min,int Max,bool Unordered)? FirstMenu { get; set; }
    internal int[]? ScreenedOptions { get; set; }
    internal bool OmittedOptions { get; set; }

    internal int[]? Classes(string prefix,Func<int[]?> read)
    {
        var known=classes??=new(StringComparer.Ordinal);
        if(!known.TryGetValue(prefix,out var result))known.Add(prefix,result=read());
        return result;
    }
}

internal sealed class ExactMenus : IDisposable
{
    private readonly KernelSession session;
    private readonly int[] digits;
    private readonly bool opening;
    private readonly NativeMenuPlan? guide;
    private readonly ReferenceMenuSearch? referenceSearch;
    private List<int>? replayDigits;
    private bool firstMenu=true;
    internal bool OmittedChoiceOrders { get; private set; }
    internal int[] ReplayDigits() => replayDigits?.ToArray() ?? digits;
    private List<int>? radices;
    private int RadixCount => radices?.Count??0;
    private List<KernelChoice>? observed;
    internal ExactMenus(KernelSession session,int[] digits,bool opening=false,NativeMenuPlan? guide=null,ReferenceMenuSearch? referenceSearch=null)
    {
        if(session.MenuSelector!=null) throw new InvalidOperationException("Overlapping menu enumeration");
        this.session=session;
        this.digits=digits;this.opening=opening;this.guide=guide;
        this.referenceSearch=referenceSearch;
        session.MenuSelector=Select;
    }
    public void Dispose()=>session.MenuSelector=null;
    internal IReadOnlyList<KernelChoice> Observed => observed??(IReadOnlyList<KernelChoice>)Array.Empty<KernelChoice>();

    // Each dependent menu divides its incoming share among its legal answers.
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
        replayDigits?.Add(value);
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
        bool isFirstMenu=firstMenu;
        firstMenu=false;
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
        else if(openingCombination && referenceSearch==null)
        {
            // Try every discard count (including zero) before sampling the
            // individual subsets. A recommended subset uses hand order.
            int take=min+Digit(max-min+1),first=0;
            var chosen=new List<PredictedCard>(take);
            for(int i=0;i<take;i++)
            {
                int at=first+Digit(options.Count-first-(take-i)+1);
                chosen.Add(options[at]);first=at+1;
            }
            selection=chosen;
        }
        else if(referenceSearch!=null)
        {
            bool unordered=max>1 && ReferenceUsesCombinations(request);
            var classes=ReadMenuClasses(spec);
            if(isFirstMenu)
                referenceSearch.FirstMenu??=(Enumerable.Range(0,options.Count)
                    .DistinctBy(index=>classes?[index]??index).ToArray(),min,max,unordered);
            selection=SelectForReference(options,min,max,unordered,classes,
                isFirstMenu?referenceSearch.ScreenedOptions:null,openingCombination);
        }
        else
        {
            // Descending cardinality gives a useful first proposal for retrieval.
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

    private int[]? ReadMenuClasses(CardChoiceSpec spec)
    {
        if(spec.Options.Count<2)return null;
        // The same input move and preceding answers reach the same menu on a fork.
        return referenceSearch?.Classes(string.Join(',',Enumerable.Range(0,RadixCount)
            .Select(index=>index<digits.Length?digits[index]:0)),()=>CaptureMenuClasses(spec));
    }

    private int[]? CaptureMenuClasses(CardChoiceSpec spec)
    {
        var options=spec.Options;
        var distinct=Enumerable.Range(0,options.Count).ToArray();
        IReadOnlyList<PredictedCard>? draw=spec.SourcePile==PileType.Draw
            ?session.Simulator.State.GetPlayerCombatState(options[0].Preview.Owner).DrawPile.Cards:null;
        int DrawBucket(PredictedCard card)
        {
            if(draw==null)return 0;
            for(int i=0;i<draw.Count;i++)
                if(ReferenceEquals(draw[i],card))
                    return i==0?0:i<5?1:i<10?2:3;
            return -1;
        }

        var candidates=distinct.Select(index=>(index, key:CardChoiceSupport.ChoiceCardKey(options[index]),
                bucket:DrawBucket(options[index]),owner:options[index].Preview.Owner))
            .Where(item=>item.bucket>=0)
            .GroupBy(item=>(item.key,item.bucket,item.owner))
            .Where(group=>group.Count()>1).ToArray();
        if(candidates.Length==0)return null;

        var wanted=new HashSet<CardModel>(candidates.SelectMany(group=>group.Select(item=>options[item.index].Original)),
            ReferenceEqualityComparer.Instance);
        var exact=session.SearchUnanchoredCardFacts(wanted,atMenu:true);
        if(exact==null)return null;
        bool hasClasses=false;
        foreach(var group in candidates)
        {
            var representatives=new Dictionary<string,int>(StringComparer.Ordinal);
            foreach(var item in group)
            {
                if(!exact.TryGetValue(options[item.index].Original,out var facts))continue;
                if(representatives.TryAdd(facts,item.index))continue;
                distinct[item.index]=representatives[facts];
                hasClasses=true;
            }
        }
        return hasClasses?distinct:null;
    }

    private IReadOnlyList<PredictedCard> SelectForReference(IReadOnlyList<PredictedCard> options,
        int min,int max,bool unordered,int[]? classes,int[]? screened,bool openingCombination)
    {
        var remaining=screened==null?Enumerable.Range(0,options.Count).ToList()
            :Enumerable.Range(0,options.Count).Where(index=>screened.Contains(classes?[index]??index)).ToList();
        int cap=Math.Min(max,remaining.Count);
        int take=cap-Digit(cap-min+1);
        if(screened!=null || openingCombination)
        {
            replayDigits??=Enumerable.Range(0,RadixCount)
                .Select(index=>index<digits.Length?digits[index]:0).ToList();
            replayDigits[^1]=openingCombination?take-min:max-take;
        }
        if(take==0)return [];
        replayDigits??=Enumerable.Range(0,RadixCount)
            .Select(index=>index<digits.Length?digits[index]:0).ToList();
        var selected=new int[take];
        if(unordered && classes!=null)remaining.Sort((a,b)=>
        {
            int compare=classes[a].CompareTo(classes[b]);
            return compare!=0?compare:a.CompareTo(b);
        });
        OmittedChoiceOrders|=unordered && take>1 || classes!=null;
        for(int i=0;i<take;i++)
        {
            int limit=unordered?remaining.Count-(take-i)+1:remaining.Count;
            int[]? representatives=classes==null?null:Enumerable.Range(0,limit)
                .DistinctBy(at=>classes[remaining[at]]).ToArray();
            int choice=Digit(representatives?.Length??limit);
            int at=representatives?[choice]??choice;
            selected[i]=remaining[at];
            if(unordered)remaining.RemoveRange(0,at+1);
            else remaining.RemoveAt(at);
        }
        if(unordered)Array.Sort(selected);
        for(int i=0;i<take;i++)
        {
            int exact=selected[i];
            for(int earlier=0;earlier<i;earlier++)
                if(selected[earlier]<selected[i])exact--;
            replayDigits[replayDigits.Count-take+i]=openingCombination
                ?selected[i]-(i==0?0:selected[i-1]+1):exact;
        }
        return selected.Select(index=>options[index]).ToArray();
    }

    // CombatSolver 1.0.6 declares these sources as unordered multi-pick.
    // Native use, display and proofs continue to use the full menu contract.
    private static bool ReferenceUsesCombinations(TurnStartChoiceRequest request)
        => (request.MenuSource ?? request.SourceId) is "DREDGE" or "NEOWS_FURY" or "HIDDEN_DAGGERS" or "PREPARED"
            or "PURITY" or "CHARGE" or "GUARDS" or "SEANCE" or "STRATAGEM_POWER"
            or "ASHWATER" or "GAMBLERS_BREW" or "GAMBLING_CHIP"
            or "TOOLS_OF_THE_TRADE_POWER" or "TYRANNY_POWER" or "FOREGONE_CONCLUSION_POWER";

    internal IReadOnlyList<int[]> Alternatives()
    {
        // Unique parent: decrement the last nonzero digit and trim trailing zeros.
        // Breadth-first traversal of these vectors revisits EARLIER decisions
        // without exhausting a later discard menu. No duplicate/visited set.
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
