using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text.Json;
using EverDefault.Core.Model;
using Microsoft.Win32;
using WinRegistry = Microsoft.Win32.Registry;

namespace EverDefault.Next.Tests;

[SupportedOSPlatform("windows")]
public sealed class ActiveProtectionWindowsTests
{
    private static bool HostedCi => OperatingSystem.IsWindows() &&
        Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true" &&
        Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") == "github-hosted" &&
        Environment.GetEnvironmentVariable("CI") == "true";

    private sealed class WindowsCiFactAttribute : FactAttribute
    {
        public WindowsCiFactAttribute()
        {
            if (!HostedCi)
                Skip = "仅在 Windows GitHub 托管运行器中使用随机生成的应用偏好测试键。";
        }
    }

    [WindowsCiFact]
    public void HostedCatalogDiscoveryUsesOnlyReadOnlyWindowsApis()
    {
        var catalog = DefaultCatalog.ReadCurrent();
        var expected = DefaultCatalog.Scan(_ => (null, null)).Missing;
        Assert.Equal(expected, catalog.Items.Count + catalog.Missing + catalog.Unavailable);
        Assert.True(catalog.Unavailable < expected, "No formats could be queried on this runner.");
        Assert.All(DefaultCatalog.CreateRules(catalog.Items), rule => Assert.Equal(RuleAction.LogOnly, rule.Action));
        var explorer = ExplorerCatalog.ReadCurrent();
        Assert.True(explorer.UnavailableRoots < 6, "No Explorer roots could be queried.");
        Assert.All(explorer.Items, item => Assert.Equal(RuleAction.LogOnly, item.ToRule().Action));
    }

    // 归档、订阅、读值、写入和撤销均使用真实实现。仅隔离测试进程的宿主环境。
    private sealed class HostedEnvironment : IRuntimeEnvironment
    {
        private readonly WindowsEnvironment _windows = new();
        private int _signals;
        public int Signals => Volatile.Read(ref _signals);
        public bool LegacyRunning => false;
        public OsFamily SystemVersion => _windows.SystemVersion;
        public IValueStore Values { get; } = new WindowsValueStore();

        public IChangeFeed Subscribe(Action<Guid> notify) => _windows.Subscribe(id =>
        {
            notify(id);
            Interlocked.Increment(ref _signals);
        });

        public Inspection Inspect(RuleBase rule, IReadOnlyList<BaselineRecord> baselines) =>
            _windows.Inspect(rule, baselines);
    }

    private static string Capture(string directory, string root, CustomRegistryRule rule)
    {
        var source = Directory.CreateDirectory(Path.Combine(directory, "offline")).FullName;
        var row = JsonSerializer.SerializeToNode(rule)!.AsObject();
        row["$type"] = "EverDefault.Core.Model.CustomRegistryRule, EverDefault.Core";
        var settings = new AppSettings { MonitoringEnabled = true, TargetUserScope = UserScopeMode.CurrentUser };
        File.WriteAllText(Path.Combine(source, "rules.json"), JsonSerializer.Serialize(new[] { row }));
        File.WriteAllText(Path.Combine(source, "settings.json"), JsonSerializer.Serialize(settings));
        File.WriteAllText(Path.Combine(source, "baselines.json"), "[]");
        return new HandoverStore(root).Capture(source);
    }

