using System.Collections.Concurrent;
using EverDefault.Core.Model;

namespace EverDefault.Next;

// Only the host loop mutates the plan. Native callbacks put IDs into a per-plan
// set. They never touch the scheduler, call the UI or run a registry check.
internal sealed class ObservationSession : IDisposable
{
    private readonly PreviewData _data;
    private readonly IRuntimeEnvironment _environment;
    private readonly ActiveProtection _protection;
    private readonly ActivityLog _activity;
    private readonly Guid _observationId = Guid.NewGuid();
    public bool SplitDefaults { get; }
    private readonly HashSet<Guid> _excluded;
    private readonly Dictionary<Guid, UnresolvedCheck> _unresolved = [];
    private IReadOnlyDictionary<Guid, DateTime> _rulePauses = new Dictionary<Guid, DateTime>();
    private readonly RuleScheduler _scheduler = new();
    private readonly Dictionary<Guid, BaselineRecord[]> _baselines;
    private readonly Queue<Observation> _recent = new();
    private readonly Queue<Guid> _manual = new();
    private Dictionary<Guid, RuleBase> _rules = [];
    private ConcurrentDictionary<Guid, byte> _changed = new();
    private IChangeFeed? _feed;
    private DateTime _nextBoundary, _reconcile;
    private bool _paused;
    private int _monitored, _scheduled, _manualCount;
    private long _checks, _alertSequence;
    private Observation? _lastAlert;
    public string Version { get; }
    public bool Dirty { get; private set; }
    public bool UserPaused { get; private set; }
    public string? Warning { get; private set; }

    public ObservationSession(string version, PreviewData data, Progress? progress,
        IRuntimeEnvironment environment, bool paused, DateTime now, ActiveProtection protection, ActivityLog activity,
        ObservationSession? previous = null, bool splitDefaults = false)
    {
        Version = version;
        SplitDefaults = splitDefaults;
        _excluded = splitDefaults ? data.Rules.OfType<DefaultAppRule>().Select(r => r.Id).ToHashSet() : [];
        _data = data;
        _environment = environment;
        _protection = protection;
        _activity = activity;
        _baselines = data.Baselines.GroupBy(b => b.RuleId).ToDictionary(g => g.Key, g => g.ToArray());
        if (progress != null)
        {
            _checks = progress.Checks;
            if (progress.Issues != null)
                foreach (var id in data.Rules.Select(rule => rule.Id))
                    if (progress.Issues.TryGetValue(id, out var issue)) _unresolved[id] = issue;
            foreach (var entry in progress.Recent)
            {
                _recent.Enqueue(entry);
                if (progress.Issues != null) continue;
                if (entry.Success && entry.Matches == true) _unresolved.Remove(entry.RuleId);
                else _unresolved[entry.RuleId] = new(entry.Success, entry.Matches);
            }
        }
        if (previous?.Version == version && previous.SplitDefaults == splitDefaults)
        {
            _observationId = previous._observationId;
            // The 60 most recent checks are not a change log. Preserve the full
            // outcome map and the last alert across a same-version pause/resume.
            _unresolved = new(previous._unresolved);
            _alertSequence = previous._alertSequence;
            _lastAlert = previous._lastAlert;
            _manual = new(previous._manual);
        }
        UserPaused = paused;
        foreach (var id in _excluded) _unresolved.Remove(id);
        Configure(now, progress?.Due);
    }

    public bool ContainsRule(Guid id) => !_excluded.Contains(id) && _data.Rules.Any(rule => rule.Id == id);

    // The host advances deadlines before checking the revision of any command.
    public bool Advance(DateTime now)
    {
        if (now < _nextBoundary) return false;
        Configure(now);
        return true;
    }

