using Bimwright.Dwg.Plugin.ToolCatalog;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Bimwright.Dwg.Tests
{
    public class ToolCatalogStoreTests
    {
        public ToolCatalogStoreTests()
        {
            ToolCatalogStore.Clear();
        }

        [Fact]
        public void Accepts_a_tool_array_and_sorts_by_name()
        {
            var error = ToolCatalogStore.AcceptJson(JObject.Parse(@"{
                ""tools"": [
                    { ""name"": ""dwg_zoom_extents"", ""description"": ""Zoom"", ""source"": ""built-in"", ""timeout_seconds"": 30 },
                    { ""name"": ""dwg_capture_view_image"", ""description"": ""Capture"", ""source"": ""built-in"", ""timeout_seconds"": 30 }
                ]
            }"));

            Assert.Null(error);
            Assert.Equal(ToolCatalogStatus.Current, ToolCatalogStore.Status);
            var tools = ToolCatalogStore.Snapshot();
            Assert.Equal("dwg_capture_view_image", tools[0].Name);
            Assert.Equal("dwg_zoom_extents", tools[1].Name);
            Assert.Equal(30, tools[0].TimeoutSeconds);
        }

        [Fact]
        public void Missing_tools_array_is_invalid_and_clears_the_previous_list()
        {
            ToolCatalogStore.AcceptJson(JObject.Parse(@"{ ""tools"": [ { ""name"": ""dwg_a"", ""source"": ""built-in"" } ] }"));
            var error = ToolCatalogStore.AcceptJson(JObject.Parse("{}"));

            Assert.False(string.IsNullOrEmpty(error));
            Assert.Equal(ToolCatalogStatus.Invalid, ToolCatalogStore.Status);
            Assert.Empty(ToolCatalogStore.Snapshot());
        }

        [Fact]
        public void Non_object_items_are_skipped_not_thrown()
        {
            var error = ToolCatalogStore.AcceptJson(JObject.Parse(@"{
                ""tools"": [ 5, ""x"", { ""name"": ""dwg_a"", ""source"": ""built-in"" } ]
            }"));

            Assert.Null(error);
            Assert.Equal(ToolCatalogStatus.Current, ToolCatalogStore.Status);
            Assert.Single(ToolCatalogStore.Snapshot());
        }

        [Fact]
        public void Clear_returns_to_empty()
        {
            ToolCatalogStore.AcceptJson(JObject.Parse(@"{ ""tools"": [ { ""name"": ""dwg_a"" } ] }"));
            ToolCatalogStore.Clear();
            Assert.Equal(ToolCatalogStatus.Empty, ToolCatalogStore.Status);
            Assert.Empty(ToolCatalogStore.Snapshot());
        }

        [Fact]
        public void Accepts_full_description_and_schema_and_resolves_prefix_and_bake_alias()
        {
            var error = ToolCatalogStore.AcceptJson(JObject.Parse(@"{
                ""tools"": [
                    {
                        ""name"": ""dwg_list_layers"",
                        ""description"": ""Short"",
                        ""full_description_en"": ""Full normalized server description."",
                        ""parameters_schema"": { ""type"": ""object"", ""properties"": { ""include_counts"": { ""type"": ""boolean"", ""default"": false } } },
                        ""source"": ""built-in"",
                        ""timeout_seconds"": 30
                    },
                    {
                        ""name"": ""dwg_accept_bake_suggestion"",
                        ""description"": ""Accept bake"",
                        ""full_description_en"": ""Full bake description."",
                        ""source"": ""built-in"",
                        ""timeout_seconds"": 30
                    }
                ]
            }"));

            Assert.Null(error);
            var layers = ToolCatalogStore.FindTool("list_layers");
            Assert.NotNull(layers);
            Assert.Equal("dwg_list_layers", layers.Name);
            Assert.Equal("Full normalized server description.", layers.FullDescriptionEn);
            Assert.Contains("include_counts", layers.ParametersSchema);

            Assert.Same(layers, ToolCatalogStore.FindTool("DWG_LIST_LAYERS"));

            var bake = ToolCatalogStore.FindTool("apply_bake");
            Assert.NotNull(bake);
            Assert.Equal("dwg_accept_bake_suggestion", bake.Name);
            Assert.Equal("Full bake description.", bake.FullDescriptionEn);
        }
    }
}
