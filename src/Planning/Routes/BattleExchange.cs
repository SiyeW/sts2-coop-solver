using System;
using System.Collections.Generic;
using System.Linq;
using CoopBots.Kernel;

namespace CoopSolver;

// One verified ancestry per attempt. The opening and live workers keep
// independent scratch space, but publish against positions on this path.
internal sealed partial class BattleExchange
{
    internal sealed record Continuation(SeedRoute Route,int Used);
    internal sealed class Position(TapeGroup? incoming,string witness,int actionCount=0)
    {
        internal readonly TapeGroup? Incoming=incoming;
        internal readonly string Witness=witness;
        internal readonly int ActionCount=actionCount;
        // Offsets point into immutable recipes. Advancing live play never consumes the ancestor's copy.
        internal readonly List<Continuation> Continuations=new();
        internal DeathSaves.Entry? PastRevives;
        internal int PastMaxHpLoss;
        internal bool Connected;
        internal readonly HashSet<SimulationMeter.Counter> Counters=new();
        private SeedRoute? best;
        internal TreeStep[]? IncomingSteps;
        internal Position? Parent;
        internal Correction? Repair;
        internal volatile WeakReference<KernelSession>? Observed;
        internal volatile WeakReference<KernelSession>? SearchRoot;
        internal (int Revision,int Through,int Count)? FailedRecovery;
        internal void Offer(SeedRoute? value){lock(this)best=value;}
        internal SeedRoute? Read(SeedRoute? seen){lock(this)return best==seen?null:best;}
    }
    private readonly List<SpentPotion> spentPotions=new();
    internal SpentPotion[] SpentPotions {get{lock(positions)return spentPotions.ToArray();}}
    private readonly Dictionary<ulong,int> potions=new();
    internal void MeasureRetained(SearchTreeMemory.Survey s)
    {
        lock(positions)
        {
            // A fresh/reset graph contains only the sentinel root.
            if(positions.Count==1 && confirmedLine==null && promotions.Count==0 && positions[0].Continuations.Count==0)return;
            s.Board(Opening);
            s.Line(pendingBranch?.Line);
            if(connectedPath is {} retained)
            {
                s.Board(retained.State);
                if(retained.Root!=null)s.Board(retained.Root);
                foreach(var step in retained.Trail)s.State(step);
            }
            s.Owned(SearchTreeMemory.Survey.Buffer(positions.Capacity,8)+SearchTreeMemory.Survey.Buffer(spentPotions.Capacity,8));
            foreach(var pos in positions)
            {
                s.Owned(144+SearchTreeMemory.Survey.Buffer(pos.Continuations.Capacity,8)+32L*pos.Continuations.Count+32L*pos.Counters.Count);
                if(pos.Repair is {} repair)s.Board(repair.Snapshot);
                s.Text(pos.Witness);s.Seed(pos.Read(null));
                if(pos.IncomingSteps is {} steps)foreach(var step in steps)s.Step(step);
                if(pos.Incoming is {} group)
                    foreach(var input in group.Actions)
                        s.Saved(input.MenuStep);
                foreach(var cont in pos.Continuations)s.Seed(cont.Route);
            }
            if(priorityPromotion is {} first)s.Seed(first.Route);
            foreach(var pending in promotions)s.Seed(pending.Route);
            s.Line(confirmedLine);s.Line(lastDelivered);
            foreach(var row in openingOptions.Rows)s.Line(row.Value);
            foreach(var pair in menuSuffixes){s.Text(pair.Key);s.Line(pair.Value);}
            foreach(var pair in menuCombinations){s.Text(pair.Key.Witness);s.Text(pair.Key.Combo);s.Line(pair.Value);}
        }
    }
    internal int UsedPotions(ulong seat){lock(positions)return potions.GetValueOrDefault(seat);}
    private readonly List<Position> positions;
    // A menu result is computed BEFORE the forced input. Save its suffix for
    // the board AFTER that exact answer; a different answer has its own key.
    private readonly Dictionary<string,InteractiveSearch.Line> menuSuffixes=new();
    internal void RememberMenu(string witness,InteractiveSearch.Line line)
    {
        var suffix=line with {Steps=line.Steps[1..],Recipes=line.Recipes.Skip(1).ToArray(),
            Trail=Array.Empty<KernelPlanningState>(),FirstHp=null,Rounds=null,Kills=null,BridgeAfter=0,JoinProof=null,RequireJoin=false};
        if(suffix.Steps.Length==0)return;
        lock(positions)
            if(!menuSuffixes.TryGetValue(witness,out var previous) ||
                RouteComparison.ComparePlans(suffix.Ending!,suffix.Steps.Length,previous.Ending!,previous.Steps.Length)>=0)
                menuSuffixes[witness]=suffix;
    }
    private readonly Dictionary<(string Witness,string Combo),InteractiveSearch.Line> menuCombinations=new();
    internal PotionCost WithPrefix(Position? position,PotionCost local)
    {
        if(position==null)return local;
        lock(positions)
        {
            var bottles=new List<SpentPotion>();
            foreach(var point in positions)
            {
                if(point.Incoming!=null)bottles.AddRange(point.Incoming.Actions.Where(a=>a.Kind=="potion").Select(a=>new SpentPotion(a.Seat,a.Id)));
                if(point==position)break;
            }
            for(var e=position.PastRevives;e!=null;e=e.Previous)
                if(e.Event.Potion)bottles.Add(new(e.Event.Seat,e.Event.Source));
            if(bottles.Count==0 && (local.Goal?.Kind!=CombatGoal.MaxHp || position.PastMaxHpLoss==0))return local;
            return local with {Goal=local.Goal is {Kind:CombatGoal.MaxHp} g?g with {Lost=g.Lost+position.PastMaxHpLoss}:local.Goal,Bottles=bottles.Concat(local.Bottles).OrderBy(b=>b.Seat).ThenBy(b=>b.Id,StringComparer.Ordinal).ToArray()};
        }
    }
    internal void RememberMenu(string witness,InteractiveSearch.Line line,PotionCost cost)
    {
        RememberMenu(witness,line);
        var key=(witness,cost.Key);
        lock(positions)
        {
            var candidate=line with {Steps=line.Steps[1..],Recipes=line.Recipes.Skip(1).ToArray(),Trail=Array.Empty<KernelPlanningState>(),
                FirstHp=null,Rounds=null,Kills=null,BridgeAfter=0,JoinProof=null,RequireJoin=false};
            if(candidate.Steps.Length!=0 && (!menuCombinations.TryGetValue(key,out var old) || RouteComparison.CompareLines(candidate,old)>=0))
                menuCombinations[key]=candidate;
        }
    }
    internal InteractiveSearch.Line? MenuSuffix(string witness,string? combo)
    { lock(positions)return combo!=null && menuCombinations.TryGetValue((witness,combo),out var line)?line:menuSuffixes.GetValueOrDefault(witness); }
    internal InteractiveSearch.Line? MenuSuffix(string witness)
    {lock(positions)return menuSuffixes.GetValueOrDefault(witness);}
    private SeedRoute? openingRoute;
    internal SeedRoute? OpeningRoute=>System.Threading.Volatile.Read(ref openingRoute);
    internal void PublishOpening(SeedRoute? route)
    {
        lock(positions)
        {
            if(ReferenceEquals(route,openingRoute))return;
            System.Threading.Volatile.Write(ref openingRoute,route);
            if(route?.Terminal==true)Remember(0,route);
        }
    }
    internal void PublishLive(Position position,SeedRoute route,InteractiveSearch.Line? line=null,KernelSession? root=null)
    {
        lock(positions)
        {
            position.Offer(route);
            int index=positions.IndexOf(position);
            if(index>=0 && route.Terminal && route.Won)
            {
                if(auditTree)RouteTrace.Write("tree_source",new {index,line=line?.Steps.Length,trail=line?.Trail.Length,
                    risks=line?.Risks.Length,verified=line?.Ending?.Verified,observed=position.SearchRoot?.TryGetTarget(out var seen)==true && ReferenceEquals(root,seen),
                    connected=ReferenceEquals(connectedPath?.Node,position)});
                if(line!=null && root!=null && position.SearchRoot?.TryGetTarget(out var actual)==true &&
                    ReferenceEquals(root,actual) && line.Ending is {Verified:true,Victory:true} &&
                    line.Risks.Length==0 && line.Steps.Length==route.Steps.Length)
                {
                    pendingBranch=new(route,line,root);
                    if(!auditTree && connectedPath is {} path && ReferenceEquals(path.Node,position) &&
                        ReferenceEquals(path.Root,root) && ReturnWin(path,line) is {} winner)
                    {
                        PublishLine(winner);
                        Remember(index,route);
                        return;
                    }
                }
                // Prioritize the displayed winner, preserving older potion alternatives.
                if(priorityPromotion is {} older && !ReferenceEquals(older.Route,route))
                    promotions.Enqueue(older);
                priorityPromotion=(position,route);
            }
            if(index>=0 && route.Terminal)Remember(index,route);
        }
    }
    private static bool Matches(TapeAction a,SavedStep s)=>
        s.Seat==a.Seat && s.Target==a.Target && (a.Kind switch {
            "end"=>s.Id=="end",
            "potion"=>s.Slot>=0 && s.Slot==a.Slot && s.Id==a.Id,
            "card"=>s.Slot<0 && s.Id==a.Id && (a.Copy==null || a.Copy.Key==s.Key),
            _=>false});
    private static int AdvancePrefix(TapeGroup group,SeedRoute route,int used)
    {
        foreach(var a in group.Actions)
            if(used>=route.Steps.Length || !Matches(a,route.Steps[used++]))return -1;
        return used;
    }

