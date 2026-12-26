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
    internal const string ChoicesParadox="CHOICES_PARADOX";
    private const string Toolbox="TOOLBOX",ToastyMittens="TOASTY_MITTENS";
    private static bool IsOpeningSource(string? id)
        => id is Dominion or GamblingChip or ChoicesParadox or Toolbox or ToastyMittens;
    internal static string? Source(AbstractModel? model)
        => IsOpeningSource(model?.Id.Entry) ? model!.Id.Entry : null;
    internal static string? Source(AbstractModel? model,MegaCrit.Sts2.Core.Entities.Players.Player player)
        => Source(model)??(player.PlayerCombatState?.Phase==MegaCrit.Sts2.Core.Combat.PlayerTurnPhase.AutoPrePlay &&
            model is MegaCrit.Sts2.Core.Models.Cards.Prepared?"PREPARED":null);
    internal static string ChoiceSource(KernelChoice choice)=>choice.MenuSource??choice.Source;
    internal sealed record Resolved(ulong Owner,string Source,NativeAutoMenu.ConfirmedAnswer Answer)
    {
        internal bool Matches(KernelChoice choice)=>choice.Owner==Owner && ChoiceSource(choice)==Source && Answer.Matches(choice);
    }
    internal readonly SimulationMeter Meter=new();
    private readonly SearchMemoryBudget memory;
    private readonly IEnumerator<bool> work;
    private volatile bool cancelled,finished,enabled,archiveChecked;
    private int queued;
    internal sealed record VerifiedOpening(InteractiveSearch.Line Line,KernelPlanningState Position,
        IReadOnlySet<CardModel> PriorCards,KernelChoice[] Menus)
    {
        internal bool Matches(KernelSession actual)
            => Position.Matches(actual.PlanningState(actual.Party.Select(player=>player.NetId)),PriorCards);
    }

    internal sealed record Display(KernelChoice[] Menus,
        (InteractiveSearch.Line Line,KernelSession Origin)? Route=null,OpeningResult? Archive=null);
    private sealed record Publication(Display Display,InteractiveSearch.Line Line,
        TerminalRecord OpeningQuality,VerifiedOpening? Verified);
    internal sealed record CachedOpening(OpeningResult Result,string Witness,ulong Owner,NativeAutoMenu.Offer Offer);
    private Publication? publication;
    private Display? restored,preview;
    internal VerifiedOpening? VerifiedRoute=>Volatile.Read(ref publication)?.Verified;
    internal Display? ReadDisplay(out VerifiedOpening? verified)
    {
        var current=Volatile.Read(ref publication);
        verified=current?.Verified;
        return current?.Display ?? Volatile.Read(ref restored) ?? Volatile.Read(ref preview);
    }
    internal Display? CurrentDisplay=>ReadDisplay(out _);
    internal bool Finished=>finished && !cancelled;
    internal string? Error {get;private set;}

    internal OpeningChoiceProbe(KernelSession root,SearchMemoryBudget memory,
        IReadOnlyList<Resolved> alreadyChosen,((ulong Owner,string Source) Key,NativeAutoMenu.Offer Offer)? localOffer,
        PackedGameplaySearch.Input? packedInput,CachedOpening? cachedOpening,bool enabled,
        OpeningChoiceProbe? previous=null)
    {
        this.memory=memory;
        this.enabled=enabled;
        if(previous!=null)
        {
            publication=Volatile.Read(ref previous.publication);
            restored=Volatile.Read(ref previous.restored);
        }
        if(packedInput==null)Error="compact:action:";
        work=(packedInput is {} input?RunPacked(root,input,alreadyChosen,localOffer,cachedOpening):Enumerable.Empty<bool>()).GetEnumerator();
        Pump();
    }

    internal void Cancel(){cancelled=true;Pump();}
    internal void SetEnabled(bool value){enabled=value;Pump();}
    private void Pump()
    {
        if(finished || !cancelled && (archiveChecked && !enabled || memory.Waiting(active:true)) ||
            Interlocked.CompareExchange(ref queued,1,0)!=0)return;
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
            finished=true;Error=error.GetBaseException().Message;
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
        => choices.Where(choice=>IsOpeningSource(ChoiceSource(choice)) || ChoiceSource(choice)=="PREPARED").ToArray();

    private static bool Accepts(IReadOnlyList<KernelChoice> openings,IReadOnlyList<Resolved> alreadyChosen,
        ((ulong Owner,string Source) Key,NativeAutoMenu.Offer Offer)? localOffer)
        => openings.Count>0 && alreadyChosen.All(answer=>openings.Any(answer.Matches))
            && (localOffer is not {} menu || openings.Any(choice=>
                (choice.Owner,ChoiceSource(choice))==menu.Key && menu.Offer.Matches(choice)));

    private bool Publish(InteractiveSearch.Line line,KernelSession? prepared,
        IReadOnlySet<CardModel> priorCards,KernelChoice[] choices,ulong[] players,TerminalRecord? openingQuality=null)
    {
        if(line.Ending is not {Verified:true} ending)return false;
        var quality=openingQuality??ending;
        if(Volatile.Read(ref restored)?.Archive is {Ending:{} saved} archive &&
            RouteComparison.CompareRecommendations(quality,line.Steps.Length,saved,archive.Steps,
                line.Rounds,archive.Hud?.Rounds)<=0)return false;
        var previous=Volatile.Read(ref publication);
        if(previous!=null &&
            RouteComparison.CompareRecommendations(quality,line.Steps.Length,previous.OpeningQuality,previous.Line.Steps.Length,
                line.Rounds,previous.Line.Rounds)<=0)
            return false;
        VerifiedOpening? verified=prepared?.PlanningState(players) is {Reusable:true} position
            ? new(line,position,priorCards,choices) : null;
        if(verified==null && previous?.Verified!=null)return false;
        Volatile.Write(ref publication,new(new(choices,prepared==null?null:(line,prepared)),line,quality,verified));
        return true;
    }

    private IEnumerable<bool> Restore(KernelSession root,CachedOpening saved)
    {
        // Older archives carry the exact post-setup witness, but no opening
        // menu receipt. Replay each current option and require that witness.
        foreach(var selected in saved.Offer.Options)
        {
            if(cancelled)yield break;
            var prepared=root.ForkForReplay();
            IReadOnlyList<KernelChoice>? receipts=null;
            var plan=new NativeMenuPlan((_,owner,request,options,min,max)=>
            {
                var actor=options.FirstOrDefault()?.Preview.Owner??owner;
                var tokens=KernelChoice.MenuTokens(options).ToArray();
                if(actor?.NetId!=saved.Owner || (request.MenuSource??request.SourceId)!=ChoicesParadox ||
                    min!=1 || max!=1 || tokens.Length!=saved.Offer.Options.Length ||
                    !tokens.ToHashSet().SetEquals(saved.Offer.Options))
                    throw new InvalidOperationException("Saved opening offer does not match the replay.");
                int slot=Array.IndexOf(tokens,selected);
                return slot<0?throw new InvalidOperationException("Saved opening card is missing."):new[]{slot};
            },record:false);
            try
            {
                using var exact=new ExactMenus(prepared,[],opening:true,guide:plan);
                if(prepared.ForecastOpeningSetup(out var journal))receipts=journal;
            }
            catch(InvalidOperationException) { }
            if(receipts is {Count:1} && SlCache.Witness(prepared)==saved.Witness)
            {
                Volatile.Write(ref restored,new(receipts.ToArray(),Archive:saved.Result));
                RouteTrace.Write("opening_archive_matched_before_choice",new {root=RouteTrace.RootId(root),
                    choice=selected.Id,seat=root.Party.ToList().FindIndex(p=>p.NetId==saved.Owner)+1});
                yield break;
            }
            yield return false;
        }
        RouteTrace.Write("opening_archive_choice_miss",new {root=RouteTrace.RootId(root),options=saved.Offer.Options.Length});
    }

    private IEnumerable<bool> RunPacked(KernelSession root,PackedGameplaySearch.Input input,
        IReadOnlyList<Resolved> alreadyChosen,((ulong Owner,string Source) Key,NativeAutoMenu.Offer Offer)? localOffer,
        CachedOpening? cachedOpening)
    {
        if(cachedOpening!=null && publication==null && restored==null)
            foreach(var _ in Restore(root,cachedOpening))yield return false;
        archiveChecked=true;
        while(!enabled && !cancelled)yield return false;
        if(cancelled)yield break;

        Meter.BeginRoot(root);
        var search = new PackedGameplaySearch(input,root,Meter,lease:new PackedWorkLease(true,
            resume=>enabled && !cancelled && (resume || !memory.Waiting(active:true)),memory.Trees),
            acceptOpening:choices=>Accepts(OpeningMenus(choices),alreadyChosen,localOffer));
        var players=root.Party.Select(player=>player.NetId).ToArray();
        var priorCards=root.PlanningState(players).CardIdentities();
        RouteTrace.Write("opening_choice_search_started",new {root=RouteTrace.RootId(root),
            menus=input.Policy.OpeningMenus?.Select(menu=>menu.SourceId).ToArray(),visible=localOffer?.Key.Source});
        Hot.SolverResult? inspected = null;
        PackedGameplaySearch.ReplayedEnding? admittedEnding=null,replayedEnding=null;
        try
        {
            while (!cancelled)
            {
                bool done = search.Read(out var result);
                if(search.OpeningAdmission() is {} admitted && !ReferenceEquals(admitted,admittedEnding))
                {
                    admittedEnding=admitted;
                    Publish(admitted.Line,admitted.Prepared,priorCards,OpeningMenus(admitted.Opening),players);
                }
                if(result is {CombatOutcome:Hot.HotCombatOutcome.Ongoing} prefix &&
                    !ReferenceEquals(prefix,inspected))
                {
                    inspected=prefix;
                    if(publication==null && restored==null)
                    {
                        KernelChoice[] menus=[];
                        if(PackedRouteReplay.VerifyPrefix(root,prefix,null,out _,choices=>menus=OpeningMenus(choices))
                            is {HasActionablePreview:true} && Accepts(menus,alreadyChosen,localOffer))
                            Volatile.Write(ref preview,new(menus));
                    }
                }
                if (result is { CombatOutcome:not Hot.HotCombatOutcome.Ongoing } candidate &&
                    !ReferenceEquals(candidate,inspected))
                {
                    inspected = candidate;
                    if(search.OpeningAdmission(candidate)==null)
                    {
                        KernelChoice[] opening = [];
                        KernelSession? prepared = null;
                        var line = PackedRouteReplay.Convert(root,candidate,out var error,observeOpening:position=>prepared=position,
                            observeOpeningChoices:choices=>opening=OpeningMenus(choices),keepReplayedEnding:true);
                        if(error!=null)
                            search.ReportBranchError(PackedGameplaySearch.ReplayError(error));
                        if (line is {Ending.Verified:true,Risks.Length:0} && Accepts(opening,alreadyChosen,localOffer))
                            Publish(line with {FoundAt=Meter.Actions},prepared,priorCards,opening,players);
                    }
                }
                if(search.Recovered is {} replayed && !ReferenceEquals(replayed,replayedEnding))
                {
                    replayedEnding=replayed;
                    Publish(replayed.Line,replayed.Prepared,priorCards,OpeningMenus(replayed.Opening),players);
                    Error=search.BranchError;
                }
                if(done)
                {
                    Error=search.TerminalError??search.BranchError;
                    if(Error==null && result?.HadCapacityRejection==true)Error="compact:capacity:"+search.CapacityError;
                    RouteTrace.Write("opening_choice_search_finished",new {root=RouteTrace.RootId(root),
                        visits=Meter.Actions,Error,published=CurrentDisplay!=null});
                    break;
                }
                yield return false;
            }
        }
        finally
        {
            search.Stop();
        }
    }
}
