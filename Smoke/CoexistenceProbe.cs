using System.Diagnostics;
using System.IO;
using EverDefault.Core.Model;
using EverDefault.Next.Desktop;
using WinRegistry = Microsoft.Win32.Registry;

namespace EverDefault.Next.Smoke;

// Production paths, production pipes. Run on a separate, empty, disposable VM only.
// Stock 2.x never executes default-app rules. Only disposable preferences are restored.
internal static class CoexistenceProbe
{
    private static void Require(bool condition, string reason)
    {
        if (!condition) throw new InvalidOperationException(reason);
    }

    public static void Run(string next, string legacy, string sandbox)
    {
        Require(OperatingSystem.IsWindows() &&
            Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true" &&
            Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") == "github-hosted" &&
            Environment.GetEnvironmentVariable("EVERDEFAULT_RUNNER") == "github-hosted",
            "Coexistence requires a disposable GitHub-hosted Windows runner.");
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "EverDefault");
        var root = WindowsEnvironment.Root;
        Require(Path.IsPathFullyQualified(root) && Path.IsPathFullyQualified(folder) &&
            !Path.Exists(folder) && !Path.Exists(Path.GetDirectoryName(root)) &&
            !new WindowsEnvironment().LegacyRunning && Process.GetProcessesByName("EverDefault.Next").Length == 0,
            "Expected two unused profiles and no running workers.");
        Require(Path.GetFileName(next) == "EverDefault.Next.exe" &&
            Path.GetFileName(legacy) == "EverDefault.Service.exe" &&
            Path.GetFileName(sandbox) == "EverDefault.Service.exe" &&
            !Path.GetFullPath(sandbox).Equals(Path.GetFullPath(legacy), StringComparison.OrdinalIgnoreCase) &&
            FileVersionInfo.GetVersionInfo(legacy).FileVersion == "2.1.0.0", "Unexpected worker build.");

