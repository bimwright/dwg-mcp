using System;
using System.Collections.Generic;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Bimwright.Dwg.Plugin.ToolCatalog;

namespace Bimwright.Dwg.Plugin
{
    public partial class CommandDispatcher
    {
        private readonly Dictionary<string, IAcadCommand> _commands;
        private readonly string _authToken;
        private readonly Func<bool> _isAccepting;
        private readonly Action<string> _setAgent;
        private readonly Action<string, string, bool, string, string, long, JToken> _notifyCompleted;
        private readonly Func<CommandResult> _readHealth;
        private readonly Action<JObject, string> _checkInstance;
        private readonly Func<IAcadSessionCommand, JToken, Func<bool>, Action<JObject>, JObject, string, CancellationToken, CommandResult> _invokeSession;
        private readonly Func<Func<Autodesk.AutoCAD.ApplicationServices.Document, CommandResult>, Func<bool>, JObject, string, Action<JObject>, CancellationToken, CommandResult> _invokeDocument;
        private readonly Func<string, CancellationToken, string> _preDispatchOverride;
        private readonly bool _allowOmittedPingCommand;
        [ThreadStatic] private static JObject _currentRuntime;

        public static bool SendCodeEnabled { get; private set; }

        public static void SetSendCodeEnabled(bool enabled)
        {
            SendCodeEnabled = enabled;
        }

        internal CommandDispatcher(
            string authToken,
            Func<bool> isAccepting,
            Dictionary<string, IAcadCommand> commands,
            Action<string> setAgent = null,
            Action<string, string, bool, string, string, long, JToken> notifyCompleted = null,
            Func<CommandResult> readHealth = null,
            Action<JObject, string> checkInstance = null,
            Func<IAcadSessionCommand, JToken, Func<bool>, Action<JObject>, JObject, string, CancellationToken, CommandResult> invokeSession = null,
            Func<Func<Autodesk.AutoCAD.ApplicationServices.Document, CommandResult>, Func<bool>, JObject, string, Action<JObject>, CancellationToken, CommandResult> invokeDocument = null,
            Func<string, CancellationToken, string> preDispatchOverride = null,
            bool allowOmittedPingCommand = false)
        {
            _authToken = authToken;
            _isAccepting = isAccepting;
            _commands = commands ?? new Dictionary<string, IAcadCommand>(StringComparer.Ordinal);
            _setAgent = setAgent;
            _notifyCompleted = notifyCompleted;
            _readHealth = readHealth ?? (() => CommandResult.Fail("health handler is unavailable"));
            _checkInstance = checkInstance ?? DocumentTargetGuard.CheckInstance;
            _invokeSession = invokeSession ?? ((sessionCommand, parameters, accepting, observeTarget, expectedTarget, guardedCommand, ct) =>
                DocumentInvoker.InvokeSession(() => sessionCommand.ExecuteSession(parameters), accepting, observeTarget, expectedTarget, guardedCommand, ct));
            _invokeDocument = invokeDocument ?? ((action, accepting, expectedTarget, command, observeTarget, ct) =>
                DocumentInvoker.Invoke(action, accepting, expectedTarget, command, observeTarget, ct));
            _preDispatchOverride = preDispatchOverride;
            _allowOmittedPingCommand = allowOmittedPingCommand;
        }

        public string Dispatch(string requestLine) => Dispatch(requestLine, CancellationToken.None, null);

        public string Dispatch(string requestLine, CancellationToken cancellationToken)
            => Dispatch(requestLine, cancellationToken, null);

