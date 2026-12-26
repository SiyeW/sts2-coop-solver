using System;
using System.Collections.Generic;
using System.Linq;

using Godot;
using MegaCrit.Sts2.Core.Modding;

namespace CoopSolver;

internal sealed class CombatHud
{
    private const string Layout="user://coop-solver-hud.cfg";
    private static readonly Color TextColor=new("#f4f3e9"), Dim=new("#b7c9bd"), Accent=new("#efcc8e");
    private readonly Control root=new(){Name="CoopSolverHUD",MouseFilter=Control.MouseFilterEnum.Ignore};
    private readonly PanelContainer bar=new(){Name="HudBar",MouseFilter=Control.MouseFilterEnum.Stop};
    private readonly HBoxContainer openingRow=new(){Name="HudOpeningBest",MouseFilter=Control.MouseFilterEnum.Ignore};
    private readonly HBoxContainer liveRow=new(){Name="HudLiveBest",MouseFilter=Control.MouseFilterEnum.Ignore};
    private sealed class LossFlash
    {
        internal readonly StyleBoxFlat[] Fields=new StyleBoxFlat[3];
        private long seen=-1,end;
        private bool worsening;
        private Color lastColor;
        internal void Update(long revision,bool visible,long now,bool increased=false)
        {
            if(visible && seen>=0 && revision>seen){end=now+1000;worsening=increased;}
            if(!visible || revision<seen)end=0;
            seen=visible?revision:-1;
            float elapsed=Math.Clamp(1-(end-now)/1000f,0,1);
            float alpha=.42f*(1-elapsed*elapsed*elapsed);
            Color color=worsening?new(.93f,.36f,.36f,alpha):new(.48f,.85f,.68f,alpha);
            if(color==lastColor)return;
            lastColor=color;
            foreach(var field in Fields)field.BgColor=color;
        }
    }
    private readonly LossFlash openingFlash=new(),liveFlash=new();
    private bool? previousController;

    private readonly Label[] openingNumbers=new Label[6],liveNumbers=new Label[6];
    private readonly HBoxContainer allocation=new(),resources=new();
    private readonly HSlider openingShare=new(){Name="HudOpeningShare",MinValue=0,MaxValue=100,Step=1};
    private readonly Label opacityValue=Caption("",Dim,true);
    private readonly RichTextLabel openingCaption,liveCaption;
    private int displayedOpeningShare=-1;
    private readonly Window? nativeWindow;
    private readonly HudCanvas canvas;
    private readonly SceneTree tree;
    private readonly Font bodyFace,boldFace;
    private readonly PanelContainer tip=new(){Name="MetricDetail",Visible=false,MouseFilter=Control.MouseFilterEnum.Ignore};
    private readonly Label tipText=Caption("",TextColor,true);
    private readonly Dictionary<Control,(string Message,Label? Start,Label? Proof)> metricHints=new();
    private readonly PanelContainer settingsPanel=new(){Name="HudSettingsPanel",Visible=false};
    private readonly CheckBox serialMoves=new(){Name="HudSerialMoves",FocusMode=Control.FocusModeEnum.None};
    private readonly CheckBox keepEqualRoutes=new(){Name="HudKeepEqualRoutes",FocusMode=Control.FocusModeEnum.None,
        SizeFlagsHorizontal=Control.SizeFlags.ShrinkBegin};
    private readonly Button memoryPolicy=new(){Name="HudMemory",Flat=true};



    private readonly Panel pop=new(){Name="HudDetails",ClipContents=true};
    private readonly Dictionary<Label,List<Label>> seatCells=new();
    private readonly Dictionary<Label,Label> proofSlots=new();
    private readonly HSeparator beforeActions=ActionDivider(),afterActions=ActionDivider();
    private readonly HBoxContainer battleRecordDivider;
    private static HSeparator ActionDivider()
    {
        var line=new HSeparator{CustomMinimumSize=new(0,5)};
        line.AddThemeStyleboxOverride("separator",new StyleBoxLine{Thickness=1,Color=new Color("#9aafb83e")});
        return line;
    }
    private readonly RouteOutcomeView outcome=new();
    private (int Round,bool Live,bool Following)? graphWait;
    private long graphWaitSince;
    private readonly SearchProgressView progress;
    private readonly Action? historyChanged;
    private bool chartsOpen;
    private float chartWidth,chartHeaderHeight,overviewWidth;
    private Vector2 backSize;
    internal bool WantsHistory {get;private set;}
    private void RequestHistory(bool value)
    {
        if(WantsHistory==value)return;
        WantsHistory=value;historyChanged?.Invoke();
    }
    private VBoxContainer roster=>route.Roster;
    private readonly HudRouteView route=new();
    private readonly HudDependencyView graph=new();
    private readonly Action<int?>? requestGraph;
    private bool graphPreferenceKnown;
    private int? lastGraphRound;
    private readonly VBoxContainer col=new();
    private readonly HBoxContainer head=new();
    private readonly SearchWarnings warnings=new();
    private readonly HBoxContainer actionRow=new(){Name="HudActions",Alignment=BoxContainer.AlignmentMode.End};
    private readonly HBoxContainer settingsActions=new(){Name="HudSettingsActions"};
    private readonly Button mode=new(){Name="HudMode",Flat=true,FocusMode=Control.FocusModeEnum.None,IconAlignment=HorizontalAlignment.Right};
    private readonly InlineMenus menus;
    private readonly Button openingPots=new(){Name="HudOpeningPotions",Flat=true},livePots=new(){Name="HudLivePotions",Flat=true};
    private readonly Button autoplay,restart,solve,less,more,windowButton,settings,sourceButton,broadcastButton;
    private bool broadcastEnabled;
    private readonly Button hideResults,ownOnly,prevRound,nextRound;
    private bool soloPlayback,multiplayer;

