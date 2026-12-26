using System.Text.Json;
using Move=OriginalSearch.Move;
using Edge=OriginalSearch.Edge;

// Each decision starts from a live checkpoint. Only detached branches survive a real action.
sealed class FightPlanner
{
    public sealed class Limit : Exception {}
    sealed class Obsolete : Exception {}
    [ThreadStatic] static Action heartbeat;
    public static void Poll()
    {
        while(!Preview.Enabled()&&!Preview.Stale()){
            heartbeat?.Invoke();
            Thread.Sleep(50);
        }
        heartbeat?.Invoke();
        if(Preview.Stale()) throw new Obsolete();
    }

    record Step(string Before,string State, Edge Edge, object Display,int Loss,int End,int Foe);
    // Detached values only. The worker processes one fight at a time.
    [ThreadStatic] static string savedStamp;
    [ThreadStatic] static Dictionary<string,Edge[]> saved;
    readonly Dictionary<string,DecisionTree.Value> firstCosts=new();
    List<Step> retained=[];
    static object Describe(Edge e)=>new {e.Action,picks=e.Picks.Select(p=>new {p.Seat,p.Slots})};
    static object Difference(Step predicted,string stamp,string fields){
        var left=JsonSerializer.Deserialize<Dictionary<string,string>>(predicted.State);
        var right=JsonSerializer.Deserialize<Dictionary<string,string>>(fields);
        var changes=left.Keys.Union(right.Keys).Where(k=>left.GetValueOrDefault(k)!=right.GetValueOrDefault(k)).ToArray();
        string a=predicted.Before[..^(predicted.State.Length+1)],b=stamp[..^(fields.Length+1)];
        int n=0;
        while(n<a.Length&&n<b.Length&&a[n]==b[n])n++;
        string Window(string x)=>x[Math.Max(0,n-38)..Math.Min(x.Length,n+70)];
        static string Clip(string s)=>s?.Length>120?s[..120]:s;
        return new {count=changes.Length,fields=changes.Take(8).Select(k=>new {key=k,expected=Clip(left.GetValueOrDefault(k)),actual=Clip(right.GetValueOrDefault(k))}),
            view=a==b?null:new {offset=n,expected=Window(a),actual=Window(b)}};
    }
    // Retain continuations for both orders, including a manually selected bottle set.
    readonly List<List<Step>> continuations=new();
    // Potion alternatives are a display frontier. A client may still be
    // executing an earlier recommendation with exactly the same potion cost.
    // Keep only the latest distinct successor positions for this decision.
    readonly List<List<Step>> issued=new();
    void RememberIssued(List<Step> path){
        if(path.Count<2||path[^1].End!=1)return;
        issued.RemoveAll(p=>p[1].Before==path[1].Before);
        if(issued.Count>=8)issued.RemoveAt(0);
        issued.Add(path);
    }
    DecisionTree tree=new();
    DecisionTree constrained;
    bool serialPrefix=true;
    // The regular continuation check consumes the final edge and checks its stamp.
    public void ConsumeGroup(int count)=>SkipPrefix(count-1);
    void SkipPrefix(int count){
        retained=retained.Skip(count).ToList();
        for(int i=0;i<continuations.Count;i++)continuations[i]=continuations[i].Skip(count).ToList();
        for(int i=0;i<issued.Count;i++)issued[i]=issued[i].Skip(count).ToList();
        issued.RemoveAll(p=>p.Count<2);
    }
    public void Interleaved(){
        if(serialPrefix&&actual.Count==0)opening.Inherit(tree);
        tree=new();constrained=null;retained.Clear();continuations.Clear();issued.Clear();
        serialPrefix=false;
    }
    readonly DecisionTree opening=new();
    readonly List<Edge> actual=[];
    BoardCheckpoint start;
    string startStamp,startFields,startPayload;
    int startLoss,startItems;
    int[] initialSpent,initialUsed;
    List<Step> openingBest=[];
    public void Advance(Move action,BranchSelector.Pick[] picks,string after){
        if(serialPrefix&&actual.Count==0)opening.Inherit(tree);
        if(constrained?.Root.Children?.Any(n=>n.Matches(action,picks,after))==true)
            tree=constrained;
        constrained=null;
        tree.Advance(action,picks,after,actual.Count==0);
        actual.Add(new Edge(action,picks,after,0));
    }
    long liveTrials;
    int spent,used;
    int[] partySpent,partyUsed;
    public void Record(int[] losses,int seat,bool potion){
        partySpent??=new int[losses.Length];partyUsed??=new int[losses.Length];
        for(int i=0;i<losses.Length;i++)partySpent[i]+=losses[i];
        spent+=losses.Sum();
        if(potion){used++;partyUsed[seat]++;}
    }

