using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Godot;

namespace CoopSolver;

internal sealed class HudRouteView
{
    private sealed record Line(int Step,int Seat=-1,bool End=false,string LegacyBody="",HudMove? Move=null,HudPick[]? Picks=null,
        HudRecordedAction? Record=null,HudGraphAction? Crossed=null);
    private sealed record Page(int Number,List<Line> Lines,HudBattleRound? Record=null)
    {
        internal Dictionary<int,int>? EndLossByStep;
        internal Dictionary<int,int>? DamageByStep;
        internal HudKill[] Kills=Array.Empty<HudKill>();
    }
    private static readonly Regex RoundHeading=new(@"^第 (\d+) 回合(.*)$");
    private static readonly Regex PlayerMove=new(@"^P(\d+) [^：]+：(.*)$");
    internal static bool TryRound(string row,out int round,out string choices)
    {
        var match=RoundHeading.Match(row);
        choices=match.Groups[2].Value;
        return int.TryParse(match.Groups[1].Value,out round);
    }
    internal static bool TryPlayerMove(string row,out int seat,out string caption)
    {
        var match=PlayerMove.Match(row);
        caption=match.Groups[2].Value;
        if(!int.TryParse(match.Groups[1].Value,out seat))return false;
        seat--;return true;
    }
    private HudSeat[] seats=Array.Empty<HudSeat>();
    private HudPlan? lastPlan;
    private HudBattleRecord? battleRecord;
    private int firstRecommendedRound;
    private HudPotionMenu? potionMenu;
    private HudRouteProjection.Prompt[]? graphPrompts;
    private ulong potionViewer;
    private static readonly ConditionalWeakTable<HudPlan,List<Page>> PlanPages=new();
    private static readonly List<Page> EmptyPages=new();
    private List<Page> pages=EmptyPages;
    private VBoxContainer rows=NewRows();
    private VBoxContainer? stagedRows;
    private IEnumerator<bool>? rowBuilder;
    private VBoxContainer RowOutput=>stagedRows??rows;
    private static VBoxContainer NewRows()
    {
        var box=new VBoxContainer{Name="HudRows",SizeFlagsHorizontal=Control.SizeFlags.ExpandFill};
        box.AddThemeConstantOverride("separation",0);
        return box;
    }
    internal readonly ScrollContainer Scroll=new(){Name="HudSteps",HorizontalScrollMode=ScrollContainer.ScrollMode.Disabled,VerticalScrollMode=ScrollContainer.ScrollMode.Reserve,SizeFlagsVertical=Control.SizeFlags.ExpandFill};
    internal readonly Button Round=new(){Name="HudRound",Flat=true,ClipText=true,CustomMinimumSize=new(114,0),FocusMode=Control.FocusModeEnum.None};
    internal readonly RoundOverview Overview;
    internal int SelectedRound=>selected;
    internal int RoundIndex=>pendingPage??pages.FindIndex(p=>p.Number==selected && (p.Record!=null)==ReviewingHistory);
    internal int RoundCount=>pages.Count;
    internal bool ReviewingHistory {get;private set;}
    internal bool HistorySelected=>manual && ReviewingHistory;
    internal event Action<int>? Picked;
    private bool originalOrderOnly;
    private bool ListMode=>ReviewingHistory || seats.Length<=1 || OwnOnly || originalOrderOnly;
    internal void ShowOriginalOrder(bool enabled)
    {
        if(originalOrderOnly==enabled)return;
        originalOrderOnly=enabled;
        if(RoundIndex>=0)Show(RoundIndex);
    }
    internal void CloseOverview(){Overview.Panel.Hide();Round.Icon=HudIcons.Down;Round.SetPressedNoSignal(false);Scroll.Visible=ListMode && pages.Count>0;}
    private const int ActionGap=HudTypography.FieldGap;
    private const int SeatBadgeInset=6,SummaryInset=HudTypography.RowInset+SeatBadgeInset;
    private sealed record Detail(Control Control,Label? Label=null,string Text="",float Outline=0,MarginContainer? TargetInset=null);
    private sealed record ActionColumns(HBoxContainer Row,PanelContainer? Badge,VBoxContainer Description,Label Card,string Name,
        HBoxContainer Target,Label? TargetLabel,HudTargetLabel? TargetModel,string TargetName,float TargetWidth,HudActionMetric.Cell Damage,HudActionMetric.Cell Energy,Control Divider)
    {
        internal readonly List<Detail> Details=new();
    }
    private readonly List<ActionColumns> visibleActions=new();
    private readonly List<(HBoxContainer Row,PanelContainer? Badge,Label Label,string Text,Control Divider,Control Metrics)> visibleChoices=new();
    private readonly List<MarginContainer> visibleWaits=new();
    private int selected=-1;
    private int localSeat;
    internal bool OwnOnly {get;private set;}
    private readonly Dictionary<int,string[]> waits=new();
    private Dictionary<int,string?> graphDamage=new();
    private readonly Dictionary<int,string?[]> roundDamage=new();
    private int waitRound=-1;
    private ulong[] ready=Array.Empty<ulong>();
    private int readyRound=-1;
    internal readonly VBoxContainer Roster=new(){Name="HudRoster"};
    private bool manual;
    private static List<Page> PagesFor(HudPlan? plan)=>plan==null?EmptyPages:PlanPages.GetValue(plan,ReadPages);
    internal static bool HasRound(HudPlan plan,int round)=>PagesFor(plan).Exists(page=>page.Number==round);
    internal int RoundFor(HudPlan? plan,int current,int firstRecommendation=0)
    {
        var available=PagesFor(plan);
        if(available.Count==0)return current;
        if(manual && !ReviewingHistory && selected>=firstRecommendation &&
            available.Exists(page=>page.Number==selected))return selected;
        return available.Find(page=>page.Number>=Math.Max(current,firstRecommendation))?.Number??
            available.FindLast(page=>page.Number>=firstRecommendation)?.Number??current;
    }
    internal void FollowCurrentRound(){manual=false;ReviewingHistory=false;}
    internal int Count=>rows.GetChildCount();
    internal float ContentHeight
    {
        get
        {
            var visible=rows.GetChildren().OfType<Control>().Where(row=>row.Visible).ToArray();
            return visible.Sum(row=>Math.Max(row.CustomMinimumSize.Y,row.GetMinimumSize().Y))+
                Math.Max(0,visible.Length-1)*rows.GetThemeConstant("separation");
        }
    }

