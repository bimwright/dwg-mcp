using System.Linq;
using System.Threading.Tasks;
using Autodesk.AutoCAD.ApplicationServices;
using Bimwright.Dwg.Plugin;
using Bimwright.Dwg.Plugin.Handlers;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Bimwright.Dwg.Tests
{
    /// <summary>Q9 / 9.2 plug-in side: send_code compiles the script and its saved modules together (compile_only included).</summary>
    [Collection("Script handlers")]
    public class ScriptModuleHandlerTests
    {
        // A long identifier, like an AutoCAD API type name, must survive every redaction step on the save path.
        private const string LongName = "DimensionAssociativityPersistentReactorHelper";

        private static readonly ScriptModule BaseModule = new ScriptModule("base_math",
            "using System.Linq;\npublic static class BaseMath\n{\n    public static int Sum(int[] values) => values.Sum();\n}\n");

        private static readonly ScriptModule TopModule = new ScriptModule("top_math",
            "public static class " + LongName + "\n{\n    public static int Twice(int value) => BaseMath.Sum(new[] { value, value });\n}\n",
            new[] { "base_math" });

        private static JObject Request(string code, bool compileOnly, params ScriptModule[] modules) => new JObject
        {
            ["code"] = code, ["compile_only"] = compileOnly, ["script_inputs_version"] = 1, ["script_modules_version"] = 1,
            ["modules"] = new JArray(modules.Last().Name), ["resolved_modules"] = ScriptModuleContract.ToWire(modules)
        };

        private static async Task<(JObject Payload, Document Doc)> Run(JObject request)
        {
            var doc = new Document();
            var result = await Task.Run(() => new SendCodeHandler().Execute(doc, request));
            return (result.Ok ? JObject.FromObject(result.Result) : new JObject { ["ok"] = false, ["error"] = result.Error }, doc);
        }

        [Fact]
        public async Task Q9_compile_only_compiles_script_and_modules_without_running_and_returns_the_save_receipt()
        {
            var (payload, doc) = await Run(Request("doc.MutationCount++; return " + LongName + ".Twice(21);", true, BaseModule, TopModule));
            Assert.True(payload.Value<bool>("ok"), payload.ToString());
            Assert.True(payload.Value<bool>("compiled"));
            Assert.True(payload.Value<bool>("compile_only"));
            Assert.False(payload.Value<bool>("executed"));
            Assert.Equal(0, doc.MutationCount);
            Assert.Equal(1, payload.Value<int>("script_modules_version"));
            Assert.Equal(ScriptModuleContract.ManifestHash(new[] { BaseModule, TopModule }), payload.Value<string>("module_manifest_hash"));
            var signatures = payload["module_signatures"]["top_math"].Values<string>().ToArray();
            Assert.Contains(signatures, s => s.Contains(LongName + ".Twice(int value)"));
            Assert.Contains(payload["module_signatures"]["base_math"].Values<string>(), s => s.Contains("BaseMath.Sum(int[] values)"));
        }

        [Fact]
        public async Task Q9_script_runs_with_its_modules_and_a_runtime_error_names_the_module()
        {
            var (payload, doc) = await Run(Request("doc.MutationCount++; return " + LongName + ".Twice(21);", false, BaseModule, TopModule));
            Assert.True(payload.Value<bool>("ok"), payload.ToString());
            Assert.True(payload.Value<bool>("executed"));
            Assert.Equal(42, payload.Value<int>("result"));
            Assert.Equal(1, doc.MutationCount);

            var thrower = new ScriptModule("thrower", "public static class Thrower\n{\n    public static int Fail() => throw new System.InvalidOperationException(\"boom\");\n}\n");
            var (failed, _) = await Run(Request("return Thrower.Fail();", false, thrower));
            Assert.False(failed.Value<bool>("ok"));
            Assert.Equal("module:thrower", failed["location"]?.Value<string>("source"));
        }

        [Fact]
        public async Task Q9_compile_errors_point_at_the_module_and_its_own_line()
        {
            var broken = new ScriptModule("broken_helper", "public static class Broken\n{\n    public static int Value() => missingName;\n}\n");
            var (payload, doc) = await Run(Request("return Broken.Value();", true, broken));
            Assert.False(payload.Value<bool>("ok"));
            Assert.False(payload.Value<bool>("executed"));
            var diagnostic = (JObject)Assert.Single(payload["diagnostics"], d => d.Value<string>("severity") == "error");
            Assert.Equal("module:broken_helper", diagnostic.Value<string>("source"));
            Assert.Equal(3, diagnostic.Value<int>("line"));
            Assert.Equal(0, doc.MutationCount);
        }

        [Theory]
        [InlineData("doc.MutationCount++;")]
        [InlineData("int counter = 1;")]
        [InlineData("#r \"System.Net.Http\"\npublic static class Net { }")]
        [InlineData("public static class Waiter { public static async System.Threading.Tasks.Task Wait() => await System.Threading.Tasks.Task.Delay(1); }")]
        public async Task Q9_modules_hold_declarations_only_and_are_refused_before_any_side_effect(string source)
        {
            var (payload, doc) = await Run(Request("doc.MutationCount++; return 1;", false, new ScriptModule("bad_module", source)));
            Assert.False(payload.Value<bool>("ok"));
            Assert.Contains("module:bad_module", payload.Value<string>("error"));
            Assert.Equal(0, doc.MutationCount);
        }

        [Fact]
        public async Task Q9_a_tampered_module_is_refused_before_compile()
        {
            var request = Request("doc.MutationCount++; return 1;", false, BaseModule);
            request["resolved_modules"][0]["code"] = "public static class BaseMath { }";
            var (payload, doc) = await Run(request);
            Assert.False(payload.Value<bool>("ok"));
            Assert.Contains("revision hash", payload.Value<string>("error"));
            Assert.Equal(0, doc.MutationCount);
        }
    }
}