        internal string Dispatch(string requestLine, CancellationToken cancellationToken, ConnectionRuntimePolicy connectionPolicy)
        {
            if (_isAccepting != null && !_isAccepting())
                return ErrorJson(null, "DWG listener stopped; command was not started.");
            cancellationToken.ThrowIfCancellationRequested();
            if (_preDispatchOverride != null)
            {
                var overridden = _preDispatchOverride(requestLine, cancellationToken);
                if (overridden != null) return overridden;
            }

            string id = "";
            string cmd = null;
            JToken parameters = null;
            JObject actualTarget = null;
            var authenticated = false;
            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                var request = JObject.Parse(requestLine);
                var idToken = request["id"];
                id = idToken != null && idToken.Type == JTokenType.String ? idToken.Value<string>() : "";

                var authToken = request["auth"];
                var auth = authToken != null && authToken.Type == JTokenType.String ? authToken.Value<string>() : null;
                if (!TransportAuth.Verify(_authToken, auth))
                    return ErrorJson(id, "unauthorized");
                authenticated = true;

                var clientNameToken = request["client_name"];
                var clientName = clientNameToken != null && clientNameToken.Type == JTokenType.String
                    ? clientNameToken.Value<string>() : null;
                _setAgent?.Invoke(clientName);

                var runtimeToken = request["runtime"];
                JObject effectiveRuntime;
                if (connectionPolicy != null)
                {
                    var latch = connectionPolicy.TryLatch(runtimeToken, out effectiveRuntime);
                    if (!latch.Ok)
                    {
                        NotifyCompleted(cmd, null, false, latch.Error, null, elapsed.ElapsedMilliseconds, null);
                        return ErrorJson(id, latch.Error);
                    }
                }
                else if (!PluginRuntimePolicy.TryParseRuntimeToken(runtimeToken, out effectiveRuntime, out var runtimeError))
                {
                    NotifyCompleted(cmd, null, false, runtimeError, null, elapsed.ElapsedMilliseconds, null);
                    return ErrorJson(id, runtimeError);
                }

                var cmdToken = request["cmd"];
                if (cmdToken == null || cmdToken.Type == JTokenType.Null)
                {
                    cmd = _allowOmittedPingCommand && string.Equals(id, "ping", StringComparison.Ordinal) ? "ping" : null;
                }
                else if (cmdToken.Type == JTokenType.String)
                {
                    cmd = cmdToken.Value<string>();
                }
                else
                {
                    var cmdTypeError = "cmd must be a string";
                    NotifyCompleted(null, null, false, cmdTypeError, null, elapsed.ElapsedMilliseconds, null);
                    return ErrorJson(id, cmdTypeError);
                }

                parameters = request["params"];
                var targetToken = request["target"];
                if (targetToken != null && targetToken.Type != JTokenType.Null && targetToken.Type != JTokenType.Object)
                {
                    var targetError = "target must be a JSON object";
                    NotifyCompleted(cmd, null, false, targetError, null, elapsed.ElapsedMilliseconds, parameters);
                    return ErrorJson(id, targetError);
                }
                var expectedTarget = targetToken as JObject;
                _checkInstance(expectedTarget, cmd);

                if (string.Equals(cmd, "set_tool_catalog", StringComparison.Ordinal))
                {
                    var catalogError = ToolCatalogStore.AcceptJson(parameters);
                    if (catalogError != null)
                        return ErrorJson(id, catalogError);
                    return SerializeResponse(id, cmd, CommandResult.Success(new { accepted = ToolCatalogStore.Snapshot().Length }));
                }

                // Authenticate first; health is independent of drawing locks and activity toasts.
                if (string.Equals(cmd, "health", StringComparison.Ordinal))
                {
                    if (parameters != null && parameters.Type != JTokenType.Null
                        && (parameters is not JObject healthParams || healthParams.Count != 0))
                        return ErrorJson(id, "health does not accept plugin-side parameters");
                    var health = _readHealth();
                    return SerializeResponse(id, cmd, health, (health.Result as JObject)?["target"] as JObject);
                }

                var preflight = ValidateCommand(cmd, parameters, out var preflightHandler, effectiveRuntime);
                if (!preflight.Ok)
                {
                    NotifyCompleted(cmd, null, false, preflight.Error, preflightHandler?.Description, elapsed.ElapsedMilliseconds, parameters);
                    return SerializeResponse(id, cmd, preflight);
                }

                var captureVersionToken = request["change_capture_version"];
                var captureVersion = captureVersionToken != null && captureVersionToken.Type == JTokenType.Integer
                    ? captureVersionToken.Value<int?>() : null;
                var capture = captureVersion == ChangeCaptureContract.Version
                    && ChangeCaptureContract.Tracks(cmd) ? new DocumentChangeCapture() : null;
                var result = preflightHandler is IAcadSessionCommand sessionCommand
                    ? _invokeSession(sessionCommand, parameters, _isAccepting, target => actualTarget = target,
                        expectedTarget, string.Equals(cmd, "activate_document", StringComparison.Ordinal) ? cmd : null, cancellationToken)
                    : _invokeDocument(doc => capture == null ? ExecuteCommand(doc, cmd, parameters, effectiveRuntime)
                        : capture.Run(doc, cmd, () => ExecuteCommand(doc, cmd, parameters, effectiveRuntime)),
                        _isAccepting, expectedTarget, cmd, target => actualTarget = target, cancellationToken);

                string resultJson = null;
                if (result.Result != null)
                {
                    try
                    {
                        var filtered = McpResponsePrivacy.FilterResult(cmd, result.Result);
                        result.Result = filtered; // Reuse the same spill receipt for History and wire delivery.
                        if (filtered != null)
                            resultJson = JsonConvert.SerializeObject(filtered);
                    }
                    catch { }
                }

                NotifyCompleted(cmd, resultJson, result.Ok, result.Error, preflightHandler?.Description, elapsed.ElapsedMilliseconds, parameters);
                return SerializeResponse(id, cmd, result, actualTarget, resultPrepared: true, capture: capture?.Result);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                if (authenticated)
                    NotifyCompleted(cmd, null, false, ex.Message, null, elapsed.ElapsedMilliseconds, parameters);
                return ErrorJson(id, ex.Message, actualTarget);
            }
        }

