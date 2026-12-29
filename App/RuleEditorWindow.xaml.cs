using System.IO;
using System.Windows;
using System.Windows.Controls;
using EverDefault.Core.Model;
using EverDefault.Registry.Access;

namespace EverDefault.Next.Desktop;

public partial class RuleEditorWindow : Window
{
    private readonly RuleDraft _draft;
    public RuleBase? Result { get; private set; }

    public RuleEditorWindow(RuleBase? source = null)
    {
        _draft = new RuleDraft(source);
        InitializeComponent();
        DataContext = _draft;
        Title = source == null ? "新建规则" : "编辑规则";
        bool advanced = _draft.LegacyConditions || _draft.Priority != "0" ||
            _draft.MinOs != OsFamily.Win7 || _draft.MaxOs != OsFamily.Win11 ||
            _draft.Mappings.Length > 0 || _draft.AppName.Length > 0 || _draft.AppPath.Length > 0;
        (advanced ? Advanced : Basic).IsChecked = true;
        ModuleTabs.IsEnabled = source == null;
        (source switch
        {
            CustomRegistryRule => ValueTab,
            NameSpaceRule => EntryTab,
            _ => AppTab
        }).IsChecked = true;
        (_draft.Mode switch
        {
            RuleMode.Manual => ManualMode,
            RuleMode.Schedule => Scheduled,
            _ => MonitorMode
        }).IsChecked = true;
        string[] versions = ["未指定", "Windows 7", "Windows 8", "Windows 10", "Windows 11"];
        Lower.ItemsSource = Upper.ItemsSource = versions;
        Lower.SelectedIndex = (int)_draft.MinOs;
        Upper.SelectedIndex = (int)_draft.MaxOs;
        if (_draft.LegacyConditions)
        {
            LegacyPanel.Visibility = Visibility.Visible;
            SimplePanels.Visibility = Visibility.Collapsed;
            LegacyText.Text = source switch
            {
                CustomRegistryRule value =>
                    $"{_draft.Keys}\r\n值名称　{_draft.ValueName}\r\n条件　{_draft.Match}　{value.ExpectedKind}\r\n原操作　{_draft.Action}",
                NameSpaceRule entry => $"{_draft.EntryPaths}\r\n条件　{entry.MatchType}　{_draft.EntryId}",
                _ => ""
            };
        }
        else
        {
            (_draft.Action == RuleAction.Restore ? Restore : LogOnly).IsChecked = true;
            (_draft.Match == ValueMatchType.AnyChange ? Baseline : Exact).IsChecked = true;
            (_draft.Kind.ToUpperInvariant() switch
            {
                "DWORD" => IntKind,
                "QWORD" => LongKind,
                _ => TextKind
            }).IsChecked = true;
        }

        Loaded += (_, _) =>
        {
            CatalogTheme.Apply(this);
            RuleName.Focus();
            RuleName.SelectAll();
        };
    }

    private void OnPreset(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string preset }) return;
        var files = preset.StartsWith('.');
        var field = files ? ExtensionInput : ProtocolInput;
        var existing = field.Text.Split([',', '，', ';', '；', ' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(item => files ? DefaultAppRule.NormalizeExtension(item) : DefaultAppRule.NormalizeProtocol(item))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        string extra = string.Join(", ", preset.Split(' ').Where(item => !existing.Contains(item)));
        if (extra.Length == 0) return;
        field.CaretIndex = field.Text.Length;
        field.Select(field.Text.Length, 0);
        field.SelectedText = field.Text.Length == 0 ? extra : ", " + extra;
        field.CaretIndex = field.Text.Length;
        field.Focus();
    }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        _draft.Module = AppTab.IsChecked == true ? RuleModule.DefaultApp :
            ValueTab.IsChecked == true ? RuleModule.CustomRegistry : RuleModule.NameSpace;
        _draft.Mode = Scheduled.IsChecked == true ? RuleMode.Schedule :
            ManualMode.IsChecked == true ? RuleMode.Manual : RuleMode.Monitor;
        _draft.MinOs = (OsFamily)Lower.SelectedIndex;
        _draft.MaxOs = (OsFamily)Upper.SelectedIndex;
        if (_draft.Module == RuleModule.CustomRegistry && !_draft.LegacyConditions)
        {
            _draft.Action = Restore.IsChecked == true ? RuleAction.Restore : RuleAction.LogOnly;
            _draft.Match = Exact.IsChecked == true ? ValueMatchType.Exact : ValueMatchType.AnyChange;
            if (_draft.Match == ValueMatchType.Exact)
            {
                var kind = IntKind.IsChecked == true ? "DWord" : LongKind.IsChecked == true ? "QWord" : "String";
                if (!kind.Equals(_draft.Kind, StringComparison.OrdinalIgnoreCase)) _draft.Kind = kind;
            }
        }

        try
        {
            var edited = _draft.Build();
            if (edited is CustomRegistryRule value && !_draft.LegacyConditions &&
                _draft.Action == RuleAction.Restore && !SupportedTargets(value) &&
                MessageBox.Show(this, "这组目标超出允许还原的范围，整条规则只能观察。仍要保存原有还原意图吗？",
                    "仅观察", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
                return;
            Result = edited;
            DialogResult = true;
        }
        catch (InvalidDataException ex)
        {
            Advanced.IsChecked = true;
            Feedback.SetResourceReference(TextBlock.ForegroundProperty, "DangerBrush");
            Feedback.Text = ex.Message;
        }
    }

    private static bool SupportedTargets(CustomRegistryRule rule) =>
        rule.KeyPatterns.Count is >= 1 and <= 32 && rule.KeyPatterns.All(raw =>
        {
            var path = RegPath.Parse(raw);
            return path.Hive == RegistryHiveRoot.CurrentUser &&
                   ProtectionPolicy.IsAllowed(new ValueTarget(path.SubKey, rule.ValueName));
        });
}