    internal HudRouteView()
    {
        Roster.AddThemeConstantOverride("separation",2);
        Scroll.AddChild(rows);Scroll.Visible=Round.Visible=false;
        CombatHud.StyleButton(Round);Round.ToggleMode=true;Round.Icon=HudIcons.Down;Round.IconAlignment=HorizontalAlignment.Right;
        Overview=new RoundOverview(index=>{CloseOverview();manual=true;Show(index);Picked?.Invoke(selected);});
        Round.Pressed+=()=>{
            Overview.Panel.Visible=!Overview.Panel.Visible;
            Round.Icon=Overview.Panel.Visible?HudIcons.Up:HudIcons.Down;Round.SetPressedNoSignal(Overview.Panel.Visible);Scroll.Visible=ListMode && !Overview.Panel.Visible && pages.Count>0;
            if(Overview.Panel.Visible)RefreshOverview();
        };
    }
    internal static Color SeatColor(HudSeat? seat)
    {
        if(seat?.Color is not {} css || !Godot.Color.HtmlIsValid(css))return new("#cbd6df");
        var color=new Color(css);
        // Also normalize already shared and archived Necrobinder seat colors.
        bool necro=css.Equals("766b92",StringComparison.OrdinalIgnoreCase) ||
            css.Equals(MegaCrit.Sts2.Core.Helpers.StsColors.pink.ToHtml(false),StringComparison.OrdinalIgnoreCase);
        var baseColor=necro?new Color("#766b92"):color;
        return Color.FromHsv(baseColor.H,.35f,necro?baseColor.V:.80f);
    }
    internal static StyleBoxFlat SeatBox(HudSeat? seat,int x,int y,bool lethal=false)
    {
        return TintedBox(SeatColor(seat),x,y,lethal);
    }
    internal static StyleBoxFlat TintedBox(Color color,int x,int y,bool lethal=false)
    {
        return HudSurface.Box(new Color(color,.30f).ToHtml(),lethal?"#ffe0a5":"",x,y);
    }
    internal void Reset(){DiscardRowBuild();CloseOverview();manual=false;ReviewingHistory=false;selected=-1;Set(null,0);}
    private IReadOnlyDictionary<uint,HudTargetLabel>? targetNames;
    private int targetRound;
    private IReadOnlyDictionary<uint,HudTargetLabel>? CurrentTargetNames=>selected==targetRound?targetNames:null;
    internal void SetTargetNames(IReadOnlyDictionary<uint,HudTargetLabel>? names,int round)
    {
        if(targetRound==round && Ui.SameTargetNames(targetNames,names))return;
        bool affectsSelection=selected==targetRound || selected==round;
        targetNames=names;targetRound=round;
        if(affectsSelection && RoundIndex>=0)Show(RoundIndex);
    }

    internal void Set(HudPlan? plan,int current,ulong me=0,HudBattleRecord? record=null,int firstRecommendation=0)
    {
        var party=plan?.Party??record?.Party??Array.Empty<HudSeat>();
        int seat=Array.FindIndex(party,s=>s.Id==me)+1;
        int round=RoundFor(plan,current,firstRecommendation);
        if(ReferenceEquals(plan,lastPlan) && ReferenceEquals(record,battleRecord) && seat==localSeat &&
            firstRecommendation==firstRecommendedRound)
        {
            if(manual && RoundIndex>=0)return;
            int index=pages.FindIndex(page=>page.Record==null && page.Number==round);
            if(index<0)index=pages.Count-1;
            if(index>=0 && index!=RoundIndex)Show(index);
            return;
        }
        if(lastPlan?.Steps!=plan?.Steps || !ReferenceEquals(lastPlan?.Moves,plan?.Moves))
        {waits.Clear();graphDamage.Clear();graphPrompts=null;waitRound=-1;}
        if(!ReferenceEquals(lastPlan,plan))roundDamage.Clear();
        lastPlan=plan;
        battleRecord=record;
        localSeat=seat;
        firstRecommendedRound=firstRecommendation;
        var recommendations=PagesFor(plan);
        if(record==null && firstRecommendation==0)pages=recommendations;
        else
        {
            var planned=recommendations.Where(page=>page.Number>=firstRecommendation);
            pages=record==null?planned.ToList():record.Rounds.Select(history=>new Page(history.Number,
                history.Actions.Select((action,i)=>new Line(i,action.Move.Seat,action.Move.EndTurn,Move:action.Move,Record:action)).ToList(),history))
                .Concat(planned).ToList();
            // While a live recommendation is pending, keep the current round
            // selectable. Falling back to the last record labels the empty
            // live view as history and skips that record on the first Back.
            if(firstRecommendation>0 && record!=null && pages.Count>0 &&
                pages[^1].Record!=null && plan==null)
                pages.Add(new Page(firstRecommendation,new()));
        }
        if(manual && RoundIndex>=0){Show(RoundIndex);return;}
        manual=false;
        int shown=pages.FindIndex(page=>page.Record==null && page.Number==round);
        Show(shown>=0?shown:Math.Max(0,pages.Count-1));
    }

    private static List<Page> ReadPages(HudPlan plan)
    {
        var pages=new List<Page>();
        if(plan.Moves is {} recorded)
        {
            pages.Add(new(plan.Start,new()));
            for(int step=0;step<recorded.Length;step++)
            {
                var action=recorded[step];
                pages[^1].Lines.Add(new(step,action.Seat,action.EndTurn,Move:action));
                if(action.NextRound is not int round)continue;
                pages.Add(new(round,new()));
                if(action.NextPicks is {Length:>0} choices)pages[^1].Lines.Add(new(-1,Picks:choices));
            }
        }
        else ReadLegacyPages(pages,plan.Steps);

        // Ending a turn can advance the simulated board without recording a move in the new round.
        pages.RemoveAll(page=>page.Lines.Count==0);
        foreach(var page in pages)
        {
            var report=plan.Rounds?.FirstOrDefault(row=>row.Round==page.Number);
            var positions=page.Lines.Where(line=>line.Step>=0).Select(line=>(line.Step,line.Seat,line.End)).ToArray();
            page.DamageByStep=report?.DamageByAction(positions);
            if(plan.Kills is {} kills && positions.Length>0)
                page.Kills=HudRoundHp.PlaceEndKills(kills.Where(k=>k.Step>=positions[0].Step && k.Step<=positions[^1].Step).ToArray(),plan.Party,positions);
            page.EndLossByStep=report?.LossByAction(positions);
        }
        return pages;
    }

