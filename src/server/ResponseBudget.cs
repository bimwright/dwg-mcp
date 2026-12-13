using System;
using System.Linq;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Bimwright.Dwg.Plugin;

namespace Bimwright.Dwg.Server;

/// <summary>Size of the final MCP result, including content escaping and metadata.</summary>
internal static class ResponseBudget
{
    private static readonly JsonSerializerSettings ReceiptJson = new() { DateParseHandling = DateParseHandling.None };

    internal static int Measure(CallToolResult result)
        => System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(result, McpJsonUtilities.DefaultOptions).Length;

    // Register before the argument guard: SDK filters registered first are outermost.
    internal static IMcpServerBuilder Register(IMcpServerBuilder mcp, DwgMcpConfig config)
        => mcp.WithRequestFilters(filters => filters.AddCallToolFilter(next => async (request, ct) =>
        {
            // SDK-CLIENT-NAME / FC-TST-03: SDK 2.4.0 populates ClientInfo per request on 2026-07-28 and from
            // initialize on legacy clients. Refresh PluginClient.ClientName and bind an AsyncLocal scope so
            // concurrent MCP Tasks and varying callers never cross-contaminate toast branding.
            var rawClientName = request.Server?.ClientInfo?.Name;
            var normalizedClient = string.IsNullOrWhiteSpace(rawClientName) ? null : rawClientName;
            PluginClient.ClientName = normalizedClient;
            using var clientScope = PluginClient.BeginClientContext(normalizedClient);
            CallToolResult result;
            try
            {
                result = await next(request, ct); // Execute exactly once, including writes.
            }
            finally
            {
                DwgTaskContext.Current = null;
            }
            // FC-ERR-03: the one place every tool result (sync calls and MCP Tasks final results) gets isError for ok:false.
            MarkFailedEnvelope(result);
            if (ChangeHistoryResponse.Applies(request.Params?.Name))
            {
                // The page is fitted to its own cap first; the FC-RSP-01 warning is added only where it still fits.
                var cap = ChangeHistoryResponse.RequestCap(request.Params, config);
                var page = ChangeHistoryResponse.FitFinal(result, cap);
                var (_, pageWarn, pageStrongWarn) = Limits(config, page);
                var pageBytes = Measure(page);
                return pageBytes < pageWarn ? page : Warn(page, pageBytes, cap, pageStrongWarn);
            }
            var textRead = IsTextReadRequest(request.Params);
            var bands = request.Params?.Name == "dwg_cluster_bands";
            if (textRead || bands || IsEntityQueryExtendedRequest(request.Params))
            {
                var countOnly = request.Params.Name == "dwg_count_entities";
                var limit = Math.Min(countOnly ? EntityQueryResponse.DefaultCap : EntityQueryResponse.ReadRequestedCap(request.Params), TextBudget(config));
                // Fit signed per-row checkpoints exactly once, after argument decoration.
                // Optional global warnings may add metadata, never trim the delivered page.
                var fitted = bands ? EntityQueryResponse.Fit(result, limit, toolName: "dwg_cluster_bands",
                    collection: "bands", versionKey: "band_page_version", identityField: "band_id")
                    : textRead ? TextReadResponse.Fit(result, limit) : EntityQueryResponse.Fit(result, limit, countOnly);
                var previousMeta = fitted.Meta?.DeepClone().AsObject();
                var decorated = Apply(fitted, config, true, request.Params.Name);
                if (Measure(decorated) > limit) decorated.Meta = previousMeta;
                return decorated;
            }
            var profile = request.Params?.Name == "dwg_get_drawing_profile";
            var profileLimit = profile ? Math.Min(DrawingProfileResponse.ReadRequestedCap(request.Params), TextBudget(config)) : 0;
            var profileSpace = profile ? DrawingProfileResponse.ReadRequestedSpace(request.Params) : "all";
            if (profile) result = DrawingProfileResponse.Fit(result, profileLimit, profileSpace);
            result = Apply(result, config,
                (request.MatchedPrimitive as McpServerTool)?.ProtocolTool.Annotations?.ReadOnlyHint == true,
                request.Params?.Name);
            // Argument warnings and global warning metadata must also fit the tool's cap.
            if (profile) return DrawingProfileResponse.Fit(result, profileLimit, profileSpace);
            AgentReportReminder.Default.RecordDelivery(result.Content?.OfType<TextContentBlock>().FirstOrDefault()?.Text);
            return result;
        }));

