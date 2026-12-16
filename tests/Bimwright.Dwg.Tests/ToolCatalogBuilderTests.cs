using System.ComponentModel;
using System.Linq;
using System.Threading;
using Bimwright.Dwg.Server;
using ModelContextProtocol.Server;
using Newtonsoft.Json.Linq;
using Bimwright.Dwg.Server.Tools;
using Xunit;

namespace Bimwright.Dwg.Tests
{
    public class ToolCatalogBuilderTests
    {
        private enum SampleMode { Fast, Accurate }

        private static class SyntheticTools
        {
            [McpServerTool(Name = "dwg_synthetic_sample", ReadOnly = true)]
            [Description("First line.\n   Second   line.")]
            public static string Sample(
                [Description("Required text")] string name,
                [Description("Mode choice")] SampleMode mode = SampleMode.Accurate,
                CancellationToken ct = default,
                McpServer server = null) => string.Empty;
        }

        [Fact]
        public void Build_reads_mcp_tool_names_and_the_shared_timeout()
        {
            var catalog = ToolCatalogBuilder.Build(new[] { typeof(ViewTools) });
            var names = catalog["tools"].Select(tool => tool.Value<string>("name")).ToArray();

            Assert.Contains("dwg_capture_view_image", names);
            Assert.Contains("dwg_restore_view", names);
            Assert.All(catalog["tools"], tool =>
            {
                Assert.Equal("built-in", tool.Value<string>("source"));
                Assert.Equal(ToolCatalogBuilder.TimeoutSeconds, tool.Value<int>("timeout_seconds"));
                Assert.False(string.IsNullOrWhiteSpace(tool.Value<string>("description")));
                Assert.False(string.IsNullOrWhiteSpace(tool.Value<string>("full_description_en")));
                Assert.True(tool.Value<string>("full_description_en").Length <= ToolCatalogBuilder.MaxFullDescriptionLength);
                var schema = Assert.IsType<JObject>(tool["parameters_schema"]);
                Assert.Equal("object", schema.Value<string>("type"));
                Assert.IsType<JObject>(schema["properties"]);
            });
        }

        [Fact]
        public void Build_reflects_parameters_schema_and_skips_framework_parameters()
        {
            var catalog = ToolCatalogBuilder.Build(new[] { typeof(SyntheticTools) });
            var tool = Assert.Single(catalog["tools"]);
            Assert.Equal("First line. Second line.", tool.Value<string>("full_description_en"));

            var schema = Assert.IsType<JObject>(tool["parameters_schema"]);
            var props = Assert.IsType<JObject>(schema["properties"]);
            Assert.NotNull(props["name"]);
            Assert.NotNull(props["mode"]);
            Assert.Null(props["ct"]);
            Assert.Null(props["server"]);

            Assert.Equal("string", props["name"].Value<string>("type"));
            Assert.Equal("Required text", props["name"].Value<string>("description"));
            Assert.Equal("string", props["mode"].Value<string>("type"));
            Assert.Equal(new[] { "Fast", "Accurate" }, props["mode"]["enum"].Select(t => t.Value<string>()).ToArray());
            Assert.Equal("Accurate", props["mode"].Value<string>("default"));

            var required = Assert.IsType<JArray>(schema["required"]);
            Assert.Equal(new[] { "name" }, required.Select(t => t.Value<string>()).ToArray());
        }
    }
}
