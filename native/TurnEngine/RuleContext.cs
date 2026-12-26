using System.Reflection;
using System.Runtime.Loader;
sealed class RuleContext(params string[] folders):AssemblyLoadContext("coop-preview"){
 public Assembly Copy(string path){
    using var stream=File.OpenRead(path);
    return LoadFromStream(stream);
 }

 protected override Assembly Load(AssemblyName name){
  if(name.Name==typeof(Preview).Assembly.GetName().Name)return typeof(Preview).Assembly;
  if(name.Name=="0Harmony"||name.Name=="System"||name.Name.StartsWith("System.")||name.Name.StartsWith("Microsoft."))return null;
  foreach(var folder in folders){var path=Path.Combine(folder,name.Name+".dll");
  if(File.Exists(path))return Copy(Path.GetFullPath(path));}
  // Never borrow a gameplay dependency from the running game by name.
  if(name.Name is "mscorlib" or "netstandard" || name.Name.EndsWith(".resources"))return null;
  throw new FileNotFoundException("Missing isolated dependency: "+name.FullName);
 }
}







public static class LocalAssemblies {
 [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
 public static Assembly[] Visible(AppDomain _)=>AssemblyLoadContext.GetLoadContext(Assembly.GetCallingAssembly()).Assemblies.ToArray();
}
