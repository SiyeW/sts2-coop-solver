using System;
using System.Collections.Generic;
using System.Linq;
using Godot;

namespace CoopSolver;

internal sealed class HudDependencyView
{
    internal const int PlayerTitleInset=5;
    private const int Gap=12,StandardColumns=4,CellPadding=2*HudTypography.RowInset,WaitLineSpace=34;
    private const float ArrowDepth=9,ArrowHalfWidth=5.5f,WaitTextGap=4,ArrowInset=12;
    private static float Line=>HudTypography.ActionRowHeight();
    private static readonly Color Dim=new("#c5d6dc");
    private readonly VBoxContainer container=new(){Name="HudGraphContainer",Visible=false,SizeFlagsVertical=Control.SizeFlags.ExpandFill};
    private readonly HBoxContainer footer=new(){Name="HudGraphFooter",CustomMinimumSize=new(0,HudTypography.ControlHeight)};
    private readonly Button previous,next;
    private readonly ScrollContainer scroll=new(){Name="HudGraphScroll",HorizontalScrollMode=ScrollContainer.ScrollMode.Disabled,
        VerticalScrollMode=ScrollContainer.ScrollMode.Reserve,SizeFlagsVertical=Control.SizeFlags.ExpandFill};
    private readonly Control grid=new(){Name="HudDependencyGrid",SizeFlagsHorizontal=Control.SizeFlags.ExpandFill,
        MouseFilter=Control.MouseFilterEnum.Ignore};
    private readonly Dictionary<int,Tile> tiles=new();
    private readonly Dictionary<int,WaitCell> waitBoxes=new();
    private readonly List<(int Seat,Control Box)> cells=new();
    private HudGraph? shown;
    private HudPlan? shownPlan;
    private HudPotionMenu? potionMenu;
    private IReadOnlyDictionary<uint,HudTargetLabel>? targetNames;
    private ulong me;
    private int readyRound;
    private ulong[] ready=Array.Empty<ulong>();
    private readonly List<Tile> headerTiles=new();
    private int firstSeat,columns;
    private int[] visibleSeats=Array.Empty<int>();
    private ColumnLayout[] layouts=Array.Empty<ColumnLayout>();
    private PanelContainer? expansion;
    private Tile? expanded;
    private sealed record Field(string Text,Color Ink,bool Lethal=false,HudTargetLabel? Target=null);
    private sealed record ActionText(Field[] Fields,HudActionMetric? Damage,HudActionMetric? Change,string? Choice=null,Field[][]? ExtraTargetRows=null)
    {
        internal int Lines=>1+(Choice==null?0:1)+(ExtraTargetRows?.Length??0);
    }
    private readonly record struct ColumnLayout(float Description,HudActionMetric.Columns Damage,HudActionMetric.Columns Change,float Wait,float Lead,
        float Heading,float ReferenceMetricsWidth,float MinimumDamage,float MinimumChange,
        float TitleBeforeTarget=0,float TargetMinimum=0)
    {
        internal float DamageWidth=>Damage.Width>0?Math.Max(MinimumDamage,Damage.Width):0;
        internal float ChangeWidth=>Change.Width>0?Math.Max(MinimumChange,Change.Width):0;
        internal float MetricsWidth=>MeasureMetrics(DamageWidth,ChangeWidth,Lead);
        internal float PreferredWidth=>Math.Max(MinimumWidth,
            Math.Max(Heading,Math.Max(Description+MetricsWidth,Wait))+CellPadding);
        internal float MinimumWidth=>Width(Ui.Text("ui.066"))+1+HudTypography.ExtraGapBeforeMetrics("")+
            Math.Max(ReferenceMetricsWidth,MetricsWidth)+CellPadding;
    }
    private static float MeasureMetrics(float damage,float change,float lead)=>damage>0 || change>0
        ?1+lead+HudTypography.FieldGap+(damage>0?damage+HudTypography.FieldGap:0)+(change>0?change+HudTypography.FieldGap:0)
        :0;
    internal bool HasActions=>tiles.Count>0 || potionMenu?.Prompts.Any(prompt=>prompt.Cards!=null)==true;
    private sealed record Tile(PanelContainer Box,ActionText Text,ColumnLayout Layout,float Width,bool Even,bool Header=false);
    private sealed record WaitCell(Control Box,Control Label,float TextWidth,bool Right,HudRouteProjection.Source[] Sources)
    {
        internal Rect2 TextBounds=>new(Box.Position+Label.Position,Label.Size);

