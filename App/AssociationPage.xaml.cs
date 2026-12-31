using System.Diagnostics;
using System.IO;
using System.Windows;
using Microsoft.Win32;

namespace EverDefault.Next.Desktop;

public partial class AssociationPage : RuleForm
{
    private sealed record Row(AssociationResult Result)
    {
        public AssociationGoal Goal => Result.Goal;
        public string App => string.IsNullOrEmpty(Goal.AppName) ? "未标注应用名" : Goal.AppName;
        public string Label => Result.State switch
        {
            AssociationState.Match => "已一致",
            AssociationState.Changed => "与规则不同",
            AssociationState.Missing => "未指定",
            AssociationState.Ineffective => "未生效",
            AssociationState.Denied => "无读取权限",
            _ => "查询失败"
        };
        public string Effective => Result.Unavailable ? "无法核实" :
            Result.Effective is not { } id || id.Equals("Undecided", StringComparison.OrdinalIgnoreCase)
                ? "未确定" : id;
        public string Saved => Result.Unavailable ? "请稍后重试" : Result.Saved == null ? "用户未指定" :
            string.Equals(Result.Saved, Result.Effective, StringComparison.OrdinalIgnoreCase)
                ? "与用户选择相同" : "用户选择  " + Result.Saved;

        public bool Contains(string term) => Goal.Label.Contains(term, StringComparison.OrdinalIgnoreCase) ||
            Goal.Expected.Contains(term, StringComparison.OrdinalIgnoreCase) || App.Contains(term, StringComparison.OrdinalIgnoreCase) ||
            Effective.Contains(term, StringComparison.OrdinalIgnoreCase) || Saved.Contains(term, StringComparison.OrdinalIgnoreCase);
    }

    private readonly AssociationReview _review;
    private CancellationTokenSource? _visit;
    private Row[] _rows = [];
    private Window? _window;
    private bool _busy, _awaitingReturn;
    private string? _failure;

    internal AssociationPage(AssociationReview review)
    {
        InitializeComponent();
        _review = review;
        All.IsChecked = true;
        Export.IsEnabled = review.PolicyError == null;
        Export.ToolTip = review.PolicyError ?? $"供管理员复核，包括全部 {review.PolicyCount} 项还原目标，不受筛选影响。";
        ShowNote();
    }

