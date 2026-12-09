using System.Threading.Tasks;
using Bimwright.Dwg.Server;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Xunit;
using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Text;
using System.Threading;

namespace Bimwright.Dwg.Tests
{
    [CollectionDefinition("Gateway client name", DisableParallelization = true)]
    public sealed class GatewayClientNameCollection { }

    [Collection("Gateway client name")]
    public class PluginClientTests
    {
        [Fact]
        public async Task Sends_request_and_receives_unicode_response()
        {
            using var fake = new FakePluginServer(line =>
            {
                var req = JsonConvert.DeserializeObject<McpRequest>(line);
                var resp = new McpResponse { Id = req.Id, Ok = true, Result = "建筑平面图" };
                return JsonConvert.SerializeObject(resp);
            });

            var client = new PluginClient(() => new DiscoveryInfo { Port = fake.Port, Token = "test" });
            var response = await client.SendAsync("ping", new { });

            Assert.True(response.Ok);
            Assert.Equal("建筑平面图", (string)response.Result);
        }

        [Fact]
        public async Task Sends_request_using_json_discovery_auth_token()
        {
            using var temp = new TempDiscoveryRoot();
            using var fake = new FakePluginServer(line =>
            {
                var req = JsonConvert.DeserializeObject<McpRequest>(line);
                Assert.Equal("json-token", req.Auth);
                return JsonConvert.SerializeObject(new McpResponse { Id = req.Id, Ok = true, Result = "ok" });
            });
            temp.WriteJson("2024", fake.Port, "json-token");

            var client = new PluginClient(() => AuthToken.Resolve("2024", temp.Root));
            var response = await client.SendAsync("ping", new { });

            Assert.True(response.Ok);
            Assert.Equal("ok", (string)response.Result);
        }

        [Fact]
        public async Task Preserves_explicit_request_id()
        {
            using var fake = new FakePluginServer(line =>
            {
                var req = JsonConvert.DeserializeObject<McpRequest>(line);
                Assert.Equal("req-123", req.Id);
                return JsonConvert.SerializeObject(new McpResponse { Id = req.Id, Ok = true, Result = "ok" });
            });

            var client = new PluginClient(() => new DiscoveryInfo { Port = fake.Port, Token = "test" });
            var response = await client.SendAsync("ping", new { }, "req-123");

            Assert.True(response.Ok);
            Assert.Equal("req-123", response.Id);
        }

        [Fact]
        public async Task Sends_request_over_named_pipe_transport()
        {
            // Regression test: SendStreamAsync used to wrap the transport
            // stream in a StreamWriter and a StreamReader without leaveOpen,
            // so both disposed the same NamedPipeClientStream. The second
            // Dispose threw ObjectDisposedException ("Cannot access a closed
            // pipe"), which SendAsync's catch turned into a false failure even
            // though the plugin had already answered successfully.
            using var fake = new FakeNamedPipeServer(line =>
            {
                var req = JsonConvert.DeserializeObject<McpRequest>(line);
                return JsonConvert.SerializeObject(new McpResponse { Id = req.Id, Ok = true, Result = "pong" });
            });

            var client = new PluginClient(() => new DiscoveryInfo
            {
                Transport = "pipe",
                PipeName = fake.PipeName,
                Token = "test"
            });

            var response = await client.SendAsync("ping", new { });

            Assert.True(response.Ok);
            Assert.Equal("pong", (string)response.Result);
        }

        [Fact]
        public async Task Sends_multiple_sequential_requests_over_named_pipe_transport()
        {
            using var fake = new FakeNamedPipeServer(line =>
            {
                var req = JsonConvert.DeserializeObject<McpRequest>(line);
                return JsonConvert.SerializeObject(new McpResponse { Id = req.Id, Ok = true, Result = "pong" });
            });

            var client = new PluginClient(() => new DiscoveryInfo
            {
                Transport = "pipe",
                PipeName = fake.PipeName,
                Token = "test"
            });

            for (var i = 0; i < 3; i++)
            {
                McpResponse response = null;
                for (var attempt = 0; attempt < 20; attempt++)
                {
                    response = await client.SendAsync("ping", new { }, "req-" + i);
                    if (response.Ok)
                        break;
                    await Task.Delay(30);
                }

                Assert.True(response.Ok, response.Error);
                Assert.Equal("pong", (string)response.Result);
            }
        }

