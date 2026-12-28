using System;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;

namespace Bimwright.Dwg.Plugin.Views.Update;

/// <summary>
/// Plugin glue for the release check. Nothing happens while MCP is off, whatever the reason (MCPSTOP, auto-start off,
/// a failed start): someone who does not use dwg-mcp is not asked to update it. The switch in Settings and the hourly
/// timer only mark that a check is due; <see cref="OnIdle"/> decides whether it runs and when its answer is shown.
/// </summary>
internal sealed class ReleaseNoticeCoordinator
{
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromHours(1) };
    private readonly string _currentText;
    private readonly Version _currentVersion;
    private readonly Func<bool> _mainWindowReady;
    private readonly Action<Window> _show;
    private readonly Func<TimeSpan, CancellationToken, Task<StableRelease>> _runCheck;
    private CancellationTokenSource _cancellation;
    private Task<StableRelease> _check;
    private ReleaseNoticeWindow _window;
    private string _shownVersion;
    private bool _due;

    /// <param name="mainWindowReady">Whether AutoCAD's main window exists, so the notice can belong to it.</param>
    /// <param name="show">Shows the notice as a modeless window of AutoCAD.</param>
    /// <param name="check">Asks for the latest release at most once per interval; null asks GitHub.</param>
    internal ReleaseNoticeCoordinator(Func<bool> mainWindowReady, Action<Window> show,
        Func<TimeSpan, CancellationToken, Task<StableRelease>> check = null)
    {
        _mainWindowReady = mainWindowReady;
        _show = show;
        var assembly = typeof(ReleaseNoticeCoordinator).Assembly;
        var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        _currentText = informational?.Split('+')[0] ?? assembly.GetName().Version?.ToString(3);
        var version = _currentText?.Split('-')[0];
        if (version != null && StableRelease.TryVersion(version, out _currentVersion))
            _runCheck = check ?? GitHubCheck(new ReleaseMetadataClient(version));
        _timer.Tick += (_, __) => _due = true;
    }

    /// <summary>The release-check.txt and release-skip.txt files stay next to settings.json.</summary>
    private static string StatePath(string name) => Path.Combine(Path.GetDirectoryName(PluginSettings.FilePath), name);

    internal void SetEnabled(bool enabled)
    {
        if (enabled && PluginSettings.IsUpdateCheckDisabled())
            enabled = false;

        if (enabled)
        {
            if (_timer.IsEnabled || _runCheck == null) return;
            _timer.Start();
            _due = true;
            return;
        }

        _timer.Stop();
        _due = false;
        if (_check != null)
        {
            var cancellation = _cancellation;
            cancellation.Cancel();
            _ = _check.ContinueWith(_ => cancellation.Dispose(), TaskScheduler.Default);
            _check = null;
            _cancellation = null;
        }
        try { _window?.Close(); }
        catch (Exception ex) { PluginLog.Debug("Release notice close failed: " + ex.GetType().Name); }
    }

    /// <summary>
    /// Triggered when the user opens History or Reports: refreshes with a 4-hour
    /// cooldown if MCP runs, notifications are enabled and no notice is already shown.
    /// </summary>
    internal void TriggerFromUi(bool mcpRunning)
    {
        if (!mcpRunning || _runCheck == null || _window != null || !PluginSettings.LoadReleaseNotifications()) return;
        StartCheck(ReleaseNoticeCheck.InteractiveInterval);
    }

    private void StartCheck(TimeSpan interval)
    {
        if (_check != null) return;
        _due = false;
        _cancellation = new CancellationTokenSource();
        _check = _runCheck(interval, _cancellation.Token);
    }

    private static Func<TimeSpan, CancellationToken, Task<StableRelease>> GitHubCheck(ReleaseMetadataClient metadata) =>
        (interval, ct) => Task.Run(async () =>
        {
            if (!PluginSettings.LoadReleaseNotifications()) return null;
            try
            {
                var release = await ReleaseNoticeCheck.CheckAsync(StatePath("release-check.txt"), metadata.GetLatestAsync, ct, interval).ConfigureAwait(false);
                return PluginSettings.LoadReleaseNotifications() ? release : null;
            }
            catch (OperationCanceledException) { return null; }
            catch (Exception ex)
            {
                PluginLog.Debug("Release check unavailable: " + ex.GetType().Name);
                return null;
            }
        });

    // AutoCAD's Idle event is on the UI thread; network and cache access stay on the worker.
    // An answer that arrives while MCP is off is kept until MCP runs again.
    internal void OnIdle(bool mcpRunning)
    {
        if (!mcpRunning) return;
        if (PluginSettings.IsUpdateCheckDisabled())
        {
            SetEnabled(false);
            return;
        }
        if (_check == null)
        {
            if (_due) StartCheck(ReleaseNoticeCheck.Interval);
            return;
        }
        if (!_check.IsCompleted || !_mainWindowReady()) return;

        var release = _check.Status == TaskStatus.RanToCompletion ? _check.Result : null;
        _cancellation.Dispose();
        _cancellation = null;
        _check = null;
        if (release == null || release.VersionText == _shownVersion || release.Version < _currentVersion
            || (release.Version == _currentVersion && !_currentText.Contains("-"))) return;

        var skipPath = StatePath("release-skip.txt");
        if (ReleaseNoticeCheck.IsSkipped(skipPath, release.VersionText)) return;

        try
        {
            _window?.Close();
            var window = new ReleaseNoticeWindow(_currentText, release, skipPath);
            _window = window;
            window.Closed += (_, __) => _window = null;
            _show(window);
            _shownVersion = release.VersionText;
        }
        catch (Exception ex)
        {
            try { _window?.Close(); } catch { }
            _window = null;
            PluginLog.Debug("Release notice unavailable: " + ex.GetType().Name);
        }
    }
}
