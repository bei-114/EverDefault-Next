using System.Text.Json;
using EverDefault.Core.Model;

namespace EverDefault.Next.Tests;

public sealed class WorkerEngineTests : IDisposable
{
    private readonly string _temp = Directory.CreateTempSubdirectory("edw-").FullName;
    private readonly FakeEnvironment _environment = new();
    private string Root => Path.Combine(_temp, "runtime");
    private static readonly DateTime Start = new(2031, 4, 10, 8, 0, 0, DateTimeKind.Utc);
    private static DateTime At(int milliseconds) => Start.AddMilliseconds(milliseconds);
    public void Dispose() => Directory.Delete(_temp, true);

    private sealed class Feed(Action<Guid> notify) : IChangeFeed
    {
        private Guid[] _ids = [];
        public bool Closed { get; private set; }
        public int ActiveCount => Closed ? 0 : _ids.Length;
        public int FallbackCount => 0;
        public void Configure(IEnumerable<RuleBase> rules) => _ids = rules.Select(rule => rule.Id).ToArray();
        // A native callback already in flight can still arrive after Dispose.
        public void Signal() => notify(Assert.Single(_ids));
        public void Dispose() => Closed = true;
    }

    private sealed class FakeEnvironment : IRuntimeEnvironment
    {
        public bool Legacy { get; set; }
        public bool Unknown { get; set; }
        public bool FailInspection { get; set; }
        public bool LegacyRunning => Unknown ? throw new IOException("unavailable") : Legacy;
        public OsFamily SystemVersion => OsFamily.Win11;
        public List<Feed> Feeds { get; } = [];
        public List<string> Calls { get; } = [];
        public IChangeFeed Subscribe(Action<Guid> notify)
        {
            var feed = new Feed(notify);
            Feeds.Add(feed);
            return feed;
        }

        public Inspection Inspect(RuleBase rule, IReadOnlyList<BaselineRecord> baselines)
        {
            Calls.Add(rule.Name);
            if (FailInspection) throw new IOException("simulated read failure");
            return new(true, true, "ok");
        }
    }

    private string Capture(RuleMode mode = RuleMode.Monitor, bool enabled = true,
        bool withManual = false, int globalPause = 0, int rulePause = 0)
    {
        var dir = Directory.CreateDirectory(Path.Combine(_temp, "copy")).FullName;
        object Rule(RuleMode kind) => new Dictionary<string, object?>
        {
            ["$type"] = "EverDefault.Core.Model.CustomRegistryRule, EverDefault.Core",
            ["Id"] = Guid.NewGuid(), ["Name"] = kind.ToString(), ["Mode"] = (int)kind,
            ["Action"] = (int)RuleAction.LogOnly, ["IntervalSeconds"] = 10,
            ["PausedUntilUtc"] = rulePause > 0 ? At(rulePause) : null,
            ["KeyPatterns"] = new[] { @"HKCU\Software\Example" }, ["ValueName"] = kind.ToString()
        };
        var rules = new List<object> { Rule(mode) };
        if (withManual) rules.Add(Rule(RuleMode.Manual));
        var settings = new AppSettings
        {
            MonitoringEnabled = enabled,
            PauseUntilUtc = globalPause > 0 ? At(globalPause) : null
        };
        File.WriteAllText(Path.Combine(dir, "rules.json"), JsonSerializer.Serialize(rules));
        File.WriteAllText(Path.Combine(dir, "settings.json"), JsonSerializer.Serialize(settings));
        File.WriteAllText(Path.Combine(dir, "baselines.json"), "[]");
        return new HandoverStore(Root).Capture(dir);
    }

    private WorkerEngine Open(int ms = 0) => new(Root, _environment, "test", At(ms));

    private static WorkerReply Send(WorkerEngine worker, WorkerAction action, int ms, string? version = null) =>
        worker.Execute(new WorkerRequest(action, worker.Status().Revision, version), At(ms));

