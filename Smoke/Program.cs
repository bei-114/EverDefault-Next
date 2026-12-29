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
        var window = new MainWindow();
        T Control<T>(string name) where T : FrameworkElement => (T)window.FindName(name);

        void Render(string stem, int width = 1100, int height = 720)
        {
            var root = (FrameworkElement)window.Content;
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
        Control<RadioButton>("RuntimeTab").IsChecked = true;
        Check(Control<ScrollViewer>("RuntimePage").Visibility == Visibility.Visible, "runtime page");
        window.ShowRuntime(observed, [observed.Version!]);
        Check(Control<Button>("CheckWorker").IsEnabled && !Control<Button>("StartWorker").IsEnabled, "worker controls");
        Render("runtime");
        Check(Control<Button>("Undo").IsEnabled && Control<Button>("Disarm").IsEnabled, "undo and disarm");
        window.ShowActiveReport(observed.Version!, protectedReport);
        Check(!Control<Button>("ProtectRule").IsEnabled && Control<Button>("RepairRule").IsEnabled, "armed rule");
        Control<ListBox>("Rules").SelectedIndex = 1;
        Check(Control<Button>("ProtectRule").IsEnabled, "eligible schedule");
        Render("protection");
        var demo = Preview.Demo();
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
        Console.WriteLine("WPF smoke passed: navigation, demo, details, filtering, dark theme, no results, dismiss.");
        app.Shutdown();
    }
}
