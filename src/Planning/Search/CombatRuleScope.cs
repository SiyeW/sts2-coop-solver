using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Modding;

namespace CoopSolver;

// Discover model additions and patches once after mod loading. A negative result is not
// permission to bypass the kernel's per-position compatibility checks.
internal static class CombatRuleScope
{
    internal static bool Detect()
    {
        try
        {
            var assemblies=ModManager.GetLoadedMods()
                .Where(mod=>mod.manifest?.id!="CoopSolver" && mod.manifest?.affectsGameplay!=false)
                .SelectMany(mod=>mod.assemblies).ToHashSet();
            return HasRules(assemblies);
        }
        catch(Exception e) when(e is not OutOfMemoryException)
        {
            Godot.GD.PrintErr("[CoopSolver] Cannot audit gameplay extensions: "+e.GetBaseException().Message);
            return true;
        }
    }

    internal static bool HasRules(HashSet<Assembly> assemblies)
    {
        assemblies.Remove(typeof(CombatRuleScope).Assembly);
        assemblies.Remove(typeof(CoopBots.Kernel.KernelSession).Assembly);
        assemblies.Remove(typeof(AbstractModel).Assembly);
        if(assemblies.Count==0)return false;
        foreach(var method in Harmony.GetAllPatchedMethods())
        {
            var type=method.DeclaringType;
            if(type==null || type.Assembly!=typeof(AbstractModel).Assembly)continue;
            if(!typeof(AbstractModel).IsAssignableFrom(type) &&
                type.Namespace is not ("MegaCrit.Sts2.Core.Commands" or "MegaCrit.Sts2.Core.Combat" or "MegaCrit.Sts2.Core.Hooks"))continue;
            var info=Harmony.GetPatchInfo(method);
            if(info!=null && info.Prefixes.Concat(info.Postfixes).Concat(info.Transpilers).Concat(info.Finalizers)
                .Any(p=>p.PatchMethod.DeclaringType is {} mod && assemblies.Contains(mod.Assembly)))return true;
        }
        return assemblies.Any(a=>a.GetTypes().Any(t=>!t.IsAbstract && typeof(AbstractModel).IsAssignableFrom(t)));
    }

    // Suppress certificates only. The plan, party, resource choices and measured visits stay intact.
    internal static HudBest? WithoutProof(HudBest? row)=>row==null?null:row with {
        MinimumLossProven=false,ZeroLossProven=false,HpLossProven=false,ProofPercent=null,
        ProofCoverage=null,ProofBlocked=false,ProofDone=0,ProofTotal=0,AnyPotionLossFloor=0,NoPotionLossFloor=0
    };
}
