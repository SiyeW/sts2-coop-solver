using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using CoopBots.Kernel;
using CoopBots.Kernel.Vendor;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Cards;

namespace CoopSolver;

// For a three-card retrieval, reserve a few choices that can generate energy
// and retrieve the same starter again. The normal simulator prices the actual
// effects, including drawbacks. Only candidate admission changes here.
internal static class RetrievalChoices
{
    internal static void Install()
    {
        var method=AccessTools.Method(typeof(KernelRelicChoices),nameof(KernelRelicChoices.CleanupChoices));
        var postfix=AccessTools.Method(typeof(RetrievalChoices),nameof(IncludeEngines));
        var harmony=new Harmony("sts2.coopsolver.retrieval");
        harmony.Patch(method,postfix:new HarmonyMethod(postfix));
        // The upstream choice builder already covers every single discard pick.
        // The cursor truncates that list a second time before assigning ordinals.
        var cursor=typeof(KernelSession).GetNestedTypes(BindingFlags.NonPublic)
            .SelectMany(t=>t.GetMethods(BindingFlags.Instance|BindingFlags.NonPublic|BindingFlags.Public))
            .Single(m=>m.Name.StartsWith("<ChoiceCursor>") && m.GetParameters().Length==1 &&
                m.GetParameters()[0].ParameterType.Name=="TurnStartChoiceRequest");
        harmony.Patch(cursor,transpiler:new HarmonyMethod(typeof(RetrievalChoices),nameof(SingleRetrievalLimit)));
    }

    private static IEnumerable<CodeInstruction> SingleRetrievalLimit(IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
    {
        int specLocal=__originalMethod.GetMethodBody()!.LocalVariables.Single(v=>v.LocalType==typeof(CardChoiceSpec)).LocalIndex;
        var code=instructions.ToList();
        int index=Enumerable.Range(0,code.Count).Single(i=>code[i].opcode==OpCodes.Ldc_I4_8);
        var original=code[index];
        var loadSpec=CodeInstruction.LoadLocal(specLocal);
        loadSpec.labels.AddRange(original.labels);
        loadSpec.blocks.AddRange(original.blocks);
        code[index]=loadSpec;
        code.Insert(index+1,CodeInstruction.Call(typeof(RetrievalChoices),nameof(LimitFor)));
        return code;
    }

    private static int LimitFor(CardChoiceSpec spec)
    {
        if(spec.SourcePile!=PileType.Discard || spec.MaxCount!=1 || spec.Effect!=PlanChoiceEffect.MoveToHand)return 8;
        return Math.Max(8,spec.Options.Count+1);
    }

    private static void IncludeEngines(CardChoiceSpec spec,int limit,ref IReadOnlyList<PlanCardChoice> __result)
    {
        if(limit<3 || __result.Count==0 || spec.SourcePile!=PileType.Discard ||
            spec.MinCount!=3 || spec.MaxCount!=3 || spec.Effect!=PlanChoiceEffect.MoveToHand)return;
        var options=spec.Options;
        if(options.Count<=3)return;
        var entries=options.Select(card=>(physical:card,model:card.Preview)).ToArray();
        var energy=entries.Where(t=>t.model is BorrowedTime or Alignment).OrderByDescending(t=>t.model.IsUpgraded).Take(1).ToArray();
        var retrieval=entries.Where(t=>t.model is Graveblast or Hologram).OrderByDescending(t=>t.model.IsUpgraded).Take(1).ToArray();
        if(energy.Length==0 || retrieval.Length==0) return;
        var payoffs=entries.Where(t=>t.model.Type==CardType.Attack && t.model is not Graveblast)
            .OrderByDescending(t=>CardChoiceSupport.CardValue(t.model)).DistinctBy(t=>(t.model.Id,t.model.CurrentUpgradeLevel)).Take(limit/2).ToArray();
        if(payoffs.Length==0)return;
        var retained=__result.Take(Math.Max(1,limit-payoffs.Length)).ToList();
        foreach(var payoff in payoffs)
        {
            var selection=new[]{energy[0].physical,retrieval[0].physical,payoff.physical};
            var tokens=CardChoiceSupport.ToTokens(selection,options,spec.SourceCards,static card=>card.Id.Entry);
            retained.Add(__result[0] with {Cards=tokens});
        }
        __result=retained;
    }
}
