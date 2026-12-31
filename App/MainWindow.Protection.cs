using System.Diagnostics;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;
using System.Windows;
using System.Windows.Controls;
using EverDefault.Core.Model;

namespace EverDefault.Next.Desktop;

public partial class MainWindow
{
    // Only a report explicitly opened from the active immutable archive can
    // enable repair controls. SourceName from arbitrary JSON is not authority.
    private string? _protectionVersion;

    private void UpdateProtection(WorkerStatus? state)
    {
        var protection = state?.Protection;
        var count = protection?.Armed.Length ?? 0;
        SideMode.Text = count > 0 ? $"保护中 · {count} 条" :
            state?.Version == null ? "离线预览" : state.Paused ? "已暂停" : "只读观察";
        ProtectionCount.Text = protection == null ? "未连接" :
            $"已授权 {count} 条    ·    可撤销 {protection.Pending} 项";
        ProtectionInfo.Text = protection switch
        {
            null => "启动并启用版本后，可逐条授权修复当前用户的普通应用偏好。",
            { JournalFault: true } => "撤销记录校验失败。请保留文件，排查后重新启动后台。",
            { Available: false } => "请使用未提升权限的普通用户后台。系统服务和管理员进程仅可观察。",
            { Message: not null } => protection.Message,
            _ => "只支持明确的应用偏好。修改前保留原值，撤销时跳过后续已被改动的目标。"
        };
        ManageProtection.IsEnabled = state is { Version: not null };
        Disarm.IsEnabled = count > 0;
        Undo.IsEnabled = Keep.IsEnabled = protection is { Pending: > 0, Available: true };
        ShowProtectionDetail(Rules.SelectedItem as RulePreview);
    }

    private async void OpenActiveRules(object sender, RoutedEventArgs args)
    {
        if (_worker?.Version is not string version) return;
        await RunAsync("正在校验活动版本…", () => LocalReport(_archive.Load(version)), report =>
            ShowActiveReport(version, report));
    }

    public void ShowActiveReport(string version, ReviewReport report)
    {
        ShowReport(report);
        _editionVersion = version;
        SyncVersion(null, _worker);
        Status.Text = "选择一条规则查看可用操作。修复前将显示完整目标清单。";
        SetItemControls(Rules.SelectedItem as RulePreview);
        ShowProtectionDetail(Rules.SelectedItem as RulePreview);
    }

    private RuleBase? SourceRule(Guid id) => _report?.Data.Rules.FirstOrDefault(rule => rule.Id == id);

    private ProtectionPlan Offer(RuleBase rule) =>
        ProtectionPolicy.Plan(rule, _report!.Data.Baselines.Where(b => b.RuleId == rule.Id).ToArray());

    private void ShowProtectionDetail(RulePreview? row)
    {
        ProtectionDetail.Visibility = Visibility.Collapsed;
        if (row == null || SourceRule(row.Id) is not { } rule) return;
        RuleStatus.Text = RuleLabel(row);
        var recent = Live ? _worker!.Recent.FirstOrDefault(entry => entry.RuleId == rule.Id) : null;
        LastCheck.Visibility = recent == null ? Visibility.Collapsed : Visibility.Visible;
        LastCheck.Text = recent == null ? "" : $"{recent.CheckedUtc.ToLocalTime():MM-dd HH:mm:ss}  ·  " +
            (!recent.Success ? "检查失败" : recent.Repaired ? "已修复" :
                recent.Matches switch { true => "一致", false => "发现差异", null => "需复核" }) + "  ·  " + recent.Message;
        LastCheck.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty,
            recent != null && (!recent.Success || recent.Matches != true) ? "WarningBrush" : "TextSecondaryBrush");
        RuleReason.Text = row.State != ReviewState.Ready ? row.Reason : rule switch
        {
            DefaultAppRule => "仅观察默认应用。发生变化后，需要在 Windows 设置中手动改回。",
            NameSpaceRule => "仅观察资源管理器入口。手动移除与恢复请使用主页的入口管理。",
            _ when rule.Mode == RuleMode.Manual => "手动规则仅在请求时检查，不能持续保护。",
            _ when rule.Mode == RuleMode.Schedule => $"每 {Math.Max(5, rule.IntervalSeconds)} 秒检查一次。",
            _ => Live ? "实时检查应用偏好。" : "启用后实时检查应用偏好。"
        };
        if (_editionVersion == null) return;

