using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;

namespace Bimwright.Dwg.Plugin
{
    /// <summary>Outer drawing transaction for an atomic batch; disposing without Commit aborts it.</summary>
    public interface IBatchTransaction : IDisposable
    {
        void Commit();
        void Abort();
    }

    public static class BatchExecutor
    {
        public static CommandResult Run(JToken parameters, Func<string, JToken, CommandResult> execute,
            Func<IBatchTransaction> beginTransaction = null, bool enforceMaxCommands = true)
        {
            if (execute == null)
            {
                throw new ArgumentNullException(nameof(execute));
            }

            var validation = SchemaValidator.Validate("batch_execute", parameters, CommandSchemas.BatchExecute);
            if (!validation.Ok)
            {
                return CommandResult.Fail(validation.Error);
            }

            var atomic = BatchContract.IsAtomic(parameters);
            var continueOnError = BatchContract.IsContinueOnError(parameters);
            if (atomic && continueOnError)
            {
                return CommandResult.Fail(BatchContract.AtomicContinueOnErrorConflictMessage);
            }

            var commands = (JArray)parameters["commands"];
            if (enforceMaxCommands && commands.Count > BatchContract.MaxCommands)
            {
                return CommandResult.Fail(BatchContract.TooManyCommandsMessage(commands.Count));
            }

            var preflight = PreflightCommands(commands);
            if (!preflight.Ok)
            {
                return preflight;
            }

            if (!atomic)
                return RunSteps(commands, execute, atomic: false, continueOnError: continueOnError, out _);

            var unsupported = new List<string>();
            var hasExternalBlockImport = false;
            foreach (var item in commands)
            {
                var cmd = item?["cmd"]?.Value<string>()?.Trim();
                var itemParams = item?["params"];
                if (!BatchContract.SupportsAtomic(cmd, itemParams))
                {
                    if (BatchContract.UsesExternalBlockImport(cmd, itemParams))
                    {
                        hasExternalBlockImport = true;
                        const string label = "insert_block (block_path)";
                        if (!unsupported.Contains(label)) unsupported.Add(label);
                    }
                    else if (!unsupported.Contains(cmd))
                    {
                        unsupported.Add(cmd);
                    }
                }
            }
            if (unsupported.Count > 0)
            {
                if (hasExternalBlockImport && unsupported.Count == 1)
                    return CommandResult.Fail(
                        "ATOMIC_UNSUPPORTED_COMMANDS: insert_block with block_path cannot run inside an atomic batch because importing an external block uses Database.Insert outside the nested transaction and cannot be guaranteed to roll back atomically. Use atomic=false or call insert_block separately. The batch was not started.");

                var externalNote = hasExternalBlockImport
                    ? " Importing an external block via insert_block block_path uses Database.Insert outside the nested transaction and cannot be guaranteed to roll back atomically."
                    : string.Empty;
                return CommandResult.Fail("ATOMIC_UNSUPPORTED_COMMANDS: " + string.Join(", ", unsupported) +
                    " cannot run inside one AutoCAD transaction." + externalNote +
                    " Use atomic=false or call them separately. The batch was not started.");
            }
            if (beginTransaction == null)
                return CommandResult.Fail("ATOMIC_BATCH_UNAVAILABLE: this host cannot open an outer transaction. The batch was not started.");

            IBatchTransaction transaction;
            try { transaction = beginTransaction() ?? throw new InvalidOperationException("no transaction returned"); }
            catch (Exception ex)
            {
                return CommandResult.Fail("ATOMIC_BATCH_UNAVAILABLE: " + ErrorSanitizer.Sanitize(ex.Message) + ". The batch was not started.");
            }

            using (transaction)
            {
                var steps = RunSteps(commands, execute, atomic: true, continueOnError: false, out var failure);
                try
                {
                    if (failure.Failed) transaction.Abort();
                    else transaction.Commit();
                }
                catch (Exception ex)
                {
                    return CommandResult.Fail((failure.Failed ? "ATOMIC_BATCH_ABORT_FAILED: " : "ATOMIC_BATCH_COMMIT_FAILED: ") +
                        ErrorSanitizer.Sanitize(ex.Message) + ". Drawing state is unknown; inspect it before retrying.");
                }
                return failure.Failed ? MarkRolledBack(steps, failure) : steps;
            }
        }

        private struct BatchFailureInfo
        {
            public bool Failed;
            public int FirstFailedIndex;
            public string FirstFailedCmd;
            public int SkippedCount;
        }