    // Different players may interleave their inputs. This is only a replay
    // candidate: never use it to advance the opening cursor or transfer proof.
    internal SeedRoute? TeamSuffix(Position position,SeedRoute seed)
    {
        if(Opening.Party.Count<2 || !seed.Won || !seed.Terminal)return null;
        TapeGroup[] tape;
        lock(positions)
        {
            int end=positions.IndexOf(position);
            if(end<=0 || position.ActionCount>=seed.Steps.Length)return null;
            tape=new TapeGroup[end];
            for(int i=0;i<end;i++)tape[i]=positions[i+1].Incoming!;
        }
        return TeamSuffix(tape,seed);
    }
    // A live recommendation may be better than the opening line or follow
    // a different branch. Try the last published win before this input.
    internal SeedRoute? PreviousTeamSuffix(Position position,SeedRoute? opening)
    {
        TapeGroup[]? tape=null;
        SeedRoute? seed=null;
        lock(positions)
        {
            int end=positions.IndexOf(position);
            if(end<=1)return null;
            for(int i=end-1;i>0;i--)
            {
                if(positions[i].Read(null) is not {Terminal:true,Won:true} previous)continue;
                if(ReferenceEquals(previous,opening) ||
                    position.Continuations.Any(c=>ReferenceEquals(c.Route,previous)))return null;
                seed=previous;
                tape=positions.GetRange(i+1,end-i).Select(p=>p.Incoming!).ToArray();
                break;
            }
        }
        return seed==null ? null : TeamSuffix(tape!,seed);
    }
    internal static SeedRoute? TeamSuffix(TapeGroup[] tape,SeedRoute seed)
    {
        var steps=seed.Steps;
        var consumed=new bool[steps.Length];
        var cursors=new Dictionary<ulong,int>();
        int count=0;
        foreach(var group in tape)
        foreach(var action in group.Actions)
        {
            int i=cursors.GetValueOrDefault(action.Seat);
            while(i<steps.Length && steps[i].Seat!=action.Seat)i++;
            if(i==steps.Length || !Matches(action,steps[i]))return null;
            cursors[action.Seat]=i+1;
            consumed[i]=true;
            count++;
        }
        if(count==0 || count==steps.Length)return null;
        return seed with {Steps=steps.Where((_,i)=>!consumed[i]).ToArray()};
    }
    // Also pass late opening discoveries down the already played part of the battle.
    private void Remember(int index,SeedRoute route)
    {
        for(int used=0;used>=0 && used<route.Steps.Length;index++)
        {
            var point=positions[index];
            if(point.Continuations.Any(c=>ReferenceEquals(c.Route,route) && c.Used==used))return;
            point.Continuations.Add(new(route,used));
            if(index+1==positions.Count)return;
            used=AdvancePrefix(positions[index+1].Incoming!,route,used);
        }
    }
    internal Continuation[] NewContinuations(Position position,ref int seen)
    {
        lock(positions)
        {
            var routes=position.Continuations;
            if(seen==routes.Count)return Array.Empty<Continuation>();
            var batch=routes.GetRange(seen,routes.Count-seen);
            seen=routes.Count;
            batch.Reverse();
            return batch.OrderByDescending(c=>c.Route.Won).ToArray();
        }
    }
    internal int MatchedPrefix(Position position,SeedRoute route)
    {
        lock(positions)
        {
            int used=0;
            foreach(var point in positions)
            {
                if(point.Incoming is {} group)used=AdvancePrefix(group,route,used);
                if(used<0 || ReferenceEquals(point,position))return used;
            }
            return -1;
        }
    }
    // Try the retained line after the player played a later card early. Only
    // proposes a recipe: the live planner replays it all the way to the end.
    internal SeedRoute? AfterEarlierCard(Position position,SeedRoute route)
    {
        if(position.Incoming?.Actions is not [var played] || played.Kind!="card")return null;
        Position before;
        lock(positions)
        {
            int index=positions.IndexOf(position);
            if(index<=0)return null;
            before=positions[index-1];
        }
        int used=MatchedPrefix(before,route);
        if(used<0 || used>=route.Steps.Length)return null;
        for(int i=used;i<route.Steps.Length;i++)
        {
            var s=route.Steps[i];
            if(s.Id=="end" || s.Slot>=0)break;
            if(s.Seat!=played.Seat || s.Id!=played.Id || s.Target!=played.Target ||
                played.Copy!=null && s.Key!=played.Copy.Key)continue;
            if(i==used)return null; // Already supplied by the exact-prefix path.
            return route with {Steps=route.Steps[used..i].Concat(route.Steps[(i+1)..]).ToArray()};
        }
        return null;
    }
    internal void Track(Position position,SimulationMeter meter)
    {
        lock(positions)position.Counters.Add(meter.Fresh);
    }
    internal long AdditionalWork(Position? pos,SimulationMeter meter)
    {
        lock(positions)return pos?.Connected==true && pos.Counters.Contains(meter.Fresh)?0:meter.Fresh.Total;
    }
    private long undoneReadyWork;
    internal long ConnectedWork
    {
        get
        {
            long total=0;
            lock(positions)
            {
                total=undoneReadyWork;
                foreach(var p in positions)if(p.Connected)foreach(var c in p.Counters)total+=c.Total;
            }
            return total;
        }
    }
    private readonly Queue<(Position Position,SeedRoute Route)> promotions=new();
    private (Position Position,SeedRoute Route)? priorityPromotion;
    private IEnumerator<bool>? activePromotion;
    private IEnumerator<bool>? suspendedAlternative;
    private bool checkingWinner;
    private bool scheduledPromotion;
    private readonly string? logDirectory;
    private string? lastPromotionFailure;
    internal void PumpPromotions(SimulationMeter? meter,int extraSlices=3,bool interleave=false)
    {
        bool urgent;
        lock(positions)
        {
            if(scheduledPromotion || desiredPath==null && activePromotion==null && suspendedAlternative==null && priorityPromotion==null && promotions.Count==0)return;
            urgent=desiredPath!=null || priorityPromotion!=null || checkingWinner;
            scheduledPromotion=true;
        }
        // A bounded burst on the simulation thread avoids waiting for a HUD
        // tick and another search batch between every two milliseconds of replay.
        void RunSlice()
        {
            try
            {
                // Previously found lines can finish verification while paused.
                using var count=meter?.Enter();
                Position? requested;
                lock(positions){requested=desiredPath;desiredPath=null;}
                if(requested!=null)
                {
                    Prepare(requested);
                    lock(positions)
                        if(requested.IncomingSteps==null && !matchingFailed && waitingForIndex==0 &&
                            ReferenceEquals(positions[^1],requested) && requested.ActionCount>(At(matchedThrough)?.ActionCount??0))
                            desiredPath=requested;
                    return;
                }
                lock(positions)
                {
                    // Suspend a potion alternative at a step boundary. Its replay
                    // still checks the tape revision when resumed.
                    if(priorityPromotion!=null && activePromotion!=null && !checkingWinner)
                    {
                        suspendedAlternative=activePromotion;
                        activePromotion=null;
                    }
                    if(priorityPromotion==null && activePromotion==null && suspendedAlternative!=null)
                    {
                        activePromotion=suspendedAlternative;
                        suspendedAlternative=null;
                    }
                }
                if(activePromotion==null)
                {
                    (Position Position,SeedRoute Route) next;
                    lock(positions)
                    {
                        checkingWinner=priorityPromotion!=null;
                        if(priorityPromotion is {} primary){next=primary;priorityPromotion=null;}
                        else if(!promotions.TryDequeue(out next))return;
                        if(!positions.Contains(next.Position))return;
                    }
                    activePromotion=PromoteLive(next.Position,next.Route).GetEnumerator();
                }
                long start=System.Diagnostics.Stopwatch.GetTimestamp();
                do
                {
                    if(activePromotion.MoveNext())continue;
                    activePromotion.Dispose();activePromotion=null;break;
                }while(System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds<2);
            }
            catch(Exception ex)
            {
                activePromotion?.Dispose();activePromotion=null;Failure(ex.GetBaseException().Message);
            }
            finally
            {
                lock(positions)
                {
                    scheduledPromotion=false;
                    if(activePromotion==null)checkingWinner=false;
                    urgent=desiredPath!=null || checkingWinner || priorityPromotion!=null;
                }
                // After each 8 ms burst let other interactive work and search
                // run, without waiting for another game frame to restart replay.
                if(urgent)PumpPromotions(meter,extraSlices==0?3:extraSlices-1,extraSlices==0);
            }
        }
        if(interleave)InteractiveSearch.Dispatcher.ResumeReplay(RunSlice);
        else InteractiveSearch.Dispatcher.Post(RunSlice,urgent?null:true);
    }
    internal void Failure(string message)
    {
        if(System.Threading.Interlocked.Exchange(ref lastPromotionFailure,message)!=message)
            RouteTrace.Write("opening_promotion_failed",new {root=RouteTrace.RootId(Opening),reason=message});
        if(logDirectory==null)return;
        try
        {
            var path=System.IO.Path.Combine(logDirectory,"opening-replay.log");
            System.IO.Directory.CreateDirectory(logDirectory);
            if(!System.IO.File.Exists(path) || new System.IO.FileInfo(path).Length<256*1024)
                System.IO.File.AppendAllText(path,message+Environment.NewLine);
        }
        catch(Exception e) when(e is System.IO.IOException or UnauthorizedAccessException){}
    }
    private readonly PotionFront<InteractiveSearch.Line> openingOptions=new();
    internal PotionRoute<InteractiveSearch.Line>[] OpeningOptions {get{lock(positions)return openingOptions.Rows;}}
    internal void OfferAlternative(Position position,SeedRoute seed)
    {
        lock(positions)
        {
            int index=positions.IndexOf(position);
            if(index<0)return;
            Remember(index,seed);
            if(index>0 && seed.Terminal)promotions.Enqueue((position,seed));
        }
    }
    private InteractiveSearch.Line? confirmedLine,lastDelivered;
    internal InteractiveSearch.Line? ConfirmedOpening=>System.Threading.Volatile.Read(ref confirmedLine);
    private sealed record CorrectedPrefix(KernelTeamSearch.Action[] Steps,string Predicted);
    private volatile CorrectedPrefix[] correctedPrefixes=[];
    // Keep only the identities of results actually superseded this attempt.
    // Disk writes finish asynchronously and may still carry an older winner.
    internal readonly HashSet<SeedRoute> Superseded=new(ReferenceEqualityComparer.Instance);
    private static bool SameInput(KernelTeamSearch.Action a,KernelTeamSearch.Action b)
    {
        if(a.Player!=b.Player || a.EndTurn!=b.EndTurn || a.Target?.CombatId!=b.Target?.CombatId ||
            a.Card?.Id!=b.Card?.Id || !(ReferenceEquals(a.Potion,b.Potion) || CapturedBelt.SameGenerated(a.Potion,b.Potion)))return false;
        if(a.Card!=null && !ReferenceEquals(a.Card,b.Card) &&
            (string.IsNullOrEmpty(a.CardStateKey) || a.CardStateKey!=b.CardStateKey ||
            a.CardStateOccurrence!=b.CardStateOccurrence))return false;
        return RouteComparison.SameChoices(a.Choices??[],b.Choices??[]) &&
            RouteComparison.SameChoices(a.TurnStartChoices?.Choices??[],b.TurnStartChoices?.Choices??[]);
    }
    internal bool Contradicted(InteractiveSearch.Line? line)
    {
        if(line==null)return false;
        foreach(var prefix in correctedPrefixes)
        {
            int count=prefix.Steps.Length;
            if(line.CorrectedThrough>=count || line.Steps.Length<count)continue;
            int i=0;
            while(i<count && SameInput(prefix.Steps[i],line.Steps[i]))i++;
            if(i==count)return true;
            // Independent teammates may interleave differently. Require both
            // the same per-seat inputs and the same erroneous simulated state.
            if(Opening.Party.Count<2 || line.Trail.Length<count ||
                !line.Trail[count-1].HasSemanticPrefix(prefix.Predicted))continue;
            bool same=true;
            foreach(var p in Opening.Party)
            {
                int cursor=0;
                foreach(var a in prefix.Steps)
                {
                    if(a.Player!=p)continue;
                    while(cursor<count && line.Steps[cursor].Player!=p)cursor++;
                    if(cursor>=count || !SameInput(a,line.Steps[cursor++])){same=false;break;}
                }
                if(!same)break;
            }
            if(same)return true;
        }
        return false;
    }

