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
        public string? DifferentRule { get; set; }
        public Func<RuleBase, Inspection>? InspectRule { get; set; }
        public bool LegacyRunning => Unknown ? throw new IOException("unavailable") : Legacy;
        public string? SplitFolder { get; set; }
        public Func<WorkerScope>? ProbeScope { get; set; }
        public WorkerScope Scope => ProbeScope?.Invoke() ?? WorkerScope.Inspect(LegacyRunning, SplitFolder != null, SplitFolder);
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
            if (InspectRule != null) return InspectRule(rule);
            return new(true, rule.Name != DifferentRule, "observed");
        }
    }

    private string Capture(RuleMode mode = RuleMode.Monitor, bool enabled = true,
        bool withManual = false, int globalPause = 0, int rulePause = 0, int extraManual = 0)
    {
        var dir = Directory.CreateDirectory(Path.Combine(_temp, "copy")).FullName;
        object Rule(RuleMode kind, string? name = null) => new Dictionary<string, object?>
        {
            ["$type"] = "EverDefault.Core.Model.CustomRegistryRule, EverDefault.Core",
            ["Id"] = Guid.NewGuid(), ["Name"] = name ?? kind.ToString(), ["Mode"] = (int)kind,
            ["Action"] = (int)RuleAction.LogOnly, ["IntervalSeconds"] = 10,
            ["PausedUntilUtc"] = name == null && rulePause > 0 ? At(rulePause) : null,
            ["KeyPatterns"] = new[] { @"HKCU\Software\Example" }, ["ValueName"] = name ?? kind.ToString()
        };
        var rules = new List<object> { Rule(mode) };
        if (withManual) rules.Add(Rule(RuleMode.Manual));
        for (var i = 0; i < extraManual; i++) rules.Add(Rule(RuleMode.Manual, $"Extra-{i}"));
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

    private string CaptureAssociations(RuleMode mode = RuleMode.Manual)
    {
        var path = Directory.CreateDirectory(Path.Combine(_temp, "associations")).FullName;
        var row = new Dictionary<string, object>
        {
            ["$type"] = "EverDefault.Core.Model.DefaultAppRule, EverDefault.Core",
            ["Id"] = Guid.NewGuid(), ["Name"] = "Viewer", ["Mode"] = (int)mode,
            ["Extensions"] = new[] { ".pdf", ".png" }, ["ProgId"] = "Wanted",
            ["Protocols"] = new[] { "https" }, ["ProtocolProgId"] = "Wanted"
        };
        File.WriteAllText(Path.Combine(path, "rules.json"), JsonSerializer.Serialize(new[] { row }));
        File.WriteAllText(Path.Combine(path, "settings.json"), JsonSerializer.Serialize(new AppSettings()));
        File.WriteAllText(Path.Combine(path, "baselines.json"), "[]");
        return new HandoverStore(Root).Capture(path);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SplitDefaultsExcludeAllSixRulesThroughPollingPausesAndRestarts(bool running)
    {
        var legacy = Path.Combine(_temp, "old");
        var original = WriteLegacy(legacy);
        _environment.SplitFolder = legacy;
        _environment.Legacy = running;
        var preference = Capture();
        var store = new HandoverStore(Root);
        var data = store.Load(preference);
        var mixed = data with { Rules = [.. data.Rules, .. LegacyReader.Read(legacy).Rules] };
        var version = new EditionWriter(Root).Save(mixed, preference);
        using (var worker = Open())
        {
            var status = Apply(worker, WorkerAction.Activate, 0, version);
            Assert.True(status.SplitDefaults);
            Assert.Equal(6, status.ExcludedDefaults);
            Assert.Equal(1, status.Monitored);
            Assert.Equal(1, status.Watchers);
            Assert.Equal(0, status.Manual + status.Scheduled);
            Apply(worker, WorkerAction.Check, 10);
            worker.Tick(At(10));
            Assert.NotEmpty(_environment.Calls);
            Apply(worker, WorkerAction.Pause, 20);
            var resumed = Apply(worker, WorkerAction.Resume, 30);
            Assert.Equal(status.ObservationId, resumed.ObservationId);
            Assert.NotEqual(Guid.Empty, status.ObservationId);
            _environment.Legacy = !running;
            worker.Tick(At(1200));
            Assert.Equal(version, worker.Status().Version);
        }
        using var restarted = Open(1500);
        Assert.True(restarted.Status().SplitDefaults);
        Apply(restarted, WorkerAction.Check, 1600);
        restarted.Tick(At(1600));
        Assert.All(_environment.Calls, name => Assert.Equal("Monitor", name));
        Assert.Equal(7, store.Load(version).Rules.Count);
        Assert.Equal(original, File.ReadAllText(Path.Combine(legacy, "rules.json")));
        _environment.Legacy = true;
        File.WriteAllText(Path.Combine(legacy, "rules.json"), "[]");
        restarted.Tick(At(2800));
        Assert.Null(restarted.Status().Version);
        Assert.Contains("2.x", restarted.Status().Notice);
        Assert.True(_environment.Feeds.Last().Closed);
    }

    [Fact]
    public void SplitHidesPreviouslyCheckedDefaultsFromLiveStatus()
    {
        var folder = Path.Combine(_temp, "old");
        WriteLegacy(folder);
        _environment.SplitFolder = folder;
        var data = new HandoverStore(Root).Load(Capture());
        var pref = data.Rules.Single();
        var apps = LegacyReader.Read(folder).Rules;
        var version = new EditionWriter(Root).Save(data with { Rules = [pref, .. apps] });
        var journal = new RuntimeJournal(Root);
        journal.Save(new Progress(1, version, [], 2, [
            new(At(0), apps[0].Id, "Former alert", true, false, "changed"),
            new(At(0), pref.Id, "Preference", true, true, "ok")
        ]));
        using var worker = Open();
        var state = Apply(worker, WorkerAction.Activate, 0, version);
        Assert.Equal(7, state.Rules);
        Assert.Equal(6, state.ExcludedDefaults);
        Assert.Equal(pref.Id, Assert.Single(state.Recent).RuleId);
        Assert.Empty(state.UnresolvedRules!);
        Assert.Null(state.LastAlert);
    }

    internal static string WriteLegacy(string folder)
    {
        Directory.CreateDirectory(folder);
        var json = JsonSerializer.Serialize(Enumerable.Range(0, 6).Select(i => new Dictionary<string, object>
        {
            ["$type"] = "EverDefault.Core.Model.DefaultAppRule, EverDefault.Core",
            ["Id"] = Guid.NewGuid(), ["Name"] = $"Demo-{i}", ["Module"] = 1, ["Enabled"] = true,
            ["Mode"] = i % 3, ["Extensions"] = Enumerable.Range(0, i == 5 ? 5 : 6).Select(j => $".test{i}{j}"),
            ["Protocols"] = i < 3 ? new[] { $"demo{i}" } : Array.Empty<string>(),
            ["ProgId"] = "Example.Tool", ["ProtocolProgId"] = "Example.Tool"
        }));
        File.WriteAllText(Path.Combine(folder, "rules.json"), json);
        return json;
    }

    [Theory]
    [InlineData(null, 6)]
    [InlineData(6, null)]
    [InlineData(6, 7)]
    public void ValidLegacyStartStopOrCountChangeDoesNotCancelActivation(int? before, int? after)
    {
        var version = Capture();
        int probes = 0;
        _environment.ProbeScope = () => new(true) { CheckedRuleCount = ++probes == 1 ? before : after };
        using var worker = Open();
        var status = Apply(worker, WorkerAction.Activate, 0, version);
        Assert.Equal(2, probes);
        Assert.Equal(version, status.Version);
        Assert.True(status.SplitDefaults);
        Assert.False(status.ScopeBlocked);
    }

    [Theory]
    [InlineData("conflict")]
    [InlineData("mode")]
    [InlineData("revision")]
    public void OwnershipMustStillMatchAtTheEndOfActivation(string reason)
    {
        var version = Capture();
        int probes = 0;
        _environment.ProbeScope = () => ++probes == 1 ? new(true) : reason switch
        {
            "conflict" => new(true, "2.x conflict"),
            "mode" => new(false),
            _ => new(true) { ScopeRevision = Guid.NewGuid() }
        };
        using var worker = Open();
        Assert.NotNull(Send(worker, WorkerAction.Activate, 0, version).Error);
        Assert.True(worker.Status().ScopeBlocked);
        Assert.Null(worker.Status().Version);
        Assert.True(Assert.Single(_environment.Feeds).Closed);
        Assert.False(Apply(worker, WorkerAction.ReturnToLegacy, 5).ScopeBlocked);
        Assert.False(Apply(worker, WorkerAction.Stop, 10).ScopeBlocked);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SplitRevisionChangeStopsObservationEvenAfterSwitchingBack(bool changeWhileRunning)
    {
        var revision = Guid.NewGuid();
        _environment.ProbeScope = () => new(true) { ScopeRevision = revision };
        var version = Capture();
        using (var worker = Open())
        {
            Apply(worker, WorkerAction.Activate, 0, version);
            Apply(worker, WorkerAction.Pause, 5);
            Apply(worker, WorkerAction.Resume, 10);
            Assert.True(RememberedGrants.CanResumeAtLogin(Root, true, OsFamily.Win11, true, revision));
            revision = Guid.NewGuid();
            Assert.False(RememberedGrants.CanResumeAtLogin(Root, true, OsFamily.Win11, true, revision));
            if (changeWhileRunning)
            {
                worker.Tick(At(1100));
                Assert.True(worker.Status().ScopeBlocked);
                Assert.Null(worker.Status().Version);
            }
        }
        using var next = Open(2000);
        Assert.Null(next.Status().Version);
        Assert.Equal(!changeWhileRunning, next.Status().ScopeBlocked);
        Assert.Empty(_environment.Calls);
    }

    [Theory]
    [InlineData("valid")]
    [InlineData("conflict")]
    [InlineData("pending")]
    [InlineData("locked")]
    public void SplitWaitsForShortSaveAndRevalidatesPublishedRules(string outcome)
    {
        var folder = Path.Combine(_temp, "legacy");
        var original = WriteLegacy(folder);
        _environment.SplitFolder = folder;
        _environment.Legacy = true;
        var version = Capture();
        using var worker = Open();
        var active = Apply(worker, WorkerAction.Activate, 0, version);
        var path = Path.Combine(folder, "rules.json");
        using var held = File.Open(path + ".pair.lock", FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        File.WriteAllText(path + ".pending", "{}");
        int elapsed = 0;
        // Inject only the delay. Every probe reads the real temporary files.
        _environment.ProbeScope = () => WorkerScope.InspectStable(
            () => WorkerScope.InspectOnce(true, true, folder), delay =>
            {
                elapsed += delay;
                if (elapsed != 150 || outcome == "locked") return;
                File.WriteAllText(path + ".next", outcome == "conflict"
                    ? original.Replace("\"Module\":1", "\"Module\":2")
                    : original.Replace("Demo-", "Test-"));
                File.Replace(path + ".next", path, null);
                if (outcome != "pending") File.Delete(path + ".pending");
                held.Dispose();
            });
        worker.Tick(At(1100));
        var state = worker.Status();
        Assert.Equal(outcome is "pending" or "locked" ? 310 : 150, elapsed);
        Assert.Equal(outcome != "valid", state.ScopeBlocked);
        if (outcome == "valid")
        {
            Assert.Equal(version, state.Version);
            Assert.Equal(active.ObservationId, state.ObservationId);
            Assert.False(Assert.Single(_environment.Feeds).Closed);
        }
        else
        {
            Assert.Null(state.Version);
            Assert.Empty(_environment.Calls);
            Assert.True(Assert.Single(_environment.Feeds).Closed);
        }
    }

    [Fact]
    public void OpenSnapshotDetectsAnEqualSizeAndTimestampReplacement()
    {
        var path = Path.Combine(_temp, "rules.json");
        var original = WriteLegacy(_temp);
        var bytes = File.ReadAllBytes(path);
        using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        Assert.True(WorkerScope.SameFile(handle, path, bytes));
        File.WriteAllText(path + ".next", original.Replace("\"Module\":1", "\"Module\":3"));
        File.SetLastWriteTimeUtc(path + ".next", File.GetLastWriteTimeUtc(handle));
        File.Replace(path + ".next", path, null);
        Assert.Equal(File.GetLastWriteTimeUtc(handle), File.GetLastWriteTimeUtc(path));
        Assert.Equal(bytes.Length, new FileInfo(path).Length);
        Assert.False(WorkerScope.SameFile(handle, path, bytes));
    }

    [Fact]
    public void StartingWithDefaultsOnlyInSplitModeExplainsWhyNothingRan()
    {
        var version = CaptureAssociations(RuleMode.Monitor);
        using (var worker = Open())
            Apply(worker, WorkerAction.Activate, 0, version);
        _environment.SplitFolder = _temp;
        using var restarted = Open(10);
        Assert.Null(restarted.Status().Version);
        Assert.Contains("分工", restarted.Status().Notice);
        Assert.Empty(_environment.Calls);
    }

    [Fact]
    public void SplitCannotActivateOrResumeOnlyDefaultApps()
    {
        var version = CaptureAssociations(RuleMode.Monitor);
        using var worker = Open();
        Apply(worker, WorkerAction.Activate, 0, version);
        Assert.True(RememberedGrants.CanResumeAtLogin(Root, true, OsFamily.Win11));
        Assert.False(RememberedGrants.CanResumeAtLogin(Root, true, OsFamily.Win11, splitDefaults: true));
        _environment.SplitFolder = _temp;
        worker.Tick(At(1100));
        Assert.Null(worker.Status().Version);
        Assert.Contains("分工", Send(worker, WorkerAction.Activate, 1200, version).Error);
        Assert.Empty(_environment.Calls);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("invalid")]
    [InlineData("oversized")]
    [InlineData("duplicate")]
    [InlineData("ambiguous")]
    [InlineData("module")]
    [InlineData("custom")]
    [InlineData("locked")]
    public void SplitRejectsUnknownLegacyOwnership(string kind)
    {
        var original = WriteLegacy(_temp);
        var file = Path.Combine(_temp, "rules.json");
        Assert.True(WorkerScope.Inspect(true, true, _temp).SplitDefaults);
        Assert.Null(WorkerScope.Inspect(true, true, _temp).BlockReason);
        var modified = kind switch
        {
            "invalid" => "[",
            "oversized" => original + new string(' ', LegacyReader.MaxFileBytes),
            "duplicate" => original.Replace("\"Module\":1", "\"Module\":1,\"Module\":1"),
            "ambiguous" => original.Replace("\"Module\":1", "\"module\":3,\"Module\":1"),
            "module" => original.Replace("\"Module\":1", "\"Module\":2"),
            "custom" => original.Replace("DefaultAppRule", "CustomRegistryRule"),
            _ => original
        };
        File.WriteAllText(file, modified);
        if (kind == "missing") File.Delete(file);
        using var held = kind == "locked" ? File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None) : null;
        Assert.NotNull(WorkerScope.Inspect(true, true, _temp).BlockReason);
        Assert.NotNull(WorkerScope.Inspect(true, false, _temp).BlockReason);
        Assert.Null(WorkerScope.Inspect(false, false, _temp).BlockReason);
    }

    [Fact]
    public void EachAssociationTransitionIsReportedWithoutRepeatingUnchangedChecks()
    {
        if (!OperatingSystem.IsWindows()) return;
        var version = CaptureAssociations();
        var choices = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        _environment.InspectRule = rule => !OperatingSystem.IsWindows() ? throw new PlatformNotSupportedException() :
            RegistryInspector.CheckAssociations(RegistryInspector.Targets(rule),
            key =>
            {
                var id = choices.GetValueOrDefault(key, "Wanted");
                if (id == "denied") throw new UnauthorizedAccessException();
                return new(id, id);
            });
        int ms = 0;
        long Check(WorkerEngine engine)
        {
            Apply(engine, WorkerAction.Check, ++ms);
            engine.Tick(At(ms));
            return engine.Status().AlertSequence;
        }
        using (var worker = Open())
        {
            Apply(worker, WorkerAction.Activate, 0, version);
            choices[".png"] = "Private.Viewer";
            Assert.Equal(1, Check(worker));
            choices[".png"] = "PRIVATE.VIEWER";
            Assert.Equal(1, Check(worker));
            choices["https"] = "Private.Browser";
            Assert.Equal(2, Check(worker));
            choices.Remove(".png");
            choices[".pdf"] = "Private.Editor";
            Assert.Equal(3, Check(worker)); // Same count, different affected format.
            choices[".pdf"] = "Private.Another";
            Assert.Equal(4, Check(worker)); // Same format, different handler.
            choices["https"] = "denied";
            Assert.Equal(5, Check(worker));
            Assert.Equal(5, Check(worker));
            choices[".png"] = "Private.Viewer";
            Assert.Equal(6, Check(worker)); // One failed lookup must not mask the others.
            Assert.DoesNotContain("Private", JsonSerializer.Serialize(worker.Status()));
        }
        using var restarted = Open(ms);
        Assert.Equal(0, Check(restarted));
        choices.Remove(".png");
        Assert.Equal(1, Check(restarted));
        choices.Clear();
        Assert.Equal(1, Check(restarted));
        Assert.Equal(8, new ActivityLog(Root).Read().Count);
        var progress = File.ReadAllText(Path.Combine(Root, "checkpoints", version + ".json"));
        Assert.DoesNotContain("Private", progress, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(".pdf", progress);
        Assert.DoesNotContain("https", progress);
        Assert.DoesNotContain("Issues", progress);
        var cache = File.ReadAllText(Path.Combine(Root, "checkpoints", version + ".issues.json"));
        Assert.DoesNotContain("HandlerKey", cache);
        Assert.DoesNotContain("Private", cache, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(".pdf", cache);
        Assert.DoesNotContain("https", cache);
    }

    [Fact]
    public void UnresolvedRuleIsNotRealertedAfterHistoryRollsOverAndWorkerRestarts()
    {
        var version = Capture(RuleMode.Manual, extraManual: 63);
        _environment.DifferentRule = "Manual";
        using (var first = Open())
        {
            Apply(first, WorkerAction.Activate, 0, version);
            Apply(first, WorkerAction.Check, 10);
            first.Tick(At(10));
            Assert.Equal(60, first.Status().Recent.Count);
            Assert.All(first.Status().Recent, item => Assert.True(item.Matches));
        }
        using var worker = Open(20);
        var unresolved = Assert.Single(worker.Status().UnresolvedRules!);
        Apply(worker, WorkerAction.Check, 30);
        worker.Tick(At(30));
        Assert.Equal(unresolved, Assert.Single(worker.Status().UnresolvedRules!));
        Assert.Equal(0, worker.Status().AlertSequence);
        Assert.Single(new ActivityLog(Root).Read());
        _environment.DifferentRule = null;
        Apply(worker, WorkerAction.Check, 40);
        worker.Tick(At(40));
        Assert.Empty(worker.Status().UnresolvedRules!);
        Assert.Equal(2, new ActivityLog(Root).Read().Count);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("stale")]
    [InlineData("damaged")]
    public void UnavailableIssueCacheFallsBackToPreviewEightCheckpoint(string scenario)
    {
        var version = Capture(RuleMode.Manual);
        _environment.DifferentRule = "Manual";
        using (var first = Open())
        {
            Apply(first, WorkerAction.Activate, 0, version);
            Apply(first, WorkerAction.Check, 10);
            first.Tick(At(10));
        }
        var file = Path.Combine(Root, "checkpoints", version + ".issues.json");
        Assert.True(File.Exists(file));
        if (scenario == "missing") File.Delete(file);
        else if (scenario == "damaged") File.WriteAllText(file, "{");
        else
        {
            var snapshot = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(file))!;
            snapshot["Checks"] = 999;
            File.WriteAllText(file, snapshot.ToJsonString());
        }
        Assert.Null(new RuntimeJournal(Root).ReadProgress(version)!.Issues);
        using var next = Open(20);
        Assert.Equal(version, next.Status().Version);
        Assert.Single(next.Status().UnresolvedRules!);
        Apply(next, WorkerAction.Check, 30);
        next.Tick(At(30));
        Assert.Equal(0, next.Status().AlertSequence);
    }

    [Fact]
    public void TimedPauseSurvivesRestartExpiresAndRejectsStaleCommands()
    {
        var version = Capture(RuleMode.Manual);
        using (var worker = Open())
        {
            Apply(worker, WorkerAction.Activate, 0, version);
            var paused = Apply(worker, WorkerAction.PauseHour, 100);
            Assert.True(paused.Paused);
            Assert.Equal(At(3600100), paused.PauseUntilUtc);
        }
        using var resumed = Open(200);
        var revision = resumed.Status().Revision;
        Assert.NotNull(Send(resumed, WorkerAction.Check, 3600099).Error);
        resumed.Tick(At(3600100));
        Assert.False(resumed.Status().Paused);
        Assert.Null(resumed.Status().PauseUntilUtc);
        Assert.NotNull(resumed.Execute(new(WorkerAction.Pause, revision), At(3600110)).Error);
        Apply(resumed, WorkerAction.Check, 3600200);
        resumed.Tick(At(3600210));
        Assert.Single(_environment.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LastLiveEditStopsObservationAndStaysStoppedAfterRestart(bool remove)
    {
        var version = Capture();
        var data = new HandoverStore(Root).Load(version);
        var id = Assert.Single(data.Rules).Id;
        var changed = remove ? RuleBook.Remove(data, id) : RuleBook.SetEnabled(data, id, false);
        var saved = new EditionWriter(Root).Save(changed, version);
        using (var worker = Open())
        {
            Assert.NotNull(worker.Execute(new(WorkerAction.ApplyEdits, worker.Status().Revision, saved)
                { BasedOn = version }, At(0)).Error);
            var live = Apply(worker, WorkerAction.Activate, 1, version);
            var request = new WorkerRequest(WorkerAction.ApplyEdits, live.Revision, saved) { BasedOn = version };
            Assert.NotNull(worker.Execute(request with { Revision = Guid.NewGuid() }, At(2)).Error);
            Assert.NotNull(worker.Execute(request with { BasedOn = saved }, At(3)).Error);
            Assert.NotNull(worker.Execute(request with { Version = version }, At(4)).Error);
            Assert.Equal(version, worker.Status().Version);
            Assert.Null(worker.Execute(request, At(5)).Error);
            Assert.Null(worker.Status().Version);
            Assert.False(worker.Status().ScopeBlocked);
            Assert.All(_environment.Feeds, feed => Assert.True(feed.Closed));
        }
        using var restarted = Open(10);
        Assert.Null(restarted.Status().Version);
        Assert.True(Assert.Single(new HandoverStore(Root).Load(version).Rules).Enabled);
    }

    [Fact]
    public void LockedSelectionRejectsLastEditUntilTheStopCanBeCommitted()
    {
        var version = Capture();
        var data = new HandoverStore(Root).Load(version);
        var empty = new EditionWriter(Root).Save(RuleBook.Remove(data, Assert.Single(data.Rules).Id), version);
        using (var worker = Open())
        {
            var live = Apply(worker, WorkerAction.Activate, 0, version);
            var edit = new WorkerRequest(WorkerAction.ApplyEdits, live.Revision, empty) { BasedOn = version };
            using (File.Open(Path.Combine(Root, "selection.json"), FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var refused = worker.Execute(edit, At(10));
                Assert.Contains("仍在观察", refused.Error);
                Assert.Equal(version, refused.Status!.Version);
                Assert.False(Assert.Single(_environment.Feeds).Closed);
            }
            Assert.Equal(version, new RuntimeJournal(Root).ReadSelection()!.Version);
            var retried = worker.Execute(edit with { Revision = worker.Status().Revision }, At(20));
            Assert.Null(retried.Error);
            Assert.Null(retried.Status!.Version);
            Assert.True(Assert.Single(_environment.Feeds).Closed);
        }
        using var reopened = Open(30);
        Assert.Null(reopened.Status().Version);
    }

    [Fact]
    public void LockedSelectionDoesNotPreventForcedReleaseOnScopeConflict()
    {
        var version = Capture();
        using var worker = Open();
        Apply(worker, WorkerAction.Activate, 0, version);
        using var locked = File.Open(Path.Combine(Root, "selection.json"), FileMode.Open, FileAccess.Read, FileShare.Read);
        _environment.Legacy = true;
        worker.Tick(At(1200));
        Assert.True(worker.Status().ScopeBlocked);
        Assert.Null(worker.Status().Version);
        Assert.True(Assert.Single(_environment.Feeds).Closed);
        Assert.Contains("无法保存退出状态", worker.Status().Notice);
    }

    [Fact]
    public void DisabledRuleDoesNotAppearInThePauseCountdown()
    {
        var version = Capture(withManual: true);
        var data = new HandoverStore(Root).Load(version);
        var id = data.Rules[0].Id;
        var writer = new EditionWriter(Root);
        var disabled = writer.Save(RuleBook.SetEnabled(data, id, false), version);
        using (var worker = Open())
        {
            var live = Apply(worker, WorkerAction.Activate, 0, version);
            var pause = worker.Execute(new(WorkerAction.PauseRule, live.Revision, version, RuleId: id), At(5));
            Assert.Null(pause.Error);
            Assert.Single(pause.Status!.RulePauses!);
            Assert.Null(worker.Execute(new(WorkerAction.ApplyEdits, pause.Status.Revision, disabled)
                { BasedOn = version }, At(10)).Error);
            Assert.Empty(worker.Status().RulePauses!);
        }
        using var reopened = Open(20);
        Assert.Empty(reopened.Status().RulePauses!);
        var enabled = writer.Save(RuleBook.SetEnabled(data, id, true), disabled);
        Assert.Null(reopened.Execute(new(WorkerAction.ApplyEdits, reopened.Status().Revision, enabled)
            { BasedOn = disabled }, At(30)).Error);
        Assert.Equal(At(3600005), Assert.Single(reopened.Status().RulePauses!).Value);
    }

    [Theory]
    [InlineData(10, 10000)]
    [InlineData(20, 29000)]
    public void LiveEditCarriesOnlyUnchangedScheduleDeadlinesAcrossRestart(int interval, int expectedDue)
    {
        var version = Capture(RuleMode.Schedule, withManual: true);
        var data = new HandoverStore(Root).Load(version);
        var changed = RuleBook.SetEnabled(data, data.Rules[1].Id, false);
        changed.Rules[0].IntervalSeconds = interval;
        var saved = new EditionWriter(Root).Save(changed, version);
        using (var worker = Open())
        {
            var live = Apply(worker, WorkerAction.Activate, 0, version);
            Assert.Null(worker.Execute(new(WorkerAction.ApplyEdits, live.Revision, saved)
                { BasedOn = version }, At(9000)).Error);
        }
        using var restarted = Open(9500);
        Assert.Equal(saved, restarted.Status().Version);
        restarted.Tick(At(expectedDue - 1));
        Assert.Empty(_environment.Calls);
        restarted.Tick(At(expectedDue));
        Assert.Equal("Schedule", Assert.Single(_environment.Calls));
    }

    [Fact]
    public void LiveEditPreservesPausesOnlyForSurvivingRules()
    {
        var version = Capture(withManual: true);
        var data = new HandoverStore(Root).Load(version);
        var removed = data.Rules[0].Id;
        var kept = data.Rules[1].Id;
        var saved = new EditionWriter(Root).Save(RuleBook.Remove(data, removed), version);
        using (var worker = Open())
        {
            Apply(worker, WorkerAction.Activate, 0, version);
            foreach (var rule in data.Rules)
                Assert.Null(worker.Execute(new(WorkerAction.PauseRule, worker.Status().Revision, version,
                    RuleId: rule.Id), At(10)).Error);
            var before = Apply(worker, WorkerAction.Pause, 20);
            Assert.Null(worker.Execute(new(WorkerAction.ApplyEdits, before.Revision, saved)
                { BasedOn = version }, At(30)).Error);
            Assert.True(worker.Status().Paused);
            Assert.Equal(kept, Assert.Single(worker.Status().RulePauses!).Key);
            Assert.Equal(0, worker.Status().Watchers);
        }
        using var restarted = Open(40);
        Assert.Equal(saved, restarted.Status().Version);
        Assert.True(restarted.Status().Paused);
        Assert.Equal(At(3600010), Assert.Single(restarted.Status().RulePauses!).Value);
    }

    [Fact]
    public void RemovingLastPreferenceDoesNotActivateSixExcludedAssociations()
    {
        var legacy = Path.Combine(_temp, "old");
        WriteLegacy(legacy);
        _environment.SplitFolder = legacy;
        _environment.Legacy = true;
        var original = Capture();
        var data = new HandoverStore(Root).Load(original);
        var mixed = data with { Rules = [.. data.Rules, .. LegacyReader.Read(legacy).Rules] };
        var writer = new EditionWriter(Root);
        var version = writer.Save(mixed, original);
        var saved = writer.Save(RuleBook.Remove(mixed, Assert.Single(data.Rules).Id), version);
        using var worker = Open();
        var before = Apply(worker, WorkerAction.Activate, 0, version);
        Assert.Equal(6, before.ExcludedDefaults);
        Assert.Null(worker.Execute(new(WorkerAction.ApplyEdits, before.Revision, saved)
            { BasedOn = version }, At(20)).Error);
        Assert.Null(worker.Status().Version);
        Assert.False(worker.Status().ScopeBlocked);
        Assert.Equal(0, worker.Status().Watchers);
        worker.Tick(At(1000));
        Assert.DoesNotContain(_environment.Calls, name => name != "Monitor");
    }

    [Fact]
    public void PauseOneRuleSurvivesGlobalPauseAndRestartWithoutAlteringVersion()
    {
        var version = Capture(withManual: true);
        var archive = new HandoverStore(Root);
        var rule = archive.Load(version).Rules[0];
        using (var worker = Open())
        {
            var state = Apply(worker, WorkerAction.Activate, 0, version);
            Assert.NotNull(worker.Execute(new(WorkerAction.PauseRule, state.Revision, "stale", RuleId: rule.Id), At(5)).Error);
            Assert.NotNull(worker.Execute(new(WorkerAction.PauseRule, state.Revision, version, RuleId: Guid.NewGuid()), At(5)).Error);
            Assert.Null(worker.Execute(new(WorkerAction.PauseRule, state.Revision, version, RuleId: rule.Id), At(10)).Error);
            Assert.Equal(At(3600010), worker.Status().RulePauses![rule.Id]);
            Apply(worker, WorkerAction.Pause, 50);
        }
        using var resumed = Open(60);
        Apply(resumed, WorkerAction.Resume, 70);
        Assert.Single(resumed.Status().RulePauses!);
        Apply(resumed, WorkerAction.Check, 100);
        resumed.Tick(At(1000));
        Assert.Equal(["Manual"], _environment.Calls);
        resumed.Tick(At(3600010));
        resumed.Tick(At(3601010));
        Assert.Empty(resumed.Status().RulePauses!);
        Assert.Contains("Monitor", _environment.Calls);
        Assert.Null(archive.Load(version).Rules[0].PausedUntilUtc);
    }

    [Fact]
    public void ResumeCancelsOnlyChosenImportedPauses()
    {
        var version = Capture(RuleMode.Manual, globalPause: 60000, rulePause: 80000);
        using var worker = Open();
        Apply(worker, WorkerAction.Activate, 0, version);
        var state = Apply(worker, WorkerAction.Resume, 100);
        Assert.False(state.Paused);
        Assert.NotNull(Send(worker, WorkerAction.Check, 200).Error);
        var id = Assert.Single(state.RulePauses!).Key;
        Assert.Null(worker.Execute(new(WorkerAction.ResumeRule, state.Revision, version, RuleId: id), At(300)).Error);
        Apply(worker, WorkerAction.Check, 400);
        worker.Tick(At(500));
        Assert.Single(_environment.Calls);
        var original = new HandoverStore(Root).Load(version);
        Assert.Equal(At(60000), original.Settings!.PauseUntilUtc);
        Assert.Equal(At(80000), original.Rules[0].PausedUntilUtc);
    }

    [Fact]
    public void ActivityRecordsTransitionsInsteadOfEveryInspection()
    {
        var version = Capture(RuleMode.Manual);
        using var worker = Open();
        Apply(worker, WorkerAction.Activate, 0, version);
        foreach (int t in new[] { 10, 20, 30, 40, 50 })
        {
            _environment.FailInspection = t is 20 or 30;
            Apply(worker, WorkerAction.Check, t);
            worker.Tick(At(t));
        }
        Assert.Equal(5, worker.Status().Checks);
        Assert.Equal(1L, worker.Status().AlertSequence);
        Assert.Equal(At(20), worker.Status().LastAlert?.CheckedUtc);
        var log = new ActivityLog(Root).Read();
        Assert.Equal(2, log.Count);
        Assert.Single(log, item => item.Success);
    }

    [Fact]
    public void FirstDifferenceSurvivesNormalChecksAndPauseWithoutRepeatedAlerts()
    {
        var version = Capture(RuleMode.Manual, extraManual: 63);
        using var worker = Open();
        Apply(worker, WorkerAction.Activate, 0, version);
        _environment.DifferentRule = "Manual";
        Apply(worker, WorkerAction.Check, 10);
        worker.Tick(At(10));
        var status = worker.Status();
        Assert.Equal(64L, status.Checks);
        Assert.All(status.Recent, entry => Assert.True(entry.Matches));
        Assert.Equal(1L, status.AlertSequence);
        Assert.Equal("Manual", status.LastAlert?.RuleName);
        Assert.Equal(status.LastAlert, Apply(worker, WorkerAction.PauseHour, 20).LastAlert);
        Assert.Equal(1L, Apply(worker, WorkerAction.Resume, 30).AlertSequence);
        Apply(worker, WorkerAction.Check, 40);
        worker.Tick(At(40));
        Assert.Equal(1L, worker.Status().AlertSequence);
        Assert.Equal(status.LastAlert, worker.Status().LastAlert);
        var other = Apply(worker, WorkerAction.Activate, 50, Capture());
        Assert.Null(other.LastAlert);
        Assert.Equal(0L, other.AlertSequence);
    }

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
        var previous = worker.Status().Revision;
        var current = Apply(worker, WorkerAction.Status, 3000);
        Assert.NotEqual(previous, current.Revision);
        Assert.Empty(current.RulePauses!);
        Apply(worker, WorkerAction.Check, 3000);
        worker.Tick(At(3000));
        Assert.Equal("Manual", Assert.Single(_environment.Calls));
    }

    [Fact]
    public void ExpiryBeforeTickRejectsOldRevisionAndRetainsPendingEligibleManualChecks()
    {
        var version = Capture(RuleMode.Manual, rulePause: 1000, extraManual: 66);
        using var worker = Open();
        Apply(worker, WorkerAction.Activate, 0, version);
        var queued = Apply(worker, WorkerAction.Check, 900);
        worker.Tick(At(950));
        Assert.Equal(64L, worker.Status().Checks);
        var stale = worker.Execute(new(WorkerAction.Check, queued.Revision), At(1000));
        Assert.NotNull(stale.Error);
        Assert.NotEqual(queued.Revision, stale.Status!.Revision);
        worker.Tick(At(1010));
        Assert.Equal(66, _environment.Calls.Distinct().Count());
        Assert.DoesNotContain("Manual", _environment.Calls);
        Assert.Equal(stale.Status.Revision, worker.Status().Revision);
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
