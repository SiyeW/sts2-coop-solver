using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using CoopBots.Kernel;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.CardSelection;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Models;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes.Cards;
using MegaCrit.Sts2.Core.Nodes.Cards.Holders;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;

namespace CoopSolver;

// Drive only the visible combat prompt for the pending action. A menu that
// cannot be matched stays open for the player. No global selector is installed.
internal sealed class NativeAutoMenu(Node screen,object identity)
{
    internal readonly object Identity=identity;
    internal KernelChoice? BoundChoice { get; private set; }
    internal sealed class SelectionChangedException() : InvalidOperationException("选牌与路线不符");
    private static readonly FieldInfo HandCompletion=AccessTools.DeclaredField(typeof(NPlayerHand),"_selectionCompletionSource");
    private static readonly FieldInfo HandPrefs=AccessTools.DeclaredField(typeof(NPlayerHand),"_prefs");
    private static readonly FieldInfo HandFilter=AccessTools.DeclaredField(typeof(NPlayerHand),"_currentSelectionFilter");
    private static readonly FieldInfo HandSelected=AccessTools.DeclaredField(typeof(NPlayerHand),"_selectedCards");
    private static readonly FieldInfo HandConfirm=AccessTools.DeclaredField(typeof(NPlayerHand),"_selectModeConfirmButton");
    private static readonly FieldInfo Pile=AccessTools.DeclaredField(typeof(NCombatPileCardSelectScreen),"_pile");
    private static readonly FieldInfo PilePrefs=AccessTools.DeclaredField(typeof(NCombatPileCardSelectScreen),"_prefs");
    private static readonly FieldInfo PileFilter=AccessTools.DeclaredField(typeof(NCombatPileCardSelectScreen),"_filter");
    private static readonly FieldInfo PileSelected=AccessTools.DeclaredField(typeof(NCombatPileCardSelectScreen),"_selectedCards");
    private static readonly FieldInfo PileConfirm=AccessTools.DeclaredField(typeof(NCombatPileCardSelectScreen),"_confirmButton");
    private static readonly FieldInfo SimplePrefs=AccessTools.DeclaredField(typeof(NSimpleCardSelectScreen),"_prefs");
    private static readonly FieldInfo SimpleSelected=AccessTools.DeclaredField(typeof(NSimpleCardSelectScreen),"_selectedCards");
    private static readonly FieldInfo SimpleConfirm=AccessTools.DeclaredField(typeof(NSimpleCardSelectScreen),"_confirmButton");
    private static readonly FieldInfo Grid=AccessTools.DeclaredField(typeof(NCardGridSelectionScreen),"_grid");
    private static readonly FieldInfo GridOptions=AccessTools.DeclaredField(typeof(NCardGridSelectionScreen),"_cards");
    private static readonly FieldInfo GridDisplayed=AccessTools.DeclaredField(typeof(NCardGrid),"_cards");
    private static readonly FieldInfo SingleOptions=AccessTools.DeclaredField(typeof(NChooseACardSelectionScreen),"_cards");
    private static readonly FieldInfo SingleCanSkip=AccessTools.DeclaredField(typeof(NChooseACardSelectionScreen),"_canSkip");
    private static readonly FieldInfo SingleCompletion=AccessTools.DeclaredField(typeof(NChooseACardSelectionScreen),"_completionSource");
    private static readonly FieldInfo SingleSkip=AccessTools.DeclaredField(typeof(NChooseACardSelectionScreen),"_skipButton");
    private static readonly MethodInfo SkipSingle=AccessTools.DeclaredMethod(typeof(NChooseACardSelectionScreen),"OnSkipButtonReleased");
    private static readonly MethodInfo PickSingle=AccessTools.DeclaredMethod(typeof(NChooseACardSelectionScreen),"SelectHolder");
    private static readonly MethodInfo PickHand=AccessTools.DeclaredMethod(typeof(NPlayerHand),"OnHolderPressed");
    private static readonly MethodInfo ConfirmHand=AccessTools.DeclaredMethod(typeof(NPlayerHand),"OnSelectModeConfirmButtonPressed");
    private static readonly MethodInfo PickGrid=AccessTools.DeclaredMethod(typeof(NCardGridSelectionScreen),"OnCardClicked");
    private static readonly MethodInfo ConfirmPile=AccessTools.DeclaredMethod(typeof(NCombatPileCardSelectScreen),"CompleteSelection");
    private static readonly MethodInfo ConfirmSimple=AccessTools.DeclaredMethod(typeof(NSimpleCardSelectScreen),"CompleteSelection");
    private CardModel[] picks=Array.Empty<CardModel>();
    private int sent;
    private bool confirmed;
    internal static bool SelectionVisible()=>
        NOverlayStack.Instance?.Peek() is NChooseACardSelectionScreen or NChooseABundleSelectionScreen or NCardGridSelectionScreen ||
        NPlayerHand.Instance?.IsInCardSelection==true;

