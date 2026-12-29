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

    public MainWindow() : this(NextPreferences.Load()) { }

    public MainWindow(NextPreferences preferences)
    {
        InitializeComponent();
        SetupRuntime();
        _preferences = preferences;
        Closed += (_, _) =>
        {
            _updateTimer.Stop();
            _updateRequest?.Cancel();
            _tray?.Dispose();
        };
        DatabaseLocation.Text = _store.DatabasePath;
        HomeTab.IsChecked = true;
    }

    private void Navigate(object sender, RoutedEventArgs e)
    {
        HomePage.Visibility = sender == HomeTab ? Visibility.Visible : Visibility.Collapsed;
        ResultsPage.Visibility = sender == ResultsTab ? Visibility.Visible : Visibility.Collapsed;
        StoragePage.Visibility = sender == StorageTab ? Visibility.Visible : Visibility.Collapsed;
        RuntimePage.Visibility = sender == RuntimeTab ? Visibility.Visible : Visibility.Collapsed;
        if (sender == RuntimeTab)
        {
            Status.Text = "归档与启用版本不会授予写入权限。";
            if (IsLoaded) RefreshWorker(sender, e);
        }
        else if (sender == HomeTab && _report == null) Status.Text = "选择新建或打开已有规则库";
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
        UseLibrary.Content = "保存为版本";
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
        ResultsTab.IsEnabled = Dismiss.IsEnabled = true;
        ResultsTab.IsChecked = true;
        RefreshList();
        Status.Text = $"检查完成   ·   {data.Rules.Count} 条规则   ·   {data.Baselines.Count} 条基线   ·   " +
                      (data.Settings == null ? "无设置副本" : "含设置副本") + "   ·   未执行任何操作";
    }

    private static bool NeedsAttention(RulePreview row) =>
        row.State is ReviewState.Blocked or ReviewState.Conflict or ReviewState.Review;

    private void SetRows(ReviewReport report)
    {
        AllFilter.Content = report.Rows.Count.ToString();
        AttentionFilter.Content = report.Rows.Count(NeedsAttention).ToString();
        ReadyFilter.Content = report.Rows.Count(row => row.State == ReviewState.Ready).ToString();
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

    private void RefreshList()
    {
        if (_report == null)
            return;

        IEnumerable<RulePreview> matches = _report.Rows;
        if (AttentionFilter.IsChecked == true)
            matches = matches.Where(NeedsAttention);
        else if (OffFilter.IsChecked == true)
            matches = matches.Where(IsInactive);
        else if (ReadyFilter.IsChecked == true)
            matches = matches.Where(row => row.State == ReviewState.Ready);

        var query = Search.Text.Trim();
        if (query.Length != 0)
        {
            bool Contains(string text) => text.Contains(query, StringComparison.OrdinalIgnoreCase);
            matches = matches.Where(row => Contains(row.Name) || Contains(row.Module) ||
                Contains(row.StateLabel) || Contains(row.Target) || Contains(row.Action) ||
                Contains(row.MoreTargets) || Contains(row.Reason) || Contains(row.Id.ToString()));
        }

        var visible = matches.ToList();
        Rules.ItemsSource = visible;
        ResultCount.Text = $"显示 {visible.Count} 条规则";
        EmptyResults.Visibility = visible.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyResults.Text = _report.Rows.Count == 0 ? "备份中没有规则。" : "没有匹配的规则，请更改搜索或筛选条件。";
        if (visible.Count != 0)
        {
            Rules.SelectedIndex = 0;
            Rules.ScrollIntoView(visible[0]);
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

        await RunAsync("正在保存本机副本…", () =>
        {
            _store.Save(data);
            return "已保存本机副本，可在「本机副本」中重新打开。";
        }, message => Status.Text = message);
    }

    private async void OnLoad(object sender, RoutedEventArgs e)
    {
        await RunAsync("正在读取本机副本…", () =>
        {
            var data = _store.Load();
            return data == null ? null : Preview.Analyze(data);
        }, report =>
        {
            if (report == null)
                Status.Text = "当前没有已保存的副本。请先检查备份，再选择「保存本机副本」。";
            else
                ShowReport(report);
        });
    }

    private async void OnClear(object sender, RoutedEventArgs e)
    {
        if (!Confirm("清除本机数据库中的预览副本？此操作无法撤销。\n\n当前窗口、2.x 原始数据和已导出的报告均会保留。"))
            return;

        await RunAsync("正在清除本机副本…", () =>
        {
            _store.Clear();
            return "已清除本机副本。";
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
        Dismiss.IsEnabled = ResultsTab.IsEnabled = false;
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
    }

    private void OnPreviewKey(object sender, KeyEventArgs e)
    {
        if (_busy || Keyboard.Modifiers != ModifierKeys.Control)
            return;
        switch (e.Key)
        {
            case Key.K: OnCommands(sender, e); break;
            case Key.N: OnAdd(sender, e); break;
            case Key.O: OnOpenFile(this, e); break;
            case Key.S when _report != null: OnSave(this, e); break;
            case Key.E when _report != null: OnExport(this, e); break;
            case Key.F when _report != null:
                ResultsTab.IsChecked = true;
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
        try { _preferences.Save(); }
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
