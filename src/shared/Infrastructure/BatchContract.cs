using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;

namespace Bimwright.Dwg.Plugin
{
    /// <summary>Host-free batch contract shared by the gateway, plugin and tests.</summary>
    public static class BatchContract
    {
        /// <summary>Reported by plugin health; the gateway sends atomic batches only when it matches.</summary>
        public const int AtomicVersion = 1;

        /// <summary>
        /// Reported by plugin health; the gateway sends batch_execute only when it matches
        /// (stop-on-error default, continue_on_error, 20-command cap, outer ok:false on failure).
        /// </summary>
        public const int ContractVersion = 1;

        /// <summary>Maximum commands accepted by one batch_execute call (D12 / FC-B-04).</summary>
        public const int MaxCommands = 20;

        public const string AtomicContinueOnErrorConflictMessage =
            "INVALID_ARGUMENT: atomic=true and continue_on_error=true cannot be combined. Nothing was sent or started.";

        // Commands whose only drawing effects are database writes made in a nested
        // db.TransactionManager transaction, so aborting the outer transaction undoes them.
        // Views, files, system variables, scripts, purge and rewrite/selection state are excluded.
        // insert_block is atomic only without block_path: importing an external DWG calls
        // Database.Insert outside the nested transaction (see SupportsAtomic(cmd, parameters)).
        private static readonly HashSet<string> AtomicCommands = new HashSet<string>(StringComparer.Ordinal)
        {
            "get_drawing_info", "get_entity_properties", "list_layers", "query_entities", "count_entities",
            "select_by_layer", "select_by_type", "list_blocks", "get_block_attributes", "get_variables",
            "create_layer", "create_line", "create_circle", "create_point", "create_polyline", "create_rectangle",
            "create_arc", "create_ellipse", "create_text", "create_mtext", "create_leader", "create_table",
            "insert_block", "set_block_attributes", "explode_block",
            "create_linear_dimension", "create_aligned_dimension", "create_radial_dimension", "create_diameter_dimension",
            "change_layer", "change_color", "move_entities", "rotate_entities", "scale_entities", "copy_entities",
            "erase_entities", "offset_entities", "update_texts"
        };

        public static bool IsAtomic(JToken parameters)
            => parameters is JObject obj && obj["atomic"]?.Type == JTokenType.Boolean && obj.Value<bool>("atomic");

        public static bool IsContinueOnError(JToken parameters)
            => parameters is JObject obj && obj["continue_on_error"]?.Type == JTokenType.Boolean && obj.Value<bool>("continue_on_error");

        public static bool SupportsAtomic(string cmd) => cmd != null && AtomicCommands.Contains(cmd);

        public static bool SupportsAtomic(string cmd, JToken parameters)
            => SupportsAtomic(cmd) && !UsesExternalBlockImport(cmd, parameters);

        public static bool UsesExternalBlockImport(string cmd, JToken parameters)
        {
            if (!string.Equals(cmd, "insert_block", StringComparison.Ordinal)) return false;
            if (!(parameters is JObject obj)) return false;
            var blockPath = obj["block_path"];
            if (blockPath == null || blockPath.Type == JTokenType.Null) return false;
            return blockPath.Type != JTokenType.String || !string.IsNullOrWhiteSpace(blockPath.Value<string>());
        }

        public static string TooManyCommandsMessage(int count)
            => $"INVALID_ARGUMENT: batch_execute supports at most {MaxCommands} commands (got {count}). Split the batch. Nothing was sent or started.";

        public static string FormatFailureError(bool rolledBack, int firstFailedIndex, string firstFailedCmd, int skippedCount)
        {
            var stepsWord = skippedCount == 1 ? "step" : "steps";
            return rolledBack
                ? $"BATCH_ROLLED_BACK: step {firstFailedIndex} ('{firstFailedCmd}') failed; transaction rolled back; {skippedCount} {stepsWord} did not run."
                : $"BATCH_STEP_FAILED: step {firstFailedIndex} ('{firstFailedCmd}') failed; {skippedCount} {stepsWord} did not run.";
        }

        public static bool IsRolledBack(object result)
            => result is JObject obj && obj["rolled_back"]?.Type == JTokenType.Boolean && obj.Value<bool>("rolled_back");

        public static bool IsPartialFailure(object result)
            => result is JObject obj && obj["partial_failure"]?.Type == JTokenType.Boolean && obj.Value<bool>("partial_failure");
    }
}
