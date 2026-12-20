using System;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using Bimwright.Dwg.Plugin.Localization;
using Bimwright.Dwg.Plugin.Presentation.Toast;
using Bimwright.Dwg.Plugin.Views.Toast;

internal static class ToastCardStateChecks
{
    private const string ReportId = "0123456789abcdef0123456789abcdef";

    internal static void Run()
    {
        CheckProjectionAndCommands();
        CheckStatusTextProvider();
        CheckBoundWindow();
        try
        {
            foreach (var locale in LocaleResolver.SupportedLocales) CheckLocalizedCard(locale);
        }
        finally { L.Initialize("en"); }
        Console.WriteLine("PASS: toast card projection, privacy, identity, commands, status text, bindings, close cleanup and labels in every locale");
    }

    private static void CheckProjectionAndCommands()
    {
        var calls = 0; long dismissed = 0; string opened = null;
        var aggregator = new ActivityAggregator(now: () => TimeSpan.Zero);
        aggregator.RecordResult("Read View", "password=private C:\\Users\\fixture\\plan.dwg", true, null, true);
        var snapshot = aggregator.TakeRender().Card;
        var vm = new ToastCardViewModel(snapshot, "dwg-mcp 2027", id => dismissed = id, id => opened = id);
        vm.PropertyChanged += (s, e) => calls++;
        Expect(vm.Succeeded == 1 && vm.Failed == 0 && vm.Title == "Read View" && vm.ShowCounters && vm.ThumbnailPath == null, "initial activity projection");
        Expect(!vm.RecentEntries[0].Body.Contains("private") && !vm.ToolTip.Contains("plan.dwg"), "recent activity retains redaction");
        aggregator.RecordResult("Edit View", "Failed", false, null, true);
        vm.Apply(aggregator.TakeRender().Card);
        Expect(calls == 1 && vm.Succeeded == 1 && vm.Failed == 1 && vm.HasFailure && vm.RecentEntries.Count == 2, "coherent failure and counter update");
        var card = vm.CardId;
        vm.Apply(new ActivitySnapshot(card + 1, false, 90, 0, 0, "wrong card", "", true, false));
        Expect(calls == 1 && vm.Title == "Edit View", "old slot cannot accept replacement identity");
        vm.OpenReport(ReportId); vm.DismissCommand.Execute(null);
        Expect(opened == ReportId && dismissed == card, "dismiss keeps card attribution and a report opens by its own id");
        vm.Dispose(); vm.Dispose(); vm.Apply(snapshot); vm.RefreshLocalization();
        opened = null; dismissed = 0; vm.OpenReport(ReportId); vm.DismissCommand.Execute(null);
        Expect(calls == 1 && opened == null && dismissed == 0 && !vm.CanOpenReport && !vm.DismissCommand.CanExecute(null),
            "disposed card rejects callbacks and late snapshots");
    }

    private static void CheckStatusTextProvider()
    {
        var translated = "connected";
        var fail = false;
        var resolutions = 0;
        var status = new ActivitySnapshot(91, true, 0, 0, 0, "captured", "fallback", true, false,
            () => { resolutions++; if (fail) throw new Exception("fixture localization"); return new ActivityStatusText(translated, "body " + translated); });
        using (var state = new ToastCardViewModel(status, "dwg-mcp 2022", null, null))
        {
            Expect(state.IsStatus && !state.ShowCounters && state.Title == "connected" && resolutions == 1, "status resolves once on creation");
            translated = "translated"; state.RefreshLocalization();
            Expect(state.Title == translated && state.Body == "body translated" && state.CardId == 91, "localization does not replace card");
            fail = true; state.RefreshLocalization();
            Expect(state.Title == "captured" && state.Body == "fallback", "failed resolver preserves captured fallback");
        }
    }

    private static void CheckBoundWindow()
    {
        var aggregator = new ActivityAggregator(now: () => TimeSpan.Zero);
        aggregator.RecordResult("Read View", "Done", true, null, true);
        var snapshot = aggregator.TakeRender().Card;
        using (var bindings = new WpfBindingErrors())
        {
            var closed = 0; string opened = null;
            var window = new McpToastWindow(snapshot, (w, id) => closed++, null, id => opened = id, null, null, motionEnabled: () => false);
            var bound = (ToastCardViewModel)window.DataContext;
            try
            {
                window.Show(); window.PlayEnterAnimation(); Pump();
                var tool = Field<TextBlock>(window, "_toolText");
                Expect(tool.Text == bound.Title, "real card text is bound to presentation");
                aggregator.RecordResult("Latest View", "Done", true, null, true);
                window.Update(aggregator.TakeRender().Card); Pump();
                Expect(ReferenceEquals(bound, window.DataContext) && tool.Text == "Latest View" && window.Opacity == 1, "same card updates without replaying enter");
            }
            finally { window.CloseImmediate(); Pump(); }
            window.Update(snapshot); window.RefreshLocalization(); bound.OpenReport(ReportId);
            Expect(closed == 1 && window.DataContext == null && opened == null && !bound.CanOpenReport, "close clears bindings and deactivates commands");
            bindings.AssertClean();
        }
    }

    /// <summary>The catalog is read once at startup, so each locale gets its own card.</summary>
    private static void CheckLocalizedCard(string locale)
    {
        L.Initialize(locale);
        var activity = new McpToastWindow(new ActivitySnapshot(1, false, 3, 2, 1, "List Layers", "Done", true, true),
            null, null, null, null, null, motionEnabled: () => false);
        try
        {
            activity.Show(); Pump();
            string Label(string field) => Field<TextBlock>(activity, field).Text;
            string success = L.T("toast.activity.success"), failed = L.T("toast.activity.failed"),
                capture = L.T("toast.activity.capture"), report = L.T("toast.activity.report");
            Expect(Label("_successLabel") == success && Label("_failedLabel") == failed
                && Label("_captureLabel") == capture && Label("_reportLabel") == report, locale + ": counter labels");
            Expect((string)Field<Border>(activity, "_thumbnailHost").ToolTip == L.T("toast.activity.open_image"), locale + ": open image label");
            Expect((string)Field<Grid[]>(activity, "_dockCells")[0].ToolTip == L.T("toast.activity.filter"), locale + ": filter hint");
            Expect(AutomationProperties.GetName(Field<DependencyObject>(activity, "_counterRow"))
                == $"3 {success}, 2 {failed}, 1 {capture}, 0 {report}", locale + ": accessible counters");
        }
        finally { activity.CloseImmediate(); }

        ActivityStatusText Connected() => new ActivityStatusText(L.T("toast.connected.title"), L.T("toast.connected.summary"));
        var status = new McpToastWindow(new ActivitySnapshot(2, true, 0, 0, 0, "captured", "fallback", true, false, Connected),
            null, null, null, null, null, motionEnabled: () => false);
        try
        {
            status.Show(); Pump();
            Expect(Field<TextBlock>(status, "_toolText").Text == L.T("toast.connected.title")
                && Field<TextBlock>(status, "_bodyText").Text == L.T("toast.connected.summary")
                && Field<TextBlock>(status, "_bodyText").Visibility == Visibility.Visible
                && Field<FrameworkElement>(status, "_counterRow").Visibility == Visibility.Collapsed, locale + ": status card text");
        }
        finally { status.CloseImmediate(); }
    }

    private static T Field<T>(object source, string name) =>
        (T)source.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).GetValue(source);
    private static void Pump() => Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
    private static void Expect(bool condition, string message) { if (!condition) throw new Exception(message); }
}
