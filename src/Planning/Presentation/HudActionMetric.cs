using System;
using Godot;

namespace CoopSolver;

internal sealed record HudActionMetric(string Before,string Amount,string After,Color Ink)
{
    internal string Text=>Before+Amount+After;

    internal static HudActionMetric? Format(string key,string? amount,Color ink)
    {
        if(string.IsNullOrEmpty(amount))return null;
        var format=Ui.Text(key);
        int at=format.IndexOf("{0}",StringComparison.Ordinal);
        return at>=0?new(format[..at],amount,format[(at+3)..],ink):new("",amount,format,ink);
    }

    internal readonly record struct Columns(float Before,float Amount,float After)
    {
        internal float Width=>Before+Amount+After;
        internal Columns Include(HudActionMetric? metric)=>metric==null?this:new(
            Math.Max(Before,Measure(metric.Before)),Math.Max(Amount,Measure(metric.Amount)),
            Math.Max(After,Measure(metric.After)));

        private static float Measure(string text)=>text.Length==0?0:
            Mathf.Ceil(HudTypography.Face().GetStringSize(Ui.Punctuation(text),fontSize:HudTypography.Detail).X);
    }

    internal sealed class Cell
    {
        internal readonly HBoxContainer Control;
        internal readonly HudActionMetric? Metric;
        private readonly Label before,amount,after;

        internal Cell(HudActionMetric? metric,string name,bool top=false)
        {
            Metric=metric;
            Control=new(){Name=name,MouseFilter=Godot.Control.MouseFilterEnum.Ignore,
                SizeFlagsVertical=top?Godot.Control.SizeFlags.Fill:Godot.Control.SizeFlags.ShrinkBegin};
            Control.AddThemeConstantOverride("separation",0);
            before=Add("Prefix",metric?.Before);
            amount=Add("Number",metric?.Amount);
            amount.HorizontalAlignment=HorizontalAlignment.Right;
            after=Add("Suffix",metric?.After);

            Label Add(string suffix,string? text)
            {
                var label=CombatHud.Caption(text??"",metric?.Ink??HudTypography.Ink,small:true);
                label.Name=name+suffix;
                label.CustomMinimumSize=new(0,top?HudTypography.DetailHeight:HudTypography.ActionRowHeight());
                if(top)label.VerticalAlignment=VerticalAlignment.Top;
                Control.AddChild(label);
                return label;
            }
        }

        internal void Fit(Columns columns,float minimum=0)
        {
            before.CustomMinimumSize=new(columns.Before,before.CustomMinimumSize.Y);
            amount.CustomMinimumSize=new(columns.Amount,amount.CustomMinimumSize.Y);
            after.CustomMinimumSize=new(columns.After,after.CustomMinimumSize.Y);
            before.Visible=columns.Before>0;
            amount.Visible=columns.Amount>0;
            after.Visible=columns.After>0;
            float width=Math.Max(columns.Width,minimum);
            Control.CustomMinimumSize=new(width,0);
            Control.Visible=width>0;
        }
    }
}
