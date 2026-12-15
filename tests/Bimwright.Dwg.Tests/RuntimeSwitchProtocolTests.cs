using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Bimwright.Dwg.Server;
using ModelContextProtocol.Server;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Bimwright.Dwg.Tests
{
    /// <summary>Real stdio server, no Autodesk/client installation or host calls.</summary>
    public class RuntimeSwitchProtocolTests
    {
        [Theory]
        [InlineData("", 60, true, true)]
        [InlineData("--disable-send-code", 57, false, true)]
        [InlineData("--read-only --enable-send-code", 25, false, false)]
        [InlineData("--toolsets all", 84, true, true)]
        [InlineData("--toolsets all --disable-send-code", 81, false, true)]
        [InlineData("--toolsets all --read-only --enable-send-code", 31, false, false)]
        [InlineData("--toolsets all --disable-toolbaker", 78, true, true)]
        [InlineData("--toolsets query", 12, false, false)]
        [InlineData("--toolsets meta", 21, true, true)]
        [InlineData("--toolsets modify", 21, false, false)]
        [InlineData("--toolsets code", 5, true, true)]
        [InlineData("--toolsets meta,code", 21, true, true)]
        [InlineData("--toolsets meta --disable-send-code", 18, false, true)]
        [InlineData("--toolsets code --disable-send-code", 2, false, true)]
        [InlineData("--toolsets view --read-only", 3, false, false)]
        [InlineData("--toolsets block --read-only", 2, false, false)]
        [InlineData("--toolsets drawing --read-only", 1, false, false)]
        public async Task Tools_list_honors_switches_over_stdio(string flags, int count, bool code, bool lisp)
        {
            var root = Path.Combine(Path.GetTempPath(), "dwg-stdio-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            var start = new ProcessStartInfo("dotnet")
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardInputEncoding = new UTF8Encoding(false),
                StandardOutputEncoding = Encoding.UTF8
            };
            start.ArgumentList.Add(typeof(Program).Assembly.Location);
            start.ArgumentList.Add("--config");
            start.ArgumentList.Add(Path.Combine(root, "absent-config.json"));
            start.ArgumentList.Add("--disable-call-log");
            foreach (var flag in flags.Split(' ', StringSplitOptions.RemoveEmptyEntries)) start.ArgumentList.Add(flag);
            // Don't inherit the owner's runtime preferences. No discovery calls are
            // made: the only tools/call below is refused locally before dispatch.
            foreach (var key in start.Environment.Keys.Where(key => key.StartsWith("BIMWRIGHT_DWG_", StringComparison.OrdinalIgnoreCase)).ToArray())
                start.Environment.Remove(key);
            start.Environment["LOCALAPPDATA"] = root;
            using var process = Process.Start(start);
            var stderr = process.StandardError.ReadToEndAsync();
            try
            {
                var initialize = await Request(process, 1, "initialize", new
                {
                    protocolVersion = "2025-11-25",
                    capabilities = new { },
                    clientInfo = new { name = "dwg-offline-test", version = "1.0.0" }
                });
                Assert.Equal(Program.ServerInformationalVersion, initialize["result"]["serverInfo"]["version"].Value<string>());
                await process.StandardInput.WriteLineAsync("{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}");
                await process.StandardInput.FlushAsync();
                var listed = await Request(process, 2, "tools/list", new { });
                var names = ((JArray)listed["result"]["tools"]).Select(tool => tool.Value<string>("name")).ToArray();
                Assert.Equal(count, names.Length);
                Assert.Equal(code, names.Contains("dwg_send_code"));
                Assert.Equal(lisp, names.Contains("dwg_run_lisp"));
                var instructions = initialize["result"].Value<string>("instructions");
                Assert.Equal(names.Contains("dwg_report_task_result"),
                    instructions.Contains(ServerInstructions.Reporting, StringComparison.Ordinal));
                // INSTR-MAX-2KB, INSTR-SAFETY-BLOCK (FC-SRV-06), INSTR-MOVE-TO-TOOL, TOOL-ALWAYSLOAD on the wire for every flag combo.
                Assert.True(Encoding.UTF8.GetByteCount(instructions) <= 2048, $"{Encoding.UTF8.GetByteCount(instructions)} bytes for '{flags}'.");
                Assert.EndsWith(ServerInstructions.SafetyAndPermissions, instructions, StringComparison.Ordinal);
                // FB-GW-04: the exact feedback line is on the wire for every flag combo.
                Assert.Single(instructions.Split('\n'), line => line == ServerInstructionsTests.FeedbackLine);
                Assert.Contains("Use only registered tools", instructions, StringComparison.Ordinal);
                if (!names.Contains("dwg_switch_target"))
                    Assert.Contains("If switching is unavailable, start reads with --target pid:<PID>", instructions, StringComparison.Ordinal);
                if (!names.Contains("dwg_health"))
                    Assert.Contains("if available, call dwg_health(check_updates=true)", instructions, StringComparison.Ordinal);
                if (!names.Contains("dwg_switch_target") || !names.Contains("dwg_survey_change_impact"))
                    Assert.Contains("Include meta in writable mode if verification or survey is missing", instructions, StringComparison.Ordinal);
                var wireTools = (JArray)listed["result"]["tools"];
                Assert.All(wireTools, tool =>
                {
                    var desc = tool.Value<string>("description");
                    Assert.True(desc.Length <= 4096, $"{tool["name"]} description length {desc.Length} > 4096");
                    Assert.True(Encoding.UTF8.GetByteCount(desc) <= 4096, $"{tool["name"]} description bytes > 4096");
                    if (tool["inputSchema"]?["properties"] is JObject props)
                        foreach (var prop in props.Properties())
                        {
                            var pdesc = prop.Value.Value<string>("description") ?? "";
                            Assert.True(Encoding.UTF8.GetByteCount(pdesc) <= 2048,
                                $"{tool["name"]}.{prop.Name} description bytes > 2048");
                        }
                });
                // TOOL-ALWAYSLOAD: test the public contract independently of the registration allowlist.
                var alwaysLoadKeys = new[] { "anthropic/alwaysLoad", "antigravity/alwaysLoad" };
                var expectedAlwaysLoad = new[] { "dwg_health", "dwg_list_available_targets", "dwg_switch_target" }
                    .Where(names.Contains).ToArray();
                foreach (var alwaysLoadKey in alwaysLoadKeys)
                {
                    var actualAlwaysLoad = wireTools
                        .Where(t => t["_meta"]?[alwaysLoadKey] is { Type: JTokenType.Boolean } flag && flag.Value<bool>())
                        .Select(t => t.Value<string>("name"))
                        .OrderBy(n => n, StringComparer.Ordinal)
                        .ToArray();
                    Assert.Equal(expectedAlwaysLoad, actualAlwaysLoad);
                }
                var reportTool = wireTools.FirstOrDefault(t => t.Value<string>("name") == "dwg_report_task_result");
                if (reportTool != null)
                    foreach (var alwaysLoadKey in alwaysLoadKeys)
                        Assert.Null(reportTool["_meta"]?[alwaysLoadKey]);
                var healthTool = wireTools.FirstOrDefault(t => t.Value<string>("name") == "dwg_health");
                if (healthTool != null)
                    Assert.NotNull(healthTool["_meta"]?[HealthRuntimeInfo.ClientRuntimeMetadataKey]);
                var config = DwgMcpConfig.Load(flags.Split(' ', StringSplitOptions.RemoveEmptyEntries),
                    Path.Combine(root, "absent-config.json"), _ => null);
                var previousConfig = ServerState.Config;
                ServerState.Config = config;
                try
                {
                    // The plugin catalog is the list RegisterToolsets stored, not a second resolver pass.
                    var services = new ServiceCollection();
                    var register = typeof(Program).GetMethod("RegisterToolsets", BindingFlags.NonPublic | BindingFlags.Static);
                    Assert.NotNull(register);
                    register.Invoke(null, new object[] { services.AddMcpServer(), ToolsetFilter.Resolve(config) });
                    var pluginCatalog = ToolCatalogBuilder.Build(
                        ServerState.EnabledToolTypes, config.EnableSendCodeOrDefault, config.ReadOnlyOrDefault);
                    Assert.Equal(pluginCatalog["tools"].Select(tool => tool.Value<string>("name")).OrderBy(name => name),
                        names.OrderBy(name => name));
                }
                finally
                {
                    ServerState.EnabledToolTypes = Array.Empty<Type>();
                    ServerState.Config = previousConfig;
                }
                foreach (var tool in (JArray)listed["result"]["tools"])
                {
                    if (tool.Value<string>("name") == "dwg_send_code")
                    {
                        Assert.Null(tool["annotations"]);
                        Assert.Null(tool["_meta"]?["anthropic/requiresUserInteraction"]);
                        foreach (var alwaysLoadKey in alwaysLoadKeys)
                            Assert.Null(tool["_meta"]?[alwaysLoadKey]);
                        continue;
                    }
                    foreach (var hint in new[] { "readOnlyHint", "destructiveHint", "idempotentHint", "openWorldHint" })
                        Assert.Equal(JTokenType.Boolean, tool["annotations"]?[hint]?.Type);
                    Assert.Equal(tool.Value<string>("name") is "dwg_health" or "dwg_apply_unicode_style" or "dwg_attach_image",
                        tool["annotations"].Value<bool>("openWorldHint"));
                }
                if (flags.Contains("--read-only"))
                {
                    var unfilteredConfig = DwgMcpConfig.Load(flags.Split(' ', StringSplitOptions.RemoveEmptyEntries),
                        Path.Combine(root, "absent-config.json"), _ => null);
                    unfilteredConfig.ReadOnly = false;
                    var resolver = typeof(Program).GetMethod("ResolveToolTypesForRegistration", BindingFlags.NonPublic | BindingFlags.Static);
                    var allTypes = (System.Collections.Generic.IEnumerable<Type>)resolver.Invoke(null,
                        new object[] { ToolsetFilter.Resolve(unfilteredConfig), false });
                    var readNames = allTypes.SelectMany(type => type.GetMethods())
                        .Select(method => method.GetCustomAttribute<McpServerToolAttribute>())
                        .Where(tool => tool != null && tool.ReadOnly).Select(tool => tool.Name).OrderBy(name => name).ToArray();
                    Assert.Equal(readNames, names.OrderBy(name => name).ToArray());
                    Assert.All((JArray)listed["result"]["tools"], tool => Assert.True(tool["annotations"].Value<bool>("readOnlyHint")));
                    foreach (var blockedTool in new[] { "dwg_capture_view_image", "dwg_inspect_view_region", "dwg_restore_view",
                        "dwg_batch_execute", "dwg_run_baked_tool", "dwg_send_code", "dwg_open_drawing", "dwg_activate_document", "dwg_switch_target" })
                    {
                        await process.StandardInput.WriteLineAsync(JsonConvert.SerializeObject(new
                        { jsonrpc = "2.0", id = 10, method = "tools/call", @params = new { name = blockedTool, arguments = new { } } }));
                        await process.StandardInput.FlushAsync();
                        var refused = JObject.Parse(await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(20)));
                        Assert.Equal(10, refused.Value<int>("id"));
                        Assert.True(refused["error"] != null || refused["result"]?.Value<bool?>("isError") == true);
                    }
                }
                if (!code && lisp && names.Contains("dwg_batch_execute"))
                {
                    var blocked = await Request(process, 3, "tools/call", new
                    {
                        name = "dwg_batch_execute",
                        arguments = new { commands = "[{\"cmd\":\"create_line\"},{\"cmd\":\"send_code\",\"params\":{\"code\":\"return 1;\"}}]" }
                    });
                    var text = blocked["result"]["content"][0]["text"].Value<string>();
                    Assert.False(JObject.Parse(text).Value<bool>("ok"));
                    Assert.Contains("disabled", text);
                }
                process.StandardInput.Close();
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
                Assert.Equal(0, process.ExitCode);
                Assert.Empty(Directory.GetFiles(root, "*.jsonl", SearchOption.AllDirectories));
            }
            finally
            {
                if (!process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(); }
                await stderr;
                Directory.Delete(root, recursive: true);
            }
        }

        // SDK-UPGRADE, SDK-OLD-AND-NEW-CLIENT, SDK-TOOLS-SNAPSHOT: server/discover (MCP 2026-07-28) delivers versions,
        // serverInfo (_meta), tasks/skills extensions, <= 2 KB instructions ending with Safety & permissions, and tools/list metadata.
        [Theory]
        [InlineData("", 60)]
        [InlineData("--read-only", 25)]
        public async Task Server_discover_negotiates_2026_07_28_and_delivers_tools_over_stdio(string flags, int expectedCount)
        {
            var root = Path.Combine(Path.GetTempPath(), "dwg-discover-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            var start = new ProcessStartInfo("dotnet")
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardInputEncoding = new UTF8Encoding(false),
                StandardOutputEncoding = Encoding.UTF8
            };
            start.ArgumentList.Add(typeof(Program).Assembly.Location);
            start.ArgumentList.Add("--config");
            start.ArgumentList.Add(Path.Combine(root, "absent-config.json"));
            start.ArgumentList.Add("--disable-call-log");
            foreach (var flag in flags.Split(' ', StringSplitOptions.RemoveEmptyEntries)) start.ArgumentList.Add(flag);
            foreach (var key in start.Environment.Keys.Where(key => key.StartsWith("BIMWRIGHT_DWG_", StringComparison.OrdinalIgnoreCase)).ToArray())
                start.Environment.Remove(key);
            start.Environment["LOCALAPPDATA"] = root;
            using var process = Process.Start(start);
            var stderr = process.StandardError.ReadToEndAsync();
            try
            {
                var modernMeta = new JObject
                {
                    ["io.modelcontextprotocol/protocolVersion"] = "2026-07-28",
                    ["io.modelcontextprotocol/clientCapabilities"] = new JObject(),
                    ["io.modelcontextprotocol/clientInfo"] = new JObject { ["name"] = "dwg-modern-smoke", ["version"] = "1.0.0" }
                };

                var discover = await Request(process, 1, "server/discover", new JObject { ["_meta"] = modernMeta });
                var versions = ((JArray)discover["result"]["supportedVersions"]).Values<string>().ToArray();
                Assert.Contains("2026-07-28", versions);
                Assert.NotNull(discover["result"]?["capabilities"]?["tools"]);
                var extensions = discover["result"]?["capabilities"]?["extensions"] as JObject;
                Assert.NotNull(extensions?["io.modelcontextprotocol/tasks"]);
                Assert.NotNull(extensions?["io.modelcontextprotocol/skills"]);

                var serverInfo = discover["result"]?["_meta"]?["io.modelcontextprotocol/serverInfo"];
                Assert.Equal("dwg-mcp", serverInfo?.Value<string>("name"));
                Assert.Equal(Program.ServerInformationalVersion, serverInfo?.Value<string>("version"));

                var instructions = discover["result"].Value<string>("instructions");
                Assert.False(string.IsNullOrEmpty(instructions));
                Assert.True(Encoding.UTF8.GetByteCount(instructions) <= 2048);
                Assert.EndsWith(ServerInstructions.SafetyAndPermissions, instructions, StringComparison.Ordinal);
                // FB-GW-04: the exact feedback line is delivered via server/discover too.
                Assert.Single(instructions.Split('\n'), line => line == ServerInstructionsTests.FeedbackLine);

                var listed = await Request(process, 2, "tools/list", new JObject { ["_meta"] = modernMeta });
                var wireTools = (JArray)listed["result"]["tools"];
                var names = wireTools.Select(t => t.Value<string>("name")).ToArray();
                Assert.Equal(expectedCount, names.Length);
                Assert.Contains("dwg_health", names);
                Assert.Contains("dwg_get_workflow", names);
                // SDK-TOOLS-SNAPSHOT: verify deterministic wire registration order against a second list call.
                var listedAgain = await Request(process, 3, "tools/list", new JObject { ["_meta"] = modernMeta });
                var namesAgain = ((JArray)listedAgain["result"]["tools"]).Select(t => t.Value<string>("name")).ToArray();
                Assert.Equal(names, namesAgain);

                var expectedAlwaysLoad = new[] { "dwg_health", "dwg_list_available_targets", "dwg_switch_target" }
                    .Where(names.Contains).ToArray();
                foreach (var alwaysLoadKey in new[] { "anthropic/alwaysLoad", "antigravity/alwaysLoad" })
                {
                    var actualAlwaysLoad = wireTools
                        .Where(t => t["_meta"]?[alwaysLoadKey] is { Type: JTokenType.Boolean } flag && flag.Value<bool>())
                        .Select(t => t.Value<string>("name"))
                        .OrderBy(n => n, StringComparer.Ordinal)
                        .ToArray();
                    Assert.Equal(expectedAlwaysLoad, actualAlwaysLoad);
                }

                process.StandardInput.Close();
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
                Assert.Equal(0, process.ExitCode);
            }
            finally
            {
                if (!process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(); }
                await stderr;
                Directory.Delete(root, recursive: true);
            }
        }

        private static async Task<JObject> Request(Process process, int id, string method, object parameters)
        {
            await process.StandardInput.WriteLineAsync(JsonConvert.SerializeObject(new { jsonrpc = "2.0", id, method, @params = parameters }));
            await process.StandardInput.FlushAsync();
            while (true)
            {
                var line = await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(20));
                Assert.NotNull(line);
                var message = JObject.Parse(line); // Any non-JSON stdout fails.
                if (message.Value<int?>("id") == id)
                {
                    Assert.Null(message["error"]);
                    return message;
                }
            }
        }
    }
}
