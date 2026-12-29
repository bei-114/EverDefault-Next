using System.IO;
using System.Windows;
using EverDefault.Core.Model;
using Microsoft.Win32;

namespace EverDefault.Next.Desktop;

public partial class ExplorerWindow : Window
{
    private sealed class Choice(ExplorerEntry item, bool selected, Action changed)
    {
        private bool _selected = selected;
        public ExplorerEntry Item { get; } = item;
        public string Description => $"{Item.Label}，{Item.Location}，{Item.Identifier}，{Item.Risk}";

        public bool Selected
        {
            get => _selected;
            set
            {
                if (_selected == value) return;
                _selected = value;
                changed();
            }
        }
    }

    private ExplorerScan? _scan;
    private Choice[] _items = [];
    private Choice[] _visible = [];
    private bool _busy;

    public ExplorerWindow() => InitializeComponent();

    public IReadOnlyList<NameSpaceRule> SelectedRules { get; private set; } = [];

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        CatalogTheme.Apply(this);
        Search.Focus();
        await RefreshAsync();
    }

    private async void OnRefresh(object sender, RoutedEventArgs e) => await RefreshAsync();

    private async Task RefreshAsync()
    {
        if (_busy) return;
        _busy = true;
        RefreshButton.IsEnabled = Rows.IsEnabled = ExportButton.IsEnabled = Accept.IsEnabled = false;
        Status.Text = "正在读取此电脑和桌面入口…";
        var prior = _items.Where(c => c.Selected).Select(c => c.Item).ToHashSet();
        try
        {
            var scan = await Task.Run(ExplorerCatalog.ReadCurrent);
            if (!IsLoaded) return;
            _scan = scan;
            _items = scan.Items.Select(item => new Choice(item, prior.Contains(item), UpdateSelection)).ToArray();
            Status.Text = scan.Summary;
            if (_items.Count(c => c.Selected) < prior.Count)
                Status.Text += "已取消勾选发生变化或无法确认的入口。";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException
            or PlatformNotSupportedException)
        {
            _scan = null;
            _items = [];
            Status.Text = "未能读取注册位置，请稍后重新扫描。";
        }
        finally
        {
            _busy = false;
            RefreshButton.IsEnabled = Rows.IsEnabled = true;
            ExportButton.IsEnabled = _scan is { UnavailableRoots: < 6 };
            Filter();
        }
    }

    private void OnFilter(object sender, RoutedEventArgs e)
    {
        if (IsLoaded) Filter();
    }

    private void Filter()
    {
        _visible = _items.Where(c => c.Item.Matches(Search.Text)).ToArray();
        Rows.ItemsSource = _visible;
        Empty.Text = _items.Length == 0 ? "本次未读到可添加的入口。" : "没有匹配的入口，请换一个关键词。";
        Empty.Visibility = _visible.Length == 0 && !_busy ? Visibility.Visible : Visibility.Collapsed;
        UpdateSelection();
    }

    private void UpdateSelection()
    {
        var count = _items.Count(c => c.Selected);
        var hidden = count - _visible.Count(c => c.Selected);
        Summary.Text = $"显示 {_visible.Length} / {_items.Length} 项，已选 {count} 项" +
            (hidden > 0 ? $"（其中 {hidden} 项已被筛选隐藏）" : "");
        Accept.IsEnabled = !_busy && count > 0;
    }

    private void OnExport(object sender, RoutedEventArgs e)
    {
        if (_busy || _scan is not { } scan) return;
        var dialog = new SaveFileDialog
        {
            FileName = $"资源管理器入口-{DateTime.Now:yyyyMMdd-HHmmss}.txt",
            DefaultExt = ".txt",
            Filter = "文本清单 (*.txt)|*.txt",
            Title = "导出全部入口，请选择新文件",
            OverwritePrompt = false
        };
        if (dialog.ShowDialog(this) != true) return;
        if (!string.Equals(Path.GetExtension(dialog.FileName), ".txt", StringComparison.OrdinalIgnoreCase))
        {
            Status.Text = "请选择 .txt 文本文件。";
            return;
        }
        try
        {
            using (var file = new FileStream(dialog.FileName, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(file))
                writer.Write(scan.ToText());
            Status.Text = $"已导出 {scan.Items.Count} 项。{scan.Summary}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException
            or System.Security.SecurityException)
        {
            Status.Text = "无法创建清单，请选用可写目录和未使用的文件名。";
        }
    }

    private void OnAccept(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        SelectedRules = _items.Where(c => c.Selected).Select(c => c.Item.ToRule()).ToArray();
        if (SelectedRules.Count > 0)
            DialogResult = true;
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