        private static CommandResult RunSteps(JArray commands, Func<string, JToken, CommandResult> execute,
            bool atomic, bool continueOnError, out BatchFailureInfo failureOut)
        {
            var results = new List<object>();
            var partialFailure = false;
            var firstFailedIndex = -1;
            string firstFailedCmd = null;
            var skippedCount = 0;
            var index = 0;

            foreach (var item in commands)
            {
                var cmd = item?["cmd"]?.Value<string>()?.Trim();
                var itemParams = item?["params"] ?? new JObject();
                if (!continueOnError && partialFailure)
                {
                    skippedCount++;
                    results.Add(new
                    {
                        index = index++, cmd, command_ok = false, ok = false, outcome = "skipped",
                        output_verified = (bool?)null, mutation_applied = (bool?)false, result = (object)null,
                        error = atomic
                            ? "not run: an earlier step failed in this atomic batch"
                            : "not run: an earlier step failed"
                    });
                    continue;
                }

                CommandResult result;
                try
                {
                    result = execute(cmd, itemParams) ?? CommandResult.Fail("command returned null result");
                }
                catch (Exception ex)
                {
                    result = CommandResult.Fail(ErrorSanitizer.Sanitize(ex.Message));
                }

                var itemOk = result.Ok;
                var itemError = result.Error;
                var outcome = itemOk ? "succeeded" : "failed";
                bool? outputVerified = null;
                if (itemOk && (cmd == "export_dxf" || cmd == "save_drawing" || cmd == "capture_view_image" || cmd == "inspect_view_region" || cmd == "restore_view"))
                {
                    var output = result.Result == null ? null : JToken.FromObject(result.Result) as JObject;
                    outputVerified = (output?["file_receipt"] as JObject)?.Value<bool?>("verified");
                    if (outputVerified != true) outcome = "completed_output_unverified";
                }
                // send_code keeps execution errors and stdout inside its payload.
                // Its successful command wrapper does not mean the C# succeeded.
                if (itemOk && string.Equals(cmd, "send_code", StringComparison.Ordinal))
                {
                    var script = result.Result == null ? null : JToken.FromObject(result.Result) as JObject;
                    if (script?["ok"]?.Type != JTokenType.Boolean)
                    {
                        itemOk = false; outcome = "unknown";
                        itemError = "send_code did not report a boolean execution status; inspect effects before retrying";
                    }
                    else if (script.Value<bool>("ok") == false)
                    {
                        itemOk = false;
                        outcome = "failed";
                        itemError = script.Value<string>("error") ?? "send_code execution failed";
                    }
                }

                // A per-entity error inside a successful command result is a failed step in every mode (D12, decision A2).
                if (itemOk && ItemError(cmd, result.Result) is string entityError)
                {
                    itemOk = false;
                    outcome = "failed";
                    itemError = entityError;
                }

                var currentIndex = index++;
                if (!itemOk)
                {
                    if (!partialFailure)
                    {
                        firstFailedIndex = currentIndex;
                        firstFailedCmd = cmd;
                    }
                    partialFailure = true;
                }

                results.Add(new
                {
                    index = currentIndex,
                    cmd,
                    command_ok = result.Ok,
                    ok = itemOk,
                    outcome,
                    output_verified = outputVerified,
                    mutation_applied = (bool?)null, // A handler error does not prove rollback of earlier effects.
                    result = result.Ok ? result.Result : null,
                    error = itemOk ? null : ErrorSanitizer.Sanitize(itemError)
                });
            }

            failureOut = new BatchFailureInfo
            {
                Failed = partialFailure,
                FirstFailedIndex = firstFailedIndex,
                FirstFailedCmd = firstFailedCmd,
                SkippedCount = skippedCount
            };

            if (atomic)
            {
                var atomicBody = JObject.FromObject(new
                {
                    transactional = true,
                    atomic = true,
                    rolled_back = false,
                    rollback = "one outer AutoCAD transaction; a failed step aborts it and later steps are skipped",
                    partial_failure = partialFailure,
                    results
                });
                return CommandResult.Success(atomicBody);
            }

            var nonAtomicBody = JObject.FromObject(new
            {
                transactional = false,
                rollback = "logical batch only; atomic=false, earlier effects remain after a later failure",
                partial_failure = partialFailure,
                results
            });
            return partialFailure
                ? CommandResult.Fail(
                    BatchContract.FormatFailureError(false, firstFailedIndex, firstFailedCmd, skippedCount),
                    nonAtomicBody)
                : CommandResult.Success(nonAtomicBody);
        }