    internal static (int Damage,int[] Losses) Measure(IEnumerable<object> entries,object[] bodies,
        int[] oldHp,int[] remaining,Func<object,string,object> get){
        int damage=0;
        var losses=new int[bodies.Length];
        foreach(var hit in entries.Where(h=>h.GetType().Name=="DamageReceivedEntry")){
            var receiver=get(hit,"Receiver");
            var result=get(hit,"Result");
            int n=(int)get(result,"UnblockedDamage");
            if(get(receiver,"Side").ToString()=="Enemy")damage+=n+(int)get(result,"BlockedDamage");
            else for(int i=0;i<bodies.Length;i++)if(ReferenceEquals(receiver,bodies[i]))losses[i]+=n;
        }
        for(int i=0;i<bodies.Length;i++)losses[i]=Math.Max(losses[i],oldHp[i]-remaining[i]);
        return (damage,losses);
    }

    public void Run(int index,BranchSelector selector,Func<BoardCheckpoint> save,Func<string> view,
        Action<Move> play,Func<Move[]> legal,Func<int> end,Func<int> round,
        Func<SortedDictionary<string,string>> read,Func<int[]> health,Func<int> foe,Func<int,int> energy,
        Func<int> block,Func<Move,object> source,Func<int,object> target,Func<object[]> history,
        object[] bodies,Func<object,string,object> get,Move selectedAction=null)
    {
        if(selectedAction!=null && (Preview.Stale() ||
           retained.Count>0 && retained[0].Edge.Action==selectedAction && retained[0].Edge.Picks.Length==0))return;

