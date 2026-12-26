#nullable disable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace CoopSolver;
internal static class NativeFields
{
    const BindingFlags Flags=BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic;
    static object Get(object o,string name)=>o?.GetType().GetProperty(name,Flags)?.GetValue(o);
    static object[] All(object o,string name)=>(Get(o,name) as IEnumerable)?.Cast<object>().ToArray()??[];
    public static SortedDictionary<string,string> Read(object combat,bool includePotions=true){
        var d=new SortedDictionary<string,string>(StringComparer.Ordinal);
        void Put(string key,object value)=>d.Add(key,Convert.ToString(value,System.Globalization.CultureInfo.InvariantCulture)??"");
        void Fields(string key,object o,params string[] names){
            foreach(var n in names)Put(key+"."+n,Get(o,n)??throw new MissingMemberException(key,n));
        }
        void Group(string key,object[] entries,Action<string,object> item){
            Put(key+".count",entries.Length);
            for(int i=0;i<entries.Length;i++){
                string k=key+"["+i+"]";
                Put(k,entries[i].GetType().Name);
                item(k,entries[i]);
            }
        }
        void Scalars(string k,object obj){
            if(obj?.GetType().Name=="Rng"){
                var snapshot=obj.GetType().GetMethod("ToSerializable",Flags,Type.EmptyTypes).Invoke(obj,null);
                foreach(var prop in snapshot.GetType().GetProperties(Flags).Where(p=>p.PropertyType.IsPrimitive))
                    Put(k+".saved."+prop.Name,prop.GetValue(snapshot));
                Scalars(k+".savedFields",snapshot);
            }
            for(var t=obj?.GetType();t!=null&&t!=typeof(object);t=t.BaseType)
                foreach(var f in t.GetFields(Flags|BindingFlags.DeclaredOnly)){
                    // DoActivateVisuals clears this asynchronously after the flash.
                    // The damage trigger uses SkillsPlayedThisTurn, which is still checked.
                    if(t.FullName=="MegaCrit.Sts2.Core.Models.Relics.LetterOpener" && f.Name=="_isActivating")continue;
                    var value=f.GetValue(obj);
                    if(value!=null&&(value.GetType().IsPrimitive||value.GetType().IsEnum||value is decimal))
                        Put(k+"."+t.Name+"."+f.Name,value);
                }
        }
        void Body(string k,object c){
            Fields(k,c,"CombatId","CurrentHp","MaxHp","Block");
            Group(k+".powers",All(c,"Powers"),(id,x)=>Fields(id,x,"Amount"));
        }
        var run=Get(combat,"RunState");
        Fields("run",run,"CurrentActIndex","TotalFloor");
        Put("run.coord",Get(run,"CurrentMapCoord"));
        var rng=Get(run,"Rng");
        foreach(var prop in rng.GetType().GetProperties(Flags).Where(p=>p.PropertyType.Name=="Rng"))
            Scalars("rng."+prop.Name,prop.GetValue(rng));
        Fields("combat",combat,"RoundNumber","CurrentSide");
        Group("players",All(combat,"Players"),(k,p)=>{
            Body(k,Get(p,"Creature"));
            var pc=Get(p,"PlayerCombatState");
            Fields(k,pc,"Energy","Stars");
            var slots=All(p,"PotionSlots");
            if(includePotions)for(int index=0;index<slots.Length;index++)Put(k+".potion["+index+"]",slots[index]?.GetType().Name??"-");
            Group(k+".relics",All(p,"Relics"),Scalars);
            Group(k+".orbs",All(Get(pc,"OrbQueue"),"Orbs"),Scalars);
            foreach(string zone in new[]{"Hand","DrawPile","DiscardPile","ExhaustPile","PlayPile"})
                Group(k+"."+zone,All(Get(pc,zone),"Cards"),(id,x)=>Fields(id,x,"CurrentUpgradeLevel"));
        });
        Group("enemies",All(combat,"Enemies"),(k,c)=>{
            Body(k,c);
            var monster=Get(c,"Monster");
            Put(k+".monster",monster.GetType().Name);
            Scalars(k+".rng",Get(monster,"Rng"));
            Put(k+".intent",Get(Get(monster,"NextMove"),"Id"));
        });
        return d;
    }
}