    private static void ReadLegacyPages(List<Page> pages,string steps)
    {
        int step=-1;
        foreach(string row in steps.Split('\n'))
        {
            if(TryRound(row,out int number,out var choices))
            {
                pages.Add(new(number,new()));
                if(choices.Trim() is {Length:>0} extra)pages[^1].Lines.Add(new(-1,LegacyBody:extra));
            }
            else if(pages.Count!=0 && !string.IsNullOrWhiteSpace(row))
            {
                var line=TryPlayerMove(row,out int seat,out string caption)?
                    new Line(++step,seat,caption.Split('〔')[0]=="结束回合",caption):
                    new Line(-1,LegacyBody:row);
                pages[^1].Lines.Add(line);
            }
        }
    }
    internal void MoveRound(int delta)
    {
        int index=RoundIndex+delta;
        if(index<0 || index>=pages.Count)return;
        manual=true;Show(index);Picked?.Invoke(selected);
    }
    internal void Filter(bool own)
    {
        OwnOnly=own;
        if(RoundIndex>=0)Show(RoundIndex);
    }
    internal void SelectNumber(int number)
    {
        int i=pages.FindIndex(p=>p.Record==null && p.Number==number);
        if(i>=0 && i!=RoundIndex){manual=true;Show(i);}
    }
    internal void SetWaits(HudGraph? graph)
    {
        var updated=new Dictionary<int,string[]>();
        var damage=new Dictionary<int,string?>();
        HudRouteProjection.Prompt[]? prompts=null;
        bool totalsChanged=false;
        // A fixed order still has cross-player waits in the local view.
        if(graph!=null && localSeat!=0)
        {
            var totals=graph.RoundDamageValues?.Select(values=>values.Text()).ToArray();
            if(totals==null)totalsChanged=roundDamage.Remove(graph.Round);
            else if(!roundDamage.TryGetValue(graph.Round,out var previous) || !previous.SequenceEqual(totals))
            {
                roundDamage[graph.Round]=totals;
                totalsChanged=true;
            }
            var route=HudRouteProjection.Create(graph,lastPlan,executed,readyRound,ready,potionMenu);
            prompts=route.Prompts;
            foreach(var action in route.Actions)
            {
                if(action.Seat+1==localSeat)damage.Add(action.Step,action.DamageText());
                if(action.Seat+1==localSeat && route.Waits.Contains(action.Step))
                    updated[action.Step]=HudRouteProjection.WaitFields(route.Waits[action.Step]);
            }
        }
        if(!totalsChanged && (graphPrompts??Array.Empty<HudRouteProjection.Prompt>()).SequenceEqual(prompts??Array.Empty<HudRouteProjection.Prompt>()) &&
            waitRound==(graph?.Round??-1) && waits.Count==updated.Count &&
            waits.All(x=>updated.TryGetValue(x.Key,out var value) && x.Value.SequenceEqual(value)) &&
            graphDamage.Count==damage.Count && graphDamage.All(x=>damage.TryGetValue(x.Key,out var value) && x.Value==value))return;
        waitRound=graph?.Round??-1;waits.Clear();
        graphDamage=damage;graphPrompts=prompts;
        foreach(var pair in updated)waits.Add(pair.Key,pair.Value);
        if(OwnOnly && RoundIndex>=0)Show(RoundIndex);
        else if(totalsChanged)
        {
            if(settingFrame)refreshTotals=true;
            else UpdateTotals();
        }
    }

    internal static string[] WaitFields(HudGraphAction[] waits,HudPlan? plan)
        =>HudRouteProjection.WaitFields(waits.Select(action=>HudRouteProjection.Source.FromAction(action,plan)));

    private static HBoxContainer TextFields(Color ink,bool small,params string[] fields)
    {
        var row=new HBoxContainer{MouseFilter=Control.MouseFilterEnum.Ignore};
        row.AddThemeConstantOverride("separation",HudTypography.FieldGap);
        foreach(var field in fields)row.AddChild(CombatHud.Caption(field,ink,small));
        return row;
    }

    private HudExecuted? executed;
    private bool settingFrame,refreshTotals;
    private int? pendingPage;

    internal void SetFrame(HudPlan? plan,int round,ulong viewer,HudBattleRecord? record,bool orderedOnly,
        IReadOnlyDictionary<uint,HudTargetLabel>? names,int currentRound,HudPotionMenu? menu,int readinessRound,
        ulong[] ended,HudExecuted? progress,HudGraph? graph,bool live)
    {
        settingFrame=true;
        int? page;
        bool totals;
        try
        {
            Set(plan,round,viewer,record,live?currentRound:0);
            ShowOriginalOrder(orderedOnly);
            SetTargetNames(names,currentRound);
            SetPotionMenu(menu,viewer);
            SetReadyEnds(readinessRound,ended,progress);
            SetWaits(graph);
            page=pendingPage;
            totals=refreshTotals;
        }
        finally
        {
            settingFrame=false;
            pendingPage=null;
            refreshTotals=false;
        }
        if(page is int selectedPage)StageRows(selectedPage);
        else if(totals)UpdateTotals();
        AdvanceRows();
    }
    internal void SetReadyEnds(int round,ulong[] seats,HudExecuted? progress=null)
    {
        if(round==readyRound && ready.SequenceEqual(seats) && HudExecuted.Same(executed,progress))return;
        // A replacement list can take multiple frames to build. Retire the
        // acknowledged prompt immediately, leaving history and future turns alone.
        if(progress is {TurnStartAnswered:true} && executed?.AnsweredFor(progress.Round)!=true)
            foreach(var child in rows.GetChildren())
                if(child is Control row && row.HasMeta("turnStartRound") &&
                    row.GetMeta("turnStartRound").AsInt32()==progress.Round)row.Hide();
        readyRound=round;ready=seats;executed=progress;
        if(RoundIndex>=0)Show(RoundIndex);
    }

