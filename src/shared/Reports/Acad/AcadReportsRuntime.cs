using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
using Autodesk.AutoCAD.ApplicationServices;
using Bimwright.Dwg.Plugin.Reports.Model;
using Bimwright.Dwg.Plugin.Reports.Presentation;
using Bimwright.Dwg.Plugin.Reports.Storage;
using Application = Autodesk.AutoCAD.ApplicationServices.Application;

namespace Bimwright.Dwg.Plugin.Reports.Acad
{
    /// <summary>
    /// The Reports view model's view of AutoCAD: the shared report store and its folder watcher, the active
    /// drawing (followed through DocumentManager events), the WPF dispatcher and the clipboard.
    /// </summary>
    internal sealed class AcadReportsRuntime : IReportsRuntime, IDisposable
    {
        private readonly Dispatcher _dispatcher;
        private readonly ReportFolderWatcher _watcher;
        private volatile ActiveDocumentIdentity _active;
        private static readonly int OwnerPid = CapturePid();
        private ReportHostStatus _host = CaptureHost();
        private static int CapturePid() { using (var process = Process.GetCurrentProcess()) return process.Id; }

        /// <summary>AutoCAD main thread.</summary>
        public AcadReportsRuntime(Dispatcher dispatcher)
        {
            _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
            _watcher = new ReportFolderWatcher(log: PluginLog.Debug);
            _watcher.Changed += OnFolderChanged;
            var documents = Application.DocumentManager;
            documents.DocumentCreated += OnDocumentCreated;
            documents.DocumentActivated += OnDocumentActivated;
            documents.DocumentDestroyed += OnDocumentDestroyed;
            RefreshActiveDocument();
        }

        public event EventHandler ReportsChanged;
        public event EventHandler ActiveDocumentChanged;
        public event EventHandler HostStatusChanged;
        public ReportHostStatus HostStatus => _host;
        private static ReportHostStatus CaptureHost() => new ReportHostStatus(OwnerPid, App.ListenerRunning, App.ListenerConnectionInfo);

        internal void RefreshHostStatus()
        {
            var next = CaptureHost();
            if (_host.Pid == next.Pid && _host.Running == next.Running && _host.Transport == next.Transport && _host.Endpoint == next.Endpoint) return;
            _host = next;
            HostStatusChanged?.Invoke(this, EventArgs.Empty);
        }

        public ActiveDocumentIdentity ActiveDocument => _active;
        public bool IsDocumentOpen(ReportDocument document) => AcadEntityNavigator.Find(document) != null;
        public DateTime Now => DateTime.Now;
        public TimeZoneInfo LocalTimeZone
        {
            get
            {
                // A visible Reports window must notice an OS time-zone change without restarting AutoCAD.
                TimeZoneInfo.ClearCachedData();
                return TimeZoneInfo.Local;
            }
        }

        public IReadOnlyList<AgentReport> LoadReports() => ReportServices.Store.LoadNewest();

        public void DeleteReport(string reportId) => ReportServices.Store.Delete(reportId);

        public ReportImportOutcome ImportReport(string path)
        {
            var read = ReportShareFile.Read(path, DateTime.UtcNow);
            if (read.Error != ReportShareError.None)
                return new ReportImportOutcome { Error = read.Error, SourceHost = read.SourceHost };
            try
            {
                var saved = ReportServices.Store.SaveImported(read.Report);
                return new ReportImportOutcome { ReportId = saved.ReportId, Replaced = saved.Replaced };
            }
            catch (Exception ex) when (ex is System.IO.IOException || ex is UnauthorizedAccessException)
            {
                PluginLog.Debug("Reports: saving an imported report failed: " + ex.Message);
                return new ReportImportOutcome { Error = ReportShareError.WriteFailed };
            }
        }