    private void ShowNote() => Note.Text =
        (_review.ExcludedRules > 0 ? $"已跳过 {_review.ExcludedRules} 条暂停、停用或未就绪的规则。 " : "") +
        (_review.PolicyError ?? $"策略包含 {_review.PolicyCount} 项还原目标，供管理员复核。导出不会修改本机。");

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_visit != null) return;
        _visit = new();
        _window = Window.GetWindow(this);
        if (_window != null) _window.Activated += OnReturn;
        await RefreshAsync();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (_window != null) _window.Activated -= OnReturn;
        _window = null;
        var visit = _visit;
        _visit = null;
        _busy = _awaitingReturn = false;
        visit?.Cancel();
        visit?.Dispose();
    }

    private async void OnReturn(object? sender, EventArgs e)
    {
        if (!_awaitingReturn) return;
        _awaitingReturn = false;
        await RefreshAsync();
    }

    private async void OnRefresh(object sender, RoutedEventArgs e) => await RefreshAsync();

    private void Busy(bool busy)
    {
        _busy = busy;
        Refresh.IsEnabled = List.IsEnabled = !busy;
        Export.IsEnabled = !busy && _review.PolicyError == null;
    }

    private async Task RefreshAsync()
    {
        if (_busy || !IsLoaded || _visit == null) return;
        _awaitingReturn = false;
        Busy(true);
        ShowNote();
        CheckedAt.Text = "正在向 Windows 核对…";
        var token = _visit.Token;
        try
        {
            var results = await Task.Run(() => _review.Scan(token), token);
            if (!token.IsCancellationRequested) ShowResults(results);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (token.IsCancellationRequested) return;
            _failure = "无法查询当前用户的默认应用。请在普通桌面账户中重试。";
            _rows = [];
            All.Content = Different.Content = Unavailable.Content = Matched.Content = "—";
            CheckedAt.Text = "查询失败";
            Filter();
        }
        finally { if (!token.IsCancellationRequested) Busy(false); }
    }

    internal void ShowResults(AssociationResult[] results)
    {
        _failure = null;
        _rows = results.OrderBy(r => r.Matches ? 2 : r.Unavailable ? 1 : 0).Select(r => new Row(r)).ToArray();
        All.Content = results.Length.ToString();
        Different.Content = results.Count(r => !r.Matches && !r.Unavailable).ToString();
        Matched.Content = results.Count(r => r.Matches).ToString();
        Unavailable.Content = results.Count(r => r.Unavailable).ToString();
        CheckedAt.Text = $"核对时间  {DateTime.Now:HH:mm:ss}";
        Filter();
    }

    private void OnFilter(object sender, RoutedEventArgs e) => Filter();

    private void Filter()
    {
        if (List == null) return;
        var term = Search.Text.Trim();
        Placeholder.Visibility = Search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        var found = _rows.Where(row => (All.IsChecked == true ||
            Matched.IsChecked == true && row.Result.Matches ||
            Different.IsChecked == true && !row.Result.Matches && !row.Result.Unavailable ||
            Unavailable.IsChecked == true && row.Result.Unavailable) &&
            (term.Length == 0 || row.Contains(term))).ToArray();
        List.ItemsSource = found;
        Empty.Text = _failure ?? (term.Length > 0 ? "没有匹配的格式或应用。" :
            Different.IsChecked == true ? "本次没有需要调整的关联。请同时检查「无法核实」。" : "此分类下没有关联。");
        Empty.Visibility = found.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    internal static void OpenSettings(string uri)
    {
        // An existing Settings window need not return a new process handle.
        using var launched = Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true });
    }

    private async void OnSettings(object sender, RoutedEventArgs e)
    {
        if (_busy || _visit == null || sender is not FrameworkElement { DataContext: Row row }) return;
        var token = _visit.Token;
        Busy(true);
        string uri;
        try { uri = await Task.Run(() => DefaultSettingsLink.Resolve(row.Goal.Target, row.Goal.Expected)); }
        finally { if (!token.IsCancellationRequested && IsLoaded) Busy(false); }
        if (token.IsCancellationRequested || !IsLoaded) return;
        _awaitingReturn = true;
        Note.Text = $"请在 Windows 中找到 {row.Goal.Label}，选择 {row.App}。返回后会重新核对。";
        try { OpenSettings(uri); }
        catch (Exception)
        {
            if (uri != DefaultSettingsLink.General)
            {
                try { OpenSettings(DefaultSettingsLink.General); return; }
                catch (Exception) { }
            }
            Note.Text = "请手动打开「设置 → 应用 → 默认应用」，更改后返回复查。";
        }
    }

    private void OnExport(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is not MainWindow window || _review.PolicyError != null || _busy) return;
        var rows = _review.Goals.Where(g => g.Restore).Select(g => $"{g.Label}   →   {g.AppName}   ·   {g.Expected}");
        var dialog = window.BuildReviewDialog("确认导出策略",
            $"将导出本次核对范围内全部 {_review.PolicyCount} 项还原目标，包含已一致的项目，不受搜索和筛选影响。" +
            "仅供受管设备管理员复核。部署后可能影响设备上的多个用户。请核实应用已安装且标识有效。Next 不会部署策略或改动本机。",
            rows);
        dialog.Owner = window;
        if (dialog.ShowDialog() != true) return;
        var picker = new SaveFileDialog
        {
            Title = "新建策略文件（不覆盖已有文件）", FileName = "DefaultAssociations.xml",
            DefaultExt = ".xml", Filter = "默认应用策略 (*.xml)|*.xml", OverwritePrompt = false
        };
        if (picker.ShowDialog(window) != true) return;
        try
        {
            _review.ExportPolicy(picker.FileName);
            Note.Text = $"已导出 {_review.PolicyCount} 项供管理员复核。未部署策略。";
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Note.Text = File.Exists(picker.FileName) ? "目标文件已存在，请换个新文件名。" : "导出失败，请检查应用名称和目录权限。";
        }
    }
}
