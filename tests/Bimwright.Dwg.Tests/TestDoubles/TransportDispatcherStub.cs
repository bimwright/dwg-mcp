using System;
using System.Collections.Generic;
using System.Threading;
using Autodesk.AutoCAD.ApplicationServices;
using Newtonsoft.Json.Linq;

namespace Bimwright.Dwg.Plugin
{
    // Test-host half of partial CommandDispatcher: wires the real CommandDispatcher.Core.cs
    // dispatch/auth/policy/validation pipeline against lightweight test handlers without loading AutoCAD.
    public partial class CommandDispatcher
    {
        internal static Func<string, string> Override;
        internal static Func<string, CancellationToken, string> OverrideWithCancellation;
        internal static Action<string, string, bool, string, string, long, JToken> TestNotifyCompleted;
        internal static Action<JObject, string> TestCheckInstance;
        internal static Dictionary<string, IAcadCommand> TestExtraCommands;
        internal static Action<CancellationToken> TestBeforeInvoke;

        public CommandDispatcher(string token, Func<bool> isAccepting = null)
            : this(
                token,
                isAccepting,
                BuildTestCommands(),
                notifyCompleted: (cmd, resultJson, ok, err, desc, ms, p) => TestNotifyCompleted?.Invoke(cmd, resultJson, ok, err, desc, ms, p),
                readHealth: () => CommandResult.Success(new JObject { ["ok"] = true }),
                checkInstance: (expected, cmd) =>
                {
                    var custom = TestCheckInstance;
                    if (custom != null) custom(expected, cmd);
                    else DocumentTargetGuard.CheckInstance(expected, cmd);
                },
                invokeSession: (sessionCommand, parameters, accepting, observeTarget, expectedTarget, guardedCommand, ct) =>
                {
                    TestBeforeInvoke?.Invoke(ct);
                    ct.ThrowIfCancellationRequested();
                    return sessionCommand.ExecuteSession(parameters);
                },
                invokeDocument: (action, accepting, expectedTarget, command, observeTarget, ct) =>
                {
                    TestBeforeInvoke?.Invoke(ct);
                    ct.ThrowIfCancellationRequested();
                    return action(new Document());
                },
                preDispatchOverride: (line, ct) =>
                {
                    if (OverrideWithCancellation != null) return OverrideWithCancellation(line, ct);
                    if (Override != null) return Override(line);
                    return null;
                },
                allowOmittedPingCommand: true)
        {
        }

        internal static CommandDispatcher CreateForTest(
            string token,
            Dictionary<string, IAcadCommand> commands,
            Func<bool> isAccepting = null,
            Action<string, string, bool, string, string, long, JToken> notifyCompleted = null,
            Action<JObject, string> checkInstance = null,
            Func<IAcadSessionCommand, JToken, Func<bool>, Action<JObject>, JObject, string, CancellationToken, CommandResult> invokeSession = null,
            Func<Func<Document, CommandResult>, Func<bool>, JObject, string, Action<JObject>, CancellationToken, CommandResult> invokeDocument = null)
        {
            return new CommandDispatcher(
                token,
                isAccepting,
                commands,
                notifyCompleted: notifyCompleted,
                readHealth: () => CommandResult.Success(new JObject { ["ok"] = true }),
                checkInstance: checkInstance ?? ((_, _) => { }),
                invokeSession: invokeSession ?? ((sessionCommand, parameters, accepting, observeTarget, expectedTarget, guardedCommand, ct) =>
                {
                    ct.ThrowIfCancellationRequested();
                    return sessionCommand.ExecuteSession(parameters);
                }),
                invokeDocument: invokeDocument ?? ((action, accepting, expectedTarget, command, observeTarget, ct) =>
                {
                    ct.ThrowIfCancellationRequested();
                    return action(new Document());
                }),
                preDispatchOverride: null,
                allowOmittedPingCommand: false);
        }

        private static Dictionary<string, IAcadCommand> BuildTestCommands()
        {
            var map = new Dictionary<string, IAcadCommand>(StringComparer.Ordinal)
            {
                ["ping"] = new PingTestCommand()
            };
            var extra = TestExtraCommands;
            if (extra != null)
            {
                foreach (var kv in extra)
                    map[kv.Key] = kv.Value;
            }
            return map;
        }

        private sealed class PingTestCommand : IAcadSessionCommand
        {
            public string Name => "ping";
            public string Description => "Test ping command";
            public CommandSchema Schema => null;
            public CommandResult Execute(Document doc, JToken parameters) => CommandResult.Success("pong");
            public CommandResult ExecuteSession(JToken parameters) => CommandResult.Success("pong");
        }
    }
}
