using System;
using System.Threading;
using System.Windows.Threading;
using Bimwright.Dwg.Plugin;

namespace Bimwright.Dwg.Plugin.Views.Toast
{
    /// <summary>
    /// Runs the activity card on its own STA thread. AutoCAD's UI thread stops for as long as AutoCAD opens or
    /// regenerates a drawing or runs a script, and a card drawn there freezes with it and turns black. For the same
    /// reason the card has no owner window: Windows joins the input queues of an owner and its window, also across threads.
    /// </summary>
    public sealed class McpToastHost
    {
        private readonly object _lock = new object();
        private readonly object _positionSaveLock = new object();
        private int _positionSaveGeneration;
        private Thread _thread;
        private volatile Dispatcher _dispatcher;
        private volatile McpToastManager _manager;
        private IntPtr _ownerHandle;
        private bool _startFailed;
        private volatile bool _shutdownRequested;
        private volatile bool _showBranding;
        private volatile int _glassOpacity;
        private volatile string _toastTheme;
        private volatile ToastPositionOptions _position = PluginSettings.LoadToastPosition();
        public ToastPositionOptions Position => _position;

        /// <summary>Test hook: runs on the toast thread before it can draw. An exception stands for a failed start.</summary>
        internal Action Starting { get; set; }

        /// <summary>Raised on the toast thread after a drag release was saved; the argument is the save result.</summary>
        public event Action<bool> PositionSaved;

        public bool SetPosition(ToastPositionOptions value)
        {
            lock (_positionSaveLock)
            {
                // A pending drag-release save is older than this choice; it must not overwrite it.
                Interlocked.Increment(ref _positionSaveGeneration);
                _position = value;
                PostToManager(manager => manager.ApplyPosition());
                return PluginSettings.SaveToastPosition(value);
            }
        }

        private void SaveDraggedPosition(ToastPositionOptions options)
        {
            _position = options;
            var generation = Interlocked.Increment(ref _positionSaveGeneration);
            // Persist off the WPF dispatcher thread so dropping the card never stalls hover/glass animations.
            System.Threading.Tasks.Task.Run(() =>
            {
                lock (_positionSaveLock)
                {
                    if (generation != Volatile.Read(ref _positionSaveGeneration))
                        return;
                    var saved = PluginSettings.SaveToastPosition(options);
                    if (!saved)
                        PluginLog.Debug("Toast position save failed.");
                    RaisePositionSaved(saved);
                }
            });
        }

        private void RaisePositionSaved(bool saved)
        {
            var handlers = PositionSaved;
            if (handlers == null)
                return;
            var dispatcher = _dispatcher;
            if (dispatcher != null && !dispatcher.HasShutdownStarted && !dispatcher.HasShutdownFinished)
            {
                try
                {
                    if (dispatcher.CheckAccess()) handlers(saved);
                    else dispatcher.BeginInvoke(new Action(() => PositionSaved?.Invoke(saved)));
                    return;
                }
                catch { }
            }
            handlers(saved);
        }

        private volatile int _idleSeconds;
        private Action<string> _openReport = _ => { };
        private volatile Action _openSettings;
        private volatile string _instanceIdentity;
        private volatile string _agentName;
        private volatile Func<bool> _isPaused;
        private volatile Func<bool, bool> _setPaused;
        private Func<bool> _frameUsable = () => true;

        public ActivityAggregator Aggregator { get; }
        public ActivityHistory History { get; } = new ActivityHistory();

        /// <summary>Hover wordmark. Default off; loaded from settings.json at startup.</summary>
        public bool ShowBranding => _showBranding;

        public McpToastHost()
        {
            _idleSeconds = PluginSettings.LoadToastIdleSeconds();
            _showBranding = PluginSettings.LoadShowBranding();
            _glassOpacity = PluginSettings.LoadToastOpacity();
            _toastTheme = PluginSettings.LoadToastTheme();
            Aggregator = new ActivityAggregator(() => _idleSeconds);
        }

        public void SetShowBranding(bool show)
        {
            _showBranding = show;
            PostToManager(manager => manager.ApplyShowBranding());
        }

