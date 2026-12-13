using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Bimwright.Dwg.Plugin;
using Bimwright.Dwg.Server;
using Bimwright.Dwg.Server.Bake;
using Bimwright.Dwg.Server.Prompts;
using Bimwright.Dwg.Server.Tools;
using Bimwright.Dwg.Tests.Helpers;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Server;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Bimwright.Dwg.Tests
{
    /// <summary>
    /// Q9 / 9.2 and 9.3 shell cases: each new tool is called through its real server method; the wire command
    /// (or the absence of one for local tools) and the returned data are checked. Storage lives in temp folders.
    /// </summary>
    [Collection("Script handlers")]
    public sealed class CodeModuleToolTests : IDisposable
    {
        // Every Q9 tool has a shell case in this class.
        private static readonly string[] ShellCases =
        {
            "dwg_delete_code_module", "dwg_delete_skill", "dwg_list_code_modules", "dwg_save_code_module", "dwg_save_skill"
        };

        private readonly string _root = Path.Combine(Path.GetTempPath(), "dwg-module-tools-" + Guid.NewGuid().ToString("N"));
        private readonly Func<CodeModuleStore> _oldFactory = CodeModuleTools.StoreFactory;
        private readonly Func<ServerLogger> _oldAudit = CodeModuleTools.AuditLog;
        private readonly string _oldSkills = UserSkillStore.SkillsDirOverride;
        private readonly DwgMcpConfig _oldConfig = ServerState.Config;
        private readonly IReadOnlyList<Type> _oldTypes = ServerState.EnabledToolTypes;
        private readonly CodeModuleStore _store;

        public CodeModuleToolTests()
        {
            _store = new CodeModuleStore(Path.Combine(_root, "modules"));
            CodeModuleTools.StoreFactory = () => _store;
            UserSkillStore.SkillsDirOverride = Path.Combine(_root, "skills");
            ServerState.Config = new DwgMcpConfig();
        }

        public void Dispose()
        {
            CodeModuleTools.StoreFactory = _oldFactory;
            CodeModuleTools.AuditLog = _oldAudit;
            UserSkillStore.SkillsDirOverride = _oldSkills;
            ServerState.Config = _oldConfig;
            ServerState.EnabledToolTypes = _oldTypes;
            try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch (IOException) { }
        }

        [Fact]
        public void Q9_every_code_module_and_skill_tool_is_listed_for_a_shell_case()
        {
            var declared = new[] { typeof(CodeModuleReadTools), typeof(CodeModuleWriteTools) }
                .SelectMany(type => type.GetMethods(BindingFlags.Public | BindingFlags.Static))
                .Concat(typeof(MetaTools).GetMethods(BindingFlags.Public | BindingFlags.Static)
                    .Where(method => method.GetCustomAttribute<McpServerToolAttribute>()?.Name.EndsWith("_skill", StringComparison.Ordinal) == true))
                .Select(method => method.GetCustomAttribute<McpServerToolAttribute>()?.Name)
                .Where(name => name != null)
                .OrderBy(name => name, StringComparer.Ordinal)
                .ToArray();
            Assert.Equal(ShellCases, declared);
        }

        // BW-PERM-001: the same annotation values as rvt-mcp's revit_*_code_module and revit_*_skill tools.
        [Theory]
        [InlineData("dwg_list_code_modules", true, false, true)]
        [InlineData("dwg_save_code_module", false, true, false)]
        [InlineData("dwg_delete_code_module", false, true, false)]
        [InlineData("dwg_save_skill", false, true, false)]
        [InlineData("dwg_delete_skill", false, true, false)]
        public void BW_PERM_001_q9_tools_publish_rvt_annotations(string name, bool readOnly, bool destructive, bool idempotent)
        {
            var tool = Assert.Single(Registered(new DwgMcpConfig { Toolsets = new List<string> { "all" } }), t => t.ProtocolTool.Name == name).ProtocolTool;
            Assert.Equal(readOnly, tool.Annotations.ReadOnlyHint);
            Assert.Equal(destructive, tool.Annotations.DestructiveHint);
            Assert.Equal(idempotent, tool.Annotations.IdempotentHint);
            Assert.False(tool.Annotations.OpenWorldHint);
        }

        // Q9: list stays visible wherever send_code's toolsets are on (also --read-only and send code off: it only reads
        // local storage); save/delete leave with send_code; skills are meta write tools and leave under --read-only.
        [Theory]
        [InlineData("default", true, true, true)]
        [InlineData("read-only", true, false, false)]
        [InlineData("send-code-off", true, false, true)]
        [InlineData("code", true, true, false)]
        [InlineData("query", false, false, false)]
        public void Q9_tool_visibility_follows_read_only_send_code_and_toolsets(string profile, bool list, bool moduleWrites, bool skillWrites)
        {
            var config = profile switch
            {
                "default" => new DwgMcpConfig(),
                "read-only" => new DwgMcpConfig { ReadOnly = true },
                "send-code-off" => new DwgMcpConfig { EnableSendCode = false },
                "code" => new DwgMcpConfig { Toolsets = new List<string> { "code" } },
                _ => new DwgMcpConfig { Toolsets = new List<string> { "query" } },
            };
            var names = Registered(config).Select(t => t.ProtocolTool.Name).ToHashSet(StringComparer.Ordinal);
            Assert.Equal(list, names.Contains("dwg_list_code_modules"));
            Assert.Equal(moduleWrites, names.Contains("dwg_save_code_module"));
            Assert.Equal(moduleWrites, names.Contains("dwg_delete_code_module"));
            Assert.Equal(skillWrites, names.Contains("dwg_save_skill"));
            Assert.Equal(skillWrites, names.Contains("dwg_delete_skill"));
            Assert.Equal(names.OrderBy(n => n, StringComparer.Ordinal), Program.ResolveActiveToolNames(config).OrderBy(n => n, StringComparer.Ordinal));
        }

        [Fact]
        public async Task Q9_save_code_module_sends_a_compile_only_send_code_with_resolved_modules_and_returns_the_module()
        {
            await SaveDirect("base_math", "public static class BaseMath { public static double Half(double v) => v / 2; }");
            JObject request = null;
            var reply = await WithHost(r => { request = r; return Receipt(r, new[] { "Top.Quarter(double)" }); },
                () => CodeModuleWriteTools.SaveCodeModule("top_math", "public static class Top { public static double Quarter(double v) => BaseMath.Half(BaseMath.Half(v)); }",
                    "Quarter helper.", new[] { "base_math" }));

            Assert.True(reply.Value<bool>("ok"), reply.ToString());
            Assert.Equal("return null;", request.Value<string>("code"));
            Assert.True(request.Value<bool>("compile_only"));
            Assert.Equal(1, request.Value<int>("script_inputs_version"));
            Assert.Equal(ScriptModuleContract.Version, request.Value<int>("script_modules_version"));
            Assert.Equal(new[] { "top_math" }, request["modules"].Values<string>());
            Assert.Equal(new[] { "base_math", "top_math" }, request["resolved_modules"].Select(m => m.Value<string>("name")));
            Assert.Equal(new[] { "base_math", "top_math" }, ScriptModuleContract.ParseWire(request).Select(m => m.Name));

            var module = (JObject)reply["module"];
            Assert.True(reply.Value<bool>("saved"));
            Assert.Equal("top_math", module.Value<string>("name"));
            Assert.Equal(new ScriptModule("top_math", "public static class Top { public static double Quarter(double v) => BaseMath.Half(BaseMath.Half(v)); }",
                new[] { "base_math" }).Hash, module.Value<string>("hash"));
            Assert.Equal(new[] { "base_math" }, module["requires"].Values<string>());
            Assert.Equal(new[] { "Top.Quarter(double)" }, module["signatures"].Values<string>());
            Assert.Equal(2026, module["compiled_host"].Value<int>("host_year"));
            Assert.Equal("passed", reply["validation"].Value<string>("compile"));
            Assert.Equal(2026, reply["validation"].Value<int>("host_year"));
            Assert.False(reply["validation"].Value<bool>("native_verified"));
            Assert.Equal(2, _store.ReadPage("", 0, 10).TotalCount);
        }

        [Fact]
        public async Task Q9_save_code_module_saves_nothing_when_the_host_compile_fails_or_the_receipt_does_not_match()
        {
            var failed = await WithHost(r => new McpResponse
            {
                Ok = true, Target = Target(),
                Result = new JObject { ["ok"] = false, ["compiled"] = false, ["error"] = "SCRIPT_COMPILE_FAILED: module:geom_helper line 1: CS1002",
                    ["diagnostics"] = new JArray(new JObject { ["source"] = "module:geom_helper", ["line"] = 1 }) }
            }, () => CodeModuleWriteTools.SaveCodeModule("geom_helper", "public static class Geom { broken }"));
            Assert.False(failed.Value<bool>("ok"));
            Assert.StartsWith("SCRIPT_COMPILE_FAILED:", failed.Value<string>("error"), StringComparison.Ordinal);
            Assert.Equal("module:geom_helper", failed["compile_receipt"]["diagnostics"][0].Value<string>("source"));

            var mismatched = await WithHost(r =>
            {
                var receipt = Receipt(r, new[] { "Geom" });
                ((JObject)receipt.Result)["module_manifest_hash"] = new string('0', 64);
                return receipt;
            }, () => CodeModuleWriteTools.SaveCodeModule("geom_helper", "public static class Geom { }"));
            Assert.StartsWith("SCRIPT_COMPILE_FAILED:", mismatched.Value<string>("error"), StringComparison.Ordinal);

            var executed = await WithHost(r =>
            {
                var receipt = Receipt(r, new[] { "Geom" });
                ((JObject)receipt.Result)["executed"] = true;
                return receipt;
            }, () => CodeModuleWriteTools.SaveCodeModule("geom_helper", "public static class Geom { }"));
            Assert.StartsWith("SCRIPT_COMPILE_FAILED:", executed.Value<string>("error"), StringComparison.Ordinal);

            Assert.False(File.Exists(_store.FilePath));
        }

        // Q9: an old plugin answers SCRIPT_MODULES_UNSUPPORTED from the gateway probe; the module is not saved.
        [Fact]
        public async Task Q9_save_code_module_reports_an_unsupported_plugin_and_saves_nothing()
        {
            var reply = await WithHost(r => new McpResponse { Ok = false,
                Error = "SCRIPT_MODULES_UNSUPPORTED: the plugin did not confirm code module support. No script was sent or executed." },
                () => CodeModuleWriteTools.SaveCodeModule("geom_helper", "public static class Geom { }"));
            Assert.False(reply.Value<bool>("ok"));
            Assert.StartsWith("SCRIPT_MODULES_UNSUPPORTED:", reply.Value<string>("error"), StringComparison.Ordinal);
            Assert.False(File.Exists(_store.FilePath));
        }

        [Fact]
        public async Task Q9_list_code_modules_answers_locally_with_paging_and_optional_code()
        {
            await SaveDirect("alpha_helper", "public static class Alpha { }");
            await SaveDirect("beta_helper", "public static class Beta { }");

            var first = await Capture.Local(() => CodeModuleReadTools.ListCodeModules("helper", include_code: false, start_index: 0, limit: 1));
            Assert.True(first.Value<bool>("ok"));
            Assert.Equal(2, first.Value<int>("total"));
            Assert.Equal(1, first.Value<int>("returned"));
            Assert.True(first.Value<bool>("has_more"));
            Assert.Equal(1, first.Value<int>("next_start_index"));
            var row = (JObject)Assert.Single(first["modules"]);
            Assert.Equal("alpha_helper", row.Value<string>("name"));
            Assert.Equal("current", row.Value<string>("dependency_status"));
            Assert.Null(row["code"]);

            var second = await Capture.Local(() => CodeModuleReadTools.ListCodeModules("helper", include_code: true, start_index: 1, limit: 1));
            Assert.False(second.Value<bool>("has_more"));
            Assert.Equal(JTokenType.Null, second["next_start_index"].Type);
            Assert.Equal("public static class Beta { }", second["modules"][0].Value<string>("code"));

            var invalid = await Capture.Local(() => CodeModuleReadTools.ListCodeModules(limit: 0));
            Assert.StartsWith(ScriptModuleContract.InputInvalid + ":", invalid.Value<string>("error"), StringComparison.Ordinal);
        }

        [Fact]
        public async Task Q9_delete_code_module_answers_locally_and_a_mismatched_expected_hash_changes_nothing()
        {
            var saved = await SaveDirect("geom_helper", "public static class Geom { }");
            var before = File.ReadAllText(_store.FilePath);

            var conflict = await Capture.Local(() => CodeModuleWriteTools.DeleteCodeModule("geom_helper", new string('c', 64)));
            Assert.StartsWith(ScriptModuleContract.Conflict + ":", conflict.Value<string>("error"), StringComparison.Ordinal);
            Assert.Equal(before, File.ReadAllText(_store.FilePath));

            var deleted = await Capture.Local(() => CodeModuleWriteTools.DeleteCodeModule("geom_helper", saved.Record.Revision.Hash));
            Assert.True(deleted.Value<bool>("ok"));
            Assert.True(deleted.Value<bool>("deleted"));
            Assert.Equal("geom_helper", deleted.Value<string>("name"));
            Assert.Equal(saved.Record.Revision.Hash, deleted.Value<string>("hash"));

            var missing = await Capture.Local(() => CodeModuleWriteTools.DeleteCodeModule("geom_helper"));
            Assert.StartsWith(ScriptModuleContract.NotFound + ":", missing.Value<string>("error"), StringComparison.Ordinal);
        }

        // Q9: a direct call to a hidden write tool refuses too, before storage or AutoCAD is touched.
        [Theory]
        [InlineData("read-only", "READ_ONLY:")]
        [InlineData("send-code-off", "SEND_CODE_DISABLED:")]
        [InlineData("corrupt", "CONFIG_CORRUPT:")]
        public async Task Q9_module_write_tools_refuse_directly_when_policy_hides_them(string profile, string prefix)
        {
            await SaveDirect("geom_helper", "public static class Geom { }");
            var before = File.ReadAllText(_store.FilePath);
            ServerState.Config = profile == "read-only" ? new DwgMcpConfig { ReadOnly = true }
                : profile == "send-code-off" ? new DwgMcpConfig { EnableSendCode = false }
                : new DwgMcpConfig { IsConfigCorrupt = true };

            var save = await Capture.Local(() => CodeModuleWriteTools.SaveCodeModule("other_helper", "public static class Other { }"));
            var delete = await Capture.Local(() => CodeModuleWriteTools.DeleteCodeModule("geom_helper"));
            Assert.StartsWith(prefix, save.Value<string>("error"), StringComparison.Ordinal);
            Assert.StartsWith(prefix, delete.Value<string>("error"), StringComparison.Ordinal);
            Assert.Equal(before, File.ReadAllText(_store.FilePath));

            var list = await Capture.Local(() => CodeModuleReadTools.ListCodeModules());
            Assert.True(list.Value<bool>("ok"));
            Assert.Equal(1, list.Value<int>("total"));
        }

        [Fact]
        public async Task Q9_send_code_with_modules_sends_the_resolved_modules_with_the_script()
        {
            await SaveDirect("base_math", "public static class BaseMath { public static int One() => 1; }");
            await SaveDirect("top_math", "public static class Top { public static int Two() => BaseMath.One() * 2; }", new[] { "base_math" });

            var sent = await Capture.Send(() => CodeTools.SendCode("return Top.Two();", compile_only: true, modules: new[] { "top_math" }));
            var request = sent.Json();
            Assert.Equal("send_code", sent.Command);
            Assert.Equal("return Top.Two();", request.Value<string>("code"));
            Assert.True(request.Value<bool>("compile_only"));
            Assert.Equal(1, request.Value<int>("script_inputs_version"));
            Assert.Equal(1, request.Value<int>("script_modules_version"));
            Assert.Equal(new[] { "top_math" }, request["modules"].Values<string>());
            Assert.Equal(new[] { "base_math", "top_math" }, ScriptModuleContract.ParseWire(request).Select(m => m.Name));
            Assert.True(ScriptInputContract.RequiresDirectCall("send_code", request));

            var plain = await Capture.Send(() => CodeTools.SendCode("return 1;", modules: Array.Empty<string>()));
            Assert.Null(plain.Json()["script_modules_version"]);
        }

        [Fact]
        public async Task Q9_send_code_with_an_unknown_module_is_refused_before_anything_is_sent()
        {
            var reply = await Capture.Local(() => CodeTools.SendCode("return 1;", modules: new[] { "missing_helper" }));
            Assert.False(reply.Value<bool>("ok"));
            Assert.StartsWith(ScriptModuleContract.NotFound + ":", reply.Value<string>("error"), StringComparison.Ordinal);
        }

        // Q9: a send_code call the server refuses never reads module storage (a corrupt store is not reported).
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task Q9_send_code_refused_by_policy_does_not_read_module_storage(bool readOnly)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_store.FilePath));
            File.WriteAllText(_store.FilePath, "{not json");
            ServerState.Config = readOnly ? new DwgMcpConfig { ReadOnly = true } : new DwgMcpConfig { EnableSendCode = false };
            var reply = await Capture.Local(() => CodeTools.SendCode("return 1;", modules: new[] { "geom_helper" }));
            Assert.False(reply.Value<bool>("ok"));
            Assert.DoesNotContain(ScriptModuleContract.StoreCorrupt, reply.Value<string>("error"));
        }

        [Fact]
        public async Task Q9_save_skill_answers_locally_and_returns_the_saved_skill()
        {
            var saved = await Capture.Local(() => MetaTools.SaveSkill("office-layers", "Office layer checklist.",
                "# Office layers\n1. List layers with dwg_list_layers.", "query"));
            Assert.True(saved.Value<bool>("ok"), saved.ToString());
            Assert.Equal("created", saved.Value<string>("action"));
            Assert.Equal("office-layers", saved.Value<string>("name"));
            Assert.Equal("skill://office-layers/SKILL.md", saved.Value<string>("skill_uri"));
            Assert.Equal(new[] { "query" }, saved["required_toolsets"].Values<string>());
            Assert.Equal(64, saved.Value<string>("sha256").Length);
            var path = saved.Value<string>("path");
            Assert.StartsWith(Path.Combine(_root, "skills"), path, StringComparison.OrdinalIgnoreCase);
            Assert.StartsWith("---\nname: office-layers\ndescription: \"Office layer checklist.\"\nrequired_toolsets: query\n---\n\n# Office layers",
                File.ReadAllText(path), StringComparison.Ordinal);

            var again = await Capture.Local(() => MetaTools.SaveSkill("office-layers", "Again.", "# Again"));
            Assert.StartsWith("CONFLICT:", again.Value<string>("error"), StringComparison.Ordinal);
            var updated = await Capture.Local(() => MetaTools.SaveSkill("office-layers", "Again.", "# Again", overwrite: true));
            Assert.Equal("updated", updated.Value<string>("action"));
        }

        [Fact]
        public async Task Q9_delete_skill_answers_locally_and_returns_the_deleted_skill()
        {
            Assert.True(UserSkillStore.Save("office-layers", "Office layer checklist.", "# Steps").Ok);
            var deleted = await Capture.Local(() => MetaTools.DeleteSkill("skill://office-layers/SKILL.md"));
            Assert.True(deleted.Value<bool>("ok"), deleted.ToString());
            Assert.True(deleted.Value<bool>("deleted"));
            Assert.Equal("office-layers", deleted.Value<string>("name"));
            Assert.Equal("skill://office-layers/SKILL.md", deleted.Value<string>("skill_uri"));
            Assert.False(Directory.Exists(Path.Combine(_root, "skills", "office-layers")));

            var missing = await Capture.Local(() => MetaTools.DeleteSkill("office-layers"));
            Assert.StartsWith("NOT_FOUND:", missing.Value<string>("error"), StringComparison.Ordinal);
            var bundled = await Capture.Local(() => MetaTools.DeleteSkill("dwg-safe-edit"));
            Assert.StartsWith("INVALID_ARGUMENT:", bundled.Value<string>("error"), StringComparison.Ordinal);
        }

        [Theory]
        [InlineData("read-only", "READ_ONLY:")]
        [InlineData("corrupt", "CONFIG_CORRUPT:")]
        public async Task Q9_skill_write_tools_refuse_directly_under_read_only_and_corrupt_config(string profile, string prefix)
        {
            Assert.True(UserSkillStore.Save("office-layers", "Office layer checklist.", "# Steps").Ok);
            ServerState.Config = profile == "read-only" ? new DwgMcpConfig { ReadOnly = true } : new DwgMcpConfig { IsConfigCorrupt = true };
            var save = await Capture.Local(() => MetaTools.SaveSkill("new-skill", "Desc.", "# Body"));
            var delete = await Capture.Local(() => MetaTools.DeleteSkill("office-layers"));
            Assert.StartsWith(prefix, save.Value<string>("error"), StringComparison.Ordinal);
            Assert.StartsWith(prefix, delete.Value<string>("error"), StringComparison.Ordinal);
            Assert.True(UserSkillStore.TryFind("office-layers", out _));
            Assert.False(UserSkillStore.TryFind("new-skill", out _));
        }

        // Q9 coordinator check: real AutoCAD API code with long identifiers (24+ characters) saves unchanged; no
        // redaction or long-token masking applies on the save path, and list returns the exact source.
        [Fact]
        public async Task Q9_module_code_with_long_api_identifiers_saves_and_lists_unchanged()
        {
            const string code = "using Autodesk.AutoCAD.DatabaseServices;\n" +
                "public static class BlockTableRecordAttributeReferenceHelpers\n{\n" +
                "    public static int CountAttributes(BlockTableRecord blockTableRecordForAttributeDefinitions) => 0;\n" +
                "    public static string ToolName() => \"DimensionAssociativityPersistentReactorHelper\";\n}\n";
            Assert.True(SourcePersistencePolicy.IsStorable(code));
            var reply = await WithHost(r => Receipt(r, new[] { "int BlockTableRecordAttributeReferenceHelpers.CountAttributes(BlockTableRecord blockTableRecordForAttributeDefinitions)" }),
                () => CodeModuleWriteTools.SaveCodeModule("block_attribute_helpers", code, "Counts attribute definitions on a BlockTableRecord."));
            Assert.True(reply.Value<bool>("ok"), reply.ToString());
            Assert.Equal(new ScriptModule("block_attribute_helpers", code).Hash, reply["module"].Value<string>("hash"));
            Assert.Contains("blockTableRecordForAttributeDefinitions", reply["module"]["signatures"][0].Value<string>());

            var listed = await Capture.Local(() => CodeModuleReadTools.ListCodeModules(include_code: true));
            Assert.Equal(code, listed["modules"][0].Value<string>("code"));
            Assert.Equal("Counts attribute definitions on a BlockTableRecord.", listed["modules"][0].Value<string>("description"));
        }

        // Q9 secret masking (as rvt-mcp's journal): module source and skill content are journaled as length + SHA-256,
        // and secret-looking argument text is masked by CallLogPrivacy (SecretMasker / BakeRedactor).
        [Fact]
        public async Task Q9_call_journal_masks_module_and_skill_arguments()
        {
            var journal = Path.Combine(_root, "calls.jsonl");
            CodeModuleTools.AuditLog = () => new ServerLogger(journal, () => true);

            await WithHost(r => Receipt(r, new[] { "Geom" }),
                () => CodeModuleWriteTools.SaveCodeModule("geom_helper", "public static class Geom { /* body-marker-1 */ }"));
            await Capture.Local(() => MetaTools.SaveSkill("office-auth", "Prompt shows password=hunter2hunter2 once.",
                "# Steps\nbody-marker-2 Authorization: Bearer abc123def456ghi"));
            await Capture.Local(() => MetaTools.DeleteSkill("office-auth"));
            await Capture.Local(() => CodeModuleWriteTools.DeleteCodeModule("geom_helper"));

            var text = File.ReadAllText(journal);
            Assert.DoesNotContain("body-marker-1", text);
            Assert.DoesNotContain("body-marker-2", text);
            Assert.DoesNotContain("hunter2hunter2", text);
            Assert.DoesNotContain("abc123def456ghi", text);
            var entries = File.ReadAllLines(journal).Select(JObject.Parse).ToArray();
            Assert.Equal(new[] { "save_code_module", "save_skill", "delete_skill", "delete_code_module" },
                entries.Where(e => e.Value<string>("phase") == "start").Select(e => e.Value<string>("tool")));
            var module = entries.First(e => e.Value<string>("tool") == "save_code_module")["params"];
            Assert.Equal("geom_helper", module.Value<string>("name"));
            Assert.Equal(ScriptModuleContract.Sha256("public static class Geom { /* body-marker-1 */ }"), module["code"].Value<string>("sha256"));
            var skill = entries.First(e => e.Value<string>("tool") == "save_skill")["params"];
            Assert.Equal("office-auth", skill.Value<string>("name"));
            Assert.Contains("<secret>", skill.Value<string>("description"));
            Assert.True(skill.Value<int>("content_length") > 0);
            Assert.All(entries.Where(e => e.Value<string>("phase") == "finish"), e => Assert.True(e.Value<bool>("success")));
        }

        private Task<CodeModuleSaveResult> SaveDirect(string name, string code, string[] requires = null)
            => _store.SaveAsync(name, code, "", requires, null,
                (snapshot, token) => Task.FromResult(new CodeModuleCompilation(2026, new[] { name })));

        private static JObject Target() => new JObject { ["protocol"] = 1, ["acad_year"] = 2026, ["document_id"] = "doc-1" };

        private static McpResponse Receipt(JObject request, string[] signatures)
        {
            var modules = ScriptModuleContract.ParseWire(request);
            return new McpResponse
            {
                Ok = true, Target = Target(),
                Result = new JObject
                {
                    ["ok"] = true, ["compiled"] = true, ["compile_only"] = true, ["executed"] = false,
                    ["script_modules_version"] = 1, ["module_manifest_hash"] = ScriptModuleContract.ManifestHash(modules),
                    ["module_signatures"] = new JObject { [request["modules"][0].Value<string>()] = new JArray(signatures) }
                }
            };
        }

        // Runs a tool while a fake gateway answers send_code; the shared Capture gate keeps other shells out.
        private static Task<JObject> WithHost(Func<JObject, McpResponse> answer, Func<Task<string>> call)
            => Capture.Unstubbed(async () =>
            {
                ToolGateway.SendOverride = (command, parameters) =>
                {
                    Assert.Equal("send_code", command);
                    return Task.FromResult(answer((JObject)parameters));
                };
                try { return JObject.Parse(await call()); }
                finally { ToolGateway.SendOverride = null; }
            });

        // tools/list as Program.RegisterToolsets builds it for this configuration.
        private static IReadOnlyList<McpServerTool> Registered(DwgMcpConfig config)
        {
            var previous = ServerState.Config;
            try
            {
                ServerState.Config = config;
                var register = typeof(Program).GetMethod("RegisterToolsets", BindingFlags.NonPublic | BindingFlags.Static);
                var services = new ServiceCollection();
                register.Invoke(null, new object[] { services.AddMcpServer(), ToolsetFilter.Resolve(config) });
                using var provider = services.BuildServiceProvider();
                return provider.GetServices<McpServerTool>().ToList();
            }
            finally { ServerState.Config = previous; }
        }
    }
}