        internal void Fit()
        {
            float width=Math.Min(TextWidth,Math.Max(0,Box.Size.X-CellPadding-WaitLineSpace));
            Label.Size=new(width,Box.Size.Y);
            Label.Position=new(Right?Box.Size.X-HudTypography.RowInset-width:HudTypography.RowInset,0);
        }
    }
    internal Control Panel=>container;
    internal float ContentHeight=>grid.CustomMinimumSize.Y+
        (footer.Visible?footer.GetCombinedMinimumSize().Y+container.GetThemeConstant("separation"):0);
    internal float IdealWidth
    {
        get
        {
            int count=Math.Min(StandardColumns,layouts.Length);
            if(count==0)return 0;
            int start=Math.Clamp(firstSeat,0,layouts.Length-count);
            return layouts.Skip(start).Take(count).Sum(layout=>layout.PreferredWidth)+
                Gap*(count-1)+ScrollbarWidth;
        }
    }
    private float ScrollbarWidth=>scroll.VerticalScrollMode==ScrollContainer.ScrollMode.Disabled?0:
        scroll.GetVScrollBar().GetCombinedMinimumSize().X;

    internal void SetScrollOverflow(bool overflowing)
    {
        var mode=overflowing?ScrollContainer.ScrollMode.Reserve:ScrollContainer.ScrollMode.Disabled;
        if(scroll.VerticalScrollMode==mode)return;
        scroll.VerticalScrollMode=mode;
        FitColumns();
    }

    internal HudDependencyView()
    {
        footer.Alignment=BoxContainer.AlignmentMode.End;footer.Hide();
        previous=Navigation("HudGraphPrevSeat",HudIcons.Previous,-1);
        next=Navigation("HudGraphNextSeat",HudIcons.Next,1);
        footer.AddChild(previous);footer.AddChild(next);
        container.AddChild(scroll);scroll.AddChild(grid);container.AddChild(footer);
        grid.Draw+=DrawConnectors;grid.Resized+=grid.QueueRedraw;
        scroll.Resized+=FitColumns;
    }

    private Button Navigation(string name,Texture2D icon,int offset)
    {
        var button=new Button{Name=name,Icon=icon,Alignment=HorizontalAlignment.Center,FocusMode=Control.FocusModeEnum.None,Visible=false};
        CombatHud.StyleButton(button,compact:true);
        button.Pressed+=()=>{
            if(shown==null)return;
            firstSeat=Math.Clamp(firstSeat+offset,0,Math.Max(0,shown.Party.Length-columns));
            Render(shown);
        };
        return button;
    }

    internal void Clear()
    {
        shown=null;shownPlan=null;firstSeat=0;columns=0;layouts=Array.Empty<ColumnLayout>();
        ResetGrid();grid.CustomMinimumSize=Vector2.Zero;footer.Hide();previous.Hide();next.Hide();
    }

    internal void HideExpansion()
    {
        if(expansion!=null){expansion.Hide();expansion.QueueFree();expansion=null;}
        if(expanded!=null)expanded.Box.Modulate=Colors.White;
        expanded=null;
    }

    private void ResetGrid()
    {
        HideExpansion();tiles.Clear();waitBoxes.Clear();headerTiles.Clear();cells.Clear();
        foreach(var child in grid.GetChildren()){grid.RemoveChild(child);child.QueueFree();}
        grid.QueueRedraw();
    }

    private int VisibleColumns(HudGraph graph)
    {
        float width=scroll.Size.X-ScrollbarWidth;
        float minimum=layouts.Select(layout=>layout.MinimumWidth).DefaultIfEmpty(1).Max();
        int fit=width<=0?StandardColumns:Math.Max(1,(int)((width+Gap)/(minimum+Gap)));
        return Math.Min(graph.Party.Length,Math.Min(StandardColumns,fit));
    }

    private void FitColumns()
    {
        if(shown==null)return;
        if(VisibleColumns(shown)!=columns)Render(shown);
        else ApplyColumnWidths();
    }

    private void ApplyColumnWidths()
    {
        if(visibleSeats.Length==0 || layouts.Length==0)return;
        var laneLayouts=visibleSeats.Select(seat=>layouts[seat]).ToArray();
        float preferred=laneLayouts.Sum(layout=>layout.PreferredWidth);
        float minimum=laneLayouts.Sum(layout=>layout.MinimumWidth);
        float budget=scroll.Size.X>0?scroll.Size.X-ScrollbarWidth-Gap*(visibleSeats.Length-1):preferred;
        var widths=laneLayouts.Select(layout=>Mathf.Lerp(layout.MinimumWidth,layout.PreferredWidth,
            preferred>minimum?Math.Clamp((budget-minimum)/(preferred-minimum),0,1):1)).ToArray();
        var offsets=new float[widths.Length];
        for(int i=1;i<offsets.Length;i++)offsets[i]=offsets[i-1]+widths[i-1]+Gap;
        foreach(var (seat,cell) in cells)
        {
            int i=seat-firstSeat;
            cell.Position=new(offsets[i],cell.Position.Y);
            cell.Size=new(widths[i],cell.CustomMinimumSize.Y);
        }
        foreach(var wait in waitBoxes.Values)wait.Fit();
        grid.CustomMinimumSize=new(offsets[^1]+widths[^1],grid.CustomMinimumSize.Y);
        grid.QueueRedraw();
    }

