using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipelines;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Bimwright.Dwg.Plugin;
using Bimwright.Dwg.Server;
using Bimwright.Dwg.Server.Bake;
using Bimwright.Dwg.Server.Tools;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Client;
using ModelContextProtocol.Extensions.Tasks;
using ModelContextProtocol.Protocol;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Bimwright.Dwg.Tests
{
    /// <summary>
    /// FC-ERR-03 / FC-BUSY-01..03 / FC-DOC-05: every coded refusal or failure reaches the MCP client with
    /// isError=true, through the real server surface (Program.RegisterMcpSurface), PluginClient and a fake
    /// AutoCAD plugin on loopback TCP, in synchronous calls and MCP Tasks final results alike. FC-BUSY-04: a refusal
    /// that says the write was not started gets no change-history receipt; a lost connection stays outcome_unknown.
    /// </summary>
    [Collection("Script handlers")]
    public sealed class CodedFailureIsErrorProtocolTests : IDisposable
    {
        // Literal plugin replies (not production constants), so the wire contract is pinned independently.
        private const string HostBusyReply =
            "HOST_BUSY: AutoCAD is busy (a modal dialog, an active command or a long operation is in progress); " +
            "the command was not started and will not run later (formerly ACAD_BUSY). Retry when AutoCAD is idle.";
        private const string LegacyBusyReply =
            "ACAD_BUSY: AutoCAD main thread is busy (a modal dialog, an active command or a long operation is in progress); " +
            "command was not started. Retry when AutoCAD is idle.";
        private const string QueueFullReply =
            "QUEUE_FULL: AutoCAD request queue is full (16 pending); command was not started. Retry after earlier requests finish.";

        private static readonly DateTime StartUtc = new DateTime(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc);

        private readonly string _root = Path.Combine(Path.GetTempPath(), "dwg-iserror-" + Guid.NewGuid().ToString("N"));
        private readonly DwgMcpConfig _oldConfig = ServerState.Config;
        private readonly IReadOnlyList<Type> _oldEnabledTypes = ServerState.EnabledToolTypes;
        private readonly PluginClient _oldClient = ToolGateway.Client;
        private readonly Func<string, object, Task<McpResponse>> _oldSendOverride = ToolGateway.SendOverride;
        private readonly BakePaths _oldBakePaths = ToolBakerTools.PathsOverride;
        private readonly string _oldClientName = PluginClient.ClientName;
        private readonly string _oldDiagnostics = DiagnosticLog.LocalAppDataOverride;

        public CodedFailureIsErrorProtocolTests()
        {
            Directory.CreateDirectory(_root);
            DiagnosticLog.LocalAppDataOverride = _root;
            ToolBakerTools.PathsOverride = new BakePaths(_root);
            ToolGateway.SendOverride = null;
        }

        public void Dispose()
        {
            DiagnosticLog.Flush(5000);
            DiagnosticLog.LocalAppDataOverride = _oldDiagnostics;
            ToolBakerTools.PathsOverride = _oldBakePaths;
            PluginClient.ClientName = _oldClientName;
            ToolGateway.SendOverride = _oldSendOverride;
            ToolGateway.Client = _oldClient;
            ServerState.EnabledToolTypes = _oldEnabledTypes;
            ServerState.Config = _oldConfig;
            try { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); } catch { }
            try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch { }
        }

        // FC-ERR-03 completeness: every tool in tools/list (writable and read-only surfaces) is called over MCP while
        // AutoCAD refuses every command with HOST_BUSY. Each tool gets only its required arguments, with placeholder
        // values, so both the plugin-failure path and the tool's own input refusals meet the central rule: a result
        // whose top-level JSON has ok:false always carries isError=true, and a call that AutoCAD refused never reads
        // as a success.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task FC_ERR_03_every_registered_tool_marks_a_top_level_ok_false_result_as_isError(bool readOnly)
        {
            var commands = new ConcurrentQueue<string>();
            using var host = new FakePluginServer(line => Reply(line, commands, _ => HostBusyReply));

            await WithMcpClientAsync(host.Port, store: null, cfg => cfg.ReadOnly = readOnly, async (client, ct) =>
            {
                var tools = await client.ListToolsAsync(cancellationToken: ct);
                Assert.Equal(
                    Program.ResolveActiveToolNames(ServerState.Config).OrderBy(n => n, StringComparer.Ordinal),
                    tools.Select(t => t.Name).OrderBy(n => n, StringComparer.Ordinal));

                var okFalseWithoutIsError = new List<string>();
                var refusedButNotError = new List<string>();
                var okFalse = 0;
                foreach (var tool in tools)
                {
                    var before = commands.Count;
                    var result = await client.CallToolAsync(tool.Name, RequiredArguments(tool.ProtocolTool.InputSchema), cancellationToken: ct);
                    var text = (result.Content?.OfType<TextContentBlock>().FirstOrDefault())?.Text;
                    var body = TryParseObject(text);
                    if (body?["ok"]?.Type == JTokenType.Boolean && !body.Value<bool>("ok"))
                    {
                        okFalse++;
                        if (result.IsError != true) okFalseWithoutIsError.Add(tool.Name + " -> " + Shorten(text));
                    }
                    // A command AutoCAD answered with HOST_BUSY must reach the agent as an error.
                    if (commands.Skip(before).Any() && result.IsError != true)
                        refusedButNotError.Add(tool.Name + " -> " + Shorten(text));
                }

                Assert.True(okFalseWithoutIsError.Count == 0,
                    "Top-level ok:false without isError=true: " + string.Join(" | ", okFalseWithoutIsError));
                Assert.True(refusedButNotError.Count == 0,
                    "HOST_BUSY from AutoCAD without isError=true: " + string.Join(" | ", refusedButNotError));
                Assert.True(okFalse > tools.Count / 2, $"Only {okFalse} of {tools.Count} tools returned ok:false; the sweep lost its coverage.");
            });
        }

        // FC-BUSY-01..03 / FC-ERR-03: HOST_BUSY from the plugin is a not-started refusal with isError=true, in
        // synchronous calls and MCP Tasks. An older plugin's ACAD_BUSY reaches the agent as HOST_BUSY, still names
        // the former code and says the command was not started.
        [Theory]
        [InlineData(false, false)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public async Task FC_BUSY_FC_ERR_03_host_busy_is_isError_and_not_started_in_sync_and_task_calls(bool legacyPlugin, bool asTask)
        {
            var commands = new ConcurrentQueue<string>();
            var busy = legacyPlugin ? LegacyBusyReply : HostBusyReply;
            using var host = new FakePluginServer(line => Reply(line, commands, cmd => cmd == "export_dxf" ? busy : null));

            var store = new DwgTaskStore(pollIntervalMs: 25);
            await WithMcpClientAsync(host.Port, store, configure: null, async (client, ct) =>
            {
                var args = new Dictionary<string, object> { ["output_path"] = Path.Combine(_root, "out.dxf") };
                var (reply, status) = await CallAsync(client, "dwg_export_dxf", args, asTask, ct);

                Assert.True(reply.IsError == true);
                if (asTask) Assert.StartsWith("Completed with error", status, StringComparison.Ordinal);
                var body = Body(reply);
                Assert.False(body.Value<bool>("ok"));
                var error = body.Value<string>("error");
                Assert.StartsWith("HOST_BUSY:", error, StringComparison.Ordinal);
                Assert.Contains("not started", error, StringComparison.Ordinal);
                Assert.Contains("ACAD_BUSY", error, StringComparison.Ordinal);
                if (legacyPlugin) Assert.Contains("AutoCAD main thread is busy", error, StringComparison.Ordinal);
                Assert.Null(body["_report"]);
                Assert.Contains("export_dxf", commands);
            });
        }

        // FC-ERR-03: QUEUE_FULL (host admission refused, not started) keeps its name and sets isError=true.
        [Fact]
        public async Task FC_ERR_03_queue_full_from_the_plugin_is_isError() =>
            await AssertPluginRefusalIsErrorAsync(QueueFullReply, "QUEUE_FULL:");

        // FC-DOC-05 / FC-ERR-03: the plugin's guard refuses a write after the active drawing changed; isError=true.
        [Fact]
        public async Task FC_DOC_05_FC_ERR_03_document_changed_from_the_plugin_is_isError() =>
            await AssertPluginRefusalIsErrorAsync(
                "DOCUMENT_CHANGED: the active drawing changed; command was not started. Inspect and verify the intended drawing again.",
                "DOCUMENT_CHANGED:");

        // FC-ERR-03: an older or newer counterpart that cannot verify target/document guards; isError=true.
        [Fact]
        public async Task FC_ERR_03_pairing_required_from_the_plugin_is_isError() =>
            await AssertPluginRefusalIsErrorAsync(
                "PAIRING_REQUIRED: update gateway and plugin together, then call dwg_switch_target to verify the instance and drawing.",
                "PAIRING_REQUIRED:");

        // FC-TGT / FC-ERR-03: TARGET_* refusals from the plugin's target guard set isError=true.
        [Theory]
        [InlineData("TARGET_CHANGED: process identity differs; command was not started. Select the intended PID again.", "TARGET_CHANGED:")]
        [InlineData("TARGET_UNCONFIRMED: call dwg_switch_target with the intended PID before writes.", "TARGET_UNCONFIRMED:")]
        public async Task FC_ERR_03_target_refusals_from_the_plugin_are_isError(string pluginError, string prefix) =>
            await AssertPluginRefusalIsErrorAsync(pluginError, prefix);

        // FC-ERR-03: INVALID_ARGUMENT from a tool's own validation (never sent to AutoCAD) and from the plugin.
        [Fact]
        public async Task FC_ERR_03_invalid_argument_is_isError_from_the_gateway_and_from_the_plugin()
        {
            var commands = new ConcurrentQueue<string>();
            using var host = new FakePluginServer(line => Reply(line, commands,
                cmd => cmd == "create_line" ? "INVALID_ARGUMENT: start must be a 3D point. Nothing was changed." : null));

            await WithMcpClientAsync(host.Port, store: null, configure: null, async (client, ct) =>
            {
                var local = await client.CallToolAsync("dwg_get_workflow",
                    new Dictionary<string, object> { ["name"] = "no_such_workflow" }, cancellationToken: ct);
                Assert.True(local.IsError == true);
                Assert.StartsWith("INVALID_ARGUMENT:", Body(local).Value<string>("error"), StringComparison.Ordinal);

                var plugin = await client.CallToolAsync("dwg_create_line", LineArgs(), cancellationToken: ct);
                Assert.True(plugin.IsError == true);
                Assert.StartsWith("INVALID_ARGUMENT:", Body(plugin).Value<string>("error"), StringComparison.Ordinal);
                Assert.Contains("create_line", commands);
            });
        }

        // FC-BUSY-04: with change history on, a write the plugin refused before it started changed nothing, so its
        // result carries no _history receipt, like a refusal the gateway makes before sending. The old code recorded
        // these refusals as outcome_unknown.
        [Theory]
        [InlineData(HostBusyReply, "HOST_BUSY:")]
        [InlineData(LegacyBusyReply, "HOST_BUSY:")]
        [InlineData(QueueFullReply, "QUEUE_FULL:")]
        [InlineData("DOCUMENT_CHANGED: the active drawing changed; command was not started. Inspect and verify the intended drawing again.", "DOCUMENT_CHANGED:")]
        [InlineData("TARGET_CHANGED: process identity differs; command was not started. Select the intended PID again.", "TARGET_CHANGED:")]
        public async Task FC_BUSY_04_a_write_refused_before_it_started_gets_no_history_receipt(string pluginError, string expectedPrefix)
        {
            var commands = new ConcurrentQueue<string>();
            using var host = new FakePluginServer(line => Reply(line, commands, cmd => cmd == "create_line" ? pluginError : null));

            await WithMcpClientAsync(host.Port, store: null, cfg => cfg.EnableChangeHistory = true, async (client, ct) =>
            {
                var reply = await client.CallToolAsync("dwg_create_line", LineArgs(), cancellationToken: ct);
                Assert.True(reply.IsError == true);
                var body = Body(reply);
                Assert.False(body.Value<bool>("ok"));
                Assert.StartsWith(expectedPrefix, body.Value<string>("error"), StringComparison.Ordinal);
                Assert.Null(body["_history"]);
                Assert.Contains("create_line", commands);
            });
        }

        // FC-BUSY-04: a write that reached the plugin and then lost its connection may have run, so with change history
        // on its result still carries a receipt that says outcome_unknown.
        [Fact]
        public async Task FC_BUSY_04_a_write_whose_connection_closed_after_it_was_sent_stays_outcome_unknown()
        {
            var commands = new ConcurrentQueue<string>();
            using var host = new FakePluginServer(line =>
            {
                var reply = Reply(line, commands, _ => null);
                if (JObject.Parse(line).Value<string>("cmd") == "create_line")
                    throw new IOException("connection lost after the command was received");
                return reply;
            });

            await WithMcpClientAsync(host.Port, store: null, cfg => cfg.EnableChangeHistory = true, async (client, ct) =>
            {
                var reply = await client.CallToolAsync("dwg_create_line", LineArgs(), cancellationToken: ct);
                Assert.True(reply.IsError == true);
                var body = Body(reply);
                Assert.Equal("plugin closed connection", body.Value<string>("error"));
                Assert.Equal("outcome_unknown", body["_history"]?.Value<string>("status"));
                Assert.Equal("none", body["_history"]?.Value<string>("coverage"));
                Assert.Contains("create_line", commands);
            });
        }

        private async Task AssertPluginRefusalIsErrorAsync(string pluginError, string expectedPrefix)
        {
            var commands = new ConcurrentQueue<string>();
            using var host = new FakePluginServer(line => Reply(line, commands, cmd => cmd == "create_line" ? pluginError : null));

            await WithMcpClientAsync(host.Port, store: null, configure: null, async (client, ct) =>
            {
                var reply = await client.CallToolAsync("dwg_create_line", LineArgs(), cancellationToken: ct);
                Assert.True(reply.IsError == true);
                var body = Body(reply);
                Assert.False(body.Value<bool>("ok"));
                Assert.StartsWith(expectedPrefix, body.Value<string>("error"), StringComparison.Ordinal);
                Assert.Null(body["_report"]);
                Assert.Contains("create_line", commands);
            });
        }

        private static Dictionary<string, object> LineArgs() => new Dictionary<string, object>
        {
            ["start"] = "{\"x\":0,\"y\":0,\"z\":0}", ["end"] = "{\"x\":10,\"y\":0,\"z\":0}"
        };

        /// <summary>
        /// Fake AutoCAD plugin: health and the tool catalog succeed with a verified target; every other command
        /// is answered by <paramref name="refusal"/> (ok:false) or, when it returns null, with a plain success.
        /// </summary>
        private static string Reply(string line, ConcurrentQueue<string> commands, Func<string, string> refusal)
        {
            var request = JObject.Parse(line);
            var cmd = request.Value<string>("cmd");
            JObject reply;
            if (cmd == "health")
            {
                reply = new JObject
                {
                    ["id"] = request["id"],
                    ["ok"] = true,
                    ["result"] = new JObject
                    {
                        ["ok"] = true,
                        ["atomic_batch_version"] = BatchContract.AtomicVersion,
                        ["batch_contract_version"] = BatchContract.ContractVersion,
                        ["target"] = new JObject
                        {
                            ["protocol"] = 1,
                            ["pid"] = Environment.ProcessId,
                            ["process_start_utc"] = StartUtc,
                            ["document_id"] = "doc-1",
                            ["document_title"] = "Drawing1.dwg",
                        }
                    }
                };
            }
            else if (cmd == "set_tool_catalog")
            {
                reply = new JObject { ["id"] = request["id"], ["ok"] = true, ["result"] = new JObject { ["ok"] = true } };
            }
            else
            {
                commands.Enqueue(cmd);
                var error = refusal(cmd);
                reply = error != null
                    ? new JObject { ["id"] = request["id"], ["ok"] = false, ["result"] = null, ["error"] = error }
                    : new JObject { ["id"] = request["id"], ["ok"] = true, ["result"] = new JObject { ["ok"] = true, ["cmd"] = cmd } };
            }
            return reply.ToString(Formatting.None);
        }

        private static Dictionary<string, object> RequiredArguments(JsonElement schema)
        {
            var args = new Dictionary<string, object>();
            if (schema.ValueKind != JsonValueKind.Object || !schema.TryGetProperty("required", out var required)
                || !schema.TryGetProperty("properties", out var properties))
                return args;
            foreach (var name in required.EnumerateArray().Select(e => e.GetString()))
                args[name] = Placeholder(properties.GetProperty(name));
            return args;
        }

        private static object Placeholder(JsonElement property)
        {
            if (property.TryGetProperty("enum", out var values) && values.GetArrayLength() > 0)
                return values[0].Clone();
            return SchemaType(property) switch
            {
                "integer" => 1,
                "number" => 1.0,
                "boolean" => false,
                "object" => new Dictionary<string, object>(),
                "array" => property.TryGetProperty("items", out var items) && SchemaType(items) is "integer" or "number"
                    ? new object[] { 1 }
                    : new object[] { "x" },
                _ => "x",
            };
        }

        private static string SchemaType(JsonElement property)
        {
            if (!property.TryGetProperty("type", out var type)) return "string";
            if (type.ValueKind == JsonValueKind.String) return type.GetString();
            if (type.ValueKind == JsonValueKind.Array)
                return type.EnumerateArray().Select(t => t.GetString()).FirstOrDefault(t => t != "null") ?? "string";
            return "string";
        }

        private static JObject TryParseObject(string text)
        {
            if (string.IsNullOrWhiteSpace(text) || text.TrimStart()[0] != '{') return null;
            try { return JObject.Parse(text); }
            catch (Newtonsoft.Json.JsonException) { return null; }
        }

        private static string Shorten(string text)
            => text == null ? "<no text>" : text.Length <= 160 ? text : text.Substring(0, 160) + "...";

        private static JObject Body(CallToolResult result)
            => JObject.Parse(((TextContentBlock)result.Content[0]).Text);

        private static async Task<(CallToolResult Reply, string StatusMessage)> CallAsync(
            McpClient client, string tool, Dictionary<string, object> args, bool asTask, CancellationToken ct)
        {
            if (!asTask)
                return (await client.CallToolAsync(tool, args, cancellationToken: ct), null);

            var taskArgs = args.ToDictionary(a => a.Key, a => System.Text.Json.JsonSerializer.SerializeToElement(a.Value));
            var raw = await client.CallToolAsTaskAsync(new CallToolRequestParams { Name = tool, Arguments = taskArgs }, ct);
            Assert.True(raw.IsTask);
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < deadline)
            {
                var status = await client.GetTaskAsync(raw.TaskCreated.TaskId, cancellationToken: ct);
                if (status is CompletedTaskResult completed)
                    return (System.Text.Json.JsonSerializer.Deserialize<CallToolResult>(
                        completed.Result.GetRawText(), ModelContextProtocol.McpJsonUtilities.DefaultOptions), completed.StatusMessage);
                if (status is FailedTaskResult failed)
                    throw new InvalidOperationException($"Task failed unexpectedly: {failed.StatusMessage}");
                await Task.Delay(25, ct);
            }
            throw new TimeoutException($"Task '{raw.TaskCreated.TaskId}' did not complete in time.");
        }

        private static async Task WithMcpClientAsync(int port, DwgTaskStore store, Action<DwgMcpConfig> configure,
            Func<McpClient, CancellationToken, Task> assertion)
        {
            var discovery = new DiscoveryInfo
            {
                SchemaVersion = 2,
                AcadYear = 2024,
                Target = "2024",
                Version = "2024",
                Transport = "tcp",
                Host = "127.0.0.1",
                Port = port,
                Token = "iserror-token-" + Guid.NewGuid().ToString("N"),
                Pid = Environment.ProcessId,
                ProcessStartUtc = StartUtc,
                TargetId = "acad-2024-" + Environment.ProcessId,
            };

            var cfg = new DwgMcpConfig { Toolsets = new List<string> { "all" }, EnableCallLog = false };
            configure?.Invoke(cfg);
            ServerState.Config = cfg;

            var pluginClient = new PluginClient(() => discovery, _ => discovery, _ => StartUtc);
            await pluginClient.SwitchTargetAsync("pid:" + Environment.ProcessId, verify: true);
            ToolGateway.Client = pluginClient;

            var builder = Host.CreateEmptyApplicationBuilder(null);
            builder.Logging.ClearProviders();
            var c2s = new Pipe();
            var s2c = new Pipe();
            var mcp = builder.Services
                .AddMcpServer(Program.ConfigureMcpServerOptions)
                .WithStreamServerTransport(c2s.Reader.AsStream(), s2c.Writer.AsStream());
            Program.RegisterMcpSurface(mcp, ToolsetFilter.Resolve(cfg), cfg, store);

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
            using var app = builder.Build();
            await app.StartAsync(cts.Token);
            try
            {
                var options = new McpClientOptions { ClientInfo = new Implementation { Name = "claude-code", Version = "2.1.331" } };
                await using var client = await McpClient.CreateAsync(
                    new StreamClientTransport(c2s.Writer.AsStream(), s2c.Reader.AsStream()), options, cancellationToken: cts.Token);
                await assertion(client, cts.Token);
            }
            finally
            {
                await app.StopAsync(TimeSpan.FromSeconds(5));
            }
        }
    }
}
