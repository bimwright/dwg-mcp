using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipelines;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Bimwright.Dwg.Plugin;
using Bimwright.Dwg.Server;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Client;
using ModelContextProtocol.Extensions.Skills;
using ModelContextProtocol.Extensions.Tasks;
using ModelContextProtocol.Protocol;
using Xunit;

namespace Bimwright.Dwg.Tests
{
#pragma warning disable MCPEXP005
    [Collection("Script handlers")]
    public sealed class McpFeatureLoggingTests : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "dwg-feature-log-" + Guid.NewGuid().ToString("N"));
        private readonly DwgMcpConfig _oldConfig = ServerState.Config;
        private readonly IReadOnlyList<Type> _oldEnabledTypes = ServerState.EnabledToolTypes;
        private readonly PluginClient _oldClient = ToolGateway.Client;
        private readonly Func<string, object, Task<McpResponse>> _oldSendOverride = ToolGateway.SendOverride;
        private readonly string _oldClientName = PluginClient.ClientName;
        private readonly string _oldDiagnostics = DiagnosticLog.LocalAppDataOverride;

        public McpFeatureLoggingTests()
        {
            Directory.CreateDirectory(_root);
            DiagnosticLog.LocalAppDataOverride = _root;
        }

        public void Dispose()
        {
            DiagnosticLog.Flush(5000);
            DiagnosticLog.LocalAppDataOverride = _oldDiagnostics;
            PluginClient.ClientName = _oldClientName;
            ToolGateway.SendOverride = _oldSendOverride;
            ToolGateway.Client = _oldClient;
            ServerState.EnabledToolTypes = _oldEnabledTypes;
            ServerState.Config = _oldConfig;
            try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch { }
        }

        private string LogFilePath => Path.Combine(_root, "Bimwright", "dwg-mcp", "dwg-mcp.log");

        [Fact]
        public void Token_and_task_id_formatters_sanitize_controls_secrets_and_invalid_keys()
        {
            Assert.Equal("(unknown)", McpFeatureLogging.FormatToken(null));
            Assert.Equal("(unknown)", McpFeatureLogging.FormatToken("   "));
            Assert.Equal("claude_code_v2", McpFeatureLogging.FormatToken("  claude\ncode\tv2  "));
            Assert.Equal("Bearer_<secret>", McpFeatureLogging.FormatToken("Bearer eyJhbGciOiJIUzI1NiJ9"));
            Assert.Equal("api_key=<secret>", McpFeatureLogging.FormatToken("api_key=supersecret123"));
            Assert.Equal(64, McpFeatureLogging.FormatToken(new string('x', 100)).Length);

            Assert.Equal("abc123_op-1", McpFeatureLogging.FormatTaskId("abc123_op-1"));
            Assert.Equal("(unknown)", McpFeatureLogging.FormatTaskId("SECRET WITH SPACES"));
            Assert.Equal("(unknown)", McpFeatureLogging.FormatTaskId("bad/path"));

            Assert.True(McpFeatureLogging.IsJuly2026OrLater("2026-07-28"));
            Assert.True(McpFeatureLogging.IsJuly2026OrLater("2026-12-01"));
            Assert.False(McpFeatureLogging.IsJuly2026OrLater("2025-11-25"));
            Assert.False(McpFeatureLogging.IsJuly2026OrLater("(unknown)"));
        }

        // SKILL-PROMPT-LOG & Layer 1 adoption logging: deduplicated session capabilities, prompts/get (no arg values),
        // skills/list+get+read, dwg_get_workflow, and task eligibility/lifecycle across 2026-07-28 and 2025-11-25.
        [Fact]
        public async Task Modern_and_legacy_sessions_log_capabilities_prompts_skills_workflows_and_tasks()
        {
            var cfg = new DwgMcpConfig { Toolsets = new List<string> { "all" }, EnableCallLog = false };
            ToolGateway.SendOverride = (cmd, _) => Task.FromResult(new McpResponse
            {
                Id = Guid.NewGuid().ToString("N"),
                Ok = true,
                Result = new Newtonsoft.Json.Linq.JObject
                {
                    ["profile_version"] = 1,
                    ["section"] = "summary",
                    ["snapshot"] = "snap-1",
                    ["scope"] = new Newtonsoft.Json.Linq.JObject { ["requested_space"] = "all" },
                    ["totals"] = new Newtonsoft.Json.Linq.JObject { ["entities"] = 5 },
                    ["summary"] = new Newtonsoft.Json.Linq.JObject { ["types"] = new Newtonsoft.Json.Linq.JArray(), ["layers"] = new Newtonsoft.Json.Linq.JArray(), ["spaces"] = new Newtonsoft.Json.Linq.JArray() },
                    ["next_calls"] = new Newtonsoft.Json.Linq.JArray()
                }
            });

            // Modern 2026-07-28 client advertising tasks, skills, and elicitation.
            await WithPipeClientAsync(cfg, new McpClientOptions
            {
                ClientInfo = new Implementation { Name = "claude-code", Version = "2.1.331" },
                Capabilities = new ClientCapabilities
                {
                    Elicitation = new ElicitationCapability { Form = new FormElicitationCapability() },
                    Extensions = new Dictionary<string, object>
                    {
                        [McpFeatureLogging.TasksExtensionId] = new JsonObject(),
                        [McpFeatureLogging.SkillsExtensionId] = new JsonObject(),
                    }
                }
            }, async (client, ct) =>
            {
                // Repeated tools/list must emit exactly one [McpSession] line.
                await client.ListToolsAsync(cancellationToken: ct);
                await client.ListToolsAsync(cancellationToken: ct);

                // Prompt get must log allowlisted name and NEVER log prompt argument secret.
                await client.GetPromptAsync("dwg_translate_text", new Dictionary<string, object>
                {
                    ["target_language"] = "PROMPT_ARG_SECRET_SENTINEL"
                }, cancellationToken: ct);

                // Skills list, get, read.
                var skills = await client.ListSkillsAsync(cancellationToken: ct);
                await client.GetSkillAsync("skill://dwg-translate-text/SKILL.md", cancellationToken: ct);
                await client.ReadSkillResourceAsync(skills[0], skills[0].Uri, cancellationToken: ct);

                // Workflow fallback tool (list, valid, unknown).
                await client.CallToolAsync("dwg_get_workflow", new Dictionary<string, object>(), cancellationToken: ct);
                await client.CallToolAsync("dwg_get_workflow", new Dictionary<string, object> { ["name"] = "safe_edit" }, cancellationToken: ct);
                await client.CallToolAsync("dwg_get_workflow", new Dictionary<string, object> { ["name"] = "UNKNOWN_WF_SECRET" }, cancellationToken: ct);

                // Task-eligible tool invoked as MCP Task.
                var task = await client.CallToolAsTaskAsync(
                    new CallToolRequestParams { Name = "dwg_get_drawing_profile", Arguments = new Dictionary<string, JsonElement>() },
                    ct);
                Assert.True(task.IsTask);
                var deadline = DateTime.UtcNow.AddSeconds(10);
                while (DateTime.UtcNow < deadline)
                {
                    var status = await client.GetTaskAsync(task.TaskCreated.TaskId, cancellationToken: ct);
                    if (status is CompletedTaskResult or FailedTaskResult) break;
                    await Task.Delay(25, ct);
                }
            });

            // Legacy 2025-11-25 client calling an eligible tool synchronously.
            await WithPipeClientAsync(cfg, new McpClientOptions
            {
                ClientInfo = new Implementation { Name = "legacy-client", Version = "1.0" },
                ProtocolVersion = "2025-11-25",
            }, async (client, ct) =>
            {
                await client.CallToolAsync("dwg_get_drawing_profile", new Dictionary<string, object>(), cancellationToken: ct);
            });

            Assert.True(DiagnosticLog.Flush(5000));
            var log = File.ReadAllText(LogFilePath);

            var claudeSessionLines = log.Split('\n')
                .Where(l => l.Contains("[McpSession]", StringComparison.Ordinal) && l.Contains("client=claude-code", StringComparison.Ordinal))
                .ToArray();
            Assert.Single(claudeSessionLines);
            Assert.Contains("session/capabilities transport=stdio protocol=2026-07-28 client=claude-code tasks=1 skills=1 elicitation=1", claudeSessionLines[0]);

            Assert.Contains("[McpSession] session/capabilities transport=stdio protocol=2025-11-25 client=legacy-client tasks=0 skills=0 elicitation=0", log);
            Assert.Contains("[Prompts] prompts/get name=dwg_translate_text", log);
            Assert.DoesNotContain("PROMPT_ARG_SECRET_SENTINEL", log);
            Assert.Contains("[Skills] skills/list count=3", log);
            Assert.Contains("[Skills] skills/get uri=skill://dwg-translate-text/SKILL.md", log);
            Assert.Contains("[Skills] skills/read uri=skill://dwg-translate-text/SKILL.md", log);
            Assert.Contains("[Workflows] tools/dwg_get_workflow name=(list)", log);
            Assert.Contains("[Workflows] tools/dwg_get_workflow name=safe_edit", log);
            Assert.Contains("[Workflows] tools/dwg_get_workflow name=(unknown)", log);
            Assert.DoesNotContain("UNKNOWN_WF_SECRET", log);
            Assert.Contains("[Tasks] tasks/eligible tool=dwg_get_drawing_profile mode=task protocol=2026-07-28 client=claude-code", log);
            Assert.Contains("[Tasks] tasks/eligible tool=dwg_get_drawing_profile mode=sync protocol=2025-11-25 client=legacy-client", log);
            Assert.Contains("[Tasks] tasks/create task=", log);
            Assert.Contains("[Tasks] tasks/complete task=", log);
            Assert.Empty(Directory.GetFiles(_root, "*.jsonl", SearchOption.AllDirectories));
        }

        [Fact]
        public async Task Task_store_logs_all_cancel_stages_and_redacts_invalid_task_ids()
        {
            var store = new DwgTaskStore();

            var pre = await store.CreateTaskAsync();
            DwgTaskContext.Current = null;
            Assert.True(await store.SetCancelledAsync(pre.TaskId));

            var post = await store.CreateTaskAsync();
            DwgTaskContext.Current = null;
            Assert.True(store.TryMarkDispatched(post.TaskId, "export_dxf", CancellationToken.None));
            Assert.False(await store.SetCancelledAsync(post.TaskId));
            var err = JsonSerializer.SerializeToElement(new CallToolResult
            {
                IsError = true,
                Content = new List<ContentBlock> { new TextContentBlock { Text = "{\"ok\":false}" } }
            }, ModelContextProtocol.McpJsonUtilities.DefaultOptions);
            await store.SetCompletedAsync(post.TaskId, err);
            Assert.False(await store.SetCancelledAsync(post.TaskId)); // terminal

            Assert.Null(await store.GetTaskAsync("SECRET SENTINEL ID"));
            Assert.False(await store.SetCancelledAsync("SECRET SENTINEL ID"));

            Assert.True(DiagnosticLog.Flush(5000));
            var log = File.ReadAllText(LogFilePath);
            Assert.DoesNotContain("SECRET SENTINEL ID", log);
            Assert.Contains($"[Tasks] tasks/cancel task={pre.TaskId} stage=pre_dispatch", log);
            Assert.Contains($"[Tasks] tasks/dispatch task={post.TaskId} tool=export_dxf readonly=0", log);
            Assert.Contains($"[Tasks] tasks/cancel task={post.TaskId} stage=post_dispatch", log);
            Assert.Contains($"[Tasks] tasks/complete task={post.TaskId} is_error=1 after_cancel=1", log);
            Assert.Contains($"[Tasks] tasks/cancel task={post.TaskId} stage=terminal", log);
            Assert.Contains("[Tasks] tasks/get task=(unknown) status=missing source=missing", log);
            Assert.Contains("[Tasks] tasks/cancel task=(unknown) stage=missing", log);
        }

        private static async Task WithPipeClientAsync(
            DwgMcpConfig cfg,
            McpClientOptions options,
            Func<McpClient, CancellationToken, Task> assertion)
        {
            ServerState.Config = cfg;
            var builder = Host.CreateApplicationBuilder();
            builder.Logging.ClearProviders();

            var c2s = new Pipe();
            var s2c = new Pipe();
            var mcp = builder.Services
                .AddMcpServer(Program.ConfigureMcpServerOptions)
                .WithStreamServerTransport(c2s.Reader.AsStream(), s2c.Writer.AsStream());
            Program.RegisterMcpSurface(mcp, ToolsetFilter.Resolve(cfg), cfg, new DwgTaskStore(pollIntervalMs: 25));

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            using var host = builder.Build();
            await host.StartAsync(cts.Token);
            try
            {
                await using var client = await McpClient.CreateAsync(
                    new StreamClientTransport(c2s.Writer.AsStream(), s2c.Reader.AsStream()),
                    options,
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
