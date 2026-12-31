using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using EverDefault.Core.Model;

namespace EverDefault.Next.Tests;

// Only the current-user DPAPI round trip is native. All settings, processes,
// notifications and version trees belong to a fresh in-memory or temporary fixture.
[SupportedOSPlatform("windows")]
public sealed class RememberedGrantsTests : IDisposable
{
    // Sandboxed local processes can lack a usable user profile. CI must still
    // exercise all the grants and fail if the native protector is unavailable.
    private static readonly string? SkipReason = GetSkipReason();

    private static string? GetSkipReason()
    {
        if (!OperatingSystem.IsWindows()) return "Remembered approvals require Windows DPAPI.";
        if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true" ||
            Environment.GetEnvironmentVariable("CI") == "true") return null;
        try
        {
            byte[] sample = [1, 2, 3];
            var encoded = UserDataProtection.Transform(sample, protect: true);
            Assert.Equal(sample, UserDataProtection.Transform(encoded, protect: false));
            return null;
        }
        catch (InvalidOperationException)
        {
            return "Windows DPAPI is unavailable in this local test profile.";
        }
    }

    private sealed class WindowsFactAttribute : FactAttribute
    {
        public WindowsFactAttribute() => Skip = SkipReason;
    }

    private sealed class WindowsTheoryAttribute : TheoryAttribute
    {
        public WindowsTheoryAttribute() => Skip = SkipReason;
    }

    private sealed class Fixture : IRuntimeEnvironment, IValueStore, IChangeFeed
    {
        public Dictionary<string, string> Data { get; } = [];
        public int Attempts { get; private set; }
        public bool DenyWrite { get; set; }
        public Action? AfterWrite { get; set; }
        public bool Writable { get; set; } = true;
        public bool LegacyRunning { get; set; }
        public string? SplitFolder { get; set; }
        public Guid ScopeRevision { get; set; }
        public WorkerScope Scope => WorkerScope.Inspect(LegacyRunning, SplitFolder != null, SplitFolder)
            with { ScopeRevision = ScopeRevision };
        public OsFamily SystemVersion => OsFamily.Win11;
        public IValueStore? Values => Writable ? this : null;
        public ProtectedValue Read(ValueTarget target) => new(true, "String", Data.GetValueOrDefault(target.Name, "original"));
        public bool TryReplace(ValueTarget target, ProtectedValue expected, ProtectedValue desired)
        {
            Attempts++;
            if (DenyWrite || Read(target) != expected || desired.Data == null) return false;
            Data[target.Name] = desired.Data;
            AfterWrite?.Invoke();
            return true;
        }
        public Inspection Inspect(RuleBase rule, IReadOnlyList<BaselineRecord> baselines) =>
            rule is CustomRegistryRule setting
                ? new(true, Data.GetValueOrDefault(setting.ValueName, "original") == setting.ExpectedData, "fixture")
                : new(true, false, "unmatched association");
        public Action<Guid>? Notify { get; private set; }
        public IChangeFeed Subscribe(Action<Guid> notify) { Notify = notify; return this; }
        public int ActiveCount { get; private set; }
        public int FallbackCount => 0;
        public void Configure(IEnumerable<RuleBase> rules) => ActiveCount = rules.Count();
        public void Dispose() { }
    }

    private readonly Fixture _env = new();
    private readonly string _folder = Directory.CreateTempSubdirectory("edn-grants-").FullName;
    private string Root => Path.Combine(_folder, "runtime");
    private string Selection => Path.Combine(Root, "selection.json");
    private static readonly DateTime Start = new(2032, 8, 1, 10, 0, 0, DateTimeKind.Utc);
    public void Dispose() => Directory.Delete(_folder, true);

    private static CustomRegistryRule Preference(string name = "Theme", RuleMode mode = RuleMode.Monitor) => new()
    {
        Name = name, Mode = mode, IntervalSeconds = 10, Action = RuleAction.Restore, OnMismatch = RuleAction.Restore,
        KeyPatterns = [@"HKCU\Software\Example\Editor"], ValueName = name, MatchType = ValueMatchType.Exact,
        ExpectedKind = "String", ExpectedData = "dark"
    };

    private string Save(params RuleBase[] rules) => new EditionWriter(Root).Save(RuleBook.New() with { Rules = rules });
    private WorkerEngine Open(int seconds = 0, string mode = "用户进程") =>
        new(Root, _env, mode, Start.AddSeconds(seconds));

    private static WorkerReply Send(WorkerEngine engine, WorkerAction action, string version,
        Guid id = default, int seconds = 0) =>
        engine.Execute(new(action, engine.Status().Revision, version, RuleId: id), Start.AddSeconds(seconds));

    private static ProtectionStatus Apply(WorkerEngine engine, WorkerAction action, string version,
        Guid id = default, int seconds = 0)
    {
        var reply = Send(engine, action, version, id, seconds);
        Assert.Null(reply.Error);
        return Assert.IsType<ProtectionStatus>(reply.Status?.Protection);
    }

    private static void AssertOnly(WorkerEngine engine, Guid id)
    {
        var state = engine.Status().Protection!;
        Assert.Equal(id, Assert.Single(state.Armed));
        Assert.Equal(id, Assert.Single(state.Remembered));
    }

    private void AssertInactive(WorkerEngine engine)
    {
        var state = engine.Status().Protection!;
        Assert.Empty(state.Armed);
        Assert.Empty(state.Remembered);
        Assert.False(RememberedGrants.CanResume(Root));
    }

    [WindowsFact]
    public void RejectedLastEditRevokesProtectionEvenIfSelectionIsLocked()
    {
        var setting = Preference();
        var version = Save(setting);
        var empty = new EditionWriter(Root).Save(RuleBook.New(), version);
        using (var worker = Open())
        {
            Apply(worker, WorkerAction.Activate, version);
            Apply(worker, WorkerAction.ProtectRemembered, version, setting.Id);
            AssertOnly(worker, setting.Id);
            using (File.Open(Selection, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var result = worker.Execute(new(WorkerAction.ApplyEdits, worker.Status().Revision, empty)
                    { BasedOn = version }, Start.AddSeconds(1));
                Assert.NotNull(result.Error);
                Assert.Equal(version, result.Status!.Version);
            }
            AssertInactive(worker);
        }
        _env.Data["Theme"] = "external";
        using var restarted = Open(2);
        AssertInactive(restarted);
        Assert.Equal("external", _env.Data["Theme"]);
        Assert.Equal(1, restarted.Status().Protection!.Pending);
    }

    [WindowsFact]
    public void SplitRestartRestoresOnlyApprovedPreferencesAndRevokesOnConflictingRules()
    {
        var setting = Preference();
        var folder = Path.Combine(_folder, "legacy");
        var original = WorkerEngineTests.WriteLegacy(folder);
        _env.SplitFolder = folder;
        _env.LegacyRunning = true;
        var version = Save([setting, .. LegacyReader.Read(folder).Rules]);
        using (var first = Open())
        {
            Apply(first, WorkerAction.Activate, version);
            Apply(first, WorkerAction.ProtectRemembered, version, setting.Id);
            AssertOnly(first, setting.Id);
        }
        _env.Data["Theme"] = "external";
        Assert.True(RememberedGrants.CanResumeAtLogin(Root, true, OsFamily.Win11, splitDefaults: true));
        using (var next = Open(5))
        {
            AssertOnly(next, setting.Id);
            Assert.Equal(6, next.Status().ExcludedDefaults);
            Assert.Single(next.Status().Recent.Select(o => o.RuleId).Distinct());
            Assert.Equal("dark", _env.Data["Theme"]);
            Assert.Equal(original, File.ReadAllText(Path.Combine(folder, "rules.json")));
        }
        File.WriteAllText(Path.Combine(folder, "rules.json"), original.Replace("DefaultAppRule", "CustomRegistryRule"));
        _env.Data["Theme"] = "changed";
        using var blocked = Open(10);
        AssertInactive(blocked);
        Assert.Null(blocked.Status().Version);
        Assert.Equal("changed", _env.Data["Theme"]);
    }

    [WindowsTheory]
    [InlineData("disabled")]
    [InlineData("switched-back")]
    [InlineData("edited-selection")]
    public void SavedConsentDoesNotCrossAnOfflineOwnershipChange(string change)
    {
        var setting = Preference();
        var version = Save(setting);
        _env.SplitFolder = Path.Combine(_folder, "legacy");
        _env.ScopeRevision = Guid.NewGuid();
        using (var first = Open())
        {
            Apply(first, WorkerAction.Activate, version);
            Apply(first, WorkerAction.ProtectRemembered, version, setting.Id);
            AssertOnly(first, setting.Id);
        }
        Assert.True(RememberedGrants.CanResumeAtLogin(Root, false, OsFamily.Win11, true, _env.ScopeRevision));
        if (change == "disabled") _env.SplitFolder = null;
        else _env.ScopeRevision = Guid.NewGuid();
        if (change == "edited-selection")
        {
            // A modified plain-text selection cannot rebind the sealed consent.
            var selected = JsonNode.Parse(File.ReadAllText(Selection))!;
            selected["Scope"]!["ScopeRevision"] = _env.ScopeRevision;
            File.WriteAllText(Selection, selected.ToJsonString());
        }
        _env.Data["Theme"] = "external";
        int attempts = _env.Attempts;
        Assert.False(RememberedGrants.CanResumeAtLogin(Root, true, OsFamily.Win11,
            _env.SplitFolder != null, _env.ScopeRevision));
        using var next = Open(5);
        AssertInactive(next);
        Assert.Equal(attempts, _env.Attempts);
        Assert.Equal("external", _env.Data["Theme"]);
        if (change != "edited-selection")
        {
            Assert.Null(next.Status().Version);
            Assert.True(next.Status().ScopeBlocked);
        }
    }

    [WindowsFact]
    public void OnlyExplicitApprovalsSurviveRestartAndTheOriginalRemainsUndoable()
    {
        Assert.False(RememberedGrants.CanResume(Root));
        Assert.False(Directory.Exists(Root));
        var permanent = Preference();
        var session = Preference("Layout");
        var once = Preference("Language", RuleMode.Manual);
        var version = Save(permanent, session, once);
        var rules = Path.Combine(Root, "versions", version, "data", "rules.json");
        var original = File.ReadAllBytes(rules);
        using (var worker = Open())
        {
            Apply(worker, WorkerAction.Activate, version);
            Apply(worker, WorkerAction.Protect, version, session.Id);
            Apply(worker, WorkerAction.RepairOnce, version, once.Id);
            Assert.False(RememberedGrants.CanResume(Root));
            Assert.False(JsonNode.Parse(File.ReadAllText(Selection))!.AsObject().ContainsKey("Grants"));
            var state = Apply(worker, WorkerAction.ProtectRemembered, version, permanent.Id);
            Assert.Equal(permanent.Id, Assert.Single(state.Remembered));
            Assert.Contains(session.Id, state.Armed);
            Assert.DoesNotContain(once.Id, state.Armed);
        }
        Assert.True(RememberedGrants.CanResume(Root));
        var json = File.ReadAllText(Selection);
        Assert.DoesNotContain(permanent.Id.ToString(), json, StringComparison.OrdinalIgnoreCase);
        Assert.NotEmpty(Convert.FromBase64String(JsonNode.Parse(json)!["Grants"]!.GetValue<string>()));

        foreach (var name in new[] { "Theme", "Layout", "Language" }) _env.Data[name] = "external";
        using var restarted = Open(2);
        AssertOnly(restarted, permanent.Id);
        Assert.Equal("dark", _env.Data["Theme"]);
        Assert.Equal("external", _env.Data["Layout"]);
        Assert.Equal("external", _env.Data["Language"]);
        Assert.Equal(original, File.ReadAllBytes(rules));
        Apply(restarted, WorkerAction.Undo, version, seconds: 2);
        Assert.Equal("original", _env.Data["Theme"]);
        Assert.Equal("external", _env.Data["Layout"]);
        AssertInactive(restarted);
    }

    [WindowsFact]
    public void UpgradeAndForgetArePerRuleAndDiscardStaleRequests()
    {
        var first = Preference();
        var second = Preference("Layout");
        var version = Save(first, second);
        using (var engine = Open())
        {
            Apply(engine, WorkerAction.Activate, version);
            var stale = engine.Status().Revision;
            Apply(engine, WorkerAction.Protect, version, first.Id);
            Assert.NotNull(engine.Execute(new(WorkerAction.ProtectRemembered, stale, version, RuleId: first.Id), Start).Error);
            Assert.False(RememberedGrants.CanResume(Root));
            Apply(engine, WorkerAction.ProtectRemembered, version, first.Id);
            var both = Apply(engine, WorkerAction.ProtectRemembered, version, second.Id);
            Assert.Equal(2, both.Remembered.Length);
            Assert.NotNull(Send(engine, WorkerAction.ForgetRule, "other", first.Id).Error);
            Assert.NotNull(engine.Execute(new(WorkerAction.ForgetRule, stale, version, RuleId: first.Id), Start).Error);
            Assert.Equal(2, engine.Status().Protection!.Remembered.Length);
            Apply(engine, WorkerAction.ForgetRule, version, first.Id);
            AssertOnly(engine, second.Id);
        }
        _env.Data["Theme"] = _env.Data["Layout"] = "external";
        using (var restarted = Open(1))
        {
            AssertOnly(restarted, second.Id);
            Assert.Equal("external", _env.Data["Theme"]);
            Assert.Equal("dark", _env.Data["Layout"]);
            Apply(restarted, WorkerAction.ForgetRule, version, second.Id, 1);
            AssertInactive(restarted);
        }
        using var final = Open(2);
        AssertInactive(final);
    }

    [WindowsTheory]
    [InlineData(WorkerAction.Pause)]
    [InlineData(WorkerAction.PauseHour)]
    [InlineData(WorkerAction.PauseRule)]
    [InlineData(WorkerAction.Disarm)]
    [InlineData(WorkerAction.Stop)]
    [InlineData(WorkerAction.ReturnToLegacy)]
    [InlineData(WorkerAction.Undo)]
    [InlineData(WorkerAction.KeepChanges)]
    public void ExplicitBoundaryForgetsAcrossRestart(WorkerAction action)
    {
        var rule = Preference();
        var version = Save(rule);
        using (var worker = Open())
        {
            Apply(worker, WorkerAction.Activate, version);
            Apply(worker, WorkerAction.ProtectRemembered, version, rule.Id);
            Assert.True(RememberedGrants.CanResume(Root));
            Apply(worker, action, version, action == WorkerAction.PauseRule ? rule.Id : Guid.Empty);
            AssertInactive(worker);
            if (action == WorkerAction.PauseRule) Apply(worker, WorkerAction.ResumeRule, version, rule.Id);
            if (action == WorkerAction.Pause) Apply(worker, WorkerAction.Resume, version);
        }
        var before = _env.Attempts;
        _env.Data["Theme"] = "external";
        using var restart = Open(3601);
        restart.Tick(Start.AddSeconds(3602));
        AssertInactive(restart);
        Assert.Equal(before, _env.Attempts);
    }

    [WindowsFact]
    public void RestoringAnOldSelectionFileDoesNotRestoreRevokedConsent()
    {
        var rule = Preference();
        var version = Save(rule);
        _env.Data["Theme"] = "dark";
        byte[] previous;
        using (var worker = Open())
        {
            Apply(worker, WorkerAction.Activate, version);
            Apply(worker, WorkerAction.ProtectRemembered, version, rule.Id);
            Assert.True(RememberedGrants.CanResume(Root));
            previous = File.ReadAllBytes(Selection);
            Apply(worker, WorkerAction.Disarm, version);
            AssertInactive(worker);
        }
        File.WriteAllBytes(Selection, previous);
        Assert.False(RememberedGrants.CanResume(Root));
        _env.Data["Theme"] = "external";
        using var restart = Open(2);
        restart.Tick(Start.AddSeconds(3));
        AssertInactive(restart);
        Assert.Equal(0, _env.Attempts);
    }

    [WindowsFact]
    public void AReaderHoldingTheSelectionFileCannotPreventRevocation()
    {
        var rule = Preference();
        var version = Save(rule);
        _env.Data["Theme"] = "dark";
        using (var worker = Open())
        {
            Apply(worker, WorkerAction.Activate, version);
            Apply(worker, WorkerAction.ProtectRemembered, version, rule.Id);
            Assert.True(RememberedGrants.CanResume(Root));
            // A reader that omits FileShare.Delete prevents replacing selection.json.
            // The independent grant generation must still become unusable.
            using (File.Open(Selection, FileMode.Open, FileAccess.Read, FileShare.Read))
                Send(worker, WorkerAction.Disarm, version);
            AssertInactive(worker);
        }
        _env.Data["Theme"] = "external";
        using var restart = Open(2);
        AssertInactive(restart);
        Assert.Equal(0, _env.Attempts);
    }

    [WindowsFact]
    public void AReaderHoldingTheEpochCannotKeepAForgottenGrantAlive()
    {
        var first = Preference();
        var second = Preference("Layout");
        var version = Save(first, second);
        _env.Data["Theme"] = _env.Data["Layout"] = "dark";
        using (var worker = Open())
        {
            Apply(worker, WorkerAction.Activate, version);
            Apply(worker, WorkerAction.ProtectRemembered, version, first.Id);
            Apply(worker, WorkerAction.ProtectRemembered, version, second.Id);
            // Publishing a subset must replace the epoch. A concurrent reader
            // can prevent both that replacement and the subsequent deletion.
            using (File.Open(Path.Combine(Root, "grant-epoch.json"), FileMode.Open, FileAccess.Read, FileShare.Read))
                Assert.NotNull(Send(worker, WorkerAction.ForgetRule, version, first.Id).Error);
            AssertInactive(worker);
        }
        _env.Data["Theme"] = _env.Data["Layout"] = "external";
        using var restarted = Open(2);
        AssertInactive(restarted);
        Assert.Equal(0, _env.Attempts);
    }

    [WindowsTheory]
    [InlineData(WorkerAction.Disarm)]
    [InlineData(WorkerAction.ForgetRule)]
    [InlineData(WorkerAction.Stop)]
    [InlineData(WorkerAction.ReturnToLegacy)]
    public void LockedSelectionAndEpochCannotReviveConsentAfterRestart(WorkerAction action)
    {
        var first = Preference();
        var second = Preference("Layout");
        var version = Save(first, second);
        var epoch = Path.Combine(Root, "grant-epoch.json");
        var revoked = Path.Combine(Root, "grant-revoked.json");
        _env.Data["Theme"] = _env.Data["Layout"] = "dark";
        using (var worker = Open())
        {
            Apply(worker, WorkerAction.Activate, version);
            Apply(worker, WorkerAction.ProtectRemembered, version, first.Id);
            Apply(worker, WorkerAction.ProtectRemembered, version, second.Id);
            Assert.True(RememberedGrants.CanResume(Root));
            var oldSelection = File.ReadAllBytes(Selection);
            var oldEpoch = File.ReadAllBytes(epoch);
            using (File.Open(Selection, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (File.Open(epoch, FileMode.Open, FileAccess.Read, FileShare.Read))
                Send(worker, action, version, action == WorkerAction.ForgetRule ? first.Id : Guid.Empty);
            Assert.Equal(oldSelection, File.ReadAllBytes(Selection));
            Assert.Equal(oldEpoch, File.ReadAllBytes(epoch));
            Assert.True(File.Exists(revoked));
            AssertInactive(worker);
        }
        _env.Data["Theme"] = "external";
        using (var restarted = Open(2))
        {
            AssertInactive(restarted);
            Assert.Equal(0, _env.Attempts);
            // Re-authorizing one rule must not reactivate the other one.
            Apply(restarted, WorkerAction.ProtectRemembered, version, second.Id, 2);
            AssertOnly(restarted, second.Id);
            Assert.False(File.Exists(revoked));
            Assert.True(RememberedGrants.CanResume(Root));
        }
        _env.Data["Layout"] = "external";
        using var final = Open(3);
        AssertOnly(final, second.Id);
        Assert.Equal("external", _env.Data["Theme"]);
        Assert.Equal("dark", _env.Data["Layout"]);
        Assert.Equal(1, _env.Attempts);
    }

    [WindowsTheory]
    [InlineData(WorkerAction.Undo)]
    [InlineData(WorkerAction.KeepChanges)]
    public void ChangedUndoBatchDoesNotLeaveASessionGrantRunning(WorkerAction action)
    {
        var rule = Preference();
        var version = Save(rule);
        using var worker = Open();
        Apply(worker, WorkerAction.Activate, version);
        Apply(worker, WorkerAction.ProtectRemembered, version, rule.Id);
        var journal = new RepairJournal(Root);
        journal.Forget(Assert.Single(journal.Pending()).Target);
        Assert.NotNull(Send(worker, action, version).Error);
        AssertInactive(worker);
        _env.Data["Theme"] = "external";
        worker.Tick(Start.AddSeconds(1));
        Assert.Equal("external", _env.Data["Theme"]);
        Assert.Equal(1, _env.Attempts);
    }

    [WindowsFact]
    public void DamagedJournalAfterWriteCannotRearmOrPublishConsent()
    {
        var rule = Preference();
        var version = Save(rule);
        var journal = Path.Combine(Root, "repairs.json");
        byte[] original = [];
        _env.AfterWrite = () =>
        {
            original = File.ReadAllBytes(journal);
            File.WriteAllText(journal, "damaged");
        };
        using (var worker = Open())
        {
            Apply(worker, WorkerAction.Activate, version);
            Assert.NotNull(Send(worker, WorkerAction.ProtectRemembered, version, rule.Id).Error);
            Assert.True(worker.Status().Protection!.JournalFault);
            Assert.False(Assert.Single(worker.Status().Recent).Success);
            AssertInactive(worker);
        }
        // Even if the journal becomes readable again, authorization failed.
        _env.AfterWrite = null;
        File.WriteAllBytes(journal, original);
        _env.Data["Theme"] = "external";
        using var restarted = Open(2);
        AssertInactive(restarted);
        Assert.Equal(1, _env.Attempts);
        Assert.Single(new RepairJournal(Root).Pending());
    }

    [WindowsFact]
    public void MovingTheEntireProfileDoesNotTransferPermission()
    {
        var rule = Preference();
        var version = Save(rule);
        _env.Data["Theme"] = "dark";
        using (var worker = Open())
        {
            Apply(worker, WorkerAction.Activate, version);
            Apply(worker, WorkerAction.ProtectRemembered, version, rule.Id);
            Assert.True(RememberedGrants.CanResume(Root));
        }
        var moved = Path.Combine(_folder, "other-runtime");
        Directory.Move(Root, moved);
        Assert.False(RememberedGrants.CanResume(moved));
        _env.Data["Theme"] = "external";
        using var restart = new WorkerEngine(moved, _env, "用户进程", Start.AddSeconds(2));
        Assert.Empty(restart.Status().Protection!.Armed);
        Assert.Equal(0, _env.Attempts);
    }

    [WindowsFact]
    public void SelectingAnotherVersionForgetsEvenWhenTheRuleIdIsReused()
    {
        var rule = Preference();
        _env.Data["Theme"] = "dark";
        var first = Save(rule);
        rule.ExpectedData = "light";
        var second = Save(rule);
        using (var worker = Open())
        {
            Apply(worker, WorkerAction.Activate, first);
            Apply(worker, WorkerAction.ProtectRemembered, first, rule.Id);
            Apply(worker, WorkerAction.Activate, second);
            AssertInactive(worker);
            Apply(worker, WorkerAction.Activate, first);
        }
        _env.Data["Theme"] = "external";
        using var restarted = Open(1);
        AssertInactive(restarted);
        Assert.Equal(0, _env.Attempts);
    }

    [WindowsFact]
    public void ManualReadOnlyAndDefaultAppRulesCannotBeRemembered()
    {
        var manual = Preference(mode: RuleMode.Manual);
        var observer = Preference("Layout");
        observer.Action = observer.OnMismatch = RuleAction.LogOnly;
        var browser = new DefaultAppRule { Protocols = ["https"], ProtocolProgId = "Demo.Browser" };
        var version = Save(manual, observer, browser);
        using var worker = Open();
        Apply(worker, WorkerAction.Activate, version);
        foreach (var id in new[] { manual.Id, observer.Id, browser.Id, Guid.Empty, Guid.NewGuid() })
            Assert.NotNull(Send(worker, WorkerAction.ProtectRemembered, version, id).Error);
        AssertInactive(worker);
        Assert.Equal(0, _env.Attempts);
    }

    [WindowsFact]
    public void ScheduledRestoreRetainsTheOriginalDeadline()
    {
        var scheduled = Preference(mode: RuleMode.Schedule);
        var version = Save(scheduled);
        using (var engine = Open())
        {
            Apply(engine, WorkerAction.Activate, version);
            Apply(engine, WorkerAction.ProtectRemembered, version, scheduled.Id);
        }
        using var restart = Open(4);
        AssertOnly(restart, scheduled.Id);
        restart.Tick(Start.AddSeconds(9));
        Assert.Equal(0, _env.Attempts);
        restart.Tick(Start.AddSeconds(10));
        Assert.Equal("dark", _env.Data["Theme"]);
        Assert.Equal(1, _env.Attempts);
    }

    [WindowsTheory]
    [InlineData(true, true, "用户进程")]
    [InlineData(false, false, "用户进程")]
    [InlineData(false, false, "Windows 服务")]
    public void LegacyOrReadOnlyContextNeverWritesOnRestart(bool legacy, bool writable, string mode)
    {
        var rule = Preference();
        var version = Save(rule);
        _env.Data["Theme"] = "dark";
        using (var worker = Open())
        {
            Apply(worker, WorkerAction.Activate, version);
            Apply(worker, WorkerAction.ProtectRemembered, version, rule.Id);
        }
        _env.Data["Theme"] = "external";
        _env.LegacyRunning = legacy;
        _env.Writable = writable;
        using var restart = Open(2, mode);
        restart.Tick(Start.AddSeconds(3));
        Assert.Empty(restart.Status().Protection!.Armed);
        Assert.Equal(0, _env.Attempts);
        if (legacy) AssertInactive(restart);
    }

    [WindowsTheory]
    [InlineData("unreadable")]
    [InlineData("overrides")]
    [InlineData("changedVersion")]
    [InlineData("paused")]
    [InlineData("invalidArchive")]
    public void InvalidOrMisplacedApprovalCannotAuthorizeWrites(string scenario)
    {
        var rule = Preference();
        var version = Save(rule);
        _env.Data["Theme"] = "dark";
        using (var engine = Open())
        {
            Apply(engine, WorkerAction.Activate, version);
            Apply(engine, WorkerAction.ProtectRemembered, version, rule.Id);
        }
        var selection = JsonNode.Parse(File.ReadAllText(Selection))!.AsObject();
        switch (scenario)
        {
            case "unreadable":
                selection["Grants"] = Convert.ToBase64String("invalid fixture"u8);
                break;
            case "overrides":
                selection["Overrides"] = new JsonObject { ["Global"] = null, ["Rules"] = new JsonObject() };
                break;
            case "changedVersion":
                rule.ExpectedData = "light";
                selection["Version"] = Save(rule);
                break;
            case "paused":
                selection["Paused"] = true;
                break;
            case "invalidArchive":
                File.WriteAllText(Path.Combine(Root, "versions", version, "data", "rules.json"), "[]");
                break;
        }
        File.WriteAllText(Selection, selection.ToJsonString());
        Assert.False(RememberedGrants.CanResume(Root));
        _env.Data["Theme"] = "external";
        using var restart = Open(2);
        restart.Tick(Start.AddSeconds(3));
        Assert.Empty(restart.Status().Protection!.Armed);
        Assert.Equal(0, _env.Attempts);
    }

    [WindowsFact]
    public void AFailedAutomaticRepairDoesNotRearmOnTheNextLaunch()
    {
        var rule = Preference();
        var version = Save(rule);
        _env.Data["Theme"] = "dark";
        using (var engine = Open())
        {
            Apply(engine, WorkerAction.Activate, version);
            Apply(engine, WorkerAction.ProtectRemembered, version, rule.Id);
            engine.Tick(Start);
            _env.DenyWrite = true;
            _env.Data["Theme"] = "external";
            _env.Notify!(rule.Id);
            engine.Tick(Start.AddMilliseconds(100));
            engine.Tick(Start.AddMilliseconds(500));
            Assert.Equal(1, _env.Attempts);
            AssertInactive(engine);
        }
        _env.DenyWrite = false;
        using var restart = Open(1);
        AssertInactive(restart);
        Assert.Equal("external", _env.Data["Theme"]);
        Assert.Equal(1, _env.Attempts);
    }
}
