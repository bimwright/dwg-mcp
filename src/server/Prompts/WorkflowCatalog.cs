using System;
using System.Collections.Generic;
using System.Linq;

namespace Bimwright.Dwg.Server.Prompts
{
    internal sealed record WorkflowDefinition(
        string Id,
        string PromptName,
        string SkillName,
        string Description,
        string[] WritableToolsets,
        string[] ReadOnlyToolsets)
    {
        internal string SkillUri => $"skill://{SkillName}/SKILL.md";
    }

    /// <summary>
    /// Single source of truth for AutoCAD workflow procedures (BW-MCP-UPGRADE-001: SKILL-ROLES,
    /// SKILL-BUNDLED, SKILL-FROM-PROMPTS, SKILL-WORKFLOW-TOOL). Feeds MCP Skills (SEP-2640),
    /// the <c>dwg_get_workflow</c> fallback tool, and the thin <see cref="DwgPrompts"/> wrappers.
    /// </summary>
    internal static class WorkflowCatalog
    {
        internal const string TranslateTextDescription =
            "Translate the text you select in AutoCAD: read clusters, show every translation for confirmation, write back with the Unicode style, verify and report. Read-only sessions stop at the translation table.";
        internal const string ReviewLargeDrawingDescription =
            "Read-only review of a large drawing in bounded pieces: profile, count regions, split dense regions into strips, page through entities, then answer with coverage and entity links.";
        internal const string SafeEditDescription =
            "Make a requested AutoCAD drawing edit safely: verify target and drawing, survey change impact, agree the smallest scope, edit, read back and report. Read-only sessions survey and propose only.";
        internal const string RebindSharedReportDescription =
            "Re-link an imported shared .bwreport file to the open AutoCAD drawing with read-only tools only, confirm matches with the user, and save a new local report without modifying the drawing.";

        private static readonly string[] QueryModifyMeta = { "query", "modify", "meta" };
        private static readonly string[] QueryMeta = { "query", "meta" };

        internal static readonly IReadOnlyList<WorkflowDefinition> All = new[]
        {
            new WorkflowDefinition("translate_text", "dwg_translate_text", "dwg-translate-text", TranslateTextDescription, QueryModifyMeta, QueryMeta),
            new WorkflowDefinition("review_large_drawing", "dwg_review_large_drawing", "dwg-review-large-drawing", ReviewLargeDrawingDescription, QueryMeta, QueryMeta),
            new WorkflowDefinition("safe_edit", null, "dwg-safe-edit", SafeEditDescription, QueryModifyMeta, QueryMeta),
            new WorkflowDefinition("rebind_shared_report", "dwg_rebind_shared_report", "dwg-rebind-shared-report", RebindSharedReportDescription, QueryMeta, QueryMeta),
        };