    private HudExecuted? executed;
    internal void Update(HudGraph? graph,HudPlan? plan,int selected,ulong local=0,int readyRound=0,ulong[]? ready=null,
        IReadOnlyDictionary<uint,HudTargetLabel>? enemyNames=null,HudExecuted? progress=null,HudPotionMenu? menu=null)
    {
        ready??=Array.Empty<ulong>();
        bool rerender=me!=local || this.readyRound!=readyRound || !this.ready.SequenceEqual(ready) ||
            !Ui.SameTargetNames(targetNames,enemyNames) || !HudExecuted.Same(executed,progress) ||
            !HudPotionMenu.Same(potionMenu,menu);
        potionMenu=menu;
        executed=progress;
        targetNames=enemyNames;
        me=local;this.readyRound=readyRound;this.ready=ready;
        if(graph!=null && graph.Round==selected && !ReferenceEquals(graph,shown))
        {
            if(shown!=null && !shown.Party.Select(seat=>seat.Id).SequenceEqual(graph.Party.Select(seat=>seat.Id)))
                firstSeat=0;
            rerender|=shown==null || shown.Round!=graph.Round || !shown.Party.SequenceEqual(graph.Party) ||
                shown.Conservative!=graph.Conservative || !SameActions(shown.Actions,graph.Actions,shownPlan,plan) ||
                !shown.Dependencies.SequenceEqual(graph.Dependencies);
            shown=graph;shownPlan=plan;
        }
        if((graph==null || graph.Round!=selected) && shown!=null)Clear();
        if(rerender && shown!=null)Render(shown);

    }

