#if COOPSOLVER_GAME_STABLE
using System.Linq;
using MegaCrit.Sts2.Core.Debug;
using System.Reflection;
#endif
using System;
using Godot;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Modding;

namespace CoopSolver;

[ModInitializer(nameof(Initialize))]
public static class ModEntry
{
    private static Func<string,Guid,(System.IO.Stream,Action)>? transport;
    public static bool RegisterTransport(int version,Func<string,Guid,(System.IO.Stream,Action)> open)
    {
        if(version!=1 || open==null || transport!=null || ModManager.State==ModManagerState.Initialized)return false;
        transport=open;
        return true;
    }

    private static SolverFactory? factory;
    public static bool RegisterSolver(int protocol, SolverFactory create)
    {
        if (protocol != 1 || create == null || factory != null || ModManager.State == ModManagerState.Initialized)
            return false;
        factory = create;
        return true;
    }

    public static void Initialize()
    {
        var scene=(SceneTree)Engine.GetMainLoop();
        scene.ProcessFrame+=AfterModLoading;

        void AfterModLoading()
        {
            if(ModManager.State!=ModManagerState.Initialized)return;
            scene.ProcessFrame-=AfterModLoading;
            try
            {
#if COOPSOLVER_GAME_STABLE
                var release = ReleaseInfoManager.Instance.ReleaseInfo?.Version;
                if (!Version.TryParse(release?.TrimStart('v', 'V'), out var version) || version.Major != 0)
                    throw new NotSupportedException("Unsupported game version: " + release);
                Log.Info("[CoopSolver] Game profile " + release);
                switch (version.Minor)
                {
                    case 111: Advisor.SetTransport(transport); Advisor.Attach(factory); break;
                    case 115: AttachBeta(); break;
                    default: throw new NotSupportedException("Unsupported game version: " + release);
                }
#else
                Advisor.Attach(factory);
#endif
            }
            catch(Exception error){Log.Error("[CoopSolver] Startup failed: "+error);}
        }
    }

#if COOPSOLVER_GAME_STABLE

    private static void AttachBeta()
    {
        var planner = AppDomain.CurrentDomain.GetAssemblies()
            .Single(a => a.GetName().Name == "CoopSolver.Planning");
        var entry = planner.GetType("CoopSolver.Advisor", throwOnError: true)!;
        entry.GetMethod("SetTransport",BindingFlags.Public|BindingFlags.Static)!
            .CreateDelegate<Action<Func<string,Guid,(System.IO.Stream,Action)>?>>()(transport);
        entry.GetMethod("Attach", BindingFlags.Public | BindingFlags.Static)!.CreateDelegate<Action<SolverFactory?>>()(factory);
    }
#endif
}
