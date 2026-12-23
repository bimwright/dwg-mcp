using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Bimwright.Dwg.Plugin;
using Bimwright.Dwg.Plugin.Localization;
using Bimwright.Dwg.Plugin.Reports.Model;
using Bimwright.Dwg.Plugin.Reports.Presentation;
using Bimwright.Dwg.Plugin.Reports.Views;
using Bimwright.Dwg.Plugin.ToolCatalog;
using Bimwright.Dwg.Plugin.Views;
using Bimwright.Dwg.Plugin.Views.Settings;
using Bimwright.Dwg.Plugin.Views.Toast;
using Bimwright.Dwg.Plugin.Views.Update;

internal static class LocalizationVisualTests
{
    internal static void Run()
    {
        var path = Path.GetTempFileName();
        var original = PluginSettings.FilePathOverride;
        PluginSettings.FilePathOverride = path;
        try
        {
            foreach (var locale in LocaleResolver.SupportedLocales)
            {
                L.Initialize(locale);
                var settings = new SettingsWindow();
                try
                {
                    Measure(settings);
                    var combo = LogicalChildren(settings).OfType<ComboBox>().Single(c => AutomationProperties.GetName(c) == L.T("settings.language.label"));
                    Check(combo.Items.Cast<ComboBoxItem>().Select(i => (string)i.Content).SequenceEqual(new[] { "English", "Tiếng Việt", "简体中文", "Русский" }), "Language choices");
                    if (locale == "ru")
                    {
                        CheckRussianToolSearch(settings);
                        CheckRussianToolColumnsFitTheSizeAutoCadRestores();
                    }
                    var next = locale == "vi" ? "zh-CN" : "vi";
                    combo.SelectedValue = next;
                    Check(PluginSettings.LoadUiLanguage() == next && L.Locale == locale, "Locale must change only at startup");
                    Check(LogicalChildren(settings).OfType<TextBlock>().Any(t => t.Text == L.T("settings.language.restart") && t.TextWrapping == TextWrapping.Wrap), "Restart notice");
                    File.WriteAllText(path, "{bad");
                    combo.SelectedValue = "en";
                    Check((string)combo.SelectedValue == next && File.ReadAllText(path) == "{bad", "Failed write rolls selection back");
                    Check(LogicalChildren(settings).OfType<TextBlock>().Any(t => t.Text == L.T("settings.language.saveFailed")), "Save failure notice");
                }
                finally { settings.Close(); File.WriteAllText(path, "{}"); }

                var paused = false;
                var toast = new McpToastWindow(new ActivitySnapshot(1, false, 2, 1, 1, "dwg_create_line", "fixture", true, true), null, null, null, null, null,
                    isPaused: () => paused, setPaused: value => paused = value, onOpenSettings: () => { });
                try
                {
                    Measure(toast);
                    Check(LogicalChildren(toast).OfType<TextBlock>().Any(t => t.Text == L.T("toast.activity.success")), "Toast counters");
                    toast.RefreshLocalization();
                    var settingsButton = (Border)typeof(McpToastWindow).GetField("_settingsButton", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(toast);
                    var pauseText = (System.Windows.Documents.Run)typeof(McpToastWindow).GetField("_pauseText", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(toast);
                    Check((string)settingsButton.ToolTip == L.T("toast.settings") + " · " + L.T("settings.tab.toast"), "Toast footer Settings tooltip");
                    Check(pauseText.Text.Contains(L.T("toast.snooze.today")), "Toast footer Pause for today");
                }
                finally { toast.CloseImmediate(); }
                var history = new HistoryWindow(new ActivityHistory(), "dwg-mcp 2025");
                try { Measure(history); Check(history.Title.EndsWith(L.T("history.title", ("identity", "dwg-mcp 2025"))), "History title"); }
                finally { history.Close(); }
                foreach (var mode in new[] { ReportsWindowMode.Wide, ReportsWindowMode.Compact })
                {
                    using var vm = new ReportsViewModel(new EmptyReports(), new NoNavigation(), mode == ReportsWindowMode.Wide ? DisplayMode.Wide : DisplayMode.Compact);
                    using var reports = new ReportsWindow(vm, new ReportsWindowState(mode), null);
                    try { Measure(reports); Check(reports.Title.Contains(L.T("reports.window.title")), "Reports title " + mode); }
                    finally { reports.CloseForShutdown(); }
                }
                var update = new ReleaseNoticeWindow("2.1.2", StableRelease.FromTag("v9.9.0"));
                try
                {
                    Measure(update);
                    Check(update.Title == L.T("releaseNotice.title") && LogicalChildren(update).OfType<TextBlock>().Any(t => t.Text.Contains("9.9.0"))
                        && LogicalChildren(update).OfType<Button>().Any(b => (string)b.Content == L.T("releaseNotice.whatsNew") + " ↗"), "Release notice");
                }
                finally { update.Close(); }
                Console.WriteLine("PASS: WPF locale " + locale + " (Settings, toast, History, Reports wide/compact and release notice)");
            }
        }
        finally { L.Initialize("en"); PluginSettings.FilePathOverride = original; File.Delete(path); }
    }

    private static void CheckRussianToolSearch(SettingsWindow settings)
    {
        var store = new Newtonsoft.Json.Linq.JObject
        {
            ["tools"] = new Newtonsoft.Json.Linq.JArray(
                new Newtonsoft.Json.Linq.JObject { ["name"] = "dwg_health", ["description"] = "Original description", ["source"] = "built-in" },
                new Newtonsoft.Json.Linq.JObject { ["name"] = "dwg_custom", ["description"] = "Custom label", ["source"] = "baked" })
        };
        try
        {
            Check(ToolCatalogStore.AcceptJson(store) == null, "Tool fixture");
            Check(L.ToolLabel("health", null) == "Проверка подключения и версий", "Wire name");
            Check(L.SourceLabel("settings.json") == "settings.json", "Settings source");
            var search = LogicalChildren(settings).OfType<TextBox>().Single();
            var list = LogicalChildren(settings).OfType<ListView>().Single();
            foreach (var query in new[] { "проверка", "dwg_health", "original" })
            {
                search.Text = query;
                var row = list.Items.Cast<ToolCatalogEntry>().Single();
                Check(row.Name == "dwg_health" && row.Description == "Проверка подключения и версий", "Tool lookup: " + query);
            }
            search.Text = "custom";
            Check(list.Items.Cast<ToolCatalogEntry>().Single().Description == "Custom label", "Custom tool");
            Check(ToolCatalogStore.FindTool("health").Description == "Original description", "Original catalog");
        }
        finally { ToolCatalogStore.Clear(); }
    }

    // AutoCAD saves each modeless window's size and applies it again when the window opens, over the size set in the
    // constructor. A size saved with the English labels (560x460) must not hide the Russian columns.
    private static void CheckRussianToolColumnsFitTheSizeAutoCadRestores()
    {
        var tools = new Newtonsoft.Json.Linq.JArray();
        for (var i = 0; i < 60; i++) // enough rows for the vertical scroll bar, which takes width from the columns
            tools.Add(new Newtonsoft.Json.Linq.JObject { ["name"] = "dwg_fixture_" + i, ["description"] = "Fixture", ["source"] = "built-in" });
        var settings = new SettingsWindow { WindowStartupLocation = WindowStartupLocation.Manual, Left = 50, Top = 50, ShowInTaskbar = false, ShowActivated = false };
        try
        {
            Check(ToolCatalogStore.AcceptJson(new Newtonsoft.Json.Linq.JObject { ["tools"] = tools }) == null, "Tool fixture");
            settings.Width = 560;
            settings.Height = 460;
            settings.Show();
            var list = LogicalChildren(settings).OfType<ListView>().Single();
            LogicalChildren(settings).OfType<TabControl>().Single().SelectedItem = LogicalChildren(settings).OfType<TabItem>().Single(t => LogicalChildren(t).Contains(list));
            settings.UpdateLayout();
            var scroll = VisualChildren(list).OfType<ScrollViewer>().First();
            Check(scroll.ComputedVerticalScrollBarVisibility == Visibility.Visible, "Tool rows must overflow");
            Check(scroll.ScrollableWidth == 0, $"Tool columns hidden by {scroll.ScrollableWidth:0} px at the size AutoCAD restores");
        }
        finally { settings.Close(); ToolCatalogStore.Clear(); }
    }

    private static IEnumerable<DependencyObject> VisualChildren(DependencyObject parent)
    {
        yield return parent;
        for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(parent); i++)
            foreach (var child in VisualChildren(System.Windows.Media.VisualTreeHelper.GetChild(parent, i))) yield return child;
    }

    private static IEnumerable<DependencyObject> LogicalChildren(DependencyObject parent)
    {
        yield return parent;
        foreach (var child in LogicalTreeHelper.GetChildren(parent).OfType<DependencyObject>())
            foreach (var item in LogicalChildren(child)) yield return item;
    }

    private static void Measure(Window window)
    {
        if (window.Content is UIElement root)
        {
            var size = new Size(700, 500);
            root.Measure(size);
            root.Arrange(new Rect(size));
            root.UpdateLayout();
        }
    }

    private static void Check(bool ok, string what)
    {
        if (!ok) throw new InvalidOperationException(L.Locale + ": " + what);
    }

    private sealed class EmptyReports : IReportsRuntime
    {
        public IReadOnlyList<AgentReport> LoadReports() => Array.Empty<AgentReport>();
        public void DeleteReport(string id) { }
        public ReportImportOutcome ImportReport(string path) => new ReportImportOutcome { Error = ReportShareError.ReadFailed };
        public ReportShareError ExportReport(AgentReport report, string sharedBy, string note, string path) => ReportShareError.None;
        public string ShareFileName(AgentReport report) => "2026-12-15_report.bwreport";
        public string ImportedReportPath(string reportId) => null;
        public string SharedBy => "";
        public void RememberSharedBy(string name) { }
        public event EventHandler ReportsChanged { add { } remove { } }
        public ActiveDocumentIdentity ActiveDocument => null;
        public bool IsDocumentOpen(ReportDocument document) => false;
        public event EventHandler ActiveDocumentChanged { add { } remove { } }
        public bool Post(Action action) { action(); return true; }
        public bool CopyText(string text) => true;
        public DateTime Now => DateTime.Now;
        public TimeZoneInfo LocalTimeZone => TimeZoneInfo.Local;
        public ReportHostStatus HostStatus { get; } = new ReportHostStatus(1234, false, null);
        public event EventHandler HostStatusChanged { add { } remove { } }
    }

    private sealed class NoNavigation : INavigationService
    {
        public void Navigate(ReportNavigationRequest request) { }
        public event EventHandler<ReportNavigationRequest> Started { add { } remove { } }
        public event EventHandler<ReportNavigationResult> Completed { add { } remove { } }
    }
}