    private void Render(HudGraph graph)
    {
        ResetGrid();
        int count=graph.Party.Length;
        if(count==0)return;
        string damageSample=Ui.Text("ui.067"),changeSample=Ui.Text("ui.068");
        float damage=Width(damageSample,HudTypography.Detail),change=Width(changeSample,HudTypography.Detail);
        float referenceMetrics=MeasureMetrics(damage,change,
            Math.Max(HudTypography.ExtraGapAfterMetricRule(damageSample),HudTypography.ExtraGapAfterMetricRule(changeSample)));
        string[][] titleFields=graph.Party.Select((seat,i)=>new[]{$"P{i+1}",seat.Name}).ToArray();
        layouts=titleFields.Select(fields=>new ColumnLayout(0,default,default,0,0,FieldsWidth(fields),referenceMetrics,damage,change)).ToArray();
        var projection=HudRouteProjection.Create(graph,shownPlan,executed,readyRound,ready,potionMenu);
        var display=projection.Actions;
        var text=display.ToDictionary(action=>action.Step,Describe);
        var prompts=projection.Prompts.Select(prompt=>(prompt.Step,prompt.Seat,
            Text:new ActionText(Array.Empty<Field>(),null,null,prompt.Text))).ToArray();
        foreach(var action in display)
        {
            var description=text[action.Step];
            var fields=description.Fields;
            if(fields.FirstOrDefault(field=>field.Target!=null) is not {} target)continue;
            var layout=layouts[action.Seat];
            layouts[action.Seat]=layout with {
                TitleBeforeTarget=Math.Max(layout.TitleBeforeTarget,FieldWidth(fields[0])),
                TargetMinimum=Math.Max(layout.TargetMinimum,Math.Max(TargetReserve(target),
                    description.ExtraTargetRows?.Select(row=>TargetReserve(row[^1])).DefaultIfEmpty().Max()??0))
            };
        }
        foreach(var (_,seat,description) in prompts)
        {
            var layout=layouts[seat];
            layouts[seat]=layout with {Description=Math.Max(layout.Description,DescriptionWidth(description))};
        }
        foreach(var action in display)
        {
            var description=text[action.Step];
            var layout=layouts[action.Seat];
            layouts[action.Seat]=layout with {
                Description=Math.Max(layout.Description,DescriptionWidth(description,layout.TitleBeforeTarget)),
                Damage=layout.Damage.Include(description.Damage),
                Change=layout.Change.Include(description.Change),
                Lead=(description.Damage??description.Change) is {} value
                    ?Math.Max(layout.Lead,HudTypography.ExtraGapAfterMetricRule(value.Text)):layout.Lead
            };
        }
        var waits=new Dictionary<int,(HudRouteProjection.Source[] Sources,string[] Words)>();
        foreach(var action in display)
        {
            var wait=projection.Waits[action.Step].ToArray();
            if(wait.Length>0)
            {
                var words=HudRouteProjection.WaitFields(wait);
                var layout=layouts[action.Seat];
                layouts[action.Seat]=layout with {
                    Wait=Math.Max(layout.Wait,FieldsWidth(words,HudTypography.Detail)+WaitLineSpace)
                };
                waits.Add(action.Step,(wait,words));
            }
        }
        columns=VisibleColumns(graph);
        firstSeat=Math.Clamp(firstSeat,0,Math.Max(0,count-columns));
        visibleSeats=Enumerable.Range(firstSeat,columns).ToArray();
        footer.Visible=previous.Visible=next.Visible=count>columns;
        previous.Disabled=firstSeat==0;next.Disabled=firstSeat+columns>=count;
        float line=Line;
        void AddCell(int seat,Control box,float top)
        {
            grid.AddChild(box);
            box.Position=new(0,top);
            cells.Add((seat,box));
        }
        foreach(int i in visibleSeats)
        {
            var title=Cell(line);
            title.AddThemeStyleboxOverride("panel",HudRouteView.SeatBox(graph.Party[i],PlayerTitleInset,0));
            var fields=titleFields[i];
            title.AddChild(TextFields(fields,HudTypography.Ink));
            CombatHud.SeatUnderline(title,graph.Party[i].Id==me,HudTypography.Ink);
            AddCell(i,title,0);
            var heading=new ActionText(fields.Select(value=>new Field(value,HudTypography.Ink)).ToArray(),null,null);
            headerTiles.Add(new(title,heading,default,layouts[i].Heading+CellPadding,false,true));
        }
        var laneEnd=Enumerable.Repeat(line,count).ToArray();
        var laneActions=new int[count];
        var ends=new Dictionary<int,float>();
        foreach(var (step,seat,description) in prompts)
        {
            bool even=laneActions[seat]++%2==0;
            if(seat>=firstSeat && seat<firstSeat+columns)
            {
                var layout=layouts[seat];
                var box=Cell(line);box.Name="HudPotionChoice";
                AddFields(box,description,layout,even);
                AddCell(seat,box,laneEnd[seat]);
                var tile=new Tile(box,description,layout,DescriptionWidth(description,layout.TitleBeforeTarget)+layout.MetricsWidth+CellPadding,even);
                if(step.HasValue)tiles.Add(step.Value,tile);else headerTiles.Add(tile);
            }
            laneEnd[seat]+=line;
            if(step.HasValue)ends.Add(step.Value,laneEnd[seat]);
        }
        foreach(var action in display)
        {
            int seat=action.Seat;
            bool visible=seat>=firstSeat && seat<firstSeat+columns;
            float top=laneEnd[seat];
            if(waits.TryGetValue(action.Step,out var wait))
            {
                // The wait strip can align with a prerequisite's last line.
                foreach(var source in wait.Sources)top=Math.Max(top,ends[source.Step]-line);
                if(visible)
                {
                    var near=wait.Sources.FirstOrDefault(source=>source.Seat>=firstSeat && source.Seat<firstSeat+columns,
                        wait.Sources[0]);
                    AddCell(seat,MakeWait(action.Step,wait.Words,near.Seat>seat,wait.Sources),top);
                }
                top+=line;
            }
            var description=text[action.Step];
            float height=description.Lines*line;
            ends.Add(action.Step,laneEnd[seat]=top+height);
            if(!visible)continue;
            bool even=laneActions[seat]++%2==0;
            var layout=layouts[seat];
            var box=Cell(height);
            box.Name="HudGraphAction"+action.Step;
            AddFields(box,description,layout,even);
            AddCell(seat,box,top);
            tiles.Add(action.Step,new(box,description,layout,DescriptionWidth(description,layout.TitleBeforeTarget)+layout.MetricsWidth+CellPadding,even));
        }
        grid.CustomMinimumSize=new(grid.CustomMinimumSize.X,visibleSeats.Select(seat=>laneEnd[seat]).Max());
        ApplyColumnWidths();
    }

    private static PanelContainer Cell(float height)=>new(){CustomMinimumSize=new(0,height),
        MouseFilter=Control.MouseFilterEnum.Ignore};

    private Control MakeWait(int step,string[] words,bool right,HudRouteProjection.Source[] sources)
    {
        var box=new Control{Name="HudGraphWait"+step,CustomMinimumSize=new(0,Line),MouseFilter=Control.MouseFilterEnum.Ignore};
        var label=TextFields(words,HudTypography.Damage,small:true,right:right);
        box.AddChild(label);
        waitBoxes.Add(step,new(box,label,FieldsWidth(words,HudTypography.Detail),right,sources));
        return box;
    }

