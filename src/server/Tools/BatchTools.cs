using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Threading.Tasks;
using ModelContextProtocol.Server;
using Bimwright.Dwg.Plugin;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Bimwright.Dwg.Server.Tools
{
    [McpServerToolType]
    public class BatchTools
    {
        private static readonly HashSet<string> ServerOnlyOrDisallowedBatchCommands = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "batch_execute",
            "apply_bake",
            "run_baked_tool",
            "list_baked_tools",
            "run_lisp",
            "history_drawing_key",
            "survey_change_impact",
            "report_task_result",
            "get_report_history",
            "health",
            "list_available_targets",
            "get_current_target",
            "switch_target",
            "inspect_lisp",
            "record_change",
            "get_change_records",
            "list_bake_suggestions",
            "accept_bake_suggestion",
            "dismiss_bake_suggestion",
            "create_bake_issue_draft",
            "get_workflow"
        };

        [McpServerTool(Name = "dwg_batch_execute", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false), Description(
            "Run up to 20 internal DWG commands sequentially as a logical batch. commands must be a JSON array of {cmd, params} (at most 20 commands; split larger batches). " +
            "run_lisp is blocked in this build, including batches; use dwg_inspect_lisp for analysis only. " +
            "Each step reports index, command_ok, effective ok, outcome and nullable mutation_applied; file-output steps also report output_verified. Read nested results/file_receipt and output_artifact for omitted details. _target on a batch is context, not per-step proof (see dwg_get_current_target). " +
            "May change drawing data or files; disabled in read-only mode even when a particular batch only contains reads. When modifying existing entities, call dwg_survey_change_impact first and read back after. " +
            "Default (atomic=false, continue_on_error=false): stops at the first failed step; later steps are not run and are listed with outcome=skipped, while earlier effects remain (use AutoCAD UNDO for drawing edits and backups for file changes). " +
            "Set continue_on_error=true (non-atomic only; cannot be combined with atomic=true) to run remaining steps after a failure. A step also fails when its per-entity results report an error. Any batch with a failed step returns outer ok:false (BATCH_STEP_FAILED or BATCH_ROLLED_BACK), isError=true, and the full results array. " +
            "atomic=true runs the batch in one AutoCAD transaction: the first failed step aborts it, every drawing effect is undone (rolled_back=true, mutation_applied=false) and later steps are skipped. " +
            "atomic=true accepts only drawing reads and database edits (create/modify/erase entities, layers, blocks, dimensions, texts); views, files, system variables, send_code, purge and text rewrite tools are refused before any step runs. " +
            "Requires matching plugin support; an unconfirmed plugin is refused before the batch is sent. " +
            "Every subcommand must belong to a tool enabled in the active toolsets and session policy; send_code steps are refused when --disable-send-code is set. For output_artifact verify path/bytes/SHA-256 before reading; scope=plugin_result precedes plugin truncation, " +
            "scope=mcp_tool_result holds only what the gateway received, and complete=false means storage failed or limits were hit. Output files are kept at least 36 hours and at most 7 days (256 MiB/64 files evict only files older than 36 hours; 128 MiB/file); copy needed files elsewhere (separate from opt-in call logging). Never replay writes to recover output.")]
        public static Task<string> BatchExecute(
            [Description("JSON array of up to 20 commands: [{\"cmd\":\"get_selected_texts\",\"params\":{}}]. Wire command names are unprefixed.")] string commands,
            [Description("true = all-or-nothing in one AutoCAD transaction; cannot combine with continue_on_error=true. Default false.")] bool atomic = false,
            [Description("true = run remaining steps after a step fails (non-atomic only; outer result still reports ok:false and isError=true). Default false stops at the first failed step.")] bool continue_on_error = false)
        {
            if (ServerState.IsReadOnly)
                return Task.FromResult(ServerState.ReadOnlyError("dwg_batch_execute"));

            if (atomic && continue_on_error)
                return Fail(BatchContract.AtomicContinueOnErrorConflictMessage);

            JArray parsed;
            if (string.IsNullOrWhiteSpace(commands))
            {
                parsed = new JArray();
            }
            else
            {
                try
                {
                    using var sr = new StringReader(commands);
                    using var jr = new JsonTextReader(sr);
                    var token = JToken.ReadFrom(jr, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
                    if (token is not JArray arr)
                        return Fail("commands must be a JSON array of {cmd, params} objects.");
                    while (jr.Read())
                    {
                        if (jr.TokenType != JsonToken.Comment)
                            return Fail("commands contains unexpected trailing content after the JSON array.");
                    }
                    parsed = arr;
                }
                catch (JsonException ex)
                {
                    return Fail("commands must be a valid JSON array: " + ErrorSanitizer.Sanitize(ex.Message));
                }
            }

            if (parsed.Count > BatchContract.MaxCommands)
                return Fail(BatchContract.TooManyCommandsMessage(parsed.Count));

            var config = ServerState.Config ?? new DwgMcpConfig();
            var activeTools = Program.ResolveActiveToolNames(config);

            for (int i = 0; i < parsed.Count; i++)
            {
                if (parsed[i] is not JObject itemObj)
                    return Fail($"Batch command at index {i} must be a JSON object with a 'cmd' field.");

                var cmdToken = itemObj["cmd"];
                if (cmdToken == null || cmdToken.Type != JTokenType.String)
                    return Fail($"Batch command at index {i} is missing a string 'cmd' field.");

                var command = cmdToken.Value<string>()?.Trim();
                if (string.IsNullOrWhiteSpace(command))
                    return Fail($"Batch command at index {i} is missing a non-empty 'cmd' field.");

                var paramsToken = itemObj["params"];
                if (paramsToken != null && paramsToken.Type != JTokenType.Null && paramsToken is not JObject)
                    return Fail($"Batch command at index {i} ('{command}') has invalid 'params'; expected a JSON object.");

                if (DrawingSessionContract.IsStandaloneDrawingCommand(command))
                    return Fail(DrawingSessionContract.StandaloneError(command));

                if (ScriptInputContract.RequiresDirectCall(command, paramsToken))
                    return Fail("SCRIPT_INPUTS_DIRECT_TOOL_ONLY: call enhanced send_code directly. The batch was not sent or started.");

                if (EntityQueryOptions.RequiresDirectCall(command, paramsToken))
                    return Fail("PAGED_QUERY_DIRECT_TOOL_ONLY: call spatial/scoped/paged read tools directly. The batch was not sent or started.");

                if (string.Equals(command, "run_lisp", StringComparison.OrdinalIgnoreCase))
                    return Fail("run_lisp is not allowed inside batch_execute. LISP execution is blocked in this build; use dwg_inspect_lisp for analysis only.");

                if (ToolGateway.IsToolBakerCommand(command) && !config.EnableToolbakerOrDefault)
                    return Fail($"TOOLBAKER_DISABLED: batch_execute subcommand '{command}' (index {i}) is disabled because ToolBaker is disabled.");

                if (ServerOnlyOrDisallowedBatchCommands.Contains(command))
                    return Fail($"{command} is not allowed inside batch_execute. The batch was not sent or started.");

                if (SendCodePolicy.IsBlocked(command, paramsToken, config))
                    return Fail(SendCodePolicy.Refusal);

                var mcpName = "dwg_" + command;
                if (!activeTools.Contains(mcpName))
                {
                    var prefixHint = command.StartsWith("dwg_", StringComparison.OrdinalIgnoreCase)
                        ? " Omit the 'dwg_' prefix inside batch_execute."
                        : string.Empty;
                    return Fail($"TOOL_DISABLED: batch_execute subcommand '{command}' (index {i}) is disabled in the active toolsets or session policy.{prefixHint}");
                }

                itemObj["cmd"] = command;
            }

            var request = new JObject { ["commands"] = parsed };
            if (atomic) request["atomic"] = true;
            if (continue_on_error) request["continue_on_error"] = true;
            return ToolGateway.LoggedCall("batch_execute", request, request);
        }

        private static Task<string> Fail(string error)
            => Task.FromResult(JsonConvert.SerializeObject(new { ok = false, error }));
    }
}
