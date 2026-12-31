using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using EverDefault.Core.Model;
using EverDefault.Next.Desktop;

namespace EverDefault.Next.Smoke;

// Ordinary smoke runs use disposable profiles. Only the dedicated hosted job launches 2.x.
internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        if (args is ["--first-use", var screenshots])
        {
            FirstUse.Run(screenshots);
            return;
        }
        if (args is ["--verify-coexistence", var next, var legacy, var sandbox])
        {
            CoexistenceProbe.Run(next, legacy, sandbox);
            return;
        }
        if (args is ["--hold-parent"])
        {
            Console.ReadLine();
            return;
        }
        if (args is ["--verify-package", var executable])
        {
            WorkerProbe.VerifyPackage(executable);
            return;
        }
        if (args is ["--interrupt-test-save"])
        {
            RecoveryProbe.InterruptSave();
            return;
        }
        if (args is ["--probe-worker", var token])
        {
            WorkerProbe.Host(Guid.Parse(token));
            return;
        }
        if (args is ["--verify-remembered"])
        {
            WorkerProbe.Verify(requireRemembered: true);
            return;
        }
        LaunchEditChecks.Run();
        RecoveryProbe.Verify();
        var (observed, protectedReport) = WorkerProbe.Verify();
        var app = new App();
        var window = new MainWindow(new NextPreferences());
        DesktopRecoveryChecks.Run(window);
        SettingsSaveChecks.Run();
        PreferenceIntegrityChecks.Run();
        T Control<T>(string name) where T : FrameworkElement => (T)window.FindName(name);

        void Render(string stem, int width = 1100, int height = 720, Window? dialog = null)
        {
            var root = (FrameworkElement)(dialog ?? window).Content;
            if (dialog != null && root is Panel panel && panel.Background == null)
                panel.Background = dialog.Background;
            if (dialog != null && root is Border border && border.Background == null)
                border.Background = dialog.Background;
            root.Measure(new Size(width, height));
            root.Arrange(new Rect(0, 0, width, height));
            root.UpdateLayout();
            var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(root);
            if (args.Length == 0) return;
            Directory.CreateDirectory(args[0]);
            using var target = File.Create(Path.Combine(args[0], stem + ".png"));
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(bitmap));
            png.Save(target);
        }

        static void Check(bool value, string label)
        {
            if (!value) throw new InvalidOperationException(label);
        }

        Render("home");
        window.ShowReport(Preview.Analyze(RuleBook.New()));
        Check(Control<Border>("EmptyLibrary").Visibility == Visibility.Visible &&
            Control<Grid>("RulePanels").Visibility == Visibility.Collapsed &&
            Control<Button>("UseLibrary").Visibility == Visibility.Collapsed, "empty workspace offers a first action");
        Render("empty", 900, 560);
        Control<Button>("Dismiss").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        FirstEditorChecks.Run(window, () => Render("custom", 1100, 800));
        var temporary = Directory.CreateTempSubdirectory("edn-preferences-");
        try
        {
            var expected = new NextPreferences(true, true, true) { SplitDefaults = true };
            Check(NextPreferences.Load(temporary.FullName) == new NextPreferences(), "clean preferences");
            expected.Save(temporary.FullName);
            Check(NextPreferences.Load(temporary.FullName) == expected, "settings round trip");
            var originalScope = expected.ScopeRevision;
            var theme = expected with { DarkMode = false };
            theme.Save(temporary.FullName);
            Check(originalScope != Guid.Empty && theme.ScopeRevision == originalScope, "theme keeps scope");
            var separate = theme with { SplitDefaults = false };
            separate.Save(temporary.FullName);
            var together = separate with { SplitDefaults = true };
            together.Save(temporary.FullName);
            Check(separate.ScopeRevision != originalScope && together.ScopeRevision != separate.ScopeRevision &&
                NextPreferences.Load(temporary.FullName).ScopeRevision != originalScope, "split round trip invalidates scope");
            var windows = app.Windows.Count;
            var settings = Control<SettingsView>("SettingsPage");
            var activity = Control<ActivityView>("ActivityPage");
            var settingsTab = Control<RadioButton>("SettingsTab");
            var activityTab = Control<RadioButton>("ActivityTab");
            settingsTab.IsChecked = true;
            Check(settings.Visibility == Visibility.Visible && activity.Visibility == Visibility.Collapsed &&
                Control<ScrollViewer>("HomePage").Visibility == Visibility.Collapsed, "settings in main window");
            var notifications = (CheckBox)settings.FindName("Notifications");
            notifications.IsChecked = true;
            Check(settings.HasChanges, "settings draft");
            activityTab.IsChecked = true;
            Check(activity.Visibility == Visibility.Visible && settings.Visibility == Visibility.Collapsed &&
                settingsTab.IsChecked == false && app.Windows.Count == windows, "inline activity navigation");
            Render("activity");
            var query = (TextBox)activity.FindName("Query");
            query.Text = "4af0";
            settingsTab.IsChecked = true;
            Check(notifications.IsChecked == true && settings.HasChanges, "preserve unsaved settings");
            ((Button)settings.FindName("Reset")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(!settings.HasChanges && notifications.IsChecked == false, "discard settings draft");
            var split = (CheckBox)settings.FindName("SplitDefaults");
            Check(split.IsChecked == false, "exclusive by default");
            split.IsChecked = true;
            Check(settings.HasChanges, "split mode draft");
            settings.LoadSettings(new NextPreferences { Updates = new(UpdateCadence.Weekly) }, allowStartup: false);
            Check(split.IsChecked == false && !settings.HasChanges, "reload resets split mode");
            var resultLabel = (TextBlock)settings.FindName("SplitStatus");
            settings.ShowSplitCheck(new(true));
            Check(resultLabel.Text.Contains("未读取规则"), "offline compatibility result");
            settings.ShowSplitCheck(new(true, "规则文件正在更新"));
            Check(resultLabel.Text == "规则文件正在更新", "incompatible result");
            settings.ShowSplitCheck(new(true) { CheckedRuleCount = 6 });
            Check(resultLabel.Text.Contains("6 条") && !settings.HasChanges && split.IsChecked == false,
                "read-only compatibility result and unchanged preferences");
            Console.WriteLine("Read-only 2.x compatibility feedback passed.");
            Check(((RadioButton)settings.FindName("Weekly")).IsChecked == true, "settings cadence");
            Render("settings", 1100, 820);
            activityTab.IsChecked = true;
            Check(query.Text == "4af0" && app.Windows.Count == windows, "preserve activity filter");
            Control<RadioButton>("HomeTab").IsChecked = true;
            DesktopProbe.Verify(Directory.CreateDirectory(Path.Combine(temporary.FullName, "desktop")).FullName);
        }
        finally { temporary.Delete(true); }
        var initialWindows = app.Windows.Count;
        var editor = new RuleEditor(protectedReport.Data.Rules[0], editingLive: true);
        var editing = window.PresentForm(editor);
        Check(((RadioButton)editor.FindName("ValueTab")).IsChecked == true, "preference editor");
        Render("editor", 1100, 820);
        Check(app.Windows.Count == initialWindows && !editing.IsCompleted, "inline preference editor");
        ((CheckBox)editor.FindName("RuleEnabled")).IsChecked = false;
        Check(((Button)editor.FindName("SaveAndRun")) is { IsEnabled: true, Content: "保存并停用" },
            "live disable needs an explicit action");
        editor.Finished!(false);
        Check(editing.IsCompletedSuccessfully && !editing.Result, "cancel inline editor");
        var create = new RuleEditor(preference: true);
        var creating = window.PresentForm(create);
        Render("preference", 1100, 780);
        var run = (Button)create.FindName("SaveAndRun");
        Check(run.IsEnabled && (string)run.Content == "保存并保护" &&
            ((RadioButton)create.FindName("Baseline")).IsChecked == true, "new preference ready to capture");
        ((RadioButton)create.FindName("ManualMode")).IsChecked = true;
        Check((string)run.Content == "保存并修复一次", "manual preference must not promise ongoing protection");
        ((CheckBox)create.FindName("RuleEnabled")).IsChecked = false;
        Check(!run.IsEnabled, "disabled rule cannot be started");
        ((CheckBox)create.FindName("RuleEnabled")).IsChecked = true;
        var draft = (RuleDraft)create.DataContext;
        draft.Name = "示例偏好";
        draft.Keys = @"HKCU\Software\DemoVendor\DemoEditor";
        draft.ValueName = "Theme";
        ((RadioButton)create.FindName("MonitorMode")).IsChecked = true;
        run.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(creating.IsCompletedSuccessfully && creating.Result && create.RunAfterSave &&
            create.Result is CustomRegistryRule { Action: RuleAction.Restore, OnMismatch: RuleAction.Restore,
                MatchType: ValueMatchType.AnyChange, Mode: RuleMode.Monitor }, "editor passes explicit protection intent");
        var adopt = new DefaultPicker(new DefaultScan([
            new("网页", "http", "Demo.Browser", "示例浏览器"),
            new("网页", "https", "Demo.Browser", "示例浏览器"),
            new("图片", ".png", "Demo.Photo", "示例看图"),
            new("图片", ".jpg", "Demo.Photo", "示例看图")], 10, 1));
        var choosing = window.PresentForm(adopt);
        Render("adopt");
        Check(adopt.SelectedRules.Count == 0, "no default preselected");
        var selectAll = (Button)adopt.FindName("SelectButton");
        selectAll.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(((Button)adopt.FindName("Accept")).IsEnabled && ((Button)adopt.FindName("OnlySave")).IsEnabled,
            "observation and save-only choices");
        ((Button)adopt.FindName("Accept")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(choosing.IsCompletedSuccessfully && choosing.Result && adopt.ObserveAfterSave &&
            adopt.SelectedRules.Count > 0 && adopt.SelectedRules.All(r => r.Action == RuleAction.LogOnly) &&
            app.Windows.Count == initialWindows && Control<Border>("Navigation").IsEnabled, "inline default picker");
        RuleFlowProbe.Verify(create.Result!, adopt.SelectedRules);
        var entry = new ExplorerEntry("此电脑 · 当前用户", @"HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\MyComputer\NameSpace",
            new Guid("76a92109-a444-48b4-970d-962207526883"), "示例云盘", "来源待核对");
        var snapshot = new ExplorerSnapshot(entry, entry.Label);
        var entryBackup = new ExplorerBackup(Guid.NewGuid(), DateTime.UtcNow, snapshot);
        var explorer = new ExplorerWindow(new ExplorerScan([entry], 0, 0, 0), [snapshot], [entryBackup]);
        Render("explorer", 780, 610, explorer);
        ((TextBox)explorer.FindName("Search")).Text = "another";
        Check(!explorer.PreviewRemoval(entry), "hidden entry");
        ((TextBox)explorer.FindName("Search")).Clear();
        Check(explorer.PreviewRemoval(entry) && !((Button)explorer.FindName("ConfirmChange")).IsEnabled, "single deletion preview");
        Render("removal", 830, 675, explorer);
        ((Button)explorer.FindName("CancelChange")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var recovery = new ExplorerWindow(new ExplorerScan([], 6, 0, 0), [], [entryBackup]);
        ((RadioButton)recovery.FindName("BackupsTab")).IsChecked = true;
        Check(recovery.PreviewRestore(entryBackup) && !((Button)recovery.FindName("ConfirmChange")).IsEnabled, "recovery with empty catalog");
        Render("recovery", 830, 675, recovery);
        Render("service", 620, 540, new ServiceWindow());
        Check(new WindowsEnvironment(service: true).Values == null, "service never gets a writer");
        Check(explorer.SelectedRules.Count == 0, "nothing preselected");
        var commands = new CommandWindow([new("立即检查", () => { }), new("新建规则", () => { })]);
        ((TextBox)commands.FindName("Query")).Text = "规则";
        Check(((ListBox)commands.FindName("Choices")).Items.Count == 1, "command search");
        Render("commands", 560, 390, commands);
        window.ShowEdition(observed.Version!, Preview.Analyze(protectedReport.Data, system: new WindowsEnvironment().SystemVersion));
        Check(Control<Button>("ProtectRule").IsEnabled && Control<TextBlock>("RuleStatus").Text == "未启用" &&
            (string)Control<Button>("UseLibrary").Content == "开始观察", "can start from library without worker");
        Render("saved", 900, 560);
        window.ShowRuntime(observed with { Paused = true, PauseUntilUtc = DateTime.UtcNow.AddHours(1) }, [observed.Version!]);
        Check(Control<Border>("PauseBanner").Visibility == Visibility.Visible && !Control<Button>("PauseHour").IsEnabled, "pause banner");
        Control<RadioButton>("RuntimeTab").IsChecked = true;
        Check(Control<ScrollViewer>("RuntimePage").Visibility == Visibility.Visible, "runtime page");
        window.ShowRuntime(observed, [observed.Version!]);
        Check(Control<Border>("PauseBanner").Visibility == Visibility.Collapsed, "banner dismissed");
        Check(Control<Button>("CheckWorker").IsEnabled && !Control<Button>("StartWorker").IsEnabled, "worker controls");
        Render("runtime");
        Check(Control<Button>("Undo").IsEnabled && Control<Button>("Disarm").IsEnabled, "undo and disarm");
        window.ShowActiveReport(observed.Version!, protectedReport);
        window.ShowRuntime(observed with { RulePauses = new Dictionary<Guid, DateTime>
            { [protectedReport.Rows[0].Id] = DateTime.UtcNow.AddMinutes(5) } }, [observed.Version!]);
        Check((string)Control<Button>("PauseItem").Content == "恢复" && !Control<Button>("RepairRule").IsEnabled, "paused rule");
        window.ShowRuntime(observed, [observed.Version!]);
        Check(!Control<Button>("ProtectRule").IsEnabled && Control<Button>("RepairRule").IsEnabled, "armed rule");
        Check(Control<TextBlock>("RuleStatus").Text == "保护中" &&
            (string)Control<RadioButton>("ReadyFilter").Content == "1", "live badges reflect actual grant");
        Render("armed");
        var draftId = "202612311015221234567-" + new string('A', 64);
        string[] history = [draftId, observed.Version!];
        Check(RuleWorkspace.Preferred(observed, history) == observed.Version &&
            RuleWorkspace.Preferred(null, history) == draftId && RuleWorkspace.Preferred(null, []) == null &&
            RuleWorkspace.AdditionBase(draftId, true, observed, history) == observed.Version &&
            RuleWorkspace.AdditionBase(draftId, false, observed, history) == draftId &&
            RuleWorkspace.AdditionBase(null, true, null, history) == draftId, "prefer observed rules over drafts");
        var clean = observed with { Revision = Guid.NewGuid(), Version = draftId, Protection = null };
        foreach (var invalid in new[] { observed, clean with { Revision = observed.Revision },
            clean with { ScopeBlocked = true }, clean with { SplitDefaults = true },
            clean with { Protection = observed.Protection }, clean with { Version = null } })
        {
            var rejected = false;
            try { RuleWorkspace.Apply(observed, observed.Version!, draftId, protectedReport.Data, _ => invalid); }
            catch (InvalidOperationException) { rejected = true; }
            Check(rejected, "reject incorrect edit acknowledgement");
        }
        window.ShowRuntime(observed, history);
        Check(Control<Button>("ReviewSaved").Visibility == Visibility.Visible &&
            Control<TextBlock>("RulesHeading").Text == "我的规则", "current rules remain visible with a newer draftId");
        Control<RadioButton>("StorageTab").IsChecked = true;
        Render("storage");
        window.ShowEdition(draftId, protectedReport);
        Check(Control<TextBlock>("RulesHeading").Text == "待应用的规则" &&
            Control<Button>("ReturnToRules").Visibility == Visibility.Visible &&
            (string)Control<Button>("UseLibrary").Content == "应用更改" &&
            Control<TextBlock>("RuleStatus").Text != "保护中", "draft must never inherit protection badges");
        Render("draft", 900, 560);
        window.ShowRuntime(observed, [observed.Version!]);
        window.ShowEdition(observed.Version!, protectedReport);
        Check(Control<Border>("WorkspaceBanner").Visibility == Visibility.Collapsed &&
            Control<TextBlock>("RuleStatus").Text == "保护中", "return to running rules");
        Console.WriteLine("Workspace selection, draft isolation and edit acknowledgements passed.");
        var attention = Control<RadioButton>("AttentionFilter");
        var activeRules = Control<ListBox>("Rules");
        var issues = protectedReport.Rows.Select(row => row.Id).ToArray();
        window.ShowRuntime(observed with { Checks = observed.Checks + 1, UnresolvedRules = issues }, [observed.Version!]);
        attention.IsChecked = true;
        activeRules.SelectedIndex = 1;
        window.ShowRuntime(observed with { Checks = observed.Checks + 2, UnresolvedRules = issues[..2] }, [observed.Version!]);
        var keptSelection = (activeRules.SelectedItem as RulePreview)?.Id == issues[1];
        Control<RadioButton>("AllFilter").IsChecked = true;
        window.ShowRuntime(observed, [observed.Version!]);
        activeRules.SelectedIndex = 0;
        Check(Control<Button>("RememberRule").Visibility == Visibility.Visible &&
            Control<Button>("RememberRule").IsEnabled && Control<Button>("ForgetRule").IsEnabled &&
            Control<Button>("LoginSettings").Visibility == Visibility.Collapsed, "remember a session grant");
        var targets = new[] { @"HKCU\Software\Demo\Editor  ·  Theme" + "\nString   \"dark\"" };
        var review = window.BuildReviewDialog("确认启用主动保护",
            "现在修复，并在检测到变化时自动修复。请核对下列目标与内容。原值会明文保存在本机，多个值可能只完成部分修复。",
            targets, offerRemember: true);
        var optIn = (CheckBox)review.FindName("RememberAuthorization");
        var accept = (Button)review.FindName("ConfirmReview");
        Check(optIn.IsChecked == false && accept.IsEnabled && (string)accept.Content == review.Title, "session only by default");
        Render("consent", 604, 440, review);
        optIn.IsChecked = true;
        Check(accept.IsEnabled && (string)accept.Content == "确认保护并记住", "explicit remembered consent");
        optIn.IsChecked = false;
        Check((string)accept.Content == review.Title, "opt out before confirmation");
        var upgrade = window.BuildReviewDialog("确认记住授权", "", targets, offerRemember: true, upgrading: true);
        var upgradeButton = (Button)upgrade.FindName("ConfirmReview");
        Check(!upgradeButton.IsEnabled, "no implicit upgrade");
        ((CheckBox)upgrade.FindName("RememberAuthorization")).IsChecked = true;
        Check(upgradeButton.IsEnabled, "allow explicit upgrade");
        Check(window.BuildReviewDialog("确认修复一次", "", targets).FindName("RememberAuthorization") == null,
            "one-time repairs cannot create grants");
        window.ShowRuntime(observed with { Revision = Guid.NewGuid(),
            Protection = observed.Protection! with { Remembered = [protectedReport.Rows[0].Id] } }, [observed.Version!]);
        Check(Control<Button>("RememberRule").Visibility == Visibility.Collapsed &&
            Control<Button>("LoginSettings").Visibility == Visibility.Visible &&
            Control<Button>("ForgetRule").IsEnabled && (string)Control<Button>("ForgetRule").Content == "停止并忘记",
            "remembered grant has a visible revocation path");
        Render("remembered");
        window.ShowRuntime(observed, [observed.Version!]);
        var legacyBackend = observed with { Protection = observed.Protection! with { Armed = [], SupportsRemembering = false } };
        bool legacyCommand = false;
        try
        {
            RuleLaunch.Execute(null, observed.Version!, WorkerAction.ProtectRemembered, protectedReport.Rows[0].Id,
                () => legacyBackend, _ => { legacyCommand = true; return legacyBackend; });
            throw new InvalidDataException("Unexpected grant with old backend.");
        }
        catch (InvalidOperationException ex) when (ex.Message == RuleLaunch.UpgradeNotice)
        {
            Check(!legacyCommand, "no silent fallback to an ordinary grant");
        }
        Console.WriteLine("Remembered consent, session default, upgrade, revocation and legacy worker UI passed.");
        Control<ListBox>("Rules").SelectedIndex = 1;
        Check(Control<Button>("ProtectRule").IsEnabled, "eligible schedule");
        Render("protection");
        var appRule = new DefaultAppRule { Name = "邮件链接", Protocols = ["mailto"], ProtocolProgId = "Demo.Mail" };
        var association = Preview.Analyze(RuleBook.New() with { Rules = [appRule] });
        window.ShowEdition(observed.Version!, association);
        Check(Control<Button>("ProtectRule").Visibility == Visibility.Collapsed &&
            Control<Button>("DefaultApps").Visibility == Visibility.Visible &&
            Control<TextBlock>("RuleReason").Text.Contains("仅观察"), "associations never offer automatic repair");
        var mailStatus = observed with { Rules = 1, Monitored = 1, Scheduled = 0, Manual = 0,
            Checks = observed.Checks + 1, UnresolvedRules = null,
            Protection = observed.Protection! with { Armed = [], Pending = 0 },
            Recent = [new(DateTime.UtcNow, appRule.Id, appRule.Name, true, false, "仅观察。当前选择已失效。")] };
        window.ShowRuntime(mailStatus with { Revision = Guid.NewGuid() }, [observed.Version!]);
        AlertChecks.Run();
        PickerChecks.Run();
        int waits = 0, polls = 0;
        bool Restart(Func<bool> current, bool offline) => DesktopSession.ShouldRestartAsync(
            current, () => waits < 2, () => Task.FromResult(++polls > 1),
            () => offline, () => { waits++; return Task.CompletedTask; }).GetAwaiter().GetResult();
        Check(Restart(() => true, true) && waits == 3 && polls == 2, "retry refused poll after a busy exit");
        Check(!Restart(() => true, false), "another worker already took over");
        Check(!Restart(() => polls < 4, true), "cancellation during worker restart");
        Console.WriteLine("Worker exit during busy polling, follow-up check and restart cancellation passed.");
        Check((string)Control<RadioButton>("AttentionFilter").Content == "1" &&
            Control<TextBlock>("LastCheck").Text.Contains("发现差异"), "live mismatch visible");
        Render("association");
        window.ShowRuntime(mailStatus with { Revision = Guid.NewGuid(), SplitDefaults = true,
            ExcludedDefaults = 1, UnresolvedRules = [] }, [observed.Version!]);
        Check(Control<TextBlock>("RuleStatus").Text == "分工跳过" &&
            !Control<Button>("PauseItem").IsEnabled &&
            Control<TextBlock>("LastCheck").Visibility == Visibility.Collapsed &&
            Control<Button>("DefaultApps").Visibility == Visibility.Visible, "split mode skips associated rules");
        window.ShowRuntime(mailStatus with { Revision = Guid.NewGuid() }, [observed.Version!]);
        Console.WriteLine("Split rule status, preferences and manual review passed.");
        Check(Control<Button>("ReviewDefaults").Visibility == Visibility.Visible, "open association review from library");
        var plan = new AssociationReview(Preview.Analyze(RuleBook.New() with { Rules = [
            new DefaultAppRule { Name = "图像", AppName = "照片查看器", Extensions = [".jpg", ".png", ".webp"], ProgId = "Demo.Photos" },
            new DefaultAppRule { Name = "视频", AppName = "视频播放器", Extensions = [".mkv", ".mp4"], ProgId = "Demo.Video" },
            new DefaultAppRule { Name = "网页", AppName = "示例浏览器", Protocols = ["http", "https"], ProtocolProgId = "Demo.Browser" },
            new DefaultAppRule { Name = "邮件", AppName = "邮件应用", Protocols = ["mailto"], ProtocolProgId = "Demo.Mail" }
        ] }));
        var page = new AssociationPage(plan);
        var reviewing = window.PresentForm(page);
        var sample = plan.Goals.Select(g => g.Target switch
        {
            ".jpg" => new AssociationResult(g, AssociationState.Changed, "Demo.Editor", "Demo.Editor"),
            ".mp4" => new(g, AssociationState.Missing, null, "System.Player"),
            "https" => new(g, AssociationState.Ineffective, g.Expected, "Other.Browser"),
            "mailto" => new(g, AssociationState.Denied, null, null),
            _ => new(g, AssociationState.Match, g.Expected, g.Expected)
        }).ToArray();
        page.ShowResults(sample);
        var formats = (ListBox)page.FindName("List");
        var formatSearch = (TextBox)page.FindName("Search");
        Check(formats.Items.Count == 8 && ((Button)page.FindName("Export")).IsEnabled &&
            (string)((RadioButton)page.FindName("Matched")).Content == "4", "association counts and policy availability");
        Render("associations", 1100, 750);
        ((RadioButton)page.FindName("Different")).IsChecked = true;
        Check(formats.Items.Count == 3, "changed, missing and ineffective");
        formatSearch.Text = "OTHER.brow";
        Check(formats.Items.Count == 1, "search effective application ID");
        page.ShowResults(plan.Goals.Select(g => new AssociationResult(g, AssociationState.Match, g.Expected, g.Expected)).ToArray());
        formatSearch.Clear();
        Check(formats.Items.Count == 0, "return from Settings clears resolved items");
        ((RadioButton)page.FindName("All")).IsChecked = true;
        Check(formats.Items.Count == 8 && (string)((RadioButton)page.FindName("Matched")).Content == "8",
            "recheck updates matching count");
        Render("associations-small", 900, 560);
        ((Button)page.FindName("Back")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(reviewing.IsCompleted && !reviewing.Result, "return to library");
        // Offscreen routed events exercise repeat unload without opening
        // Settings, creating an HWND, or querying the current user.
        Check(keptSelection, "live refresh preserves the selected unresolved rule");
        for (var turn = 0; turn < 2; turn++)
        {
            page.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            page.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent));
            page.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent));
        }
        Console.WriteLine("Unresolved rule selection, history rollover and repeated association page unload passed.");
        Console.WriteLine("Association review, status filters, search, XML availability and refreshed results passed.");
        window.ShowRuntime(mailStatus with { Recent = [], Checks = mailStatus.Checks + 1 }, [observed.Version!]);
        Check((string)Control<RadioButton>("AttentionFilter").Content == "0", "resolved mismatch clears");
        var olderIssue = mailStatus with { Checks = mailStatus.Checks + 62, Recent = [], UnresolvedRules = [appRule.Id] };
        window.ShowRuntime(olderIssue, [observed.Version!]);
        Check((string)Control<RadioButton>("AttentionFilter").Content == "1" &&
            Control<TextBlock>("LastCheck").Text.Contains("仍有问题"), "outstanding issue outside display history");
        window.ShowRuntime(olderIssue with { Checks = olderIssue.Checks + 1, UnresolvedRules = [] }, [observed.Version!]);
        Check((string)Control<RadioButton>("AttentionFilter").Content == "0" &&
            Control<TextBlock>("LastCheck").Visibility == Visibility.Collapsed, "resolved older issue clears");
        foreach (var changed in new[] { observed with { Version = "unseen" }, observed with { Paused = true },
            observed with { Protection = observed.Protection! with { Available = false } } })
        {
            var sent = false;
            try
            {
                RuleLaunch.Execute(null, observed.Version!, WorkerAction.Protect, protectedReport.Rows[0].Id,
                    () => changed, _ => { sent = true; return changed; });
                throw new Exception("Accepted an unexpected session.");
            }
            catch (InvalidOperationException) { Check(!sent, "no command after unexpected connection"); }
        }
        var demo = Preview.Demo();
        var temporaryPause = new PauseView(false, null, new Dictionary<Guid, DateTime>
            { [demo.Rows[3].Id] = DateTime.UtcNow.AddHours(1) });
        var live = Preview.Analyze(demo.Data, temporaryPause);
        Check(live.Rows[3].State == ReviewState.Paused && live.Rows[4].State == ReviewState.Ready &&
            live.Rows[5].State != ReviewState.Paused && demo.Rows[3].State == ReviewState.Conflict, "live conflict resolution");
        window.ShowReport(demo);
        Check(Control<StackPanel>("ProtectionDetail").Visibility == Visibility.Collapsed, "offline report cannot write");
        var list = Control<ListBox>("Rules");
        var filter = Control<TextBox>("Search");
        Check(list.Items.Count == 8 && list.SelectedIndex == 0, "demo");
        list.SelectedIndex = 3;
        Render("review");
        Control<RadioButton>("AttentionFilter").IsChecked = true;
        filter.Text = ".png";
        Check(list.Items.Count == 2 && list.Items.Cast<RulePreview>().All(r => r.State == ReviewState.Conflict), "search");
        Control<Button>("Theme").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Render("dark", 900, 560);
        filter.Text = "no-such-rule";
        Check(list.Items.Count == 0 && Control<TextBlock>("EmptyResults").Visibility == Visibility.Visible, "empty state");
        var group = new DefaultAppRule { Extensions = [".a", ".b", ".c", ".hidden"], ProgId = "Reader" };
        window.ShowReport(Preview.Analyze(demo.Data with { Rules = [group] }));
        filter.Text = ".hidden";
        Check(list.Items.Count == 1, "search beyond the three-target summary");
        if (args.Length > 1)
        {
            var backup = Preview.Open(args[1]);
            window.ShowReport(backup);
            Check(list.Items.Count == backup.Data.Rules.Count, "backup");
            Console.WriteLine($"Backup preview — {list.Items.Count} rules, {backup.Data.Baselines.Count} baselines.");
        }
        Control<RadioButton>("StorageTab").IsChecked = true;
        Check(Control<ScrollViewer>("StoragePage").Visibility == Visibility.Visible, "storage page");
        Control<Button>("Dismiss").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(Control<RadioButton>("ResultsTab").IsEnabled && list.Items.Count == 0, "dismiss keeps library reachable");
        Console.WriteLine("WPF smoke passed: preferences, editor, catalogs, activity, commands, pause controls, navigation, filtering, themes and dismiss.");
        app.Shutdown();
    }
}
