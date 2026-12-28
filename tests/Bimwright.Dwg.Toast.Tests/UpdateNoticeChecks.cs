using System;
using System.Collections.Generic;
using System.IO;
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
using Bimwright.Dwg.Plugin.Views.Update;

/// <summary>The "update available" card and when it may appear. No network, and its state lives in a temporary folder.</summary>
internal static class UpdateNoticeChecks
{
    private static readonly StableRelease Release = StableRelease.FromTag("v99.6.2");

    internal static void Run()
    {
        CheckCompactCard();
        CheckEveryLanguageFits();
        CheckOnlyWhileMcpRuns();
        CheckSettingsSwitch();
        CheckSkipAndClose();
    }

    private static void CheckCompactCard()
    {
        L.Initialize("en");
        var window = new ReleaseNoticeWindow("2.6.1", Release);
        window.Show(); Pump();
        try
        {
            Expect(window.ActualWidth <= 400 && window.ActualHeight <= 240,
                $"the folded card is small, not {window.ActualWidth:0} x {window.ActualHeight:0}");
            var buttons = Find<Button>(window).ToList();
            Expect(buttons.Count == 5 && buttons.Any(b => (string)b.Content == "What's new ↗"),
                "the card has the What's new link, the prompt toggle, Skip, Copy and Close");
            var text = Find<TextBox>(window).Single(); // no list of release notes beside the prompt
            Expect(!text.IsVisible, "the agent prompt starts folded");

            var folded = window.ActualHeight;
            Click(Toggle(window)); Pump();
            Expect(text.IsVisible && window.ActualHeight > folded, "the toggle opens the prompt");
            Expect(text.Text.Replace("\r\n", "\n") == "Please help me update dwg-mcp (the AutoCAD MCP server and plugin by bimwright).\n"
                + "Installed version: v2.6.1\nLatest version: v99.6.2\nRelease page: https://github.com/bimwright/dwg-mcp/releases/tag/v99.6.2",
                "the prompt is these four lines only: " + text.Text);
            Expect(text.ExtentHeight <= text.ViewportHeight + .5, "the open prompt needs no scrolling");
        }
        finally { window.Close(); }
        Console.WriteLine("PASS: UP-01..UP-04 the update card is compact, links to what is new and offers a folded four-line prompt");
    }

    private static void CheckEveryLanguageFits()
    {
        var widest = 0.0;
        try
        {
            foreach (var language in LocaleResolver.SupportedLocales)
            {
                L.Initialize(language);
                var window = new ReleaseNoticeWindow("2.6.1", Release);
                window.Show(); Pump();
                try
                {
                    double right = window.Left + window.ActualWidth, bottom = window.Top + window.ActualHeight;
                    var work = SystemParameters.WorkArea;
                    Expect(right <= work.Right && bottom <= work.Bottom, $"{language}: the card stays on the screen");
                    var folded = window.ActualHeight;
                    for (var i = 0; i < 4; i++) // open and fold twice
                    {
                        CheckButtons(window, language);
                        Click(Toggle(window)); Pump();
                        Expect(window.ActualHeight > folded == (i % 2 == 0), $"{language}: the toggle opens and folds the prompt");
                        Near(window.Left + window.ActualWidth, right, $"{language}: the card keeps its right edge");
                        Near(window.Top + window.ActualHeight, bottom, $"{language}: the card keeps its bottom edge");
                    }
                    widest = Math.Max(widest, window.ActualWidth);
                }
                finally { window.Close(); }
            }
        }
        finally { L.Initialize("en"); }
        Expect(widest <= 480, $"the widest language stays small, not {widest:0} DIP");
        Console.WriteLine($"PASS: UP-04, UP-05 the update card fits in all {LocaleResolver.SupportedLocales.Count} languages (widest {widest:0} DIP) and keeps its corner while the prompt opens and folds");
    }

