using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using STS2RitsuLib.Networking.Sidecar;

namespace CoopSolver;

internal sealed record HudHello(string Battle,string Token,long Have,PotionCost? Opening=null,PotionCost? Live=null,int[]? GraphRounds=null,bool History=false,bool Structured=false);
internal sealed record HudPacket(string Battle,string Token,long Sequence,long PlanVersion,HudFrame Frame);

internal sealed class RouteShare
{
    private const int MaxBytes=262144;
    private static readonly JsonSerializerOptions compact=new(){DefaultIgnoreCondition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull};
    private static byte[] Pack<T>(T value)
    {
        var raw=JsonSerializer.SerializeToUtf8Bytes(value,compact);
        if(raw.Length>MaxBytes)throw new InvalidDataException("路线超过共享容量");
        using var output=new MemoryStream();
        using(var stream=new DeflateStream(output,CompressionLevel.Fastest,true))stream.Write(raw);
        return output.ToArray();
    }
    private static T Unpack<T>(ReadOnlySpan<byte> bytes)
    {
        if(bytes.Length>MaxBytes)throw new InvalidDataException();
        using var input=new MemoryStream(bytes.ToArray());
        using var stream=new DeflateStream(input,CompressionMode.Decompress);
        using var output=new MemoryStream();var buffer=new byte[4096];
        int n;
        while((n=stream.Read(buffer))!=0)
        {
            if(output.Length+n>MaxBytes)throw new InvalidDataException();
            output.Write(buffer,0,n);
        }
        return JsonSerializer.Deserialize<T>(output.ToArray())??throw new InvalidDataException();
    }
    private readonly RitsuLibSidecarMessageDescriptor<HudHello> hello=new("CoopSolver","hud-hello-v1",Pack,Unpack<HudHello>);
    private readonly RitsuLibSidecarMessageDescriptor<HudPacket> data=new("CoopSolver","hud-route-v1",Pack,Unpack<HudPacket>);
    private readonly object gate=new();
    private readonly Dictionary<ulong,HudHello> inbox=new();
    private readonly Dictionary<ulong,HudHello> viewers=new();
    private (ulong Sender,HudPacket Data)? received;
    private ulong? hostId;
    private long lastRemoteUpdate,missingSequence;
    private string battle="",token="";
    private long serial,version,lastSeen,nextSend,nextHello,have=-1;
    private HudPlan? lastPlan;
    private bool broadcasting=true;
    private bool? lastLive;
    private bool lastSerial;
    private readonly Dictionary<ulong,(HudPlan? Plan,long Version,string? Board)> peerPlans=new();
    private int[] graphRounds=Array.Empty<int>();
    private bool wantsHistory;
    internal void ChooseHistory(bool value)
    {
        if(wantsHistory==value)return;
        wantsHistory=value;nextHello=0;
    }
    internal void ChooseGraphs(int[] rounds)
    {
        if(graphRounds.SequenceEqual(rounds))return;
        graphRounds=rounds;nextHello=0;
    }
    internal HudFrame? Remote {get;private set;}
    private long displayedSequence;
    private static void TracePacket(string stage,HudPacket packet,ulong peer)
    {
        if(RouteTrace.Detailed)RouteTrace.Write("share_"+stage,new {
            peer,packet.Sequence,packet.PlanVersion,packet.Frame.Round,full=packet.Frame.Plan!=null
        });
    }
    internal void TraceDisplay(HudFrame? source,HudFrame shown)
    {
        if(!RouteTrace.Detailed || source==null || !ReferenceEquals(source,Remote) ||
            displayedSequence==lastSeen || have<0)return;
        displayedSequence=lastSeen;
        RouteTrace.Write("share_display",new {Sequence=lastSeen,PlanVersion=have,shown.Round,
            current=shown.Plan!=null && ReferenceEquals(source.Plan,shown.Plan),hold=shown.LiveHold.ToString()});
    }
    private ulong routeOpcode;
    private bool SendRoute(NetHostGameService net,ulong peer,HudPacket packet)
    {
        // Same typed payload and registered opcode. The automatic high-level
        // sender would compress our Deflate bytes again for Brotli-capable peers.
        var payload=Pack(packet);
        var delivery=data.Delivery;
        var envelope=RitsuLibSidecar.CreateEnvelopeWithDeliveryCompressed(routeOpcode,payload,delivery,
            RitsuLibSidecarPayloadCompression.None,default,default);
        RitsuLibSidecarNetworkMapping.GetNetworkParameters(
            delivery==RitsuLibSidecarDeliverySemantics.Unspecified?RitsuLibSidecarDeliverySemantics.StableSync:delivery,
            out var mode,out int channel);
        return RitsuLibSidecarSend.TrySendToPeer(net,peer,envelope,mode,channel);
    }

