using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.IO.Pipelines;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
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
using ModelContextProtocol.Server;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Bimwright.Dwg.Tests
{
#pragma warning disable MCPEXP005
    [Collection("Script handlers")]
    public sealed class McpSkillsAndWorkflowProtocolTests : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "dwg-skills-" + Guid.NewGuid().ToString("N"));
        private readonly DwgMcpConfig _oldConfig = ServerState.Config;
        private readonly IReadOnlyList<Type> _oldEnabledTypes = ServerState.EnabledToolTypes;
        private readonly string _oldClientName = PluginClient.ClientName;
        private readonly string _oldDiagnostics = DiagnosticLog.LocalAppDataOverride;

        public McpSkillsAndWorkflowProtocolTests()
        {
            Directory.CreateDirectory(_root);
            DiagnosticLog.LocalAppDataOverride = _root;
        }

        public void Dispose()
        {
            DiagnosticLog.Flush(5000);
            DiagnosticLog.LocalAppDataOverride = _oldDiagnostics;
            PluginClient.ClientName = _oldClientName;
            ServerState.EnabledToolTypes = _oldEnabledTypes;
            ServerState.Config = _oldConfig;
            try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch { }
        }

        // SKILL-ROLES, SKILL-BUNDLED, SKILL-FROM-PROMPTS: Bundled MCP Skills expose all 3 workflows with
        // translate_text first, valid YAML frontmatter, and body matching WorkflowCatalog.
        [Fact]
        public async Task Skills_list_get_and_read_serve_bundled_workflows()
        {
            var cfg = new DwgMcpConfig { Toolsets = new List<string> { "all" } };
            await WithPipeClientAsync(cfg, async (client, ct) =>
            {
                var listed = await client.ListSkillsAsync(cancellationToken: ct);
                Assert.Equal(3, listed.Count);
                Assert.Equal("skill://dwg-translate-text/SKILL.md", listed[0].Uri);
                Assert.Equal(
                    new[]
                    {
                        "skill://dwg-translate-text/SKILL.md",
                        "skill://dwg-review-large-drawing/SKILL.md",
                        "skill://dwg-safe-edit/SKILL.md",
                    },
                    listed.Select(s => s.Uri).ToArray());

                var manifest = await client.GetSkillAsync("skill://dwg-safe-edit/SKILL.md", cancellationToken: ct);
                Assert.NotNull(manifest);
                Assert.Equal("dwg-safe-edit", manifest.Name);
                Assert.Contains("dwg_survey_change_impact", WorkflowCatalog.RenderSafeEdit(cfg));

                var read = await client.ReadSkillResourceAsync(listed[0], listed[0].Uri, cancellationToken: ct);
                var text = ((TextResourceContents)Assert.Single(read.Contents)).Text;
                Assert.StartsWith("---\nname: dwg-translate-text\n", text, StringComparison.Ordinal);
                Assert.Contains("dwg_get_selected_texts", text, StringComparison.Ordinal);
                Assert.Contains("dwg_translate_and_rewrite", text, StringComparison.Ordinal);
            });
        }

        // SKILL-WORKFLOW-TOOL: dwg_get_workflow lists all workflows, resolves aliases, returns INVALID_ARGUMENT
        // for unknown names, and respects --read-only and restricted --toolsets.
        [Fact]
        public async Task Workflow_tool_lists_resolves_aliases_and_rejects_unknown()
        {
            var cfg = new DwgMcpConfig { Toolsets = new List<string> { "all" } };
            await WithPipeClientAsync(cfg, async (client, ct) =>
            {
                var listRes = await client.CallToolAsync("dwg_get_workflow", new Dictionary<string, object>(), cancellationToken: ct);
                Assert.False(listRes.IsError == true);
                var listJson = JObject.Parse(((TextContentBlock)listRes.Content[0]).Text);
                Assert.True(listJson.Value<bool>("ok"));
                var workflows = (JArray)listJson["result"]["workflows"];
                Assert.Equal(3, workflows.Count);
                Assert.Equal("translate_text", workflows[0].Value<string>("id"));
                Assert.Equal("skill://dwg-translate-text/SKILL.md", workflows[0].Value<string>("skill_uri"));

                foreach (var alias in new[] { "safe_edit", "dwg-safe-edit", "skill://dwg-safe-edit/SKILL.md" })
                {
                    var res = await client.CallToolAsync("dwg_get_workflow", new Dictionary<string, object> { ["name"] = alias }, cancellationToken: ct);
                    Assert.False(res.IsError == true);
                    var json = JObject.Parse(((TextContentBlock)res.Content[0]).Text);
                    Assert.True(json.Value<bool>("ok"));
                    Assert.Equal("safe_edit", json["result"].Value<string>("id"));
                    Assert.Contains("dwg_survey_change_impact", json["result"].Value<string>("body"));
                }

                // Alias by prompt name works too.
                var byPrompt = await client.CallToolAsync("dwg_get_workflow", new Dictionary<string, object> { ["name"] = "dwg_review_large_drawing" }, cancellationToken: ct);
                Assert.False(byPrompt.IsError == true);
                Assert.Equal("review_large_drawing", JObject.Parse(((TextContentBlock)byPrompt.Content[0]).Text)["result"].Value<string>("id"));

                // Unknown workflow returns canonical INVALID_ARGUMENT.
                var unknown = await client.CallToolAsync("dwg_get_workflow", new Dictionary<string, object> { ["name"] = "no_such_workflow" }, cancellationToken: ct);
                var unknownJson = JObject.Parse(((TextContentBlock)unknown.Content[0]).Text);
                Assert.False(unknownJson.Value<bool>("ok"));
                Assert.StartsWith("INVALID_ARGUMENT:", unknownJson.Value<string>("error"), StringComparison.Ordinal);
            });
        }

        [Fact]
        public async Task Read_only_and_restricted_toolsets_adapt_workflows_and_skills()
        {
            var readOnlyTools = typeof(Program).Assembly.GetTypes()
                .Where(t => t.GetCustomAttribute<McpServerToolTypeAttribute>() != null)
                .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                .Select(m => m.GetCustomAttribute<McpServerToolAttribute>())
                .Where(a => a != null && a.ReadOnly)
                .Select(a => a.Name)
                .ToHashSet(StringComparer.Ordinal);

            var roConfig = new DwgMcpConfig { Toolsets = new List<string> { "all" }, ReadOnly = true };
            await WithPipeClientAsync(roConfig, async (client, ct) =>
            {
                var safeRes = await client.CallToolAsync("dwg_get_workflow", new Dictionary<string, object> { ["name"] = "safe_edit" }, cancellationToken: ct);
                var safeBody = JObject.Parse(((TextContentBlock)safeRes.Content[0]).Text)["result"].Value<string>("body");
                Assert.Contains("read-only", safeBody, StringComparison.OrdinalIgnoreCase);

                // Every dwg_* tool named in read-only safe_edit must be annotated ReadOnly = true.
                var namedTools = Regex.Matches(safeBody, @"\bdwg_[a-z_]+\b").Select(m => m.Value).Distinct().ToArray();
                Assert.NotEmpty(namedTools);
                Assert.All(namedTools, tool => Assert.Contains(tool, readOnlyTools));

                // review_large_drawing in read-only mode must omit image capture tools.
                var revRes = await client.CallToolAsync("dwg_get_workflow", new Dictionary<string, object> { ["name"] = "review_large_drawing" }, cancellationToken: ct);
                var revBody = JObject.Parse(((TextContentBlock)revRes.Content[0]).Text)["result"].Value<string>("body");
                Assert.DoesNotContain("dwg_capture_view_image", revBody, StringComparison.Ordinal);
                Assert.DoesNotContain("dwg_inspect_view_region", revBody, StringComparison.Ordinal);
            });

            // Restricted toolsets (--toolsets query,meta): translate_text & safe_edit report missing modify toolset.
            var narrowConfig = new DwgMcpConfig { Toolsets = new List<string> { "query", "meta" }, ReadOnly = false };
            await WithPipeClientAsync(narrowConfig, async (client, ct) =>
            {
                var listRes = await client.CallToolAsync("dwg_get_workflow", new Dictionary<string, object>(), cancellationToken: ct);
                var workflows = (JArray)JObject.Parse(((TextContentBlock)listRes.Content[0]).Text)["result"]["workflows"];
                var translate = Assert.Single(workflows, w => w.Value<string>("id") == "translate_text");
                var review = Assert.Single(workflows, w => w.Value<string>("id") == "review_large_drawing");
                Assert.False(translate.Value<bool>("available"));
                Assert.Contains("modify", translate["missing_toolsets"].Values<string>());
                Assert.True(review.Value<bool>("available"));

                var translateBody = JObject.Parse(((TextContentBlock)(await client.CallToolAsync(
                    "dwg_get_workflow", new Dictionary<string, object> { ["name"] = "translate_text" }, cancellationToken: ct)).Content[0]).Text)["result"].Value<string>("body");
                Assert.StartsWith("This prompt needs toolsets that are not enabled", translateBody, StringComparison.Ordinal);
            });
        }

        // SKILL-FROM-PROMPTS: DwgPrompts reuses WorkflowCatalog descriptions and rendered text without duplication.
        [Fact]
        public void Prompts_share_single_source_with_workflow_catalog()
        {
            var translateDesc = typeof(DwgPrompts).GetMethod(nameof(DwgPrompts.TranslateText)).GetCustomAttribute<DescriptionAttribute>()?.Description;
            var reviewDesc = typeof(DwgPrompts).GetMethod(nameof(DwgPrompts.ReviewLargeDrawing)).GetCustomAttribute<DescriptionAttribute>()?.Description;
            Assert.Equal(WorkflowCatalog.TranslateTextDescription, translateDesc);
            Assert.Equal(WorkflowCatalog.ReviewLargeDrawingDescription, reviewDesc);

            ServerState.Config = new DwgMcpConfig { Toolsets = new List<string> { "all" } };
            Assert.Equal(WorkflowCatalog.RenderTranslateText(ServerState.Config), DwgPrompts.TranslateText());
            Assert.Equal(WorkflowCatalog.RenderReviewLargeDrawing(ServerState.Config), DwgPrompts.ReviewLargeDrawing());

            // Verify every dwg_* tool named across all rendered workflows exists in the server assembly.
            var allTools = typeof(Program).Assembly.GetTypes()
                .Where(t => t.GetCustomAttribute<McpServerToolTypeAttribute>() != null)
                .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                .Select(m => m.GetCustomAttribute<McpServerToolAttribute>()?.Name)
                .Where(n => n != null)
                .ToHashSet(StringComparer.Ordinal);
            foreach (var def in WorkflowCatalog.All)
            {
                var body = WorkflowCatalog.RenderBody(def, ServerState.Config);
                foreach (Match m in Regex.Matches(body, @"\bdwg_[a-z_]+\b"))
                    Assert.Contains(m.Value, allTools);
            }
        }

        private static async Task WithPipeClientAsync(DwgMcpConfig cfg, Func<McpClient, CancellationToken, Task> assertion)
        {
            ServerState.Config = cfg;
            var builder = Host.CreateApplicationBuilder();
            builder.Logging.ClearProviders();

            var c2s = new Pipe();
            var s2c = new Pipe();
            var mcp = builder.Services
                .AddMcpServer(Program.ConfigureMcpServerOptions)
                .WithStreamServerTransport(c2s.Reader.AsStream(), s2c.Writer.AsStream());
            Program.RegisterMcpSurface(mcp, ToolsetFilter.Resolve(cfg), cfg);

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            using var host = builder.Build();
            await host.StartAsync(cts.Token);
            try
            {
                await using var client = await McpClient.CreateAsync(
                    new StreamClientTransport(c2s.Writer.AsStream(), s2c.Reader.AsStream()),
                    new McpClientOptions
                    {
                        ClientInfo = new Implementation { Name = "dwg-skills-test", Version = "1.0" },
                    },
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
