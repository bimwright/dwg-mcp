using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Bimwright.Dwg.Plugin;
using Bimwright.Dwg.Plugin.Localization;
using Bimwright.Dwg.Plugin.Reports.Model;
using Bimwright.Dwg.Plugin.Reports.Presentation;
using Bimwright.Dwg.Plugin.Reports.Views;

/// <summary>BW-REPORT-001 RC-UI-01..04 and RC-AGT-01 on the real dwg-mcp WPF Reports window.</summary>
internal static class ReportShareVisualTests
{
    private const string ImportedId = "0123456789abcdef0123456789abcdef";
    private const string ImportedPath = @"C:\Synthetic\reports\imported\20261215T080000000Z-" + ImportedId + ".json";

    internal static void Run()
    {
        var runtime = new ShareRuntime();
        var nav = new FakeNav();
        using var vm = new ReportsViewModel(runtime, nav, DisplayMode.Wide);
        using var window = new ReportsWindow(vm, new ReportsWindowState(ReportsWindowMode.Wide), null);
        try
        {
            vm.Filter = ReportFilter.All;
            Wait(vm.RefreshAsync(), "refresh");
            Layout(window);

            Expect(window.AllowDrop, "window accepts dropped files (RC-UI-02)");
            var wide = (ReportsWideView)window.View;
            Expect(window.ImportButton != null && window.ImportButton.IsEnabled, "Import is reachable in Wide mode");

            // Local report: action bar is [Share] [Copy] [Delete], no shared chips or banner.
            vm.SelectReport(vm.Reports.Single(r => r.ReportId == "loc"));
            Layout(window);
            var actions = (Panel)wide.ShareButton.Parent;
            Expect(actions.Children.IndexOf(wide.ShareButton) == 0
                && actions.Children.IndexOf(wide.CopyButton) == 1
                && actions.Children.IndexOf(wide.DeleteButton) == 2,
                "action bar is [Share] [Copy] [Delete] (RC-UI-01)");
            Expect(wide.RebindBanner.Visibility == Visibility.Collapsed, "local report hides re-link banner");

            // Imported report: Shared/From/CreatedOn chips, plain-text note, re-link banner with Copy prompt.
            vm.SelectReport(vm.Reports.Single(r => r.ReportId == ImportedId));
            Layout(window);
            var meta = Texts(wide.Meta);
            Expect(meta.Contains(L.T("reports.shared.chip"))
                && meta.Contains(L.T("reports.shared.from", ("name", "Synthetic Lead")))
                && meta.Contains(L.T("reports.shared.createdOn", ("year", 2024))),
                "Shared, From and Created on AutoCAD show (RC-UI-03): " + meta);
            Expect(wide.SharedNoteHost.Child != null && Texts(wide.SharedNoteHost).Contains("Check level 3."),
                "sender note shows as plain text");
            Expect(wide.RebindBanner.Visibility == Visibility.Visible && wide.RebindBanner.Text.Text.Contains("Plan_L3"),
                "re-link banner shows when active drawing name mismatches");

            wide.RebindBanner.CopyButton.Command.Execute(null);
            Expect((runtime.Copied ?? "").Contains(ReportsViewModel.RebindSkillName) && runtime.Copied.Contains(ImportedPath),
                "Copy prompt carries dwg skill name and full imported path");

            // Matching active drawing hides banner and turns links live.
            runtime.Active = new ActiveDocumentIdentity { Token = "tok2", Title = "plan_l3.dwg", MatchName = "Plan_L3" };
            runtime.RaiseActive();
            Layout(window);
            Expect(wide.RebindBanner.Visibility == Visibility.Collapsed, "banner hides when drawing name matches");
            Expect(vm.SelectedDetail.Links.All(l => l.IsLive), "imported links go live by normalized drawing name");

            // Missing entities show Copy prompt button on status bar.
            nav.RaiseCompleted(new ReportNavigationResult { Outcome = ReportNavigationOutcome.EntitiesGone });
            Layout(window);
            Expect(window.StatusPromptButton.Visibility == Visibility.Visible, "missing entities show Copy prompt on status line");

            // Drag & drop directly over ReportBodyView (read-only RichTextBox) works via PreviewDragOver/PreviewDrop.
            var dropPath = @"C:\Synthetic\in\dropped.bwreport";
            runtime.ImportSources[dropPath] = MakeImported("fedcba9876543210fedcba9876543210", "Plan_L3", "Dropped review");
            var overArgs = NewDragEventArgs(DragDrop.PreviewDragOverEvent, wide.Body, new[] { dropPath });
            wide.Body.RaiseEvent(overArgs);
            Expect(overArgs.Handled && overArgs.Effects == DragDropEffects.Copy, "PreviewDragOver over ReportBodyView accepts FileDrop");
            var textPreview = NewDataDragEventArgs(DragDrop.PreviewDragOverEvent, wide.Body, new DataObject(DataFormats.UnicodeText, "note"));
            wide.Body.RaiseEvent(textPreview);
            Expect(!textPreview.Handled, "PreviewDragOver leaves non-file drags unhandled for child controls");
            var textBubble = NewDataDragEventArgs(DragDrop.DragOverEvent, wide.Body, new DataObject(DataFormats.UnicodeText, "note"));
            wide.Body.RaiseEvent(textBubble);
            Expect(textBubble.Handled && textBubble.Effects == DragDropEffects.None, "Bubbling DragOver rejects unhandled non-file drags");
            var dropArgs = NewDragEventArgs(DragDrop.PreviewDropEvent, wide.Body, new[] { dropPath });
            wide.Body.RaiseEvent(dropArgs);
            Expect(dropArgs.Handled, "PreviewDrop over ReportBodyView handles FileDrop");
            Wait(vm.PendingImport, "drop import");
            Wait(vm.PendingRefresh, "drop refresh");
            Layout(window);
            Expect(vm.SelectedReport?.ReportId == "fedcba9876543210fedcba9876543210", "dropping over ReportBodyView imports and opens the report");

            // Share dialog in Dark theme: TextBoxes use Dark Smoked Glass palette and export pins snapshot.
            window.SetDarkTheme(true);
            Layout(window);
            var darkDialog = window.CreateShareDialog();
            Expect(ReferenceEquals(darkDialog.FromBox.Background, ReportsPalette.Dark.CardBackground)
                && ReferenceEquals(darkDialog.FromBox.Foreground, ReportsPalette.Dark.Text)
                && ReferenceEquals(darkDialog.NoteBox.Background, ReportsPalette.Dark.CardBackground)
                && ReferenceEquals(darkDialog.NoteBox.Foreground, ReportsPalette.Dark.Text),
                "Share dialog TextBoxes follow the Dark Smoked Glass palette");
            darkDialog.FromBox.Text = "Lead Reviewer";
            Wait(darkDialog.Export(@"C:\Synthetic\out\shared.bwreport"), "export");
            Expect(runtime.Exported.Contains(@"C:\Synthetic\out\shared.bwreport") && runtime.SharedBy == "Lead Reviewer",
                "Share dialog exports off UI thread and remembers From");
            darkDialog.Close();

            // Compact mode shows Share, Copy, Delete, Shared chip, NoteBox, RebindBanner and Import button.
            runtime.Active = new ActiveDocumentIdentity { Token = "tok3", Title = "Other_L9.dwg", MatchName = "Other_L9" };
            runtime.RaiseActive();
            window.CompactButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            Layout(window);
            var compact = (ReportsCompactView)window.View;
            Expect(window.ImportButton != null && window.ImportButton.IsEnabled, "Import is reachable in Compact mode");
            Expect(compact.OpenBody != null && compact.OpenBody.ShareButton != null && compact.OpenBody.CopyButton != null,
                "Compact open card exposes Share and Copy");
            var compactText = Texts(compact.OpenBody);
            Expect(compactText.Contains(L.T("reports.shared.chip")) && compactText.Contains("Check level 3."),
                "Compact open card renders Shared chip and sender note");
            Expect(compact.OpenBody.RebindBanner.Visibility == Visibility.Visible,
                "Compact open card shows RebindBanner when drawing mismatches");
        }
        finally { window.CloseForShutdown(); }

        // Empty list: Import still enabled, and Share dialog with no selection disables Export.
        using var emptyVm = new ReportsViewModel(new EmptyRuntime(), new FakeNav(), DisplayMode.Wide);
        using var emptyWindow = new ReportsWindow(emptyVm, new ReportsWindowState(ReportsWindowMode.Wide), null);
        try
        {
            Layout(emptyWindow);
            Expect(emptyWindow.ImportButton != null && emptyWindow.ImportButton.IsEnabled, "Import stays available when list is empty");
            var emptyDialog = emptyWindow.CreateShareDialog();
            Expect(!emptyDialog.ExportButton.IsEnabled, "Share dialog disables Export when no report is selected");
            emptyDialog.Close();
        }
        finally { emptyWindow.CloseForShutdown(); }

        Console.WriteLine("PASS: Reports Share, Import, drag-drop over body, Dark Share dialog and agent hand-off");
    }

