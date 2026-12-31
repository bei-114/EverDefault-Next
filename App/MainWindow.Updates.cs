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
        bool shortcut = login && SettingsView.HasCurrentLoginShortcut();
        if (!DesktopSession.StartInTray(login, _preferences, shortcut, _tray?.IsAvailable == true))
            Show();
        // A hidden desktop does not receive Window.Loaded.
        _refresh.Start();
        _ = OpenWorkspaceAtStartupAsync(login, shortcut);
        _updateTimer.Tick += async (_, _) => await CheckUpdatesAsync();
        _updateTimer.Start();
        _ = CheckUpdatesAsync();
    }

    private async Task OpenWorkspaceAtStartupAsync(bool login, bool shortcut)
    {
        await ResumeAtLoginAsync(login, shortcut);
        if (_closed || _exit) return;
        if (_worker == null && !_busy && !Editing) await PollAsync();
        var state = _worker;
        var generation = _connection.Generation;
        bool CanOpen() => !_closed && !_exit && !_busy && !Editing && _report == null &&
            HomeTab.IsChecked == true && _connection.LoginBlock == null && _worker?.ScopeBlocked != true &&
            generation == _connection.Generation && state?.Version == _worker?.Version;
        if (!CanOpen()) return;
        try
        {
            var result = await Task.Run(() => ReadWorkspace(state));
            if (!CanOpen()) return;
            UpdateVersions(result.editions, result.id);
            if (result.id != null) ShowEdition(result.id, result.report!);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (CanOpen()) Status.Text = "无法打开我的规则，请检查备份与历史。 " + ex.Message;
        }
    }

    private async Task ResumeAtLoginAsync(bool login, bool shortcut)
    {
        using var probe = _connection.TryBeginProbe();
        if (probe == null) return;
        bool observe = _preferences.ResumeObservationOnLogin;
        bool StillIdle() => !_closed && !_exit && !_busy && probe.IsCurrent && _child == null && _worker == null;
        async Task Connect()
        {
            var status = await Send(new(WorkerAction.Status));
            if (StillIdle()) Display(status);
        }
        async Task<bool> Eligible()
        {
            var decision = await Task.Run(() =>
            {
                var environment = EntryPoint.UserEnvironment();
                var scope = environment.Scope;
                return DesktopSession.DecideLogin(WindowsEnvironment.Root, environment.Values != null, scope,
                    root => RememberedGrants.CanResumeAtLogin(root, observe, environment.SystemVersion,
                        scope.SplitDefaults, scope.ScopeRevision));
            });
            if (StillIdle() && decision.BlockReason is { } reason)
            {
                _connection.ReportLoginBlock(reason);
                Display(null);
            }
            return decision.Start;
        }

        try
        {
            if (!await DesktopSession.NeedsLoginWorkerAsync(login, shortcut, Connect, Eligible, StillIdle)) return;
            // The user may have disabled startup or issued a command while we waited.
            if (!SettingsView.HasCurrentLoginShortcut() || !StillIdle() ||
                (observe && !NextPreferences.Load().ResumeObservationOnLogin)) return;
            await StartBackgroundAsync(atLogin: true);
            if (!_closed && _worker?.Protection is { } protections)
            {
                int count = protections.Armed.Intersect(protections.Remembered).Count();
                Status.Text = count > 0 ? $"已在登录时恢复 {count} 条保护。" :
                    observe && _worker is { Version: not null, Paused: false } && protections.Armed.Length == 0
                    ? "已在登录时恢复只读观察。没有启用主动保护。" :
                    "后台已连接，未恢复主动保护。请到「后台与保护」查看原因。";
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (StillIdle()) Status.Text = "未能确认登录时的后台状态，请在「后台与保护」中检查。";
        }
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
