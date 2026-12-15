using System;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Bimwright.Dwg.Plugin;
using Bimwright.Dwg.Plugin.Localization;
using Bimwright.Dwg.Plugin.Views.Settings;
using Bimwright.Dwg.Plugin.Views.Toast;
using Newtonsoft.Json.Linq;

/// <summary>
/// Q11-Toast: the real Settings window drives the toast appearance through the real notifier and settings file.
/// Theme saves at once, opacity previews live and saves on release (and on close), failures show inline and retry.
/// </summary>
internal static class SettingsAppearanceVisualTests
{
    internal static void Run()
    {
        CheckThemeAndOpacity();
        CheckToastTabAndDragSaveFeedback();
    }

    private static void CheckThemeAndOpacity()
    {
        var previousPath = PluginSettings.FilePathOverride;
        var previousNotifier = App.ToastNotifier;
        var previousEnabled = App.ToastEnabled;
        var sandbox = Path.Combine(Path.GetTempPath(), "dwg-toast-appearance-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(sandbox);
        var path = Path.Combine(sandbox, "settings.json");
        File.WriteAllText(path, "{\"toastTheme\":\"auto\",\"toastOpacity\":84,\"unrelated\":true}");
        PluginSettings.FilePathOverride = path;
        App.SetToastEnabled(true);
        var host = new McpToastHost();
        host.SetHostDispatcher(Dispatcher.CurrentDispatcher);
        App.ToastNotifier = new McpToastNotifier(host, () => App.ToastEnabled);
        var window = new SettingsWindow();
        try
        {
            var theme = window.ToastThemeChoice;
            var opacity = window.ToastOpacitySlider;
            var note = window.AppearanceNote;
            if ((string)theme.SelectedValue != "light" || host.ToastTheme != "light")
                throw new Exception("A saved \"auto\" theme must read as Light in Settings and the toast.");
            if (opacity.Value != 84 || opacity.Minimum != 70 || opacity.Maximum != 100 || opacity.TickFrequency != 2 || host.GlassOpacity != 84)
                throw new Exception("The opacity slider must show the saved 84% on a 70-100% scale in 2% steps.");

            theme.SelectedValue = "dark";
            var saved = JObject.Parse(File.ReadAllText(path));
            if (host.ToastTheme != "dark" || saved.Value<string>("toastTheme") != "dark" || !saved.Value<bool>("unrelated")
                || !string.IsNullOrEmpty(note.Text))
                throw new Exception("Choosing Dark must apply to the toast and save at once, keeping other settings.");

            opacity.Value = 76;
            if (host.GlassOpacity != 76 || JObject.Parse(File.ReadAllText(path)).Value<int>("toastOpacity") != 84)
                throw new Exception("Moving the slider must preview the opacity live without saving it yet.");
            Release(opacity);
            if (JObject.Parse(File.ReadAllText(path)).Value<int>("toastOpacity") != 76 || !string.IsNullOrEmpty(note.Text))
                throw new Exception("Releasing the slider must save the opacity once.");

            File.WriteAllText(path, "[broken");
            opacity.Value = 72;
            Release(opacity);
            if (File.ReadAllText(path) != "[broken" || host.GlassOpacity != 72 || note.Text != L.T("toast.status.saveFailed"))
                throw new Exception("A failed opacity save must keep the file, keep the live value and show the inline note.");
            theme.SelectedValue = "light";
            if (File.ReadAllText(path) != "[broken" || host.ToastTheme != "light" || note.Text != L.T("toast.status.saveFailed"))
                throw new Exception("A failed theme save must keep the file, keep the live theme and show the inline note.");

            File.WriteAllText(path, "{\"unrelated\":true}");
            opacity.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, new FakeSource(), Environment.TickCount, Key.Right)
                { RoutedEvent = UIElement.KeyUpEvent });
            saved = JObject.Parse(File.ReadAllText(path));
            if (saved.Value<int>("toastOpacity") != 72 || !string.IsNullOrEmpty(note.Text))
                throw new Exception("The next commit must retry the failed opacity save and clear the note.");

            opacity.Value = 90; // moved but not released: closing the window still saves it
        }
        finally
        {
            typeof(SettingsWindow).GetMethod("RevertIdle", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(window, null);
            window.Close();
            host.Shutdown();
            App.SetToastEnabled(previousEnabled);
            App.ToastNotifier = previousNotifier;
            PluginSettings.FilePathOverride = previousPath;
        }
        try
        {
            if (JObject.Parse(File.ReadAllText(path)).Value<int>("toastOpacity") != 90)
                throw new Exception("Closing Settings must save an opacity the slider was not released on.");
        }
        finally
        {
            File.Delete(path);
            Directory.Delete(sandbox);
        }
        Console.WriteLine("PASS: Settings Appearance saves Light/Dark at once, opacity previews live and saves on release or close, failures show inline and retry");
    }