        public void SetIdleSeconds(int seconds)
        {
            _idleSeconds = PluginSettings.NormalizeToastIdleSeconds(seconds);
        }

        /// <summary>Frosted glass background opacity percentage (50-100, step 2; default 80).</summary>
        public int GlassOpacity => _glassOpacity;

        public void SetGlassOpacity(int opacityPercent)
        {
            _glassOpacity = PreferenceValues.ToastOpacityPercent(opacityPercent);
            PostToManager(manager => manager.ApplyGlassOpacity());
        }

        /// <summary>Toast glass appearance: "light" (default) or "dark".</summary>
        public string ToastTheme => _toastTheme;

        public void SetToastTheme(string theme)
        {
            _toastTheme = PreferenceValues.ToastTheme(theme);
            PostToManager(manager => manager.ApplyDarkTheme());
        }

        private bool ResolveDarkTheme() => PreferenceValues.ResolveToastDark(_toastTheme);

        /// <summary>
        /// Card title naming this instance, such as "AutoCAD 2024". Read when each card is created.
        /// </summary>
        public void SetInstanceIdentity(string identity)
        {
            _instanceIdentity = string.IsNullOrWhiteSpace(identity) ? null : identity;
        }

        /// <summary>
        /// Agent of the latest MCP call ("Claude"), or null when the gateway did not name one. The open card's title
        /// follows it on the next render.
        /// </summary>
        public void SetAgentName(string agent)
        {
            _agentName = string.IsNullOrWhiteSpace(agent) ? null : agent;
        }

        /// <summary>"AutoCAD 2027 · Claude"; null leaves the card's own app-name fallback.</summary>
        private string IdentityTitle()
        {
            var identity = _instanceIdentity;
            var agent = _agentName;
            if (agent == null) return identity;
            return (identity ?? Views.BrandAssets.HostName) + " · " + agent;
        }

        internal void SetPauseHandlers(Func<bool> isPaused, Func<bool, bool> setPaused)
        {
            _isPaused = isPaused;
            _setPaused = setPaused;
        }

        public void SetFrameUsableProvider(Func<bool> provider)
        {
            if (provider != null)
                _frameUsable = provider;
        }

        internal void SetReportOpenHandler(Action<string> handler)
        {
            _openReport = handler ?? (_ => { });
        }

        internal void SetSettingsOpenHandler(Action handler)
        {
            _openSettings = handler;
        }

        /// <summary>AutoCAD's main window: the card follows its place and state, but is not owned by it.</summary>
        public void SetOwnerHandle(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero)
                return;
            _ownerHandle = hwnd;
            PostToManager(manager => manager.SetOwnerHandle(hwnd));
        }

        /// <summary>
        /// Starts the toast thread before the first card. A thread that cannot start turns toasts off for the
        /// session: another try could hold AutoCAD's UI thread again, and drawing there is what freezes the card.
        /// </summary>
        public void EnsureStarted()
        {
            lock (_lock)
            {
                if (_dispatcher != null || _startFailed || _shutdownRequested)
                    return;

                const int starting = 0, running = 1, abandoned = 2;
                var state = starting;
                Dispatcher dispatcher = null;
                McpToastManager manager = null;
                Exception error = null;
                // Not disposed: a thread that starts too late still sets it.
                var ready = new ManualResetEventSlim(false);
                var thread = new Thread(() =>
                {
                    try
                    {
                        dispatcher = Dispatcher.CurrentDispatcher;
                        // An error that leaves this thread would end AutoCAD.
                        dispatcher.UnhandledException += (_, e) =>
                        {
                            PluginLog.Debug("McpToastHost toast thread error: " + e.Exception);
                            e.Handled = true;
                        };
                        Starting?.Invoke();
                        manager = CreateManager(dispatcher);
                    }
                    catch (Exception ex)
                    {
                        error = ex;
                        ready.Set();
                        return;
                    }

                    try
                    {
                        if (Interlocked.CompareExchange(ref state, running, starting) != starting)
                            return;
                        ready.Set();
                        Dispatcher.Run();
                    }
                    finally { manager.Dispose(); }
                })
                {
                    IsBackground = true,
                    Name = "Bimwright.Dwg.Toast"
                };
                thread.SetApartmentState(ApartmentState.STA);
                thread.Start();

                if (!ready.Wait(TimeSpan.FromSeconds(5)) && Interlocked.CompareExchange(ref state, abandoned, starting) == starting)
                    error = new TimeoutException("the toast thread did not start in time");
                if (error != null)
                {
                    _startFailed = true;
                    PluginLog.Debug("McpToastHost: toasts are off for this session: " + error.Message);
                    return;
                }

                _thread = thread;
                _manager = manager;
                _dispatcher = dispatcher;
            }
        }