    private Label Text(string value,Color ink,bool small=false)
    {
        var label=CombatHud.Caption(value,ink,small);
        label.CustomMinimumSize=new(0,Line);
        label.ClipText=true;label.TextOverrunBehavior=TextServer.OverrunBehavior.TrimEllipsis;
        label.SizeFlagsHorizontal=Control.SizeFlags.ExpandFill;
        return label;
    }
    private Control TextFields(IReadOnlyList<string> fields,Color ink,bool small=false,bool right=false)
    {
        var row=new Control{CustomMinimumSize=new(0,Line),ClipContents=true,
            SizeFlagsVertical=Control.SizeFlags.ShrinkBegin,MouseFilter=Control.MouseFilterEnum.Ignore};
        var group=new HBoxContainer{MouseFilter=Control.MouseFilterEnum.Ignore};
        group.AddThemeConstantOverride("separation",HudTypography.FieldGap);
        for(int i=0;i<fields.Count;i++)
        {
            var label=Text(fields[i],ink,small);
            label.SizeFlagsHorizontal=Control.SizeFlags.Fill;
            if(i==fields.Count-1)
            {
                label.SizeFlagsHorizontal=Control.SizeFlags.ExpandFill;
                label.HorizontalAlignment=right?HorizontalAlignment.Right:HorizontalAlignment.Left;
            }
            else
            {
                label.ClipText=false;
                label.TextOverrunBehavior=TextServer.OverrunBehavior.NoTrimming;
            }
            group.AddChild(label);
        }
        row.AddChild(group);
        group.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        if(right)
        {
            float width=FieldsWidth(fields,small?HudTypography.Detail:HudTypography.Body);
            void Align()=>group.OffsetLeft=Math.Max(0,row.Size.X-width);
            row.Resized+=Align;Align();
        }
        return row;
    }

    private static float FieldsWidth(IReadOnlyList<string> fields,int size=HudTypography.Body)=>
        fields.Sum(value=>Width(value,size))+HudTypography.FieldGap*Math.Max(0,fields.Count-1);

    private static float Width(string value,int size=HudTypography.Body)=>
        Mathf.Ceil(HudTypography.Face().GetStringSize(value,fontSize:size).X);

    private ActionText Describe(HudGraphAction action)
    {
        bool potion=action.IsPotion;
        string name=action.Caption(shownPlan);
        var fields=new List<Field>{new(name,potion?HudTypography.Damage:HudTypography.Ink)};
        var target=Target(action,shownPlan);
        if(target!=null)
        {
            fields.Add(new("→",Dim));
            fields.Add(new(target.Text(),action.TargetKilled?HudTypography.Kill:Dim,action.TargetKilled,target));
        }
        Field[][]? extraTargetRows=null;
        var defeated=OtherTargets(action,shownPlan);
        if(defeated.Length>0)
        {
            int firstExtra=0;
            if(target==null)
            {
                fields.Add(new("→",Colors.Transparent));
                fields.Add(new(defeated[0].Text(),HudTypography.Kill,true,defeated[0]));
                firstExtra=1;
            }
            extraTargetRows=defeated.Skip(firstExtra).Select(victim=>new Field[]{new("",Dim),new("→",Colors.Transparent),
                new(victim.Text(),HudTypography.Kill,true,victim)}).ToArray();
        }
        string? damageValue=action.DamageText();
        var damage=HudActionMetric.Format("ui.069",damageValue,HudTypography.Damage);
        HudActionMetric? change=null;
        if(action.EndLoss is int lost && lost!=0)
            change=HudActionMetric.Format(lost<0?"ui.070":"ui.071",
                Math.Abs((long)lost).ToString(Ui.Culture),lost<0?HudTypography.Heal:HudTypography.Loss);
        else if(action.Energy is int left)
        {
            string amount=Amounts(action.EnergyValues)??action.EnergyAlternatives??left.ToString(Ui.Culture);
            change=HudActionMetric.Format("ui.072",amount,Dim);
        }
        return new(fields.ToArray(),damage,change,ChoicesCaption(action,shownPlan),extraTargetRows);
    }

    private HudTargetLabel? Target(HudGraphAction action,HudPlan? plan)=>
        action.EnemyTargetId is uint id && targetNames?.TryGetValue(id,out var live)==true?live:
            HudTargetLabel.For(action.Move?.Target,action.Target,plan,plan?.Party??shown?.Party);
    private static string? ChoicesCaption(HudGraphAction action,HudPlan? plan)=>
        action.Move?.Choices()??(action.Choices is {} old?Ui.Route(old,plan,cardCaption:true):null);
    private static HudTargetLabel[] OtherTargets(HudGraphAction action,HudPlan? plan)=>
        (action.Defeated is {} names?names.Select(target=>HudTargetLabel.For(target,null,plan)):
            action.OtherKills is {Length:>0} old?old.Split('、',StringSplitOptions.RemoveEmptyEntries)
                .Select(name=>HudTargetLabel.For(null,name,plan)):Enumerable.Empty<HudTargetLabel?>())
        .OfType<HudTargetLabel>().ToArray();
    private static string? Amounts(int[]? values)=>values==null?null:string.Join("|",values.Select(value=>value.ToString(Ui.Culture)));

