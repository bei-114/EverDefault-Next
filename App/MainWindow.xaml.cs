using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Input;
using Microsoft.Win32;

namespace EverDefault.Next.Desktop;

public partial class MainWindow : Window
{
    private readonly PreviewStore _store = new();
    private ReviewReport? _report;
    private bool _dark;
    private bool _busy;
    private bool _showingReport;

    public MainWindow() : this(NextPreferences.Load()) { }

    public MainWindow(NextPreferences preferences)
    {
        InitializeComponent();
        SetupRuntime();
        _preferences = preferences;
        SettingsPage.Saved += OnSettingsSaved;
        Closed += (_, _) =>
        {
            SettingsPage.Leave();
            _updateTimer.Stop();
            _updateRequest?.Cancel();
            _tray?.Dispose();
        };
        DatabaseLocation.Text = _store.DatabasePath;
        HomeTab.IsChecked = true;
    }

    private void Navigate(object sender, RoutedEventArgs e)
    {
        var leavingSettings = SettingsPage.Visibility == Visibility.Visible && sender != SettingsTab;
        if (ActivityPage.Visibility == Visibility.Visible) Status.Text = "";
        HomePage.Visibility = sender == HomeTab ? Visibility.Visible : Visibility.Collapsed;
        ResultsPage.Visibility = sender == ResultsTab ? Visibility.Visible : Visibility.Collapsed;
        StoragePage.Visibility = sender == StorageTab ? Visibility.Visible : Visibility.Collapsed;
        RuntimePage.Visibility = sender == RuntimeTab ? Visibility.Visible : Visibility.Collapsed;
        ActivityPage.Visibility = sender == ActivityTab ? Visibility.Visible : Visibility.Collapsed;
        SettingsPage.Visibility = sender == SettingsTab ? Visibility.Visible : Visibility.Collapsed;
        if (sender == ResultsTab && !_busy && !_showingReport && (_report == null ||
            _worker?.Version != null && _worker.Version != _editionVersion))
            OnLatest(sender, e);
        if (sender == SettingsTab)
        {
            _updateRequest?.Cancel();
            if (!SettingsPage.HasChanges)
                SettingsPage.LoadSettings(IsLoaded ? NextPreferences.Load() : _preferences, IsLoaded);
            Status.Text = "设置   ·   Ctrl+S 保存修改";
        }
        else if (leavingSettings)
        {
            SettingsPage.Leave();
            Status.Text = SettingsPage.HasChanges ? "设置草稿已保留，尚未保存。" : "";
            if (IsLoaded) _ = CheckUpdatesAsync();
        }
        if (sender == ActivityTab)
        {
            Status.Text = "活动记录   ·   Ctrl+F 搜索规则编号";
            if (IsLoaded) _ = ActivityPage.OpenAsync();
        }
        if (sender == RuntimeTab)
        {
            Status.Text = "在「我的规则」里选择要观察或保护的设置。";
            if (IsLoaded) RefreshWorker(sender, e);
        }
        else if (sender == HomeTab) Status.Text = "选择要管理的设置，或从备份导入规则。";
        else if (sender == StorageTab)
        {
            Status.Text = "预览不会改变正在运行的规则。";
            if (IsLoaded) RefreshWorker(sender, e);
        }
    }

    private void OnOpenFile(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFileDialog
        {
            Title = "选择 EverDefault 2.x 导出的备份",
            Filter = "保护规则备份 (*.json)|*.json",
            CheckFileExists = true
        };
        if (picker.ShowDialog(this) == true)
            OpenBackup(picker.FileName);
    }

    private void OnOpenFolder(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFolderDialog { Title = "选择离线副本目录（包含 rules.json）" };
        if (picker.ShowDialog(this) == true)
            OpenBackup(picker.FolderName);
    }

    private async void OpenBackup(string path) =>
        await RunAsync("正在检查备份…", () => Preview.Open(path), ShowReport);

    private async void OnDemo(object sender, RoutedEventArgs e) =>
        await RunAsync("正在检查示例…", Preview.Demo, ShowReport);