    private readonly Label cpuValue=Caption("",Dim,small:true);
    private readonly TextureRect indicator=new(){MouseFilter=Control.MouseFilterEnum.Ignore,StretchMode=TextureRect.StretchModeEnum.KeepCentered};
    private readonly StyleBoxFlat panelStyle,shell;
    private bool pinned,held,ignoreHover,options;
    private float opacity=HudSurface.DefaultOpacityPercent/100f;
    private readonly HSlider opacitySlider=new(){Name="HudOpacity",MinValue=50,MaxValue=100,Step=1,CustomMinimumSize=new(78,20)};
    private readonly Label opacityCaption=Caption("",TextColor,small:true);
    private bool adjustingSlider;
    private Vector2 pressAt;
    private HudPlan? lastDetail;
    internal int SelectedRouteRound=>route.SelectedRound;
    private HudGraph? lastDetailGraph;
    private HudExecuted? lastDetailExecuted;
    private (uint Action,long Revision)? lastDetailInput;
    private string? lastDetailBoard;
    private int lastDetailCombatRound;
    private bool detailInitialized,lastDetailLive,lastDetailChoosing,choiceActive;
    private HudFrame? last;
    private HudBest? stableLiveNumbers,displayedLiveNumbers,displayedOpeningNumbers;
    private long stableLiveHistoryRevision=-1;
    private HudPlan? summaryPlan;
    internal void ResetLiveDisplay()
    {
        displayedOpeningNumbers=displayedLiveNumbers=stableLiveNumbers=null;summaryPlan=null;last=null;lastDetail=null;lastDetailGraph=null;lastDetailExecuted=null;detailInitialized=false;
        stableLiveHistoryRevision=-1;
        lastDetailInput=null;lastDetailBoard=null;lastDetailCombatRound=0;lastDetailChoosing=choiceActive=false;
        route.Reset();graph.Clear();outcome.Set(null);graphPreferenceKnown=false;
        graphWait=null;
        chartsOpen=false;outcome.Button.SetPressedNoSignal(false);progress.HideTip();progress.Set(null,null);RequestHistory(false);
    }
    internal void SuspendGraphRequest()
    {
        if(lastGraphRound==null)return;
        lastGraphRound=null;graphPreferenceKnown=false;requestGraph?.Invoke(null);
    }
    private int currentCombatRound;
    private const float DetailsWidth=475,PanelGap=9;
    // Keep the pin in the same viewport-relative position as numbers and plans change.
    // Reserve room to its right for a four-seat strip; this is not the rendered panel width.
    private const float PinRightMargin=720;
    private Vector2 PinTravel=>(root.Size-new Vector2(PinRightMargin,68)).Max(Vector2.Zero);
    private int fontSize=17;
    private Vector2? anchor;
    private Vector2 dragDelta;
    private bool dragging;
    private ulong localId;
    internal bool Visible=>root.Visible;
    internal bool Expanded=>pop.Visible;
    internal CombatHud(SceneTree tree,Action start,Action switchMode,Action window,Action hide,Action<bool>? selectLocal=null,Action? restartSearch=null,Action<bool,PotionCost?>? choosePotion=null,Action? playRoute=null,Window? nativeWindow=null,Action<bool>? setBroadcast=null,Action<int?>? requestGraph=null,Action? historyChanged=null)
    {
        this.requestGraph=requestGraph;this.historyChanged=historyChanged;
        this.nativeWindow=nativeWindow;this.tree=tree;
        var config=new ConfigFile();
        if(config.Load(Layout)==Error.Ok)
        {fontSize=Math.Clamp(config.GetValue("hud","font",17).AsInt32(),11,30);var savedAnchor=config.GetValue("hud","anchor",new Vector2(.98f,.12f)).AsVector2();
            if(!savedAnchor.IsEqualApprox(new(.98f,.12f)))anchor=savedAnchor.Clamp(Vector2.Zero,Vector2.One);pinned=config.GetValue("hud","pinned",false).AsBool();float legacy=config.GetValue("hud","opacity",.68f).AsSingle();
            int initial=config.HasSectionKey("hud","opacity")?
                (Mathf.IsEqualApprox(legacy,.68f)?75:Mathf.RoundToInt(legacy*100)):HudSurface.DefaultOpacityPercent;
            opacity=Math.Clamp(config.GetValue("hud","opacity_percent",initial).AsInt32(),50,100)/100f;}
        canvas=new HudCanvas(nativeWindow??tree.Root,root,bar,pop);root.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.TopLeft);
        bodyFace=HudTypography.Face();boldFace=HudTypography.Face(true);
        root.Theme=HudTypography.Theme(bodyFace);root.Hide();root.AddChild(bar);
        shell=Box("#101c23ce",7,2);
        shell.SetCornerRadiusAll(7);shell.SetBorderWidthAll(1);shell.BorderColor=new("#839a9c66");
        bar.AddThemeStyleboxOverride("panel",shell);
        var band=new HBoxContainer{MouseFilter=Control.MouseFilterEnum.Ignore};
        band.AddThemeConstantOverride("separation",5);bar.AddChild(band);
        var rows=new VBoxContainer{MouseFilter=Control.MouseFilterEnum.Ignore};
        rows.AddThemeConstantOverride("separation",1);band.AddChild(rows);
        rows.AddChild(openingRow);rows.AddChild(liveRow);
        BuildRow(openingRow,openingNumbers,openingFlash,Ui.Text("ui.013"));
        BuildRow(liveRow,liveNumbers,liveFlash,Ui.Text("ui.014"));
        var pinPanel=new PanelContainer{Name="HudPin",MouseFilter=Control.MouseFilterEnum.Ignore};
        pinPanel.AddThemeStyleboxOverride("panel",Box("#00000000",4,1));
        indicator.Texture=HudIcons.Pin;indicator.CustomMinimumSize=new(24,0);
        pinPanel.AddChild(indicator);band.AddChild(pinPanel);band.MoveChild(pinPanel,0);
        var ruleInk=new Color("#9aafb867");
        band.Draw+=()=>HudTypography.DrawVerticalRule(band,
            (pinPanel.GetRect().End.X+rows.Position.X)/2,band.Size.Y,ruleInk);
        band.SortChildren+=band.QueueRedraw;
        rows.Draw+=()=>{
            var first=openingRow.Visible?openingRow:liveRow;
            var totals=first.GetChild<Control>(4);
            if(totals.Visible)HudTypography.DrawVerticalRule(rows,totals.Position.X+2,rows.Size.Y,ruleInk);
        };
        openingRow.SortChildren+=rows.QueueRedraw;liveRow.SortChildren+=rows.QueueRedraw;
        if(nativeWindow==null)bar.GuiInput+=BarInput;
        else
        {
            pinPanel.GuiInput+=e=>{
                if(e is InputEventMouseButton {ButtonIndex:MouseButton.Left,Pressed:false})
                {
                    nativeWindow.AlwaysOnTop=!nativeWindow.AlwaysOnTop;
                    var cfg=new ConfigFile();cfg.Load("user://coop-solver-window.cfg");
                    cfg.SetValue("window","always_on_top",nativeWindow.AlwaysOnTop);cfg.Save("user://coop-solver-window.cfg");
                }
            };
            pinPanel.MouseFilter=Control.MouseFilterEnum.Stop;pinPanel.MouseDefaultCursorShape=Control.CursorShape.PointingHand;
        }
        root.AddChild(pop);panelStyle=Framed("#111c28","#657985",8,5);ApplyOpacity();
        progress=new SearchProgressView(root,()=>panelStyle.BgColor);
        pop.AddThemeStyleboxOverride("panel",panelStyle);pop.Hide();
        // The layout pass owns the shell rectangle. A queued minimum-size update
        // from new content must not resize the shell between two layout passes.
        pop.AddChild(col);col.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        col.OffsetLeft=panelStyle.GetMargin(Side.Left);col.OffsetTop=panelStyle.GetMargin(Side.Top);
        col.OffsetRight=-panelStyle.GetMargin(Side.Right);col.OffsetBottom=-panelStyle.GetMargin(Side.Bottom);
        col.AddThemeConstantOverride("separation",3);
        col.AddChild(head);
        solve=Btn("HudSolve","",start,head);solve.Icon=HudIcons.Start;solve.IconAlignment=HorizontalAlignment.Center;solve.CustomMinimumSize=new(30,HudTypography.ControlHeight);
        head.AddChild(mode);
        menus=new InlineMenus(root);
        void BindPots(Button button,bool live)
        {
            HudBest? Row()=>live?displayedLiveNumbers:displayedOpeningNumbers;
            var row=live?liveRow:openingRow;
            menus.BindOptions(button,row.GetChild<Control>(1),row.GetChild<Control>(2),bar,()=>Array.FindIndex(Row()?.Options??Array.Empty<PotionCost>(),o=>o.Key==Row()?.PotionKey),
                item=>{pinned=true;choosePotion?.Invoke(live,Row()?.Options?.FirstOrDefault(o=>o.Key==item.Key));});
        }
        BindPots(openingPots,false);BindPots(livePots,true);
        menus.Bind(mode,"HudViewMenu",new InlineMenus.Item[]{
            new(0,Ui.Text("ui.015"),"HudViewOpening"),new(1,Ui.Text("ui.016"),"HudViewLive")},
            ()=>last?.Live==true?1:0,id=>{if(last!=null && (id==1)!=last.Live)switchMode();});
        var roundSlot=new Control{CustomMinimumSize=new(114,30),MouseFilter=Control.MouseFilterEnum.Ignore};
        head.AddChild(roundSlot);roundSlot.AddChild(route.Round);route.Round.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        prevRound=Btn("HudPrevRound","",()=>route.MoveRound(-1),head);prevRound.Icon=HudIcons.Previous;prevRound.IconAlignment=HorizontalAlignment.Center;
        nextRound=Btn("HudNextRound","",()=>route.MoveRound(1),head);nextRound.Icon=HudIcons.Next;nextRound.IconAlignment=HorizontalAlignment.Center;
        prevRound.CustomMinimumSize=nextRound.CustomMinimumSize=new(30,HudTypography.ControlHeight);
        route.Picked+=_=>{
            if(lastDetail?.Party.Length<=1)return;
            lastDetailGraph=null;
            graph.Panel.Hide();
            graph.Clear();
            if(!route.ReviewingHistory)route.Scroll.Hide();
        };
        head.AddChild(outcome.Container);outcome.Container.SizeFlagsHorizontal=Control.SizeFlags.ExpandFill;
        outcome.Container.Alignment=BoxContainer.AlignmentMode.End;
        outcome.Button.Pressed+=()=>{
            chartsOpen=outcome.Button.ButtonPressed;
            if(chartsOpen)
            {
                chartWidth=pop.Size.X;
                chartHeaderHeight=head.Size.Y;
                backSize=outcome.Button.Size;
            }
            route.CloseOverview();
            RequestHistory(chartsOpen);
        };
        autoplay=Btn("HudAutoplay",Ui.Text("ui.017"),()=>playRoute?.Invoke(),actionRow,HudIcons.Play);
        autoplay.Hide();
        ownOnly=Btn("HudOwnOnly",Ui.Text("ui.018"),()=>{route.Filter(!route.OwnOnly);Save(filter:true);},actionRow,HudIcons.Filter);
        ownOnly.ToggleMode=true;
        route.Filter(config.GetValue("hud","own_only",false).AsBool());
        hideResults=Btn("HudHide",Ui.Text("ui.019"),hide,actionRow,HudIcons.EyeClosed);
        col.AddChild(roster);
        col.AddChild(route.Overview.Panel);
        route.Round.Pressed+=()=>overviewWidth=route.Overview.Panel.Visible?pop.Size.X:0;
        battleRecordDivider=HudTypography.SectionDivider(Ui.Text("route.battle_record"),Dim);
        battleRecordDivider.Name="HudBattleRecordDivider";
        battleRecordDivider.Hide();
        col.AddChild(beforeActions);col.AddChild(battleRecordDivider);col.AddChild(route.Scroll);
        col.AddChild(graph.Panel);col.AddChild(progress.Panel);
        col.AddChild(afterActions);col.AddChild(warnings.Panel);col.AddChild(actionRow);
        settings=Btn("HudOptions",Ui.Text("ui.025"),()=>options=!options,actionRow,HudIcons.Settings);settings.ToggleMode=true;
        col.AddChild(settingsPanel);settingsPanel.AddThemeStyleboxOverride("panel",HudSurface.Box("#242c3240","#839da755",7,3));
        var optionsList=new VBoxContainer();optionsList.AddThemeConstantOverride("separation",2);
        settingsPanel.AddChild(optionsList);optionsList.AddChild(settingsActions);
        keepEqualRoutes.Text=Ui.Text("settings.keep_equal_routes");
        serialMoves.Text=Ui.Text("settings.serial_moves");
        foreach(var option in new[]{keepEqualRoutes,serialMoves})
        {
            option.AddThemeFontOverride("font",HudTypography.Face());
            option.AddThemeFontSizeOverride("font_size",HudTypography.Detail);
            option.AddThemeColorOverride("font_color",TextColor);
            option.AddThemeColorOverride("font_hover_color",TextColor);
            option.AddThemeColorOverride("font_pressed_color",TextColor);
            option.AddThemeConstantOverride("h_separation",7);
            option.AddThemeIconOverride("unchecked",HudIcons.CheckboxOff);
            option.AddThemeIconOverride("checked",HudIcons.CheckboxOn);
            option.AddThemeIconOverride("unchecked_disabled",HudIcons.CheckboxOffDisabled);
            option.AddThemeIconOverride("checked_disabled",HudIcons.CheckboxOnDisabled);
            StyleButton(option);
            option.SizeFlagsHorizontal=Control.SizeFlags.ShrinkBegin;
        }
        serialMoves.SetPressedNoSignal(SearchCapacity.SerialPartyMoves);
        serialMoves.Toggled+=SearchCapacity.SetSerialPartyMoves;
        optionsList.AddChild(serialMoves);
        keepEqualRoutes.SetPressedNoSignal(SearchCapacity.KeepEqualRecommendations);
        keepEqualRoutes.Toggled+=SearchCapacity.SetKeepEqualRecommendations;
        optionsList.AddChild(keepEqualRoutes);
        optionsList.AddChild(resources);optionsList.AddChild(allocation);
        metricHints[serialMoves]=(Ui.Text("settings.serial_moves_hint"),null,null);
        metricHints[keepEqualRoutes]=(Ui.Text("settings.keep_equal_routes_hint"),null,null);
        sourceButton=new Button{Name="HudSource"};
        settingsActions.AddChild(sourceButton);sourceButton.AddThemeFontSizeOverride("font_size",HudTypography.Detail);
        menus.Bind(sourceButton,"HudSourceMenu",new InlineMenus.Item[]{
            new(0,Ui.Text("ui.020"),"HudSourceHost"),
            new(1,Ui.Text("ui.021"),"HudSourceLocal")},
            ()=>previousController==true?1:0,id=>{
                bool local=id==1;
                if(local!=previousController)selectLocal?.Invoke(local);
            });
        broadcastButton=new Button{Name="HudBroadcast"};
        settingsActions.AddChild(broadcastButton);broadcastButton.AddThemeFontSizeOverride("font_size",HudTypography.Detail);
        menus.Bind(broadcastButton,"HudBroadcastMenu",new InlineMenus.Item[]{
            new(1,Ui.Text("ui.022"),"HudBroadcastOn"),
            new(0,Ui.Text("ui.023"),"HudBroadcastOff")},
            ()=>broadcastEnabled?1:0,id=>setBroadcast?.Invoke(id==1));
        restart=Btn("HudRestart",Ui.Text("ui.026"),()=>restartSearch?.Invoke(),settingsActions,HudIcons.Restart);
        windowButton=Btn("HudWindow",Ui.Text("ui.024"),window,settingsActions,HudIcons.External);
        foreach(var row in new[]{actionRow,settingsActions})
        {
            row.AddThemeConstantOverride("separation",4);
            foreach(var button in row.GetChildren().OfType<Button>())button.SizeFlagsHorizontal=Control.SizeFlags.ExpandFill;
        }
        allocation.AddChild(Caption(Ui.Text("ui.027"),TextColor,true));
        opacityCaption.Text=Ui.Text("ui.028");

