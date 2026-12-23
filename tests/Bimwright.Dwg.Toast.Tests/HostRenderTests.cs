using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using Bimwright.Dwg.Plugin;
using Bimwright.Dwg.Plugin.Localization;
using Bimwright.Dwg.Plugin.Presentation.Toast;
using Bimwright.Dwg.Plugin.Views.Toast;

/// <summary>
/// The real notifier, host and manager together: live tool results are coalesced, every other card change is
/// drawn at once, the card follows AutoCAD's window and work area, and the display subscription works on the toast
/// thread and ends with the manager.
/// </summary>
internal static class HostRenderTests
{
    private const int Results = 50;

    internal static void Run()
    {
        CheckDisplayChangeReachesTheToastThread();
        CheckDisposeReleasesTheManager();
        CheckCardFollowsOwnerAndWorkArea();
        CheckCardNamesTheApp();
        CheckLateDrawFailureIsContained();
        CheckFlushDrawsAtOnce();
        CheckLiveResults(dedicatedThread: false);
        // Last in the process: ending the toast's own thread also ends the AppDomain's only WPF Application, and no
        // window created after that becomes visible.
        CheckLiveResults(dedicatedThread: true);
    }

    /// <summary>LW-08, on AutoCAD's dispatcher and on the fallback toast thread.</summary>
    private static void CheckLiveResults(bool dedicatedThread)
    {
        var mode = dedicatedThread ? "own thread" : "host dispatcher";
        var previousPath = PluginSettings.FilePathOverride;
        var sandbox = Path.Combine(Path.GetTempPath(), "dwg-toast-host-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(sandbox);
        PluginSettings.FilePathOverride = Path.Combine(sandbox, "settings.json");
        var host = new McpToastHost();
        if (!dedicatedThread) host.SetHostDispatcher(Dispatcher.CurrentDispatcher);
        try
        {
            var notifier = new McpToastNotifier(host, () => true);

            // No status change waits for the burst interval, whether it opens a card or updates the open one.
            notifier.OnClientConnected("first");
            Drain(host);
            JustDrawn(host);
            notifier.OnClientConnected("second");
            Drain(host);
            var status = Read(host, window => Card(window));
            Expect(status != null && status.IsStatus && status.Title == L.T("toast.connected.title") && status.Body.EndsWith("second"),
                mode + ": a new status card must be drawn at once");
            JustDrawn(host);
            notifier.SetGlassOpacity(76, showPreview: true);
            Drain(host);
            Expect(status.Title == L.T("settings.toast.opacity") && status.Body == "76%",
                mode + ": the opacity preview must be drawn at once");
            JustDrawn(host);
            notifier.SetToastTheme("dark", showPreview: true);
            Drain(host);
            Expect(status.Title == L.T("settings.toast.theme") && status.Body == L.T("settings.toast.theme.dark"),
                mode + ": the appearance preview must be drawn at once");
            Expect(Field<bool>(host, "_usesDedicatedThread") == dedicatedThread, mode + ": the host chose another thread");

            // The first live result opens the activity card.
            Complete(notifier, "list_layers", true);
            WaitUntil(host, () => Read(host, window => window != null && !Card(window).IsStatus), mode + ": the activity card never opened");
            var card = Read(host, window => Card(window));
            Wait(host, 120);

            // Each result is drained on its own, so only the manager can merge the repaints.
            var repaints = 0;
            card.PropertyChanged += (_, __) => Interlocked.Increment(ref repaints);
            var clock = Stopwatch.StartNew();
            for (var i = 2; i <= Results; i++)
            {
                Complete(notifier, i == Results ? "save_drawing" : "list_layers", i % 10 != 0);
                Drain(host);
            }
            WaitUntil(host, () => card.Succeeded + card.Failed == Results, mode + ": the last result never reached the card");
            // One repaint per 60 ms, plus the first and the last one; 50 ms leaves room for timer rounding.
            var allowed = 2 + (int)(clock.ElapsedMilliseconds / 50);
            Expect(repaints <= allowed, $"{mode}: {Results - 1} results repainted {repaints} times in {clock.ElapsedMilliseconds} ms, expected at most {allowed}");
            Expect(card.Succeeded == 45 && card.Failed == 5 && card.RecentEntries.Count == Results
                && card.Title == ToolNameFormatter.Format("save_drawing") && !card.LatestSuccess,
                $"{mode}: the burst lost its final state ({card.Succeeded}/{card.Failed}, {card.RecentEntries.Count} rows, '{card.Title}')");

            // Turning toasts off, and pausing them, is drawn at once even when a result was drawn a moment ago.
            Wait(host, 120);
            Complete(notifier, "list_layers", true);
            Drain(host);
            JustDrawn(host);
            notifier.OnToastEnabledChanged(false);
            Drain(host);
            var off = Read(host, window => Card(window));
            Expect(off != null && off.IsStatus && off.Title == L.T("toast.status.disabled"),
                mode + ": turning toasts off must replace the activity card at once");
            Wait(host, 120);
            Complete(notifier, "list_layers", true);
            Drain(host);
            Expect(Read(host, window => window != null && !Card(window).IsStatus), mode + ": the result before the pause was not drawn");
            JustDrawn(host);
            notifier.PauseForToday();
            Drain(host);
            Expect(Read(host, window => window == null), mode + ": pausing must close the card at once");
            notifier.ResumeFromPause();

            // Posted work keeps its order, so a dismiss posted after live results wins over them.
            var order = new List<int>();
            for (var i = 0; i < 20; i++)
            {
                var n = i;
                host.Post((McpToastManager _) => order.Add(n));
            }
            for (var i = 0; i < 3; i++) Complete(notifier, "list_layers", true);
            notifier.DismissAll();
            Drain(host);
            Expect(order.SequenceEqual(Enumerable.Range(0, 20)), mode + ": posted work ran out of order");
            ExpectNoCard(host, mode + ": dismiss");

            // The same with a repaint still waiting for the burst interval.
            Complete(notifier, "list_layers", true);
            Drain(host);
            Expect(Read(host, window => window != null), mode + ": a result after a dismiss must open a card");
            Complete(notifier, "list_layers", true);
            Drain(host);
            notifier.DismissAll();
            Drain(host);
            ExpectNoCard(host, mode + ": dismiss during a burst");

            // Shutdown overtakes the queued renders and does not wait for them.
            Complete(notifier, "list_layers", true);
            Drain(host);
            Complete(notifier, "list_layers", true);
            clock.Restart();
            notifier.Shutdown();
            Expect(clock.ElapsedMilliseconds < 1500, $"{mode}: shutdown took {clock.ElapsedMilliseconds} ms");
            var manager = Field<McpToastManager>(host, "_manager");
            if (dedicatedThread)
                Expect(!Field<Thread>(host, "_thread").IsAlive, mode + ": shutdown left the toast thread running");
            else
                Wait(host, 150);
            Expect(Field<McpToastWindow>(manager, "_window") == null, mode + ": a queued render reopened the card after shutdown");
        }
        finally
        {
            host.Shutdown();
            PluginSettings.FilePathOverride = previousPath;
            Directory.Delete(sandbox, recursive: true);
        }
        Console.WriteLine("PASS: LW-08 live results through the notifier are coalesced; status, reset, dismiss and shutdown act at once (" + mode + ")");
    }

    /// <summary>LW-08: results held back while a modal dialog covers AutoCAD are drawn at once when it closes.</summary>
    private static void CheckFlushDrawsAtOnce()
    {
        var previousPath = PluginSettings.FilePathOverride;
        var sandbox = Path.Combine(Path.GetTempPath(), "dwg-toast-flush-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(sandbox);
        PluginSettings.FilePathOverride = Path.Combine(sandbox, "settings.json");
        var host = new McpToastHost();
        host.SetHostDispatcher(Dispatcher.CurrentDispatcher);
        var owner = OwnerWindow();
        McpToastWindow card = null;
        try
        {
            var notifier = new McpToastNotifier(host, () => true);
            var handle = new WindowInteropHelper(owner).Handle;
            notifier.SetOwnerHandle(handle);

            EnableWindow(handle, false); // as a modal dialog does
            Complete(notifier, "list_layers", true);
            Drain(host);
            Expect(Read(host, window => window == null), "a result opened a card over a modal dialog");
            EnableWindow(handle, true);
            notifier.FlushPendingIfUsable();
            Drain(host);
            card = Read(host, window => window);
            Expect(card != null && Card(card).Succeeded == 1, "the held result must open its card at once");

            // Only a drag keeps the card open while its results are held back, so only then could a flush wait.
            card.BeginHeaderDrag(new Point(100, 100));
            EnableWindow(handle, false);
            Complete(notifier, "list_layers", true);
            Wait(host, 250);
            Expect(card.IsDragging && Card(card).Succeeded == 1, "a result must be held back while the card is dragged over a modal dialog");
            EnableWindow(handle, true);
            JustDrawn(host);
            notifier.FlushPendingIfUsable();
            Drain(host);
            Expect(Card(card).Succeeded == 2, "a flush during a drag must be drawn at once");
        }
        finally
        {
            card?.CancelHeaderDrag();
            host.Shutdown();
            owner.Close();
            PluginSettings.FilePathOverride = previousPath;
            Directory.Delete(sandbox, recursive: true);
        }
        Console.WriteLine("PASS: LW-08 held results are drawn at once when the dialog closes, also during a drag");
    }

    /// <summary>TF-01: the card names the app and the agent of the latest call, also before the host knows its year.</summary>
    private static void CheckCardNamesTheApp()
    {
        WithHost(host =>
        {
            var notifier = new McpToastNotifier(host, () => true);
            string Title()
            {
                Complete(notifier, "list_layers", true);
                Wait(host, 120);
                return Program.PlainText(Field<TextBlock>(Read(host, window => window), "_titleText"));
            }
            notifier.SetAgent("claude-code");
            Expect(Title() == "AutoCAD · Claude", "without a year the card must still name the app and agent: " + Title());
            notifier.SetInstanceInfo("AutoCAD 2027");
            Expect(Title() == "AutoCAD 2027 · Claude", "the card must name the app, year and agent: " + Title());
            notifier.SetAgent(null);
            Expect(Title() == "AutoCAD 2027", "a gateway that names no agent must clear the last one: " + Title());
        });
        Console.WriteLine("PASS: TF-01 the card names the app, its year and the agent of the latest call");
    }

    /// <summary>The last redraw of a burst runs from a timer: a failure there is logged and never reaches AutoCAD's dispatcher.</summary>
    private static void CheckLateDrawFailureIsContained() => WithHost(host =>
    {
        var activity = host.Aggregator;
        var marker = "fixture draw failure " + Guid.NewGuid().ToString("N");
        var fail = false;
        var failures = 0;
        Exception escaped = null;
        host.EnsureStarted();
        var manager = Field<McpToastManager>(host, "_manager");
        SetField(manager, "_instanceIdentity", new Func<string>(() =>
        {
            if (!fail) return null;
            failures++;
            throw new InvalidOperationException(marker);
        }));
        void Add(string title)
        {
            if (activity.RecordResult(title, "Done", true, null, true)) manager.ScheduleRender();
        }
        DispatcherUnhandledExceptionEventHandler onUnhandled = (_, e) => { escaped = e.Exception; e.Handled = true; };
        Dispatcher.CurrentDispatcher.UnhandledException += onUnhandled;
        try
        {
            Add("List Layers");
            JustDrawn(manager);
            Add("List Blocks");
            fail = true;
            WaitUntil(Pump, () => failures > 0, "the last redraw of a burst never ran");
            Expect(escaped == null, "a failed redraw reached the dispatcher: " + escaped?.Message);
            fail = false;
            Add("Save Drawing");
            WaitUntil(Pump, () => Card(Field<McpToastWindow>(manager, "_window"))?.Title == "Save Drawing",
                "the card stopped drawing after a failed redraw");
            DiagnosticLog.Flush(5000);
            var log = Path.Combine(DiagnosticLog.LocalAppDataOverride, "Bimwright", "dwg-mcp", "dwg-mcp.log");
            Expect(File.ReadAllText(log).Contains(marker), "a failed redraw was not logged");
        }
        finally
        {
            fail = false;
            Dispatcher.CurrentDispatcher.UnhandledException -= onUnhandled;
        }
        Console.WriteLine("PASS: a failed redraw at the end of a burst is logged, does not reach the dispatcher and the next result draws");
    });

    /// <summary>LW-11: the card follows the owner window, and a work area that changes without a display event.</summary>
    private static void CheckCardFollowsOwnerAndWorkArea()
    {
        var owner = OwnerWindow();
        var activity = new ActivityAggregator(() => 60);
        var manager = new McpToastManager(Dispatcher.CurrentDispatcher, activity, motionEnabled: () => false,
            cursorPosition: () => new Point(-999, -999));
        try
        {
            var handle = new WindowInteropHelper(owner).Handle;
            manager.SetOwnerHandle(handle);
            if (activity.RecordResult("List Layers", "Done", true, null, true)) manager.Render();
            var window = Field<McpToastWindow>(manager, "_window");
            Point At() => window.TryGetWindowDeviceRect(out var topLeft, out _) ? topLeft : default(Point);
            Pump(250);

            var before = At();
            GetWindowRect(handle, out var rect);
            SetWindowPos(handle, IntPtr.Zero, rect.Left + 120, rect.Top + 80, 0, 0, 0x0001 | 0x0004 | 0x0010); // no size, z-order or focus change
            WaitUntil(Pump, () => Math.Abs(At().X - before.X - 120) <= 1 && Math.Abs(At().Y - before.Y - 80) <= 1,
                "the card did not follow its owner window");

            // The state left behind when a bar docked at the left of every monitor is hidden: the card stands beside
            // it and the remembered work areas still leave it out. Windows raises no display event for that.
            const int bar = 400;
            var home = At();
            var monitors = Field<IReadOnlyList<ToastBounds>>(manager, "_cachedMonitorsPx");
            SetField(manager, "_cachedMonitorsPx",
                monitors.Select(m => new ToastBounds(m.Left + bar, m.Top, m.Width - bar, m.Height)).ToArray());
            SetField(manager, "_lastTargetLeftPx", (int)home.X + bar);
            window.SetPositionPixels((int)home.X + bar, (int)home.Y);
            Expect(At().X == home.X + bar, "the fixture could not place the card beside the docked bar");
            WaitUntil(Pump, () => At() == home, "the card stayed in the old work area after it changed without a display event");

            // Reading every monitor on each tick is what the cache avoids.
            monitors = Field<IReadOnlyList<ToastBounds>>(manager, "_cachedMonitorsPx");
            Pump(250);
            Expect(monitors != null && ReferenceEquals(monitors, Field<IReadOnlyList<ToastBounds>>(manager, "_cachedMonitorsPx")),
                "an unchanged work area must keep the cached monitors");
        }
        finally { manager.DismissAllImmediate(); manager.Dispose(); owner.Close(); }
        Console.WriteLine("PASS: LW-11 the card follows its owner window and a work area that changes without a display event");
    }

    /// <summary>LW-10: SystemEvents may call from its own thread; the placement cache is only touched on the toast thread.</summary>
    private static void CheckDisplayChangeReachesTheToastThread()
    {
        var activity = new ActivityAggregator();
        var manager = new McpToastManager(Dispatcher.CurrentDispatcher, activity, motionEnabled: () => false);
        var handler = (EventHandler)Delegate.CreateDelegate(typeof(EventHandler), manager,
            typeof(McpToastManager).GetMethod("OnDisplaySettingsChanged", BindingFlags.Instance | BindingFlags.NonPublic));
        var monitors = typeof(McpToastManager).GetField("_cachedMonitorsPx", BindingFlags.Instance | BindingFlags.NonPublic);
        var placed = typeof(McpToastManager).GetField("_lastPosWindow", BindingFlags.Instance | BindingFlags.NonPublic);
        void Fill()
        {
            monitors.SetValue(manager, new[] { new ToastBounds(0, 0, 100, 100) });
            placed.SetValue(manager, Field<McpToastWindow>(manager, "_window"));
        }
        try
        {
            if (activity.RecordResult("List Layers", "Done", true, null, true)) manager.Render();

            Fill();
            OnOtherThread(() => handler(null, EventArgs.Empty));
            Expect(monitors.GetValue(manager) != null && placed.GetValue(manager) != null,
                "a display change changed the placement cache on the event's thread");
            // Above the manager's own Background timer, which would place the card and fill the cache again.
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Loaded);
            Expect(monitors.GetValue(manager) == null && placed.GetValue(manager) == null,
                "a display change from another thread did not clear the placement cache on the toast thread");

            Fill();
            handler(null, EventArgs.Empty);
            Expect(monitors.GetValue(manager) == null && placed.GetValue(manager) == null,
                "a display change on the toast thread must clear the placement cache at once");
        }
        finally { manager.DismissAllImmediate(); manager.Dispose(); }

        // A toast thread that has already ended: the event is ignored.
        McpToastManager ended = null;
        OnOtherThread(() =>
        {
            ended = new McpToastManager(Dispatcher.CurrentDispatcher, new ActivityAggregator());
            Dispatcher.CurrentDispatcher.InvokeShutdown();
        });
        try
        {
            monitors.SetValue(ended, new[] { new ToastBounds(0, 0, 100, 100) });
            ((EventHandler)Delegate.CreateDelegate(typeof(EventHandler), ended, handler.Method))(null, EventArgs.Empty);
            Expect(monitors.GetValue(ended) != null, "a display change after the toast thread ended must be ignored");
        }
        finally { ended.Dispose(); }
        Console.WriteLine("PASS: LW-10 a display change clears the placement cache on the toast thread only");
    }

    /// <summary>LW-10: the event is static, so a manager that stays subscribed lives as long as AutoCAD.</summary>
    private static void CheckDisposeReleasesTheManager()
    {
        var subscribed = NewManager();
        Expect(IsAlive(subscribed), "the manager is not subscribed to display changes");
        DisposeTarget(subscribed);
        Expect(!IsAlive(subscribed), "Dispose left the manager subscribed to display changes");
        Expect(!IsAlive(StoppedHostManager()), "host shutdown left the manager subscribed to display changes");
        Console.WriteLine("PASS: LW-10 dispose and host shutdown end the display subscription");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference NewManager() =>
        new WeakReference(new McpToastManager(Dispatcher.CurrentDispatcher, new ActivityAggregator()));

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void DisposeTarget(WeakReference manager) => ((McpToastManager)manager.Target).Dispose();

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference StoppedHostManager()
    {
        var host = new McpToastHost();
        host.SetHostDispatcher(Dispatcher.CurrentDispatcher);
        host.EnsureStarted();
        var manager = new WeakReference(Field<McpToastManager>(host, "_manager"));
        host.Shutdown();
        return manager;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool IsAlive(WeakReference reference)
    {
        for (var i = 0; i < 3 && reference.IsAlive; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        return reference.IsAlive;
    }

    /// <summary>A real host on this dispatcher whose settings and state live in a temporary folder.</summary>
    internal static void WithHost(Action<McpToastHost> check)
    {
        var previousPath = PluginSettings.FilePathOverride;
        var sandbox = Path.Combine(Path.GetTempPath(), "dwg-toast-host-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(sandbox);
        PluginSettings.FilePathOverride = Path.Combine(sandbox, "settings.json");
        var host = new McpToastHost();
        host.SetHostDispatcher(Dispatcher.CurrentDispatcher);
        try { check(host); }
        finally
        {
            host.Shutdown();
            PluginSettings.FilePathOverride = previousPath;
            Directory.Delete(sandbox, recursive: true);
        }
    }

    private static void Complete(McpToastNotifier notifier, string tool, bool success) =>
        notifier.OnCompleted(tool, success ? "{\"count\":3}" : null, success, success ? null : "fixture failure", null, 5);

    private static ToastCardViewModel Card(McpToastWindow window) => (ToastCardViewModel)window?.DataContext;

    private static void ExpectNoCard(McpToastHost host, string what)
    {
        Expect(Read(host, window => window == null), what + " left the card open");
        Wait(host, 150);
        Expect(Read(host, window => window == null), what + ": a late repaint reopened the card");
    }

    /// <summary>Runs everything already posted to the toast dispatcher (the host posts at Background).</summary>
    private static void Drain(McpToastHost host) => Read(host, _ => true);

    private static T Read<T>(McpToastHost host, Func<McpToastWindow, T> read) =>
        Field<Dispatcher>(host, "_dispatcher").Invoke(
            () => read(Field<McpToastWindow>(Field<McpToastManager>(host, "_manager"), "_window")), DispatcherPriority.ContextIdle);

    /// <summary>
    /// Tells the manager it drew a moment ago, however slow this machine is: a change that went through the burst path
    /// would now wait for the timer instead of being drawn by the next drain.
    /// </summary>
    private static void JustDrawn(McpToastHost host) => JustDrawn(Field<McpToastManager>(host, "_manager"));

    private static void JustDrawn(McpToastManager manager) =>
        SetField(manager, "_lastRenderTimestamp", Stopwatch.GetTimestamp() + Stopwatch.Frequency);

    private static void WaitUntil(McpToastHost host, Func<bool> condition, string failure) =>
        WaitUntil(milliseconds => Wait(host, milliseconds), condition, failure);

    private static void WaitUntil(Action<int> wait, Func<bool> condition, string failure)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.ElapsedMilliseconds > 2000) throw new Exception(failure);
            wait(10);
        }
    }

    private static void Wait(McpToastHost host, int milliseconds)
    {
        if (Field<Dispatcher>(host, "_dispatcher").CheckAccess()) Pump(milliseconds);
        else Thread.Sleep(milliseconds);
    }

    private static void Pump(int milliseconds)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(milliseconds) };
        timer.Tick += (_, __) => { timer.Stop(); frame.Continue = false; };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    /// <summary>Stands in for AutoCAD's main window, near the corner of the work area.</summary>
    private static Window OwnerWindow()
    {
        var window = new Window
        {
            WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false, ShowActivated = false,
            Left = SystemParameters.WorkArea.Left + 40, Top = SystemParameters.WorkArea.Top + 40, Width = 500, Height = 300
        };
        window.Show();
        return window;
    }

    private static void OnOtherThread(Action action)
    {
        Exception error = null;
        var thread = new Thread(() => { try { action(); } catch (Exception ex) { error = ex; } });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        if (!thread.Join(5000)) throw new Exception("The helper thread did not finish.");
        if (error != null) throw new Exception("The helper thread failed: " + error.Message, error);
    }

    private static T Field<T>(object owner, string name) =>
        (T)owner.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).GetValue(owner);

    private static void SetField(object owner, string name, object value) =>
        owner.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).SetValue(owner, value);

    private static void Expect(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")] private static extern bool EnableWindow(IntPtr window, bool enable);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr window, out NativeRect rect);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
}
