using System;
using System.Runtime.InteropServices;
using Bimwright.Dwg.Plugin.Localization;
using Newtonsoft.Json.Linq;

namespace Bimwright.Dwg.Plugin.Views.Toast
{
    /// <summary>
    /// Adapts finished tool calls to the activity state machine. The notifier never
    /// constructs a window. ActivityAggregator is the source of truth for the card.
    /// </summary>
    public sealed class McpToastNotifier
    {
        private readonly McpToastHost _host;
        private readonly ActivityAggregator _activity;
        private readonly Func<bool> _isEnabled;
        private readonly DailyReadyNotice _ready;
        private IntPtr _ownerHwnd;

        public McpToastNotifier(McpToastHost host, Func<bool> isEnabled) : this(host, isEnabled, null)
        {
        }

        /// <param name="ready">Which day the ready card was shown; null keeps it in the user's profile.</param>
        internal McpToastNotifier(McpToastHost host, Func<bool> isEnabled, DailyReadyNotice ready)
        {
            _ready = ready ?? new DailyReadyNotice();
            _host = host ?? throw new ArgumentNullException(nameof(host));
            _activity = host.Aggregator;
            if (isEnabled == null) throw new ArgumentNullException(nameof(isEnabled));
            // "Pause for today" silences every card, errors included, until local midnight.
            _isEnabled = () => isEnabled() && !ToastSnooze.IsActive();
            _host.SetFrameUsableProvider(IsOwnerFrameUsable);
            _host.SetPauseHandlers(ToastSnooze.IsActive, SetPausedFromCard);
        }

        public void SetOwnerHandle(IntPtr hwnd)
        {
            _ownerHwnd = hwnd;
            _host.SetOwnerHandle(hwnd);
        }

        public ToastPositionOptions Position => _host.Position;
        public bool SetPosition(ToastPositionOptions value) => _host.SetPosition(value);

        /// <summary>Raised on the toast thread after a drag release was saved; the argument is the save result.</summary>
        public event Action<bool> PositionSaved
        {
            add { _host.PositionSaved += value; }
            remove { _host.PositionSaved -= value; }
        }

        public bool ShowBranding => _host.ShowBranding;
        public ActivityHistory History => _host.History;

        /// <summary>
        /// Only a report row in the expanded card opens a report: <paramref name="handler"/> receives its report id.
        /// History stays on MCPHISTORY and Settings; the card body opens nothing. Runs on the toast thread.
        /// </summary>
        public void SetReportOpenHandler(Action<string> handler) => _host.SetReportOpenHandler(handler);

        /// <summary>The footer gear of the expanded card: the host opens Settings on its Toast tab. Runs on the toast thread.</summary>
        public void SetSettingsOpenHandler(Action handler) => _host.SetSettingsOpenHandler(handler);

        public void SetShowBranding(bool show) => _host.SetShowBranding(show);

        /// <summary>Current frosted glass background opacity percentage (50-100, step 2).</summary>
        public int GlassOpacity => _host.GlassOpacity;

        /// <summary>
        /// Applies <paramref name="opacityPercent"/> immediately. When <paramref name="showPreview"/> is true,
        /// either updates an already-visible card in place (re-arming its timer) or opens a short preview toast
        /// so the user can judge the translucency live over AutoCAD while adjusting the Settings slider.
        /// </summary>
        public void SetGlassOpacity(int opacityPercent, bool showPreview = false)
        {
            var normalized = PreferenceValues.ToastOpacityPercent(opacityPercent);
            _host.SetGlassOpacity(normalized);
            if (!showPreview)
                return;

            Func<ActivityStatusText> localize = () => new ActivityStatusText(
                StatusText("settings.toast.opacity", "Glass opacity"),
                _host.GlassOpacity + "%");

            if (_activity.IsShowingStatus)
            {
                var copy = localize();
                if (_activity.UpdateVisibleStatus(copy.Title, copy.Body, 4, localize))
                    _host.Post(manager => manager.Render());
                return;
            }
            if (_activity.HasVisibleCard)
            {
                _activity.RearmVisible();
                return;
            }
            var initial = localize();
            ShowStatus(initial.Title, initial.Body, 4, allowWhenDisabled: true, statusTextProvider: localize);
        }

        /// <summary>Current toast glass theme preference ("light" or "dark").</summary>
        public string ToastTheme => _host.ToastTheme;