    internal void SetPotionMenu(HudPotionMenu? menu,ulong viewer)
    {
        if(potionViewer==viewer && HudPotionMenu.Same(potionMenu,menu))return;
        potionMenu=menu;potionViewer=viewer;
        Show(Math.Max(0,RoundIndex));
    }

    private void PlayerTotals()=>RoundOverview.RenderSummary(Roster,selected,lastPlan,localSeat,
        ListMode?(seats.Length>1?SummaryInset:HudTypography.RowInset):HudDependencyView.PlayerTitleInset,
        ReviewingHistory?null:roundDamage.GetValueOrDefault(selected),ReviewingHistory?battleRecord:null);
    private void RefreshOverview()=>Overview.Render(pages.Select(p=>new RoundOverview.Entry(p.Number,p.Record)).ToArray(),
        lastPlan,battleRecord,RoundIndex,localSeat,roundDamage);
    private void UpdateTotals()
    {
        PlayerTotals();
        if(Overview.Panel.Visible)RefreshOverview();
    }
    private void Show(int index)
    {
        if(settingFrame){pendingPage=index;return;}
        DiscardRowBuild();
        foreach(var _ in BuildRows(index)){}
    }

    private void StageRows(int index)
    {
        DiscardRowBuild();
        stagedRows=NewRows();stagedRows.Hide();
        Scroll.AddChild(stagedRows);
        rowBuilder=BuildRows(index).GetEnumerator();
    }

    private void AdvanceRows()
    {
        if(rowBuilder==null)return;
        var start=System.Diagnostics.Stopwatch.GetTimestamp();
        while(rowBuilder.MoveNext())
            if(System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds>=3)return;
        rowBuilder.Dispose();rowBuilder=null;
        var completed=stagedRows!;
        stagedRows=null;
        int scroll=Scroll.ScrollVertical;
        Scroll.RemoveChild(rows);rows.QueueFree();
        rows=completed;rows.Show();
        Scroll.ScrollVertical=scroll;
    }

    private void DiscardRowBuild()
    {
        rowBuilder?.Dispose();rowBuilder=null;
        if(stagedRows==null)return;
        Scroll.RemoveChild(stagedRows);stagedRows.QueueFree();stagedRows=null;
    }

    private IEnumerable<bool> BuildRows(int index)
    {
        textWidths.Clear();
        visibleActions.Clear();
        visibleChoices.Clear();
        visibleWaits.Clear();
        int stripe=0;
        int oldScroll=Scroll.ScrollVertical;
        if(stagedRows==null)
            foreach(var child in rows.GetChildren()){rows.RemoveChild(child);child.QueueFree();}
        var page=pages.ElementAtOrDefault(index);
        bool same=page!=null && selected==page.Number && ReviewingHistory==(page.Record!=null);
        ReviewingHistory=page?.Record!=null;
        seats=(ReviewingHistory?battleRecord?.Party:lastPlan?.Party)??Array.Empty<HudSeat>();
        Round.Visible=pages.Count>0;
        Scroll.Visible=ListMode && pages.Count>0 && !Overview.Panel.Visible;
        var menu=potionMenu;
        if(!ReviewingHistory && ListMode && menu!=null && (page==null || page.Number==menu.Round))
        {
            var hints=waitRound==menu.Round && graphPrompts!=null?graphPrompts:
                menu.Prompts.Select(prompt=>new HudRouteProjection.Prompt(null,
                    Array.FindIndex(menu.Party,player=>player.Id==prompt.Chooser),prompt.Text()??"")).ToArray();
            foreach(var hint in hints)
            {
                if(hint.Text.Length==0 || (uint)hint.Seat>=(uint)menu.Party.Length ||
                    OwnOnly && !originalOrderOnly && menu.Party[hint.Seat].Id!=potionViewer)continue;
                var (row,badge)=AddSeatRow(menu.Party,hint.Seat+1,stripe++%2==0);
                if(menu.Party.Length==1 && menu.Prompts.Any(p=>p.Contract?.Timing=="PlayerTurnStart"))
                    row.GetParent().SetMeta("turnStartRound",menu.Round);
                AddChoice(row,badge,hint.Text,"HudPotionChoice");
                yield return false;
            }
        }
        if(page==null){selected=-1;FitActionColumns();PlayerTotals();yield break;}

        Round.Text=Ui.Turn(page.Number);
        selected=page.Number;
        PlayerTotals();
        if(Overview.Panel.Visible)RefreshOverview();
        if(!ListMode){IdealWidth=0;yield break;}
        int firstStep=page.Lines.FirstOrDefault(line=>line.Step>=0)?.Step??0;
        var started=menu?.Round==page.Number?menu.StartedSteps(page.Lines
            .Where(line=>line.Step>=0).Select(line=>(line.Step-firstStep,line.Move)),seats,executed):null;
        foreach(var line in page.Lines)
        {
            if(ReviewingHistory)
            {
                if(line.Record?.Expected is {Move:{} recommendation} expected)
                {
                    AddIndentedCaption(Ui.Text("route.original_recommendation"));
                    AddRow(new(line.Step,recommendation.Seat,recommendation.EndTurn,Move:recommendation,Crossed:expected),null,stripe%2==0);
                    AddIndentedCaption(Ui.Text("route.actual_action"));
                }
                AddRow(line,null,stripe++%2==0);
                yield return false;
                continue;
            }
            if(!originalOrderOnly && seats.Length>1 && line.Seat>=0 && line.Seat+1!=localSeat ||
                line.Step>=0 && (executed?.Includes(page.Number,line.Step-firstStep)==true ||
                    started?.ContainsKey(line.Step-firstStep)==true))continue;
            if(page.Number==readyRound && line.End && (uint)line.Seat<(uint)seats.Length && ready.Contains(seats[line.Seat].Id))
                continue;
            if(OwnOnly && !originalOrderOnly && waitRound==page.Number && line.Step>=0 && waits.TryGetValue(line.Step-firstStep,out var wait))
            {
                var inset=new MarginContainer{Name="HudWait"+line.Step,CustomMinimumSize=new(0,HudTypography.ActionRowHeight()),
                    MouseFilter=Control.MouseFilterEnum.Ignore};
                inset.AddThemeConstantOverride("margin_left",SummaryInset);
                inset.AddThemeConstantOverride("margin_right",0);
                inset.AddThemeConstantOverride("margin_top",0);
                inset.AddThemeConstantOverride("margin_bottom",0);
                inset.AddChild(TextFields(HudTypography.Damage,true,wait));
                RowOutput.AddChild(inset);visibleWaits.Add(inset);
            }
            string? reading=OwnOnly && !originalOrderOnly && waitRound==page.Number &&
                graphDamage.TryGetValue(line.Step-firstStep,out var amount)?amount??"":null;
            // NextPicks belongs to the preceding turn boundary and has no action
            // step. The active prompt already includes this chooser's remaining picks.
            var shown=line;
            if(line is {Step:<0,Picks:{Length:>0}} && executed?.AnsweredFor(page.Number)==true)continue;
            if(line is {Step:<0,Picks:{Length:>0} picks} && menu?.Round==page.Number)
            {
                var rest=picks.Where(pick=>pick.Seat<=0 || pick.Seat>seats.Length ||
                    !menu.Prompts.Any(prompt=>prompt.Chooser==seats[pick.Seat-1].Id &&
                        prompt.Cards!=null && prompt.Contract?.Timing=="PlayerTurnStart")).ToArray();
                if(rest.Length==0)continue;
                if(rest.Length!=picks.Length)shown=line with {Picks=rest};
            }
            AddRow(shown,reading,stripe++%2==0);
            yield return false;
        }
        var report=lastPlan?.Rounds?.FirstOrDefault(r=>r.Round==selected);
        if(!ReviewingHistory && (!OwnOnly || originalOrderOnly) && report is {IncludesBlockDamage:true,StepDamage:null,Damage:not null})
        {
            int unlisted=report.Damage.Sum()-(report.CardDamage?.Values.Sum()??0);
            if(unlisted>0)RowOutput.AddChild(TextFields(HudTypography.Damage,false,Ui.Text("ui.076"),Ui.Text("ui.077",unlisted)));
        }
        FitActionColumns();
        Scroll.ScrollVertical=same?oldScroll:0;
    }