    internal static bool IsTextReadRequest(CallToolRequestParams request)
        => request?.Name == "dwg_get_selected_texts" && request.Arguments != null
            && new[] { "handles", "bbox", "bbox_mode", "space", "cursor", "max_output_bytes" }.Any(key =>
                request.Arguments.TryGetValue(key, out var value) && value.ValueKind != System.Text.Json.JsonValueKind.Null);

    internal static bool IsEntityQueryExtendedRequest(CallToolRequestParams request)
    {
        if (request?.Arguments == null || request.Name is not ("dwg_query_entities" or "dwg_count_entities")) return false;
        var keys = request.Name == "dwg_query_entities"
            ? new[] { "bbox", "bbox_mode", "space", "fields", "cursor", "max_output_bytes" }
            : new[] { "bbox", "bbox_mode", "space" };
        if (keys.Any(key => request.Arguments.TryGetValue(key, out var value)
            && value.ValueKind != System.Text.Json.JsonValueKind.Null)) return true;
        return request.Name == "dwg_query_entities" && request.Arguments.TryGetValue("paged", out var paged)
            && paged.ValueKind is not (System.Text.Json.JsonValueKind.False or System.Text.Json.JsonValueKind.Null);
    }

    internal static CallToolResult Apply(CallToolResult result, DwgMcpConfig config, bool readOnly, string toolName)
    {
        config.ValidateResponseBudget();
        if (toolName == SendCode) MarkPluginSpill(result);
        var bytes = Measure(result);
        var (limit, warn, strongWarn) = Limits(config, result);
        JObject data = null;
        JToken reminder = null;
        if (bytes > limit)
        {
            var text = result.Content?.OfType<TextContentBlock>().FirstOrDefault();
            data = Parse(text?.Text);
            if (data?["_report"]?.Type == JTokenType.String && data.Value<string>("_report") is AgentReportReminder.Text or AgentReportReminder.ShortText)
            {
                // An optional reminder cannot cause an otherwise deliverable result to spill.
                reminder = data["_report"];
                data.Remove("_report");
                text.Text = data.ToString(Formatting.None);
                bytes = Measure(result);
            }
        }
        if (bytes < warn) return result;
        if (bytes <= limit) return Warn(result, bytes, limit, strongWarn);

        // Output delivery is limited AFTER the tool returns. Neither annotation nor
        // outer ok proves native success, rollback, or absence of earlier effects.
        var artifact = OutputArtifactStore.Write(System.Text.Json.JsonSerializer.Serialize(result, McpJsonUtilities.DefaultOptions), "mcp_tool_result");
        // FC-RSP-04 and D6: a read over the budget is refused with RESPONSE_TOO_LARGE, a narrowing hint and isError=true,
        // as in rvt-mcp, nwd-mcp and ipt-mcp, while its whole result stays in output_artifact. A read that already failed
        // keeps its own error. A completed write keeps its reported facts and isError: it ran, and must not look refused.
        var originalFailed = result.IsError == true || data?["ok"]?.Type == JTokenType.Boolean && !data.Value<bool>("ok");
        var isError = readOnly ? true : result.IsError;
        var budgetInfo = new JObject
        {
            ["status"] = "compacted", ["original_bytes"] = bytes, ["budget_bytes"] = limit,
            ["content_omitted"] = true, ["details_omitted"] = true,
            ["original_is_error"] = result.IsError,
            ["outcome"] = "Only retained tool-reported facts are known; omitted output does not establish success, rollback, or no effects.",
            ["guidance"] = readOnly
                ? "Read output_artifact if available; otherwise narrow future reads. Completeness applies to the MCP result received, not output already omitted upstream."
                : "Do not replay this operation to recover output. Read output_artifact if available and inspect drawing/files; effects may already exist. Completeness applies to this MCP result, not output already omitted upstream."
        };
        if (readOnly) budgetInfo["code"] = TooLarge;
        var schemaTruncated = false;
        var schema = toolName == SendCode && data?["result"] is JContainer stored ? Schema(stored, out schemaTruncated) : null;
        foreach (var textLimit in new[] { 256, 64, 0, -1 })
        {
            var receipt = Facts(data, textLimit);
            RetainTarget(data, receipt, Math.Max(0, textLimit));
            RetainHistory(data, receipt);
            if (data == null && result.Content?.OfType<TextContentBlock>().FirstOrDefault() is TextContentBlock plain)
            {
                receipt["message"] = plain.Text.Substring(0, Math.Min(Math.Max(0, textLimit), plain.Text.Length));
                receipt["message_omitted"] = true;
            }
            if (data?["result"] is JObject inner)
            {
                receipt["result"] = Facts(inner, textLimit);
                if (toolName != "dwg_send_code" && inner["results"] is JArray items)
                    ItemFacts(items, (JObject)receipt["result"], textLimit);
            }
            else if (data?["result"] is JArray items) { var summary = new JObject(); ItemFacts(items, summary, textLimit); receipt["result"] = summary; }
            if (data?["image_delivery"] is JObject delivery)
                receipt["image_delivery"] = Facts(delivery, textLimit);
            if (result.Content?.OfType<ImageContentBlock>().Any() == true)
                receipt["image_delivery"] = new JObject { ["ok"] = false, ["omitted"] = true, ["reason"] = "final_response_budget" };
            receipt["_response_budget"] = budgetInfo.DeepClone();
            receipt["output_artifact"] = OutputReceiptFacts.Receipt(artifact, Math.Max(0, textLimit));
            if (toolName == SendCode) SendCodeReceipt(receipt, schema, schemaTruncated, textLimit);
            if (readOnly && !originalFailed) RefuseRead(receipt, artifact);
            var compact = new CallToolResult
            {
                IsError = isError,
                Content = new[] { new TextContentBlock { Text = receipt.ToString(Formatting.None) } }
            };
            if (Measure(compact) <= limit) return AddReportReminderIfFits(compact, receipt, reminder, limit);
        }
        // Arbitrary diagnostic/numeric values must never turn a completed call into
        // a generic SDK exception. This fixed vocabulary fits the 4 KiB minimum.
        var minimal = MinimalFacts(data);
        RetainTarget(data, minimal, 0);
        RetainHistory(data, minimal);
        if (data?["result"] is JObject innerData) minimal["result"] = MinimalFacts(innerData);
        if (data?["image_delivery"] is JObject imageData) minimal["image_delivery"] = MinimalFacts(imageData);
        if (result.Content?.OfType<ImageContentBlock>().Any() == true)
            minimal["image_delivery"] = new JObject { ["ok"] = false, ["omitted"] = true };
        budgetInfo["minimal_receipt"] = true;
        minimal["_response_budget"] = budgetInfo;
        minimal["output_artifact"] = OutputReceiptFacts.Receipt(artifact, 0);
        if (toolName == SendCode) SendCodeReceipt(minimal, null, false, -1);
        if (readOnly && !originalFailed) RefuseRead(minimal, artifact);
        var fallback = new CallToolResult { IsError = isError,
            Content = new[] { new TextContentBlock { Text = minimal.ToString(Formatting.None) } } };
        var finalBytes = Measure(fallback);
        if (finalBytes > limit)
        {
            // A long/escaped local identity must not break the final byte cap.
            // Keep the real hash and full file; never return a shortened fake path.
            var pointer = (JObject)minimal["output_artifact"];
            pointer["path"] = null; pointer["path_omitted"] = true;
            pointer["reason"] = "artifact_path_exceeds_response_budget";
            fallback.Content = new[] { new TextContentBlock { Text = minimal.ToString(Formatting.None) } };
            finalBytes = Measure(fallback);
        }
        System.Diagnostics.Debug.Assert(finalBytes <= limit);
        return AddReportReminderIfFits(fallback, minimal, reminder, limit);
    }

