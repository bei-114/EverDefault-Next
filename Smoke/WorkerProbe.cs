using System.Diagnostics;
using System.IO;
using System.Text.Json;
using EverDefault.Core.Model;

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

    // The test models an offline legacy instance. Only the generated test
    // paths below are observed, even on a workstation already running 2.x.
    private sealed class ProbeEnvironment : IRuntimeEnvironment
    {
        public bool LegacyRunning => false;
        public OsFamily SystemVersion => OsFamily.Win11;
        public IChangeFeed Subscribe(Action<Guid> notify) => new WindowsEnvironment().Subscribe(notify);
        public Inspection Inspect(RuleBase rule, IReadOnlyList<BaselineRecord> baselines) =>
            RegistryInspector.Check(rule, baselines);
    }

    public static void Host(Guid token)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(75));
        WorkerHost.RunAsync(Path.GetFullPath(Folder), Pipe(token), "用户进程",
            new ProbeEnvironment(), limit.Token).GetAwaiter().GetResult();
    }

    public static WorkerStatus Verify()
    {
        var root = Directory.CreateTempSubdirectory("ed-next-");
        var token = Guid.NewGuid();
        var engine = Path.Combine(root.FullName, Folder);
        var copy = root.CreateSubdirectory("input").FullName;
        try
        {
            object Sample(string name, RuleMode mode) => new Dictionary<string, object>
            {
                ["$type"] = "EverDefault.Core.Model.CustomRegistryRule, EverDefault.Core",
                ["Id"] = Guid.NewGuid(), ["Name"] = name, ["Mode"] = (int)mode, ["IntervalSeconds"] = 5,
                ["ValueName"] = name, ["Action"] = (int)RuleAction.LogOnly, ["MatchType"] = (int)ValueMatchType.Exact,
                ["ExpectedKind"] = "String", ["ExpectedData"] = "demo",
                ["KeyPatterns"] = new[] { @"HKCU\Software\EverDefault.Next.Test." + token.ToString("N") }
            };
            var samples = new[] { Sample("编辑器配色", RuleMode.Monitor), Sample("工具栏布局", RuleMode.Schedule),
                Sample("字体大小", RuleMode.Manual) };
            File.WriteAllText(Path.Combine(copy, "rules.json"), JsonSerializer.Serialize(samples));
            File.WriteAllText(Path.Combine(copy, "settings.json"), JsonSerializer.Serialize(new AppSettings()));
            File.WriteAllText(Path.Combine(copy, "baselines.json"), "[]");
            var archive = new HandoverStore(engine);
            var version = archive.Capture(copy);

            WorkerStatus Call(WorkerAction action = WorkerAction.Status, Guid revision = default, string? selected = null)
            {
                var result = WorkerHost.SendAsync(Pipe(token), new(action, revision, selected)).GetAwaiter().GetResult();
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
                    var initial = WaitFor(writer, s => s.Version == null);
                    Call(WorkerAction.Activate, initial.Revision, version);
                    var first = WaitFor(writer, s => s.Checks > 0);
                    Call(WorkerAction.Check, first.Revision);
                    observed = WaitFor(writer, s => s.Recent.Select(e => e.RuleId).Distinct().Count() == 3);
                    if (observed.Recent.Any(row => !row.Success || row.Matches != false))
                        throw new InvalidOperationException("Incorrect comparison of a missing test target.");
                    var paused = Call(WorkerAction.Pause, observed.Revision);
                    if (!paused.Paused) throw new InvalidOperationException("Pause not confirmed.");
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
                    var active = Call(WorkerAction.Resume, restored.Revision);
                    if (active.Paused) throw new InvalidOperationException("Resume not confirmed.");
                    var legacy = Call(WorkerAction.ReturnToLegacy, active.Revision);
                    if (legacy.Version != null || legacy.Watchers != 0) throw new InvalidOperationException("Handoff failed.");
                    Call(WorkerAction.Stop, legacy.Revision);
                    if (!reader.WaitForExit(8000) || reader.ExitCode != 0)
                        throw new InvalidOperationException("Worker did not stop.");
                }
                finally
                {
                    if (!reader.HasExited) { reader.Kill(); reader.WaitForExit(); }
                }
            }

            var output = Path.Combine(root.FullName, "export");
            archive.Export(version, output);
            foreach (var path in Directory.GetFiles(copy))
                if (!File.ReadAllBytes(path).SequenceEqual(File.ReadAllBytes(Path.Combine(output, Path.GetFileName(path)))))
                    throw new InvalidDataException("Changed original bytes.");
            Console.WriteLine("Worker IPC, checks, abrupt exit, recovery, handoff, stop and file comparison passed.");
            return observed;
        }
        finally { root.Delete(recursive: true); }
    }
}