    private bool SameActions(HudGraphAction[] a,HudGraphAction[] b,HudPlan? first,HudPlan? second)=>
        a.Length==b.Length && a.Zip(b,(left,right)=>
            (left with {Move=null,Defeated=null,EnergyValues=null,DamageValues=null})==
                (right with {Move=null,Defeated=null,EnergyValues=null,DamageValues=null}) &&
            left.EndTurn==right.EndTurn && left.IsPotion==right.IsPotion &&
            left.Caption(first)==right.Caption(second) && Target(left,first)==Target(right,second) &&
            ChoicesCaption(left,first)==ChoicesCaption(right,second) && OtherTargets(left,first).SequenceEqual(OtherTargets(right,second)) &&
            Amounts(left.EnergyValues)==Amounts(right.EnergyValues) && Amounts(left.DamageValues)==Amounts(right.DamageValues)).All(same=>same);

    private static float FieldWidth(Field field)=>Width(field.Text)+FieldPadding(field);
    private static float FieldPadding(Field field)=>field.Target!=null || field.Lethal?2*CombatHud.TargetInset+1:1;
    private static float TargetReserve(Field field)=>field.Target is {HasParenthesizedName:true} target?
        Width(target.Minimum)+Width("→")+2*HudTypography.FieldGap+FieldPadding(field):0;
    private static float FirstLineWidth(Field[] fields,float titleBeforeTarget)=>
        fields.Sum(FieldWidth)+HudTypography.FieldGap*Math.Max(0,fields.Length-1)+
        (fields.Any(field=>field.Target!=null)?Math.Max(0,titleBeforeTarget-FieldWidth(fields[0])):0)+
        HudTypography.ExtraGapBeforeMetrics(fields.LastOrDefault() is {Lethal:false} last?last.Text:"");
    private static float DescriptionWidth(ActionText text,float titleBeforeTarget=0)=>Math.Max(
        Math.Max(FirstLineWidth(text.Fields,titleBeforeTarget),
            text.ExtraTargetRows?.Select(row=>FirstLineWidth(row,titleBeforeTarget)).DefaultIfEmpty().Max()??0),
        text.Choice is {} choice?Width(choice,HudTypography.Detail)+HudTypography.ExtraGapBeforeMetrics(choice,HudTypography.Detail):0);

    private void AddFields(PanelContainer box,ActionText text,ColumnLayout layout,bool even)
    {
        box.AddThemeStyleboxOverride("panel",HudTypography.Row(even));
        var row=new HBoxContainer{MouseFilter=Control.MouseFilterEnum.Ignore};
        row.AddThemeConstantOverride("separation",HudTypography.FieldGap);
        box.AddChild(row);
        var description=new VBoxContainer{SizeFlagsHorizontal=Control.SizeFlags.ExpandFill,MouseFilter=Control.MouseFilterEnum.Ignore};
        description.AddThemeConstantOverride("separation",0);row.AddChild(description);
        if(text.Fields.Length>0)AddPrimaryFields(description,text.Fields,layout);
        if(text.ExtraTargetRows is {} targetRows)
            foreach(var targets in targetRows)AddPrimaryFields(description,targets,layout);
        if(text.Choice is {} choice)
        {
            var inset=new MarginContainer{CustomMinimumSize=new(0,Line),MouseFilter=Control.MouseFilterEnum.Ignore};
            foreach(string side in new[]{"margin_top","margin_bottom","margin_left"})
                inset.AddThemeConstantOverride(side,0);
            var label=HudTypography.ChoiceCaption(choice);
            label.Name="HudGraphChoice";
            label.ClipText=true;label.TextOverrunBehavior=TextServer.OverrunBehavior.TrimEllipsis;
            description.AddChild(inset);inset.AddChild(label);
            float gap=HudTypography.ExtraGapBeforeMetrics(choice,HudTypography.Detail);
            float preferred=Width(choice,HudTypography.Detail)+gap;
            void FitChoice()
            {
                int padding=(int)(preferred<=inset.Size.X?gap:HudTypography.ExtraGapBeforeMetrics("",HudTypography.Detail));
                if(!inset.HasThemeConstantOverride("margin_right") || inset.GetThemeConstant("margin_right")!=padding)
                    inset.AddThemeConstantOverride("margin_right",padding);
            }
            inset.Resized+=FitChoice;FitChoice();
        }
        if(layout.MetricsWidth==0)return;
        var divider=HudTypography.ActionMetricRule(continuous:true);
        divider.Name="HudGraphMetricRule";
        divider.CustomMinimumSize=new(1+layout.Lead,0);
        row.AddChild(divider);
        void Metric(string name,HudActionMetric? value,HudActionMetric.Columns columns,float width)
        {
            if(width<=0)return;
            var cell=new HudActionMetric.Cell(value,name);
            cell.Fit(columns,width);
            row.AddChild(cell.Control);
        }
        Metric("HudGraphDamage",text.Damage,layout.Damage,layout.DamageWidth);
        Metric("HudGraphResource",text.Change,layout.Change,layout.ChangeWidth);
    }

