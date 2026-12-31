using System.ComponentModel;
using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;
using System.Windows;
using System.Windows.Input;
using EverDefault.Core.Model;
using Microsoft.Win32;

namespace EverDefault.Next.Desktop;

public partial class ExplorerWindow : Window
{
    private sealed class Choice(ExplorerEntry item, ExplorerSnapshot? snapshot, string? issue, bool selected, Action changed)
    {
        private bool _selected = selected;
        public ExplorerEntry Item { get; } = item;
        public ExplorerSnapshot? Snapshot { get; } = snapshot;
        public bool Eligible => Snapshot != null;
        public string PathLabel => Address(Item);
        public string Description => $"观察 {Item.Label}，{Item.Location}，{Item.Identifier}，{Item.Risk}";
        public string RemoveDescription => $"移除 {Item.Location} 的 {Item.Label}";
        public string Detail => Eligible || !ExplorerMaintenance.CanReview(Item) ? Item.Risk : "结构复杂或无法核实";
        public string Explanation => ExplorerMaintenance.Rejection(Item) ?? issue ?? (Eligible
            ? "先核对位置和内容，确认后备份并移除这一项。"
            : "只允许移除没有子项、额外值或特殊类型的普通入口，请检查权限和备份状态。");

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

    private sealed record History(ExplorerBackup Backup)
    {
        public ExplorerEntry Item => Backup.Snapshot.Item;
        public string When => Backup.CreatedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
        public string PathLabel => Address(Item);
        public bool Eligible => ExplorerMaintenance.CanReview(Item);
        public string RestoreDescription => $"恢复 {When} 备份的 {Item.Label}";
    }

    private static readonly JsonSerializerOptions DisplayJson = new()
    {
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.BasicLatin, UnicodeRanges.CjkUnifiedIdeographs)
    };
    private static string Address(ExplorerEntry item) => item.Root + "\\" + item.Identifier;
    private readonly bool _preview;
    private ExplorerMaintenance? _maintenance;
    private ExplorerScan? _scan;
    private Choice[] _items = [], _visible = [];
    private History[] _backups = [];
    private ExplorerSnapshot? _review;
    private ExplorerBackup? _restore;
    private bool _busy, _historyFailed;

    public ExplorerWindow()
    {
        InitializeComponent();
        EntriesTab.IsChecked = true;
    }

    // Offline renders and interaction checks must never scan or acquire a real writer.
    internal ExplorerWindow(ExplorerScan scan, IReadOnlyList<ExplorerSnapshot> eligible,
        IReadOnlyList<ExplorerBackup> backups) : this()
    {
        _preview = true;
        RefreshButton.IsEnabled = false;
        Display(scan, eligible, backups, "");
    }

