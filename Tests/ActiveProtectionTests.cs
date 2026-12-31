using System.Text.Json;
using EverDefault.Core.Model;

namespace EverDefault.Next.Tests;

public sealed class ActiveProtectionTests : IDisposable
{
    private static readonly ValueTarget A = new(@"Software\Example\Editor", "Theme");
    private static readonly ValueTarget B = new(@"Software\Example\Viewer", "Theme");
    private static readonly ProtectedValue Old = new(true, "String", "original");
    private static readonly ProtectedValue Desired = new(true, "String", "dark");
    private static readonly ProtectedValue External = new(true, "String", "external");
    private static readonly DateTime Start = new(2031, 4, 10, 8, 0, 0, DateTimeKind.Utc);
    private static DateTime At(int ms) => Start.AddMilliseconds(ms);

    private readonly string _temp = Directory.CreateTempSubdirectory("edp-").FullName;
    private string Root => Path.Combine(_temp, "runtime");
    private readonly FakeEnvironment _env;
    public ActiveProtectionTests() => _env = new(Root);
    public void Dispose() => Directory.Delete(_temp, true);

    private sealed class Feed(Action<Guid> notify) : IChangeFeed
    {
        private Guid[] _ids = [];
        public int ActiveCount => _ids.Length;
        public int FallbackCount => 0;
        public void Configure(IEnumerable<RuleBase> rules) => _ids = rules.Select(r => r.Id).ToArray();
        public void Signal() => notify(Assert.Single(_ids));
        public void Dispose() => _ids = [];
    }

    // All values, change events and process states are synthetic. Each compare-and-replace
    // also reopens the journal so tests can check durability at the instant of the write.
    private sealed class FakeEnvironment(string root) : IRuntimeEnvironment, IValueStore
    {
        public Dictionary<ValueTarget, ProtectedValue> Data { get; } = new() { [A] = Old, [B] = Old };
        public bool Writable { get; set; } = true;
        public bool LegacyRunning { get; set; }
        public string? SplitFolder { get; set; }
        public WorkerScope Scope => WorkerScope.Inspect(LegacyRunning, SplitFolder != null, SplitFolder);
        public OsFamily SystemVersion => OsFamily.Win11;
        public IValueStore? Values => Writable ? this : null;
        public ValueTarget? DenyRead { get; set; }
        public ValueTarget? DenyWrite { get; set; }
        public Action? AfterRead { get; set; }
        public Action? BeforeReplace { get; set; }
        public int Attempts { get; private set; }
        public int Writes { get; private set; }
        public bool MissingJournal { get; private set; }
        public Feed? CurrentFeed { get; private set; }
        public IChangeFeed Subscribe(Action<Guid> notify) => CurrentFeed = new Feed(notify);
        public Inspection Inspect(RuleBase rule, IReadOnlyList<BaselineRecord> baselines) =>
            new(true, Data[A] == Desired, "observed");

        public ProtectedValue Read(ValueTarget target)
        {
            if (target == DenyRead) throw new UnauthorizedAccessException("private-fixture");
            var result = Data[target];
            AfterRead?.Invoke();
            return result;
        }

        public bool TryReplace(ValueTarget target, ProtectedValue expected, ProtectedValue desired)
        {
            Attempts++;
            var pending = new RepairJournal(root).Pending();
            MissingJournal |= !pending.Any(e => e.Target == target && (e.Desired == desired || e.Before == desired));
            if (target == DenyWrite) throw new UnauthorizedAccessException("private-fixture");
            BeforeReplace?.Invoke();
            if (Data[target] != expected) return false;
            Data[target] = desired;
            Writes++;
            return true;
        }
    }

    private sealed record Copy(string Version, Guid Id);