    internal static NativeAutoMenu? Current()
    {
        if(NOverlayStack.Instance?.Peek() is Node overlay)
            return overlay is NChooseACardSelectionScreen or NCombatPileCardSelectScreen or NSimpleCardSelectScreen
                ?new(overlay,overlay):null;
        if(NPlayerHand.Instance is {IsInCardSelection:true} hand &&
            HandCompletion.GetValue(hand) is {} prompt)return new(hand,prompt);
        return null;
    }

    internal static int[]? VisibleOrder(KernelChoice choice,ChoiceLayout layout)
    {
        if(choice.Owner!=MegaCrit.Sts2.Core.Runs.RunManager.Instance.NetService.NetId ||
            NOverlayStack.Instance?.Peek() is not NCombatPileCardSelectScreen screen ||
            Pile.GetValue(screen) is not CardPile pile ||
            Grid.GetValue(screen) is not NCardGrid grid ||
            GridDisplayed.GetValue(grid) is not List<CardModel> displayed ||
            displayed.Count!=layout.Source.Length || layout.Source.Any(i=>i<0 || i>=pile.Cards.Count))return null;
        var physical=layout.Source.Select(i=>pile.Cards[i]).ToArray();
        if(!KernelChoice.MenuTokens(physical).SequenceEqual(choice.Options!))return null;
        var order=displayed.Select(c=>Array.IndexOf(physical,c)).ToArray();
        return order.Contains(-1)?null:order;
    }

    internal static bool MatchesVisibleOffer(KernelChoice choice)
    {
        var run=MegaCrit.Sts2.Core.Runs.RunManager.Instance;
        if(choice.Owner!=run.NetService.NetId)return true;
        var actor=run.DebugOnlyGetState()?.Players.FirstOrDefault(player=>player.NetId==choice.Owner);
        if(actor==null || Current() is not {} menu)return false;
        try{menu.Bind(choice,actor,reportMismatch:false);return true;}
        catch(InvalidOperationException){return false;}
    }

    internal sealed record Offer(int Min,int Max,KernelChoiceCard[] Options,CardModel[] Cards)
    {
        internal bool Same(Offer other)=>Min==other.Min && Max==other.Max && Options.SequenceEqual(other.Options);
        internal bool Matches(KernelChoice choice)=>choice.Minimum==Min && choice.Maximum==Max &&
            choice.Options is {} planned && planned.Count==Options.Length && planned.ToHashSet().SetEquals(Options);
    }

    internal sealed record ConfirmedAnswer(Offer Offered,int[] Slots)
    {
        internal bool Matches(KernelChoice choice)
            => Offered.Matches(choice) && Slots.Select(slot=>Offered.Options[slot]).SequenceEqual(choice.Cards);
    }

    internal static Offer CaptureOffer(IReadOnlyList<CardModel> options,int min,int max)
    {
        var cards=options.ToArray();
        return new(Math.Min(min,cards.Length),Math.Min(max,cards.Length),KernelChoice.MenuTokens(cards).ToArray(),cards);
    }

    internal static int[] IndexSlots(IEnumerable<int> indices)
    {
        var slots=indices.ToArray();
        return slots is [-1]?Array.Empty<int>():slots;
    }

    internal static ConfirmedAnswer? ReadAnswer(Offer offered,NetPlayerChoiceResult answer)
    {
        int[]? slots = answer.type switch
        {
            PlayerChoiceType.Index when answer.indexes is { } indices => IndexSlots(indices),
            PlayerChoiceType.CombatCard when answer.combatCards is { } cards => cards.Select(card=>
            {
                var model=card.ToCardModelOrNull();
                return Array.FindIndex(offered.Cards,pick=>ReferenceEquals(pick,model));
            }).ToArray(),
            _ => null
        };
        // Only an indexed skip is empty. A missing combat card also resolves to -1.
        return slots!=null && slots.Length>=offered.Min && slots.Length<=offered.Max &&
            slots.All(slot=>(uint)slot<(uint)offered.Options.Length) && slots.Distinct().Count()==slots.Length
            ? new(offered,slots) : null;
    }