    // Only replace a working preview once the whole input has been read and checked.
    public void ShowReport(ReviewReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        _editionVersion = null;
        UseLibrary.Content = "保存到本机";
        UseLibrary.Visibility = Visibility.Visible;
        UseLibrary.ToolTip = null;
        UseLibrary.IsEnabled = true;
        Rules.Tag = null;
        _protectionVersion = null;
        _report = null;
        Search.Clear();
        AllFilter.IsChecked = true;
        var data = report.Data;
        Summary.Text = $"{data.SourceName}   ·   {report.TargetSystem}   ·   {report.CheckedUtc.ToLocalTime():yyyy-MM-dd HH:mm}";
        Warnings.IsExpanded = false;
        Warnings.Visibility = data.Warnings.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        Warnings.Header = $"检查提示（{data.Warnings.Count}）";
        WarningText.Text = string.Join(Environment.NewLine, data.Warnings);

        SetRows(report);
        bool empty = report.Rows.Count == 0;
        EmptyLibrary.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        RulePanels.Visibility = RuleMetrics.Visibility = LibraryMenu.Visibility =
            empty ? Visibility.Collapsed : Visibility.Visible;
        if (empty)
        {
            UseLibrary.Visibility = Visibility.Collapsed;
            Summary.Text = "还没有规则，选择「添加规则」开始。";
        }
        UpdateRuleContext();
        ResultsTab.IsEnabled = Dismiss.IsEnabled = true;
        ShowRuleList();
        RefreshList();
        Status.Text = $"检查完成   ·   {data.Rules.Count} 条规则   ·   {data.Baselines.Count} 条基线   ·   " +
                      (data.Settings == null ? "无设置副本" : "含设置副本") + "   ·   未执行任何操作";
    }

    private readonly HashSet<Guid> _differences = [];
    private bool NeedsAttention(RulePreview row) =>
        row.State is ReviewState.Blocked or ReviewState.Conflict or ReviewState.Review ||
        Live && _differences.Contains(row.Id);

    private bool IsReady(RulePreview row) => Live
        ? _worker!.Protection?.Armed.Contains(row.Id) == true : row.State == ReviewState.Ready;

    private void UpdateDifferences()
    {
        _differences.Clear();
        if (!Live) return;
        if (_worker!.UnresolvedRules is { } unresolved)
        {
            _differences.UnionWith(unresolved);
            return;
        }
        foreach (var entry in _worker!.Recent.DistinctBy(entry => entry.RuleId))
            if (!entry.Success || entry.Matches != true) _differences.Add(entry.RuleId);
    }

    private void SetRows(ReviewReport report)
    {
        ReviewDefaults.Visibility = report.Data.Rules.Select((rule, i) => (rule, i))
            .Any(item => item.rule is EverDefault.Core.Model.DefaultAppRule && report.Rows[item.i].State == ReviewState.Ready)
            ? Visibility.Visible : Visibility.Collapsed;
        AllFilter.Content = report.Rows.Count.ToString();
        UpdateDifferences();
        AttentionFilter.ToolTip = Live ? "配置问题和仍有差异、未确认或检查失败的规则" : "已阻止、有冲突或需复核的规则";
        AttentionFilter.Content = report.Rows.Count(NeedsAttention).ToString();
        ReadyFilter.Content = report.Rows.Count(IsReady).ToString();
        ReadyFilter.Tag = Live ? "保护中" : "配置就绪";
        System.Windows.Automation.AutomationProperties.SetName(ReadyFilter, (string)ReadyFilter.Tag);
        ReadyFilter.ToolTip = Live ? "已授权自动修复的规则" : "配置校验通过的规则，不代表已经运行";
        OffFilter.Content = report.Rows.Count(IsInactive).ToString();
        _report = report;
    }

    private static bool IsInactive(RulePreview row) =>
        row.State is ReviewState.Disabled or ReviewState.Paused;

    private void OnFilter(object sender, RoutedEventArgs e) => RefreshList();

    private void OnSearch(object sender, RoutedEventArgs e)
    {
        SearchHint.Visibility = Search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        RefreshList();
    }

    private void OnClearSearch(object sender, RoutedEventArgs e)
    {
        Search.Clear();
        Search.Focus();
    }

