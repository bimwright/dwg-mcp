using System;
using System.IO;
using System.Linq;
using Bimwright.Dwg.Plugin;
using Bimwright.Dwg.Plugin.Localization;
using Bimwright.Dwg.Plugin.Presentation;
using Bimwright.Dwg.Plugin.Presentation.History;
using Bimwright.Dwg.Plugin.ToolCatalog;
using Bimwright.Dwg.Plugin.Views.Toast;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Bimwright.Dwg.Tests
{
    public sealed class ActivityHistoryRedesignTests : IDisposable
    {
        public ActivityHistoryRedesignTests()
        {
            ToolCatalogStore.Clear();
        }

        public void Dispose()
        {
            ToolCatalogStore.Clear();
            OutputArtifactStore.RootOverride = null;
        }

        [Fact]
        public void Commands_header_formats_total_and_filtered_counts()
        {
            Assert.Equal("Commands (0)", ActivityHistoryGrouping.FormatCommandsHeader(0, 0));
            Assert.Equal("Commands (12)", ActivityHistoryGrouping.FormatCommandsHeader(12, 12));
            Assert.Equal("Commands (4 / 12)", ActivityHistoryGrouping.FormatCommandsHeader(4, 12));
        }

        [Fact]
        public void Burst_grouping_splits_on_five_minute_gap()
        {
            var baseTime = new DateTimeOffset(2026, 12, 16, 10, 0, 0, TimeSpan.Zero);
            var history = new ActivityHistory();
            history.Record(ToastContentBuilder.BuildCompleted("list_layers", "{}", true, null, null, 10));
            history.Record(ToastContentBuilder.BuildCompleted("query_entities", "{}", true, null, null, 12));
            var snap = history.Snapshot();
            // Snapshot is newest-first: snap[0] is index 2, snap[1] is index 1.
            var parentA = new ActivityHistoryEntry(
                snap[1], 1, "list_layers", "List Layers", true, false, false, "{}", "{}", null, null, null, 2, 2);
            var a1 = new ActivityHistoryEntry(1, new McpToastViewModel { CommandName = "list_layers", Title = "List Layers", Success = true }, null, null, null, null);
            Assert.Equal(2, snap.Length);
            Assert.Single(ActivityHistoryGrouping.AssignGroups(snap).Values.Select(g => g.GroupId).Distinct());
            Assert.False(ActivityHistoryGrouping.StartsNewBurst(
                new FakeEntryBuilder(baseTime.AddMinutes(4).AddSeconds(59)).Entry,
                new FakeEntryBuilder(baseTime).Entry,
                ActivityHistoryGrouping.DefaultGap));
            Assert.True(ActivityHistoryGrouping.StartsNewBurst(
                new FakeEntryBuilder(baseTime.AddMinutes(5)).Entry,
                new FakeEntryBuilder(baseTime).Entry,
                ActivityHistoryGrouping.DefaultGap));
            Assert.NotNull(parentA);
            Assert.NotNull(a1);
        }

        private sealed class FakeEntryBuilder
        {
            public ActivityHistoryEntry Entry { get; }
            public FakeEntryBuilder(DateTimeOffset ts)
            {
                var history = new ActivityHistory();
                history.Record(new McpToastViewModel { CommandName = "list_layers", Title = "List Layers", Success = true });
                Entry = history.Snapshot()[0];
                SetTimestamp(Entry, ts);
            }
        }

        [Fact]
        public void Burst_grouping_assigns_distinct_groups_when_timestamps_are_five_minutes_apart()
        {
            var t0 = new DateTimeOffset(2026, 12, 16, 10, 0, 0, TimeSpan.Zero);
            var h = new ActivityHistory();
            h.Record(new McpToastViewModel { CommandName = "list_layers", Title = "List Layers", Success = true });
            h.Record(new McpToastViewModel { CommandName = "create_line", Title = "Create Line", Success = true });
            h.Record(new McpToastViewModel { CommandName = "zoom_extents", Title = "Zoom Extents", Success = true });
            var entries = h.Snapshot();
            // Backfill timestamps via backing fields for deterministic gap verification
            SetTimestamp(entries[2], t0);
            SetTimestamp(entries[1], t0.AddMinutes(4).AddSeconds(59));
            SetTimestamp(entries[0], t0.AddMinutes(9).AddSeconds(59));

            var map = ActivityHistoryGrouping.AssignGroups(entries);
            Assert.Equal(map[entries[2]].GroupId, map[entries[1]].GroupId);
            Assert.Equal(2, map[entries[2]].Count);
            Assert.NotEqual(map[entries[1]].GroupId, map[entries[0]].GroupId);
            Assert.Equal(1, map[entries[0]].Count);
            Assert.Contains("2 commands", map[entries[1]].HeaderLabel);
            Assert.Contains("1 command", map[entries[0]].HeaderLabel);
        }

        private static void SetTimestamp(ActivityHistoryEntry entry, DateTimeOffset ts)
        {
            var field = typeof(ActivityHistoryEntry).GetField("<Timestamp>k__BackingField",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            Assert.NotNull(field);
            field.SetValue(entry, ts);
        }

        [Fact]
        public void Run_summary_builds_two_column_metrics_with_tokens_and_flags()
        {
            var spillRoot = Path.Combine(Path.GetTempPath(), "dwg-outputs-run-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(spillRoot);
            OutputArtifactStore.RootOverride = spillRoot;
            try
            {
                var hugeJson = new JObject { ["note"] = new string('a', 2048) }.ToString();
                var receipt = (JObject)ResponseSizeGuard.ApplyResult(JObject.Parse(hugeJson), maxSerializedBytes: 256);

                var history = new ActivityHistory();
                var vm = ToastContentBuilder.BuildCompleted("query_entities", receipt.ToString(), true, null, "Query", 1420);
                history.Record(vm, new JObject { ["layer"] = new string('x', 5000) }, receipt.ToString(), description: "Query");
                var entry = Assert.Single(history.Snapshot());

                Assert.True(entry.InputTruncated);
                Assert.True(entry.OutputSpilled);
                Assert.NotNull(entry.SpillPath);
                Assert.StartsWith(Path.GetFullPath(spillRoot), entry.SpillPath, StringComparison.OrdinalIgnoreCase);
                Assert.Equal("query_entities", entry.CommandName);

                var summary = ActivityRunSummary.Build(entry);
                var byLabel = summary.Fields.ToDictionary(f => f.Label, f => f);

                Assert.DoesNotContain("Time", byLabel.Keys);
                Assert.Contains("OK", byLabel["Status"].Value);
                Assert.Equal("Read", byLabel["Kind"].Value);
                Assert.Equal("1.42 s (1,420 ms)", byLabel["Duration"].Value);
                Assert.Contains("inline", byLabel["Est. tokens"].Value);
                Assert.Contains("spilled", byLabel["Est. tokens"].Value);
                Assert.Equal(UiTone.Review, byLabel["Est. tokens"].Tone);
                Assert.Contains("(truncated)", byLabel["Input size"].Value);
                Assert.Equal(UiTone.Review, byLabel["Input size"].Tone);
                Assert.Contains("(spilled to file)", byLabel["Output size"].Value);
                Assert.Equal(UiTone.Review, byLabel["Output size"].Tone);
                Assert.Contains("Duration: 1.42 s (1,420 ms)", summary.CopyText);
            }
            finally
            {
                OutputArtifactStore.RootOverride = null;
                try { Directory.Delete(spillRoot, recursive: true); } catch { }
            }
        }

        [Fact]
        public void Input_inspector_combines_schema_types_defaults_required_and_values()
        {
            const string schema = @"{
                ""type"": ""object"",
                ""properties"": {
                    ""layer"": { ""type"": ""string"", ""description"": ""Layer name"" },
                    ""ids"": { ""type"": ""array"", ""items"": { ""type"": ""integer"" } },
                    ""mode"": { ""type"": ""string"", ""enum"": [""fast"", ""exact""] },
                    ""limit"": { ""type"": ""integer"", ""default"": 100, ""minimum"": 1, ""maximum"": 1000 },
                    ""include_counts"": { ""type"": ""boolean"", ""default"": false },
                    ""filter"": { ""type"": ""string"" }
                },
                ""required"": [""layer""]
            }";
            const string passed = @"{""layer"":""WALLS"",""ids"":[10,20],""limit"":25,""extraFlag"":true}";

            var model = ActivityInputInspector.Inspect(schema, passed);
            Assert.True(model.HasSchema);
            Assert.False(model.TakesNoInput);
            Assert.Equal(4, model.PassedCount);
            Assert.Equal(1, model.DefaultCount);
            Assert.Equal(2, model.OmittedCount);
            Assert.Equal(new[] { "layer", "ids", "limit", "extraFlag", "include_counts", "mode", "filter" },
                model.Parameters.Select(p => p.Name).ToArray());

            var byName = model.Parameters.ToDictionary(p => p.Name);
            Assert.True(byName["layer"].IsRequired);
            Assert.Equal("\"WALLS\"", byName["layer"].ValueDisplay);
            Assert.Equal("list<integer>", byName["ids"].TypeDisplay);
            Assert.Equal("integer [1..1000]", byName["limit"].TypeDisplay);
            Assert.True(byName["extraFlag"].IsExtra);
            Assert.Equal(ActivityInputValueState.Default, byName["include_counts"].State);
            Assert.Equal("enum(\"fast\" | \"exact\")", byName["mode"].TypeDisplay);

            var emptyObj = ActivityInputInspector.Inspect("{\"type\":\"object\",\"properties\":{}}", "{}");
            Assert.True(emptyObj.HasSchema);
            Assert.True(emptyObj.TakesNoInput);
        }

        [Fact]
        public void Input_inspector_matches_camelCase_schema_against_snake_case_wire_params_without_extra_keys()
        {
            const string schema = @"{
                ""type"": ""object"",
                ""properties"": {
                    ""entityIds"": { ""type"": ""array"", ""items"": { ""type"": ""string"" } },
                    ""targetLang"": { ""type"": ""string"" },
                    ""includeGeometry"": { ""type"": ""boolean"", ""default"": false },
                    ""groupingStrength"": { ""type"": ""string"", ""default"": ""normal"" },
                    ""applyUnicodeStyle"": { ""type"": ""boolean"", ""default"": false },
                    ""finalScale"": { ""type"": ""number"", ""default"": 0.8 },
                    ""dataJson"": { ""type"": ""string"" },
                    ""unusedOpt"": { ""type"": ""string"" }
                },
                ""required"": [""entityIds"", ""targetLang""]
            }";
            const string wireParams = @"{
                ""entity_ids"": [""7F5AD"", ""2A4F""],
                ""target_lang"": ""vi"",
                ""include_geometry"": true,
                ""grouping_strength"": ""weak"",
                ""apply_unicode_style"": true,
                ""final_scale"": 0.75,
                ""data"": ""{\""k\"":1}""
            }";

            var model = ActivityInputInspector.Inspect(schema, wireParams);
            Assert.True(model.HasSchema);
            Assert.False(model.ParseFailed);
            Assert.Equal(7, model.PassedCount);
            Assert.Equal(0, model.DefaultCount);
            Assert.Equal(1, model.OmittedCount);
            Assert.All(model.Parameters, p => Assert.False(p.IsExtra));
            Assert.Equal(
                new[] { "entity_ids", "target_lang", "include_geometry", "grouping_strength", "apply_unicode_style", "final_scale", "data", "unusedOpt" },
                model.Parameters.Select(p => p.Name).ToArray());

            // Verify ActivityHistoryDetails sanitization preserves keys cleanly for ActivityInputInspector.
            var history = new ActivityHistory();
            var vm = ToastContentBuilder.BuildCompleted("get_entity_properties", "{\"ok\":true}", true, null, "Props", 12);
            history.Record(vm, JObject.Parse("{\"handles\":[\"7F5AD\"],\"include_geometry\":true}"), "{\"ok\":true}", description: "Props");
            var entry = Assert.Single(history.Snapshot());
            const string propsSchema = @"{
                ""type"": ""object"",
                ""properties"": {
                    ""handles"": { ""type"": ""string"" },
                    ""includeGeometry"": { ""type"": ""boolean"", ""default"": false }
                },
                ""required"": [""handles""]
            }";
            var entryModel = ActivityInputInspector.Inspect(propsSchema, entry.Input, entry.InputTruncated);
            Assert.Equal(2, entryModel.PassedCount);
            Assert.Equal(0, entryModel.DefaultCount);
            Assert.Equal(0, entryModel.OmittedCount);
            Assert.All(entryModel.Parameters, p => Assert.False(p.IsExtra));
        }

        [Fact]
        public void Code_formatter_handles_csharp_redacted_hash_sql_safe_spill_and_tabular_arrays()
        {
            // Raw C# and redacted {length, sha256}
            var cs = ActivityCodeFormatter.FormatCSharp("var x = new Line(); // note", "{\"compile_only\":true}");
            Assert.Equal("C#", cs.LanguageBadge);
            Assert.True(cs.ShowLineNumbers);
            Assert.Contains("compile_only = true", cs.Lines[0].PlainText);
            Assert.Contains(cs.Lines[1].Spans, s => s.Text == "var" && s.Kind == CodeTokenKind.Keyword);

            Assert.True(ActivityCodeFormatter.TryFormatCSharpInput(
                "{\"code\":{\"length\":42,\"sha256\":\"deadbeef\"},\"compile_only\":true}",
                out var redactedCs));
            Assert.Equal("C#", redactedCs.LanguageBadge);
            Assert.Contains("length = 42 chars", redactedCs.PlainText);
            Assert.Contains("deadbeef", redactedCs.PlainText);
            Assert.Contains("compile_only = true", redactedCs.PlainText);

            // SQL clause formatter keeps literals and comments intact
            var sqlDoc = ActivityCodeFormatter.FormatSql("{\"sql\":\"SELECT name FROM layers WHERE note = 'WHERE FROM ORDER BY' -- FROM comment\",\"readonly\":true}");
            Assert.Equal("SQL", sqlDoc.LanguageBadge);
            Assert.Contains(sqlDoc.Lines, l => l.PlainText.Contains("'WHERE FROM ORDER BY'"));
            Assert.Contains("-- readonly = true", sqlDoc.PlainText);

            // Spill path security validation against outputs directory
            var spillRoot = Path.Combine(Path.GetTempPath(), "dwg-outputs-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(spillRoot);
            var safeFile = Path.Combine(spillRoot, "output-20261216-0000000000000-0123456789abcdef0123456789abcdef.json");
            File.WriteAllText(safeFile, "{}");
            try
            {
                Assert.Equal(Path.GetFullPath(safeFile), ActivityCodeFormatter.TryResolveSafeSpillPath(safeFile, spillRoot));
                Assert.Null(ActivityCodeFormatter.TryResolveSafeSpillPath("\\\\attacker\\share\\out.json", spillRoot));
                Assert.Null(ActivityCodeFormatter.TryResolveSafeSpillPath("//attacker/share/out.json", spillRoot));
                Assert.Null(ActivityCodeFormatter.TryResolveSafeSpillPath("relative\\out.json", spillRoot));
                Assert.Null(ActivityCodeFormatter.TryResolveSafeSpillPath(Path.Combine(spillRoot, "..", "escape.json"), spillRoot));

                var dwgReceipt = new JObject
                {
                    ["truncated"] = true,
                    ["original_size_bytes"] = 819200,
                    ["output_artifact"] = new JObject
                    {
                        ["status"] = "available",
                        ["complete"] = true,
                        ["path"] = "<path>",
                        ["bytes"] = 819200
                    }
                }.ToString();

                Assert.Null(ActivityCodeFormatter.TryParseSpillReceipt(dwgReceipt, outputSpilled: false, trustedSpillPath: safeFile, spillRootOverride: spillRoot));
                var spill = ActivityCodeFormatter.TryParseSpillReceipt(dwgReceipt, outputSpilled: true, trustedSpillPath: safeFile, spillRootOverride: spillRoot);
                Assert.NotNull(spill);
                Assert.Equal(Path.GetFullPath(safeFile), spill.TrustedPath);
                Assert.Equal(819200, spill.OriginalBytes);

                var untrusted = ActivityCodeFormatter.TryParseSpillReceipt(
                    "{\"output_artifact\":{\"path\":\"\\\\\\\\attacker\\\\share\\\\x.json\"}}",
                    outputSpilled: true,
                    trustedSpillPath: null,
                    spillRootOverride: spillRoot);
                Assert.NotNull(untrusted);
                Assert.Null(untrusted.TrustedPath);
            }
            finally
            {
                try { Directory.Delete(spillRoot, recursive: true); } catch { }
            }

            // Tabular arrays: skips empty {} rows
            var layers = ActivityCodeFormatter.TryFindTabularArray("{\"counts_complete\":true,\"layers\":[{\"name\":\"0\",\"frozen\":false}]}");
            Assert.NotNull(layers);
            Assert.Equal("layers", layers.ArrayKey);
            Assert.Contains(layers.Metadata, m => m.Key == "counts_complete");
            Assert.Null(ActivityCodeFormatter.TryFindTabularArray("{\"rows\":[{},{}]}"));
        }

        [Fact]
        public void Batch_inspector_expands_sanitized_batch_execute_and_marks_omitted_output_unknown()
        {
            var history = new ActivityHistory();
            var parameters = JObject.Parse("{\"commands\":[{\"cmd\":\"create_line\",\"params\":{\"start\":{\"x\":0,\"y\":0}}},{\"cmd\":\"list_layers\",\"params\":{}}],\"atomic\":true}");
            var vm = ToastContentBuilder.BuildCompleted("batch_execute", "{\"results\":[{\"index\":0,\"ok\":true}]}", true, null, "Batch", 30);
            history.Record(vm, parameters, "{\"results\":[{\"index\":0,\"ok\":true}]}", description: "Batch");

            var parent = Assert.Single(history.Snapshot());
            Assert.Equal(ActivityHistoryDetails.CodeOutputOmitted, parent.Output);
            Assert.True(ActivityBatchInspector.IsBatchCall(parent));

            var summary = ActivityBatchInspector.Inspect(parent);
            Assert.NotNull(summary);
            Assert.Equal(2, summary.TotalCommands);
            Assert.True(summary.Atomic);
            Assert.Equal(2, summary.UnknownCount);
            Assert.All(summary.Children, child =>
            {
                Assert.True(child.BatchOutcomeUnknown);
                Assert.True(child.IsBatchChild);
                Assert.Same(parent, child.BatchParent);
            });
            Assert.Equal("create_line", summary.Children[0].CommandName);
            Assert.Equal(1, summary.Children[0].BatchChildOrder);
            Assert.Equal("list_layers", summary.Children[1].CommandName);
            Assert.Equal(2, summary.Children[1].BatchChildOrder);
        }
    }
}
