using System.Collections.Generic;
using System.Reflection;
using System.Threading.Tasks;
using HarmonyLib;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models.Relics;

internal static class HeadlessEventAnimation
{
    // PunchOff runs a repeating visual-only fight until the room closes.
    // In headless mode all its animation waits can complete synchronously.
    // Leave event choices, outcomes and real combat untouched.
    internal static void Install(Harmony harmony)
    {
        if(Godot.DisplayServer.GetName()!="headless")return;
        var target=AccessTools.Method("MegaCrit.Sts2.Core.Models.Events.PunchOff:PunchEachOther");
        if(target?.ReturnType==typeof(Task) && target.GetParameters().Length==0)
            harmony.Patch(target,prefix:new HarmonyMethod(typeof(HeadlessEventAnimation),nameof(SkipLoop)));
    }
    private static bool SkipLoop(ref Task __result)
    {
        __result=Task.CompletedTask;
        return false;
    }
}

// A shop card still reads its creation result after a scene timer. A fast
// purchase can remove that entry first. Only delay the isolated AI, and
// leave the game's task and all exception reporting intact.
internal static class ShopAnimationGate
{
    private static readonly List<Task> pending = new();
    internal static void Install(Harmony patches) =>
        patches.Patch(AccessTools.Method("MegaCrit.Sts2.Core.Nodes.Screens.Shops.NMerchantCard:DoRelicFlash"),
            postfix:new HarmonyMethod(typeof(ShopAnimationGate),nameof(Observe)));

    private static void Observe(Task __result)
    {
        if (!__result.IsCompleted) pending.Add(__result);
    }

    internal static bool Ready()
    {
        pending.RemoveAll(static task=>task.IsCompleted);
        return pending.Count==0;
    }
}

#if !COOPSOLVER_GAME_STABLE
// SpireAdvisor 1.7.4's observation encoder references removed game members.
// The isolated runner only requests noncombat decisions.
public static class AdvisorBindings
{
    public static bool PlayedChoThisTurn(Player player) => MelodyCmd.HasChoMelody(player);
    public static bool PlayedKiThisTurn(Player player) => MelodyCmd.HasKiMelody(player);
    public static bool PlayedThisTurn(Player player, CardTag tag) => MelodyCmd.HasMelody(player, tag);

    public static bool BatonSpent(ConductorsBaton relic)
    {
        if (relic.Owner?.PlayerCombatState == null) return false;
        var field = typeof(ConductorsBaton).GetField("_triggeredCompletions",
            BindingFlags.Instance | BindingFlags.NonPublic);
        return MelodyCmd.AllMelodiesCompletion(relic.Owner) is int cycle &&
            field?.GetValue(relic) is HashSet<int> paid && paid.Contains(cycle);
    }
}
#endif

// Only runs in isolated games without a compatible advisor, outside combat.
internal static class BatchMenu
{
    private static long next;
    private static System.Random? rng;
    private static Task? purchase;
    private static ulong visitedShop;
    private static string lastMenuWait="";
    private static readonly HashSet<ulong> tried=new();
    private static ulong previous;
    private static int repeats;
    private static readonly Dictionary<ulong,int> rewardAttempts=new();
    private static ulong lastProceed,departedProceed;
    private static readonly HashSet<ulong> departingRooms=new();
    private static readonly bool enabled=System.Environment.GetEnvironmentVariable("COOP_BATCH_LOCAL_MENUS")=="1";

