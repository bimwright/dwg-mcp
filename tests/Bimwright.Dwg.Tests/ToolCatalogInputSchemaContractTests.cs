using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;
using Bimwright.Dwg.Plugin;
using Bimwright.Dwg.Plugin.Presentation.History;
using Bimwright.Dwg.Plugin.Reports.Model;
using Bimwright.Dwg.Plugin.ToolBaker;
using Bimwright.Dwg.Plugin.ToolCatalog;
using Bimwright.Dwg.Plugin.Views.Toast;
using Bimwright.Dwg.Server;
using Bimwright.Dwg.Server.Bake;
using Bimwright.Dwg.Server.Tools;
using Bimwright.Dwg.Tests.Helpers;
using ModelContextProtocol.Server;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Bimwright.Dwg.Tests
{
    [Collection("Script handlers")]
    public sealed class ToolCatalogInputSchemaContractTests : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "dwg-contract-" + Guid.NewGuid().ToString("N"));
        private readonly DwgMcpConfig _oldConfig = ServerState.Config;
        private readonly IReadOnlyList<Type> _oldEnabledTypes = ServerState.EnabledToolTypes;
        private readonly PluginClient _oldClient = ToolGateway.Client;
        private readonly Func<string, object, Task<McpResponse>> _oldSendOverride = ToolGateway.SendOverride;
        private readonly BakePaths _oldBakePaths = ToolBakerTools.PathsOverride;
        private readonly Func<CodeModuleStore> _oldModuleStoreFactory = CodeModuleTools.StoreFactory;

        public ToolCatalogInputSchemaContractTests()
        {
            Directory.CreateDirectory(_root);
        }

        public void Dispose()
        {
            ToolCatalogStore.Clear();
            ToolBakerTools.PathsOverride = _oldBakePaths;
            CodeModuleTools.StoreFactory = _oldModuleStoreFactory;
            ToolGateway.SendOverride = _oldSendOverride;
            ToolGateway.Client = _oldClient;
            ServerState.EnabledToolTypes = _oldEnabledTypes;
            ServerState.Config = _oldConfig;
            try { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); } catch { }
            try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch { }
        }

        [Fact]
        public async Task Every_dispatched_tool_wire_params_match_ToolCatalog_schema_with_zero_extra_parameters()
        {
            var cfg = new DwgMcpConfig
            {
                Toolsets = new List<string> { "all" },
                EnableSendCode = true,
                EnableToolbaker = true,
                EnableCallLog = false,
                ReadOnly = false
            };

            var toolTypes = Program.ToolRegistrations.Select(r => r.ToolType).ToArray();
            var catalogJson = ToolCatalogBuilder.Build(toolTypes, enableSendCode: true, readOnly: false);
            var catalogAcceptError = ToolCatalogStore.AcceptJson(catalogJson);
            Assert.Null(catalogAcceptError);

            var catalogByToolName = ((JArray)catalogJson["tools"])
                .OfType<JObject>()
                .ToDictionary(t => t.Value<string>("name"), t => t, StringComparer.OrdinalIgnoreCase);

            var modulesDir = Path.Combine(_root, "modules");
            var moduleStore = new CodeModuleStore(modulesDir);
            CodeModuleTools.StoreFactory = () => moduleStore;

            var bakePaths = new BakePaths(Path.Combine(_root, "bake"));
            ToolBakerTools.PathsOverride = bakePaths;
            using (var db = new BakeDb(bakePaths))
            {
                db.Migrate();
                Assert.True(db.TryInsertRegistryRecord(new BakedToolRecord
                {
                    Name = "preset_layer",
                    Description = "Preset layer",
                    Source = "preset",
                    HandlerTool = "create_layer",
                    ParamsSchema = "{\"type\":\"object\",\"properties\":{\"name\":{\"type\":\"string\"}}}",
                    FixedArgs = "{\"color_index\":7}",
                    Sequence = "[\"create_layer\"]",
                    SourceCode = "// preset"
                }));
                Assert.True(db.UpsertSuggestion(new BakeSuggestionRecord
                {
                    Id = "sug-1",
                    ClusterKey = "cluster-1",
                    Source = "preset",
                    Title = "Translate rewrite",
                    Description = "Translate and rewrite preset",
                    State = BakeSuggestionStates.Open,
                    Score = 0.9,
                    CreatedAt = "2026-12-16T00:00:00Z",
                    UpdatedAt = "2026-12-16T00:00:00Z",
                    PayloadJson = "{\"tool\":\"translate_and_rewrite\",\"fixed_args\":{\"final_scale\":0.8},\"sample\":{\"parameter_kinds\":{\"translations\":\"array\"}}}"
                }));
            }

            var startUtc = new DateTime(2026, 12, 16, 12, 0, 0, DateTimeKind.Utc);
            var token = "contract-token-" + Guid.NewGuid().ToString("N");
            var recordedCallId = Guid.NewGuid().ToString("N");
            var captured = new ConcurrentQueue<JObject>();

            using var server = new FakePluginServer(line =>
            {
                var env = JObject.Parse(line);
                captured.Enqueue(env);
                var cmd = env.Value<string>("cmd");
                var targetStamp = new JObject
                {
                    ["protocol"] = 1,
                    ["pid"] = Environment.ProcessId,
                    ["process_start_utc"] = startUtc,
                    ["acad_year"] = 2024,
                    ["document_id"] = "doc-1"
                };

                if (string.Equals(cmd, "set_tool_catalog", StringComparison.Ordinal))
                {
                    var err = ToolCatalogStore.AcceptJson(env["params"]);
                    return new JObject { ["id"] = env["id"], ["ok"] = err == null, ["error"] = err, ["result"] = new JObject() }.ToString(Formatting.None);
                }

                if (string.Equals(cmd, "health", StringComparison.Ordinal))
                {
                    return new JObject
                    {
                        ["id"] = env["id"],
                        ["ok"] = true,
                        ["_target"] = targetStamp,
                        ["result"] = new JObject
                        {
                            ["ok"] = true,
                            ["healthy"] = true,
                            ["target"] = targetStamp,
                            ["autocad_year"] = 2024,
                            ["has_active_document"] = true,
                            ["script_inputs_version"] = ScriptInputContract.Version,
                            ["script_task_contract_version"] = ScriptTaskContract.Version,
                            ["script_modules_version"] = ScriptModuleContract.Version,
                            ["atomic_batch_version"] = BatchContract.AtomicVersion,
                            ["batch_contract_version"] = BatchContract.ContractVersion,
                            ["report_changes_version"] = ReportChanges.Version,
                            ["setup_plugin"] = new JObject
                            {
                                ["assembly_informational_version"] = "2.1.0+contract",
                                ["module_version_id"] = "3d72c7b7-7366-4990-a5f6-9a7a11a844df"
                            }
                        }
                    }.ToString(Formatting.None);
                }

                if (string.Equals(cmd, "send_code", StringComparison.Ordinal)
                    && env["params"]?["compile_only"]?.Value<bool?>() == true
                    && env["params"]?["modules"] is JArray mods && mods.Count > 0)
                {
                    var parsedModules = ScriptModuleContract.ParseWire(env["params"]);
                    var firstMod = mods[0].Value<string>();
                    return new JObject
                    {
                        ["id"] = env["id"],
                        ["ok"] = true,
                        ["_target"] = targetStamp,
                        ["result"] = new JObject
                        {
                            ["ok"] = true,
                            ["compiled"] = true,
                            ["compile_only"] = true,
                            ["executed"] = false,
                            ["script_modules_version"] = ScriptModuleContract.Version,
                            ["module_manifest_hash"] = ScriptModuleContract.ManifestHash(parsedModules),
                            ["module_signatures"] = new JObject { [firstMod] = new JArray("Geo.Sq(double)") }
                        }
                    }.ToString(Formatting.None);
                }

                if (string.Equals(cmd, "list_layers", StringComparison.Ordinal))
                {
                    return new JObject
                    {
                        ["id"] = env["id"],
                        ["ok"] = true,
                        ["_target"] = targetStamp,
                        ["_history"] = new JObject { ["call_id"] = recordedCallId, ["status"] = "captured", ["drawing_key"] = "dk" },
                        ["result"] = new JObject { ["counts_complete"] = true, ["layers"] = new JArray() }
                    }.ToString(Formatting.None);
                }

                if (string.Equals(cmd, "get_drawing_profile", StringComparison.Ordinal))
                {
                    return new JObject
                    {
                        ["id"] = env["id"],
                        ["ok"] = true,
                        ["_target"] = targetStamp,
                        ["result"] = new JObject
                        {
                            ["ok"] = true,
                            ["scope"] = new JObject { ["requested_space"] = "model" },
                            ["text_stats"] = new JObject()
                        }
                    }.ToString(Formatting.None);
                }

                return new JObject
                {
                    ["id"] = env["id"],
                    ["ok"] = true,
                    ["_target"] = targetStamp,
                    ["result"] = new JObject { ["ok"] = true, ["accepted"] = true, ["success"] = true }
                }.ToString(Formatting.None);
            });

            var discovery = new DiscoveryInfo
            {
                SchemaVersion = 2,
                AcadYear = 2024,
                Target = "2024",
                Version = "2024",
                Transport = "tcp",
                Host = "127.0.0.1",
                Port = server.Port,
                Token = token,
                Pid = Environment.ProcessId,
                ProcessStartUtc = startUtc,
                TargetId = "acad-2024-" + Environment.ProcessId
            };

            var wireEnvelopesByTool = new List<(string McpToolName, string WireCommand, JObject Params)>();

            await Capture.Unstubbed<bool>(async () =>
            {
                ServerState.Config = cfg;
                ServerState.EnabledToolTypes = toolTypes;
                var pluginClient = new PluginClient(() => discovery, _ => discovery, _ => startUtc);
                await pluginClient.SwitchTargetAsync("pid:" + Environment.ProcessId, verify: true);
                ToolGateway.Client = pluginClient;

                var healthTools = new HealthTools(pluginClient, new ReleaseUpdateCheck(new System.Net.Http.HttpClient(new ReleaseUpdateCheckTests.Handler())), GatewayRuntime.Identity);
                var outDxf = Path.Combine(_root, "out.dxf");
                var outDwg = Path.Combine(_root, "out.dwg");
                var outPng = Path.Combine(_root, "out.png");

                // Save a code module first so dwg_send_code with modules=["geo"] resolves cleanly (also exercises compile-only send_code).
                var saveModReply = JObject.Parse(await CodeModuleWriteTools.SaveCodeModule("geo", "public static class Geo { public static double Sq(double x) => x * x; }"));
                Assert.True(saveModReply.Value<bool>("ok"), saveModReply.ToString());

                // Seed a call receipt for dwg_report_task_result(call_ids: ...) via list_layers.
                await QueryTools.ListLayers(include_counts: true);

                var invocations = new List<(string McpToolName, string ExpectedCommand, Func<Task> Invoke)>
                {
                    // QueryTools
                    ("dwg_get_drawing_info", "get_drawing_info", () => QueryTools.GetDrawingInfo()),
                    ("dwg_get_drawing_profile", "get_drawing_profile", () => QueryTools.GetDrawingProfile("layers", 40, 8192, "snapshot:12", "model", true)),
                    ("dwg_get_entity_properties", "get_entity_properties", () => QueryTools.GetEntityProperties("[\"7F5AD\",\"2A4F\"]", includeGeometry: true)),
                    ("dwg_list_layers", "list_layers", () => QueryTools.ListLayers(include_counts: true)),
                    ("dwg_query_entities", "query_entities", () => QueryTools.QueryEntities("TEXT", "A-WALL", 7, 25, include_geometry: false, paged: true, bbox: "{\"min\":[0,0,0],\"max\":[10,10,0]}", bbox_mode: "intersects", space: "model", fields: "[\"handle\",\"text\"]", cursor: "opaque", max_output_bytes: 4096)),
                    ("dwg_cluster_bands", "cluster_bands", () => QueryTools.ClusterBands("x", 2.0, "{\"min\":[0,0,0],\"max\":[10,10,0]}", "model", "[\"Line\",\"TEXT\"]", true, "opaque", 3, 4096)),
                    ("dwg_count_entities", "count_entities", () => QueryTools.CountEntities("Circle", "A-PIPE", 3, "{\"min\":[0,0,0],\"max\":[10,10,0]}", "intersects", "model")),
                    ("dwg_select_by_layer", "select_by_layer", () => QueryTools.SelectByLayer("A-TEXT", "DBText", 2, 100)),
                    ("dwg_select_by_type", "select_by_type", () => QueryTools.SelectByType("Polyline", "A-AREA", 4, 50)),
                    ("dwg_get_selected_texts", "get_selected_texts", () => QueryTools.GetSelectedTexts("weak", true)),
                    ("dwg_get_selected_texts", "get_selected_texts", () => QueryTools.GetSelectedTexts("weak", true, handles: "[\"7F5AD\"]", space: "model", cursor: "opaque", max_output_bytes: 8192)),

                    // HealthTools
                    ("dwg_health", "health", () => healthTools.Health(check_updates: false)),

                    // ModifyTools
                    ("dwg_update_texts", "update_texts", () => ModifyTools.UpdateTexts("[{\"handle\":\"2A4F\",\"new_text\":\"Hello\"}]", applyUnicodeStyle: true)),
                    ("dwg_create_layer", "create_layer", () => ModifyTools.CreateLayer("A-WALL", 7)),
                    ("dwg_create_line", "create_line", () => ModifyTools.CreateLine("{\"x\":0,\"y\":0,\"z\":0}", "{\"x\":100,\"y\":0,\"z\":0}", "A-WALL", 7)),
                    ("dwg_create_circle", "create_circle", () => ModifyTools.CreateCircle("{\"x\":0,\"y\":0,\"z\":0}", 25.0, "A-WALL", 7)),
                    ("dwg_attach_image", "attach_image", () => ModifyTools.AttachImage(@"C:\images\plan.png", "{\"x\":0,\"y\":0}", 100.0, 50.0, 0.0, "A-IMG", send_to_back: true)),
                    ("dwg_create_point", "create_point", () => ModifyTools.CreatePoint("{\"x\":1,\"y\":2,\"z\":0}", "A-PTS", 3)),
                    ("dwg_create_polyline", "create_polyline", () => ModifyTools.CreatePolyline("[{\"x\":0,\"y\":0},{\"x\":10,\"y\":0}]", closed: true, layer: "A-WALL", color_index: 7)),
                    ("dwg_create_rectangle", "create_rectangle", () => ModifyTools.CreateRectangle("{\"x\":0,\"y\":0}", "{\"x\":100,\"y\":50}", "A-WALL", 7)),
                    ("dwg_create_arc", "create_arc", () => ModifyTools.CreateArc("{\"x\":0,\"y\":0}", 10.0, 0.0, 90.0, "A-WALL", 7)),
                    ("dwg_create_ellipse", "create_ellipse", () => ModifyTools.CreateEllipse("{\"x\":0,\"y\":0}", 20.0, 10.0, 0.0, "A-WALL", 7)),
                    ("dwg_change_layer", "change_layer", () => ModifyTools.ChangeLayer("[\"7F5AD\"]", "A-TEXT", create_layer: true, color_index: 2)),
                    ("dwg_change_color", "change_color", () => ModifyTools.ChangeColor("[\"7F5AD\"]", 5)),
                    ("dwg_move_entities", "move_entities", () => ModifyTools.MoveEntities("[\"7F5AD\"]", "{\"x\":10,\"y\":20,\"z\":0}")),
                    ("dwg_rotate_entities", "rotate_entities", () => ModifyTools.RotateEntities("[\"7F5AD\"]", "{\"x\":0,\"y\":0,\"z\":0}", 45.0)),
                    ("dwg_scale_entities", "scale_entities", () => ModifyTools.ScaleEntities("[\"7F5AD\"]", "{\"x\":0,\"y\":0,\"z\":0}", 2.0)),
                    ("dwg_copy_entities", "copy_entities", () => ModifyTools.CopyEntities("[\"7F5AD\"]", "{\"x\":50,\"y\":0,\"z\":0}")),
                    ("dwg_erase_entities", "erase_entities", () => ModifyTools.EraseEntities("[\"7F5AD\"]")),
                    ("dwg_offset_entities", "offset_entities", () => ModifyTools.OffsetEntities("[\"7F5AD\"]", 5.0)),
                    ("dwg_translate_and_rewrite", "translate_and_rewrite", () => ModifyTools.TranslateAndRewrite("[{\"id\":0,\"new_text\":\"Translated\",\"render_mode\":\"mtext\",\"width_policy\":\"preserve\"}]", finalScale: 0.75)),
                    ("dwg_apply_unicode_style", "apply_unicode_style", () => ModifyTools.ApplyUnicodeStyle("")),
                    ("dwg_apply_unicode_style", "apply_unicode_style", () => ModifyTools.ApplyUnicodeStyle("[\"7F5AD\"]")),
                    ("dwg_collapse_and_rewrite", "collapse_and_rewrite", () => ModifyTools.CollapseAndRewrite("{\"clusters\":[{\"anchor_handle\":\"7F5AD\",\"new_text\":\"Hello\",\"delete_handles\":[\"2A4F\"],\"convert_to_mtext\":true,\"mtext_width\":100}]}", applyUnicodeStyle: true, finalScale: 0.75)),

                    // MetaTools
                    ("dwg_list_recent_drawings", "list_recent_drawings", () => MetaTools.ListRecentDrawings("Plant", 10)),
                    ("dwg_open_drawing", "open_drawing", () => MetaTools.OpenDrawing(@"C:\drawings\Plant.dwg", activate: true, read_only: false, timeout_seconds: 60)),
                    ("dwg_list_open_documents", "list_open_documents", () => MetaTools.ListOpenDocuments()),
                    ("dwg_activate_document", "activate_document", () => MetaTools.ActivateDocument("doc-2")),

                    // BatchTools
                    ("dwg_batch_execute", "batch_execute", () => BatchTools.BatchExecute("[{\"cmd\":\"list_layers\",\"params\":{}}]", atomic: false, continue_on_error: true)),

                    // ReportTools
                    ("dwg_report_task_result", "report_task_result", () => ReportTools.ReportTaskResult("task-1", "completed", "Done", "Details", new[] { recordedCallId })),

                    // ChangeHistoryTools
                    ("dwg_survey_change_impact", "survey_change_impact", () => ChangeHistoryTools.SurveyChangeImpact(new[] { "7F5AD", "2A4F" }, max_response_bytes: 4096)),

                    // ToolBakerWriteTools
                    ("dwg_run_baked_tool", "run_baked_tool", () => ToolBakerWriteTools.RunBakedTool("preset_layer", "{\"name\":\"A-DOOR\"}")),
                    ("dwg_accept_bake_suggestion", "apply_bake", () => ToolBakerWriteTools.AcceptBakeSuggestion("sug-1", "preset_door", "mcp_only", null)),

                    // CodeTools
                    ("dwg_send_code", "send_code", () => CodeTools.SendCode("return 1;")),
                    ("dwg_send_code", "send_code", () => CodeTools.SendCode("return McpTaskResult.Pass(1);", data: JsonElem("{\"x\":1}"), compile_only: true, result_contract: "task_v1", usage_context: "test", modules: new[] { "geo" })),

                    // AnnotationTools
                    ("dwg_create_text", "create_text", () => AnnotationTools.CreateText("Label", "{\"x\":0,\"y\":0,\"z\":0}", 2.5, 0.0, "A-TEXT", 7)),
                    ("dwg_create_mtext", "create_mtext", () => AnnotationTools.CreateMText("Multi", "{\"x\":0,\"y\":0,\"z\":0}", 100.0, 2.5, 0.0, "A-TEXT", 7)),
                    ("dwg_create_leader", "create_leader", () => AnnotationTools.CreateLeader("[{\"x\":0,\"y\":0},{\"x\":10,\"y\":5}]", "Note", "A-TEXT", 7)),
                    ("dwg_create_table", "create_table", () => AnnotationTools.CreateTable("{\"x\":0,\"y\":0,\"z\":0}", 2, 2, "[[\"A\",\"B\"],[\"C\",\"D\"]]", "A-TEXT")),

                    // BlockTools & BlockWriteTools
                    ("dwg_list_blocks", "list_blocks", () => BlockTools.ListBlocks()),
                    ("dwg_get_block_attributes", "get_block_attributes", () => BlockTools.GetBlockAttributes("7F5AD")),
                    ("dwg_insert_block", "insert_block", () => BlockWriteTools.InsertBlock("DOOR", "{\"x\":0,\"y\":0,\"z\":0}", @"C:\blocks\door.dwg", 1.0, 0.0, "{\"TAG\":\"D1\"}")),
                    ("dwg_set_block_attributes", "set_block_attributes", () => BlockWriteTools.SetBlockAttributes("7F5AD", "{\"TAG\":\"D2\"}", strict_tags: true)),
                    ("dwg_explode_block", "explode_block", () => BlockWriteTools.ExplodeBlock("7F5AD")),

                    // DimensionTools
                    ("dwg_create_linear_dimension", "create_linear_dimension", () => DimensionTools.CreateLinearDimension("{\"x\":0,\"y\":0}", "{\"x\":100,\"y\":0}", "{\"x\":50,\"y\":20}", 0.0, "A-DIM", "ISO-25")),
                    ("dwg_create_aligned_dimension", "create_aligned_dimension", () => DimensionTools.CreateAlignedDimension("{\"x\":0,\"y\":0}", "{\"x\":100,\"y\":50}", "{\"x\":50,\"y\":40}", "A-DIM", "ISO-25")),
                    ("dwg_create_radial_dimension", "create_radial_dimension", () => DimensionTools.CreateRadialDimension("7F5AD", "{\"x\":20,\"y\":20}", "A-DIM", "ISO-25")),
                    ("dwg_create_diameter_dimension", "create_diameter_dimension", () => DimensionTools.CreateDiameterDimension("7F5AD", "{\"x\":20,\"y\":20}", "A-DIM", "ISO-25")),

                    // ViewTools
                    ("dwg_zoom_extents", "zoom_extents", () => ViewTools.ZoomExtents()),
                    ("dwg_zoom_window", "zoom_window", () => ViewTools.ZoomWindow(new ViewPoint { X = 0, Y = 0, Z = 0 }, new ViewPoint { X = 100, Y = 100, Z = 0 })),
                    ("dwg_zoom_to_entity", "zoom_to_entity", () => ViewTools.ZoomToEntity("7F5AD")),
                    ("dwg_capture_view_image", "capture_view_image", () => ViewTools.CaptureViewImage(outPng, 800, "png", true, false, "fp-1", include_image: false)),
                    ("dwg_inspect_view_region", "inspect_view_region", () => ViewTools.InspectViewRegion("cap-1", new ViewImageRegion { Left = 0.1, Top = 0.1, Right = 0.9, Bottom = 0.9 }, 800)),
                    ("dwg_restore_view", "restore_view", () => ViewTools.RestoreView("cap-1", 800)),

                    // ExportTools
                    ("dwg_export_dxf", "export_dxf", () => ExportTools.ExportDxf(outDxf, overwrite_existing: true, allow_repo_output: false)),

                    // DrawingTools & DrawingWriteTools
                    ("dwg_get_variables", "get_variables", () => DrawingTools.GetVariables()),
                    ("dwg_set_system_variable", "set_system_variable", () => DrawingWriteTools.SetSystemVariable("CLAYER", JsonElem("\"0\""))),
                    ("dwg_save_drawing", "save_drawing", () => DrawingWriteTools.SaveDrawing(outDwg, confirm: true, overwrite_existing: true, allow_repo_output: false)),
                    ("dwg_purge_drawing", "purge_drawing", () => DrawingWriteTools.PurgeDrawing(dry_run: true, confirm: false))
                };

                // Ensure complete coverage of every plugin-dispatched [McpServerTool] registered in Program.ToolRegistrations.
                var serverOnlyTools = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "dwg_inspect_lisp",
                    "dwg_list_available_targets",
                    "dwg_get_current_target",
                    "dwg_switch_target",
                    "dwg_get_workflow",
                    "dwg_save_skill",
                    "dwg_delete_skill",
                    "dwg_get_report_history",
                    "dwg_record_change",
                    "dwg_get_change_records",
                    "dwg_list_baked_tools",
                    "dwg_list_bake_suggestions",
                    "dwg_create_bake_issue_draft",
                    "dwg_dismiss_bake_suggestion",
                    "dwg_run_lisp",
                    "dwg_list_code_modules",
                    "dwg_save_code_module",
                    "dwg_delete_code_module"
                };

                var declaredDispatched = toolTypes
                    .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
                    .Select(m => m.GetCustomAttribute<McpServerToolAttribute>()?.Name)
                    .Where(n => !string.IsNullOrWhiteSpace(n) && !serverOnlyTools.Contains(n))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

                var invokedMcpNames = invocations.Select(i => i.McpToolName).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var missing = declaredDispatched.Where(n => !invokedMcpNames.Contains(n)).OrderBy(n => n, StringComparer.Ordinal).ToArray();
                Assert.True(missing.Length == 0, "Contract test missing plugin-dispatched tools: " + string.Join(", ", missing));

                foreach (var (mcpToolName, expectedCommand, invoke) in invocations)
                {
                    var beforeCount = captured.Count;
                    await invoke();
                    var matched = captured.Skip(beforeCount)
                        .Where(e => string.Equals(e.Value<string>("cmd"), expectedCommand, StringComparison.OrdinalIgnoreCase))
                        .ToList();
                    Assert.True(matched.Count >= 1, $"Tool '{mcpToolName}' did not dispatch wire command '{expectedCommand}'.");

                    foreach (var env in matched)
                    {
                        var wireParams = env["params"] as JObject ?? new JObject();
                        wireEnvelopesByTool.Add((mcpToolName, expectedCommand, wireParams));
                    }
                }
                return true;
            });

            // Validate every captured wire payload against ToolCatalogBuilder AND ToolCatalogStore AND ActivityHistoryDetails sanitization.
            var failures = new List<string>();
            foreach (var (mcpToolName, wireCommand, wireParams) in wireEnvelopesByTool)
            {
                if (!catalogByToolName.TryGetValue(mcpToolName, out var catalogObj)
                    || catalogObj["parameters_schema"] is not JObject schemaObj)
                {
                    failures.Add($"{mcpToolName}: missing parameters_schema in ToolCatalogBuilder");
                    continue;
                }

                var storeEntry = ToolCatalogStore.FindTool(wireCommand);
                if (storeEntry == null || string.IsNullOrWhiteSpace(storeEntry.ParametersSchema))
                {
                    failures.Add($"{mcpToolName} ({wireCommand}): missing ParametersSchema in ToolCatalogStore");
                    continue;
                }

                var builderSchemaJson = schemaObj.ToString(Formatting.None);
                var wireParamsJson = wireParams.ToString(Formatting.None);

                var model = ActivityInputInspector.Inspect(builderSchemaJson, wireParamsJson);
                if (!model.HasSchema || model.ParseFailed)
                {
                    failures.Add($"{mcpToolName}: ActivityInputInspector failed (HasSchema={model.HasSchema}, ParseFailed={model.ParseFailed})");
                    continue;
                }

                var extras = model.Parameters.Where(p => p.IsExtra).Select(p => p.Name).ToArray();
                if (extras.Length > 0)
                {
                    failures.Add($"{mcpToolName} ({wireCommand}): unexpected IsExtra parameters [{string.Join(", ", extras)}]; wire={wireParamsJson}");
                }

                var storeModel = ActivityInputInspector.Inspect(storeEntry.ParametersSchema, wireParamsJson);
                var storeExtras = storeModel.Parameters.Where(p => p.IsExtra).Select(p => p.Name).ToArray();
                if (storeExtras.Length > 0)
                {
                    failures.Add($"{mcpToolName} ({wireCommand}) ToolCatalogStore: unexpected IsExtra parameters [{string.Join(", ", storeExtras)}]");
                }

                // Also verify ActivityHistoryDetails.Json sanitized payload matches schema cleanly with zero extra keys.
                var sanitizedJson = ActivityHistoryDetails.Json(wireParams, out var truncated);
                var sanitizedModel = ActivityInputInspector.Inspect(storeEntry.ParametersSchema, sanitizedJson, truncated);
                var sanitizedExtras = sanitizedModel.Parameters.Where(p => p.IsExtra).Select(p => p.Name).ToArray();
                if (sanitizedExtras.Length > 0)
                {
                    failures.Add($"{mcpToolName} ({wireCommand}) sanitized: unexpected IsExtra parameters [{string.Join(", ", sanitizedExtras)}]");
                }
            }

            Assert.True(failures.Count == 0, "Schema-vs-wire contract failures:\n" + string.Join("\n", failures));
        }

        private static JsonElement JsonElem(string json) => JsonDocument.Parse(json).RootElement.Clone();
    }
}
