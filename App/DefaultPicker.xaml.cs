using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using EverDefault.Core.Model;

namespace EverDefault.Next.Desktop;

public partial class DefaultPicker : RuleForm
{
    private sealed class Choice(DefaultAssociation item, DefaultCoverage coverage, bool selected, Action changed) : INotifyPropertyChanged
    {
        private bool _selected = coverage == DefaultCoverage.Available && selected;
        public DefaultAssociation Item { get; } = item;
        public bool CanAdd => coverage == DefaultCoverage.Available;
        public string Badge => coverage switch
        {
            DefaultCoverage.Covered => "已添加",
            DefaultCoverage.Disabled => "已停用",
            DefaultCoverage.Conflict => "目标冲突",
            _ => ""
        };
        public string Description => $"{Item.Label}，{Item.AppName}，{Item.ProgId}" + (CanAdd ? "" : "，" + Badge);
        public event PropertyChangedEventHandler? PropertyChanged;

        public bool Selected
        {
            get => _selected;
            set
            {
                if (SetChecked(value)) changed();
            }
        }

        // Batch changes still notify the checkbox, but refresh the totals only once.
        public bool SetChecked(bool value)
        {
            if (!CanAdd || _selected == value) return false;
            _selected = value;
            PropertyChanged?.Invoke(this, new(nameof(Selected)));
            return true;
        }
    }

    private sealed record ChoiceGroup(string Title, Choice[] Rows)
    {
        public bool CanAdd => Rows.Any(row => row.CanAdd);
    }

    private readonly DefaultRuleCoverage _coverage;
    private Choice[] _items = [];
    private Choice[] _visible = [];
    private bool _busy;

    public DefaultPicker() : this([]) { }

    public DefaultPicker(IEnumerable<RuleBase> existingRules)
    {
        _coverage = new DefaultRuleCoverage(existingRules);
        InitializeComponent();
    }

    internal void UseSaveOnly()
    {
        PickerHint.Text = "与 2.x 分工中。新关联仅保存到本机，可手动核对，Next 不会在后台检查。";
        Accept.Visibility = Visibility.Collapsed;
    }

    internal DefaultPicker(DefaultScan scan, IEnumerable<RuleBase>? existingRules = null) : this(existingRules ?? [])
    {
        ShowScan(scan, new Dictionary<string, string>());
        Filter();
    }

    public IReadOnlyList<DefaultAppRule> SelectedRules { get; private set; } = [];

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        Search.Focus();
        await RefreshAsync();
    }

    private async void OnRefresh(object sender, RoutedEventArgs e) => await RefreshAsync();

    private async Task RefreshAsync()
    {
        if (_busy) return;
        _busy = true;
        RefreshButton.IsEnabled = Groups.IsEnabled = false;
        var prior = _items.Where(c => c.Selected).ToDictionary(c => c.Item.Target, c => c.Item.ProgId);
        Status.Text = "正在查询当前用户的默认应用…";
        UpdateSelection();
        try
        {
            var scan = await Task.Run(DefaultCatalog.ReadCurrent);
            if (!IsLoaded) return;
            ShowScan(scan, prior);
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or UnauthorizedAccessException
            or PlatformNotSupportedException or TypeLoadException or DllNotFoundException)
        {
            _items = [];
            Status.Text = "系统未能提供默认关联，请稍后刷新。";
        }
        finally
        {
            _busy = false;
            RefreshButton.IsEnabled = Groups.IsEnabled = true;
            Filter();
        }
    }

    private void ShowScan(DefaultScan scan, IReadOnlyDictionary<string, string> prior)
    {
        _items = scan.Items.Select(item => new Choice(item, _coverage.Check(item.Target, item.ProgId),
            prior.TryGetValue(item.Target, out var id) &&
            string.Equals(id, item.ProgId, StringComparison.OrdinalIgnoreCase), UpdateSelection)).ToArray();
        Status.Text = $"另有 {scan.Missing} 项未指定、{scan.Unavailable} 项无法确认或已失效。";
        if (_items.Any(c => !c.CanAdd))
            Status.Text += "已添加、已停用或目标冲突的项目不可重复添加，请修改原规则。";
        if (_items.Count(c => c.Selected) < prior.Count)
            Status.Text += "已取消勾选发生变化或无法确认的关联。";
    }

    private void OnFilter(object sender, RoutedEventArgs e)
    {
        if (Summary != null) Filter();
    }

    private void Filter()
    {
        var query = Search.Text.Trim();
        _visible = _items.Where(c => c.Item.Matches(query) || c.Badge.Contains(query)).ToArray();
        var byApp = ByApp.IsChecked == true;
        Groups.ItemsSource = _visible.GroupBy(c => byApp ? c.Item.AppName : c.Item.Category,
                StringComparer.OrdinalIgnoreCase)
            .Select(g => new ChoiceGroup($"{g.Key}  ·  {g.Count()} 项", g.ToArray())).ToArray();
        Empty.Text = _items.Length == 0
            ? "没有可添加的关联。可先在 Windows 设置中选择默认应用，然后刷新。"
            : "没有匹配的应用或格式，请换一个关键词。";
        Empty.Visibility = _visible.Length == 0 && !_busy ? Visibility.Visible : Visibility.Collapsed;
        Scroll.ScrollToTop();
        UpdateSelection();
    }

    private void UpdateSelection()
    {
        var count = _items.Count(c => c.Selected);
        var visibleSelected = _visible.Count(c => c.Selected);
        var hidden = count - visibleSelected;
        Summary.Text = $"显示 {_visible.Length} / {_items.Length} 项，已选 {count} 项" +
            (hidden > 0 ? $"（其中 {hidden} 项已被筛选隐藏）" : "");
        OnlySave.IsEnabled = Accept.IsEnabled = ClearButton.IsEnabled = !_busy && count > 0;
        SelectButton.IsEnabled = !_busy && _visible.Any(c => c.CanAdd && !c.Selected);
    }

    private void OnSelectGroup(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ChoiceGroup group }) SetSelection(group.Rows, true);
    }

    private void OnSelectVisible(object sender, RoutedEventArgs e) => SetSelection(_visible, true);

    private void OnClear(object sender, RoutedEventArgs e) => SetSelection(_items, false);

    private void SetSelection(Choice[] choices, bool selected)
    {
        if (_busy) return;
        foreach (var choice in choices) choice.SetChecked(selected);
        UpdateSelection();
    }

    private void OnSettings(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("ms-settings:defaultapps") { UseShellExecute = true });
            Status.Text = "在 Windows 中完成更改后，请点“刷新”重新读取关联。";
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or UnauthorizedAccessException)
        {
            Status.Text = "请手动打开 Windows 设置 → 应用 → 默认应用，完成后刷新。";
        }
    }

    public bool ObserveAfterSave { get; private set; }

    private void OnAccept(object sender, RoutedEventArgs e)
    {
        if (_busy || !OnlySave.IsEnabled) return;
        ObserveAfterSave = sender == Accept && Accept.Visibility == Visibility.Visible;
        SelectedRules = DefaultCatalog.CreateRules(_items.Where(c => c.Selected).Select(c => c.Item));
        if (SelectedRules.Count > 0)
            AcceptForm();
    }

}

internal static class CatalogTheme
{
    public static void Apply(Window dialog)
    {
        var theme = dialog.Owner?.Resources.MergedDictionaries.FirstOrDefault()?.Source;
        if (theme?.OriginalString.EndsWith("/Themes/Dark.xaml", StringComparison.OrdinalIgnoreCase) == true)
            dialog.Resources.MergedDictionaries[0] = new ResourceDictionary { Source = theme };
    }
}
