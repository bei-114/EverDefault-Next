using System.IO;
using System.Windows;
using System.Windows.Controls;
using EverDefault.Core.Model;
using EverDefault.Registry.Access;

namespace EverDefault.Next.Desktop;

public partial class RuleEditor : RuleForm
{
    private readonly RuleDraft _draft;
    public RuleBase? Result { get; private set; }
    public bool RunAfterSave { get; private set; }
    public bool ApplyDisabled { get; private set; }
    public bool ObserveOnly { get; private set; }

    public RuleEditor(RuleBase? source = null, bool preference = false, bool editingLive = false, bool split = false)
    {
        _draft = new RuleDraft(source);
        InitializeComponent();
        ValueNames.ItemsSource = ProtectionPolicy.AllowedNames;
        DataContext = _draft;
        FormTitle.Text = source == null ? "新建规则" : "编辑规则";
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

        if (preference && source == null)
        {
            ValueTab.IsChecked = Restore.IsChecked = Baseline.IsChecked = true;
            FormTitle.Text = "保护应用偏好";
        }
        void ShowAction(object? sender, RoutedEventArgs args)
        {
            bool repair = ValueTab.IsChecked == true && Restore.IsChecked == true && !_draft.LegacyConditions;
            if (split)
            {
                bool skip = AppTab.IsChecked == true;
                SaveAndRun.Visibility = skip ? Visibility.Collapsed : Visibility.Visible;
                Feedback.Text = skip ? "已与 2.x 分工。默认应用只保存到本机，可手动核对。" :
                    "启用时自动连接后台，写入前会列出目标。";
            }
            SaveAndRun.IsEnabled = RuleEnabled.IsChecked == true || editingLive;
            SaveAndRun.Content = editingLive && RuleEnabled.IsChecked != true ? "保存并停用" : repair ? ManualMode.IsChecked == true ? "保存并修复一次" : "保存并保护"
                : ManualMode.IsChecked == true ? "保存并检查" : "保存并观察";
        }
        AddHandler(System.Windows.Controls.Primitives.ToggleButton.CheckedEvent, new RoutedEventHandler(ShowAction));
        AddHandler(System.Windows.Controls.Primitives.ToggleButton.UncheckedEvent, new RoutedEventHandler(ShowAction));
        ShowAction(null, new());
        Loaded += (_, _) =>
        {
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
            ObserveOnly = _draft.LegacyConditions || edited is CustomRegistryRule value &&
                _draft.Action == RuleAction.Restore && !SupportedTargets(value);
            if (ObserveOnly && !_draft.LegacyConditions &&
                MessageBox.Show(Window.GetWindow(this), "这组目标超出允许还原的范围，整条规则只能观察。仍要保存原有还原意图吗？",
                    "仅观察", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
                return;
            RunAfterSave = sender == SaveAndRun && edited.Enabled;
            ApplyDisabled = sender == SaveAndRun && !edited.Enabled;
            Result = edited;
            AcceptForm();
        }
        catch (InvalidDataException ex)
        {
            if (string.IsNullOrWhiteSpace(_draft.Name)) RuleName.Focus();
            else if (AppTab.IsChecked == true && _draft.Mappings.Length == 0)
            {
                var target = _draft.Extensions.Length != 0 && _draft.ProgId.Length == 0 ? FileHandler :
                    _draft.Protocols.Length != 0 && _draft.ProtocolProgId.Length == 0 ? LinkHandler : ExtensionInput;
                target.BringIntoView();
                target.Focus();
            }
            Feedback.SetResourceReference(TextBlock.ForegroundProperty, "DangerBrush");
            Feedback.Text = ex.Message.Contains("ProgId") && _draft.Mappings.Length == 0
                ? "请填写应用标识（ProgId），也可点「填入当前应用」。" : ex.Message;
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