        /// <summary>
        /// Applies <paramref name="theme"/> immediately. When <paramref name="showPreview"/> is true,
        /// updates an open card in place or opens a short preview capsule so the user sees Dark Smoked vs
        /// Sculpted Light directly over AutoCAD.
        /// </summary>
        public void SetToastTheme(string theme, bool showPreview = false)
        {
            var normalized = PreferenceValues.ToastTheme(theme);
            _host.SetToastTheme(normalized);
            if (!showPreview)
                return;

            Func<ActivityStatusText> localize = () => new ActivityStatusText(
                StatusText("settings.toast.theme", "Appearance"),
                ToastThemeLabel(_host.ToastTheme));

            if (_activity.IsShowingStatus)
            {
                var copy = localize();
                if (_activity.UpdateVisibleStatus(copy.Title, copy.Body, 4, localize))
                    _host.Post(manager => manager.Render());
                return;
            }
            if (_activity.HasVisibleCard)
            {
                _activity.RearmVisible();
                return;
            }
            var initial = localize();
            ShowStatus(initial.Title, initial.Body, 4, allowWhenDisabled: true, statusTextProvider: localize);
        }

        private static string ToastThemeLabel(string theme)
        {
            return PreferenceValues.ResolveToastDark(theme)
                ? StatusText("settings.toast.theme.dark", "Dark")
                : StatusText("settings.toast.theme.light", "Light");
        }

        public void SetIdleSeconds(int seconds) => _host.SetIdleSeconds(seconds);

        /// <summary>Card title, for example "AutoCAD 2024". Applies to the next card.</summary>
        public void SetInstanceInfo(string info) => _host.SetInstanceIdentity(info);

        /// <summary>
        /// Agent of the MCP call about to run, from the gateway's clientInfo.name ("claude-code" -> "Claude").
        /// A gateway that sends no name clears it, so the title never shows a stale agent.
        /// </summary>
        public void SetAgent(string clientName) => _host.SetAgentName(AgentDisplayName.For(clientName));

        /// <summary>
        /// Settings' "Pause for today": saved for every AutoCAD on this machine; the open card closes now.
        /// </summary>
        public bool PauseForToday()
        {
            var saved = ToastSnooze.PauseForToday(out var error);
            if (!saved) PluginLog.Debug("Toast pause could not be saved: " + error);
            if (_activity.Reset())
                _host.Post(manager => manager.Render());
            return saved;
        }

        /// <summary>
        /// The expanded card's Pause / Resume: saved for every AutoCAD on this machine. The open card stays, so a
        /// mis-click can be undone with Resume; while paused, new results do not reach it. Returns the resulting state.
        /// </summary>
        private bool SetPausedFromCard(bool paused)
        {
            var saved = paused ? ToastSnooze.PauseForToday(out var error) : ToastSnooze.Resume(out error);
            if (!saved) PluginLog.Debug("Toast pause could not be saved: " + error);
            return ToastSnooze.IsActive();
        }

        /// <summary>Ends a pause early (Settings, or MCPTOAST while paused).</summary>
        public bool ResumeFromPause()
        {
            var saved = ToastSnooze.Resume(out var error);
            if (!saved) PluginLog.Debug("Toast resume could not be saved: " + error);
            OnToastEnabledChanged(true, saved);
            return saved;
        }

        public void SetHostDispatcher(System.Windows.Threading.Dispatcher dispatcher) =>
            _host.SetHostDispatcher(dispatcher);

        public void OnCompleted(
            string toolName,
            string resultJson,
            bool success,
            string errorMessage,
            string toolDescription,
            long durationMs = 0,
            JToken parameters = null)
        {
            var vm = ToastContentBuilder.BuildCompleted(
                toolName,
                resultJson,
                success,
                errorMessage,
                toolDescription,
                durationMs);

            // History is session UI state, independent of toast visibility and of
            // persistent call logging. Retain bounded sanitized display copies only.
            _host.History.Record(vm, parameters, resultJson, errorMessage, toolDescription);
            if (!_isEnabled())
                return;

            var imagePath = ToastContentBuilder.IsSafeImagePath(vm.ThumbnailPath) ? vm.ThumbnailPath : null;
            // A report keeps its id for its row; a click on that row (expanded card only) opens it.
            Record(vm.Title, vm.Body, vm.Success, vm.Success && (vm.CommandName == "capture_view_image" || imagePath != null), imagePath, vm.DurationMs,
                ToastReportRoute.ReportIdFrom(toolName, success, resultJson));
        }

