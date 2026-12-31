using System;
using System.Collections.Generic;
using System.Linq;
using Bimwright.Dwg.Plugin;
using Bimwright.Dwg.Plugin.Handlers;
using Bimwright.Dwg.Plugin.ToolBaker;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Bimwright.Dwg.Tests
{
    public class BatchExecutorTests
    {
        [Theory]
        [InlineData(true, "succeeded")]
        [InlineData(false, "completed_output_unverified")]
        [InlineData(null, "completed_output_unverified")]
        public void File_output_status_does_not_claim_verified_artifacts_from_command_success_alone(bool? verified, string outcome)
        {
            var result = BatchExecutor.Run(JObject.Parse("{\"commands\":[{\"cmd\":\"export_dxf\"}]}"),
                (_, _) => CommandResult.Success(new { output_path = "file.dxf", file_receipt = new { verified } }));
            var step = JObject.FromObject(result.Result)["results"][0];
            Assert.True(step.Value<bool>("command_ok")); Assert.Equal(outcome, step.Value<string>("outcome"));
            Assert.Equal(verified, step.Value<bool?>("output_verified"));
        }
        [Fact]
        public void Per_step_status_preserves_prior_effects_after_errors_without_claiming_atomic_rollback()
        {
            var effects = new System.Collections.Generic.List<string>();
            var result = BatchExecutor.Run(JObject.Parse("{\"commands\":[{\"cmd\":\"first\"},{\"cmd\":\"throw\"},{\"cmd\":\"last\"}],\"continue_on_error\":true}"),
                (cmd, _) => { effects.Add(cmd); if (cmd == "throw") throw new System.Exception("after committed effect"); return CommandResult.Success(new { handle = cmd }); });
            Assert.False(result.Ok);
            Assert.StartsWith("BATCH_STEP_FAILED:", result.Error, StringComparison.Ordinal);
            Assert.Equal(new[] { "first", "throw", "last" }, effects);
            var batch = JObject.FromObject(result.Result); Assert.True(batch.Value<bool>("partial_failure")); Assert.False(batch.Value<bool>("transactional"));
            Assert.Equal("succeeded", batch["results"][0].Value<string>("outcome")); Assert.Equal("failed", batch["results"][1].Value<string>("outcome"));
            Assert.Equal("succeeded", batch["results"][2].Value<string>("outcome")); Assert.Equal(2, batch["results"][2].Value<int>("index"));
            Assert.Equal(JTokenType.Null, batch["results"][1]["mutation_applied"].Type);
        }

        [Theory]
        [InlineData("{\"ok\":false,\"error\":\"script failed\"}", "failed")]
        [InlineData("{\"ok\":true,\"result\":{\"ok\":false}}", "succeeded")]
        [InlineData("{\"ok\":\"true\"}", "unknown")]
        [InlineData("null", "unknown")]
        public void Script_wrapper_and_execution_status_are_separate_and_unknown_status_stays_unknown(string payload, string expected)
        {
            var batch = JObject.FromObject(BatchExecutor.Run(JObject.Parse("{\"commands\":[{\"cmd\":\"send_code\"}]}"),
                (_, _) => CommandResult.Success(JToken.Parse(payload))).Result);
            var step = batch["results"][0]; Assert.True(step.Value<bool>("command_ok")); Assert.Equal(expected, step.Value<string>("outcome"));
            Assert.Equal(expected == "succeeded", step.Value<bool>("ok"));
        }
        [Fact]
        public void Paged_query_is_rejected_before_any_batch_item_but_legacy_query_is_unchanged()
        {
            var executed = 0;
            var result = BatchExecutor.Run(JObject.Parse("{\"commands\":[{\"cmd\":\"update_texts\",\"params\":{}},{\"cmd\":\"query_entities\",\"params\":{\"paged\":true}}]}"),
                (_, _) => { executed++; return CommandResult.Success(null); });
            Assert.False(result.Ok); Assert.Equal(0, executed); Assert.Contains("PAGED_QUERY_DIRECT_TOOL_ONLY", result.Error);
            var legacy = BatchExecutor.Run(JObject.Parse("{\"commands\":[{\"cmd\":\"query_entities\",\"params\":{\"limit\":2}}]}"),
                (_, _) => { executed++; return CommandResult.Success(null); });
            Assert.True(legacy.Ok); Assert.Equal(1, executed);
        }

        [Fact]
        public void Extended_count_is_also_direct_only_before_any_native_batch_item()
        {
            var executed = 0;
            var result = BatchExecutor.Run(JObject.Parse("{\"commands\":[{\"cmd\":\"update_texts\",\"params\":{}},{\"cmd\":\"count_entities\",\"params\":{\"bbox\":{\"min\":[0,0,0],\"max\":[1,1,1]}}}]}"),
                (_, _) => { executed++; return CommandResult.Success(null); });
            Assert.False(result.Ok); Assert.Equal(0, executed); Assert.Contains("PAGED_QUERY_DIRECT_TOOL_ONLY", result.Error);
        }
        [Fact]
        public void Run_RejectsLispBeforeExecutingAnyBatchItem()
        {
            var executed = 0;
            var result = BatchExecutor.Run(
                JObject.Parse("{\"commands\":[{\"cmd\":\"update_texts\",\"params\":{}},{\"cmd\":\"run_lisp\",\"params\":{\"code\":\"(princ)\"}}]}"),
                (cmd, parameters) => { executed++; return CommandResult.Success(null); });
            Assert.False(result.Ok);
            Assert.Equal(0, executed);
            Assert.Contains("run_lisp", result.Error);
        }

        [Fact]
        public void Run_RejectsNestedBatch()
        {
            var result = BatchExecutor.Run(
                JObject.Parse("{\"commands\":[{\"cmd\":\"batch_execute\",\"params\":{}}]}"),
                (cmd, parameters) => CommandResult.Success(new { }));

            Assert.False(result.Ok);
            Assert.Contains("nested", result.Error);
        }

        [Fact]
        public void Run_RejectsRunBakedToolInsideBatch()
        {
            var result = BatchExecutor.Run(
                JObject.Parse("{\"commands\":[{\"cmd\":\"run_baked_tool\",\"params\":{}}]}"),
                (cmd, parameters) => CommandResult.Success(new { }));

            Assert.False(result.Ok);
            Assert.Contains("run_baked_tool", result.Error);
        }

        [Fact]
        public void Run_PreflightsForbiddenCommandsBeforeExecutingAnyItem()
        {
            var executed = 0;

            var result = BatchExecutor.Run(
                JObject.Parse("{\"commands\":[{\"cmd\":\"update_texts\",\"params\":{}},{\"cmd\":\"run_baked_tool\",\"params\":{}}]}"),
                (cmd, parameters) =>
                {
                    executed++;
                    return CommandResult.Success(new { });
                });

            Assert.False(result.Ok);
            Assert.Equal(0, executed);
            Assert.Contains("run_baked_tool", result.Error);
        }

        [Fact]
        public void Run_DetectsPartialFailureAndKeepsPerItemResults()
        {
            var result = BatchExecutor.Run(
                JObject.Parse("{\"commands\":[{\"cmd\":\"ok\",\"params\":{}},{\"cmd\":\"fail\",\"params\":{}}]}"),
                (cmd, parameters) => cmd == "fail"
                    ? CommandResult.Fail("bad")
                    : CommandResult.Success(new { value = 1 }));

            Assert.False(result.Ok);
            Assert.StartsWith("BATCH_STEP_FAILED:", result.Error, StringComparison.Ordinal);
            var json = JObject.FromObject(result.Result);
            Assert.True(json.Value<bool>("partial_failure"));
            Assert.False(json.Value<bool>("transactional"));
            Assert.Equal(2, ((JArray)json["results"]).Count);
            Assert.Equal("bad", json["results"][1].Value<string>("error"));
        }

        private sealed class FakeTransaction : IBatchTransaction
        {
            internal int Commits, Aborts, Disposes;
            internal bool ThrowOnCommit;
            public void Commit() { if (ThrowOnCommit) throw new System.Exception("eLockViolation"); Commits++; }
            public void Abort() => Aborts++;
            public void Dispose() => Disposes++;
        }

        private static JObject Atomic(params string[] cmds)
        {
            var commands = new JArray();
            foreach (var cmd in cmds) commands.Add(new JObject { ["cmd"] = cmd, ["params"] = new JObject() });
            return new JObject { ["commands"] = commands, ["atomic"] = true };
        }

        [Fact]
        public void Atomic_failure_aborts_once_marks_earlier_steps_rolled_back_and_skips_later_steps()
        {
            var tx = new FakeTransaction();
            var effects = new System.Collections.Generic.List<string>();
            var result = BatchExecutor.Run(Atomic("create_line", "create_circle", "erase_entities"),
                (cmd, _) => { effects.Add(cmd); return cmd == "create_circle" ? CommandResult.Fail("radius must be positive") : CommandResult.Success(new { handle = "2A" }); },
                () => tx);

            Assert.False(result.Ok);
            Assert.StartsWith("BATCH_ROLLED_BACK:", result.Error, StringComparison.Ordinal);
            Assert.Contains("step 1 ('create_circle')", result.Error, StringComparison.Ordinal);
            Assert.Contains("1 step did not run", result.Error, StringComparison.Ordinal);
            Assert.Equal(new[] { "create_line", "create_circle" }, effects);
            Assert.Equal(1, tx.Aborts); Assert.Equal(0, tx.Commits); Assert.Equal(1, tx.Disposes);
            var batch = JObject.FromObject(result.Result);
            Assert.True(batch.Value<bool>("transactional")); Assert.True(batch.Value<bool>("rolled_back")); Assert.True(batch.Value<bool>("partial_failure"));
            Assert.Equal("rolled_back", batch["results"][0].Value<string>("outcome"));
            Assert.False(batch["results"][0].Value<bool>("ok")); Assert.True(batch["results"][0].Value<bool>("command_ok"));
            Assert.Equal("failed", batch["results"][1].Value<string>("outcome"));
            Assert.Equal("radius must be positive", batch["results"][1].Value<string>("error"));
            Assert.Equal("skipped", batch["results"][2].Value<string>("outcome"));
            Assert.Equal(2, batch["results"][2].Value<int>("index"));
            foreach (var step in batch["results"]) Assert.False(step.Value<bool>("mutation_applied"));
        }

        [Fact]
        public void Atomic_exception_in_a_step_also_aborts()
        {
            var tx = new FakeTransaction();
            var result = BatchExecutor.Run(Atomic("create_line", "move_entities"),
                (cmd, _) => cmd == "move_entities" ? throw new System.InvalidOperationException("eWasErased") : CommandResult.Success(null), () => tx);
            Assert.Equal(1, tx.Aborts); Assert.Equal(0, tx.Commits);
            Assert.True(JObject.FromObject(result.Result).Value<bool>("rolled_back"));
        }

        [Theory]
        [InlineData("change_color", "results")]
        [InlineData("change_layer", "results")]
        [InlineData("move_entities", "results")]
        [InlineData("rotate_entities", "results")]
        [InlineData("scale_entities", "results")]
        [InlineData("copy_entities", "results")]
        [InlineData("erase_entities", "results")]
        [InlineData("offset_entities", "results")]
        [InlineData("update_texts", null)]
        [InlineData("get_entity_properties", "entities")]
        public void Atomic_entity_error_aborts_even_when_the_command_wrapper_succeeded(string command, string collection)
        {
            var entities = JArray.Parse("[{\"handle\":\"2A\",\"ok\":true},{\"handle\":\"FF\",\"ok\":false,\"error\":\"handle not found\"}]");
            JToken payload = collection == null ? entities : new JObject { [collection] = entities };
            AssertAtomicItemFailure(command, payload, "handle not found");
        }

        [Fact]
        public void Atomic_strict_block_attribute_error_aborts()
        {
            var payload = JObject.Parse("{\"attribute_update\":{\"strict_tags\":true,\"updates\":[{\"tag\":\"A\",\"ok\":true},{\"tag\":\"B\",\"ok\":false,\"error\":\"attribute tag not found\"}]}}");
            AssertAtomicItemFailure("set_block_attributes", payload, "attribute tag not found");
        }

        private static void AssertAtomicItemFailure(string command, JToken payload, string error)
        {
            var tx = new FakeTransaction();
            var executed = new System.Collections.Generic.List<string>();
            var result = BatchExecutor.Run(Atomic("create_line", command, "create_circle"), (cmd, _) =>
            {
                executed.Add(cmd);
                return CommandResult.Success(cmd == command ? payload : new JObject { ["handle"] = "2A" });
            }, () => tx);

            Assert.Equal(new[] { "create_line", command }, executed);
            Assert.Equal(1, tx.Aborts);
            Assert.Equal(0, tx.Commits);
            var batch = JObject.FromObject(result.Result);
            Assert.True(batch.Value<bool>("rolled_back"));
            Assert.True(batch.Value<bool>("partial_failure"));
            Assert.Equal("rolled_back", batch["results"][0].Value<string>("outcome"));
            var failed = batch["results"][1];
            Assert.True(failed.Value<bool>("command_ok"));
            Assert.False(failed.Value<bool>("ok"));
            Assert.Equal("failed", failed.Value<string>("outcome"));
            Assert.Equal(error, failed.Value<string>("error"));
            Assert.True(JToken.DeepEquals(payload, failed["result"]));
            Assert.Equal("skipped", batch["results"][2].Value<string>("outcome"));
            Assert.All(batch["results"], step => Assert.False(step.Value<bool>("mutation_applied")));
        }

        [Theory]
        [InlineData("change_color", "{\"results\":[{\"handle\":\"2A\",\"ok\":true}]}")]
        [InlineData("set_block_attributes", "{\"attribute_update\":{\"strict_tags\":false,\"updates\":[{\"tag\":\"B\",\"ok\":false,\"error\":null}]}}")]
        [InlineData("query_entities", "{\"entities\":[{\"custom_data\":{\"ok\":false}}]}")]
        public void Atomic_commits_when_no_items_report_an_error(string command, string payload)
        {
            var tx = new FakeTransaction();
            var result = BatchExecutor.Run(Atomic(command), (_, _) => CommandResult.Success(JToken.Parse(payload)), () => tx);

            Assert.Equal(1, tx.Commits);
            Assert.Equal(0, tx.Aborts);
            Assert.False(JObject.FromObject(result.Result).Value<bool>("partial_failure"));
        }

        private static JObject NonAtomic(params string[] cmds)
        {
            var commands = new JArray();
            foreach (var cmd in cmds) commands.Add(new JObject { ["cmd"] = cmd, ["params"] = new JObject() });
            return new JObject { ["commands"] = commands };
        }

        // D12 / FC-B-04 (decision A2): per-entity results with no error keep a non-atomic step succeeded and the batch runs on.
        [Fact]
        public void D12_FC_B_04_non_atomic_entity_results_without_errors_keep_the_step_succeeded_and_run_the_next_step()
        {
            var executed = new List<string>();
            var entities = JArray.Parse("[{\"handle\":\"2A\",\"ok\":true},{\"handle\":\"2B\",\"ok\":true}]");
            var result = BatchExecutor.Run(NonAtomic("update_texts", "create_line"), (cmd, _) =>
            {
                executed.Add(cmd);
                return CommandResult.Success(cmd == "update_texts" ? entities : new JObject { ["handle"] = "2C" });
            });

            Assert.True(result.Ok, result.Error);
            Assert.Equal(new[] { "update_texts", "create_line" }, executed);
            var batch = JObject.FromObject(result.Result);
            Assert.False(batch.Value<bool>("partial_failure"));
            var step = batch["results"][0];
            Assert.True(step.Value<bool>("command_ok"));
            Assert.True(step.Value<bool>("ok"));
            Assert.Equal("succeeded", step.Value<string>("outcome"));
            Assert.Equal(JTokenType.Null, step["error"].Type);
            Assert.True(JToken.DeepEquals(entities, step["result"]));
            Assert.Equal("succeeded", batch["results"][1].Value<string>("outcome"));
        }

        // D12 / FC-B-04 / FC-ERR-02 (decision A2): a per-entity error fails a non-atomic step; by default the batch
        // stops there, lists later steps as skipped and returns outer BATCH_STEP_FAILED with the per-entity details kept.
        [Fact]
        public void D12_FC_B_04_FC_ERR_02_non_atomic_step_fails_and_later_steps_skip_when_one_of_two_items_reports_an_error()
        {
            var entities = JArray.Parse("[{\"handle\":\"2A\",\"ok\":true},{\"handle\":\"FF\",\"ok\":false,\"error\":\"handle not found\"}]");
            AssertNonAtomicItemFailure("update_texts", entities, "handle not found", continueOnError: false);
        }

        // D12 / FC-B-04 / FC-ERR-02 (decision A2): when every item fails, the step error is the first failing item's error.
        [Fact]
        public void D12_FC_B_04_FC_ERR_02_non_atomic_step_fails_and_later_steps_skip_when_all_items_report_an_error()
        {
            var entities = JArray.Parse("[{\"handle\":\"FF\",\"ok\":false,\"error\":\"handle not found\"},{\"handle\":\"FE\",\"ok\":false,\"error\":\"entity is not text\"}]");
            AssertNonAtomicItemFailure("update_texts", entities, "handle not found", continueOnError: false);
        }

        // D12 / FC-B-04 / FC-ERR-02 (decision A2): continue_on_error=true runs the steps after a per-entity error
        // and the batch still reports partial_failure and outer failure.
        [Fact]
        public void D12_FC_B_04_FC_ERR_02_continue_on_error_runs_steps_after_an_entity_error_and_still_reports_outer_failure()
        {
            var entities = JArray.Parse("[{\"handle\":\"2A\",\"ok\":true},{\"handle\":\"FF\",\"ok\":false,\"error\":\"handle not found\"}]");
            AssertNonAtomicItemFailure("update_texts", entities, "handle not found", continueOnError: true);
        }

        // D12 / FC-B-04 / FC-ERR-02 (decision A2): every known per-entity result shape fails a non-atomic step.
        [Theory]
        [InlineData("change_color", "results")]
        [InlineData("change_layer", "results")]
        [InlineData("move_entities", "results")]
        [InlineData("rotate_entities", "results")]
        [InlineData("scale_entities", "results")]
        [InlineData("copy_entities", "results")]
        [InlineData("erase_entities", "results")]
        [InlineData("offset_entities", "results")]
        [InlineData("update_texts", null)]
        [InlineData("get_entity_properties", "entities")]
        public void D12_FC_B_04_FC_ERR_02_non_atomic_entity_error_fails_the_step_for_every_known_result_shape(string command, string collection)
        {
            var entities = JArray.Parse("[{\"handle\":\"2A\",\"ok\":true},{\"handle\":\"FF\",\"ok\":false,\"error\":\"handle not found\"}]");
            JToken payload = collection == null ? entities : new JObject { [collection] = entities };
            AssertNonAtomicItemFailure(command, payload, "handle not found", continueOnError: false);
        }

        // D12 / FC-B-04 / FC-ERR-02 (decision A2): a missing tag fails a non-atomic set_block_attributes step only with strict_tags=true.
        [Fact]
        public void D12_FC_B_04_FC_ERR_02_non_atomic_strict_block_attribute_error_fails_the_step()
        {
            var payload = JObject.Parse("{\"attribute_update\":{\"strict_tags\":true,\"updates\":[{\"tag\":\"A\",\"ok\":true},{\"tag\":\"B\",\"ok\":false,\"error\":\"attribute tag not found\"}]}}");
            AssertNonAtomicItemFailure("set_block_attributes", payload, "attribute tag not found", continueOnError: false);
        }

        // D12 / FC-B-04 (decision A2): only the known status fields count. Optional block tags (strict_tags=false)
        // and "ok" inside other drawing data keep a non-atomic step succeeded.
        [Theory]
        [InlineData("change_color", "{\"results\":[{\"handle\":\"2A\",\"ok\":true}]}")]
        [InlineData("set_block_attributes", "{\"attribute_update\":{\"strict_tags\":false,\"updates\":[{\"tag\":\"B\",\"ok\":false,\"error\":null}]}}")]
        [InlineData("query_entities", "{\"entities\":[{\"custom_data\":{\"ok\":false}}]}")]
        public void D12_FC_B_04_non_atomic_step_succeeds_when_no_known_item_status_reports_an_error(string command, string payload)
        {
            var executed = new List<string>();
            var expected = JToken.Parse(payload);
            var result = BatchExecutor.Run(NonAtomic(command, "create_line"), (cmd, _) =>
            {
                executed.Add(cmd);
                return CommandResult.Success(cmd == command ? expected : new JObject { ["handle"] = "2C" });
            });

            Assert.True(result.Ok, result.Error);
            Assert.Equal(new[] { command, "create_line" }, executed);
            var batch = JObject.FromObject(result.Result);
            Assert.False(batch.Value<bool>("partial_failure"));
            Assert.True(batch["results"][0].Value<bool>("ok"));
            Assert.Equal("succeeded", batch["results"][0].Value<string>("outcome"));
            Assert.True(JToken.DeepEquals(expected, batch["results"][0]["result"]));
            Assert.Equal("succeeded", batch["results"][1].Value<string>("outcome"));
        }

        private static void AssertNonAtomicItemFailure(string command, JToken payload, string error, bool continueOnError)
        {
            var executed = new List<string>();
            var request = NonAtomic("create_line", command, "create_circle");
            if (continueOnError) request["continue_on_error"] = true;
            var result = BatchExecutor.Run(request, (cmd, _) =>
            {
                executed.Add(cmd);
                return CommandResult.Success(cmd == command ? payload : new JObject { ["handle"] = "2A" });
            });

            Assert.False(result.Ok);
            Assert.Equal(continueOnError
                    ? $"BATCH_STEP_FAILED: step 1 ('{command}') failed; 0 steps did not run."
                    : $"BATCH_STEP_FAILED: step 1 ('{command}') failed; 1 step did not run.",
                result.Error);
            Assert.Equal(continueOnError
                    ? new[] { "create_line", command, "create_circle" }
                    : new[] { "create_line", command },
                executed);

            var batch = JObject.FromObject(result.Result);
            Assert.False(batch.Value<bool>("transactional"));
            Assert.True(batch.Value<bool>("partial_failure"));
            Assert.Equal(3, ((JArray)batch["results"]).Count);
            Assert.Equal("succeeded", batch["results"][0].Value<string>("outcome"));

            var failed = batch["results"][1];
            Assert.Equal(1, failed.Value<int>("index"));
            Assert.Equal(command, failed.Value<string>("cmd"));
            Assert.True(failed.Value<bool>("command_ok"));
            Assert.False(failed.Value<bool>("ok"));
            Assert.Equal("failed", failed.Value<string>("outcome"));
            Assert.Equal(error, failed.Value<string>("error"));
            Assert.True(JToken.DeepEquals(payload, failed["result"]));
            // Earlier items in the same step may have been applied, so the step does not claim either way.
            Assert.Equal(JTokenType.Null, failed["mutation_applied"].Type);

            var last = batch["results"][2];
            Assert.Equal(2, last.Value<int>("index"));
            if (continueOnError)
            {
                Assert.True(last.Value<bool>("ok"));
                Assert.Equal("succeeded", last.Value<string>("outcome"));
            }
            else
            {
                Assert.False(last.Value<bool>("ok"));
                Assert.False(last.Value<bool>("command_ok"));
                Assert.Equal("skipped", last.Value<string>("outcome"));
                Assert.False(last.Value<bool>("mutation_applied"));
                Assert.Equal(JTokenType.Null, last["result"].Type);
            }
        }

        [Fact]
        public void Atomic_success_commits_once_and_keeps_step_results()
        {
            var tx = new FakeTransaction();
            var result = BatchExecutor.Run(Atomic("create_layer", "create_line", "query_entities"),
                (cmd, _) => CommandResult.Success(new { handle = cmd }), () => tx);
            Assert.Equal(1, tx.Commits); Assert.Equal(0, tx.Aborts); Assert.Equal(1, tx.Disposes);
            var batch = JObject.FromObject(result.Result);
            Assert.True(batch.Value<bool>("transactional")); Assert.False(batch.Value<bool>("rolled_back")); Assert.False(batch.Value<bool>("partial_failure"));
            Assert.All(batch["results"], step => Assert.Equal("succeeded", step.Value<string>("outcome")));
            Assert.Equal("create_line", batch["results"][1]["result"].Value<string>("handle"));
        }

        [Theory]
        [InlineData("zoom_extents")]
        [InlineData("send_code")]
        [InlineData("save_drawing")]
        [InlineData("export_dxf")]
        [InlineData("set_system_variable")]
        [InlineData("purge_drawing")]
        [InlineData("translate_and_rewrite")]
        [InlineData("get_selected_texts")]
        public void Atomic_refuses_unsupported_commands_before_any_step_or_transaction(string unsupported)
        {
            var executed = 0; var begun = 0;
            var result = BatchExecutor.Run(Atomic("create_line", unsupported),
                (_, _) => { executed++; return CommandResult.Success(null); }, () => { begun++; return new FakeTransaction(); });
            Assert.False(result.Ok); Assert.Equal(0, executed); Assert.Equal(0, begun);
            Assert.Contains("ATOMIC_UNSUPPORTED_COMMANDS: " + unsupported, result.Error);
        }

        [Fact]
        public void Atomic_without_host_transaction_is_refused_before_any_step()
        {
            var executed = 0;
            var result = BatchExecutor.Run(Atomic("create_line"), (_, _) => { executed++; return CommandResult.Success(null); });
            Assert.False(result.Ok); Assert.Equal(0, executed); Assert.Contains("ATOMIC_BATCH_UNAVAILABLE", result.Error);
        }

        [Fact]
        public void Atomic_commit_failure_reports_unknown_state()
        {
            var tx = new FakeTransaction { ThrowOnCommit = true };
            var result = BatchExecutor.Run(Atomic("create_line"), (_, _) => CommandResult.Success(null), () => tx);
            Assert.False(result.Ok); Assert.Contains("ATOMIC_BATCH_COMMIT_FAILED", result.Error); Assert.Contains("unknown", result.Error);
            Assert.Equal(1, tx.Disposes);
        }

        [Fact]
        public void Atomic_must_be_boolean_and_false_keeps_legacy_behaviour()
        {
            var bad = BatchExecutor.Run(JObject.Parse("{\"commands\":[{\"cmd\":\"create_line\"}],\"atomic\":\"yes\"}"), (_, _) => CommandResult.Success(null));
            Assert.False(bad.Ok);
            var begun = 0;
            var legacy = BatchExecutor.Run(JObject.Parse("{\"commands\":[{\"cmd\":\"zoom_extents\"}],\"atomic\":false}"),
                (_, _) => CommandResult.Success(null), () => { begun++; return new FakeTransaction(); });
            Assert.True(legacy.Ok); Assert.Equal(0, begun);
            Assert.False(JObject.FromObject(legacy.Result).Value<bool>("transactional"));
        }

        [Fact]
        public void Run_DoesNotTreatOtherCommandPayloadStatusAsExecutionFailure()
        {
            var result = BatchExecutor.Run(
                JObject.Parse("{\"commands\":[{\"cmd\":\"query\",\"params\":{}}]}"),
                (cmd, parameters) => CommandResult.Success(new { ok = false, value = 42 }));

            Assert.True(result.Ok);
            var batch = JObject.FromObject(result.Result);
            Assert.False(batch.Value<bool>("partial_failure"));
            Assert.True(batch["results"][0].Value<bool>("ok"));
            Assert.False(batch["results"][0]["result"].Value<bool>("ok"));
        }

        // D12 / FC-B-04 / FC-ERR-02: non-atomic batch stops after first failed step by default and lists skipped steps.
        [Fact]
        public void D12_FC_B_04_default_non_atomic_stops_at_first_failed_step_and_lists_skipped_steps()
        {
            var executed = new List<string>();
            var result = BatchExecutor.Run(
                JObject.Parse("{\"commands\":[{\"cmd\":\"create_line\"},{\"cmd\":\"bad_step\"},{\"cmd\":\"save_drawing\"}]}"),
                (cmd, _) =>
                {
                    executed.Add(cmd);
                    return cmd == "bad_step"
                        ? CommandResult.Fail("boom")
                        : CommandResult.Success(new { handle = "1A" });
                });

            Assert.False(result.Ok);
            Assert.StartsWith("BATCH_STEP_FAILED:", result.Error, StringComparison.Ordinal);
            Assert.Contains("step 1 ('bad_step')", result.Error, StringComparison.Ordinal);
            Assert.Contains("1 step did not run", result.Error, StringComparison.Ordinal);
            Assert.Equal(new[] { "create_line", "bad_step" }, executed);

            var batch = JObject.FromObject(result.Result);
            Assert.False(batch.Value<bool>("transactional"));
            Assert.True(batch.Value<bool>("partial_failure"));
            Assert.Equal(3, ((JArray)batch["results"]).Count);

            var step0 = batch["results"][0];
            Assert.Equal(0, step0.Value<int>("index"));
            Assert.True(step0.Value<bool>("ok"));
            Assert.True(step0.Value<bool>("command_ok"));
            Assert.Equal("succeeded", step0.Value<string>("outcome"));
            Assert.Equal("1A", step0["result"].Value<string>("handle"));

            var step1 = batch["results"][1];
            Assert.Equal(1, step1.Value<int>("index"));
            Assert.False(step1.Value<bool>("ok"));
            Assert.False(step1.Value<bool>("command_ok"));
            Assert.Equal("failed", step1.Value<string>("outcome"));
            Assert.Equal("boom", step1.Value<string>("error"));

            var step2 = batch["results"][2];
            Assert.Equal(2, step2.Value<int>("index"));
            Assert.Equal("save_drawing", step2.Value<string>("cmd"));
            Assert.False(step2.Value<bool>("ok"));
            Assert.False(step2.Value<bool>("command_ok"));
            Assert.Equal("skipped", step2.Value<string>("outcome"));
            Assert.False(step2.Value<bool>("mutation_applied"));
            Assert.Equal(JTokenType.Null, step2["result"].Type);
            Assert.Contains("earlier step failed", step2.Value<string>("error"), StringComparison.OrdinalIgnoreCase);
        }

        // D12 / FC-B-04: continue_on_error=true runs every step and still reports outer failure.
        [Fact]
        public void D12_FC_B_04_continue_on_error_runs_every_step_and_still_reports_outer_failure()
        {
            var executed = new List<string>();
            var result = BatchExecutor.Run(
                JObject.Parse("{\"commands\":[{\"cmd\":\"create_line\"},{\"cmd\":\"bad_step\"},{\"cmd\":\"create_circle\"}],\"continue_on_error\":true}"),
                (cmd, _) =>
                {
                    executed.Add(cmd);
                    return cmd == "bad_step"
                        ? CommandResult.Fail("boom")
                        : CommandResult.Success(new { handle = cmd });
                });

            Assert.False(result.Ok);
            Assert.StartsWith("BATCH_STEP_FAILED:", result.Error, StringComparison.Ordinal);
            Assert.Contains("step 1 ('bad_step')", result.Error, StringComparison.Ordinal);
            Assert.Contains("0 steps did not run", result.Error, StringComparison.Ordinal);
            Assert.Equal(new[] { "create_line", "bad_step", "create_circle" }, executed);

            var batch = JObject.FromObject(result.Result);
            Assert.True(batch.Value<bool>("partial_failure"));
            Assert.Equal("succeeded", batch["results"][0].Value<string>("outcome"));
            Assert.Equal("failed", batch["results"][1].Value<string>("outcome"));
            Assert.Equal("succeeded", batch["results"][2].Value<string>("outcome"));
        }

        // D12 / FC-B-04: send_code reporting ok:false or non-boolean status stops a non-atomic batch by default.
        [Theory]
        [InlineData("{\"ok\":false,\"error\":\"script failed\"}", "failed")]
        [InlineData("{\"ok\":\"not-a-bool\"}", "unknown")]
        [InlineData("null", "unknown")]
        public void D12_FC_B_04_send_code_failure_or_unknown_status_stops_non_atomic_batch(string payload, string expectedOutcome)
        {
            var executed = new List<string>();
            var result = BatchExecutor.Run(
                JObject.Parse("{\"commands\":[{\"cmd\":\"send_code\"},{\"cmd\":\"save_drawing\"}]}"),
                (cmd, _) =>
                {
                    executed.Add(cmd);
                    return CommandResult.Success(cmd == "send_code" ? JToken.Parse(payload) : new JObject { ["saved"] = true });
                });

            Assert.False(result.Ok);
            Assert.StartsWith("BATCH_STEP_FAILED:", result.Error, StringComparison.Ordinal);
            Assert.Contains("step 0 ('send_code')", result.Error, StringComparison.Ordinal);
            Assert.Contains("1 step did not run", result.Error, StringComparison.Ordinal);
            Assert.Equal(new[] { "send_code" }, executed);

            var batch = JObject.FromObject(result.Result);
            Assert.True(batch.Value<bool>("partial_failure"));
            Assert.Equal(expectedOutcome, batch["results"][0].Value<string>("outcome"));
            Assert.Equal("skipped", batch["results"][1].Value<string>("outcome"));
            Assert.False(batch["results"][1].Value<bool>("ok"));
            Assert.False(batch["results"][1].Value<bool>("mutation_applied"));
        }

        // D12 / FC-B-04 / FC-ERR-02: plugin batch_execute accepts 20 commands and refuses 21 before any step runs.
        [Fact]
        public void D12_FC_B_04_FC_ERR_02_plugin_batch_execute_accepts_20_and_refuses_21_before_any_step()
        {
            var executed20 = 0;
            var commands20 = new JArray(Enumerable.Range(0, 20).Select(_ => new JObject { ["cmd"] = "get_drawing_info" }));
            var ok20 = BatchExecutor.Run(new JObject { ["commands"] = commands20 }, (_, _) =>
            {
                executed20++;
                return CommandResult.Success(new { ok = true });
            });
            Assert.True(ok20.Ok, ok20.Error);
            Assert.Equal(20, executed20);

            var executed21 = 0;
            var commands21 = new JArray(Enumerable.Range(0, 21).Select(_ => new JObject { ["cmd"] = "get_drawing_info" }));
            var fail21 = BatchExecutor.Run(new JObject { ["commands"] = commands21 }, (_, _) =>
            {
                executed21++;
                return CommandResult.Success(new { ok = true });
            });
            Assert.False(fail21.Ok);
            Assert.Equal(0, executed21);
            Assert.StartsWith("INVALID_ARGUMENT:", fail21.Error, StringComparison.Ordinal);
            Assert.Contains("20", fail21.Error, StringComparison.Ordinal);
            Assert.Contains("21", fail21.Error, StringComparison.Ordinal);
            Assert.Contains("Split", fail21.Error, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Nothing was sent or started", fail21.Error, StringComparison.OrdinalIgnoreCase);
        }

        // D12 / FC-ERR-02: atomic=true and continue_on_error=true cannot be combined.
        [Fact]
        public void D12_FC_ERR_02_atomic_and_continue_on_error_is_refused_before_any_step_or_transaction()
        {
            var executed = 0;
            var begun = 0;
            var request = Atomic("create_line", "create_circle");
            request["continue_on_error"] = true;
            var result = BatchExecutor.Run(request,
                (_, _) => { executed++; return CommandResult.Success(null); },
                () => { begun++; return new FakeTransaction(); });

            Assert.False(result.Ok);
            Assert.StartsWith("INVALID_ARGUMENT:", result.Error, StringComparison.Ordinal);
            Assert.Equal(0, executed);
            Assert.Equal(0, begun);
        }

        [Fact]
        public void D12_continue_on_error_must_be_boolean()
        {
            var result = BatchExecutor.Run(
                JObject.Parse("{\"commands\":[{\"cmd\":\"create_line\"}],\"continue_on_error\":\"yes\"}"),
                (_, _) => CommandResult.Success(null));
            Assert.False(result.Ok);
        }

        // D12 / FC-B-04: baked macros are exempt from the 20-command limit, but stop at first failure with outer failure.
        [Fact]
        public void D12_FC_B_04_baked_macro_runs_over_20_steps_and_stops_on_first_failure()
        {
            var seq25 = new JArray(Enumerable.Range(0, 25).Select(_ => new JObject { ["cmd"] = "get_selected_texts", ["params"] = new JObject() }));
            var macro25 = new BakedToolRecord
            {
                Name = "long_macro",
                Source = "macro",
                ParamsSchema = "{}",
                Sequence = seq25.ToString(),
                SourceCode = BakedToolRuntimeSource.BuildMacro(Enumerable.Repeat("get_selected_texts", 25).ToArray())
            };
            var executed25 = 0;
            var handler25 = new RunBakedToolHandler((_, _, _) => { executed25++; return CommandResult.Success(new { step = executed25 }); });
            var res25 = handler25.Execute(null, new JObject { ["name"] = macro25.Name, ["tool_record"] = JObject.FromObject(macro25) });
            Assert.True(res25.Ok, res25.Error);
            Assert.Equal(25, executed25);

            var seq3 = new JArray(
                new JObject { ["cmd"] = "update_texts", ["params"] = new JObject() },
                new JObject { ["cmd"] = "apply_unicode_style", ["params"] = new JObject() },
                new JObject { ["cmd"] = "translate_and_rewrite", ["params"] = new JObject() });
            var macro3 = new BakedToolRecord
            {
                Name = "failing_macro",
                Source = "macro",
                ParamsSchema = "{}",
                Sequence = seq3.ToString(),
                SourceCode = BakedToolRuntimeSource.BuildMacro(new[] { "update_texts", "apply_unicode_style", "translate_and_rewrite" })
            };
            var executed3 = new List<string>();
            var handler3 = new RunBakedToolHandler((_, cmd, _) =>
            {
                executed3.Add(cmd);
                return cmd == "apply_unicode_style" ? CommandResult.Fail("font missing") : CommandResult.Success(new { handle = cmd });
            });
            var res3 = handler3.Execute(null, new JObject { ["name"] = macro3.Name, ["tool_record"] = JObject.FromObject(macro3) });
            Assert.False(res3.Ok);
            Assert.StartsWith("BATCH_STEP_FAILED:", res3.Error, StringComparison.Ordinal);
            Assert.Contains("step 1 ('apply_unicode_style')", res3.Error, StringComparison.Ordinal);
            Assert.Contains("1 step did not run", res3.Error, StringComparison.Ordinal);
            Assert.Equal(new[] { "update_texts", "apply_unicode_style" }, executed3);
            var body = JObject.FromObject(res3.Result);
            Assert.True(body.Value<bool>("partial_failure"));
            Assert.Equal("succeeded", body["results"][0].Value<string>("outcome"));
            Assert.Equal("failed", body["results"][1].Value<string>("outcome"));
            Assert.Equal("skipped", body["results"][2].Value<string>("outcome"));
        }

        // D12 / FC-B-04 (decision A2): baked macros run through the same executor, so a per-entity error stops a macro too.
        [Fact]
        public void D12_FC_B_04_baked_macro_stops_at_a_step_whose_entity_results_report_an_error()
        {
            var sequence = new JArray(
                new JObject { ["cmd"] = "update_texts", ["params"] = new JObject() },
                new JObject { ["cmd"] = "apply_unicode_style", ["params"] = new JObject() });
            var macro = new BakedToolRecord
            {
                Name = "entity_error_macro",
                Source = "macro",
                ParamsSchema = "{}",
                Sequence = sequence.ToString(),
                SourceCode = BakedToolRuntimeSource.BuildMacro(new[] { "update_texts", "apply_unicode_style" })
            };
            var entities = JArray.Parse("[{\"handle\":\"FF\",\"ok\":false,\"error\":\"handle not found\"}]");
            var executed = new List<string>();
            var handler = new RunBakedToolHandler((_, cmd, _) =>
            {
                executed.Add(cmd);
                return CommandResult.Success(cmd == "update_texts" ? entities : new JObject { ["handle"] = cmd });
            });

            var result = handler.Execute(null, new JObject { ["name"] = macro.Name, ["tool_record"] = JObject.FromObject(macro) });

            Assert.False(result.Ok);
            Assert.Equal("BATCH_STEP_FAILED: step 0 ('update_texts') failed; 1 step did not run.", result.Error);
            Assert.Equal(new[] { "update_texts" }, executed);
            var body = JObject.FromObject(result.Result);
            Assert.True(body.Value<bool>("partial_failure"));
            Assert.Equal("failed", body["results"][0].Value<string>("outcome"));
            Assert.Equal("handle not found", body["results"][0].Value<string>("error"));
            Assert.True(JToken.DeepEquals(entities, body["results"][0]["result"]));
            Assert.Equal("skipped", body["results"][1].Value<string>("outcome"));
        }

        [Theory]
        [InlineData("{}")]
        [InlineData("{\"block_name\":\"VALVE\"}")]
        [InlineData("{\"block_name\":\"VALVE\",\"block_path\":null}")]
        [InlineData("{\"block_name\":\"VALVE\",\"block_path\":\"\"}")]
        [InlineData("{\"block_name\":\"VALVE\",\"block_path\":\"   \"}")]
        public void Atomic_allows_insert_block_without_external_block_path(string paramsJson)
        {
            var tx = new FakeTransaction();
            var executed = new List<string>();
            var itemParams = JObject.Parse(paramsJson);
            Assert.True(BatchContract.SupportsAtomic("insert_block"));
            Assert.True(BatchContract.SupportsAtomic("insert_block", itemParams));

            var request = new JObject
            {
                ["commands"] = new JArray
                {
                    new JObject { ["cmd"] = "  insert_block  ", ["params"] = itemParams }
                },
                ["atomic"] = true
            };
            var result = BatchExecutor.Run(request, (cmd, _) =>
            {
                executed.Add(cmd);
                return CommandResult.Success(new { handle = "2A" });
            }, () => tx);

            Assert.True(result.Ok, result.Error);
            Assert.Equal(new[] { "insert_block" }, executed);
            Assert.Equal(1, tx.Commits);
            Assert.Equal(0, tx.Aborts);
        }

        [Theory]
        [InlineData("insert_block", "{\"block_name\":\"VALVE\",\"block_path\":\"C:\\\\Blocks\\\\valve.dwg\"}")]
        [InlineData(" insert_block ", "{\"block_name\":\"VALVE\",\"block_path\":\"C:\\\\Blocks\\\\valve.dwg\"}")]
        [InlineData("insert_block", "{\"block_name\":\"VALVE\",\"block_path\":123}")]
        public void Atomic_refuses_insert_block_with_block_path_before_starting_transaction(string cmdName, string paramsJson)
        {
            var executed = 0;
            var begun = 0;
            var itemParams = JObject.Parse(paramsJson);
            Assert.False(BatchContract.SupportsAtomic(cmdName.Trim(), itemParams));

            var request = new JObject
            {
                ["commands"] = new JArray
                {
                    new JObject { ["cmd"] = "create_line", ["params"] = new JObject() },
                    new JObject { ["cmd"] = cmdName, ["params"] = itemParams }
                },
                ["atomic"] = true
            };
            var result = BatchExecutor.Run(request,
                (_, _) => { executed++; return CommandResult.Success(null); },
                () => { begun++; return new FakeTransaction(); });

            Assert.False(result.Ok);
            Assert.Equal(0, executed);
            Assert.Equal(0, begun);
            Assert.StartsWith("ATOMIC_UNSUPPORTED_COMMANDS:", result.Error, StringComparison.Ordinal);
            Assert.Contains("block_path", result.Error, StringComparison.Ordinal);
            Assert.Contains("Database.Insert", result.Error, StringComparison.Ordinal);
            Assert.Contains("atomic=false", result.Error, StringComparison.Ordinal);
        }

        [Fact]
        public void Atomic_refusal_reports_both_external_block_import_and_other_unsupported_commands()
        {
            var executed = 0;
            var begun = 0;
            var request = new JObject
            {
                ["commands"] = new JArray
                {
                    new JObject { ["cmd"] = "zoom_extents", ["params"] = new JObject() },
                    new JObject { ["cmd"] = "insert_block", ["params"] = new JObject { ["block_name"] = "VALVE", ["block_path"] = @"C:\Blocks\valve.dwg" } }
                },
                ["atomic"] = true
            };
            var result = BatchExecutor.Run(request,
                (_, _) => { executed++; return CommandResult.Success(null); },
                () => { begun++; return new FakeTransaction(); });

            Assert.False(result.Ok);
            Assert.Equal(0, executed);
            Assert.Equal(0, begun);
            Assert.StartsWith("ATOMIC_UNSUPPORTED_COMMANDS:", result.Error, StringComparison.Ordinal);
            Assert.Contains("zoom_extents", result.Error, StringComparison.Ordinal);
            Assert.Contains("insert_block (block_path)", result.Error, StringComparison.Ordinal);
            Assert.Contains("Database.Insert", result.Error, StringComparison.Ordinal);
        }

        [Fact]
        public void Non_atomic_batch_still_allows_insert_block_with_block_path()
        {
            var executed = new List<string>();
            var begun = 0;
            var request = new JObject
            {
                ["commands"] = new JArray
                {
                    new JObject
                    {
                        ["cmd"] = "insert_block",
                        ["params"] = new JObject { ["block_name"] = "VALVE", ["block_path"] = @"C:\Blocks\valve.dwg" }
                    }
                },
                ["atomic"] = false
            };
            var result = BatchExecutor.Run(request, (cmd, _) =>
            {
                executed.Add(cmd);
                return CommandResult.Success(new { handle = "2B", imported = true });
            }, () => { begun++; return new FakeTransaction(); });

            Assert.True(result.Ok, result.Error);
            Assert.Equal(new[] { "insert_block" }, executed);
            Assert.Equal(0, begun);
        }
    }
}
