using System;
using System.IO;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Bimwright.Dwg.Plugin;
using Bimwright.Dwg.Plugin.Reports.Model;
using Bimwright.Dwg.Server.Tools;

namespace Bimwright.Dwg.Server
{
    public class PluginClient
    {
        private readonly Func<DiscoveryInfo> _discoveryProvider;
        private readonly Func<string, DiscoveryInfo> _select;
        private readonly TargetBinding _binding;
        private readonly bool _verifyPipeServerPid;
        private readonly SemaphoreSlim _writeGate = new SemaphoreSlim(1, 1);
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);
        private static readonly SemaphoreSlim Calls = new SemaphoreSlim(TransportFraming.MaxConnections);
        internal static volatile string ClientName;
        private static readonly AsyncLocal<ClientContextBox> CurrentClientContext = new AsyncLocal<ClientContextBox>();

        /// <summary>Test seam invoked inside the write gate immediately before dispatching a task-bound command.</summary>
        internal Action BeforeWriteForTests { get; set; }

        private sealed class ClientContextBox
        {
            public readonly string Name;
            public ClientContextBox(string name) => Name = name;
        }

        private sealed class ClientContextScope : IDisposable
        {
            private readonly ClientContextBox _previous;
            public ClientContextScope(ClientContextBox previous) => _previous = previous;
            public void Dispose() => CurrentClientContext.Value = _previous;
        }

        internal static IDisposable BeginClientContext(string clientName)
        {
            var previous = CurrentClientContext.Value;
            var normalized = string.IsNullOrWhiteSpace(clientName) ? null : clientName;
            CurrentClientContext.Value = new ClientContextBox(normalized);
            return new ClientContextScope(previous);
        }

        internal static string ResolveCurrentClientName()
        {
            var box = CurrentClientContext.Value;
            if (box != null) return box.Name;
            var fallback = ClientName;
            return string.IsNullOrWhiteSpace(fallback) ? null : fallback;
        }

        public PluginClient(Func<DiscoveryInfo> discoveryProvider) : this(discoveryProvider, null, null) { }

        internal PluginClient(Func<DiscoveryInfo> discoveryProvider, Func<string, DiscoveryInfo> select, Func<int, DateTime?> processStart = null)
        {
            _discoveryProvider = discoveryProvider;
            _select = select ?? (_ => discoveryProvider());
            _binding = new TargetBinding(processStart);
            _verifyPipeServerPid = processStart == null;
        }

        public static PluginClient FromDiscoveryFile()
        {
            return new PluginClient(() => AuthToken.Resolve(ServerState.Config?.Target), target => AuthToken.Resolve(target));
        }

        internal JObject CurrentTarget => _binding.Snapshot();
        internal TargetCall Capture(string command) => _binding.Capture(_discoveryProvider, command);

        internal async Task<JObject> SwitchTargetAsync(string selector, bool verify = true, string expectedDocumentId = null, bool rebind = false)
        {
            try { selector = AuthToken.NormalizeTarget(selector); }
            catch (ArgumentException ex)
            {
                throw new ArgumentException(
                    AuthToken.InvalidTargetSelectorCode + ": Invalid target selector '" + (selector ?? string.Empty).Trim() + "'. Expected " + AuthToken.AcceptedTargetSelectorForms + ". The binding was not changed.",
                    ex);
            }
            var before = _binding.Generation;
            var candidate = _binding.Candidate(_select(selector));
            _binding.PrepareSwitch(before, candidate, selector, rebind, expectedDocumentId);
            JObject stamp = null;
            if (verify)
            {
                var id = Guid.NewGuid().ToString("N");
                McpResponse response;
                try
                {
                    response = await SendToAsync(candidate, "health", new JObject(), id, TimeSpan.FromSeconds(20), false);
                }
                catch (Exception ex) when (ex is IOException || ex is SocketException || ex is JsonException || ex is TimeoutException)
                {
                    throw new InvalidOperationException(
                        "TARGET_VERIFICATION_FAILED: could not reach target for health verification (" + ErrorSanitizer.Sanitize(ex.Message) + "). Previous binding was preserved.");
                }
                var health = response?.Result as JObject;
                stamp = health?["target"] as JObject;
                if (response?.Id == id && response.Ok == false
                    && response.Error?.StartsWith(ClientSandbox.Code + ":", StringComparison.Ordinal) == true)
                    throw new InvalidOperationException(response.Error);
                if (response?.Id == id && (response.Ok && health?.Value<bool?>("ok") == true && stamp?.Value<int?>("protocol") != 1
                    || !response.Ok && response.Error == "unknown command: health"))
                    throw new InvalidOperationException("PAIRING_REQUIRED: gateway and plugin must both support target/document guards. Update them together; previous binding was preserved.");
                if (response?.Id != id || response.Ok != true || health?.Value<bool?>("ok") != true || stamp?.Value<int?>("protocol") != 1)
                    throw new InvalidOperationException("TARGET_VERIFICATION_FAILED: health/document identity was not verified. Update gateway and plugin together if the target protocol is missing. Previous binding was preserved.");
                try { TargetContract.CheckInstance(stamp, candidate.Discovery.Pid, candidate.Discovery.ProcessStartUtc ?? DateTime.MinValue, false); }
                catch (InvalidOperationException ex)
                {
                    throw new InvalidOperationException(ex.Message + " Previous binding was preserved.", ex);
                }
            }
            await _writeGate.WaitAsync();
            try { _binding.Commit(before, candidate, stamp, verify, selector, rebind); }
            finally { _writeGate.Release(); }
            return CurrentTarget;
        }

