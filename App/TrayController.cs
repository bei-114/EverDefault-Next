using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows;
using Forms = System.Windows.Forms;

namespace EverDefault.Next.Desktop;

/// <summary>由主窗口在用户开启托盘或通知后创建。所有操作均在 UI 线程进行。</summary>
public sealed class TrayController : IDisposable
{
    private readonly Forms.NotifyIcon _tray = new();
    private readonly Forms.ContextMenuStrip _menu = new();
    private readonly Icon _icon;
    private bool _disposed;

    // 登录早期 Explorer 可能尚未创建任务栏。此时必须保留可见窗口。
    [DllImport("user32.dll", EntryPoint = "FindWindowW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint FindWindow(string className, string? title);

    public bool IsAvailable => !_disposed && _tray.Visible && FindWindow("Shell_TrayWnd", null) != 0;

    public TrayController(Action show, Action exit, Action followNotification)
    {
        using var stream = Application.GetResourceStream(
            new Uri("/EverDefault.Next;component/Assets/logo.ico", UriKind.Relative)).Stream;
        using var original = new Icon(stream, Forms.SystemInformation.SmallIconSize);
        _icon = (Icon)original.Clone();
        try
        {
            _menu.Items.Add("打开 EverDefault Next", null, (_, _) => show());
            _menu.Items.Add(new Forms.ToolStripSeparator());
            _menu.Items.Add("退出桌面端", null, (_, _) => exit());
            _tray.Icon = _icon;
            _tray.Text = "EverDefault Next";
            _tray.ContextMenuStrip = _menu;
            _tray.MouseClick += (_, args) =>
            {
                if (args.Button == Forms.MouseButtons.Left) show();
            };
            _tray.BalloonTipClicked += (_, _) => followNotification();
            _tray.Visible = true;
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public bool Notify(string title, string message)
    {
        if (!IsAvailable || string.IsNullOrWhiteSpace(message)) return false;
        _tray.ShowBalloonTip(5000, title, message, Forms.ToolTipIcon.Info);
        return true;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _tray.Visible = false;
        _tray.Dispose();
        _menu.Dispose();
        _icon.Dispose();
    }
}
