using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text.Json;
using EverDefault.Core.Model;
using EverDefault.Next.Desktop;
using WinRegistry = Microsoft.Win32.Registry;

namespace EverDefault.Next.Smoke;

// Production paths, production pipes. Run on a separate, empty, disposable VM only.
// The old worker registers watchers but its execution gate stays OFF throughout.
// No 2.x mutation/run commands, installation, startup changes or real associations.
internal static class CoexistenceProbe
{
    private static void Require(bool condition, string reason)
    {
        if (!condition) throw new InvalidOperationException(reason);
    }

    public static void Run(string next, string legacy)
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
        string Export(string name, bool overlap)
        {
            var data = RuleBook.New() with { Rules = overlap ? book.Rules : groups };
            data.Settings!.CheckForUpdates = data.Settings.MonitoringEnabled = false;
            string path = Path.Combine(staging.FullName, name);
            archive.Export(writer.Save(data), path);
            return path;
        }
        string source = Export("defaults", false);
        string mixed = Export("mixed", true);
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
            using var worker = Launch(next, "--worker");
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
                WithLegacy(legacy, groups, false, () =>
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
                WithLegacy(legacy, groups, false, () =>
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

                // Simulate a conflicting library only after the owner has exited.
                File.Copy(Path.Combine(mixed, "rules.json"), Path.Combine(folder, "rules.json"), overwrite: true);
                WithLegacy(legacy, groups, true, () =>
                {
                    var stopped = Wait(s => s.ScopeBlocked, "overlap");
                    Require(stopped is { Version: null, Watchers: 0, Notice: not null, Protection.Armed.Length: 0 },
                        "Mixed 2.x scope did not stop Next.");
                    VerifyFiles(mixed);
                });
                Call(new(WorkerAction.Stop, Read().Revision));
                Require(worker.WaitForExit(10000) && worker.ExitCode == 0, "Next shutdown failed.");
                VerifyFiles(mixed);
                Console.WriteLine("Coexist: overlap stopped Next. Both profiles verified, workers exited cleanly.");
            }
            finally { TerminateIfRunning(worker); }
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

    private static Process Launch(string path, string args, bool input = false) =>
        Process.Start(new ProcessStartInfo(Path.GetFullPath(path), args)
        {
            WorkingDirectory = Path.GetDirectoryName(Path.GetFullPath(path))!,
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = input
        }) ?? throw new InvalidOperationException("Worker launch failed.");

    private static void TerminateIfRunning(Process child)
    {
        if (child.HasExited) return;
        child.Kill();
        child.WaitForExit(5000);
    }

    private static void WithLegacy(string executable, DefaultAppRule[] groups, bool overlap, Action exercise)
    {
        // --parent is the 2.x console worker's normal lifetime contract. Give it a
        // dedicated parent so it can shut down gracefully while Next stays alive.
        using var parent = Launch(Path.Combine(AppContext.BaseDirectory, "Next.Smoke.exe"), "--hold-parent", true);
        using var child = Launch(executable, "--console --parent " + parent.Id);
        try
        {
            var status = QueryLegacy("getStatus").GetAwaiter().GetResult();
            VerifyStatus(status, overlap);
            var catalog = QueryLegacy("getRules").GetAwaiter().GetResult();
            var rows = catalog.GetProperty("Rules").EnumerateArray().ToDictionary(r => r.GetProperty("Id").GetGuid());
            Require(rows.Count == (overlap ? 7 : 6) && catalog.GetProperty("Conflicts").GetArrayLength() == 0 &&
                rows.Values.All(r => r.GetProperty("Enabled").GetBoolean() && r.GetProperty("Action").GetInt32() == 0),
                "2.x did not load the expected log-only library.");
            foreach (var group in groups)
            {
                var row = rows[group.Id];
                Require(row.GetProperty("Extensions").EnumerateArray().Select(x => x.GetString()).SequenceEqual(group.Extensions) &&
                    row.GetProperty("Protocols").EnumerateArray().Select(x => x.GetString()).SequenceEqual(group.Protocols),
                    "2.x association list mismatch.");
            }
            Console.WriteLine($"Coexist: 2.1.0 loaded 6 groups (35 extensions + 3 protocols), {rows.Count} total rules, " +
                $"{status.GetProperty("ActiveWatchers")} registrations, execution disabled.");
            exercise();
            var after = QueryLegacy("getStatus").GetAwaiter().GetResult();
            VerifyStatus(after, overlap);
            Require(!child.HasExited && status.GetProperty("StartedUtc").GetString() == after.GetProperty("StartedUtc").GetString() &&
                status.GetProperty("RulesRevision").GetInt32() == after.GetProperty("RulesRevision").GetInt32(),
                "Unexpected legacy restart or reload.");
            parent.StandardInput.Close();
            Require(parent.WaitForExit(5000) && child.WaitForExit(12000) && child.ExitCode == 0,
                "Legacy did not stop with its parent.");
        }
        finally
        {
            TerminateIfRunning(parent);
            TerminateIfRunning(child);
        }
    }

    private static void VerifyStatus(JsonElement state, bool overlap)
    {
        Require(state.GetProperty("Running").GetBoolean() && !state.GetProperty("MonitoringEnabled").GetBoolean() &&
            state.GetProperty("HostMode").GetInt32() == 0 && state.GetProperty("RuleCount").GetInt32() == (overlap ? 7 : 6) &&
            state.GetProperty("ActiveWatchers").GetInt32() > 0 && state.GetProperty("BlockedCount").GetInt32() == 0 &&
            state.GetProperty("FailedCount").GetInt32() == 0, "Unexpected 2.x console state.");
    }

    // Read-only subset of the v1 IPC framing. Deserialize as JSON data only.
    private static async Task<JsonElement> QueryLegacy(string command)
    {
        Require(command is "getStatus" or "getRules", "Unexpected legacy command.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = timeout.Token;
        using var pipe = new NamedPipeClientStream(".", "EverDefault.Service.v1", PipeDirection.InOut,
            PipeOptions.Asynchronous, System.Security.Principal.TokenImpersonationLevel.Identification);
        await pipe.ConnectAsync(15000, token);
        var request = JsonSerializer.SerializeToUtf8Bytes(new { Command = command });
        await pipe.WriteAsync(BitConverter.GetBytes(request.Length), token);
        await pipe.WriteAsync(request, token);
        await pipe.FlushAsync(token);
        byte[] header = new byte[4];
        await pipe.ReadExactlyAsync(header, token);
        int size = BitConverter.ToInt32(header);
        Require(size is > 0 and <= 1024 * 1024, "Invalid legacy reply.");
        byte[] body = new byte[size];
        await pipe.ReadExactlyAsync(body, token);
        var reply = JsonSerializer.Deserialize<JsonElement>(body);
        Require(reply.GetProperty("Success").GetBoolean(), "2.x rejected " + command);
        return JsonSerializer.Deserialize<JsonElement>(reply.GetProperty("Payload").GetString()!);
    }
}
