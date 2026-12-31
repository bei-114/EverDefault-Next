using System.IO;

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

    // A responsive worker (including the read-only service) owns the session.
    // An access, protocol or other transport error is not evidence of its absence.
    internal static async Task<bool> NeedsLoginWorkerAsync(bool login, bool ownedShortcut,
        Func<Task> connect, Func<Task<bool>> eligible, Func<bool> stillIdle)
    {
        if (!login || !ownedShortcut || !stillIdle()) return false;
        try
        {
            await connect();
            return false;
        }
        catch (TimeoutException)
        {
            return stillIdle() && await eligible() && stillIdle();
        }
    }

    // The worker can exit while the desktop is already polling or saving.
    // Wait for a fresh applied status, not a cached pre-crash connection.
    internal static async Task<bool> ShouldRestartAsync(Func<bool> current, Func<bool> busy,
        Func<Task<bool>> poll, Func<bool> disconnected, Func<Task> wait)
    {
        while (current())
        {
            if (!busy() && await poll()) return current() && !busy() && disconnected();
            await wait();
        }
        return false;
    }

    internal static bool CanResume(string root, bool standardUser, bool legacyRunning, Func<string, bool> eligible)
    {
        if (!standardUser || legacyRunning || !eligible(root)) return false;
        // A slow worker may already hold the lease before its pipe is ready.
        // Never create the profile or its lock to perform this read-only probe.
        try
        {
            using var probe = File.Open(Path.Combine(root, "worker.lock"), FileMode.Open,
                FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return true;
        }
        catch (FileNotFoundException) { return true; }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    public void Dispose()
    {
        _listener?.Unregister(null);
        _wake.Dispose();
    }
}
