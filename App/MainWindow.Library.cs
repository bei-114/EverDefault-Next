using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using EverDefault.Core.Model;
using Microsoft.Win32;

namespace EverDefault.Next.Desktop;

public partial class MainWindow
{
    // Only assigned after a verified load. A JSON document cannot name a parent archive.
    private string? _editionVersion;
    private static ReviewReport LocalReport(PreviewData data, PauseView? pause = null) =>
        Preview.Analyze(data, pause, new WindowsEnvironment().SystemVersion);

    // Live pause deadlines belong to the worker. Keep the underlying archived
    // model untouched so editing or exporting it cannot persist transient state.
    private void SyncVersion(WorkerStatus? old, WorkerStatus? current)
    {
        if (_editionVersion is not string id || _report == null) return;
        var active = id == current?.Version;
        if (active == (_protectionVersion != null) && (!active ||
            (old?.Revision == current!.Revision && old?.Paused == current.Paused &&
             old?.RulePauses?.Count == current.RulePauses?.Count)))
        {
            if (active && old?.Checks != current!.Checks)
            {
                var previous = _differences.ToArray();
                UpdateDifferences();
                if (!_differences.SetEquals(previous))
                {
                    AttentionFilter.Content = _report.Rows.Count(NeedsAttention).ToString();
                    if (AttentionFilter.IsChecked == true) RefreshList(SelectedRule?.Id);
                }
            }
            return;
        }
        _protectionVersion = active ? id : null;
        var view = active && current!.RulePauses is { } paused
            ? new PauseView(current.Paused, current.PauseUntilUtc, paused) : null;
        var next = LocalReport(_report.Data, view);
        var selected = SelectedRule?.Id;
        SetRows(next);
        SetLibraryAction();
        RefreshList(selected);
    }
    private bool Live => _protectionVersion != null && _protectionVersion == _worker?.Version;
    private bool SkipsDefaultApps => Live ? _worker!.SplitDefaults : _preferences.SplitDefaults;
    private RuleBase? SelectedRule => Rules.SelectedItem is RulePreview row ? SourceRule(row.Id) : null;
    private bool ItemPaused(RuleBase rule) => Live && _worker!.RulePauses is { } times
        ? times.ContainsKey(rule.Id) : rule.PausedUntilUtc > DateTime.UtcNow;

    private void SetItemControls(RulePreview? row)
    {
        if (row == null || SourceRule(row.Id) is not { } rule) return;
        ToggleRule.Content = rule.Enabled ? "停用" : "启用";
        CaptureBaseline.Visibility = rule is CustomRegistryRule { MatchType: ValueMatchType.AnyChange }
            ? Visibility.Visible : Visibility.Collapsed;
        PauseItem.Content = ItemPaused(rule) ? "恢复" : "暂停 1 小时";
        PauseItem.IsEnabled = rule.Enabled && (_protectionVersion == null || Live) &&
            !(Live && SkipsDefaultApps && rule is DefaultAppRule);
        RuleModeHint.Text = Live
            ? "暂停与恢复直接作用于后台。其他编辑另存为新版本。"
            : "修改将保存为独立版本，启用后生效。";
        if (SkipsDefaultApps && rule is DefaultAppRule)
            RuleModeHint.Text = "分工时默认应用仅供手动核对，Next 不执行此规则。";
        else if (Live && _worker!.RulePauses?.TryGetValue(rule.Id, out var end) == true)
            RuleModeHint.Text = $"已暂停，将于 {end.ToLocalTime():MM-dd HH:mm:ss} 恢复观察。";
    }

    internal void ShowEdition(string id, ReviewReport report)
    {
        if (id == _worker?.Version)
        {
            ShowActiveReport(id, report);
            return;
        }
        ShowReport(report);
        _editionVersion = id;
        SetLibraryAction();
        ShowDetails(Rules.SelectedItem as RulePreview);
        Status.Text = "已保存到本机。启用观察或确认单条保护后生效。";
    }

    private Task OpenEdition(string id) => RunAsync("正在核对版本…",
        () => LocalReport(_archive.Load(id)), report => ShowEdition(id, report));

    private async void OnLatest(object sender, RoutedEventArgs args)
    {
        await RunAsync("正在读取最新版本…", () =>
        {
            var editions = _archive.Versions();
            var id = editions.FirstOrDefault();
            return (editions, id, report: id == null ? null : LocalReport(_archive.Load(id)));
        }, result =>
        {
            UpdateVersions(result.editions, result.id);
            if (result.id != null) ShowEdition(result.id, result.report!);
            else
            {
                ShowReport(LocalReport(RuleBook.New()));
                UseLibrary.IsEnabled = false;
                Status.Text = "还没有规则。选择「添加规则」开始，也可以从「更多」选择默认应用。";
            }
        });
    }

    private void SelectRule(Guid id)
    {
        ResultsTab.IsChecked = true;
        AllFilter.IsChecked = true;
        Search.Clear();
        if (_report?.Rows.FirstOrDefault(r => r.Id == id) is { } row)
        {
            Rules.SelectedItem = row;
            Rules.ScrollIntoView(row);
        }
    }

