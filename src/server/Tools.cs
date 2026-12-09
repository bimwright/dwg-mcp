using System;
using System.Diagnostics;
using System.Threading.Tasks;
using Newtonsoft.Json;
using ModelContextProtocol;
using Bimwright.Dwg.Plugin;

namespace Bimwright.Dwg.Server
{
    internal static class ToolGateway
    {
        internal static PluginClient Client { get; set; } = PluginClient.FromDiscoveryFile();

        private static readonly object CatalogGate = new object();
        private static string _catalogKey;
        private static string _catalogAttemptedKey;
        private static int _catalogAttempts;
        private const int MaxCatalogAttempts = 3;

        // Tests assign this to record the wire call without opening a socket.
        internal static Func<string, object, Task<McpResponse>> SendOverride;

        internal static async Task<string> LoggedCall(string toolName, object inputParams, object pluginParams,
            string reportCommand = null)
        {
            if (ReadOnlyPolicy.IsBlocked(toolName, ServerState.Config))
                return JsonConvert.SerializeObject(new McpResponse { Ok = false, Error = ServerState.ReadOnlyMessage(toolName) });

            if (SendCodePolicy.IsBlocked(toolName, pluginParams, ServerState.Config))
                return JsonConvert.SerializeObject(new McpResponse { Ok = false, Error = SendCodePolicy.Refusal });

            if (IsToolBakerCommand(toolName))
            {
                var bakerRefusal = ToolBakerRefusal(toolName, ServerState.Config);
                if (bakerRefusal != null)
                    return JsonConvert.SerializeObject(new McpResponse { Ok = false, Error = bakerRefusal });
            }

            var taskCtx = DwgTaskContext.Current;
            taskCtx?.ThrowIfPreDispatchCancelled();

            var sendOverride = SendOverride;
            if (sendOverride != null)
                return AgentReportReminder.Default.Serialize(reportCommand ?? toolName, await sendOverride(toolName, pluginParams));

            var requestId = taskCtx?.TaskId ?? Guid.NewGuid().ToString("N");
            var sw = Stopwatch.StartNew();
            ServerLogger.Default.LogStart(requestId, toolName, inputParams);
            try
            {
                var call = Capture(toolName);
                await EnsureCatalogAsync(call);
                var resp = await Client.SendBoundAsync(toolName, pluginParams, requestId, call, bindTask: taskCtx != null);
                sw.Stop();
                ServerLogger.Default.LogFinish(requestId, toolName, resp.Ok, sw.ElapsedMilliseconds, resp.Error);
                return AgentReportReminder.Default.Serialize(reportCommand ?? toolName, resp);
            }
            catch (Exception ex)
            {
                sw.Stop();
                ServerLogger.Default.LogFinish(requestId, toolName, false, sw.ElapsedMilliseconds, ex.Message);
                throw;
            }
        }

        internal static async Task<McpResponse> SendRaw(string toolName, object pluginParams, string requestId = null)
        {
            if (ReadOnlyPolicy.IsBlocked(toolName, ServerState.Config))
                return new McpResponse { Ok = false, Error = ServerState.ReadOnlyMessage(toolName) };

            if (SendCodePolicy.IsBlocked(toolName, pluginParams, ServerState.Config))
                return new McpResponse { Ok = false, Error = SendCodePolicy.Refusal };

            if (IsToolBakerCommand(toolName))
            {
                var bakerRefusal = ToolBakerRefusal(toolName, ServerState.Config);
                if (bakerRefusal != null)
                    return new McpResponse { Ok = false, Error = bakerRefusal };
            }

            var taskCtx = DwgTaskContext.Current;
            taskCtx?.ThrowIfPreDispatchCancelled();

            var sendOverride = SendOverride;
            if (sendOverride != null)
                return await sendOverride(toolName, pluginParams);

            var call = Capture(toolName);
            await EnsureCatalogAsync(call);
            return await Client.SendBoundAsync(toolName, pluginParams, requestId ?? taskCtx?.TaskId, call, bindTask: taskCtx != null);
        }