    private void RefreshList(Guid? keep = null)
    {
        if (_report == null)
            return;

        IEnumerable<RulePreview> matches = _report.Rows;
        if (AttentionFilter.IsChecked == true)
            matches = matches.Where(NeedsAttention);
        else if (OffFilter.IsChecked == true)
            matches = matches.Where(IsInactive);
        else if (ReadyFilter.IsChecked == true)
            matches = matches.Where(IsReady);

        var query = Search.Text.Trim();
        if (query.Length != 0)
        {
            bool Contains(string text) => text.Contains(query, StringComparison.OrdinalIgnoreCase);
            matches = matches.Where(row => Contains(row.Name) || Contains(row.Module) ||
                Contains(RuleLabel(row)) || Contains(row.StateLabel) || Contains(row.Target) || Contains(row.Action) ||
                Contains(row.MoreTargets) || Contains(row.Reason) || Contains(row.Id.ToString()));
        }

        var visible = matches.ToList();
        Rules.ItemsSource = visible;
        ResultCount.Text = $"显示 {visible.Count} 条规则";
        EmptyResults.Visibility = visible.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyResults.Text = _report.Rows.Count == 0 ? "还没有规则，点「添加规则」开始。" : "没有匹配的规则，请更改搜索或筛选条件。";
        if (visible.Count != 0)
        {
            var selected = keep.HasValue ? visible.FirstOrDefault(r => r.Id == keep.Value) : null;
            Rules.SelectedItem = selected ?? visible[0];
            Rules.ScrollIntoView(Rules.SelectedItem);
        }
        else
        {
            ShowDetails(null);
        }
    }

    private void OnSelectRule(object sender, RoutedEventArgs e) => ShowDetails(Rules.SelectedItem as RulePreview);

    private void ShowDetails(RulePreview? row)
    {
        SetItemControls(row);
        ShowProtectionDetail(row);
        Detail.DataContext = row;
        Detail.Visibility = row == null ? Visibility.Collapsed : Visibility.Visible;
        NoSelection.Visibility = row == null ? Visibility.Visible : Visibility.Collapsed;
        Detail.ScrollToTop();
    }