    internal void PublishLine(InteractiveSearch.Line line)
    {
        lock(positions)
        {
            if(Contradicted(line))return;
            if(line.CorrectedThrough>0)
            {
                foreach(var point in positions)
                {
                    if(point.Repair is not {} repair || repair.Count>line.CorrectedThrough ||
                        correctedPrefixes.Any(p=>p.Steps.Length==repair.Count))continue;
                    correctedPrefixes=[..correctedPrefixes,new(line.Steps[..repair.Count],repair.Predicted)];
                    openingOptions.RemoveWhere(Contradicted);
                    lastDelivered=null;
                }
            }
            if(line.Ending is {Verified:true})
                openingOptions.Offer(PotionCost.From(Opening,line),line,RouteComparison.CompareLines);
            if(confirmedLine==null || Contradicted(confirmedLine) || RouteComparison.ComparePlans(line.Ending!,line.Steps.Length,confirmedLine.Ending!,confirmedLine.Steps.Length,line.Rounds,confirmedLine.Rounds)>0)
                System.Threading.Volatile.Write(ref confirmedLine,line);
        }
    }
    internal InteractiveSearch.Line? TakeLine()
    {
        lock(positions)
        {
            if(ReferenceEquals(confirmedLine,lastDelivered))return null;
            return lastDelivered=confirmedLine;
        }
    }
    internal TreeStep[]? Prefix(Position end)
    {
        lock(positions)
        {
            int index=positions.IndexOf(end);
            if(index<0)return null;
            var path=new Stack<TreeStep[]>();
            for(var point=end;!ReferenceEquals(point,positions[0]);)
            {
                if(point.Parent==null || point.IncomingSteps==null)return null;
                path.Push(point.IncomingSteps);
                point=point.Parent;
            }
            return path.SelectMany(steps=>steps).ToArray();
        }
    }
    internal SearchMemoryBudget Memory {get;}
    internal readonly KernelSession Opening;
    private IEnumerator<bool>? matching;
    private int tapeRevision,matchingRevision;
    private bool matchingFailed;
    private int waitingForIndex,matchedThrough;
    internal BattleExchange(string witness,KernelSession initial,string? directory=null,BattleExchange? previous=null)
    {
        Memory=previous?.Memory??new SearchMemoryBudget();
        logDirectory=directory;Opening=initial;positions=new(){new(null,witness)};
        Memory.Trees.TrackBattle(this);
    }

