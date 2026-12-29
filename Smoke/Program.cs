using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using EverDefault.Core.Model;
using EverDefault.Next.Desktop;

namespace EverDefault.Next.Smoke;

// Run on the STA thread without ever showing a window or interacting with 2.x.
internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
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
        RecoveryProbe.Verify();
        var (observed, protectedReport) = WorkerProbe.Verify();
        var app = new App();
        var window = new MainWindow(new NextPreferences());
        T Control<T>(string name) where T : FrameworkElement => (T)window.FindName(name);

        void Render(string stem, int width = 1100, int height = 720, Window? dialog = null)
        {
            var root = (FrameworkElement)(dialog ?? window).Content;
            if (dialog != null && root is Panel panel && panel.Background == null)
                panel.Background = dialog.Background;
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
        var temporary = Directory.CreateTempSubdirectory("edn-preferences-");
        try
        {
            var expected = new NextPreferences(true, true, true);
            Check(NextPreferences.Load(temporary.FullName) == new NextPreferences(), "clean preferences");
            expected.Save(temporary.FullName);
            Check(NextPreferences.Load(temporary.FullName) == expected, "settings round trip");
            File.WriteAllText(Path.Combine(temporary.FullName, "preferences.json"), "{");
            Check(NextPreferences.Load(temporary.FullName) == new NextPreferences(), "corrupt preferences");
            var fixture = expected with { HideOnLogin = true, Updates = new(UpdateCadence.Weekly) };
            Render("settings", 665, 790, new SettingsWindow(fixture, allowStartup: false));
            DesktopProbe.Verify(temporary.FullName);
        }
        finally { temporary.Delete(true); }
        var editor = new RuleEditorWindow(protectedReport.Data.Rules[0]);
        Check(((RadioButton)editor.FindName("ValueTab")).IsChecked == true, "preference editor");
        Render("editor", 760, 760, editor);
        var adopt = new AdoptDefaultsWindow();
        var entry = new ExplorerEntry("此电脑 · 当前用户", @"HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\MyComputer\NameSpace",
            new Guid("76a92109-a444-48b4-970d-962207526883"), "示例云盘", "来源待核对");
        var snapshot = new ExplorerSnapshot(entry, entry.Label);
        var entryBackup = new ExplorerBackup(Guid.NewGuid(), DateTime.UtcNow, snapshot);
        var explorer = new ExplorerWindow(new ExplorerScan([entry], 0, 0, 0), [snapshot], [entryBackup]);
        Render("adopt", 780, 610, adopt);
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
        Check(adopt.SelectedRules.Count + explorer.SelectedRules.Count == 0, "nothing preselected");
        Render("activity", 780, 560, new ActivityWindow());
        var commands = new CommandWindow([new("立即检查", () => { }), new("新建规则", () => { })]);
        ((TextBox)commands.FindName("Query")).Text = "规则";
        Check(((ListBox)commands.FindName("Choices")).Items.Count == 1, "command search");
        Render("commands", 560, 390, commands);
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
        Control<ListBox>("Rules").SelectedIndex = 1;
        Check(Control<Button>("ProtectRule").IsEnabled, "eligible schedule");
        Render("protection");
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
        Check(!Control<RadioButton>("ResultsTab").IsEnabled && list.Items.Count == 0, "dismiss");
        Console.WriteLine("WPF smoke passed: preferences, editor, catalogs, activity, commands, pause controls, navigation, filtering, themes and dismiss.");
        app.Shutdown();
    }
}