    internal void Install()
    {
        RitsuLibSidecarTypedMessageRegistry.Register(hello);
        routeOpcode=RitsuLibSidecarTypedMessageRegistry.Register(data);
        RitsuLibSidecarTypedMessageRegistry.Subscribe(hello,ctx=>
        {
            if(!ctx.IsHostIngest || ctx.Message.Token?.Length!=32 || ctx.Message.GraphRounds is {Length:>2})return;
            lock(gate){if(inbox.Count<16 || inbox.ContainsKey(ctx.SenderNetId))inbox[ctx.SenderNetId]=ctx.Message;}
        });
        RitsuLibSidecarTypedMessageRegistry.Subscribe(data,ctx=>
        {
            if(ctx.IsHostIngest || ctx.Message.Frame is not {State:not null,Choice:not null} f ||
                f.Plan!=null && (f.Plan.Party==null || f.Plan.Steps==null || f.Plan.Result==null || f.Plan.Party.Any(s=>s==null) ||
                    f.Plan.BattleParty is {} battleParty && (battleParty.Length!=f.Plan.Party.Length || battleParty.Any(s=>s==null))) ||
                f.Graphs is {Length:>2} || f.Graphs?.Any(r=>r==null || r.Graph is {} g &&
                    (g.Round!=r.Round || g.Party==null || g.Actions==null || g.Dependencies==null ||
                     g.Party.Any(s=>s==null) || g.Actions.Any(a=>a?.Name==null)))==true)return;
            var packet=ctx.Message;
            if(f.History is {} history && !ValidHistory(history))
                packet=packet with {Frame=f with {History=null}};
            if(f.BattleDeviations is {} deviations && (deviations.Any(item=>item?.Expected?.Name==null) ||
                deviations.Select(item=>item.ActionId).Distinct().Count()!=deviations.Length))
                packet=packet with {Frame=packet.Frame with {BattleDeviations=null}};
            if(f.PotionMenu is {} menu && (menu.Party==null || menu.Prompts==null ||
                menu.Party.Any(seat=>seat==null) || menu.Prompts.Any(prompt=>prompt==null ||
                    prompt.Cards?.Any(card=>card==null)==true)))
                packet=packet with {Frame=packet.Frame with {PotionMenu=null}};
            lock(gate)
            {
                if(packet.Token!=token || packet.Battle!=battle || ctx.SenderNetId!=hostId)return;
                TracePacket("receive",packet,ctx.SenderNetId);
                if(packet.Sequence<=lastSeen)
                {
                    // A late certificate can fill a missing round. Keep the
                    // current plan and status, and never join across versions.
                    if(packet.PlanVersion!=0 && packet.PlanVersion==have && packet.Frame.Plan==null &&
                        packet.Frame.Graphs?.Any(report=>report.Graph!=null)==true &&
                        Remote is {Plan:not null} current && SameBoard(current,packet.Frame))
                        Remote=CompleteFrame(current,packet.Frame);
                    return;
                }
                received=(ctx.SenderNetId,MergePending(received?.Data,packet));
            }
        });
    }
    private static bool ValidHistory(HudSearchHistory history)
    {
        if(history.Visits<0 || history.LimitMb<0 ||
            history.Results is not {Length:<=HudSearchHistory.ResultLimit} ||
            history.Memory is not {Length:<=HudSearchHistory.MemoryLimit})return false;
        long prior=0;
        foreach(var result in history.Results)
        {
            if(result==null || result.Visits<prior || result.Visits>history.Visits ||
                result.EnemyHp is <0 || result.SeatLoss is not {Length:<=64} || result.Potions==null ||
                result.Potions.Length!=result.SeatLoss.Length)return false;
            prior=result.Visits;
        }
        prior=0;
        foreach(var point in history.Memory)
        {
            if(point==null || point.Visits<prior || point.Visits>history.Visits || point.Bytes<0)return false;
            prior=point.Visits;
        }
        return true;
    }

    // Metrics can arrive before the older full payload they refer to. Use the
    // newest status and borrow a plan only within the same session and version.
    internal static HudPacket MergePending(HudPacket? pending,HudPacket incoming)
    {
        if(pending==null)return incoming;
        var newest=incoming.Sequence>pending.Sequence?incoming:pending;
        var other=ReferenceEquals(newest,incoming)?pending:incoming;
        if(newest.Frame.Hidden || newest.PlanVersion==0 ||
            newest.PlanVersion!=other.PlanVersion || newest.Battle!=other.Battle || newest.Token!=other.Token ||
            !SameBoard(newest.Frame,other.Frame))return newest;
        return newest with {Frame=CompleteFrame(newest.Frame,other.Frame)};
    }
    private static bool SameBoard(HudFrame a,HudFrame b)=>a.Live==b.Live &&
        (!a.Live || a.Round==b.Round && (a.LiveBoard==null || b.LiveBoard==null || a.LiveBoard==b.LiveBoard));