    private async Task SaveEdit(Func<PreviewData, PreviewData> edit, Guid? select = null,
        bool home = false, WorkerAction? run = null)
    {
        var parent = _editionVersion;
        // Home never silently starts over on the second addition. Keep working on
        // the open library, or continue from the newest verified version on disk.
        var source = home && parent == null ? null : _report?.Data;
        if (parent == null && !Confirm($"将规则、设置和可用的基线明文保存在本机？\n\n" +
            $"{WindowsEnvironment.Root}\n\n" + (home ? "如有已保存的规则，将追加至最近的版本。" : "保留历史版本，可随时回看。"))) return;

        string? saved = null;
        await RunAsync("正在保存并校验规则…", () =>
        {
            var basis = parent ?? (home ? _archive.Versions().FirstOrDefault() : null);
            var data = edit(source ?? (basis != null ? _archive.Load(basis) : RuleBook.New()));
            var id = new EditionWriter(WindowsEnvironment.Root).Save(data, basis);
            return (id, report: LocalReport(_archive.Load(id)), editions: _archive.Versions());
        }, result =>
        {
            UpdateVersions(result.editions, result.id);
            ShowEdition(result.id, result.report);
            if (select is Guid id) SelectRule(id);
            Status.Text = "已保存。当前后台未改变，可在这里启用观察或保护。";
            saved = result.id;
        });
        if (saved == null || saved != _editionVersion || run == null ||
            select != null && SelectedRule?.Id != select) return;
        if (SkipsDefaultApps && SelectedRule is DefaultAppRule)
        {
            Status.Text = "已保存。分工时 Next 跳过默认应用，可在这里手动核对。";
            return;
        }
        if (SelectedRule is CustomRegistryRule { MatchType: ValueMatchType.AnyChange } preference &&
            !_report!.Data.Baselines.Any(b => b.RuleId == preference.Id) &&
            run != WorkerAction.Check)
        {
            await CaptureForRule(preference, run);
            return;
        }
        if (Rules.SelectedItem is not RulePreview { State: ReviewState.Ready or ReviewState.Review })
        {
            Status.Text = "已保存。所选规则尚未就绪，请先处理详情中的提示。";
            return;
        }
        if (run == WorkerAction.Check) await ObserveLibrary();
        else await RequestProtection(run == WorkerAction.RepairOnce);
    }

    private string StartNotice(WorkerStatus? state)
    {
        var switching = state?.Version != null && state.Version != _editionVersion;
        return (state == null ? "自动连接用户后台，可能先恢复上次观察和已记住的保护。关闭窗口后继续运行。\n" : "") +
            (switching ? "将替换正在运行的规则，清除全部授权（含已记住的授权），保留撤销记录。\n" : "") +
            (SkipsDefaultApps ? "与 2.x 分工时跳过全部默认应用规则。\n" : "") +
            (!Live ? $"当前库有 {_report!.Rows.Count} 条规则，将按范围和状态检查。其他规则不会获得写入权限。\n" : "");
    }

    private async Task ObserveLibrary()
    {
        if (_editionVersion is not string version || !UseLibrary.IsEnabled) return;
        var state = _worker;
        if (!Live && !Confirm(StartNotice(state) +
            "将记录检查进度和近期变化。不会改写默认应用。\n\n启用观察并立即检查？")) return;
        await LaunchRuleAsync(state, version, WorkerAction.Check);
    }

    private async void OnUseLibrary(object sender, RoutedEventArgs args)
    {
        if (_editionVersion == null) await SaveEdit(data => data);
        else if (Live && _worker!.Paused) CommandWorker(PauseWorker, args);
        else await ObserveLibrary();
    }