        internal void Post(Action<McpToastManager> action)
        {
            if (_shutdownRequested || action == null)
                return;

            EnsureStarted();
            PostToManager(action);
        }

        public void Post(Action action)
        {
            if (_shutdownRequested || action == null)
                return;

            EnsureStarted();
            var dispatcher = _dispatcher;
            if (dispatcher == null || dispatcher.HasShutdownStarted)
                return;

            dispatcher.BeginInvoke(action);
        }

        /// <summary>
        /// Dismiss all toasts. Shutdown waits for it, so no topmost window is left behind.
        /// </summary>
        public void DismissAll(bool synchronous = false)
        {
            if (_shutdownRequested && !synchronous)
                return;

            var dispatcher = _dispatcher;
            var manager = _manager;
            if (dispatcher == null || manager == null || dispatcher.HasShutdownStarted)
                return;

            void Run()
            {
                try { manager.DismissAllImmediate(); }
                catch (Exception ex) { PluginLog.Debug("McpToastHost dismiss failed: " + ex); }
            }

            if (synchronous)
            {
                try
                {
                    if (dispatcher.CheckAccess())
                        Run();
                    else
                        dispatcher.Invoke(Run, DispatcherPriority.Send, CancellationToken.None, TimeSpan.FromSeconds(2));
                }
                catch (Exception ex)
                {
                    PluginLog.Debug("McpToastHost sync dismiss failed: " + ex.Message);
                }
                return;
            }

            PostToManager(m => m.DismissAllImmediate());
        }

        /// <summary>Closes the card and ends the toast thread. It holds the caller for at most about four seconds.</summary>
        public void Shutdown()
        {
            lock (_lock)
            {
                if (_shutdownRequested)
                    return;
                _shutdownRequested = true;
            }

            var dispatcher = _dispatcher;
            if (dispatcher == null)
                return;

            DismissAll(synchronous: true);
            try
            {
                // InvokeShutdown would wait for the toast thread without a limit.
                dispatcher.BeginInvokeShutdown(DispatcherPriority.Send);
                if (!_thread.Join(TimeSpan.FromSeconds(2)))
                    PluginLog.Debug("McpToastHost: the toast thread did not end in time");
            }
            catch (Exception ex)
            {
                PluginLog.Debug("McpToastHost shutdown failed: " + ex.Message);
            }
        }

        private McpToastManager CreateManager(Dispatcher dispatcher)
        {
            var manager = new McpToastManager(
                dispatcher,
                Aggregator,
                () => _frameUsable(),
                showBranding: () => _showBranding,
                instanceIdentity: IdentityTitle,
                onOpenReport: id => _openReport(id),
                positionOptions: () => _position,
                positionChanged: SaveDraggedPosition,
                isPaused: () => _isPaused?.Invoke() ?? false,
                setPaused: _setPaused != null ? (Func<bool, bool>)(paused => _setPaused?.Invoke(paused) ?? false) : null,
                glassOpacity: () => _glassOpacity,
                darkTheme: ResolveDarkTheme,
                onOpenSettings: () => _openSettings?.Invoke(),
                log: PluginLog.Debug);
            manager.SetOwnerHandle(_ownerHandle);
            return manager;
        }

        private void PostToManager(Action<McpToastManager> action)
        {
            var dispatcher = _dispatcher;
            var manager = _manager;
            if (dispatcher == null || manager == null || dispatcher.HasShutdownStarted)
                return;

            dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                if (_shutdownRequested)
                    return;
                try
                {
                    action(manager);
                }
                catch (Exception ex)
                {
                    PluginLog.Debug("McpToastHost action failed: " + ex);
                }
            }));
        }
    }
}
