$ErrorActionPreference='Stop'
$source=Get-Content -Raw (Join-Path $PSScriptRoot '../../src/Planning/Advisor.NativeMenus.cs')
$start=$source.IndexOf('internal static int[]? UniqueHandIndices(')
$end=$source.IndexOf('internal static bool MatchesCombatCardReceipt',$start)
$method=$source.Substring($start,$end-$start)
Add-Type -TypeDefinition @"
#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
public static class FilteredHandTest {
    internal record KernelChoiceCard(string Id,int Upgrade,string StateKey);
    $method
    public static int Run() {
        int count=0;
        var cards=new[]{new KernelChoiceCard("A",0,"1"),new KernelChoiceCard("A",0,"2"),new KernelChoiceCard("B",0,"1")};
        for(int n=0;n<=6;n++)
        for(int id=0;id<Math.Pow(3,n);id++){
            var pile=Enumerable.Range(0,n).Select(i=>cards[id/(int)Math.Pow(3,i)%3]).ToArray();
            var all=Enumerable.Range(0,1<<n).Select(mask=>Enumerable.Range(0,n).Where(i=>(mask&(1<<i))!=0).ToArray());
            foreach(var group in all.GroupBy(seq=>string.Join(",",seq.Select(i=>Array.IndexOf(cards,pile[i]))))){
                var expected=group.First();
                var actual=UniqueHandIndices(pile,expected.Select(i=>pile[i]).ToArray());
                if(group.Count()==1 ? actual==null || !actual.SequenceEqual(expected) : actual!=null)throw new Exception("wrong mapping");
                count++;
            }
        }
        if(UniqueHandIndices(cards,new[]{cards[2],cards[0]})!=null)throw new Exception("wrong order");
        return count+1;
    }
}
"@
[FilteredHandTest]::Run()