    // A new label has no allocated width until Godot sorts its containers.
    // Measure every standalone pick against the route columns before sizing the panel.
    private void AddChoice(HBoxContainer row,PanelContainer? badge,string text,string name)
    {
        var label=HudTypography.ChoiceCaption(text);
        label.Name=name;
        label.SizeFlagsHorizontal=Control.SizeFlags.ExpandFill;
        var fields=new HBoxContainer{MouseFilter=Control.MouseFilterEnum.Ignore,SizeFlagsHorizontal=Control.SizeFlags.ExpandFill};
        fields.AddThemeConstantOverride("separation",ActionGap);
        var divider=HudTypography.ActionMetricRule(continuous:true);
        divider.Name="HudListMetricRule";divider.Hide();
        var metrics=new Control{MouseFilter=Control.MouseFilterEnum.Ignore,Visible=false};
        fields.AddChild(label);fields.AddChild(divider);fields.AddChild(metrics);
        row.AddChild(fields);
        visibleChoices.Add((row,badge,label,text,divider,metrics));
    }

    private void AddIndentedCaption(string text)
    {
        var inset=new MarginContainer{CustomMinimumSize=new(0,HudTypography.ActionRowHeight()),MouseFilter=Control.MouseFilterEnum.Ignore};
        inset.AddThemeConstantOverride("margin_left",seats.Length>1?SummaryInset:HudTypography.RowInset);
        inset.AddChild(HudTypography.ChoiceCaption(text));
        RowOutput.AddChild(inset);visibleWaits.Add(inset);
    }
    private readonly Dictionary<(Font Font,int Size,string Text),float> textWidths=new();
    private float TextWidth(Label label,string text)
    {
        if(text.Length==0)return 0;
        var font=label.GetThemeFont("font");
        int size=label.GetThemeFontSize("font_size");
        if(textWidths.TryGetValue((font,size,text),out float width))return width;
        width=Mathf.Ceil(font.GetStringSize(text,fontSize:size).X)+1;
        textWidths.Add((font,size,text),width);
        return width;
    }