    internal static Offer? ObserveOffer(Player actor)
    {
        if(Current() is not {} menu)return null;
        try
        {
            var (cards,min,max)=menu.ReadOffer(actor);
            return CaptureOffer(cards,min,max);
        }
        catch(InvalidOperationException){return null;}
    }

    private (IReadOnlyList<CardModel> Options,int Min,int Max) ReadOffer(Player actor)
    {
        IReadOnlyList<CardModel> options;
        if(screen is NChooseACardSelectionScreen)
        {
            options=(IReadOnlyList<CardModel>)SingleOptions.GetValue(screen)!;
            return (options,(bool)SingleCanSkip.GetValue(screen)!?0:1,1);
        }
        CardSelectorPrefs prefs;
        if(screen is NPlayerHand)
        {
            prefs=(CardSelectorPrefs)HandPrefs.GetValue(screen)!;
            var filter=(Func<CardModel,bool>?)HandFilter.GetValue(screen);
            options=actor.PlayerCombatState!.Hand.Cards.Where(c=>filter==null || filter(c)).ToArray();
        }
        else if(screen is NCombatPileCardSelectScreen)
        {
            prefs=(CardSelectorPrefs)PilePrefs.GetValue(screen)!;
            var filter=(Func<CardModel,bool>?)PileFilter.GetValue(screen);
            options=Pile.GetValue(screen) is CardPile pile?pile.Cards.Where(c=>filter==null || filter(c)).ToArray():
                (IReadOnlyList<CardModel>?)GridOptions.GetValue(screen)??throw Changed();
        }
        else
        {
            prefs=(CardSelectorPrefs)SimplePrefs.GetValue(screen)!;
            options=(IReadOnlyList<CardModel>?)GridOptions.GetValue(screen)??throw Changed();
        }
        return (options,prefs.MinSelect,prefs.MaxSelect);
    }

    internal static int[]? VisibleSlots(Offer visible,NativeOffer offer)
    {
        if(offer.Menu==null || offer.Slots==null)return null;
        string prefix=Math.Max(0,visible.Min)+"-"+visible.Max+":";
        var keys=visible.Cards.Select(c=>c.GetType().Name+"@"+c.CurrentUpgradeLevel).ToArray();
        var slots=offer.Slots;
        if(slots.Length<visible.Min || slots.Length>visible.Max ||
            slots.Distinct().Count()!=slots.Length || slots.Any(i=>(uint)i>=(uint)keys.Length))return null;
        if(prefix+string.Join(",",keys)==offer.Menu)return slots;
        // The pile UI may sort the cards. Only combat cards are returned by
        // identity. Never reinterpret a generated/indexed choice by title.
        if(visible.Cards.Any(c=>c.Pile?.IsCombatPile!=true))return null;
        return MapCombatSlots(prefix,offer.Menu,slots,keys,visible.Options.Select(o=>o.StateKey).ToArray());
    }

    internal static int[]? MapCombatSlots(string prefix,string menu,int[] slots,string[] keys,string[] states)
    {
        if(!menu.StartsWith(prefix,StringComparison.Ordinal))return null;
        var original=menu[prefix.Length..].Split(',');
        if(!original.Order(StringComparer.Ordinal).SequenceEqual(keys.Order(StringComparer.Ordinal)))return null;
        var mapped=new int[slots.Length];
        for(int i=0;i<slots.Length;i++)
        {
            var key=original[slots[i]];
            int first=Array.IndexOf(keys,key);
            int occurrence=0;
            for(int j=0;j<slots[i];j++)if(original[j]==key)occurrence++;
            for(int j=first;j<keys.Length;j++)if(keys[j]==key)
            {
                if(states[j]!=states[first])return null;
                if(occurrence--==0)mapped[i]=j;
            }
        }
        return mapped;
    }

    internal static KernelChoice? NativeContract(Player actor,string source,NativeOffer offer)
    {
        if(ObserveOffer(actor) is not {} visible || VisibleSlots(visible,offer) is not {} slots)return null;
        var pile=visible.Cards.FirstOrDefault()?.Pile?.Type??default;
        return new KernelChoice(actor.NetId,source,"Choose",pile,"",visible.Min,visible.Max,
            slots.Select(i=>visible.Options[i]).ToArray()){Options=visible.Options};
    }

    internal void BindNative(string menu,int[] slots,Player actor)
    {
        var (options,min,max)=ReadOffer(actor);
        var mapped=VisibleSlots(CaptureOffer(options,min,max),new(menu,slots))??throw Changed();
        picks=mapped.Select(i=>options[i]).ToArray();
    }