    internal const string SendCode = "dwg_send_code";
    // FC-RSP-01/05 and D6: a result of any tool without an image block follows the family thresholds; the 1 MiB / 8 MiB /
    // 80 MiB defaults exist for inline images. Explicitly configured thresholds apply to both.
    internal const int TextBudgetBytes = 1024 * 1024, TextWarnBytes = 64 * 1024, TextStrongWarnBytes = 256 * 1024;
    internal const int SchemaMaxPaths = 50, SchemaMaxNames = 100;
    internal const string TooLarge = "RESPONSE_TOO_LARGE";
    private const string ReadSaved = TooLarge + ": the result is over the response budget. Its whole content is in output_artifact; verify sha256 before reading it. "
        + "Narrow the next read (handles, layer, bbox, fields, a smaller limit or a cursor page) instead of repeating it.";
    private const string ReadNotSaved = TooLarge + ": the result is over the response budget and could not be saved (see output_artifact.reason). "
        + "Narrow the read (handles, layer, bbox, fields, a smaller limit or a cursor page) before calling again.";

    internal static int TextBudget(DwgMcpConfig config) => config?.ResponseBudgetBytes ?? TextBudgetBytes;

    internal static (int Limit, int Warn, int StrongWarn) Limits(DwgMcpConfig config, CallToolResult result)
    {
        if (result.Content?.OfType<ImageContentBlock>().Any() == true)
            return (config.ResponseBudgetBytesOrDefault, config.ResponseWarnBytesOrDefault, config.ResponseStrongWarnBytesOrDefault);
        var limit = TextBudget(config);
        return (limit, Math.Min(config.ResponseWarnBytes ?? TextWarnBytes, limit), Math.Min(config.ResponseStrongWarnBytes ?? TextStrongWarnBytes, limit));
    }

