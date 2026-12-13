using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipelines;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Autodesk.AutoCAD.ApplicationServices;
using Bimwright.Dwg.Plugin;
using Bimwright.Dwg.Plugin.Handlers;
using Bimwright.Dwg.Server;
using Bimwright.Dwg.Server.Bake;
using Bimwright.Dwg.Server.Tools;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Bimwright.Dwg.Tests
{
    /// <summary>
    /// Owner decision Q2 through the real MCP surface (Program.RegisterMcpSurface), PluginClient and loopback TCP.
    /// Host A runs the real plugin dispatcher, target guard and DocumentInvoker on an AutoCAD main thread made of
    /// the test doubles, with this test process as its AutoCAD identity. Host B is a scripted plugin that can fail
    /// verification in each way the gateway knows.
    /// FC-TGT-01 / FC-TGT-03: when verification of B fails, A stays exactly as it was (instance, confirmed drawing,
    /// generation), the refusal says so with isError=true, and nothing more reaches B.
    /// FC-DOC-04 / FC-DOC-05: after the confirmed drawing changed, reads and state calls still run; a write is
    /// refused with DOCUMENT_CHANGED before its handler until dwg_switch_target(verify=true) confirms the drawing.
    /// </summary>
    [Collection("Script handlers")]
    public sealed class SwitchVerificationProtocolTests : IDisposable
    {
        private static readonly DateTime StartB = new DateTime(2026, 12, 13, 9, 0, 0, DateTimeKind.Utc);
        private const string DocB = "doc-b";

        private readonly string _root = Path.Combine(Path.GetTempPath(), "dwg-switch-verification-" + Guid.NewGuid().ToString("N"));
        private readonly DwgMcpConfig _oldConfig = ServerState.Config;
        private readonly IReadOnlyList<Type> _oldEnabledTypes = ServerState.EnabledToolTypes;
        private readonly PluginClient _oldClient = ToolGateway.Client;
        private readonly Func<string, object, Task<McpResponse>> _oldSendOverride = ToolGateway.SendOverride;
        private readonly BakePaths _oldBakePaths = ToolBakerTools.PathsOverride;
        private readonly string _oldClientName = PluginClient.ClientName;
        private readonly string _oldDiagnostics = DiagnosticLog.LocalAppDataOverride;
        private readonly DocumentCollection _oldDocuments = Application.DocumentManager;

        // Host A's AutoCAD session: two open drawings, A1 active at the start.
        private readonly Document _drawingA1 = new Document { Name = "a1.dwg" };
        private readonly Document _drawingA2 = new Document { Name = "a2.dwg" };
        private readonly int _pidA = Environment.ProcessId;
        private readonly DateTime _startA;
        private readonly int _pidB;

        public SwitchVerificationProtocolTests()
        {
            Directory.CreateDirectory(_root);
            DiagnosticLog.LocalAppDataOverride = _root;
            ToolBakerTools.PathsOverride = new BakePaths(_root);
            ToolGateway.SendOverride = null;
            using var self = Process.GetCurrentProcess();
            _startA = self.StartTime.ToUniversalTime();
            _pidB = _pidA + 4;
            var documents = new DocumentCollection { MdiActiveDocument = _drawingA1 };
            documents.Documents.AddRange(new[] { _drawingA1, _drawingA2 });
            Application.DocumentManager = documents;
        }

        public void Dispose()
        {
            DiagnosticLog.Flush(5000);
            Application.DocumentManager = _oldDocuments;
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

        private string IdA1 => DocumentTargetGuard.Id(_drawingA1);
        private string IdA2 => DocumentTargetGuard.Id(_drawingA2);

        // FC-TGT-01: with no binding, a verified switch binds B with B's drawing; the next write goes to B only.
        [Fact]
        public Task FC_TGT_01_unbound_switch_to_B_verifies_and_binds_B_with_its_drawing() => RunAsync("healthy", async s =>
        {
            var before = await s.CurrentTargetAsync();
            Assert.Equal("none", before.Value<string>("state"));
            Assert.Equal(0, before.Value<long>("generation"));

            var (reply, body) = await s.CallAsync("dwg_switch_target", SwitchArgs(_pidB));

            AssertOk(reply, body);
            var current = await s.CurrentTargetAsync();
            Assert.True(JToken.DeepEquals(body["result"], current), current.ToString());
            Assert.Equal("bound", current.Value<string>("state"));
            Assert.Equal(1, current.Value<long>("generation"));
            Assert.Equal(_pidB, current.Value<int>("pid"));
            Assert.Equal(StartB, current.Value<DateTime>("process_start_utc"));
            Assert.True(current.Value<bool>("selection_confirmed"));
            Assert.Equal(DocB, current.Value<string>("document_id"));
            Assert.Equal(new[] { "health" }, s.B.Commands());

            var (write, writeBody) = await s.CallAsync("dwg_create_line", LineArgs());

            AssertOk(write, writeBody);
            var sent = s.B.Requests.Last();
            Assert.Equal("create_line", sent.Value<string>("cmd"));
            Assert.Equal(_pidB, sent["target"].Value<int>("pid"));
            Assert.Equal(DocB, sent["target"].Value<string>("document_id"));
            Assert.True(sent["target"].Value<bool>("selection_confirmed"));
            Assert.Empty(s.A.Wire.Requests);
            Assert.True(JToken.DeepEquals(current, await s.CurrentTargetAsync()));
        });

        // FC-TGT-01 / FC-TGT-03: A is confirmed, the agent leaves it with rebind=true and B cannot be verified.
        // A, its confirmed drawing and its generation stay; no command reaches B after the failure; the next write
        // and read still go to A. The older-plugin rows are the pairing refusal (FC-TGT-01 with an old plugin on B).
        [Theory]
        [InlineData("unreachable", "TARGET_VERIFICATION_FAILED:", 0)]
        [InlineData("connection_dropped", "TARGET_VERIFICATION_FAILED:", 1)]
        [InlineData("health_timeout", "TARGET_VERIFICATION_FAILED:", 1)]
        [InlineData("health_busy", "TARGET_VERIFICATION_FAILED:", 1)]
        [InlineData("older_plugin_without_target_guard", "PAIRING_REQUIRED:", 1)]
        [InlineData("older_plugin_without_health", "PAIRING_REQUIRED:", 1)]
        [InlineData("other_process_identity", "TARGET_CHANGED:", 1)]
        [InlineData("drawing_not_confirmable", "DOCUMENT_CHANGED:", 1)]
        public Task FC_TGT_01_FC_TGT_03_failed_verification_of_B_keeps_A_its_drawing_and_generation(
            string failure, string code, int probesAtB) => RunAsync(failure, async s =>
        {
            var before = await ConfirmAAsync(s);
            var handled = s.A.Handled.Count;

            var (reply, body) = await s.CallAsync("dwg_switch_target", SwitchArgs(_pidB, rebind: true,
                expectedDocumentId: failure == "drawing_not_confirmable" ? "reviewed-other-drawing" : null));

            Assert.True(reply.IsError, body.ToString());
            Assert.False(body.Value<bool>("ok"));
            var error = body.Value<string>("error");
            Assert.StartsWith(code, error, StringComparison.Ordinal);
            Assert.Contains("previous binding was preserved", error, StringComparison.OrdinalIgnoreCase);
            Assert.True(JToken.DeepEquals(before, await s.CurrentTargetAsync()), "The failed switch changed the binding.");
            var requestsAtB = s.B?.Requests.Count ?? 0;
            var connectionsAtB = s.B?.Connections ?? 0;
            Assert.Equal(probesAtB, requestsAtB);
            Assert.Equal(Enumerable.Repeat("health", probesAtB), s.B?.Commands() ?? Array.Empty<string>());

            var (write, writeBody) = await s.CallAsync("dwg_create_line", LineArgs());
            var (read, readBody) = await s.CallAsync("dwg_get_drawing_info");

            AssertOk(write, writeBody);
            AssertOk(read, readBody);
            Assert.Equal(new[] { "create_line@" + IdA1, "get_drawing_info@" + IdA1 }, s.A.Handled.Skip(handled));
            var sentWrite = s.A.Wire.Requests.Last(request => request.Value<string>("cmd") == "create_line");
            Assert.Equal(_pidA, sentWrite["target"].Value<int>("pid"));
            Assert.Equal(IdA1, sentWrite["target"].Value<string>("document_id"));
            Assert.True(sentWrite["target"].Value<bool>("selection_confirmed"));
            Assert.Equal(requestsAtB, s.B?.Requests.Count ?? 0);
            Assert.Equal(connectionsAtB, s.B?.Connections ?? 0);
            Assert.True(JToken.DeepEquals(before, await s.CurrentTargetAsync()), "The binding changed after the failed switch.");
        });

        // FC-DOC-02: re-verifying A with its drawing unchanged keeps A and its drawing (an accepted switch is a new
        // generation); writes still run on that drawing.
        [Fact]
        public Task FC_DOC_02_same_pid_reverification_with_unchanged_drawing_keeps_A_and_its_drawing() => RunAsync("healthy", async s =>
        {
            var before = await ConfirmAAsync(s);

            var (reply, body) = await s.CallAsync("dwg_switch_target", SwitchArgs(_pidA));

            AssertOk(reply, body);
            var current = await s.CurrentTargetAsync();
            Assert.True(JToken.DeepEquals(body["result"], current), current.ToString());
            foreach (var key in new[] { "state", "target", "target_id", "pid", "process_start_utc", "selection_confirmed",
                         "document_id", "document_title", "expected_document_id" })
                Assert.True(JToken.DeepEquals(before[key], current[key]), key + " changed: " + current);
            Assert.True(current.Value<long>("generation") > before.Value<long>("generation"));

            var (write, writeBody) = await s.CallAsync("dwg_create_line", LineArgs());

            AssertOk(write, writeBody);
            Assert.Equal("create_line@" + IdA1, s.A.Handled.Last());
            Assert.Empty(s.B.Requests);
        });

        // FC-DOC-04: re-verifying A after another drawing became active, without rebind or expected_document_id,
        // is refused; A keeps its drawing and generation and its writes stay refused before the handler.
        [Fact]
        public Task FC_DOC_04_same_pid_reverification_after_a_drawing_change_is_refused_and_keeps_A_its_drawing_and_generation()
            => RunAsync("healthy", async s =>
        {
            var before = await ConfirmAAsync(s);
            Application.DocumentManager.MdiActiveDocument = _drawingA2; // The user switches drawings in AutoCAD.

            var (reply, body) = await s.CallAsync("dwg_switch_target", SwitchArgs(_pidA));

            Assert.True(reply.IsError, body.ToString());
            var error = body.Value<string>("error");
            Assert.StartsWith("DOCUMENT_CHANGED:", error, StringComparison.Ordinal);
            Assert.Contains("previous binding was preserved", error, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("observed document_id=" + JsonConvert.SerializeObject(IdA2), error, StringComparison.Ordinal);
            Assert.True(JToken.DeepEquals(before, await s.CurrentTargetAsync()), "The refused re-verification changed the binding.");
            var handled = s.A.Handled.Count;

            var (write, writeBody) = await s.CallAsync("dwg_create_line", LineArgs());

            Assert.True(write.IsError, writeBody.ToString());
            Assert.StartsWith("DOCUMENT_CHANGED:", writeBody.Value<string>("error"), StringComparison.Ordinal);
            Assert.Equal(handled, s.A.Handled.Count);
            Assert.Equal("create_line", s.A.Wire.Requests.Last().Value<string>("cmd"));
            Assert.True(JToken.DeepEquals(before, await s.CurrentTargetAsync()));
        });

        // FC-DOC-04 / FC-DOC-05: with another drawing active, reads and state calls run on that drawing and report
        // it; a write reaches AutoCAD and is refused with DOCUMENT_CHANGED before its handler; after
        // dwg_switch_target(verify=true) confirms the drawing (expected_document_id or rebind=true) the write runs.
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public Task FC_DOC_04_FC_DOC_05_changed_drawing_runs_reads_and_refuses_writes_until_switch_target_verifies_it(
            bool confirmWithExpectedDocumentId) => RunAsync("healthy", async s =>
        {
            var before = await ConfirmAAsync(s);
            Application.DocumentManager.MdiActiveDocument = _drawingA2; // The user switches drawings in AutoCAD.
            var handled = s.A.Handled.Count;

            foreach (var tool in new[] { "dwg_get_drawing_info", "dwg_list_layers" })
            {
                var (read, readBody) = await s.CallAsync(tool);
                AssertOk(read, readBody, tool);
                Assert.Equal(IdA2, readBody["_target"]?.Value<string>("document_id"));
            }
            Assert.Equal(new[] { "get_drawing_info@" + IdA2, "list_layers@" + IdA2 }, s.A.Handled.Skip(handled));

            var (documents, documentsBody) = await s.CallAsync("dwg_list_open_documents");
            AssertOk(documents, documentsBody);
            Assert.Equal(IdA2, documentsBody["result"]["documents"].Single(d => d.Value<bool>("active")).Value<string>("document_id"));

            var (health, healthBody) = await s.CallAsync("dwg_health");
            AssertOk(health, healthBody);
            Assert.Equal(IdA2, healthBody["target"].Value<string>("document_id"));
            Assert.True(JToken.DeepEquals(before, healthBody["binding"]), healthBody["binding"]?.ToString());
            Assert.True(JToken.DeepEquals(before, await s.CurrentTargetAsync()), "A read changed the binding.");

            var handledBeforeWrite = s.A.Handled.Count;
            var (refused, refusedBody) = await s.CallAsync("dwg_create_line", LineArgs());

            Assert.True(refused.IsError, refusedBody.ToString());
            Assert.StartsWith("DOCUMENT_CHANGED:", refusedBody.Value<string>("error"), StringComparison.Ordinal);
            Assert.Equal(handledBeforeWrite, s.A.Handled.Count);
            var sent = s.A.Wire.Requests.Last();
            Assert.Equal("create_line", sent.Value<string>("cmd"));
            Assert.Equal(IdA1, sent["target"].Value<string>("document_id"));

            var (confirmed, confirmedBody) = await s.CallAsync("dwg_switch_target", confirmWithExpectedDocumentId
                ? SwitchArgs(_pidA, expectedDocumentId: IdA2)
                : SwitchArgs(_pidA, rebind: true));

            AssertOk(confirmed, confirmedBody);
            var current = await s.CurrentTargetAsync();
            Assert.Equal(_pidA, current.Value<int>("pid"));
            Assert.True(current.Value<bool>("selection_confirmed"));
            Assert.Equal(IdA2, current.Value<string>("document_id"));

            var (write, writeBody) = await s.CallAsync("dwg_create_line", LineArgs());

            AssertOk(write, writeBody);
            Assert.Equal("create_line@" + IdA2, s.A.Handled.Last());
            Assert.Empty(s.B.Requests);
        });

        private async Task<JObject> ConfirmAAsync(Session s)
        {
            var (reply, body) = await s.CallAsync("dwg_switch_target", SwitchArgs(_pidA));
            AssertOk(reply, body);
            var current = await s.CurrentTargetAsync();
            Assert.True(JToken.DeepEquals(body["result"], current), current.ToString());
            Assert.Equal("bound", current.Value<string>("state"));
            Assert.Equal(_pidA, current.Value<int>("pid"));
            Assert.True(current.Value<bool>("selection_confirmed"));
            Assert.Equal(IdA1, current.Value<string>("document_id"));
            return current;
        }

        private static Dictionary<string, object> SwitchArgs(int pid, bool rebind = false, string expectedDocumentId = null)
        {
            var args = new Dictionary<string, object> { ["target"] = "pid:" + pid, ["verify"] = true, ["rebind"] = rebind };
            if (expectedDocumentId != null) args["expected_document_id"] = expectedDocumentId;
            return args;
        }

        private static Dictionary<string, object> LineArgs() => new Dictionary<string, object>
        {
            ["start"] = "{\"x\":0,\"y\":0,\"z\":0}", ["end"] = "{\"x\":10,\"y\":0,\"z\":0}"
        };

        private async Task RunAsync(string hostB, Func<Session, Task> body)
        {
            var tokenA = "switch-a-" + Guid.NewGuid().ToString("N");
            using var main = new AutoCadMainThread();
            using var a = new HostA(tokenA);
            WireHost b = null;
            if (hostB != "unreachable")
                b = new WireHost("HostB", (_, request) => RespondB(hostB, request, () => b.Stopping.WaitOne()));
            try
            {
                var infoA = Discovery(_pidA, _startA, a.Wire.Port, tokenA);
                var infoB = Discovery(_pidB, StartB, b?.Port ?? ClosedPort(), "switch-b-" + Guid.NewGuid().ToString("N"));
                var cfg = new DwgMcpConfig { Toolsets = new List<string> { "all" }, EnableCallLog = false, EnableChangeHistory = false };
                ServerState.Config = cfg;
                ToolGateway.Client = new PluginClient(() => infoA,
                    selector => selector == "pid:" + _pidB ? infoB : infoA,
                    pid => pid == _pidA ? _startA : pid == _pidB ? StartB : (DateTime?)null);
                AuthToken.RootOverride.Value = _root; // Flows into the in-process server; never the user's discovery files.

                var builder = Host.CreateEmptyApplicationBuilder(null);
                builder.Logging.ClearProviders();
                var c2s = new Pipe();
                var s2c = new Pipe();
                var mcp = builder.Services
                    .AddMcpServer(Program.ConfigureMcpServerOptions)
                    .WithStreamServerTransport(c2s.Reader.AsStream(), s2c.Writer.AsStream());
                Program.RegisterMcpSurface(mcp, ToolsetFilter.Resolve(cfg), cfg, null);

                // Above PluginClient's 20 s verification and 30 s request timeouts.
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
                using var app = builder.Build();
                await app.StartAsync(cts.Token);
                try
                {
                    var options = new McpClientOptions { ClientInfo = new Implementation { Name = "switch-verification-tests", Version = "1" } };
                    await using var client = await McpClient.CreateAsync(
                        new StreamClientTransport(c2s.Writer.AsStream(), s2c.Reader.AsStream()), options, cancellationToken: cts.Token);
                    await body(new Session(client, cts.Token, a, b));
                }
                finally
                {
                    await app.StopAsync(TimeSpan.FromSeconds(5));
                }
            }
            finally
            {
                b?.Dispose();
            }
        }

        private string RespondB(string behaviour, JObject request, Action hang)
        {
            var cmd = request.Value<string>("cmd");
            if (cmd != "health") return Reply(request, new JObject { ["ok"] = true, ["cmd"] = cmd, ["pid"] = _pidB });
            switch (behaviour)
            {
                case "connection_dropped":
                    return null;
                case "health_timeout":
                    hang();
                    return null;
                case "health_busy":
                    return Reply(request, new JObject
                    {
                        ["ok"] = false, ["healthy"] = false, ["state_probe"] = "busy",
                        ["error"] = new JObject { ["code"] = "UI_BUSY", ["message"] = "AutoCAD main thread is busy; document state was not observed." }
                    });
                case "older_plugin_without_target_guard":
                    return Reply(request, new JObject { ["ok"] = true, ["healthy"] = true });
                case "older_plugin_without_health":
                    return new JObject { ["id"] = request["id"], ["ok"] = false, ["error"] = "unknown command: health" }.ToString(Formatting.None);
                default:
                    return Reply(request, new JObject
                    {
                        ["ok"] = true, ["healthy"] = true,
                        ["target"] = new JObject
                        {
                            ["protocol"] = 1, ["pid"] = _pidB,
                            ["process_start_utc"] = behaviour == "other_process_identity" ? StartB.AddMinutes(1) : StartB,
                            ["document_id"] = DocB, ["document_title"] = "b.dwg"
                        }
                    });
            }
        }

        private static string Reply(JObject request, JObject result)
            => new JObject { ["id"] = request["id"], ["ok"] = true, ["result"] = result }.ToString(Formatting.None);

        private static DiscoveryInfo Discovery(int pid, DateTime start, int port, string token) => new DiscoveryInfo
        {
            SchemaVersion = 3, AcadYear = 2024, Target = "2024", Version = "2024", Transport = "tcp", Host = "127.0.0.1",
            Port = port, Token = token, Pid = pid, ProcessStartUtc = start, TargetId = "acad-2024-" + pid
        };

        private static int ClosedPort()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return port;
        }

        private static JObject Body(CallToolResult result)
            => JObject.Parse(result.Content.OfType<TextContentBlock>().First().Text);

        private static void AssertOk(CallToolResult reply, JObject body, string label = null)
            => Assert.True(reply.IsError != true && body.Value<bool?>("ok") == true, (label == null ? "" : label + ": ") + body);

        private sealed class Session
        {
            private readonly McpClient _client;
            private readonly CancellationToken _ct;
            internal HostA A { get; }
            internal WireHost B { get; }

            internal Session(McpClient client, CancellationToken ct, HostA a, WireHost b)
            {
                _client = client;
                _ct = ct;
                A = a;
                B = b;
            }

            internal async Task<(CallToolResult Reply, JObject Body)> CallAsync(string tool, Dictionary<string, object> args = null)
            {
                var reply = await _client.CallToolAsync(tool, args ?? new Dictionary<string, object>(), cancellationToken: _ct);
                return (reply, Body(reply));
            }

            internal async Task<JObject> CurrentTargetAsync()
            {
                var (reply, body) = await CallAsync("dwg_get_current_target");
                AssertOk(reply, body);
                return (JObject)body["result"];
            }
        }

        /// <summary>
        /// AutoCAD plugin A: the production CommandDispatcher with its default target guard
        /// (DocumentTargetGuard.CheckInstance) and invokers (DocumentInvoker.InvokeSession / Invoke), so the
        /// drawing check runs on the AutoCAD main thread right before the handler. Handlers record the drawing
        /// they ran on.
        /// </summary>
        private sealed class HostA : IDisposable
        {
            internal ConcurrentQueue<string> Handled { get; } = new ConcurrentQueue<string>();
            internal WireHost Wire { get; }

            internal HostA(string token)
            {
                var commands = new Dictionary<string, IAcadCommand>(StringComparer.Ordinal)
                {
                    ["get_drawing_info"] = new RecordingCommand("get_drawing_info", Handled),
                    ["list_layers"] = new RecordingCommand("list_layers", Handled),
                    ["create_line"] = new RecordingCommand("create_line", Handled),
                    ["list_open_documents"] = new ListOpenDocumentsHandler()
                };
                var dispatcher = new CommandDispatcher(token, isAccepting: () => true, commands: commands, readHealth: ReadHealth);
                // The tool catalog push is answered here so the shared catalog store is left untouched.
                Wire = new WireHost("HostA", (line, request) => request.Value<string>("cmd") == "set_tool_catalog"
                    ? Reply(request, new JObject { ["accepted"] = 0 })
                    : dispatcher.Dispatch(line));
            }

            // Same shape as HealthHandler.Read: observe the active drawing on the main thread, never lock it.
            private static CommandResult ReadHealth() => CommandResult.Success(HealthSnapshot.Capture(
                new JObject { ["host_year"] = 2024, ["process_id"] = Environment.ProcessId },
                () => DocumentInvoker.InvokeHostQuery(() =>
                {
                    var doc = Application.DocumentManager.MdiActiveDocument;
                    return new JObject
                    {
                        ["has_active_document"] = doc != null,
                        ["document_title"] = doc?.Name,
                        ["target"] = DocumentTargetGuard.Capture(doc),
                        ["is_quiescent"] = true
                    };
                })));

            public void Dispose() => Wire.Dispose();
        }

        private sealed class RecordingCommand : IAcadCommand
        {
            private readonly ConcurrentQueue<string> _handled;
            internal RecordingCommand(string name, ConcurrentQueue<string> handled) { Name = name; _handled = handled; }
            public string Name { get; }
            public string Description => Name;
            public CommandSchema Schema => null;

            public CommandResult Execute(Document doc, JToken parameters)
            {
                var documentId = DocumentTargetGuard.Id(doc);
                _handled.Enqueue(Name + "@" + documentId);
                return CommandResult.Success(new JObject { ["cmd"] = Name, ["document_id"] = documentId });
            }
        }

        /// <summary>The AutoCAD main thread: DocumentInvoker's queue runs on this thread's Idle events.</summary>
        private sealed class AutoCadMainThread : IDisposable
        {
            private readonly ManualResetEventSlim _ready = new ManualResetEventSlim();
            private readonly Thread _thread;
            private volatile bool _stopping;

            internal AutoCadMainThread()
            {
                _thread = new Thread(() =>
                {
                    DocumentInvoker.Shutdown();
                    DocumentInvoker.Initialize();
                    _ready.Set();
                    while (!_stopping)
                    {
                        Application.RaiseIdle();
                        Thread.Sleep(1);
                    }
                }) { IsBackground = true, Name = "SwitchVerification.AutoCadMain" };
                _thread.Start();
                Assert.True(_ready.Wait(TimeSpan.FromSeconds(10)), "The AutoCAD main thread did not start.");
            }

            public void Dispose()
            {
                _stopping = true;
                _thread.Join(TimeSpan.FromSeconds(10));
                DocumentInvoker.Shutdown();
            }
        }

        /// <summary>
        /// Loopback NDJSON host on dedicated threads. Records every request; a null reply closes the connection
        /// without answering. Dispose stops the listener, closes connections and releases a hanging reply.
        /// </summary>
        private sealed class WireHost : IDisposable
        {
            private readonly TcpListener _listener;
            private readonly Func<string, JObject, string> _respond;
            private readonly CancellationTokenSource _stop = new CancellationTokenSource();
            private readonly object _gate = new object();
            private readonly List<TcpClient> _clients = new List<TcpClient>();
            private readonly List<Thread> _threads = new List<Thread>();
            private readonly string _name;
            private int _connections;

            internal ConcurrentQueue<JObject> Requests { get; } = new ConcurrentQueue<JObject>();
            internal int Connections => Volatile.Read(ref _connections);
            internal int Port { get; }
            internal WaitHandle Stopping => _stop.Token.WaitHandle;

            internal WireHost(string name, Func<string, JObject, string> respond)
            {
                _name = name;
                _respond = respond;
                _listener = new TcpListener(IPAddress.Loopback, 0);
                _listener.Start();
                Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
                StartThread(AcceptLoop, name + ".Accept");
            }

            internal string[] Commands() => Requests.Select(request => request.Value<string>("cmd")).ToArray();

            private void StartThread(ThreadStart body, string name)
            {
                var thread = new Thread(body) { IsBackground = true, Name = name };
                lock (_gate) _threads.Add(thread);
                thread.Start();
            }

            private void AcceptLoop()
            {
                while (!_stop.IsCancellationRequested)
                {
                    TcpClient client;
                    try { client = _listener.AcceptTcpClient(); }
                    catch (Exception) { return; } // The listener stopped.
                    lock (_gate)
                    {
                        if (_stop.IsCancellationRequested) { client.Dispose(); return; }
                        _clients.Add(client);
                    }
                    Interlocked.Increment(ref _connections);
                    StartThread(() => Serve(client), _name + ".Connection");
                }
            }

            private void Serve(TcpClient client)
            {
                try
                {
                    using var stream = client.GetStream();
                    using var reader = new StreamReader(stream, new UTF8Encoding(false));
                    using var writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true };
                    string line;
                    while ((line = reader.ReadLine()) != null)
                    {
                        var request = JObject.Parse(line);
                        Requests.Enqueue(request);
                        var reply = _respond(line, request);
                        if (reply == null) return;
                        writer.WriteLine(reply);
                    }
                }
                catch (Exception) { } // The gateway closed the connection or the host stopped.
                finally { client.Dispose(); }
            }

            public void Dispose()
            {
                _stop.Cancel();
                try { _listener.Stop(); } catch { }
                Thread[] threads;
                lock (_gate)
                {
                    foreach (var client in _clients) { try { client.Dispose(); } catch { } }
                    threads = _threads.ToArray();
                }
                foreach (var thread in threads) thread.Join(TimeSpan.FromSeconds(5));
            }
        }
    }
}