    private void AddPrimaryFields(VBoxContainer description,Field[] fields,ColumnLayout layout)
    {
        var main=new Control{CustomMinimumSize=new(0,Line),ClipContents=true,MouseFilter=Control.MouseFilterEnum.Ignore};
        description.AddChild(main);
        bool targeted=fields.Any(field=>field.Target!=null);
        float titleBeforeTarget=targeted?layout.TitleBeforeTarget:0;
        float natural=targeted?layout.Description:FirstLineWidth(fields,0);
        float targetReserve=targeted?layout.TargetMinimum:0;
        float firstWidth=Math.Max(FieldWidth(fields[0]),titleBeforeTarget);
        float offset=0;
        foreach(var field in fields)
        {
            var label=Text(field.Text,field.Ink);
            if(field.Target!=null)label.Name="HudGraphTarget";
            Control control=label;
            if(field.Lethal)
            {
                label.CustomMinimumSize=Vector2.Zero;
                control=CombatHud.Outline(label,Ui.Text("ui.073"));
            }
            else if(field.Target!=null)
            {
                var inset=new MarginContainer{MouseFilter=Control.MouseFilterEnum.Ignore};
                inset.AddThemeConstantOverride("margin_left",CombatHud.TargetInset);
                inset.AddThemeConstantOverride("margin_right",CombatHud.TargetInset);
                inset.AddChild(label);control=inset;
            }
            main.AddChild(control);
            control.AnchorBottom=1;
            control.OffsetTop=field.Lethal?1:0;
            control.OffsetBottom=field.Lethal?-1:0;
            float left=offset,end=offset+(offset==0?firstWidth:FieldWidth(field));
            void Fit()
            {
                float limit=main.Size.X>=natural?main.Size.X:main.Size.X-HudTypography.ExtraGapBeforeMetrics("");
                float shift=targetReserve>0?Math.Clamp(firstWidth+targetReserve-limit,0,firstWidth-1):0;
                float start=left==0?left:left-shift;
                float stop=Math.Max(start,Math.Min(limit,end-shift));
                control.OffsetLeft=start;control.OffsetRight=stop;
                control.Visible=stop>start+FieldPadding(field)-1;
                if(field.Target is {HasParenthesizedName:true} positioned)
                    label.Text=positioned.Fit(static value=>Width(value),stop-start-FieldPadding(field));
            }
            main.Resized+=Fit;
            Fit();
            offset=end+HudTypography.FieldGap;
        }
    }

    // A target can take space from the title even when the row estimate fits.
    private static float MissingWidth(Control parent)
    {
        float missing=0;
        for(int i=0;i<parent.GetChildCount();i++)
        {
            if(parent.GetChild(i) is not Control child || !child.Visible)continue;
            if(child is Label label)
            {
                if(label.ClipText)
                {
                    float full=label.GetThemeFont("font").GetStringSize(label.Text,
                        fontSize:label.GetThemeFontSize("font_size")).X;
                    missing=Math.Max(missing,Mathf.Ceil(full)-label.Size.X);
                }
            }
            else missing=Math.Max(missing,MissingWidth(child));
        }
        return missing;
    }

    internal static void PlaceExpansion(Control overlay,Control panel,Rect2 rect,float preferred)
    {
        float width=Math.Min(overlay.Size.X,Math.Max(rect.Size.X,preferred));
        panel.Size=new(width,rect.Size.Y);
        panel.Position=new(Math.Clamp(rect.Position.X,0,Math.Max(0,overlay.Size.X-width)),rect.Position.Y);
    }

