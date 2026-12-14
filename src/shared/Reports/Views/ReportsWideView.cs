using System;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Shapes;
using System.Windows.Threading;
using Bimwright.Dwg.Plugin.Localization;
using Bimwright.Dwg.Plugin.Reports.Presentation;
using Bimwright.Dwg.Plugin.Views;

namespace Bimwright.Dwg.Plugin.Reports.Views
{
    // The plugin shells also compile Bimwright.Dwg.Plugin.Reports.Binding; name the WPF type explicitly.
    using Binding = System.Windows.Data.Binding;

    /// <summary>Wide mode: report list with its filter on the left, the selected report on the right.</summary>
    internal sealed class ReportsWideView : Grid, IDisposable
    {
        private readonly ReportsViewModel _vm;
        private readonly ReportsPalette _palette;
        private readonly ToggleButton _activeFilter, _allFilter;
        private readonly ListBox _list;
        private readonly TextBlock _empty, _selectHint, _summary;
        private readonly DockPanel _detail;
        private readonly WrapPanel _meta;
        private readonly Button _share, _copy, _delete, _import;
        private readonly ReportRebindBanner _banner;
        private readonly Border _noteHost;
        private readonly ScrollViewer _scroll;
        private readonly ReportBodyView _body;
        private ReportDetailViewModel _shownDetail;
        private ReportListItemViewModel _shownSelection;
        private bool _disposed;
        private bool _readingCaptured;