    internal void ReleaseSearchGraph()
    {
        matching?.Dispose();matching=null;matchingFailed=false;waitingForIndex=matchedThrough=0;
        lock(positions)
        {
            activePromotion?.Dispose();activePromotion=null;priorityPromotion=null;promotions.Clear();
            suspendedAlternative?.Dispose();suspendedAlternative=null;checkingWinner=false;
            connectedPath=null;pendingBranch=null;desiredPath=null;
            openingRoute=null;confirmedLine=lastDelivered=null;openingOptions.Clear();
            undoneReadyWork=0;menuSuffixes.Clear();menuCombinations.Clear();
            foreach(var p in positions)
            {
                // These receipts describe the actual battle tape, not the
                // retired search tree. They are still valid at this root.
                p.Counters.Clear();
                p.Continuations.Clear();p.Offer(null);
            }
        }
        Memory.Trees.Reset();
    }

    private void Prepare(Position goal)
    {
        if(goal.IncomingSteps!=null)return;
        int revision=System.Threading.Volatile.Read(ref tapeRevision);
        if(matchingRevision!=revision)
        {
            matching?.Dispose();matching=null;matchingFailed=false;waitingForIndex=matchedThrough=0;matchingRevision=revision;
        }
        matching??=MatchPositions().GetEnumerator();
        long begin=System.Diagnostics.Stopwatch.GetTimestamp();
        while(goal.IncomingSteps==null && !matchingFailed)
        {
            if(!matching.MoveNext()){matchingFailed=true;break;}
            if(waitingForIndex!=0 || goal.ActionCount<=At(matchedThrough)?.ActionCount)break;
            if(System.Diagnostics.Stopwatch.GetElapsedTime(begin).TotalMilliseconds>=3)break;
        }
    }