    private Copy Capture(RuleMode mode = RuleMode.Monitor, bool multiple = false,
        bool useBaseline = false, bool? baselineExists = null)
    {
        var id = Guid.NewGuid();
        var dir = Directory.CreateDirectory(Path.Combine(_temp, "source")).FullName;
        string[] paths = multiple ? [@"HKCU\" + A.SubKey, @"HKCU\" + B.SubKey] : [@"HKCU\" + A.SubKey];
        var rule = new Dictionary<string, object?>
        {
            ["$type"] = "EverDefault.Core.Model.CustomRegistryRule, EverDefault.Core",
            ["Id"] = id, ["Name"] = "fixture", ["Action"] = (int)RuleAction.Restore,
            ["KeyPatterns"] = paths, ["ValueName"] = A.Name, ["Mode"] = (int)mode, ["IntervalSeconds"] = 10,
            ["MatchType"] = (int)(useBaseline ? ValueMatchType.AnyChange : ValueMatchType.Exact),
            ["ExpectedKind"] = useBaseline ? null : Desired.Kind, ["ExpectedData"] = useBaseline ? null : Desired.Data
        };
        var baselines = new List<BaselineRecord>();
        if (baselineExists is bool exists)
            baselines.Add(new BaselineRecord
            {
                RuleId = id, KeyPath = paths[0], ValueName = A.Name, Exists = exists,
                ValueKind = exists ? "String" : null, Data = exists ? "" : null, CapturedUtc = Start
            });
        File.WriteAllText(Path.Combine(dir, "rules.json"), JsonSerializer.Serialize(new[] { rule }));
        File.WriteAllText(Path.Combine(dir, "settings.json"), """{"MonitoringEnabled":true}""");
        File.WriteAllText(Path.Combine(dir, "baselines.json"), JsonSerializer.Serialize(baselines));
        return new(new HandoverStore(Root).Capture(dir), id);
    }

    private WorkerEngine Open(int ms = 0) => new(Root, _env, "test", At(ms));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SplitAllowsOnlyAuthorizedPreferencesAndRechecksBeforeEachWrite(bool pendingPair)
    {
        var copy = Capture();
        var folder = Path.Combine(_temp, "legacy");
        var original = WorkerEngineTests.WriteLegacy(folder);
        _env.LegacyRunning = true;
        _env.SplitFolder = folder;
        using var worker = Open();
        Applied(worker, WorkerAction.Activate, copy);
        worker.Tick(At(1));
        Assert.Equal(0, _env.Attempts);
        Applied(worker, WorkerAction.Protect, copy, 10);
        Assert.Equal(Desired, _env.Data[A]);
        Assert.Equal(1, _env.Writes);
        Assert.Equal(original, File.ReadAllText(Path.Combine(folder, "rules.json")));
        _env.Data[A] = External;
        _env.AfterRead = () => File.WriteAllText(Path.Combine(folder, pendingPair ? "rules.json.pending" : "rules.json"), "[]");
        _env.CurrentFeed!.Signal();
        worker.Tick(At(200));
        worker.Tick(At(950));
        Assert.Equal(External, _env.Data[A]);
        Assert.Equal(1, _env.Attempts);
        Assert.Empty(worker.Status().Protection!.Armed);
        worker.Tick(At(1200));
        Assert.Null(worker.Status().Version);
    }

    private static WorkerReply Send(WorkerEngine worker, WorkerAction action, Copy copy, int ms = 0) =>
        worker.Execute(new(action, worker.Status().Revision, copy.Version,
            RuleId: action is WorkerAction.Protect or WorkerAction.RepairOnce ? copy.Id : default), At(ms));

    private static ProtectionStatus Applied(WorkerEngine worker, WorkerAction action, Copy copy, int ms = 0)
    {
        var reply = Send(worker, action, copy, ms);
        Assert.Null(reply.Error);
        return Assert.IsType<ProtectionStatus>(reply.Status?.Protection);
    }

    private void Change(WorkerEngine worker, int ms)
    {
        _env.Data[A] = External;
        _env.CurrentFeed!.Signal();
        worker.Tick(At(ms));
        worker.Tick(At(ms + 300));
    }

    [Fact]
    public void ObservationAndInvalidRequestsNeverGrantWriteAccess()
    {
        var copy = Capture();
        using var worker = Open();
        Assert.Empty(Applied(worker, WorkerAction.Activate, copy).Armed);
        worker.Tick(Start);
        Change(worker, 100);
        Applied(worker, WorkerAction.Check, copy, 500);
        worker.Tick(At(500));
        Assert.NotNull(Send(worker, WorkerAction.Protect, copy with { Version = "other" }, 600).Error);
        Assert.NotNull(Send(worker, WorkerAction.RepairOnce, copy with { Id = Guid.NewGuid() }, 600).Error);
        Assert.NotNull(worker.Execute(new(WorkerAction.Protect, Guid.Empty, copy.Version, RuleId: copy.Id), At(600)).Error);
        Assert.Equal(0, _env.Attempts);
        Assert.Empty(new RepairJournal(Root).Pending());
    }

    [Fact]
    public void MonitorUsesOneDurableOriginalUntilExplicitUndo()
    {
        var copy = Capture();
        using var worker = Open();
        Applied(worker, WorkerAction.Activate, copy);
        worker.Tick(Start);
        var active = Applied(worker, WorkerAction.Protect, copy, 10);
        Assert.Equal(copy.Id, Assert.Single(active.Armed));
        Assert.Equal(copy.Version, active.JournalVersion);
        Assert.Equal(Desired, _env.Data[A]);
        Change(worker, 100);
        Assert.Equal(Desired, _env.Data[A]);
        Assert.Equal(2, _env.Writes);
        Assert.Equal(3L, worker.Status().AlertSequence); // Initial mismatch, then two repairs.
        Assert.True(worker.Status().LastAlert?.Repaired);
        Assert.Equal(Old, Assert.Single(new RepairJournal(Root).Pending()).Before);
        Assert.Empty(Applied(worker, WorkerAction.Disarm, copy, 500).Armed);
        Assert.Equal(0, Applied(worker, WorkerAction.Undo, copy, 600).Pending);
        Assert.Equal(Old, _env.Data[A]);
        Assert.False(_env.MissingJournal);
        Change(worker, 800);
        Assert.Equal(External, _env.Data[A]);
    }

    [Fact]
    public void ScheduleWaitsForDeadlineAndOnlyRepairsMismatches()
    {
        var copy = Capture(RuleMode.Schedule);
        using var worker = Open();
        Applied(worker, WorkerAction.Activate, copy);
        Applied(worker, WorkerAction.Protect, copy);
        worker.Tick(At(9999));
        Assert.Equal(0, _env.Attempts);
        worker.Tick(At(10_000));
        Assert.Equal(Desired, _env.Data[A]);
        worker.Tick(At(20_000));
        Assert.Equal(1, _env.Writes);
        _env.Data[A] = External;
        worker.Tick(At(30_000));
        Assert.Equal(2, _env.Writes);
        Assert.False(_env.MissingJournal);
    }

    [Fact]
    public void ManualRuleOnlyAllowsOneShotAndUndoRespectsLaterEdits()
    {
        var copy = Capture(RuleMode.Manual);
        using var worker = Open();
        Applied(worker, WorkerAction.Activate, copy);
        Assert.NotNull(Send(worker, WorkerAction.Protect, copy).Error);
        Assert.Equal(0, _env.Attempts);
        Assert.Empty(Applied(worker, WorkerAction.RepairOnce, copy).Armed);
        Assert.Equal(Desired, _env.Data[A]);
        _env.Data[A] = External;
        Applied(worker, WorkerAction.Check, copy, 10);
        worker.Tick(At(10));
        Assert.Equal(1, Applied(worker, WorkerAction.Undo, copy, 20).Pending);
        Assert.Equal(External, _env.Data[A]);
        Assert.NotNull(Send(worker, WorkerAction.KeepChanges, copy with { Version = "wrong" }, 25).Error);
        Assert.Equal(0, Applied(worker, WorkerAction.KeepChanges, copy, 30).Pending);
        Assert.Equal(1, _env.Attempts);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ManualUndoChecksEachRuleOnceAndPersistsTheActualResult(bool laterEdit)
    {
        var copy = Capture(RuleMode.Manual, multiple: true);
        using (var worker = Open())
        {
            Applied(worker, WorkerAction.Activate, copy);
            Applied(worker, WorkerAction.RepairOnce, copy);
            Assert.True(Assert.Single(worker.Status().Recent).Repaired);
            if (laterEdit) _env.Data[B] = External;

            var result = Applied(worker, WorkerAction.Undo, copy, 10);
            Assert.Equal(laterEdit ? 1 : 0, result.Pending);
            Assert.Empty(result.Armed);
            Assert.Equal(Old, _env.Data[A]);
            Assert.Equal(laterEdit ? External : Old, _env.Data[B]);
            Assert.Equal(laterEdit ? 3 : 4, _env.Attempts);
            Assert.Equal(2, worker.Status().Checks);
            Assert.False(worker.Status().Recent[0].Matches);
            Assert.False(worker.Status().Recent[0].Repaired);
            Assert.Equal(copy.Id, Assert.Single(worker.Status().UnresolvedRules!));
        }
        using var restarted = Open(100);
        Assert.Equal(copy.Id, Assert.Single(restarted.Status().UnresolvedRules!));
        Assert.False(restarted.Status().Recent[0].Matches);
    }

    [Theory]
    [InlineData(WorkerAction.Pause)]
    [InlineData(WorkerAction.PauseRule)]
    public void UndoRespectsPausedObservation(WorkerAction pause)
    {
        var copy = Capture(RuleMode.Manual);
        using var worker = Open();
        Applied(worker, WorkerAction.Activate, copy);
        Applied(worker, WorkerAction.RepairOnce, copy);
        Assert.Null(worker.Execute(new(pause, worker.Status().Revision, copy.Version,
            RuleId: copy.Id), At(10)).Error);
        Assert.Equal(0, Applied(worker, WorkerAction.Undo, copy, 20).Pending);
        Assert.Equal(Old, _env.Data[A]);
        Assert.Equal(1, worker.Status().Checks);
    }

    [Fact]
    public void PauseVersionSwitchAndRestartRequireFreshConsent()
    {
        var first = Capture();
        var second = Capture();
        _env.Data[A] = Desired;
        using (var worker = Open())
        {
            Applied(worker, WorkerAction.Activate, first);
            Applied(worker, WorkerAction.Protect, first);
            Assert.Empty(Applied(worker, WorkerAction.Pause, first, 10).Armed);
            Assert.NotNull(Send(worker, WorkerAction.RepairOnce, first, 20).Error);
            Assert.Empty(Applied(worker, WorkerAction.Resume, first, 30).Armed);
            Applied(worker, WorkerAction.Protect, first, 40);
            Assert.Empty(Applied(worker, WorkerAction.Activate, second, 50).Armed);
            Assert.Single(Applied(worker, WorkerAction.Protect, second, 60).Armed);
        }

        _env.Data[A] = External;
        using var restart = Open(1000);
        Assert.Equal(second.Version, restart.Status().Version);
        Assert.Empty(restart.Status().Protection!.Armed);
        restart.Tick(At(1000));
        Assert.Equal(0, _env.Attempts);
    }

    [Fact]
    public void InvalidPauseOrUndoCannotCancelAnotherRulesGrant()
    {
        var copy = Capture();
        using var worker = Open();
        Applied(worker, WorkerAction.Activate, copy);
        Applied(worker, WorkerAction.Protect, copy);
        var current = worker.Status();
        var wrong = copy with { Version = "other" };
        Assert.NotNull(Send(worker, WorkerAction.PauseHour, wrong).Error);
        Assert.NotNull(Send(worker, WorkerAction.Undo, wrong).Error);
        Assert.NotNull(Send(worker, WorkerAction.KeepChanges, wrong).Error);
        Assert.NotNull(worker.Execute(new(WorkerAction.PauseRule, current.Revision,
            copy.Version, RuleId: Guid.NewGuid()), At(10)).Error);
        Assert.Equal(current.Revision, worker.Status().Revision);
        Assert.Equal(copy.Id, Assert.Single(worker.Status().Protection!.Armed));
        Assert.Single(new RepairJournal(Root).Pending());
    }

    [Theory]
    [InlineData(WorkerAction.Pause)]
    [InlineData(WorkerAction.PauseHour)]
    [InlineData(WorkerAction.PauseRule)]
    public void PauseFailsClosedWhenTheArchiveIsUnreadable(WorkerAction action)
    {
        var copy = Capture();
        using var worker = Open();
        Applied(worker, WorkerAction.Activate, copy);
        Applied(worker, WorkerAction.Protect, copy);
        var current = worker.Status();
        File.WriteAllText(Path.Combine(Root, "versions", copy.Version, "data", "rules.json"), "[]");
        var failed = worker.Execute(new(action, current.Revision, copy.Version,
            RuleId: action == WorkerAction.PauseRule ? copy.Id : default), At(10));
        Assert.Contains("主动保护已关闭", failed.Error);
        Assert.NotEqual(current.Revision, worker.Status().Revision);
        Assert.Empty(worker.Status().Protection!.Armed);
        Assert.Single(new RepairJournal(Root).Pending());
        Change(worker, 100);
        Assert.Equal(External, _env.Data[A]);
        Assert.Equal(1, _env.Writes);
    }

    [Fact]
    public void ReadOnlyRestartCannotUndoOrDiscardPendingChanges()
    {
        var copy = Capture();
        using (var worker = Open())
        {
            Applied(worker, WorkerAction.Activate, copy);
            Applied(worker, WorkerAction.RepairOnce, copy);
        }
        _env.Writable = false;
        using var observer = Open(100);
        Assert.NotNull(Send(observer, WorkerAction.KeepChanges, copy, 200).Error);
        Assert.NotNull(Send(observer, WorkerAction.Undo, copy, 300).Error);
        Assert.Single(new RepairJournal(Root).Pending());
        Assert.Equal(Desired, _env.Data[A]);
        Assert.Equal(1, _env.Writes);
    }

    [Fact]
    public void VersionSwitchKeepsUndoScopedToTheOriginalVersion()
    {
        var first = Capture();
        var second = Capture();
        using var worker = Open();
        Applied(worker, WorkerAction.Activate, first);
        Applied(worker, WorkerAction.Protect, first);
        var switched = Applied(worker, WorkerAction.Activate, second, 100);
        Assert.Empty(switched.Armed);
        Assert.Equal(first.Version, switched.JournalVersion);
        Assert.NotNull(Send(worker, WorkerAction.Protect, second, 200).Error);
        Assert.NotNull(Send(worker, WorkerAction.Undo, second, 300).Error);
        Assert.Equal(1, _env.Attempts);
        Assert.Equal(0, Applied(worker, WorkerAction.Undo, first, 400).Pending);
        Assert.Equal(Old, _env.Data[A]);
        Assert.Empty(worker.Status().Recent);
        Assert.Equal(second.Version, Applied(worker, WorkerAction.RepairOnce, second, 500).JournalVersion);
        Assert.Equal(Desired, _env.Data[A]);
        Assert.False(_env.MissingJournal);
    }

    [Fact]
    public void FailedSecondWriteLeavesRecoverableBatchAcrossRestart()
    {
        var copy = Capture(multiple: true);
        _env.DenyWrite = B;
        using (var worker = Open())
        {
            Applied(worker, WorkerAction.Activate, copy);
            var reply = Send(worker, WorkerAction.Protect, copy);
            Assert.NotNull(reply.Error);
            Assert.DoesNotContain("private-fixture", reply.Error);
            Assert.Empty(worker.Status().Protection!.Armed);
            Assert.Equal(Desired, _env.Data[A]);
            Assert.Equal(Old, _env.Data[B]);
            Assert.False(_env.MissingJournal);
        }
        _env.DenyWrite = null;
        using var restarted = Open(1000);
        var pending = restarted.Status().Protection!;
        Assert.Empty(pending.Armed);
        Assert.True(pending.Pending > 0);
        Assert.Equal(copy.Version, pending.JournalVersion);
        Assert.Equal(0, Applied(restarted, WorkerAction.Undo, copy, 1100).Pending);
        Assert.Equal(Old, _env.Data[A]);
        Assert.Equal(Old, _env.Data[B]);
        Assert.False(_env.MissingJournal);
    }

    [Fact]
    public void EntirePlanMustBeReadableBeforeTheFirstWrite()
    {
        var copy = Capture(multiple: true);
        _env.DenyRead = B;
        using var worker = Open();
        Applied(worker, WorkerAction.Activate, copy);
        Assert.NotNull(Send(worker, WorkerAction.RepairOnce, copy).Error);
        Assert.Equal(0, _env.Attempts);
        Assert.Empty(new RepairJournal(Root).Pending());
    }

    [Fact]
    public void AConcurrentChangePreventsCompareAndReplaceAndIsNotUndone()
    {
        var copy = Capture();
        using var worker = Open();
        Applied(worker, WorkerAction.Activate, copy);
        _env.BeforeReplace = () => _env.Data[A] = External;
        Assert.NotNull(Send(worker, WorkerAction.RepairOnce, copy).Error);
        _env.BeforeReplace = null;
        Assert.Equal(1, Applied(worker, WorkerAction.Undo, copy, 100).Pending);
        Assert.Equal(External, _env.Data[A]);
        Assert.Equal(0, _env.Writes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExplicitAbsentBaselineAndPresentEmptyStringAreDifferentAndReversible(bool exists)
    {
        var copy = Capture(useBaseline: true, baselineExists: exists);
        using var worker = Open();
        Applied(worker, WorkerAction.Activate, copy);
        Applied(worker, WorkerAction.RepairOnce, copy);
        Assert.Equal(exists ? new ProtectedValue(true, "String", "") : new ProtectedValue(false), _env.Data[A]);
        Applied(worker, WorkerAction.Undo, copy, 100);
        Assert.Equal(Old, _env.Data[A]);
        Assert.False(_env.MissingJournal);
    }

    [Fact]
    public void MissingBaselineCannotAuthorizeRemoval()
    {
        var copy = Capture(useBaseline: true);
        using var worker = Open();
        Applied(worker, WorkerAction.Activate, copy);
        Assert.NotNull(Send(worker, WorkerAction.RepairOnce, copy).Error);
        Assert.Equal(0, _env.Attempts);
    }

    [Fact]
    public void ReadOnlyWorkerRefusesProtectionButStillObserves()
    {
        var copy = Capture();
        _env.Writable = false;
        using var worker = Open();
        Assert.False(Applied(worker, WorkerAction.Activate, copy).Available);
        Assert.NotNull(Send(worker, WorkerAction.Protect, copy).Error);
        Assert.NotNull(Send(worker, WorkerAction.RepairOnce, copy).Error);
        worker.Tick(Start);
        Assert.True(worker.Status().Checks > 0);
        Assert.Equal(0, _env.Attempts);
    }

    [Fact]
    public void LegacyReturningBetweenReadAndWriteStopsTheRepair()
    {
        var copy = Capture();
        using var worker = Open();
        Applied(worker, WorkerAction.Activate, copy);
        _env.AfterRead = () => _env.LegacyRunning = true;
        Assert.NotNull(Send(worker, WorkerAction.Protect, copy).Error);
        Assert.Equal(0, _env.Attempts);
        worker.Tick(At(1100));
        Assert.Null(worker.Status().Version);
        Assert.Empty(worker.Status().Protection!.Armed);
    }

    [Fact]
    public void RepeatedExternalWritesTripTheBreakerWithoutLosingTheFirstUndoValue()
    {
        var copy = Capture();
        _env.Data[A] = Desired;
        using var worker = Open();
        Applied(worker, WorkerAction.Activate, copy);
        worker.Tick(Start);
        Applied(worker, WorkerAction.Protect, copy);
        for (int i = 1; i <= 4; i++) Change(worker, i * 1000);
        Assert.Equal(3, _env.Writes);
        Assert.Equal(External, _env.Data[A]);
        Assert.Empty(worker.Status().Protection!.Armed);
        Assert.Equal(External, Assert.Single(new RepairJournal(Root).Pending()).Before);
    }

    [Fact]
    public void BrokenJournalFailsClosedWithoutLeakingItsContents()
    {
        var copy = Capture();
        using var worker = Open();
        Applied(worker, WorkerAction.Activate, copy);
        File.WriteAllText(Path.Combine(Root, "repairs.json"), "private-fixture");
        var error = Send(worker, WorkerAction.Protect, copy).Error;
        Assert.NotNull(error);
        Assert.DoesNotContain("private-fixture", error);
        Assert.True(worker.Status().Protection!.JournalFault);
        Assert.Equal(0, _env.Attempts);
    }
}