    private static void CheckToastTabAndDragSaveFeedback()
    {
        var previousPath = PluginSettings.FilePathOverride;
        var previousNotifier = App.ToastNotifier;
        var sandbox = Path.Combine(Path.GetTempPath(), "dwg-toast-dragsave-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(sandbox);
        var path = Path.Combine(sandbox, "settings.json");
        File.WriteAllText(path, "{\"unrelated\":true}");
        PluginSettings.FilePathOverride = path;
        var host = new McpToastHost();
        host.SetHostDispatcher(Dispatcher.CurrentDispatcher);
        App.ToastNotifier = new McpToastNotifier(host, () => true);
        var window = new SettingsWindow();
        try
        {
            var tabs = Field<TabControl>(window, "_tabs");
            if (ReferenceEquals(tabs.SelectedItem, Field<TabItem>(window, "_toastTab")))
                throw new Exception("Settings must open on its first tab unless the toast asks for the Toast tab.");
            window.SelectToastTab();
            if (!ReferenceEquals(tabs.SelectedItem, Field<TabItem>(window, "_toastTab")))
                throw new Exception("The toast's gear must select the Toast tab.");

            var position = Field<ToastPositionControls>(window, "_position");
            var feedback = Field<TextBlock>(position, "_feedback");
            var save = typeof(McpToastHost).GetMethod("SaveDraggedPosition", BindingFlags.Instance | BindingFlags.NonPublic);
            File.WriteAllText(path, "[broken");
            save.Invoke(host, new object[] { new ToastPositionOptions(offsetX: 40, offsetY: 30) });
            WaitUntil(() => feedback.Text == L.T("toast.status.saveFailed"), 3000);
            if (feedback.Text != L.T("toast.status.saveFailed") || File.ReadAllText(path) != "[broken")
                throw new Exception("A failed drag-release save must show the inline note in open Settings.");

            File.WriteAllText(path, "{\"unrelated\":true}");
            save.Invoke(host, new object[] { new ToastPositionOptions(offsetX: 50, offsetY: 30) });
            WaitUntil(() => string.IsNullOrEmpty(feedback.Text), 3000);
            if (!string.IsNullOrEmpty(feedback.Text) || PluginSettings.LoadToastPosition().OffsetX != 50)
                throw new Exception("A later successful drag save must clear the note.");

            // The card was dragged after Settings opened: turning drag off must keep that dragged offset.
            var drag = System.Linq.Enumerable.Single(System.Linq.Enumerable.OfType<CheckBox>(position.Children));
            drag.IsChecked = false;
            var after = PluginSettings.LoadToastPosition();
            if (after.DragEnabled || !after.HasOffset || after.OffsetX != 50 || after.OffsetY != 30)
                throw new Exception("A Settings change after a drag must start from the dragged position, not the one Settings opened with.");
        }
        finally
        {
            typeof(SettingsWindow).GetMethod("RevertIdle", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(window, null);
            window.Close();
            host.Shutdown();
            App.ToastNotifier = previousNotifier;
            PluginSettings.FilePathOverride = previousPath;
            File.Delete(path);
            Directory.Delete(sandbox);
        }
        Console.WriteLine("PASS: the gear selects the Toast tab; open Settings shows a failed or recovered drag-release save and keeps the dragged offset");
    }

    private static void Release(Slider slider) =>
        slider.RaiseEvent(new DragCompletedEventArgs(0, 0, false) { RoutedEvent = Thumb.DragCompletedEvent });

    private static void WaitUntil(Func<bool> condition, int maxMilliseconds)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (!condition() && watch.ElapsedMilliseconds < maxMilliseconds)
        {
            var frame = new DispatcherFrame();
            var timer = new DispatcherTimer(TimeSpan.FromMilliseconds(20), DispatcherPriority.Background, (_, __) => frame.Continue = false,
                Dispatcher.CurrentDispatcher);
            timer.Start();
            Dispatcher.PushFrame(frame);
            timer.Stop();
        }
    }

    private static T Field<T>(object instance, string name) =>
        (T)instance.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).GetValue(instance);

    private sealed class FakeSource : PresentationSource
    {
        protected override CompositionTarget GetCompositionTargetCore() => null;
        public override Visual RootVisual { get; set; }
        public override bool IsDisposed => false;
    }
}
