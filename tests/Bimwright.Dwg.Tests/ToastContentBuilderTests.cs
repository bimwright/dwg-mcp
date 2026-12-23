using System;
using System.Linq;
using Bimwright.Dwg.Plugin;
using Bimwright.Dwg.Plugin.Views.Toast;
using Xunit;

namespace Bimwright.Dwg.Tests
{
    public class ToastContentBuilderTests
    {
        [Fact]
        public void BuildCompleted_get_drawing_info_includes_name_layout_layer()
        {
            var vm = ToastContentBuilder.BuildCompleted(
                toolName: "get_drawing_info",
                resultJson: "{\"drawing_name\":\"plan.dwg\",\"current_layout\":\"Model\",\"current_layer\":\"WALLS\"}",
                success: true,
                errorMessage: null,
                toolDescription: null
            );

            Assert.Equal("plan.dwg", vm.Summary);
            Assert.Contains("Model", vm.Detail);
            Assert.Contains("WALLS", vm.Detail);
        }

        [Fact]
        public void BuildCompleted_capture_view_image_sets_thumbnail_and_size()
        {
            var capturesDir = System.IO.Path.Combine(
                System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData),
                "Bimwright", "dwg-mcp", "captures");
            System.IO.Directory.CreateDirectory(capturesDir);
            var path = System.IO.Path.Combine(capturesDir, "toast-test-thumb.png");
            System.IO.File.WriteAllBytes(path, new byte[] { 0x89, 0x50, 0x4E, 0x47 });

            try
            {
                var vm = ToastContentBuilder.BuildCompleted(
                    toolName: "capture_view_image",
                    resultJson: $"{{\"output_path\":\"{path.Replace("\\", "\\\\")}\",\"width\":1600,\"height\":900,\"image_format\":\"png\",\"capture_id\":\"abcd1234ef56\"}}",
                    success: true,
                    errorMessage: null,
                    toolDescription: null
                );

                Assert.Contains("toast-test-thumb.png", vm.Summary);
                Assert.Contains("1600", vm.Summary);
                Assert.Contains("PNG", vm.Summary);
                Assert.Equal(path, vm.ThumbnailPath);
                Assert.Contains("Click to open", vm.Detail);
                Assert.Contains("abcd1234", vm.Detail);
            }
            finally
            {
                if (System.IO.File.Exists(path))
                    System.IO.File.Delete(path);
            }
        }

        [Fact]
        public void BuildCompleted_inspect_view_region_also_gets_snapshot_category()
        {
            var vm = ToastContentBuilder.BuildCompleted(
                toolName: "inspect_view_region",
                resultJson: "{\"output_path\":\"<local_path>\"}",
                success: true,
                errorMessage: null,
                toolDescription: null
            );

            Assert.Null(vm.ThumbnailPath);
        }

        [Fact]
        public void BuildCompleted_failure_uses_error_message()
        {
            var vm = ToastContentBuilder.BuildCompleted(
                toolName: "capture_view_image",
                resultJson: null,
                success: false,
                errorMessage: "output_path is required.",
                toolDescription: "Capture the active drawing."
            );

            Assert.Contains("output_path", vm.Summary);
            Assert.Contains("active drawing", vm.Detail);
            Assert.False(vm.Success);
        }

        [Fact]
        public void BuildCompleted_handles_local_path_placeholder_without_throwing()
        {
            var vm = ToastContentBuilder.BuildCompleted(
                toolName: "capture_view_image",
                resultJson: "{\"output_path\":\"<local_path>\",\"width\":800,\"height\":600}",
                success: true,
                errorMessage: null,
                toolDescription: null
            );

            Assert.Contains("image", vm.Summary);
            Assert.Null(vm.ThumbnailPath);
        }

