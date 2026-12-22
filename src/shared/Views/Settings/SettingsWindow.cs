using System;
using System.Collections.Generic;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Bimwright.Dwg.Plugin.Localization;
using Bimwright.Dwg.Plugin.ToolCatalog;
using Bimwright.Dwg.Plugin.Views.Toast;

namespace Bimwright.Dwg.Plugin.Views.Settings
{
    /// <summary>
    /// Modeless settings shell. Open it with <see cref="App.ShowOrFocusSettings"/>,
    /// which uses AutoCAD's ShowModelessWindow so the frame keeps keyboard focus.
    /// </summary>
    public sealed class SettingsWindow : Window
    {
        private readonly CheckBox _toastEnabled;
        private readonly CheckBox _toastSnoozed;
        private readonly CheckBox _showBranding;
        private readonly ComboBox _idle;
        private readonly TextBlock _transportText;
        private readonly TextBlock _clientText;
        private readonly TextBlock _startupText;
        private readonly TextBlock _startupSaveNote;
        private readonly TextBlock _copiedText;
        private readonly TextBlock _applyNote;
        private readonly TextBlock _brandingNote;
        private readonly TextBlock _snoozeNote;
        private readonly Button _copyPort;
        private readonly Button _listener;
        private readonly Button _apply;
        private readonly TextBox _search;
        private readonly TextBlock _toolsStatus;
        private readonly ListView _tools;
        private readonly DispatcherTimer _refresh;
        private readonly Action _snoozeChangedHandler;
        private readonly Action<bool> _positionSavedHandler;
        private readonly TabControl _tabs;
        private readonly TabItem _toastTab;
        private ComboBox _toastTheme;
        private Slider _toastOpacity;
        private TextBlock _toastOpacityValue, _appearanceNote;
        private ToastPositionControls _position;
        private int _savedOpacity;
        private int _savedIdle;
        private bool _closing;
        private bool _suppressToastEvents;
        private string _toolsSignature;

        internal event Action<bool> ReleaseNotificationsChanged;

        public SettingsWindow()
        {
            Title = L.T("settings.title");
            Width = L.Locale == "ru" ? 740 : 560;
            Height = L.Locale == "ru" ? 600 : 460;
            // AutoCAD restores the last saved size over Width; only a minimum keeps the Russian tool columns visible.
            MinWidth = L.Locale == "ru" ? 740 : 480;
            MinHeight = 380;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            Background = Brushes.White;
            FontFamily = new FontFamily("Segoe UI");
            FontSize = 13;

            _savedIdle = PluginSettings.LoadToastIdleSeconds();
            var tabs = _tabs = new TabControl { Margin = new Thickness(12, 12, 12, 0) };
            tabs.Items.Add(Page(L.T("settings.tab.general"), BuildGeneral(out _transportText, out _clientText, out _copiedText, out _copyPort, out _listener, out _startupText, out _startupSaveNote)));
            _toastTab = Page(L.T("settings.tab.toast"), BuildToast(out _toastEnabled, out _toastSnoozed, out _showBranding, out _idle, out _brandingNote, out _snoozeNote));
            tabs.Items.Add(_toastTab);
            tabs.Items.Add(Page(L.T("settings.tab.tools"), BuildTools(out _search, out _toolsStatus, out _tools)));
            tabs.Items.Add(Page(L.T("settings.tab.about"), BuildAbout()));

            var buttons = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(12)
            };
            _applyNote = new TextBlock
            {
                MaxWidth = L.Locale == "ru" ? 175 : double.PositiveInfinity,
                TextWrapping = TextWrapping.Wrap,
                Foreground = Brushes.IndianRed,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 10, 0)
            };
            _apply = new Button { Content = L.T("settings.apply"), MinWidth = 88, Margin = new Thickness(0, 0, 8, 0), IsEnabled = false };
            var cancel = new Button { Content = L.T("settings.cancel"), MinWidth = 88, Margin = new Thickness(0, 0, 8, 0) };
            var close = new Button { Content = L.T("settings.close"), MinWidth = 88, IsCancel = true };
            _apply.Click += (_, __) => ApplyIdle();
            cancel.Click += (_, __) => RevertIdle();
            close.Click += (_, __) => Close();
            buttons.Children.Add(_applyNote);
            buttons.Children.Add(_apply);
            buttons.Children.Add(cancel);
            buttons.Children.Add(close);

