using System.IO;
using EverDefault.Next.Desktop;
using static EverDefault.Next.Desktop.SettingsWindow;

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

        if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
            Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted" ||
            Environment.GetEnvironmentVariable("CI") != "true") return;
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
}
