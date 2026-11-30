using System;
using System.Collections.Generic;
using System.Linq;
using Godot;

namespace CoopSolver;

internal sealed class SearchWarnings
{
    internal readonly ScrollContainer Panel=new(){Name="SearchWarnings",Visible=false,
        HorizontalScrollMode=ScrollContainer.ScrollMode.Disabled,VerticalScrollMode=ScrollContainer.ScrollMode.Reserve};
    private readonly VBoxContainer rows=new(){SizeFlagsHorizontal=Control.SizeFlags.ExpandFill};
    private static readonly Color red=new("#ff9691");
    private string[] shown=Array.Empty<string>();

    internal SearchWarnings()
    {
        Panel.AddChild(rows);
        rows.MinimumSizeChanged+=Fit;
    }

    private void Fit()=>Panel.CustomMinimumSize=new(0,Math.Clamp(rows.GetCombinedMinimumSize().Y,21,104));

    internal void Set(HudFrame frame)
    {
        var messages=new List<string>();
        void Add(string? text)
        {
            if(string.IsNullOrWhiteSpace(text))return;
            string caption=Ui.Warning(text.Trim());
            if(caption.Length!=0 && !messages.Contains(caption))messages.Add(caption);
        }
        if(!frame.Hidden)
        {
            if(frame.Warnings!=null)foreach(var item in frame.Warnings)Add(item);
            if(frame.SearchError!=null)Add((frame.Live?"实战搜索出错：":"开局搜索出错：")+frame.SearchError);
            if(!frame.Running)Add(frame.PauseReason);
            if(frame.Running && frame.MemoryBlocked)Add("搜索因内存回收不足而停滞");
            if(frame.State=="共享路线过大")Add(frame.State);
            if(frame.Plan!=null && frame.Graphs!=null)
                foreach(var round in frame.Graphs)
                    if(round is {Graph:null,Updating:false,OriginalOrderVerified:false,Error:not null})
                        Add($"第{round.Round}回合分列图生成失败：{round.Error}");
            if(frame.Plan?.Risks is {Length:>0} risks)
                foreach(string risk in risks.Split('\n',StringSplitOptions.RemoveEmptyEntries))
                    if(ReplayCoverage.HasEffectDetail(risk.Trim()))Add("未覆盖的效果："+risk.Trim());
        }
        Panel.Visible=messages.Count>0;
        if(messages.SequenceEqual(shown))return;
        shown=messages.ToArray();
        foreach(var child in rows.GetChildren()){rows.RemoveChild(child);child.QueueFree();}
        foreach(string caption in shown)
        {
            var row=new HBoxContainer{MouseFilter=Control.MouseFilterEnum.Ignore};
            row.AddChild(new TextureRect{Texture=HudIcons.Warning,Modulate=red,StretchMode=TextureRect.StretchModeEnum.KeepCentered,
                SizeFlagsVertical=Control.SizeFlags.ShrinkBegin,CustomMinimumSize=new(20,22),MouseFilter=Control.MouseFilterEnum.Ignore});
            var label=CombatHud.Caption(caption,red,small:true);
            label.AutowrapMode=TextServer.AutowrapMode.WordSmart;
            label.SizeFlagsHorizontal=Control.SizeFlags.ExpandFill;
            row.AddChild(label);rows.AddChild(row);
        }
        Panel.Visible=shown.Length>0;
        Panel.ScrollVertical=0;Fit();
    }
}
