using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipelines;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Bimwright.Dwg.Plugin;
using Bimwright.Dwg.Server;
using Bimwright.Dwg.Server.Prompts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Client;
using ModelContextProtocol.Extensions.Skills;
using ModelContextProtocol.Protocol;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Bimwright.Dwg.Tests
{
#pragma warning disable MCPEXP005
    /// <summary>Q9 / 9.3 user skills over MCP: skills/list, resources/list, reads and dwg_get_workflow, on temp folders only.</summary>
    [Collection("Script handlers")]
    public sealed class UserSkillProtocolTests : IDisposable
    {
        private static readonly string[] BundledSkillUris =
        {
            "skill://dwg-translate-text/SKILL.md", "skill://dwg-review-large-drawing/SKILL.md", "skill://dwg-safe-edit/SKILL.md",
            "skill://dwg-rebind-shared-report/SKILL.md"
        };

        private readonly string _root = Path.Combine(Path.GetTempPath(), "dwg-user-skills-" + Guid.NewGuid().ToString("N"));
        private readonly string _oldSkills = UserSkillStore.SkillsDirOverride;
        private readonly DwgMcpConfig _oldConfig = ServerState.Config;
        private readonly IReadOnlyList<Type> _oldTypes = ServerState.EnabledToolTypes;
        private readonly string _oldDiagnostics = DiagnosticLog.LocalAppDataOverride;

        public UserSkillProtocolTests()
        {
            Directory.CreateDirectory(_root);
            UserSkillStore.SkillsDirOverride = Path.Combine(_root, "skills");
            DiagnosticLog.LocalAppDataOverride = _root;
        }

        public void Dispose()
        {
            DiagnosticLog.Flush(5000);
            DiagnosticLog.LocalAppDataOverride = _oldDiagnostics;
            UserSkillStore.SkillsDirOverride = _oldSkills;
            ServerState.EnabledToolTypes = _oldTypes;
            ServerState.Config = _oldConfig;
            try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch (IOException) { }
        }

        [Fact]
        public async Task Q9_saved_skill_appears_in_skills_and_resources_lists_and_disappears_after_delete()
        {
            await WithClientAsync(new DwgMcpConfig { Toolsets = new List<string> { "all" } }, async (client, ct) =>
            {
                Assert.Equal(BundledSkillUris, (await client.ListSkillsAsync(cancellationToken: ct)).Select(s => s.Uri));
                var resourcesBefore = (await client.ListResourcesAsync(cancellationToken: ct)).Select(r => r.Uri).ToArray();
                Assert.All(BundledSkillUris, uri => Assert.Contains(uri, resourcesBefore));

                var save = await Call(client, "dwg_save_skill", new Dictionary<string, object>
                {
                    ["name"] = "office-layers", ["description"] = "Office layer naming checklist.",
                    ["content"] = "# Office layers\n\n1. List layers with dwg_list_layers.\n2. Report names that break the office rule.",
                    ["required_toolsets"] = "query"
                }, ct);
                Assert.True(save.Value<bool>("ok"), save.ToString());

                var skills = await client.ListSkillsAsync(cancellationToken: ct);
                Assert.Equal(BundledSkillUris.Append("skill://office-layers/SKILL.md"), skills.Select(s => s.Uri));
                var resources = await client.ListResourcesAsync(cancellationToken: ct);
                var listed = Assert.Single(resources, r => r.Uri == "skill://office-layers/SKILL.md");
                Assert.Equal("text/markdown", listed.MimeType);
                Assert.Equal("Office layer naming checklist.", listed.Description);
                Assert.All(BundledSkillUris, uri => Assert.Contains(resources, r => r.Uri == uri));

                var manifest = await client.GetSkillAsync("skill://office-layers/SKILL.md", cancellationToken: ct);
                Assert.Equal("office-layers", manifest.Name);
                var read = await client.ReadSkillResourceAsync(manifest, manifest.Uri, cancellationToken: ct);
                var text = ((TextResourceContents)Assert.Single(read.Contents)).Text;
                Assert.StartsWith("---\nname: office-layers\ndescription: \"Office layer naming checklist.\"\n", text, StringComparison.Ordinal);
                Assert.Contains(UserSkillStore.ServedNotice, text, StringComparison.Ordinal);
                Assert.Contains("2. Report names that break the office rule.", text, StringComparison.Ordinal);

                var direct = await client.ReadResourceAsync("skill://office-layers/SKILL.md", cancellationToken: ct);
                Assert.Equal(text, ((TextResourceContents)Assert.Single(direct.Contents)).Text);

                var workflows = (JArray)(await Call(client, "dwg_get_workflow", new Dictionary<string, object>(), ct))["result"]["workflows"];
                Assert.Equal(new[] { "translate_text", "review_large_drawing", "safe_edit", "rebind_shared_report", "office-layers" }, workflows.Select(w => w.Value<string>("id")));
                var user = workflows.Last();
                Assert.Equal("user", user.Value<string>("source"));
                Assert.Equal("built-in", workflows[0].Value<string>("source"));
                Assert.True(user.Value<bool>("available"));

                var loaded = await Call(client, "dwg_get_workflow", new Dictionary<string, object> { ["name"] = "office-layers" }, ct);
                Assert.Equal("user", loaded["result"].Value<string>("source"));
                Assert.StartsWith(UserSkillStore.ServedNotice, loaded["result"].Value<string>("body"), StringComparison.Ordinal);

                var delete = await Call(client, "dwg_delete_skill", new Dictionary<string, object> { ["name"] = "office-layers" }, ct);
                Assert.True(delete.Value<bool>("ok"), delete.ToString());

                Assert.Equal(BundledSkillUris, (await client.ListSkillsAsync(cancellationToken: ct)).Select(s => s.Uri));
                Assert.DoesNotContain(await client.ListResourcesAsync(cancellationToken: ct), r => r.Uri == "skill://office-layers/SKILL.md");
                var gone = await Call(client, "dwg_get_workflow", new Dictionary<string, object> { ["name"] = "office-layers" }, ct);
                Assert.StartsWith("INVALID_ARGUMENT:", gone.Value<string>("error"), StringComparison.Ordinal);
            });
        }

        // FC-ERR-03: coded refusals from the Q9 tools come back in the ok:false envelope with MCP isError=true.
        [Fact]
        public async Task FC_ERR_03_q9_refusals_set_isError()
        {
            var oldModules = Bimwright.Dwg.Server.Bake.CodeModuleStore.DirectoryOverride;
            Bimwright.Dwg.Server.Bake.CodeModuleStore.DirectoryOverride = Path.Combine(_root, "modules");
            try
            {
                Assert.True(UserSkillStore.Save("office-layers", "Office layer naming checklist.", "# Steps").Ok);
                await WithClientAsync(new DwgMcpConfig { Toolsets = new List<string> { "all" } }, async (client, ct) =>
                {
                    async Task Refused(string tool, Dictionary<string, object> arguments, string code)
                    {
                        var result = await client.CallToolAsync(tool, arguments, cancellationToken: ct);
                        Assert.True(result.IsError, tool);
                        var body = JObject.Parse(((TextContentBlock)result.Content[0]).Text);
                        Assert.False(body.Value<bool>("ok"));
                        Assert.StartsWith(code + ":", body.Value<string>("error"), StringComparison.Ordinal);
                    }

                    await Refused("dwg_save_skill", new Dictionary<string, object>
                        { ["name"] = "office-layers", ["description"] = "Again.", ["content"] = "# Again" }, "CONFLICT");
                    await Refused("dwg_save_skill", new Dictionary<string, object>
                        { ["name"] = "dwg-safe-edit", ["description"] = "Shadow.", ["content"] = "# Shadow", ["overwrite"] = true }, "INVALID_ARGUMENT");
                    await Refused("dwg_delete_skill", new Dictionary<string, object> { ["name"] = "absent-skill" }, "NOT_FOUND");
                    await Refused("dwg_delete_code_module", new Dictionary<string, object> { ["name"] = "absent_helper" }, ScriptModuleContract.NotFound);
                    await Refused("dwg_send_code", new Dictionary<string, object> { ["code"] = "return 1;", ["modules"] = new[] { "absent_helper" } }, ScriptModuleContract.NotFound);
                });
            }
            finally { Bimwright.Dwg.Server.Bake.CodeModuleStore.DirectoryOverride = oldModules; }
        }

        // Q9 / 9.3: --read-only removes the skill write tools; saved skills are still served.
        [Fact]
        public async Task Q9_read_only_hides_skill_write_tools_but_still_serves_saved_skills()
        {
            Assert.True(UserSkillStore.Save("office-layers", "Office layer naming checklist.", "# Steps\n1. Read layers.").Ok);
            await WithClientAsync(new DwgMcpConfig { Toolsets = new List<string> { "all" }, ReadOnly = true }, async (client, ct) =>
            {
                var tools = (await client.ListToolsAsync(cancellationToken: ct)).Select(t => t.Name).ToArray();
                Assert.DoesNotContain("dwg_save_skill", tools);
                Assert.DoesNotContain("dwg_delete_skill", tools);
                Assert.Contains("dwg_list_code_modules", tools);
                Assert.DoesNotContain("dwg_save_code_module", tools);
                Assert.Contains(await client.ListSkillsAsync(cancellationToken: ct), s => s.Uri == "skill://office-layers/SKILL.md");
                Assert.Contains(await client.ListResourcesAsync(cancellationToken: ct), r => r.Uri == "skill://office-layers/SKILL.md");
            });
        }

        [Theory]
        [InlineData("dwg-safe-edit")]
        [InlineData("safe_edit")]
        [InlineData("safe-edit")]
        [InlineData("dwg-review-large-drawing")]
        [InlineData("dwg_translate_text")]
        [InlineData("dwg-rebind-shared-report")]
        [InlineData("rebind_shared_report")]
        [InlineData("skill://dwg-safe-edit/SKILL.md")]
        public void Q9_bundled_skills_cannot_be_overwritten_or_deleted(string name)
        {
            var save = UserSkillStore.Save(name, "Shadow.", "# Shadow", overwrite: true);
            Assert.False(save.Ok);
            Assert.StartsWith("INVALID_ARGUMENT:", save.Error, StringComparison.Ordinal);
            var delete = UserSkillStore.Delete(name);
            Assert.False(delete.Ok);
            Assert.StartsWith("INVALID_ARGUMENT:", delete.Error, StringComparison.Ordinal);
            Assert.False(Directory.Exists(UserSkillStore.SkillsDirectory));
        }

        [Theory]
        [InlineData("Office")]
        [InlineData("../escape")]
        [InlineData("con")]
        [InlineData("-leading")]
        [InlineData("bad-name\n")]
        [InlineData("a/b")]
        public void Q9_invalid_skill_names_are_refused(string name)
        {
            var save = UserSkillStore.Save(name, "Desc.", "# Body");
            Assert.False(save.Ok);
            Assert.StartsWith("INVALID_ARGUMENT:", save.Error, StringComparison.Ordinal);
            Assert.False(Directory.Exists(UserSkillStore.SkillsDirectory));
        }

        [Fact]
        public void Q9_skill_size_description_and_count_limits_match_rvt()
        {
            var tooLarge = UserSkillStore.Save("big-skill", "Big.", "# Big\n" + new string('x', UserSkillStore.MaxSkillFileBytes));
            Assert.StartsWith("INVALID_ARGUMENT:", tooLarge.Error, StringComparison.Ordinal);
            Assert.Contains("98304-byte limit", tooLarge.Error, StringComparison.Ordinal);
            var longDescription = UserSkillStore.Save("long-desc", new string('d', UserSkillStore.MaxDescriptionLength + 1), "# Body");
            Assert.StartsWith("INVALID_ARGUMENT:", longDescription.Error, StringComparison.Ordinal);
            var unknownToolset = UserSkillStore.Save("bad-toolset", "Desc.", "# Body", "query,warp");
            Assert.Contains("warp", unknownToolset.Error, StringComparison.Ordinal);

            for (var i = 0; i < UserSkillStore.MaxUserSkills; i++)
                Assert.True(UserSkillStore.Save("skill-" + i, "Skill " + i + ".", "# Skill " + i).Ok);
            var overLimit = UserSkillStore.Save("one-more", "One more.", "# One more");
            Assert.StartsWith("LIMIT_EXCEEDED:", overLimit.Error, StringComparison.Ordinal);
            Assert.True(UserSkillStore.Save("skill-0", "Updated.", "# Updated", overwrite: true).Ok);
            Assert.Equal(UserSkillStore.MaxUserSkills, UserSkillStore.ListAll().Count);
        }

        // Q9 / 9.3 (coordinator alignment with rvt-mcp): skill text is not refused for looking like a credential;
        // secrets are masked where the call is journaled (see CodeModuleToolTests journal case).
        [Fact]
        public void Q9_skill_text_is_not_refused_for_credential_like_values()
        {
            var save = UserSkillStore.Save("office-auth", "Explains the password = \"<ask the user>\" prompt.",
                "# Steps\nAsk for the api_key at runtime; never write it into the drawing.");
            Assert.True(save.Ok, save.Error);
            Assert.True(UserSkillStore.TryFind("office-auth", out var stored));
            Assert.Contains("api_key at runtime", stored.Body);
        }

        [Fact]
        public void Q9_pasted_frontmatter_is_stripped_and_a_different_name_is_refused()
        {
            var pasted = UserSkillStore.Save("office-layers", "Argument description.",
                "---\nname: office-layers\ndescription: \"Pasted.\"\n---\n\n# Steps\n1. Read layers.");
            Assert.True(pasted.Ok, pasted.Error);
            Assert.Equal("# Steps\n1. Read layers.", pasted.Skill.Body);
            Assert.Equal("Argument description.", pasted.Skill.Description);

            var rule = UserSkillStore.Save("rule-first", "Starts with a rule.", "---\nPlain text between rules.\n---\n\n# Body");
            Assert.True(rule.Ok, rule.Error);
            Assert.StartsWith("---\nPlain text between rules.", rule.Skill.Body, StringComparison.Ordinal);

            var other = UserSkillStore.Save("office-other", "Desc.", "---\nname: office-layers\n---\n\n# Body");
            Assert.StartsWith("INVALID_ARGUMENT:", other.Error, StringComparison.Ordinal);
        }

        [Fact]
        public void Q9_skill_store_refuses_junctions_in_the_skill_folder_and_the_skills_root()
        {
            if (!OperatingSystem.IsWindows()) return;
            var external = Path.Combine(_root, "external");
            Directory.CreateDirectory(external);
            var decoy = Path.Combine(external, "SKILL.md");
            File.WriteAllText(decoy, "---\nname: linked-skill\ndescription: \"Decoy.\"\n---\n\n# Decoy\n", new UTF8Encoding(false));

            var skillsRoot = Path.Combine(_root, "skills");
            Directory.CreateDirectory(skillsRoot);
            var linkedSkill = Path.Combine(skillsRoot, "linked-skill");
            var linkedRoot = Path.Combine(_root, "skills-link");
            Junction(linkedSkill, external);
            Junction(linkedRoot, skillsRoot);
            try
            {
                Assert.Empty(UserSkillStore.ListAll());
                Assert.False(UserSkillStore.TryFind("linked-skill", out _));
                var save = UserSkillStore.Save("linked-skill", "Overwrite.", "# Body", overwrite: true);
                Assert.Equal(UserSkillStore.ReparsePointError, save.Error);
                Assert.Contains("Decoy", File.ReadAllText(decoy));
                Assert.Equal(UserSkillStore.ReparsePointError, UserSkillStore.Delete("linked-skill").Error);
                Assert.True(File.Exists(decoy));

                UserSkillStore.SkillsDirOverride = linkedRoot;
                Assert.Empty(UserSkillStore.ListAll());
                Assert.Equal(UserSkillStore.ReparsePointError, UserSkillStore.Save("fresh-skill", "Fresh.", "# Body").Error);
                Assert.False(Directory.Exists(Path.Combine(skillsRoot, "fresh-skill")));
            }
            finally
            {
                Directory.Delete(linkedRoot);
                Directory.Delete(linkedSkill);
            }
        }

        private static void Junction(string link, string target)
        {
            using var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
            });
            Assert.NotNull(process);
            Assert.True(process.WaitForExit(5000));
            Assert.Equal(0, process.ExitCode);
        }

        private static async Task<JObject> Call(McpClient client, string tool, Dictionary<string, object> arguments, CancellationToken ct)
        {
            var result = await client.CallToolAsync(tool, arguments, cancellationToken: ct);
            return JObject.Parse(((TextContentBlock)result.Content[0]).Text);
        }

        private static async Task WithClientAsync(DwgMcpConfig config, Func<McpClient, CancellationToken, Task> assertion)
        {
            ServerState.Config = config;
            var builder = Host.CreateApplicationBuilder();
            builder.Logging.ClearProviders();
            var c2s = new Pipe();
            var s2c = new Pipe();
            var mcp = builder.Services
                .AddMcpServer(Program.ConfigureMcpServerOptions)
                .WithStreamServerTransport(c2s.Reader.AsStream(), s2c.Writer.AsStream());
            Program.RegisterMcpSurface(mcp, ToolsetFilter.Resolve(config), config);

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            using var host = builder.Build();
            await host.StartAsync(cts.Token);
            try
            {
                await using var client = await McpClient.CreateAsync(
                    new StreamClientTransport(c2s.Writer.AsStream(), s2c.Reader.AsStream()),
                    new McpClientOptions { ClientInfo = new Implementation { Name = "dwg-user-skills-test", Version = "1.0" } },
                    cancellationToken: cts.Token);
                await assertion(client, cts.Token);
            }
            finally
            {
                await host.StopAsync(CancellationToken.None);
            }
        }
    }
#pragma warning restore MCPEXP005
}
