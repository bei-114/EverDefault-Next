using System.IO;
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
            state == null ? "未连接后台" : state.Version == null ? "未开始观察" : state.Paused ? "已暂停" : "只读观察";
        ProtectionCount.Text = protection == null ? "未连接" :
            $"保护中 {count} 条    ·    已记住 {protection.Remembered.Length} 条    ·    可撤销 {protection.Pending} 项";
        ProtectionInfo.Text = protection switch
        {
            null => "选中应用偏好后，可以单独授权自动还原。",
            { JournalFault: true } => "撤销记录校验失败。请保留文件，排查后重新启动后台。",
            { Available: false } => "请使用未提升权限的普通用户后台。系统服务和管理员进程仅可观察。",
            { Message: not null } => protection.Message,
            _ => "只支持明确的应用偏好。修改前保留原值，撤销时跳过后续已被改动的目标。"
        };
        ManageProtection.IsEnabled = state is { Version: not null };
        Disarm.IsEnabled = count > 0 || protection?.Remembered.Length > 0;
        Undo.IsEnabled = Keep.IsEnabled = protection is { Pending: > 0, Available: true };
        ShowProtectionDetail(Rules.SelectedItem as RulePreview);
    }

    private async void OpenActiveRules(object sender, RoutedEventArgs args)
    {
        if (_worker?.Version is not string version) return;
        await RunAsync("正在打开运行中的规则…", () => LocalReport(_archive.Load(version)), report =>
            ShowActiveReport(version, report));
    }

    public void ShowActiveReport(string version, ReviewReport report)
    {
        ShowReport(report);
        _editionVersion = version;
        SyncVersion(null, _worker);
        Status.Text = "正在显示后台使用的规则。选择一条查看检查结果。";
        SetItemControls(Rules.SelectedItem as RulePreview);
        ShowProtectionDetail(Rules.SelectedItem as RulePreview);
    }

    private RuleBase? SourceRule(Guid id) => _report?.Data.Rules.FirstOrDefault(rule => rule.Id == id);

    private ProtectionPlan Offer(RuleBase rule) =>
        ProtectionPolicy.Plan(rule, _report!.Data.Baselines.Where(b => b.RuleId == rule.Id).ToArray());

    private void ShowProtectionDetail(RulePreview? row)
    {
        ProtectionDetail.Visibility = Visibility.Collapsed;
        RememberRule.Visibility = ForgetRule.Visibility = LoginSettings.Visibility = Visibility.Collapsed;
        RememberRule.IsEnabled = ForgetRule.IsEnabled = false;
        if (row == null || SourceRule(row.Id) is not { } rule) return;
        RuleStatus.Text = RuleLabel(row);
        var excluded = SkipsDefaultApps && rule is DefaultAppRule;
        var recent = Live && !excluded ? _worker!.Recent.FirstOrDefault(entry => entry.RuleId == rule.Id) : null;
        var outstanding = Live && _differences.Contains(rule.Id);
        LastCheck.Visibility = recent != null || outstanding ? Visibility.Visible : Visibility.Collapsed;
        LastCheck.Text = recent == null ? (outstanding ? "上次检查仍有问题，详情已移出最近记录。请重新核对。" : "")
            : $"{recent.CheckedUtc.ToLocalTime():MM-dd HH:mm:ss}  ·  " +
            (!recent.Success ? "检查失败" : recent.Repaired ? "已修复" :
                recent.Matches switch { true => "一致", false => "发现差异", null => "需复核" }) + "  ·  " + recent.Message;
        LastCheck.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty,
            outstanding ? "WarningBrush" : "TextSecondaryBrush");
        RuleReason.Text = excluded ? "与 2.x 分工。Next 不执行默认应用规则，也不会为这条规则发送提醒。" :
            row.State != ReviewState.Ready ? row.Reason : rule switch
        {
            DefaultAppRule => "仅观察默认应用。发生变化后，需要在 Windows 设置中手动改回。",
            NameSpaceRule => "仅观察资源管理器入口。手动移除与恢复请到「添加规则」管理入口。",
            _ when rule.Mode == RuleMode.Manual => "手动规则仅在请求时检查，不能持续保护。",
            _ when rule.Mode == RuleMode.Schedule => $"每 {Math.Max(5, rule.IntervalSeconds)} 秒检查一次。",
            _ => Live ? "实时检查应用偏好。" : "启用后实时检查应用偏好。"
        };
        if (_editionVersion == null) return;

        ProtectionDetail.Visibility = Visibility.Visible;
        DefaultApps.Visibility = rule is DefaultAppRule && row.State == ReviewState.Ready
            ? Visibility.Visible : Visibility.Collapsed;
        bool restore = rule is CustomRegistryRule { Action: RuleAction.Restore, OnMismatch: RuleAction.Restore };
        bool continuous = restore && rule.Mode is RuleMode.Monitor or RuleMode.Schedule;
        RepairRule.Visibility = restore ? Visibility.Visible : Visibility.Collapsed;
        var state = _worker?.Protection;
        var armed = Live && state?.Armed.Contains(rule.Id) == true;
        var remembered = Live && state?.Remembered.Contains(rule.Id) == true;
        ProtectRule.Visibility = continuous && !armed ? Visibility.Visible : Visibility.Collapsed;
        var reason = rule switch
        {
            DefaultAppRule when row.State != ReviewState.Ready => "",
            DefaultAppRule => "核对这条规则中的文件和链接。修改 Windows 设置后，返回这里自动复查。",
            NameSpaceRule => Live ? "" : "开始观察后，Next 会自动检查入口变化。",
            _ when !restore => "当前只记录变化。要恢复普通偏好，点「编辑」选择还原并确认目标。",
            _ when row.State is ReviewState.Paused or ReviewState.Conflict or ReviewState.Blocked or ReviewState.Disabled
                => "请先处理上方提示，再启用保护。",
            _ when state is { JournalFault: true } => "无法核对撤销记录，请检查后台状态。",
            _ when _worker != null && state is not { Available: true } => "服务或管理员进程仅可观察。请使用普通用户后台。",
            _ when state?.JournalVersion != null && state.JournalVersion != _editionVersion =>
                "在「后台与保护」中撤销或保留之前的修复后，才能继续。",
            _ when rule is CustomRegistryRule { MatchType: ValueMatchType.AnyChange } &&
                !_report!.Data.Baselines.Any(b => b.RuleId == rule.Id) => "请先采集当前偏好作为基线。",
            _ => Offer(rule).Rejection
        };
        bool oldWorker = state is { Available: true, SupportsRemembering: false };
        RuleProtectionInfo.Text = reason ?? (rule.Mode switch
        {
            RuleMode.Manual => "确认目标后修复一次。",
            _ when oldWorker => (armed ? "当前仅本次授权有效。" : "") + RuleLaunch.UpgradeNotice,
            _ when remembered && armed => "已记住授权。普通用户后台重启时会重新核对并恢复保护。重启电脑后自动恢复还需开启登录启动。",
            _ when armed => "仅本次后台运行期间有效。记住授权后可在后台重启时恢复。",
            _ when Live => "还未授权写入。确认下方操作后才能自动还原。",
            _ => "确认目标后自动连接后台，启用这条规则的保护。"
        });
        if (continuous && (armed || remembered) && state is { SupportsRemembering: true })
        {
            ForgetRule.Content = remembered ? "停止并忘记" : "停止保护";
            ForgetRule.Visibility = Visibility.Visible;
            ForgetRule.IsEnabled = true;
            if (remembered) LoginSettings.Visibility = Visibility.Visible;
            else if (reason == null)
            {
                RememberRule.Visibility = Visibility.Visible;
                RememberRule.IsEnabled = true;
            }
        }
        ProtectRule.IsEnabled = reason == null && continuous && !armed;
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
        await RequestProtection(sender == RepairRule, sender == RememberRule);

    private async Task RequestProtection(bool once, bool upgrading = false)
    {
        if (_busy || Rules.SelectedItem is not RulePreview selected || _editionVersion is not string version ||
            SourceRule(selected.Id) is not CustomRegistryRule rule) return;
        var state = _worker;
        if (!(once ? RepairRule : upgrading ? RememberRule : ProtectRule).IsEnabled)
        {
            Status.Text = "未授权修复。请查看当前规则的提示。";
            return;
        }
        var plan = Offer(rule);
        if (plan.Rejection != null || plan.Values.Count == 0) return;

        var title = once ? "确认修复一次" : upgrading ? "确认记住授权" : "确认启用主动保护";
        var timing = upgrading ? "这条规则已在保护中。记住授权不会额外执行一次修复。" :
            once ? "现在检查并修复一次。" : rule.Mode == RuleMode.Monitor
            ? "现在修复，并在检测到变化时自动修复。" : $"按 {Math.Max(rule.IntervalSeconds, 5)} 秒周期检查并修复。";
        var details = plan.Values.Select(v => $"HKCU\\{v.Target.SubKey}  ·  {v.Target.Name}\n{Describe(v.Desired)}");
        bool offerRemember = !once && (state == null || state.Protection is { SupportsRemembering: true });
        if (upgrading && !offerRemember) return;
        var notice = !once && !offerRemember ? "\n" + RuleLaunch.UpgradeNotice : "";
        var dialog = BuildReviewDialog(title, StartNotice(state) + timing + "请核对下列目标与内容。" +
            "原值会明文保存在本机，多个值可能只完成部分修复。" + notice, details, offerRemember, upgrading);
        dialog.Owner = this;
        if (dialog.ShowDialog() != true) return;
        bool remember = !once && dialog.FindName("RememberAuthorization") is CheckBox { IsChecked: true };
        if (upgrading && !remember) return;
        var action = once ? WorkerAction.RepairOnce : remember ? WorkerAction.ProtectRemembered : WorkerAction.Protect;
        await LaunchRuleAsync(state, version, action, rule.Id);
    }

    private async void OnForgetRule(object sender, RoutedEventArgs args)
    {
        if (_busy || !Live || !ForgetRule.IsEnabled || SelectedRule is not { } rule ||
            _worker is not { Version: { } version, Protection: { SupportsRemembering: true } protection } state) return;
        var forget = protection.Remembered.Contains(rule.Id);
        if (!forget && !protection.Armed.Contains(rule.Id)) return;
        var question = forget ? $"停止保护“{rule.Name}”并忘记授权？" : $"停止保护“{rule.Name}”？";
        if (!Confirm(question + "\n\n将继续观察，保留当前值和撤销记录。其他规则不受影响。")) return;
        await SendProtection(new(WorkerAction.ForgetRule, state.Revision, version, RuleId: rule.Id));
    }

    private void OpenLoginSettings(object sender, RoutedEventArgs args)
    {
        SettingsTab.IsChecked = true;
        Dispatcher.InvokeAsync(() =>
        {
            if (SettingsTab.IsChecked == true && SettingsPage.FindName("Login") is CheckBox login)
            {
                login.BringIntoView();
                login.Focus();
            }
        });
    }

    private async void ResolveRepairs(object sender, RoutedEventArgs args)
    {
        if (_busy || _worker is not { Protection: { } protection } state) return;
        if (sender == Disarm)
        {
            if (protection.Remembered.Length > 0 &&
                !Confirm($"关闭全部保护并忘记已保存的 {protection.Remembered.Length} 条授权？当前值和撤销记录会保留。")) return;
            await SendProtection(new(WorkerAction.Disarm, state.Revision));
            return;
        }

        var undo = sender == Undo;
        var title = undo ? "确认撤销修复" : "确认保留更改";
        var explanation = undo
            ? "关闭全部保护，尝试恢复本批次首次写入前的值。其后被其他程序改动的目标将跳过并保留撤销记录。"
            : "关闭全部保护，保留当前值并清除下列撤销记录。清除后不能再通过 Next 撤销。";
        if (protection.Remembered.Length > 0) explanation += "已记住的授权也会全部清除。";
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
        _connection.BeginCommand();
        await RunAsync("正在等待后台复核…", () => Send(request).GetAwaiter().GetResult(), response =>
        {
            Display(response);
            Status.Text = response.Protection?.Message ?? "后台已确认。";
        });
        await PollAsync();
    }

    private bool ReviewChanges(string title, string explanation, IEnumerable<string> details)
    {
        var dialog = BuildReviewDialog(title, explanation, details);
        dialog.Owner = this;
        return dialog.ShowDialog() == true;
    }

    internal Window BuildReviewDialog(string title, string explanation, IEnumerable<string> details,
        bool offerRemember = false, bool upgrading = false)
    {
        var dialog = new Window
        {
            Title = title, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Width = 620, Height = offerRemember ? 480 : 460, MaxHeight = SystemParameters.WorkArea.Height,
            MinWidth = 440, MinHeight = 340, ShowInTaskbar = false,
            Background = Background, Foreground = Foreground, FontFamily = FontFamily, FontSize = 14
        };
        NameScope.SetNameScope(dialog, new NameScope());
        var panel = new DockPanel();
        dialog.Content = new Border { Padding = new Thickness(20), Background = Background, Child = panel };
        var actions = new StackPanel { Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0,16,0,0) };
        var cancel = new Button { Content = "取消", IsCancel = true, IsDefault = true, Style = (Style)FindResource("ActionButton") };
        var apply = new Button { Content = title, Style = (Style)FindResource("Primary"), Margin = new Thickness(10,0,0,0) };
        dialog.RegisterName("ConfirmReview", apply);
        apply.Click += (_, _) => dialog.DialogResult = true;
        actions.Children.Add(cancel);
        actions.Children.Add(apply);
        DockPanel.SetDock(actions, Dock.Bottom);
        panel.Children.Add(actions);
        var content = new Grid();
        content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        content.RowDefinitions.Add(new RowDefinition { MinHeight = 112 });
        content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        panel.Children.Add(new ScrollViewer { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
        content.Children.Add(new TextBlock { Text = explanation, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0,0,0,16) });
        var targets = new TextBox { Text = string.Join("\n\n", details), IsReadOnly = true,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, TextWrapping = TextWrapping.Wrap,
            Padding = new Thickness(12), Foreground = Foreground, Background = Background, MaxHeight = offerRemember ? 168 : 260 };
        Grid.SetRow(targets, 1);
        content.Children.Add(targets);
        if (offerRemember)
        {
            // Each review starts from a blank choice. Saving the grant for an
            // already-running rule also requires an explicit opt-in.
            var remember = new CheckBox
            {
                Content = "记住这条规则的授权", IsChecked = false, FontWeight = FontWeights.SemiBold,
                Foreground = Foreground, VerticalContentAlignment = VerticalAlignment.Center
            };
            dialog.RegisterName("RememberAuthorization", remember);
            apply.IsEnabled = !upgrading;
            remember.Checked += (_, _) =>
            {
                apply.IsEnabled = true;
                apply.Content = upgrading ? title : "确认保护并记住";
            };
            remember.Unchecked += (_, _) =>
            {
                apply.IsEnabled = !upgrading;
                apply.Content = title;
            };
            var choice = new StackPanel { Margin = new Thickness(0,14,0,0) };
            choice.Children.Add(remember);
            choice.Children.Add(new TextBlock
            {
                Style = (Style)FindResource("Hint"), Margin = new Thickness(18,5,0,0), FontSize = 13,
                Text = "默认仅本次后台运行有效。勾选后，本机当前用户再次启动后台时，会重新核对规则并恢复保护。暂停、替换规则或手动停止后台会清除授权。\n" +
                    "要在重启电脑后自动恢复，请在「设置」开启「登录 Windows 时打开桌面端」。"
            });
            Grid.SetRow(choice, 2);
            content.Children.Add(choice);
        }
        dialog.Resources.MergedDictionaries.Add(Resources.MergedDictionaries[0]);
        return dialog;
    }

    private void OpenDefaults(object sender, RoutedEventArgs args)
    {
        try { AssociationPage.OpenSettings(DefaultSettingsLink.General); }
        catch (Exception) { Status.Text = "请从 Windows 设置打开“应用 → 默认应用”。"; }
    }

    private async void OnReviewDefaults(object sender, RoutedEventArgs args)
    {
        if (_busy || Editing || _report == null) return;
        var snapshot = _report;
        Guid? selected = null;
        if (sender == DefaultApps)
        {
            if (SelectedRule is not DefaultAppRule rule) return;
            selected = rule.Id;
        }
        AssociationReview? review = null;
        await RunAsync("正在整理关联…", () => new AssociationReview(snapshot, selected), result =>
        {
            review = result;
            Status.Text = result.Goals.Count == 0
                ? "没有可核对的关联。请检查规则是否已启用、暂停、配置无效或存在冲突。"
                : $"{(selected == null ? "当前列表" : "当前规则")}有 {result.Goals.Count} 项可核对的关联。";
        });
        if (review != null && review.Goals.Count > 0 && !_closed && _report == snapshot)
            await PresentForm(new AssociationPage(review));
    }
}
