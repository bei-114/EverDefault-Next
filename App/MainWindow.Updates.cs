using System.Windows;
using System.Windows.Threading;

namespace EverDefault.Next.Desktop;

public partial class MainWindow
{
    private readonly DispatcherTimer _updateTimer = new() { Interval = TimeSpan.FromMinutes(5) };
    private CancellationTokenSource? _updateRequest;

    internal void StartDesktop(bool login)
    {
        ApplyPreferences(_preferences);
        bool shortcut = login && _preferences.HideOnLogin && SettingsView.CanHideOnLogin();
        if (!DesktopSession.StartInTray(login, _preferences, shortcut, _tray?.IsAvailable == true))
            Show();
        // A hidden login never starts a worker or grants repair permissions.
        // Its notification and update timers cannot depend on Window.Loaded.
        _refresh.Start();
        RefreshWorker(this, new RoutedEventArgs());
        _updateTimer.Tick += async (_, _) => await CheckUpdatesAsync();
        _updateTimer.Start();
        _ = CheckUpdatesAsync();
    }

    private async Task CheckUpdatesAsync()
    {
        var start = DateTime.UtcNow;
        if (_closed || (IsVisible && SettingsTab.IsChecked == true) ||
            _updateRequest != null || !_preferences.Updates.IsDue(start)) return;

        using var request = new CancellationTokenSource();
        _updateRequest = request;
        try
        {
            // Recheck consent on disk, claim a single attempt and persist a
            // retry deadline before contacting the fixed public release feed.
            var pending = NextPreferences.TryBeginUpdate(start);
            if (pending == null) return;
            _preferences = pending;
            SettingsPage.TrackSave(pending);
            ReleaseResult? result = null;
            try { result = await ReleaseCheck.CheckAsync(NextPreferences.CurrentVersion, request.Token); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { /* Persist the failure for backoff. */ }
            if (_closed || request.IsCancellationRequested) return;
            var saved = NextPreferences.FinishUpdate(start, DateTime.UtcNow, result, out bool notify);
            if (saved == null) return;
            _preferences = saved;
            SettingsPage.TrackSave(saved);
            if (result == null) return;
            UpdateAvailable.Visibility = result.UpdateAvailable ? Visibility.Visible : Visibility.Collapsed;
            if (!result.UpdateAvailable) return;
            UpdateAvailable.Content = $"发现新版 {result.Latest}    ·    打开设置查看发行版";
            if (notify && saved.Notifications && _tray?.IsAvailable == true)
            {
                _notificationTarget = null;
                _tray.Notify("EverDefault Next", $"发现新版 {result.Latest}。可在设置中查看发布页。");
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!_closed) Status.Text = "无法完成自动更新检查，请在设置中手动检查。";
        }
        finally { _updateRequest = null; }
    }
}