            var root = new DockPanel();
            DockPanel.SetDock(buttons, Dock.Bottom);
            root.Children.Add(buttons);
            root.Children.Add(tabs);
            Content = root;

            _snoozeChangedHandler = () =>
            {
                if (_closing || Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
                    return;
                if (Dispatcher.CheckAccess())
                    SyncSnoozeCheckbox();
                else
                    Dispatcher.BeginInvoke(new Action(SyncSnoozeCheckbox));
            };
            ToastSnooze.Changed += _snoozeChangedHandler;
            // A drag release is saved off the toast thread; show a failed save here like a Settings change.
            _positionSavedHandler = saved =>
            {
                if (_closing || Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
                    return;
                if (Dispatcher.CheckAccess())
                    _position?.ShowSaveResult(saved);
                else
                    Dispatcher.BeginInvoke(new Action(() => _position?.ShowSaveResult(saved)));
            };
            var notifier = App.ToastNotifier;
            if (notifier != null)
                notifier.PositionSaved += _positionSavedHandler;
            _refresh = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            _refresh.Tick += (_, __) => RefreshLive();
            Loaded += (_, __) =>
            {
                RefreshLive();
                _refresh.Start();
            };
            Closing += (_, __) => CommitToastOpacity();
            Closed += (_, __) =>
            {
                _refresh.Stop();
                ToastSnooze.Changed -= _snoozeChangedHandler;
                if (notifier != null)
                    notifier.PositionSaved -= _positionSavedHandler;
            };
        }

        /// <summary>Shows the Toast tab, as the toast's footer gear asks.</summary>
        internal void SelectToastTab()
        {
            _tabs.SelectedItem = _toastTab;
        }

        internal ComboBox ToastThemeChoice => _toastTheme;
        internal Slider ToastOpacitySlider => _toastOpacity;
        internal TextBlock AppearanceNote => _appearanceNote;

        private UIElement BuildGeneral(
            out TextBlock transport,
            out TextBlock client,
            out TextBlock copied,
            out Button copy,
            out Button listener,
            out TextBlock startup,
            out TextBlock startupSaveNote)
        {
            var panel = new StackPanel { Margin = new Thickness(8) };
            AddLanguageSettings(panel);
            panel.Children.Add(Heading(L.T("settings.general.connection")));
            transport = Body();
            client = Body();
            panel.Children.Add(transport);
            panel.Children.Add(client);
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
            listener = new Button { MinWidth = 88, Margin = new Thickness(0, 0, 8, 0) };
            copy = new Button { Content = L.T("settings.general.copy"), MinWidth = 88 };
            copied = new TextBlock { Margin = new Thickness(8, 6, 0, 0), Foreground = Brushes.DimGray };
            var listenerButton = listener;
            listener.Click += (_, __) =>
            {
                if (App.ListenerRunning)
                    App.StopListener(closeSettings: false);
                else
                    App.StartListener();
                RefreshLive();
            };
            copy.Click += (_, __) =>
            {
                var port = App.ListenerPort;
                if (!port.HasValue)
                    return;
                try
                {
                    Clipboard.SetText(port.Value.ToString());
                    _copiedText.Text = L.T("settings.general.copied");
                }
                catch
                {
                    _copiedText.Text = string.Empty;
                }
            };
            row.Children.Add(listenerButton);
            row.Children.Add(copy);
            row.Children.Add(copied);
            panel.Children.Add(row);
            startup = Body();
            panel.Children.Add(startup);
            panel.Children.Add(Help(L.T("settings.general.startup.help")));
            startupSaveNote = Body();
            startupSaveNote.Foreground = McpToastTheme.Error;
            panel.Children.Add(startupSaveNote);
            var history = new Button { Content = L.T("settings.general.history"), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 12, 0, 0), Padding = new Thickness(8, 3, 8, 3) };
            history.Click += (_, __) => App.ShowOrFocusHistory();
            panel.Children.Add(history);
            panel.Children.Add(Help(L.T("settings.general.history.help")));
            var updates = new CheckBox
            {
                Content = L.T("settings.general.releaseNotifications"),
                IsChecked = PluginSettings.LoadReleaseNotifications(),
                Margin = new Thickness(0, 12, 0, 0)
            };
            var updatesError = Body();
            updatesError.Foreground = McpToastTheme.Error;
            updates.Click += (_, __) =>
            {
                var enabled = updates.IsChecked == true;
                if (!PluginSettings.SaveReleaseNotifications(enabled))
                {
                    updates.IsChecked = !enabled;
                    updatesError.Text = L.T("settings.general.releaseNotifications.saveFailed");
                    return;
                }
                updatesError.Text = string.Empty;
                ReleaseNotificationsChanged?.Invoke(enabled);
            };
            panel.Children.Add(updates);
            panel.Children.Add(Help(L.T("settings.general.releaseNotifications.help")));
            panel.Children.Add(updatesError);
            return new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        }