        internal static bool TryFind(string nameOrAlias, out WorkflowDefinition definition)
        {
            definition = null;
            if (string.IsNullOrWhiteSpace(nameOrAlias))
                return false;

            var key = nameOrAlias.Trim();
            foreach (var candidate in All)
            {
                if (string.Equals(candidate.Id, key, StringComparison.OrdinalIgnoreCase)
                    || (candidate.PromptName != null && string.Equals(candidate.PromptName, key, StringComparison.OrdinalIgnoreCase))
                    || string.Equals(candidate.SkillName, key, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(candidate.SkillUri, key, StringComparison.OrdinalIgnoreCase))
                {
                    definition = candidate;
                    return true;
                }
            }
            return false;
        }

        internal static bool TryFindPrompt(string promptName, out WorkflowDefinition definition)
        {
            definition = null;
            if (string.IsNullOrWhiteSpace(promptName))
                return false;

            var key = promptName.Trim();
            foreach (var candidate in All)
            {
                if (candidate.PromptName != null && string.Equals(candidate.PromptName, key, StringComparison.OrdinalIgnoreCase))
                {
                    definition = candidate;
                    return true;
                }
            }
            return false;
        }

        internal static bool TryFindBySkillUri(string uri, out WorkflowDefinition definition)
        {
            definition = null;
            if (string.IsNullOrWhiteSpace(uri))
                return false;

            var key = uri.Trim();
            foreach (var candidate in All)
            {
                if (string.Equals(candidate.SkillUri, key, StringComparison.OrdinalIgnoreCase))
                {
                    definition = candidate;
                    return true;
                }
            }
            return false;
        }

        internal static string[] GetMissingToolsets(WorkflowDefinition def, DwgMcpConfig config)
        {
            var effective = config ?? ServerState.Config ?? new DwgMcpConfig();
            var required = effective.ReadOnlyOrDefault ? def.ReadOnlyToolsets : def.WritableToolsets;
            var enabled = ToolsetFilter.Resolve(effective);
            return required.Where(t => !enabled.Contains(t)).OrderBy(t => t, StringComparer.Ordinal).ToArray();
        }

        internal static string RenderTranslateText(DwgMcpConfig config, string targetLanguage = "Vietnamese", string sourceLanguage = null)
        {
            var effective = config ?? ServerState.Config ?? new DwgMcpConfig();
            var readOnly = effective.ReadOnlyOrDefault;
            return PromptBody.Render(
                PromptBody.Load("translate_text"),
                readOnly ? QueryMeta : QueryModifyMeta,
                new Dictionary<string, string>
                {
                    ["target_language"] = string.IsNullOrWhiteSpace(targetLanguage) ? "Vietnamese" : targetLanguage.Trim(),
                    ["source_language"] = string.IsNullOrWhiteSpace(sourceLanguage) ? "detect it from the selected text" : sourceLanguage.Trim(),
                    ["mode"] = readOnly
                        ? "READ-ONLY: read and translate only; show the table and do not write or change the session configuration."
                        : "Writes need my confirmation of the translation table first."
                },
                effective);
        }

        internal static string RenderReviewLargeDrawing(DwgMcpConfig config, string question = null, string space = "model")
        {
            var effective = config ?? ServerState.Config ?? new DwgMcpConfig();
            var visualReview = string.Empty;
            if (ToolsetFilter.Resolve(effective).Contains("view"))
            {
                visualReview = " For visual orientation, you may call dwg_zoom_extents after telling me it moves the view.";
                if (!effective.ReadOnlyOrDefault)
                    visualReview += " If an image would help, use dwg_capture_view_image for an overview and dwg_inspect_view_region for a closer look when the capture reports region navigation support.";
            }

            return PromptBody.Render(
                PromptBody.Load("review_large_drawing"),
                QueryMeta,
                new Dictionary<string, string>
                {
                    ["visual_review"] = visualReview,
                    ["question"] = string.IsNullOrWhiteSpace(question) ? "Not specified. Ask me what to find before reading." : question.Trim(),
                    ["space"] = string.IsNullOrWhiteSpace(space) ? "model" : space.Trim()
                },
                effective);
        }

        internal static string RenderSafeEdit(DwgMcpConfig config)
        {
            var effective = config ?? ServerState.Config ?? new DwgMcpConfig();
            var readOnly = effective.ReadOnlyOrDefault;
            var body = readOnly
                ? "# Safe AutoCAD drawing edit (read-only mode)\n\n"
                  + "This gateway is read-only. Survey and propose only; do not write.\n\n"
                  + "1. Call dwg_get_current_target (and dwg_list_available_targets if unbound), then dwg_health(check_updates=true) once.\n"
                  + "2. Inspect the affected entities with dwg_get_drawing_info, dwg_get_drawing_profile, dwg_query_entities and dwg_get_entity_properties.\n"
                  + "3. Call dwg_survey_change_impact on candidate hex handles to check history and risk.\n"
                  + "4. Propose the smallest concrete edit (exact handles, layers and values) and state that a writable gateway without --read-only is required.\n"
                  + "5. If you found entities for the user to inspect, call dwg_report_task_result once with [label](dwg:<handle>,...) links."
                : "# Safe AutoCAD drawing edit\n\n"
                  + "1. Confirm target and drawing: call dwg_list_available_targets if needed, bind with dwg_switch_target(target='pid:<PID>', verify=true), then call dwg_health(check_updates=true) once. Tell the user the active drawing title.\n"
                  + "2. Survey before writing: inspect affected entities with dwg_get_drawing_info, dwg_query_entities and dwg_get_entity_properties, then call dwg_survey_change_impact on existing handles you plan to modify.\n"
                  + "3. Propose the smallest concrete change (exact handles, layers, values or paths). Before erasing or overwriting anything not created in this session, get explicit confirmation.\n"
                  + (effective.EnableSendCodeOrDefault
                      ? "4. Apply the change with dedicated typed tools (or dwg_batch_execute with atomic=true for supported multi-step edits); use dwg_send_code only when no typed tool fits. Never repeat a refused call through dwg_send_code or dwg_batch_execute, and never retry a timed-out write before inspecting its outcome.\n"
                      : "4. Apply the change with dedicated typed tools (or dwg_batch_execute with atomic=true for supported multi-step edits; code execution is disabled on this gateway). Never retry a timed-out write before inspecting its outcome.\n")
                  + "5. Verify: read modified entities back with dwg_get_entity_properties or dwg_query_entities and compare against the proposal.\n"
                  + "6. Do not save unless asked (dwg_save_drawing requires confirm=true or an explicit output_path). Remind the user that AutoCAD UNDO reverses drawing edits before saving.\n"
                  + "7. Call dwg_report_task_result once before your final answer with outcome, one-line summary, and [label](dwg:<handle>,...) links.";

            return PromptBody.Render(body, readOnly ? QueryMeta : QueryModifyMeta, null, effective);
        }

        private const string RebindPromptFileDefault = "Not given. Ask me for the imported report file path.";
        private const string RebindWorkflowFileDefault = "Use the file path from the user's message (the Reports window's Copy prompt gives it). If there is none, ask for it before reading anything.";

        internal static string RenderRebindSharedReport(DwgMcpConfig config, string file = null) =>
            RenderRebindSharedReport(config, file, RebindPromptFileDefault);

        private static string RenderRebindSharedReport(DwgMcpConfig config, string file, string missingDefault)
        {
            var effective = config ?? ServerState.Config ?? new DwgMcpConfig();
            return PromptBody.Render(
                PromptBody.Load("rebind_shared_report"),
                QueryMeta,
                new Dictionary<string, string>
                {
                    ["file"] = string.IsNullOrWhiteSpace(file) ? missingDefault : file.Trim()
                },
                effective);
        }

        internal static string RenderBody(WorkflowDefinition def, DwgMcpConfig config) => def.Id switch
        {
            "translate_text" => RenderTranslateText(config),
            "review_large_drawing" => RenderReviewLargeDrawing(config),
            "safe_edit" => RenderSafeEdit(config),
            "rebind_shared_report" => RenderRebindSharedReport(config, null, RebindWorkflowFileDefault),
            _ => throw new ArgumentOutOfRangeException(nameof(def), def?.Id, "Unknown workflow definition.")
        };

        internal static string BuildSkillMarkdown(WorkflowDefinition def, DwgMcpConfig config)
        {
            var body = RenderBody(def, config).Replace("\r\n", "\n").Trim();
            var escapedDesc = def.Description.Replace("\\", "\\\\").Replace("\"", "\\\"");
            return $"---\nname: {def.SkillName}\ndescription: \"{escapedDesc}\"\n---\n\n{body}\n";
        }
    }
}
