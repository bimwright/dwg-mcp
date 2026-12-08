using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using Bimwright.Dwg.Plugin.Scripting;

// Usage: probe baseline|resolver. Prints one line and exits 0 when the engine validated, compiled
// and ran "return 1;", or prints the exception chain and exits 1.
internal static class Program
{
    private static int Main(string[] args)
    {
        var engine = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "engine");
        if (args.Length == 1 && args[0] == "resolver") PrivateDependencyResolver.Register(engine);
        try
        {
            var type = Assembly.LoadFrom(Path.Combine(engine, "Bimwright.Dwg.Scripting.dll"))
                .GetType("Bimwright.Dwg.Scripting.ScriptEngine", true);
            var validation = (string)type.GetMethod("Validate").Invoke(null, new object[] { "return 1;" });
            var references = AppDomain.CurrentDomain.GetAssemblies()
                .Where(a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location)).ToArray();
            var result = (Dictionary<string, object>)type.GetMethod("Execute").Invoke(null, new object[] {
                "return 1;", new ProbeGlobals(), references, new[] { "System" }, false, CancellationToken.None });
            Console.WriteLine("validate=" + (validation ?? "ok") + " compiled=" + result["compiled"] +
                " result=" + result["result"] + " error=" + result["error"]);
            return 0;
        }
        catch (Exception ex)
        {
            for (var e = ex; e != null; e = e.InnerException) Console.WriteLine(e.GetType().Name + ": " + e.Message);
            return 1;
        }
    }
}

public sealed class ProbeGlobals
{
    public int Counter;
}
