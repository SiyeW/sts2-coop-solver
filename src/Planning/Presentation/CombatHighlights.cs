using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using CoopBots.Kernel;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Nodes.Potions;
using MegaCrit.Sts2.Core.Nodes.Rooms;

namespace CoopSolver;

internal sealed class CombatHighlights
{
    private static readonly Color Ink=new("#efc851");
    private static readonly Color Underlay=new("#14222be6");
    private const float Padding=4, Stroke=1.6f, BorderStroke=3.2f;
    private const float ActionArmScale=1.5f, TargetArmScale=1f;
    private static readonly FieldInfo? PotionHolders=AccessTools.DeclaredField(typeof(NPotionContainer),"_holders");

    private readonly Control canvas=new(){Name="CoopSolverCombatCueMarks",MouseFilter=Control.MouseFilterEnum.Ignore,Visible=false};
    private readonly List<Control> choices=new();
    private readonly Vector2[] cornerPath=new Vector2[3];
    private HudBattleCue? cue;
    private Control? action, target;
    private CardModel? selectedCard,leavingCard;
    private (long Revision,uint Action,int Round,int Energy,int Stars,int Cards) checkedInput;
    private long checkAgain;
    private bool playable;

    // Only the visual marker can use this short-lived result. Never gate execution on it.
    private bool CanHighlight(CombatState room,Player actor,CardModel card)
    {
        var state=actor.PlayerCombatState;
        if(state==null)return false;
        var input=(KernelSession.LiveRevision,MegaCrit.Sts2.Core.Runs.RunManager.Instance.ActionQueueSet.NextActionId,
            room.RoundNumber,(int)state.Energy,(int)state.Stars,state.Hand.Cards.Count);
        long now=System.Environment.TickCount64;
        if(input!=checkedInput || now>=checkAgain)
        {
            playable=card.CanPlay();
            checkedInput=input;
            checkAgain=now+100;
        }
        return playable;
    }
    private NativeAutoMenu? boundMenu;
    private KernelChoice? boundChoice;

    internal CombatHighlights(SceneTree tree)
    {
        var layer=new CanvasLayer{Name="CoopSolverCombatCues",Layer=91};
        tree.Root.AddChild(layer);
        layer.AddChild(canvas);
        canvas.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        canvas.Draw+=Draw;
    }

    internal void Clear()
    {
        cue=null;action=target=null;selectedCard=leavingCard=null;boundMenu=null;boundChoice=null;choices.Clear();
        canvas.Hide();
    }

    internal void ShowMove(CombatState room,Player actor,HudBattleCue next,CardModel? leaving=null)
    {
        boundMenu=null;boundChoice=null;choices.Clear();
        if(cue!=next || !ReferenceEquals(leavingCard,leaving) || !Usable(action) ||
            selectedCard!=null && actor.PlayerCombatState?.Hand.Cards.Contains(selectedCard)!=true ||
            next.TargetId.HasValue && !Usable(target))
        {
            checkAgain=0;
            cue=next;
            leavingCard=leaving;
            action=FindAction(actor,next,leaving,out selectedCard);
            var creature=room.Creatures.FirstOrDefault(item=>next.TargetId.HasValue && item.CombatId==next.TargetId && item.IsAlive);
            target=creature==null?null:NCombatRoom.Instance?.GetCreatureNode(creature)?.Hitbox;
        }
        Show(Usable(action) && action is not NClickableControl {IsEnabled:false} &&
            (selectedCard==null || CanHighlight(room,actor,selectedCard)) &&
            (!next.TargetId.HasValue || Usable(target) && room.Creatures.Any(creature=>creature.CombatId==next.TargetId && creature.IsAlive)));
    }

    internal void ShowChoice(Player actor,NativeAutoMenu menu,HudPotionPrompt prompt)
    {
        cue=null;action=target=null;selectedCard=leavingCard=null;choices.Clear();
        var contract=prompt.Contract!;
        if(boundMenu==null || !ReferenceEquals(boundMenu.Identity,menu.Identity) || !ReferenceEquals(boundChoice,contract))
        {
            boundMenu=null;boundChoice=null;
            ChoiceLayout.Attach(contract,prompt.Layout);
            try { menu.Bind(contract,actor,reportMismatch:false); }
            catch(InvalidOperationException){Show(false);return;}
            boundMenu=menu;boundChoice=contract;
        }
        boundMenu.CollectHighlights(choices);
        Show(choices.Count>0);
    }

    private void Show(bool visible)
    {
        canvas.Visible=visible;
        if(visible)canvas.QueueRedraw();
    }

