using System;
using System.Collections.Generic;
using Bimwright.Dwg.Plugin.Reports.Model;

namespace Bimwright.Dwg.Plugin.Reports.Presentation
{
    public interface IReportsRuntime
    {
        IReadOnlyList<AgentReport> LoadReports();
        void DeleteReport(string reportId);
        /// <summary>Reads, checks and stores one .bwreport file; called off the UI thread (RC-UI-04).</summary>
        ReportImportOutcome ImportReport(string path);
        /// <summary>Cleans, checks and writes one .bwreport file; called off the UI thread (RC-UI-04).</summary>
        ReportShareError ExportReport(AgentReport report, string sharedBy, string note, string path);
        /// <summary>Default .bwreport file name for <paramref name="report"/> (RC-SHR-02).</summary>
        string ShareFileName(AgentReport report);
        /// <summary>Full path of an imported report's file, for the agent prompt; null for local or unknown reports (RC-AGT-01).</summary>
        string ImportedReportPath(string reportId);
        /// <summary>Remembered "From" name for the Share dialog; empty by default (RC-UI-01).</summary>
        string SharedBy { get; }
        void RememberSharedBy(string name);
        event EventHandler ReportsChanged;
        ActiveDocumentIdentity ActiveDocument { get; }
        bool IsDocumentOpen(ReportDocument document);
        event EventHandler ActiveDocumentChanged;
        /// <summary>Queues <paramref name="action"/> on the UI thread; false when it was not queued (the dispatcher is shutting down).</summary>
        bool Post(Action action);
        /// <summary>Puts text on the clipboard; false when another program holds it.</summary>
        bool CopyText(string text);
        DateTime Now { get; }
        TimeZoneInfo LocalTimeZone { get; }
        ReportHostStatus HostStatus { get; }
        event EventHandler HostStatusChanged;
    }
}