    internal void Append(TapeGroup group)
    {
        lock(positions)
        {
            var actual=group.Actions;
            if(actual.Any(action=>action.Kind=="undo"))
            {
                // A cancelled readiness flag is not a move in the search tree.
                // Replay the remaining inputs from the retained ancestor and
                // require them to reproduce the new observed board.
                var undone=actual.Where(action=>action.Kind=="undo").Select(a=>(a.Seat,a.ReadyRound)).ToHashSet();
                int from=positions.FindIndex(p=>p.Incoming?.Actions.Any(a=>a.Kind=="end" && undone.Contains((a.Seat,a.ReadyRound)))==true);
                var remaining=new List<TapeAction>();
                var inputs=from<0?actual.AsEnumerable():positions.Skip(from).SelectMany(p=>p.Incoming!.Actions).Concat(actual);
                foreach(var input in inputs)
                {
                    if(input.Kind!="undo"){remaining.Add(input);continue;}
                    int end=remaining.FindLastIndex(a=>a.Kind=="end" && a.Seat==input.Seat && a.ReadyRound==input.ReadyRound);
                    if(end>=0)remaining.RemoveAt(end);
                }
                if(from>=1)
                {
                    for(int i=from;i<positions.Count;i++)
                        if(positions[i].Connected)foreach(var counter in positions[i].Counters)undoneReadyWork+=counter.Total;
                    positions.RemoveRange(from,positions.Count-from);
                    correctedPrefixes=correctedPrefixes.Where(p=>p.Steps.Length<=positions[^1].ActionCount).ToArray();
                    System.Threading.Interlocked.Increment(ref tapeRevision);
                }
                if(remaining.Count==0 && positions[^1].Witness==group.Witness)return;
                group=group with {Actions=remaining.ToArray()};
            }
            var next=new Position(group,group.Witness,positions[^1].ActionCount+group.Actions.Length);
            foreach(var candidate in positions[^1].Continuations)
            {
                int used=AdvancePrefix(group,candidate.Route,candidate.Used);
                if(used>=0 && used<candidate.Route.Steps.Length)next.Continuations.Add(new(candidate.Route,used));
            }
            positions.Add(next);
            pendingBranch=null;connectedPath=null;desiredPath=null;
            foreach(var action in actual)if(action.Kind=="potion"){spentPotions.Add(new(action.Seat,action.Id));potions[action.Seat]=potions.GetValueOrDefault(action.Seat)+1;}
        }
    }
    internal Position? At(int i){lock(positions)return i<positions.Count?positions[i]:null;}
    internal Position? Current(string witness){lock(positions)return positions[^1].Witness==witness?positions[^1]:null;}
    private IEnumerable<bool> MatchPositions(KernelSession? resume=null,int first=1,PathBuilder? restored=null)
    {
        var state=resume??Opening;
        var path=resume==null?new PathBuilder(Opening):restored;
        void Append(KernelSession after,KernelTeamSearch.Action input)=>path?.Append(after,input);
        for(int index=first;;index++)
        {
            if(At(index) is not {Incoming:{} group} next)yield break;
            int parent=index-1;
            KernelSession? match=null;
            TreeStep[]? steps=null;
            string? reason=null;
            foreach(var tick in MatchGroup(state,group,(after,recorded)=>{match=after;steps=recorded.ToArray();},why=>reason=why,next,Append,path?.PriorCards))
                yield return tick;
            if(!ReferenceEquals(At(index),next))yield break;
            if(match==null || steps==null)
            {
                Failure($"Tape group {index}: {reason}");
                // A sequence of intermediate boards may all precede settlement.
                // Keep every input in order. Only an exact endpoint can be connected.
                int attempts=0;
                var combined=group;
                for(int span=2;;span++)
                {
                    int endpoint=index+span-1;
                    waitingForIndex=endpoint;
                    while(At(endpoint)==null)yield return true;
                    waitingForIndex=0;
                    if(At(endpoint) is not {Incoming:{} following} later)yield break;
                    if(span>2 && (span>8 || combined.Actions.Length+following.Actions.Length>32))
                    {
                        Failure($"Tape group {index}: no matching endpoint through {endpoint-1}");
                        yield break;
                    }
                    combined=following with {Actions=combined.Actions.Concat(following.Actions).ToArray()};
                    foreach(var tick in MatchGroup(state,combined,(after,recorded)=>{match=after;steps=recorded.ToArray();},why=>reason=why,later,Append,path?.PriorCards))
                    {
                        if(++attempts>4096){Failure($"Tape group {index}: combined replay budget exceeded");yield break;}
                        yield return tick;
                    }
                    if(!ReferenceEquals(At(endpoint),later))yield break;
                    if(match==null || steps==null)
                    {
                        Failure($"Tape groups {index}-{endpoint}: {reason}");
                        continue;
                    }
                    index=endpoint;
                    next=later;
                    break;
                }
            }
            state=match;
            if(path!=null && !path.Advance(steps,state))path=null;
            if(auditTree)RouteTrace.Write("tree_cursor",new {index,path=path!=null,observed=next.Observed?.TryGetTarget(out _)==true});
            if(!Attach(parent,index,next,state,steps,path))yield break;
            matchedThrough=index;
            yield return true;
        }
    }