        private static void AddLanguageSettings(Panel panel)
        {
            var label = L.T("settings.language.label");
            var saved = PluginSettings.LoadUiLanguage();
            var heading = Heading(label);
            var combo = new ComboBox
            {
                MinWidth = 160, HorizontalAlignment = HorizontalAlignment.Left,
                SelectedValuePath = nameof(ComboBoxItem.Tag), Margin = new Thickness(0, 0, 0, 4)
            };
            System.Windows.Automation.AutomationProperties.SetName(combo, label);
            foreach (var locale in LocaleResolver.SupportedLocales)
                combo.Items.Add(new ComboBoxItem { Content = LocaleResolver.NativeName(locale), Tag = locale });
            combo.SelectedValue = saved;

            var note = Help(saved == L.Locale ? string.Empty : L.T("settings.language.restart"));
            var restoring = false;
            combo.SelectionChanged += (_, __) =>
            {
                if (restoring || !(combo.SelectedValue is string selected)) return;
                if (!PluginSettings.SaveUiLanguage(selected))
                {
                    restoring = true;
                    combo.SelectedValue = saved;
                    restoring = false;
                    note.Foreground = McpToastTheme.Error;
                    note.Text = L.T("settings.language.saveFailed");
                    return;
                }
                saved = selected;
                note.Foreground = Brushes.DimGray;
                note.Text = saved == L.Locale ? string.Empty : L.T("settings.language.restart");
            };
            panel.Children.Add(heading);
            panel.Children.Add(combo);
            panel.Children.Add(note);
        }

        private void SetShowBranding(bool show)
        {
            App.ToastNotifier?.SetShowBranding(show);
            _brandingNote.Text = PluginSettings.SaveShowBranding(show)
                ? string.Empty : L.T("toast.status.saveFailed");
        }

        private void SetToastSnoozed(bool paused)
        {
            var saved = App.ToastNotifier != null
                ? (paused ? App.ToastNotifier.PauseForToday() : App.ToastNotifier.ResumeFromPause())
                : (paused ? ToastSnooze.PauseForToday(out _) : ToastSnooze.Resume(out _));
            if (_snoozeNote != null)
                _snoozeNote.Text = saved ? string.Empty : L.T("toast.status.saveFailed");
            SyncSnoozeCheckbox();
        }