    private static Control? FindAction(Player actor,HudBattleCue next,CardModel? leaving,out CardModel? selected)
    {
        selected=null;
        if(next.Kind==HudMoveKind.EndTurn)return NCombatRoom.Instance?.Ui?.EndTurnButton;
        if(next.Kind==HudMoveKind.Potion)
        {
            var container=NRun.Instance?.GlobalUi?.TopBar?.PotionContainer;
            if(container==null || !GodotObject.IsInstanceValid(container) ||
                PotionHolders?.GetValue(container) is not IReadOnlyList<NPotionHolder> slots ||
                (uint)next.Slot>=(uint)slots.Count ||
                actor.GetPotionAtSlotIndex(next.Slot) is not {} bottle || bottle.Id.Entry!=next.SourceId)return null;
            var holder=slots[next.Slot];
            return ReferenceEquals(holder.Potion?.Model,bottle)?holder:null;
        }
        if(next.Kind!=HudMoveKind.Card || next.CardDigest==null || next.Occurrence<0 ||
            actor.PlayerCombatState?.Hand.Cards is not {} hand)return null;
        var card=hand.Where(item=>!ReferenceEquals(item,leaving) && item.Id.Entry==next.SourceId &&
            HudGraphAction.DigestCardState(KernelSession.LiveCardStateKey(item))==next.CardDigest)
            .Skip(next.Occurrence).FirstOrDefault();
        selected=card;
        return card==null?null:NPlayerHand.Instance?.ActiveHolders.FirstOrDefault(holder=>
            GodotObject.IsInstanceValid(holder) && ReferenceEquals(holder.CardModel,card))?.Hitbox;
    }

    private static bool Usable(Control? node)=>
        node!=null && GodotObject.IsInstanceValid(node) && !node.IsQueuedForDeletion() && node.IsVisibleInTree();

    private void Draw()
    {
        if(Usable(action) && (cue?.TargetId==null || Usable(target)))
        {
            DrawMark(action!,ActionArmScale);
            if(Usable(target) && !ReferenceEquals(action,target))DrawMark(target!,TargetArmScale);
        }
        foreach(var choice in choices)
            if(Usable(choice))DrawMark(choice,ActionArmScale);
    }

    private void DrawMark(Control source,float armScale)
    {
        if(source.GetViewport()!=canvas.GetViewport() || source.Size.X<4 || source.Size.Y<4)return;
        Span<Vector2> points=stackalloc Vector2[4];
        Corners(source,points);
        var area=new Rect2(points[0],Vector2.Zero);
        for(int i=1;i<points.Length;i++)area=area.Expand(points[i]);
        var viewport=canvas.GetViewportRect();
        var clipRect=viewport;
        Span<Vector2> box=stackalloc Vector2[4];
        for(Node? parent=source.GetParent();parent!=null;parent=parent.GetParent())
            if(parent is Control {ClipContents:true} clip)
            {
                Corners(clip,box);
                var bounds=new Rect2(box[0],Vector2.Zero);
                for(int i=1;i<box.Length;i++)bounds=bounds.Expand(box[i]);
                clipRect=clipRect.Intersection(bounds);
            }
        var visible=area.Intersection(clipRect);
        if(visible.Size.X<4 || visible.Size.Y<4)return;

        float length=armScale*Mathf.Clamp(Math.Min((points[1]-points[0]).Length(),(points[3]-points[0]).Length())*.24f,5,20);
        Span<Vector2> padded=stackalloc Vector2[4];
        for(int i=0;i<points.Length;i++)
            padded[i]=points[i]-((points[(i+3)%4]-points[i]).Normalized()+
                (points[(i+1)%4]-points[i]).Normalized())*Padding;
        var canvasTransform=canvas.GetGlobalTransformWithCanvas();
        float scale=Math.Max(canvasTransform.X.Length(),canvasTransform.Y.Length());
        // Leave only the room occupied by the miter and its antialiasing.
        // Push the edge as a pair, retaining its angle and the farther elbow.
        float inset=(BorderStroke*Mathf.Sqrt(0.5f)+0.65f)*scale;
        FitVisibleFrame(points,padded,clipRect.Grow(-inset));
        var toCanvas=canvasTransform.AffineInverse();
        for(int i=0;i<points.Length;i++)
        {
            var a=(points[(i+3)%4]-points[i]).Normalized();
            var b=(points[(i+1)%4]-points[i]).Normalized();
            // Let the viewport crop the original, joined stroke including its
            // outline. Only an ancestor's smaller clip needs software clipping.
            DrawCorner(padded[i],a*length,b*length,clipRect==viewport?null:clipRect,toCanvas);
        }
    }