    // A capture is independent of both search engines. Only use a snapshot
    // from this attempt, after exhausting exact legal replays of the input.
    internal void ObserveLive(Position? position,KernelSession state,KernelSession searchRoot)
    {
        if(position!=null)lock(positions)
        {
            position.Observed=new(state);
            // A confirmed round forecast keeps its own cumulative counters.
            // Corrections must still use the independent live capture.
            position.SearchRoot=ReferenceEquals(state,searchRoot)?position.Observed:new(searchRoot);
            if(position.Incoming!=null && position.IncomingSteps==null && ReferenceEquals(positions[^1],position))
                desiredPath=position;
        }
        Observe(position,state);
    }

    internal sealed record Correction(int Count,string Before,string After,KernelSession Snapshot,string Predicted);
    private bool TryCorrect(Position point,TapeGroup group,KernelSession predicted,string hash,out KernelSession corrected)
    {
        corrected=predicted;
        if(point.Observed is not {} capture || !capture.TryGetTarget(out var observed) || group.ObservedBoard==null ||
            point.Witness!=group.Witness || predicted.HasTerminal || group.Actions.Length==0)return false;
        if(observed.HasTerminal || observed.TurnNumber!=predicted.TurnNumber ||
            !observed.Party.SequenceEqual(predicted.Party) ||
            observed.Party.Any(p=>observed.MaxHp(p.Creature)!=predicted.MaxHp(p.Creature)) ||
            SlCache.BoardText(observed)!=group.ObservedBoard)return false;
        var snapshot=observed.ForkForReplay();
        if(SlCache.Witness(snapshot)!=group.Witness)return false;
        lock(positions)
        {
            if(!positions.Contains(point))return false;
            point.Repair=new(point.ActionCount,hash,group.Witness,snapshot,predicted.PartyStateText());
        }
        corrected=snapshot.ForkForReplay();
        RouteTrace.Write("opening_step_corrected",new {step=point.ActionCount,turn=observed.TurnNumber,
            difference=SlCache.Difference(group,predicted,hash)});
        return true;
    }

