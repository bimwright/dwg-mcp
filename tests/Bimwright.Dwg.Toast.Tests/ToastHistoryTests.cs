using System;
using System.Linq;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using Bimwright.Dwg.Plugin;
using Bimwright.Dwg.Plugin.Views;
using Bimwright.Dwg.Plugin.Views.Toast;

internal static class ToastHistoryTests
{
    internal static void Run()
    {
        CheckNotifierWhileToastsAreOff();
        CheckFailureCounterAndNoActivate();
        CheckHistory();
        CheckClickFailure();
    }

    private static void CheckNotifierWhileToastsAreOff()
    {
        var previous = PluginSettings.FilePathOverride;
        var sandbox = Path.Combine(Path.GetTempPath(), "dwg-toast-history-" + Guid.NewGuid().ToString("N"));
        PluginSettings.FilePathOverride = Path.Combine(sandbox, "settings.json");
        var host = new McpToastHost();
        try
        {
            var notifier = new McpToastNotifier(host, () => false);
            notifier.OnCompleted("send_code", "{\"ok\":false,\"error\":\"compile error\"}", true, null, null, 21);
            var entry = host.History.Snapshot().Single();
            if (entry.Success || entry.DurationMs != 21 || entry.Output != ActivityHistoryDetails.CodeOutputOmitted
                || Field<McpToastManager>(host, "_manager") != null || Directory.Exists(sandbox))
                throw new Exception("Toast off must retain compact History without creating a window or persistent files.");
            notifier.DismissAll();
            if (host.History.Snapshot().Length != 1)
                throw new Exception("Dismissing toasts must not clear History.");
        }
        finally { host.Shutdown(); PluginSettings.FilePathOverride = previous; }
        Console.WriteLine("PASS: real notifier records History while toast is off, without windows or new files");
    }

    private static void CheckFailureCounterAndNoActivate()
    {
        var activity = new ActivityAggregator();
        var manager = new McpToastManager(Dispatcher.CurrentDispatcher, activity, motionEnabled: () => false);
        try
        {
            var outcome = ToastContentBuilder.BuildCompleted("send_code", "{\"ok\":false,\"error\":\"compile error\"}", true, null, null);
            activity.RecordResult(outcome.Title, outcome.Body, outcome.Success, false, true);
            manager.Render();
            var window = Field<McpToastWindow>(manager, "_window");
            if (Field<RollingToastNumber>(window, "_failedCount").Value != 1
                || Field<RollingToastNumber>(window, "_successCount").Value != 0
                || window.ShowActivated || window.ShowInTaskbar || !window.Topmost)
                throw new Exception("Script failure must show Failed=1, Success=0 on a non-activating tool window.");
            var style = GetWindowLongPtr(new WindowInteropHelper(window).Handle, -20).ToInt64();
            if ((style & 0x08000000L) == 0 || (style & 0x00000080L) == 0)
                throw new Exception("The real toast HWND must carry WS_EX_NOACTIVATE and WS_EX_TOOLWINDOW.");
        }
        finally { manager.DismissAllImmediate(); manager.Dispose(); }
        Console.WriteLine("PASS: script errors reach Failed and the real HWND does not activate");
    }

    private static void CheckHistory()
    {
        var history = new ActivityHistory();
        history.Record(ToastContentBuilder.BuildCompleted("list_layers", "{\"count\":2}", true, null, null, 10));
        history.Record(ToastContentBuilder.BuildCompleted("create_line", null, false, "compile error", null, 20));
        var window = new HistoryWindow(history, "dwg-mcp 2024");
        try
        {
            window.Show();
            var view = Field<ActivityHistoryView>(window, "_view");
            var grid = Field<DataGrid>(view, "_grid");
            var search = Field<TextBox>(view, "_searchBox");
            var status = Field<ComboBox>(view, "_filterCombo");
            var kind = Field<ComboBox>(view, "_kindCombo");
            if (!window.Title.Contains("dwg-mcp 2024") || grid.Columns.Count != 6 || view.ShownTopLevelCount != 2)
                throw new Exception("History must show the instance identity and 6-column ActivityHistoryView table.");
            grid.SelectedItem = grid.Items.OfType<ActivityHistoryEntry>().First();
            if (!Field<TextBox>(view, "_whatDesc").Text.Contains("compile error")
                || Field<Border>(view, "_inputCard").Visibility != Visibility.Visible
                || Field<Border>(view, "_runCard").Visibility != Visibility.Visible
                || Field<Border>(view, "_outputCard").Visibility != Visibility.Visible)
                throw new Exception("Selecting a failed call must show its 4-card detail layout.");
            search.Text = "compile";
            if (view.ShownTopLevelCount != 1) throw new Exception("History search did not filter summaries.");
            search.Text = "";
            status.SelectedIndex = 1;
            var filteredEntries = grid.Items.OfType<ActivityHistoryEntry>().ToList();
            if (filteredEntries.Count != 1 || !filteredEntries[0].Success)
                throw new Exception("History success filter is incorrect.");
            status.SelectedIndex = 0;
            kind.SelectedIndex = 2;
            filteredEntries = grid.Items.OfType<ActivityHistoryEntry>().ToList();
            if (filteredEntries.Count != 1 || filteredEntries[0].Kind != ToolActivityKind.Write)
                throw new Exception("History write filter is incorrect.");
            kind.SelectedIndex = 0;
            history.Record(ToastContentBuilder.BuildCompleted("create_line", null, true, null, null));
            typeof(HistoryWindow).GetMethod("RefreshEntries", BindingFlags.NonPublic | BindingFlags.Instance)
                .Invoke(window, new object[] { false });
            Pump();
            if (view.ShownTopLevelCount != 3) throw new Exception("History did not pick up a new completion.");
            Click(Field<Button>(view, "_newSessionButton"));
            Pump();
            if (view.ShownTopLevelCount != 0 || history.Snapshot().Length != 0
                || Field<Border>(view, "_inputCard").Visibility != Visibility.Collapsed)
                throw new Exception("New session must clear the table and its stale detail.");
        }
        finally { window.Close(); }
        if (Field<DispatcherTimer>(window, "_refresh").IsEnabled)
            throw new Exception("Closed History retained its refresh timer.");
        Console.WriteLine("PASS: History table, live refresh, details, search, status/kind filters and cleanup");
    }

    private static void CheckClickFailure()
    {
        var activity = new ActivityAggregator();
        var manager = new McpToastManager(Dispatcher.CurrentDispatcher, activity,
            motionEnabled: () => false, onOpenReport: _ => throw new InvalidOperationException("Reports cannot open"));
        try
        {
            activity.RecordResult("List Layers", "Done", true, false, true);
            manager.Render();
            var window = Field<McpToastWindow>(manager, "_window");
            typeof(McpToastManager).GetMethod("OnReportClicked", BindingFlags.NonPublic | BindingFlags.Instance)
                .Invoke(manager, new object[] { "0123456789abcdef0123456789abcdef" });
            if (!ReferenceEquals(Field<McpToastWindow>(manager, "_window"), window))
                throw new Exception("A failed Reports open must be contained and keep the toast open.");
        }
        finally { manager.DismissAllImmediate(); manager.Dispose(); }
        Console.WriteLine("PASS: a failed Reports callback is contained and keeps the card");
    }

    private static void Pump()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

    private static void Click(Button button) => typeof(Button)
        .GetMethod("OnClick", BindingFlags.NonPublic | BindingFlags.Instance).Invoke(button, null);

    private static T Field<T>(object owner, string name) => (T)owner.GetType()
        .GetField(name, BindingFlags.NonPublic | BindingFlags.Instance).GetValue(owner);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);
}
