using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Bimwright.Dwg.Plugin;
using Bimwright.Dwg.Server;
using Bimwright.Dwg.Server.Bake;
using Bimwright.Dwg.Server.Tools;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Bimwright.Dwg.Tests
{
    [Collection("Script handlers")]
    public class BatchExecutePolicyTests : IDisposable
    {
        private readonly DwgMcpConfig _originalConfig = ServerState.Config;
        private readonly Func<string, object, Task<McpResponse>> _originalSendOverride = ToolGateway.SendOverride;
        private readonly BakePaths _originalPathsOverride = ToolBakerTools.PathsOverride;

        public void Dispose()
        {
            ServerState.Config = _originalConfig;
            ToolGateway.SendOverride = _originalSendOverride;
            ToolBakerTools.PathsOverride = _originalPathsOverride;
        }

        [Theory]
        [InlineData("export_dxf")]
        [InlineData("insert_block")]
        [InlineData("save_drawing")]
        [InlineData("purge_drawing")]
        [InlineData("create_text")]
        public async Task BatchExecute_DefaultToolsets_RejectsDisabledSubcommandWithToolDisabled(string subcommand)
        {
            ServerState.Config = new DwgMcpConfig();
            var dispatched = false;
            ToolGateway.SendOverride = (_, _) =>
            {
                dispatched = true;
                return Task.FromResult(new McpResponse { Ok = true, Result = new JObject() });
            };

            var response = JObject.Parse(await BatchTools.BatchExecute(
                JsonConvert.SerializeObject(new[] { new { cmd = subcommand, @params = new { } } })));

            Assert.False(dispatched);
            Assert.False(response.Value<bool>("ok"));
            var error = response.Value<string>("error") ?? "";
            Assert.Contains("TOOL_DISABLED", error);
            Assert.Contains("disabled", error);
        }

        [Fact]
        public async Task BatchExecute_AllToolsets_AllowsEnabledSubcommandsAndNormalizesWhitespace()
        {
            ServerState.Config = new DwgMcpConfig { Toolsets = new List<string> { "all" } };
            JToken capturedParams = null;
            ToolGateway.SendOverride = (cmd, p) =>
            {
                Assert.Equal("batch_execute", cmd);
                capturedParams = p as JToken;
                return Task.FromResult(new McpResponse { Ok = true, Result = new JObject() });
            };

            var response = JObject.Parse(await BatchTools.BatchExecute(
                "[{\"cmd\":\"  export_dxf  \",\"params\":{}},{\"cmd\":\"insert_block\",\"params\":{}}]"));

            Assert.True(response.Value<bool>("ok"));
            Assert.NotNull(capturedParams);
            Assert.Equal("export_dxf", capturedParams["commands"][0]["cmd"].Value<string>());
            Assert.Equal("insert_block", capturedParams["commands"][1]["cmd"].Value<string>());
        }

        [Theory]
        [InlineData("apply_bake")]
        [InlineData(" APPLY_BAKE ")]
        [InlineData("list_baked_tools")]
        [InlineData("run_baked_tool")]
        [InlineData("batch_execute")]
        [InlineData("  RUN_LISP ")]
        [InlineData("get_workflow")]
        [InlineData("inspect_lisp")]
        [InlineData("report_task_result")]
        public async Task BatchExecute_AllToolsets_BlocksServerOnlyAndDisallowedSubcommands(string subcommand)
        {
            ServerState.Config = new DwgMcpConfig { Toolsets = new List<string> { "all" } };
            var dispatched = false;
            ToolGateway.SendOverride = (_, _) =>
            {
                dispatched = true;
                return Task.FromResult(new McpResponse { Ok = true, Result = new JObject() });
            };

            var response = JObject.Parse(await BatchTools.BatchExecute(
                JsonConvert.SerializeObject(new[] { new { cmd = subcommand, @params = new { } } })));

            Assert.False(dispatched);
            Assert.False(response.Value<bool>("ok"));
            Assert.Contains("not allowed", response.Value<string>("error"), StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public async Task BatchExecute_ToolBakerDisabled_ReportsToolBakerDisabledBeforeDispatch()
        {
            ServerState.Config = new DwgMcpConfig
            {
                Toolsets = new List<string> { "all" },
                EnableToolbaker = false
            };
            var dispatched = false;
            ToolGateway.SendOverride = (_, _) =>
            {
                dispatched = true;
                return Task.FromResult(new McpResponse { Ok = true, Result = new JObject() });
            };

            var response = JObject.Parse(await BatchTools.BatchExecute(
                "[{\"cmd\":\"apply_bake\",\"params\":{}}]"));

            Assert.False(dispatched);
            Assert.False(response.Value<bool>("ok"));
            Assert.Contains("TOOLBAKER_DISABLED", response.Value<string>("error"));
        }

        [Fact]
        public async Task BatchExecute_PrefixedDwgCommand_IncludesPrefixHint()
        {
            ServerState.Config = new DwgMcpConfig { Toolsets = new List<string> { "all" } };
            ToolGateway.SendOverride = (_, _) => Task.FromResult(new McpResponse { Ok = true, Result = new JObject() });

            var response = JObject.Parse(await BatchTools.BatchExecute(
                "[{\"cmd\":\"dwg_create_line\",\"params\":{}}]"));

            Assert.False(response.Value<bool>("ok"));
            var error = response.Value<string>("error") ?? "";
            Assert.Contains("TOOL_DISABLED", error);
            Assert.Contains("Omit the 'dwg_' prefix", error);
        }

        [Theory]
        [InlineData("{\"cmd\":\"create_line\"}")]
        [InlineData("[123]")]
        [InlineData("[{\"cmd\":42}]")]
        [InlineData("[{\"cmd\":\"   \"}]")]
        [InlineData("[{\"cmd\":\"create_line\",\"params\":\"not-an-object\"}]")]
        [InlineData("[{\"cmd\":\"create_line\",\"params\":[1,2]}]")]
        public async Task BatchExecute_RejectsMalformedArrayOrEntryShape(string commandsJson)
        {
            ServerState.Config = new DwgMcpConfig { Toolsets = new List<string> { "all" } };
            var dispatched = false;
            ToolGateway.SendOverride = (_, _) =>
            {
                dispatched = true;
                return Task.FromResult(new McpResponse { Ok = true, Result = new JObject() });
            };

            var response = JObject.Parse(await BatchTools.BatchExecute(commandsJson));

            Assert.False(dispatched);
            Assert.False(response.Value<bool>("ok"));
        }

        [Fact]
        public async Task BatchExecute_RejectsDuplicateKeysInJsonArray()
        {
            ServerState.Config = new DwgMcpConfig { Toolsets = new List<string> { "all" } };
            var dispatched = false;
            ToolGateway.SendOverride = (_, _) =>
            {
                dispatched = true;
                return Task.FromResult(new McpResponse { Ok = true, Result = new JObject() });
            };

            var response = JObject.Parse(await BatchTools.BatchExecute(
                "[{\"cmd\":\"list_layers\",\"cmd\":\"create_line\",\"params\":{}}]"));

            Assert.False(dispatched);
            Assert.False(response.Value<bool>("ok"));
        }

        [Fact]
        public async Task BatchExecute_ReadOnlyOrConfigCorrupt_RefusesBeforeDispatch()
        {
            var dispatched = false;
            ToolGateway.SendOverride = (_, _) =>
            {
                dispatched = true;
                return Task.FromResult(new McpResponse { Ok = true, Result = new JObject() });
            };

            ServerState.Config = new DwgMcpConfig { ReadOnly = true };
            var roResponse = JObject.Parse(await BatchTools.BatchExecute("[{\"cmd\":\"list_layers\",\"params\":{}}]"));
            Assert.False(dispatched);
            Assert.False(roResponse.Value<bool>("ok"));

            var tmp = Path.Combine(Path.GetTempPath(), "dwg-batch-corrupt-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmp);
            try
            {
                var badCfg = Path.Combine(tmp, "dwgmcp.config.json");
                File.WriteAllText(badCfg, "{ bad json");
                ServerState.Config = DwgMcpConfig.Load(Array.Empty<string>(), badCfg, _ => null);

                var corruptResponse = JObject.Parse(await BatchTools.BatchExecute("[{\"cmd\":\"list_layers\",\"params\":{}}]"));
                Assert.False(dispatched);
                Assert.False(corruptResponse.Value<bool>("ok"));
                Assert.Contains("CONFIG_CORRUPT", corruptResponse.Value<string>("error"));
            }
            finally
            {
                Directory.Delete(tmp, true);
            }
        }

        [Fact]
        public async Task ToolBakerTools_DisabledByConfig_RefuseAllEntrypointsAndGateway()
        {
            ServerState.Config = new DwgMcpConfig { Toolsets = new List<string> { "all" }, EnableToolbaker = false };
            var dispatched = false;
            ToolGateway.SendOverride = (_, _) =>
            {
                dispatched = true;
                return Task.FromResult(new McpResponse { Ok = true, Result = new JObject() });
            };

            var listBaked = JObject.Parse(await ToolBakerTools.ListBakedTools());
            var listSuggestions = JObject.Parse(await ToolBakerTools.ListBakeSuggestions());
            var draft = JObject.Parse(await ToolBakerTools.CreateBakeIssueDraft("sug-1"));
            var runBaked = JObject.Parse(await ToolBakerWriteTools.RunBakedTool("my_tool"));
            var accept = JObject.Parse(await ToolBakerWriteTools.AcceptBakeSuggestion("sug-1", "my_tool"));
            var dismiss = JObject.Parse(await ToolBakerWriteTools.DismissBakeSuggestion("sug-1", "dismiss"));
            var gatewayLogged = JObject.Parse(await ToolGateway.LoggedCall("apply_bake", new JObject(), new JObject()));
            var gatewayRaw = await ToolGateway.SendRaw("run_baked_tool", new JObject());

            Assert.False(dispatched);
            foreach (var payload in new[] { listBaked, listSuggestions, draft, runBaked, accept, dismiss, gatewayLogged })
            {
                Assert.False(payload.Value<bool>("ok"));
                Assert.Contains("TOOLBAKER_DISABLED", payload.Value<string>("error"));
            }
            Assert.False(gatewayRaw.Ok);
            Assert.Contains("TOOLBAKER_DISABLED", gatewayRaw.Error);
        }

        [Theory]
        [InlineData("apply_bake")]
        [InlineData(" APPLY_BAKE ")]
        [InlineData("list_baked_tools")]
        [InlineData("RUN_BAKED_TOOL")]
        [InlineData("BATCH_EXECUTE")]
        [InlineData(" RUN_LISP ")]
        public void BatchExecutor_PluginSide_BlocksDisallowedCaseAndWhitespaceVariants(string cmd)
        {
            var executed = 0;
            var result = BatchExecutor.Run(
                JObject.Parse(JsonConvert.SerializeObject(new { commands = new[] { new { cmd, @params = new { } } } })),
                (_, _) => { executed++; return CommandResult.Success(null); });

            Assert.False(result.Ok);
            Assert.Equal(0, executed);
        }

        [Fact]
        public void BatchExecutor_PluginSide_RejectsNonObjectParamsAndNonObjectEntries()
        {
            var nonObjectEntry = BatchExecutor.Run(
                JObject.Parse("{\"commands\":[\"list_layers\"]}"),
                (_, _) => CommandResult.Success(null));
            Assert.False(nonObjectEntry.Ok);

            var nonObjectParams = BatchExecutor.Run(
                JObject.Parse("{\"commands\":[{\"cmd\":\"list_layers\",\"params\":123}]}"),
                (_, _) => CommandResult.Success(null));
            Assert.False(nonObjectParams.Ok);
        }

        [Fact]
        public void ReadOnlyPolicy_IsReadOnlyCommand_MatchesToolAnnotations()
        {
            Assert.True(ReadOnlyPolicy.IsReadOnlyCommand("list_layers"));
            Assert.True(ReadOnlyPolicy.IsReadOnlyCommand("dwg_list_layers"));
            Assert.True(ReadOnlyPolicy.IsReadOnlyCommand("get_drawing_info"));
            Assert.False(ReadOnlyPolicy.IsReadOnlyCommand("create_line"));
            Assert.False(ReadOnlyPolicy.IsReadOnlyCommand("batch_execute"));
            Assert.False(ReadOnlyPolicy.IsReadOnlyCommand("send_code"));
            Assert.False(ReadOnlyPolicy.IsReadOnlyCommand(""));
        }

        [Fact]
        public void PluginRuntimePolicy_EnforcesRuntimePolicyTightening()
        {
            Assert.True(PluginRuntimePolicy.Validate("apply_bake", null).Ok);

            var toolbakerBlocked = PluginRuntimePolicy.Validate("apply_bake", JObject.FromObject(new { enable_toolbaker = false }));
            Assert.False(toolbakerBlocked.Ok);
            Assert.Contains("TOOLBAKER_DISABLED", toolbakerBlocked.Error);

            var runBakedBlocked = PluginRuntimePolicy.Validate("run_baked_tool", JObject.FromObject(new { enable_toolbaker = false }));
            Assert.False(runBakedBlocked.Ok);
            Assert.Contains("TOOLBAKER_DISABLED", runBakedBlocked.Error);

            var sendCodeBlocked = PluginRuntimePolicy.Validate("send_code", JObject.FromObject(new { enable_send_code = false }));
            Assert.False(sendCodeBlocked.Ok);
            Assert.Contains("disabled", sendCodeBlocked.Error, StringComparison.OrdinalIgnoreCase);

            var batchBlocked = PluginRuntimePolicy.Validate("batch_execute", JObject.FromObject(new { read_only = true }));
            Assert.False(batchBlocked.Ok);
            Assert.Contains("read-only", batchBlocked.Error, StringComparison.OrdinalIgnoreCase);

            var corruptBlocked = PluginRuntimePolicy.Validate("list_baked_tools", JObject.FromObject(new { config_corrupt = true }));
            Assert.False(corruptBlocked.Ok);
            Assert.Contains("CONFIG_CORRUPT", corruptBlocked.Error);

            var roApplyBlocked = PluginRuntimePolicy.Validate("apply_bake", JObject.FromObject(new { read_only = true }));
            Assert.False(roApplyBlocked.Ok);
            Assert.Contains("read-only", roApplyBlocked.Error, StringComparison.OrdinalIgnoreCase);

            var roRunBlocked = PluginRuntimePolicy.Validate("run_baked_tool", JObject.FromObject(new { read_only = true }));
            Assert.False(roRunBlocked.Ok);
            Assert.Contains("read-only", roRunBlocked.Error, StringComparison.OrdinalIgnoreCase);

            var roListAllowed = PluginRuntimePolicy.Validate("list_baked_tools", JObject.FromObject(new { read_only = true }));
            Assert.True(roListAllowed.Ok);

            var roWriteBlocked = PluginRuntimePolicy.Validate("create_line", JObject.FromObject(new { read_only = true }));
            Assert.False(roWriteBlocked.Ok);
            Assert.Contains("read-only", roWriteBlocked.Error, StringComparison.OrdinalIgnoreCase);

            var roUpperWriteBlocked = PluginRuntimePolicy.Validate("CREATE_LINE", JObject.FromObject(new { read_only = true }));
            Assert.False(roUpperWriteBlocked.Ok);
            Assert.Contains("read-only", roUpperWriteBlocked.Error, StringComparison.OrdinalIgnoreCase);

            var corruptWriteBlocked = PluginRuntimePolicy.Validate("export_dxf", JObject.FromObject(new { config_corrupt = true }));
            Assert.False(corruptWriteBlocked.Ok);
            Assert.Contains("CONFIG_CORRUPT", corruptWriteBlocked.Error);

            var roReadAllowed = PluginRuntimePolicy.Validate("list_layers", JObject.FromObject(new { read_only = true }));
            Assert.True(roReadAllowed.Ok);
        }

        [Theory]
        [InlineData("CLUSTER_BANDS", "{}")]
        [InlineData("Cluster_Bands", "{}")]
        [InlineData("QUERY_ENTITIES", "{\"paged\":true}")]
        [InlineData("COUNT_ENTITIES", "{\"space\":\"model\"}")]
        [InlineData("GET_SELECTED_TEXTS", "{\"space\":\"model\"}")]
        [InlineData("GET_DRAWING_PROFILE", "{\"space\":\"model\"}")]
        public async Task BatchExecute_RejectsCaseVariantDirectCallQueryCommandsAtPreflight(string queryCmd, string paramsJson)
        {
            ServerState.Config = new DwgMcpConfig { Toolsets = new List<string> { "all" } };
            var dispatched = false;
            ToolGateway.SendOverride = (_, _) =>
            {
                dispatched = true;
                return Task.FromResult(new McpResponse { Ok = true, Result = new JObject() });
            };

            // Place a write step first so any preflight bypass would dispatch the earlier mutation.
            var batchJson = "[{\"cmd\":\"create_line\",\"params\":{}},{\"cmd\":\"" + queryCmd + "\",\"params\":" + paramsJson + "}]";
            var response = JObject.Parse(await BatchTools.BatchExecute(batchJson));

            Assert.False(dispatched);
            Assert.False(response.Value<bool>("ok"));
            Assert.Contains("PAGED_QUERY_DIRECT_TOOL_ONLY", response.Value<string>("error"));

            // Plugin-side BatchExecutor preflight must also block before executing step 0.
            var executed = 0;
            var pluginResult = BatchExecutor.Run(
                JObject.Parse("{\"commands\":" + batchJson + "}"),
                (_, _) => { executed++; return CommandResult.Success(null); });
            Assert.False(pluginResult.Ok);
            Assert.Contains("PAGED_QUERY_DIRECT_TOOL_ONLY", pluginResult.Error);
            Assert.Equal(0, executed);
        }

        [Fact]
        public void ConnectionRuntimePolicy_RejectsMalformedTokensAndNeverRelaxes()
        {
            var policy = new ConnectionRuntimePolicy();
            Assert.False(policy.TryLatch(new JValue(true), out _).Ok);
            Assert.False(policy.TryLatch(new JArray(), out _).Ok);
            Assert.False(policy.TryLatch(new JValue("read_only"), out _).Ok);
            Assert.False(policy.TryLatch(JObject.Parse("{\"read_only\":\"yes\"}"), out _).Ok);
            Assert.False(policy.TryLatch(JObject.Parse("{\"toolsets\":\"query\"}"), out _).Ok);
            Assert.False(policy.TryLatch(JObject.Parse("{\"toolsets\":[123]}"), out _).Ok);

            Assert.True(policy.TryLatch(JObject.Parse("{\"read_only\":true,\"toolsets\":[\"query\",\"view\"]}"), out var eff1).Ok);
            Assert.True(eff1.Value<bool>("read_only"));

            // Second frame tries to clear read_only and widen toolsets to include modify.
            Assert.True(policy.TryLatch(JObject.Parse("{\"read_only\":false,\"toolsets\":[\"query\",\"modify\"]}"), out var eff2).Ok);
            Assert.True(eff2.Value<bool>("read_only"));
            Assert.Equal(new[] { "query" }, eff2["toolsets"].Values<string>());
            Assert.False(PluginRuntimePolicy.Validate("create_line", eff2).Ok);
            Assert.False(PluginRuntimePolicy.Validate("zoom_extents", eff2).Ok);
            Assert.True(PluginRuntimePolicy.Validate("list_layers", eff2).Ok);
        }

        [Theory]
        [InlineData("[{\"cmd\":\"list_layers\",\"params\":{}}] trailing")]
        [InlineData("[{\"cmd\":\"list_layers\",\"params\":{}}] [{\"cmd\":\"create_line\",\"params\":{}}]")]
        public async Task BatchExecute_RejectsTrailingContentAfterJsonArray(string commandsJson)
        {
            ServerState.Config = new DwgMcpConfig { Toolsets = new List<string> { "all" } };
            var dispatched = false;
            ToolGateway.SendOverride = (_, _) =>
            {
                dispatched = true;
                return Task.FromResult(new McpResponse { Ok = true, Result = new JObject() });
            };

            var response = JObject.Parse(await BatchTools.BatchExecute(commandsJson));

            Assert.False(dispatched);
            Assert.False(response.Value<bool>("ok"));
            Assert.Contains("JSON", response.Value<string>("error"), StringComparison.OrdinalIgnoreCase);
        }

        // D12 / FC-B-04 / FC-ERR-02: server refuses >20 commands and atomic+continue_on_error before dispatch.
        [Fact]
        public async Task D12_FC_B_04_FC_ERR_02_BatchExecute_Accepts20_Refuses21_AndRefusesAtomicWithContinueOnError()
        {
            ServerState.Config = new DwgMcpConfig { Toolsets = new List<string> { "all" } };
            JToken captured = null;
            var dispatched = 0;
            ToolGateway.SendOverride = (cmd, p) =>
            {
                dispatched++;
                captured = p as JToken;
                return Task.FromResult(new McpResponse { Ok = true, Result = new JObject { ["results"] = new JArray() } });
            };

            var twenty = new JArray();
            for (var i = 0; i < 20; i++) twenty.Add(new JObject { ["cmd"] = "list_layers", ["params"] = new JObject() });
            var ok20 = JObject.Parse(await BatchTools.BatchExecute(twenty.ToString(Formatting.None), continue_on_error: true));
            Assert.True(ok20.Value<bool>("ok"));
            Assert.Equal(1, dispatched);
            Assert.True(captured.Value<bool>("continue_on_error"));

            twenty.Add(new JObject { ["cmd"] = "list_layers", ["params"] = new JObject() });
            var fail21 = JObject.Parse(await BatchTools.BatchExecute(twenty.ToString(Formatting.None)));
            Assert.False(fail21.Value<bool>("ok"));
            Assert.Equal(1, dispatched);
            var err21 = fail21.Value<string>("error") ?? "";
            Assert.StartsWith("INVALID_ARGUMENT:", err21, StringComparison.Ordinal);
            Assert.Contains("20", err21, StringComparison.Ordinal);
            Assert.Contains("21", err21, StringComparison.Ordinal);
            Assert.Contains("Split", err21, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Nothing was sent or started", err21, StringComparison.OrdinalIgnoreCase);

            var conflict = JObject.Parse(await BatchTools.BatchExecute(
                "[{\"cmd\":\"list_layers\",\"params\":{}}]", atomic: true, continue_on_error: true));
            Assert.False(conflict.Value<bool>("ok"));
            Assert.Equal(1, dispatched);
            Assert.StartsWith("INVALID_ARGUMENT:", conflict.Value<string>("error") ?? "", StringComparison.Ordinal);
        }
    }
}