    private Correction[] Corrections(Position end)
    {
        lock(positions)return positions.Take(positions.IndexOf(end)+1)
            .Select(p=>p.Repair).OfType<Correction>().ToArray();
    }

    private static bool ApplyCorrection(Correction[] repairs,int count,ref KernelSession child)
    {
        foreach(var repair in repairs)
        {
            if(repair.Count!=count)continue;
            var actual=SlCache.Witness(child);
            if(actual==repair.After)continue;
            if(actual!=repair.Before)return false;
            child=repair.Snapshot.ForkForReplay();
            if(SlCache.Witness(child)!=repair.After)return false;
        }
        return true;
    }

    private void Observe(Position? position,KernelSession state)
    {
        if(position==null)return;
        position.PastRevives=DeathSaves.Read(state);
        position.PastMaxHpLoss=Opening.Party.Sum(p=>Math.Max(0,Opening.MaxHp(p.Creature)-state.MaxHp(p.Creature)));
    }

    // A failed intermediate witness must not permanently disconnect all later
    // positions. Replay only the recorded inputs across the gap, then require
    // an exact match at the requested endpoint. Never trust a partial prefix.
    private IEnumerable<bool> RecoverEndpoint(Position goal)
    {
        TapeGroup combined;
        Position anchor;
        int target,from,revision;
        lock(positions)
        {
            revision=tapeRevision;
            target=positions.IndexOf(goal);
            if(target<=0 || goal.IncomingSteps!=null)yield break;
            from=target-1;
            while(from>0 && positions[from].IncomingSteps==null)from--;
            anchor=positions[from];
            if(target-from>64 || goal.ActionCount-anchor.ActionCount>64)yield break;
            combined=goal.Incoming! with {Actions=positions.GetRange(from+1,target-from)
                .SelectMany(p=>p.Incoming!.Actions).ToArray()};
        }
        var prefix=Prefix(anchor);
        if(prefix==null)yield break;
        var state=Opening.ForkForReplay();
        var repairs=Corrections(anchor);
        PathBuilder? restored=repairs.Length==0?new PathBuilder(Opening):null;
        int count=0;
        foreach(var step in prefix)
        {
            var child=state.ForkForReplay();
            TreeStep? recipe=step;
            if(!ActionFrontier.ReplayRecorded(state,ref child,null,ref recipe,out var input,out _) || !ApplyCorrection(repairs,++count,ref child))yield break;
            if(input==null)restored=null;
            else restored?.Append(child,input);
            state=child;
            yield return true;
        }
        TreeStep[]? steps=null;
        KernelSession? endpoint=null;
        int work=0;
        if(prefix.Length>0 && restored!=null && !restored.Advance(prefix,state))restored=null;
        foreach(var tick in MatchGroup(state,combined,(after,path)=>{endpoint=after;steps=path.ToArray();},observed:goal,
            connected:(after,input)=>restored?.Append(after,input),originals:restored?.PriorCards))
        {
            if(++work>4096)yield break;
            yield return tick;
        }
        if(steps==null || endpoint==null)yield break;
        if(restored!=null && !restored.Advance(steps,endpoint))restored=null;
        if(revision!=System.Threading.Volatile.Read(ref tapeRevision) || !Attach(from,target,goal,endpoint,steps,restored))yield break;
        lock(positions)
        {
            if(revision!=tapeRevision || !ReferenceEquals(At(target),goal))yield break;
            if(target>matchedThrough)
            {
                matching?.Dispose();
                matching=MatchPositions(endpoint,target+1,restored).GetEnumerator();
                matchingFailed=false;
                matchingRevision=revision;
                matchedThrough=target;
                waitingForIndex=0;
            }
        }
    }