    /// <summary>No label is cut off and no two buttons overlap.</summary>
    private static void CheckButtons(Window window, string language)
    {
        var root = (FrameworkElement)window.Content;
        var rows = Find<Button>(window).Select(b => (Text: (string)b.Content,
            Box: b.TransformToAncestor(root).TransformBounds(new Rect(b.RenderSize)), Label: Find<ContentPresenter>(b).First(), Wanted: Wanted(b))).ToList();
        foreach (var row in rows)
        {
            Expect(row.Box.Left >= -.5 && row.Box.Right <= root.ActualWidth + .5 && row.Label.ActualWidth >= row.Wanted - .5,
                $"{language}: '{row.Text}' is cut off ({row.Label.ActualWidth:0} of {row.Wanted:0} DIP)");
            foreach (var other in rows.Where(o => o.Text != row.Text))
            {
                var overlap = Rect.Intersect(row.Box, other.Box);
                Expect(overlap.IsEmpty || overlap.Width < .5 || overlap.Height < .5, $"{language}: '{row.Text}' and '{other.Text}' overlap");
            }
        }
    }

    /// <summary>UP-07: while MCP is off, for whatever reason, nothing is asked and nothing is shown.</summary>
    private static void CheckOnlyWhileMcpRuns()
    {
        WithSession(session =>
        {
            session.Notice.SetEnabled(true);
            Expect(session.Checks == 0, "switching the notice on must not ask by itself: MCP may be off");
            session.Idle(false, 5);
            session.Notice.TriggerFromUi(false); // MCPHISTORY and MCPREPORTS
            session.LetTheTimerRun();
            session.Idle(false, 5);
            Expect(session.Checks == 0 && !session.Shown, "MCP off must not check for updates or show the card");

            session.Idle(true, 5);
            Expect(session.Checks == 1 && session.LastInterval == ReleaseNoticeCheck.Interval && !session.Shown, "switching MCP on starts one check");
            session.HostReady = false;
            session.Answer(Release); session.Idle(true, 5);
            Expect(!session.Shown, "the card waits for AutoCAD's main window");
            session.HostReady = true;
            session.Idle(true);
            Expect(session.Shown, "a newer release is shown while MCP runs");
            session.Idle(false, 5);
            Expect(session.Shown, "an open card stays when MCP is switched off");
        });
        WithSession(session =>
        {
            session.Notice.SetEnabled(true);
            session.Idle(true); session.Answer(Release); session.Idle(false, 5);
            Expect(session.Checks == 1 && !session.Shown, "an answer that arrives after MCP was switched off is not shown");
            session.Idle(true);
            Expect(session.Shown, "it is shown when MCP runs again");
        });
        WithSession(session =>
        {
            session.Notice.SetEnabled(true);
            session.Idle(true); session.Answer(null); session.Idle(true, 5);
            Expect(session.Checks == 1, "one answer needs one check");
            session.Notice.TriggerFromUi(false);
            Expect(session.Checks == 1, "opening History with MCP off must not check");
            session.Notice.TriggerFromUi(true);
            Expect(session.Checks == 2 && session.LastInterval == ReleaseNoticeCheck.InteractiveInterval, "opening History with MCP on checks with the short interval");
            session.Answer(null); session.Idle(true, 5);
            session.LetTheTimerRun();
            Expect(session.Checks == 2, "the timer only marks that a check is due");
            session.Idle(true, 5);
            Expect(session.Checks == 3 && session.LastInterval == ReleaseNoticeCheck.Interval, "the due check starts at the next idle moment");
        });
        Console.WriteLine("PASS: UP-07 the update check and its card only run while MCP runs");
    }