        public ReportsWideView(ReportsViewModel viewModel, ReportsPalette palette = null)
        {
            _vm = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
            _palette = palette ?? ReportsPalette.Light;
            var dict = ReportsStyles.DictionaryFor(_palette);
            ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(264) });
            ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            // Left column: filter, list or empty text.
            _activeFilter = FilterButton(L.T("reports.filter.activeDrawing"), ReportFilter.ActiveDrawing);
            _allFilter = FilterButton(L.T("reports.filter.all"), ReportFilter.All);
            var segments = new Grid();
            segments.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            segments.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            segments.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var divider = new Border { Width = 1, Background = _palette.BorderBrush };
            SetColumn(divider, 1);
            SetColumn(_allFilter, 2);
            segments.Children.Add(_activeFilter);
            segments.Children.Add(divider);
            segments.Children.Add(_allFilter);
            var segmented = new Border { BorderBrush = _palette.BorderBrush, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4),
                Background = _palette.Surface, Child = segments };
            AutomationProperties.SetName(segmented, L.T("reports.filter.label"));
            _import = ReportShareViews.ImportButton(_vm.ImportCommand, _palette);
            var filterRow = new DockPanel();
            DockPanel.SetDock(_import, Dock.Right);
            filterRow.Children.Add(_import);
            filterRow.Children.Add(segmented);
            var filterBar = new Border { Padding = new Thickness(8), BorderBrush = _palette.BorderBrush, BorderThickness = new Thickness(0, 0, 0, 1),
                Child = filterRow };
            DockPanel.SetDock(filterBar, Dock.Top);

            _list = new ListBox
            {
                ItemsSource = _vm.Reports, BorderThickness = new Thickness(0), Background = System.Windows.Media.Brushes.Transparent,
                ItemContainerStyle = (Style)dict[ReportsStyles.ListItemKey],
                ItemTemplate = new DataTemplate { VisualTree = RowFactory(_palette) },
                HorizontalContentAlignment = HorizontalAlignment.Stretch
            };
            ScrollViewer.SetHorizontalScrollBarVisibility(_list, ScrollBarVisibility.Disabled);
            VirtualizingPanel.SetIsVirtualizing(_list, true);
            // Pixel units: HistoryChrome.Wheel steps in pixels, not rows.
            VirtualizingPanel.SetScrollUnit(_list, ScrollUnit.Pixel);
            _list.Padding = new Thickness(0, 0, 0, 6);
            AutomationProperties.SetName(_list, L.T("reports.list.label"));
            _list.SetBinding(Selector.SelectedItemProperty, new Binding(nameof(ReportsViewModel.SelectedReport)) { Source = _vm, Mode = BindingMode.TwoWay });
            _empty = EmptyText();
            var listArea = new Grid();
            listArea.Children.Add(ReportsScrolling.Smooth(_list, 0.5));
            listArea.Children.Add(_empty);
            var side = new DockPanel { Background = _palette.Side };
            side.Children.Add(filterBar);
            side.Children.Add(listArea);
            Children.Add(new Border { BorderBrush = _palette.BorderBrush, BorderThickness = new Thickness(0, 0, 1, 0), Child = side });

            // Right column: a two-line header (summary with Copy / Delete, then meta), then the body in one scroll region.
            _summary = new TextBlock { FontSize = 14, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis,
                LineHeight = 19, LineStackingStrategy = LineStackingStrategy.BlockLineHeight, MaxHeight = 38, Foreground = _palette.Text,
                VerticalAlignment = VerticalAlignment.Center };
            _meta = new WrapPanel { Margin = new Thickness(0, 4, 0, 0) };
            _share = ReportShareViews.ShareButton(_vm.ShareCommand, _palette);
            _copy = ReportsStyles.CopyButton(_vm, _palette);
            _delete = ReportsStyles.DeleteButton(_vm.DeleteCommand);
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(12, -2, 0, 0) };
            buttons.Children.Add(_share);
            buttons.Children.Add(_copy);
            buttons.Children.Add(_delete);
            DockPanel.SetDock(buttons, Dock.Right);
            var titleRow = new DockPanel();
            titleRow.Children.Add(buttons);
            titleRow.Children.Add(_summary);
            var headerStack = new StackPanel();
            headerStack.Children.Add(titleRow);
            headerStack.Children.Add(_meta);
            var header = new Border { Padding = new Thickness(16, 10, 16, 8), BorderBrush = _palette.BorderBrush,
                BorderThickness = new Thickness(0, 0, 0, 1), Child = headerStack };
            DockPanel.SetDock(header, Dock.Top);

            _banner = new ReportRebindBanner(_vm, _palette);
            _noteHost = new Border();
            _body = new ReportBodyView(_palette);
            var scrolled = new StackPanel();
            scrolled.Children.Add(_banner);
            scrolled.Children.Add(_noteHost);
            scrolled.Children.Add(_body);
            // The bar always keeps its thin overlay track: with Auto, going from a report that fits to one that does not
            // narrows the content and lays a long body out several times (one 32 KiB select went from 1 to 4 body measures).
            _scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Visible, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Padding = new Thickness(16, 10, 16, 14), Content = scrolled, Focusable = false };
            _detail = new DockPanel();
            _detail.Children.Add(header);
            _detail.Children.Add(ReportsScrolling.Smooth(_scroll, 0.26));
            _selectHint = new TextBlock { Text = L.T("reports.detail.selectHint"), Margin = new Thickness(16, 24, 16, 16), Foreground = _palette.TextSecondary,
                TextWrapping = TextWrapping.Wrap };
            var main = new Grid();
            main.Children.Add(_detail);
            main.Children.Add(_selectHint);
            SetColumn(main, 1);
            Children.Add(main);

            _vm.PropertyChanged += OnViewModelChanged;
            _vm.Reports.CollectionChanged += OnReportsChanged;
            Loaded += OnLoaded;
            SyncFilter();
            SyncDelete();
            SyncList();
            SyncDetail();
        }

        internal ReportsPalette Palette => _palette;
        internal ListBox List => _list;
        internal ScrollViewer DetailScroll => _scroll;
        internal ReportBodyView Body => _body;
        internal Button ShareButton => _share;
        internal Button ImportButton => _import;
        internal ReportRebindBanner RebindBanner => _banner;
        internal Border SharedNoteHost => _noteHost;
        internal Button CopyButton => _copy;
        internal Button DeleteButton => _delete;
        internal ToggleButton ActiveFilterButton => _activeFilter;
        internal ToggleButton AllFilterButton => _allFilter;
        internal TextBlock EmptyTextBlock => _empty;
        internal TextBlock SelectHint => _selectHint;
        internal TextBlock SummaryText => _summary;
        internal WrapPanel Meta => _meta;

        internal void CaptureReadingPosition()
        {
            if (_disposed) return;
            _vm.WideReadingPosition = new ReportReadingPosition { SelectedId = _shownDetail?.Report.ReportId,
                Offset = _scroll.VerticalOffset, ListOffset = HistoryChrome.FindScrollViewer(_list)?.VerticalOffset ?? 0 };
            _readingCaptured = true;
        }

        public void Dispose()
        {
            if (_disposed) return;
            if (!_readingCaptured) CaptureReadingPosition();
            _disposed = true;
            _vm.PropertyChanged -= OnViewModelChanged;
            _vm.Reports.CollectionChanged -= OnReportsChanged;
            Loaded -= OnLoaded;
            BindingOperations.ClearAllBindings(_list);
            _list.ItemsSource = null;
            _share.Command = null;
            _import.Command = null;
            _banner.Dispose();
            _copy.Command = null;
            (_copy as IDisposable)?.Dispose();
            _delete.Command = null;
        }

        private ToggleButton FilterButton(string text, ReportFilter filter)
        {
            var button = new ToggleButton { Style = (Style)ReportsStyles.DictionaryFor(_palette)[ReportsStyles.FilterButtonKey], Content = text };
            button.Click += (s, e) => { _vm.Filter = filter; SyncFilter(); };
            return button;
        }

        private TextBlock EmptyText() => new TextBlock
        {
            Margin = new Thickness(16, 24, 16, 16), Foreground = _palette.TextSecondary, TextWrapping = TextWrapping.Wrap, FontSize = 12.5
        };

        private static FrameworkElementFactory RowFactory(ReportsPalette palette)
        {
            var row = new FrameworkElementFactory(typeof(ReportListRow));
            row.SetValue(ReportListRow.PaletteProperty, palette);
            return row;
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            var saved = _vm.WideReadingPosition;
            if (saved == null || saved.SelectedId != _vm.SelectedReport?.ReportId) { ScrollToSelection(true); return; }
            _scroll.ScrollToVerticalOffset(saved.Offset);
            HistoryChrome.FindScrollViewer(_list)?.ScrollToVerticalOffset(saved.ListOffset);
        }

        private void OnViewModelChanged(object sender, PropertyChangedEventArgs e)
        {
            if (_disposed) return;
            switch (e.PropertyName)
            {
                case nameof(ReportsViewModel.Filter): SyncFilter(); break;
                case nameof(ReportsViewModel.EmptyText): SyncList(); break;
                case nameof(ReportsViewModel.SelectedReport): ScrollToSelection(false); SyncDetail(); break;
                case nameof(ReportsViewModel.SelectedDetail): SyncDetail(); break;
                case nameof(ReportsViewModel.IsDeleteConfirmationPending):
                case nameof(ReportsViewModel.DeleteLabel): SyncDelete(); break;
            }
        }

        private void OnReportsChanged(object sender, NotifyCollectionChangedEventArgs e)
        {
            if (!_disposed) { SyncList(); SyncDetail(); }
        }

        private void SyncFilter()
        {
            _activeFilter.IsChecked = _vm.Filter == ReportFilter.ActiveDrawing;
            _allFilter.IsChecked = _vm.Filter == ReportFilter.All;
        }

        private void SyncDelete() => ReportsStyles.SyncDeleteButton(_delete, _vm.IsDeleteConfirmationPending, _vm.DeleteLabel, _palette);

        private void SyncList()
        {
            var empty = _vm.Reports.Count == 0;
            _empty.Text = empty ? _vm.EmptyText : "";
            _empty.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
            _list.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        }

        /// <summary>Rebuilds the detail only for a different detail object; a reload that keeps it keeps the scroll offset.</summary>
        private void SyncDetail()
        {
            var detail = _vm.SelectedDetail;
            _detail.Visibility = detail != null ? Visibility.Visible : Visibility.Collapsed;
            _selectHint.Visibility = detail == null && _vm.Reports.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (ReferenceEquals(detail, _shownDetail)) return;
            var keepPosition = detail != null && detail.Report.ReportId == _shownDetail?.Report.ReportId;
            var offset = _scroll.VerticalOffset;
            _shownDetail = detail;
            _body.SetDetail(detail);
            _noteHost.Child = ReportShareViews.NoteBox(detail, _palette);
            _meta.Children.Clear();
            if (detail == null) return;
            _summary.Text = detail.Summary ?? "";
            _meta.Children.Add(Spaced(ReportsStyles.Pill(detail.Outcome, detail.OutcomeLabel, _palette)));
            foreach (var chip in ReportShareViews.Chips(detail, _palette)) _meta.Children.Add(Spaced(chip));
            AddMeta(detail.TimeText, false);
            AddMeta(detail.DrawingName, false);
            AddMeta(detail.TaskId, true);
            var selfReported = ReportsStyles.SelfReportedChip(L.T("reports.detail.unverifiedShort"), _palette);
            selfReported.ToolTip = L.T("reports.detail.unverified");
            _meta.Children.Add(Spaced(selfReported));
            if (!keepPosition) _scroll.ScrollToTop();
            else
            {
                HistoryChrome.StopWheel(_scroll);
                Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
                {
                    if (!_disposed && ReferenceEquals(_shownDetail, detail)) _scroll.ScrollToVerticalOffset(offset);
                }));
            }
        }

        private void AddMeta(string text, bool mono)
        {
            if (string.IsNullOrEmpty(text)) return;
            if (_meta.Children.Count > 1)
                _meta.Children.Add(Spaced(new TextBlock { Text = "·", Foreground = _palette.Muted, VerticalAlignment = VerticalAlignment.Center }));
            var block = new TextBlock { Text = text, Foreground = _palette.TextSecondary, FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
            if (mono) { block.FontFamily = ReportsStyles.Mono; block.FontSize = 11.5; }
            _meta.Children.Add(Spaced(block));
        }

        private static FrameworkElement Spaced(FrameworkElement element)
        {
            element.Margin = new Thickness(0, 2, 8, 2);
            return element;
        }

        /// <summary>Scrolls to a newly selected report (ShowReport, keyboard, mode switch), not to a reload that kept it.</summary>
        private void ScrollToSelection(bool force)
        {
            var selected = _vm.SelectedReport;
            if (!force && ReferenceEquals(selected, _shownSelection)) return;
            _shownSelection = selected;
            if (selected == null || !IsLoaded) return;
            _list.ScrollIntoView(selected);
        }
    }

    /// <summary>One wide-mode list row; binds to <see cref="ReportListItemViewModel"/>.</summary>
    internal sealed class ReportListRow : Grid
    {
        public static readonly DependencyProperty PaletteProperty = DependencyProperty.Register(
            nameof(Palette), typeof(ReportsPalette), typeof(ReportListRow),
            new PropertyMetadata(ReportsPalette.Light, OnPaletteChanged));

        private readonly Ellipse _dot;
        private readonly TextBlock _summary, _time, _model, _separator, _otherText;
        private readonly Border _other;

        public ReportListRow()
        {
            ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(17) });
            ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var dot = _dot = new Ellipse { Width = 8, Height = 8, VerticalAlignment = VerticalAlignment.Top, HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(0, 5, 0, 0) };
            dot.SetBinding(AutomationProperties.NameProperty, new Binding(nameof(ReportListItemViewModel.OutcomeLabel)));
            Children.Add(dot);
            var summary = _summary = new TextBlock { FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis,
                LineHeight = 17, LineStackingStrategy = LineStackingStrategy.BlockLineHeight, MaxHeight = 34 };
            summary.SetBinding(TextBlock.TextProperty, new Binding(nameof(ReportListItemViewModel.Summary)));
            var meta = new WrapPanel { Margin = new Thickness(0, 3, 0, 0) };
            var time = _time = MetaText();
            time.SetBinding(TextBlock.TextProperty, new Binding(nameof(ReportListItemViewModel.TimeText)));
            var model = _model = MetaText();
            model.SetBinding(TextBlock.TextProperty, new Binding(nameof(ReportListItemViewModel.DrawingName)));
            _otherText = new TextBlock { Text = L.T("reports.list.otherDrawing"), FontSize = 10 };
            var other = _other = new Border { BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(3),
                Padding = new Thickness(4, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center, Tag = "OtherModel", Child = _otherText };
            other.SetBinding(VisibilityProperty, new Binding(nameof(ReportListItemViewModel.IsOtherDrawing)) { Converter = new BooleanToVisibilityConverter() });
            meta.Children.Add(time);
            _separator = new TextBlock { Text = "·", FontSize = 11.5, Margin = new Thickness(0, 0, 4, 0) };
            meta.Children.Add(_separator);
            meta.Children.Add(model);
            meta.Children.Add(other);
            var text = new StackPanel();
            text.Children.Add(summary);
            text.Children.Add(meta);
            SetColumn(text, 1);
            Children.Add(text);
            ApplyPalette(ReportsPalette.Light);
        }

        /// <summary>Light or Dark: set by the list's item template.</summary>
        public ReportsPalette Palette
        {
            get => (ReportsPalette)GetValue(PaletteProperty);
            set => SetValue(PaletteProperty, value);
        }

        private static void OnPaletteChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is ReportListRow row) row.ApplyPalette(e.NewValue as ReportsPalette ?? ReportsPalette.Light);
        }

        private void ApplyPalette(ReportsPalette p)
        {
            _dot.SetBinding(Shape.FillProperty, new Binding(nameof(ReportListItemViewModel.Outcome))
                { Converter = OutcomeDotConverter.Instance, ConverterParameter = p });
            _summary.Foreground = p.Text;
            _time.Foreground = p.TextSecondary;
            _model.Foreground = p.TextSecondary;
            _separator.Foreground = p.Muted;
            _other.BorderBrush = p.BorderStrongBrush;
            _otherText.Foreground = p.TextSecondary;
        }

        private static TextBlock MetaText() => new TextBlock { FontSize = 11.5, Margin = new Thickness(0, 0, 4, 0),
            TextTrimming = TextTrimming.CharacterEllipsis };
    }
}