    // A warning must not displace an otherwise valid response or image.
    private static CallToolResult Warn(CallToolResult result, int bytes, int limit, int strongWarn)
    {
        var previousMeta = result.Meta;
        result.Meta = previousMeta?.DeepClone().AsObject() ?? new JsonObject();
        result.Meta["bimwright/dwg-mcp/response_budget"] = new JsonObject
        {
            ["level"] = bytes >= strongWarn ? "strong_warning" : "warning",
            ["original_bytes"] = bytes, ["budget_bytes"] = limit
        };
        if (Measure(result) <= limit) return result;
        result.Meta = previousMeta;
        return result;
    }

    // The receipt's error replaces only the retained ok/error of a read that succeeded; the original stays in the artifact.
    private static void RefuseRead(JObject receipt, JObject artifact)
    {
        receipt["ok"] = false;
        receipt["error"] = artifact.Value<bool?>("complete") == true ? ReadSaved : ReadNotSaved;
        receipt.Remove("error_omitted");
        receipt.Remove("error_details_omitted");
    }

    // rvt-mcp parity for a spilled script result: the script may or may not have changed the drawing (mutation_applied
    // null unless the envelope reported it), and the key names of the stored result say how to query the artifact.
    private static void SendCodeReceipt(JObject receipt, JObject schema, bool schemaTruncated, int textLimit)
    {
        if (receipt["mutation_applied"] == null) receipt["mutation_applied"] = JValue.CreateNull();
        if (textLimit < 64 || schema == null) return;
        if (!schemaTruncated && System.Text.Encoding.UTF8.GetByteCount(schema.ToString(Formatting.None)) <= textLimit * 8) receipt["schema"] = schema;
        else receipt["schema_truncated"] = true;
    }

    // A result above the plug-in's 10 MiB cutoff arrives as the plug-in's own receipt (truncated + output_artifact):
    // it too says the drawing state is unknown.
    private static void MarkPluginSpill(CallToolResult result)
    {
        if (result.Content?.OfType<TextContentBlock>().FirstOrDefault() is not TextContentBlock block
            || block.Text == null || !block.Text.Contains("\"output_artifact\"", StringComparison.Ordinal)) return;
        if (Parse(block.Text) is not JObject data || data["mutation_applied"] != null || data["result"] is not JObject inner
            || inner["truncated"]?.Type != JTokenType.Boolean || !inner.Value<bool>("truncated") || inner["output_artifact"] == null) return;
        data["mutation_applied"] = JValue.CreateNull();
        block.Text = data.ToString(Formatting.None);
    }

    /// <summary>
    /// Property names by path, no values (rvt-mcp spill schema). Arrays are sampled, depth is bounded, and at most
    /// <see cref="SchemaMaxPaths"/> paths of <see cref="SchemaMaxNames"/> names are kept, so a wide result stays linear.
    /// </summary>
    internal static JObject Schema(JToken token, out bool truncated)
    {
        var schema = new JObject();
        var seen = new System.Collections.Generic.Dictionary<string, System.Collections.Generic.HashSet<string>>(StringComparer.Ordinal);
        var cut = false;
        void Walk(JToken node, string path, int depth)
        {
            var objects = node is JObject single ? new[] { single } : (node as JArray)?.OfType<JObject>().Take(20).ToArray() ?? Array.Empty<JObject>();
            if (objects.Length == 0) return;
            if (!seen.TryGetValue(path, out var names))
            {
                if (seen.Count >= SchemaMaxPaths) { cut = true; return; }
                seen[path] = names = new System.Collections.Generic.HashSet<string>(StringComparer.Ordinal);
                schema[path] = new JArray();
            }
            var list = (JArray)schema[path];
            foreach (var property in objects.SelectMany(o => o.Properties()))
            {
                if (!names.Contains(property.Name))
                {
                    if (names.Count >= SchemaMaxNames) { cut = true; continue; }
                    names.Add(property.Name);
                    list.Add(property.Name);
                }
                if (depth < 3 && property.Value is JContainer child) Walk(child, path + "." + property.Name, depth + 1);
            }
        }
        Walk(token, "root", 0);
        truncated = cut;
        return schema;
    }

