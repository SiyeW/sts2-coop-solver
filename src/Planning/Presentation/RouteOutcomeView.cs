using Godot;
using System.Linq;

namespace CoopSolver;

internal sealed class RouteOutcomeView
{
    internal const int TextInset=7;
    internal readonly HBoxContainer Container=new(){Name="RouteResultBlocks",MouseFilter=Control.MouseFilterEnum.Pass};
    internal readonly Button Button=new(){Name="HudRouteOutcome",ToggleMode=true,FocusMode=Control.FocusModeEnum.None,
        MouseDefaultCursorShape=Control.CursorShape.PointingHand};
    private readonly HBoxContainer values=new(){MouseFilter=Control.MouseFilterEnum.Ignore};
    private readonly Label result,enemy,consequence;
    private HudPlan? currentPlan;
    private bool currentStatusOnly;
    private bool currentCharts;
    private string? currentLanguage;

    internal RouteOutcomeView()
    {
        Container.AddChild(Button);
        var normal=HudSurface.Box("#70959f36","",TextInset,2);
        var highlight=HudSurface.Box("#70959f62","#acc9d28a",TextInset,2);
        Button.AddThemeStyleboxOverride("normal",normal);
        Button.AddThemeStyleboxOverride("disabled",normal);
        Button.AddThemeStyleboxOverride("hover",highlight);
        Button.AddThemeStyleboxOverride("pressed",highlight);
        Button.AddThemeStyleboxOverride("hover_pressed",highlight);
        Button.AddThemeStyleboxOverride("focus",new StyleBoxEmpty());
        Button.AddThemeFontSizeOverride("font_size",HudTypography.Body);
        foreach(var color in new[]{"font_color","font_hover_color","font_pressed_color","font_hover_pressed_color"})
            Button.AddThemeColorOverride(color,HudTypography.Ink);
        Button.AddChild(values);
        values.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        values.OffsetLeft=TextInset;values.OffsetRight=-TextInset;values.OffsetTop=2;values.OffsetBottom=-2;
        values.AddThemeConstantOverride("separation",6);
        values.MinimumSizeChanged+=SizeButton;
        result=AddValue("ResultValue");enemy=AddValue("EnemyHpValue");
        consequence=AddValue("RouteConsequence");
        consequence.AddThemeColorOverride("font_color",HudTypography.Loss);
        consequence.Hide();
    }

    private Vector2 backSize;
    private void SizeButton()=>Button.CustomMinimumSize=values.Visible?
        values.GetCombinedMinimumSize()+new Vector2(2*TextInset,4):
        currentCharts?backSize.Max(new Vector2(0,HudTypography.ControlHeight)):new(30,HudTypography.ControlHeight);

    private Label AddValue(string name)
    {
        var label=CombatHud.Caption("",new("#eef1e9"));label.Name=name;
        values.AddChild(label);return label;
    }

    internal static bool HasRoute(HudPlan? plan)=>plan!=null && plan.Steps.Split('\n',2)[0] is var title &&
        !title.Contains("待复核") && !title.Contains("待复算");

    internal void Set(HudPlan? plan,bool statusOnly=false,bool charts=false,Vector2 chartButtonSize=default)
    {
        if(ReferenceEquals(currentPlan,plan) && currentStatusOnly==statusOnly && currentCharts==charts &&
            currentLanguage==Ui.Language && backSize==chartButtonSize)return;
        currentPlan=plan;currentStatusOnly=statusOnly;currentCharts=charts;currentLanguage=Ui.Language;backSize=chartButtonSize;
        Button.Text=charts?Ui.Text("ui.099"):"";
        bool hasRoute=HasRoute(plan);
        string? outcome=plan?.Outcome;
        bool showResult=hasRoute && !statusOnly && outcome is "胜" or "败";
        Button.Visible=charts || hasRoute;
        values.Visible=showResult && !charts;
        Button.Icon=hasRoute && !values.Visible && !charts?HudIcons.Chart:null;
        Button.IconAlignment=HorizontalAlignment.Center;
        Button.TooltipText=Button.Icon!=null?Ui.Text("ui.112"):"";
        if(!values.Visible)
        {
            result.Text=enemy.Text="";
            consequence.Hide();
            SizeButton();return;
        }
        bool won=outcome=="胜";
        var goal=won?(plan?.BattleGoal??plan?.Goal):null;
        result.Text=Ui.TrainingResult(goal)??Ui.Text(won?"ui.103":"ui.104");
        consequence.Text=Ui.RouteConsequence(goal)??"";
        consequence.Visible=consequence.Text.Length>0;
        result.Modulate=won && goal is not {TimedOut:true}?new Color("#a6edbd"):HudTypography.Loss;
        var last=plan?.EndEnemyHp;
        if(last==null && plan?.Rounds is {} rounds)
            foreach(var round in rounds)if(round.Round==plan.End && round.EnemyHp.HasValue)last=round.EnemyHp;
        int? loss=plan?.TeamLoss;
        if(loss==null && plan?.Party is {Length:>0} seats && seats.All(s=>s.ToEnd.HasValue))loss=seats.Sum(s=>s.ToEnd!.Value);
        enemy.Text=won?(loss<0?Ui.Text("ui.078",-loss):Ui.Text("route.loss_value",loss?.ToString(Ui.Culture)??Ui.Missing)):
            Ui.Text("ui.116",last?.ToString(Ui.Culture)??Ui.Missing);
        enemy.AddThemeColorOverride("font_color",HudTypography.LossInk(won?loss:null,HudTypography.Ink));
        SizeButton();
    }
}
