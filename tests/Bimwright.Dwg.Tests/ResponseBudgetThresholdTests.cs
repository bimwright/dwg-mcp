using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using Bimwright.Dwg.Server;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Bimwright.Dwg.Tests;

/// <summary>
/// FC-RSP-01/04/05 and D6 with the default configuration: a result without an image block warns at 64 KiB and 256 KiB
/// and goes to the output store above 1 MiB, for every tool; a result with an image block keeps 1 MiB / 8 MiB / 80 MiB.
/// Each case is built to an exact final UTF-8 size.
/// </summary>
public class ResponseBudgetThresholdTests : OutputArtifactTestScope
{
    internal const int KiB = 1024, MiB = 1024 * 1024;
    internal const string ReadTool = "dwg_get_entity_properties", WriteTool = "dwg_create_line";

    /// <summary>
    /// A successful result of exactly <paramref name="bytes"/> final bytes. ASCII padding and an image of zero bytes
    /// (base64 "AAAA") are never escaped, so each padding character adds one byte.
    /// </summary>
    internal static CallToolResult Sized(int bytes, bool image = false)
    {
        var picture = image ? ImageContentBlock.FromBytes(new byte[(bytes - 4 * KiB) / 4 * 3], "image/png") : null;
        CallToolResult Build(int padding)
        {
            var body = new JObject { ["ok"] = true, ["result"] = new JObject { ["value"] = new string('x', padding) } };
            var content = new List<ContentBlock> { new TextContentBlock { Text = body.ToString(Newtonsoft.Json.Formatting.None) } };
            if (picture != null) content.Add(picture);
            return new CallToolResult { Content = content };
        }
        var result = Build(bytes - ResponseBudget.Measure(Build(0)));
        Assert.Equal(bytes, ResponseBudget.Measure(result));
        return result;
    }

