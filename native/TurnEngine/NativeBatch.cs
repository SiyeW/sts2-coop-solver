using System.Collections;
static class NativeBatch{
 public static bool Skip()=>false;
 public static bool Done(ref Task __result){__result=Task.CompletedTask;return false;}
    public static string Unit(object unit){
        var t=unit.GetType();
        var powers=((IEnumerable)t.GetProperty("Powers").GetValue(unit)).Cast<object>();
        return t.GetProperty("CurrentHp").GetValue(unit)+"/"+t.GetProperty("Block").GetValue(unit)+"/"+
            string.Join(",",powers.Select(p=>p.GetType().Name+"="+p.GetType().GetProperty("Amount").GetValue(p)));
    }
}
