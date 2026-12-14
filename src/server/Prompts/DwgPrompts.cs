using System.ComponentModel;
using ModelContextProtocol.Server;

namespace Bimwright.Dwg.Server.Prompts
{
    /// <summary>
    /// MCP prompts: thin user-invoked shortcuts over <see cref="WorkflowCatalog"/> (BW-MCP-UPGRADE-001:
    /// SKILL-ROLES, SKILL-FROM-PROMPTS). Always registered, since a prompt costs no model context until the
    /// user picks it; a prompt whose toolsets are off renders an enable notice instead of its steps.
    /// </summary>
    [McpServerPromptType]
    public class DwgPrompts
    {
        [McpServerPrompt(Name = "dwg_translate_text"),
         Description(WorkflowCatalog.TranslateTextDescription)]
        public static string TranslateText(
            [Description("Language to translate into, for example Vietnamese or English")] string target_language = "Vietnamese",
            [Description("Language of the drawing text; leave empty to detect it")] string source_language = null)
            => WorkflowCatalog.RenderTranslateText(ServerState.Config, target_language, source_language);

        [McpServerPrompt(Name = "dwg_review_large_drawing"),
         Description(WorkflowCatalog.ReviewLargeDrawingDescription)]
        public static string ReviewLargeDrawing(
            [Description("What to find or check in the drawing")] string question = null,
            [Description("model (default) or layout:<exact layout name>")] string space = "model")
            => WorkflowCatalog.RenderReviewLargeDrawing(ServerState.Config, question, space);

        [McpServerPrompt(Name = "dwg_rebind_shared_report"),
         Description(WorkflowCatalog.RebindSharedReportDescription)]
        public static string RebindSharedReport(
            [Description("Full path of the imported report file under reports\\imported")] string file = null)
            => WorkflowCatalog.RenderRebindSharedReport(ServerState.Config, file);
    }
}
