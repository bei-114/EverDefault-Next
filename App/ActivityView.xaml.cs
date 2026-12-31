using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace EverDefault.Next.Desktop;

public partial class ActivityView : UserControl
{
    private sealed record Row(string Time, string Result, string Id, bool Attention, bool Failed);
    private readonly ActivityLog _log = new(WindowsEnvironment.Root);
    private IReadOnlyList<Observation> _history = [];
    private IReadOnlyList<Observation> _visible = [];
    private bool _readFailed;

    public ActivityView()
    {
        InitializeComponent();
        ShowResults();
    }

    internal void Search()
    {
        Query.Focus();
        Query.SelectAll();
    }

    internal void Export()
    {
        if (Actions.IsEnabled && ExportButton.IsEnabled) ExportHistory(this, new RoutedEventArgs());
    }

    private async void Refresh(object sender, RoutedEventArgs e) => await Reload();

    internal Task OpenAsync() => Reload();

    private async Task Reload(bool clear = false)
    {
        if (!Actions.IsEnabled) return;
        Actions.IsEnabled = false;
        Status.Text = clear ? "正在清空…" : "正在读取…";
        try
        {
            _history = await Task.Run(() =>
            {
                if (clear) _log.Clear();
                return _log.Read();
            });
            _readFailed = false;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _history = [];
            _readFailed = true;
        }
        finally
        {
            Actions.IsEnabled = true;
            ShowResults();
        }
    }

    private void OnFilter(object sender, RoutedEventArgs e)
    {
        if (IsInitialized && Actions.IsEnabled) ShowResults();
    }

    private void ShowResults()
    {
        Placeholder.Visibility = Query.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        _visible = ActivityLog.Filter(_history, (ActivityFilter)Outcome.SelectedIndex, Query.Text);
        Rows.ItemsSource = _visible.Select(entry => new Row(entry.CheckedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"),
            entry.Message, entry.RuleId.ToString("D"), entry.Matches != true, !entry.Success)).ToArray();
        ExportButton.IsEnabled = _visible.Count != 0;
        Empty.Visibility = _visible.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        Empty.Text = _readFailed ? "无法读取活动记录，请检查文件完整性和访问权限后刷新。" :
            _history.Count == 0 ? "暂无记录。开始观察后，Next 会在这里记录重要变化。" : "没有匹配的记录，请调整筛选条件。";
        Status.Text = _readFailed ? "本次操作未完成。" : $"已显示 {_visible.Count} 条，共 {_history.Count} 条记录。";
    }

    private async void ExportHistory(object sender, RoutedEventArgs e)
    {
        var picker = new SaveFileDialog
        {
            Title = "将筛选结果导出到新文件",
            Filter = "CSV 文件 (*.csv)|*.csv",
            DefaultExt = ".csv",
            FileName = $"EverDefault-活动记录-{DateTime.Now:yyyyMMdd-HHmmss}.csv",
            OverwritePrompt = false
        };
        if (picker.ShowDialog(Window.GetWindow(this)) != true) return;
        var selected = _visible;
        var path = picker.FileName;
        Actions.IsEnabled = false;
        try
        {
            await Task.Run(() => ActivityLog.Export(selected, path));
            Status.Text = $"已导出 {selected.Count} 条记录，文件中时间为 UTC。";
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Status.Text = "导出失败。请检查目标目录权限并选择新的 CSV 文件名。";
        }
        finally { Actions.IsEnabled = true; }
    }

    private async void ClearHistory(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(Window.GetWindow(this), "清空本机所有活动记录，包括筛选隐藏的记录？此操作无法撤销。\n\n" +
            "各版本的检查进度、最近检查和修复撤销记录均会保留。", "清空活动记录",
            MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes)
            await Reload(clear: true);
    }
}
