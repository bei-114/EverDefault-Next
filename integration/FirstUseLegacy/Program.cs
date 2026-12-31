using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using EverDefault.App;
using EverDefault.App.Services;
using EverDefault.Core.Model;
using EverDefault.Ipc;

namespace FirstUseLegacy;

// Use the original compiled pages and their routed click handlers. Replace
// only the shell (tray, startup registration, online checks and dialogs).
internal sealed class Program : SynchronizationContext, IAppHost
{
    private readonly PipeClient client = new PipeClient();
    private readonly BlockingCollection<Action> pending = new BlockingCollection<Action>();
    private string output;
    private int refreshes;
    private string warning;
    private bool confirmed;

    [STAThread]
    private static int Main(string[] args)
    {
        Require(Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true" &&
                Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") == "github-hosted" &&
                Environment.OSVersion.Platform == PlatformID.Win32NT, "Requires a fresh hosted Windows VM.");
        if (args.Length == 1 && args[0] == "--hold")
        {
            Console.ReadLine();
            return 0;
        }
        string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "EverDefault");
        string worker = Path.GetFullPath("upstream/src/EverDefault.Service/bin/Release/net48/EverDefault.Service.exe");
        Require(args.Length == 1 && !Directory.Exists(root) && !File.Exists(root) &&
                Process.GetProcessesByName("EverDefault.Service").Length == 0 &&
                FileVersionInfo.GetVersionInfo(worker).FileVersion == "2.1.0.0", "Expected a clean 2.1.0 environment.");
        // Compiled BAML requires the original root type. As in the upstream desktop
        // smoke test, never dispatch App.OnStartup (tray, service and login code).
        using var disabled = System.Windows.Threading.Dispatcher.CurrentDispatcher.DisableProcessing();
        var resources = new EverDefault.App.App { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        resources.InitializeComponent();
        var app = new Program { output = Directory.CreateDirectory(args[0]).FullName };
        SetSynchronizationContext(app);
        using var parent = Process.Start(new ProcessStartInfo(Environment.GetCommandLineArgs()[0], "--hold")
            { UseShellExecute = false, RedirectStandardInput = true, CreateNoWindow = true });
        try
        {
            using var process = Process.Start(new ProcessStartInfo(worker, "--console --parent " + parent.Id)
                { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(worker) });
            try
            {
                app.Run();
                parent.StandardInput.Close();
                Require(parent.WaitForExit(5000) && process.WaitForExit(12000) && process.ExitCode == 0, "Worker did not shut down.");
                return 0;
            }
            finally { if (!process.HasExited) process.Kill(); }
        }
        finally { if (!parent.HasExited) parent.Kill(); }
    }

    // Run only async test/command continuations on the same STA as the controls.
    // The WPF dispatcher itself remains stopped throughout the exercise.
    public override void Post(SendOrPostCallback callback, object state) => pending.Add(() => callback(state));
    public override SynchronizationContext CreateCopy() => this;

    private void Run()
    {
        var task = Exercise();
        while (!task.IsCompleted)
        {
            if (!pending.TryTake(out var next, TimeSpan.FromSeconds(30)))
                throw new TimeoutException("No STA continuation from the rule page.");
            next();
        }
        task.GetAwaiter().GetResult();
    }

