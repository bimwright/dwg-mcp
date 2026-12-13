using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipelines;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Bimwright.Dwg.Plugin;
using Bimwright.Dwg.Server;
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
    [Collection("Script handlers")]
    public sealed class McpTasksProtocolTests : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "dwg-tasks-" + Guid.NewGuid().ToString("N"));
        private readonly DwgMcpConfig _oldConfig = ServerState.Config;
        private readonly IReadOnlyList<Type> _oldEnabledTypes = ServerState.EnabledToolTypes;
        private readonly PluginClient _oldClient = ToolGateway.Client;
        private readonly Func<string, object, Task<McpResponse>> _oldSendOverride = ToolGateway.SendOverride;
        private readonly string _oldClientName = PluginClient.ClientName;
        private readonly string _oldDiagnostics = DiagnosticLog.LocalAppDataOverride;

        public McpTasksProtocolTests()
        {
            Directory.CreateDirectory(_root);
            DiagnosticLog.LocalAppDataOverride = _root;
            ToolGateway.SendOverride = null;
        }

        public void Dispose()
        {
            DiagnosticLog.Flush(5000);
            DiagnosticLog.LocalAppDataOverride = _oldDiagnostics;
            OutputArtifactStore.RootOverride = null;
            PluginClient.ClientName = _oldClientName;
            ToolGateway.SendOverride = _oldSendOverride;
            ToolGateway.Client = _oldClient;
            ServerState.EnabledToolTypes = _oldEnabledTypes;
            ServerState.Config = _oldConfig;
            try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch { }
        }

        // TASK-OPT-IN, TASK-ON-OPERATION: All 7 designated long-run tools execute as MCP Tasks when a 2026-07-28
        // client opts in via io.modelcontextprotocol/tasks (with envelope.id == taskId), and execute synchronously
        // when the caller omits task opt-in or negotiates legacy 2025-11-25.
        [Theory]
        [InlineData("dwg_get_drawing_profile", "get_drawing_profile")]
        [InlineData("dwg_cluster_bands", "cluster_bands")]
        [InlineData("dwg_translate_and_rewrite", "translate_and_rewrite")]
        [InlineData("dwg_collapse_and_rewrite", "collapse_and_rewrite")]
        [InlineData("dwg_open_drawing", "open_drawing")]
        [InlineData("dwg_export_dxf", "export_dxf")]
        [InlineData("dwg_batch_execute", "batch_execute")]
        public async Task Designated_tools_opt_in_to_tasks_and_keep_sync_fallback(string toolName, string expectedWireCommand)
        {
            var startUtc = new DateTime(2026, 11, 27, 10, 0, 0, DateTimeKind.Utc);
            using var host = new FakeAcadWireHost((req, reply) => reply(BuildWireReply(req, startUtc)));

            var store = new DwgTaskStore(pollIntervalMs: 25);

            // 1. 2026-07-28 client opting into tasks gets a task whose request envelope id matches taskId.
            await WithPipeClientAsync(host.Port, startUtc, store, protocolVersion: null, async (client, ct) =>
            {
                Assert.Equal("2026-07-28", client.NegotiatedProtocolVersion);
                var raw = await client.CallToolAsTaskAsync(
                    new CallToolRequestParams { Name = toolName, Arguments = SampleArgs(toolName) },
                    ct);
                Assert.True(raw.IsTask);
                Assert.NotNull(raw.TaskCreated);
                var taskId = raw.TaskCreated.TaskId;

                var completed = await WaitForCompletionAsync(client, taskId, ct);
                var callResult = System.Text.Json.JsonSerializer.Deserialize<CallToolResult>(
                    completed.Result.GetRawText(), ModelContextProtocol.McpJsonUtilities.DefaultOptions);
                Assert.NotNull(callResult);
                Assert.False(callResult.IsError == true, ((TextContentBlock)callResult.Content[0]).Text);

                var envelope = Assert.Single(host.Requests, r => r.Value<string>("cmd") == expectedWireCommand);
                Assert.Equal(taskId, envelope.Value<string>("id"));
            });

            // 2. Same 2026-07-28 client calling without tasks opt-in receives synchronous result.
            await WithPipeClientAsync(host.Port, startUtc, store, protocolVersion: null, async (client, ct) =>
            {
                var sync = await client.CallToolAsync(toolName, SampleObjectArgs(toolName), cancellationToken: ct);
                Assert.False(sync.IsError == true, ((TextContentBlock)sync.Content[0]).Text);
            });

            // 3. Legacy 2025-11-25 client stays synchronous.
            await WithPipeClientAsync(host.Port, startUtc, store, protocolVersion: "2025-11-25", async (client, ct) =>
            {
                Assert.Equal("2025-11-25", client.NegotiatedProtocolVersion);
                var legacy = await client.CallToolAsync(toolName, SampleObjectArgs(toolName), cancellationToken: ct);
                Assert.False(legacy.IsError == true, ((TextContentBlock)legacy.Content[0]).Text);
            });
        }

        // TASK-OPT-IN: Tools outside the 7 designated tools remain strictly synchronous even with CallToolAsTaskAsync.
        [Theory]
        [InlineData("dwg_get_current_target")]
        [InlineData("dwg_get_drawing_info")]
        [InlineData("dwg_get_workflow")]
        public async Task Non_task_tools_stay_synchronous_even_with_task_opt_in(string toolName)
        {
            var startUtc = new DateTime(2026, 11, 27, 10, 0, 0, DateTimeKind.Utc);
            using var host = new FakeAcadWireHost((req, reply) => reply(BuildWireReply(req, startUtc)));

            var store = new DwgTaskStore(pollIntervalMs: 25);
            await WithPipeClientAsync(host.Port, startUtc, store, protocolVersion: null, async (client, ct) =>
            {
                var raw = await client.CallToolAsTaskAsync(
                    new CallToolRequestParams { Name = toolName, Arguments = new Dictionary<string, JsonElement>() },
                    ct);
                Assert.False(raw.IsTask);
                Assert.NotNull(raw.Result);
                Assert.False(raw.Result.IsError == true);
            });
        }

        // TASK-TIMING: Default store advertises >= 1h TTL (3,600,000 ms) and 10,000 ms poll interval over the wire.
        [Fact]
        public async Task Default_task_store_advertises_recommended_ttl_and_poll_interval()
        {
            var startUtc = new DateTime(2026, 11, 27, 10, 0, 0, DateTimeKind.Utc);
            using var host = new FakeAcadWireHost((req, reply) => reply(BuildWireReply(req, startUtc)));

            await WithPipeClientAsync(host.Port, startUtc, store: null, protocolVersion: null, async (client, ct) =>
            {
                var raw = await client.CallToolAsTaskAsync(
                    new CallToolRequestParams { Name = "dwg_export_dxf", Arguments = SampleArgs("dwg_export_dxf") },
                    ct);
                Assert.True(raw.IsTask);
                Assert.Equal(TimeSpan.FromHours(1), raw.TaskCreated.TimeToLive);
                Assert.Equal(10_000L, raw.TaskCreated.PollIntervalMs);
                await WaitForCompletionAsync(client, raw.TaskCreated.TaskId, ct);
            });
        }

        // TASK-CANCEL-HONEST (pre-dispatch, level F, FC-BUSY-04): cancelling before wire write transitions cleanly
        // to Cancelled and writes zero bytes of export_dxf to AutoCAD.
        [Fact]
        public async Task Pre_dispatch_cancel_marks_cancelled_and_writes_nothing_to_autocad()
        {
            var startUtc = new DateTime(2026, 11, 27, 10, 0, 0, DateTimeKind.Utc);
            var enteredPreWrite = new ManualResetEventSlim(false);
            var releasePreWrite = new ManualResetEventSlim(false);
            using var host = new FakeAcadWireHost((req, reply) => reply(BuildWireReply(req, startUtc)));

            var store = new DwgTaskStore(pollIntervalMs: 25);
            await WithPipeClientAsync(host.Port, startUtc, store, protocolVersion: null, async (client, ct) =>
            {
                var raw = await client.CallToolAsTaskAsync(
                    new CallToolRequestParams { Name = "dwg_export_dxf", Arguments = SampleArgs("dwg_export_dxf") },
                    ct);
                Assert.True(raw.IsTask);
                var taskId = raw.TaskCreated.TaskId;

                Assert.True(await Task.Run(() => enteredPreWrite.Wait(TimeSpan.FromSeconds(5)), ct));
                await client.CancelTaskAsync(taskId, cancellationToken: ct);
                releasePreWrite.Set();

                var after = await client.GetTaskAsync(taskId, cancellationToken: ct);
                var cancelled = Assert.IsType<CancelledTaskResult>(after);
                Assert.Contains("before dispatch", cancelled.StatusMessage, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(host.Requests, r => r.Value<string>("cmd") == "export_dxf");
            }, configureClient: pc => pc.BeforeWriteForTests = () =>
            {
                enteredPreWrite.Set();
                releasePreWrite.Wait(TimeSpan.FromSeconds(5));
            });
        }

        // TASK-CANCEL-HONEST (post-dispatch, level F, FC-BUSY-04): once written to the wire, tasks/cancel
        // does NOT sever the connection or claim Cancelled; the task stays Working with an honest warning
        // until AutoCAD's real reply arrives, then completes with the real outcome and post-cancel warning.
        [Fact]
        public async Task Post_dispatch_cancel_over_fake_wire_keeps_working_until_final_reply()
        {
            var startUtc = new DateTime(2026, 11, 27, 10, 0, 0, DateTimeKind.Utc);
            var requestReceived = new TaskCompletionSource<(JObject Req, Action<JObject> Reply)>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var host = new FakeAcadWireHost((req, reply) =>
            {
                if (req.Value<string>("cmd") == "export_dxf")
                    requestReceived.TrySetResult((req, reply));
                else
                    reply(BuildWireReply(req, startUtc));
            });

            var store = new DwgTaskStore(pollIntervalMs: 25);
            await WithPipeClientAsync(host.Port, startUtc, store, protocolVersion: null, async (client, ct) =>
            {
                var raw = await client.CallToolAsTaskAsync(
                    new CallToolRequestParams { Name = "dwg_export_dxf", Arguments = SampleArgs("dwg_export_dxf") },
                    ct);
                Assert.True(raw.IsTask);
                var taskId = raw.TaskCreated.TaskId;

                var (req, reply) = await requestReceived.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                Assert.Equal(taskId, req.Value<string>("id"));

                await client.CancelTaskAsync(taskId, cancellationToken: ct);

                var during = await client.GetTaskAsync(taskId, cancellationToken: ct);
                var working = Assert.IsType<WorkingTaskResult>(during);
                Assert.Contains("cannot abort", working.StatusMessage, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("dwg_health", working.StatusMessage, StringComparison.Ordinal);

                // AutoCAD now finishes and returns the real result over the still-open wire connection.
                reply(new JObject
                {
                    ["id"] = req["id"],
                    ["ok"] = true,
                    ["result"] = new JObject { ["ok"] = true, ["output_path"] = Path.Combine(_root, "out.dxf") }
                });

                var completed = await WaitForCompletionAsync(client, taskId, ct);
                Assert.Contains("after cancellation was requested", completed.StatusMessage, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("out.dxf", completed.Result.GetRawText(), StringComparison.OrdinalIgnoreCase);
            });
        }

        // BW-ARGS-001 with MCP Tasks: a task-augmented call with an unknown argument still meets the argument
        // guard (SDK 2.4.x creates the task first and runs the call-tool filters inside it), ends as an
        // INVALID_ARGUMENT error, and never reaches AutoCAD.
        [Fact]
        public async Task Task_call_with_unknown_argument_is_rejected_and_never_reaches_autocad()
        {
            var startUtc = new DateTime(2026, 11, 27, 10, 0, 0, DateTimeKind.Utc);
            using var host = new FakeAcadWireHost((req, reply) => reply(BuildWireReply(req, startUtc)));

            var store = new DwgTaskStore(pollIntervalMs: 25);
            await WithPipeClientAsync(host.Port, startUtc, store, protocolVersion: null, async (client, ct) =>
            {
                var args = SampleArgs("dwg_export_dxf");
                args["unexpected_flag"] = System.Text.Json.JsonSerializer.SerializeToElement(true);
                var raw = await client.CallToolAsTaskAsync(
                    new CallToolRequestParams { Name = "dwg_export_dxf", Arguments = args },
                    ct);
                var result = raw.IsTask
                    ? System.Text.Json.JsonSerializer.Deserialize<CallToolResult>(
                        (await WaitForCompletionAsync(client, raw.TaskCreated.TaskId, ct)).Result.GetRawText(),
                        ModelContextProtocol.McpJsonUtilities.DefaultOptions)
                    : raw.Result;
                Assert.True(result.IsError == true);
                Assert.Contains("INVALID_ARGUMENT", ((TextContentBlock)result.Content[0]).Text, StringComparison.Ordinal);
                Assert.DoesNotContain(host.Requests, r => r.Value<string>("cmd") == "export_dxf");
            });
        }

        // FC-RSP-04 with MCP Tasks: a task result over the response budget is compacted to an output artifact
        // exactly like the synchronous result, so tasks/result never returns more than the budget.
        [Fact]
        public async Task Task_result_over_the_response_budget_is_compacted_like_a_synchronous_result()
        {
            const int budget = 4096;
            var startUtc = new DateTime(2026, 11, 27, 10, 0, 0, DateTimeKind.Utc);
            using var host = new FakeAcadWireHost((req, reply) =>
            {
                if (req.Value<string>("cmd") == "export_dxf")
                    reply(new JObject
                    {
                        ["id"] = req["id"],
                        ["ok"] = true,
                        ["result"] = new JObject { ["ok"] = true, ["output_path"] = Path.Combine(_root, "out.dxf"), ["detail"] = new string('x', 20_000) }
                    });
                else
                    reply(BuildWireReply(req, startUtc));
            });
            OutputArtifactStore.RootOverride = Path.Combine(_root, "artifacts");

            var store = new DwgTaskStore(pollIntervalMs: 25);
            await WithPipeClientAsync(host.Port, startUtc, store, protocolVersion: null, async (client, ct) =>
            {
                var sync = await client.CallToolAsync("dwg_export_dxf", SampleObjectArgs("dwg_export_dxf"), cancellationToken: ct);
                Assert.Contains("\"compacted\"", ((TextContentBlock)sync.Content[0]).Text, StringComparison.Ordinal);

                var raw = await client.CallToolAsTaskAsync(
                    new CallToolRequestParams { Name = "dwg_export_dxf", Arguments = SampleArgs("dwg_export_dxf") },
                    ct);
                Assert.True(raw.IsTask);
                var completed = await WaitForCompletionAsync(client, raw.TaskCreated.TaskId, ct);
                var callResult = System.Text.Json.JsonSerializer.Deserialize<CallToolResult>(
                    completed.Result.GetRawText(), ModelContextProtocol.McpJsonUtilities.DefaultOptions);
                Assert.Contains("\"compacted\"", ((TextContentBlock)callResult.Content[0]).Text, StringComparison.Ordinal);
                Assert.True(ResponseBudget.Measure(callResult) <= budget, $"Task result is {ResponseBudget.Measure(callResult)} bytes");
            }, configureConfig: cfg => cfg.ResponseBudgetBytes = budget);
        }

        // FC-RSP-01/04 with MCP Tasks and the default configuration: a text write result one byte under, at and one byte
        // over each threshold is delivered the same way synchronously and as a task. The padding is calibrated per mode to
        // the exact bytes the response budget measures. No task-capable tool returns an image, and the two task-capable
        // reads (profile, bands) fit their own pages of at most 64 KiB, so this path is a write.
        [Theory]
        [InlineData(64 * 1024)]
        [InlineData(256 * 1024)]
        [InlineData(1024 * 1024)]
        public async Task Text_write_result_around_each_default_threshold_is_delivered_the_same_way_synchronously_and_as_a_task(int threshold)
        {
            var startUtc = new DateTime(2026, 11, 27, 10, 0, 0, DateTimeKind.Utc);
            var padding = 0;
            using var host = new FakeAcadWireHost((req, reply) =>
            {
                if (req.Value<string>("cmd") == "export_dxf")
                    reply(new JObject
                    {
                        ["id"] = req["id"],
                        ["ok"] = true,
                        ["result"] = new JObject { ["ok"] = true, ["output_path"] = Path.Combine(_root, "out.dxf"), ["detail"] = new string('x', Volatile.Read(ref padding)) }
                    });
                else
                    reply(BuildWireReply(req, startUtc));
            });
            OutputArtifactStore.RootOverride = Path.Combine(_root, "artifacts");

            var store = new DwgTaskStore(pollIntervalMs: 25);
            await WithPipeClientAsync(host.Port, startUtc, store, protocolVersion: null, async (client, ct) =>
            {
                foreach (var asTask in new[] { false, true })
                {
                    async Task<CallToolResult> Call()
                    {
                        if (!asTask) return await client.CallToolAsync("dwg_export_dxf", SampleObjectArgs("dwg_export_dxf"), cancellationToken: ct);
                        var raw = await client.CallToolAsTaskAsync(
                            new CallToolRequestParams { Name = "dwg_export_dxf", Arguments = SampleArgs("dwg_export_dxf") }, ct);
                        Assert.True(raw.IsTask);
                        var completed = await WaitForCompletionAsync(client, raw.TaskCreated.TaskId, ct);
                        return System.Text.Json.JsonSerializer.Deserialize<CallToolResult>(
                            completed.Result.GetRawText(), ModelContextProtocol.McpJsonUtilities.DefaultOptions);
                    }

                    // Below 64 KiB the result is delivered as is, so its size is the measured size for this padding.
                    Volatile.Write(ref padding, 1000);
                    var calibration = BudgetedBytes(await Call());
                    foreach (var offset in new[] { -1, 0, 1 })
                    {
                        var size = threshold + offset;
                        Volatile.Write(ref padding, 1000 + size - calibration);
                        var result = await Call();
                        var mode = (asTask ? "task" : "sync") + " " + size;
                        var body = JObject.Parse(((TextContentBlock)result.Content[0]).Text);
                        var warning = result.Meta?["bimwright/dwg-mcp/response_budget"];
                        Assert.False(result.IsError == true, mode);
                        var expected = threshold switch
                        {
                            64 * 1024 => offset < 0 ? "plain" : "warning",
                            256 * 1024 => offset < 0 ? "warning" : "strong_warning",
                            _ => offset > 0 ? "over_budget" : "plain"
                        };
                        if (expected == "over_budget")
                        {
                            Assert.True(BudgetedBytes(result) <= 1024 * 1024, mode);
                            Assert.Equal(size, body["_response_budget"].Value<int>("original_bytes"));
                            Assert.True(body.Value<bool>("ok"), mode);
                            Assert.Null(body["_response_budget"]["code"]);
                            Assert.Contains("Do not replay", body["_response_budget"].Value<string>("guidance"));
                            Assert.True(body["output_artifact"].Value<bool>("complete"), mode);
                        }
                        else if (expected == "plain")
                        {
                            Assert.Equal(size, BudgetedBytes(result));
                            Assert.Null(warning);
                            Assert.Null(body["_response_budget"]);
                        }
                        else
                        {
                            Assert.Equal(expected, warning?["level"]?.GetValue<string>());
                            Assert.Equal(size, warning["original_bytes"].GetValue<int>());
                        }
                    }
                }
            });
        }

        // TASK-TIMING: deterministic clock verifies SweepExpired never evicts Working tasks, measures terminal
        // TTL from completion (LastUpdatedAt), and distinguishes error completions from clean completions.
        [Fact]
        public async Task Ttl_never_evicts_working_tasks_and_measures_expiry_from_completion()
        {
            var now = new DateTimeOffset(2026, 11, 27, 10, 0, 0, TimeSpan.Zero);
            var store = new DwgTaskStore(timeToLive: TimeSpan.FromHours(1), pollIntervalMs: 10_000, utcNow: () => now);

            var created = await store.CreateTaskAsync();
            DwgTaskContext.Current = null;
            Assert.True(store.TryMarkDispatched(created.TaskId, "export_dxf", CancellationToken.None));

            // 90 minutes later while still Working: SweepExpired must NOT evict it.
            now = now.AddMinutes(90);
            store.SweepExpired(now);
            var stillWorking = await store.GetTaskAsync(created.TaskId);
            Assert.NotNull(stillWorking);
            Assert.Equal(McpTaskStatus.Working, stillWorking.Status);

            // Complete with error result at T+90m.
            var errResult = System.Text.Json.JsonSerializer.SerializeToElement(new CallToolResult
            {
                IsError = false,
                Content = new List<ContentBlock> { new TextContentBlock { Text = "{\"ok\":false,\"error\":\"DXF_FAILED\"}" } }
            }, ModelContextProtocol.McpJsonUtilities.DefaultOptions);
            await store.SetCompletedAsync(created.TaskId, errResult);

            // 59 minutes after completion (T+149m): still retained and marked Completed with error.
            now = now.AddMinutes(59);
            store.SweepExpired(now);
            var retained = await store.GetTaskAsync(created.TaskId);
            Assert.NotNull(retained);
            Assert.Equal(McpTaskStatus.Completed, retained.Status);
            Assert.Contains("Completed with error", retained.StatusMessage, StringComparison.Ordinal);

            // 61 minutes after completion (T+151m): now expired and evicted.
            now = now.AddMinutes(2);
            store.SweepExpired(now);
            Assert.Null(await store.GetTaskAsync(created.TaskId));
        }

        private JObject BuildWireReply(JObject req, DateTime startUtc)
        {
            var cmd = req.Value<string>("cmd");
            if (cmd == "health")
            {
                return new JObject
                {
                    ["id"] = req["id"],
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
                            ["process_start_utc"] = startUtc,
                            ["document_id"] = "doc-1",
                            ["document_title"] = "Drawing1.dwg",
                        }
                    }
                };
            }
            if (cmd == "get_drawing_profile")
            {
                return new JObject
                {
                    ["id"] = req["id"],
                    ["ok"] = true,
                    ["result"] = new JObject
                    {
                        ["profile_version"] = 1,
                        ["section"] = "summary",
                        ["snapshot"] = "snap-1",
                        ["scope"] = new JObject { ["requested_space"] = "all" },
                        ["totals"] = new JObject { ["entities"] = 10 },
                        ["summary"] = new JObject { ["types"] = new JArray(), ["layers"] = new JArray(), ["spaces"] = new JArray() },
                        ["next_calls"] = new JArray()
                    }
                };
            }
            if (cmd == "cluster_bands")
            {
                return new JObject
                {
                    ["id"] = req["id"],
                    ["ok"] = true,
                    ["result"] = new JObject
                    {
                        ["band_page_version"] = 1,
                        ["bands"] = new JArray(),
                        ["band_count"] = 0,
                        ["entity_count"] = 0,
                        ["coverage"] = new JObject { ["complete"] = true, ["extents_unavailable"] = 0 }
                    }
                };
            }
            return new JObject
            {
                ["id"] = req["id"],
                ["ok"] = true,
                ["result"] = new JObject { ["ok"] = true, ["cmd"] = cmd }
            };
        }

        // The bytes the response budget measured on the server: the SDK adds resultType and _meta serverInfo to the
        // result after the call-tool filters, and the budget warning itself is not part of the measured result.
        private static int BudgetedBytes(CallToolResult result)
        {
            var node = System.Text.Json.JsonSerializer.SerializeToNode(result, ModelContextProtocol.McpJsonUtilities.DefaultOptions).AsObject();
            node.Remove("resultType");
            if (node["_meta"] is System.Text.Json.Nodes.JsonObject meta)
            {
                meta.Remove("io.modelcontextprotocol/serverInfo");
                meta.Remove("bimwright/dwg-mcp/response_budget");
                if (meta.Count == 0) node.Remove("_meta");
            }
            return Encoding.UTF8.GetByteCount(node.ToJsonString(ModelContextProtocol.McpJsonUtilities.DefaultOptions));
        }

        private Dictionary<string, object> SampleObjectArgs(string toolName) => toolName switch
        {
            "dwg_get_drawing_profile" => new Dictionary<string, object> { ["section"] = "summary", ["space"] = "all" },
            "dwg_cluster_bands" => new Dictionary<string, object> { ["axis"] = "x", ["gap"] = 0.0 },
            "dwg_translate_and_rewrite" => new Dictionary<string, object> { ["translations"] = "[{\"id\":0,\"new_text\":\"Test\"}]" },
            "dwg_collapse_and_rewrite" => new Dictionary<string, object> { ["clusters"] = "{\"clusters\":[]}" },
            "dwg_open_drawing" => new Dictionary<string, object> { ["path"] = Path.Combine(_root, "sample.dwg") },
            "dwg_export_dxf" => new Dictionary<string, object> { ["output_path"] = Path.Combine(_root, "out.dxf") },
            "dwg_batch_execute" => new Dictionary<string, object> { ["commands"] = "[{\"cmd\":\"get_drawing_info\",\"params\":{}}]" },
            _ => throw new ArgumentOutOfRangeException(nameof(toolName)),
        };

        private Dictionary<string, JsonElement> SampleArgs(string toolName)
            => SampleObjectArgs(toolName).ToDictionary(
                kvp => kvp.Key,
                kvp => System.Text.Json.JsonSerializer.SerializeToElement(kvp.Value));

        private static async Task<CompletedTaskResult> WaitForCompletionAsync(McpClient client, string taskId, CancellationToken ct)
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < deadline)
            {
                var status = await client.GetTaskAsync(taskId, cancellationToken: ct);
                if (status is CompletedTaskResult completed)
                    return completed;
                if (status is FailedTaskResult failed)
                    throw new InvalidOperationException($"Task failed unexpectedly: {failed.StatusMessage}");
                await Task.Delay(25, ct);
            }
            throw new TimeoutException($"Task '{taskId}' did not complete in time.");
        }

        private async Task WithPipeClientAsync(
            int port,
            DateTime startUtc,
            DwgTaskStore store,
            string protocolVersion,
            Func<McpClient, CancellationToken, Task> assertion,
            Action<PluginClient> configureClient = null,
            Action<DwgMcpConfig> configureConfig = null)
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
                Token = "test-token-" + Guid.NewGuid().ToString("N"),
                Pid = Environment.ProcessId,
                ProcessStartUtc = startUtc,
                TargetId = "acad-2024-" + Environment.ProcessId,
            };

            var cfg = new DwgMcpConfig
            {
                Toolsets = new List<string> { "all" },
                EnableCallLog = false,
            };
            configureConfig?.Invoke(cfg);
            ServerState.Config = cfg;

            var pluginClient = new PluginClient(() => discovery, _ => discovery, _ => startUtc);
            await pluginClient.SwitchTargetAsync("pid:" + Environment.ProcessId, verify: true);
            configureClient?.Invoke(pluginClient);
            ToolGateway.Client = pluginClient;

            var builder = Host.CreateEmptyApplicationBuilder(null);
            builder.Logging.ClearProviders();

            var c2s = new Pipe();
            var s2c = new Pipe();
            var mcp = builder.Services
                .AddMcpServer(Program.ConfigureMcpServerOptions)
                .WithStreamServerTransport(c2s.Reader.AsStream(), s2c.Writer.AsStream());
            Program.RegisterMcpSurface(mcp, ToolsetFilter.Resolve(cfg), cfg, store);

            // Exceed PluginClient's 30 s request timeout so a genuine wire hang surfaces as the server's timeout error.
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            using var host = builder.Build();
            await host.StartAsync(cts.Token);
            try
            {
                var options = new McpClientOptions
                {
                    ClientInfo = new Implementation { Name = "claude-code", Version = "2.1.331" },
                    ProtocolVersion = protocolVersion,
                };
                await using var client = await McpClient.CreateAsync(
                    new StreamClientTransport(c2s.Writer.AsStream(), s2c.Reader.AsStream()),
                    options,
                    cancellationToken: cts.Token);
                await assertion(client, cts.Token);
            }
            finally
            {
                await host.StopAsync(TimeSpan.FromSeconds(5));
            }
        }

        private sealed class FakeAcadWireHost : IDisposable
        {
            private readonly TcpListener _listener = new TcpListener(IPAddress.Loopback, 0);
            private readonly CancellationTokenSource _cts = new CancellationTokenSource();
            private readonly CancellationToken _token;
            private readonly object _gate = new object();
            private readonly HashSet<TcpClient> _clients = new HashSet<TcpClient>();
            private readonly List<Thread> _workerThreads = new List<Thread>();
            private readonly Action<JObject, Action<JObject>> _onRequest;
            private readonly Thread _acceptThread;
            private volatile bool _disposed;
            public int Port { get; }
            public ConcurrentQueue<JObject> Requests { get; } = new ConcurrentQueue<JObject>();

            public FakeAcadWireHost(Action<JObject, Action<JObject>> onRequest)
            {
                _onRequest = onRequest;
                _token = _cts.Token;
                _listener.Start();
                Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
                _acceptThread = new Thread(AcceptLoop)
                {
                    IsBackground = true,
                    Name = "FakeAcadWireHost.Accept"
                };
                _acceptThread.Start();
            }

            private bool IsListenerOpen()
            {
                try { return !_disposed && _listener.Server != null && _listener.Server.IsBound; }
                catch (ObjectDisposedException) { return false; }
            }

            private void AcceptLoop()
            {
                while (!_token.IsCancellationRequested)
                {
                    TcpClient client;
                    try
                    {
                        client = _listener.AcceptTcpClient();
                    }
                    catch (ObjectDisposedException)
                    {
                        break;
                    }
                    catch (InvalidOperationException)
                    {
                        break;
                    }
                    catch (Exception)
                    {
                        if (_token.IsCancellationRequested || !IsListenerOpen())
                            break;
                        continue;
                    }

                    lock (_gate)
                    {
                        if (_disposed || _token.IsCancellationRequested)
                        {
                            try { client.Dispose(); } catch { }
                            break;
                        }
                        _clients.Add(client);
                        var worker = new Thread(() => HandleClient(client))
                        {
                            IsBackground = true,
                            Name = "FakeAcadWireHost.Conn"
                        };
                        _workerThreads.Add(worker);
                        worker.Start();
                    }
                }
            }

            private void HandleClient(TcpClient client)
            {
                try
                {
                    using (client)
                    using (var stream = client.GetStream())
                    using (var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true))
                    using (var writer = new StreamWriter(stream, new UTF8Encoding(false), bufferSize: 4096, leaveOpen: true) { AutoFlush = true })
                    {
                        var line = reader.ReadLine();
                        if (string.IsNullOrWhiteSpace(line)) return;
                        var req = JObject.Parse(line);
                        Requests.Enqueue(req);

                        JObject response = null;
                        var repliedOnce = 0;
                        using var replied = new ManualResetEventSlim(false);
                        _onRequest(req, resp =>
                        {
                            if (Interlocked.Exchange(ref repliedOnce, 1) == 0)
                            {
                                response = resp;
                                try { replied.Set(); }
                                catch (ObjectDisposedException) { }
                            }
                        });

                        try { replied.Wait(_token); }
                        catch (OperationCanceledException) { return; }

                        if (response == null) return;
                        writer.WriteLine(response.ToString(Formatting.None));
                    }
                }
                catch (Exception)
                {
                    // Expected on shutdown/disconnect; socket disposal signals the client.
                }
                finally
                {
                    lock (_gate)
                    {
                        _clients.Remove(client);
                        _workerThreads.Remove(Thread.CurrentThread);
                    }
                }
            }

            public void Dispose()
            {
                TcpClient[] clients;
                Thread[] workers;
                lock (_gate)
                {
                    if (_disposed) return;
                    _disposed = true;
                    clients = _clients.ToArray();
                    workers = _workerThreads.ToArray();
                }

                try { _cts.Cancel(); } catch { }
                try { _listener.Stop(); } catch { }

                foreach (var client in clients)
                {
                    try { client.Close(); } catch { }
                    try { client.Dispose(); } catch { }
                }

                var deadline = DateTime.UtcNow.AddSeconds(5);
                JoinBounded(_acceptThread, deadline);
                foreach (var worker in workers)
                    JoinBounded(worker, deadline);

                _cts.Dispose();
            }

            private static void JoinBounded(Thread thread, DateTime deadline)
            {
                if (thread == null || thread == Thread.CurrentThread) return;
                var remaining = deadline - DateTime.UtcNow;
                if (remaining > TimeSpan.Zero)
                {
                    try { thread.Join(remaining); } catch { }
                }
            }
        }
    }
}