        public ReportShareError ExportReport(AgentReport report, string sharedBy, string note, string path)
        {
            var result = ReportShareFile.Export(report, sharedBy, note, DateTime.UtcNow);
            if (result.Error != ReportShareError.None) return result.Error;
            try
            {
                System.IO.File.WriteAllBytes(path, result.Bytes);
                return ReportShareError.None;
            }
            catch (Exception ex) when (ex is System.IO.IOException || ex is UnauthorizedAccessException || ex is ArgumentException
                || ex is NotSupportedException || ex is System.Security.SecurityException)
            {
                PluginLog.Debug("Reports: writing a shared report failed: " + ex.Message);
                return ReportShareError.WriteFailed;
            }
        }

        public string ShareFileName(AgentReport report) => ReportShareFile.FileName(report?.Summary, DateTime.Now);
        public string ImportedReportPath(string reportId) => ReportServices.Store.ImportedPath(reportId);
        public string SharedBy => PluginSettings.LoadReportsShareFrom();

        public void RememberSharedBy(string name)
        {
            if (string.Equals((name ?? "").Trim(), SharedBy, StringComparison.Ordinal)) return;
            if (!PluginSettings.SaveReportsShareFrom(name, out var error)) PluginLog.Debug("Reports: saving the share name failed: " + error);
        }

        public bool Post(Action action)
        {
            if (action == null || _dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished) return false;
            return _dispatcher.BeginInvoke(action).Status != DispatcherOperationStatus.Aborted;
        }

        public bool CopyText(string text)
        {
            try
            {
                Clipboard.SetText(text ?? "");
                return true;
            }
            catch (Exception ex) // Another program can hold the clipboard open.
            {
                PluginLog.Debug("Reports: copy to clipboard failed: " + ex.Message);
                return false;
            }
        }

        /// <summary>Main thread: re-read the active drawing, including a path a save-as just gave it.</summary>
        internal void RefreshActiveDocument(bool openDocumentsChanged = false)
        {
            ActiveDocumentIdentity next = null;
            try { next = Identify(Application.DocumentManager.MdiActiveDocument); }
            catch (Exception ex) { PluginLog.Debug("Reports: cannot read the active drawing: " + ex.Message); }
            var current = _active;
            if (!openDocumentsChanged && current?.Token == next?.Token
                && string.Equals(current?.Path, next?.Path, StringComparison.OrdinalIgnoreCase)
                && string.Equals(current?.Title, next?.Title, StringComparison.Ordinal)
                && string.Equals(current?.MatchName, next?.MatchName, StringComparison.Ordinal)) return;
            _active = next;
            ActiveDocumentChanged?.Invoke(this, EventArgs.Empty);
        }

        internal static ActiveDocumentIdentity Identify(Document document)
        {
            var described = AcadReportResolver.Describe(document);
            return described == null ? null : new ActiveDocumentIdentity
            {
                Token = described.Token,
                Path = described.Path,
                Title = described.Title,
                MatchName = described.MatchName
            };
        }

        public void Dispose()
        {
            _watcher.Changed -= OnFolderChanged;
            _watcher.Dispose();
            try
            {
                var documents = Application.DocumentManager;
                documents.DocumentCreated -= OnDocumentCreated;
                documents.DocumentActivated -= OnDocumentActivated;
                documents.DocumentDestroyed -= OnDocumentDestroyed;
            }
            catch (Exception) { } // AutoCAD is shutting down.
        }

        private void OnDocumentCreated(object sender, DocumentCollectionEventArgs e) => RefreshActiveDocument(openDocumentsChanged: true);
        private void OnDocumentActivated(object sender, DocumentCollectionEventArgs e) => RefreshActiveDocument();
        private void OnDocumentDestroyed(object sender, DocumentDestroyedEventArgs e) => RefreshActiveDocument(openDocumentsChanged: true);
        private void OnFolderChanged(object sender, EventArgs e) => ReportsChanged?.Invoke(this, EventArgs.Empty);
    }
}
