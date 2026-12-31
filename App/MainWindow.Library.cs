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
    // Only remember lineage for edits made by this desktop. A JSON file or an
    // arbitrary historical snapshot must not claim to be a current edit.
    private readonly Dictionary<string, string> _editOrigins = new(StringComparer.Ordinal);
    private string? Origin(string? version) => version == null ? null : _editOrigins.GetValueOrDefault(version);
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
            if (!active && old?.Version != current?.Version) SetLibraryAction();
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
        ToggleRule.Content = rule.Enabled ? "停用" : !StartWhenEnabled(rule) ? "启用" :
            rule.Mode == RuleMode.Manual ? "启用并检查" : "启用并观察";
        CaptureBaseline.Visibility = rule is CustomRegistryRule { MatchType: ValueMatchType.AnyChange }
            ? Visibility.Visible : Visibility.Collapsed;
        PauseItem.Content = ItemPaused(rule) ? "恢复" : "暂停 1 小时";
        PauseItem.IsEnabled = rule.Enabled && (_protectionVersion == null || Live) &&
            !(Live && SkipsDefaultApps && rule is DefaultAppRule);
        RuleModeHint.Text = Live
            ? "停用、删除和暂停会直接生效。选「仅保存」可先存草稿。"
            : _editionVersion == null ? "正在预览。不会改变正在运行的规则。" :
              _worker?.Version != null ? "这是尚未应用的更改。点「应用更改」替换正在运行的规则。" :
              "保存后点「开始观察」，Next 会自动连接后台。";
        if (!rule.Enabled)
            RuleModeHint.Text = StartWhenEnabled(rule) ? $"点「{ToggleRule.Content}」即可重新检查这条规则。" :
                Live ? "启用后将更新正在运行的规则。" : "已停用。启用后可继续配置。";
        else if (SkipsDefaultApps && rule is DefaultAppRule)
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
        Status.Text = _worker?.Version != null ? "正在查看已保存的内容，尚未应用。" :
            UseLibrary.IsEnabled ? "选择「开始观察」可检查变化，也可选中应用偏好直接启用保护。" : "已保存。请查看规则状态。";
    }

    private Task OpenEdition(string id) => RunAsync("正在打开规则…",
        () => LocalReport(_archive.Load(id)), report => ShowEdition(id, report));

    private async void OnLatest(object sender, RoutedEventArgs args) => await OpenMyRules();

    private async void OnSavedDraft(object sender, RoutedEventArgs args)
    {
        if (Versions.Items.OfType<Edition>().FirstOrDefault() is { } saved)
            await OpenEdition(saved.Id);
        else Status.Text = "暂时没有保存记录。";
    }

    private (IReadOnlyList<string> editions, string? id, ReviewReport? report) ReadWorkspace(WorkerStatus? state)
    {
        var editions = _archive.Versions();
        var id = RuleWorkspace.Preferred(state, editions);
        return (editions, id, id == null ? null : LocalReport(_archive.Load(id)));
    }

    private async Task OpenMyRules()
    {
        if (_busy || Editing) return;
        var state = _worker;
        await RunAsync("正在打开我的规则…", () => ReadWorkspace(state), result =>
        {
            UpdateVersions(result.editions, result.id);
            if (result.id != null) ShowEdition(result.id, result.report!);
            else
            {
                ShowReport(LocalReport(RuleBook.New()));
                RulesHeading.Text = "我的规则";
                Summary.Text = "还没有规则，选择「添加规则」开始。";
                UseLibrary.Visibility = Visibility.Collapsed;
                Status.Text = "添加规则后，Next 可以提醒你哪些设置发生了变化。";
            }
        });
    }

    private void UpdateRuleContext()
    {
        var current = _worker?.Version;
        var latest = Versions.Items.OfType<Edition>().FirstOrDefault()?.Id;
        bool preview = _editionVersion == null && _report != null && _report.Data.Rules.Count != 0;
        bool other = current != null && current != _editionVersion;
        ReturnToRules.Visibility = other || preview && latest != null ? Visibility.Visible : Visibility.Collapsed;
        ReviewSaved.Visibility = Live && latest != null && latest != _editionVersion ? Visibility.Visible : Visibility.Collapsed;
        ReturnToRules.Content = current != null ? "查看运行中的规则" : "返回我的规则";
        RulesHeading.Text = preview ? "导入预览" : other ? "待应用的规则" : "我的规则";
        WorkspaceHint.Text = other ? "当前页面的更改尚未生效。原来的规则仍在运行。" :
            preview ? "此处只做预览。确认后可以保存到本机。" :
            "另有最近保存的内容。这里显示正在运行的规则。";
        WorkspaceBanner.Visibility = other || preview || ReviewSaved.Visibility == Visibility.Visible
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ShowRuleList()
    {
        _showingReport = true;
        try { ResultsTab.IsChecked = true; }
        finally { _showingReport = false; }
    }

    private void SelectRule(Guid id)
    {
        ShowRuleList();
        AllFilter.IsChecked = true;
        Search.Clear();
        if (_report?.Rows.FirstOrDefault(r => r.Id == id) is { } row)
        {
            Rules.SelectedItem = row;
            Rules.ScrollIntoView(row);
        }
    }

    private async Task SaveEdit(Func<PreviewData, PreviewData> edit, Guid? select = null,
        bool home = false, WorkerAction? run = null, bool applyLive = false, string? draftNotice = null)
    {
        var expected = _worker;
        var parent = home ? expected?.Version ?? _editionVersion : _editionVersion;
        var source = home && (parent == null || parent != _editionVersion) ? null : _report?.Data;
        var direct = parent != null && expected?.Version == parent && (applyLive || run == WorkerAction.Check);
        if (direct && RuleWorkspace.HasGrants(expected) && !ConfirmDisarm()) return;
        var firstObservation = home && parent == null && run == WorkerAction.Check && expected?.Version == null;
        if (parent == null)
        {
            string question = firstObservation
                ? "保存并开始观察？\n\nNext 将自动连接后台，立即检查并记录变化。关闭窗口后仍会运行。" +
                  "后台可能恢复之前记住的保护。不会改写默认应用。\n\n"
                : "";
            if (!Confirm(question + "将规则、设置和可用的基线明文保存在本机？\n" + WindowsEnvironment.Root +
                (home ? "\n\n已有规则会保留，新规则将追加到列表。" : ""))) return;
        }
        if (_closed || _busy) return;
        if (expected?.Revision != _worker?.Revision)
        {
            Status.Text = "运行状态有变化，未保存。请刷新「我的规则」再试。";
            return;
        }
        if (direct) _connection.BeginCommand();

        string? saved = null;
        bool checkManual = false;
        await RunAsync("正在保存并校验规则…", () =>
        {
            var basis = RuleWorkspace.AdditionBase(parent, home, expected,
                parent == null && home ? _archive.Versions() : []);
            var data = edit(source ?? (basis != null ? _archive.Load(basis) : RuleBook.New()));
            var id = new EditionWriter(WindowsEnvironment.Root).Save(data, basis);
            var report = LocalReport(_archive.Load(id));
            var editions = _archive.Versions();
            WorkerStatus? applied = null;
            string? failure = null;
            if (direct && (applyLive || report.Rows.Any(row => row.Id == select &&
                    row.State is ReviewState.Ready or ReviewState.Review)))
            {
                try
                {
                    applied = RuleWorkspace.Apply(expected!, basis!, id, report.Data,
                        request => Send(request).GetAwaiter().GetResult());
                }
                catch (Exception e) when (e is not OutOfMemoryException) { failure = e.Message; }
            }
            return (id, report, editions, applied, failure, basis);
        }, result =>
        {
            if (result.applied == null && result.basis != null)
            {
                var origin = expected?.Version == result.basis ? result.basis : Origin(result.basis);
                if (origin != null) _editOrigins[result.id] = origin;
            }
            firstObservation &= result.basis == null;
            UpdateVersions(result.editions, result.id);
            if (result.applied != null) Display(result.applied);
            ShowEdition(result.id, result.report);
            if (select is Guid id) SelectRule(id);
            if (result.failure != null)
            {
                Status.Text = "已存为草稿，未确认生效。请核对运行状态。";
                MessageBox.Show(this, "更改已保存，但后台没有确认。原规则可能仍在运行。\n\n" + result.failure,
                    "未确认生效", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (result.applied != null)
            {
                checkManual = run == WorkerAction.Check && Live && !result.applied.Paused &&
                    SelectedRule?.Mode == RuleMode.Manual;
                Status.Text = result.applied.Notice ?? (result.applied.Paused
                    ? "更改已应用，仍保持暂停。" : "更改已生效。可以从备份与历史找回之前的规则。");
                return;
            }
            Status.Text = draftNotice ?? (_worker?.Version != null ? "已存为草稿，当前运行的规则未改变。" :
                "已保存。需要自动检查时，点「开始观察」。");
            saved = result.id;
        });
        if (checkManual && _worker is { } current)
            await RunCommand(new WorkerRequest(WorkerAction.Check, current.Revision, current.Version));
        else if (direct && saved == null) await PollAsync();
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
        if (run == WorkerAction.Check && firstObservation && UseLibrary.IsEnabled)
            await LaunchRuleAsync(expected, saved, WorkerAction.Check);
        else if (run == WorkerAction.Check) await ObserveLibrary();
        else await RequestProtection(run == WorkerAction.RepairOnce);
    }

    private string StartNotice(WorkerStatus? state)
    {
        var switching = state?.Version != null && state.Version != _editionVersion;
        var losesPause = switching && Origin(_editionVersion) == null &&
            (state!.Paused || state.RulePauses?.Count > 0);
        return (state == null ? "自动连接用户后台，可能先恢复上次观察和已记住的保护。关闭窗口后继续运行。\n" : "") +
            (losesPause ? "恢复另一份规则将结束当前的临时暂停。\n" : "") +
            (switching ? "将替换正在运行的规则，清除全部授权（含已记住的授权），保留撤销记录。\n" : "") +
            (SkipsDefaultApps ? "与 2.x 分工时跳过全部默认应用规则。\n" : "") +
            (!Live ? $"列表中有 {_report!.Rows.Count} 条规则，将按范围和状态检查。其他规则不会获得写入权限。\n" : "");
    }

    private async Task ObserveLibrary()
    {
        if (_editionVersion is not string version || !UseLibrary.IsEnabled) return;
        var state = _worker;
        if (!Live && !Confirm(StartNotice(state) +
            "将记录检查进度和近期变化。不会改写默认应用。\n\n开始观察并立即检查？")) return;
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
        ToggleObservation.Header = _report?.Data.Settings?.MonitoringEnabled == false ? "允许观察这组规则" : "禁止观察这组规则";
        ToggleObservation.Visibility = Live ? Visibility.Collapsed : Visibility.Visible;
        ToggleLibraryPause.Header = Live ? _worker!.Paused ? "继续全部观察" : "全部暂停 1 小时" :
            _report?.Data.Settings?.PauseUntilUtc > DateTime.UtcNow ? "取消定时暂停" : "全部暂停 1 小时";
        var menu = LibraryMenu.ContextMenu!;
        menu.PlacementTarget = LibraryMenu;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private async void OnToggleObservation(object sender, RoutedEventArgs args) =>
        await SaveEdit(data => RuleBook.SetMonitoring(data, data.Settings?.MonitoringEnabled == false));

    private async void OnLibraryPause(object sender, RoutedEventArgs args)
    {
        if (Live) CommandWorker(_worker!.Paused ? PauseWorker : PauseHour, args);
        else await SaveEdit(data => RuleBook.Pause(data, null, data.Settings?.PauseUntilUtc > DateTime.UtcNow
            ? null : DateTime.UtcNow.AddHours(1)));
    }

    private void ChooseRule(object sender, RoutedEventArgs args) => HomeTab.IsChecked = true;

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
            var expected = _worker?.Revision;
            var editor = new RuleEditor(source, preference, editingLive: Live && source != null, split: SkipsDefaultApps);
            if (await PresentForm(editor) && editor.Result is { } result)
            {
                if (source != null && expected != _worker?.Revision && (editor.RunAfterSave || editor.ApplyDisabled))
                {
                    await SaveEdit(data => RuleBook.Put(data, result), result.Id,
                        draftNotice: "编辑期间运行状态已变化。请核对草稿后再应用。");
                    return;
                }
                WorkerAction? run = !editor.RunAfterSave ? null : editor.ObserveOnly ? WorkerAction.Check :
                    result is CustomRegistryRule { Action: RuleAction.Restore, OnMismatch: RuleAction.Restore }
                    ? result.Mode == RuleMode.Manual ? WorkerAction.RepairOnce : WorkerAction.Protect
                    : WorkerAction.Check;
                if (SkipsDefaultApps && result is DefaultAppRule) run = null;
                await SaveEdit(data => RuleBook.Put(data, result), result.Id, home, run,
                    applyLive: editor.ApplyDisabled);
            }
        }
        catch (Exception e) { MessageBox.Show(this, e.Message, "暂时无法编辑规则"); }
    }

    private async void OnAdopt(object sender, RoutedEventArgs args)
    {
        if (_busy || Editing) return;
        var active = _worker?.Version;
        var open = _editionVersion;
        bool home = HomeTab.IsChecked == true;
        var basis = home ? active ?? open : open;
        PreviewData? data = _report?.Data;
        if (home && (basis == null || basis != open))
        {
            data = null;
            await RunAsync("正在核对已有规则…", () =>
            {
                var id = basis ?? _archive.Versions().FirstOrDefault();
                return id == null ? RuleBook.New() : _archive.Load(id);
            }, value => data = value);
        }
        if (data == null || _closed) return;
        var wizard = new DefaultPicker(data.Rules);
        if (sender is Button { Tag: string query }) wizard.Search.Text = query;
        if (SkipsDefaultApps) wizard.UseSaveOnly();
        if (!await PresentForm(wizard)) return;
        if (active != _worker?.Version || open != _editionVersion || home != (HomeTab.IsChecked == true))
        {
            Status.Text = "当前规则已变化，请重新选择默认应用。";
            return;
        }
        await AddGroup(wizard.SelectedRules, wizard.ObserveAfterSave);
    }

    private async void OnExplorer(object sender, RoutedEventArgs args)
    {
        var wizard = new ExplorerWindow { Owner = this };
        if (wizard.ShowDialog() == true) await AddGroup(wizard.SelectedRules);
    }

    private async Task AddGroup(IReadOnlyList<RuleBase> rules, bool observe = false)
    {
        if (rules.Count != 0)
            await SaveEdit(data => MergeNewRules(data, rules),
                rules[0].Id, HomeTab.IsChecked == true, observe ? WorkerAction.Check : null);
    }

    internal static PreviewData MergeNewRules(PreviewData data, IReadOnlyList<RuleBase> rules)
    {
        if (rules.Any(r => r is DefaultAppRule))
        {
            var coverage = new DefaultRuleCoverage(data.Rules);
            foreach (var app in rules.OfType<DefaultAppRule>())
                foreach (var target in app.Extensions.Concat(app.Protocols))
                    if (coverage.Contains(target))
                        throw new InvalidDataException($"已有规则涉及 {target}，请重新选择要添加的默认应用。");
        }
        return RuleBook.Merge(data, RuleBook.New() with { Rules = rules });
    }

    private bool StartWhenEnabled(RuleBase rule) =>
        _worker?.Version == null && _editionVersion != null && _report?.Data.Settings?.MonitoringEnabled == true &&
        !(SkipsDefaultApps && rule is DefaultAppRule);

    private async void OnToggle(object sender, RoutedEventArgs args)
    {
        if (SelectedRule is { } rule)
            await SaveEdit(data => RuleBook.SetEnabled(data, rule.Id, !rule.Enabled), rule.Id,
                run: !rule.Enabled && StartWhenEnabled(rule) ? WorkerAction.Check : null, applyLive: true);
    }

    private async void OnRemove(object sender, RoutedEventArgs args)
    {
        var expected = _worker?.Revision;
        if (SelectedRule is { } rule &&
            Confirm($"移除“{rule.Name}”及其基线？" + (Live ? "确认后将停止检查这条规则。" : "只修改当前列表。") +
                "之前保存的内容可在「备份与历史」找回。"))
        {
            if (expected != _worker?.Revision)
            {
                Status.Text = "运行状态有变化，未删除。请核对规则再试。";
                return;
            }
            await SaveEdit(data => RuleBook.Remove(data, rule.Id), applyLive: true);
        }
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
            if (!ReviewChanges("采集基线", "读取以下当前用户应用偏好，将当前值或缺失状态明文保存在本机，" +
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
