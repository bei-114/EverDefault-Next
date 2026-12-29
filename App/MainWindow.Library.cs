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

    // Live pause deadlines belong to the worker. Keep the underlying archived
    // model untouched so editing or exporting it cannot persist transient state.
    private void SyncVersion(WorkerStatus? old, WorkerStatus? current)
    {
        if (_editionVersion is not string id || _report == null) return;
        var active = id == current?.Version;
        if (active == (_protectionVersion != null) && (!active ||
            (old?.Revision == current!.Revision && old?.Paused == current.Paused &&
             old?.RulePauses?.Count == current.RulePauses?.Count))) return;
        _protectionVersion = active ? id : null;
        var view = active && current!.RulePauses is { } paused
            ? new PauseView(current.Paused, current.PauseUntilUtc, paused) : null;
        var next = Preview.Analyze(_report.Data, view);
        var selected = SelectedRule?.Id;
        SetRows(next);
        RefreshList();
        if (selected != null && Rules.Items.OfType<RulePreview>().FirstOrDefault(r => r.Id == selected) is { } item)
        {
            Rules.SelectedItem = item;
            Rules.ScrollIntoView(item);
        }
        Summary.Text = (active ? "活动版本   ·   " : "") + EditionName(id) + "   ·   " + next.TargetSystem;
        UseLibrary.Content = active ? "后台与保护" : "前往启用";
    }
    private bool Live => _protectionVersion != null && _protectionVersion == _worker?.Version;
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
        PauseItem.IsEnabled = rule.Enabled && (_protectionVersion == null || Live);
        RuleModeHint.Text = Live
            ? "暂停与恢复直接作用于后台。其他编辑另存为新版本。"
            : "修改将保存为独立版本，启用后生效。";
        if (Live && _worker!.RulePauses?.TryGetValue(rule.Id, out var end) == true)
            RuleModeHint.Text = $"已暂停，将于 {end.ToLocalTime():MM-dd HH:mm:ss} 恢复观察。";
    }

    private void ShowEdition(string id, ReviewReport report)
    {
        if (id == _worker?.Version)
        {
            ShowActiveReport(id, report);
            return;
        }
        ShowReport(report);
        _editionVersion = id;
        Summary.Text = $"{EditionName(id)}   ·   {report.TargetSystem}";
        UseLibrary.Content = "前往启用";
        Status.Text = "本机版本   ·   可编辑或前往「后台与保护」选择启用。";
    }

    private Task OpenEdition(string id) => RunAsync("正在核对版本…",
        () => Preview.Analyze(_archive.Load(id)), report => ShowEdition(id, report));

    private async void OnLatest(object sender, RoutedEventArgs args)
    {
        await RunAsync("正在读取最新版本…", () =>
        {
            var editions = _archive.Versions();
            var id = editions.FirstOrDefault();
            return (editions, id, report: id == null ? null : Preview.Analyze(_archive.Load(id)));
        }, result =>
        {
            UpdateVersions(result.editions, result.id);
            if (result.id != null) ShowEdition(result.id, result.report!);
            else Status.Text = "还没有已保存的版本。请先新建规则库或打开备份。";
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

    private async Task SaveEdit(Func<PreviewData, PreviewData> edit, Guid? select = null, bool fresh = false)
    {
        var parent = fresh ? null : _editionVersion;
        var source = fresh ? RuleBook.New() : _report?.Data ?? RuleBook.New();
        if (parent == null && !Confirm($"将规则、设置和可用的基线作为新版本明文保存在本机？\n\n" +
            $"{WindowsEnvironment.Root}\n\n保存后可检查规则，再自行决定是否启用。")) return;

        await RunAsync("正在保存并校验新版本…", () =>
        {
            var data = edit(source);
            var id = new EditionWriter(WindowsEnvironment.Root).Save(data, parent);
            return (id, report: Preview.Analyze(_archive.Load(id)), editions: _archive.Versions());
        }, result =>
        {
            UpdateVersions(result.editions, result.id);
            ShowEdition(result.id, result.report);
            if (select is Guid id) SelectRule(id);
            Status.Text = "已保存新版本   ·   当前后台未改变。选择「前往启用」切换到此版本。";
        });
    }

    private async void OnUseLibrary(object sender, RoutedEventArgs args)
    {
        if (_editionVersion == null)
        {
            await SaveEdit(data => data);
            return;
        }
        Versions.SelectedItem = Versions.Items.OfType<Edition>().FirstOrDefault(item => item.Id == _editionVersion);
        RuntimeTab.IsChecked = true;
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
    private async void OnEdit(object sender, RoutedEventArgs args)
    {
        if (SelectedRule is { } rule) await Edit(rule, false);
    }

    private async Task Edit(RuleBase? source, bool fresh)
    {
        try
        {
            var editor = new RuleEditorWindow(source) { Owner = this };
            if (editor.ShowDialog() == true && editor.Result is { } result)
                await SaveEdit(data => RuleBook.Put(data, result), result.Id, fresh);
        }
        catch (Exception e) { MessageBox.Show(this, e.Message, "暂时无法编辑规则"); }
    }

    private async void OnAdopt(object sender, RoutedEventArgs args)
    {
        var wizard = new AdoptDefaultsWindow { Owner = this };
        if (wizard.ShowDialog() == true) await AddGroup(wizard.SelectedRules);
    }

    private async void OnExplorer(object sender, RoutedEventArgs args)
    {
        var wizard = new ExplorerWindow { Owner = this };
        if (wizard.ShowDialog() == true) await AddGroup(wizard.SelectedRules);
    }

    private async Task AddGroup(IReadOnlyList<RuleBase> rules)
    {
        if (rules.Count != 0)
            await SaveEdit(data => RuleBook.Merge(data, RuleBook.New() with { Rules = rules }),
                rules[0].Id, HomeTab.IsChecked == true);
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
        if (SelectedRule is not CustomRegistryRule rule) return;
        try
        {
            var targets = BaselineCapture.Targets(rule);
            if (!ReviewChanges("采集基线", "读取以下当前用户应用偏好，将当前值或缺失状态明文保存在新版本中，" +
                "替换该规则原有的基线。请先核对所有目标。此操作不会写入注册表。",
                targets.Select(t => $"HKCU\\{t.SubKey}  ·  {t.Name}"))) return;
            await SaveEdit(data => BaselineCapture.Capture(data, rule.Id,
                new WindowsEnvironment().Values ?? throw new InvalidOperationException("请使用普通用户桌面端采集基线。"),
                DateTime.UtcNow), rule.Id);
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