        openingCaption=AllocationCaption(Ui.Text("ui.029"));
        liveCaption=AllocationCaption(Ui.Text("ui.030"));
        allocation.AddChild(openingCaption);allocation.AddChild(openingShare);allocation.AddChild(liveCaption);
        StyleSlider(openingShare);
        openingShare.ValueChanged+=value=>SearchCapacity.SetOpeningPercent((int)value,persist:!adjustingSlider);
        openingShare.DragStarted+=()=>adjustingSlider=true;
        openingShare.DragEnded+=changed=>{adjustingSlider=false;if(changed)SearchCapacity.SetOpeningPercent((int)openingShare.Value);};
        resources.AddChild(Caption(Ui.Text("ui.031"),TextColor,true));resources.AddChild(memoryPolicy);
        memoryPolicy.AddThemeFontSizeOverride("font_size",HudTypography.Detail);
        memoryPolicy.AddThemeColorOverride("font_color",Dim);
        SearchCapacity.BindMemory(menus,memoryPolicy);
        resources.AddSpacer(false);

        var cpuGroup=new HBoxContainer();
        resources.AddChild(cpuGroup);
        cpuGroup.AddChild(Caption("CPU",TextColor,true));cpuGroup.AddChild(cpuValue);
        less=Btn("HudCpuLess","",()=>SearchCapacity.SetAndSave(SearchCapacity.Limit-1),cpuGroup);
        more=Btn("HudCpuMore","",()=>SearchCapacity.SetAndSave(SearchCapacity.Limit+1),cpuGroup);
        less.Icon=HudIcons.Minus;more.Icon=HudIcons.Plus;
        less.IconAlignment=more.IconAlignment=HorizontalAlignment.Center;
        less.CustomMinimumSize=more.CustomMinimumSize=new(HudTypography.ControlHeight,HudTypography.ControlHeight);
        var opacityGroup=new HBoxContainer();optionsList.AddChild(opacityGroup);
        opacityGroup.AddChild(opacityCaption);opacityGroup.AddChild(opacityValue);
        ReserveCaption(opacityValue,"100%");
        foreach(var row in new[]{allocation,resources,cpuGroup,opacityGroup})
            row.AddThemeConstantOverride("separation",4);
        opacityGroup.AddChild(opacitySlider);StyleSlider(opacitySlider);

        const string repository="https://github.com/SiyeW/sts2-coop-solver";
        var credits=new HBoxContainer{Name="HudSettingsCredits",Alignment=BoxContainer.AlignmentMode.Center};
        credits.AddThemeConstantOverride("separation",10);
        var manifest=ModManager.GetLoadedMods().FirstOrDefault(mod=>mod.manifest?.id=="CoopSolver")?.manifest;
        if(manifest?.version is {Length:>0} version)
        {
            var versionLabel=Caption(version[0] is 'v' or 'V'?version:"v"+version,Dim,small:true);
            versionLabel.Name="HudSettingsVersion";
            credits.AddChild(versionLabel);
        }
        var author=Caption(Ui.Text("settings.author",Ui.Language is "zhs" or "zht" or "jpn"?"司月":"4Y5"),Dim,small:true);
        author.Name="HudSettingsAuthor";
        credits.AddChild(author);
        credits.AddChild(SettingsLink("HudSettingsGitHub",Ui.Text("settings.project_github"),repository));
        credits.AddChild(SettingsLink("HudSettingsBugReport",Ui.Text("settings.bug_report"),repository+"/issues"));
        optionsList.AddChild(credits);