    private static HudFrame CompleteFrame(HudFrame current,HudFrame prior)
    {
        var frame=current with {Plan=current.Plan??prior.Plan};
        if(current.SerialPartyMoves || current.SerialPartyMoves!=prior.SerialPartyMoves || current.RouteDiverged || current.LiveHold==LiveRouteHold.Unverified ||
            current.LiveBoard!=prior.LiveBoard || prior.Graphs==null)return frame;
        var graphs=current.Graphs?.Select(report=>
            report.Graph==null && report.Error==null &&
            prior.Graphs.FirstOrDefault(old=>old.Round==report.Round)?.Graph is {Conservative:false} graph?
                report with {Graph=graph,GraphOmitted=false}:report).ToArray()??prior.Graphs;
        return frame with {Graphs=graphs};
    }

    internal void Reset(INetGameService? net,string key)
    {
        lock(gate){hostId=net is NetClientGameService {IsConnected:true} client?client.HostNetId:null;battle=key;token=Guid.NewGuid().ToString("N");lastSeen=displayedSequence=0;missingSequence=0;received=null;inbox.Clear();}
        peerPlans.Clear();lastLive=null;viewers.Clear();Remote=null;lastPlan=null;version=serial=0;have=-1;wantsHistory=false;nextHello=nextSend=0;
    }
    internal void ConsumePending(ulong expectedHost,long now)
    {
        lock(gate)
        {
            if(received is {} evt)
            {
                var p=evt.Data;
                if(evt.Sender==expectedHost && p.Battle==battle && p.Token==token && p.Sequence>lastSeen)
                {
                    bool reuse=p.PlanVersion==have && Remote?.Plan!=null && SameBoard(p.Frame,Remote);
                    if(p.Frame.Plan!=null || reuse || p.PlanVersion==0)
                    {
                        received=null;lastSeen=p.Sequence;
                        var frame=p.PlanVersion==0?p.Frame with {Plan=null}:reuse?CompleteFrame(p.Frame,Remote!):p.Frame;
                        Remote=HudWire.Receive(frame);
                        if(Remote.Plan is {VerifiedPrefix:false} plan && plan.Outcome is not ("胜" or "败"))
                            Remote=Remote with {Plan=null,Choice="",Pv=null};
                        if(have!=p.PlanVersion)nextHello=0;
                        have=p.PlanVersion;lastRemoteUpdate=now;
                        TracePacket("apply",p,expectedHost);
                    }
                    else
                    {
                        // Keep the latest counters and the pending version. An older
                        // full packet for this version can still complete it.
                        if(p.Sequence!=missingSequence)
                        {
                            lastRemoteUpdate=now;missingSequence=p.Sequence;
                            Remote=HudWire.Receive(p.Frame).HoldLive(LiveRouteHold.WaitingForPayload) with {
                                Plan=null,Graphs=null,Choice="",Pv=null,State="等待主机路线"
                            };
                        }
                        if(have!=-1){have=-1;nextHello=0;}
                    }
                }
            }
        }
        if(Remote!=null && now-lastRemoteUpdate>6000)
        {
            // A restarted legacy host can begin its sequence at one in the same
            // room. Negotiate a fresh token; delayed packets from the old session
            // cannot restore its route or keep the new sequence behind lastSeen.
            lock(gate){token=Guid.NewGuid().ToString("N");lastSeen=missingSequence=0;received=null;}
            Remote=null;have=-1;nextHello=0;
        }
    }
    internal void Guest(NetClientGameService net,long now)
    {
        ulong host=net.HostNetId;
        lock(gate)
        {
            if(hostId!=host)
            {
                hostId=host;token=Guid.NewGuid().ToString("N");lastSeen=missingSequence=0;received=null;
                Remote=null;have=-1;nextHello=0;
            }
        }
        ConsumePending(host,now);
        if(now<nextHello)return;
        nextHello=now+(Remote==null || have<0?1000:5000);
        RitsuLibSidecarTypedMessageRegistry.SendToHost(net,hello,new(battle,token,have,
            GraphRounds:graphRounds.Length==0?null:graphRounds,History:wantsHistory,Structured:true));
    }
    internal void RefreshGraph()=>nextSend=0;
    internal static IEnumerable<HudFrame> ShareVariants(HudFrame frame)
    {
        yield return frame;
        if(frame.History!=null)
        {
            frame=frame with {History=null};
            yield return frame;
        }
        if(frame.Graphs is {} graphs && graphs.Any(round=>round.Graph!=null))
        {
            // When the detached window requested a second graph, keep the main
            // graph first. Each view can still show the verified ordered route.
            if(graphs.Length>1 && graphs[0].Graph!=null && graphs.Skip(1).Any(round=>round.Graph!=null))
                yield return frame with {Graphs=graphs.Take(1).Concat(graphs.Skip(1).Select(WithoutGraph)).ToArray()};
            frame=frame with {Graphs=graphs.Select(WithoutGraph).ToArray()};
            yield return frame;
        }
        if(frame.BattleDeviations!=null)
            yield return frame with {BattleDeviations=null};
    }