    private static void RetainHistory(JObject source, JObject destination)
    {
        if (source?["_history"] is not JObject history) return;
        var receipt = new JObject();
        foreach (var key in new[] { "call_id", "drawing_key", "status", "coverage", "observed", "stored" })
            if (history[key] is JValue value && value.ToString().Length <= 64) receipt[key] = value.DeepClone();
        destination["_history"] = receipt;
    }

    private static CallToolResult AddReportReminderIfFits(CallToolResult result, JObject receipt, JToken reminder, int limit)
    {
        if (reminder == null) return result;
        var original = result.Content;
        receipt["_report"] = reminder;
        result.Content = new[] { new TextContentBlock { Text = receipt.ToString(Formatting.None) } };
        if (Measure(result) > limit) result.Content = original;
        return result;
    }

    // Retain only observed envelope metadata. Never use request/binding data or
    // a user's nested result._target, and never shorten an identity into another one.
    internal static void RetainTarget(JObject source, JObject destination, int titleLimit = 0)
    {
        if (source?["_target"] is not JObject target) return;
        var receipt = new JObject();
        foreach (var key in new[] { "protocol", "target_id", "pid", "process_start_utc", "acad_year", "document_id", "document_title" })
        {
            var value = target[key];
            if (value == null) continue;
            var cap = key == "document_title" ? titleLimit : 256;
            if (value is JValue && (value.Type is JTokenType.String or JTokenType.Integer or JTokenType.Date or JTokenType.Null)
                && (value.Type == JTokenType.Null || System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(value.ToString(Formatting.None), McpJsonUtilities.DefaultOptions).Length <= cap))
                receipt[key] = value.DeepClone();
            else receipt[key + "_omitted"] = true;
        }
        destination["_target"] = receipt;
    }

    private static JObject MinimalFacts(JObject data)
    {
        var facts = new JObject();
        if (data == null) return facts;
        foreach (var key in new[] { "ok", "success", "blocked", "execution_authorized", "partial_failure",
            "transactional", "rolled_back", "truncated", "mutation_applied", "output_verified" })
            if (data[key]?.Type is JTokenType.Boolean or JTokenType.Null) facts[key] = data[key].DeepClone();
        var outcome = data["outcome"]?.Type == JTokenType.String ? data.Value<string>("outcome") : null;
        if (new[] { "unknown", "partial", "success", "succeeded", "failed", "not_started", "completed", "completed_output_unverified", "cancelled", "running", "refused" }.Contains(outcome))
            facts["outcome"] = outcome;
        else if (data["outcome"] != null) facts["outcome_omitted"] = true;
        var code = data["error_code"] ?? (data["error"] as JObject)?["code"];
        if (code?.Type == JTokenType.String && code.Value<string>().Length <= 64
            && code.Value<string>().All(c => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '_'))
            facts["error_code"] = code.DeepClone();
        if (data["error"] != null) facts["error_details_omitted"] = true;
        if (data["effects"] != null) facts["effects_details_omitted"] = true;
        return facts;
    }

    // FC-ERR-03: a tool result whose top-level JSON has ok:false is an MCP error (isError=true). It never clears isError.
    internal static void MarkFailedEnvelope(CallToolResult result)
    {
        if (result == null || result.IsError == true) return;
        var text = result.Content?.OfType<TextContentBlock>().FirstOrDefault()?.Text;
        if (string.IsNullOrWhiteSpace(text)) return;
        if (Parse(text) is JObject obj && obj["ok"]?.Type == JTokenType.Boolean && !obj.Value<bool>("ok"))
            result.IsError = true;
    }

    private static JObject Parse(string text)
    {
        try { return JsonConvert.DeserializeObject<JObject>(text ?? "", ReceiptJson); }
        catch (JsonException) { return null; }
    }