    private void Configure(DateTime now, IReadOnlyDictionary<Guid, DateTime>? restored = null)
    {
        var settings = _data.Settings;
        _paused = UserPaused || settings?.PauseUntilUtc > now;
        _rulePauses = _data.Rules.Where(rule => !_excluded.Contains(rule.Id) && rule.PausedUntilUtc > now)
            .GroupBy(r => r.Id).ToDictionary(g => g.Key, g => g.Max(r => r.PausedUntilUtc!.Value));
        _nextBoundary = DateTime.MaxValue;
        if (settings?.PauseUntilUtc > now) _nextBoundary = settings.PauseUntilUtc.Value;
        foreach (var rule in _data.Rules)
            if (!_excluded.Contains(rule.Id) && rule.PausedUntilUtc > now && rule.PausedUntilUtc < _nextBoundary)
                _nextBoundary = rule.PausedUntilUtc.Value;

        var os = settings?.OsOverride is OsFamily.Win7 or OsFamily.Win8 or OsFamily.Win10 or OsFamily.Win11
            ? settings.OsOverride : _environment.SystemVersion;
        var checks = PreviewEngine.Analyze(_data, now, os);
        _rules = _data.Rules.Where((rule, i) => !_excluded.Contains(rule.Id) &&
            checks[i].State is ReviewState.Ready or ReviewState.Review or ReviewState.Paused).ToDictionary(rule => rule.Id);
        var monitors = _rules.Values.Where(r => r.Mode == RuleMode.Monitor).ToArray();
        _monitored = monitors.Length;
        _scheduled = _rules.Values.Count(r => r.Mode == RuleMode.Schedule);
        _manualCount = _rules.Count - _monitored - _scheduled;
        _scheduler.Configure(_rules.Values, now, restored);
        // A deadline may change eligibility in the middle of a manual batch.
        // Keep only still-eligible pending IDs, without adding newly resumed ones.
        for (int remaining = _manual.Count; remaining > 0; remaining--)
        {
            var id = _manual.Dequeue();
            if (!_paused && _rules.TryGetValue(id, out var rule) && !(rule.PausedUntilUtc > now))
                _manual.Enqueue(id);
        }
        Subscribe(monitors, now);
    }

    private void Subscribe(RuleBase[] monitors, DateTime now)
    {
        _feed?.Dispose();
        _feed = null;
        var inbox = new ConcurrentDictionary<Guid, byte>();
        _changed = inbox;
        _reconcile = now.AddSeconds(60);
        Warning = null;
        if (_paused || monitors.Length == 0) return;
        try
        {
            _feed = _environment.Subscribe(id => inbox.TryAdd(id, 0));
            _feed.Configure(monitors);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            _feed?.Dispose();
            _feed = null;
            Warning = "实时通知不可用，已改为定期补查。";
        }
        foreach (var rule in monitors) _scheduler.Notify(rule.Id, now);
    }

    public void RequestCheck(DateTime now)
    {
        if (_paused) throw new InvalidOperationException("暂停期间不能执行检查。");
        if (_manual.Count != 0) throw new InvalidOperationException("上一次手动检查尚未结束。");
        foreach (var rule in _rules.Values)
            if (!(rule.PausedUntilUtc > now)) _manual.Enqueue(rule.Id);
        if (_manual.Count == 0) throw new InvalidOperationException("没有当前可以检查的规则。");
    }

