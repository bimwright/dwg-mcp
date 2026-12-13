using System;
using System.Collections.Generic;

namespace Bimwright.Dwg.Plugin.Views.Toast
{
    public enum ToolActivityKind { Read, Write }

    /// <summary>
    /// DWG activity classification, including transient selection/camera state.
    /// This is UI metadata, not authorization. Unknown commands are conservatively
    /// shown as writes. Keep this list aligned with the server's read-only surface.
    /// </summary>
    public static class ToolActivityClassifier
    {
        private static readonly HashSet<string> ReadCommands = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "health", "get_drawing_info", "get_entity_properties", "get_selected_texts",
            "list_layers", "query_entities", "count_entities", "get_drawing_profile", "select_by_layer", "select_by_type",
            "list_blocks", "get_block_attributes", "get_variables", "inspect_lisp", "cluster_bands",
            "list_available_targets", "get_current_target", "list_recent_drawings", "list_open_documents", "get_workflow", "report_task_result",
            "get_change_records", "history_drawing_key", "survey_change_impact", "get_report_history",
            "zoom_extents", "zoom_window", "zoom_to_entity",
            "list_baked_tools", "list_bake_suggestions", "create_bake_issue_draft", "list_code_modules"
        };

        public static ToolActivityKind Classify(string commandName) =>
            ReadCommands.Contains(Normalize(commandName)) ? ToolActivityKind.Read : ToolActivityKind.Write;

        internal static string Normalize(string commandName)
        {
            var name = (commandName ?? string.Empty).Trim();
            if (name.StartsWith("dwg_", StringComparison.OrdinalIgnoreCase))
                name = name.Substring(4);
            return name.ToLowerInvariant();
        }
    }
}
