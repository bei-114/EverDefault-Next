using System.IO;
using System.Text.Json;
using EverDefault.Core.Model;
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
        VerifyObservationLogin(directory);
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

    private static void VerifyObservationLogin(string directory)
    {
        var profile = Directory.CreateDirectory(Path.Combine(directory, "observation-probe")).FullName;
        var root = Path.Combine(profile, "runtime");
        File.WriteAllText(Path.Combine(profile, "preferences.json"), """{"HideOnLogin":true}""");
        var old = NextPreferences.Load(profile);
        if (!old.HideOnLogin || old.ResumeObservationOnLogin)
            throw new InvalidOperationException("An existing startup shortcut must not opt in to observation.");
        var on = old with { ResumeObservationOnLogin = true };
        on.Save(profile);
        if (NextPreferences.Load(profile) != on)
            throw new InvalidOperationException("Observation opt-in was not saved.");

        bool Eligible(bool standard = true, bool legacy = false) => DesktopSession.DecideLogin(root, standard,
            legacy ? WorkerScope.Conflict : default, path => RememberedGrants.CanResumeAtLogin(
                path, NextPreferences.Load(profile).ResumeObservationOnLogin, OsFamily.Win11)).Start;
        if (Eligible() || Directory.Exists(root))
            throw new InvalidOperationException("A login probe must not create a profile.");

        var book = RuleBook.New();
        var app = new DefaultAppRule
        {
            Name = "测试关联", Mode = RuleMode.Monitor, Extensions = [".sample"], ProgId = "Demo.Editor",
            Protocols = ["mailto"], ProtocolProgId = "Demo.Mail", Action = RuleAction.LogOnly
        };
        var archive = new EditionWriter(root);
        string Save() => archive.Save(book with { Rules = [app] });
        var version = Save();
        var file = Path.Combine(root, "selection.json");
        void Select(string? id, bool paused = false, object? overlay = null, string? grants = null) =>
            File.WriteAllText(file, JsonSerializer.Serialize(new { Schema = 1, Version = id, Paused = paused,
                Overrides = overlay, Grants = grants }));
        Select(version);
        var initial = File.ReadAllText(file);
        if (!Eligible() || Eligible(standard: false) || Eligible(legacy: true) ||
            RememberedGrants.CanResume(root) || File.ReadAllText(file) != initial ||
            File.Exists(Path.Combine(root, "grant-epoch.json")))
            throw new InvalidOperationException("Read-only startup changed or granted permission.");
        using (File.Open(Path.Combine(root, "worker.lock"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            if (Eligible()) throw new InvalidOperationException("Observation must respect an existing worker.");

        void Refuse(string reason)
        {
            if (Eligible()) throw new InvalidOperationException("Unexpected login observation for " + reason);
        }
        Select(null);
        Refuse("stopped worker");
        Select("invalid");
        Refuse("invalid version");
        Select(version, grants: "invalid");
        Refuse("invalid grant");
        Select(version, paused: true);
        Refuse("indefinite pause");
        var later = DateTime.UtcNow.AddHours(1);
        Select(version, overlay: new { Global = later, Rules = new Dictionary<Guid, DateTime>() });
        Refuse("global pause");
        Select(version, overlay: new { Global = (DateTime?)null, Rules = new Dictionary<Guid, DateTime> { [app.Id] = later } });
        Refuse("only active rule paused");
        Select(version, overlay: new { Global = (DateTime?)null, Rules = new Dictionary<Guid, DateTime> { [Guid.NewGuid()] = later } });
        Refuse("unknown pause target");
        Select(version, overlay: new { Global = DateTime.UnixEpoch, Rules = new Dictionary<Guid, DateTime> { [app.Id] = DateTime.UnixEpoch } });
        if (!Eligible()) throw new InvalidOperationException("Expired pauses blocked read-only observation.");
        app.Enabled = false;
        Select(Save());
        Refuse("disabled rule");
        app.Enabled = true;
        app.Mode = RuleMode.Manual;
        Select(Save());
        Refuse("manual rule");
        app.Mode = RuleMode.Schedule;
        book.Settings!.MonitoringEnabled = false;
        Select(Save());
        Refuse("disabled monitoring");
        book.Settings!.MonitoringEnabled = true;
        Select(Save());
        if (!Eligible()) throw new InvalidOperationException("Scheduled observations must be resumable.");
        (on with { ResumeObservationOnLogin = false }).Save(profile);
        Refuse("observation opt-out");
        Console.WriteLine("Read-only login observation opt-in, legacy preferences, selection, pauses and invalid grant checks passed.");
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
        if (DesktopSession.DecideLogin(root, true, default, RememberedGrants.CanResume).Start || Directory.Exists(root))
            throw new InvalidOperationException("A clean login must not initialize a runtime profile.");
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "worker.lock");
        var conflict = WorkerScope.Conflict;
        if (DesktopSession.DecideLogin(root, false, default, _ => true) != default ||
            DesktopSession.DecideLogin(root, true, conflict, _ => true) != new DesktopSession.LoginDecision(false, conflict.BlockReason) ||
            DesktopSession.DecideLogin(root, true, conflict, _ => false) != default || File.Exists(path))
            throw new InvalidOperationException("Unexpected elevated, legacy or grant-free startup.");
        using (File.Open(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
        {
            if (DesktopSession.DecideLogin(root, true, default, _ => true) != default ||
                DesktopSession.DecideLogin(root, true, conflict, _ => true) != default)
                throw new InvalidOperationException("A slow worker already holds the lease.");
        }
        if (!DesktopSession.DecideLogin(root, true, default, _ => true).Start)
            throw new InvalidOperationException("Released worker lease should allow an eligible login.");
        Console.WriteLine("Login restore gating, existing worker, protocol failure, races and private lease checks passed.");
    }
}