        [Fact]
        public void BuildCompleted_send_code_shows_result_line()
        {
            var vm = ToastContentBuilder.BuildCompleted(
                toolName: "send_code",
                resultJson: "{\"ok\":true,\"result\":\"3 circles created\\nextra\",\"stdout\":\"\",\"error\":null}",
                success: true,
                errorMessage: null,
                toolDescription: null
            );

            Assert.Equal("3 circles created", vm.Summary);
        }

        [Theory]
        [InlineData("{\"ok\":true,\"result\":{\"circles\":3},\"stdout\":\"\",\"error\":null}")]
        [InlineData("{\"ok\":true,\"result\":[1,2,3],\"stdout\":\"\",\"error\":null}")]
        public void BuildCompleted_send_code_structured_result_uses_finished_copy(string result)
        {
            var vm = ToastContentBuilder.BuildCompleted("send_code", result, true, null, null);

            Assert.True(vm.Success);
            Assert.Equal("Script finished", vm.Summary);
        }

        [Fact]
        public void BuildCompleted_send_code_scalar_result_is_shown()
        {
            var vm = ToastContentBuilder.BuildCompleted("send_code", "{\"ok\":true,\"result\":42}", true, null, null);

            Assert.Equal("42", vm.Summary);
        }

        [Theory]
        [InlineData("get_drawing_profile", "{\"summary\":{\"entities\":12}}")]
        [InlineData("count_entities", "{\"total\":{\"model\":3}}")]
        [InlineData("get_drawing_info", "{\"drawing_name\":{\"value\":\"plan.dwg\"}}")]
        public void BuildCompleted_unexpected_field_types_fall_back_to_generic_copy(string tool, string result)
        {
            var vm = ToastContentBuilder.BuildCompleted(tool, result, true, null, null);

            Assert.True(vm.Success);
            Assert.Equal("Completed successfully", vm.Summary);
        }

        [Theory]
        [InlineData("query_entities", "Results: 4,000")]
        [InlineData("send_code", "Script finished")]
        public void BuildCompleted_parses_a_large_result_only_once(string tool, string summary)
        {
            // The card is built on AutoCAD's UI thread. Allocation stands in for time: it does not depend on the machine's load.
            var json = "{\"ok\":true,\"total\":4000,\"result\":[" + string.Join(",", Enumerable.Range(0, 4000)
                .Select(i => "{\"handle\":\"" + i + "\",\"layer\":\"Layer " + i + "\"}")) + "]}";
            long Allocated(Action action)
            {
                action(); // first call: JIT and static setup
                var before = GC.GetAllocatedBytesForCurrentThread();
                action();
                return GC.GetAllocatedBytesForCurrentThread() - before;
            }

            McpToastViewModel vm = null;
            var oneParse = Allocated(() => Newtonsoft.Json.Linq.JObject.Parse(json));
            var card = Allocated(() => vm = ToastContentBuilder.BuildCompleted(tool, json, true, null, null));

            Assert.True(vm.Success);
            Assert.Equal(summary, vm.Summary);
            Assert.True(card < oneParse * 1.5, $"The card allocated {card} bytes; one parse of the result allocates {oneParse}.");
        }

        [Fact]
        public void BuildCompleted_non_string_message_still_reads_valid_string_summary()
        {
            var vm = ToastContentBuilder.BuildCompleted(
                "get_drawing_profile", "{\"message\":{\"nested\":1},\"summary\":\"Profile ready\"}", true, null, null);

            Assert.True(vm.Success);
            Assert.Equal("Profile ready", vm.Summary);
        }

        [Fact]
        public void BuildCompleted_send_code_inner_error_surfaces()
        {
            var vm = ToastContentBuilder.BuildCompleted(
                toolName: "send_code",
                resultJson: "{\"ok\":false,\"result\":null,\"stdout\":\"\",\"error\":\"compile error: CS1002\"}",
                success: true,
                errorMessage: null,
                toolDescription: null
            );

            Assert.Contains("compile error", vm.Summary);
            Assert.False(vm.Success);
            var activity = new ActivityAggregator();
            activity.RecordResult(vm.Title, vm.Body, vm.Success, false, true);
            var card = activity.TakeRender().Card;
            Assert.Equal(0, card.Succeeded);
            Assert.Equal(1, card.Failed);
            Assert.True(card.HasFailure);
        }