    internal IEnumerable<bool> PromoteLive(Position position,SeedRoute seed)
    {
        while(position.Incoming!=null && position.IncomingSteps==null)
        {
            lock(positions)
            {
                int target=positions.IndexOf(position);
                if(target<0)yield break;
                if(matchingRevision==tapeRevision &&
                    (matchingFailed || matchedThrough>=target || waitingForIndex>target))break;
            }
            Prepare(position);
            yield return true;
        }
        if(position.Incoming!=null && position.IncomingSteps==null && seed.Won)
        {
            // A console edit or simulation mismatch can leave a valid live board
            // with no replayable prefix. Retry only when the evidence changes.
            (int Revision,int Through,int Count) stamp;
            lock(positions)stamp=(tapeRevision,matchedThrough,positions.Count);
            if(position.FailedRecovery==stamp)yield break;
            foreach(var tick in RecoverEndpoint(position))yield return tick;
            if(position.IncomingSteps==null)
            {
                position.FailedRecovery=stamp;
                yield break;
            }
        }
        TreeStep[]? prefix;
        int promotionRevision;
        lock(positions)
        {
            promotionRevision=tapeRevision;
            prefix=Prefix(position);
        }
        if(prefix==null)yield break;
        InteractiveSearch.Line? direct=null;
        PathSnapshot? anchor=null;
        lock(positions)
        {
            if(connectedPath is {} cursor && ReferenceEquals(cursor.Node,position) && cursor.Actions.Length==prefix.Length)
                anchor=cursor;
            if(connectedPath is {} path && ReferenceEquals(path.Node,position) &&
                pendingBranch is {} branch && ReferenceEquals(branch.Seed,seed) && ReferenceEquals(path.Root,branch.Root))
                direct=ReturnWin(path,branch.Line);
            if(direct!=null && !auditTree)PublishLine(direct);
        }
        if(direct!=null && !auditTree)yield break;
        if(auditTree && direct!=null)anchor=null;
        var state=(anchor?.State??Opening).ForkForReplay();
        var repairs=Corrections(position);
        var events=anchor==null?new RouteDeaths(state):new RouteDeaths(anchor.Events);
        var risks=new HashSet<string>(anchor?.Risks??[]);
        var actions=new List<KernelTeamSearch.Action>();var recipes=new List<TreeStep?>();
        var trail=new List<KernelPlanningState>();int[]? firstHp=null;
        if(anchor!=null)
        {
            actions.AddRange(anchor.Actions);recipes.AddRange(anchor.Recipes);trail.AddRange(anchor.Trail);
            if(state.TurnNumber!=Opening.TurnNumber)firstHp=events.Rounds()[0].EndHp;
            if(RouteTrace.Detailed)RouteTrace.Write("tree_resume",new {prefix=prefix.Length,suffix=seed.Steps.Length});
        }
        for(int i=actions.Count;i<prefix.Length+seed.Steps.Length;i++)
        {
            if(state.HasTerminal){Failure($"Turn {state.TurnNumber}, step {i+1}: combat ended before the recorded route.");yield break;}
            if(i==prefix.Length && SlCache.Witness(state)!=position.Witness)
            {
                var difference=position.Incoming is {} group
                    ?SlCache.Difference(group,state,SlCache.Witness(state))
                    :$"replayed board {SlCache.Witness(state)}, expected {position.Witness}";
                Failure($"Turn {state.TurnNumber}, step {i+1}: {difference}.");
                yield break;
            }
            var saved=i>=prefix.Length?seed.Steps[i-prefix.Length]:null;
            var recipe=i<prefix.Length?prefix[i]:saved!.Recipe;
            KernelTeamSearch.Action? actual=null;
            // MatchPositions verified each receipt from a fresh replay fork.
            var child=state.ForkForReplay();
            if(recipe!=null && saved!=null)recipe=ActionFrontier.RebindEquivalent(child,recipe,saved.Occurrence);
            var input=recipe==null?saved!.Bind(child):null;
            bool ok=ActionFrontier.ReplayRecorded(state,ref child,input,ref recipe,out actual,out var reason);
            var transition=child;
            if(ok && i<prefix.Length && !ApplyCorrection(repairs,i+1,ref child))yield break;
            ReplayCoverage.Collect(child,risks);
            state=child;
            if(!ok){Failure($"Turn {state.TurnNumber}, step {i+1} ({saved?.Id??recipe?.Move.Key}): {reason}");yield break;}
            actions.Add(actual!);recipes.Add(recipe);events.Observe(state,i,actual,ReferenceEquals(state,transition)?null:transition);
            trail.Add(state.PlanningState(Opening.Party.Select(player=>player.NetId)));
            if(firstHp==null && (state.HasTerminal || state.TurnNumber!=Opening.TurnNumber))
                firstHp=Opening.Party.Select(p=>state.Hp(p.Creature)).ToArray();
            yield return true;
        }
        if(promotionRevision!=System.Threading.Volatile.Read(ref tapeRevision) ||
            seed.Steps.Length==0 && SlCache.Witness(state)!=position.Witness)yield break;
        var bottles=Opening.Party.Sum(state.HeldPotionCount);
        var hp=Opening.Party.Select(p=>state.Hp(p.Creature)).ToArray();
        if(!state.HasTerminal || state.HasWon!=seed.Won || state.TurnNumber!=seed.Turn || !hp.SequenceEqual(seed.Hp) ||
            bottles!=seed.Bottles || state.RemainingOpposition()!=(seed.EnemyCount,seed.EnemyHp))
        {
            Failure($"End after {actions.Count} steps: turn {state.TurnNumber}/{seed.Turn}, win {state.HasWon}/{seed.Won}, HP {string.Join(",",hp)}/{string.Join(",",seed.Hp)}, bottles {bottles}/{seed.Bottles}, enemies {state.RemainingOpposition()}/({seed.EnemyCount},{seed.EnemyHp}).");
            yield break;
        }
        var ending=DeathSaves.WithInventory(TerminalRecord.Capture(state,Opening.Party,true,""),Opening,state);
        var rounds=events.Rounds();
        // The native cumulative counters restart on every live capture.
        if(repairs.Length>0)
            ending=GoalResult.Tag(ending with {
                ConsumablePreservationPremium=hp.Sum()-Opening.Party.Sum(p=>Opening.Hp(p.Creature))+rounds.Sum(r=>r.Loss.Sum()),
                RoundsSurvived=rounds.Length-1,ResourcesConsumed=rounds.Sum(r=>r.Potions?.Sum()??0)},GoalResult.For(ending));

        lock(positions)
        {
            if(promotionRevision!=tapeRevision)yield break;
            RouteTrace.Write("opening_promotion_verified",new {root=RouteTrace.RootId(Opening),
                steps=actions.Count,round=state.TurnNumber,loss=rounds.Sum(r=>r.Loss.Sum()),correctedThrough=repairs.LastOrDefault()?.Count??0});
            var replayed=new InteractiveSearch.Line(actions.ToArray(),trail.ToArray(),ending,state.TurnNumber,
                ending.PostCombatHp.ToArray(),ending.RemainingEnemies,ending.RemainingEnemyHp,bottles,ReplayCoverage.RouteDetails(risks.ToArray(),actions),0,
                ConnectedWork,0,firstHp,recipes.ToArray(),Kills:events.Freeze(),Rounds:rounds,Formations:events.Formations())
                {CorrectedThrough=repairs.LastOrDefault()?.Count??0};
            if(direct!=null)AuditReturn(direct,replayed);
            PublishLine(replayed);
        }
    }
}
