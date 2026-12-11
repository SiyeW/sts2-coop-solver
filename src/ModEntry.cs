using System;
using Godot;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Modding;

namespace CoopSolver;

[ModInitializer(nameof(Initialize))]
public static class ModEntry
{
    public static void Initialize()
    {
        var scene=(SceneTree)Engine.GetMainLoop();
        scene.ProcessFrame+=AfterModLoading;

        void AfterModLoading()
        {
            if(ModManager.State!=ModManagerState.Initialized)return;
            scene.ProcessFrame-=AfterModLoading;
            try{Advisor.Attach();}
            catch(Exception error){Log.Error("[CoopSolver] Startup failed: "+error);}
        }
    }
}
