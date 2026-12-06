using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Bimwright.Dwg.Server;
using Bimwright.Dwg.Server.Tools;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Bimwright.Dwg.Tests
{
    public class ViewImageResponseTests
    {
        // A real 1x1 PNG: no host or image libraries needed.
        private static readonly byte[] Png = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+a6xkAAAAASUVORK5CYII=");

        private static JObject Response(string path) => new JObject
        {
            ["ok"] = true,
            ["result"] = new JObject
            {
                ["capture_id"] = "capture1", ["output_path"] = path,
                ["sha256"] = Convert.ToHexString(SHA256.HashData(Png)).ToLowerInvariant()
            }
        };

        [Fact]
        public void Capture_delivers_exact_hashed_bytes_as_MCP_image_and_preserves_JSON()
        {
            string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".png");
            try
            {
                File.WriteAllBytes(path, Png);
                var result = ViewImageResponse.FromJson(Response(path).ToString());
                Assert.False(result.IsError);
                var image = Assert.Single(result.Content.OfType<ImageContentBlock>());
                Assert.Equal("image/png", image.MimeType);
                Assert.Equal(Png, image.DecodedData.ToArray());
                var text = JObject.Parse(Assert.Single(result.Content.OfType<TextContentBlock>()).Text);
                Assert.True((bool)text["ok"]);
                Assert.Equal(path, (string)text["result"]["output_path"]);
                Assert.True((bool)text["image_delivery"]["ok"]);
            }
            finally { File.Delete(path); }
        }

        [Theory]
        [InlineData("tamper")]
        [InlineData("missing")]
        [InlineData("oversize")]
        public void Delivery_failures_never_attach_wrong_bytes_and_keep_successful_capture_metadata(string mode)
        {
            string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".png");
            try
            {
                if (mode == "tamper") File.WriteAllBytes(path, new byte[] { 1, 2, 3 });
                if (mode == "oversize")
                {
                    using var stream = File.Create(path);
                    stream.SetLength(ViewImageResponse.MaxImageBytes + 1L);
                }
                var result = ViewImageResponse.FromJson(Response(path).ToString());
                Assert.True(result.IsError);
                Assert.Empty(result.Content.OfType<ImageContentBlock>());
                var text = JObject.Parse(Assert.Single(result.Content.OfType<TextContentBlock>()).Text);
                Assert.True((bool)text["ok"]);
                Assert.False((bool)text["image_delivery"]["ok"]);
                Assert.Equal("capture1", (string)text["result"]["capture_id"]);
            }
            finally { File.Delete(path); }
        }

        [Fact]
        public void Plugin_failure_passes_through_as_MCP_error_without_file_access()
        {
            var result = ViewImageResponse.FromJson("{'ok':false,'error':'stale capture'}");
            Assert.True(result.IsError);
            Assert.Single(result.Content);
            Assert.Contains("stale capture", ((TextContentBlock)result.Content[0]).Text);
        }

        [Fact]
        public void Actual_MCP_region_schema_requires_four_numbers_not_recursive_JToken_arrays()
        {
            var tool = McpServerTool.Create(typeof(ViewTools).GetMethod(nameof(ViewTools.InspectViewRegion)), (object)null);
            var schema = tool.ProtocolTool.InputSchema.GetProperty("properties").GetProperty("region");
            Assert.Equal("object", schema.GetProperty("type").GetString());
            var fields = schema.GetProperty("properties");
            foreach (string name in new[] { "left", "top", "right", "bottom" })
            {
                Assert.Equal("number", fields.GetProperty(name).GetProperty("type").GetString());
                Assert.Contains(schema.GetProperty("required").EnumerateArray(), value => value.GetString() == name);
            }
        }

        [Fact]
        public void Region_DTO_binding_rejects_missing_coordinate_instead_of_defaulting_to_zero()
        {
            Assert.Throws<System.Text.Json.JsonException>(() => System.Text.Json.JsonSerializer.Deserialize<ViewImageRegion>(
                "{\"left\":0.1,\"top\":0.2,\"right\":0.9}"));
            var region = System.Text.Json.JsonSerializer.Deserialize<ViewImageRegion>(
                "{\"left\":0.1,\"top\":0.2,\"right\":0.9,\"bottom\":0.8}");
            Assert.Equal(0.8, region.Bottom);
        }

        [Fact]
        public void Include_image_false_omits_image_block_without_reading_disk()
        {
            string missingPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".png");
            var result = ViewImageResponse.FromJson(Response(missingPath).ToString(), includeImage: false);
            Assert.False(result.IsError);
            Assert.Empty(result.Content.OfType<ImageContentBlock>());
            var text = JObject.Parse(Assert.Single(result.Content.OfType<TextContentBlock>()).Text);
            Assert.True((bool)text["ok"]);
            Assert.True((bool)text["image_delivery"]["ok"]);
            Assert.True((bool)text["image_delivery"]["omitted"]);
            Assert.Equal("include_image_false", (string)text["image_delivery"]["reason"]);
        }

        [Theory]
        [InlineData(@"\\attacker.example\share\capture.png")]
        [InlineData(@"\\.\C:\temp\capture.png")]
        [InlineData(@"C:\temp\capture.png:stream")]
        public void Delivery_rejects_unc_device_and_ads_output_paths(string path)
        {
            var result = ViewImageResponse.FromJson(Response(path).ToString());
            Assert.True(result.IsError);
            Assert.Empty(result.Content.OfType<ImageContentBlock>());
            var text = JObject.Parse(Assert.Single(result.Content.OfType<TextContentBlock>()).Text);
            Assert.False((bool)text["image_delivery"]["ok"]);
        }

        [Fact]
        public void Delivery_rejects_path_mismatch_and_outside_default_captures_directory()
        {
            string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".png");
            string otherPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".png");
            try
            {
                File.WriteAllBytes(path, Png);
                var mismatch = ViewImageResponse.FromJson(Response(path).ToString(), includeImage: true, expectedOutputPath: otherPath);
                Assert.True(mismatch.IsError);
                Assert.Empty(mismatch.Content.OfType<ImageContentBlock>());

                var outsideCaptures = ViewImageResponse.FromJson(Response(path).ToString(), includeImage: true, requireDefaultCapturesDir: true);
                Assert.True(outsideCaptures.IsError);
                Assert.Empty(outsideCaptures.Content.OfType<ImageContentBlock>());
            }
            finally { if (File.Exists(path)) File.Delete(path); }
        }

        [Fact]
        public void Delivery_rejects_directory_junction_capture_path()
        {
            if (!OperatingSystem.IsWindows()) return;
            var root = Path.Combine(Path.GetTempPath(), "dwg-cap-junction-" + Guid.NewGuid().ToString("N"));
            var target = Path.Combine(root, "real");
            var link = Path.Combine(root, "link");
            Directory.CreateDirectory(target);
            var realFile = Path.Combine(target, "view.png");
            File.WriteAllBytes(realFile, Png);
            try
            {
                using (var proc = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                }))
                {
                    Assert.NotNull(proc);
                    Assert.True(proc.WaitForExit(5000));
                    Assert.Equal(0, proc.ExitCode);
                }

                var result = ViewImageResponse.FromJson(Response(Path.Combine(link, "view.png")).ToString());
                Assert.True(result.IsError);
                Assert.Empty(result.Content.OfType<ImageContentBlock>());
            }
            finally
            {
                try { if (Directory.Exists(link)) Directory.Delete(link); } catch { }
                try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch { }
            }
        }

        [Fact]
        public void ReadBounded_stops_above_cap_on_non_seekable_stream()
        {
            using var stream = new NonSeekableMemoryStream(new byte[32]);
            var exact = ViewImageResponse.ReadBounded(stream, 32, out var overExact);
            Assert.False(overExact);
            Assert.Equal(32, exact.Length);

            using var oversize = new NonSeekableMemoryStream(new byte[33]);
            var capped = ViewImageResponse.ReadBounded(oversize, 32, out var overCap);
            Assert.True(overCap);
            Assert.Empty(capped);
        }

        private sealed class NonSeekableMemoryStream : MemoryStream
        {
            public NonSeekableMemoryStream(byte[] buffer) : base(buffer, writable: false) { }
            public override bool CanSeek => false;
            public override long Length => throw new NotSupportedException();
        }
    }

    [Collection("Script handlers")]
    public class ViewToolsCaptureShellTests : IDisposable
    {
        private readonly DwgMcpConfig _originalConfig = ServerState.Config;
        private readonly Func<string, object, Task<McpResponse>> _originalSendOverride = ToolGateway.SendOverride;

        public void Dispose()
        {
            ServerState.Config = _originalConfig;
            ToolGateway.SendOverride = _originalSendOverride;
        }

        [Fact]
        public async Task CaptureViewImage_include_image_false_omits_flag_from_wire_params_and_returns_text_only()
        {
            ServerState.Config = new DwgMcpConfig();
            JObject sentParams = null;
            var missingPath = Path.Combine(Path.GetTempPath(), "dwg-capture-not-read-" + Guid.NewGuid().ToString("N") + ".png");
            ToolGateway.SendOverride = (cmd, p) =>
            {
                Assert.Equal("capture_view_image", cmd);
                sentParams = p as JObject ?? JObject.FromObject(p);
                return Task.FromResult(new McpResponse
                {
                    Ok = true,
                    Result = new JObject
                    {
                        ["capture_id"] = "cap-shell-1",
                        ["output_path"] = missingPath
                    }
                });
            };

            var result = await ViewTools.CaptureViewImage(output_path: missingPath, include_image: false);

            Assert.NotNull(sentParams);
            Assert.Null(sentParams["include_image"]);
            Assert.Equal(missingPath, sentParams.Value<string>("output_path"));
            Assert.NotEqual(true, result.IsError);
            Assert.Empty(result.Content.OfType<ImageContentBlock>());
            var text = Assert.Single(result.Content.OfType<TextContentBlock>()).Text;
            var body = JObject.Parse(text);
            Assert.True(body.Value<bool>("ok"));
            Assert.Equal("cap-shell-1", body["result"].Value<string>("capture_id"));
        }
    }
}
