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
    private (string Caption,bool IsWarning)[] shown=Array.Empty<(string,bool)>();
    private (HudFrame Frame,string? Status,string? GraphStatus,string Language)? lastInput;

    private Label? notice;
    private PanelContainer? expansion;

    internal void HideExpansion()
    {
        if(expansion==null)return;
        expansion.Hide();expansion.QueueFree();expansion=null;
        if(notice!=null)notice.Modulate=Colors.White;
    }

    internal void UpdateHover(Control overlay,Vector2 mouse,bool active)
    {
        if(!active || notice==null || !Panel.IsVisibleInTree()){HideExpansion();return;}
        var local=overlay.GetGlobalTransform().AffineInverse();
        var rect=local*notice.GetGlobalRect();
        if(!rect.HasPoint(mouse) || !(local*Panel.GetGlobalRect()).HasPoint(mouse)){HideExpansion();return;}
        float width=Mathf.Ceil(notice.GetThemeFont("font").GetStringSize(notice.Text,
            fontSize:notice.GetThemeFontSize("font_size")).X);
        if(width<=rect.Size.X){HideExpansion();return;}
        if(expansion==null)
        {
            expansion=new PanelContainer{Name="HudExpandedNotice",ZIndex=10,MouseFilter=Control.MouseFilterEnum.Ignore};
            expansion.AddThemeStyleboxOverride("panel",HudSurface.Box("#151e24","",0,0));
            var full=CombatHud.Caption(notice.Text,HudTypography.Ink,small:true);
            full.ClipText=true;
            expansion.AddChild(full);
            overlay.AddChild(expansion);
            notice.Modulate=Colors.Transparent;
        }
        HudDependencyView.PlaceExpansion(overlay,expansion,rect,width+2);
    }

    internal SearchWarnings()
    {
        Panel.AddChild(rows);
        rows.MinimumSizeChanged+=Fit;
    }

    private void Fit()=>Panel.CustomMinimumSize=new(0,Math.Clamp(rows.GetCombinedMinimumSize().Y,21,104));

    // Seed wrapping with the actual column width before the first container sort.
    internal void SizeForWidth(float width)
    {
        if(!Panel.Visible)return;
        float room=width-Panel.GetVScrollBar().GetCombinedMinimumSize().X-Panel.GetThemeStylebox("panel").GetMinimumSize().X;
        foreach(var row in rows.GetChildren().OfType<HBoxContainer>())
        {
            var label=row.GetChild<Label>(-1);
            float inset=row.GetChildCount()>1?row.GetChild<Control>(0).GetCombinedMinimumSize().X+row.GetThemeConstant("separation"):0;
            float target=Math.Max(1,Mathf.Floor(room-inset));
            if(!Mathf.IsEqualApprox(label.Size.X,target))label.Size=new(target,label.Size.Y);
        }
        Fit();
    }

    internal void Set(HudFrame frame,string? status,string? graphStatus)
    {
        var input=(frame,status,graphStatus,Ui.Language);
        if(lastInput==input)return;
        lastInput=input;
        var messages=new List<(string Caption,bool IsWarning)>();
        void Add(string? text,bool isWarning=true)
        {
            if(string.IsNullOrWhiteSpace(text))return;
            if(text.Trim() is "计算中" or "正在计算" or "搜索中" or "正在搜索当前盘面")return;
            string caption=isWarning?Ui.Warning(text.Trim()):text.Trim();
            if(isWarning && Ui.IsInformation(text.Trim()))isWarning=false;
            if(caption.Length==0)return;
            int index=messages.FindIndex(message=>message.Caption==caption);
            if(index<0)messages.Add((caption,isWarning));
            else if(isWarning)messages[index]=(caption,true);
        }
        if(!frame.Hidden)
        {
            if(frame.NativeSearch)Add(Ui.Text("notice.native_search"),false);
            if(frame.Warnings!=null)foreach(var item in frame.Warnings)Add(item);
            if(frame.SearchError!=null)Add((frame.Live?"实战搜索出错：":"开局搜索出错：")+frame.SearchError);
            if(!frame.Running)Add(frame.PauseReason);
            if(frame.MemoryBlocked)Add(Ui.Text("status.067"),false);
            if(frame.State=="共享路线过大")Add(frame.State);
            if(frame.State=="本次搜索已结束")Add(Ui.Text("notice.opening_search_complete"),false);
            if(frame.Plan!=null && frame.Graphs!=null)
                foreach(var round in frame.Graphs)
                    if(round is {Graph:null,Updating:false,OriginalOrderVerified:false,Error:not null})
                        Add($"第{round.Round}回合路线图生成失败：{round.Error}");
            if(frame.Plan?.Risks is {Length:>0} risks)
                foreach(string risk in risks.Split('\n',StringSplitOptions.RemoveEmptyEntries))
                    if(ReplayCoverage.HasEffectDetail(risk.Trim()))Add("未覆盖的效果："+risk.Trim());
            Add(status,false);
            Add(graphStatus,false);
        }
        Panel.Visible=messages.Count>0;
        if(messages.SequenceEqual(shown))return;
        HideExpansion();notice=null;
        shown=messages.ToArray();
        foreach(var child in rows.GetChildren()){rows.RemoveChild(child);child.QueueFree();}
        foreach(var (caption,isWarning) in shown)
        {
            var row=new HBoxContainer{MouseFilter=Control.MouseFilterEnum.Ignore};
            if(isWarning)
                row.AddChild(new TextureRect{Texture=HudIcons.Warning,Modulate=red,StretchMode=TextureRect.StretchModeEnum.KeepCentered,
                    SizeFlagsVertical=Control.SizeFlags.ShrinkBegin,CustomMinimumSize=new(20,22),MouseFilter=Control.MouseFilterEnum.Ignore});
            var label=CombatHud.Caption(caption,isWarning?red:HudTypography.Ink,small:true);
            if(frame.NativeSearch && !isWarning && caption==Ui.Text("notice.native_search"))
            {
                notice=label;
                label.ClipText=true;
                label.TextOverrunBehavior=TextServer.OverrunBehavior.TrimEllipsis;
            }
            else label.AutowrapMode=TextServer.AutowrapMode.WordSmart;
            label.SizeFlagsHorizontal=Control.SizeFlags.ExpandFill;
            row.AddChild(label);rows.AddChild(row);
        }
        Panel.Visible=shown.Length>0;
        Panel.ScrollVertical=0;Fit();
    }
}