    private void OnLibraryMenu(object sender, RoutedEventArgs args)
    {
        ToggleObservation.Header = _report?.Data.Settings?.MonitoringEnabled == false ? "开启版本观察" : "关闭版本观察";
        ToggleLibraryPause.Header = _report?.Data.Settings?.PauseUntilUtc > DateTime.UtcNow ? "取消版本暂停" : "暂停版本一小时";
        var menu = LibraryMenu.ContextMenu!;
        menu.PlacementTarget = LibraryMenu;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private async void OnToggleObservation(object sender, RoutedEventArgs args) =>
        await SaveEdit(data => RuleBook.SetMonitoring(data, data.Settings?.MonitoringEnabled == false));

    private async void OnLibraryPause(object sender, RoutedEventArgs args) =>
        await SaveEdit(data => RuleBook.Pause(data, null, data.Settings?.PauseUntilUtc > DateTime.UtcNow ? null : DateTime.UtcNow.AddHours(1)));

    private async void OnAdd(object sender, RoutedEventArgs args) => await Edit(null, HomeTab.IsChecked == true);
    private async void AddPreference(object sender, RoutedEventArgs args) => await Edit(null, true, preference: true);
    private async void OnEdit(object sender, RoutedEventArgs args)
    {
        if (SelectedRule is { } rule) await Edit(rule, false);
    }

    private async Task Edit(RuleBase? source, bool home, bool preference = false)
    {
        try
        {
            var editor = new RuleEditor(source, preference);
            if (await PresentForm(editor) && editor.Result is { } result)
            {
                WorkerAction? run = !editor.RunAfterSave ? null :
                    result is CustomRegistryRule { Action: RuleAction.Restore, OnMismatch: RuleAction.Restore }
                    ? result.Mode == RuleMode.Manual ? WorkerAction.RepairOnce : WorkerAction.Protect
                    : WorkerAction.Check;
                await SaveEdit(data => RuleBook.Put(data, result), result.Id, home, run);
            }
        }
        catch (Exception e) { MessageBox.Show(this, e.Message, "暂时无法编辑规则"); }
    }

    private async void OnAdopt(object sender, RoutedEventArgs args)
    {
        var wizard = new DefaultPicker();
        if (_preferences.SplitDefaults) wizard.UseSaveOnly();
        if (await PresentForm(wizard)) await AddGroup(wizard.SelectedRules, wizard.ObserveAfterSave);
    }

    private async void OnExplorer(object sender, RoutedEventArgs args)
    {
        var wizard = new ExplorerWindow { Owner = this };
        if (wizard.ShowDialog() == true) await AddGroup(wizard.SelectedRules);
    }

    private async Task AddGroup(IReadOnlyList<RuleBase> rules, bool observe = false)
    {
        if (rules.Count != 0)
            await SaveEdit(data => RuleBook.Merge(data, RuleBook.New() with { Rules = rules }),
                rules[0].Id, HomeTab.IsChecked == true, observe ? WorkerAction.Check : null);
    }

    private async void OnToggle(object sender, RoutedEventArgs args)
    {
        if (SelectedRule is { } rule)
            await SaveEdit(data => RuleBook.SetEnabled(data, rule.Id, !rule.Enabled), rule.Id);
    }

    private async void OnRemove(object sender, RoutedEventArgs args)
    {
        if (SelectedRule is { } rule &&
            Confirm($"从新版本中移除“{rule.Name}”及其基线？历史版本和当前后台保持原样。"))
            await SaveEdit(data => RuleBook.Remove(data, rule.Id));
    }

    private async void OnPauseItem(object sender, RoutedEventArgs args)
    {
        if (SelectedRule is not { } rule) return;
        var pause = !ItemPaused(rule);
        if (Live)
        {
            var request = new WorkerRequest(pause ? WorkerAction.PauseRule : WorkerAction.ResumeRule,
                _worker!.Revision, _protectionVersion, RuleId: rule.Id);
            if (ConfirmDisarm()) await RunCommand(request);
        }
        else if (_protectionVersion == null)
            await SaveEdit(data => RuleBook.Pause(data, rule.Id, pause ? DateTime.UtcNow.AddHours(1) : null), rule.Id);
    }

    private async void OnMerge(object sender, RoutedEventArgs args)
    {
        var picker = new OpenFileDialog { Title = "合并 JSON 规则，保留当前设置", Filter = "规则备份 (*.json)|*.json" };
        if (picker.ShowDialog(this) != true) return;
        var file = picker.FileName;
        await SaveEdit(data => RuleBook.Merge(data, LegacyReader.Read(file)));
    }

    private async void OnBaseline(object sender, RoutedEventArgs args)
    {
        if (SelectedRule is CustomRegistryRule rule) await CaptureForRule(rule, null);
    }

    private async Task CaptureForRule(CustomRegistryRule rule, WorkerAction? run)
    {
        try
        {
            var targets = BaselineCapture.Targets(rule);
            if (!ReviewChanges("采集基线", "读取以下当前用户应用偏好，将当前值或缺失状态明文保存在新版本中，" +
                "替换该规则原有的基线。请先核对所有目标。此操作不会写入注册表。",
                targets.Select(t => $"HKCU\\{t.SubKey}  ·  {t.Name}"))) return;
            await SaveEdit(data => BaselineCapture.Capture(data, rule.Id,
                new WindowsEnvironment().Values ?? throw new InvalidOperationException("请使用普通用户桌面端采集基线。"),
                DateTime.UtcNow), rule.Id, run: run);
        }
        catch (InvalidDataException ex) { MessageBox.Show(this, ex.Message, "无法采集"); }
    }

    private async void OnExportJson(object sender, RoutedEventArgs args)
    {
        if (_report?.Data is not { } data) return;
        var picker = new SaveFileDialog
        {
            Title = "导出全部规则（不含 ID、暂停时间、设置或基线）",
            FileName = $"EverDefault-{DateTime.Now:yyyyMMdd-HHmmss}.json",
            Filter = "2.x 规则文档 (*.json)|*.json", DefaultExt = ".json", OverwritePrompt = false
        };
        if (picker.ShowDialog(this) != true) return;
        var path = picker.FileName;
        await RunAsync("正在导出规则…", () =>
        {
            if (File.Exists(path)) throw new IOException("文件已存在，请选择新文件名。");
            RuleBook.Export(data, path);
            return $"已导出 {data.Rules.Count} 条规则   ·   {path}";
        }, text => Status.Text = text);
    }
}
