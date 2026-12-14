using System;
using Bimwright.Dwg.Plugin.Reports.Model;

namespace Bimwright.Dwg.Plugin.Reports.Presentation
{
    public sealed class ActiveDocumentIdentity
    {
        /// <summary>The plugin's per-open document_id.</summary>
        public string Token { get; set; }
        /// <summary>Full DWG path; null for an unsaved drawing.</summary>
        public string Path { get; set; }
        public string Title { get; set; }
        /// <summary>Normalized drawing name for matching imported reports across machines (BW-REPORT-001 RC-MAT-02).</summary>
        public string MatchName { get; set; }
    }

    public static class ReportDocumentMatch
    {
        /// <summary>
        /// Local report: same open drawing or the same saved file reopened later.
        /// Imported report (no token and no path): normalized drawing filename match (RC-MAT-02).
        /// </summary>
        public static bool Matches(ReportDocument doc, ActiveDocumentIdentity active)
        {
            if (doc == null || active == null) return false;
            if (doc.Token != null || !string.IsNullOrEmpty(doc.Path))
                return (doc.Token != null && string.Equals(doc.Token, active.Token, StringComparison.Ordinal))
                    || (!string.IsNullOrEmpty(doc.Path) && string.Equals(doc.Path, active.Path, StringComparison.OrdinalIgnoreCase));
            var docName = string.IsNullOrWhiteSpace(doc.MatchName) ? doc.Title : doc.MatchName;
            var activeName = string.IsNullOrWhiteSpace(active.MatchName) ? ReportMatchName.ForDrawing(active.Title, active.Path) : active.MatchName;
            return ReportMatchName.Same(docName, activeName);
        }
    }
}
