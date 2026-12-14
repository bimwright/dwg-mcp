using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Threading;
using Bimwright.Dwg.Plugin;
using Bimwright.Dwg.Plugin.Reports.Model;
using Bimwright.Dwg.Plugin.Reports.Presentation;
using Bimwright.Dwg.Plugin.Reports.Views;
using Bimwright.Dwg.Plugin.Views;

/// <summary>
/// Q11-Toast: the Reports window follows the toast's Light / Dark preference, also live while it is open,
/// in both modes, without losing the selected report.
/// </summary>
internal static class ReportsThemeVisualTests
{
    internal static void Run()
    {
        var runtime = new OneReport();
        using var vm = new ReportsViewModel(runtime, new NoNavigation(), DisplayMode.Wide);
        using var window = new ReportsWindow(vm, new ReportsWindowState(ReportsWindowMode.Wide), null);
        try
        {
            vm.RefreshAsync();
            WaitUntil(() => vm.Reports.Count == 1, 3000);
            vm.SelectReport(vm.Reports.Single());
            Layout(window);
            var light = ReportsPalette.Light;
            var dark = ReportsPalette.Dark;
            if (window.IsDarkTheme || !ReferenceEquals(window.Background, light.Surface)
                || !ReferenceEquals(window.Frame.BorderBrush, light.BorderStrongBrush)
                || !ReferenceEquals(((ReportsWideView)window.View).Palette, light)
                || !window.Resources.MergedDictionaries.Contains(ReportsStyles.DictionaryFor(light)))
                throw new Exception("Reports must start in Light unless the preference is Dark.");

            window.SetDarkTheme(true);
            Layout(window);
            var wide = (ReportsWideView)window.View;
            var title = window.TitleText.Inlines.OfType<Run>().ToList();
            if (!window.IsDarkTheme || !ReferenceEquals(window.Background, dark.Surface)
                || !ReferenceEquals(window.Frame.BorderBrush, dark.BorderStrongBrush)
                || !ReferenceEquals(title[0].Foreground, dark.BrandBim) || !ReferenceEquals(title[1].Foreground, dark.BrandWright)
                || !ReferenceEquals(wide.Palette, dark) || !ReferenceEquals(wide.SummaryText.Foreground, dark.Text)
                || !window.Resources.MergedDictionaries.Contains(ReportsStyles.DictionaryFor(dark))
                || window.Resources.MergedDictionaries.Contains(ReportsStyles.DictionaryFor(light)))
                throw new Exception("A live switch to Dark must re-theme the chrome, wordmark, styles and the current view.");
            if (vm.SelectedReport?.ReportId != "r1" || wide.SummaryText.Text != "Moved 6 blocks")
                throw new Exception("A live theme switch must keep the selected report.");
            if (!ReferenceEquals(wide.Body.Document.Foreground, dark.Text))
                throw new Exception("The report body must use the Dark text colour.");
            if (!ReferenceEquals(wide.CopyButton.Style, ReportsStyles.DictionaryFor(dark)[BimwrightStyles.IconButtonKey]))
                throw new Exception("The Dark copy button must take its icon style from the Dark dictionary.");
            wide.CopyButton.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            runtime.CopyResult = true;
            vm.CopyCommand.Execute(null);
            if (!ReferenceEquals(wide.CopyButton.Foreground, dark.BrandWright))
                throw new Exception("Dark copy success feedback must use the Dark BrandWright brush.");
            runtime.CopyResult = false;
            vm.CopyCommand.Execute(null);
            if (!ReferenceEquals(wide.CopyButton.Foreground, dark.WarningText))
                throw new Exception("Dark copy failure feedback must use the Dark WarningText brush.");
            runtime.CopyResult = true;

            window.CompactButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            Layout(window);
            var compact = window.View as ReportsCompactView;
            if (compact == null || !ReferenceEquals(compact.Palette, dark) || !ReferenceEquals(compact.Feed.Background, dark.Feed))
                throw new Exception("Compact mode opened while Dark must use the Dark palette.");
            var card = Descendants(compact.Feed).OfType<ReportCard>().FirstOrDefault();
            if (card == null || !ReferenceEquals(card.Palette, dark) || !ReferenceEquals(card.Background, dark.CardBackground))
                throw new Exception("Compact cards must take the Dark palette from the item template.");

            window.SetDarkTheme(false);
            Layout(window);
            compact = (ReportsCompactView)window.View;
            if (window.IsDarkTheme || !ReferenceEquals(window.Background, light.Surface) || !ReferenceEquals(compact.Palette, light)
                || vm.SelectedReport?.ReportId != "r1")
                throw new Exception("Switching back must restore Light and keep the selection.");
        }
        finally { window.CloseForShutdown(); }

        using var darkVm = new ReportsViewModel(runtime, new NoNavigation(), DisplayMode.Compact);
        using var darkWindow = new ReportsWindow(darkVm, new ReportsWindowState(ReportsWindowMode.Compact), null, isDarkTheme: true);
        try
        {
            darkVm.RefreshAsync();
            WaitUntil(() => darkVm.Reports.Count == 1, 3000);
            Layout(darkWindow);
            if (!darkWindow.IsDarkTheme || !ReferenceEquals(darkWindow.Background, ReportsPalette.Dark.Surface)
                || !ReferenceEquals(((ReportsCompactView)darkWindow.View).Palette, ReportsPalette.Dark))
                throw new Exception("A window created with the Dark preference must open Dark.");
        }
        finally { darkWindow.CloseForShutdown(); }
        Console.WriteLine("PASS: Reports opens in the toast's Light/Dark preference and re-themes live in wide and compact modes, keeping the selection");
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

    private static void WaitUntil(Func<bool> condition, int maxMilliseconds)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (!condition() && watch.ElapsedMilliseconds < maxMilliseconds)
        {
            var frame = new DispatcherFrame();
            var timer = new DispatcherTimer(TimeSpan.FromMilliseconds(20), DispatcherPriority.Background, (_, __) => frame.Continue = false,
                Dispatcher.CurrentDispatcher);
            timer.Start();
            Dispatcher.PushFrame(frame);
            timer.Stop();
        }
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject parent)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            yield return child;
            foreach (var item in Descendants(child)) yield return item;
        }
    }

    private sealed class OneReport : IReportsRuntime
    {
        private readonly AgentReport[] _reports =
        {
            new AgentReport
            {
                ReportId = "r1", TaskId = "task-r1", Summary = "Moved 6 blocks", Outcome = "completed", Body = "Moved **6** blocks.",
                CreatedUtc = "2026-10-28T09:00:00Z",
                Documents = new List<ReportDocument> { new ReportDocument { Ref = "d0", Token = "doc", Title = "Synthetic drawing" } }
            }
        };

        public IReadOnlyList<AgentReport> LoadReports() => _reports;
        public void DeleteReport(string id) { }
        public ReportImportOutcome ImportReport(string path) => new ReportImportOutcome { Error = ReportShareError.ReadFailed };
        public ReportShareError ExportReport(AgentReport report, string sharedBy, string note, string path) => ReportShareError.None;
        public string ShareFileName(AgentReport report) => "2026-12-15_report.bwreport";
        public string ImportedReportPath(string reportId) => null;
        public string SharedBy => "";
        public void RememberSharedBy(string name) { }
        public event EventHandler ReportsChanged { add { } remove { } }
        public ActiveDocumentIdentity ActiveDocument { get; } = new ActiveDocumentIdentity { Token = "doc" };
        public bool IsDocumentOpen(ReportDocument document) => document?.Token == "doc";
        public event EventHandler ActiveDocumentChanged { add { } remove { } }
        public bool Post(Action action) { _dispatcher.BeginInvoke(action); return true; }
        public bool CopyResult { get; set; } = true;
        public bool CopyText(string text) => CopyResult;
        public DateTime Now => DateTime.Now;
        public TimeZoneInfo LocalTimeZone => TimeZoneInfo.Local;
        public ReportHostStatus HostStatus { get; } = new ReportHostStatus(1234, false, null);
        public event EventHandler HostStatusChanged { add { } remove { } }
        private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    }

    private sealed class NoNavigation : INavigationService
    {
        public void Navigate(ReportNavigationRequest request) { }
        public event EventHandler<ReportNavigationRequest> Started { add { } remove { } }
        public event EventHandler<ReportNavigationResult> Completed { add { } remove { } }
    }
}