    public static void Tick(string key,System.Action<string,object> log,bool treasureOnly=false)
    {
        if((!enabled && !treasureOnly) || System.Environment.TickCount64<next)return;
        next=System.Environment.TickCount64+620;
        if(rng==null)
        {
            int hash=73;
            foreach(char c in key)hash=unchecked(hash*31+c);
            rng=new System.Random(hash);
            // Resume at the recorded position in the local menu sampler.
            var seat=System.Environment.GetEnvironmentVariable("COOP_BATCH_INDEX");
            if(int.TryParse(System.Environment.GetEnvironmentVariable("COOP_BATCH_MENU_DRAWS_"+seat),out var draws)
                && draws is >0 and <=100000)
                for(int i=0;i<draws;i++)rng.Next();
        }
        // Mend opens the native target selector, not a clickable menu.
        // The local-menu loop also runs in the lobby, before NRun exists.
        if(!treasureOnly && MegaCrit.Sts2.Core.Nodes.Rooms.NRestSiteRoom.Instance is {} camp &&
            camp.IsVisibleInTree() && MegaCrit.Sts2.Core.Nodes.NRun.Instance?.GlobalUi?.TargetManager
                is { IsInSelection:true } targeting)
        {
            var allies=new List<MegaCrit.Sts2.Core.Nodes.RestSite.NRestSiteCharacter>();
            foreach(var character in camp.Characters)
                if(character.IsVisibleInTree() && targeting.AllowedToTargetNode(character))allies.Add(character);
            if(allies.Count==0)return;
            var ally=allies[rng.Next(allies.Count)];
            targeting.OnNodeHovered(ally);
            if(!targeting.IsInSelection ||
                !object.ReferenceEquals(AccessTools.Property(targeting.GetType(),"HoveredNode").GetValue(targeting),ally))return;
            log("sample-menu",new {screen="RestSite",button="MendTarget",choices=allies.Count,path=ally.GetPath().ToString()});
            AccessTools.Method(targeting.GetType(),"FinishTargeting",new[]{typeof(bool)}).Invoke(targeting,new object[]{false});
            return;
        }
        var map=MegaCrit.Sts2.Core.Nodes.Screens.Map.NMapScreen.Instance;
        var overlay=MegaCrit.Sts2.Core.Nodes.Screens.Overlays.NOverlayStack.Instance?.Peek() as Godot.Node;
        bool travel=map?.IsOpen==true;
        Godot.Node root=travel ? map! : overlay ?? ((Godot.SceneTree)Godot.Engine.GetMainLoop()).Root;
        if(!travel && overlay?.GetType().Name=="NChooseABundleSelectionScreen" &&
            AccessTools.Field(overlay.GetType(),"_bundleRow").GetValue(overlay) is Godot.Control row && row.IsVisibleInTree())
        {
            var bundles=new List<Godot.Control>();
            foreach(var child in row.GetChildren())
                if(child is Godot.Control bundle && bundle.IsVisibleInTree() && bundle.GetType().Name=="NCardBundle")
                    bundles.Add(bundle);
            if(bundles.Count==0)return;
            var selected=bundles[rng.Next(bundles.Count)];
            log("sample-menu",new {screen=overlay.GetType().Name,button="NCardBundle",choices=bundles.Count,path=selected.GetPath().ToString()});
            AccessTools.Method(overlay.GetType(),"OnBundleClicked").Invoke(overlay,new object[]{selected});
            return;
        }
        var options=new List<MegaCrit.Sts2.Core.Nodes.GodotExtensions.NClickableControl>();
        var slots=new List<MegaCrit.Sts2.Core.Nodes.Screens.Shops.NMerchantSlot>();
        var shop=MegaCrit.Sts2.Core.Nodes.Rooms.NMerchantRoom.Instance;
        var stock=shop?.Inventory;
        bool shopping=stock?.IsOpen==true && !travel && (overlay==null || overlay==stock);
        if(purchase?.IsCompleted==true)
        {
            purchase.GetAwaiter().GetResult();
            purchase=null;
        }
        // Some deck selectors allow a zero-card preview, but its confirm
        // handler ignores empty selections. Prefer a card before previewing.
        var selectedCards=overlay!=null && !travel && overlay.GetType().Name.StartsWith("NDeck",System.StringComparison.Ordinal)
            ?AccessTools.Field(overlay.GetType(),"_selectedCards")?.GetValue(overlay):null;
        bool emptySelection=selectedCards!=null &&
            AccessTools.Property(selectedCards.GetType(),"Count")?.GetValue(selectedCards) is 0;
        int best=0;
        void Visit(Godot.Node node)
        {
            if(node is Godot.CanvasItem item && !item.IsVisibleInTree())return;
            if(!travel && departingRooms.Contains(node.GetInstanceId()))return;
            if(shopping && node is MegaCrit.Sts2.Core.Nodes.Screens.Shops.NMerchantSlot slot &&
                slot.Entry is { IsStocked:true } entry && (entry.EnoughGold || slot.GetType().Name=="NBlitzMerchantSlot") &&
                !tried.Contains(slot.GetInstanceId()))slots.Add(slot);
            if(node is MegaCrit.Sts2.Core.Nodes.GodotExtensions.NClickableControl button && button.IsEnabled)
            {
                var name=node.GetType().Name;
                // Multiplayer rejects lethal event options. Clicking one only
                // restarts the warning animation, even when the button is enabled.
                if(name=="NEventOptionButton" && !travel &&
                    MegaCrit.Sts2.Core.Runs.RunManager.Instance.DebugOnlyGetState()?.Players.Count>1 &&
                    AccessTools.Method(node.GetType(),"WillKillPlayer")?.Invoke(node,null) is true)return;
                if(treasureOnly && name is not ("NTreasureRoomRelicHolder" or "NTreasureButton"))return;
                // After a map vote the departing room remains visible while the next room loads.
                if(name=="NProceedButton" && button.GetInstanceId()==departedProceed)return;
                int rank=travel ? (node is MegaCrit.Sts2.Core.Nodes.Screens.Map.NMapPoint &&
                    AccessTools.Property(node.GetType(),"IsTravelable")?.GetValue(node) is true ? 10:0) :
                    name switch {
                        "NConfirmButton" or "NMiscConfirmButton" when emptySelection=>2,
                        "NConfirmButton" or "NMiscConfirmButton" when selectedCards!=null && node.GetParent()!=overlay=>10,
                        "NConfirmButton" or "NMiscConfirmButton"=>9,
                        "NRewardButton" or "NEventOptionButton" or "NRestSiteButton" or "NTreasureButton" or "NTreasureRoomRelicHolder"=>7,
                        "NCardHolderHitbox" or "NRelicBasicHolder" when overlay!=null=>6,
                        "NCardRewardAlternativeButton" or "NChoiceSelectionSkipButton"=>3,
                        "NMerchantButton" or "NBlitzMerchantButton" when shop!=null && visitedShop!=shop.GetInstanceId()=>5,
                        "NProceedButton"=>2,
                        _=>0
                    };
                // Two unclaimable rewards can alternate forever with a full belt.
                if(name=="NRewardButton" && rank>0 && rewardAttempts.GetValueOrDefault(button.GetInstanceId())>=3)rank=1;
                if(rank>0 && button.GetInstanceId()==previous && repeats>=3)rank=1;
                if(rank>best){options.Clear();best=rank;}
                if(rank>0 && rank==best)options.Add(button);
            }
            for(int i=0;i<node.GetChildCount();i++)Visit(node.GetChild(i));
        }
        Visit(root);
        if(shopping)
        {
            if(purchase!=null)return;
            visitedShop=shop!.GetInstanceId();
            var offer=stock!.Inventory!;
            bool blitz=AccessTools.Property(offer.GetType(),"IsBlitzShop")?.GetValue(offer) is true;
            if(slots.Count>0 && (!blitz || AccessTools.Property(offer.GetType(),"BlitzChoicesRemaining")?.GetValue(offer) is >0))
            {
                var choice=slots[rng.Next(slots.Count)];
                tried.Add(choice.GetInstanceId());
                log("sample-menu",new {screen="Merchant",button=choice.GetType().Name,choices=slots.Count,blitz});
                purchase=AccessTools.Method(choice.GetType(),"OnSelected").Invoke(choice,null) as Task;
            }
            else AccessTools.Method(stock.GetType(),"Close").Invoke(stock,null);
            return;
        }
        if(options.Count==0)
        {
            if(shop!=null && !travel && shop.IsVisibleInTree())
            {
                string wait=$"{shop.GetInstanceId()}:{overlay?.GetType().Name}:{stock?.IsOpen}:{visitedShop==shop.GetInstanceId()}";
                if(lastMenuWait!=wait)
                {
                    lastMenuWait=wait;
                    log("menu-wait",new {screen="Merchant",wait});
                    if(overlay==null && stock?.Inventory!=null && !stock.IsOpen && visitedShop!=shop.GetInstanceId())
                    {
                        log("sample-menu",new {screen="Merchant",button="OpenInventory",choices=1});
                        AccessTools.Method(shop.GetType(),"OpenInventory").Invoke(shop,null);
                    }
                }
            }
            return;
        }
        var pick=options[rng.Next(options.Count)];
        repeats=pick.GetInstanceId()==previous?repeats+1:1;
        previous=pick.GetInstanceId();
        if(pick.GetType().Name=="NRewardButton")
            rewardAttempts[previous]=rewardAttempts.GetValueOrDefault(previous)+1;
        if(travel)rewardAttempts.Clear();
        if(pick.GetType().Name=="NProceedButton")lastProceed=previous;
        if(travel)
        {
            departedProceed=lastProceed;
            // The run model can switch rooms before the old scene is detached.
            // Clicking the previous event again can reopen the map over a team vote.
            departingRooms.Clear();
            var rooms=MegaCrit.Sts2.Core.Nodes.NRun.Instance?.GetNodeOrNull<Godot.Node>("RoomContainer");
            if(rooms!=null)
                foreach(var roomNode in rooms.GetChildren())departingRooms.Add(roomNode.GetInstanceId());
        }
        log("sample-menu",new {screen=root.GetType().Name,button=pick.GetType().Name,choices=options.Count,path=pick.GetPath().ToString()});
        if(pick.GetType().Name=="NCardHolderHitbox")
        {
            var holder=pick.GetParent();
            AccessTools.Method(holder.GetType(),"EmitPressed").Invoke(holder,null);
        }
        else pick.ForceClick();
    }
}