    [WindowsCiFact]
    public void HostedDefaultAppReviewSurvivesReadOnlyLoginWithoutArmingWrites()
    {
        Assert.True(HostedCi);
        var temp = Directory.CreateTempSubdirectory("ed-association-ci-");
        try
        {
            var root = Path.Combine(temp.FullName, "runtime");
            var source = temp.CreateSubdirectory("input").FullName;
            var rule = new DefaultAppRule
            {
                Name = "示例浏览器", AppName = "Demo", Extensions = [".html", ".htm"],
                Protocols = ["http", "https"], ProtocolProgId = "Demo.Browser", ProgId = "Demo.Document"
            };
            var row = JsonSerializer.SerializeToNode(rule)!.AsObject();
            row["$type"] = "EverDefault.Core.Model.DefaultAppRule, EverDefault.Core";
            File.WriteAllText(Path.Combine(source, "rules.json"), JsonSerializer.Serialize(new[] { row }));
            File.WriteAllText(Path.Combine(source, "settings.json"), JsonSerializer.Serialize(new AppSettings()));
            File.WriteAllText(Path.Combine(source, "baselines.json"), "[]");
            var store = new HandoverStore(root);
            var version = store.Capture(source);
            var plan = new AssociationReview(Preview.Analyze(store.Load(version)));
            var results = plan.Scan();
            Assert.Equal(4, results.Length);
            Assert.DoesNotContain(results, r => r.Matches);
            Assert.Equal(DefaultSettingsLink.General, DefaultSettingsLink.Resolve(".html", "Demo.Document"));

            var now = DateTime.UtcNow;
            var environment = new HostedEnvironment();
            using (var worker = new WorkerEngine(root, environment, "用户进程", now))
            {
                var reply = worker.Execute(new(WorkerAction.Activate, worker.Status().Revision, version), now);
                Assert.Null(reply.Error);
            }
            Assert.False(RememberedGrants.CanResumeAtLogin(root, false, environment.SystemVersion));
            Assert.True(RememberedGrants.CanResumeAtLogin(root, true, environment.SystemVersion));
            using var next = new WorkerEngine(root, environment, "用户进程", now);
            next.Tick(now.AddSeconds(1));
            var state = next.Status();
            Assert.Equal(version, state.Version);
            Assert.Equal(rule.Id, Assert.Single(state.Recent).RuleId);
            Assert.Equal(1, state.AlertSequence);
            Assert.Empty(state.Protection!.Armed);
            Assert.Empty(state.Protection.Remembered);
            Assert.Empty(new RepairJournal(root).Pending());
        }
        finally { temp.Delete(recursive: true); }
    }

