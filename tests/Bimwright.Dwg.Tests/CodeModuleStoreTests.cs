using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Bimwright.Dwg.Plugin;
using Bimwright.Dwg.Server.Bake;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Bimwright.Dwg.Tests
{
    /// <summary>Q9 / 9.2 Code Modules store: rvt-mcp limits, identity, optional expected_hash and fail-closed integrity, on temp folders only.</summary>
    public sealed class CodeModuleStoreTests : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "dwg-modules-" + Guid.NewGuid().ToString("N"));
        private readonly CodeModuleStore _store;
        private int _compiles;

        public CodeModuleStoreTests() { _store = new CodeModuleStore(_root); }

        public void Dispose() { try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch (IOException) { } }

        private Task<CodeModuleCompilation> Compile(CodeModuleSnapshot snapshot, CancellationToken token)
        {
            Interlocked.Increment(ref _compiles);
            return Task.FromResult(new CodeModuleCompilation(2026, snapshot.Modules.Select(m => "class " + m.Name)));
        }

        private Task<CodeModuleSaveResult> Save(string name, string code = null, string[] requires = null, string expectedHash = null, string description = "")
            => _store.SaveAsync(name, code ?? "public static class " + name + "_type { public static int One() => 1; }", description, requires, expectedHash, Compile);

        private static async Task<string> ErrorCode(Func<Task> action)
            => (await Assert.ThrowsAsync<ScriptModuleException>(action)).ErrorCode;

        private string StoreText() => File.Exists(_store.FilePath) ? File.ReadAllText(_store.FilePath) : null;

        [Fact]
        public async Task Q9_save_list_and_resolve_round_trip_in_dependency_order()
        {
            var baseModule = await Save("base_math");
            var top = await Save("top_math", "public static class Top { public static int Two() => base_math_type.One() * 2; }", new[] { "base_math" });
            Assert.True(baseModule.Changed); Assert.True(top.Changed);

            var snapshot = _store.Resolve(new[] { "top_math" });
            Assert.Equal(new[] { "base_math", "top_math" }, snapshot.Modules.Select(m => m.Name));
            Assert.Equal(ScriptModuleContract.ManifestHash(snapshot.Modules), snapshot.ManifestHash);

            var page = _store.ReadPage("", 0, 100);
            Assert.Equal(2, page.TotalCount);
            Assert.All(page.Items, item => Assert.Equal("current", item.DependencyStatus));
            var stored = Assert.Single(page.Items, i => i.Record.Revision.Name == "top_math").Record;
            Assert.Equal(2026, stored.CompiledHost.Value<int>("host_year"));
            Assert.True(stored.CompiledHost.Value<bool>("compile_verified"));
            Assert.False(stored.CompiledHost.Value<bool>("native_verified"));
            Assert.Equal(new[] { "class base_math", "class top_math" }, stored.Signatures.Values<string>());
            Assert.Empty(Directory.GetFiles(_root, "*.tmp"));
        }

        [Fact]
        public void Q9_revision_identity_is_the_rvt_canonical_hash_and_ignores_line_endings()
        {
            var lf = new ScriptModule("geom", "class G {}\n", new[] { "base" });
            var crlf = new ScriptModule("geom", "class G {}\r\n", new[] { "base" });
            Assert.Equal(lf.Hash, crlf.Hash);
            Assert.Equal(ScriptModuleContract.Sha256("class G {}\n"), lf.CodeSha256);
            Assert.Equal(ScriptModuleContract.Sha256("{\"code_sha256\":\"" + lf.CodeSha256 + "\",\"identity_version\":1,\"name\":\"geom\",\"requires\":[\"base\"]}"), lf.Hash);
            Assert.NotEqual(lf.Hash, new ScriptModule("geom", "class G {}\n").Hash);
        }

        // Q9 / 9.2 owner decision: expected_hash is optional on save; omitted keeps plain create-or-replace.
        [Fact]
        public async Task Q9_save_without_expected_hash_creates_and_replaces()
        {
            var first = await Save("helper");
            var second = await Save("helper", "public static class Helper2 { }");
            Assert.True(second.Changed);
            Assert.NotEqual(first.Record.Revision.Hash, second.Record.Revision.Hash);
            Assert.Equal(second.Record.Revision.Hash, Assert.Single(_store.ReadPage("", 0, 10).Items).Record.Revision.Hash);

            var same = await Save("helper", "public static class Helper2 { }");
            Assert.False(same.Changed);
        }

        [Fact]
        public async Task Q9_save_with_a_mismatched_expected_hash_refuses_and_changes_nothing()
        {
            var first = await Save("helper");
            var before = StoreText();
            var compiles = _compiles;

            Assert.Equal(ScriptModuleContract.Conflict, await ErrorCode(() => Save("helper", "public static class Other { }", expectedHash: new string('a', 64))));
            Assert.Equal(ScriptModuleContract.Conflict, await ErrorCode(() => Save("fresh", expectedHash: first.Record.Revision.Hash)));
            Assert.Equal(before, StoreText());
            Assert.Equal(compiles, _compiles);

            var replaced = await Save("helper", "public static class Other { }", expectedHash: first.Record.Revision.Hash.ToUpperInvariant());
            Assert.True(replaced.Changed);
        }

        [Fact]
        public async Task Q9_a_concurrent_change_during_compile_refuses_the_commit()
        {
            var dependency = await Save("dependency");
            var error = await Assert.ThrowsAsync<ScriptModuleException>(() => _store.SaveAsync("root", "class Root {}", "", new[] { "dependency" }, null,
                async (snapshot, token) =>
                {
                    await Save("dependency", "public static class Changed { }");
                    return await Compile(snapshot, token);
                }));
            Assert.Equal(ScriptModuleContract.Conflict, error.ErrorCode);
            Assert.DoesNotContain(_store.ReadPage("", 0, 10).Items, i => i.Record.Revision.Name == "root");

            var helper = await Save("helper");
            var raced = await Assert.ThrowsAsync<ScriptModuleException>(() => _store.SaveAsync("helper", "class Mine {}", "", null, helper.Record.Revision.Hash,
                async (snapshot, token) =>
                {
                    await Save("helper", "class Theirs {}");
                    return await Compile(snapshot, token);
                }));
            Assert.Equal(ScriptModuleContract.Conflict, raced.ErrorCode);
            Assert.Contains("Theirs", Assert.Single(_store.ReadPage("helper", 0, 10).Items).Record.Revision.Code);
        }

        [Fact]
        public async Task Q9_delete_expected_hash_is_optional_and_a_mismatch_changes_nothing()
        {
            var helper = await Save("helper");
            await Save("other");
            var before = StoreText();
            Assert.Equal(ScriptModuleContract.Conflict, Assert.Throws<ScriptModuleException>(() => _store.Delete("helper", new string('b', 64))).ErrorCode);
            Assert.Equal(before, StoreText());

            Assert.Equal(helper.Record.Revision.Hash, _store.Delete("helper", helper.Record.Revision.Hash).Revision.Hash);
            _store.Delete("other", null);
            Assert.Equal(0, _store.ReadPage("", 0, 10).TotalCount);
            Assert.Equal(ScriptModuleContract.NotFound, Assert.Throws<ScriptModuleException>(() => _store.Delete("other", null)).ErrorCode);
        }

        [Fact]
        public async Task Q9_delete_refuses_a_module_that_another_module_requires()
        {
            await Save("base_math");
            await Save("top_math", "class Top {}", new[] { "base_math" });
            var error = Assert.Throws<ScriptModuleException>(() => _store.Delete("base_math", null));
            Assert.Equal(ScriptModuleContract.InUse, error.ErrorCode);
            Assert.Contains("top_math", error.Message);
            Assert.Equal(2, _store.ReadPage("", 0, 10).TotalCount);
        }

        [Theory]
        [InlineData("Bad")]
        [InlineData("../bad")]
        [InlineData("con")]
        [InlineData("9lives")]
        [InlineData("name\n")]
        public async Task Q9_invalid_names_are_refused_before_compile(string name)
        {
            Assert.Equal(ScriptModuleContract.InputInvalid, await ErrorCode(() => Save(name)));
            Assert.Equal(0, _compiles);
            Assert.False(File.Exists(_store.FilePath));
        }

        [Fact]
        public async Task Q9_dependency_rules_and_limits_match_rvt()
        {
            Assert.Equal(ScriptModuleContract.InputInvalid, await ErrorCode(() => Save("root", requires: new[] { "a", "a" })));
            Assert.Equal(ScriptModuleContract.Cycle, await ErrorCode(() => Save("root", requires: new[] { "root" })));
            Assert.Equal(ScriptModuleContract.NotFound, await ErrorCode(() => Save("root", requires: new[] { "missing" })));
            Assert.Equal(ScriptModuleContract.LimitExceeded, await ErrorCode(() => Save("root", "class X {/*" + new string('漢', 24000) + "*/}")));
            Assert.Equal(ScriptModuleContract.LimitExceeded, await ErrorCode(() => Save("root", requires: Enumerable.Range(0, 33).Select(i => "m" + i).ToArray())));
            Assert.Equal(0, _compiles);
            Assert.False(File.Exists(_store.FilePath));

            // Depth 16 resolves; a 17th level is refused.
            for (var i = 0; i < 16; i++)
                await Save("d" + i, "class D" + i + " {}", i == 0 ? null : new[] { "d" + (i - 1) });
            Assert.Equal(16, _store.Resolve(new[] { "d15" }).Modules.Count);
            Assert.Equal(ScriptModuleContract.LimitExceeded, await ErrorCode(() => Save("d16", "class D16 {}", new[] { "d15" })));
        }

        [Theory]
        [InlineData("class Bad { string token=\"sk-examplecredential123456\"; }")]
        [InlineData("class Bad { string password=\"example-private-password\"; }")]
        [InlineData("class Bad { string json=\"{\\\"api_key\\\":\\\"example-private-key\\\"}\"; }")]
        [InlineData("class Bad { string header = \"Bearer abc123def456\"; }")]
        [InlineData("class Bad { string url = \"https://example.test/?auth_token=abc123def456\"; }")]
        [InlineData("class Bad { const string Id = \"AKIAIOSFODNN7EXAMPLE\"; }")]
        [InlineData("class Bad { const string Id = \"ASIAIOSFODNN7EXAMPLE\"; }")]
        [InlineData("class Bad { const string Pat = \"ghp_1234567890abcdefghij1234567890abcd\"; }")]
        [InlineData("class Bad { const string Pat = \"github_pat_11AAAAAA0123456789abcdef_XYZ\"; }")]
        [InlineData("class Bad { const string Pem = \"-----BEGIN RSA PRIVATE KEY-----\"; }")]
        public async Task Q9_credential_like_source_is_refused_and_never_stored(string source)
        {
            var error = await Assert.ThrowsAsync<ScriptModuleException>(() => Save("bad_helper", source));
            Assert.Equal(ScriptModuleContract.SourceNotStorable, error.ErrorCode);
            Assert.DoesNotContain("abc123def456", error.Message);
            Assert.Equal(0, _compiles);
            Assert.False(File.Exists(_store.FilePath));
        }

        [Fact]
        public async Task Q9_ordinary_token_and_secret_identifiers_stay_storable()
        {
            const string source = "public class Helper {\n" +
                "    public void Run(System.Threading.CancellationToken cancellationToken) { var token = cancellationToken; var secret = GetSecret(); }\n" +
                "    string meta = \"{\\\"token_is_appcontainer\\\": true, \\\"tokens\\\": 12, \\\"page_token\\\": \\\"next-2\\\"}\";\n" +
                "    private static string GetSecret() => System.Environment.GetEnvironmentVariable(\"API_KEY\");\n}\n";
            var saved = await Save("safe_helper", source);
            Assert.Equal(source, saved.Record.Revision.Code);
            Assert.Equal(ScriptModuleContract.SourceNotStorable, await ErrorCode(() => Save("described", description: "password = \"hunter2hunter2\"")));
        }

        [Fact]
        public async Task Q9_compile_failure_persists_nothing()
        {
            await Assert.ThrowsAsync<ScriptModuleException>(() => _store.SaveAsync("helper", "class X {}", "", null, null,
                (snapshot, token) => throw new ScriptModuleException(ScriptModuleContract.CompileFailed, "does not compile")));
            Assert.False(File.Exists(_store.FilePath));
        }

        [Theory]
        [InlineData("{not json")]
        [InlineData("{\"schema_version\":2,\"modules\":[]}")]
        [InlineData("tampered")]
        public async Task Q9_corrupt_storage_fails_closed_without_reset(string corruption)
        {
            await Save("helper");
            var text = corruption == "tampered" ? StoreText().Replace("public static int One", "public static int Two") : corruption;
            File.WriteAllText(_store.FilePath, text);

            Assert.Equal(ScriptModuleContract.StoreCorrupt, Assert.Throws<ScriptModuleException>(() => _store.ReadPage("", 0, 10)).ErrorCode);
            Assert.Equal(ScriptModuleContract.StoreCorrupt, Assert.Throws<ScriptModuleException>(() => _store.Resolve(new[] { "helper" })).ErrorCode);
            Assert.Equal(ScriptModuleContract.StoreCorrupt, await ErrorCode(() => Save("other")));
            Assert.Equal(ScriptModuleContract.StoreCorrupt, Assert.Throws<ScriptModuleException>(() => _store.Delete("helper", null)).ErrorCode);
            Assert.Equal(text, File.ReadAllText(_store.FilePath));
        }

        [Fact]
        public async Task Q9_list_pages_filters_and_reports_dependency_status()
        {
            await Save("base_math");
            await Save("top_math", "class Top {}", new[] { "base_math" });
            await Save("base_math", "public static class Rewritten { }");

            var page = _store.ReadPage("math", 1, 1);
            Assert.Equal(2, page.TotalCount);
            var item = Assert.Single(page.Items);
            Assert.Equal("top_math", item.Record.Revision.Name);
            Assert.Equal("changed", item.DependencyStatus);
            Assert.Empty(_store.ReadPage("absent", 0, 10).Items);
            Assert.Equal(ScriptModuleContract.InputInvalid, Assert.Throws<ScriptModuleException>(() => _store.ReadPage("", 0, 501)).ErrorCode);
        }
    }

    /// <summary>Q9 / 9.2 wire contract: the plugin verifies resolved modules before it compiles anything.</summary>
    public sealed class ScriptModuleWireContractTests
    {
        private static JObject Request(params ScriptModule[] modules) => new JObject
        {
            ["code"] = "return 1;", ["script_inputs_version"] = 1, ["script_modules_version"] = 1,
            ["modules"] = new JArray(modules.Last().Name), ["resolved_modules"] = ScriptModuleContract.ToWire(modules)
        };

        [Fact]
        public void Q9_verified_modules_come_back_in_dependency_order()
        {
            var a = new ScriptModule("base_math", "class A {}");
            var b = new ScriptModule("top_math", "class B {}", new[] { "base_math" });
            var parsed = ScriptModuleContract.ParseWire(Request(a, b));
            Assert.Equal(new[] { "base_math", "top_math" }, parsed.Select(m => m.Name));
            Assert.Null(ScriptModuleContract.ParseWire(new JObject { ["code"] = "return 1;" }));
            Assert.True(ScriptInputContract.RequiresDirectCall("send_code", Request(a, b)));
        }

        // The plug-in dispatcher validates send_code against its schema (unknown keys refused) before the handler runs.
        [Fact]
        public void Q9_module_request_passes_the_plugin_send_code_schema()
        {
            var request = Request(new ScriptModule("base_math", "class A {}"));
            request["compile_only"] = true;
            var result = SchemaValidator.Validate("send_code", request, CommandSchemas.SendCode, rejectUnknownKeys: true);
            Assert.True(result.Ok, result.Error);
        }

        [Fact]
        public void Q9_tampered_reordered_partial_or_unversioned_requests_are_refused()
        {
            var a = new ScriptModule("base_math", "class A {}");
            var b = new ScriptModule("top_math", "class B {}", new[] { "base_math" });

            var tampered = Request(a, b);
            tampered["resolved_modules"][0]["code"] = "class Evil {}";
            Assert.Contains("revision hash", Assert.Throws<ScriptModuleException>(() => ScriptModuleContract.ParseWire(tampered)).Message);

            var reordered = Request(a, b);
            reordered["resolved_modules"] = ScriptModuleContract.ToWire(new[] { b, a });
            Assert.Contains("before its dependency", Assert.Throws<ScriptModuleException>(() => ScriptModuleContract.ParseWire(reordered)).Message);

            var partial = Request(a, b);
            partial["resolved_modules"] = ScriptModuleContract.ToWire(new[] { b });
            Assert.Throws<ScriptModuleException>(() => ScriptModuleContract.ParseWire(partial));

            var extra = Request(a, b);
            ((JArray)extra["resolved_modules"]).Add(ScriptModuleContract.ToWire(new[] { new ScriptModule("unused", "class U {}") })[0]);
            Assert.Contains("do not require", Assert.Throws<ScriptModuleException>(() => ScriptModuleContract.ParseWire(extra)).Message);

            var unversioned = Request(a, b);
            unversioned.Remove("script_modules_version");
            Assert.Equal(ScriptModuleContract.Unsupported, Assert.Throws<ScriptModuleException>(() => ScriptModuleContract.ParseWire(unversioned)).ErrorCode);
        }
    }
}