    private static void Require(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    private static T Find<T>(FrameworkElement parent, string name) where T : FrameworkElement =>
        parent.FindName(name) as T ?? throw new InvalidOperationException("Missing control: " + name);

    private static void Click(FrameworkElement container, string name)
    {
        var button = Find<Button>(container, name);
        Require(button.IsEnabled && button.Visibility == Visibility.Visible, "Unavailable action: " + name);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    private void Render(FrameworkElement content, string name, int width = 1050, int height = 780)
    {
        content.Measure(new Size(width, height));
        content.Arrange(new Rect(0, 0, width, height));
        content.UpdateLayout();
        var drawing = new DrawingVisual();
        using (var dc = drawing.RenderOpen())
        {
            var bounds = new Rect(0, 0, width, height);
            dc.DrawRectangle(Brushes.White, null, bounds);
            dc.DrawRectangle(new VisualBrush(content) { Stretch = Stretch.Uniform }, null, bounds);
        }
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(drawing);
        using var file = File.Create(Path.Combine(output, name + ".png"));
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        encoder.Save(file);
    }

    private RefreshSnapshot Poll()
    {
        var state = new StatusPollingService(client).Fetch();
        Require(state.ServiceRunning && state.Rules != null && state.Status.BlockedCount == 0, "Expected a read-only session.");
        return state;
    }

    private async Task<RefreshSnapshot> Change(RuleModulePage page, FrameworkElement source, string name)
    {
        int before = refreshes;
        Click(source, name);
        for (int i = 0; i < 400 && refreshes == before && warning == null; i++) await Task.Delay(30);
        var editor = Find<RuleEditorPanel>(page, "Editor");
        string feedback = Find<TextBlock>(editor, "StatusText").Text + " " + Find<TextBlock>(editor, "ValidationText").Text;
        Require(warning == null && before < refreshes, "No acknowledgement: " + warning + " " + feedback);
        var state = Poll();
        page.ApplySnapshot(state);
        Console.WriteLine($"Legacy {name}: count={state.Rules.Count}, watchers={state.Status.ActiveWatchers}, feedback={feedback}");
        return state;
    }

    private async Task Exercise()
    {
        Require(await Task.Run(() => client.IsServiceRunning()), "Cannot connect to the owned worker.");
        var state = Poll();
        Require(state.Rules.Count == 0, "Expected an empty profile.");
        var wizard = new FirstRunWindow(this, new AppSettings());
        var choices = Find<ItemsControl>(wizard, "RecommendationList");
        Require(choices.Items.Count > 0 && Find<Button>(wizard, "SkipButton").IsEnabled, "No recommendations or skip.");
        Console.WriteLine($"Legacy onboarding: {choices.Items.Count} suggestions, {choices.Items.OfType<Recommendation>().Count(r => r.IsSelected)} selected. No recommendations applied.");
        Render((FrameworkElement)wizard.Content, "welcome", 800, 660);

        var page = new RuleModulePage(this, RuleModule.DefaultApp);
        page.ApplySnapshot(state);
        Render(page, "empty");
        Click(page, "NewButton");
        var editor = Find<RuleEditorPanel>(page, "Editor");
        var action = Find<ComboBox>(editor, "ActionBox");
        Console.WriteLine($"Legacy new rule: initial action={action.SelectedValue}. Choosing LogOnly.");
        action.SelectedValue = RuleAction.LogOnly;
        Find<CheckBox>(editor, "OpenWithBox").IsChecked = false;
        Find<CheckBox>(editor, "FileAssocBox").IsChecked = false;
        Find<TextBox>(editor, "ExtensionsBox").Text = ".edn15";
        Require(Find<Expander>(editor, "ProgIdAdvanced").IsExpanded && !editor.CanSave, "Missing ProgId must block saving.");
        Console.WriteLine("Legacy missing ProgId: " + Find<TextBlock>(editor, "ValidationText").Text);
        Render(page, "missing-handler");
        Find<TextBox>(editor, "ProgIdBox").Text = "Demo.Viewer";
        Find<TextBox>(editor, "NameBox").Text = "试用查看器";
        state = await Change(page, editor, "SaveButton");
        var original = state.Rules.Single().Rule;
        Require(original.Name == "试用查看器" && original.Enabled && original.Action == RuleAction.LogOnly, "Initial save mismatch.");
        Render(page, "saved");

        // A fresh page and a fresh read of the worker, without carrying over the editor model.
        page = new RuleModulePage(this, RuleModule.DefaultApp);
        page.ApplySnapshot(Poll());
        var list = Find<ListBox>(page, "RulesList");
        list.SelectedIndex = 0;
        editor = Find<RuleEditorPanel>(page, "Editor");
        Require(editor.EditingId == original.Id, "Selection did not load the saved rule.");
        Find<TextBox>(editor, "NameBox").Text = "已改名的查看器";
        state = await Change(page, editor, "SaveButton");
        var renamed = state.Rules.Single().Rule;
        Require(renamed.Id == original.Id && renamed.Name == "已改名的查看器", "Rename duplicated or lost the rule.");
        Find<CheckBox>(editor, "EnabledBox").IsChecked = false;
        state = await Change(page, editor, "SaveButton");
        Require(!state.Rules.Single().Rule.Enabled && state.Status.ActiveWatchers == 0, "Disable did not reach worker.");
        Render(page, "disabled");
        state = await Change(page, page, "DeleteButton");
        Require(confirmed && state.Rules.Count == 0 && list.Items.Count == 0, "Deletion mismatch.");
        Render(page, "deleted");
        Console.WriteLine("Legacy 2.1.0 WPF and console worker: empty, invalid, save, reopen page, rename, disable and delete passed.");
    }

    public bool ServiceRunning => true;
    public bool CloseToTray { get; set; }
    public void Refresh() => refreshes++;
    public void ShowInfo(string message) => Console.WriteLine(message);
    public void ShowWarning(string message) => warning = message;
    public bool Confirm(string message, string text, bool destructive) =>
        confirmed = destructive && text == "删除规则" && message.Contains("已改名的查看器");
    public bool Confirm(string message) => throw new NotSupportedException(message);

    public Task<IpcResponse> SendAsync(string command, object payload = null)
    {
        if (command == IpcProtocol.CommandChangeRules && payload is RuleChange change)
        {
            var item = change.Items.Single();
            if (change.Kind == RuleChangeKind.SaveAndRun)
            {
                var rule = RuleCodec.Deserialize(item.RuleJson) as DefaultAppRule;
                Require(rule != null && rule.Action == RuleAction.LogOnly && !rule.ManageOpenWith &&
                    !rule.ManageFileAssociation && rule.Extensions.SequenceEqual(new[] { ".edn15" }) &&
                    rule.ProgId == "Demo.Viewer" && rule.Protocols.Count == 0, "Refused unexpected test target.");
            }
            else Require(confirmed && change.Kind == RuleChangeKind.Delete, "Unexpected write.");
        }
        else Require(command == IpcProtocol.CommandGetRules, "Unexpected IPC command.");
        return Task.Run(() => client.Send(command, payload));
    }

    public void Navigate(string pageKey) => throw new NotSupportedException();
    public void ShowActivity(string filter) => throw new NotSupportedException();
    public void ShowActivityForRule(Guid? ruleId) => throw new NotSupportedException();
    public void ExportBackup() => throw new NotSupportedException();
    public void ImportBackup() => throw new NotSupportedException();
    public void ApplyUserSettings(AppSettings settings) => throw new NotSupportedException();
    public void ShowOnboarding() => throw new NotSupportedException();
}