    internal void Bind(KernelChoice choice,Player actor,bool reportMismatch=true)
    {
        var (options,min,max)=ReadOffer(actor);
        Exception Mismatch()
        {
            if(reportMismatch)GD.PrintErr("[CoopSolver] "+choice.MenuDifference(actor.NetId,options,min,max,screen.GetType().Name));
            return Changed();
        }
        if(choice.Options==null || choice.Owner!=actor.NetId || choice.Minimum!=Math.Min(min,options.Count) ||
            choice.Maximum!=Math.Min(max,options.Count))throw Mismatch();
        var layout=ChoiceLayout.For(choice);
        if(layout==null && choice.Pile==PileType.Draw && ChoiceLayout.Ambiguous(choice) &&
            choice.Cards.Any(c=>choice.Options.Count(o=>o.StateKey==c.StateKey)>1))throw Mismatch();
        if(layout!=null && screen is NCombatPileCardSelectScreen && Pile.GetValue(screen) is CardPile source)
        {
            var offered=options.ToHashSet();
            if(layout.Source.Any(i=>i<0 || i>=source.Cards.Count || !offered.Contains(source.Cards[i])))throw Mismatch();
            options=layout.Source.Select(i=>source.Cards[i]).ToArray();
        }
        var tokens=KernelChoice.MenuTokens(options);
        if(!tokens.SequenceEqual(choice.Options))
        {
            // Grids can sort the offered cards for display. Bind in recorded order
            // only after matching the entire multiset, including state and copies.
            var byToken=tokens.Select((t,i)=>(t,i)).ToDictionary(x=>x.t,x=>options[x.i]);
            if(choice.Options.Count!=options.Count || choice.Options.Distinct().Count()!=options.Count ||
                choice.Options.Any(t=>!byToken.ContainsKey(t)))throw Mismatch();
            options=choice.Options.Select(t=>byToken[t]).ToArray();tokens=choice.Options;
        }
        picks=choice.Cards.Select(c=>{
            int i=CardPresentation.MenuIndex(choice,c,tokens);
            return i>=0?options[i]:throw Mismatch();
        }).ToArray();
        if(picks.Length<choice.Minimum || picks.Length>choice.Maximum || picks.Distinct().Count()!=picks.Length)throw Changed();
        BoundChoice=choice;
    }
    private static Exception Changed()=>new SelectionChangedException();

    internal bool? MatchesReceipt(NetPlayerChoiceResult result,ConfirmedAnswer? answer)
    {
        IEnumerable<CardModel?>? actual=result.type==PlayerChoiceType.CombatCard && result.combatCards is {} cards
            ? cards.Select(card=>card.ToCardModelOrNull())
            : answer?.Slots.Select(slot=>answer.Offered.Cards[slot]);
        return actual==null?null:Enumerable.SequenceEqual<CardModel?>(picks,actual,ReferenceEqualityComparer.Instance);
    }

    internal bool? MatchesPicks(KernelChoice recommendation,Player actor)
    {
        var advised=new NativeAutoMenu(screen,Identity);
        try{advised.Bind(recommendation,actor,reportMismatch:false);}
        catch(SelectionChangedException){return null;}
        return Enumerable.SequenceEqual<CardModel>(picks,advised.picks,ReferenceEqualityComparer.Instance);
    }

    // Cache only this prompt's card holders. The game can recycle them when
    // scrolling or changing pages, so verify identity and visibility every frame.
    private readonly Dictionary<CardModel,NCardHolder> holdersByCard=new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<CardModel> pendingHighlights=new(ReferenceEqualityComparer.Instance);
    private NCardHolder? VisibleHolder(CardModel card)
    {
        if(holdersByCard.TryGetValue(card,out var holder) &&
            GodotObject.IsInstanceValid(holder) && !holder.IsQueuedForDeletion() &&
            holder.IsVisibleInTree() && screen.IsAncestorOf(holder) && ReferenceEquals(holder.CardModel,card) &&
            holder.Hitbox is {} box && GodotObject.IsInstanceValid(box) && box.IsVisibleInTree())
            return holder;
        holdersByCard.Remove(card);
        return null;
    }