        private void NotifyCompleted(string cmd, string resultJson,
            bool success, string error, string description, long durationMs, JToken parameters)
        {
            _notifyCompleted?.Invoke(cmd, resultJson, success, error, description, durationMs, parameters);
        }

        private CommandResult ExecuteCommand(Autodesk.AutoCAD.ApplicationServices.Document doc, string cmd, JToken parameters)
            => ExecuteCommand(doc, cmd, parameters, _currentRuntime, rejectUnknownKeys: false);

        private CommandResult ExecuteBatchSubcommand(Autodesk.AutoCAD.ApplicationServices.Document doc, string cmd, JToken parameters)
            => ExecuteCommand(doc, cmd, parameters, _currentRuntime, rejectUnknownKeys: true);

        private CommandResult ExecuteCommand(Autodesk.AutoCAD.ApplicationServices.Document doc, string cmd, JToken parameters, JObject runtime, bool rejectUnknownKeys = false)
        {
            var previousRuntime = _currentRuntime;
            _currentRuntime = runtime;
            try
            {
                var preflight = ValidateCommand(cmd, parameters, out var handler, runtime, rejectUnknownKeys);
                if (!preflight.Ok)
                    return preflight;
                return DocumentChangeCapture.ExecuteHandler(cmd, () => handler.Execute(doc, parameters));
            }
            finally
            {
                _currentRuntime = previousRuntime;
            }
        }

        private CommandResult ValidateCommand(string cmd, JToken parameters, out IAcadCommand handler, JObject runtime = null, bool rejectUnknownKeys = false)
        {
            handler = null;
            var trimmed = cmd?.Trim();
            // Reject before DocumentInvoker/LockDocument, including direct wire
            // callers and older servers. MCPENABLECODE cannot authorize LISP.
            if (string.Equals(trimmed, "run_lisp", StringComparison.OrdinalIgnoreCase))
                return CommandResult.Fail(LispExecutionPolicy.Refusal);

            // Reject untrimmed command names (strict Ordinal) so whitespace variants such as
            // " activate_document " or " create_line " cannot bypass guards or change capture.
            if (string.IsNullOrEmpty(cmd) || !string.Equals(cmd, trimmed, StringComparison.Ordinal))
                return CommandResult.Fail($"unknown command: {cmd}");

            var runtimeCheck = PluginRuntimePolicy.Validate(cmd, runtime);
            if (!runtimeCheck.Ok)
                return runtimeCheck;

            if (string.Equals(cmd, "send_code", StringComparison.OrdinalIgnoreCase) && !SendCodeEnabled)
                return CommandResult.Fail("code execution is disabled for this AutoCAD session. Run MCPENABLECODE in AutoCAD to re-enable.");

            if (!_commands.TryGetValue(cmd, out handler))
                return CommandResult.Fail($"unknown command: {cmd}");

            var validation = SchemaValidator.Validate(cmd, parameters, handler.Schema, rejectUnknownKeys);
            if (!validation.Ok)
                return CommandResult.Fail(validation.Error);

            return CommandResult.Success(null);
        }

        private static string SerializeResponse(string id, string cmd, CommandResult result, JObject actualTarget = null,
            bool resultPrepared = false, JObject capture = null)
        {
            return SerializeEnvelope(new
            {
                id,
                ok = result.Ok,
                result = result.Result != null ? (resultPrepared ? result.Result : McpResponsePrivacy.FilterResult(cmd, result.Result)) : null,
                error = result.Ok ? null : McpResponsePrivacy.SanitizeError(result.Error)
            }, actualTarget, capture);
        }

        public static string ErrorJson(string id, string error, JObject actualTarget = null) =>
            SerializeEnvelope(new { id, ok = false, error = McpResponsePrivacy.SanitizeError(error) }, actualTarget);

        private static string SerializeEnvelope(object response, JObject actualTarget, JObject capture = null)
        {
            var envelope = JObject.FromObject(response);
            if (actualTarget != null) envelope["_target"] = actualTarget;
            if (capture != null) envelope["_change_capture"] = capture;
            return envelope.ToString(Formatting.None, Array.Empty<JsonConverter>());
        }
    }
}
