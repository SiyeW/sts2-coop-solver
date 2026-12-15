$ErrorActionPreference='Stop'
$code=Get-Content -Raw -LiteralPath "$PSScriptRoot/../../src/Planning/Choices/NativeAutoMenu.cs"
$i=$code.IndexOf('private readonly Dictionary<CardModel,NCardHolder> holdersByCard')
$j=$code.IndexOf('internal void CollectHighlights',$i)
if($i -lt 0 -or $j -le $i){throw 'Missing lookup'}
Add-Type @"
#nullable enable
using System;
using System.Collections.Generic;
public class HolderTest {
    class GodotObject {
        public bool Valid=true,Queued,Visible=true;
        public static bool IsInstanceValid(GodotObject o)=>o.Valid;
        public bool IsQueuedForDeletion()=>Queued;
        public bool IsVisibleInTree()=>Visible;
        public bool IsAncestorOf(NCardHolder h)=>h.Parent==this;
    }
    class CardModel {}
    class NCardHolder:GodotObject {
        public GodotObject? Parent,Hitbox;
        public CardModel? CardModel;
    }
    GodotObject screen=new();
    $($code.Substring($i,$j-$i))
    public void Check(){
        CardModel card=new();
        void Verify(Action<NCardHolder> change){
            var h=new NCardHolder{Parent=screen,CardModel=card,Hitbox=new()};
            holdersByCard[card]=h;
            if(VisibleHolder(card)!=h)throw new Exception("valid");
            change(h);
            if(VisibleHolder(card)!=null || holdersByCard.ContainsKey(card))throw new Exception("stale");
        }
        Verify(h=>h.Valid=false);Verify(h=>h.Queued=true);Verify(h=>h.Visible=false);
        Verify(h=>h.Parent=new());Verify(h=>h.CardModel=new());Verify(h=>h.Hitbox=null);
        Verify(h=>h.Hitbox!.Visible=false);Verify(h=>h.Hitbox!.Valid=false);
    }
}
"@
[HolderTest]::new().Check()
'PASS: same holder, deletion, hidden, reparented, rebound card and stale hitbox'