        public Task<McpResponse> SendAsync(string cmd, object parameters, string requestId = null)
            => SendBoundAsync(cmd, parameters, requestId, null, bindTask: true);

        internal async Task<McpResponse> SendBoundAsync(string cmd, object parameters, string requestId, TargetCall pinned, bool bindTask = true)
        {
            var taskCtx = bindTask ? DwgTaskContext.Current : null;
            taskCtx?.ThrowIfPreDispatchCancelled();

            TimeSpan readTimeout;
            try
            {
                var token = cmd != "open_drawing" || parameters == null ? null : parameters as JToken ?? JToken.FromObject(parameters);
                readTimeout = TimeSpan.FromSeconds(DrawingSessionContract.ReadTimeoutSeconds(cmd, token));
            }
            catch (Exception ex) { return Error(requestId, ex.Message); }
            if (!Calls.Wait(0)) return Error(requestId, "plugin connection limit reached; command was not sent.");
            requestId = !string.IsNullOrWhiteSpace(requestId)
                ? requestId
                : (taskCtx?.TaskId ?? Guid.NewGuid().ToString("N"));
            try
            {
                // Capture once before the first await. Discovery never redirects a bound call.
                var call = pinned ?? Capture(cmd);
                try
                {
                    if (cmd == "send_code" && ScriptInputContract.IsEnhanced(parameters as JToken ?? (parameters == null ? null : JToken.FromObject(parameters))))
                    {
                        var healthId = Guid.NewGuid().ToString("N");
                        var health = await SendToAsync(call, "health", new JObject(), healthId, Timeout, true, bindTask: false);
                        if (health?.Ok == false && health.Error?.StartsWith(ClientSandbox.Code + ":", StringComparison.Ordinal) == true)
                            return Error(requestId, health.Error);
                        if (health?.Id != healthId || health.Ok != true ||
                            (health.Result as JObject)?.Value<int?>("script_inputs_version") != ScriptInputContract.Version)
                            return Error(requestId, "SCRIPT_INPUTS_UNSUPPORTED: the plugin did not confirm data/compile_only support. No script was sent or executed. Update gateway and plugin together.");
                        // Older plugins ignore result_contract and would report a legacy result as success.
                        if (ScriptTaskContract.IsTaskV1(parameters as JToken ?? JToken.FromObject(parameters)) &&
                            (health.Result as JObject)?.Value<int?>("script_task_contract_version") != ScriptTaskContract.Version)
                            return Error(requestId, "SCRIPT_TASK_CONTRACT_UNSUPPORTED: the plugin did not confirm result_contract=task_v1 support. No script was sent or executed. Update gateway and plugin together.");
                        // Q9 / 9.2: an older plugin would ignore modules and compile or run the script without them.
                        if (ScriptModuleContract.HasModules(parameters as JToken ?? JToken.FromObject(parameters)) &&
                            (health.Result as JObject)?.Value<int?>("script_modules_version") != ScriptModuleContract.Version)
                            return Error(requestId, "SCRIPT_MODULES_UNSUPPORTED: the plugin did not confirm code module support. No script was sent or executed. Update gateway and plugin together.");
                    }
                    // Older plugins ignore continue_on_error and keep running after a failed step,
                    // or ignore atomic and run an atomic batch non-atomically.
                    if (cmd == "batch_execute")
                    {
                        var batchParams = parameters as JToken ?? (parameters == null ? null : JToken.FromObject(parameters));
                        var healthId = Guid.NewGuid().ToString("N");
                        var health = await SendToAsync(call, "health", new JObject(), healthId, Timeout, true, bindTask: false);
                        if (health?.Ok == false && health.Error?.StartsWith(ClientSandbox.Code + ":", StringComparison.Ordinal) == true)
                            return Error(requestId, health.Error);
                        var healthResult = health?.Id == healthId && health.Ok ? health.Result as JObject : null;
                        if (BatchContract.IsAtomic(batchParams) &&
                            healthResult?.Value<int?>("atomic_batch_version") != BatchContract.AtomicVersion)
                            return Error(requestId, "ATOMIC_BATCH_UNSUPPORTED: the plugin did not confirm atomic batch support. No command was sent or executed. Update gateway and plugin together.");
                        if (healthResult?.Value<int?>("batch_contract_version") != BatchContract.ContractVersion)
                            return Error(requestId, "BATCH_CONTRACT_UNSUPPORTED: the plugin did not confirm stop-on-error batch support. No command was sent or executed. Update gateway and plugin together.");
                    }
                    if (cmd == "report_task_result" && parameters is ReportTaskRequest report && report.CallIds != null)
                    {
                        ReportChanges changes;
                        try { changes = ReportCallReceipts.Default.Resolve(report.CallIds, ReportTools.GatewaySession,
                            call.Discovery.Pid, call.Discovery.ProcessStartUtc); }
                        catch (ArgumentException ex) { return Error(requestId, ex.Message); }

                        var healthId = Guid.NewGuid().ToString("N");
                        var health = await SendToAsync(call, "health", new JObject(), healthId, Timeout, true, bindTask: false);
                        if (health?.Ok == false && health.Error?.StartsWith(ClientSandbox.Code + ":", StringComparison.Ordinal) == true)
                            return Error(requestId, health.Error);
                        if (health?.Id != healthId || health.Ok != true
                            || (health.Result as JObject)?.Value<int?>("report_changes_version") != ReportChanges.Version)
                            return Error(requestId, "REPORT_HISTORY_UNSUPPORTED: the plugin did not confirm call reference support. No report was saved.");
                        var wire = JObject.FromObject(report);
                        wire["changes"] = JObject.FromObject(new { calls = changes.Calls, pid = call.Discovery.Pid, process_start_utc = call.Discovery.ProcessStartUtc });
                        parameters = wire;
                    }
                    taskCtx?.ThrowIfPreDispatchCancelled();
                    var capture = !ServerState.IsReadOnly && ServerState.Config?.EnableChangeHistoryOrDefault == true;
                    var response = await SendToAsync(call, cmd, parameters, requestId, readTimeout, true, capture, bindTask: taskCtx != null);
                    ChangeHistoryCapture.Default.Complete(cmd, requestId, capture, response);
                    ReportCallReceipts.Default.Remember(cmd, ReportTools.GatewaySession, response);
                    if (ServerState.IsReadOnly && response?.Ok == false
                        && (response.Error?.StartsWith("TARGET_LOST:", StringComparison.Ordinal) == true
                            || response.Error?.StartsWith("TARGET_CHANGED:", StringComparison.Ordinal) == true))
                        response.Error += " " + _binding.Recovery(call);
                    return response;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (InvalidOperationException ex) when (ex.Message.StartsWith("TARGET_", StringComparison.Ordinal)
                    || ex.Message.StartsWith("DOCUMENT_", StringComparison.Ordinal))
                {
                    return Error(requestId, ex.Message);
                }
                catch (Exception ex)
                {
                    return Error(requestId, $"plugin communication error: {ErrorSanitizer.Sanitize(ex.Message)}");
                }
            }
            finally { Calls.Release(); }
        }

        private Task<McpResponse> SendToAsync(TargetCall call, string cmd, object parameters, string id, TimeSpan readTimeout, bool validate,
            bool capture = false, bool bindTask = false)
        {
            var discovery = call.Discovery;
            var clientName = ResolveCurrentClientName();
            var taskCtx = bindTask ? DwgTaskContext.Current : null;
            var config = ServerState.Config;
            JObject runtime = null;
            if (config != null && (config.ReadOnlyOrDefault || !config.EnableSendCodeOrDefault || !config.EnableToolbakerOrDefault || config.IsConfigCorrupt))
            {
                runtime = new JObject
                {
                    ["read_only"] = config.ReadOnlyOrDefault,
                    ["enable_send_code"] = config.EnableSendCodeOrDefault && !config.ReadOnlyOrDefault,
                    ["enable_toolbaker"] = config.EnableToolbakerOrDefault && !config.IsConfigCorrupt,
                    ["config_corrupt"] = config.IsConfigCorrupt
                };
            }
            var json = JsonConvert.SerializeObject(new McpRequest
            {
                Id = id, Cmd = cmd, Params = parameters, Auth = discovery.Token, Target = call.Context,
                ChangeCaptureVersion = capture && ChangeCaptureContract.Tracks(cmd) ? ChangeCaptureContract.Version : null,
                ClientName = string.IsNullOrWhiteSpace(clientName) ? null : clientName,
                Runtime = runtime
            });
            Func<Func<Task>, Task> write = async action =>
            {
                await _writeGate.WaitAsync();
                try
                {
                    if (validate) _binding.Validate(call);
                    if (taskCtx != null)
                    {
                        BeforeWriteForTests?.Invoke();
                        if (!taskCtx.TryMarkDispatched(cmd, taskCtx.PreDispatchCancellationToken))
                            throw new OperationCanceledException("Task cancelled before dispatch to AutoCAD.", taskCtx.PreDispatchCancellationToken);
                    }
                    await action();
                }
                finally { _writeGate.Release(); }
            };
            return string.Equals(discovery.Transport, "pipe", StringComparison.OrdinalIgnoreCase)
                ? SendPipeAsync(discovery, id, json, readTimeout, cmd, write, _verifyPipeServerPid)
                : SendTcpAsync(discovery, id, json, readTimeout, cmd, write);
        }

        private static async Task<McpResponse> SendTcpAsync(DiscoveryInfo discovery, string requestId, string json, TimeSpan readTimeout, string command, Func<Func<Task>, Task> write)
        {
            using var tcp = new TcpClient();
            var host = string.IsNullOrWhiteSpace(discovery.Host) ? "127.0.0.1" : discovery.Host;
            var connectTask = tcp.ConnectAsync(host, discovery.Port ?? 0);
            if (await Task.WhenAny(connectTask, Task.Delay(Timeout)) != connectTask)
                return Error(requestId, "plugin connect timeout");
            await connectTask;

            using var stream = tcp.GetStream();
            return await SendStreamAsync(stream, requestId, json, readTimeout, command, write);
        }

        internal const PipeOptions ClientPipeOptions = PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly;

        internal static NamedPipeClientStream CreatePipeClient(string pipeName) =>
            new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, ClientPipeOptions, TokenImpersonationLevel.Identification);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint serverProcessId);

        internal static bool VerifyPipeServerPid(NamedPipeClientStream pipe, int expectedPid, out uint actualPid)
        {
            actualPid = 0;
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return true;
            if (pipe == null || expectedPid <= 0)
                return false;
            if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out actualPid))
                return false;
            return actualPid == (uint)expectedPid;
        }

        internal static string FormatPipeAccessDeniedError(string pipeName) =>
            $"TARGET_UNAVAILABLE: refused pipe '{pipeName}' due to owner or UAC elevation mismatch. Run AutoCAD and the MCP client under the same Windows user and elevation level.";

        internal static string FormatPipePidMismatchError(string pipeName, int expectedPid, uint actualPid) =>
            $"TARGET_UNAVAILABLE: refused pipe '{pipeName}' because server PID {actualPid} does not match expected target PID {expectedPid}.";

        /// <summary>Test seam: runs immediately before NamedPipeClientStream.ConnectAsync.</summary>
        internal static readonly AsyncLocal<Action<string>> BeforePipeConnectForTests = new AsyncLocal<Action<string>>();

        internal static async Task<McpResponse> SendPipeAsync(DiscoveryInfo discovery, string requestId, string json, TimeSpan readTimeout, string command, Func<Func<Task>, Task> write, bool verifyServerPid = true)
        {
            using var pipe = CreatePipeClient(discovery.PipeName);
            try
            {
                BeforePipeConnectForTests.Value?.Invoke(discovery.PipeName);
                var connectTask = pipe.ConnectAsync((int)Timeout.TotalMilliseconds);
                if (await Task.WhenAny(connectTask, Task.Delay(Timeout)) != connectTask)
                    return Error(requestId, "plugin pipe connect timeout");
                await connectTask;
            }
            catch (UnauthorizedAccessException)
            {
                var sandbox = ClientSandbox.ForPipeAccessDenied(AuthToken.DefaultRoot);
                return Error(requestId, sandbox.Detected
                    ? ClientSandbox.MessageFor(sandbox)
                    : FormatPipeAccessDeniedError(discovery.PipeName));
            }

            if (verifyServerPid && discovery.Pid > 0 && !VerifyPipeServerPid(pipe, discovery.Pid, out var actualPid))
                return Error(requestId, FormatPipePidMismatchError(discovery.PipeName, discovery.Pid, actualPid));

            return await SendStreamAsync(pipe, requestId, json, readTimeout, command, write);
        }

        internal static async Task<McpResponse> SendStreamAsync(Stream stream, string requestId, string json, TimeSpan readTimeout, string command, Func<Func<Task>, Task> write = null)
        {
            // The socket/pipe owner disposes once. Deadline cancellation closes the actual
            // transport to release outstanding IO; it never retries a possibly delivered mutation.
            Task Write() => TransportFraming.WriteAsync(stream, json, TransportFraming.RequestBytes, TransportFraming.WriteTimeout);
            if (write == null) await Write(); else await write(Write);
            string line;
            try
            {
                line = await TransportFraming.ReadAsync(new TransportFraming.BoundedLineReader(stream), TransportFraming.ResponseBytes, readTimeout);
            }
            catch (TimeoutException)
            {
                return Error(requestId, command == "open_drawing"
                    ? "plugin read timeout; opening may still be running in AutoCAD. A timeout does not cancel host work. Inspect AutoCAD state/native dialogs before retrying dwg_open_drawing."
                    : "plugin read timeout; host work may still be running. Inspect its outcome before retrying writes.");
            }
            if (line == null) return Error(requestId, "plugin closed connection");
            try
            {
                using var sr = new StringReader(line);
                using var jr = new JsonTextReader(sr) { MaxDepth = 72 };
                var token = JToken.ReadFrom(jr);
                while (jr.Read())
                {
                    if (jr.TokenType != JsonToken.Comment)
                        return Error(requestId, "unparseable response: unexpected trailing content after JSON envelope");
                }
                if (token is not JObject envelope)
                    return Error(requestId, "unparseable response: expected a JSON object");
                using var tr = new JTokenReader(envelope) { MaxDepth = 72 };
                var serializer = new JsonSerializer { MaxDepth = 72 };
                var response = serializer.Deserialize<McpResponse>(tr);
                if (response == null)
                    return Error(requestId, "unparseable response: empty response envelope");
                response.ChangeCapture = envelope["_change_capture"] as JObject;
                // FC-BUSY-01..03: every consumer sees an older plugin's ACAD_BUSY as HOST_BUSY (not started).
                if (!response.Ok) response.Error = HostBusyContract.Normalize(response.Error);
                return response;
            }
            catch (JsonException ex)
            {
                return Error(requestId, "unparseable response: " + ErrorSanitizer.Sanitize(ex.Message));
            }
        }

        private static McpResponse Error(string id, string message) =>
            new McpResponse { Id = id, Ok = false, Error = message };
    }

    public class DiscoveryInfo
    {
        [JsonProperty("schema_version")] public int SchemaVersion { get; set; }
        [JsonProperty("acad_year")] public int AcadYear { get; set; }
        [JsonProperty("target")] public string Target { get; set; }
        [JsonProperty("version")] public string Version { get; set; }
        [JsonProperty("transport")] public string Transport { get; set; } = "tcp";
        [JsonProperty("host")] public string Host { get; set; } = "127.0.0.1";
        // Pipe transport (AutoCAD 2025-2027) writes "port": null in the discovery
        // file. Deserializing null into a non-nullable int throws inside
        // AuthToken.TryReadJson's try/catch, which is swallowed and reported as
        // "invalid" discovery file, causing the file to be deleted on every call.
        [JsonProperty("port")] public int? Port { get; set; }
        [JsonProperty("pipe_name")] public string PipeName { get; set; }
        [JsonProperty("pipe_path")] public string PipePath { set => PipeName = value; }
        [JsonProperty("auth_token")] public string Token { get; set; }
        [JsonProperty("pid")] public int Pid { get; set; }
        [JsonProperty("process_name")] public string ProcessName { get; set; }
        [JsonProperty("started_at_utc")] public DateTime? StartedAtUtc { get; set; }
        [JsonProperty("process_start_utc")] public DateTime? ProcessStartUtc { get; set; }
        [JsonProperty("target_id")] public string TargetId { get; set; }
        [JsonIgnore] public string DiscoveryFile { get; set; }
    }
}