        [Fact]
        public async Task Returns_error_response_when_plugin_unreachable()
        {
            var client = new PluginClient(() => new DiscoveryInfo { Port = 1, Token = "test" });
            var response = await client.SendAsync("ping", new { });

            Assert.False(response.Ok);
            Assert.Contains("plugin", response.Error, System.StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        // FC-TST-03
        public async Task Sends_client_name_on_wire_when_present_and_omits_when_blank()
        {
            var previous = PluginClient.ClientName;
            try
            {
                JObject captured = null;
                using var fake = new FakePluginServer(line =>
                {
                    captured = JObject.Parse(line);
                    return JsonConvert.SerializeObject(new McpResponse { Id = captured.Value<string>("id"), Ok = true, Result = "ok" });
                });

                var client = new PluginClient(() => new DiscoveryInfo { Port = fake.Port, Token = "test" });

                PluginClient.ClientName = "claude-code";
                Assert.True((await client.SendAsync("ping", new { })).Ok);
                Assert.Equal("claude-code", captured.Value<string>("client_name"));

                PluginClient.ClientName = null;
                Assert.True((await client.SendAsync("ping", new { })).Ok);
                Assert.Null(captured["client_name"]);

                PluginClient.ClientName = "   ";
                Assert.True((await client.SendAsync("ping", new { })).Ok);
                Assert.Null(captured["client_name"]);
            }
            finally
            {
                PluginClient.ClientName = previous;
            }
        }

        [Theory]
        [InlineData("2026-07-28")]
        [InlineData("2025-11-25")]
        // SDK-CLIENT-NAME, SDK-OLD-AND-NEW-CLIENT, FC-TST-03
        public async Task MCP_filter_records_the_client_name_and_forwards_it(string protocolVersion)
        {
            var previous = PluginClient.ClientName;
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var pipe = "dwg-client-name-" + Guid.NewGuid().ToString("N");
            using var input = new NamedPipeServerStream(pipe, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            using var output = new NamedPipeClientStream(".", pipe, PipeDirection.InOut, PipeOptions.Asynchronous);
            await Task.WhenAll(input.WaitForConnectionAsync(deadline.Token), output.ConnectAsync(deadline.Token));

            JObject wireRequest = null;
            using var fake = new FakePluginServer(line =>
            {
                wireRequest = JObject.Parse(line);
                return JsonConvert.SerializeObject(new McpResponse { Id = wireRequest.Value<string>("id"), Ok = true, Result = "ok" });
            });

            try
            {
                PluginClient.ClientName = null;
                var fixture = new ClientNameProbeTool(new PluginClient(() => new DiscoveryInfo { Port = fake.Port, Token = "test" }));
                var tool = McpServerTool.Create(typeof(ClientNameProbeTool).GetMethod(nameof(ClientNameProbeTool.Probe)), _ => fixture);
                var builder = Host.CreateApplicationBuilder();
                builder.Logging.ClearProviders();
                var mcp = builder.Services.AddMcpServer(Program.ConfigureMcpServerOptions).WithStreamServerTransport(input, input).WithTools(new[] { tool });
                mcp = ResponseBudget.Register(mcp, new DwgMcpConfig());
                mcp = ToolArgumentGuard.Register(mcp);
                using var host = builder.Build();
                await host.StartAsync(deadline.Token);

                await using var client = await McpClient.CreateAsync(
                    new StreamClientTransport(output, output),
                    new McpClientOptions
                    {
                        ProtocolVersion = protocolVersion,
                        ClientInfo = new Implementation { Name = "claude-code", Version = "2.1.330" }
                    },
                    cancellationToken: deadline.Token);

                Assert.Equal(protocolVersion, client.NegotiatedProtocolVersion);
                Assert.Equal("dwg-mcp", client.ServerInfo?.Name);
                Assert.Equal(Program.ServerInformationalVersion, client.ServerInfo?.Version);
                Assert.False(string.IsNullOrEmpty(client.ServerInstructions));
                Assert.True(Encoding.UTF8.GetByteCount(client.ServerInstructions) <= 2048);
                Assert.EndsWith(ServerInstructions.SafetyAndPermissions, client.ServerInstructions, StringComparison.Ordinal);
                // FB-GW-04: the exact feedback line reaches the client.
                Assert.Single(client.ServerInstructions.Split('\n'), line => line == ServerInstructionsTests.FeedbackLine);

                var tools = await client.ListToolsAsync(cancellationToken: deadline.Token);
                Assert.Contains("dwg_probe_client_name", tools.Select(t => t.Name));

                Assert.Null(PluginClient.ClientName);
                var response = await client.CallToolAsync("dwg_probe_client_name", cancellationToken: deadline.Token);
                Assert.False(response.IsError == true);
                Assert.Equal("claude-code", PluginClient.ClientName);
                Assert.Equal("claude-code", wireRequest?.Value<string>("client_name"));

                // SDK-CLIENT-NAME: every subsequent tools/call refreshes ClientName instead of relying on stale static state.
                PluginClient.ClientName = null;
                wireRequest = null;
                var second = await client.CallToolAsync("dwg_probe_client_name", cancellationToken: deadline.Token);
                Assert.False(second.IsError == true);
                Assert.Equal("claude-code", PluginClient.ClientName);
                Assert.Equal("claude-code", wireRequest?.Value<string>("client_name"));

                await client.DisposeAsync();
                await host.StopAsync(deadline.Token);
            }
            finally
            {
                PluginClient.ClientName = previous;
            }
        }

        [Fact]
        public async Task SendStreamAsync_returns_sanitized_error_on_malformed_and_over_depth_wire_json()
        {
            var overDepth = "{\"id\":\"d1\",\"ok\":true,\"result\":" + new string('[', 80) + "1" + new string(']', 80) + "}";
            foreach (var badWire in new[] { "{not-json", "[1,2,3]", "{\"id\":\"t1\",\"ok\":true} trailing", overDepth })
            {
                using var fake = new FakePluginServer(_ => badWire);
                var client = new PluginClient(() => new DiscoveryInfo { Port = fake.Port, Token = "test" });
                var response = await client.SendAsync("ping", new { }, "req-bad");
                Assert.False(response.Ok);
                Assert.StartsWith("unparseable response:", response.Error, StringComparison.Ordinal);
            }

            // Depth 68 is above Newtonsoft's default 64 but within MaxDepth=72 headroom.
            var withinHeadroom = "{\"id\":\"req-68\",\"ok\":true,\"result\":" + new string('[', 66) + "1" + new string(']', 66) + "}";
            using (var fake = new FakePluginServer(_ => withinHeadroom))
            {
                var client = new PluginClient(() => new DiscoveryInfo { Port = fake.Port, Token = "test" });
                var ok = await client.SendAsync("ping", new { }, "req-68");
                Assert.True(ok.Ok, ok.Error);
                Assert.Equal("req-68", ok.Id);
            }
        }

        [Fact]
        public async Task SwitchTargetAsync_converts_transport_and_parse_failures_to_structured_refusal_preserving_binding()
        {
            var start = new DateTime(2026, 10, 18, 1, 0, 0, DateTimeKind.Utc);
            using var goodHost = new FakePluginServer(line =>
            {
                var req = JObject.Parse(line);
                return new JObject
                {
                    ["id"] = req["id"], ["ok"] = true,
                    ["result"] = new JObject
                    {
                        ["ok"] = true,
                        ["target"] = new JObject
                        {
                            ["protocol"] = 1, ["pid"] = 100, ["process_start_utc"] = start, ["document_id"] = "doc-100"
                        }
                    }
                }.ToString(Formatting.None);
            });
            using var malformedHost = new FakePluginServer(_ => "{broken-json");

            var goodInfo = new DiscoveryInfo { Pid = 100, Target = "2024", TargetId = "acad-2024-100", ProcessStartUtc = start, Port = goodHost.Port, Token = "tok" };
            var deadInfo = new DiscoveryInfo { Pid = 200, Target = "2024", TargetId = "acad-2024-200", ProcessStartUtc = start, Port = 1, Token = "tok" };
            var badJsonInfo = new DiscoveryInfo { Pid = 300, Target = "2024", TargetId = "acad-2024-300", ProcessStartUtc = start, Port = malformedHost.Port, Token = "tok" };

            var client = new PluginClient(
                () => goodInfo,
                sel => sel == "pid:200" ? deadInfo : sel == "pid:300" ? badJsonInfo : goodInfo,
                _ => start);

            await client.SwitchTargetAsync("pid:100");
            var before = client.CurrentTarget;

            // Unreachable port (SocketException/IOException) must become InvalidOperationException (caught by MetaTools.SwitchTarget).
            var ioEx = await Assert.ThrowsAsync<InvalidOperationException>(() => client.SwitchTargetAsync("pid:200", rebind: true));
            Assert.StartsWith("TARGET_VERIFICATION_FAILED:", ioEx.Message, StringComparison.Ordinal);
            Assert.True(JToken.DeepEquals(before, client.CurrentTarget));

            // Malformed wire JSON must also refuse cleanly without leaking JsonException.
            var parseEx = await Assert.ThrowsAsync<InvalidOperationException>(() => client.SwitchTargetAsync("pid:300", rebind: true));
            Assert.StartsWith("TARGET_VERIFICATION_FAILED:", parseEx.Message, StringComparison.Ordinal);
            Assert.True(JToken.DeepEquals(before, client.CurrentTarget));
        }

        private sealed class ClientNameProbeTool
        {
            private readonly PluginClient _plugin;
            public ClientNameProbeTool(PluginClient plugin) => _plugin = plugin;

            [McpServerTool(Name = "dwg_probe_client_name", ReadOnly = true)]
            public async Task<string> Probe()
            {
                var response = await _plugin.SendAsync("ping", new { });
                return JsonConvert.SerializeObject(response);
            }
        }

        private sealed class TempDiscoveryRoot : IDisposable
        {
            public string Root { get; } = Path.Combine(Path.GetTempPath(), "dwg-plugin-client-" + Guid.NewGuid().ToString("N"));

            public TempDiscoveryRoot()
            {
                Directory.CreateDirectory(Path.Combine(Root, "dwg-mcp"));
            }

            public void WriteJson(string target, int port, string token)
            {
                var info = new DiscoveryInfo
                {
                    SchemaVersion = 2,
                    Target = target,
                    Version = target,
                    Transport = "tcp",
                    Host = "127.0.0.1",
                    Port = port,
                    Token = token,
                    Pid = Process.GetCurrentProcess().Id
                };
                File.WriteAllText(
                    Path.Combine(Root, "dwg-mcp", "acad-" + target + ".json"),
                    JsonConvert.SerializeObject(info));
            }

            public void Dispose()
            {
                try { Directory.Delete(Root, recursive: true); } catch { }
            }
        }
    }
}
