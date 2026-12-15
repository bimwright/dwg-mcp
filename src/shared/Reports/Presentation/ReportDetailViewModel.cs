using System;
using System.Collections.Generic;
using System.Linq;
using Bimwright.Dwg.Plugin.Localization;
using Bimwright.Dwg.Plugin.Reports.Model;

namespace Bimwright.Dwg.Plugin.Reports.Presentation
{
    public sealed class ReportDetailViewModel
    {
        private readonly Func<DateTime> _now;
        private readonly Func<ReportDocument, bool> _isDocumentOpen;
        public ReportDetailViewModel(AgentReport report, INavigationService navigation,
            Func<ReportDocument, bool> isDocumentOpen, Func<DateTime> now)
        {
            Report = report ?? throw new ArgumentNullException(nameof(report));
            _now = now ?? throw new ArgumentNullException(nameof(now));
            _isDocumentOpen = isDocumentOpen ?? throw new ArgumentNullException(nameof(isDocumentOpen));
            var links = report.Links ?? new List<ReportLink>();
            Body = MarkdownLiteParser.Parse(report.Body, ReportParseMode.Stored, links.Count);
            Links = links.Select(link => new ReportLinkViewModel(
                report.Documents?.FirstOrDefault(d => d != null && d.Ref == link.Doc), link, navigation, isDocumentOpen)).ToList();
        }
        public AgentReport Report { get; }
        public string Summary => Report.Summary;
        public string Outcome => Report.Outcome;
        public string OutcomeLabel => ReportPresentationText.Outcome(Outcome);
        public string TimeText => ReportPresentationText.Time(Report.CreatedUtc, _now());
        public string TaskId => Report.TaskId;
        public string DrawingName => ReportPresentationText.DrawingName(Report);
        /// <summary>Imported from a .bwreport file (RC-UI-03): links match by normalized drawing name.</summary>
        public bool IsImported => Report.Share != null;
        public string SharedBy => Report.Share?.SharedBy;
        public string SharedNote => Report.Share?.SharedNote;
        public string CreatedOnText => IsImported && Report.Source?.AcadYear is int year && year > 0
            ? L.T("reports.shared.createdOn", ("year", year)) : null;

        /// <summary>
        /// RC-AGT-01: for an imported report with links whose linked documents match no open drawing by name,
        /// the banner text that hands re-linking to the agent; null otherwise.
        /// </summary>
        public string RebindBannerText(ActiveDocumentIdentity active)
        {
            if (!IsImported || active == null || Links.Count == 0) return null;
            var allDocuments = (Report.Documents ?? new List<ReportDocument>()).Where(d => d != null).ToList();
            var linkedRefs = new HashSet<string>(
                (Report.Links ?? new List<ReportLink>()).Where(l => l != null && !string.IsNullOrEmpty(l.Doc)).Select(l => l.Doc),
                StringComparer.Ordinal);
            var documents = linkedRefs.Count > 0
                ? allDocuments.Where(d => d.Ref != null && linkedRefs.Contains(d.Ref)).ToList()
                : allDocuments;
            if (documents.Count == 0) documents = allDocuments;
            if (documents.Count == 0 || documents.Any(d => ReportDocumentMatch.Matches(d, active) || _isDocumentOpen(d))) return null;
            var reportName = documents
                .Select(d => ReportMatchName.Normalize(string.IsNullOrWhiteSpace(d.MatchName) ? d.Title : d.MatchName))
                .FirstOrDefault(n => !string.IsNullOrEmpty(n))
                ?? documents.Select(d => d.Ref).FirstOrDefault(r => !string.IsNullOrEmpty(r))
                ?? "";
            var activeSource = string.IsNullOrWhiteSpace(active.MatchName) ? ReportMatchName.ForDrawing(active.Title, active.Path) : active.MatchName;
            var activeName = ReportMatchName.Normalize(activeSource) ?? "";
            return L.T("reports.agent.banner", ("report", reportName), ("active", activeName));
        }
        public MarkdownParseResult Body { get; }
        public IReadOnlyList<ReportLinkViewModel> Links { get; }
        // Reading state belongs to the detail, not a disposable Compact/Wide visual tree.
        internal Dictionary<int, bool> ExpandedBodySections { get; } = new Dictionary<int, bool>();
        internal Dictionary<int, int> BodyTablePages { get; } = new Dictionary<int, int>();
        public void UpdateActiveDocument()
        {
            foreach (var link in Links) link.UpdateActiveDocument();
        }
    }
}
