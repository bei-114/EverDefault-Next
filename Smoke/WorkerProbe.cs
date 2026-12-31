using System.Diagnostics;
using System.IO;
using System.Text.Json;
using EverDefault.Core.Model;
using EverDefault.Next.Desktop;

namespace EverDefault.Next.Smoke;

// Exercise the actual Windows transport with an isolated profile, an unguessable
// pipe name and a nonexistent test key. No production worker or live 2.x storage.
internal static class WorkerProbe
{
    private const string Folder = "runtime";
    private static string Pipe(Guid token) => "EverDefault.Next.Smoke." + token.ToString("N");

    public static void VerifyPackage(string executable)
    {
        if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
            Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted" ||
            Directory.Exists(WindowsEnvironment.Root))
            throw new InvalidOperationException("The package test requires a fresh hosted runner.");

        var full = Path.GetFullPath(executable);
        VerifyDesktop(full);
        using var process = Process.Start(new ProcessStartInfo(full, "--worker")
        {
            UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(full)!, CreateNoWindow = true
        }) ?? throw new InvalidOperationException("Worker did not launch.");
        try
        {
            var pipe = WindowsEnvironment.PipeName;
            WorkerStatus? ready = null;
            for (int i = 0; i < 15 && !process.HasExited && ready == null; i++)
            {
                try { ready = WorkerHost.SendAsync(pipe, new(WorkerAction.Status)).GetAwaiter().GetResult().Status; }
                catch (TimeoutException) { }
            }
            if (ready == null || ready.Version != null || ready.Checks != 0)
                throw new InvalidOperationException("Expected an idle worker.");
            var reply = WorkerHost.SendAsync(pipe, new(WorkerAction.Stop, ready.Revision)).GetAwaiter().GetResult();
            if (reply.Error != null || !process.WaitForExit(10_000) || process.ExitCode != 0)
                throw new InvalidOperationException("Worker shutdown failed.");
            Console.WriteLine("Self-contained worker started idle, answered status and exited cleanly.");
        }
        finally
        {
            if (!process.HasExited) { process.Kill(); process.WaitForExit(); }
        }
    }

    private static void VerifyDesktop(string executable)
    {
        // The packaged fallback must remain reachable on login when the user
        // has not opted in or this machine has no notification area.
        Process Launch(string args) => Process.Start(new ProcessStartInfo(executable, args)
        {
            UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(executable)!,
            WindowStyle = ProcessWindowStyle.Hidden
        }) ?? throw new InvalidOperationException("Desktop did not launch.");
        using var desktop = Launch("--login");
        try
        {
            if (!desktop.WaitForInputIdle(15_000)) throw new TimeoutException("Desktop was not ready.");
            using var duplicate = Launch("");
            try
            {
                if (!duplicate.WaitForExit(10_000) || duplicate.ExitCode != 0 || desktop.HasExited)
                    throw new InvalidOperationException("Second launch did not reuse the login instance.");
            }
            finally { if (!duplicate.HasExited) { duplicate.Kill(); duplicate.WaitForExit(); } }
            desktop.Refresh();
            if (!desktop.CloseMainWindow() || !desktop.WaitForExit(12_000) || desktop.ExitCode != 0)
                throw new InvalidOperationException("Could not close the login fallback window.");
            if (Directory.Exists(WindowsEnvironment.Root))
                throw new InvalidOperationException("Login unexpectedly initialized a worker profile.");
            Console.WriteLine("Packaged desktop login fallback, second launch and clean shutdown passed.");
        }
        finally { if (!desktop.HasExited) { desktop.Kill(); desktop.WaitForExit(); } }
    }

    // The test models an offline legacy instance. Only the generated test
    // paths below are observed, even on a workstation already running 2.x.
    // A file in the disposable profile stands in for the one writable value.
    // This also lets the parent verify the actual state after killing the child.
    private sealed class ProbeEnvironment(Guid token) : IRuntimeEnvironment, IValueStore
    {
        private readonly string _file = SampleFile(token);
        public IValueStore Values => this;
        public ProtectedValue Read(ValueTarget target) => new(true, "String", File.ReadAllText(_file));
        public bool TryReplace(ValueTarget target, ProtectedValue expected, ProtectedValue desired)
        {
            if (Read(target) != expected || !desired.Exists || target.Name != "Theme") return false;
            File.WriteAllText(_file, desired.Data);
            return true;
        }
        public bool LegacyRunning => false;
        public WorkerScope Scope => new(NextPreferences.Load(Directory.GetCurrentDirectory()).SplitDefaults);
        public OsFamily SystemVersion => OsFamily.Win11;
        public IChangeFeed Subscribe(Action<Guid> notify) => new WindowsEnvironment().Subscribe(notify);
        public Inspection Inspect(RuleBase rule, IReadOnlyList<BaselineRecord> baselines) =>
            rule is CustomRegistryRule { ValueName: "Theme" } setting
                ? new(true, File.ReadAllText(_file) == setting.ExpectedData, "已检查示例应用的配色偏好。")
                : RegistryInspector.Check(rule, baselines);
    }

    private static string SampleFile(Guid token) => $"theme-{token:N}.txt";

    public static void Host(Guid token)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(75));
        WorkerHost.RunAsync(Path.GetFullPath(Folder), Pipe(token), "用户进程",
            new ProbeEnvironment(token), limit.Token).GetAwaiter().GetResult();
    }

    public static (WorkerStatus Observed, ReviewReport Report) Verify(bool requireRemembered = false)
    {
        var root = Directory.CreateTempSubdirectory("ed-next-");
        var token = Guid.NewGuid();
        var engine = Path.Combine(root.FullName, Folder);
        var copy = root.CreateSubdirectory("input").FullName;
        try
        {
            var theme = Path.Combine(root.FullName, SampleFile(token));
            File.WriteAllText(theme, "light");
            object Sample(string name, string value, RuleMode mode) => new Dictionary<string, object>
            {
                ["$type"] = "EverDefault.Core.Model.CustomRegistryRule, EverDefault.Core",
                ["Id"] = Guid.NewGuid(), ["Name"] = name, ["Mode"] = (int)mode, ["IntervalSeconds"] = 5,
                ["ValueName"] = value, ["Action"] = (int)RuleAction.Restore, ["MatchType"] = (int)ValueMatchType.Exact,
                ["ExpectedKind"] = "String", ["ExpectedData"] = value == "Theme" ? "dark" : "demo",
                ["KeyPatterns"] = new[] { @"HKCU\Software\EverDefaultNextTests\" + token.ToString("N") }
            };
            var samples = new[] { Sample("编辑器配色", "Theme", RuleMode.Monitor),
                Sample("工具栏布局", "Layout", RuleMode.Schedule), Sample("字体大小", "FontSize", RuleMode.Manual) };
            File.WriteAllText(Path.Combine(copy, "rules.json"), JsonSerializer.Serialize(samples));
            File.WriteAllText(Path.Combine(copy, "settings.json"), JsonSerializer.Serialize(new AppSettings()));
            File.WriteAllText(Path.Combine(copy, "baselines.json"), "[]");
            var archive = new HandoverStore(engine);
            var version = archive.Capture(copy);
            var report = Preview.Analyze(archive.Load(version));

            WorkerStatus Call(WorkerAction action = WorkerAction.Status, Guid revision = default,
                string? selected = null, Guid id = default) => Send(new(action, revision, selected, RuleId: id));

            WorkerStatus Send(WorkerRequest request)
            {
                var result = WorkerHost.SendAsync(Pipe(token), request).GetAwaiter().GetResult();
                return result.Error == null && result.Status != null
                    ? result.Status : throw new InvalidOperationException(result.Error);
            }

            Process Start()
            {
                var exe = Environment.ProcessPath ?? throw new InvalidOperationException();
                var start = new ProcessStartInfo(exe)
                {
                    UseShellExecute = false, WorkingDirectory = root.FullName, CreateNoWindow = true
                };
                if (Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                    start.ArgumentList.Add(typeof(WorkerProbe).Assembly.Location);
                start.ArgumentList.Add("--probe-worker");
                start.ArgumentList.Add(token.ToString());
                return Process.Start(start) ?? throw new InvalidOperationException("Cannot launch worker.");
            }

            WorkerStatus WaitFor(Process process, Func<WorkerStatus, bool> done)
            {
                var elapsed = Stopwatch.StartNew();
                while (elapsed.Elapsed < TimeSpan.FromSeconds(12))
                {
                    if (process.HasExited) throw new InvalidOperationException($"Worker exited {process.ExitCode}.");
                    try
                    {
                        var status = Call();
                        if (done(status)) return status;
                    }
                    catch (Exception ex) when (ex is IOException or TimeoutException or OperationCanceledException) { }
                    Thread.Sleep(100);
                }
                throw new TimeoutException("Worker did not reach the requested state.");
            }

            WorkerStatus observed;
            using (var writer = Start())
            {
                try
                {
                    RuleLaunch.Execute(null, version, WorkerAction.Check, Guid.Empty,
                        () => WaitFor(writer, s => s.Version == null), Send);
                    observed = WaitFor(writer, s => s.Recent.Select(e => e.RuleId).Distinct().Count() == 3);
                    if (observed.Recent.Any(row => !row.Success || row.Matches != false))
                        throw new InvalidOperationException("Incorrect comparison of a missing test target.");
                    if (File.ReadAllText(theme) != "light") throw new InvalidOperationException("Unexpected write.");
                    observed = RuleLaunch.Execute(observed, version, WorkerAction.Protect, report.Rows[0].Id,
                        () => throw new InvalidOperationException("Started a duplicate worker."), Send);
                    if (File.ReadAllText(theme) != "dark" || observed.Protection is not { Pending: 1, Armed.Length: 1 })
                        throw new InvalidOperationException("Protection was not applied.");
                    var single = Call(WorkerAction.PauseRule, observed.Revision, version, report.Rows[1].Id);
                    if (single.RulePauses?.Count != 1 || single.Protection?.Armed.Length != 0)
                        throw new InvalidOperationException("Single pause did not revoke grants.");
                    var paused = Call(WorkerAction.PauseHour, single.Revision);
                    if (!paused.Paused || paused.PauseUntilUtc == null) throw new InvalidOperationException("Pause not confirmed.");
                }
                finally
                {
                    // Abrupt exit of this probe's private child, not a normal stop.
                    if (!writer.HasExited) writer.Kill();
                    writer.WaitForExit();
                }
            }

            using (var reader = Start())
            {
                try
                {
                    var restored = WaitFor(reader, s => s.Version == version && s.Paused && s.Checks >= observed.Checks);
                    if (restored.PauseUntilUtc == null || restored.RulePauses?.Count != 1)
                        throw new InvalidOperationException("Pause deadlines lost on restart.");
                    var global = Call(WorkerAction.Resume, restored.Revision);
                    var active = Call(WorkerAction.ResumeRule, global.Revision, version, report.Rows[1].Id);
                    if (active.RulePauses?.Count != 0) throw new InvalidOperationException("Rule pause not cleared.");
                    if (active.Paused) throw new InvalidOperationException("Resume not confirmed.");
                    if (active.Protection is not { Pending: 1, Armed.Length: 0 })
                        throw new InvalidOperationException("The grant must not survive a restart.");
                    var undone = Call(WorkerAction.Undo, active.Revision, version);
                    if (undone.Protection?.Pending != 0 || File.ReadAllText(theme) != "light")
                        throw new InvalidOperationException("Undo did not restore the original preference.");
                    var legacy = Call(WorkerAction.ReturnToLegacy, undone.Revision);
                    if (legacy.Version != null || legacy.Watchers != 0) throw new InvalidOperationException("Handoff failed.");
                    var quick = RuleLaunch.Execute(null, version, WorkerAction.Protect, report.Rows[0].Id, () => Call(), Send);
                    if (File.ReadAllText(theme) != "dark" || quick.Protection?.Armed.Length != 1)
                        throw new InvalidOperationException("Direct activation and repair failed.");
                    var clean = Call(WorkerAction.Undo, quick.Revision, version);
                    if (File.ReadAllText(theme) != "light" || clean.Protection?.Pending != 0)
                        throw new InvalidOperationException("New launch path lost undo.");
                    Call(WorkerAction.Stop, clean.Revision);
                    if (!reader.WaitForExit(8000) || reader.ExitCode != 0)
                        throw new InvalidOperationException("Worker did not stop.");
                }
                finally
                {
                    if (!reader.HasExited) { reader.Kill(); reader.WaitForExit(); }
                }
            }

            if (requireRemembered || Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true")
            {
                var id = report.Rows[0].Id;
                using (var first = Start())
                {
                    try
                    {
                        var grant = RuleLaunch.Execute(null, version, WorkerAction.ProtectRemembered, id,
                            () => WaitFor(first, s => s.Version == null), Send);
                        if (grant.Protection?.Remembered.Single() != id || File.ReadAllText(theme) != "dark")
                            throw new InvalidOperationException("Opt-in failed.");
                    }
                    finally
                    {
                        if (!first.HasExited) first.Kill();
                        first.WaitForExit();
                    }
                }
                File.WriteAllText(theme, "light");
                bool ShouldStart() => DesktopSession.NeedsLoginWorkerAsync(true, true,
                    () => WorkerHost.SendAsync(Pipe(token), new(WorkerAction.Status)),
                    () => Task.FromResult(DesktopSession.DecideLogin(engine, true, default, RememberedGrants.CanResume).Start),
                    () => true).GetAwaiter().GetResult();
                if (!ShouldStart()) throw new InvalidOperationException("Login did not request a worker.");
                using var next = Start();
                try
                {
                    var restored = WaitFor(next, s => s.Version == version);
                    if (restored.Protection?.Armed.Single() != id || restored.Protection.Remembered.Single() != id ||
                        File.ReadAllText(theme) != "dark" || ShouldStart())
                        throw new InvalidOperationException("Cold startup did not restore exactly one grant.");
                    var forgotten = Call(WorkerAction.ForgetRule, restored.Revision, version, id);
                    if (forgotten.Protection is not { Remembered.Length: 0, Armed.Length: 0 } ||
                        RememberedGrants.CanResume(engine)) throw new InvalidOperationException("Forget failed.");
                    var undone = Call(WorkerAction.Undo, forgotten.Revision, version);
                    if (File.ReadAllText(theme) != "light") throw new InvalidOperationException("Undo failed.");
                    Call(WorkerAction.Stop, undone.Revision);
                    if (!next.WaitForExit(8000) || next.ExitCode != 0 || ShouldStart())
                        throw new InvalidOperationException("Unexpected login after stop.");
                }
                finally { if (!next.HasExited) { next.Kill(); next.WaitForExit(); } }
                Console.WriteLine("Remembered grant cold process restart, login decision, repair, forget and undo passed.");
            }

            var preference = new NextPreferences { SplitDefaults = true };
            preference.Save(root.FullName);
            var mixed = RuleBook.Put(archive.Load(version), new DefaultAppRule
            {
                Name = "Excluded", Mode = RuleMode.Monitor, Extensions = [".sample"], ProgId = "Demo.Excluded"
            });
            var mixedId = new EditionWriter(engine).Save(mixed, version);
            using (var split = Start())
            {
                try
                {
                    RuleLaunch.Execute(null, mixedId, WorkerAction.Check, Guid.Empty,
                        () => WaitFor(split, s => s.Version == null), Send);
                    var state = WaitFor(split, s => s.Recent.Select(r => r.RuleId).Distinct().Count() >= 3);
                    if (!state.SplitDefaults || state.ExcludedDefaults != 1 || state.Monitored != 1 ||
                        state.ObservationId == Guid.Empty || state.Recent.Any(r => r.RuleName == "Excluded"))
                        throw new InvalidOperationException("Worker did not partition the mixed library.");
                    var granted = RuleLaunch.Execute(state, mixedId, WorkerAction.Protect, report.Rows[0].Id,
                        () => throw new InvalidOperationException(), Send);
                    if (granted.Protection?.Armed.Length != 1 || File.ReadAllText(theme) != "dark")
                        throw new InvalidOperationException("Split preference grant failed.");
                    (preference with { SplitDefaults = false }).Save(root.FullName);
                    var stopped = WaitFor(split, s => s.Version == null);
                    if (stopped.Protection is not { Armed.Length: 0, Pending: 1 } || stopped.Watchers != 0)
                        throw new InvalidOperationException("Changed scope retained write access.");
                    var undone = Call(WorkerAction.Undo, stopped.Revision, mixedId);
                    if (File.ReadAllText(theme) != "light") throw new InvalidOperationException("Split undo failed.");
                    Call(WorkerAction.Stop, undone.Revision);
                    if (!split.WaitForExit(8000) || split.ExitCode != 0) throw new InvalidOperationException("Split exit failed.");
                }
                finally { if (!split.HasExited) { split.Kill(); split.WaitForExit(); } }
            }
            Console.WriteLine("Split worker IPC, mixed library, preference grant, scope change and undo passed.");

            using (var editing = Start())
            {
                try
                {
                    var live = RuleLaunch.Execute(null, version, WorkerAction.Protect, report.Rows[0].Id,
                        () => WaitFor(editing, s => s.Version == null), Send);
                    var writer = new EditionWriter(engine);
                    var reduced = RuleBook.Remove(archive.Load(version), report.Rows[0].Id);
                    var first = writer.Save(reduced, version);
                    var result = RuleWorkspace.Apply(live, version, first, reduced, Send);
                    if (result.Monitored != 0 || result.Scheduled + result.Manual != 2 ||
                        result.Protection is not { Armed.Length: 0, Pending: 1 })
                        throw new InvalidOperationException("Edit did not retire the protected monitor safely.");
                    var undone = Call(WorkerAction.Undo, result.Revision, version);
                    if (File.ReadAllText(theme) != "light") throw new InvalidOperationException("Edit lost undo.");
                    var disabled = reduced;
                    foreach (var rule in reduced.Rules) disabled = RuleBook.SetEnabled(disabled, rule.Id, false);
                    var last = writer.Save(disabled, first);
                    var idle = RuleWorkspace.Apply(undone, first, last, disabled, Send);
                    if (idle.Version != null || idle.Watchers != 0 || idle.ScopeBlocked)
                        throw new InvalidOperationException("Final disable did not stop observation.");
                    Call(WorkerAction.Stop, idle.Revision);
                    if (!editing.WaitForExit(8000) || editing.ExitCode != 0) throw new InvalidOperationException("Edit exit failed.");
                }
                finally { if (!editing.HasExited) { editing.Kill(); editing.WaitForExit(); } }
            }
            Console.WriteLine("Live edit IPC, disarm, preserved undo and last disable passed.");

            var output = Path.Combine(root.FullName, "export");
            archive.Export(version, output);
            foreach (var path in Directory.GetFiles(copy))
                if (!File.ReadAllBytes(path).SequenceEqual(File.ReadAllBytes(Path.Combine(output, Path.GetFileName(path)))))
                    throw new InvalidDataException("Changed original bytes.");
            Console.WriteLine("Worker IPC, checks, abrupt exit, recovery, handoff, stop and file comparison passed.");
            Console.WriteLine("Protection IPC and undo after restart passed on an isolated preference.");
            Console.WriteLine("Quick launch, read-only checks, protection and undo passed.");
            return (observed, report);
        }
        finally { root.Delete(recursive: true); }
    }
}