        string token = "edn" + Guid.NewGuid().ToString("N")[..8];
        var groups = Enumerable.Range(0, 6).Select(i =>
        {
            string handler = "Fixture.App" + i;
            var extensions = Enumerable.Range(0, i == 5 ? 5 : 6).Select(j => "." + token + i + j).ToList();
            return new DefaultAppRule
            {
                Name = "Demo " + i, Extensions = extensions, ProgId = handler,
                ProgIdMap = new() { [extensions[0]] = handler },
                Protocols = i < 3 ? [token + i] : [], ProtocolProgId = handler,
                Action = RuleAction.LogOnly, Mode = RuleMode.Monitor,
                ManageFileAssociation = false, ManageOpenWith = false
            };
        }).ToArray();
        string subKey = @"Software\" + token;
        var preference = new CustomRegistryRule
        {
            Name = "Test theme", KeyPatterns = [@"HKCU\" + subKey], ValueName = "Theme",
            Mode = RuleMode.Monitor, Action = RuleAction.LogOnly, OnMismatch = RuleAction.LogOnly,
            MatchType = ValueMatchType.Exact, ExpectedKind = "String", ExpectedData = "light"
        };
        var book = RuleBook.New() with { Rules = [.. groups, preference] };
        book.Settings!.CheckForUpdates = false;
        var writer = new EditionWriter(root);
        var version = writer.Save(book);
        var archive = new HandoverStore(root);
        var staging = Directory.CreateTempSubdirectory("pair-");
        using var fixture = new RestoreFixture();
        fixture.Prepare(groups);
        string Export(string name, IReadOnlyList<RuleBase> rules, bool active = false)
        {
            var data = RuleBook.New() with { Rules = rules };
            data.Settings!.CheckForUpdates = false;
            data.Settings.MonitoringEnabled = active;
            string path = Path.Combine(staging.FullName, name);
            archive.Export(writer.Save(data), path);
            return path;
        }
        string source = Export("defaults", groups);
        string mixed = Export("mixed", book.Rules);
        string ordinary = Export("ordinary", fixture.Preferences, active: true);
        Directory.CreateDirectory(folder);
        string[] files = ["settings.json", "rules.json", "baselines.json"];
        foreach (var file in files) File.Copy(Path.Combine(source, file), Path.Combine(folder, file));
        void VerifyFiles(string original)
        {
            foreach (var file in files)
                Require(File.ReadAllBytes(Path.Combine(original, file)).SequenceEqual(
                    File.ReadAllBytes(Path.Combine(folder, file))), "2.x input changed: " + file);
            Require(archive.Load(version).Rules.Count == 7, "Next edition integrity failure.");
        }

        using (var before = WinRegistry.CurrentUser.OpenSubKey(subKey))
            Require(before == null, "Unexpected preference key.");
        try
        {
            using var key = WinRegistry.CurrentUser.CreateSubKey(subKey);
            key.SetValue("Theme", "light");
            using var worker = LegacyWorker.Launch(next, "--worker");
            try
            {
                WorkerStatus Read() => Call(new(WorkerAction.Status));
                WorkerStatus Wait(Func<WorkerStatus, bool> predicate, string label)
                {
                    var time = Stopwatch.StartNew();
                    do
                    {
                        Require(!worker.HasExited, "Next exited during " + label);
                        try
                        {
                            var result = Read();
                            if (predicate(result)) return result;
                            if (result.ScopeBlocked && result.Notice != null && label != "startup")
                                throw new InvalidOperationException(label + ": " + result.Notice);
                        }
                        catch (TimeoutException) when (label == "startup") { }
                        Thread.Sleep(100);
                    } while (time.Elapsed < TimeSpan.FromSeconds(15));
                    throw new TimeoutException(label);
                }
                void VerifySplit(WorkerStatus state)
                {
                    Require(state.Version == version && state.SplitDefaults && state.ExcludedDefaults == 6 &&
                        state is { Monitored: 1, Watchers: 1, Fallback: 0, ScopeBlocked: false } &&
                        state.Protection is { Armed.Length: 0 } && state.Recent.Count > 0 &&
                        state.Recent.All(x => x.RuleId == preference.Id && x.Success && !x.Repaired),
                        "Next did not exclusively observe the temporary preference.");
                }
                void Change(string value)
                {
                    var prior = Read();
                    key.SetValue("Theme", value);
                    var state = Wait(s => s.Checks > prior.Checks && s.Recent.FirstOrDefault()?.Matches == (value == "light"),
                        "native preference change to " + value);
                    VerifySplit(state);
                    Require((string?)key.GetValue("Theme") == value && state.ObservationId == prior.ObservationId,
                        "Preference was rewritten or observation restarted.");
                }

                var idle = Wait(s => s.Version == null, "startup");
                LegacyWorker.Exercise(legacy, groups, () =>
                {
                    var denied = Send(new(WorkerAction.Activate, idle.Revision, version));
                    Require(denied.Error != null && denied.Status is { Version: null, Watchers: 0, Checks: 0 },
                        "Unexpected activation without split opt-in.");
                    new NextPreferences { SplitDefaults = true }.Save();
                    Call(new(WorkerAction.Activate, Read().Revision, version));
                    VerifySplit(Wait(s => s.Recent.FirstOrDefault()?.Matches == true, "initial observation"));
                    Change("dark");
                    Change("light");
                    var first = Read();
                    Require(first.AlertSequence == 1, "Expected one difference alert.");
                    Call(new(WorkerAction.Check, first.Revision, version));
                    VerifySplit(Wait(s => s.Checks > first.Checks, "manual recheck"));
                    VerifyFiles(source);
                });
                VerifyFiles(source);
                Change("dark");
                LegacyWorker.Exercise(legacy, groups, () =>
                {
                    Change("light");
                    Change("dark");
                    Change("light");
                    var state = Read();
                    Require(state.AlertSequence == 3, "Missed or duplicate alert.");
                    Console.WriteLine($"Coexist: 6 ignored by Next; 1 native preference watcher; " +
                        $"6 transitions, {state.AlertSequence} alerts, no repairs. Restart and manual check passed.");
                });
                VerifyFiles(source);

                // Same six default groups on disk. Only the fixture host maps their
                // 38 targets to ordinary, volatile application preferences.
                var session = Read().ObservationId;
                LegacyWorker.Exercise(sandbox, groups, () =>
                {
                    fixture.Round(1, () => Change("dark"));
                    fixture.Round(2, () => Change("light"));
                    var state = Read();
                    VerifySplit(state);
                    Require(state.ObservationId == session && state.AlertSequence == 4,
                        "Next lost its session or reacted to someone else's preference.");
                    VerifyFiles(source);
                    Console.WriteLine("Restore: Next stayed active, 6 groups excluded, 1 additional difference alert.");
                }, sandbox: true, repairs: 76);

                // Simulate a conflicting library only after the owner has exited.
                File.Copy(Path.Combine(mixed, "rules.json"), Path.Combine(folder, "rules.json"), overwrite: true);
                LegacyWorker.Exercise(legacy, book.Rules, () =>
                {
                    var stopped = Wait(s => s.ScopeBlocked, "overlap");
                    Require(stopped is { Version: null, Watchers: 0, Notice: not null, Protection.Armed.Length: 0 },
                        "Mixed 2.x scope did not stop Next.");
                    VerifyFiles(mixed);
                });
                VerifyFiles(mixed);
                // Independent control: stock 2.x receives only ordinary preferences,
                // with its execution switch on. A shared preference scope must block Next.
                Call(new(WorkerAction.Activate, Read().Revision, version));
                VerifySplit(Wait(s => s.Recent.Count > 0, "re-arm"));
                foreach (var file in files) File.Copy(Path.Combine(ordinary, file), Path.Combine(folder, file), true);
                LegacyWorker.Exercise(legacy, fixture.Preferences, () =>
                {
                    fixture.Round(1, () =>
                    {
                        var stopped = Wait(s => s.ScopeBlocked, "ordinary overlap");
                        Require(stopped is { Version: null, Watchers: 0, Protection.Armed.Length: 0 },
                            "Next did not yield to stock preference protection.");
                    });
                    VerifyFiles(ordinary);
                    Console.WriteLine("Restore: stock 2.1.0 restored ordinary preferences, Next released ownership.");
                }, repairs: 38);
                Call(new(WorkerAction.Stop, Read().Revision));
                Require(worker.WaitForExit(10000) && worker.ExitCode == 0, "Next shutdown failed.");
                VerifyFiles(ordinary);
                Console.WriteLine("Coexist: overlap stopped Next. Both profiles verified, workers exited cleanly.");
            }
            finally { LegacyWorker.TerminateIfRunning(worker); }
        }
        finally { WinRegistry.CurrentUser.DeleteSubKey(subKey, throwOnMissingSubKey: false); }
    }

    private static WorkerReply Send(WorkerRequest request) =>
        WorkerHost.SendAsync(WindowsEnvironment.PipeName, request).GetAwaiter().GetResult();

    private static WorkerStatus Call(WorkerRequest request)
    {
        var result = Send(request);
        return result.Error == null && result.Status != null ? result.Status :
            throw new InvalidOperationException(request.Action + ": " + result.Error);
    }

}
