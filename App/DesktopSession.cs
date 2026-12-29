namespace EverDefault.Next.Desktop;

// A second manual launch wakes the existing tray window. A second login
// shortcut must not bring it forward. The signal carries no command or data.
public sealed class DesktopSession : IDisposable
{
    private readonly EventWaitHandle _wake;
    private RegisteredWaitHandle? _listener;
    public bool IsFirst { get; }

    public DesktopSession(string name, bool login)
    {
        _wake = new EventWaitHandle(false, EventResetMode.AutoReset, name,
            new NamedWaitHandleOptions { CurrentUserOnly = true, CurrentSessionOnly = true }, out var created);
        IsFirst = created;
        if (!created && !login) _wake.Set();
    }

    public void Listen(Action show)
    {
        if (!IsFirst || _listener != null) throw new InvalidOperationException();
        _listener = ThreadPool.RegisterWaitForSingleObject(_wake, (_, _) => show(), null, Timeout.Infinite, false);
    }

    public static bool StartInTray(bool login, NextPreferences preferences, bool ownedShortcut, bool trayAvailable) =>
        login && preferences.HideOnLogin && ownedShortcut && trayAvailable;

    public void Dispose()
    {
        _listener?.Unregister(null);
        _wake.Dispose();
    }
}
