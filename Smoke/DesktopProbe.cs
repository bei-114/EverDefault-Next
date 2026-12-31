using System.IO;
using EverDefault.Next.Desktop;
using static EverDefault.Next.Desktop.SettingsView;

namespace EverDefault.Next.Smoke;

internal static class DesktopProbe
{
    public static void Verify(string directory)
    {
        static void Check(bool ok, string reason)
        {
            if (!ok) throw new InvalidOperationException(reason);
        }

        var utc = new DateTime(2031, 12, 1, 8, 0, 0, DateTimeKind.Utc);
        var preferences = new NextPreferences { HideOnLogin = true, Updates = new(UpdateCadence.Daily) };
        Check(NextPreferences.TryBeginUpdate(utc, directory) == null, "No network by default.");
        preferences.Save(directory);
        var persisted = NextPreferences.Load(directory);
        Check(DesktopSession.StartInTray(true, persisted, true, true) &&
            !DesktopSession.StartInTray(false, persisted, true, true) &&
            !DesktopSession.StartInTray(true, persisted, false, true) &&
            !DesktopSession.StartInTray(true, persisted, true, false) &&
            !DesktopSession.StartInTray(true, new(), true, true), "Login and tray prerequisites.");
        VerifyLoginResume(directory);
        var name = "EverDefault.Next.Test." + Guid.NewGuid().ToString("N");
        using (var marker = new ManualResetEventSlim())
        using (var first = new DesktopSession(name, login: true))
        {
            first.Listen(marker.Set);
            using var login = new DesktopSession(name, login: true);
            Check(!login.IsFirst && !marker.Wait(100), "Duplicate login must not open a window.");
            using var manual = new DesktopSession(name, login: false);
            Check(!manual.IsFirst && marker.Wait(3000), "A manual launch must reach the existing tray application.");
        }

        Check(NextPreferences.TryBeginUpdate(utc, directory) != null &&
            NextPreferences.TryBeginUpdate(utc, directory) == null, "Simultaneous update attempts.");
        try { persisted.Save(directory); throw new InvalidOperationException("Stale settings replaced a pending update."); }
        catch (IOException) { }
        var release = new ReleaseResult("4.1.0", true, false, "test");
        var firstResult = NextPreferences.FinishUpdate(utc, utc, release, out var notify, directory);
        Check(firstResult != null && notify, "First available release.");
        var tomorrow = utc.AddDays(1);
        Check(NextPreferences.TryBeginUpdate(tomorrow, directory) != null, "Next daily check.");
        var second = NextPreferences.FinishUpdate(tomorrow, tomorrow, release, out notify, directory);
        Check(second != null && !notify, "Duplicate notification after a restart.");
        var later = tomorrow.AddDays(1);
        var pending = NextPreferences.TryBeginUpdate(later, directory)!;
        var off = pending with { Updates = pending.Updates.Configure(UpdateCadence.Off, later) };
        off.Save(directory);
        Check(NextPreferences.FinishUpdate(later, later, release, out notify, directory) == null && !notify &&
            NextPreferences.Load(directory).Updates.Cadence == UpdateCadence.Off, "Opt out during a request.");
        Console.WriteLine("Desktop login gating, single-instance activation and persisted update schedule passed.");

        // All shortcuts stay in the new disposable test directory. Never call
        // ForCurrentUser or launch a link, and never point one at an actual exe.
        var fixture = new LoginShortcut(Path.Combine(directory, "Example.exe"), Path.Combine(directory, "Test.lnk"));
        fixture.InspectOrCreate(fixture.PathName, LoginKind.Legacy);
        Check(fixture.Read() == LoginKind.Legacy, "Old startup link.");
        fixture.Apply(LoginKind.Legacy, true);
        Check(fixture.Read() == LoginKind.Current, "Login shortcut upgrade.");
        var other = fixture with { Executable = fixture.Executable + ".other" };
        try { other.Apply(LoginKind.Current, false); throw new InvalidOperationException("Accepted another application's shortcut."); }
        catch (InvalidDataException) { }
        fixture.Apply(LoginKind.Current, false);
        Check(fixture.Read() == LoginKind.None, "Remove login link.");
        fixture.Apply(LoginKind.None, true);
        Check(fixture.Read() == LoginKind.Current, "Create login link.");
        Console.WriteLine("Temporary login shortcut creation, ownership checks, migration and removal passed.");
    }

    private static void VerifyLoginResume(string directory)
    {
        // Every fake task is already complete. No real desktop, worker or startup folder is touched.
        static bool ShouldStart(bool login, bool owned, Func<Task> connect, Func<Task<bool>> eligible,
            Func<bool>? idle = null) => DesktopSession.NeedsLoginWorkerAsync(login, owned, connect, eligible,
                idle ?? (() => true)).GetAwaiter().GetResult();
        static Task UnexpectedConnection() => throw new InvalidOperationException("Unexpected worker probe.");
        static Task<bool> UnexpectedLaunch() => throw new InvalidOperationException("Unexpected eligibility check.");
        static Task Missing() => Task.FromException(new TimeoutException());
        static Task<bool> Eligible() => Task.FromResult(true);

        if (ShouldStart(false, true, UnexpectedConnection, UnexpectedLaunch) ||
            ShouldStart(true, false, UnexpectedConnection, UnexpectedLaunch) ||
            ShouldStart(true, true, UnexpectedConnection, UnexpectedLaunch, () => false) ||
            ShouldStart(true, true, () => Task.CompletedTask, UnexpectedLaunch) ||
            ShouldStart(true, true, Missing, () => Task.FromResult(false)) ||
            !ShouldStart(true, true, Missing, Eligible))
            throw new InvalidOperationException("Login, shortcut, existing connection or consent gating failed.");
        try
        {
            ShouldStart(true, true, () => Task.FromException(new InvalidDataException()), UnexpectedLaunch);
            throw new InvalidOperationException("Protocol errors must not trigger a new worker.");
        }
        catch (InvalidDataException) { }
        bool idle = true;
        if (ShouldStart(true, true, () => { idle = false; return Missing(); }, UnexpectedLaunch, () => idle))
            throw new InvalidOperationException("Started after the desktop closed during the connection attempt.");
        idle = true;
        if (ShouldStart(true, true, Missing, () => { idle = false; return Eligible(); }, () => idle))
            throw new InvalidOperationException("Started despite a concurrent manual command.");

        var root = Path.Combine(directory, "login-probe");
        if (DesktopSession.CanResume(root, true, false, RememberedGrants.CanResume) || Directory.Exists(root))
            throw new InvalidOperationException("A clean login must not initialize a runtime profile.");
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "worker.lock");
        if (DesktopSession.CanResume(root, false, false, _ => true) ||
            DesktopSession.CanResume(root, true, true, _ => true) ||
            DesktopSession.CanResume(root, true, false, _ => false) || File.Exists(path))
            throw new InvalidOperationException("Unexpected elevated, legacy or grant-free startup.");
        using (File.Open(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
        {
            if (DesktopSession.CanResume(root, true, false, _ => true))
                throw new InvalidOperationException("A slow worker already holds the lease.");
        }
        if (!DesktopSession.CanResume(root, true, false, _ => true))
            throw new InvalidOperationException("Released worker lease should allow an eligible login.");
        Console.WriteLine("Login restore gating, existing worker, protocol failure, races and private lease checks passed.");
    }
}
