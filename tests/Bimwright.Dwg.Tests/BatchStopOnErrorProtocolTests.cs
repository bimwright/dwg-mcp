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
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Bimwright.Dwg.Plugin;
using Bimwright.Dwg.Plugin.Handlers;
using Bimwright.Dwg.Plugin.ToolBaker;
using Bimwright.Dwg.Plugin.Views.Toast;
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
    /// D12 / FC-B-04 / FC-ERR-02 / FC-ERR-03: end-to-end MCP protocol tests for dwg_batch_execute
    /// and baked macros over the real server surface, PluginClient, CommandDispatcher, BatchExecutor,
    /// ResponseBudget, AgentReportReminder, and MCP Tasks.
    /// </summary>
    [Collection("Script handlers")]
    public sealed class BatchStopOnErrorProtocolTests : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "dwg-batch-d12-" + Guid.NewGuid().ToString("N"));
        private readonly DwgMcpConfig _oldConfig = ServerState.Config;
        private readonly IReadOnlyList<Type> _oldEnabledTypes = ServerState.EnabledToolTypes;
        private readonly PluginClient _oldClient = ToolGateway.Client;
        private readonly Func<string, object, Task<McpResponse>> _oldSendOverride = ToolGateway.SendOverride;
        private readonly BakePaths _oldBakePaths = ToolBakerTools.PathsOverride;
        private readonly string _oldClientName = PluginClient.ClientName;
        private readonly string _oldDiagnostics = DiagnosticLog.LocalAppDataOverride;

        public BatchStopOnErrorProtocolTests()
        {
            Directory.CreateDirectory(_root);
            DiagnosticLog.LocalAppDataOverride = _root;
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

        [Fact]
        public async Task D12_FC_B_04_FC_ERR_02_FC_ERR_03_sync_failed_batches_stop_by_default_continue_when_requested_and_rollback_when_atomic()
        {
            var startUtc = new DateTime(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc);
            var token = "batch-token-" + Guid.NewGuid().ToString("N");
            var executed = new List<string>();
            var failCircle = true;
            var txAborts = 0;
            var txCommits = 0;

            using var host = new DispatcherWireHost(token, startUtc,
                executeStep: (cmd, _) =>
                {
                    executed.Add(cmd);
                    if (failCircle && cmd == "create_circle")
                        return CommandResult.Fail("radius must be positive");
                    return CommandResult.Success(new { handle = "H_" + cmd });
                },
                beginTx: () => new CountingTx(() => txCommits++, () => txAborts++));

            await WithMcpClientAsync(host.Port, token, startUtc, store: null, async (client, ct) =>
            {
                const string threeSteps =
                    "[{\"cmd\":\"create_line\",\"params\":{}},{\"cmd\":\"create_circle\",\"params\":{}},{\"cmd\":\"create_point\",\"params\":{}}]";

                // 1. Default (atomic=false, continue_on_error=false): stops at step 1, step 2 skipped, ok:false, isError:true.
                executed.Clear();
                var defaultReply = await client.CallToolAsync("dwg_batch_execute",
                    new Dictionary<string, object> { ["commands"] = threeSteps }, cancellationToken: ct);
                Assert.True(defaultReply.IsError == true);
                Assert.Equal(new[] { "create_line", "create_circle" }, executed);
                var defaultBody = Body(defaultReply);
                Assert.False(defaultBody.Value<bool>("ok"));
                Assert.StartsWith("BATCH_STEP_FAILED:", defaultBody.Value<string>("error"), StringComparison.Ordinal);
                Assert.Contains("step 1 ('create_circle')", defaultBody.Value<string>("error"), StringComparison.Ordinal);
                Assert.Contains("1 step did not run", defaultBody.Value<string>("error"), StringComparison.Ordinal);
                Assert.False(defaultBody["result"].Value<bool>("transactional"));
                Assert.True(defaultBody["result"].Value<bool>("partial_failure"));
                Assert.Equal(3, ((JArray)defaultBody["result"]["results"]).Count);
                Assert.Equal("succeeded", defaultBody["result"]["results"][0].Value<string>("outcome"));
                Assert.Equal("failed", defaultBody["result"]["results"][1].Value<string>("outcome"));
                var skipped = defaultBody["result"]["results"][2];
                Assert.Equal("skipped", skipped.Value<string>("outcome"));
                Assert.False(skipped.Value<bool>("ok"));
                Assert.False(skipped.Value<bool>("command_ok"));
                Assert.False(skipped.Value<bool>("mutation_applied"));
                Assert.Equal(JTokenType.Null, skipped["result"].Type);
                Assert.Contains("earlier step failed", skipped.Value<string>("error"), StringComparison.OrdinalIgnoreCase);
                // FC-B-04 (e): step 0 wrote a line, so the agent report reminder stays attached.
                Assert.False(string.IsNullOrEmpty(defaultBody.Value<string>("_report")));

                // 2. Opt-in continue_on_error=true: all 3 steps run, outer ok:false, isError:true.
                executed.Clear();
                var continueReply = await client.CallToolAsync("dwg_batch_execute",
                    new Dictionary<string, object> { ["commands"] = threeSteps, ["continue_on_error"] = true }, cancellationToken: ct);
                Assert.True(continueReply.IsError == true);
                Assert.Equal(new[] { "create_line", "create_circle", "create_point" }, executed);
                var continueBody = Body(continueReply);
                Assert.False(continueBody.Value<bool>("ok"));
                Assert.StartsWith("BATCH_STEP_FAILED:", continueBody.Value<string>("error"), StringComparison.Ordinal);
                Assert.Contains("step 1 ('create_circle')", continueBody.Value<string>("error"), StringComparison.Ordinal);
                Assert.Contains("0 steps did not run", continueBody.Value<string>("error"), StringComparison.Ordinal);
                Assert.Equal("succeeded", continueBody["result"]["results"][0].Value<string>("outcome"));
                Assert.Equal("failed", continueBody["result"]["results"][1].Value<string>("outcome"));
                Assert.Equal("succeeded", continueBody["result"]["results"][2].Value<string>("outcome"));

                // 3. atomic=true: aborts transaction, marks step 0 rolled_back, skips step 2, BATCH_ROLLED_BACK, isError:true, no _report.
                executed.Clear();
                var atomicReply = await client.CallToolAsync("dwg_batch_execute",
                    new Dictionary<string, object> { ["commands"] = threeSteps, ["atomic"] = true }, cancellationToken: ct);
                Assert.True(atomicReply.IsError == true);
                Assert.Equal(new[] { "create_line", "create_circle" }, executed);
                Assert.Equal(1, txAborts);
                Assert.Equal(0, txCommits);
                var atomicBody = Body(atomicReply);
                Assert.False(atomicBody.Value<bool>("ok"));
                Assert.StartsWith("BATCH_ROLLED_BACK:", atomicBody.Value<string>("error"), StringComparison.Ordinal);
                Assert.Contains("step 1 ('create_circle')", atomicBody.Value<string>("error"), StringComparison.Ordinal);
                Assert.Contains("1 step did not run", atomicBody.Value<string>("error"), StringComparison.Ordinal);
                Assert.True(atomicBody["result"].Value<bool>("transactional"));
                Assert.True(atomicBody["result"].Value<bool>("rolled_back"));
                Assert.True(atomicBody["result"].Value<bool>("partial_failure"));
                Assert.Equal("rolled_back", atomicBody["result"]["results"][0].Value<string>("outcome"));
                Assert.Equal("failed", atomicBody["result"]["results"][1].Value<string>("outcome"));
                Assert.Equal("skipped", atomicBody["result"]["results"][2].Value<string>("outcome"));
                Assert.Null(atomicBody["_report"]);

                // 4. Fully successful batch: unchanged ok:true, isError not true, same body.
                failCircle = false;
                executed.Clear();
                var okReply = await client.CallToolAsync("dwg_batch_execute",
                    new Dictionary<string, object> { ["commands"] = threeSteps }, cancellationToken: ct);
                Assert.NotEqual(true, okReply.IsError);
                Assert.Equal(new[] { "create_line", "create_circle", "create_point" }, executed);
                var okBody = Body(okReply);
                Assert.True(okBody.Value<bool>("ok"));
                Assert.Equal(JTokenType.Null, okBody["error"].Type);
                Assert.False(okBody["result"].Value<bool>("transactional"));
                Assert.False(okBody["result"].Value<bool>("partial_failure"));
                Assert.All(okBody["result"]["results"], step => Assert.Equal("succeeded", step.Value<string>("outcome")));
            });
        }

        [Fact]
        public async Task D12_FC_B_04_FC_ERR_03_failed_batch_as_mcp_task_completes_with_error_and_isError_true()
        {
            var startUtc = new DateTime(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc);
            var token = "task-batch-token-" + Guid.NewGuid().ToString("N");
            var executed = new List<string>();
            var failSecond = true;

            using var host = new DispatcherWireHost(token, startUtc,
                executeStep: (cmd, _) =>
                {
                    executed.Add(cmd);
                    return failSecond && cmd == "create_circle"
                        ? CommandResult.Fail("bad circle")
                        : CommandResult.Success(new { handle = "H_" + cmd });
                });

            var store = new DwgTaskStore(pollIntervalMs: 25);
            await WithMcpClientAsync(host.Port, token, startUtc, store, async (client, ct) =>
            {
                const string threeSteps =
                    "[{\"cmd\":\"create_line\",\"params\":{}},{\"cmd\":\"create_circle\",\"params\":{}},{\"cmd\":\"create_point\",\"params\":{}}]";
                var args = new Dictionary<string, JsonElement>
                {
                    ["commands"] = System.Text.Json.JsonSerializer.SerializeToElement(threeSteps)
                };

                var raw = await client.CallToolAsTaskAsync(
                    new CallToolRequestParams { Name = "dwg_batch_execute", Arguments = args }, ct);
                Assert.True(raw.IsTask);
                var completed = await WaitForCompletionAsync(client, raw.TaskCreated.TaskId, ct);
                Assert.Contains("Completed with error", completed.StatusMessage, StringComparison.Ordinal);

                var callResult = System.Text.Json.JsonSerializer.Deserialize<CallToolResult>(
                    completed.Result.GetRawText(), ModelContextProtocol.McpJsonUtilities.DefaultOptions);
                Assert.NotNull(callResult);
                Assert.True(callResult.IsError == true);
                Assert.Equal(new[] { "create_line", "create_circle" }, executed);
                var body = Body(callResult);
                Assert.False(body.Value<bool>("ok"));
                Assert.StartsWith("BATCH_STEP_FAILED:", body.Value<string>("error"), StringComparison.Ordinal);
                Assert.Equal("skipped", body["result"]["results"][2].Value<string>("outcome"));

                // Succeeding batch as an MCP task stays non-error.
                failSecond = false;
                executed.Clear();
                var okTask = await client.CallToolAsTaskAsync(
                    new CallToolRequestParams { Name = "dwg_batch_execute", Arguments = args }, ct);
                Assert.True(okTask.IsTask);
                var okCompleted = await WaitForCompletionAsync(client, okTask.TaskCreated.TaskId, ct);
                Assert.DoesNotContain("error", okCompleted.StatusMessage, StringComparison.OrdinalIgnoreCase);
                var okResult = System.Text.Json.JsonSerializer.Deserialize<CallToolResult>(
                    okCompleted.Result.GetRawText(), ModelContextProtocol.McpJsonUtilities.DefaultOptions);
                Assert.NotEqual(true, okResult.IsError);
                Assert.True(Body(okResult).Value<bool>("ok"));
            });
        }

        // D12 / FC-B-04 / FC-ERR-02 / FC-ERR-03 (decision A2): an update_texts step whose per-entity results report an
        // error is a failed step in every mode. Default and atomic skip step 2, continue_on_error runs it; all three return
        // ok:false, isError=true and partial_failure=true, in sync calls and MCP Tasks alike. Atomic still rolls back.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task D12_FC_B_04_FC_ERR_02_FC_ERR_03_per_entity_error_fails_the_step_in_default_continue_and_atomic_batches(bool asTask)
        {
            var startUtc = new DateTime(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc);
            var token = "entity-error-token-" + Guid.NewGuid().ToString("N");
            var executed = new List<string>();
            var txAborts = 0;
            var txCommits = 0;
            var entityResults = JArray.Parse("[{\"handle\":\"2A\",\"ok\":true},{\"handle\":\"FF\",\"ok\":false,\"error\":\"handle not found\"}]");

            using var host = new DispatcherWireHost(token, startUtc,
                executeStep: (cmd, _) =>
                {
                    executed.Add(cmd);
                    return cmd == "update_texts"
                        ? CommandResult.Success(entityResults.DeepClone())
                        : CommandResult.Success(new { handle = "H_" + cmd });
                },
                beginTx: () => new CountingTx(() => txCommits++, () => txAborts++));

            var store = asTask ? new DwgTaskStore(pollIntervalMs: 25) : null;
            await WithMcpClientAsync(host.Port, token, startUtc, store, async (client, ct) =>
            {
                const string threeSteps =
                    "[{\"cmd\":\"create_line\",\"params\":{}},{\"cmd\":\"update_texts\",\"params\":{}},{\"cmd\":\"create_point\",\"params\":{}}]";

                // 1. Default: stops at the per-entity error and skips step 2.
                executed.Clear();
                var (defaultReply, defaultStatus) = await CallBatchAsync(client,
                    new Dictionary<string, object> { ["commands"] = threeSteps }, asTask, ct);
                Assert.Equal(new[] { "create_line", "update_texts" }, executed);
                var defaultBody = AssertFailedBatch(defaultReply, defaultStatus, asTask,
                    "BATCH_STEP_FAILED: step 1 ('update_texts') failed; 1 step did not run.");
                Assert.False(defaultBody["result"].Value<bool>("transactional"));
                Assert.Equal(new[] { "succeeded", "failed", "skipped" }, Outcomes(defaultBody));
                AssertEntityErrorStep(defaultBody["result"]["results"][1], entityResults, expectMutationApplied: null);

                // 2. continue_on_error=true: step 2 still runs.
                executed.Clear();
                var (continueReply, continueStatus) = await CallBatchAsync(client,
                    new Dictionary<string, object> { ["commands"] = threeSteps, ["continue_on_error"] = true }, asTask, ct);
                Assert.Equal(new[] { "create_line", "update_texts", "create_point" }, executed);
                var continueBody = AssertFailedBatch(continueReply, continueStatus, asTask,
                    "BATCH_STEP_FAILED: step 1 ('update_texts') failed; 0 steps did not run.");
                Assert.False(continueBody["result"].Value<bool>("transactional"));
                Assert.Equal(new[] { "succeeded", "failed", "succeeded" }, Outcomes(continueBody));
                AssertEntityErrorStep(continueBody["result"]["results"][1], entityResults, expectMutationApplied: null);

                // 3. atomic=true: aborts the transaction once, rolls back step 0 and skips step 2.
                executed.Clear();
                var (atomicReply, atomicStatus) = await CallBatchAsync(client,
                    new Dictionary<string, object> { ["commands"] = threeSteps, ["atomic"] = true }, asTask, ct);
                Assert.Equal(new[] { "create_line", "update_texts" }, executed);
                Assert.Equal(1, txAborts);
                Assert.Equal(0, txCommits);
                var atomicBody = AssertFailedBatch(atomicReply, atomicStatus, asTask,
                    "BATCH_ROLLED_BACK: step 1 ('update_texts') failed; transaction rolled back; 1 step did not run.");
                Assert.True(atomicBody["result"].Value<bool>("transactional"));
                Assert.True(atomicBody["result"].Value<bool>("rolled_back"));
                Assert.Equal(new[] { "rolled_back", "failed", "skipped" }, Outcomes(atomicBody));
                AssertEntityErrorStep(atomicBody["result"]["results"][1], entityResults, expectMutationApplied: false);
            });
        }

        [Fact]
        public async Task D12_FC_B_04_FC_ERR_02_FC_ERR_03_21_commands_and_atomic_continue_refused_with_isError_and_no_plugin_call()
        {
            var startUtc = new DateTime(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc);
            var token = "refuse-batch-token-" + Guid.NewGuid().ToString("N");
            using var host = new DispatcherWireHost(token, startUtc,
                executeStep: (_, _) => CommandResult.Success(new { }));

            await WithMcpClientAsync(host.Port, token, startUtc, store: null, async (client, ct) =>
            {
                var beforeRequests = host.Requests.Count;

                var commands21 = new JArray(Enumerable.Range(0, 21).Select(_ => new JObject { ["cmd"] = "get_drawing_info", ["params"] = new JObject() }));
                var reply21 = await client.CallToolAsync("dwg_batch_execute",
                    new Dictionary<string, object> { ["commands"] = commands21.ToString(Formatting.None) }, cancellationToken: ct);
                Assert.True(reply21.IsError == true);
                var body21 = Body(reply21);
                Assert.False(body21.Value<bool>("ok"));
                Assert.StartsWith("INVALID_ARGUMENT:", body21.Value<string>("error"), StringComparison.Ordinal);
                Assert.Contains("20", body21.Value<string>("error"), StringComparison.Ordinal);
                Assert.Contains("21", body21.Value<string>("error"), StringComparison.Ordinal);
                Assert.Contains("Split", body21.Value<string>("error"), StringComparison.OrdinalIgnoreCase);
                Assert.Contains("Nothing was sent or started", body21.Value<string>("error"), StringComparison.OrdinalIgnoreCase);
                Assert.Equal(beforeRequests, host.Requests.Count);

                var conflictReply = await client.CallToolAsync("dwg_batch_execute",
                    new Dictionary<string, object>
                    {
                        ["commands"] = "[{\"cmd\":\"get_drawing_info\",\"params\":{}}]",
                        ["atomic"] = true,
                        ["continue_on_error"] = true
                    }, cancellationToken: ct);
                Assert.True(conflictReply.IsError == true);
                var conflictBody = Body(conflictReply);
                Assert.False(conflictBody.Value<bool>("ok"));
                Assert.StartsWith("INVALID_ARGUMENT:", conflictBody.Value<string>("error"), StringComparison.Ordinal);
                Assert.Equal(beforeRequests, host.Requests.Count);
            });
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task D12_FC_ERR_02_FC_ERR_03_old_plugin_without_batch_contract_version_refuses_batch_with_isError_true(bool atomic)
        {
            var startUtc = new DateTime(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc);
            var token = "old-plugin-token-" + Guid.NewGuid().ToString("N");
            using var host = new DispatcherWireHost(token, startUtc,
                executeStep: (_, _) => CommandResult.Success(new { }),
                publishBatchContractVersion: false);

            await WithMcpClientAsync(host.Port, token, startUtc, store: null, async (client, ct) =>
            {
                var args = new Dictionary<string, object>
                {
                    ["commands"] = "[{\"cmd\":\"create_line\",\"params\":{}}]"
                };
                if (atomic) args["atomic"] = true;

                var reply = await client.CallToolAsync("dwg_batch_execute", args, cancellationToken: ct);
                Assert.True(reply.IsError == true);
                var body = Body(reply);
                Assert.False(body.Value<bool>("ok"));
                Assert.StartsWith("BATCH_CONTRACT_UNSUPPORTED:", body.Value<string>("error"), StringComparison.Ordinal);
                Assert.Contains("No command was sent or executed", body.Value<string>("error"), StringComparison.Ordinal);
                Assert.Contains("Update gateway and plugin together", body.Value<string>("error"), StringComparison.Ordinal);
                Assert.DoesNotContain(host.Requests, r => r.Value<string>("cmd") == "batch_execute");
            });
        }

        [Fact]
        public async Task D12_FC_B_04_FC_ERR_03_baked_macro_stops_on_failure_with_isError_true_and_allows_over_20_steps()
        {
            var startUtc = new DateTime(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc);
            var token = "macro-token-" + Guid.NewGuid().ToString("N");
            var executed = new List<string>();

            var bakePaths = new BakePaths(Path.Combine(_root, "bake"));
            ToolBakerTools.PathsOverride = bakePaths;
            using (var db = new BakeDb(bakePaths))
            {
                db.Migrate();
                var seqFail = new JArray(
                    new JObject { ["cmd"] = "update_texts", ["params"] = new JObject() },
                    new JObject { ["cmd"] = "apply_unicode_style", ["params"] = new JObject() },
                    new JObject { ["cmd"] = "translate_and_rewrite", ["params"] = new JObject() });
                Assert.True(db.TryInsertRegistryRecord(new BakedToolRecord
                {
                    Name = "macro_fail_3",
                    Description = "3-step macro",
                    Source = "macro",
                    ParamsSchema = "{}",
                    Sequence = seqFail.ToString(Formatting.None),
                    SourceCode = BakedToolRuntimeSource.BuildMacro(new[] { "update_texts", "apply_unicode_style", "translate_and_rewrite" })
                }));

                var seq21 = new JArray(Enumerable.Range(0, 21).Select(_ => new JObject { ["cmd"] = "get_selected_texts", ["params"] = new JObject() }));
                Assert.True(db.TryInsertRegistryRecord(new BakedToolRecord
                {
                    Name = "macro_ok_21",
                    Description = "21-step macro",
                    Source = "macro",
                    ParamsSchema = "{}",
                    Sequence = seq21.ToString(Formatting.None),
                    SourceCode = BakedToolRuntimeSource.BuildMacro(Enumerable.Repeat("get_selected_texts", 21).ToArray())
                }));
            }

            using var host = new DispatcherWireHost(token, startUtc,
                executeStep: (cmd, _) =>
                {
                    executed.Add(cmd);
                    if (cmd == "apply_unicode_style")
                        return CommandResult.Fail("macro font failed");
                    if (cmd == "update_texts")
                        return CommandResult.Success(new[] { new { handle = "1A", ok = true } });
                    return CommandResult.Success(new { handle = "M_" + cmd });
                });

            await WithMcpClientAsync(host.Port, token, startUtc, store: null, async (client, ct) =>
            {
                // Failing 3-step macro: stops at step 1, step 2 skipped, ok:false, BATCH_STEP_FAILED, isError:true, _report present for step 0 write.
                executed.Clear();
                var failReply = await client.CallToolAsync("dwg_run_baked_tool",
                    new Dictionary<string, object> { ["name"] = "macro_fail_3" }, cancellationToken: ct);
                Assert.True(failReply.IsError == true);
                Assert.Equal(new[] { "update_texts", "apply_unicode_style" }, executed);
                var failBody = Body(failReply);
                Assert.False(failBody.Value<bool>("ok"));
                Assert.StartsWith("BATCH_STEP_FAILED:", failBody.Value<string>("error"), StringComparison.Ordinal);
                Assert.Contains("step 1 ('apply_unicode_style')", failBody.Value<string>("error"), StringComparison.Ordinal);
                Assert.Equal("succeeded", failBody["result"]["results"][0].Value<string>("outcome"));
                Assert.Equal("failed", failBody["result"]["results"][1].Value<string>("outcome"));
                Assert.Equal("skipped", failBody["result"]["results"][2].Value<string>("outcome"));
                Assert.False(string.IsNullOrEmpty(failBody.Value<string>("_report")));

                // 21-step succeeding macro: runs all 21 steps despite batch_execute's 20-command limit.
                executed.Clear();
                var okReply = await client.CallToolAsync("dwg_run_baked_tool",
                    new Dictionary<string, object> { ["name"] = "macro_ok_21" }, cancellationToken: ct);
                Assert.NotEqual(true, okReply.IsError);
                Assert.Equal(21, executed.Count);
                Assert.True(Body(okReply).Value<bool>("ok"));
            });
        }

        // FC-B-04 (e): CommandDispatcher preserves the batch result body on wire, notifies toast/ActivityHistory
        // without echoing code, and retains step 0's parameters in ActivityHistory.
        [Fact]
        public void FC_B_04_e_dispatcher_preserves_batch_result_on_wire_and_records_toast_activity()
        {
            string notifiedResultJson = null;
            bool? notifiedSuccess = null;
            string notifiedError = null;
            JToken notifiedParams = null;

            var commands = new Dictionary<string, IAcadCommand>(StringComparer.Ordinal)
            {
                ["batch_execute"] = new DelegateCommand("batch_execute", CommandSchemas.BatchExecute,
                    (_, p) => BatchExecutor.Run(p, (cmd, _) => cmd == "create_circle"
                        ? CommandResult.Fail("bad radius")
                        : CommandResult.Success(new { handle = "1A" })))
            };

            var dispatcher = new CommandDispatcher(
                "tok",
                isAccepting: () => true,
                commands: commands,
                notifyCompleted: (cmd, resultJson, success, error, desc, ms, parameters) =>
                {
                    notifiedResultJson = resultJson;
                    notifiedSuccess = success;
                    notifiedError = error;
                    notifiedParams = parameters;
                },
                checkInstance: (_, _) => { },
                invokeDocument: (action, _, _, _, _, _) => action(new Document()));

            var reqJson = new JObject
            {
                ["id"] = "req-1",
                ["auth"] = "tok",
                ["cmd"] = "batch_execute",
                ["params"] = new JObject
                {
                    ["commands"] = new JArray(
                        new JObject { ["cmd"] = "create_line", ["params"] = new JObject() },
                        new JObject { ["cmd"] = "create_circle", ["params"] = new JObject() },
                        new JObject { ["cmd"] = "create_point", ["params"] = new JObject() })
                }
            }.ToString(Formatting.None);

            var wire = JObject.Parse(dispatcher.Dispatch(reqJson));
            Assert.False(wire.Value<bool>("ok"));
            Assert.StartsWith("BATCH_STEP_FAILED:", wire.Value<string>("error"), StringComparison.Ordinal);
            Assert.NotNull(wire["result"]);
            Assert.True(wire["result"].Value<bool>("partial_failure"));
            Assert.Equal("succeeded", wire["result"]["results"][0].Value<string>("outcome"));
            Assert.Equal("failed", wire["result"]["results"][1].Value<string>("outcome"));
            Assert.Equal("skipped", wire["result"]["results"][2].Value<string>("outcome"));

            Assert.Equal(false, notifiedSuccess);
            Assert.StartsWith("BATCH_STEP_FAILED:", notifiedError, StringComparison.Ordinal);
            Assert.False(string.IsNullOrEmpty(notifiedResultJson));
            Assert.Contains("create_line", notifiedResultJson, StringComparison.Ordinal);

            var vm = ToastContentBuilder.BuildCompleted("batch_execute", notifiedResultJson, notifiedSuccess.Value, notifiedError, "Batch", 12);
            Assert.False(vm.Success);
            Assert.Contains("BATCH_STEP_FAILED:", vm.Summary, StringComparison.Ordinal);

            var history = new ActivityHistory();
            history.Record(vm, notifiedParams, notifiedResultJson, notifiedError, "Batch");
            var entry = Assert.Single(history.Snapshot());
            Assert.False(entry.Success);
            Assert.Contains("create_line", entry.Input, StringComparison.Ordinal);
            Assert.Equal(ActivityHistoryDetails.CodeOutputOmitted, entry.Output);
        }

        private static JObject Body(CallToolResult result)
            => JObject.Parse(((TextContentBlock)result.Content[0]).Text);

        private static async Task<(CallToolResult Reply, string StatusMessage)> CallBatchAsync(
            McpClient client, Dictionary<string, object> args, bool asTask, CancellationToken ct)
        {
            if (!asTask)
                return (await client.CallToolAsync("dwg_batch_execute", args, cancellationToken: ct), null);

            var taskArgs = args.ToDictionary(a => a.Key, a => System.Text.Json.JsonSerializer.SerializeToElement(a.Value));
            var raw = await client.CallToolAsTaskAsync(
                new CallToolRequestParams { Name = "dwg_batch_execute", Arguments = taskArgs }, ct);
            Assert.True(raw.IsTask);
            var completed = await WaitForCompletionAsync(client, raw.TaskCreated.TaskId, ct);
            var reply = System.Text.Json.JsonSerializer.Deserialize<CallToolResult>(
                completed.Result.GetRawText(), ModelContextProtocol.McpJsonUtilities.DefaultOptions);
            Assert.NotNull(reply);
            return (reply, completed.StatusMessage);
        }

        private static JObject AssertFailedBatch(CallToolResult reply, string statusMessage, bool asTask, string expectedError)
        {
            Assert.True(reply.IsError == true);
            if (asTask)
                Assert.StartsWith("Completed with error (requestId=", statusMessage, StringComparison.Ordinal);
            var body = Body(reply);
            Assert.False(body.Value<bool>("ok"));
            Assert.Equal(expectedError, body.Value<string>("error"));
            Assert.True(body["result"].Value<bool>("partial_failure"));
            Assert.Equal(3, ((JArray)body["result"]["results"]).Count);
            return body;
        }

        private static string[] Outcomes(JObject body)
            => body["result"]["results"].Select(step => step.Value<string>("outcome")).ToArray();

        private static void AssertEntityErrorStep(JToken step, JArray entityResults, bool? expectMutationApplied)
        {
            Assert.Equal(1, step.Value<int>("index"));
            Assert.Equal("update_texts", step.Value<string>("cmd"));
            Assert.True(step.Value<bool>("command_ok"));
            Assert.False(step.Value<bool>("ok"));
            Assert.Equal("failed", step.Value<string>("outcome"));
            Assert.Equal("handle not found", step.Value<string>("error"));
            Assert.True(JToken.DeepEquals(entityResults, step["result"]));
            Assert.Equal(expectMutationApplied, step.Value<bool?>("mutation_applied"));
        }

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

        private async Task WithMcpClientAsync(
            int port,
            string token,
            DateTime startUtc,
            DwgTaskStore store,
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
                Token = token,
                Pid = Environment.ProcessId,
                ProcessStartUtc = startUtc,
                TargetId = "acad-2024-" + Environment.ProcessId,
            };

            var cfg = new DwgMcpConfig
            {
                Toolsets = new List<string> { "all" },
                EnableCallLog = false,
            };
            ServerState.Config = cfg;

            var pluginClient = new PluginClient(() => discovery, _ => discovery, _ => startUtc);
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

            // Exceed PluginClient's 30 s request timeout so a genuine wire hang surfaces as the server's timeout error.
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            using var host = builder.Build();
            await host.StartAsync(cts.Token);
            try
            {
                var options = new McpClientOptions
                {
                    ClientInfo = new Implementation { Name = "claude-code", Version = "2.1.331" },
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

        private sealed class CountingTx : IBatchTransaction
        {
            private readonly Action _onCommit;
            private readonly Action _onAbort;
            public CountingTx(Action onCommit, Action onAbort) { _onCommit = onCommit; _onAbort = onAbort; }
            public void Commit() => _onCommit();
            public void Abort() => _onAbort();
            public void Dispose() { }
        }

        private sealed class DelegateCommand : IAcadCommand
        {
            private readonly Func<Document, JToken, CommandResult> _run;
            public DelegateCommand(string name, CommandSchema schema, Func<Document, JToken, CommandResult> run)
            {
                Name = name;
                Schema = schema;
                _run = run;
            }
            public string Name { get; }
            public string Description => Name;
            public CommandSchema Schema { get; }
            public CommandResult Execute(Document doc, JToken parameters) => _run(doc, parameters);
        }

        private sealed class DispatcherWireHost : IDisposable
        {
            private readonly TcpListener _listener;
            private readonly CancellationTokenSource _cts = new();
            private readonly CancellationToken _token;
            private readonly object _gate = new();
            private readonly HashSet<TcpClient> _clients = new();
            private readonly List<Thread> _workerThreads = new();
            private readonly Thread _acceptThread;
            private readonly CommandDispatcher _dispatcher;
            private volatile bool _disposed;
            public int Port { get; }
            public ConcurrentQueue<JObject> Requests { get; } = new();

            public DispatcherWireHost(
                string token,
                DateTime startUtc,
                Func<string, JToken, CommandResult> executeStep,
                Func<IBatchTransaction> beginTx = null,
                bool publishBatchContractVersion = true)
            {
                var commands = new Dictionary<string, IAcadCommand>(StringComparer.Ordinal)
                {
                    ["batch_execute"] = new DelegateCommand("batch_execute", CommandSchemas.BatchExecute,
                        (_, p) => BatchExecutor.Run(p, executeStep, beginTx)),
                    ["run_baked_tool"] = new RunBakedToolHandler((_, cmd, p) => executeStep(cmd, p))
                };

                var target = new JObject
                {
                    ["protocol"] = 1,
                    ["pid"] = Environment.ProcessId,
                    ["process_start_utc"] = startUtc,
                    ["document_id"] = "doc-1",
                    ["document_title"] = "Drawing1.dwg",
                };

                _dispatcher = new CommandDispatcher(
                    token,
                    isAccepting: () => true,
                    commands: commands,
                    readHealth: () =>
                    {
                        var h = new JObject
                        {
                            ["ok"] = true,
                            ["atomic_batch_version"] = BatchContract.AtomicVersion,
                            ["target"] = target.DeepClone()
                        };
                        if (publishBatchContractVersion)
                            h["batch_contract_version"] = BatchContract.ContractVersion;
                        return CommandResult.Success(h);
                    },
                    checkInstance: (_, _) => { },
                    invokeDocument: (action, _, _, _, observeTarget, _) =>
                    {
                        observeTarget?.Invoke((JObject)target.DeepClone());
                        return action(new Document());
                    });

                _token = _cts.Token;
                _listener = new TcpListener(IPAddress.Loopback, 0);
                _listener.Start();
                Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
                _acceptThread = new Thread(AcceptLoop)
                {
                    IsBackground = true,
                    Name = "DispatcherWireHost.Accept"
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
                            Name = "DispatcherWireHost.Conn"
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
                    using (var reader = new StreamReader(stream, new UTF8Encoding(false), leaveOpen: true))
                    using (var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true })
                    {
                        var line = reader.ReadLine();
                        if (string.IsNullOrWhiteSpace(line)) return;
                        Requests.Enqueue(JObject.Parse(line));
                        var reply = _dispatcher.Dispatch(line);
                        writer.WriteLine(reply);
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
