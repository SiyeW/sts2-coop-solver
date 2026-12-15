# Exercise the staged kernel's actual setup/resume control flow with an in-place
# draw hook and a deterministic hand. Run after build-kernel.ps1 -StageOnly.
param([Parameter(Mandatory)][string]$Stage)
$ErrorActionPreference="Stop"
$state=Join-Path $Stage 'src/CoopBots.Kernel/Vendor/ReferenceHotKernel/State'
function Get-SetupMethod([string]$File,[string]$Signature) {
    $source=Get-Content -Raw -LiteralPath (Join-Path $state $File)
    $start=$source.IndexOf($Signature)
    if($start -lt 0){throw $Signature}
    $source.Substring($start,$source.IndexOf("`n    }",$start)-$start+6)
}
$startMethod=Get-SetupMethod 'HotTeamState.EnemyTurn.cs' 'private bool TryStartParty('
$resumeMethod=Get-SetupMethod 'HotExecScratch.cs' 'private void ResumePlayerSetup('
Add-Type -TypeDefinition @"
#nullable enable
using System;
using System.Linq;
struct HotChoiceSelection {}
struct HotPower {}
class HotColdSidecar {}
class HotRules {}
enum HotCombatOutcome { Ongoing }
enum PlanChoiceTiming { PlayerTurnStart }
static class HotLimits { public const int MaxPowers=1; }
struct CombatHotState {
 public int PlayerSeat,Hand,Draw,RoundNumber,PlayerTurnNumber;
 public bool Alive=>true;
}
class HotExecScratch {
 public HotTeamState? TeamActionState,PlayerSetupResumeWorld;
 public bool NeedsChoice,SwitchedTeamProjection=false;
 public bool UnresolvedPowerOrigin=>false;
 public int ChoiceCursor;
 public ushort NextChoiceGroupSeq;
 public bool resumeAfterChoiceGroup;
 public void PreserveTeamChoice(in CombatHotState s,HotColdSidecar? c,HotRules r,PlanChoiceTiming t){}
 public void Resume(ref CombatHotState s,ref HotColdSidecar? c)=>ResumePlayerSetup(ref s,ref c);
 $resumeMethod
}
static class HotCombatEngine {
 public enum PlayerStartStage {Clock,Setup,AfterSide,AutoPrePlay}
 public struct PlayerStartHistory {}
 public static bool StepTeamPlayerStart(PlayerStartStage stage,ref CombatHotState s,
    ref HotColdSidecar? cold, HotRules rules,HotExecScratch sc,bool extra,bool omit,
    ref PlayerStartHistory history, ReadOnlySpan<HotChoiceSelection> choices,ushort group) {
    sc.NeedsChoice=false;sc.ChoiceCursor=0;sc.NextChoiceGroupSeq=group;
    if(stage!=PlayerStartStage.Setup)return true;
    int amount=Math.Min(6,s.Draw);
    s.Draw-=amount;s.Hand+=amount;
    sc.TeamActionState!.seats[s.PlayerSeat]=s;
    if(choices.IsEmpty){sc.NeedsChoice=true;return false;}
    if(s.Hand!=6)throw new Exception("redrew on resume: "+s.Hand);
    sc.Resume(ref s,ref cold);
    if(s.Hand!=6 || sc.TeamActionState!.seats[s.PlayerSeat].Hand!=6)
        throw new Exception("shared world changed");
    s.Hand--;sc.ChoiceCursor=1;sc.NextChoiceGroupSeq++;
    return true;
 }
}
public class HotTeamState {
 internal CombatHotState[] seats=Array.Empty<CombatHotState>();
 int PlayerCount=>seats.Length;
 int round=>4;
 HotTeamState roundWorkspace=>this;
 public HotTeamState? SetupBuffer;
 HotCombatOutcome outcome=>HotCombatOutcome.Ongoing;
 int CopyEnemyPowers(in CombatHotState s,Span<HotPower> p)=>0;
 HotTeamState PreserveBeforeSetup()=>new HotTeamState{seats=seats.ToArray()};
 internal HotRules Read(int i,ref CombatHotState s,out HotColdSidecar? c){s=seats[i];c=null;return new HotRules();}
 bool TryCommitPreparedProjection(int i,HotRules rules,ref CombatHotState s,HotColdSidecar? c,
    ReadOnlySpan<HotPower> before,int count,HotExecScratch sc,out HotTeamState next){
    seats[i]=s;next=this;return true;
 }
 $startMethod
 public static void Check(){
    for(int n=1;n<=4;n++){
        var team=new HotTeamState{seats=Enumerable.Range(0,n).Select(i=>new CombatHotState{PlayerSeat=i,Draw=9}).ToArray()};
        int used=0;ushort group=0;
        if(!team.TryStartParty(new HotExecScratch(),team,false,default,new HotChoiceSelection[n],
            ref used,ref group,out var result) || used!=n || result.seats.Any(s=>s.Hand!=5 || s.Draw!=3))
            throw new Exception("wrong counts for "+n);
        Console.WriteLine("players="+n+" hand=5 draw=3");
    }
 }
}
"@
[HotTeamState]::Check()
