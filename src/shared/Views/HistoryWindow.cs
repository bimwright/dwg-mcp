using System;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Bimwright.Dwg.Plugin.Localization;
using Bimwright.Dwg.Plugin.Presentation.History;
using Bimwright.Dwg.Plugin.Views.Toast;

namespace Bimwright.Dwg.Plugin.Views
{
    /// <summary>
    /// Session-only activity history, opened by Settings or MCPHISTORY.
    /// Hosts the redesigned 4-card <see cref="ActivityHistoryView"/> in a read-only shell.
    /// </summary>
    public sealed class HistoryWindow : Window
    {
        private readonly ActivityHistory _history;
        private readonly ActivityHistoryViewModel _vm;
        private readonly ActivityHistoryView _view;
        private readonly TextBlock _footer;
        private readonly TextBlock _copyNote;
        private readonly Button _closeButton;
        private readonly DispatcherTimer _refresh;
        private bool _disposed;

        public HistoryWindow(ActivityHistory history, string instanceIdentity = null)
            : this(history, instanceIdentity, Clipboard.SetText) { }

        internal HistoryWindow(ActivityHistory history, string instanceIdentity, Action<string> copyText)
        {
            _history = history ?? throw new ArgumentNullException(nameof(history));
            if (copyText == null) throw new ArgumentNullException(nameof(copyText));

            var runtime = new HistoryRuntime(_history, copyText);
            _vm = new ActivityHistoryViewModel(runtime);
            DataContext = _vm;

            Title = L.T("history.title", ("identity", instanceIdentity ?? BrandAssets.ProductName));
            var area = SystemParameters.WorkArea;
            MinWidth = Math.Min(820, area.Width);
            MinHeight = Math.Min(540, area.Height);
            MaxWidth = Math.Max(MinWidth, Math.Min(1400, area.Width));
            MaxHeight = Math.Max(MinHeight, Math.Min(900, area.Height));
            Width = Math.Min(Math.Max(1040, MinWidth), MaxWidth);
            Height = Math.Min(Math.Max(680, MinHeight), MaxHeight);
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            FontFamily = new FontFamily("Segoe UI");
            FontSize = 13;
            Background = Brushes.White;

            Resources.MergedDictionaries.Add(BimwrightStyles.Dictionary);
            Resources.MergedDictionaries.Add(HistoryChrome.TabDictionary());
            ScrollBarFadeBehavior.SetIsEnabled(this, true);

            _view = new ActivityHistoryView(_vm);

            _copyNote = new TextBlock
            {
                Foreground = McpToastTheme.TextSecondary,
                FontSize = 11.5,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 12, 0)
            };
            _footer = new TextBlock
            {
                Foreground = McpToastTheme.TextSecondary,
                FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            _closeButton = new Button
            {
                Content = L.T("settings.close"),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center
            };
            _closeButton.Click += OnCloseClicked;

            var rightControls = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center
            };
            rightControls.Children.Add(_copyNote);
            rightControls.Children.Add(_closeButton);

            var footerPanel = new DockPanel { LastChildFill = true };
            DockPanel.SetDock(rightControls, Dock.Right);
            footerPanel.Children.Add(rightControls);
            footerPanel.Children.Add(_footer);

            var footerBar = new Border
            {
                Background = FrozenBrush(0xF7, 0xF8, 0xFA),
                BorderBrush = FrozenBrush(0xE0, 0xE0, 0xE0),
                BorderThickness = new Thickness(0, 1, 0, 0),
                Padding = new Thickness(12, 6, 12, 8),
                Child = footerPanel
            };

            var shell = new Grid();
            shell.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            shell.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            shell.Children.Add(_view);
            Grid.SetRow(footerBar, 1);
            shell.Children.Add(footerBar);
            Content = shell;

            _vm.PropertyChanged += OnViewModelChanged;
            _refresh = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            _refresh.Tick += OnRefresh;
            Loaded += OnLoaded;
            Closed += OnClosed;

            RefreshEntries(force: true);
        }

        private void OnCloseClicked(object sender, RoutedEventArgs e) => Close();

        private void OnRefresh(object sender, EventArgs e) => RefreshEntries(force: false);

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            RefreshEntries(force: true);
            _refresh.Start();
        }

        private void OnViewModelChanged(object sender, PropertyChangedEventArgs e)
        {
            if (_disposed) return;
            if (e.PropertyName == nameof(ActivityHistoryViewModel.CopyNote))
                _copyNote.Text = _vm.CopyNote;
        }

        private void RefreshEntries(bool force = false)
        {
            if (_disposed) return;
            if (_vm.Refresh(force) || force)
            {
                _footer.Text = L.T("history.footer", ("count", _vm.Entries.Count));
                _view.RefreshViewWithGrouping();
            }
        }

        private void OnClosed(object sender, EventArgs e)
        {
            if (_disposed) return;
            _disposed = true;
            _refresh.Stop();
            _refresh.Tick -= OnRefresh;
            Loaded -= OnLoaded;
            Closed -= OnClosed;
            _closeButton.Click -= OnCloseClicked;
            _vm.PropertyChanged -= OnViewModelChanged;
            _view.Dispose();
            _vm.Dispose();
            DataContext = null;
        }

        private static SolidColorBrush FrozenBrush(byte r, byte g, byte b)
        {
            var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
            brush.Freeze();
            return brush;
        }
    }
}