    internal float IdealWidth {get;private set;}
    private float layoutWidth;
    internal void SizeForWidth(float width)
    {
        if(Mathf.IsEqualApprox(layoutWidth,width))return;
        layoutWidth=width;
        if(rowBuilder==null)FitActionColumns();
    }
    private void FitActionColumns()
    {
        if(visibleActions.Count==0 && visibleChoices.Count==0){IdealWidth=0;return;}
        float badge=visibleActions.Select(c=>c.Badge).Concat(visibleChoices.Select(c=>c.Badge)).OfType<PanelContainer>()
            .Select(box=>box.GetChild<Label>(0).GetCombinedMinimumSize().X+box.GetThemeStylebox("panel").GetMinimumSize().X)
            .DefaultIfEmpty().Max();
        var damage=default(HudActionMetric.Columns);
        var energy=default(HudActionMetric.Columns);
        float rightGap=0;
        foreach(var column in visibleActions)
        {
            damage=damage.Include(column.Damage.Metric);
            energy=energy.Include(column.Energy.Metric);
            if((column.Damage.Metric??column.Energy.Metric) is {} firstMetric)
                rightGap=Math.Max(rightGap,HudTypography.ExtraGapAfterMetricRule(firstMetric.Text));
        }
        float numbers=(damage.Width>0?damage.Width+ActionGap:0)+(energy.Width>0?energy.Width+ActionGap:0);
        if(numbers>0)numbers+=1+ActionGap+rightGap;
        var seatRow=visibleActions.Count>0?visibleActions[0].Row:visibleChoices[0].Row;
        var rowStyle=seatRow.GetParent<PanelContainer>().GetThemeStylebox("panel");
        int gap=badge>0?seatRow.GetThemeConstant("separation"):0;
        int captionInset=Mathf.CeilToInt(rowStyle.GetContentMargin(Side.Left)+badge+gap);
        foreach(var wait in visibleWaits)
            if(wait.GetThemeConstant("margin_left")!=captionInset)wait.AddThemeConstantOverride("margin_left",captionInset);
        float margins=rowStyle.GetMinimumSize().X+gap;
        float reserved=margins+badge+numbers+Scroll.GetVScrollBar().GetCombinedMinimumSize().X;
        float room=layoutWidth<=0?float.MaxValue:Math.Max(64,layoutWidth-reserved);
        float natural=0,rendered=0;
        float Gap(string text)=>numbers>0?HudTypography.ExtraGapBeforeMetrics(text):0;
        var targeted=visibleActions.Where(column=>column.TargetLabel!=null).ToArray();
        float widestTitle=targeted.Select(column=>TextWidth(column.Card,column.Name)).DefaultIfEmpty().Max();
        float titleBeforeTarget=widestTitle;
        foreach(var c in targeted)
        {
            var label=c.TargetLabel!;
            bool outlined=label.GetParent() is PanelContainer;
            float full=c.TargetWidth+Gap(outlined?"":c.TargetName);
            if(widestTitle+ActionGap+full<=room)continue;
            titleBeforeTarget=Math.Min(titleBeforeTarget,Math.Max(room*.42f,room-ActionGap-full));
            if(c.TargetModel is {HasParenthesizedName:true} target)
            {
                float minimum=c.TargetWidth-TextWidth(label,c.TargetName)+TextWidth(label,target.Minimum)+
                    Gap(outlined?"":target.Minimum);
                titleBeforeTarget=Math.Min(titleBeforeTarget,Math.Max(1,room-ActionGap-minimum));
            }
        }
        foreach(var c in visibleActions)
        {
            float card=TextWidth(c.Card,c.Name);
            bool outlined=c.TargetLabel?.GetParent() is PanelContainer;
            float Padding(string text)=>Gap(outlined?"":text);
            float full=c.TargetLabel==null?card+Gap(c.Name):widestTitle+ActionGap+c.TargetWidth+Padding(c.TargetName);
            natural=Math.Max(natural,full);
            float CardFit(string text)=>TextWidth(c.Card,text)+(c.TargetLabel==null?Gap(text):0);
            c.Card.Text=RouteTextWrap.Fit(c.Name,c.TargetLabel==null?room:titleBeforeTarget,CardFit);
            var titleLines=c.Card.Text.Split('\n');
            float used=c.TargetLabel==null?titleLines.Max(t=>TextWidth(c.Card,t)):titleBeforeTarget;
            c.Card.CustomMinimumSize=new(used,0);
            HudTypography.SizeRouteLines(c.Card,titleLines.Length);
            if(c.TargetLabel is {} label)
            {
                float trim=c.TargetWidth-TextWidth(label,c.TargetName);
                float fit=Math.Max(1,room-used-ActionGap-trim);
                float TargetFit(string value)=>TextWidth(label,value)+Padding(value);
                if(c.TargetModel is {HasParenthesizedName:true} model)
                {
                    label.Text=model.Fit(value=>TextWidth(label,value),Math.Max(1,fit-Padding(model.Minimum)));
                }
                else label.Text=RouteTextWrap.Fit(c.TargetName,fit,TargetFit);
                var targetLines=label.Text.Split('\n');
                float text=targetLines.Max(t=>TextWidth(label,t));
                label.CustomMinimumSize=new(text,0);
                HudTypography.SizeRouteLines(label,targetLines.Length);
                c.Target.CustomMinimumSize=new(text+trim,0);
                used+=ActionGap+targetLines.Max(TargetFit)+trim;
            }
            else used=titleLines.Max(CardFit);
            foreach(var detail in c.Details)
            {
                if(detail.Label is not {} detailLabel)
                {
                    float width=detail.Control.GetCombinedMinimumSize().X;
                    natural=Math.Max(natural,width+Gap(""));
                    used=Math.Max(used,width+Gap(""));
                    continue;
                }
                float arrowSpace=detail.TargetInset==null?0:c.Target.GetChild<Control>(0).GetCombinedMinimumSize().X+2*ActionGap;
                float inset=detail.TargetInset==null?0:titleBeforeTarget+arrowSpace;
                if(detail.TargetInset is {} targetInset)
                {
                    int padding=Mathf.RoundToInt(inset);
                    if(targetInset.GetThemeConstant("margin_left")!=padding)
                        targetInset.AddThemeConstantOverride("margin_left",padding);
                }
                float DetailFit(string text)=>TextWidth(detailLabel,text)+detail.Outline+Gap(detail.Outline>0?"":text);
                natural=Math.Max(natural,DetailFit(detail.Text)+(detail.TargetInset==null?0:widestTitle+arrowSpace));
                detailLabel.Text=RouteTextWrap.Fit(detail.Text,Math.Max(1,room-inset),DetailFit);
                var detailLines=detailLabel.Text.Split('\n');
                HudTypography.SizeRouteLines(detailLabel,detailLines.Length);
                used=Math.Max(used,inset+detailLines.Max(DetailFit));
            }
            rendered=Math.Max(rendered,used);
        }
        foreach(var choice in visibleChoices)
        {
            float ChoiceFit(string text)=>TextWidth(choice.Label,text)+Gap(text);
            natural=Math.Max(natural,ChoiceFit(choice.Text));
            choice.Label.Text=RouteTextWrap.Fit(choice.Text,room,ChoiceFit);
            var lines=choice.Label.Text.Split('\n');
            HudTypography.SizeRouteLines(choice.Label,lines.Length);
            rendered=Math.Max(rendered,lines.Max(ChoiceFit));
        }
        IdealWidth=reserved+natural;
        foreach(var c in visibleActions)
        {
            if(c.Badge!=null)c.Badge.CustomMinimumSize=new(badge,0);
            c.Description.CustomMinimumSize=new(rendered,0);
            c.Damage.Fit(damage);c.Energy.Fit(energy);
            c.Divider.CustomMinimumSize=new(1+rightGap,0);
            c.Divider.Visible=numbers>0;
            c.Target.Visible=c.TargetLabel!=null;
        }
        foreach(var choice in visibleChoices)
        {
            bool hasMetrics=numbers>0;
            choice.Divider.Visible=choice.Metrics.Visible=hasMetrics;
            choice.Label.SizeFlagsHorizontal=hasMetrics?Control.SizeFlags.Fill:Control.SizeFlags.ExpandFill;
            if(choice.Badge!=null)choice.Badge.CustomMinimumSize=new(badge,0);
            choice.Label.CustomMinimumSize=new(hasMetrics?rendered:0,choice.Label.CustomMinimumSize.Y);
            choice.Divider.CustomMinimumSize=new(1+rightGap,0);
            choice.Metrics.CustomMinimumSize=new(Math.Max(0,numbers-1-rightGap-2*ActionGap),0);
        }
    }
    private (HBoxContainer Row,PanelContainer? Badge) AddSeatRow(HudSeat[] party,int seat,bool alternate)
    {
        var background=new PanelContainer{CustomMinimumSize=new(0,HudTypography.ActionRowHeight()),MouseFilter=Control.MouseFilterEnum.Pass};
        background.AddThemeStyleboxOverride("panel",HudTypography.Row(alternate));
        RowOutput.AddChild(background);
        var row=new HBoxContainer{MouseFilter=Control.MouseFilterEnum.Pass};
        row.AddThemeConstantOverride("separation",ActionGap);
        background.AddChild(row);
        if(party.Length<=1 || seat<=0)return (row,null);
        var badge=new PanelContainer{SizeFlagsVertical=Control.SizeFlags.ShrinkCenter};
        badge.AddThemeStyleboxOverride("panel",SeatBox(party.ElementAtOrDefault(seat-1),SeatBadgeInset,0));
        badge.AddChild(CombatHud.Caption($"P{seat}",HudTypography.Ink));
        row.AddChild(badge);
        return (row,badge);
    }