    public (RuleBase Rule, ProtectionPlan Plan) Plan(Guid id, DateTime now)
    {
        if (_paused || _data.Settings?.MonitoringEnabled != true || _data.Settings.PauseUntilUtc > now ||
            !_rules.TryGetValue(id, out var rule) || rule.PausedUntilUtc > now ||
            !rule.Supports(_environment.SystemVersion))
            throw new InvalidOperationException("该规则已暂停、存在冲突或不适用于当前系统，无法修复。");
        var plan = ProtectionPolicy.Plan(rule, _baselines.GetValueOrDefault(rule.Id) ?? []);
        if (plan.Rejection != null || plan.Values.Count == 0)
            throw new InvalidOperationException(plan.Rejection ?? "没有符合条件的目标。");

        // Never grant two different rules ownership of one value. Also exclude
        // overlaps that cannot be resolved without expanding imported wildcards.
        foreach (var other in _data.Rules.OfType<CustomRegistryRule>())
        {
            if (other.Id == id || !other.Enabled ||
                !string.Equals(other.ValueName, plan.Values[0].Target.Name, StringComparison.OrdinalIgnoreCase)) continue;
            foreach (var path in other.KeyPatterns)
            {
                if (path.IndexOfAny(['*', '?']) >= 0 || plan.Values.Any(item =>
                        path.Equals(@"HKCU\" + item.Target.SubKey, StringComparison.OrdinalIgnoreCase) ||
                        path.Equals(@"HKEY_CURRENT_USER\" + item.Target.SubKey, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException("其他规则可能影响同一目标，请先消除重复或重叠范围。");
            }
        }
        return (rule, plan);
    }

    public void Tick(DateTime now)
    {
        if (_paused) return;
        if (now >= _reconcile && _monitored > 0 && (_feed == null || _feed.FallbackCount > 0))
        {
            // Reattach if a missing/deleted registry key has reappeared.
            Subscribe(_rules.Values.Where(r => r.Mode == RuleMode.Monitor).ToArray(), now);
        }
        else if (now >= _reconcile)
        {
            // Even if a key was deleted/recreated or the computer slept, the
            // next pass reads the current value rather than trusting an event.
            foreach (var rule in _rules.Values)
                if (rule.Mode == RuleMode.Monitor) _scheduler.Notify(rule.Id, now);
            _reconcile = now.AddSeconds(60);
        }
        if (!_changed.IsEmpty)
            foreach (var id in _changed.Keys)
                if (_changed.TryRemove(id, out _)) _scheduler.Notify(id, now);

        var due = _scheduler.TakeDue(now, 64);
        foreach (var id in due)
        {
            bool success = false;
            try { success = Inspect(_rules[id], now, automatic: true); }
            finally { _scheduler.Complete(id, now, success); }
        }
        for (int i = 0; i < 64 && _manual.TryDequeue(out var id); i++)
            if (!due.Contains(id)) Inspect(_rules[id], now);
    }

    public void RecheckAfterUndo(IEnumerable<Guid> ids, DateTime now)
    {
        if (_paused) return;
        foreach (var id in ids)
            if (_rules.TryGetValue(id, out var rule) && rule.Enabled && !(rule.PausedUntilUtc > now))
                Inspect(rule, now, automatic: false);
    }

    private bool Inspect(RuleBase rule, DateTime now, bool automatic = false)
    {
        Inspection result;
        try { result = _environment.Inspect(rule, _baselines.GetValueOrDefault(rule.Id) ?? []); }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            result = new(false, null, "读取失败，未推断目标是否存在。");
        }
        if (automatic) result = _protection.AfterInspection(this, rule, result, now);
        Record(rule, result, now);
        return result.Success;
    }

    public void Record(RuleBase rule, Inspection result, DateTime now)
    {
        _checks++;
        Dirty = true;
        if (_recent.Count >= 60) _recent.Dequeue();
        var name = string.IsNullOrWhiteSpace(rule.Name) ? "未命名规则" : rule.Name;
        var entry = new Observation(now, rule.Id, name[..Math.Min(name.Length, 96)], result.Success,
            result.Matches, result.Message[..Math.Min(result.Message.Length, 240)], result.Repaired);
        _recent.Enqueue(entry);
        bool changed;
        if (result.Success && result.Matches == true)
            changed = _unresolved.Remove(rule.Id);
        else
        {
            var issue = new UnresolvedCheck(result.Success, result.Matches, result.AssociationPattern)
                { HandlerKey = result.HandlerKey };
            changed = !_unresolved.TryGetValue(rule.Id, out var previous) || issue.ChangedFrom(previous);
            _unresolved[rule.Id] = issue;
        }
        if (result.Repaired || (changed && (!result.Success || result.Matches == false)))
        {
            _lastAlert = entry;
            _alertSequence++;
        }
        if (changed || result.Repaired)
        {
            try { _activity.Append(entry); }
            catch (Exception e) when (e is not OutOfMemoryException) { Warning = "活动记录写入失败，检查仍在继续。"; }
        }
    }

    public Progress Checkpoint() => new(1, Version, new(_scheduler.Snapshot()), _checks, _recent.ToArray())
        { Issues = _unresolved.Count == 0 ? null : new(_unresolved) };

    public void Flush(RuntimeJournal journal)
    {
        journal.Save(Checkpoint());
        Dirty = false;
    }

    public WorkerStatus Status(Guid revision, string mode, string? notice) => new(revision, Version, mode, _paused,
        _data.Rules.Count, _monitored, _scheduled, _manualCount, _feed?.ActiveCount ?? 0,
        _feed?.FallbackCount ?? _monitored, _checks, notice ?? Warning ??
        (_paused && !UserPaused ? "全局暂停到期后自动恢复观察。" : null), _recent.Reverse().ToArray(),
        PauseUntilUtc: _paused && !UserPaused ? _data.Settings?.PauseUntilUtc : null, RulePauses: _rulePauses,
        AlertSequence: _alertSequence, LastAlert: _lastAlert)
        {
            ObservationId = _observationId, UnresolvedRules = _unresolved.Keys.ToArray(),
            SplitDefaults = SplitDefaults, ExcludedDefaults = _excluded.Count
        };

    public void Dispose() => _feed?.Dispose();
}