        [Theory]
        [InlineData("send_code", "{\"ok\":false}")]
        [InlineData("dwg_send_code", "{\"ok\":false,\"error\":\"\"}")]
        public void BuildCompleted_script_failure_without_error_still_counts_as_failed(string tool, string result)
        {
            var vm = ToastContentBuilder.BuildCompleted(tool, result, true, null, null);
            Assert.False(vm.Success);
            Assert.Equal("Tool call failed", vm.Summary);
        }

        [Fact]
        public void BuildCompleted_rewrite_reports_processed_and_failed()
        {
            var vm = ToastContentBuilder.BuildCompleted(
                toolName: "translate_and_rewrite",
                resultJson: "{\"results\":[{\"ok\":true},{\"ok\":false},{\"ok\":true}]}",
                success: true,
                errorMessage: null,
                toolDescription: null
            );

            Assert.Equal("Processed 3 texts", vm.Summary);
            Assert.Contains("1 failed", vm.Detail);
        }

        [Fact]
        public void BuildCompleted_update_texts_accepts_top_level_array()
        {
            var vm = ToastContentBuilder.BuildCompleted(
                toolName: "update_texts",
                resultJson: "[{\"ok\":true},{\"ok\":true}]",
                success: true,
                errorMessage: null,
                toolDescription: null
            );

            Assert.Equal("Processed 2 texts", vm.Summary);
        }

        [Fact]
        public void BuildCompleted_list_layers_uses_array_length()
        {
            var vm = ToastContentBuilder.BuildCompleted(
                toolName: "list_layers",
                resultJson: "{\"layers\":[{\"name\":\"0\"},{\"name\":\"WALLS\"}]}",
                success: true,
                errorMessage: null,
                toolDescription: null
            );

            Assert.Equal("Items: 2", vm.Summary);
        }

        [Fact]
        public void BuildCompleted_count_entities_uses_count()
        {
            var vm = ToastContentBuilder.BuildCompleted(
                toolName: "count_entities",
                resultJson: "{\"count\":42}",
                success: true,
                errorMessage: null,
                toolDescription: null
            );

            Assert.Equal("Items: 42", vm.Summary);
        }

        [Fact]
        public void BuildCompleted_export_dxf_shows_filename()
        {
            var vm = ToastContentBuilder.BuildCompleted(
                toolName: "export_dxf",
                resultJson: "{\"output_path\":\"<local_path>\"}",
                success: true,
                errorMessage: null,
                toolDescription: null
            );

            Assert.Equal("file", vm.Summary);
            Assert.Null(vm.ThumbnailPath);
        }

        [Fact]
        public void BuildCompleted_null_result_uses_generic_success_copy()
        {
            var vm = ToastContentBuilder.BuildCompleted(
                toolName: "list_layers",
                resultJson: null,
                success: true,
                errorMessage: null,
                toolDescription: null
            );

            Assert.Equal("Completed successfully", vm.Summary);
            Assert.Equal("List Layers", vm.Detail);
        }

        [Theory]
        [InlineData(@"C:\Windows\System32\cmd.exe")]
        [InlineData(null)]
        [InlineData("<local_path>")]
        public void IsSafeImagePath_rejects_unsafe_paths(string path)
        {
            Assert.False(ToastContentBuilder.IsSafeImagePath(path));
        }

        [Fact]
        public void IsSafeImagePath_rejects_sibling_of_captures_directory()
        {
            var localAppData = System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData);
            var siblingDir = System.IO.Path.Combine(localAppData, "Bimwright", "dwg-mcp", "capturesEvil");
            System.IO.Directory.CreateDirectory(siblingDir);
            var path = System.IO.Path.Combine(siblingDir, "evil.png");
            System.IO.File.WriteAllBytes(path, new byte[] { 0x89, 0x50, 0x4E, 0x47 });