    internal void CollectHighlights(List<Control> into)
    {
        if(!GodotObject.IsInstanceValid(screen) || screen is not Control control || !control.IsVisibleInTree())return;
        if(screen is NChooseACardSelectionScreen)
        {
            if(SingleCompletion.GetValue(screen) is not TaskCompletionSource<IEnumerable<CardModel>> completion ||
                completion.Task.IsCompleted)return;
            if(picks.Length==0)AddButton(SingleSkip);
            else AddCards(picks);
            return;
        }
        var selected=ReadSelectedCards();
        if(selected.Any(card=>!picks.Contains(card)))return;
        if(selected.Length==picks.Length)
            AddButton(screen is NPlayerHand?HandConfirm:screen is NCombatPileCardSelectScreen?PileConfirm:SimpleConfirm);
        else AddCards(picks.Where(card=>!selected.Contains(card)));

        void AddButton(FieldInfo field)
        {
            if(field.GetValue(screen) is NClickableControl button && button.IsVisibleInTree() && button.IsEnabled)
                into.Add(button);
        }
        void AddCards(IEnumerable<CardModel> cards)
        {
            var remaining=pendingHighlights;
            remaining.Clear();
            foreach(var card in cards)
            {
                if(screen is not NPlayerHand && VisibleHolder(card) is {} cached)
                    into.Add(cached.Hitbox);
                else remaining.Add(card);
            }
            if(remaining.Count==0)return;
            var holders=screen is NPlayerHand hand?hand.ActiveHolders.OfType<NCardHolder>():
                screen.FindChildren("*","",true,false).OfType<NCardHolder>();
            foreach(var holder in holders)
                if(GodotObject.IsInstanceValid(holder) && !holder.IsQueuedForDeletion() && holder.IsVisibleInTree() &&
                    holder.CardModel is {} card && holder.Hitbox is {} hitbox && hitbox.IsVisibleInTree() &&
                    remaining.Remove(card))
                {
                    if(screen is not NPlayerHand)holdersByCard[card]=holder;
                    into.Add(hitbox);
                    if(remaining.Count==0)break;
                }
        }
    }

    private CardModel[] ReadSelectedCards()=>
        ((IEnumerable<CardModel>)(screen is NPlayerHand?HandSelected:
            screen is NCombatPileCardSelectScreen?PileSelected:SimpleSelected).GetValue(screen)!).ToArray();
    internal void Advance()
    {
        if(confirmed)return;
        if(screen is NChooseACardSelectionScreen)
        {
            var completion=(TaskCompletionSource<IEnumerable<CardModel>>?)SingleCompletion.GetValue(screen);
            if(completion==null)throw Changed();
            if(completion.Task.IsCompleted){confirmed=true;return;}
            if(picks.Length==0)
            {
                var skip=(NChoiceSelectionSkipButton)SingleSkip.GetValue(screen)!;
                if(!skip.IsVisibleInTree() || !skip.IsEnabled)return;
                SkipSingle.Invoke(screen,new object[]{skip});
            }
            else
            {
                var holder=screen.FindChildren("*","",true,false).OfType<NCardHolder>()
                    .FirstOrDefault(h=>h.IsVisibleInTree() && ReferenceEquals(h.CardModel,picks[0]));
                if(holder==null)return;
                PickSingle.Invoke(screen,new object[]{holder});
            }
            // The native screen can ignore a click during its entrance animation.
            confirmed=completion.Task.IsCompleted;
            return;
        }
        bool handScreen=screen is NPlayerHand;
        bool pileScreen=screen is NCombatPileCardSelectScreen;
        var selected=ReadSelectedCards();
        if(selected.Any(c=>!picks.Take(sent).Contains(c)))throw Changed();
        if(selected.Length<sent)return;
        if(sent<picks.Length)
        {
            var card=picks[sent];
            if(screen is NPlayerHand hand)
            {
                var holder=hand.ActiveHolders.FirstOrDefault(h=>ReferenceEquals(h.CardModel,card));
                if(holder==null)return;
                PickHand.Invoke(hand,new object[]{holder});
            }
            else PickGrid.Invoke(screen,new object[]{card});
            sent++;return;
        }
        var confirm=(NConfirmButton?)(handScreen?HandConfirm:pileScreen?PileConfirm:SimpleConfirm).GetValue(screen);
        if(confirm==null || !confirm.IsEnabled)return;
        // A pile overlay can keep its confirm control hidden even after the
        // selection is valid. Complete only the active, fully matched prompt.
        if(pileScreen)
        {
            if(!ReferenceEquals(NOverlayStack.Instance?.Peek(),screen) ||
                selected.Length!=picks.Length || picks.Any(c=>!selected.Contains(c)))return;
        }
        else if(!confirm.IsVisibleInTree())return;
        if(handScreen)ConfirmHand.Invoke(screen,new object[]{confirm});
        else (pileScreen?ConfirmPile:ConfirmSimple).Invoke(screen,null);
        confirmed=true;
    }
}