    private static AgentReport MakeImported(string id, string matchName, string summary) => new AgentReport
    {
        ReportId = id, TaskId = "task-" + id, Outcome = "completed", Summary = summary,
        Body = "Inspect [2 labels](dwg:#0).", CreatedUtc = "2026-12-15T09:00:00Z",
        Source = new ReportSource { AcadYear = 2024 },
        Documents = { new ReportDocument { Ref = "d0", Title = matchName + ".dwg", MatchName = matchName } },
        Links = { new ReportLink { Label = "2 labels", Doc = "d0", Entities = { new ReportEntity { Handle = "7F5AD", Type = "MText" } } } },
        Share = new ReportShare { SourceProduct = "dwg-mcp", SourceReportId = "src-" + id, SharedBy = "Synthetic Lead", SharedNote = "Check level 3.", ImportedUtc = "2026-12-15T09:30:00Z" }
    };

    private static DragEventArgs NewDragEventArgs(RoutedEvent routedEvent, DependencyObject target, string[] files) =>
        NewDataDragEventArgs(routedEvent, target, new DataObject(DataFormats.FileDrop, files));

    private static DragEventArgs NewDataDragEventArgs(RoutedEvent routedEvent, DependencyObject target, IDataObject data)
    {
        var ctor = typeof(DragEventArgs).GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic)
            .Single(c => c.GetParameters().Length == 5);
        var args = (DragEventArgs)ctor.Invoke(new object[]
        {
            data, DragDropKeyStates.None, DragDropEffects.Copy, target, new Point(10, 10)
        });
        args.RoutedEvent = routedEvent;
        return args;
    }

    private static void Expect(bool condition, string message) { if (!condition) throw new Exception(message); }

    private static string Texts(DependencyObject root) => string.Join(" | ", Descendants(root).OfType<TextBlock>().Select(t => t.Text));

    private static IEnumerable<DependencyObject> Descendants(DependencyObject parent)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            yield return child;
            foreach (var item in Descendants(child)) yield return item;
        }
    }

    private static void Layout(Window window)
    {
        if (window.Content is UIElement root)
        {
            var size = new Size(900, 600);
            root.Measure(size);
            root.Arrange(new Rect(size));
            root.UpdateLayout();
        }
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

    private static void Wait(Task task, string what)
    {
        var watch = Stopwatch.StartNew();
        while (!task.IsCompleted)
        {
            var frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
            Dispatcher.PushFrame(frame);
            if (watch.Elapsed > TimeSpan.FromSeconds(15)) throw new TimeoutException(what + " timed out");
            Thread.Sleep(2);
        }
        task.GetAwaiter().GetResult();
    }

    private sealed class ShareRuntime : IReportsRuntime
    {
        private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
        private readonly List<AgentReport> _reports = new List<AgentReport>
        {
            new AgentReport
            {
                ReportId = "loc", TaskId = "t-loc", Outcome = "completed", Summary = "Local check", Body = "Local body",
                CreatedUtc = "2026-12-15T08:00:00Z",
                Documents = { new ReportDocument { Ref = "d0", Token = "tok1", Title = "Other.dwg", MatchName = "Other" } }
            },
            MakeImported(ImportedId, "Plan_L3", "Shared DWG review")
        };

        public ActiveDocumentIdentity Active = new ActiveDocumentIdentity { Token = "tok1", Title = "Other.dwg", MatchName = "Other" };
        public Dictionary<string, AgentReport> ImportSources { get; } = new Dictionary<string, AgentReport>();
        public List<string> Exported { get; } = new List<string>();
        public string Copied { get; private set; }
        public string SharedBy { get; set; } = "";
        public event EventHandler ReportsChanged { add { } remove { } }
        public event EventHandler ActiveDocumentChanged;
        public event EventHandler HostStatusChanged { add { } remove { } }
        public void RaiseActive() => ActiveDocumentChanged?.Invoke(this, EventArgs.Empty);
        public IReadOnlyList<AgentReport> LoadReports() { lock (_reports) return _reports.ToList(); }
        public void DeleteReport(string reportId) { lock (_reports) _reports.RemoveAll(r => r.ReportId == reportId); }
        public ReportImportOutcome ImportReport(string path)
        {
            if (!ImportSources.TryGetValue(path, out var report)) return new ReportImportOutcome { Error = ReportShareError.ReadFailed };
            lock (_reports) _reports.Add(report);
            return new ReportImportOutcome { ReportId = report.ReportId };
        }
        public ReportShareError ExportReport(AgentReport report, string sharedBy, string note, string path)
        {
            lock (Exported) Exported.Add(path);
            return ReportShareError.None;
        }
        public string ShareFileName(AgentReport report) => "2026-12-15_shared.bwreport";
        public string ImportedReportPath(string reportId) => reportId == ImportedId ? ImportedPath : null;
        public void RememberSharedBy(string name) => SharedBy = (name ?? "").Trim();
        public ActiveDocumentIdentity ActiveDocument => Active;
        public bool IsDocumentOpen(ReportDocument document) => ReportDocumentMatch.Matches(document, Active);
        public bool Post(Action action) { _dispatcher.BeginInvoke(action); return true; }
        public bool CopyText(string text) { Copied = text; return true; }
        public DateTime Now => DateTime.Now;
        public TimeZoneInfo LocalTimeZone => TimeZoneInfo.Local;
        public ReportHostStatus HostStatus { get; } = new ReportHostStatus(1234, false, null);
    }

    private sealed class EmptyRuntime : IReportsRuntime
    {
        private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
        public IReadOnlyList<AgentReport> LoadReports() => Array.Empty<AgentReport>();
        public void DeleteReport(string reportId) { }
        public ReportImportOutcome ImportReport(string path) => new ReportImportOutcome { Error = ReportShareError.ReadFailed };
        public ReportShareError ExportReport(AgentReport report, string sharedBy, string note, string path) => ReportShareError.None;
        public string ShareFileName(AgentReport report) => "2026-12-15_agent-report.bwreport";
        public string ImportedReportPath(string reportId) => null;
        public string SharedBy => "";
        public void RememberSharedBy(string name) { }
        public event EventHandler ReportsChanged { add { } remove { } }
        public ActiveDocumentIdentity ActiveDocument => null;
        public bool IsDocumentOpen(ReportDocument document) => false;
        public event EventHandler ActiveDocumentChanged { add { } remove { } }
        public bool Post(Action action) { _dispatcher.BeginInvoke(action); return true; }
        public bool CopyText(string text) => true;
        public DateTime Now => DateTime.Now;
        public TimeZoneInfo LocalTimeZone => TimeZoneInfo.Local;
        public ReportHostStatus HostStatus { get; } = new ReportHostStatus(1234, false, null);
        public event EventHandler HostStatusChanged { add { } remove { } }
    }

    private sealed class FakeNav : INavigationService
    {
        public void Navigate(ReportNavigationRequest request) { }
        public event EventHandler<ReportNavigationRequest> Started { add { } remove { } }
        public event EventHandler<ReportNavigationResult> Completed;
        public void RaiseCompleted(ReportNavigationResult result) => Completed?.Invoke(this, result);
    }
}