    internal void UpdateHover(Control overlay,Vector2 mouse,bool active)
    {
        if(!active || !Panel.IsVisibleInTree()){HideExpansion();return;}
        var local=overlay.GetGlobalTransform().AffineInverse();
        if(!(local*scroll.GetGlobalRect()).HasPoint(mouse)){HideExpansion();return;}
        var tile=tiles.Values.Concat(headerTiles).FirstOrDefault(t=>(local*t.Box.GetGlobalRect()).HasPoint(mouse));
        if(tile==null){HideExpansion();return;}
        float preferred=Math.Max(tile.Width,tile.Box.Size.X+MissingWidth(tile.Box));
        if(preferred<=tile.Box.Size.X){HideExpansion();return;}
        if(!ReferenceEquals(tile,expanded))
        {
            HideExpansion();expanded=tile;
            expansion=Cell(Line);
            expansion.Name="HudGraphExpandedAction";expansion.ZIndex=10;
            if(tile.Header)
            {
                expansion.AddThemeStyleboxOverride("panel",tile.Box.GetThemeStylebox("panel"));
                expansion.AddChild(TextFields(tile.Text.Fields.Select(field=>field.Text).ToArray(),HudTypography.Ink));
                CombatHud.SeatUnderline(expansion,headerTiles.IndexOf(tile) is int index &&
                    index>=0 && shown?.Party[visibleSeats[index]].Id==me,HudTypography.Ink);
            }
            else AddFields(expansion,tile.Text,tile.Layout with {Description=0,TargetMinimum=0},tile.Even);
            tile.Box.Modulate=Colors.Transparent;
            overlay.AddChild(expansion);
        }
        var rect=local*tile.Box.GetGlobalRect();
        PlaceExpansion(overlay,expansion!,rect,preferred+2);
    }

    private void DrawConnectors()
    {
        if(shown==null)return;
        for(int i=1;i<columns && i<grid.GetChildCount();i++)
        {
            float x=grid.GetChild<Control>(i).Position.X-Gap/2f;
            HudTypography.DrawVerticalRule(grid,x,grid.Size.Y,new Color("#9aafb867"));
        }
        TraceConnectors(
            (start,end)=>grid.DrawLine(start,end,HudTypography.Damage,1.3f,true),
            tip=>{
                var headBase=tip+new Vector2(0,-ArrowDepth);
                grid.DrawColoredPolygon(new[]{tip,headBase+new Vector2(-ArrowHalfWidth,0),
                    headBase+new Vector2(ArrowHalfWidth,0)},HudTypography.Damage);
            });
    }

    internal void TraceConnectors(Action<Vector2,Vector2> segment,Action<Vector2> arrow)
    {
        // These controls are direct children of the grid. Reading their local rectangles
        // keeps the strokes aligned during resize and avoids a second layout pass for the label.
        var covered=waitBoxes.Values.Select(wait=>wait.TextBounds).Where(rect=>rect.HasArea()).Select(rect=>rect.Grow(WaitTextGap))
            .Concat(tiles.Values.Concat(headerTiles).Select(tile=>tile.Box.GetRect()))
            .OrderBy(rect=>rect.Position.X).ToArray();
        foreach(var (after,wait) in waitBoxes)
        {
            if(!tiles.TryGetValue(after,out var destination))continue;
            var target=destination.Box.GetRect();
            var strip=wait.Box.GetRect();
            var text=wait.TextBounds;
            float arrowX=target.GetCenter().X;
            float clearance=ArrowHalfWidth+WaitTextGap;
            if(text.HasArea() && arrowX>text.Position.X-clearance && arrowX<text.End.X+clearance)
                arrowX=wait.Right?strip.Position.X+ArrowInset:strip.End.X-ArrowInset;
            var tip=new Vector2(arrowX,target.Position.Y);
            var headBase=tip+new Vector2(0,-ArrowDepth);
            float y=Math.Min(strip.GetCenter().Y,headBase.Y);
            float dock=wait.Right?text.Position.X-WaitTextGap:text.End.X+WaitTextGap;
            float left=Math.Min(arrowX,dock),right=Math.Max(arrowX,dock);
            foreach(var prerequisite in wait.Sources)
            {
                if(!tiles.TryGetValue(prerequisite.Step,out var source))continue;
                var from=source.Box.GetRect();
                float side=from.Position.X<target.Position.X?1:-1;
                var start=new Vector2(side>0?from.End.X:from.Position.X,from.GetCenter().Y);
                var elbow=new Vector2(start.X+side*Gap*.35f,start.Y);
                segment(start,elbow);
                if(elbow.Y!=y)segment(elbow,new(elbow.X,y));
                left=Math.Min(left,elbow.X);right=Math.Max(right,elbow.X);
            }
            // A connector may pass across several columns. Leave gaps for all
            // intervening actions and wait labels, including other connectors' labels.
            foreach(var block in covered)
            {
                if(block.Position.X>=right)break;
                if(block.End.X<=left || y<block.Position.Y || y>=block.End.Y)continue;
                if(left<block.Position.X)segment(new(left,y),new(block.Position.X,y));
                left=block.End.X;
                if(left>=right)break;
            }
            if(left<right)segment(new(left,y),new(right,y));
            if(y<headBase.Y)segment(new(arrowX,y),headBase);
            arrow(tip);
        }
    }
}
