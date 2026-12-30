using System;
using Godot;
using STS2RitsuLib;
using STS2RitsuLib.Settings;
using MegaCrit.Sts2.Core.Multiplayer;

namespace CoopSolver;

internal sealed partial class Advisor
{
    private const string ConfigPath="user://coop-solver-window.cfg";
    private bool enabled=true,active;
    private MegaCrit.Sts2.Core.Combat.CombatState? suspendedRoom;
    private int suspendedHp;
    private void InstallSettings()
    {
        var config=new ConfigFile();
        if(config.Load(ConfigPath)==Error.Ok)enabled=config.GetValue("general","enabled",true).AsBool();
        menuObserver=enabled?this:null;
        try{RegisterSettings();}
        catch(Exception e){GD.PrintErr("[CoopSolver] Settings: "+e);}
    }

    private void RegisterSettings()
    {
        var binding=ModSettingsBindings.Callback<bool>("CoopSolver","enabled",()=>enabled,value=>enabled=value,SaveEnabled);
        RitsuLibFramework.RegisterModSettings("CoopSolver",page=>page
            .WithTitle(ModSettingsText.Literal("CoopSolver"))
            .WithModDisplayName(ModSettingsText.Literal("CoopSolver"))
            .AddSection("general",section=>section.AddToggle("enabled",
                ModSettingsText.Dynamic(()=>Ui.Text("settings.enabled")),
                ModSettingsBindings.WithDefault(binding,()=>true),
                ModSettingsText.Dynamic(()=>Ui.Text("settings.enabled_help")))));
    }

    private void SaveEnabled()
    {
        var config=new ConfigFile();
        var status=config.Load(ConfigPath);
        if(status!=Error.Ok && status!=Error.FileNotFound){GD.PrintErr("[CoopSolver] Settings: "+status);return;}
        config.SetValue("general","enabled",enabled);
        status=config.Save(ConfigPath);
        if(status!=Error.Ok)GD.PrintErr("[CoopSolver] Settings: "+status);
    }

    private bool ApplyEnabled()
    {
        if(!active && suspendedRoom!=null)
        {
            var combat=MegaCrit.Sts2.Core.Combat.CombatManager.Instance;
            if(!combat.IsInProgress || !ReferenceEquals(combat.DebugOnlyGetState(),suspendedRoom))
            {
                suspendedRoom=null;
                WatchHealth(null);
            }
        }
        if(active==enabled)return active;
        if(enabled)
        {
            menuObserver=this;
            OpeningWarmup.Start();
            nextCheck=nextHud=0;
            return active=true;
        }

        suspendedRoom=observedBoard;
        suspendedHp=battleStartHp;
        menuObserver=null;
        StopPlayback();
        if(hudNet is NetHostGameService {IsConnected:true} host && hudFrame is {} frame && broadcastRoutes)
        {
            try{share?.Host(host,frame,System.Environment.TickCount64,broadcast:false);}
            catch(Exception e){GD.PrintErr("[CoopSolver] Stop sharing: "+e.Message);}
        }
        requested=switchRequested=false;
        window?.Remove();window=null;
        hud?.Hide();hud?.Remove();hud=null;
        combatHighlights?.Clear();
        WatchNativeInput(null);
        ClearOpeningMenu();openingMenuRoom=null;
        TickHud(disabling:true);
        ObserveOpening(null,false);
        retainedOpening=null;
        ClearTree();liveAdvisor!.ClearTree();
        InteractiveSearch.Dispatcher.Split(false);
        active=false;
        return false;
    }
}