        /// <summary>"dwg-mcp is ready" in the first AutoCAD session of the day; see <see cref="DailyReadyNotice"/>.</summary>
        public void ShowReadyOncePerDay(string host, bool mcpRunning)
        {
            if (!_ready.ShouldShow(mcpRunning, IsOwnerFrameUsable(), _isEnabled))
                return;

            Func<ActivityStatusText> localize = () => new ActivityStatusText(L.T("toast.connected.summary"), host);
            var initial = localize();
            ShowStatus(initial.Title, initial.Body, DailyReadyNotice.Seconds, statusTextProvider: localize);
        }

        /// <summary>One-shot connection confirmation. Does not cover an open activity card.</summary>
        public void OnClientConnected(string connectionInfo)
        {
            if (!_isEnabled())
                return;

            Func<ActivityStatusText> localize = () => new ActivityStatusText(
                L.T("toast.connected.title"),
                string.IsNullOrWhiteSpace(connectionInfo)
                    ? L.T("toast.connected.summary")
                    : L.T("toast.connected.summary") + " · " + connectionInfo);
            var initial = localize();
            ShowStatus(initial.Title, initial.Body, 6, statusTextProvider: localize);
        }

        /// <summary>
        /// Shared command/Settings transition. Turning off clears activity first and
        /// then shows exactly one status card.
        /// </summary>
        public void OnToastEnabledChanged(bool enabled, bool persisted = true)
        {
            var resetRequestedRender = _activity.Reset();
            Func<ActivityStatusText> localize = enabled
                ? (Func<ActivityStatusText>)(() => new ActivityStatusText(
                    StatusText("toast.status.enabled", "Toast notifications enabled"),
                    StatusSummary("toast.status.enabled.summary", "New activity will appear here.", persisted)))
                : () => new ActivityStatusText(
                    StatusText("toast.status.disabled", "Toast notifications disabled"),
                    StatusSummary("toast.status.disabled.summary", "New activity is hidden until toast notifications are enabled.", persisted));
            var initial = localize();
            ShowStatus(initial.Title, initial.Body, 3, allowWhenDisabled: true, statusTextProvider: localize);
            if (resetRequestedRender)
                _host.Post(manager => manager.Render());
        }

        public void FlushPendingIfUsable()
        {
            if (_activity.FlushIfUsable(IsOwnerFrameUsable()))
                _host.Post(manager => manager.Render());
        }

        public void DismissAll()
        {
            _host.DismissAll(synchronous: false);
        }

        public void Shutdown()
        {
            _activity.Reset();
            _host.Shutdown();
        }

        private void Record(string title, string body, bool success, bool hasImage, string imagePath, long? durationMs = null,
            string reportId = null)
        {
            if (_activity.RecordResult(title, body, success, hasImage, IsOwnerFrameUsable(), imagePath, durationMs, reportId))
                _host.Post(manager => manager.ScheduleRender());
        }

        private void ShowStatus(string title, string body, int seconds, bool allowWhenDisabled = false,
            Func<ActivityStatusText> statusTextProvider = null)
        {
            if (!allowWhenDisabled && !_isEnabled())
                return;
            if (_activity.ShowStatus(title, body, seconds, statusTextProvider))
                _host.Post(manager => manager.Render());
        }

        private static string StatusText(string key, string fallback)
        {
            var value = L.T(key);
            return string.IsNullOrWhiteSpace(value) || string.Equals(value, key, StringComparison.Ordinal)
                ? fallback
                : value;
        }

        private static string StatusSummary(string key, string fallback, bool persisted)
        {
            var summary = StatusText(key, fallback);
            if (persisted)
                return summary;
            var warning = StatusText(
                "toast.status.saveFailed",
                "Preference could not be saved; this session is still using the new state.");
            return summary + " · " + warning;
        }

        private bool IsOwnerFrameUsable()
        {
            var hwnd = _ownerHwnd;
            if (hwnd == IntPtr.Zero || !IsWindow(hwnd))
                return true;
            return IsWindowVisible(hwnd) && !IsIconic(hwnd) && IsWindowEnabled(hwnd);
        }

        [DllImport("user32.dll")]
        private static extern bool IsWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool IsWindowEnabled(IntPtr hWnd);
    }
}