    private static void CheckSettingsSwitch()
    {
        Expect(ReleaseNoticeCheck.InteractiveInterval == TimeSpan.FromHours(4), "interactive update check interval is 4 hours");
        WithSession(session =>
        {
            Expect(PluginSettings.SaveReleaseNotifications(false), "the fixture could not save the switch");
            session.Notice.SetEnabled(false);
            session.Idle(true, 5); session.Notice.TriggerFromUi(true); session.LetTheTimerRun(); session.Idle(true, 5);
            Expect(session.Checks == 0, "the switch in Settings turns the check off");

            PluginSettings.SaveReleaseNotifications(true);
            session.Notice.SetEnabled(true); session.Idle(true, 5);
            Expect(session.Checks == 1, "switching it on in Settings checks once");
            PluginSettings.SaveReleaseNotifications(false);
            session.Notice.SetEnabled(false);
            session.Answer(Release); session.Idle(true, 5);
            Expect(session.Checks == 1 && !session.Shown, "an answer that arrives after the switch was turned off is dropped");
        });
        WithSession(session =>
        {
            var prevEnv = Environment.GetEnvironmentVariable(PluginSettings.EnvDisableUpdateCheck);
            var gatewayPath = PluginSettings.GatewayConfigFilePath;
            try
            {
                Environment.SetEnvironmentVariable(PluginSettings.EnvDisableUpdateCheck, "1");
                session.Notice.SetEnabled(true);
                session.Idle(true, 5); session.Notice.TriggerFromUi(true);
                Expect(session.Checks == 0, "BIMWRIGHT_DISABLE_UPDATE_CHECK=1 turns the check off");

                Environment.SetEnvironmentVariable(PluginSettings.EnvDisableUpdateCheck, null);
                File.WriteAllText(gatewayPath, "{\"disableUpdateCheck\": true}");
                session.Notice.SetEnabled(true);
                session.Idle(true, 5); session.Notice.TriggerFromUi(true);
                Expect(session.Checks == 0, "disableUpdateCheck in dwgmcp.config.json turns the check off");

                Environment.SetEnvironmentVariable(PluginSettings.EnvDisableUpdateCheck, "0");
                session.Notice.SetEnabled(true);
                session.Idle(true);
                Expect(session.Checks == 1, "BIMWRIGHT_DISABLE_UPDATE_CHECK=0 overrides disableUpdateCheck in JSON");
            }
            finally
            {
                Environment.SetEnvironmentVariable(PluginSettings.EnvDisableUpdateCheck, prevEnv);
                if (File.Exists(gatewayPath)) File.Delete(gatewayPath);
            }
        });
        Console.WriteLine("PASS: UP-07 Settings, dwgmcp.config.json, and BIMWRIGHT_DISABLE_UPDATE_CHECK turn the update check off");
    }

    /// <summary>UP-06: Skip hides this version for good; Close only closes the card.</summary>
    private static void CheckSkipAndClose()
    {
        WithSession(session =>
        {
            void Offer(StableRelease release)
            {
                session.Restart();
                session.Notice.SetEnabled(true);
                session.Idle(true); session.Answer(release); session.Idle(true, 3);
            }
            Offer(Release);
            Click(session.Button(L.T("settings.close")));
            Expect(!session.Shown, "Close closes the card");
            session.LetTheTimerRun(); session.Idle(true); session.Answer(Release); session.Idle(true, 3);
            Expect(!session.Shown, "a version is offered once per session");
            Offer(Release);
            Expect(session.Shown, "Close must not put the version off for the next session");
            Click(session.Button(L.T("releaseNotice.skip")));
            Expect(!session.Shown, "Skip closes the card");
            Offer(Release);
            Expect(!session.Shown, "a skipped version is not offered again");
            Offer(StableRelease.FromTag("v99.6.3"));
            Expect(session.Shown, "the version after the skipped one is offered");
        });
        Console.WriteLine("PASS: UP-06 Skip hides one version and Close puts nothing off");
    }

