using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using Bimwright.Dwg.Plugin;
using Bimwright.Dwg.Plugin.Localization;
using Bimwright.Dwg.Plugin.Presentation.Toast;
using Bimwright.Dwg.Plugin.Views.Toast;

/// <summary>
/// The "dwg-mcp is ready" status card: its text fits in every language, and the real notifier and host show it once a
/// day. The day is kept in a temporary folder, never in the user's profile.
/// </summary>
internal static class ReadyCardChecks
{
    internal static void Run()
    {
        CheckTextFitsInEveryLanguage();
        CheckFirstSessionOfTheDay();
        CheckToastsOffOrPaused();
        CheckOtherCards();
    }

    private static void CheckTextFitsInEveryLanguage()
    {
        var before = L.Locale;
        try
        {
            foreach (var language in LocaleResolver.SupportedLocales)
            {
                L.Initialize(language);
                var activity = new ActivityAggregator(() => 30);
                var manager = new McpToastManager(Dispatcher.CurrentDispatcher, activity, motionEnabled: () => false,
                    cursorPosition: () => new Point(-1000, -1000),
                    geometry: () => Tuple.Create(new ToastBounds(100, 100, 1000, 600), new ToastBounds(0, 0, 1200, 800)));
                try
                {
                    activity.ShowStatus(L.T("toast.connected.summary"), "AutoCAD 2026", 60);
                    manager.Render();
                    var window = Field<McpToastWindow>(manager, "_window");
                    Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                    window.UpdateLayout();
                    foreach (var (block, expected) in new[] { (Field<TextBlock>(window, "_toolText"), L.T("toast.connected.summary")), (Field<TextBlock>(window, "_bodyText"), "AutoCAD 2026") })
                    {
                        Expect(block.Text == expected, $"{language}: the card shows '{block.Text}', not '{expected}'.");
                        var full = new TextBlock { Text = block.Text, FontFamily = block.FontFamily, FontSize = block.FontSize, FontWeight = block.FontWeight };
                        full.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                        Expect(block.IsVisible && block.ActualWidth + .5 >= full.DesiredSize.Width,
                            $"{language}: '{block.Text}' is cut off ({block.ActualWidth:0} of {full.DesiredSize.Width:0} DIP).");
                    }
                }
                finally { manager.DismissAllImmediate(); manager.Dispose(); }
            }
        }
        finally { L.Initialize(before); }
        Console.WriteLine($"PASS: RD-06 the ready card fits in all {LocaleResolver.SupportedLocales.Count} languages");
    }

    private static void CheckFirstSessionOfTheDay() => WithDay(day =>
    {
        day.Session((host, notifier) =>
        {
            var owner = new Window { Left = 40, Top = 40, Width = 500, Height = 300, ShowActivated = false, ShowInTaskbar = false };
            owner.Show();
            try
            {
                var handle = new WindowInteropHelper(owner).Handle;
                notifier.SetOwnerHandle(handle);
                host.SetIdleSeconds(60); // the card has its own time

                Expect(Shown(host, notifier, mcp: false) == null && !day.Saved, "MCP off must not show the card or use up the day.");
                EnableWindow(handle, false); // as a modal dialog does
                Expect(Shown(host, notifier) == null && !day.Saved, "The card must wait while a dialog blocks AutoCAD.");
                EnableWindow(handle, true);
                owner.WindowState = WindowState.Minimized;
                Expect(Shown(host, notifier) == null && !day.Saved, "The card must wait while AutoCAD is minimized.");
                owner.WindowState = WindowState.Normal;

                var card = Shown(host, notifier);
                Expect(card != null && card.IsStatus && card.Title == "dwg-mcp is ready" && card.Body == "AutoCAD 2027",
                    $"The ready card must name the gateway and the AutoCAD year: '{card?.Title}' / '{card?.Body}'.");
                Expect(day.Saved, "Showing the card must save the day.");
                Expect(Field<TimeSpan>(host.Aggregator, "_idleTime") == TimeSpan.FromSeconds(20), "The ready card must close after 20 seconds.");

                notifier.DismissAll();
                Expect(Shown(host, notifier) == null, "The card must show once per session.");
            }
            finally { owner.Close(); }
        });
        day.Session((host, notifier) => Expect(Shown(host, notifier) == null, "A second session on the same day must stay silent."));
        day.Now = day.Now.AddDays(1);
        day.Session((host, notifier) => Expect(Shown(host, notifier) != null, "The first session of the next day must show the card."));
        Console.WriteLine("PASS: RD-01..RD-03 the first session of the day shows 'dwg-mcp is ready' for 20 seconds, once MCP runs and AutoCAD's window is usable");
    });

