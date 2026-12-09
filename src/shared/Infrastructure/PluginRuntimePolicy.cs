using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;

namespace Bimwright.Dwg.Plugin
{
    /// <summary>
    /// Connection-scoped monotonically-tightened runtime policy. Once a frame on a
    /// TCP or Named Pipe connection tightens a restriction (read_only, config_corrupt,
    /// enable_send_code=false, enable_toolbaker=false, or a narrowed toolsets list),
    /// later frames on the same connection can never relax it.
    /// </summary>
    internal sealed class ConnectionRuntimePolicy
    {
        private bool _readOnly;
        private bool _configCorrupt;
        private bool _sendCodeDisabled;
        private bool _toolbakerDisabled;
        private HashSet<string> _allowedToolsets;
        private bool _hasPolicy;

        internal CommandResult TryLatch(JToken runtimeToken, out JObject effectiveRuntime)
        {
            effectiveRuntime = null;
            if (!PluginRuntimePolicy.TryParseRuntimeToken(runtimeToken, out var incoming, out var error))
                return CommandResult.Fail(error);

            if (incoming != null)
            {
                if (incoming["read_only"]?.Type == JTokenType.Boolean && incoming.Value<bool>("read_only"))
                    _readOnly = true;
                if (incoming["config_corrupt"]?.Type == JTokenType.Boolean && incoming.Value<bool>("config_corrupt"))
                    _configCorrupt = true;
                if (incoming["enable_send_code"]?.Type == JTokenType.Boolean && !incoming.Value<bool>("enable_send_code"))
                    _sendCodeDisabled = true;
                if (incoming["enable_toolbaker"]?.Type == JTokenType.Boolean && !incoming.Value<bool>("enable_toolbaker"))
                    _toolbakerDisabled = true;

                if (incoming["toolsets"] is JArray tsArr)
                {
                    var incomingSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var hasAll = false;
                    foreach (var item in tsArr)
                    {
                        var name = item.Value<string>()?.Trim();
                        if (string.IsNullOrEmpty(name)) continue;
                        if (string.Equals(name, "all", StringComparison.OrdinalIgnoreCase))
                            hasAll = true;
                        else
                            incomingSet.Add(name.ToLowerInvariant());
                    }

                    if (!hasAll)
                    {
                        if (_allowedToolsets == null)
                            _allowedToolsets = incomingSet;
                        else
                            _allowedToolsets.IntersectWith(incomingSet);
                    }
                }

                _hasPolicy = _readOnly || _configCorrupt || _sendCodeDisabled || _toolbakerDisabled || _allowedToolsets != null;
            }

            effectiveRuntime = ToJObject();
            return CommandResult.Success(null);
        }

        internal JObject ToJObject()
        {
            if (!_hasPolicy)
                return null;

            var obj = new JObject();
            if (_readOnly) obj["read_only"] = true;
            if (_configCorrupt) obj["config_corrupt"] = true;
            if (_sendCodeDisabled) obj["enable_send_code"] = false;
            if (_toolbakerDisabled) obj["enable_toolbaker"] = false;
            if (_allowedToolsets != null)
                obj["toolsets"] = new JArray(_allowedToolsets);
            return obj;
        }
    }

    /// <summary>
    /// Enforces tighten-only gateway runtime flags received on wire requests.
    /// Absent runtime metadata remains backward-compatible with older gateways.
    /// </summary>
    internal static class PluginRuntimePolicy
    {
        private static readonly Dictionary<string, string[]> CommandToolsets =
            new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
            {
                // query
                ["get_drawing_info"] = new[] { "query" },
                ["get_drawing_profile"] = new[] { "query" },
                ["get_entity_properties"] = new[] { "query" },
                ["get_selected_texts"] = new[] { "query" },
                ["list_layers"] = new[] { "query" },
                ["query_entities"] = new[] { "query" },
                ["cluster_bands"] = new[] { "query" },
                ["count_entities"] = new[] { "query" },
                ["select_by_layer"] = new[] { "query" },
                ["select_by_type"] = new[] { "query" },
                // modify
                ["create_layer"] = new[] { "modify" },
                ["create_line"] = new[] { "modify" },
                ["create_circle"] = new[] { "modify" },
                ["create_point"] = new[] { "modify" },
                ["create_polyline"] = new[] { "modify" },
                ["create_rectangle"] = new[] { "modify" },
                ["create_arc"] = new[] { "modify" },
                ["create_ellipse"] = new[] { "modify" },
                ["change_layer"] = new[] { "modify" },
                ["change_color"] = new[] { "modify" },
                ["move_entities"] = new[] { "modify" },
                ["rotate_entities"] = new[] { "modify" },
                ["scale_entities"] = new[] { "modify" },
                ["copy_entities"] = new[] { "modify" },
                ["erase_entities"] = new[] { "modify" },
                ["offset_entities"] = new[] { "modify" },
                ["update_texts"] = new[] { "modify" },
                ["apply_unicode_style"] = new[] { "modify" },
                ["collapse_and_rewrite"] = new[] { "modify" },
                ["translate_and_rewrite"] = new[] { "modify" },
                // meta / code
                ["send_code"] = new[] { "meta", "code" },
                ["batch_execute"] = new[] { "meta" },
                ["list_recent_drawings"] = new[] { "meta" },
                ["open_drawing"] = new[] { "meta" },
                ["list_open_documents"] = new[] { "meta" },
                ["activate_document"] = new[] { "meta" },
                ["report_task_result"] = new[] { "meta" },
                ["history_drawing_key"] = new[] { "meta" },
                ["survey_change_impact"] = new[] { "meta" },
                // toolbaker
                ["apply_bake"] = new[] { "toolbaker" },
                ["run_baked_tool"] = new[] { "toolbaker" },
                ["list_baked_tools"] = new[] { "toolbaker" },
                // annotation
                ["create_text"] = new[] { "annotation" },
                ["create_mtext"] = new[] { "annotation" },
                ["create_leader"] = new[] { "annotation" },
                ["create_table"] = new[] { "annotation" },
                // block
                ["list_blocks"] = new[] { "block" },
                ["get_block_attributes"] = new[] { "block" },
                ["insert_block"] = new[] { "block" },
                ["set_block_attributes"] = new[] { "block" },
                ["explode_block"] = new[] { "block" },
                // dimension
                ["create_linear_dimension"] = new[] { "dimension" },
                ["create_aligned_dimension"] = new[] { "dimension" },
                ["create_radial_dimension"] = new[] { "dimension" },
                ["create_diameter_dimension"] = new[] { "dimension" },
                // view
                ["zoom_extents"] = new[] { "view" },
                ["zoom_window"] = new[] { "view" },
                ["zoom_to_entity"] = new[] { "view" },
                ["capture_view_image"] = new[] { "view" },
                ["inspect_view_region"] = new[] { "view" },
                ["restore_view"] = new[] { "view" },
                ["attach_image"] = new[] { "view" },
                // export
                ["export_dxf"] = new[] { "export" },
                // drawing
                ["get_variables"] = new[] { "drawing" },
                ["set_system_variable"] = new[] { "drawing" },
                ["save_drawing"] = new[] { "drawing" },
                ["purge_drawing"] = new[] { "drawing" }
            };

