using System;
using System.IO;
using System.Security.Cryptography;
using ModelContextProtocol.Protocol;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Bimwright.Dwg.Plugin;
using Bimwright.Dwg.Plugin.Export;

namespace Bimwright.Dwg.Server
{
    internal static class ViewImageResponse
    {
        internal const int MaxImageBytes = 8 * 1024 * 1024;
        private const int ReadChunkBytes = 16 * 1024;

        internal static CallToolResult FromJson(
            string json,
            bool includeImage = true,
            string expectedOutputPath = null,
            bool requireDefaultCapturesDir = false)
        {
            var response = JObject.Parse(json);
            var result = new CallToolResult { IsError = response["ok"]?.Value<bool>() != true };
            ImageContentBlock image = null;
            if (result.IsError != true)
            {
                if (!includeImage)
                {
                    response["image_delivery"] = new JObject
                    {
                        ["ok"] = true,
                        ["omitted"] = true,
                        ["reason"] = "include_image_false"
                    };
                }
                else
                {
                    try
                    {
                        var data = response["result"];
                        string path = (string)data?["output_path"];
                        string mime = Path.GetExtension(path)?.ToLowerInvariant() switch
                        {
                            ".png" => "image/png",
                            ".jpg" or ".jpeg" => "image/jpeg",
                            ".bmp" => "image/bmp",
                            _ => throw new InvalidOperationException("Capture returned an unsupported image format.")
                        };

                        var pathError = ExportPathPolicy.ValidateReadFilePath(
                            path, "output_path", ExportPathPolicy.AllowedImageExtensions, requireExists: false, out var canonical);
                        if (pathError != null)
                            throw new InvalidOperationException(pathError);

                        if (!string.IsNullOrWhiteSpace(expectedOutputPath))
                        {
                            var expectedError = ExportPathPolicy.ValidateReadFilePath(
                                expectedOutputPath, "output_path", ExportPathPolicy.AllowedImageExtensions, requireExists: false, out var expectedCanonical);
                            if (expectedError != null || !string.Equals(canonical, expectedCanonical, StringComparison.OrdinalIgnoreCase))
                                throw new InvalidOperationException("Capture output_path does not match the requested path.");
                        }
                        else if (requireDefaultCapturesDir)
                        {
                            var capturesRoot = ExportPathPolicy.ResolveCanonicalPathBestEffort(PathAllowlist.CapturesDirectory);
                            if (!PathAllowlist.IsUnderRoot(canonical, capturesRoot))
                                throw new InvalidOperationException("Capture output_path is outside the captures directory.");
                        }

                        byte[] bytes;
                        using (var stream = new FileStream(canonical, FileMode.Open, FileAccess.Read, FileShare.Read))
                        {
                            if (stream.CanSeek && stream.Length > MaxImageBytes)
                                throw new InvalidOperationException("Inline image must be at most 8 MiB; retry capture with a smaller pixel_size. The saved image remains available.");

                            bytes = ReadBounded(stream, MaxImageBytes, out var overCap);
                            if (overCap || bytes.Length <= 0)
                                throw new InvalidOperationException("Inline image must be at most 8 MiB; retry capture with a smaller pixel_size. The saved image remains available.");
                        }

                        string hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
                        if (!string.Equals(hash, (string)data["sha256"], StringComparison.OrdinalIgnoreCase))
                            throw new InvalidOperationException("Saved capture bytes no longer match the capture SHA-256; capture again.");

                        image = ImageContentBlock.FromBytes(bytes, mime);
                        response["image_delivery"] = new JObject { ["ok"] = true, ["mime_type"] = mime };
                    }
                    catch (Exception ex)
                    {
                        // Preserve successful capture metadata even if file access/delivery
                        // fails. Navigation has already completed; do not retry it blindly.
                        result.IsError = true;
                        response["image_delivery"] = new JObject
                        {
                            ["ok"] = false,
                            ["error"] = ErrorSanitizer.Sanitize(ex.Message)
                        };
                    }
                }
            }
            result.Content.Add(new TextContentBlock { Text = response.ToString(Formatting.None) });
            if (image != null) result.Content.Add(image);
            return result;
        }

        internal static byte[] ReadBounded(Stream stream, int maxBytes, out bool overCap)
        {
            overCap = false;
            var buffer = new byte[Math.Min(ReadChunkBytes, Math.Max(1, maxBytes))];
            using var ms = new MemoryStream();
            while (true)
            {
                var remaining = maxBytes - (int)ms.Length;
                var toRead = Math.Min(buffer.Length, remaining + 1);
                var read = stream.Read(buffer, 0, toRead);
                if (read == 0)
                    return ms.ToArray();

                if (ms.Length + read > maxBytes)
                {
                    overCap = true;
                    return Array.Empty<byte>();
                }

                ms.Write(buffer, 0, read);
            }
        }
    }
}
