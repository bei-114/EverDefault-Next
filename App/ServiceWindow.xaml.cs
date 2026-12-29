using System.Diagnostics;
using System.IO;
using System.ServiceProcess;
using System.Windows;
using Microsoft.Win32;

namespace EverDefault.Next.Desktop;

public partial class MainWindow
{
    private void OnServices(object sender, RoutedEventArgs args)
    {
        new ServiceWindow { Owner = this }.ShowDialog();
        RefreshWorker(this, args);
    }
}

public partial class ServiceWindow : Window
{
    private const string NameInScm = "EverDefaultNext";
    public ServiceWindow()
    {
        InitializeComponent();
        Loaded += (_, args) => { CatalogTheme.Apply(this); OnRefresh(this, args); };
    }

    private async void OnRefresh(object sender, RoutedEventArgs args)
    {
        if (!Refresh.IsEnabled) return;
        Refresh.IsEnabled = false;
        try { (ServiceState.Text, Guidance.Text) = await Task.Run(InspectService); }
        catch (Exception)
        {
            ServiceState.Text = "无法确认服务状态";
            Guidance.Text = "请在 Windows 服务管理器中查看 EverDefaultNext。";
        }
        finally { Refresh.IsEnabled = true; }
    }

    private static (string Title, string Detail) InspectService()
    {
        using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
            @"SYSTEM\CurrentControlSet\Services\" + NameInScm, writable: false);
        if (key == null) return ("尚未部署服务", "普通用户后台可以直接使用。服务安装包可从 Windows 构建记录下载。");
        var path = key.GetValue("ImagePath", null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
        var root = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var expected = "\"" + Path.Combine(root, "EverDefault Next Service", "EverDefault.Next.exe") + "\" --service";
        if (!string.Equals(path, expected, StringComparison.OrdinalIgnoreCase))
            return ("同名服务的路径与本版本不符", "请由管理员核对。Next 不会替换已有服务。");
        using var service = new ServiceController(NameInScm);
        var status = service.Status switch
        {
            ServiceControllerStatus.Running => "正在运行",
            ServiceControllerStatus.Stopped => "已停止",
            _ => "状态切换中"
        };
        var start = service.StartType switch
        {
            ServiceStartMode.Automatic => "自动启动",
            ServiceStartMode.Disabled => "已禁用",
            _ => "手动启动"
        };
        var localService = string.Equals(key.GetValue("ObjectName") as string,
            @"NT AUTHORITY\LocalService", StringComparison.OrdinalIgnoreCase);
        return ($"{status}    ·    {start}", localService
            ? "当前是隔离的 LocalService 账户。请先在服务属性中配置与桌面一致的标准用户。"
            : "仅同一账户的桌面端能连接。若连接失败请核对服务登录账户、用户目录与启动状态。");
    }

    private void OpenServices(object sender, RoutedEventArgs args)
    {
        try
        {
            var folder = Environment.SystemDirectory;
            var info = new ProcessStartInfo(Path.Combine(folder, "mmc.exe")) { UseShellExecute = true };
            info.ArgumentList.Add(Path.Combine(folder, "services.msc"));
            Process.Start(info)?.Dispose();
        }
        catch (Exception) { Notice.Text = "请手动打开 Windows 服务管理器（services.msc）。"; }
    }

    private void OpenBuilds(object sender, RoutedEventArgs args)
    {
        const string url = "https://github.com/bei-114/EverDefault-Next/actions/workflows/ci.yml?query=branch%3Amain";
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })?.Dispose(); }
        catch (Exception) { Notice.Text = "请前往 GitHub 项目 Actions 页面选择成功的 main 构建。"; }
    }
}