        ProtectionDetail.Visibility = Visibility.Visible;
        DefaultApps.Visibility = rule is DefaultAppRule ? Visibility.Visible : Visibility.Collapsed;
        bool restore = rule is CustomRegistryRule { Action: RuleAction.Restore, OnMismatch: RuleAction.Restore };
        ProtectRule.Visibility = restore && rule.Mode != RuleMode.Manual ? Visibility.Visible : Visibility.Collapsed;
        RepairRule.Visibility = restore ? Visibility.Visible : Visibility.Collapsed;
        var state = _worker?.Protection;
        var armed = Live && state?.Armed.Contains(rule.Id) == true;
        ProtectRule.Content = armed ? "保护中" : "启用保护";
        var reason = rule switch
        {
            DefaultAppRule => Live ? "改完后点击上方「立即检查」。" : "点击上方「启用观察」即可开始。",
            NameSpaceRule => Live ? "" : "点击上方「启用观察」即可开始。",
            _ when !restore => "当前只记录变化。要恢复普通偏好，点「编辑」选择还原并确认目标。",
            _ when row.State is ReviewState.Paused or ReviewState.Conflict or ReviewState.Blocked or ReviewState.Disabled
                => "请先处理上方提示，再启用保护。",
            _ when state is { JournalFault: true } => "无法核对撤销记录，请检查后台状态。",
            _ when _worker != null && state is not { Available: true } => "服务或管理员进程仅可观察。请使用普通用户后台。",
            _ when state?.JournalVersion != null && state.JournalVersion != _editionVersion =>
                "在「后台与保护」中撤销或保留另一版本的修复后，才能继续。",
            _ when rule is CustomRegistryRule { MatchType: ValueMatchType.AnyChange } &&
                !_report!.Data.Baselines.Any(b => b.RuleId == rule.Id) => "请先采集当前偏好作为基线。",
            _ => Offer(rule).Rejection
        };
        RuleProtectionInfo.Text = reason ?? (armed ? "已授权自动还原。暂停、换版本或重启后台会结束授权。" :
            rule.Mode == RuleMode.Manual ? "确认目标后修复一次。" :
            Live ? "还未授权写入。确认下方操作后才能自动还原。" :
            "确认目标后自动连接后台，启用这条规则的保护。");
        ProtectRule.IsEnabled = reason == null && rule.Mode != RuleMode.Manual && !armed;
        RepairRule.IsEnabled = reason == null;
    }

    private static readonly JsonSerializerOptions DisplayOptions = new()
    {
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.BasicLatin, UnicodeRanges.CjkUnifiedIdeographs)
    };

    private static string Describe(ProtectedValue value) => value.Exists
        ? $"{value.Kind}   {JsonSerializer.Serialize(value.Data, DisplayOptions)}"
        : "移除该命名值（原记录明确为不存在）";

    private async void OnProtectRule(object sender, RoutedEventArgs args) =>
        await RequestProtection(sender == RepairRule);

    private async Task RequestProtection(bool once)
    {
        if (_busy || Rules.SelectedItem is not RulePreview selected || _editionVersion is not string version ||
            SourceRule(selected.Id) is not CustomRegistryRule rule) return;
        var state = _worker;
        if (!(once ? RepairRule : ProtectRule).IsEnabled)
        {
            Status.Text = "未授权修复。请查看当前规则的提示。";
            return;
        }
        var plan = Offer(rule);
        if (plan.Rejection != null || plan.Values.Count == 0) return;

        var title = once ? "确认修复一次" : "确认启用主动保护";
        var timing = once ? "现在检查并修复一次。" : rule.Mode == RuleMode.Monitor
            ? "现在修复，并在检测到变化时自动修复。" : $"按 {Math.Max(rule.IntervalSeconds, 5)} 秒周期检查并修复。";
        var details = plan.Values.Select(v => $"HKCU\\{v.Target.SubKey}  ·  {v.Target.Name}\n{Describe(v.Desired)}");
        if (!ReviewChanges(title, StartNotice(state) + timing + "仅在信任来源并确认下列目标与内容后继续。" +
                "原值会明文保存在本机，多个值可能只完成部分修复。", details)) return;
        await LaunchRuleAsync(state, version, once ? WorkerAction.RepairOnce : WorkerAction.Protect, rule.Id);
    }

    private async void ResolveRepairs(object sender, RoutedEventArgs args)
    {
        if (_busy || _worker is not { Protection: { } protection } state) return;
        if (sender == Disarm)
        {
            await SendProtection(new(WorkerAction.Disarm, state.Revision));
            return;
        }

        var undo = sender == Undo;
        var title = undo ? "确认撤销修复" : "确认保留更改";
        var explanation = undo
            ? "关闭全部保护，尝试恢复本批次首次写入前的值。其后被其他程序改动的目标将跳过并保留撤销记录。"
            : "关闭全部保护，保留当前值并清除下列撤销记录。清除后不能再通过 Next 撤销。";
        try
        {
            var entries = await Task.Run(() => new RepairJournal(WindowsEnvironment.Root).Pending());
            if (entries.Count != protection.Pending || entries.Count == 0 ||
                entries.Any(e => e.Version != protection.JournalVersion))
                throw new InvalidOperationException("记录已变化，请刷新后重试。");
            var details = entries.Select(e => $"HKCU\\{e.Target.SubKey}  ·  {e.Target.Name}\n原状态   {Describe(e.Before)}");
            if (!ReviewChanges(title, explanation, details)) return;
            await SendProtection(new(undo ? WorkerAction.Undo : WorkerAction.KeepChanges,
                state.Revision, protection.JournalVersion));
        }
        catch (Exception ex) { Status.Text = ex.Message; }
    }

    private async Task SendProtection(WorkerRequest request)
    {
        _epoch++;
        await RunAsync("正在等待后台复核…", () => Send(request).GetAwaiter().GetResult(), response =>
        {
            Display(response);
            Status.Text = response.Protection?.Message ?? "后台已确认。";
        });
        await PollAsync();
    }

    private bool ReviewChanges(string title, string explanation, IEnumerable<string> details)
    {
        var dialog = new Window
        {
            Title = title, Owner = this, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Width = 620, Height = 460, MinWidth = 440, MinHeight = 340, ShowInTaskbar = false,
            Background = Background, Foreground = Foreground, FontFamily = FontFamily, FontSize = 14
        };
        var panel = new DockPanel { Margin = new Thickness(20) };
        dialog.Content = panel;
        var note = new TextBlock { Text = explanation, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0,0,0,16) };
        DockPanel.SetDock(note, Dock.Top);
        panel.Children.Add(note);
        var actions = new StackPanel { Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0,16,0,0) };
        var cancel = new Button { Content = "取消", IsCancel = true, IsDefault = true, Style = (Style)FindResource("ActionButton") };
        var apply = new Button { Content = title, Style = (Style)FindResource("Primary"), Margin = new Thickness(10,0,0,0) };
        apply.Click += (_, _) => dialog.DialogResult = true;
        actions.Children.Add(cancel);
        actions.Children.Add(apply);
        DockPanel.SetDock(actions, Dock.Bottom);
        panel.Children.Add(actions);
        panel.Children.Add(new TextBox { Text = string.Join("\n\n", details), IsReadOnly = true,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, TextWrapping = TextWrapping.Wrap,
            Padding = new Thickness(12), Foreground = Foreground, Background = Background });
        dialog.Resources.MergedDictionaries.Add(Resources.MergedDictionaries[0]);
        return dialog.ShowDialog() == true;
    }

    private void OpenDefaults(object sender, RoutedEventArgs args)
    {
        try { Process.Start(new ProcessStartInfo("ms-settings:defaultapps") { UseShellExecute = true }); }
        catch (Exception) { Status.Text = "请从 Windows 设置打开“应用 → 默认应用”。"; }
    }
}