    public static IEnumerable<object[]> Cases()
    {
        var text = new (int Bytes, string Delivery)[]
        {
            (64 * KiB - 1, "plain"), (64 * KiB, "warning"), (64 * KiB + 1, "warning"),
            (256 * KiB - 1, "warning"), (256 * KiB, "strong_warning"), (256 * KiB + 1, "strong_warning"),
            // Within the budget, but the warning itself would not fit: delivered as is.
            (MiB - 1, "plain"), (MiB, "plain"), (MiB + 1, "over_budget")
        };
        var image = new (int Bytes, string Delivery)[]
        {
            (MiB - 1, "plain"), (MiB, "warning"), (MiB + 1, "warning"),
            (8 * MiB - 1, "warning"), (8 * MiB, "strong_warning"), (8 * MiB + 1, "strong_warning"),
            (80 * MiB, "plain"), (80 * MiB + 1, "over_budget")
        };
        foreach (var readOnly in new[] { true, false })
        {
            foreach (var (bytes, delivery) in text) yield return new object[] { false, bytes, delivery, readOnly };
            foreach (var (bytes, delivery) in image) yield return new object[] { true, bytes, delivery, readOnly };
        }
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void Default_thresholds_at_and_around_each_limit_for_text_and_image_results(bool image, int bytes, string delivery, bool readOnly)
    {
        var limit = image ? 80 * MiB : MiB;
        var original = Sized(bytes, image);
        var originalText = ((TextContentBlock)original.Content[0]).Text;
        var originalHash = Convert.ToHexString(SHA256.HashData(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(original, McpJsonUtilities.DefaultOptions))).ToLowerInvariant();

        var delivered = ResponseBudget.Apply(original, new DwgMcpConfig(), readOnly, readOnly ? ReadTool : WriteTool);

        Assert.True(ResponseBudget.Measure(delivered) <= limit);
        if (delivery != "over_budget")
        {
            Assert.Equal(originalText, ((TextContentBlock)delivered.Content[0]).Text);
            Assert.Equal(image, delivered.Content.OfType<ImageContentBlock>().Any());
            Assert.Equal(delivery == "plain" ? null : delivery,
                delivered.Meta?["bimwright/dwg-mcp/response_budget"]?["level"]?.GetValue<string>());
            Assert.False(Directory.Exists(ArtifactRoot));
            return;
        }

        var receipt = JObject.Parse(((TextContentBlock)Assert.Single(delivered.Content)).Text);
        var budget = (JObject)receipt["_response_budget"];
        Assert.Equal("compacted", budget.Value<string>("status"));
        Assert.Equal(bytes, budget.Value<int>("original_bytes"));
        Assert.Equal(limit, budget.Value<int>("budget_bytes"));
        // The whole result is in the store, byte for byte.
        var artifact = receipt["output_artifact"];
        Assert.True(artifact.Value<bool>("complete"));
        Assert.Equal(originalHash, artifact.Value<string>("sha256"));
        Assert.Equal(originalHash, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(artifact.Value<string>("path")))).ToLowerInvariant());
        if (image) Assert.True(receipt["image_delivery"].Value<bool>("omitted"));
        if (readOnly)
        {
            // FC-RSP-04: a read is refused with a narrowing hint and isError=true, as in rvt-mcp, nwd-mcp and ipt-mcp.
            Assert.True(delivered.IsError);
            Assert.False(receipt.Value<bool>("ok"));
            Assert.StartsWith("RESPONSE_TOO_LARGE:", receipt.Value<string>("error"));
            Assert.Contains("narrow", receipt.Value<string>("error"), StringComparison.OrdinalIgnoreCase);
            Assert.Equal("RESPONSE_TOO_LARGE", budget.Value<string>("code"));
        }
        else
        {
            // A completed write keeps its own facts and is never presented as a refused, replayable call.
            Assert.NotEqual(true, delivered.IsError);
            Assert.True(receipt.Value<bool>("ok"));
            Assert.Null(receipt["error"]);
            Assert.Null(budget["code"]);
            Assert.Contains("Do not replay", budget.Value<string>("guidance"));
        }
    }

    [Fact]
    public void Read_that_already_failed_keeps_its_own_error_when_it_is_over_the_budget()
    {
        var body = new JObject { ["ok"] = false, ["error"] = "TARGET_LOST: restart with --target pid:1234.", ["detail"] = new string('x', 2 * MiB) };
        var original = new CallToolResult { IsError = true, Content = new List<ContentBlock> { new TextContentBlock { Text = body.ToString(Newtonsoft.Json.Formatting.None) } } };

        var delivered = ResponseBudget.Apply(original, new DwgMcpConfig(), true, ReadTool);

        var receipt = JObject.Parse(((TextContentBlock)delivered.Content[0]).Text);
        Assert.True(delivered.IsError);
        Assert.False(receipt.Value<bool>("ok"));
        Assert.StartsWith("TARGET_LOST:", receipt.Value<string>("error"));
        Assert.Equal("RESPONSE_TOO_LARGE", receipt["_response_budget"].Value<string>("code"));
        Assert.True(receipt["_response_budget"].Value<bool>("original_is_error"));
        Assert.True(ResponseBudget.Measure(delivered) <= MiB);
    }

    [Fact]
    public void Minimal_read_receipt_still_carries_RESPONSE_TOO_LARGE()
    {
        // The retained status facts are too long for a 4 KiB budget, so only the fixed minimal receipt fits.
        JObject Hostile() => new()
        {
            ["outcome"] = new string('中', 64), ["error_code"] = new string('\u0001', 64),
            ["error"] = new string('中', 1000), ["truncated"] = true
        };
        var data = Hostile(); data["ok"] = true; data["result"] = Hostile(); data["image_delivery"] = Hostile();
        var original = new CallToolResult { Content = new List<ContentBlock> { new TextContentBlock { Text = data.ToString() } } };

        var delivered = ResponseBudget.Apply(original, new DwgMcpConfig { ResponseBudgetBytes = 4096 }, true, ReadTool);

        var receipt = JObject.Parse(((TextContentBlock)delivered.Content[0]).Text);
        Assert.True(ResponseBudget.Measure(delivered) <= 4096);
        Assert.True(receipt["_response_budget"].Value<bool>("minimal_receipt"));
        Assert.True(delivered.IsError);
        Assert.False(receipt.Value<bool>("ok"));
        Assert.StartsWith("RESPONSE_TOO_LARGE:", receipt.Value<string>("error"));
        Assert.Equal("RESPONSE_TOO_LARGE", receipt["_response_budget"].Value<string>("code"));
        Assert.True(receipt["output_artifact"].Value<bool>("complete"));
    }

    [Fact]
    public void Thresholds_set_to_the_maximum_turn_the_guard_off_for_text_and_image_results()
    {
        var off = new DwgMcpConfig { ResponseBudgetBytes = int.MaxValue, ResponseWarnBytes = int.MaxValue, ResponseStrongWarnBytes = int.MaxValue };
        foreach (var image in new[] { false, true })
        {
            var original = Sized(2 * MiB, image);
            var text = ((TextContentBlock)original.Content[0]).Text;
            var delivered = ResponseBudget.Apply(original, off, true, ReadTool);
            Assert.Equal(text, ((TextContentBlock)delivered.Content[0]).Text);
            Assert.Null(delivered.Meta);
            Assert.NotEqual(true, delivered.IsError);
        }
        Assert.False(Directory.Exists(ArtifactRoot));
    }

    [Fact]
    public void Configured_thresholds_apply_to_text_results_of_every_tool()
    {
        var config = new DwgMcpConfig { ResponseBudgetBytes = 2 * MiB, ResponseWarnBytes = 4096, ResponseStrongWarnBytes = MiB };
        foreach (var (tool, readOnly) in new[] { (ReadTool, true), (WriteTool, false), ("dwg_send_code", false) })
        {
            var inline = ResponseBudget.Apply(Sized(MiB + 1), config, readOnly, tool);
            Assert.Equal("strong_warning", inline.Meta?["bimwright/dwg-mcp/response_budget"]?["level"]?.GetValue<string>());
            var spilled = JObject.Parse(((TextContentBlock)ResponseBudget.Apply(Sized(2 * MiB + 1), config, readOnly, tool).Content[0]).Text);
            Assert.Equal(2 * MiB, spilled["_response_budget"].Value<int>("budget_bytes"));
        }
    }

    // The change-history tools fit their own pages; their cap may not exceed the text budget either.
    [Fact]
    public void Change_history_cap_is_bounded_by_the_text_budget()
    {
        Assert.Equal(128 * KiB, ChangeHistoryResponse.Cap(null, new DwgMcpConfig()));
        Assert.Equal(MiB, ChangeHistoryResponse.Cap(4 * MiB, new DwgMcpConfig()));
        Assert.Equal(4 * MiB, ChangeHistoryResponse.Cap(4 * MiB, new DwgMcpConfig { ResponseBudgetBytes = 8 * MiB }));
    }
}