    private static JObject Facts(JObject data, int textLimit)
    {
        var facts = new JObject();
        if (data == null) return facts;
        // Fixed response-envelope paths only. A user's send_code result.result DTO
        // may contain arbitrary ok/error fields; it is not an execution receipt.
        foreach (var key in new[] { "ok", "success", "blocked", "error_code", "error", "message",
            "execution_authorized", "partial_failure", "transactional", "rolled_back", "rollback", "truncated",
            "original_length", "original_size_bytes", "outcome", "mutation_applied", "effects",
            "index", "command_ok", "output_verified", "id", "cmd", "tool_name", "state", "handle", "new_handle", "erased", "name", "created", "value",
            "layer", "output_path", "saved_path", "path", "title", "read_only", "opened", "was_already_open",
            "activated", "active_document", "style_created", "font_downloaded", "font_path",
            "reassigned_count", "dry_run", "purged_count", "count", "deleted_count", "created_count", "modified_count", "sha256" })
        {
            var value = data[key];
            if (value == null) continue;
            if (textLimit < 0 && key is not ("ok" or "success" or "blocked" or "error" or "error_code" or "execution_authorized"
                or "partial_failure" or "transactional" or "rolled_back" or "truncated" or "outcome" or "mutation_applied")) continue;
            if (value is JValue scalar && scalar.Type != JTokenType.String)
            {
                if (scalar.ToString(Formatting.None).Length <= 64) facts[key] = scalar.DeepClone();
                else facts[key + "_omitted"] = true;
            }
            else if (value.Type == JTokenType.String)
            {
                var text = value.Value<string>();
                // Keep short status codes even when shedding long diagnostics.
                var cap = key is "outcome" or "error_code" or "error" ? Math.Max(64, textLimit) : textLimit;
                if (text.Length <= cap) facts[key] = text;
                else if (cap > 0) { facts[key] = text.Substring(0, cap); facts[key + "_omitted"] = true; }
            }
            else if (key == "error" && value is JObject error)
            {
                // Health uses error:{code,message}, unlike typed tools' error string.
                var summary = new JObject();
                foreach (var name in new[] { "code", "message" })
                {
                    if (error[name]?.Type != JTokenType.String) continue;
                    var text = error.Value<string>(name);
                    var cap = name == "code" ? 64 : Math.Max(0, textLimit);
                    summary[name] = text.Substring(0, Math.Min(cap, text.Length));
                    if (text.Length > cap) summary[name + "_omitted"] = true;
                }
                facts[key] = summary;
            }
            else if (key == "effects" && value is JObject effects)
            {
                // Retain bounded scalar effect facts; geometry/lists are explicitly omitted.
                var summary = new JObject();
                foreach (var p in effects.Properties().Take(8))
                {
                    if (p.Name.Length > 64 || p.Value is not JValue) continue;
                    if (p.Value.Type != JTokenType.String || p.Value.Value<string>().Length <= Math.Min(64, textLimit))
                        summary[p.Name] = p.Value.DeepClone();
                }
                facts[key] = summary;
                facts[key + "_details_omitted"] = true;
            }
            else facts[key + "_omitted"] = true;
        }
        if (data["created_handles"] is JArray handles) facts["created_handles_reported_count"] = handles.Count;
        foreach (var key in new[] { "output_artifact", "file_receipt" })
            if (data[key] is JObject receipt) facts[key] = OutputReceiptFacts.Receipt(receipt, Math.Max(0, textLimit));
        return facts;
    }

    private static void ItemFacts(JArray items, JObject facts, int textLimit)
    {
        facts["items_reported"] = items.Count;
        facts["items_reported_ok"] = items.OfType<JObject>().Count(x => x["ok"]?.Type == JTokenType.Boolean && x.Value<bool>("ok"));
        facts["items_reported_unknown"] = items.OfType<JObject>().Count(x => x["ok"]?.Type == JTokenType.Boolean && !x.Value<bool>("ok") && x.Value<string>("outcome") == "unknown");
        facts["items_reported_failed"] = items.OfType<JObject>().Count(x => x["ok"]?.Type == JTokenType.Boolean && !x.Value<bool>("ok") && x.Value<string>("outcome") != "unknown");
        facts["items_output_unverified"] = items.OfType<JObject>().Count(x => x.Value<string>("outcome") == "completed_output_unverified");
        facts["items_without_status"] = items.Count - facts.Value<int>("items_reported_ok") - facts.Value<int>("items_reported_failed") - facts.Value<int>("items_reported_unknown");
        facts["item_details_omitted"] = true;
        if (textLimit > 0)
            facts["failed_item_sample"] = new JArray(items.Select((item, index) => (item, index))
                .Where(x => x.item is JObject o && o["ok"]?.Type == JTokenType.Boolean && !o.Value<bool>("ok") && o.Value<string>("outcome") != "unknown")
                .Take(3).Select(x => { var sample = Facts((JObject)x.item, textLimit); sample["index"] = x.index; return sample; }));
    }
}