    private void AddRow(Line row,string? damageReading,bool alternate)
    {
        int seat=row.Seat+1,step=row.Step;
        bool solo=seats.Length==1;
        var typed=row.Move;
        string detail="",name="";
        string? legacyTarget=null;
        bool potion=typed?.IsPotion??false;
        if(typed!=null)name=typed is {Kind:HudMoveKind.Choice,Picks.Length:>0}?"":typed.Text();
        else
        {
            string body=row.LegacyBody;
            int at=body.IndexOf('〔');
            detail=at>=0?body[at..]:"";
            if(at>=0)body=body[..at];
            string[] move=body.Split(" → ",2);
            string original=move[0];
            potion=original.StartsWith("用药 ",StringComparison.Ordinal) ||
                lastPlan?.Terms?.Any(term=>term.Table=="potions" && (original==term.Source || original.StartsWith(term.Source+"（药水槽 ")))==true;
            name=Ui.Route(original.StartsWith("用药 ",StringComparison.Ordinal)?original[3..]:original,lastPlan,cardCaption:!potion);
            if(move.Length>1)legacyTarget=move[1];
        }
        HudTargetLabel? liveTarget=!ReviewingHistory && lastPlan?.EnemyTargets?.TryGetValue(step,out uint id)==true && CurrentTargetNames?.TryGetValue(id,out var label)==true?
            label:null;
        var targetModel=liveTarget??HudTargetLabel.For(typed?.Target,legacyTarget,lastPlan);
        if(solo && targetModel?.Seat==1)targetModel=null;
        string? targetText=targetModel?.Text();
        var kills=pages[RoundIndex].Kills.Where(k=>k.Step==step && (!k.IsTarget || targetText==null)).ToArray();
        var firstDefeated=targetText==null?kills.FirstOrDefault():null;
        if(firstDefeated?.Label(lastPlan,CurrentTargetNames) is {} victimLabel)
        {
            targetModel=victimLabel;
            targetText=victimLabel.Text();
        }
        else firstDefeated=null;
        var (line,badge)=AddSeatRow(seats,seat,alternate);
        if(!ReviewingHistory && solo && step<0 && row.Picks is {Length:>0})
            line.GetParent().SetMeta("turnStartRound",selected);
        if(row.Crossed!=null)
        {
            var strike=new Control{Name="HudRecordedStrike",MouseFilter=Control.MouseFilterEnum.Ignore};
            strike.Draw+=()=>
            {
                float middle=Mathf.Round(HudTypography.ActionRowHeight()/2);
                strike.DrawLine(new(0,middle),new(strike.Size.X,middle),HudTypography.Ink,1);
            };
            strike.Resized+=strike.QueueRedraw;
            line.GetParent<PanelContainer>().AddChild(strike);
        }
        var content=new VBoxContainer{SizeFlagsHorizontal=Control.SizeFlags.ExpandFill,MouseFilter=Control.MouseFilterEnum.Pass};
        content.AddThemeConstantOverride("separation",0);line.AddChild(content);
        ActionColumns? columns=null;
        if(name.Length!=0)
        {
            var action=new HBoxContainer{MouseFilter=Control.MouseFilterEnum.Pass};
            action.AddThemeConstantOverride("separation",ActionGap);content.AddChild(action);
            var descriptionBlock=new VBoxContainer{MouseFilter=Control.MouseFilterEnum.Pass};
            descriptionBlock.AddThemeConstantOverride("separation",0);action.AddChild(descriptionBlock);
            var description=new HBoxContainer{MouseFilter=Control.MouseFilterEnum.Pass};
            description.AddThemeConstantOverride("separation",ActionGap);descriptionBlock.AddChild(description);
            var snapshot=ReviewingHistory?null:lastPlan?.Rounds?.FirstOrDefault(r=>r.Round==selected);
            var title=CombatHud.Caption(name,potion?HudTypography.Damage:row.End?new("#bdcbd1"):new("#fffcf4"));
            title.SizeFlagsHorizontal=Control.SizeFlags.Fill;
            description.AddChild(title);
            int dealt=row.Record?.Damage??pages[RoundIndex].DamageByStep?.GetValueOrDefault(step)??0;
            var damageText=row.Crossed?.DamageText()??damageReading??(dealt>0?dealt.ToString(Ui.Culture):"");
            var damage=new HudActionMetric.Cell(HudActionMetric.Format("ui.080",damageText,HudTypography.Damage),"HudListDamage",top:true);
            int? left=row.Record?.Energy??row.Crossed?.Energy??
                (snapshot?.EnergyAfter?.TryGetValue(step,out int energyLeft)==true?energyLeft:null);
            var resource=HudActionMetric.Format("ui.081",left?.ToString(Ui.Culture),new("#bacbd0"));
            int? lost=row.Record?.Loss??row.Crossed?.EndLoss??
                (pages[RoundIndex].EndLossByStep?.TryGetValue(step,out int endLoss)==true?endLoss:null);
            if(lost is int loss && (row.End || loss!=0))
                resource=HudActionMetric.Format(loss<0?"ui.078":"ui.079",
                    loss==0?null:Math.Abs((long)loss).ToString(Ui.Culture),loss<0?HudTypography.Heal:HudTypography.Loss);
            var energy=new HudActionMetric.Cell(resource,"HudListResource",top:true);

            var divider=HudTypography.ActionMetricRule(continuous:true);
            divider.Name="HudListMetricRule";
            action.AddChild(divider);action.AddChild(damage.Control);action.AddChild(energy.Control);
            float targetWidth=0;Label? targetLabel=null;
            var destination=new HBoxContainer{SizeFlagsHorizontal=Control.SizeFlags.Fill,Alignment=BoxContainer.AlignmentMode.Begin};
            destination.AddThemeConstantOverride("separation",ActionGap);
            description.AddChild(destination);
            if(targetText!=null)
            {
                var arrow=CombatHud.Caption("→",new("#c5d6dc"));
                if(firstDefeated!=null)arrow.SelfModulate=Colors.Transparent;
                destination.AddChild(arrow);
                var target=CombatHud.Caption(targetText,new("#c5d6dc"));
                target.Name="HudListTarget";
                targetLabel=target;target.HorizontalAlignment=HorizontalAlignment.Left;
                bool lethalTarget=firstDefeated!=null || pages[RoundIndex].Kills.Any(k=>k.Step==step && k.IsTarget);
                if(lethalTarget)
                {
                    target.AddThemeColorOverride("font_color",HudTypography.Kill);
                    destination.AddChild(CombatHud.Outline(target,Ui.Text(firstDefeated==null?"ui.082":"ui.085")));
                }
                else
                {
                    var padded=new MarginContainer{MouseFilter=Control.MouseFilterEnum.Ignore};
                    padded.AddThemeConstantOverride("margin_left",CombatHud.TargetInset);
                    padded.AddThemeConstantOverride("margin_right",CombatHud.TargetInset);
                    destination.AddChild(padded);padded.AddChild(target);
                }
                float nameWidth=TextWidth(target,target.Text)+2;
                targetWidth=nameWidth+arrow.GetCombinedMinimumSize().X+ActionGap+2*CombatHud.TargetInset;
                if(lethalTarget)target.CustomMinimumSize=new(Math.Min(nameWidth,145),0);
            }
            columns=new(line,badge,descriptionBlock,title,title.Text,destination,targetLabel,targetModel,targetLabel?.Text??"",targetWidth,damage,energy,divider);
            visibleActions.Add(columns);
        }
        void AddDetail(Control control,Label? caption=null,float outline=0)
        {
            (columns?.Description??content).AddChild(control);
            columns?.Details.Add(new(control,caption,caption?.Text??"",outline));
        }
        var restores=lastPlan?.Rounds?.FirstOrDefault(r=>r.Round==selected)?.Revives?.GetValueOrDefault(step);
        if(restores!=null)foreach(var e in restores)
        {
            var revivedSeat=Array.FindIndex(lastPlan!.Party,s=>s.Id==e.Seat)+1;
            var fields=new List<string>(3);
            if(!solo)fields.Add($"P{revivedSeat}");
            fields.Add(Ui.Text("ui.083",DeathSaves.Name(e)));
            if(e.Hp>1)fields.Add(Ui.Text("ui.084",e.Hp));
            AddDetail(TextFields(new("#cfba90"),false,fields.ToArray()));
        }
        foreach(var kill in kills)
        {
            if(ReferenceEquals(kill,firstDefeated))continue;
            var caption=CombatHud.Caption(kill.Caption(lastPlan,CurrentTargetNames),new("#ffedbf"));
            var victim=CombatHud.Outline(caption,Ui.Text("ui.085"));
            victim.SizeFlagsHorizontal=Control.SizeFlags.ShrinkBegin;
            float outline=victim.GetThemeStylebox("panel").GetMinimumSize().X;
            if(columns?.TargetLabel!=null)
            {
                var inset=new MarginContainer{MouseFilter=Control.MouseFilterEnum.Ignore};
                columns.Description.AddChild(inset);inset.AddChild(victim);
                columns.Details.Add(new(inset,caption,caption.Text,outline,inset));
            }
            else AddDetail(victim,caption,outline);
        }
        if(detail.Length==0 && typed==null && row.Picks==null)return;
        int picker=solo?1:seat;
        var picks=new List<string>();
        foreach(Match m in Regex.Matches(detail,@"〔([^〕]+)〕"))
        {
            var pickText=m.Groups[1].Value;
            string prefix=$"P{picker} ";
            if(pickText.StartsWith(prefix,StringComparison.Ordinal))pickText=pickText[prefix.Length..];
            picks.Add(pickText);
        }
        var recordedPicks=typed?.InlinePicks()??row.Picks;
        string pickTextDisplay=recordedPicks!=null?string.Join(Ui.Text("ui.086"),recordedPicks.Select(pick=>pick.Text(picker))):
            Ui.Route(string.Join(Ui.Text("ui.086"),picks),lastPlan,cardCaption:true);
        if(pickTextDisplay.Length==0)return;
        if(columns==null)
        {
            AddChoice(line,badge,pickTextDisplay,"HudListChoice");
            return;
        }
        var pick=HudTypography.ChoiceCaption(pickTextDisplay);
        pick.Name="HudListChoice";

        AddDetail(pick,pick);
    }
}
