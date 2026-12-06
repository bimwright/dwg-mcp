using System;
using Newtonsoft.Json.Linq;

namespace Bimwright.Dwg.Plugin
{
    /// <summary>
    /// Enforces tighten-only gateway runtime flags received on wire requests.
    /// Absent runtime metadata remains backward-compatible with older gateways.
    /// </summary>
    internal static class PluginRuntimePolicy
    {
        internal static CommandResult Validate(string normalizedCmd, JObject runtime)
        {
            if (runtime == null || string.IsNullOrWhiteSpace(normalizedCmd))
                return CommandResult.Success(null);

            var configCorrupt = runtime.Value<bool?>("config_corrupt") == true;
            var toolbakerDisabled = runtime.Value<bool?>("enable_toolbaker") == false;
            var sendCodeDisabled = runtime.Value<bool?>("enable_send_code") == false;
            var readOnly = runtime.Value<bool?>("read_only") == true;

            if (string.Equals(normalizedCmd, "apply_bake", StringComparison.OrdinalIgnoreCase)
                || string.Equals(normalizedCmd, "run_baked_tool", StringComparison.OrdinalIgnoreCase))
            {
                if (configCorrupt)
                    return CommandResult.Fail($"CONFIG_CORRUPT: '{normalizedCmd}' is disabled because configuration is corrupt.");
                if (toolbakerDisabled)
                    return CommandResult.Fail($"TOOLBAKER_DISABLED: '{normalizedCmd}' is disabled by gateway runtime policy.");
                if (readOnly)
                    return CommandResult.Fail($"'{normalizedCmd}' is disabled by read-only mode.");
            }

            if (string.Equals(normalizedCmd, "list_baked_tools", StringComparison.OrdinalIgnoreCase))
            {
                if (configCorrupt)
                    return CommandResult.Fail($"CONFIG_CORRUPT: '{normalizedCmd}' is disabled because configuration is corrupt.");
                if (toolbakerDisabled)
                    return CommandResult.Fail($"TOOLBAKER_DISABLED: '{normalizedCmd}' is disabled by gateway runtime policy.");
            }

            if (string.Equals(normalizedCmd, "send_code", StringComparison.OrdinalIgnoreCase) && (sendCodeDisabled || readOnly || configCorrupt))
                return CommandResult.Fail(configCorrupt
                    ? "CONFIG_CORRUPT: send_code is disabled because configuration is corrupt."
                    : "send_code is disabled by gateway runtime policy.");

            if (string.Equals(normalizedCmd, "batch_execute", StringComparison.OrdinalIgnoreCase) && (readOnly || configCorrupt))
                return CommandResult.Fail(configCorrupt
                    ? "CONFIG_CORRUPT: batch_execute is disabled because configuration is corrupt."
                    : "batch_execute is disabled by read-only mode.");

            if ((readOnly || configCorrupt) && TargetContract.IsWrite(normalizedCmd.ToLowerInvariant()))
                return CommandResult.Fail(configCorrupt
                    ? $"CONFIG_CORRUPT: '{normalizedCmd}' is disabled because configuration is corrupt."
                    : $"'{normalizedCmd}' is disabled by read-only mode.");

            return CommandResult.Success(null);
        }
    }
}
