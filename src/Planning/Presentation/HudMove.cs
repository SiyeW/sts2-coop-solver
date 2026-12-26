using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using CoopBots.Kernel;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Monsters;

namespace CoopSolver;

internal enum HudMoveKind { EndTurn, Card, Potion, Choice, UndoEndTurn }
internal enum HudOutcome { Unknown, Win, Loss }

internal sealed record HudName(string Table,string Key,
    [property:System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    decimal? Count=null)
{
    internal static HudName? From(LocString? value)=>value==null?null:new(value.LocTable,value.LocEntryKey,
        value.Variables.TryGetValue("Count",out var number) && number is decimal count?count:null);
    internal string Read()
    {
        if(string.IsNullOrEmpty(Key))return Ui.Missing;
        if(!string.IsNullOrEmpty(Table) && LocManager.Instance!=null &&
            LocString.GetIfExists(Table,Key) is {} text)
        {
            if(Count is decimal count)text.Add("Count",count);
            else if(Table=="monsters" && Key=="TEST_SUBJECT.name")return ModelDb.Monster<TestSubject>().Title.GetFormattedText();
            return text.GetFormattedText();
        }
        return Key.Split('.')[0];
    }
}

internal sealed record HudPosition(bool Left,int Column,int? Row)
{
    internal static HudPosition? From(string? label)=>Read(label??"",out _);
    internal static HudPosition? Read(string label,out string name)
    {
        name=label;
        int open=label.LastIndexOf('（');
        if(open<0 || label.Length-open<4 || label[^1]!='）')return null;
        char side=label[open+1];
        if(side is not ('左' or '右'))return null;
        var position=label.AsSpan(open+2,label.Length-open-3);
        int separator=position.IndexOf('上');
        if(!int.TryParse(separator<0?position:position[..separator],NumberStyles.None,CultureInfo.InvariantCulture,out int column))
            return null;
        int? row=null;
        if(separator>=0)
        {
            if(!int.TryParse(position[(separator+1)..],NumberStyles.None,CultureInfo.InvariantCulture,out int n))return null;
            row=n;
        }
        name=label[..open];
        return new(side=='左',column,row);
    }
    internal string Label()=>Ui.Text(Left?"target.left":"target.right",Column)+
        (Row is int row?Ui.Text("target.row",row):"");
}

internal sealed record HudTarget(HudName? Name,int Seat=0,HudPosition? Position=null,string? UnknownName=null,
    [property:System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    bool PositionAtAction=false)
{
    internal static HudTarget Of(Creature creature,int seat=0,string? position=null)
    {
        var name=HudName.From(creature.Player?.Character.Title??creature.Monster?.Title);
        return new(name,seat,HudPosition.From(position),name==null?creature.Name.ToString():null);
    }
}

internal sealed record HudCardModifier(bool Enchantment,string Id,int? Amount)
{
    internal string Text(bool legacy=false)
    {
        string table=Enchantment?"enchantments":"afflictions";
        string title=new HudName(table,Id+".title").Read();
        return Amount is int n?Ui.NumberedCaption(title,n.ToString(legacy?CultureInfo.CurrentCulture:Ui.Culture),legacy):title;
    }
}

internal sealed record HudCardLabel(string Id,int Upgrade,HudCardModifier[]? Modifiers=null,int Replay=0,string Fee="",int Copy=0)
{
    internal string Text(bool legacy=false)=>
        new HudName("cards",Id+".title").Read()+(Upgrade<=0?"":Upgrade==1?"+":"+"+Upgrade)+Suffix(legacy);

    internal string Suffix(bool legacy)
    {
        bool fullWidth=legacy || Ui.UsesCompactCaptionSpacing;
        var parts=Modifiers?.Select(m=>m.Text(legacy)).ToList()??new List<string>();
        if(Replay>0)
        {
            string title=legacy?"重放":Ui.Text("format.018");
            parts.Add(Replay==1?title:Ui.NumberedCaption(title,Replay.ToString(legacy?CultureInfo.CurrentCulture:Ui.Culture),legacy));
        }
        if(Fee.Length!=0)parts.Add(legacy?Fee+"费":Ui.Text("format.013",Fee));
        string result=parts.Count==0?"":(fullWidth?"（":" (")+string.Join(legacy?"、":Ui.Text("ui.044"),parts)+(fullWidth?"）":")");
        if(Copy>0)result+=(fullWidth?"（":" (")+(legacy?$"第{Copy}张":Ui.Text("format.011",Copy))+(fullWidth?"）":")");
        return legacy?result:Ui.Punctuation(result);
    }
}

internal enum HudChoiceIntent
{
    Choose,Discard,Exhaust,Retrieve,ToHand,DrawTop,Upgrade,Transform,Copy,Replay,Sly,Ethereal,Retain,Play,Free
}

internal sealed record HudPick(int Seat,HudCardLabel[] Cards,
    [property:System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    bool Discard=false,
    [property:System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    HudChoiceIntent Intent=HudChoiceIntent.Choose)
{
    internal static HudChoiceIntent Describe(KernelChoice? choice)=>choice?.Effect switch {
        "Discard" or "DiscardAndDraw"=>HudChoiceIntent.Discard,
        "Exhaust"=>HudChoiceIntent.Exhaust,
        "MoveToHand" or "MoveToHandFreeThisTurn" when choice.Pile is PileType.Discard or PileType.Exhaust=>HudChoiceIntent.Retrieve,
        "MoveToHand" or "MoveToHandFreeThisTurn"=>HudChoiceIntent.ToHand,
        "MoveToDrawTop"=>HudChoiceIntent.DrawTop,
        "Upgrade"=>HudChoiceIntent.Upgrade,
        "Transform"=>HudChoiceIntent.Transform,
        "Duplicate"=>HudChoiceIntent.Copy,
        "Modify" when choice.Source=="TRANSFIGURE"=>HudChoiceIntent.Replay,
        "ApplySly"=>HudChoiceIntent.Sly,
        "ApplyEthereal"=>HudChoiceIntent.Ethereal,
        "ApplyRetain"=>HudChoiceIntent.Retain,
        "AutoPlayRepeated"=>HudChoiceIntent.Play,
        "SetFreeThisCombat"=>HudChoiceIntent.Free,
        _=>HudChoiceIntent.Choose
    };

    internal static bool IsDiscard(KernelChoice? choice)=>Describe(choice)==HudChoiceIntent.Discard;

    internal static HudPick From(int seat,KernelChoice choice)
    {
        var intent=Describe(choice);
        return new(seat,Advisor.ChoiceCards(choice),intent==HudChoiceIntent.Discard,intent);
    }

    private static (string Key,string Legacy,string? Keyword) Caption(HudChoiceIntent intent)=>intent switch {
        HudChoiceIntent.Discard=>("format.023","丢弃 ",null),
        HudChoiceIntent.Exhaust=>("format.021","消耗 ",null),
        HudChoiceIntent.Retrieve=>("format.022","取回 ",null),
        HudChoiceIntent.ToHand=>("choice.to_hand","放入手牌 ",null),
        HudChoiceIntent.DrawTop=>("choice.draw_top","放到抽牌堆顶 ",null),
        HudChoiceIntent.Upgrade=>("choice.upgrade","升级 ",null),
        HudChoiceIntent.Transform=>("choice.transform","变化 ",null),
        HudChoiceIntent.Copy=>("choice.copy","复制 ",null),
        HudChoiceIntent.Replay=>("format.024","添加重放 ",null),
        HudChoiceIntent.Sly=>("choice.add_keyword","添加奇巧 ","SLY"),
        HudChoiceIntent.Ethereal=>("choice.add_keyword","添加虚无 ","ETHEREAL"),
        HudChoiceIntent.Retain=>("choice.add_keyword","添加保留 ","RETAIN"),
        HudChoiceIntent.Play=>("choice.play","选来打出 ",null),
        HudChoiceIntent.Free=>("choice.free","设为免费 ",null),
        _=>("route.choose","选 ",null)
    };

    private static readonly HudChoiceIntent[] intents=Enum.GetValues<HudChoiceIntent>();

    internal static string ReadLegacyPrefix(ref string text)
    {
        foreach(var intent in intents)
        {
            var original=Caption(intent).Legacy;
            if(!text.StartsWith(original,StringComparison.Ordinal))continue;
            text=text[original.Length..];
            return Prefix(intent,false);
        }
        return "";
    }

    private static string Prefix(HudChoiceIntent intent,bool legacy)
    {
        var (key,original,keyword)=Caption(intent);
        if(legacy)return original;
        return keyword==null?Ui.Text(key):Ui.Text(key,new HudName("card_keywords",keyword+".title").Read());
    }

    internal static string Selection(HudCardLabel[] cards,HudChoiceIntent intent,bool legacy=false)
    {
        if(cards.Length==0)return legacy?"跳过选择":Ui.Text("format.025");
        string names=string.Join(legacy?"、":Ui.Text("ui.044"),cards.Select(card=>card.Text(legacy)));
        return legacy?Prefix(intent,true)+names:Ui.AfterCaptionPrefix(Prefix(intent,false),names);
    }

    internal string Text(int actor=0,bool legacy=false)
    {
        string label=Selection(Cards,Discard?HudChoiceIntent.Discard:Intent,legacy);
        return Seat==actor?label:legacy?$"P{Seat} {label}":Ui.SeatCaption(Seat,label);
    }
}

internal sealed record HudMove(int Seat,HudMoveKind Kind,HudCardLabel? Card=null,HudName? Potion=null,int? PotionSlot=null,
    HudTarget? Target=null,HudPick[]? Picks=null,int? NextRound=null,HudPick[]? NextPicks=null,
    string? CardStateDigest=null,int? CardOccurrence=null)
{
    internal bool EndTurn=>Kind==HudMoveKind.EndTurn;
    internal bool IsPotion=>Kind==HudMoveKind.Potion;
    public bool HidePotionSlot { get; init; }

    internal string Text(bool legacy=false)
    {
        if(EndTurn)return legacy?"结束回合":Ui.Text("route.end_turn");
        if(Kind==HudMoveKind.UndoEndTurn)return Ui.Text("route.undo_end_turn");
        if(Card!=null)return Card.Text(legacy);
        if(!IsPotion)return legacy?"选择":Ui.Text("route.choice");
        string title=Potion?.Read()??Ui.Missing;
        string slot=!HidePotionSlot && PotionSlot is int n?
            legacy?$"（药水槽 {n}）":Ui.UsesCompactCaptionSpacing?"（"+Ui.Text("format.006",n)+"）":" ("+Ui.Text("format.006",n)+")":"";
        return (legacy?"用药 ":"")+title+slot;
    }

    internal IEnumerable<HudPick> InlinePicks()=>
        (Picks??Array.Empty<HudPick>()).Concat(NextRound==null?NextPicks??Array.Empty<HudPick>():Array.Empty<HudPick>());

    internal string? Choices()
    {
        string result=string.Join(Ui.Text("ui.044"),InlinePicks().Select(pick=>pick.Text(Seat+1)));
        return result.Length==0?null:result;
    }

}
