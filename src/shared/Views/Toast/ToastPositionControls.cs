using System;
using System.Windows;
using System.Windows.Controls;
using Bimwright.Dwg.Plugin.Localization;

namespace Bimwright.Dwg.Plugin.Views.Toast
{
    internal sealed class ToastPositionControls : StackPanel
    {
        private readonly TextBlock _feedback;

        internal ToastPositionControls(Func<ToastPositionOptions> read, Func<ToastPositionOptions, bool> save)
        {
            var options = read();
            var horizontal = new ComboBox { Width = 180, HorizontalAlignment = HorizontalAlignment.Left };
            horizontal.Items.Add(L.T("settings.toast.left"));
            horizontal.Items.Add(L.T("settings.toast.right"));
            horizontal.SelectedIndex = options.Right ? 1 : 0;
            var vertical = new ComboBox { Width = 180, HorizontalAlignment = HorizontalAlignment.Left };
            vertical.Items.Add(L.T("settings.toast.top"));
            vertical.Items.Add(L.T("settings.toast.bottom"));
            vertical.SelectedIndex = options.Bottom ? 1 : 0;
            var drag = new CheckBox { Content = L.T("settings.toast.drag"), IsChecked = options.DragEnabled };
            var reset = new Button { Content = L.T("settings.toast.reset"), HorizontalAlignment = HorizontalAlignment.Left };
            var feedback = _feedback = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = McpToastTheme.Error };
            // Drag is on by default, so the card may have moved since this tab opened: start from the current options.
            void Apply(ToastPositionOptions value) => ShowSaveResult(save(value));
            horizontal.SelectionChanged += (_, __) => Apply(read().WithCorner(horizontal.SelectedIndex == 1, vertical.SelectedIndex == 1));
            vertical.SelectionChanged += (_, __) => Apply(read().WithCorner(horizontal.SelectedIndex == 1, vertical.SelectedIndex == 1));
            drag.Checked += (_, __) => Apply(read().WithDrag(true));
            drag.Unchecked += (_, __) => Apply(read().WithDrag(false));
            reset.Click += (_, __) => Apply(read().WithOffset(null, null));
            Children.Add(new TextBlock { Text = L.T("settings.toast.horizontal"), Margin = new Thickness(0, 12, 0, 4) });
            Children.Add(horizontal);
            Children.Add(new TextBlock { Text = L.T("settings.toast.vertical"), Margin = new Thickness(0, 8, 0, 4) });
            Children.Add(vertical);
            Children.Add(drag);
            Children.Add(reset);
            Children.Add(feedback);
        }

        /// <summary>Shows a failed save (a Settings change or a toast drag release), or clears the note.</summary>
        internal void ShowSaveResult(bool saved)
        {
            _feedback.Text = saved ? string.Empty : L.T("toast.status.saveFailed");
        }
    }
}
