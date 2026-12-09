using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using Autodesk.AutoCAD.ApplicationServices;
using Bimwright.Dwg.Plugin;
using Bimwright.Dwg.Plugin.Handlers;
using Bimwright.Dwg.Plugin.Tasks;
using Bimwright.Dwg.Scripting;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Bimwright.Dwg.Tests
{
    [CollectionDefinition("CollectibleAssemblyUnload", DisableParallelization = true)]
    public sealed class CollectibleAssemblyUnloadCollection { }

    [Collection("CollectibleAssemblyUnload")]
    public sealed class SendCodeAssemblyUnloadTests
    {
        [Theory]
        [InlineData("new { count = 42, label = \"ok\" }")]
        [InlineData("new System.Collections.Generic.List<object> { new { a = 1 }, new { b = \"two\" } }")]
        [InlineData("new System.Collections.Generic.Dictionary<string, object> { [\"item\"] = new { x = 9 } }")]
        [InlineData("McpTaskResult.Pass(new { count = 7, status = \"done\" })")]
        [InlineData("McpTaskResult.Fail(\"BAD_INPUT\", \"failed\", new { reason = \"detail\" })")]
        [InlineData("enum LocalMode { Fast = 3 }\nLocalMode.Fast")]
        [InlineData("var a = 1;\nthrow new InvalidOperationException(\"boom\");")]
        [InlineData("(1, (object)new { secret = 99 })")]
        [InlineData("System.Tuple.Create(1, (object)new { secret = 99 })")]
        [InlineData("new System.Collections.Generic.KeyValuePair<string, object>(\"k\", new { secret = 99 })")]
        [InlineData("System.Linq.Enumerable.Repeat((object)1, 4200).Append(new { tail = 1 }).ToList()")]
        [InlineData("object cur = new { deep = 1 }; for (int i = 0; i < 20; i++) cur = new System.Collections.Generic.List<object> { cur }; cur")]
        public void Collectible_script_load_context_unloads_after_execution(string code)
        {
            var (outcome, weakRef) = CompileAndRunCollectible(code);

            for (int i = 0; i < 12 && weakRef.IsAlive; i++)
            {
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
                GC.WaitForPendingFinalizers();
            }

            Assert.False(weakRef.IsAlive, $"Collectible AssemblyLoadContext remained pinned for script: {code}");
            if (code.Contains("throw new InvalidOperationException", StringComparison.Ordinal))
            {
                Assert.False(outcome.Ok);
                Assert.Contains("InvalidOperationException: boom", outcome.Error);
                Assert.NotNull(outcome.Location);
                Assert.Equal("script", (string)outcome.Location["source"]);
                Assert.Equal(2, (int)outcome.Location["line"]);
            }
            else if (code.Contains("LocalMode.Fast", StringComparison.Ordinal))
            {
                Assert.True(outcome.Ok);
                Assert.Equal(3L, ((JValue)outcome.Result).Value);
            }
            else
            {
                Assert.True(outcome.Ok, outcome.Error);
                Assert.NotNull(outcome.Result);
            }
        }

        [Fact]
        public void Nested_host_object_in_anonymous_dto_is_rejected_with_zero_native_getter_reads()
        {
            var doc = new Document();
            var handler = new SendCodeHandler();
            var result = handler.Execute(doc, new JObject { ["code"] = "new { wrapped = doc }" });
            Assert.True(result.Ok);
            var payload = JObject.FromObject(result.Result);
            Assert.False(payload.Value<bool>("ok"));
            Assert.Contains("AutoCAD/COM", payload.Value<string>("error"));
            Assert.Equal(0, doc.NativeGetterReads);
        }

        [Fact]
        public void Repeated_distinct_scripts_do_not_grow_loaded_assembly_count()
        {
            var doc = new Document();
            var handler = new SendCodeHandler();
            // Warm up Roslyn + loader once.
            var warmup = handler.Execute(doc, new JObject { ["code"] = "1 + 1" });
            Assert.True(warmup.Ok);

            ForceFullGc();
            int before = AppDomain.CurrentDomain.GetAssemblies().Length;

            for (int i = 0; i < 15; i++)
            {
                var r = handler.Execute(doc, new JObject { ["code"] = $"new {{ n = {i}, v = \"k{i}\" }}" });
                Assert.True(r.Ok);
                var payload = JObject.FromObject(r.Result);
                Assert.True(payload.Value<bool>("ok"), payload.Value<string>("error"));
                Assert.Equal(i, payload["result"].Value<int>("n"));
            }

            ForceFullGc();
            int after = AppDomain.CurrentDomain.GetAssemblies().Length;
            Assert.True(after <= before + 1, $"Expected dynamic assemblies to unload; before={before}, after={after}.");
        }

        [Fact]
        public void Host_pinned_mode_reuses_loaded_assembly_for_identical_scripts_and_evicts_lru()
        {
            var previousHostOverride = SendCodeAssemblyLoader.HostPinsLoadedAssembliesOverride;
            var previousCapOverride = SendCodeAssemblyLoader.MaxCachedLoadedAssembliesOverride;
            try
            {
                SendCodeAssemblyLoader.ClearCaches();
                SendCodeAssemblyLoader.HostPinsLoadedAssembliesOverride = () => true;
                SendCodeAssemblyLoader.MaxCachedLoadedAssembliesOverride = 2;

                var doc = new Document();
                var handler = new SendCodeHandler();
                var warm = handler.Execute(doc, new JObject { ["code"] = "return 100;" });
                Assert.True(warm.Ok);
                SendCodeAssemblyLoader.ClearCaches();
                ForceFullGc();

                int before = AppDomain.CurrentDomain.GetAssemblies().Length;

                // 10 identical calls must load the assembly only ONCE and reuse it.
                for (int i = 0; i < 10; i++)
                {
                    var r = handler.Execute(doc, new JObject { ["code"] = "return new { val = 77 };" });
                    Assert.True(r.Ok);
                    var payload = JObject.FromObject(r.Result);
                    Assert.True(payload.Value<bool>("ok"), payload.Value<string>("error"));
                    Assert.Equal(77, payload["result"].Value<int>("val"));
                }

                Assert.Equal(1, SendCodeAssemblyLoader.LoadedContextCacheCount);
                int afterRepeated = AppDomain.CurrentDomain.GetAssemblies().Length;
                Assert.True(afterRepeated <= before + 1,
                    $"Expected identical scripts in host-pinned mode to reuse 1 loaded assembly; before={before}, after={afterRepeated}.");

                // Add 2 more distinct scripts to exceed capacity=2 -> LRU entry must be evicted and unloaded.
                Assert.True(handler.Execute(doc, new JObject { ["code"] = "return 201;" }).Ok);
                Assert.True(handler.Execute(doc, new JObject { ["code"] = "return 202;" }).Ok);
                Assert.Equal(2, SendCodeAssemblyLoader.LoadedContextCacheCount);

                // ClearCaches must unload all cached collectible ALCs.
                SendCodeAssemblyLoader.ClearCaches();
                Assert.Equal(0, SendCodeAssemblyLoader.LoadedContextCacheCount);
                ForceFullGc();
                int afterClear = AppDomain.CurrentDomain.GetAssemblies().Length;
                Assert.True(afterClear <= before + 1,
                    $"Expected ClearCaches to unload cached collectible ALCs; before={before}, after={afterClear}.");
            }
            finally
            {
                SendCodeAssemblyLoader.HostPinsLoadedAssembliesOverride = previousHostOverride;
                SendCodeAssemblyLoader.MaxCachedLoadedAssembliesOverride = previousCapOverride;
                SendCodeAssemblyLoader.ClearCaches();
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static (ScriptExecutionOutcome Outcome, WeakReference ContextRef) CompileAndRunCollectible(string code)
        {
            var globals = new SendCodeHandler.Globals { doc = new Document() };
            var refs = AppDomain.CurrentDomain.GetAssemblies()
                .Where(a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location)).ToArray();
            var imports = new[]
            {
                "System", "System.Collections.Generic", "System.Linq",
                "Autodesk.AutoCAD.ApplicationServices", "Autodesk.AutoCAD.DatabaseServices",
                "Autodesk.AutoCAD.EditorInput", "Autodesk.AutoCAD.Geometry",
                ScriptTaskContract.Import
            };

            var compiled = ScriptEngine.Compile(code, globals.GetType(), refs, imports, CancellationToken.None);
            Assert.True((bool)compiled["ok"], (string)compiled["error"]);

            var artifact = new CompiledScriptArtifact
            {
                PeBytes = (byte[])compiled["pe_bytes"],
                PdbBytes = (byte[])compiled["pdb_bytes"],
                EntryType = (string)compiled["entry_type"],
                EntryMethod = (string)compiled["entry_method"]
            };

            var outcome = SendCodeAssemblyLoader.ExecuteCollectible(artifact, globals, out var weakRef);
            return (outcome, weakRef);
        }

        private static void ForceFullGc()
        {
            for (int i = 0; i < 6; i++)
            {
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
                GC.WaitForPendingFinalizers();
            }
        }
    }
}
