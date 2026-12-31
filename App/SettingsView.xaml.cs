using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace EverDefault.Next.Desktop;

public partial class SettingsView : UserControl
{
    private LoginShortcut? _shortcut;
    private LoginKind _login;
    private NextPreferences _current = new();
    private bool _initialized;
    private ReleaseResult? _seen;
    private DateTime _seenUtc;
    private CancellationTokenSource? _check;
    private bool _checkingSplit;
    private int _draftRevision;
    internal event Action<NextPreferences>? Saved;

    public SettingsView()
    {
        InitializeComponent();
        AddHandler(ToggleButton.CheckedEvent, new RoutedEventHandler(OnEdited));
        AddHandler(ToggleButton.UncheckedEvent, new RoutedEventHandler(OnEdited));
        IsVisibleChanged += (_, _) => { if (!IsVisible) InvalidateSplitCheck(); };
        VersionLabel.Text += "  " + NextPreferences.CurrentVersion;
    }

    private UpdateCadence Cadence => Daily.IsChecked == true ? UpdateCadence.Daily :
        Weekly.IsChecked == true ? UpdateCadence.Weekly :
        Monthly.IsChecked == true ? UpdateCadence.Monthly : UpdateCadence.Off;

    private bool LoginChanged => _shortcut != null &&
        ((Login.IsChecked == true) != (_login != LoginKind.None) ||
         Login.IsChecked == true && (
             (HideLogin.IsChecked == true) != (_login == LoginKind.Current && _current.HideOnLogin) ||
             (ResumeObservation.IsChecked == true) != (_login == LoginKind.Current && _current.ResumeObservationOnLogin)));

    internal bool HasChanges => _initialized && ((Dark.IsChecked == true) != _current.DarkMode ||
        (MinimizeToTray.IsChecked == true) != _current.CloseToTray ||
        (Notifications.IsChecked == true) != _current.Notifications ||
        (SplitDefaults.IsChecked == true) != _current.SplitDefaults ||
        Cadence != _current.Updates.Cadence || LoginChanged);