    private static void FitVisibleFrame(ReadOnlySpan<Vector2> points,Span<Vector2> frame,Rect2 clip)
    {
        if(clip.Size.X<=0 || clip.Size.Y<=0)return;
        Span<Vector2> inwardAxes=stackalloc Vector2[4];
        for(int i=0;i<4;i++)
            inwardAxes[i]=(points[(i+3)%4]-points[i]).Normalized();

        // A corner can cross both a side edge and the bottom. Recheck the
        // other axis after a correction moves it along the card's own edge.
        for(int i=0;i<2;i++)
        {
            FitEdge(frame,inwardAxes,Vector2.Right,clip.Position.X);
            FitEdge(frame,inwardAxes,Vector2.Left,-clip.End.X);
            FitEdge(frame,inwardAxes,Vector2.Down,clip.Position.Y);
            FitEdge(frame,inwardAxes,Vector2.Up,-clip.End.Y);
        }
    }

    private static void FitEdge(Span<Vector2> frame,ReadOnlySpan<Vector2> axes,Vector2 inward,float boundary)
    {
        int side=0;
        float alignment=axes[0].Dot(inward);
        for(int i=1;i<axes.Length;i++)
        {
            float next=axes[i].Dot(inward);
            if(next>alignment){side=i;alignment=next;}
        }
        if(alignment<=0)return;

        int other=(side+1)%4;
        float nearer=Math.Max(frame[side].Dot(inward),frame[other].Dot(inward));
        float distance=(boundary-nearer)/alignment;
        var axis=axes[side];
        // If only a tiny clipped sliver is visible, do not invert the frame.
        if(distance<=0 || distance>=(frame[(side+3)%4]-frame[side]).Dot(axis))return;
        var shift=axis*distance;
        frame[side]+=shift;
        frame[other]+=shift;
    }

    private void DrawCorner(Vector2 corner,Vector2 a,Vector2 b,Rect2? clip,Transform2D toCanvas)
    {
        if(!clip.HasValue)
        {
            DrawJoined(toCanvas*(corner+a),toCanvas*corner,toCanvas*(corner+b));
            return;
        }
        bool first=ClipArm(corner,a,clip.Value,out float aStart,out float aEnd);
        bool second=ClipArm(corner,b,clip.Value,out float bStart,out float bEnd);
        if(first && second && aStart==0 && bStart==0)
        {
            // Draw the L as a joined stroke. Independent segment caps leave
            // a visible spur where the two widths overlap at a tilted elbow.
            DrawJoined(toCanvas*(corner+a*aEnd),toCanvas*corner,toCanvas*(corner+b*bEnd));
            return;
        }
        if(first)DrawSegment(toCanvas*(corner+a*aStart),toCanvas*(corner+a*aEnd));
        if(second)DrawSegment(toCanvas*(corner+b*bStart),toCanvas*(corner+b*bEnd));
    }

    private void DrawJoined(Vector2 from,Vector2 corner,Vector2 to)
    {
        cornerPath[0]=from;
        cornerPath[1]=corner;
        cornerPath[2]=to;
        canvas.DrawPolyline(cornerPath,Underlay,BorderStroke,true);
        canvas.DrawPolyline(cornerPath,Ink,Stroke,true);
    }

    private void DrawSegment(Vector2 from,Vector2 to)
    {
        canvas.DrawLine(from,to,Underlay,BorderStroke,true);
        canvas.DrawLine(from,to,Ink,Stroke,true);
    }

    private static bool ClipArm(Vector2 corner,Vector2 arm,Rect2 clip,out float start,out float end)
    {
        start=0;end=1;
        return ClipAxis(corner.X,arm.X,clip.Position.X,clip.End.X,ref start,ref end) &&
            ClipAxis(corner.Y,arm.Y,clip.Position.Y,clip.End.Y,ref start,ref end) && end>start;
    }

    private static bool ClipAxis(float origin,float length,float min,float max,ref float start,ref float end)
    {
        if(Mathf.IsZeroApprox(length))return origin>=min && origin<=max;
        float near=(min-origin)/length, far=(max-origin)/length;
        start=Math.Max(start,Math.Min(near,far));
        end=Math.Min(end,Math.Max(near,far));
        return start<=end;
    }

    private static void Corners(Control node,Span<Vector2> points)
    {
        var transform=node.GetGlobalTransformWithCanvas();
        points[0]=transform*Vector2.Zero;
        points[1]=transform*new Vector2(node.Size.X,0);
        points[2]=transform*node.Size;
        points[3]=transform*new Vector2(0,node.Size.Y);
    }
}