        tip.AddThemeStyleboxOverride("panel",HudSurface.Box("#101c23ff","#839a9c88",7,3));
        tip.AddChild(tipText);root.AddChild(tip);
        opacitySlider.SetValueNoSignal(Math.Round(opacity*100));
        opacitySlider.DragStarted+=()=>adjustingSlider=true;
        opacitySlider.DragEnded+=changed=>{adjustingSlider=false;if(changed)Save(tone:true);};
        opacitySlider.ValueChanged+=value=>{
            opacity=(float)value/100;ApplyOpacity();if(!adjustingSlider)Save(tone:true);
        };
    }
    private static Button SettingsLink(string name,string text,string uri)
    {
        var link=new Button
        {
            Name=name,Text=Ui.Punctuation(text),Icon=HudIcons.External,IconAlignment=HorizontalAlignment.Right,
            Flat=true,MouseDefaultCursorShape=Control.CursorShape.PointingHand,
            FocusMode=Control.FocusModeEnum.None,
            SizeFlagsVertical=Control.SizeFlags.ShrinkCenter,
        };
        link.AddThemeFontOverride("font",HudTypography.Face());
        link.AddThemeFontSizeOverride("font_size",HudTypography.Detail);
        link.AddThemeConstantOverride("h_separation",4);
        var surface=new StyleBoxEmpty();
        foreach(string state in new[]{"normal","hover","pressed","hover_pressed"})
            link.AddThemeStyleboxOverride(state,surface);
        link.AddThemeColorOverride("font_color",Dim);
        link.AddThemeColorOverride("icon_normal_color",Dim);
        foreach(string state in new[]{"hover","pressed","hover_pressed"})
        {
            link.AddThemeColorOverride("font_"+state+"_color",TextColor);
            link.AddThemeColorOverride("icon_"+state+"_color",TextColor);
        }
#if COOPSOLVER_GAME_STABLE
        link.Pressed+=()=>MegaCrit.Sts2.Core.Platform.PlatformUtil.OpenUrl(uri);
#else
        link.Pressed+=()=>MegaCrit.Sts2.Core.Modding.ModHelper.OpenLink(uri);
#endif
        return link;
    }
    private static void AlignFooter(HBoxContainer row)
    {
        float width=0;
        foreach(Button button in row.GetChildren())
            if(button.Visible)width=Math.Max(width,button.GetMinimumSize().X);
        foreach(Button button in row.GetChildren())
        {
            var size=new Vector2(width,button.CustomMinimumSize.Y);
            if(button.Visible && button.CustomMinimumSize!=size)button.CustomMinimumSize=size;
        }
    }

    private static void ReserveCaption(Label label,string widest)
    {
        var font=HudTypography.Face();
        label.CustomMinimumSize=new(Mathf.Ceil(font.GetStringSize(widest,fontSize:HudTypography.Detail).X),0);
    }
    private RichTextLabel AllocationCaption(string widest)
    {
        var label=new RichTextLabel
        {
            FitContent=true,ScrollActive=false,AutowrapMode=TextServer.AutowrapMode.Off,
            MouseFilter=Control.MouseFilterEnum.Ignore,SizeFlagsVertical=Control.SizeFlags.ShrinkCenter,
            CustomMinimumSize=new(Mathf.Ceil(bodyFace.GetStringSize(widest,fontSize:HudTypography.Detail).X),0)
        };
        label.AddThemeFontOverride("normal_font",bodyFace);
        label.AddThemeFontSizeOverride("normal_font_size",HudTypography.Detail);
        label.AddThemeColorOverride("default_color",Dim);
        label.AddThemeColorOverride("font_shadow_color",new Color("#100e0bc4"));
        label.AddThemeConstantOverride("shadow_offset_x",2);
        label.AddThemeConstantOverride("shadow_offset_y",1);
        return label;
    }
    private static void StyleSlider(HSlider slider)
    {
        slider.SizeFlagsVertical=Control.SizeFlags.ShrinkCenter;
        slider.SizeFlagsHorizontal=Control.SizeFlags.ExpandFill;
        slider.CustomMinimumSize=new(65,18);
        slider.AddThemeIconOverride("grabber",HudIcons.Thumb);slider.AddThemeIconOverride("grabber_highlight",HudIcons.Thumb);
        foreach(var (state,color) in new[]{("slider","#79919cab"),("grabber_area","#92bfb5e8"),("grabber_area_highlight","#afd2c9ff")})
        {
            var track=Box(color,0,2);track.SetCornerRadiusAll(2);
            slider.AddThemeStyleboxOverride(state,track);
        }
    }
    internal void SetPlayback(bool solo,bool active,bool available)
    {
        soloPlayback=solo;
        autoplay.Visible=soloPlayback && !multiplayer;autoplay.Disabled=!active && !available;
        autoplay.Text=active?Ui.Text("ui.032"):Ui.Text("ui.033");
        autoplay.Icon=active?HudIcons.Stop:HudIcons.Play;
    }
    private void ApplyOpacity()
    {
        panelStyle.BgColor=new Color(.054f,.083f,.11f,opacity);
        shell.BgColor=new Color(.063f,.11f,.137f,opacity);
        HudSurface.SetOpacity(opacity);
        opacityValue.Text=Math.Round(opacity*100)+"%";
    }
    internal static Label Caption(string text,Color color,bool small=false)
    {
        var label=new Label{Text=Ui.Punctuation(text),MouseFilter=Control.MouseFilterEnum.Ignore};
        label.CustomMinimumSize=new(0,small?HudTypography.DetailHeight:HudTypography.BodyHeight);label.VerticalAlignment=VerticalAlignment.Center;
        label.AddThemeColorOverride("font_color",color);
        label.AddThemeFontSizeOverride("font_size",small?HudTypography.Detail:HudTypography.Body);
        return label;
    }
    private static Button Btn(string name,string text,Action act,Control parent,Texture2D? icon=null)
    {
        var b=new Button{Name=name,Text=text,Icon=icon,IconAlignment=HorizontalAlignment.Right,Flat=true,FocusMode=Control.FocusModeEnum.None};
        b.AddThemeFontSizeOverride("font_size",HudTypography.Detail);StyleButton(b);
        b.ClipText=false;b.TextOverrunBehavior=TextServer.OverrunBehavior.NoTrimming;
        b.Pressed+=act;parent.AddChild(b);return b;
    }
    internal static StyleBoxFlat Framed(string fill,string border,int x,int y)
    {
        var box=Box(fill,x,y);box.SetBorderWidthAll(1);box.BorderColor=new(border);return box;
    }
    internal static void StyleButton(Button button,bool compact=false)
    {
        int x=compact?3:6,y=1;
        button.Flat=false;button.CustomMinimumSize=new(button.CustomMinimumSize.X,compact?20:HudTypography.ControlHeight);
        button.AddThemeStyleboxOverride("normal",HudSurface.Box("#80979b25","#93a9b087",x,y));
        button.AddThemeStyleboxOverride("hover",HudSurface.Box("#91b4bc48","#aec6cdbe",x,y));
        var selected=HudSurface.Box("#72bba758","#a4d2c3c4",x,y);
        button.AddThemeStyleboxOverride("pressed",selected);button.AddThemeStyleboxOverride("hover_pressed",selected);
        button.AddThemeStyleboxOverride("disabled",HudSurface.Box("#5d6c7318","#82939855",x,y));
    }
    internal const int TargetInset=4;
    private static StyleBoxFlat Stroke()
    {
        var s=Box("#28201a36",TargetInset,0);s.SetBorderWidthAll(1);s.BorderColor=new("#ffe0a5");s.SetCornerRadiusAll(3);return s;
    }
    internal static PanelContainer Outline(Label label,string tip)
    {
        var p=new PanelContainer{Name="HudKill",MouseFilter=Control.MouseFilterEnum.Pass};
        p.AddThemeStyleboxOverride("panel",Stroke());p.AddChild(label);return p;
    }
    internal static StyleBoxFlat Box(string color,int x,int y)
    {
        var s=new StyleBoxFlat{BgColor=new Color(color),AntiAliasing=true,AntiAliasingSize=1.0f,CornerDetail=12};s.SetCornerRadiusAll(5);
        s.SetContentMargin(Side.Left,x);s.SetContentMargin(Side.Right,x);s.SetContentMargin(Side.Top,y);s.SetContentMargin(Side.Bottom,y);return s;
    }
    private void Save(bool filter=false,bool tone=false)
    {
        var cfg=new ConfigFile();cfg.Load(Layout);
        if(filter)cfg.SetValue("hud","own_only",route.OwnOnly);
        else if(tone)cfg.SetValue("hud","opacity_percent",Mathf.RoundToInt(opacity*100));
        else
        {
            cfg.SetValue("hud","font",fontSize);
            if(anchor is {} preferred)cfg.SetValue("hud","anchor",preferred);
            cfg.SetValue("hud","pinned",pinned);
        }
        cfg.Save(Layout);
    }
    private Vector2 DefaultAnchor()
    {
        var topBar=MegaCrit.Sts2.Core.Nodes.NRun.Instance?.GlobalUi?.TopBar;
        if(topBar!=null && GodotObject.IsInstanceValid(topBar) && topBar.BossIcon is { } boss && boss.IsVisibleInTree())
        {
            var rect=root.GetGlobalTransform().AffineInverse()*boss.GetGlobalRect();
            return new(rect.End.X+12,Math.Max(0,rect.GetCenter().Y-bar.Size.Y/2));
        }
        return new(root.Size.X*.444f,9);
    }

    private void BarInput(InputEvent e)
    {
        if(e is InputEventMouseButton b)
        {
            if(b.Pressed && b.ButtonIndex is MouseButton.WheelUp or MouseButton.WheelDown)
            {fontSize=Math.Clamp(fontSize+(b.ButtonIndex==MouseButton.WheelUp?1:-1),11,30);Save();if(last!=null)Format(last,summaryPlan);bar.AcceptEvent();}
            else if(b.ButtonIndex==MouseButton.Left)
            {
                if(b.Pressed){held=true;dragging=false;pressAt=b.GlobalPosition/root.Scale;dragDelta=pressAt-bar.Position;}
                else if(held)
                {
                    if(!dragging){pinned=!pinned;ignoreHover=!pinned;pop.Visible=pinned;}
                    held=dragging=false;Save();
                }
                bar.AcceptEvent();
            }
        }
        if(e is InputEventMouseMotion motion && held)
        {
            if((motion.GlobalPosition/root.Scale).DistanceTo(pressAt)>=5)dragging=true;
            if(!dragging)return;
            var area=PinTravel.Max(Vector2.One);
            anchor=((motion.GlobalPosition/root.Scale-dragDelta)/area).Clamp(Vector2.Zero,Vector2.One);bar.AcceptEvent();
        }
    }
    private void BuildRow(HBoxContainer container,Label[] numbers,LossFlash flash,string title)
    {
        container.AddThemeConstantOverride("separation",2);
        for(int i=0;i<numbers.Length;i++)
        {
            var box=new PanelContainer{MouseFilter=Control.MouseFilterEnum.Ignore};
            var field=Box("#00000000",4,0);
            if(i is >=1 and <=3)
            {
                flash.Fields[i-1]=field;
                if(i<3){field.ExpandMarginRight=2;field.CornerRadiusTopRight=field.CornerRadiusBottomRight=0;}
                if(i>1)field.CornerRadiusTopLeft=field.CornerRadiusBottomLeft=0;
            }
            if(i==4)field.SetContentMargin(Side.Left,10);
            box.AddThemeStyleboxOverride("panel",field);container.AddChild(box);
            var label=Caption(i==0?title:"",TextColor);
            numbers[i]=label;
            if(i>=4)
            {
                // Fixed captions anchor the column. The numeric label takes up spare width on its left.
                var strip=new HBoxContainer{MouseFilter=Control.MouseFilterEnum.Ignore};
                strip.AddThemeConstantOverride("separation",HudTypography.FieldGap);box.AddChild(strip);
                label.HorizontalAlignment=HorizontalAlignment.Right;
                label.SizeFlagsHorizontal=Control.SizeFlags.ExpandFill;
                Label? marker=null,caption=null;
                if(i==4)
                {
                    marker=Caption("",Dim,small:true);
                    marker.Name="LossProof";marker.MouseFilter=Control.MouseFilterEnum.Pass;
                    marker.Hide();strip.AddChild(marker);proofSlots.Add(numbers[0],marker);
                    caption=Caption(Ui.Text("ui.034"),Dim,small:true);
                    strip.AddChild(caption);
                }
                strip.AddChild(label);
                if(i==5)strip.AddChild(Caption(Ui.Text("ui.036"),Dim,small:true));
                metricHints[strip]=(Ui.Text(i==4?"ui.037":"ui.039"),caption,marker);
            }
            else if(i==1)
            {
                var strip=new HBoxContainer{MouseFilter=Control.MouseFilterEnum.Ignore};strip.AddThemeConstantOverride("separation",3);
                box.AddChild(strip);strip.AddChild(label);seatCells.Add(label,new());
            }
            else if(i==2)
            {
                var strip=new HBoxContainer{MouseFilter=Control.MouseFilterEnum.Ignore};strip.AddThemeConstantOverride("separation",3);
                box.AddChild(strip);strip.AddChild(label);seatCells.Add(label,new());strip.AddChild(container==openingRow?openingPots:livePots);
            }
            else box.AddChild(label);
        }
    }
    private void FormatRow(Label[] row,HudBest? best,string name,bool hidden)
    {
        row[0].Text=name;
        // Older peers may include a preview endpoint even with no terminal outcome.
        if(best!=null && !best.GoalPending && best.Outcome is not ("胜" or "败"))
            best=best.WithoutRoute();
        var marker=proofSlots[row[0]];
        bool proven=!hidden && best is {MinimumLossProven:true} or {ZeroLossProven:true} or {HpLossProven:true};
        marker.Text=proven?"✓":"";
        marker.AddThemeColorOverride("font_color",proven?new Color("#a6edbd"):Dim);
        row[4].Text=best==null || best.WorkPending?Ui.Missing:Advisor.Compact(best.Visits);
        row[5].Text=best is {NativeRate:>0 and <10}
            ? best.NativeRate<0.1?"<0.1":best.NativeRate.ToString("0.#",System.Globalization.CultureInfo.InvariantCulture)
            : Advisor.Compact(best?.Rate??0);
        for(int i=1;i<4;i++)
            ((Control)(i==1?row[i].GetParent().GetParent():row[i].GetParent())).Visible=!hidden;
        var button=row==openingNumbers?openingPots:livePots;
        var options=best?.Options??Array.Empty<PotionCost>();
        button.Visible=!hidden && options.Length>0;
        if(button.Visible)
        {
            var items=options.Select((o,i)=>{
                var seats=best!.Party;
                InlineMenus.Value Chip(string value,int i)=>new(value,i<0 || seats.Length<2?null:HudRouteView.SeatColor(seats[i]).ToHtml(false),
                    i>=0 && seats.Length>1 && seats[i].Id==localId,
                    Prefix:seats.Length<2?null:i>=0?$"P{i+1}":Ui.Text("ui.040"));
                var losses=new List<InlineMenus.Value>();
                if(o.EnemyHp is int hp)losses.Add(new(Ui.Text("ui.041",hp)));
                else
                {
                    losses.Add(new(Ui.Text("ui.042"),Ink:TextColor,Padding:0));
                    if(o.SeatLoss is {} perSeat && perSeat.Length==seats.Length && seats.Length>0)
                        for(int seat=0;seat<seats.Length;seat++)
                        {
                            int loss=perSeat[seat];
                            losses.Add(new(loss.ToString(),seats.Length>1?HudRouteView.SeatColor(seats[seat]).ToHtml(false):null,
                                seats.Length>1 && seats[seat].Id==localId,HudTypography.LossInk(loss,HudTypography.Ink),Padding:6));
                        }
                    else losses.Add(new(o.Loss.ToString(),Ink:HudTypography.LossInk(o.Loss,HudTypography.Ink)));
                }
                var drugs=new List<InlineMenus.Value>();
                string BottleName(IGrouping<string,SpentPotion> group)
                {
                    var name=MegaCrit.Sts2.Core.Models.ModelDb.GetByIdOrNull<MegaCrit.Sts2.Core.Models.PotionModel>(
                        new MegaCrit.Sts2.Core.Models.ModelId("POTION",group.Key.Length==0?"UNKNOWN":group.Key))?.Title.GetFormattedText()??group.Key;
                    return (string.IsNullOrEmpty(name)?Ui.Text("ui.043"):name)+(group.Count()>1?" ×"+group.Count():"");
                }
                var byOwner=o.Bottles.ToLookup(b=>b.Id.Length==0?-1:Array.FindIndex(seats,s=>s.Id==b.Seat));
                foreach(int owner in Enumerable.Range(0,seats.Length).Append(-1))
                {
                    var names=byOwner[owner].GroupBy(b=>b.Id).Select(BottleName).ToArray();
                    if(names.Length==0)continue;
                    var text=string.Join(Ui.Text("ui.044"),names);
                    drugs.Add(Chip(text,owner));
                }
                if(drugs.Count==0)drugs.Add(new(Ui.Text("ui.045")));
                if(Ui.TrainingResult(o.Goal) is {} training)
                    drugs.Add(new(training,Ink:o.Goal is {TimedOut:true}?HudTypography.Loss:null));
                else if(Ui.RouteConsequence(o.Goal) is {} consequence)
                    drugs.Add(new(consequence,Ink:HudTypography.Loss));
                return new InlineMenus.Item(i,"",Key:o.Key,Left:losses.ToArray(),Right:drugs.ToArray());
            }).Prepend(new(-1,Ui.Text(options[0].EnemyHp.HasValue?"ui.047":options[0].Goal!=null?"route.auto_goal":"ui.048"),row==openingNumbers?"HudPotionAutoOpening":"HudPotionAutoLive",
                Left:null,Right:null)).ToArray();
            menus.Items(button,items);
        }
        if(hidden)return;
        var party=best?.Party??Array.Empty<HudSeat>();
        row[1].Text=party.Length==0?Ui.Text("ui.049"):Ui.Text("ui.050");
        SetSeatValues(row[1],party,false);
        row[2].Text=party.Length==0?Ui.Text("ui.051"):Ui.Text("ui.052");
        SetSeatValues(row[2],party,true);
        // The opening route can finish earlier than the actual fight.
        string turn=best?.End is int end && end<currentCombatRound
            ?Ui.Turn(end)
            :Ui.Text("route.turn_ratio",currentCombatRound,best?.End?.ToString(Ui.Culture)??Ui.Missing);
        string result=best?.GoalPending==true
            ?Ui.Text("route.goal_pending"):Ui.TrainingResult(best?.Goal)??Ui.Outcome(best?.Outcome);
        row[3].Text=turn+Ui.CaptionSuffix(turn,result);
    }
    private void SetSeatValues(Label heading,HudSeat[] party,bool potions)
    {
        var labels=seatCells[heading];
        var strip=heading.GetParent<HBoxContainer>();
        for(int i=0;i<Math.Max(labels.Count,party.Length);i++)
        {
            if(i==labels.Count)
            {
                var cell=Caption("",TextColor);cell.HorizontalAlignment=HorizontalAlignment.Center;
                var panel=new PanelContainer{MouseFilter=Control.MouseFilterEnum.Ignore,SizeFlagsVertical=Control.SizeFlags.ShrinkCenter};
                strip.AddChild(panel);strip.MoveChild(panel,i+1);panel.AddChild(cell);labels.Add(cell);
            }
            var value=labels[i];var wrap=value.GetParent<PanelContainer>();
            wrap.Visible=i<party.Length;
            if(!wrap.Visible)continue;
            var seat=party[i];value.Text=(potions?seat.Potions:seat.ToEnd)?.ToString()??Ui.Missing;
            bool lethal=!potions && seat.DiesAtEnd;
            wrap.AddThemeStyleboxOverride("panel",party.Length>1?HudRouteView.SeatBox(seat,6,0,lethal):
                HudSurface.Box("#00000000",lethal?"#ffe0a5":"",6,0));
            value.AddThemeFontOverride("font",bodyFace);
            var ink=potions?HudTypography.Ink:HudTypography.LossInk(seat.ToEnd,HudTypography.Ink);
            value.AddThemeColorOverride("font_color",ink);
            SeatUnderline(wrap,party.Length>1 && seat.Id==localId,ink);
        }
    }
    internal static void SeatUnderline(PanelContainer box,bool local,Color ink)
    {
        const string key="coop_local_underline";
        if(!box.HasMeta(key))
        {
            if(!local)return;
            box.Draw+=()=>{
                if(!box.GetMeta(key).AsBool())return;
                var style=box.GetThemeStylebox("panel") as StyleBoxFlat;
                float inset=style!=null?
                    Math.Max(style.CornerRadiusBottomLeft,style.CornerRadiusBottomRight):4;
                int border=style?.BorderWidthBottom??0;
                float y=box.Size.Y-(border>0?border+2:1);
                if(box.Size.X>2*inset)
                    box.DrawLine(new(inset,y),new(box.Size.X-inset,y),
                        box.GetMeta("coop_local_edge_ink").AsColor(),1);
            };
        }
        box.SetMeta(key,local);box.SetMeta("coop_local_edge_ink",ink);box.QueueRedraw();
    }
    private static HudBest? SummaryForPlan(HudBest? source,HudPlan? plan)
    {
        if(plan is {VerifiedPrefix:true})return source?.WithoutRoute();
        if(plan==null || plan.Outcome is not ("胜" or "败"))return source;
        var seats=plan.BattleParty??plan.Party;
        if(source is {} current && current.End==plan.End && current.Outcome==plan.Outcome &&
            current.Party.Length==seats.Length && current.Party.Zip(seats).All(pair=>
                pair.First.Id==pair.Second.Id && pair.First.ToEnd==pair.Second.ToEnd &&
                pair.First.Potions==pair.Second.Potions && pair.First.DiesAtEnd==pair.Second.DiesAtEnd))
            return source;
        return (source?.WithoutRoute()??new HudBest(0,null,0,plan.Start,null,Array.Empty<HudSeat>(),"")) with
            {End=plan.End,Outcome=plan.Outcome,Party=seats,Goal=plan.BattleGoal??plan.Goal};
    }

    private static HudBest? HoldLiveNumbers(HudBest? confirmed,HudBest? progress)=>confirmed==null?progress?.WithoutRoute():
        confirmed with {Rate=progress?.Rate??0,Visits=progress?.Visits??0,WorkPending=progress?.WorkPending??true,Checking=false};

    internal static HudBest CarryLossProof(HudBest? confirmed,HudBest result)
    {
        if(confirmed is not {MinimumLossProven:true} and not {ZeroLossProven:true} ||
            result.Round<confirmed.Round || result.Outcome!=confirmed.Outcome || result.Goal!=confirmed.Goal ||
            result.PotionKey!=confirmed.PotionKey || result.Party.Length==0 || result.Party.Length!=confirmed.Party.Length ||
            !result.Party.Zip(confirmed.Party).All(pair=>pair.First.Id==pair.Second.Id &&
                pair.First.ToEnd.HasValue && pair.First.ToEnd==pair.Second.ToEnd &&
                pair.First.Potions==pair.Second.Potions && pair.First.DiesAtEnd==pair.Second.DiesAtEnd))return result;
        return result with {MinimumLossProven=result.MinimumLossProven || confirmed.MinimumLossProven,
            ZeroLossProven=result.ZeroLossProven || confirmed.ZeroLossProven};
    }

    private void Format(HudFrame f,HudPlan? presented)
    {
        var single=f.State=="等待房主共享"?null:new HudBest(f.Visits,f.Pv,f.Rate,f.Round,f.Plan?.End,f.Plan?.Party??Array.Empty<HudSeat>(),f.Plan?.Outcome??"",
            Goal:f.Plan?.BattleGoal??f.Plan?.Goal);
        var opening=f.Hidden?single:f.Opening??(!f.Live?single:null);
        displayedOpeningNumbers=!f.Live?SummaryForPlan(opening,presented):opening;
        FormatRow(openingNumbers,displayedOpeningNumbers,f.Hidden?Ui.Text("ui.055"):Ui.Text("ui.056"),f.Hidden);
        int percent=f.OpeningShare??SearchCapacity.OpeningPercent;
        openingRow.Visible=f.Hidden || percent!=0;
        liveRow.Visible=!f.Hidden && percent!=100;
        if(!f.Hidden)
        {
            var realtime=f.Realtime??(f.Live?single:null);
            if(f.RouteDiverged)realtime=realtime?.WithoutRoute();
            if(f.RouteDiverged || f.LiveHistoryRevision!=stableLiveHistoryRevision ||
                f.State is "主机已关闭广播" or "等待房主共享")stableLiveNumbers=null;
            stableLiveHistoryRevision=f.LiveHistoryRevision;
            if(f.OpeningChoiceRoute)
                realtime=SummaryForPlan(realtime,f.Live?presented:null);
            else if(!f.RouteDiverged &&
                (f.TurnOpeningRoute || f.LiveHold is LiveRouteHold.Settling or LiveRouteHold.WaitingForHost))
            {
                // An animation-time plan can come from the next simulation root.
                // Keep the last confirmed outcome and proof together until the board is verified.
                realtime=HoldLiveNumbers(stableLiveNumbers,realtime);
            }
            else if(SummaryForPlan(realtime,f.Live?presented:null) is {End:not null,Outcome:"胜" or "败"} matching)
            {
                realtime=CarryLossProof(stableLiveNumbers,matching);
                if(f.LiveSettling && realtime.Options==null && stableLiveNumbers is {Options:{} retained} prior)
                    realtime=realtime with {Options=retained,PotionKey=prior.PotionKey};
                stableLiveNumbers=realtime;
            }
            else if(stableLiveNumbers!=null)
            {
                realtime=HoldLiveNumbers(stableLiveNumbers,realtime);
            }
            displayedLiveNumbers=realtime;
            FormatRow(liveNumbers,realtime,Ui.Text("ui.057"),false);
        }
        bool dual=openingRow.Visible && liveRow.Visible;
        var openingProof=proofSlots[openingNumbers[0]];
        var liveProof=proofSlots[liveNumbers[0]];
        float proofWidth=Math.Max(openingRow.Visible && openingProof.Text.Length>0?openingProof.GetMinimumSize().X:0,
            liveRow.Visible && liveProof.Text.Length>0?liveProof.GetMinimumSize().X:0);
        foreach(var marker in new[]{openingProof,liveProof})
        {
            marker.CustomMinimumSize=new(proofWidth,0);
            marker.Visible=proofWidth>0;
            marker.MouseFilter=marker.Text.Length==0?Control.MouseFilterEnum.Ignore:Control.MouseFilterEnum.Pass;
        }
        for(int field=1;field<=2;field++)
        {
            var a=seatCells[openingNumbers[field]];var b=seatCells[liveNumbers[field]];
            int count=Math.Max(a.Count,b.Count);
            for(int seat=0;seat<count;seat++)
            {
                var left=seat<a.Count && a[seat].GetParent<PanelContainer>().Visible?a[seat]:null;
                var right=seat<b.Count && b[seat].GetParent<PanelContainer>().Visible?b[seat]:null;
                float width=dual?Math.Max(left?.GetMinimumSize().X??0,right?.GetMinimumSize().X??0):0;
                if(left!=null)left.CustomMinimumSize=new(width,0);
                if(right!=null)right.CustomMinimumSize=new(width,0);
            }
        }
        for(int i=0;i<openingNumbers.Length;i++)
        {
            var a=openingRow.GetChild<Control>(i);var b=liveRow.GetChild<Control>(i);
            float width=dual?Math.Max(a.GetMinimumSize().X,b.GetMinimumSize().X):0;
            a.CustomMinimumSize=b.CustomMinimumSize=new(width,0);
        }
        float height=Math.Max(openingRow.GetMinimumSize().Y,liveRow.GetMinimumSize().Y);
        openingRow.CustomMinimumSize=liveRow.CustomMinimumSize=new(0,height);
        bar.ResetSize();
    }
    internal void TrackHover(Vector2 mouse)
    {
        var strip=bar.GetRect();var details=pop.GetRect();
        bool over=strip.HasPoint(mouse);
        if(!over)ignoreHover=false;
        bool within=over || pop.Visible && (details.HasPoint(mouse) || InlineMenus.InGap(mouse,strip,details) || menus.Contains(mouse));
        bool expand=nativeWindow!=null || !dragging && (pinned || adjustingSlider || !ignoreHover && within);
        pop.Visible=expand;
        bool resized=false;
        for(int i=4;i<openingNumbers.Length;i++)
        {
            bool visible=expand;
            var opening=openingRow.GetChild<Control>(i);
            var live=liveRow.GetChild<Control>(i);
            if(opening.Visible==visible && live.Visible==visible)continue;
            opening.Visible=live.Visible=visible;resized=true;
        }
        if(resized)bar.ResetSize();
    }
    internal void Remove(){RequestHistory(false);root.Hide();canvas.Remove();}
    internal void HideOverlay()
    {
        root.Hide();canvas.Hide();pop.Hide();menus.Close();tip.Hide();
        held=dragging=ignoreHover=false;
    }
    internal void Hide()
    {
        HideOverlay();previousController=null;ResetLiveDisplay();
    }
    internal void Update(HudFrame f,ulong me,bool host,bool canStart,int combatRound,bool guest=false,bool? broadcasting=null,
        IReadOnlyDictionary<uint,HudTargetLabel>? enemyNames=null,(uint Action,long Revision)? inputRevision=null,HudBattleRecord? battleRecord=null,bool locallyHidden=false)
    {
        // A follower can hide the presentation without changing the received route.
        hideResults.Disabled=guest && !host && f.Hidden;
        if(guest && !host && locallyHidden && !f.Hidden)
            f=new(f.Visits,null,0,"","",f.Live,f.Running,null,Hidden:true,Rate:f.Rate);
        root.Show();localId=me;
        if(opacity!=HudSurface.Opacity){opacity=HudSurface.Opacity;opacitySlider.SetValueNoSignal(Math.Round(opacity*100));ApplyOpacity();}
        root.Scale=Vector2.One*(fontSize/17f);
        var viewport=root.GetViewport();
        var logical=root.GetViewportRect().Size;
        var screenScale=root.Scale*HudCanvas.DeviceTransform(viewport).Scale;
        Vector2 PixelPosition(Vector2 point)=>screenScale.X>0 && screenScale.Y>0?(point*screenScale).Round()/screenScale:point;
        root.Size=logical/root.Scale;
        if(previousController!=host)
        {
            long resetAt=System.Environment.TickCount64;
            openingFlash.Update(0,false,resetAt);liveFlash.Update(0,false,resetAt);
            menus.SetReadOnly(openingPots,!host);menus.SetReadOnly(livePots,!host);
            previousController=host;ResetLiveDisplay();
        }
        var menu=f.Hidden || f.PotionMenu?.Round!=combatRound?null:f.PotionMenu;
        if(!f.Live && menu!=null)
        {
            var prompts=menu.Prompts.Where(prompt=>prompt.BeforeCombatActions).ToArray();
            menu=prompts.Length==0?null:menu with {Prompts=prompts};
        }
        bool nativeChoosing=(f.Live || f.ChoiceStatus!=ChoiceAdvice.Unknown) && !f.Hidden && NativeAutoMenu.SelectionVisible();
        if(nativeChoosing && menu!=null)menu=menu.VerifyLocalMenu(me);
        bool noChoiceHint=nativeChoosing && menu?.HasHint(me)!=true;
        bool trustedMenuRoute=f.CanCarryRoute && menu?.Prompts.Any(prompt=>prompt.Chooser==me)==true &&
            (f.Plan is {Party.Length:1} && f.Executed?.Round==combatRound ||
                f.Graphs?.Any(report=>report.Round==combatRound && report.Graph is {Conservative:false})==true);
        if(noChoiceHint && !trustedMenuRoute && !f.HasPendingChoice(me) && f.CarriedRoutes?.HasPendingChoice(me)!=true)
        {
            menu=null;
            f=f with {Plan=null,Realtime=f.Realtime?.WithoutRoute(),Graphs=null,RouteDiverged=false};
        }
        if(f.Hidden && last?.Hidden!=true){route.CloseOverview();lastDetail=null;lastDetailGraph=null;detailInitialized=false;route.Reset();outcome.Set(null);chartsOpen=false;outcome.Button.SetPressedNoSignal(false);}
        var mouse=root.GetLocalMousePosition();long now=System.Environment.TickCount64;
        void UpdateSummary(HudPlan? presented)
        {
            if(last!=f || combatRound!=currentCombatRound || !ReferenceEquals(presented,summaryPlan))
            {
                currentCombatRound=combatRound;summaryPlan=presented;
                Format(f,presented);
                last=f;
            }
            bar.Position=nativeWindow!=null?Vector2.Zero:PixelPosition(anchor is {} position?position*PinTravel:DefaultAnchor());
            openingFlash.Update(displayedOpeningNumbers?.LossRevision??0,!f.Hidden && openingRow.Visible && displayedOpeningNumbers!=null,now);
            liveFlash.Update(displayedLiveNumbers?.LossRevision??0,!f.Hidden && liveRow.Visible && displayedLiveNumbers!=null,now,
                displayedLiveNumbers?.LossIncreased==true);
        }
        bool choosing=nativeChoosing || menu?.HasHint(me)==true;
        var history=f.Live && !f.Hidden?battleRecord:null;
        if(choosing && !choiceActive && !route.HistorySelected)route.FollowCurrentRound();
        choiceActive=choosing;
        TrackHover(mouse);
        indicator.Modulate=(nativeWindow?.AlwaysOnTop??pinned)?Accent:new Color(.69f,.75f,.77f,.75f);
        if(!pop.Visible)menus.Close();
        if(!pop.Visible)
        {
            UpdateSummary(null);
            graphWait=null;
            tip.Hide();progress.HideTip();RequestHistory(false);graph.HideExpansion();warnings.HideExpansion();SuspendGraphRequest();canvas.Update(root,menus);return;
        }
        bool departed=f.Live && !f.Hidden && f.RouteDiverged;
        bool hostUnavailable=f.State is "主机已关闭广播" or "等待房主共享";
        bool sameInput=!f.Live || (inputRevision.HasValue && inputRevision==lastDetailInput && f.LiveBoard==lastDetailBoard);
        bool keepPreviousPlan=!choosing && !lastDetailChoosing && !f.Hidden && !hostUnavailable &&
            lastDetailLive==f.Live && (!f.Live || lastDetailCombatRound==combatRound) && sameInput;
        bool keepPendingPayload=keepPreviousPlan && f.LiveHold==LiveRouteHold.WaitingForPayload &&
            lastDetailGraph!=null && (!f.Live || f.LiveBoard!=null);
        // Older hosts omit their plan during native action settlement.
        bool keepLegacy=!nativeChoosing && f.LiveHold==LiveRouteHold.None && f.Live && !departed && !f.Hidden && !hostUnavailable && f.Plan==null &&
            (f.Realtime?.Checking==true || f.State.StartsWith("等待实战结算",StringComparison.Ordinal));
        bool keepOpening=keepPreviousPlan && !f.Live && lastDetailGraph!=null &&
            (f.LiveSettling || f.LiveHold is LiveRouteHold.Settling or LiveRouteHold.WaitingForPayload);
        bool keepSettling=!nativeChoosing && menu==null && f.CanCarryRoute && lastDetailLive &&
            f.LiveHold==LiveRouteHold.Settling && lastDetailCombatRound==combatRound;
        var p=departed?null:f.Plan??(keepOpening || keepPendingPayload || keepSettling || keepLegacy && lastDetailLive?lastDetail:null);
        if(departed && lastDetail!=null)
        {
            if(history==null)route.CloseOverview();
            graph.Clear();
        }
        bool showCharts=chartsOpen && !f.Hidden;
        head.CustomMinimumSize=new(0,showCharts?chartHeaderHeight:0);
        string? status=f.State=="主机已关闭广播"?Ui.Text("extra.host_disabled"):
            hostUnavailable || f.Live && (f.LiveHold is LiveRouteHold.WaitingForHost or LiveRouteHold.WaitingForPayload)
                ?nativeChoosing?Ui.Text("status.020"):null:
            noChoiceHint?f.ChoiceStatus switch {
                ChoiceAdvice.Unknown=>Ui.Text("status.049"),
                ChoiceAdvice.NoRecommendation=>Ui.Text("notice.choice_no_route"),
                _=>null
            }:
            f.Live && f.LiveHold==LiveRouteHold.Unverified && f.Warnings is not {Length:>0} && f.SearchError==null?Ui.Text("status.044"):
            departed?Ui.Text("ui.058"):null;
        RequestHistory(showCharts);
        progress.Panel.Visible=showCharts;
        progress.Set(showCharts?f.History:null,p?.Party);
        multiplayer=guest || broadcasting.HasValue || (p?.Party.Length??menu?.Party.Length??0)>1;
        int graphRound=route.RoundFor(p,f.Round,f.Live?combatRound:0);
        bool reviewing=history!=null && route.HistorySelected;
        bool serial=multiplayer && f.SerialPartyMoves;
        int? wantedGraph=!serial && multiplayer && p!=null && !f.Hidden && !reviewing && HudRouteView.HasRound(p,graphRound)?graphRound:null;
        if(!graphPreferenceKnown || wantedGraph!=lastGraphRound)
        {
            graphPreferenceKnown=true;lastGraphRound=wantedGraph;requestGraph?.Invoke(wantedGraph);
        }
        var report=wantedGraph.HasValue?f.Graphs?.FirstOrDefault(entry=>entry.Round==graphRound):null;
        bool building=report?.Updating==true && f.Plan!=null;
        bool graphPending=wantedGraph.HasValue && report==null;
        var certified=report?.Graph is {Conservative:false} proof?proof:null;
        bool waitForGraph=building || graphPending;
        HudFrame? displayedCarry=null;
        bool keepUntilGraphReady=keepPreviousPlan && (!f.Live || !f.LiveSettling && f.LiveHold==LiveRouteHold.None);
        if(!serial && certified==null && keepSettling && ReferenceEquals(p,lastDetail) && lastDetailGraph?.Round==graphRound)
            certified=lastDetailGraph;
        if(certified==null && (waitForGraph || report?.GraphOmitted==true) && !choosing && !departed &&
            f.CarriedRoutes is {Plan:{} carriedPlan} carry &&
            carry.Graphs?.FirstOrDefault(entry=>entry.Round==graphRound)?.Graph is {Conservative:false} carryGraph)
        {
            p=carriedPlan;
            certified=carryGraph;
            displayedCarry=carry;
        }
        if(certified==null && (waitForGraph || report?.GraphOmitted==true) && p!=null && lastDetail!=null &&
            (ReferenceEquals(p,lastDetail) || keepUntilGraphReady) &&
            lastDetailLive==f.Live && lastDetailGraph?.Round==graphRound)
        {
            // Keep the plan and its verified graph together while replacing this round.
            p=lastDetail;
            certified=lastDetailGraph;
        }
        UpdateSummary(showCharts?null:p);
        if(status==null && p?.Steps.Split('\n',2)[0].Contains("供对照")==true)status=Ui.Text("ui.101");
        outcome.Set(p,status!=null,showCharts,backSize);
        var executed=f.Live?(ReferenceEquals(p,f.Plan)?f.Executed:
            displayedCarry!=null?displayedCarry.Executed:
            ReferenceEquals(p,lastDetail) && lastDetailLive?lastDetailExecuted:null):null;
        lastDetailExecuted=executed;
        var liveNames=f.Live?enemyNames:null;
        if(!ReferenceEquals(p,lastDetail) || !detailInitialized || lastDetailLive!=f.Live)
        {
            detailInitialized=true;lastDetail=p;lastDetailLive=f.Live;
        }
        if(ReferenceEquals(p,f.Plan) || displayedCarry!=null)
        {
            lastDetailInput=inputRevision;lastDetailBoard=f.LiveBoard;
            lastDetailCombatRound=combatRound;lastDetailChoosing=choosing;
        }
        var preview=building && ReferenceEquals(p,f.Plan) && report?.Graph is {Conservative:true} partialGraph
            ?partialGraph:null;
        var displayGraph=certified??preview??(report?.OriginalOrderVerified==true && p!=null
            ?RouteGraphBook.OrderedView(p,graphRound):null);
        bool orderedOnly=serial || displayGraph==null && report?.OriginalOrderVerified==true;
        var shownMenu=menu?.Round==graphRound?menu:null;
        lastDetailGraph=certified;
        var routeFrame=displayedCarry??f;
        ulong[] ended=f.Live?routeFrame.ReadyEnds??Array.Empty<ulong>():Array.Empty<ulong>();
        route.SetFrame(p,f.Round,me,history,orderedOnly,liveNames,combatRound,shownMenu,
            f.Live?routeFrame.ReadyRound:0,ended,executed,displayGraph,f.Live);
        bool overview=route.Overview.Panel.Visible;
        bool details=!showCharts && !f.Hidden && (route.ReviewingHistory?route.HistorySelected:!departed);
        bool navigation=!showCharts && !f.Hidden && (details || history!=null) && route.RoundCount>0;
        prevRound.Disabled=route.RoundIndex<=0;
        nextRound.Disabled=route.RoundIndex+1>=route.RoundCount;
        autoplay.Visible=soloPlayback && !multiplayer;
        ownOnly.Visible=multiplayer;
        ownOnly.Disabled=!details || p==null && shownMenu==null || orderedOnly || route.ReviewingHistory;
        ownOnly.SetPressedNoSignal(route.OwnOnly && !orderedOnly);
        head.Visible=!f.Hidden || host;
        prevRound.Visible=nextRound.Visible=route.Round.GetParent<Control>().Visible=navigation;
        outcome.Container.Visible=!f.Hidden;
        restart.Visible=host;
        hideResults.Text=f.Hidden?Ui.Text("ui.060"):Ui.Text("ui.061");
        hideResults.Icon=f.Hidden?HudIcons.EyeOpen:HudIcons.EyeClosed;
        roster.Visible=details && !overview && roster.GetChildCount()>0;
        route.Scroll.Visible=details && !overview && route.Count>0 &&
            (route.ReviewingHistory || !multiplayer || orderedOnly || route.OwnOnly && (displayGraph!=null || shownMenu!=null));
        var visibleGraph=displayGraph??(multiplayer && !orderedOnly && shownMenu!=null?
            new HudGraph(graphRound,shownMenu.Party,Array.Empty<HudGraphAction>(),Array.Empty<RouteDependencies.Edge>()):null);
        bool showGraph=details && !route.ReviewingHistory && !route.OwnOnly && !overview && visibleGraph!=null;
        graph.Update(visibleGraph,p,graphRound,me,readyRound:f.Live?f.ReadyRound:0,ready:ended,
            enemyNames:graphRound==combatRound?liveNames:null,progress:executed,menu:shownMenu);
        graph.Panel.Visible=showGraph && graph.HasActions;
        bool endedTurn=f.Live && f.ReadyRound==graphRound && p is {Party.Length:>0} && p.Party.All(seat=>ended.Contains(seat.Id));
        bool following=!host && guest;
        bool pendingGraph=report?.Computing==true || !serial && following &&
            (graphPending || f.LiveHold==LiveRouteHold.WaitingForPayload);
        (int Round,bool Live,bool Following)? wait=details && !route.ReviewingHistory && !overview && !endedTurn && !hostUnavailable &&
            f.LiveHold!=LiveRouteHold.Unverified && pendingGraph?(graphRound,f.Live,following):null;
        if(wait!=graphWait){graphWait=wait;graphWaitSince=now;}
        var graphStatus=wait!=null && (preview!=null || now-graphWaitSince>=250)?
            Ui.Text(following?"route.graph_syncing":"route.graph_calculating"):null;
        warnings.Set(f,status,graphStatus);
        battleRecordDivider.Visible=route.Scroll.Visible && route.ReviewingHistory;
        bool hasActions=showCharts || route.Scroll.Visible || graph.Panel.Visible;
        afterActions.Visible=hasActions || warnings.Panel.Visible;
        beforeActions.Visible=hasActions && !battleRecordDivider.Visible;
        solve.Visible=host;mode.Visible=!f.Hidden;mode.Disabled=!host;
        solve.Icon=f.Running?HudIcons.Pause:HudIcons.Start;
        solve.Disabled=!canStart && !f.Running;
        sourceButton.Visible=guest;broadcastButton.Visible=broadcasting.HasValue;broadcastEnabled=broadcasting==true;
        settingsPanel.Visible=options;settings.SetPressedNoSignal(options);
        allocation.Visible=resources.Visible=host;
        serialMoves.Visible=multiplayer && host;
        serialMoves.SetPressedNoSignal(SearchCapacity.SerialPartyMoves);
        keepEqualRoutes.Visible=host;
        keepEqualRoutes.SetPressedNoSignal(SearchCapacity.KeepEqualRecommendations);
        windowButton.Visible=nativeWindow==null;
        AlignFooter(actionRow);
        if(options)AlignFooter(settingsActions);
        int opening=SearchCapacity.OpeningPercent;openingShare.SetValueNoSignal(opening);
        if(displayedOpeningShare!=opening)
        {
            displayedOpeningShare=opening;
            openingCaption.Text=Ui.Text("ui.064",opening);
            liveCaption.Text=Ui.Text("ui.065",100-opening);
        }
        cpuValue.Text=$"{SearchCapacity.Limit}/{SearchCapacity.Available}";
        less.Disabled=SearchCapacity.Limit<=1;more.Disabled=SearchCapacity.Limit>=SearchCapacity.Available;
        if(nativeWindow!=null)
        {
            float panelTop=bar.GetRect().End.Y+PanelGap;
            if(overview)FitRoundOverview(root.Size.Y-panelTop);
            var usable=DisplayServer.ScreenGetUsableRect(nativeWindow.CurrentScreen);
            var need=Mathf.CeilToInt(Math.Max(bar.Size.X,col.GetCombinedMinimumSize().X+20)*root.Scale.X);
            var minimum=new Vector2I(Math.Min(usable.Size.X,Math.Max(500,need)),Math.Min(usable.Size.Y,390));
            if(!showCharts && nativeWindow.MinSize!=minimum)nativeWindow.MinSize=minimum;
            pop.Position=new(0,panelTop);
            route.SizeForWidth(root.Size.X-panelStyle.GetMinimumSize().X);
            warnings.SizeForWidth(root.Size.X-panelStyle.GetMinimumSize().X);
            pop.Size=new(showCharts?Math.Min(root.Size.X,chartWidth):root.Size.X,Math.Max(0,root.Size.Y-pop.Position.Y));
        }
        else
        {
            float above=bar.Position.Y,below=root.Size.Y-bar.GetRect().End.Y;
            float available=Math.Max(0,Math.Max(above,below)-PanelGap);
            if(overview)FitRoundOverview(available);
            float contentWidth=overview?0:graph.Panel.Visible?graph.IdealWidth:route.IdealWidth;
            float desiredWidth=Math.Max(DetailsWidth,Math.Max(col.GetCombinedMinimumSize().X,contentWidth)+20);
            float roomToRight=root.Size.X-bar.Position.X;
            float width=Math.Min(root.Size.X,showCharts?chartWidth:overview?
                Math.Max(overviewWidth,desiredWidth):Math.Min(desiredWidth,Math.Max(DetailsWidth,roomToRight)));
            route.SizeForWidth(width-panelStyle.GetMinimumSize().X);
            warnings.SizeForWidth(width-panelStyle.GetMinimumSize().X);
            var items=col.GetChildren().OfType<Control>().Where(control=>control.Visible).ToArray();
            float desired=items.Sum(control=>ReferenceEquals(control,graph.Panel)?graph.ContentHeight:
                ReferenceEquals(control,route.Scroll)?route.ContentHeight:ReferenceEquals(control,progress.Panel)?
                SearchProgressView.PreferredHeight:control.GetCombinedMinimumSize().Y)
                +Math.Max(0,items.Length-1)*col.GetThemeConstant("separation")+panelStyle.GetMinimumSize().Y;
            if(graph.Panel.Visible)graph.SetScrollOverflow(desired>available);
            if(route.Scroll.Visible)route.Scroll.VerticalScrollMode=desired>available?
                ScrollContainer.ScrollMode.Reserve:ScrollContainer.ScrollMode.Disabled;
            float fullHeight=screenScale.Y>0?Mathf.Ceil(desired*screenScale.Y)/screenScale.Y:desired;
            pop.Size=new(PixelPosition(new(width,0)).X,Math.Min(available,fullHeight));
            bool belowBar=below>=above;
            int headerIndex=belowBar?0:col.GetChildCount()-1;
            if(head.GetIndex()!=headerIndex)col.MoveChild(head,headerIndex);
            pop.Position=PixelPosition(new(Math.Clamp(bar.Position.X,0,Math.Max(0,root.Size.X-pop.Size.X)),
                belowBar?bar.GetRect().End.Y+PanelGap:Math.Max(0,above-pop.Size.Y-PanelGap)));
        }
        menus.Refresh();warnings.UpdateHover(root,mouse,!menus.Visible);graph.UpdateHover(root,mouse,graph.Panel.Visible && !menus.Visible);progress.Hover(root,mouse,showCharts && !menus.Visible);UpdateHint(mouse);canvas.Update(root,menus);
    }

    private void FitRoundOverview(float available)
    {
        float otherContent=col.GetCombinedMinimumSize().Y-route.Overview.Panel.GetCombinedMinimumSize().Y;
        route.Overview.FitHeight(available-otherContent-panelStyle.GetMinimumSize().Y);
    }
    internal void UpdateHint(Vector2 mouse)
    {
        if(menus.Visible || !pop.Visible){tip.Hide();return;}
        Rect2 Rect(Control c)=>root.GetGlobalTransform().AffineInverse()*c.GetGlobalRect();
        foreach(var (strip,metric) in metricHints)
        {
            if(!strip.IsVisibleInTree() || !Rect(strip).HasPoint(mouse))continue;
            string hint=metric.Message;
            if(metric.Start is {} caption && mouse.X<Rect(caption).Position.X)
            {
                if(metric.Proof is not {Visible:true,Text:"✓"} proof || !Rect(proof).HasPoint(mouse))continue;
                var shown=ReferenceEquals(proof,proofSlots[openingNumbers[0]])?displayedOpeningNumbers:displayedLiveNumbers;
                hint=Ui.Text(shown is {HpLossProven:true,MinimumLossProven:false}?
                    "proof.minimum_hp_loss":"proof.minimum_loss");
            }
            if(!tip.Visible || tipText.Text!=hint){tipText.Text=hint;tip.Show();tip.ResetSize();tip.MoveToFront();}
            var r=strip is CheckBox?Rect(strip):bar.GetRect();
            float above=r.Position.Y-tip.Size.Y-2;
            tip.Position=new(Math.Clamp(Rect(strip).Position.X,0,Math.Max(0,root.Size.X-tip.Size.X)),
                Math.Clamp(above>=0?above:r.End.Y+2,0,Math.Max(0,root.Size.Y-tip.Size.Y)));
            return;
        }
        tip.Hide();
    }
}