        internal static bool IsToolBakerCommand(string command)
        {
            var normalized = command?.Trim();
            if (normalized != null && normalized.StartsWith("dwg_", StringComparison.OrdinalIgnoreCase))
                normalized = normalized.Substring(4);
            return string.Equals(normalized, "apply_bake", StringComparison.OrdinalIgnoreCase)
                || string.Equals(normalized, "run_baked_tool", StringComparison.OrdinalIgnoreCase)
                || string.Equals(normalized, "list_baked_tools", StringComparison.OrdinalIgnoreCase)
                || string.Equals(normalized, "list_bake_suggestions", StringComparison.OrdinalIgnoreCase)
                || string.Equals(normalized, "accept_bake_suggestion", StringComparison.OrdinalIgnoreCase)
                || string.Equals(normalized, "dismiss_bake_suggestion", StringComparison.OrdinalIgnoreCase)
                || string.Equals(normalized, "create_bake_issue_draft", StringComparison.OrdinalIgnoreCase);
        }

        internal static string ToolBakerRefusal(string toolName, DwgMcpConfig config)
        {
            if (config?.IsConfigCorrupt == true)
                return ServerState.ReadOnlyMessage(toolName);
            if (!(config?.EnableToolbakerOrDefault ?? true))
                return $"TOOLBAKER_DISABLED: Tool '{toolName}' is disabled by --disable-toolbaker or BIMWRIGHT_DWG_ENABLE_TOOLBAKER.";
            return null;
        }

        private static TargetCall Capture(string command)
        {
            try { return Client.Capture(command); }
            catch (InvalidOperationException ex) when (ex.Message.StartsWith("TARGET_", StringComparison.Ordinal)
                || ex.Message.StartsWith("DOCUMENT_", StringComparison.Ordinal)
                || ex.Message.StartsWith("AMBIGUOUS_TARGET:", StringComparison.Ordinal)
                || ex.Message.StartsWith(ClientSandbox.Code + ":", StringComparison.Ordinal))
            {
                // The SDK hides ordinary exception messages. Only routing refusals
                // are exposed so clients can select/reverify the intended target.
                throw new McpException(ErrorSanitizer.Sanitize(ex.Message));
            }
        }

        /// <summary>
        /// One catalog push per discovery token. A failed push is retried on the
        /// next call, up to MaxCatalogAttempts — older plugins that do not know
        /// set_tool_catalog would otherwise cost an extra round-trip per call.
        /// The real tool call still runs when the push fails.
        /// </summary>
        private static async Task EnsureCatalogAsync(TargetCall call)
        {
            var discovery = call.Discovery;

            var key = (discovery.Token ?? string.Empty)
                + "|" + (discovery.Transport ?? string.Empty)
                + "|" + (discovery.Port?.ToString() ?? string.Empty)
                + "|" + (discovery.PipeName ?? string.Empty);
            lock (CatalogGate)
            {
                if (string.Equals(_catalogKey, key, StringComparison.Ordinal))
                    return;
                if (string.Equals(_catalogAttemptedKey, key, StringComparison.Ordinal)
                    && _catalogAttempts >= MaxCatalogAttempts)
                    return;
            }

            var pushed = false;
            try
            {
                var payload = ToolCatalogBuilder.Build(ServerState.EnabledToolTypes,
                    ServerState.Config?.EnableSendCodeOrDefault ?? true, ServerState.IsReadOnly);
                var response = await Client.SendBoundAsync("set_tool_catalog", payload, null, call, bindTask: false);
                pushed = response != null && response.Ok;
                if (!pushed)
                    ServerLogger.Default.LogFinish("catalog", "set_tool_catalog", false, 0, response?.Error);
            }
            catch (Exception ex)
            {
                ServerLogger.Default.LogFinish("catalog", "set_tool_catalog", false, 0, ex.Message);
            }

            lock (CatalogGate)
            {
                if (pushed)
                {
                    _catalogKey = key;
                    _catalogAttemptedKey = key;
                    _catalogAttempts = 0;
                }
                else if (string.Equals(_catalogAttemptedKey, key, StringComparison.Ordinal))
                {
                    _catalogAttempts++;
                }
                else
                {
                    _catalogAttemptedKey = key;
                    _catalogAttempts = 1;
                }
            }
        }

    }
}
