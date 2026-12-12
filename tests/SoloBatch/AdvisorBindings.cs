using System.Collections.Generic;
using System.Reflection;
using System.Threading.Tasks;
using HarmonyLib;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models.Relics;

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
