using System.Windows;
using System.Windows.Controls;

namespace EverDefault.Next.Desktop;

public partial class MainWindow
{
    private NextPreferences _preferences;
    private TrayController? _tray;
    private bool _exit;
    private DateTime _lastNotification;
    private Guid? _notificationTarget;
    private long _notified;

    private void ApplyPreferences(NextPreferences preferences)
    {
        _preferences = preferences;
        if (_dark != preferences.DarkMode) SetTheme(preferences.DarkMode);
        if (!preferences.Notifications && !preferences.CloseToTray && !preferences.HideOnLogin)
        {
            _tray?.Dispose();
            _tray = null;
            return;
        }
        try
        {
            _tray ??= new TrayController(
                () => Dispatcher.InvokeAsync(ShowFromTray),
                () => Dispatcher.InvokeAsync(() =>
                {
                    if (_busy) { ShowFromTray(); return; }
                    _exit = true;
                    Close();
                }));
        }
        catch (Exception ex) { Status.Text = "托盘不可用   ·   " + ex.Message; }
    }

    internal void Reopen()
    {
        if (_closed) return;
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    private async void ShowFromTray()
    {
        if (_closed) return;
        Reopen();
        if (_notificationTarget is not Guid target || _busy || Editing) return;
        _notificationTarget = null;
        // Login can start hidden without ever opening a library. Follow the
        // alert to the running version, never to a newer unactivated draft.
        if (_report == null && _worker?.Version is string version)
            await OpenEdition(version);
        if (_closed || Editing) return;
        if (Live && SourceRule(target) != null) SelectRule(target);
        else RuntimeTab.IsChecked = true;
    }

    private void OnPreferences(object sender, RoutedEventArgs args) => SettingsTab.IsChecked = true;

    private void OnSettingsSaved(NextPreferences preferences)
    {
        Status.Text = "已保存桌面设置。";
        ApplyPreferences(preferences);
        if (preferences.Updates.Cadence == UpdateCadence.Off)
            UpdateAvailable.Visibility = Visibility.Collapsed;
    }

    internal static long NotificationBaseline(WorkerStatus? previous, WorkerStatus state, long notified, bool atLogin)
    {
        // An ordinary reconnect must not repeat the worker's history. A newly
        // started login worker may already have checked the first few rules.
        if (atLogin && previous == null) return 0;
        return state.Version != previous?.Version || state.AlertSequence < notified ? state.AlertSequence : notified;
    }

    private void ShowOverview(WorkerStatus? previous, WorkerStatus? state, bool atLogin)
    {
        if (state?.Version == null)
        {
            _notificationTarget = null;
            HomeSummary.Text = "从这里添加规则，保存后可在规则库直接启用观察或保护。";
            return;
        }
        var recent = state.Recent.FirstOrDefault();
        var last = recent == null ? "" : "    ·    最近检查 " + recent.CheckedUtc.ToLocalTime().ToString("HH:mm:ss");
        HomeSummary.Text = $"{SideMode.Text}    ·    {state.Rules} 条规则    ·    已检查 {state.Checks} 次{last}";
        if (state.Version != previous?.Version || state.AlertSequence < _notified) _notificationTarget = null;
        _notified = NotificationBaseline(previous, state, _notified, atLogin);
        if (!_preferences.Notifications || _tray == null) { _notified = state.AlertSequence; return; }
        if (state.AlertSequence == _notified || state.LastAlert is not { } notification ||
            DateTime.UtcNow - _lastNotification < TimeSpan.FromSeconds(15)) return;
        var delta = state.AlertSequence - _notified;
        _notified = state.AlertSequence;
        _lastNotification = DateTime.UtcNow;
        _notificationTarget = notification.RuleId;
        var message = notification.Repaired ? "已修复并核实应用偏好" :
            notification.Success ? "发现设置变化" : "有规则未能完成检查";
        if (delta > 1) message = $"共 {delta} 条新动态，最近一次" + message;
        try { _tray.Notify("EverDefault Next", message + "。点击查看详情。"); }
        catch (Exception) { Status.Text = "无法显示通知，可在活动记录中查看。"; }
    }

    private bool ConfirmDisarm() => !(_worker?.Protection?.Armed.Length > 0) ||
        Confirm("这会停止全部主动保护并清除已记住的授权。恢复观察后，需重新授权才能写入。是否继续？");

    private void ShowPause()
    {
        var state = _worker;
        var items = state?.RulePauses;
        var all = state?.Paused == true;
        var paused = all || items?.Count > 0;
        PauseBanner.Visibility = paused ? Visibility.Visible : Visibility.Collapsed;
        if (!paused) return;
        var end = all ? state!.PauseUntilUtc : items!.Values.Min();
        var seconds = end == null ? 0 : Math.Max(0, Math.Ceiling((end.Value - DateTime.UtcNow).TotalSeconds));
        var left = TimeSpan.FromSeconds(seconds);
        var text = all ? "全局观察已暂停" : $"{items!.Count} 条规则已暂停";
        if (end != null)
            text += $"   ·   {(!all && items!.Count > 1 ? "最近一条" : "")}将在 {(long)left.TotalMinutes} 分 {left.Seconds:D2} 秒后恢复观察";
        Countdown.Text = text;
        ResumeBanner.Content = all ? "继续观察" : "查看暂停项";
    }

    private async void OnResumeBanner(object sender, RoutedEventArgs args)
    {
        if (_worker?.Paused == true) { CommandWorker(PauseWorker, args); return; }
        if (_worker?.Version is not string id || _worker.RulePauses is not { Count: > 0 } items) return;
        var selected = items.MinBy(pair => pair.Value).Key;
        if (!Live) await OpenEdition(id);
        if (Live) SelectRule(selected);
    }

    private void OnCommands(object sender, RoutedEventArgs args)
    {
        if (_busy) return;
        var revision = _worker?.Revision;
        var choices = new List<CommandChoice>
        {
            new("主页", () => HomeTab.IsChecked = true),
            new("后台与保护", () => RuntimeTab.IsChecked = true),
            new("Windows 服务部署", () => OnServices(this, args)),
            new("本机副本", () => StorageTab.IsChecked = true),
            new("设置", () => OnPreferences(this, args)),
            new("活动记录", () => ActivityTab.IsChecked = true),
            new("打开最新版本", () => OnLatest(this, args)),
            new("打开 JSON 备份", () => OnOpenFile(this, args)),
            new("添加规则", () => OnAdd(this, args)),
            new("选择当前默认应用", () => OnAdopt(this, args)),
            new("资源管理器入口 · 扫描、移除和恢复", () => OnExplorer(this, args)),
            new("Windows 默认应用设置", () => OpenDefaults(this, args))
        };
        if (ReviewDefaults.Visibility == Visibility.Visible && _report != null)
            choices.Add(new("核对默认应用与导出策略", () => OnReviewDefaults(this, args)));
        if (_worker?.Version != null)
        {
            choices.Add(new("查看活动版本", () => OpenActiveRules(this, args)));
            choices.Add(new(_worker.Paused ? "继续观察" : "暂停观察", () => CommandWorker(PauseWorker, args)));
            if (!_worker.Paused)
            {
                choices.Add(new("全局暂停 1 小时", () => CommandWorker(PauseHour, args)));
                choices.Add(new("立即检查", () => CommandWorker(CheckWorker, args)));
            }
        }
        if (_report != null)
        {
            choices.Add(new("导出 JSON 规则", () => OnExportJson(this, args)));
            choices.Add(new("导出检查报告", () => OnExport(this, args)));
            foreach (var row in _report.Rows)
                choices.Add(new($"规则    ·    {row.Name}    ·    {row.Target}", () => SelectRule(row.Id)));
        }
        var dialog = new CommandWindow(choices) { Owner = this };
        if (dialog.ShowDialog() != true) return;
        if (_worker?.Revision != revision)
        {
            Status.Text = "后台状态已变化，请重新选择命令。";
            return;
        }
        dialog.Selection?.Run();
    }
}