    private bool Confirm(string question) =>
        MessageBox.Show(this, question, "EverDefault Next", MessageBoxButton.YesNo,
            MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;

    private async void OnSave(object sender, RoutedEventArgs e)
    {
        var data = _report?.Data;
        if (data == null)
            return;

        var settings = data.Settings == null ? "不含设置" : "包含设置副本";
        if (!Confirm($"将“{data.SourceName}”保存为本机唯一的预览副本？已有副本将被替换。\n\n" +
                     $"保存全部 {data.Rules.Count} 条规则、{data.Baselines.Count} 条基线和检查提示，{settings}。" +
                     $"副本以明文保存，可能包含个人路径和注册表值。\n\nSQLite 文件位置\n{_store.DatabasePath}"))
            return;

        await RunAsync("正在保存预览副本…", () =>
        {
            _store.Save(data);
            return "已保存预览，可在「备份与历史」中重新打开。";
        }, message => Status.Text = message);
    }

    private async void OnLoad(object sender, RoutedEventArgs e)
    {
        await RunAsync("正在读取预览副本…", () =>
        {
            var data = _store.Load();
            return data == null ? null : Preview.Analyze(data);
        }, report =>
        {
            if (report == null)
                Status.Text = "当前没有已保存的副本。请先检查备份，再选择「保存预览副本」。";
            else
                ShowReport(report);
        });
    }

    private async void OnClear(object sender, RoutedEventArgs e)
    {
        if (!Confirm("清除本机数据库中的预览副本？此操作无法撤销。\n\n当前窗口、2.x 原始数据和已导出的报告均会保留。"))
            return;

        await RunAsync("正在清除预览副本…", () =>
        {
            _store.Clear();
            return "已清除预览副本。";
        }, message => Status.Text = message);
    }

    private void OnDismiss(object sender, RoutedEventArgs e)
    {
        _editionVersion = null;
        _protectionVersion = null;
        _report = null;
        Rules.ItemsSource = null;
        ShowDetails(null);
        Search.Clear();
        Summary.Text = WarningText.Text = string.Empty;
        Dismiss.IsEnabled = false;
        HomeTab.IsChecked = true;
        Status.Text = "已关闭当前预览。";
    }

    private async void OnExport(object sender, RoutedEventArgs e)
    {
        var report = _report;
        if (report == null)
            return;

        var picker = new SaveFileDialog
        {
            Title = "导出全部规则的检查报告（请选择新文件名）",
            FileName = $"EverDefault-检查报告-{DateTime.Now:yyyyMMdd-HHmmss}.md",
            Filter = "Markdown 检查报告 (*.md)|*.md",
            DefaultExt = ".md",
            OverwritePrompt = false
        };
        if (picker.ShowDialog(this) != true)
            return;

        var path = picker.FileName;
        if (File.Exists(path))
        {
            Status.Text = "文件已存在，未覆盖。请换一个文件名再导出。";
            return;
        }

        // Preview.Export enforces CreateNew even if another process wins the race.
        await RunAsync("正在导出报告…", () =>
        {
            Preview.Export(report, path);
            return $"已导出全部规则的检查报告   ·   {path}";
        }, message => Status.Text = message);
    }

    private async Task RunAsync<T>(string pending, Func<T> work, Action<T> completed)
    {
        if (_busy)
            return;
        _busy = true;
        Workspace.IsEnabled = false;
        Busy.Visibility = Visibility.Visible;
        Busy.IsIndeterminate = true;
        Status.Text = pending;
        try
        {
            completed(await Task.Run(work));
        }
        catch (Exception ex)
        {
            Status.Text = "操作未完成   ·   " + ex.Message;
            MessageBox.Show(this, ex.Message, "操作未完成", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            Busy.IsIndeterminate = false;
            Busy.Visibility = Visibility.Collapsed;
            Workspace.IsEnabled = true;
            _busy = false;
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (_busy)
        {
            e.Cancel = true;
            Status.Text = "请等待当前操作完成后再关闭窗口。";
        }
        else if (!_exit && _preferences.CloseToTray && _tray?.IsAvailable == true)
        {
            e.Cancel = true;
            Hide();
        }
        else if (((Editing && FormHost.Content is not AssociationPage) || SettingsPage.HasChanges)
            && !Confirm("窗口中有未完成的操作。放弃未保存的修改并退出？"))
        {
            e.Cancel = true;
            _exit = false;
            Dispatcher.InvokeAsync(() =>
            {
                Reopen();
                if (!Editing) SettingsTab.IsChecked = true;
            });
        }
    }

    private void OnPreviewKey(object sender, KeyEventArgs e)
    {
        if (FormHost.Content is RuleForm form)
        {
            if (e.Key == Key.Escape && e.OriginalSource is not System.Windows.Controls.ComboBox { IsDropDownOpen: true })
            {
                form.Finished?.Invoke(false);
                e.Handled = true;
            }
            return;
        }
        if (_busy || Keyboard.Modifiers != ModifierKeys.Control)
            return;
        switch (e.Key)
        {
            case Key.K: OnCommands(sender, e); break;
            case Key.N: ChooseRule(sender, e); break;
            case Key.O: OnOpenFile(this, e); break;
            case Key.S when SettingsTab.IsChecked == true: SettingsPage.SaveSettings(); break;
            case Key.F when ActivityTab.IsChecked == true: ActivityPage.Search(); break;
            case Key.E when ActivityTab.IsChecked == true: ActivityPage.Export(); break;
            case Key.S when _report != null: OnSave(this, e); break;
            case Key.E when _report != null: OnExport(this, e); break;
            case Key.F when _report != null:
                ShowRuleList();
                Search.Focus();
                Search.SelectAll();
                break;
            default: return;
        }
        e.Handled = true;
    }

    private void OnTheme(object sender, RoutedEventArgs e)
    {
        SetTheme(!_dark);
        _preferences = _preferences with { DarkMode = _dark };
        if (!IsLoaded) return;
        try
        {
            _preferences.Save();
            SettingsPage.TrackSave(_preferences, theme: true);
        }
        catch (Exception ex) { Status.Text = "本次主题已切换，无法保存设置   ·   " + ex.Message; }
    }

    private void SetTheme(bool dark)
    {
        _dark = dark;
        var name = _dark ? "Dark" : "Light";
        Resources.MergedDictionaries[0] = new ResourceDictionary
        {
            Source = new Uri($"/EverDefault.Next;component/Themes/{name}.xaml", UriKind.Relative)
        };
        Theme.Content = _dark ? "\uE706" : "\uE708";
    }

    private void OnWindowStateChanged(object sender, EventArgs e)
    {
        bool expanded = WindowState == WindowState.Maximized;
        Maximize.Content = expanded ? "\uE923" : "\uE922";
        Maximize.ToolTip = expanded ? "还原" : "最大化";
        System.Windows.Automation.AutomationProperties.SetName(Maximize, (string)Maximize.ToolTip);
    }

    private void OnMinimize(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void OnMaximize(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