    private void OnEdited(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is CheckBox or RadioButton)
        {
            InvalidateSplitCheck();
            Feedback.Text = HasChanges ? "更改尚未保存。切换页面会保留草稿。" : "仅适用于当前 Windows 用户。";
        }
    }

    internal void Leave()
    {
        InvalidateSplitCheck();
        if (_check == null) return;
        _check.Cancel();
        ReleaseStatus.Visibility = Visibility.Collapsed;
    }

    // The title bar and automatic updater also save preferences. Preserve the
    // user's unsaved toggles while tracking our own writes to the revision.
    internal void TrackSave(NextPreferences next, bool theme = false)
    {
        if (!_initialized) return;
        InvalidateSplitCheck();
        _current = next;
        if (theme) Dark.IsChecked = next.DarkMode;
    }

    internal void LoadSettings(NextPreferences current, bool allowStartup)
    {
        InvalidateSplitCheck();
        _initialized = true;
        _current = current;
        _seen = null;
        ReleaseStatus.Visibility = Visibility.Collapsed;
        Dark.IsChecked = current.DarkMode;
        MinimizeToTray.IsChecked = current.CloseToTray;
        Notifications.IsChecked = current.Notifications;
        SplitDefaults.IsChecked = current.SplitDefaults;
        SplitStatus.Visibility = Visibility.Collapsed;
        (current.Updates.Cadence switch
        {
            UpdateCadence.Daily => Daily,
            UpdateCadence.Weekly => Weekly,
            UpdateCadence.Monthly => Monthly,
            _ => Off
        }).IsChecked = true;
        var state = current.Updates;
        static string When(DateTime? value) => value?.ToLocalTime().ToString("yyyy-MM-dd HH:mm") ?? "暂无";
        History.Text = state.FirstAttemptUtc == null ? "暂无定期检查记录。"
            : $"首次检查 {When(state.FirstAttemptUtc)}    ·    上次检查 {When(state.LastAttemptUtc)}\n上次成功 {When(state.LastSuccessUtc)}";
        if (state.Failures > 0) History.Text += $"    ·    连续失败 {state.Failures} 次";
        if (allowStartup) ReadLoginStatus();
        Feedback.Text = "仅适用于当前 Windows 用户。";
    }

    private void OnReset(object sender, RoutedEventArgs e)
    {
        Leave();
        LoadSettings(IsLoaded ? NextPreferences.Load() : _current, IsLoaded);
    }

    public static bool HasCurrentLoginShortcut()
    {
        try { return LoginShortcut.ForCurrentUser().Read() == LoginKind.Current; }
        catch (Exception) { return false; }
    }

    private void ReadLoginStatus()
    {
        try
        {
            var shortcut = LoginShortcut.ForCurrentUser();
            _login = shortcut.Read();
            _shortcut = shortcut;
            Login.IsChecked = _login != LoginKind.None;
            Login.IsEnabled = true;
            HideLogin.IsChecked = _login == LoginKind.Current && _current.HideOnLogin;
            ResumeObservation.IsChecked = _login == LoginKind.Current && _current.ResumeObservationOnLogin;
            LoginStatus.Text = _login switch
            {
                LoginKind.Legacy => "请保存设置并确认升级旧版快捷方式，才能在登录时自动恢复观察或保护。",
                LoginKind.Current => "已添加快捷方式。Windows 仍可单独禁用启动项。",
                _ => "未添加快捷方式。变更前会再次请求确认。"
            };
        }
        catch (Exception)
        {
            _shortcut = null;
            Login.IsChecked = HideLogin.IsChecked = ResumeObservation.IsChecked = false;
            Login.IsEnabled = false;
            LoginStatus.Text = "无法确认快捷方式归属或当前环境不支持此项。保留现状。";
        }
    }

    private void InvalidateSplitCheck()
    {
        if (!_checkingSplit) return;
        _draftRevision++;
        SplitStatus.Visibility = Visibility.Collapsed;
        Feedback.Text = HasChanges ? "检查已取消，草稿尚未保存。" : "仅适用于当前 Windows 用户。";
    }

    private static Task<WorkerScope> ReadSplitAsync() =>
        Task.Run(() => new WindowsEnvironment(splitDefaults: () => true).Scope);

    private async void OnCheckSplit(object sender, RoutedEventArgs e) =>
        await CheckOrSaveAsync(ReadSplitAsync);

    // Manual checks and save-on-enable share one in-flight probe. Leave the
    // draft editable, but never confirm a different draft when the read ends.
    internal async Task CheckOrSaveAsync(Func<Task<WorkerScope>> read, Action? save = null)
    {
        if (_checkingSplit) return;
        if (save != null && (SplitDefaults.IsChecked != true || _current.SplitDefaults))
        {
            save();
            return;
        }

        var revision = _draftRevision;
        _checkingSplit = true;
        CheckSplit.IsEnabled = SaveButton.IsEnabled = false;
        SplitStatus.Visibility = Visibility.Visible;
        SplitStatus.Text = "正在只读检查 2.x 后台和规则文件…";
        if (save != null) Feedback.Text = "正在确认 2.x 分工范围…";
        WorkerScope scope;
        try
        {
            scope = await read();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { scope = WorkerScope.Unknown; }
        finally
        {
            _checkingSplit = false;
            CheckSplit.IsEnabled = SaveButton.IsEnabled = true;
        }
        if (revision != _draftRevision) return;
        ShowSplitCheck(scope);
        if (save == null) return;
        Feedback.Text = scope.BlockReason ?? "分工检查通过，更改尚未保存。";
        if (scope.BlockReason == null) save();
    }

    internal void ShowSplitCheck(WorkerScope scope)
    {
        SplitStatus.Visibility = Visibility.Visible;
        SplitStatus.SetResourceReference(TextBlock.ForegroundProperty,
            scope.BlockReason == null ? "AccentTextBrush" : "WarningBrush");
        SplitStatus.Text = scope.BlockReason ?? (scope.CheckedRuleCount is int count
            ? $"本次检查通过。2.x 的 {count} 条规则均为默认应用类型，可使用分工。"
            : "未检测到 2.x 后台，未读取规则。两版同时运行时会再次核对。");
    }

    private void OnSave(object sender, RoutedEventArgs e) => SaveSettings();

    internal async void SaveSettings() => await CheckOrSaveAsync(ReadSplitAsync, ConfirmAndSave);

    private void ConfirmAndSave()
    {
        bool split = SplitDefaults.IsChecked == true;
        if (split != _current.SplitDefaults)
        {
            var detail = split
                ? "Next 将跳过全部默认应用规则。2.x 运行时，Next 会检查其本机规则文件，只有全部为默认应用类型才允许分工。不会修改 2.x 或新增保护授权。"
                : "恢复独占模式。2.x 后台运行时，Next 将拒绝启用。";
            if (MessageBox.Show(Window.GetWindow(this), detail +
                "\n\n切换会停止 Next 当前正在运行的观察并清除其保护授权，保留撤销记录。之后请回到「我的规则」重新开始观察。",
                "确认更改后台分工", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
                return;
        }
        bool enable = Login.IsChecked == true;
        bool hide = _shortcut == null ? _current.HideOnLogin : enable && HideLogin.IsChecked == true;
        bool observe = _shortcut == null ? _current.ResumeObservationOnLogin : enable && ResumeObservation.IsChecked == true;
        bool change = LoginChanged || (_shortcut != null && enable && _login == LoginKind.Legacy);
        if (change)
        {
            var message = !enable ? "从当前用户的启动文件夹移除 EverDefault Next 快捷方式？\n下次登录不再自动启动，已记住的授权仍保留。"
                : (_login switch
                {
                    LoginKind.None => "在当前用户的启动文件夹创建 EverDefault Next 快捷方式？",
                    LoginKind.Legacy => "将当前用户的旧版快捷方式升级为可识别登录启动的快捷方式？",
                    _ => "更改登录时的启动设置？"
                }) + (hide ? "\n下次登录将仅显示托盘图标，可点击图标打开主窗口。" : "\n下次登录将显示主窗口。") +
                (observe ? "\n即使没有记住授权，也会恢复上次已启用的实时和定时观察，不会新增写入权限。"
                         : "\n没有已记住的授权时只打开桌面端。") +
                "\n仅明确选择「记住授权」的规则可恢复主动保护。";
            if (MessageBox.Show(Window.GetWindow(this), message + "\n\n" + _shortcut!.Executable, "确认更改登录启动",
                MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
                return;
        }

        var updates = _current.Updates.Configure(Cadence, DateTime.UtcNow);
        if (_seen != null) updates = updates.Seen(_seenUtc, _seen);
        var next = _current with
        {
            DarkMode = Dark.IsChecked == true,
            CloseToTray = MinimizeToTray.IsChecked == true,
            Notifications = Notifications.IsChecked == true,
            SplitDefaults = split,
            HideOnLogin = hide,
            ResumeObservationOnLogin = observe,
            Updates = updates
        };
        try { next.Save(); }
        catch (InvalidDataException ex)
        {
            Feedback.Text = ex.Message;
            return;
        }
        catch (Exception)
        {
            Feedback.Text = "保存失败。请检查目录权限，或点「放弃修改」重新加载。";
            return;
        }

        bool shortcutFailed = false;
        if (change)
        {
            try { _shortcut!.Apply(_login, enable); }
            catch (Exception)
            {
                if ((next.HideOnLogin || next.ResumeObservationOnLogin) && !HasCurrentLoginShortcut())
                {
                    next = next with { HideOnLogin = false, ResumeObservationOnLogin = false };
                    try { next.Save(); }
                    catch (Exception) { next = NextPreferences.Load(); }
                }
                shortcutFailed = true;
                MessageBox.Show(Window.GetWindow(this), "其他设置已保存。未能更改登录启动，请检查当前用户的启动文件夹。",
                    "登录启动设置失败", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        Leave();
        LoadSettings(next, IsLoaded);
        Feedback.Text = shortcutFailed ? "其他设置已保存，登录启动未更改。" : "设置已保存。";
        Saved?.Invoke(next);
    }

    private async void OnCheck(object sender, RoutedEventArgs e)
    {
        if (_check != null) return;
        using var request = new CancellationTokenSource();
        _check = request;
        CheckButton.IsEnabled = false;
        ReleaseStatus.Visibility = Visibility.Visible;
        ReleaseStatus.Text = "正在查询 GitHub 发行版…";
        ReleaseStatus.BringIntoView();
        try
        {
            var result = await ReleaseCheck.CheckAsync(NextPreferences.CurrentVersion, request.Token);
            if (request.IsCancellationRequested) return;
            _seen = result;
            _seenUtc = DateTime.UtcNow;
            ReleaseStatus.Text = result.Message;
        }
        catch (OperationCanceledException)
        {
            if (!request.IsCancellationRequested) ReleaseStatus.Text = "检查超时，请稍后重试。";
        }
        catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
        {
            ReleaseStatus.Text = "GitHub 暂时限制了请求，请稍后重试或手动查看发布页。";
        }
        catch (InvalidDataException ex) { ReleaseStatus.Text = ex.Message; }
        catch (Exception) { ReleaseStatus.Text = "无法获取发行版信息，请检查网络或手动查看发布页。"; }
        finally
        {
            _check = null;
            CheckButton.IsEnabled = true;
            if (!request.IsCancellationRequested) ReleaseStatus.BringIntoView();
        }
    }

    private void OnReleases(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo(ReleaseCheck.Page) { UseShellExecute = true }); }
        catch (Exception) { Feedback.Text = "无法打开浏览器，请访问 GitHub 上的 EverDefault-Next 发布页。"; }
    }

    internal enum LoginKind { None, Legacy, Current }

    // 只管理当前安装自己创建的普通可见快捷方式。不接受启动命令或附加参数。
    internal sealed record LoginShortcut(string Executable, string PathName)
    {
        private const string LegacyDescription = "EverDefault Next · 打开主窗口";
        // WSH can round-trip a description through the Windows ANSI code page.
        // Keep the new identity stable on machines with different UI languages.
        private const string Description = "EverDefault Next - Open desktop at sign-in";
        private const string LoginFlag = "--login";
        public static LoginShortcut ForCurrentUser()
        {
            var executable = Environment.ProcessPath;
            var startup = Environment.GetFolderPath(Environment.SpecialFolder.Startup,
                Environment.SpecialFolderOption.DoNotVerify);
            using var user = WindowsIdentity.GetCurrent();
            if (executable == null || !Path.IsPathFullyQualified(executable) ||
                !Path.GetFileName(executable).Equals("EverDefault.Next.exe", StringComparison.OrdinalIgnoreCase) ||
                !Path.IsPathFullyQualified(startup) || !Directory.Exists(startup) ||
                !Environment.UserInteractive || !user.IsAuthenticated || user.IsSystem ||
                new WindowsPrincipal(user).IsInRole(WindowsBuiltInRole.Administrator))
                throw new InvalidOperationException();
            return new(executable, Path.Combine(startup, "EverDefault Next.lnk"));
        }

        public LoginKind Read() => Read(PathName);

        private LoginKind Read(string path)
        {
            if (!File.Exists(path)) return LoginKind.None;
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException();
            return InspectOrCreate(path);
        }

        public void Apply(LoginKind expected, bool enable)
        {
            if (Read() != expected) throw new IOException("快捷方式已更改。");
            if (enable && expected == LoginKind.Current || !enable && expected == LoginKind.None) return;

            // 先在启动目录外准备新链接。旧链接移动后再次核对，绝不覆盖目标位置的新文件。
            var temp = Directory.CreateTempSubdirectory("EverDefault.Next-");
            var link = Path.Combine(temp.FullName, "EverDefault Next.lnk");
            var previous = Path.Combine(temp.FullName, "previous.lnk");
            try
            {
                if (enable)
                {
                    InspectOrCreate(link, LoginKind.Current);
                    if (Read(link) != LoginKind.Current) throw new InvalidDataException();
                }
                if (expected != LoginKind.None)
                {
                    File.Move(PathName, previous, overwrite: false);
                    if (Read(previous) != expected) throw new InvalidDataException();
                }
                if (enable) File.Move(link, PathName, overwrite: false);
                if (expected != LoginKind.None) File.Delete(previous);
            }
            catch
            {
                if (File.Exists(previous) && !File.Exists(PathName))
                    File.Move(previous, PathName, overwrite: false);
                throw;
            }
            finally
            {
                if (File.Exists(link)) File.Delete(link);
                if (!File.Exists(previous)) temp.Delete();
            }
        }

        internal LoginKind InspectOrCreate(string file, LoginKind create = LoginKind.None)
        {
            var type = Type.GetTypeFromProgID("WScript.Shell", throwOnError: true)!;
            var shell = Activator.CreateInstance(type)!;
            object? handle = null;
            try
            {
                handle = ((dynamic)shell).CreateShortcut(file);
                dynamic link = handle;
                if (create != LoginKind.None)
                {
                    link.TargetPath = Executable;
                    link.Arguments = create == LoginKind.Legacy ? "" : LoginFlag;
                    link.WorkingDirectory = Path.GetDirectoryName(Executable)!;
                    link.WindowStyle = 1;
                    link.Description = create == LoginKind.Legacy ? LegacyDescription : Description;
                    link.Save();
                    return create;
                }
                if (!string.Equals((string)link.TargetPath, Executable, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals((string)link.WorkingDirectory, Path.GetDirectoryName(Executable), StringComparison.OrdinalIgnoreCase) ||
                    (int)link.WindowStyle != 1)
                    throw new InvalidDataException();
                string? description = (string?)link.Description;
                string? arguments = (string?)link.Arguments;
                if (description == Description && arguments == LoginFlag) return LoginKind.Current;
                if (string.IsNullOrEmpty(arguments) &&
                    (description == LegacyDescription || description == LegacySystemText()))
                    return LoginKind.Legacy;
                throw new InvalidDataException("登录快捷方式的描述或参数与当前安装不符。");
            }
            finally
            {
                if (handle != null) Marshal.ReleaseComObject(handle);
                Marshal.ReleaseComObject(shell);
            }
        }

        private static string LegacySystemText()
        {
            var text = Marshal.StringToCoTaskMemAnsi(LegacyDescription);
            try { return Marshal.PtrToStringAnsi(text)!; }
            finally { Marshal.FreeCoTaskMem(text); }
        }
    }
}