    public IReadOnlyList<NameSpaceRule> SelectedRules { get; private set; } = [];

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        CatalogTheme.Apply(this);
        Search.Focus();
        if (!_preview) await RefreshAsync();
    }

    private async void OnRefresh(object sender, RoutedEventArgs e) => await RefreshAsync();

    private async Task RefreshAsync(string notice = "")
    {
        if (_busy || _preview || _review != null) return;
        _busy = true;
        Workspace.IsEnabled = false;
        Status.Text = "正在核对入口与本机备份…";
        try
        {
            // A failed scan must not prevent recovery. Never reuse authorizations across scans.
            var service = new ExplorerMaintenance(WindowsEnvironment.Root);
            var state = await Task.Run(() =>
            {
                IReadOnlyList<ExplorerBackup>? backups;
                ExplorerScan? scan;
                int skipped = 0;
                try { backups = service.Backups(out skipped); }
                catch (Exception ex) when (ex is not OutOfMemoryException) { backups = null; }
                try { scan = ExplorerCatalog.ReadCurrent(); }
                catch (Exception ex) when (ex is not OutOfMemoryException) { scan = null; }

                var eligible = new List<ExplorerSnapshot>();
                var issues = new Dictionary<ExplorerEntry, string>();
                if (scan != null && backups != null)
                    foreach (var item in scan.Items.Where(ExplorerMaintenance.CanReview))
                    {
                        try
                        {
                            var snapshot = service.Review(item);
                            if (snapshot.Item == item) eligible.Add(snapshot);
                            else issues[item] = "入口在扫描时发生变化，请重新扫描。";
                        }
                        catch (Exception ex) when (ex is not OutOfMemoryException)
                        {
                            issues[item] = ex is InvalidOperationException ? ex.Message : "无法核对当前入口，请检查访问权限。";
                        }
                    }
                return (scan, eligible, backups, issues, skipped);
            });
            if (!IsLoaded) return;
            _maintenance = service;
            if (state.skipped > 0) notice += $"有 {state.skipped} 份备份无法验证，已保留原文件。";
            Display(state.scan, state.eligible, state.backups, notice, state.issues);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _maintenance = null;
            Display(null, [], null, notice);
        }
        finally
        {
            _busy = false;
            Workspace.IsEnabled = true;
            UpdateSelection();
        }
    }

    private void Display(ExplorerScan? scan, IReadOnlyList<ExplorerSnapshot> eligible,
        IReadOnlyList<ExplorerBackup>? backups, string notice, Dictionary<ExplorerEntry, string>? issues = null)
    {
        var prior = _items.Where(c => c.Selected).Select(c => c.Item).ToHashSet();
        _scan = scan;
        _historyFailed = backups == null;
        var snapshots = eligible.Where(s => ExplorerMaintenance.CanReview(s.Item)).ToDictionary(s => s.Item);
        _items = (scan?.Items ?? []).Select(item =>
            new Choice(item, snapshots.GetValueOrDefault(item), issues?.GetValueOrDefault(item),
                prior.Contains(item), UpdateSelection)).ToArray();
        _backups = (backups ?? []).OrderByDescending(b => b.CreatedUtc).Select(b => new History(b)).ToArray();
        BackupRows.ItemsSource = _backups;
        BackupsTab.Content = _historyFailed ? "备份与恢复" : $"备份与恢复  ·  {_backups.Length}";
        ExportButton.IsEnabled = !_preview && scan is { UnavailableRoots: < 6 };
        Status.Text = notice + (scan?.Summary ?? "未能读取入口，请重新扫描。");
        if (_historyFailed) Status.Text += "无法读取备份，请检查文件和权限。已禁用移除。";
        if (_items.Count(c => c.Selected) < prior.Count)
            Status.Text += "已取消勾选发生变化或无法确认的入口。";
        Filter();
    }

    private void OnTab(object sender, RoutedEventArgs e)
    {
        if (_review != null && !_busy) EndReview();
        var history = BackupsTab.IsChecked == true;
        BackupRows.Visibility = BackupHint.Visibility = history ? Visibility.Visible : Visibility.Collapsed;
        EntryTools.Visibility = Rows.Visibility = ExportButton.Visibility = Accept.Visibility =
            history ? Visibility.Collapsed : Visibility.Visible;
        RefreshButton.Content = history ? "刷新" : "重新扫描";
        UpdateSelection();
    }

    private void OnFilter(object sender, RoutedEventArgs e)
    {
        if (Rows == null) return;
        if (_review != null && !_busy) EndReview();
        Filter();
    }

    private void Filter()
    {
        SearchHint.Visibility = Search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        _visible = _items.Where(c => c.Item.Matches(Search.Text)).ToArray();
        Rows.ItemsSource = _visible;
        UpdateSelection();
    }

    private void UpdateSelection()
    {
        if (BackupsTab.IsChecked == true)
        {
            Empty.Text = _historyFailed ? "备份读取失败，请检查后刷新。" : "尚无入口备份。";
            Empty.Visibility = _backups.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            Summary.Text = $"共 {_backups.Length} 条备份。恢复后仍保留历史记录。";
            Accept.IsEnabled = false;
            return;
        }
        Empty.Text = _items.Length == 0 ? "本次未读到入口。可前往「备份与恢复」查看历史记录。" : "没有匹配的入口，请换一个关键词。";
        Empty.Visibility = _visible.Length == 0 && !_busy ? Visibility.Visible : Visibility.Collapsed;
        var count = _items.Count(c => c.Selected);
        var hidden = count - _visible.Count(c => c.Selected);
        Summary.Text = $"显示 {_visible.Length} / {_items.Length} 项，已勾选 {count} 项" +
            (hidden > 0 ? $"（其中 {hidden} 项已被筛选隐藏）" : "");
        Accept.IsEnabled = !_busy && count > 0;
    }

    private void OnRemove(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: Choice choice }) PreviewRemoval(choice.Item);
    }

    private void OnRestore(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: History history }) PreviewRestore(history.Backup);
    }

    // The remove action is tied to one visible row, never the observation checkbox set.
    internal bool PreviewRemoval(ExplorerEntry item)
    {
        if (_busy || _review != null || EntriesTab.IsChecked != true || _historyFailed) return false;
        var choice = _visible.FirstOrDefault(c => c.Item == item);
        if (choice?.Snapshot is not { } snapshot || !Rows.Items.Contains(choice)) return false;
        ShowReview(snapshot, null);
        return true;
    }

    internal bool PreviewRestore(ExplorerBackup backup)
    {
        if (_busy || _review != null || BackupsTab.IsChecked != true) return false;
        var row = _backups.FirstOrDefault(r => r.Backup == backup && r.Eligible);
        if (row == null || !BackupRows.Items.Contains(row)) return false;
        ShowReview(row.Backup.Snapshot, row.Backup);
        return true;
    }

    private void ShowReview(ExplorerSnapshot snapshot, ExplorerBackup? restore)
    {
        _review = snapshot;
        _restore = restore;
        ReviewName.Text = snapshot.Item.Label;
        ReviewLocation.Text = snapshot.Item.Location +
            (restore == null ? "" : $"   ·   备份于 {restore.CreatedUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}");
        ReviewPath.Text = Address(snapshot.Item);
        ReviewValue.Text = snapshot.DefaultValue switch
        {
            null => "未设置默认值",
            "" => "空字符串（\"\"）",
            var text => JsonSerializer.Serialize(text, DisplayJson)
        };
        ReviewTitle.Text = restore == null ? "确认移除这一个入口？" : "确认恢复这一个入口？";
        ReviewNotice.Text = restore == null
            ? "请确认入口来源。Next 会先在本机备份并核验此入口和默认值，再移除入口。不会删除应用、文件或关联类。"
            : "仅在该位置仍为空时恢复入口和默认值。同名入口已存在时不会覆盖。恢复成功后仍保留这份备份。";
        ReviewStatus.Text = "操作后可能需要刷新资源管理器才能看到变化。";
        ConfirmChange.Content = restore == null ? "备份并移除" : "确认恢复";
        ConfirmChange.SetResourceReference(ForegroundProperty, restore == null ? "DangerBrush" : "AccentTextBrush");
        ConfirmChange.IsEnabled = !_preview && _maintenance != null;
        Workspace.Visibility = Visibility.Collapsed;
        ReviewPanel.Visibility = Visibility.Visible;
        CancelChange.Focus();
    }

    private void OnCancel(object sender, RoutedEventArgs e)
    {
        if (!_busy) EndReview();
    }

    private void EndReview()
    {
        _review = null;
        _restore = null;
        ReviewValue.Clear();
        ConfirmChange.IsEnabled = false;
        ReviewPanel.Visibility = Visibility.Collapsed;
        Workspace.Visibility = Visibility.Visible;
    }

    private async void OnConfirm(object sender, RoutedEventArgs e)
    {
        if (_busy || _preview || _review is not { } snapshot || _maintenance is not { } service) return;
        var backup = _restore;
        if (backup == null
            ? EntriesTab.IsChecked != true || !_visible.Any(c => ReferenceEquals(c.Snapshot, snapshot) &&
                c.Item.Matches(Search.Text) && Rows.Items.Contains(c))
            : BackupsTab.IsChecked != true || !_backups.Any(r => ReferenceEquals(r.Backup, backup) && BackupRows.Items.Contains(r)))
        {
            EndReview();
            Status.Text = "清单已变化，操作已取消。请重新选择。";
            return;
        }

        _busy = true;
        ReviewPanel.IsEnabled = false;
        ReviewStatus.Text = backup == null ? "正在复核并备份入口…" : "正在核对原位置并恢复…";
        string notice;
        try
        {
            await Task.Run(() =>
            {
                EntryPoint.UserEnvironment().Scope.EnsureAllowed();
                if (backup == null) service.Remove(snapshot);
                else service.Restore(backup);
            });
            notice = backup == null ? "已备份并移除一项，可在「备份与恢复」中还原。" : "入口已恢复，历史备份已保留。";
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            notice = ex is InvalidOperationException ? ex.Message : "操作未完成，请核对入口、备份和访问权限。";
            notice += "请查看刷新后的清单和备份。";
        }
        finally
        {
            _busy = false;
            ReviewPanel.IsEnabled = true;
            EndReview();
        }
        await RefreshAsync(notice);
    }

    private void OnExport(object sender, RoutedEventArgs e)
    {
        if (_preview || _busy || _review != null || _scan is not { } scan) return;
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
        if (_busy || _review != null || EntriesTab.IsChecked != true) return;
        SelectedRules = _items.Where(c => c.Selected).Select(c => c.Item.ToRule()).ToArray();
        if (SelectedRules.Count > 0) DialogResult = true;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (_review == null) return;
        e.Cancel = true;
        if (!_busy) EndReview();
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        Close();
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
