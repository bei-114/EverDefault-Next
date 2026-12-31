using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using EverDefault.Next.Desktop;

namespace EverDefault.Next.Smoke;

// Hosted runner only. Use actual WPF controls, the desktop startup path and the
// sibling EverDefault.Next.exe --worker. The synthetic association is read-only.
internal static class FirstUse
{
    private const string Name = "试用查看器";
    private const string Renamed = "试用查看器 2";
    private static string _output = "";
    private static MainWindow _window = null!;
    private static int _prompts;

    public static void Run(string directory)
    {
        if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
            Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted" ||
            Directory.Exists(Path.GetDirectoryName(WindowsEnvironment.Root)))
            throw new InvalidOperationException("This check needs a fresh GitHub-hosted desktop.");
        _output = Directory.CreateDirectory(directory).FullName;
        var app = new App();
        app.InitializeComponent();
        app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(100));
        using var guard = timeout.Token.Register(() =>
        {
            Console.Error.WriteLine("FirstUse Next: timed out waiting for the desktop.");
            Environment.Exit(2);
        });
        Exception? failure = null;
        app.Startup += async (_, _) =>
        {
            try { await Exercise(); }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex);
                failure = ex;
                if (Find<ContentControl>("FormHost").Content is RuleForm form) form.Finished?.Invoke(false);
            }
            finally { app.Shutdown(); }
        };
        app.Run();
        if (failure != null) throw new InvalidOperationException("First use failed.", failure);
    }

    private static void Open()
    {
        _window = new MainWindow();
        Application.Current.MainWindow = _window;
        _window.StartDesktop(false);
    }

    private static T Find<T>(string name) where T : FrameworkElement => (T)_window.FindName(name);
    private static string Status => Find<TextBlock>("Status").Text;
    private static bool Idle => Find<FrameworkElement>("Workspace").IsEnabled;
    private static ListBox Rows => Find<ListBox>("Rules");
    private static string Badge => Find<TextBlock>("RuleStatus").Text;
    private static string Selected => (Rows.SelectedItem as RulePreview)?.Name ?? "";
    private static RuleEditor Editor => (RuleEditor)Find<ContentControl>("FormHost").Content;

    private static async Task Until(string step, Func<bool> done)
    {
        var time = Stopwatch.StartNew();
        while (!Idle || !done())
        {
            if (time.Elapsed > TimeSpan.FromSeconds(16))
                throw new TimeoutException($"{step}. {Status} / {Selected} / {Badge}");
            await Task.Delay(50);
        }
        Console.WriteLine($"FirstUse Next: {step} | {Selected} | {Badge} | {Status}");
    }

    private static IEnumerable<T> Controls<T>(DependencyObject root) where T : FrameworkElement
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var item = VisualTreeHelper.GetChild(root, i);
            if (item is T match && match.IsVisible) yield return match;
            foreach (var nested in Controls<T>(item)) yield return nested;
        }
    }

    private static void Fill(TextBox field, string text)
    {
        field.BringIntoView();
        field.Focus();
        field.SetCurrentValue(TextBox.TextProperty, text);
        field.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
    }

    private static void Click(string caption)
    {
        _window.UpdateLayout();
        var matches = Controls<Button>(_window).Where(b => b.Content as string == caption).ToList();
        if (matches.Count != 1) throw new InvalidOperationException("Expected one " + caption + " among " +
            string.Join(" / ", Controls<Button>(_window).Select(b => b.Content as string)));
        var button = matches[0];
        if (!button.IsEnabled) throw new InvalidOperationException("Disabled: " + caption);
        button.BringIntoView();
        Console.WriteLine("FirstUse Next: click " + caption);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetLastActivePopup(IntPtr owner);

    // Respond only to this test window's own standard Yes/No confirmation
    // boxes. Refuse unexpected prompts, including any protection request.
    private static async Task Answer(IntPtr owner, CancellationToken cancellation)
    {
        IntPtr last = IntPtr.Zero;
        while (!cancellation.IsCancellationRequested)
        {
            await Task.Delay(65);
            var handle = GetLastActivePopup(owner);
            if (handle == owner || handle == IntPtr.Zero) { last = IntPtr.Zero; continue; }
            if (last == handle) continue;
            try
            {
                var popup = AutomationElement.FromHandle(handle);
                if (popup.Current.ProcessId != Environment.ProcessId || popup.Current.ClassName != "#32770") continue;
                var message = string.Join(" ", popup.FindAll(TreeScope.Children,
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text))
                    .Cast<AutomationElement>().Select(c => c.Current.Name));
                var yes = popup.FindFirst(TreeScope.Children,
                    new PropertyCondition(AutomationElement.AutomationIdProperty, "6"));
                if (string.IsNullOrWhiteSpace(message)) continue;
                if (popup.Current.Name != "EverDefault Next" || yes == null ||
                    !(message.Contains("明文保存在本机") || message.Contains("开始观察并立即检查") ||
                      message.Contains("移除“" + Renamed + "”")))
                {
                    Console.Error.WriteLine("FirstUse Next: unexpected prompt " + popup.Current.Name + " " + message);
                    Environment.Exit(3);
                }
                last = handle;
                Console.WriteLine("FirstUse Next: confirm " + message.Split('\n')[0]);
                Interlocked.Increment(ref _prompts);
                ((InvokePattern)yes.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
            }
            catch (ElementNotAvailableException) { }
        }
    }

    private static void Capture(string file)
    {
        _window.UpdateLayout();
        var root = (FrameworkElement)_window.Content;
        var bitmap = new RenderTargetBitmap((int)root.ActualWidth, (int)root.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(root);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(bitmap));
        using var output = File.Create(Path.Combine(_output, file + ".png"));
        png.Save(output);
    }

    private static async Task Exercise()
    {
        Open();
        await Until("new profile", () => _window.IsLoaded && Find<RadioButton>("HomeTab").IsChecked == true);
        Capture("01-start");
        using var stop = new CancellationTokenSource();
        var owner = new WindowInteropHelper(_window).Handle;
        var dialogs = Task.Run(() => Answer(owner, stop.Token));
        Click("自定义规则…");
        await Until("new default rule", () => Find<ContentControl>("FormHost").Content is RuleEditor);
        await Task.Yield();
        _window.UpdateLayout();
        Fill((TextBox)Editor.FindName("RuleName"), Name);
        Fill((TextBox)Editor.FindName("ExtensionInput"), ".edn15");
        await Task.Delay(100);
        Click("保存并观察");
        await Task.Delay(120);
        var hint = ((TextBlock)Editor.FindName("Feedback")).Text;
        Console.WriteLine("FirstUse Next: validation text " + hint);
        if (((RadioButton)Editor.FindName("Advanced")).IsChecked == true ||
            !hint.Contains("ProgId", StringComparison.OrdinalIgnoreCase) && !hint.Contains("标识"))
            throw new InvalidOperationException("Missing feedback on absent ProgId. " + hint);
        Console.WriteLine($"FirstUse Next: missing app ID | {hint} | advanced={((RadioButton)Editor.FindName("Advanced")).IsChecked}");
        Capture("02-validation");
        Fill(Controls<TextBox>(Editor).Single(t => AutomationProperties.GetName(t) == "通用 ProgId"), "Demo.Viewer");
        Click("保存并观察");
        await Until("observing", () => Selected == Name && Badge == "观察中");
        if (_prompts != 1) throw new InvalidOperationException("Expected one first-save confirmation.");
        Capture("03-running");
        await stop.CancelAsync();
        await dialogs;
        _window.Close();
        Open();
        var second = new WindowInteropHelper(_window).Handle;
        using var finish = new CancellationTokenSource();
        var answer = Task.Run(() => Answer(second, finish.Token));
        await Until("reopened on current rules", () => Selected == Name && Badge == "观察中" && Rows.IsVisible);
        Click("核对这条规则");
        await Until("selected association review", () =>
            Find<ContentControl>("FormHost").Content is AssociationPage page && !page.Export.IsEnabled);
        Click("返回规则");
        await Until("returned to the same rule", () => Selected == Name && Rows.IsVisible);
        Click("编辑");
        await Until("edit", () => Find<ContentControl>("FormHost").Content is RuleEditor);
        await Task.Yield();
        _window.UpdateLayout();
        Fill((TextBox)Editor.FindName("RuleName"), Renamed);
        Click("保存并观察");
        await Until("renamed", () => Selected == Renamed && Badge == "观察中");
        Click("暂停 1 小时");
        await Until("pause", () => (string)Find<Button>("PauseItem").Content == "恢复");
        Click("恢复");
        await Until("resume", () => Badge == "观察中" && (string)Find<Button>("PauseItem").Content != "恢复");
        Click("停用");
        await Until("disabled", () => Selected == Renamed && Badge.Contains("停用"));
        if (Find<Button>("DefaultApps").IsVisible || Find<Button>("ReviewDefaults").IsVisible ||
            !Find<TextBlock>("RuleModeHint").Text.Contains("启用并观察"))
            throw new InvalidOperationException("Disabled rule still offered an unavailable action.");
        Capture("04-disabled");
        Click("启用并观察");
        await Until("re-enabled", () => Selected == Renamed && Badge == "观察中");
        Click("删除");
        await Until("deleted", () => Rows.Items.Count == 0 && Find<FrameworkElement>("EmptyLibrary").IsVisible);
        Capture("05-empty");
        var status = await WorkerHost.SendAsync(WindowsEnvironment.PipeName, new(WorkerAction.Status));
        if (status.Status is not { Version: null, Watchers: 0 } || status.Error != null)
            throw new InvalidOperationException("Background observation outlived the final rule.");
        Find<RadioButton>("RuntimeTab").IsChecked = true;
        Click("停止后台");
        await Until("stopped", () => !Find<Button>("StopWorker").IsEnabled);
        await finish.CancelAsync();
        await answer;
        _window.Close();
        Console.WriteLine($"FirstUse Next: passed. {_prompts} confirmation dialogs, no write grants.");
    }
}