    private static void WithSession(Action<Session> check)
    {
        L.Initialize("en");
        var previousPath = PluginSettings.FilePathOverride;
        var previousGatewayPath = PluginSettings.GatewayConfigFilePathOverride;
        var previousEnv = Environment.GetEnvironmentVariable(PluginSettings.EnvDisableUpdateCheck);
        var sandbox = Path.Combine(Path.GetTempPath(), "dwg-update-notice-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(sandbox);
        PluginSettings.FilePathOverride = Path.Combine(sandbox, "settings.json");
        PluginSettings.GatewayConfigFilePathOverride = Path.Combine(sandbox, "dwgmcp.config.json");
        Environment.SetEnvironmentVariable(PluginSettings.EnvDisableUpdateCheck, null);
        var session = new Session();
        try { check(session); }
        finally
        {
            session.Notice.SetEnabled(false);
            PluginSettings.FilePathOverride = previousPath;
            PluginSettings.GatewayConfigFilePathOverride = previousGatewayPath;
            Environment.SetEnvironmentVariable(PluginSettings.EnvDisableUpdateCheck, previousEnv);
            Directory.Delete(sandbox, recursive: true);
        }
    }

    /// <summary>One AutoCAD session with a check that answers when the test says so.</summary>
    private sealed class Session
    {
        private TaskCompletionSource<StableRelease> _answer;
        private Window _card;

        internal Session() => Restart();

        internal void Restart()
        {
            Notice?.SetEnabled(false);
            Notice = new ReleaseNoticeCoordinator(() => HostReady, window => { _card = window; window.Show(); }, (interval, _) =>
            {
                Checks++; LastInterval = interval;
                _answer = new TaskCompletionSource<StableRelease>();
                return _answer.Task;
            });
        }

        internal ReleaseNoticeCoordinator Notice { get; private set; }
        internal bool HostReady { get; set; } = true;
        internal int Checks { get; private set; }
        internal TimeSpan LastInterval { get; private set; }
        internal bool Shown => _card?.IsVisible == true;
        internal void Answer(StableRelease release) => _answer.SetResult(release);
        internal Button Button(string label) => Find<Button>(_card).Single(b => (string)b.Content == label);
        internal void Idle(bool mcpRunning, int times = 1) { for (var i = 0; i < times; i++) { Notice.OnIdle(mcpRunning); Pump(); } }

        /// <summary>The hourly timer, some hours in a moment. It does not run while the notice is switched off.</summary>
        internal void LetTheTimerRun()
        {
            var timer = (DispatcherTimer)typeof(ReleaseNoticeCoordinator).GetField("_timer", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(Notice);
            var ticks = 0;
            EventHandler count = (_, _) => ticks++;
            var interval = timer.Interval;
            timer.Tick += count;
            timer.Interval = TimeSpan.FromMilliseconds(5);
            for (var i = 0; i < 100 && ticks < 3 && timer.IsEnabled; i++) { Thread.Sleep(5); Pump(); }
            timer.Tick -= count;
            timer.Interval = interval;
            Expect(!timer.IsEnabled || ticks >= 3, "the fixture could not run the timer");
        }
    }

    private static Button Toggle(Window window) => Find<Button>(window).Single(b => ((string)b.Content).EndsWith(L.T("releaseNotice.previewPrompt")));

    private static void Near(double actual, double expected, string what) => Expect(Math.Abs(actual - expected) <= 1, $"{what} ({actual:0.0}, not {expected:0.0})");

    private static double Wanted(Button button)
    {
        var label = new TextBlock { Text = (string)button.Content, FontFamily = button.FontFamily, FontSize = button.FontSize, FontWeight = button.FontWeight };
        label.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        return label.DesiredSize.Width;
    }

    private static IEnumerable<T> Find<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match) yield return match;
            foreach (var below in Find<T>(child)) yield return below;
        }
    }

    private static void Click(Button button) => typeof(Button).GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(button, null);
    private static void Pump() => Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
    private static void Expect(bool condition, string message) { if (!condition) throw new Exception(message); }
}