    private static HudRoundGraph WithoutGraph(HudRoundGraph round)=>round.Graph is {} graph?
        round with {Graph=null,Updating=false,Computing=false,GraphOmitted=!graph.Conservative,
            OriginalOrderVerified=!graph.Conservative || round.OriginalOrderVerified}:round;

    internal static IEnumerable<HudFrame> RemainingGraphs(HudFrame source,HudFrame sent)
    {
        if(source.Graphs is not {} graphs || sent.Graphs is not {} included)yield break;
        foreach(var graph in graphs)
        {
            if(graph.Graph==null || !included.Any(report=>report.Round==graph.Round && report.GraphOmitted))continue;
            // The earlier packet supplies the plan. Each supplement keeps the
            // same version and mentions the rest of the requested rounds so
            // the guest can merge the certificates in either arrival order.
            yield return source with {Plan=null,History=null,Graphs=graphs.Select(report=>
                report.Round==graph.Round?report:WithoutGraph(report)).ToArray()};
        }
    }

    internal void Host(NetHostGameService net,HudFrame frame,long now,Func<ulong,HudHello,HudFrame>? project=null,
        bool broadcast=true,Action<ulong>? cancelView=null)
    {
        if(broadcast!=broadcasting)
        {
            broadcasting=broadcast;nextSend=0;peerPlans.Clear();
            if(!broadcast)foreach(ulong id in viewers.Keys)cancelView?.Invoke(id);
        }
        if(broadcast && (lastLive!=frame.Live || lastSerial!=frame.SerialPartyMoves || !ReferenceEquals(frame.Plan,lastPlan)))
        {
            if(lastSerial!=frame.SerialPartyMoves){peerPlans.Clear();}
            lastSerial=frame.SerialPartyMoves;
            lastLive=frame.Live;
            lastPlan=frame.Plan;version=lastPlan==null?0:++serial;nextSend=0;
        }
        var connected=ConnectedPeerView.Read(net).Select(peer=>peer.peerId).ToHashSet();
        foreach(ulong id in viewers.Keys.Where(id=>!connected.Contains(id)).ToArray())
        {
            viewers.Remove(id);peerPlans.Remove(id);cancelView?.Invoke(id);
        }
        lock(gate)
        {
            foreach(var (id,h) in inbox)
                if(h.Battle==battle && connected.Contains(id)){viewers[id]=h;nextSend=0;}
            inbox.Clear();
        }
        if(now<nextSend || viewers.Count==0)return;
        nextSend=broadcast?now+600:long.MaxValue;
        foreach(var (id,h) in viewers.ToArray())
        {
            var shown=!broadcast?new HudFrame(0,null,frame.Round,"主机已关闭广播","",true,false,null):
                project!=null?project(id,h):frame;
            var peer=peerPlans.GetValueOrDefault(id);
            string? board=shown.Live?shown.LiveBoard:null;
            if(!ReferenceEquals(peer.Plan,shown.Plan) || peer.Board!=board)
            {
                peer=(shown.Plan,shown.Plan==null?0:++serial,board);
                peerPlans[id]=peer;
            }
            long peerVersion=peer.Version;
            var payload=HudWire.Send(h.Have==peerVersion?shown with {Plan=null}:shown,h.Structured);
            bool unavailable=false;
            bool Send(HudFrame variant)
            {
                try
                {
                    var packet=new HudPacket(battle,h.Token,++serial,peerVersion,variant);
                    TracePacket("send",packet,id);
                    // A disconnected peer cannot receive smaller variants either.
                    unavailable=!SendRoute(net,id,packet);
                    return true;
                }
                catch(InvalidDataException){return false;}
            }
            var sent=ShareVariants(payload).FirstOrDefault(Send);
            if(sent!=null)
            {
                if(!unavailable)
                    foreach(var graph in RemainingGraphs(payload,sent))
                    {
                        Send(graph);
                        if(unavailable)break;
                    }
                if(unavailable && broadcast)nextSend=now+100;
                continue;
            }
            var summary=shown with {Plan=null,Choice="",Pv=null,State="共享路线过大",Warnings=null,SearchError=null,Graphs=null,History=null,BattleDeviations=null,
                Executed=null,PotionMenu=null,BattleCue=null,Opening=shown.Opening is {} o?o with {Options=null}:null,
                Realtime=shown.Realtime is {} r?r with {Options=null}:null};
            SendRoute(net,id,new(battle,h.Token,++serial,0,HudWire.Send(summary,h.Structured)));
        }
    }
}
