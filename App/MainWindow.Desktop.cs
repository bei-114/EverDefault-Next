using System.Windows;
using System.Windows.Controls;

namespace EverDefault.Next.Desktop;

public partial class MainWindow
{
    private NextPreferences _preferences;
    private TrayController? _tray;
    private bool _exit;
    private DateTime _lastNotification;
    private DateTime _retryTrayUtc;
    private Guid? _notificationTarget;
    private readonly AlertCursor _alerts = new();

    private void ApplyPreferences(NextPreferences preferences)
    {
        _preferences = preferences;
        DefaultMode.Text = preferences.SplitDefaults ? "与 2.x 分工" : "仅观察";
        DefaultHint.Text = preferences.SplitDefaults
            ? "Next 只保存默认应用供手动核对，分工期间不会检查或提醒。"
            : "记住当前打开文件或链接的应用。关联变了会提醒你，可前往 Windows 设置改回。";
        EmptyHint.Text = preferences.SplitDefaults ? DefaultHint.Text :
            "选一个文件类型，记住现在用来打开它的应用。以后关联变了，Next 会提醒你。";
        if (_dark != preferences.DarkMode) SetTheme(preferences.DarkMode);
        if (!preferences.Notifications && !preferences.CloseToTray && !preferences.HideOnLogin)
        {
            _tray?.Dispose();
            _tray = null;
            return;
        }
        EnsureTray();
    }

    private void EnsureTray()
    {
        if (_tray != null || DateTime.UtcNow < _retryTrayUtc) return;
        try
        {
            _tray = new TrayController(
                () => Dispatcher.InvokeAsync(Reopen),
                () => Dispatcher.InvokeAsync(() =>
                {
                    if (_busy) { Reopen(); return; }
                    _exit = true;
                    Close();
                }), () => Dispatcher.InvokeAsync(ShowFromTray));
        }
        catch (Exception ex)
        {
            _retryTrayUtc = DateTime.UtcNow.AddSeconds(30);
            Status.Text = "托盘不可用   ·   " + ex.Message;
        }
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
        if (_busy || Editing) return;
        if (_worker is { Version: null, ScopeBlocked: true } || _connection.LoginBlock != null)
        {
            RuntimeTab.IsChecked = true;
            return;
        }
        if (_notificationTarget is not Guid target) return;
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
        SetLibraryAction();
        SetItemControls(Rules.SelectedItem as RulePreview);
        ShowProtectionDetail(Rules.SelectedItem as RulePreview);
        if (preferences.Updates.Cadence == UpdateCadence.Off)
            UpdateAvailable.Visibility = Visibility.Collapsed;
    }

    private void ShowOverview(WorkerStatus? previous, WorkerStatus? state, bool atLogin)
    {
        bool enabled = _preferences.Notifications;
        if (enabled) EnsureTray();
        bool ready = enabled && DateTime.UtcNow >= _retryTrayUtc && _tray?.IsAvailable == true;
        _alerts.ReportBlock(state, enabled, ready, () => TryNotify(_connection.LoginBlock != null
            ? "登录时未恢复。请点击查看分工设置或规则冲突。"
            : "观察和保护已停止。请核对 2.x 规则和分工设置。点击查看原因。"),
            loginBlocked: _connection.LoginBlock != null);
        var (clear, delta) = _alerts.Read(state, atLogin && previous == null,
            enabled, ready && DateTime.UtcNow - _lastNotification >= TimeSpan.FromSeconds(15), NotifyRule);
        if (clear) _notificationTarget = null;
        if (state?.Version == null)
        {
            HomeSummary.Text = state is { ScopeBlocked: true }
                ? "观察和保护已停止   ·   " + (state.Notice ?? "请检查 2.x 规则和分工设置。")
                : state?.Notice ?? _connection.LoginBlock ?? RuleWorkspace.Introduction;
            return;
        }
        var recent = state.Recent.FirstOrDefault();
        var last = recent == null ? "" : "    ·    最近检查 " + recent.CheckedUtc.ToLocalTime().ToString("HH:mm:ss");
        var scope = state.SplitDefaults ? $"分工跳过 {state.ExcludedDefaults} 条" : $"{state.Rules} 条规则";
        HomeSummary.Text = $"{SideMode.Text}    ·    {scope}    ·    已检查 {state.Checks} 次{last}";
        if (delta > 0) _notificationTarget = state.LastAlert?.RuleId;
    }

    private bool NotifyRule(Observation notification, long delta)
    {
        var message = notification.Repaired ? "已修复并核实应用偏好" :
            notification.Success ? "发现设置变化" : "有规则未能完成检查";
        if (delta > 1) message = $"共 {delta} 条新动态，最近一次" + message;
        return TryNotify(message + "。点击查看详情。");
    }

    private bool TryNotify(string message)
    {
        try
        {
            if (_tray?.Notify("EverDefault Next", message) != true) return false;
            _lastNotification = DateTime.UtcNow;
            return true;
        }
        catch (Exception)
        {
            _retryTrayUtc = DateTime.UtcNow.AddSeconds(30);
            Status.Text = "无法显示通知，稍后重试。";
            return false;
        }
    }

    private bool ConfirmDisarm() => !RuleWorkspace.HasGrants(_worker) ||
        Confirm("这会停止所有规则的自动还原，并清除已记住的授权。更改后需要逐条重新确认保护，已有的撤销记录会保留。继续吗？");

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
            new("我的规则", () => OnLatest(this, args)),
            new("后台与保护", () => RuntimeTab.IsChecked = true),
            new("Windows 服务部署", () => OnServices(this, args)),
            new("备份与历史", () => StorageTab.IsChecked = true),
            new("设置", () => OnPreferences(this, args)),
            new("活动记录", () => ActivityTab.IsChecked = true),
            new("查看最近保存", () => OnSavedDraft(this, args)),
            new("打开 JSON 备份", () => OnOpenFile(this, args)),
            new("添加规则", () => ChooseRule(this, args)),
            new("自定义规则", () => OnAdd(this, args)),
            new("选择当前默认应用", () => OnAdopt(this, args)),
            new("资源管理器入口 · 扫描、移除和恢复", () => OnExplorer(this, args)),
            new("Windows 默认应用设置", () => OpenDefaults(this, args))
        };
        if (ReviewDefaults.Visibility == Visibility.Visible && _report != null)
            choices.Add(new("核对默认应用与导出策略", () => OnReviewDefaults(this, args)));
        if (_worker?.Version != null)
        {
            choices.Add(new("查看正在运行的规则", () => OpenActiveRules(this, args)));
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
