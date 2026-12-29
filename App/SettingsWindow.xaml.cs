using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Windows;

namespace EverDefault.Next.Desktop;

public partial class SettingsWindow : Window
{
    private LoginShortcut? _shortcut;
    private bool _wasEnabled;
    private readonly string _version = typeof(App).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()
        ?.InformationalVersion.Split('+')[0] ?? "未知版本";
    private CancellationTokenSource? _check;
    public NextPreferences? Result { get; private set; }

    public SettingsWindow(NextPreferences current, bool allowStartup = true)
    {
        InitializeComponent();
        Dark.IsChecked = current.DarkMode;
        MinimizeToTray.IsChecked = current.CloseToTray;
        Notifications.IsChecked = current.Notifications;
        VersionLabel.Text += "  " + _version;
        if (current.DarkMode)
            Resources.MergedDictionaries[0] = new ResourceDictionary
            {
                Source = new Uri("/EverDefault.Next;component/Themes/Dark.xaml", UriKind.Relative)
            };
        Closed += (_, _) => _check?.Cancel();
        Loaded += (_, _) =>
        {
            CatalogTheme.Apply(this);
            if (allowStartup) ReadLoginStatus();
        };
    }

    private void ReadLoginStatus()
    {
        try
        {
            var shortcut = LoginShortcut.ForCurrentUser();
            _wasEnabled = shortcut.IsEnabled();
            _shortcut = shortcut;
            Login.IsChecked = _wasEnabled;
            Login.IsEnabled = true;
            LoginStatus.Text = _wasEnabled
                ? "已添加快捷方式。Windows 仍可单独禁用启动项。"
                : "未添加快捷方式。变更前会再次请求确认。";
        }
        catch (Exception)
        {
            _shortcut = null;
            Login.IsEnabled = false;
            LoginStatus.Text = "无法确认快捷方式归属或当前环境不支持此项。保留现状。";
        }
    }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        bool enable = Login.IsChecked == true;
        var change = _shortcut != null && enable != _wasEnabled;
        if (change)
        {
            var message = enable
                ? "在当前用户的启动文件夹创建 EverDefault Next 快捷方式？下次登录将显示主窗口。"
                : "从当前用户的启动文件夹移除 EverDefault Next 快捷方式？";
            if (MessageBox.Show(this, message + "\n\n" + _shortcut!.Executable, "确认更改登录启动",
                MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
                return;
        }

        var next = new NextPreferences(Dark.IsChecked == true, MinimizeToTray.IsChecked == true, Notifications.IsChecked == true);
        try { next.Save(); }
        catch (Exception)
        {
            Feedback.Text = "保存失败，请检查本机用户配置目录是否可写。";
            return;
        }

        if (change)
        {
            try { _shortcut!.SetEnabled(enable); }
            catch (Exception)
            {
                MessageBox.Show(this, "其他设置已保存。未能更改登录启动，请检查当前用户的启动文件夹。",
                    "登录启动设置失败", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        Result = next;
        DialogResult = true;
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
            var result = await ReleaseCheck.CheckAsync(_version, request.Token);
            if (!request.IsCancellationRequested) ReleaseStatus.Text = result.Message;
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

    // 只管理当前便携版自己创建的普通桌面快捷方式。没有后台参数，不覆盖其他安装。
    private sealed record LoginShortcut(string Executable, string PathName)
    {
        private const string Description = "EverDefault Next · 打开主窗口";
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

        public bool IsEnabled()
        {
            if (!File.Exists(PathName)) return false;
            if ((File.GetAttributes(PathName) & FileAttributes.ReparsePoint) != 0)
                throw new IOException();
            InspectOrCreate(PathName, create: false);
            return true;
        }

        public void SetEnabled(bool enable)
        {
            if (IsEnabled() == enable) return;
            if (!enable)
            {
                File.Delete(PathName);
                return;
            }

            // 在启动目录外准备完整的快捷方式，移动时禁止替换已有文件。
            var temp = Directory.CreateTempSubdirectory("EverDefault.Next-");
            var link = Path.Combine(temp.FullName, "EverDefault Next.lnk");
            try
            {
                InspectOrCreate(link, create: true);
                InspectOrCreate(link, create: false);
                File.Move(link, PathName, overwrite: false);
            }
            finally
            {
                if (File.Exists(link)) File.Delete(link);
                temp.Delete();
            }
        }

        private void InspectOrCreate(string file, bool create)
        {
            var type = Type.GetTypeFromProgID("WScript.Shell", throwOnError: true)!;
            var shell = Activator.CreateInstance(type)!;
            object? handle = null;
            try
            {
                handle = ((dynamic)shell).CreateShortcut(file);
                dynamic link = handle;
                if (create)
                {
                    link.TargetPath = Executable;
                    link.Arguments = "";
                    link.WorkingDirectory = Path.GetDirectoryName(Executable)!;
                    link.WindowStyle = 1;
                    link.Description = Description;
                    link.Save();
                }
                else if (!string.Equals((string)link.TargetPath, Executable, StringComparison.OrdinalIgnoreCase) ||
                         !string.IsNullOrEmpty((string)link.Arguments) || (int)link.WindowStyle != 1 ||
                         (string)link.Description != Description)
                    throw new InvalidDataException();
            }
            finally
            {
                if (handle != null) Marshal.ReleaseComObject(handle);
                Marshal.ReleaseComObject(shell);
            }
        }
    }
}