            try
            {
                Assert.False(ToastContentBuilder.IsSafeImagePath(path));
            }
            finally
            {
                if (System.IO.File.Exists(path))
                    System.IO.File.Delete(path);
                try { System.IO.Directory.Delete(siblingDir); } catch { }
            }
        }
    }

    public class ToolNameFormatterTests
    {
        [Theory]
        [InlineData("capture_view_image", "Capture View Image")]
        [InlineData("export_dxf", "Export DXF")]
        [InlineData("run_lisp", "Run LISP")]
        [InlineData("create_mtext", "Create MTEXT")]
        [InlineData("get_drawing_info", "Get Drawing Info")]
        public void Format_humanizes_wire_names(string wire, string expected)
        {
            Assert.Equal(expected, ToolNameFormatter.Format(wire));
        }
    }

    // Shares the static PluginSettings.FilePathOverride with the other settings tests, so it must not run in parallel with them.
    [Collection("Toast position settings")]
    public class PluginSettingsTests : IDisposable
    {
        private readonly string _dir;

        public PluginSettingsTests()
        {
            _dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "dwg-settings-test-" + Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(_dir);
            PluginSettings.FilePathOverride = System.IO.Path.Combine(_dir, "settings.json");
        }

        public void Dispose()
        {
            PluginSettings.FilePathOverride = null;
            try { System.IO.Directory.Delete(_dir, recursive: true); } catch { }
        }

        [Fact]
        public void SaveEnableToast_round_trips_through_file()
        {
            PluginSettings.SaveEnableToast(false);
            Assert.Equal(false, PluginSettings.ReadEnableToast(PluginSettings.FilePathOverride));

            PluginSettings.SaveEnableToast(true);
            Assert.Equal(true, PluginSettings.ReadEnableToast(PluginSettings.FilePathOverride));
        }

        [Fact]
        public void SaveEnableToast_preserves_other_keys()
        {
            System.IO.File.WriteAllText(PluginSettings.FilePathOverride, "{\"otherKey\":42,\"enableToast\":true}");
            PluginSettings.SaveEnableToast(false);
            var json = Newtonsoft.Json.Linq.JObject.Parse(System.IO.File.ReadAllText(PluginSettings.FilePathOverride));
            Assert.Equal(42, json["otherKey"].ToObject<int>());
            Assert.False(json["enableToast"].ToObject<bool>());
        }

        [Fact]
        public void LoadToastEnabled_defaults_true_when_nothing_set()
        {
            // FilePathOverride points at a nonexistent file in a fresh dir.
            var env = System.Environment.GetEnvironmentVariable(PluginSettings.EnvEnableToast);
            if (env != null)
                return; // env overlay legitimately wins; skip assertion under it
            Assert.True(PluginSettings.LoadToastEnabled());
        }

        [Theory]
        [InlineData("off", true, false)]
        [InlineData(" ON ", false, true)]
        [InlineData("invalid", false, false)]
        [InlineData(null, false, false)]
        public void LoadToastEnabled_uses_DWG_env_before_file(string value, bool fileValue, bool expected)
        {
            const string envName = "BIMWRIGHT_DWG_ENABLE_TOAST";
            var previous = Environment.GetEnvironmentVariable(envName);
            try
            {
                PluginSettings.SaveEnableToast(fileValue);
                Environment.SetEnvironmentVariable(envName, value);
                Assert.Equal(expected, PluginSettings.LoadToastEnabled());
                Assert.Equal(fileValue, PluginSettings.ReadEnableToast(PluginSettings.FilePathOverride));
            }
            finally { Environment.SetEnvironmentVariable(envName, previous); }
        }

        [Fact]
        public void LoadToastEnabled_ignores_the_unscoped_legacy_env()
        {
            const string envName = "BIMWRIGHT_DWG_ENABLE_TOAST";
            const string legacyName = "BIMWRIGHT_ENABLE_TOAST";
            var previous = Environment.GetEnvironmentVariable(envName);
            var previousLegacy = Environment.GetEnvironmentVariable(legacyName);
            try
            {
                Environment.SetEnvironmentVariable(envName, null);
                Environment.SetEnvironmentVariable(legacyName, "off");
                Assert.True(PluginSettings.LoadToastEnabled());
                PluginSettings.SaveEnableToast(false);
                Environment.SetEnvironmentVariable(legacyName, "on");
                Assert.False(PluginSettings.LoadToastEnabled());
            }
            finally
            {
                Environment.SetEnvironmentVariable(envName, previous);
                Environment.SetEnvironmentVariable(legacyName, previousLegacy);
            }
        }

        [Theory]
        [InlineData("1", true)]
        [InlineData("0", false)]
        [InlineData("true", true)]
        [InlineData("off", false)]
        [InlineData("garbage", null)]
        [InlineData(null, null)]
        public void ParseBool_handles_common_spellings(string raw, bool? expected)
        {
            Assert.Equal(expected, PluginSettings.ParseBool(raw));
        }

        [Fact]
        public void SaveToastIdleSeconds_keeps_only_the_allowed_values()
        {
            Assert.True(PluginSettings.SaveToastIdleSeconds(30));
            Assert.Equal(30, PluginSettings.LoadToastIdleSeconds());

            Assert.True(PluginSettings.SaveToastIdleSeconds(15));
            Assert.Equal(PluginSettings.DefaultToastIdleSeconds, PluginSettings.ReadToastIdleSeconds(PluginSettings.FilePathOverride));
        }

        [Fact]
        public void SaveToastIdleSeconds_preserves_enableToast()
        {
            PluginSettings.SaveEnableToast(false);
            PluginSettings.SaveToastIdleSeconds(60);
            Assert.False(PluginSettings.ReadEnableToast(PluginSettings.FilePathOverride));
            Assert.Equal(60, PluginSettings.ReadToastIdleSeconds(PluginSettings.FilePathOverride));
        }

        [Fact]
        public void LoadShowBranding_defaults_false_when_nothing_set()
        {
            Assert.False(PluginSettings.LoadShowBranding());
        }

        [Fact]
        public void SaveShowBranding_round_trips_and_preserves_other_keys()
        {
            PluginSettings.SaveEnableToast(false);
            PluginSettings.SaveToastIdleSeconds(30);

            Assert.True(PluginSettings.SaveShowBranding(true));
            Assert.True(PluginSettings.LoadShowBranding());
            Assert.False(PluginSettings.ReadEnableToast(PluginSettings.FilePathOverride));
            Assert.Equal(30, PluginSettings.ReadToastIdleSeconds(PluginSettings.FilePathOverride));

            Assert.True(PluginSettings.SaveShowBranding(false));
            Assert.False(PluginSettings.LoadShowBranding());
        }

        [Theory]
        [InlineData("{ not json")]
        [InlineData("[1, 2]")]
        public void Save_refuses_to_overwrite_a_file_it_cannot_parse(string content)
        {
            System.IO.File.WriteAllText(PluginSettings.FilePathOverride, content);
            Assert.False(PluginSettings.SaveEnableToast(false));
            Assert.False(PluginSettings.SaveShowBranding(true));
            Assert.False(PluginSettings.SaveToastIdleSeconds(30));
            Assert.Equal(content, System.IO.File.ReadAllText(PluginSettings.FilePathOverride));
        }

        [Fact]
        public void Save_over_a_blank_file_writes_a_fresh_object()
        {
            System.IO.File.WriteAllText(PluginSettings.FilePathOverride, "   ");
            Assert.True(PluginSettings.SaveShowBranding(true));
            Assert.True(PluginSettings.LoadShowBranding());
        }
    }
}
