using System;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Bimwright.Dwg.Plugin;
using Bimwright.Dwg.Plugin.Reports.Model;
using ModelContextProtocol.Server;
using Newtonsoft.Json;

namespace Bimwright.Dwg.Server.Tools
{
    internal sealed class ReportTaskRequest
    {
        [JsonProperty("task_id")] public string TaskId { get; init; }
        [JsonProperty("outcome")] public string Outcome { get; init; }
        [JsonProperty("summary")] public string Summary { get; init; }
        [JsonProperty("body")] public string Body { get; init; }
        [JsonProperty("client_session")] public string ClientSession { get; init; }
        [JsonIgnore] internal string[] CallIds { get; init; }
    }

    [McpServerToolType]
    public class ReportTools
    {
        /// <summary>One gateway process: a resent task_id replaces only reports this gateway saved in the same AutoCAD.</summary>
        internal static readonly string GatewaySession = Guid.NewGuid().ToString("N");

        [McpServerTool(Name = "dwg_report_task_result", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false), Description(
            "Report a finished AutoCAD task in the Reports window. Call once after verifying completion/failure/cancellation when entities changed or need review; never per tool or for chat-only answers. " +
            "task_id (1-80; resending from the same gateway/AutoCAD replaces it), outcome (completed|failed|cancelled), summary (1 line, 1-120), body (optional Markdown: headings/lists/**bold**/*italic*/`code`/blocks/tables/---; literal underscores; max 32 KiB UTF-8). " +
            "Link entities: [label](dwg:<handle>[,<handle>...][?doc=<document_id>]) with hex handles (doc=<_target.document_id> for other open drawings). Fix unresolved links and resend. " +
            "Optional call_ids: up to 100 distinct _history.call_id values (omit on resend to keep; [] clears). Local file only; does not change drawings.")]
        public static Task<string> ReportTaskResult(string task_id, string outcome, string summary, string body = null, string[] call_ids = null)
        {
            var error = ReportLimits.Validate(task_id, outcome, summary, body);
            if (error != null)
                return Task.FromResult(JsonConvert.SerializeObject(new McpResponse { Ok = false, Error = error }));
            if (call_ids != null)
            {
                if (call_ids.Length > ReportChanges.MaxCalls || call_ids.Any(id => !Guid.TryParseExact(id, "N", out _)))
                    return InvalidCallIds();
                call_ids = call_ids.Select(id => Guid.ParseExact(id, "N").ToString("N")).ToArray();
                if (call_ids.Distinct(StringComparer.Ordinal).Count() != call_ids.Length) return InvalidCallIds();
            }
            return ToolGateway.LoggedCall("report_task_result",
                new { task_id, outcome, summary_chars = summary.Length, body_bytes = body == null ? 0 : System.Text.Encoding.UTF8.GetByteCount(body) },
                new ReportTaskRequest { TaskId = task_id, Outcome = outcome, Summary = summary, Body = body, ClientSession = GatewaySession, CallIds = call_ids });
        }

        private static Task<string> InvalidCallIds() => Task.FromResult(JsonConvert.SerializeObject(new McpResponse
        {
            Ok = false, Error = "call_ids must contain at most 100 distinct server-issued call IDs."
        }));

        [McpServerTool(Name = "dwg_get_report_history", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false), Description(
            "Read the exact local calls attached to a report, including capture status, change ID and reason. Works offline using report_id. " +
            "Pass call_id to page through that report call's before/after deltas. limit is 1–25, default 10. Follow next_cursor with the same report and call_id. " +
            "If the report changes, restart at the first page. The report outcome is agent-reported.")]
        public static string GetReportHistory(string report_id, string cursor = null, string call_id = null, int limit = 10, int? max_response_bytes = null)
        {
            try
            {
                ChangeHistoryResponse.ValidateCap(max_response_bytes);
                var result = ReportHistoryLookup.Default.Read(report_id, cursor, call_id, limit);
                return ChangeHistoryResponse.Encode(new McpResponse { Ok = true, Result = result }, max_response_bytes);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            { return JsonConvert.SerializeObject(new McpResponse { Ok = false, Error = ex.Message }); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            { return JsonConvert.SerializeObject(new McpResponse { Ok = false, Error = "REPORT_HISTORY_UNAVAILABLE: the local report could not be read." }); }
        }
    }
}