        string Fields()=>JsonSerializer.Serialize(read());
        string Stamp()=>view()+"|"+Fields();
        var fields=Fields();
        var before=view()+"|"+fields;
        var root=save();
        if(index==0){
            start=root;startStamp=before;startFields=fields;startLoss=spent;startItems=used;
            initialSpent=partySpent.ToArray();initialUsed=partyUsed.ToArray();
        }
        if(Preview.Stale()){if(selectedAction==null)SkipPrefix(1);return;}
        var live=selector.Live;
        selector.Live=null;
        int style=0;
        var search=new OriginalSearch{Selector=selector,View=view,Execute=play,MenuSample=3,
            Rank=()=>1000000*end()-foe()*3+health().Sum()*12+Math.Min(30,block())*style};
        void Restore(BoardCheckpoint cp,string signature){
            cp.Restore();
            var diff=cp.Diff(useGenerated:false);
            if(diff.Count!=0||signature!=Stamp())throw new Exception("board changed "+string.Join("; ",diff.Take(3)));
        }
        void Reset()=>Restore(root,before);
        void Opening()=>Restore(start,startStamp);
        bool restoring=true;
        void CheckReplay(){
            if(!restoring)Poll();
            else if(Preview.Stale())throw new Obsolete();
        }
        Step Follow(Edge edge)=>Replay(edge,false);
        Step Replay(Edge edge,bool swapped){
            CheckReplay();
            var position=Fields();
            var stamp=view()+"|"+position;
            var a=edge.Action;
            var item=source(a);
            var id=item==null?"":get(get(item,"Id"),"Entry").ToString();
            int up=a.Slot<0?0:(int)get(item,"CurrentUpgradeLevel");
            var body=target(a.Target);
            var targetId=body==null?null:get(body,"CombatId");
            int start=history().Length, turn=round();
            var oldHp=health();
            selector.Begin(edge.Picks);
            play(a);
            if(swapped)edge=edge with {After=view()};
            if(selector.Used!=edge.Picks.Length||view()!=edge.After)throw new Exception("route replay drift "+a.Name);
            var remaining=health();
            var (damage,losses)=Measure(history().Skip(start),bodies,oldHp,remaining,get);
            int loss=losses.Sum();
            var display=new {seat=a.Seat,slot=a.Slot,id,up,targetId,damage,hp=remaining[a.Seat],remaining,losses,loss,foe=foe(),energy=energy(a.Seat),turn,choosers=edge.Picks.Select(p=>p.Seat).ToArray(),picks=selector.Captured.ToArray()};
            return new(stamp,position,edge,display,loss,end(),foe());
        }
        static DecisionTree.Value Score(List<Step> path,int start=0){
            var last=path[^1];
            int loss=0,potions=0;
            for(int i=start;i<path.Count;i++){
                loss+=path[i].Loss;
                if(path[i].Edge.Action.Slot<=-3)potions++;
            }
            return new(last.End,last.End==1?0:last.Foe,loss,potions,path.Count-start);
        }
        var origin=tree.Root;
        long inherited=origin.Work;
        DecisionTree.Node running=null;
        long Work(DecisionTree.Node root)=>root.Work+(ReferenceEquals(root,running)?search.Trials:0);
        long nextSample=0;
        void Report(bool finished=false){
            if(Preview.Progress==null)return;
            long now=Environment.TickCount64;
            if(!finished && now<nextSample)return;
            nextSample=now+200;
            Preview.Metrics?.Invoke(tree.Bytes+(index==0?0:opening.Bytes),
                liveTrials+(ReferenceEquals(running,origin)?search.Trials:0));
            Preview.Progress(index,Work(index==0?origin:opening.Root),Work(origin),finished);
        }
        bool previous=retained.Count>1&&retained[1].Before==before;
        if(Preview.Trace!=null && index>0 && selectedAction==null){
            Preview.Trace("route-step "+JsonSerializer.Serialize(new {index,round=round(),spent,previous,
                actual=actual.Count==0?null:Describe(actual[^1]),
                expected=retained.Count==0?null:Describe(retained[0].Edge),
                prior=retained.Count==0?(int?)null:spent+Score(retained,1).Loss,
                diff=previous||retained.Count<2?null:Difference(retained[1],before,fields)}));
        }
        List<Step> best=[];
        string payload=null;
        long update=0;
        List<Step> lastSent=null;
        void Publish(bool force=false){
            if(payload==null||Preview.Stale()||!force&&Environment.TickCount64<update)return;
            if(!ReferenceEquals(lastSent,best)){
                RememberIssued(best);
                lastSent=best;
            }
            if(force&&Preview.Trace!=null)Preview.Trace($"route-send {index} loss={spent+Score(best).Loss} outcome={best[^1].End} head={JsonSerializer.Serialize(Describe(best[0].Edge))}");
            Preview.Suggest(index,fields,payload,origin.Work);
            update=Environment.TickCount64+250;
        }
        long openingUpdate=0;
        void PublishOpening(bool force=false){
            if(startPayload==null||Preview.Stale()||!force&&Environment.TickCount64<openingUpdate)return;
            Preview.Suggest(-1,startFields,startPayload,opening.Root.Work);
            openingUpdate=Environment.TickCount64+250;
        }
        List<Step> Verify(List<Step> path){
            var verified=new List<Step>();
            foreach(var s in path){
                var next=Follow(s.Edge);
                if(next.Before!=s.Before||next.End!=s.End||JsonSerializer.Serialize(next.Display)!=JsonSerializer.Serialize(s.Display))
                    throw new Exception("round replay mismatch "+s.Edge.Action.Name);
                verified.Add(next);
            }
            return verified;
        }
        var costs=index==0?firstCosts:new Dictionary<string,DecisionTree.Value>();
        static string Key(List<Step> line)=>string.Join("/",line.Select(s=>s.Edge.Action)
            .Where(a=>a.Slot<=-3).Select(a=>$"{a.Seat}:{a.Name}").Order(StringComparer.Ordinal));
        bool Wanted(List<Step> line,bool first){
            if(Preview.Alternative==null||line.Count==0||line[^1].End!=1)return false;
            var table=first?firstCosts:costs;
            var score=Score(line);
            if(table.TryGetValue(Key(line),out var old))return score.CompareTo(old)<0;
            return !table.Values.Any(v=>v.Potions<score.Potions&&v.Loss<=score.Loss);
        }
        void Remember(List<Step> path,bool first,string json){
            if(!Wanted(path,first))return;
            var table=first?firstCosts:costs;
            var score=Score(path);
            string key=Key(path);
            foreach(var k in table.Where(p=>p.Value.Potions>score.Potions&&p.Value.Loss>=score.Loss).Select(p=>p.Key).ToArray()){
                table.Remove(k);
                if(first||index==0)saved.Remove(k);
            }
            table[key]=score;
            if(first||index==0)saved[key]=path.Select(s=>s.Edge).ToArray();
            Preview.Alternative(first?-1:index,first?startFields:fields,json);
        }
        void AcceptOpening(List<Step> path){

            var json=JsonSerializer.Serialize(new {
                outcome=path[^1].End,spent=startLoss,used=startItems,partySpent=initialSpent,partyUsed=initialUsed,moves=path.Select(s=>s.Display)
            });
            Remember(path,true,json);
            if(openingBest.Count>0&&Score(path).CompareTo(Score(openingBest))>=0)return;
            openingBest=path;startPayload=json;
            PublishOpening(true);
        }
        // Only relax one barrier at the current frontier. A later pair will
        // be tested once it becomes the frontier, so swaps cannot compound.
        bool Exchange(List<Step> path){
            if(path.Count<3||path[^1].End!=1||Preview.Flexible?.Invoke()!=true)return false;
            var a=path[0].Edge;var b=path[1].Edge;
            if(a.Action.Seat==b.Action.Seat||a.Action.Slot<0||b.Action.Slot<0||
                a.Picks.Length!=0||b.Picks.Length!=0||!legal().Contains(b.Action))return false;
            try{
                var x=Replay(b,true);
                if(x.End!=0||!legal().Contains(a.Action))return false;
                var y=Replay(a,true);
                if(Stamp()!=path[2].Before)return false;
                static bool Same(Step left,Step right){
                    if(left.Loss!=right.Loss)return false;
                    var l=JsonSerializer.SerializeToElement(left.Display);
                    var r=JsonSerializer.SerializeToElement(right.Display);
                    foreach(var key in new[]{"turn","id","up","damage","energy","losses","targetId"})
                        if(l.GetProperty(key).GetRawText()!=r.GetProperty(key).GetRawText())return false;
                    return true;
                }
                if(!Same(x,path[1])||!Same(y,path[0]))return false;
                var tail=Verify(path.GetRange(2,path.Count-2));
                continuations.Add([x,y,..tail]);
                return true;
            }catch(Exception ex) when(ex is not Obsolete and not OutOfMemoryException){return false;}
            finally{Reset();}
        }
        void Offer(List<Step> path,bool promote=true,[System.Runtime.CompilerServices.CallerArgumentExpression("path")]string sourcePath=null){
            if(path.Count==0)return;
            bool improve=best.Count==0||Score(path).CompareTo(Score(best))<0;
            if(restoring&&Preview.Trace!=null)Preview.Trace($"route-option {index} source={sourcePath} loss={spent+Score(path).Loss} outcome={path[^1].End} improve={improve}");
            if(!improve&&!Wanted(path,false))return;
            Reset();
            var verified=Verify(path);
            Reset();
            CheckReplay();
            if(index>0&&promote&&serialPrefix){
                var score=Score(verified);
                var candidate=score with {Loss=score.Loss+spent-startLoss,Potions=score.Potions+used-startItems,
                    Length=score.Length+actual.Count};
                if(openingBest.Count==0||candidate.CompareTo(Score(openingBest))<0){
                    try{
                        Opening();
                        var prefix=actual.Select(Follow).ToList();
                        if(Stamp()==before){
                            prefix.AddRange(Verify(verified));
                            if(Score(prefix)==candidate){
                                opening.Root.Record(candidate,null);
                                AcceptOpening(prefix);
                            }
                        }
                    }finally{Reset();}
                }
            }
            // A detached suffix can survive even if the tree has no matching
            // child. Only its verified remaining actions survive in that case.
            origin.RetainPath(verified.Count);
            if(verified[^1].End==1){
                var key=Key(verified);
                var value=Score(verified);
                continuations.RemoveAll(p=>Key(p)==key||Score(p).Potions>value.Potions&&Score(p).Loss>=value.Loss);
            }
            bool freePair=Exchange(verified);
            if(verified[^1].End==1){
                continuations.Add(verified);
            }
            var json=JsonSerializer.Serialize(new {
                freePair,outcome=verified[^1].End,spent,used,partySpent,partyUsed,inherited,previous,
                expected=verified.Count>1?verified[1].State:null,menus=verified[0].Edge.Picks,branchCached=origin.Best!=null,moves=verified.Select(s=>s.Display)
            });
            Remember(verified,false,json);
            if(!improve)return;
            best=retained=verified;
            payload=json;
            if(index==0){openingBest=best;startPayload=payload;}
            if(!restoring)Publish(true);
        }
        // Identical copies can have different instance IDs. Never reuse the old
        // score across a stamp change. Try the tail as a new sequence of legal
        // moves, then pass it through the same verification as a fresh rollout.
        void RecheckTail(List<Step> prior,int consumed){
            if(consumed<1||prior.Count<=consumed||prior[^1].End!=1||
               prior[consumed].Before==before||actual.Count==0)return;
            var last=actual[^1].Action;
            // The other player's recommendation can change while our action
            // is in transit. Try the newer order without repeating our move.
            int skip=consumed-1;
            if(prior[skip].Edge.Action.Seat!=last.Seat){
                if(last.Slot<0)return;
                while(skip<prior.Count&&prior[skip].Edge.Action.Seat!=last.Seat){
                    if(prior[skip].Edge.Action.Slot<0)return;
                    skip++;
                }
                if(skip>=prior.Count)return;
            }
            var played=prior[skip].Edge.Action;
            if(played.Name!=last.Name||played.Target!=last.Target)return;
            var line=new List<Step>();
            try{
                Reset();
                for(int i=consumed-1;i<prior.Count;i++){
                    if(i==skip)continue;
                    var edge=prior[i].Edge;
                    if(end()!=0||!legal().Contains(edge.Action))return;
                    line.Add(Replay(edge,true));
                }
            }catch(Exception ex) when(ex is not Obsolete and not OutOfMemoryException){
                Preview.Trace?.Invoke($"tail replay rejected step={index} at={line.Count} {ex.Message}");
                return;
            }finally{Reset();}
            if(line[^1].End!=1)return;
            Preview.Trace?.Invoke($"tail replay candidate step={index} advanced={skip-consumed+1} loss={spent+Score(line).Loss}");
            Offer(line);
        }
        void OfferSuffix(){
            if(index>0&&openingBest.Count>index&&openingBest[index].Before==before){
                var path=openingBest.Skip(index).ToList();
                if(origin.Visits==0)origin.Record(Score(path),null);
                Offer(path,false);
            }
        }
        var random=new Random(713+index);
        List<Step> Simulate(DecisionTree active){
                var parent=active.Root;
                int first=round();
                search.BeginRollout();
                running=parent;
                int beforeChild=0;
                var line=new List<Step>();
                var visited=new List<DecisionTree.Node>{parent};
                int inTurn=0;
                var node=parent;
                bool rollout=false;
                BoardCheckpoint scratch=null;
                int renewAt=0;
                style=parent.Visits%3==0?0:4;
                search.Rotation=parent.Visits;
                // Increase the horizon on repeated attempts if still lacking a win.
                var incumbent=active==tree||active==constrained?best:openingBest;
                bool won=incumbent.LastOrDefault()?.End==1;
                int bound=won&&parent.Visits%4!=0&&Score(incumbent).Potions==0?Score(incumbent).Loss:int.MaxValue;
                // Preserve full expansion and the first attempts. Later rollouts
                // alternate unrestricted play, no more bottles, and reserving
                // one player's stock. A skipped bottle remains a legal tree edge.
                int reserve=won&&Score(incumbent).Potions>0&&parent.Visits>=3
                    ?(parent.Visits%4) switch { 0=>-2,2=>(parent.Visits/4)%bodies.Length,_=>-1 }:-1;
                int accumulated=0;
                int scale=won?1:1+Math.Min(3,parent.Visits/4);
                search.TrialLimit=4096*scale;
                try{
                    while(end()==0&&round()-first<24*scale&&line.Count<144*scale){
                        Poll();
                        Edge next;
                        if(!rollout&&node.Children!=null&&!node.NeedsPage){
                            var selected=node.Select();
                            if(selected==null){node.Closed=true;break;}
                            next=selected.Edge;
                            visited.Add(selected);
                            node=selected;
                        }else{
                            // Rebuild periodically to release objects detached by previous moves.
                            if(scratch==null||line.Count>=renewAt||scratch.Count>24000){
                                scratch=save();
                                renewAt=line.Count+32;
                            }else scratch.Advance();
                            var cp=scratch;
                            var key=view();
                            bool explore=rollout&&parent.Visits>2&&random.Next(12)==0;
                            var edges=search.Expand(cp,key,selectedAction!=null&&line.Count==0 ? new[]{selectedAction} : legal().Where(a=>(inTurn<24*scale||a.Slot==-1)&&
                                (!rollout||a.Slot>=-2||reserve==-1||reserve>=0&&a.Seat!=reserve)),rollout&&!explore,
                                !rollout,rollout?null:node.Pending);
                            if(edges.Length==0&&search.More==null)throw new Exception("no legal continuation");
                            if(!rollout){
                                active.Expand(node,edges,search.More);
                                if(edges.Length==0)break;
                                node=node.Select();
                                visited.Add(node);
                                next=node.Edge;
                                beforeChild=search.Trials;
                                rollout=true;
                            }else{
                                next=explore?edges[random.Next(edges.Length)]:edges[0];
                            }
                        }
                        line.Add(Follow(next));
                        // Actual damage is cumulative even when healing later.
                        // A cheaper potion set cannot exist below zero bottles.
                        accumulated+=line[^1].Loss;
                        if(rollout&&accumulated>bound)break;
                        inTurn=next.Action.Slot==-1?0:inTurn+1;
                    }
                }catch(Limit){
                    // A budget cut deep in a rollout says nothing about the
                    // unexpanded tree node that led to it.
                    // Keep this branch eligible for a later, larger budget.
                }finally{
                    // A queued real move may interrupt a rollout between candidates.
                    DecisionTree.Credit(visited,search.Trials,beforeChild);
                    if(ReferenceEquals(active,tree))liveTrials+=search.Trials;
                    running=null;
                }
                if(line.Count==0){if(parent.Pending==null)parent.Closed=true;return line;}
                if(line.Count==visited.Count-1&&end()!=0)node.Closed=true;
                bool counted=false;
                for(int d=visited.Count-1;d>=0;d--){
                    int depth=d;
                    Edge[] Keep(){
                        var suffix=line.Skip(depth).Select(s=>s.Edge).ToArray();
                        // Suffix arrays share edge objects. Account for the entire path once.
                        if(!counted){active.Remember(line.Select(s=>s.Edge));counted=true;}
                        active.RememberReferences(suffix.Length);
                        return suffix;
                    }
                    visited[d].Record(Score(line,d),d>0&&line.Count>d?Keep:null);
                }
                return line;
        }
        try{
            if(selectedAction!=null){
                // Only the move is known at this point. Its answers and resulting
                // board must still be matched by Advance before committing a node.
                var children=origin.Children?.Where(n=>n.Edge.Action==selectedAction).ToArray()??[];
                if(children.Length>0 && children.All(n=>n.Edge.Picks.Length==0))return;
                void Consider(List<Step> line){
                    if(line.Count==0 || line[0].Before!=before || line[0].Edge.Action!=selectedAction ||
                       line[0].Edge.Picks.Length==0 || best.Count>0&&Score(line).CompareTo(Score(best))>=0)return;
                    best=line;
                }
                Consider(retained);
                foreach(var p in issued)Consider(p);
                foreach(var p in continuations)Consider(p);
                foreach(var child in children){
                    if(child.Best==null)continue;
                    Reset();
                    var path=new List<Step>{Follow(child.Edge)};
                    path.AddRange(child.Best.Select(Follow));
                    Consider(path);
                }
                Reset();
                bool cached=best.Count>0;
                long work=children.Sum(c=>c.Work);
                if(!cached){
                    if(!Preview.Enabled())return;
                    var edges=search.Expand(root,view(),[selectedAction],false,true);
                    work+=search.Trials;
                    liveTrials+=search.Trials;
                    if(edges.Length==0||edges.All(e=>e.Picks.Length==0))return;
                    constrained=new DecisionTree();
                    constrained.Expand(constrained.Root,edges,search.More);
                    // A valid answer can be shown while the suffix is being solved.
                    Consider([Follow(edges.MaxBy(e=>e.Rank))]);
                    Reset();
                }
                void SendChoice(){
                    if(best.Count==0||Preview.Stale())return;
                    var path=Verify(best);
                    Reset();
                    RememberIssued(path);
                    var json=JsonSerializer.Serialize(new {outcome=path[^1].End,partySpent,partyUsed,
                        menus=path[0].Edge.Picks,moves=path.Select(s=>s.Display)});
                    Preview.Trace?.Invoke($"choice-branch {index} cached={cached} steps={path.Count} work={work}");
                    Preview.Suggest(-index-2,fields,json,work);
                }
                SendChoice();
                if(!cached){
                    restoring=false;
                    while(!constrained.Root.Closed && !constrained.Full && Preview.Enabled()){
                        var prior=best;
                        var line=Simulate(constrained);
                        work+=search.Trials;
                        liveTrials+=search.Trials;
                        Reset();
                        if(line.Count>0 && (line[^1].End!=0&&best[^1].End==0 || Score(line).CompareTo(Score(best))<0))
                            best=line;
                        if(!ReferenceEquals(prior,best))SendChoice();
                        if(best[^1].End!=0||line.Count==0)break;
                    }
                }
                return;
            }
            // Matching a cached line is allowed while paused, new trials are not.
            // Establish the speed baseline only after inherited work is known.
            if(Preview.Stale())throw new Obsolete();
            var alternatives=continuations.Where(p=>p.Count>1&&p[1].Before==before&&!ReferenceEquals(p,retained)).ToArray();
            var earlier=issued.FindLast(p=>p[1].Before==before&&!ReferenceEquals(p,retained));
            issued.Clear();
            continuations.Clear();
            if(index==0){
                if(Preview.Restart||savedStamp!=before||saved==null){savedStamp=before;saved=new();}
                foreach(var entry in saved.ToArray()){
                    List<Step> path;
                    try{path=entry.Value.Select(Follow).ToList();}
                    catch(Exception ex) when(ex is not Obsolete and not OutOfMemoryException){
                        saved.Remove(entry.Key);continue;
                    }finally{Reset();}
                    if(path.Count>0&&path[^1].End==1)Offer(path);
                }
            }
            var latest=retained;
            if(previous){
                var suffix=retained.Skip(1).ToList();
                if(origin.Visits==0)origin.Record(Score(suffix),null);
                Offer(suffix);
            }else if(earlier==null){
                RecheckTail(retained,1);
                if(best.Count==0)retained.Clear();
            }
            if(earlier!=null){
                var issuedSuffix=earlier.Skip(1).ToList();
                if(origin.Visits==0)origin.Record(Score(issuedSuffix),null);
                Offer(issuedSuffix);
                if(latest.Count>1 && latest[^1].End==1 && Score(latest,1).Loss<Score(issuedSuffix).Loss)
                    RecheckTail(latest,1);
            }
            foreach(var alt in alternatives)Offer(alt.Skip(1).ToList());
            if(origin.Best is {Length:>0} branch&&!branch.SequenceEqual(best.Select(s=>s.Edge))){
                var line=new List<Step>();
                foreach(var edge in branch)line.Add(Follow(edge));
                Offer(line);
                Reset();
            }
            OfferSuffix();
            if(serialPrefix&&index>0&&openingBest.Count>index&&(best.Count==0||best[^1].End!=1||
                spent+Score(best).Loss>startLoss+Score(openingBest).Loss))
                if(latest.Count<2||latest[1].Before!=openingBest[index].Before||
                   Score(openingBest,index).CompareTo(Score(latest,1))<0)RecheckTail(openingBest,index);
            restoring=false;
            Publish(true);
            if(Preview.Progress!=null)heartbeat=()=>Report();
            double debt=0;
            while(true){
                Poll();
                long limit=Preview.Memory?.Invoke()??(64L<<20);
                long share=index==0||limit==long.MaxValue?limit:Math.Max(1,limit/2);
                tree.Configure(share);
                if(index>0)opening.Configure(share);
                bool Available(DecisionTree t){
                    if(t.Root.Closed)return false;
                    if(!t.Full)return true;
                    bool room=t.MakeRoom();
                    Preview.Trace?.Invoke($"capacity visits={t.Root.Visits} room={room}");
                    return room;
                }
                bool canLive=Available(tree);
                bool canOpen=index>0&&Available(opening);
                if(!canLive&&!canOpen){
                    Preview.Trace?.Invoke($"stopped visits={origin.Visits} full={tree.Full} closed={origin.Closed}");
                    break;
                }
                int percent=Preview.OpeningPercent();
                bool fromStart=canOpen&&(!canLive||best.Count>0&&(openingBest.Count==0||debt>0));
                long tick=System.Diagnostics.Stopwatch.GetTimestamp();
                if(fromStart){
                    Opening();
                    var line=Simulate(opening);
                    if(line.Count>0&&(openingBest.Count==0||Score(line).CompareTo(Score(openingBest))<0||Wanted(line,true))){
                        Opening();
                        var path=Verify(line);
                        Reset();
                        AcceptOpening(path);
                        OfferSuffix();
                    }
                    Reset();
                    PublishOpening();
                }else{
                    Reset();
                    var line=Simulate(tree);
                    Offer(line);
                    Publish();
                }
                double elapsed=System.Diagnostics.Stopwatch.GetElapsedTime(tick).TotalMilliseconds;
                debt+=elapsed*(fromStart?percent-100:percent);
            }
            Publish(true);
            if(index>0)PublishOpening(true);
        }catch(Obsolete){ /* Keep completed branches for the queued action. */ }
        finally{heartbeat=null;selector.Live=live;Reset();Report(true);}
    }
}