    [WindowsCiFact]
    public void RememberedGrantRechecksRealPreferenceOnWorkerRestart()
    {
        Assert.True(HostedCi);
        var subKey = @"Software\EverDefaultNextTests\" + Guid.NewGuid().ToString("N");
        var rule = new CustomRegistryRule
        {
            Name = "配色", Mode = RuleMode.Monitor, Action = RuleAction.Restore,
            OnMismatch = RuleAction.Restore, KeyPatterns = [@"HKCU\" + subKey], ValueName = "Color",
            MatchType = ValueMatchType.Exact, ExpectedKind = "DWord", ExpectedData = "42"
        };
        Assert.True(ProtectionPolicy.IsAllowed(new ValueTarget(subKey, rule.ValueName)));
        using (var existing = WinRegistry.CurrentUser.OpenSubKey(subKey, false)) Assert.Null(existing);
        var temp = Directory.CreateTempSubdirectory("ed-remember-ci-");
        try
        {
            var root = Path.Combine(temp.FullName, "runtime");
            var version = Capture(temp.FullName, root, rule);
            WorkerStatus Send(WorkerEngine worker, WorkerAction action, Guid id = default)
            {
                var reply = worker.Execute(new(action, worker.Status().Revision, version, RuleId: id), DateTime.UtcNow);
                Assert.Null(reply.Error);
                return Assert.IsType<WorkerStatus>(reply.Status);
            }
            using var key = WinRegistry.CurrentUser.CreateSubKey(subKey);
            key.SetValue("Color", 11, RegistryValueKind.DWord);
            using (var first = new WorkerEngine(root, new HostedEnvironment(), "用户进程", DateTime.UtcNow))
            {
                Send(first, WorkerAction.Activate);
                var state = Send(first, WorkerAction.ProtectRemembered, rule.Id);
                Assert.Equal(rule.Id, Assert.Single(state.Protection!.Remembered));
                Assert.Equal(42, key.GetValue("Color"));
            }
            key.SetValue("Color", 73, RegistryValueKind.DWord);
            Assert.True(RememberedGrants.CanResume(root));
            using var second = new WorkerEngine(root, new HostedEnvironment(), "用户进程", DateTime.UtcNow);
            Assert.Equal(rule.Id, Assert.Single(second.Status().Protection!.Armed));
            Assert.Equal(42, key.GetValue("Color"));
            var undone = Send(second, WorkerAction.Undo);
            Assert.Empty(undone.Protection!.Remembered);
            Assert.False(RememberedGrants.CanResume(root));
            Assert.Equal(11, key.GetValue("Color"));
        }
        finally
        {
            WinRegistry.CurrentUser.DeleteSubKey(subKey, throwOnMissingSubKey: false);
            temp.Delete(recursive: true);
        }
    }

    [WindowsCiFact]
    public async Task NativeChangeRequiresConsentAndUndoRestoresThePreGrantValue()
    {
        Assert.True(HostedCi);
        var subKey = @"Software\EverDefaultNextTests\" + Guid.NewGuid().ToString("N");
        var rule = new CustomRegistryRule
        {
            Name = "颜色偏好", Mode = RuleMode.Monitor, Action = RuleAction.Restore,
            OnMismatch = RuleAction.Restore, KeyPatterns = [@"HKCU\" + subKey], ValueName = "Color",
            MatchType = ValueMatchType.Exact, ExpectedKind = "DWord", ExpectedData = "42"
        };
        Assert.True(ProtectionPolicy.IsAllowed(new ValueTarget(subKey, rule.ValueName)));
        using (var existing = WinRegistry.CurrentUser.OpenSubKey(subKey, false))
            Assert.Null(existing);

        var temp = Directory.CreateTempSubdirectory("ed-active-ci-");
        try
        {
            var root = Path.Combine(temp.FullName, "runtime");
            var version = Capture(temp.FullName, root, rule);
            var key = WinRegistry.CurrentUser.CreateSubKey(subKey);
            try
            {
                void Change(int n) => key.SetValue(rule.ValueName, n, RegistryValueKind.DWord);
                int Color() => Assert.IsType<int>(key.GetValue(rule.ValueName));

                Change(11);
                var environment = new HostedEnvironment();
                using var worker = new WorkerEngine(root, environment, "test", DateTime.UtcNow);
                WorkerStatus Send(WorkerAction action, string? archive = null, Guid id = default)
                {
                    var command = new WorkerRequest(action, worker.Status().Revision, archive, RuleId: id);
                    var reply = worker.Execute(command, DateTime.UtcNow);
                    Assert.Null(reply.Error);
                    return Assert.IsType<WorkerStatus>(reply.Status);
                }

                // 等待原生回调以及随后去抖的实际检查，两者缺一不可。总时限短于 60 秒的兜底补查。
                var elapsed = Stopwatch.StartNew();
                async Task AwaitNotification(int signals, long checks, bool matches)
                {
                    while (environment.Signals <= signals || worker.Status().Checks <= checks)
                    {
                        Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(25), "等待注册表通知和后台复查超时。");
                        await Task.Delay(25);
                        worker.Tick(DateTime.UtcNow);
                    }
                    var status = worker.Status();
                    Assert.Equal(1, status.Watchers);
                    Assert.Equal(0, status.Fallback);
                    Assert.Equal(rule.Id, status.Recent[0].RuleId);
                    Assert.True(status.Recent[0].Success);
                    Assert.Equal(matches, status.Recent[0].Matches);
                }

                var active = Send(WorkerAction.Activate, version);
                Assert.Equal(1, active.Monitored);
                Assert.Equal(1, active.Watchers);
                worker.Tick(DateTime.UtcNow);
                Assert.False(Assert.Single(worker.Status().Recent).Matches);
                Assert.Equal(11, Color());

                int signals = environment.Signals;
                long checks = worker.Status().Checks;
                Change(12);
                await AwaitNotification(signals, checks, false);
                Assert.Equal(12, Color());
                Assert.Empty(worker.Status().Protection!.Armed);
                Assert.Equal(0, worker.Status().Protection!.Pending);

                signals = environment.Signals;
                var granted = Send(WorkerAction.Protect, version, rule.Id);
                Assert.Equal(rule.Id, Assert.Single(granted.Protection!.Armed));
                Assert.Equal(42, Color());
                // 先消化首次还原产生的自身通知，确保下一次检查来自外部模拟改动。
                await AwaitNotification(signals, granted.Checks, true);

                signals = environment.Signals;
                checks = worker.Status().Checks;
                Change(73);
                await AwaitNotification(signals, checks, true);
                Assert.Equal(42, Color());
                var pending = Assert.Single(new RepairJournal(root).Pending());
                Assert.Equal(new ProtectedValue(true, "DWord", "12"), pending.Before);

                var stopped = Send(WorkerAction.Disarm);
                Assert.Empty(stopped.Protection!.Armed);
                Assert.Equal(1, stopped.Protection.Pending);
                signals = environment.Signals;
                var undone = Send(WorkerAction.Undo, version);
                Assert.Equal(0, undone.Protection!.Pending);
                Assert.Equal(12, Color());
                await AwaitNotification(signals, undone.Checks, false);
                Assert.Equal(12, Color());
                Assert.Empty(new RepairJournal(root).Pending());
            }
            finally
            {
                key.Dispose();
                WinRegistry.CurrentUser.DeleteSubKey(subKey, throwOnMissingSubKey: false);
            }
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }
}