    private static void CheckToastsOffOrPaused()
    {
        foreach (var paused in new[] { false, true })
            WithDay(day =>
            {
                day.Session((host, notifier) =>
                {
                    day.ToastsOn = paused;
                    if (paused) Expect(ToastSnooze.PauseForToday(out var error), "The fixture could not pause toasts: " + error);
                    Expect(Shown(host, notifier) == null && !day.Saved, $"A session with toasts {(paused ? "paused" : "off")} must stay silent and leave the day.");

                    day.ToastsOn = true;
                    if (paused) notifier.ResumeFromPause();
                    else notifier.OnToastEnabledChanged(true);
                    notifier.DismissAll();
                    Expect(Shown(host, notifier) == null && !day.Saved, "Turning toasts on again must not bring up a late ready card.");
                });
                day.Session((host, notifier) => Expect(Shown(host, notifier) != null, "The day must be left for the next session."));
            });
        Console.WriteLine("PASS: RD-04 a session with toasts off or paused stays silent to its end and leaves the day to the next one");
    }

    private static void CheckOtherCards()
    {
        WithDay(day => day.Session((host, notifier) =>
        {
            Expect(Shown(host, notifier) != null, "The ready card did not open.");
            notifier.OnClientConnected("pipe fixture");
            var card = Card(host);
            Expect(card != null && card.IsStatus && card.Title == L.T("toast.connected.title"), "Agent connected must replace the ready card.");
        }));
        WithDay(day => day.Session((host, notifier) =>
        {
            notifier.OnCompleted("list_layers", "{\"count\":3}", true, null, null, 5);
            var card = Shown(host, notifier);
            Expect(card != null && !card.IsStatus && card.Succeeded == 1, "The ready card must never cover an activity card.");
        }));
        Console.WriteLine("PASS: RD-05 'Agent connected' replaces the ready card, and an open activity card stays");
    }

    /// <summary>What AutoCAD's idle handler does, and the card that is open afterwards.</summary>
    private static ToastCardViewModel Shown(McpToastHost host, McpToastNotifier notifier, bool mcp = true)
    {
        for (var tick = 0; tick < 3; tick++) notifier.ShowReadyOncePerDay("AutoCAD 2027", mcp);
        return Card(host);
    }

    private static ToastCardViewModel Card(McpToastHost host)
    {
        // The host posts at Background, so everything it was asked to draw is drawn after this.
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
        var manager = Field<McpToastManager>(host, "_manager");
        return manager == null ? null : (ToastCardViewModel)Field<McpToastWindow>(manager, "_window")?.DataContext;
    }

    /// <summary>One computer: AutoCAD sessions that share the saved day.</summary>
    private sealed class Day
    {
        internal string StatePath;
        internal DateTime Now = new DateTime(2026, 12, 24, 8, 30, 0);
        internal bool ToastsOn = true;
        internal bool Saved => File.Exists(StatePath);

        internal void Session(Action<McpToastHost, McpToastNotifier> check) => HostRenderTests.WithHost(host =>
            check(host, new McpToastNotifier(host, () => ToastsOn, new DailyReadyNotice(StatePath, () => Now))));
    }

    private static void WithDay(Action<Day> check)
    {
        var folder = Path.Combine(Path.GetTempPath(), "dwg-toast-ready-" + Guid.NewGuid().ToString("N"));
        try { check(new Day { StatePath = Path.Combine(folder, "ready-shown.txt") }); }
        finally { if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true); }
    }

    private static T Field<T>(object owner, string name) =>
        (T)owner.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).GetValue(owner);

    private static void Expect(bool condition, string message) { if (!condition) throw new Exception(message); }

    [DllImport("user32.dll")] private static extern bool EnableWindow(IntPtr window, bool enable);
}
