using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using CoopBots.Kernel;

namespace CoopSolver;

// The background thread prepares code and constant tables only. Model work stays on the game thread.
internal static class OpeningWarmup
{
    private static int started;
    private static System.Collections.Generic.IEnumerator<bool>? templates;
    private static bool done;

    // Called on the main thread only, after startup and outside combat. No workers
    // access ModelDb. Demand import remains authoritative for anything not ready yet.
    internal static void PrepareIdleSlice()
    {
        if(done)return;
        try
        {
            if(MegaCrit.Sts2.Core.Nodes.NGame.Instance?.GameStartupComplete.IsCompletedSuccessfully!=true ||
                MegaCrit.Sts2.Core.Combat.CombatManager.Instance.IsInProgress)return;
            long start=System.Diagnostics.Stopwatch.GetTimestamp();
            templates??=KernelSession.PrepareCardTemplates().GetEnumerator();
            do
            {
                if(!templates.MoveNext()){done=true;break;}
            }while(System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds<1);
        }
        catch(Exception){done=true;}
        if(done){templates?.Dispose();templates=null;}
    }
    internal static void Start()
    {
        if(Interlocked.Exchange(ref started,1)!=0)return;
        try { new Thread(Prepare){IsBackground=true,Name="CoopSolver opening",Priority=ThreadPriority.BelowNormal}.Start(); }
        catch(Exception) { /* Optional optimization. Normal JIT remains available. */ }
    }

    private const BindingFlags Members=BindingFlags.DeclaredOnly|BindingFlags.Static|BindingFlags.Instance|
        BindingFlags.Public|BindingFlags.NonPublic;

    private static void Prepare()
    {
        try
        {
            var kernel=typeof(KernelSession).Assembly;
            void Group(string prefix,string names)
            {
                foreach(string name in names.Split(' '))
                    TryCompile(kernel,"CoopBots.Kernel."+prefix+name);
            }
            // PrepareMethod alone leaves all the closed FrozenDictionary builders
            // for the first frame. Only these static initializers use pure constant
            // data. Do not generalize to other model types or call model factories.
            foreach(string catalog in "HotCardCatalog HotPowerCatalog HotRelicCatalog HotPotionCatalog HotMonsterCatalog".Split(' '))
                if(kernel.GetType("CoopBots.Kernel.ReferenceHot."+catalog) is {} table)
                    RuntimeHelpers.RunClassConstructor(table.TypeHandle);
            Group("ReferenceHot.","HotCardCatalog HotPowerCatalog HotRelicCatalog HotPotionCatalog");
            Group("ReferenceHot.","HotRootBuilder HotTeamState HotRules HotImportSupport HotMonsterCatalog HotContinuationStamp CombatRootSnapshot HotTeamPotionPolicies SolverDisplayNames HotCombatRulesSnapshot HotColdSidecar HotCoverageManifest");
            Group("Vendor.","SimulatedCombatState ContinuationStamp RelicPredictionStateSupport PredictionModHookSubscriberCapture RootCombatCardGenerationPoolSnapshot RootCombatHistorySnapshot StateFingerprintBuilder MonsterValueReader RootCombatTransformationPoolSnapshot PredictionModPatchAudit");
            Group("Vendor.Engine.Common.","PredictedCard PredictionUtils SimCardPile PredictionStateStore BranchCardViews MirroredHookListenerFilter CombatCardRegistry");
            Group("Vendor.Engine.InCombat.Simulation.","SimPlayerCombatState CombatPredictionRngSet CombatPredictionState CombatPredictionHistory SimCreatureState");
            Group("ReferenceHot.","HotCardDef HotPowerDef HotPotionDef HotMonsterNode HotRelicDef HotMonsterDef HotCostModifiers HotPowerCatalogEntry HotEnchantmentDef HotMonsterMachine HotCardCatalogEntry HotPotionCatalogEntry HotOrbDef SearchPolicySnapshot PotionStrategySnapshot");
            Group("ReferenceHot.","IntentForecast HotAfflictionDef PostCombatRelicHealProfile HotRelicCatalogEntry StolenLoot VanillaRootGate HotEvaluator HotEvalLookup");
            Group("Vendor.","GrowthValues ReferenceCombatHistory CardDynamicVarWarmup PowerPredictionStateSupport BranchMonsterAiState PowerDynamicVarWarmup SimulationNotificationIsolation");
            Group("Vendor.Engine.Common.","BaseLibCloneConcurrency PredictionModModelSupport");
            Group("Vendor.Engine.InCombat.Simulation.","SimOrbQueue");
            foreach(string name in "CombatHud HudFrame HudRouteView HudDependencyView CombatHighlights RouteShare SearchHistory SimulationMeter".Split(' '))
                TryCompile(typeof(Advisor).Assembly,"CoopSolver."+name);
            Compile(typeof(KernelSession));
            Compile(typeof(PackedGameplaySearch));
        }
        catch(Exception) { /* Different kernel builds may omit optional types. */ }
    }

    private static void TryCompile(Assembly assembly,string name)
    {
        try { if(assembly.GetType(name) is {} type)Compile(type); }
        catch(Exception) { /* Missing optional dependencies only affect this type. */ }
    }

    private static void Compile(Type type)
    {
        if(type.ContainsGenericParameters)return;
        foreach(var method in type.GetMethods(Members))PrepareMethod(method);
        foreach(var ctor in type.GetConstructors(Members & ~BindingFlags.Static))PrepareMethod(ctor);
        foreach(var nested in type.GetNestedTypes(BindingFlags.NonPublic|BindingFlags.Public))Compile(nested);
    }

    private static void PrepareMethod(MethodBase method)
    {
        if(method.IsAbstract || method.ContainsGenericParameters || (method.Attributes&MethodAttributes.PinvokeImpl)!=0)return;
        try { RuntimeHelpers.PrepareMethod(method.MethodHandle); }
        catch(Exception) { /* Unsupported runtime methods are compiled on demand. */ }
    }
}
