using System;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using Bimwright.Dwg.Plugin;

namespace Bimwright.Dwg.Plugin.Views.Toast
{
    public sealed class McpToastHost
    {
        private readonly object _lock = new object();
        private readonly object _positionSaveLock = new object();
        private int _positionSaveGeneration;
        private Thread _thread;
        private volatile Dispatcher _dispatcher;
        private volatile McpToastManager _manager;
        private volatile Dispatcher _hostDispatcher;
        private IntPtr _ownerHandle;
        private bool _shutdownRequested;
        private bool _usesDedicatedThread;
        private volatile bool _showBranding;
        private volatile int _glassOpacity;
        private volatile string _toastTheme;
        private volatile ToastPositionOptions _position = PluginSettings.LoadToastPosition();
        public ToastPositionOptions Position => _position;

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
        private Application _toastApplication;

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

        public void SetHostDispatcher(Dispatcher dispatcher)
        {
            if (dispatcher == null)
                return;
            _hostDispatcher = dispatcher;
        }

        public void SetOwnerHandle(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero)
                return;
            _ownerHandle = hwnd;
            PostToManager(manager => manager.SetOwnerHandle(hwnd));
        }

        public void EnsureStarted()
        {
            lock (_lock)
            {
                if (_dispatcher != null || _shutdownRequested)
                    return;

                // AutoCAD (and most WPF hosts) already own Application.Current in this
                // AppDomain. Creating Window on a second STA thread in that case is
                // unstable — use the host dispatcher.
                var hostDispatcher = _hostDispatcher ?? Application.Current?.Dispatcher;
                if (hostDispatcher != null)
                {
                    _dispatcher = hostDispatcher;
                    _manager = CreateManager(_dispatcher);
                    if (_ownerHandle != IntPtr.Zero)
                        _manager.SetOwnerHandle(_ownerHandle);
                    _usesDedicatedThread = false;
                    PluginLog.Debug("McpToastHost: using host WPF dispatcher");
                    return;
                }

                var started = new ManualResetEventSlim(false);
                Exception startupError = null;

                _thread = new Thread(() =>
                {
                    try
                    {
                        if (Application.Current == null)
                        {
                            _toastApplication = new Application
                            {
                                ShutdownMode = ShutdownMode.OnExplicitShutdown
                            };
                        }

                        _dispatcher = Dispatcher.CurrentDispatcher;
                        _manager = CreateManager(_dispatcher);
                        if (_ownerHandle != IntPtr.Zero)
                            _manager.SetOwnerHandle(_ownerHandle);
                    }
                    catch (Exception ex)
                    {
                        startupError = ex;
                        _manager?.Dispose();
                        _manager = null;
                        PluginLog.Debug("McpToastHost dedicated-thread startup failed: " + ex.Message);
                    }
                    finally
                    {
                        started.Set();
                    }

                    if (startupError != null)
                        return;

                    try
                    {
                        Dispatcher.Run();
                    }
                    finally
                    {
                        // Also covers a dispatcher that ends without Shutdown: the manager holds a static event.
                        _manager?.Dispose();
                        if (_toastApplication != null)
                        {
                            try { _toastApplication.Shutdown(); }
                            catch { }
                            _toastApplication = null;
                        }
                    }
                })
                {
                    IsBackground = true,
                    Name = "Bimwright.Dwg.Toast"
                };
                _thread.SetApartmentState(ApartmentState.STA);
                _thread.Start();
                started.Wait(TimeSpan.FromSeconds(5));
                _usesDedicatedThread = startupError == null && _dispatcher != null;

                if (startupError != null)
                    _dispatcher = null;
                else
                    PluginLog.Debug("McpToastHost: using dedicated STA thread");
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
        /// Dismiss all toasts. Prefer synchronous invoke during shutdown so Topmost
        /// windows are closed before AutoCAD tears down the dispatcher.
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

        public void Shutdown()
        {
            // Close windows before flipping the shutdown flag so DismissAll can still run.
            DismissAll(synchronous: true);
            _manager?.Dispose();

            lock (_lock)
            {
                _shutdownRequested = true;
            }

            if (!_usesDedicatedThread)
                return;

            var dispatcher = _dispatcher;
            if (dispatcher == null || dispatcher.HasShutdownStarted)
                return;

            try
            {
                dispatcher.InvokeShutdown();
            }
            catch
            {
                // Best-effort shutdown during AutoCAD exit.
            }

            var thread = _thread;
            if (thread != null && thread.IsAlive)
                thread.Join(TimeSpan.FromSeconds(2));
        }

        private McpToastManager CreateManager(Dispatcher dispatcher)
        {
            return new McpToastManager(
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
        }

        private void PostToManager(Action<McpToastManager> action)
        {
            var dispatcher = _dispatcher;
            var manager = _manager;
            if (dispatcher == null || manager == null || dispatcher.HasShutdownStarted)
                return;

            dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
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
