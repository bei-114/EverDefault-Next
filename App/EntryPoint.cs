using System.Security.Principal;
using System.ServiceProcess;

namespace EverDefault.Next.Desktop;

internal static class EntryPoint
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Length == 0)
        {
            var application = new App();
            application.InitializeComponent();
            return application.Run();
        }

        try
        {
            if (args is ["--worker"])
            {
                RunWorker("用户进程", CancellationToken.None).GetAwaiter().GetResult();
                return 0;
            }
            if (args is ["--service"] && !Environment.UserInteractive)
            {
                using var service = new NextService();
                ServiceBase.Run(service);
                return service.ExitCode;
            }
        }
        catch (Exception) { return 1; }
        return 2;
    }

    internal static Task RunWorker(string mode, CancellationToken token) =>
        WorkerHost.RunAsync(WindowsEnvironment.Root, WindowsEnvironment.PipeName, mode, new WindowsEnvironment(), token);

    // Optional SCM entry point. A service must use the same standard account and
    // profile as the desktop. Never let a system identity load user-controlled data.
    private sealed class NextService : ServiceBase
    {
        private readonly CancellationTokenSource _shutdown = new();
        private Task? _worker;

        public NextService()
        {
            ServiceName = "EverDefaultNext";
            AutoLog = false;
            CanShutdown = true;
        }

        protected override void OnStart(string[] args)
        {
            using var user = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(user);
            if (user.IsSystem || !user.IsAuthenticated || user.User?.IsAccountSid() != true ||
                principal.IsInRole(WindowsBuiltInRole.Administrator) ||
                string.IsNullOrEmpty(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)))
                throw new InvalidOperationException("请使用具有本地配置目录的普通 Windows 用户账号。");
            _worker = RunWorker("Windows 服务", _shutdown.Token);
            if (_worker.IsCompleted) _worker.GetAwaiter().GetResult();
            _ = _worker.ContinueWith(t =>
            {
                if (_shutdown.IsCancellationRequested) return;
                if (t.IsFaulted) ExitCode = 1;
                Stop();
            }, TaskScheduler.Default);
        }

        protected override void OnShutdown() => OnStop();
        protected override void OnStop()
        {
            _shutdown.Cancel();
            try { _worker?.GetAwaiter().GetResult(); }
            catch (Exception) { ExitCode = 1; }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _shutdown.Dispose();
            base.Dispose(disposing);
        }
    }
}