    private static WorkerStatus Apply(WorkerEngine worker, WorkerAction action, int ms, string? version = null)
    {
        var reply = Send(worker, action, ms, version);
        Assert.Null(reply.Error);
        return Assert.IsType<WorkerStatus>(reply.Status);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void LegacyOrUnknownOwnershipBlocksActivationAndForcesHandoff(bool legacy, bool unknown)
    {
        var version = Capture();
        using (var worker = Open())
        {
            _environment.Legacy = legacy;
            _environment.Unknown = unknown;
            Assert.NotNull(Send(worker, WorkerAction.Activate, 0, version).Error);
            Assert.Null(worker.Status().Version);
            Assert.Empty(_environment.Feeds);

            _environment.Legacy = _environment.Unknown = false;
            Apply(worker, WorkerAction.Activate, 100, version);
            worker.Tick(At(100));
            var feed = Assert.Single(_environment.Feeds);
            feed.Signal();
            _environment.Legacy = legacy;
            _environment.Unknown = unknown;
            Assert.NotNull(Send(worker, WorkerAction.Check, 1100).Error);
            worker.Tick(At(1100));
            Assert.Null(worker.Status().Version);
            Assert.True(feed.Closed);
            Assert.Single(_environment.Calls);
        }
        _environment.Legacy = _environment.Unknown = false;
        using var reopened = Open(2000);
        Assert.Null(reopened.Status().Version);
    }

    [Fact]
    public void RestartDoesNotTakeOverFromLegacyOrOpenAnotherLease()
    {
        var version = Capture();
        using (var worker = Open())
        {
            Apply(worker, WorkerAction.Activate, 0, version);
            Assert.ThrowsAny<IOException>(() => { using var competing = Open(); });
            Assert.Single(_environment.Feeds);
        }
        _environment.Legacy = true;
        using var reopened = Open(2000);
        reopened.Tick(At(3000));
        Assert.Null(reopened.Status().Version);
        Assert.NotNull(reopened.Status().Notice);
        Assert.True(Assert.Single(_environment.Feeds).Closed);
        Assert.Empty(_environment.Calls);
    }

    [Fact]
    public void StaleRevisionAndUnsupportedProtocolCannotChangeActiveVersion()
    {
        var version = Capture();
        using var worker = Open();
        var old = worker.Status().Revision;
        var active = Apply(worker, WorkerAction.Activate, 0, version);
        Assert.NotEqual(old, active.Revision);
        var stale = worker.Execute(new(WorkerAction.Stop, old), At(10));
        Assert.NotNull(stale.Error);
        Assert.Equal(active.Revision, stale.Status?.Revision);
        Assert.False(worker.StopRequested);
        Assert.NotNull(worker.Execute(new(WorkerAction.Pause, active.Revision, Protocol: 1), At(20)).Error);
        Assert.False(worker.Status().Paused);
        Assert.Equal(version, worker.Status().Version);
    }

    [Fact]
    public void PauseSurvivesRestartAndResumeIgnoresOldFeed()
    {
        var version = Capture();
        using (var worker = Open())
        {
            Apply(worker, WorkerAction.Activate, 0, version);
            var original = Assert.Single(_environment.Feeds);
            Apply(worker, WorkerAction.Pause, 100);
            Assert.True(original.Closed);
            Assert.NotNull(Send(worker, WorkerAction.Check, 200).Error);
            worker.Tick(At(500));
            Assert.Empty(_environment.Calls);
        }

        using var resumed = Open(1000);
        Assert.True(resumed.Status().Paused);
        Assert.False(Apply(resumed, WorkerAction.Resume, 1100).Paused);
        resumed.Tick(At(1100));
        _environment.Feeds[0].Signal();
        resumed.Tick(At(1200));
        resumed.Tick(At(2000));
        Assert.Single(_environment.Calls);
        Assert.Equal(1, resumed.Status().Watchers);
    }

    [Fact]
    public void ImportedPauseBoundariesNeverRunAnEarlyManualCheck()
    {
        var version = Capture(RuleMode.Manual, globalPause: 2000, rulePause: 3000);
        using var worker = Open();
        Assert.True(Apply(worker, WorkerAction.Activate, 0, version).Paused);
        Assert.NotNull(Send(worker, WorkerAction.Check, 1999).Error);
        worker.Tick(At(2000));
        Assert.False(worker.Status().Paused);
        Assert.NotNull(Send(worker, WorkerAction.Check, 2999).Error);
        Assert.Empty(_environment.Calls);
        Apply(worker, WorkerAction.Check, 3000);
        worker.Tick(At(3000));
        Assert.Equal("Manual", Assert.Single(_environment.Calls));
    }

    [Fact]
    public void BurstAndManualRequestDoNotDoubleCheckTheSameDueRule()
    {
        var version = Capture(withManual: true);
        using var worker = Open();
        var status = Apply(worker, WorkerAction.Activate, 0, version);
        Assert.Equal(1, status.Monitored);
        Assert.Equal(1, status.Manual);
        worker.Tick(Start);
        Assert.Equal("Monitor", Assert.Single(_environment.Calls));

        var feed = Assert.Single(_environment.Feeds);
        for (var i = 0; i < 1000; i++) feed.Signal();
        worker.Tick(At(100));
        worker.Tick(At(349));
        Assert.Single(_environment.Calls);
        Apply(worker, WorkerAction.Check, 350);
        Assert.NotNull(Send(worker, WorkerAction.Check, 350).Error);
        worker.Tick(At(350));
        worker.Tick(At(900));
        Assert.Equal(["Monitor", "Monitor", "Manual"], _environment.Calls);
        Assert.Equal(3L, worker.Status().Checks);
    }

    [Fact]
    public void UnreadableRuleIsNotReportedAsAbsentAndRetriesAfterBackoff()
    {
        var version = Capture();
        using var worker = Open();
        Apply(worker, WorkerAction.Activate, 0, version);
        _environment.FailInspection = true;
        worker.Tick(Start);
        var failed = Assert.Single(worker.Status().Recent);
        Assert.False(failed.Success);
        Assert.Null(failed.Matches);
        _environment.FailInspection = false;
        worker.Tick(At(999));
        Assert.Single(_environment.Calls);
        worker.Tick(At(1000));
        Assert.True(worker.Status().Recent[0].Success);
        Assert.Equal(2L, worker.Status().Checks);
    }

    [Fact]
    public void RejectedSwitchKeepsTheRunningFeedAndLastCommittedVersion()
    {
        var first = Capture();
        var disabled = Capture(enabled: false);
        using (var worker = Open())
        {
            Apply(worker, WorkerAction.Activate, 0, first);
            var original = Assert.Single(_environment.Feeds);
            Assert.NotNull(Send(worker, WorkerAction.Activate, 100, disabled).Error);
            Assert.Equal(first, worker.Status().Version);
            Assert.False(original.Closed);
            worker.Tick(At(100));
            Assert.Single(_environment.Calls);
        }
        using var reopened = Open(200);
        Assert.Equal(first, reopened.Status().Version);
    }

    [Fact]
    public void LockedCheckpointDoesNotPreventReturnToLegacy()
    {
        var version = Capture();
        using (var worker = Open())
        {
            Apply(worker, WorkerAction.Activate, 0, version);
            worker.Tick(At(100));
            using var locked = File.Open(Path.Combine(Root, "checkpoints", version + ".json"),
                FileMode.Open, FileAccess.Read, FileShare.None);
            var result = Apply(worker, WorkerAction.ReturnToLegacy, 200);
            Assert.Null(result.Version);
            Assert.True(Assert.Single(_environment.Feeds).Closed);
            Assert.Contains("未能保存", result.Notice);
        }
        using var reopened = Open(500);
        Assert.Null(reopened.Status().Version);
    }

    [Fact]
    public void RestartRestoresRecentChecksAndOriginalDeadlinePerVersion()
    {
        var schedule = Capture(RuleMode.Schedule);
        var manual = Capture(RuleMode.Manual);
        using (var worker = Open())
        {
            Apply(worker, WorkerAction.Activate, 0, schedule);
            worker.Tick(At(10_000));
            Assert.Equal("Schedule", Assert.Single(_environment.Calls));
            Assert.Empty(Apply(worker, WorkerAction.Activate, 11_000, manual).Recent);
            Apply(worker, WorkerAction.Check, 11_100);
            worker.Tick(At(11_100));
        }
        using (var reopened = Open(13_000))
        {
            Assert.Equal(manual, reopened.Status().Version);
            Assert.Equal("Manual", Assert.Single(reopened.Status().Recent).RuleName);
            var prior = Apply(reopened, WorkerAction.Activate, 14_000, schedule);
            Assert.Equal(1L, prior.Checks);
            Assert.Equal(At(10_000), Assert.Single(prior.Recent).CheckedUtc);
            reopened.Tick(At(19_999));
            Assert.Equal(1L, reopened.Status().Checks);
            reopened.Tick(At(20_000));
            Assert.Equal(2L, reopened.Status().Checks);
            Apply(reopened, WorkerAction.ReturnToLegacy, 20_100);
        }
        using var released = Open(21_000);
        Assert.Null(released.Status().Version);
    }
}
