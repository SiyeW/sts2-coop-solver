param([Parameter(Mandatory)][string]$Kernel)
$ErrorActionPreference='Stop'
$asm=[Reflection.Assembly]::LoadFrom($Kernel)
$team=$asm.GetType('CoopBots.Kernel.ReferenceHot.HotTeamState',$true)
$state=$asm.GetType('CoopBots.Kernel.ReferenceHot.CombatHotState',$true)
$pack=$team.GetMethod('PackSeat',[Reflection.BindingFlags]'NonPublic,Static')
$instance=[Activator]::CreateInstance($state)
$energy=$state.GetField('Energy')
$energy.SetValue($instance,3)
$one=$pack.Invoke($null,@($instance,$null))
$snapshot=[Convert]::ToBase64String($one.ToArray())
$two=$pack.Invoke($null,@($instance,$null))
if(!$one.Equals($two)){throw 'No reuse'}
$energy.SetValue($instance,4)
$other=$pack.Invoke($null,@($instance,$null))
if($snapshot -cne [Convert]::ToBase64String($one.ToArray()) -or $snapshot -ceq [Convert]::ToBase64String($other.ToArray())){throw 'Mutable or invalid snapshot'}
$table=$team.GetField('recentSeats',[Reflection.BindingFlags]'NonPublic,Static').GetValue($null)
$occupied=@(for($i=0;$i -lt $table.Length;$i++){if($table[$i].Page){$i}})
if($occupied.Count -lt 1){throw "Missing seat cache"}
if($occupied.Count -gt 1){
    $temp=$table[$occupied[0]]
    $table[$occupied[0]]=$table[$occupied[1]]
    $table[$occupied[1]]=$temp
}
$collision=$pack.Invoke($null,@($instance,$null))
if([Convert]::ToBase64String($collision.ToArray()) -cne [Convert]::ToBase64String($other.ToArray())){throw 'Collision corrupted bytes'}
'Shared immutable seat and forced collision OK'
# Ensure that a dead target and dirty scratch storage cannot alter the snapshot.
[Array]::Clear($table)
$team.GetField('writingPage',[Reflection.BindingFlags]'NonPublic,Static').SetValue($null,$null)
$scratch=$team.GetField('seatScratch',[Reflection.BindingFlags]'NonPublic,Static').GetValue($null)
[Array]::Fill[byte]($scratch,0xA5)
$repacked=$pack.Invoke($null,@($instance,$null))
if([Convert]::ToBase64String($repacked.ToArray()) -cne [Convert]::ToBase64String($other.ToArray())){throw 'Repacking changed bytes'}
if($repacked.Equals($other)){throw 'Dead target reused'}
'Evicted snapshot and scratch reuse OK'

for($i=5;$i -lt 800;$i++){
    $energy.SetValue($instance,$i)
    $image=$pack.Invoke($null,@($instance,$null))
    $encoded=$image.ToArray()
    $length=[BitConverter]::ToInt32($encoded,0)
    $raw=$team.GetField('seatScratch',[Reflection.BindingFlags]'NonPublic,Static').GetValue($null)
    if($length -gt $raw.Length -or $length -le 0){throw "Invalid length $length"}
    if($i % 100 -eq 0){
        $words=$length -shr 3
        $pos=4+(($words+7) -shr 3)
        for($j=0;$j -lt $length;$j++){
            $expected=0
            if($j -ge 8*$words -or ($encoded[4+($j -shr 6)] -band (1 -shl (($j -shr 3) -band 7)))){
                $expected=$encoded[$pos++]
            }
            if($raw[$j] -ne $expected){throw "Wrong seat byte $j at $i"}
        }
    }
}
[GC]::Collect()
if([Convert]::ToBase64String($one.ToArray()) -cne $snapshot){throw 'Reused a live seat page'}
'Frozen seat survived page turnover OK'
