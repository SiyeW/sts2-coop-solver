using System.Text.Json;
using System.Collections.Generic;

static class LiveTrace
{
    public static Func<string> Queue;
    [ThreadStatic] internal static Func<bool> Pump;
    public static void Run(string encounter,object state,BranchSelector selector,int seats,Func<int,string,object[]> pile,
        Func<OriginalSearch.Move[]> moves,Action<OriginalSearch.Move> apply,Action<OriginalSearch.Move> overlap,Action<int,Action> asSeat,Func<int> end,Action<int> recommend,
        Action<int,OriginalSearch.Move> constrain){
        JsonElement Read()=>JsonSerializer.Deserialize<JsonElement>(Queue());
        var header=Read();
        if(header.GetProperty("kind").GetString()!="start"||header.GetProperty("encounter").GetString()!=encounter)
            throw new InvalidDataException("wrong encounter");
        int steps=0;
        int Seat(JsonElement record){
            int seat=record.TryGetProperty("seat",out var value)?value.GetInt32():seats==1?0:-1;
            if((uint)seat>=(uint)seats)throw new InvalidDataException("invalid actor");
            return seat;
        }
        var waiting=new Dictionary<int,(object[] Options,Action<int[]> Reply)>();
        selector.Live=(seat,options,reply)=>{
            if((uint)seat>=(uint)seats || !waiting.TryAdd(seat,(options,reply)))
                throw new InvalidDataException("ambiguous pending choice");
        };
        int[] Decode(JsonElement answer,int seat,object[] options){
            if(answer.GetProperty("type").GetString()=="Index"){
                // The game reports a skipped card offer as a single -1.
                // AwaitReply still enforces the minimum for this specific menu.
                var slots=answer.GetProperty("indexes").Deserialize<int[]>();
                return slots is [-1]?Array.Empty<int>():slots;
            }

            return answer.GetProperty("cards").EnumerateArray().Select(c=>{
                var cards=pile(seat,c.TryGetProperty("zone",out var zone)?zone.GetString():"Hand");
                int slot=c.GetProperty("slot").GetInt32();
                if(slot<0||slot>=cards.Length||cards[slot].GetType().Name!=c.GetProperty("name").GetString())
                    throw new Exception("unresolved live card "+c);
                if(c.TryGetProperty("upgrade",out var level)&&level.GetInt32()!=(int)cards[slot].GetType().GetProperty("CurrentUpgradeLevel").GetValue(cards[slot]))
                    throw new Exception("wrong upgrade "+c);
                int i=Array.FindIndex(options,o=>ReferenceEquals(o,cards[slot]));
                if(i<0)throw new Exception("card outside menu "+c);
                return i;
            }).ToArray();
        }
        OriginalSearch.Move Parse(JsonElement record,string kind){
            if(kind is not ("PlayCardAction" or "EndPlayerTurnAction" or "UsePotionAction"))throw new Exception("unsupported "+kind);
            var live=record.GetProperty("state").Deserialize<Dictionary<string,string>>();
            var actual=NativeFields.Read(state,live.ContainsKey("players[0].potion[0]"));
            var diff=live.Keys.Union(actual.Keys).Where(k=>live.GetValueOrDefault(k)!=actual.GetValueOrDefault(k))
                .Select(k=>new {key=k,live=live.GetValueOrDefault(k),offline=actual.GetValueOrDefault(k)}).ToArray();
            if(diff.Length>0){

                throw new Exception($"after {steps} actions: differences={diff.Length} "+JsonSerializer.Serialize(diff.Take(5)));
            }

            var move=new OriginalSearch.Move(record.GetProperty("slot").GetInt32(),record.GetProperty("name").GetString()??"EndTurn",Seat(record),record.GetProperty("target").GetInt32());
            if(record.GetProperty("kind").GetString()=="UsePotionAction"){
                if(move.Slot<0||move.Name=="EndTurn")throw new Exception("invalid recorded potion");
                move=move with {Slot=-3-move.Slot};
            }
            if(!moves().Contains(move))throw new Exception("illegal live action "+move);
            steps++;
            return move;
        }
        int depth=0;
        // Real clients can finish simultaneous turn-start menus in either
        // order. The isolated engine enters those menus one player at a time.
        var early=new List<JsonElement>();
        bool starting=false;
        bool Dispatch(){
            if(waiting.Count==0)return false;
            int ready=early.FindIndex(answer=>waiting.ContainsKey(Seat(answer)));
            var record=ready<0?Read():early[ready];
            if(ready>=0)early.RemoveAt(ready);
            var kind=record.GetProperty("kind").GetString();
            if(kind=="pick"){
                var seat=Seat(record);
                if(!waiting.Remove(seat,out var item)){
                    if(!starting||depth!=0||early.Count>=64)
                        throw new InvalidDataException("choice belongs to another actor");
                    early.Add(record);
                    Preview.Trace?.Invoke($"route-early seat={seat} waiting={string.Join(",",waiting.Keys)}");
                    return true;
                }
                var slots=Decode(record,seat,item.Options);
                asSeat(seat,()=>item.Reply(slots));
            }else{
                var action=Parse(record,kind);
                if(waiting.ContainsKey(action.Seat)||depth>=seats-1)
                    throw new InvalidDataException("action while own choice is pending");
                depth++;
                try{overlap(action);}finally{depth--;}
            }
            return true;
        }
        var move=moves().Single();
        if(header.TryGetProperty("planSetup",out var setup)&&setup.GetBoolean()){
            recommend(steps++);
        }
        while(true){
            selector.Begin([]);
            starting=move.Slot==-2;
            Pump=Dispatch;
            try{apply(move);}
            finally{Pump=null;}
            if(waiting.Count!=0||early.Count!=0)throw new InvalidDataException("unfinished live choice");
            if(end()==0)recommend(steps);
            var record=Read();
            var kind=record.GetProperty("kind").GetString();
            if(kind=="stop"){
                if(record.TryGetProperty("hp",out var hp)){
                    if(end()==0)throw new InvalidDataException("battle still active at stop");
                    var final=NativeFields.Read(state);
                    var remaining=Enumerable.Range(0,seats).Select(i=>int.Parse(final[$"players[{i}].CurrentHp"])).ToArray();
                    if(!hp.Deserialize<int[]>().SequenceEqual(remaining))
                        throw new InvalidDataException($"final HP differs: recorded {hp}, replay {JsonSerializer.Serialize(remaining)}");
                }
                return;
            }
            move=Parse(record,kind);
            // Branch on the input before the live coroutine waits for replies.
            if(move.Slot!=-1)constrain(steps,move);
        }
    }
}