        private void SyncSnoozeCheckbox()
        {
            if (_toastSnoozed == null)
                return;
            var active = ToastSnooze.IsActive();
            _suppressToastEvents = true;
            try
            {
                if (_toastSnoozed.IsChecked != active)
                    _toastSnoozed.IsChecked = active;
                _toastSnoozed.IsEnabled = App.ToastEnabled;
            }
            finally
            {
                _suppressToastEvents = false;
            }
        }

        private UIElement BuildToast(out CheckBox enabled, out CheckBox snoozed, out CheckBox branding, out ComboBox idle, out TextBlock brandingNote, out TextBlock snoozeNote)
        {
            var panel = new StackPanel { Margin = new Thickness(8) };
            enabled = new CheckBox
            {
                Content = L.T("settings.toast.enabled"),
                IsChecked = App.ToastEnabled,
                Margin = new Thickness(0, 4, 0, 0)
            };
            panel.Children.Add(enabled);
            panel.Children.Add(Help(L.T("settings.toast.enabled.help")));
            snoozed = new CheckBox
            {
                Content = L.T("settings.toast.snooze"),
                IsChecked = ToastSnooze.IsActive(),
                IsEnabled = App.ToastEnabled,
                Margin = new Thickness(0, 12, 0, 0)
            };
            panel.Children.Add(snoozed);
            panel.Children.Add(Help(L.T("settings.toast.snooze.help")));
            snoozeNote = new TextBlock
            {
                Foreground = McpToastTheme.Error, TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 4, 0, 0)
            };
            panel.Children.Add(snoozeNote);
            branding = new CheckBox
            {
                Content = L.T("settings.toast.brand"),
                IsChecked = App.ToastNotifier != null && App.ToastNotifier.ShowBranding,
                Margin = new Thickness(0, 12, 0, 0)
            };
            panel.Children.Add(branding);
            panel.Children.Add(Help(L.T("settings.toast.brand.help")));
            brandingNote = new TextBlock
            {
                Foreground = McpToastTheme.Error, TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 4, 0, 0)
            };
            panel.Children.Add(brandingNote);
            AddAppearanceSettings(panel);
            panel.Children.Add(new TextBlock
            {
                Text = L.T("settings.toast.idle"),
                Margin = new Thickness(0, 12, 0, 4),
                FontWeight = FontWeights.SemiBold
            });
            idle = new ComboBox { Width = 160, HorizontalAlignment = HorizontalAlignment.Left };
            foreach (var seconds in PluginSettings.ToastIdleChoices)
            {
                idle.Items.Add(new ComboBoxItem
                {
                    Content = L.T("settings.toast.idle.seconds", ("seconds", seconds)),
                    Tag = seconds
                });
            }
            SelectIdle(idle, _savedIdle);
            panel.Children.Add(idle);
            panel.Children.Add(Help(L.T("settings.toast.idle.help")));
            _position = new ToastPositionControls(
                () => App.ToastNotifier?.Position ?? PluginSettings.LoadToastPosition(),
                value => App.ToastNotifier != null ? App.ToastNotifier.SetPosition(value) : PluginSettings.SaveToastPosition(value));
            panel.Children.Add(_position);
            var env = Environment.GetEnvironmentVariable(PluginSettings.EnvEnableToast);
            if (!string.IsNullOrEmpty(env))
            {
                panel.Children.Add(Help(L.T("settings.toast.envOverride", ("variable", PluginSettings.EnvEnableToast))));
            }

            enabled.Checked += (_, __) => { if (!_suppressToastEvents) { App.SetToastEnabled(true); SyncSnoozeCheckbox(); } };
            enabled.Unchecked += (_, __) => { if (!_suppressToastEvents) { App.SetToastEnabled(false); SyncSnoozeCheckbox(); } };
            snoozed.Checked += (_, __) => { if (!_suppressToastEvents) SetToastSnoozed(true); };
            snoozed.Unchecked += (_, __) => { if (!_suppressToastEvents) SetToastSnoozed(false); };
            branding.Checked += (_, __) => SetShowBranding(true);
            branding.Unchecked += (_, __) => SetShowBranding(false);
            idle.SelectionChanged += (_, __) =>
            {
                if (_applyNote != null)
                    _applyNote.Text = string.Empty;
                SyncApply();
            };
            return new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        }

        /// <summary>
        /// Appearance (Light / Dark, one preference for the toast and the Reports window) and glass opacity
        /// (50-100 %, 2 % steps): both preview live; the theme saves at once, the opacity when the slider is released.
        /// </summary>
        private void AddAppearanceSettings(Panel panel)
        {
            panel.Children.Add(new TextBlock
            {
                Text = L.T("settings.toast.theme"),
                Margin = new Thickness(0, 12, 0, 4),
                FontWeight = FontWeights.SemiBold
            });
            var savedTheme = App.ToastNotifier?.ToastTheme ?? PluginSettings.LoadToastTheme();
            _toastTheme = new ComboBox { Width = 160, HorizontalAlignment = HorizontalAlignment.Left, SelectedValuePath = nameof(ComboBoxItem.Tag) };
            System.Windows.Automation.AutomationProperties.SetName(_toastTheme, L.T("settings.toast.theme"));
            _toastTheme.Items.Add(new ComboBoxItem { Content = L.T("settings.toast.theme.light"), Tag = PreferenceValues.ToastThemeLight });
            _toastTheme.Items.Add(new ComboBoxItem { Content = L.T("settings.toast.theme.dark"), Tag = PreferenceValues.ToastThemeDark });
            _toastTheme.SelectedValue = PreferenceValues.ToastTheme(savedTheme);
            _toastTheme.SelectionChanged += (_, __) =>
            {
                if (!(_toastTheme.SelectedValue is string theme) || theme == savedTheme) return;
                savedTheme = theme;
                ShowAppearanceResult(App.SetToastTheme(theme));
            };
            panel.Children.Add(_toastTheme);
            panel.Children.Add(Help(L.T("settings.toast.theme.help")));

            panel.Children.Add(new TextBlock
            {
                Text = L.T("settings.toast.opacity"),
                Margin = new Thickness(0, 12, 0, 4),
                FontWeight = FontWeights.SemiBold
            });
            _savedOpacity = App.ToastNotifier?.GlassOpacity ?? PluginSettings.LoadToastOpacity();
            _toastOpacity = new Slider
            {
                Minimum = PreferenceValues.MinToastOpacityPercent,
                Maximum = PreferenceValues.MaxToastOpacityPercent,
                TickFrequency = PreferenceValues.ToastOpacityStepPercent,
                SmallChange = PreferenceValues.ToastOpacityStepPercent,
                LargeChange = 10,
                IsSnapToTickEnabled = true,
                IsMoveToPointEnabled = true,
                Width = 160,
                Value = _savedOpacity,
                VerticalAlignment = VerticalAlignment.Center
            };
            System.Windows.Automation.AutomationProperties.SetName(_toastOpacity, L.T("settings.toast.opacity"));
            _toastOpacityValue = new TextBlock
            {
                Width = 40,
                TextAlignment = TextAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 0, 0),
                Foreground = Brushes.DimGray,
                Text = _savedOpacity + "%"
            };
            _toastOpacity.ValueChanged += (_, __) =>
            {
                var percent = PreferenceValues.ToastOpacityPercent((int)Math.Round(_toastOpacity.Value));
                _toastOpacityValue.Text = percent + "%";
                // Live preview on the card while the slider moves; saved once on release.
                App.ToastNotifier?.SetGlassOpacity(percent, showPreview: App.ToastEnabled);
            };
            _toastOpacity.AddHandler(System.Windows.Controls.Primitives.Thumb.DragCompletedEvent,
                new System.Windows.Controls.Primitives.DragCompletedEventHandler((_, __) => CommitToastOpacity()));
            _toastOpacity.PreviewMouseLeftButtonUp += (_, __) => CommitToastOpacity();
            _toastOpacity.KeyUp += (_, __) => CommitToastOpacity();
            _toastOpacity.LostKeyboardFocus += (_, __) => CommitToastOpacity();
            var opacityRow = new StackPanel { Orientation = Orientation.Horizontal };
            opacityRow.Children.Add(_toastOpacity);
            opacityRow.Children.Add(_toastOpacityValue);
            panel.Children.Add(opacityRow);
            panel.Children.Add(Help(L.T("settings.toast.opacity.help")));
            _appearanceNote = new TextBlock
            {
                Foreground = McpToastTheme.Error, TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 4, 0, 0)
            };
            panel.Children.Add(_appearanceNote);
        }

        /// <summary>Saves the glass opacity if the slider moved since the last save.</summary>
        private void CommitToastOpacity()
        {
            if (_toastOpacity == null)
                return;
            var percent = PreferenceValues.ToastOpacityPercent((int)Math.Round(_toastOpacity.Value));
            if (percent == _savedOpacity)
                return;
            var saved = PluginSettings.SaveToastOpacity(percent);
            if (saved)
                _savedOpacity = percent;
            ShowAppearanceResult(saved);
        }

        private void ShowAppearanceResult(bool saved)
        {
            if (_appearanceNote != null)
                _appearanceNote.Text = saved ? string.Empty : L.T("toast.status.saveFailed");
        }

        private UIElement BuildTools(out TextBox search, out TextBlock status, out ListView tools)
        {
            var panel = new DockPanel { Margin = new Thickness(8) };
            var searchRow = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
            searchRow.Children.Add(new TextBlock
            {
                Text = L.T("settings.tools.search"),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0)
            });
            search = new TextBox { MinWidth = 220 };
            search.TextChanged += (_, __) => FillTools();
            searchRow.Children.Add(search);
            DockPanel.SetDock(searchRow, Dock.Top);
            panel.Children.Add(searchRow);

            status = new TextBlock { Margin = new Thickness(0, 0, 0, 8), Foreground = Brushes.DimGray };
            DockPanel.SetDock(status, Dock.Top);
            panel.Children.Add(status);

            var grid = new GridView();
            var russian = L.Locale == "ru";
            grid.Columns.Add(Column(L.T("settings.tools.name"), "Name", russian ? 216 : 180));
            grid.Columns.Add(Column(L.T("settings.tools.description"), "Description", russian ? 250 : 220));
            grid.Columns.Add(Column(L.T("settings.tools.source"), "Source", russian ? 96 : 70));
            grid.Columns.Add(Column(L.T("settings.tools.timeout"), "TimeoutSeconds", russian ? 73 : 70));
            var itemStyle = new Style(typeof(ListViewItem));
            itemStyle.Setters.Add(new Setter(FrameworkElement.ToolTipProperty, new System.Windows.Data.Binding("Description")));
            tools = new ListView { View = grid, ItemContainerStyle = itemStyle };
            panel.Children.Add(tools);
            return panel;
        }

        private static UIElement BuildAbout()
        {
            var panel = new StackPanel { Margin = new Thickness(8) };
            var version = Assembly.GetExecutingAssembly().GetName().Version;
            panel.Children.Add(Body(L.T("settings.about.version") + " " + (version == null ? "" : version.ToString())));
            panel.Children.Add(Help(L.T("settings.about.description")));
            panel.Children.Add(Body(L.T("settings.about.author") + ": Bimwright"));
            panel.Children.Add(Body(L.T("settings.about.license") + ": Apache-2.0"));
            var link = new TextBlock { Margin = new Thickness(0, 8, 0, 0) };
            var hyperlink = new System.Windows.Documents.Hyperlink(new System.Windows.Documents.Run(L.T("settings.about.github")))
            {
                NavigateUri = new Uri("https://github.com/bimwright/dwg-mcp")
            };
            hyperlink.RequestNavigate += (_, e) =>
            {
                try
                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(e.Uri.AbsoluteUri)
                    {
                        UseShellExecute = true
                    });
                }
                catch { }
            };
            link.Inlines.Add(hyperlink);
            panel.Children.Add(link);
            return panel;
        }

        private void RefreshLive()
        {
            var running = App.ListenerRunning;
            var pipe = App.ListenerUsesPipe;
            var port = App.ListenerPort;
            _transportText.Text = running
                ? (pipe
                    ? L.T("settings.general.transport") + ": " + L.T("settings.general.pipe")
                        + " · " + L.T("settings.general.port") + ": " + L.T("settings.general.port.na")
                    : L.T("settings.general.transport") + ": TCP · " + L.T("settings.general.port") + ": " + port)
                : L.T("settings.general.stopped");
            _clientText.Text = L.T("settings.general.client") + ": "
                + (App.ClientRecentlyPresent
                    ? L.T("settings.general.client.connected")
                    : L.T("settings.general.client.idle"));
            _listener.Content = running
                ? L.T("settings.general.listener.off")
                : L.T("settings.general.listener.on");
            _startupText.Text = L.T("settings.general.startup",
                ("state", L.T(App.AutoStartTransport ? "settings.general.listener.on" : "settings.general.listener.off")),
                ("source", L.SourceLabel(App.AutoStartSource)));
            _startupSaveNote.Text = string.IsNullOrEmpty(App.AutoStartSaveError) ? string.Empty
                : L.T("settings.general.startup.saveFailed") + " " + App.AutoStartSaveError;
            var canCopy = running && !pipe && port.HasValue;
            _copyPort.IsEnabled = canCopy;
            _copyPort.ToolTip = canCopy ? null : L.T("settings.general.copy.disabled");
            var toastOn = App.ToastEnabled;
            var snoozed = ToastSnooze.IsActive();
            _suppressToastEvents = true;
            try
            {
                if (_toastEnabled.IsChecked != toastOn)
                    _toastEnabled.IsChecked = toastOn;
                if (_toastSnoozed.IsChecked != snoozed)
                    _toastSnoozed.IsChecked = snoozed;
            }
            finally
            {
                _suppressToastEvents = false;
            }
            _toastSnoozed.IsEnabled = toastOn;
            _showBranding.IsEnabled = toastOn;
            _idle.IsEnabled = toastOn;
            SyncApply();
            FillTools();
        }

        private void SyncApply()
        {
            if (_apply == null || _idle == null || _toastEnabled == null)
                return;
            _apply.IsEnabled = _toastEnabled.IsChecked == true && SelectedIdle() != _savedIdle;
        }

        private void FillTools()
        {
            var status = ToolCatalogStore.Status;
            var query = (_search.Text ?? string.Empty).Trim();
            // The refresh timer polls every 500 ms. Rebinding ItemsSource resets scroll
            // and selection, so refill only when the inputs actually changed.
            var signature = (int)status + "|" + (status == ToolCatalogStatus.Current
                ? ToolCatalogStore.Snapshot().Length : 0) + "|" + query;
            if (signature == _toolsSignature)
                return;
            _toolsSignature = signature;

            if (status == ToolCatalogStatus.Invalid)
            {
                _toolsStatus.Text = L.T("settings.tools.invalid");
                _tools.ItemsSource = null;
                return;
            }

            if (status != ToolCatalogStatus.Current)
            {
                _toolsStatus.Text = App.ClientRecentlyPresent
                    ? L.T("settings.tools.waiting")
                    : L.T("settings.tools.empty");
                _tools.ItemsSource = null;
                return;
            }

            var rows = new List<ToolCatalogEntry>();
            foreach (var tool in ToolCatalogStore.Snapshot())
            {
                var description = tool.Source == "built-in" ? L.ToolLabel(tool.Name, tool.Description) : tool.Description;
                if (query.Length == 0
                    || (tool.Name != null && tool.Name.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)
                    || (description != null && description.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)
                    || (tool.Description != null && tool.Description.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0))
                {
                    // Snapshot shares its entries with History. Localize the displayed row only.
                    rows.Add(new ToolCatalogEntry
                    {
                        Name = tool.Name,
                        Description = description,
                        Source = L.SourceLabel(tool.Source),
                        TimeoutSeconds = tool.TimeoutSeconds,
                        FullDescriptionEn = tool.FullDescriptionEn,
                        ParametersSchema = tool.ParametersSchema
                    });
                }
            }
            _tools.ItemsSource = rows;
            _toolsStatus.Text = rows.Count == 0
                ? L.T("settings.tools.none")
                : L.T("settings.tools.count", ("count", rows.Count));
        }

        private void ApplyIdle()
        {
            var seconds = SelectedIdle();
            var saved = PluginSettings.SaveToastIdleSeconds(seconds);
            if (!saved)
            {
                _applyNote.Text = L.T("settings.toast.idle.saveFailed");
                return;
            }
            _savedIdle = PluginSettings.NormalizeToastIdleSeconds(seconds);
            App.ToastNotifier?.SetIdleSeconds(_savedIdle);
            SelectIdle(_idle, _savedIdle);
            _apply.IsEnabled = false;
            _applyNote.Text = string.Empty;
        }

        private void RevertIdle()
        {
            SelectIdle(_idle, _savedIdle);
            _apply.IsEnabled = false;
        }

        private int SelectedIdle()
        {
            var item = _idle.SelectedItem as ComboBoxItem;
            if (item != null && item.Tag is int seconds)
                return seconds;
            return _savedIdle;
        }

        private static void SelectIdle(ComboBox idle, int seconds)
        {
            foreach (var entry in idle.Items)
            {
                var item = entry as ComboBoxItem;
                if (item != null && item.Tag is int value && value == seconds)
                {
                    idle.SelectedItem = item;
                    return;
                }
            }
        }

        protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
        {
            if (!_closing && _toastEnabled.IsChecked == true && SelectedIdle() != _savedIdle)
            {
                var answer = MessageBox.Show(
                    this,
                    L.T("settings.discard"),
                    Title,
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Question);
                if (answer != MessageBoxResult.Yes)
                {
                    e.Cancel = true;
                    return;
                }
            }
            _closing = true;
            base.OnClosing(e);
        }

        private static TabItem Page(string header, UIElement content)
        {
            return new TabItem { Header = header, Content = content };
        }

        private static TextBlock Heading(string text)
        {
            return new TextBlock { Text = text, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 8) };
        }

        private static TextBlock Body(string text = "")
        {
            return new TextBlock { Text = text, Margin = new Thickness(0, 2, 0, 2), TextWrapping = TextWrapping.Wrap };
        }

        private static TextBlock Help(string text)
        {
            return new TextBlock
            {
                Text = text,
                Foreground = Brushes.DimGray,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 2, 0, 0)
            };
        }

        private static GridViewColumn Column(string header, string path, double width)
        {
            if (L.Locale == "ru" && (path == "Description" || path == "Name"))
            {
                var cell = new FrameworkElementFactory(typeof(TextBlock));
                cell.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(path));
                cell.SetValue(TextBlock.TextWrappingProperty, TextWrapping.Wrap);
                cell.SetValue(TextBlock.MarginProperty, new Thickness(0, 2, 0, 2));
                return new GridViewColumn
                {
                    Header = header,
                    Width = width,
                    CellTemplate = new DataTemplate { VisualTree = cell }
                };
            }
            return new GridViewColumn { Header = header, DisplayMemberBinding = new System.Windows.Data.Binding(path), Width = width };
        }
    }
}