        // These handlers report per-item status inside a successful command wrapper; the first failed
        // item fails the step in atomic and non-atomic batches alike. Inspect only their status fields,
        // since other drawing data can also contain "ok".
        private static string ItemError(string cmd, object result)
        {
            if (result == null) return null;

            JArray items;
            switch (cmd)
            {
                case "change_layer":
                case "change_color":
                case "move_entities":
                case "rotate_entities":
                case "scale_entities":
                case "copy_entities":
                case "erase_entities":
                case "offset_entities":
                    items = (JToken.FromObject(result) as JObject)?["results"] as JArray;
                    break;
                case "update_texts":
                    items = JToken.FromObject(result) as JArray;
                    break;
                case "get_entity_properties":
                    items = (JToken.FromObject(result) as JObject)?["entities"] as JArray;
                    break;
                case "set_block_attributes":
                    var update = (JToken.FromObject(result) as JObject)?["attribute_update"] as JObject;
                    // Missing tags are optional unless the caller requested strict tags.
                    if (update?.Value<bool?>("strict_tags") != true) return null;
                    items = update["updates"] as JArray;
                    break;
                default:
                    return null;
            }

            if (items == null) return null;
            foreach (var item in items)
            {
                if (item is JObject entry && entry["ok"]?.Type == JTokenType.Boolean && !entry.Value<bool>("ok"))
                    return entry.Value<string>("error") ?? "an item reported failure";
            }
            return null;
        }

        // After Abort every executed step's drawing effect is undone, including steps that succeeded.
        private static CommandResult MarkRolledBack(CommandResult steps, BatchFailureInfo failure)
        {
            var batch = steps.Result as JObject ?? JObject.FromObject(steps.Result);
            batch["rolled_back"] = true;
            foreach (var step in (JArray)batch["results"])
            {
                if (step.Value<string>("outcome") == "skipped") continue;
                step["mutation_applied"] = false;
                if (step.Value<bool>("ok"))
                {
                    step["ok"] = false;
                    step["outcome"] = "rolled_back";
                    step["error"] = "rolled back: a later step failed in this atomic batch";
                }
            }
            return CommandResult.Fail(
                BatchContract.FormatFailureError(true, failure.FirstFailedIndex, failure.FirstFailedCmd, failure.SkippedCount),
                batch);
        }

        private static CommandResult PreflightCommands(JArray commands)
        {
            foreach (var item in commands)
            {
                if (!(item is JObject itemObj))
                    return CommandResult.Fail("batch command entry must be a JSON object");

                var cmdToken = itemObj["cmd"];
                if (cmdToken == null || cmdToken.Type != JTokenType.String)
                    return CommandResult.Fail("batch command missing required field 'cmd'");

                var cmd = cmdToken.Value<string>()?.Trim();
                var itemParams = itemObj["params"];
                if (itemParams != null && itemParams.Type != JTokenType.Null && !(itemParams is JObject))
                    return CommandResult.Fail($"batch command '{cmd}' field 'params' must be an object");

                if (ScriptInputContract.RequiresDirectCall(cmd, itemParams))
                    return CommandResult.Fail("SCRIPT_INPUTS_DIRECT_TOOL_ONLY: call enhanced send_code directly. The batch was not started.");
                if (string.IsNullOrWhiteSpace(cmd))
                {
                    return CommandResult.Fail("batch command missing required field 'cmd'");
                }

                if (string.Equals(cmd, "batch_execute", StringComparison.OrdinalIgnoreCase))
                {
                    return CommandResult.Fail("nested batch_execute is not allowed");
                }

                if (string.Equals(cmd, "apply_bake", StringComparison.OrdinalIgnoreCase))
                {
                    return CommandResult.Fail("apply_bake is not allowed inside batch_execute");
                }

                if (string.Equals(cmd, "list_baked_tools", StringComparison.OrdinalIgnoreCase))
                {
                    return CommandResult.Fail("list_baked_tools is not allowed inside batch_execute");
                }

                if (DrawingSessionContract.IsStandaloneDrawingCommand(cmd))
                {
                    return CommandResult.Fail(DrawingSessionContract.StandaloneError(cmd));
                }

                if (TargetContract.RequiresVerifiedDrawing(cmd))
                    return CommandResult.Fail(DrawingSessionContract.StandaloneError(cmd));

                if (string.Equals(cmd, "report_task_result", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(cmd, "get_report_history", StringComparison.OrdinalIgnoreCase))
                    return CommandResult.Fail(DrawingSessionContract.StandaloneError(cmd));

                if (string.Equals(cmd, "run_baked_tool", StringComparison.OrdinalIgnoreCase))
                {
                    return CommandResult.Fail("run_baked_tool is not allowed inside batch_execute");
                }

                if (EntityQueryOptions.RequiresDirectCall(cmd, itemParams))
                    return CommandResult.Fail("PAGED_QUERY_DIRECT_TOOL_ONLY: call spatial/scoped/paged read tools directly; verified final MCP delivery is required. The batch was not started.");

                // Reject the entire batch before any earlier item can mutate the
                // drawing. Direct run_lisp is also blocked; do not suggest a bypass.
                if (string.Equals(cmd, "run_lisp", StringComparison.OrdinalIgnoreCase))
                {
                    return CommandResult.Fail("run_lisp is not allowed inside batch_execute. LISP execution is blocked in this build; use dwg_inspect_lisp for analysis only.");
                }
            }

            return CommandResult.Success(null);
        }
    }
}