        internal static bool TryParseRuntimeToken(JToken runtimeToken, out JObject runtime, out string error)
        {
            runtime = null;
            error = null;
            if (runtimeToken == null || runtimeToken.Type == JTokenType.Null)
                return true;

            if (runtimeToken.Type != JTokenType.Object)
            {
                error = "INVALID_RUNTIME_POLICY: 'runtime' must be a JSON object.";
                return false;
            }

            var obj = (JObject)runtimeToken;
            if (!IsNullOrBoolean(obj["read_only"])
                || !IsNullOrBoolean(obj["config_corrupt"])
                || !IsNullOrBoolean(obj["enable_send_code"])
                || !IsNullOrBoolean(obj["enable_toolbaker"]))
            {
                error = "INVALID_RUNTIME_POLICY: runtime policy flags must be booleans.";
                return false;
            }

            var toolsets = obj["toolsets"];
            if (toolsets != null && toolsets.Type != JTokenType.Null)
            {
                if (toolsets.Type != JTokenType.Array)
                {
                    error = "INVALID_RUNTIME_POLICY: 'runtime.toolsets' must be a JSON array of strings.";
                    return false;
                }
                foreach (var item in (JArray)toolsets)
                {
                    if (item.Type != JTokenType.String)
                    {
                        error = "INVALID_RUNTIME_POLICY: 'runtime.toolsets' must contain only strings.";
                        return false;
                    }
                }
            }

            runtime = obj;
            return true;
        }

        private static bool IsNullOrBoolean(JToken token)
            => token == null || token.Type == JTokenType.Null || token.Type == JTokenType.Boolean;

        internal static CommandResult Validate(string normalizedCmd, JObject runtime)
        {
            if (runtime == null || string.IsNullOrWhiteSpace(normalizedCmd))
                return CommandResult.Success(null);

            var configCorrupt = runtime["config_corrupt"]?.Type == JTokenType.Boolean && runtime.Value<bool>("config_corrupt");
            var toolbakerDisabled = runtime["enable_toolbaker"]?.Type == JTokenType.Boolean && !runtime.Value<bool>("enable_toolbaker");
            var sendCodeDisabled = runtime["enable_send_code"]?.Type == JTokenType.Boolean && !runtime.Value<bool>("enable_send_code");
            var readOnly = runtime["read_only"]?.Type == JTokenType.Boolean && runtime.Value<bool>("read_only");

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

            if (runtime["toolsets"] is JArray toolsetsArr && CommandToolsets.TryGetValue(normalizedCmd, out var requiredToolsets))
            {
                var allowed = false;
                foreach (var token in toolsetsArr)
                {
                    if (token.Type != JTokenType.String) continue;
                    var ts = token.Value<string>()?.Trim();
                    if (string.Equals(ts, "all", StringComparison.OrdinalIgnoreCase))
                    {
                        allowed = true;
                        break;
                    }
                    for (int i = 0; i < requiredToolsets.Length; i++)
                    {
                        if (string.Equals(ts, requiredToolsets[i], StringComparison.OrdinalIgnoreCase))
                        {
                            allowed = true;
                            break;
                        }
                    }
                    if (allowed) break;
                }
                if (!allowed)
                    return CommandResult.Fail($"TOOL_DISABLED: '{normalizedCmd}' is disabled by gateway runtime toolsets.");
            }

            return CommandResult.Success(null);
        }
    }
}
