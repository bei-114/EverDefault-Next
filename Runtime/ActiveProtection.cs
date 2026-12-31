using EverDefault.Core.Model;

namespace EverDefault.Next;

/// <summary>
/// One worker owns the journal. Every grant, including a remembered one,
/// resolves to an allowed plan from the active archive. No targets come from IPC.
/// </summary>
internal sealed class ActiveProtection
{
    private readonly IValueStore? _store;
    private readonly RepairJournal _journal;
    private readonly HandoverStore _archive;
    private readonly Func<bool> _scopeBlocked;
    private readonly Dictionary<Guid, Queue<DateTime>> _armed = [];
    private IReadOnlyList<RepairEntry> _pending = [];
    private string? _message;
    private bool _journalFault;

    public ActiveProtection(string root, IValueStore? store, Func<bool> scopeBlocked)
    {
        _store = store;
        _journal = new RepairJournal(root);
        _archive = new HandoverStore(root);
        _scopeBlocked = scopeBlocked;
        Refresh();
        if (_pending.Count > 0)
            _message = "上次的撤销记录仍保留。";
    }

    public ProtectionStatus Status => new(_store != null && !_journalFault, _armed.Keys.ToArray(),
        _pending.Count, _pending.FirstOrDefault()?.Version, _message, _journalFault);

    public void Disarm()
    {
        if (_armed.Count > 0) _message = "主动保护已关闭，原有撤销记录保留。";
        _armed.Clear();
    }

    public void Forget(Guid id)
    {
        if (!_armed.Remove(id)) throw new InvalidOperationException("这条规则当前没有保护授权。");
        _message = "已停止本条保护并清除其授权，撤销记录保留。";
    }

    private void Refresh()
    {
        try
        {
            _pending = _journal.Pending();
            _journalFault = false;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            Disarm();
            _journalFault = true;
            _message = "无法验证撤销记录，已阻止写入。请保留原文件并检查运行目录。";
        }
    }

    private IValueStore Writer()
    {
        if (_store == null || _journalFault)
            throw new InvalidOperationException("需使用普通用户后台且撤销记录必须可用。");
        if (_scopeBlocked())
            throw new InvalidOperationException("无法确认与 2.x 的分工范围，已中止写入。");
        return _store;
    }

    private void CheckWriter(ObservationSession session)
    {
        Refresh();
        Writer();
        if (_pending.Any(entry => entry.Version != session.Version))
            throw new InvalidOperationException("请先撤销或确认保留其他版本的修复。");
    }

    public void Enable(ObservationSession session, Guid id, DateTime now, bool once)
    {
        CheckWriter(session);
        var (rule, plan) = session.Plan(id, now);
        if (!once && rule.Mode == RuleMode.Manual)
            throw new InvalidOperationException("手动规则只能修复一次。");
        if (!once && !_armed.ContainsKey(id) && _armed.Count >= 32)
            throw new InvalidOperationException("同时保护的规则不能超过 32 条。");

        // Revalidate the immutable archive before accepting a new grant.
        _archive.Load(session.Version);
        if (!once && _armed.ContainsKey(id)) return;
        Apply(session, rule, plan, now, once);
    }

    public void Restore(ObservationSession session, Guid[] ids, DateTime now)
    {
        CheckWriter(session);
        // Check every ID before the first write. Activate has already verified
        // the archive and rebuilt the scheduler using this machine's OS.
        var plans = ids.Select(id => session.Plan(id, now)).ToArray();
        if (plans.Any(p => p.Rule.Mode is not (RuleMode.Monitor or RuleMode.Schedule)))
            throw new InvalidOperationException("手动规则不能恢复长期保护。");
        foreach (var (rule, plan) in plans)
            Apply(session, rule, plan, now, once: false);
        _message = $"已重新核对并恢复 {plans.Length} 条保护。";
    }

    private void Apply(ObservationSession session, RuleBase rule, ProtectionPlan plan, DateTime now, bool once)
    {
        if (once || rule.Mode == RuleMode.Monitor)
        {
            var outcome = Repair(session.Version, rule, plan, now);
            session.Record(rule, outcome, now);
            if (!outcome.Success) throw new InvalidOperationException(outcome.Message);
        }
        if (!once)
        {
            _armed.TryAdd(rule.Id, new());
            _message = rule.Mode == RuleMode.Schedule
                ? "已启用定时保护，将在下次到期时检查并修复。"
                : "已启用实时保护，首次检查已完成。";
        }
    }

    public Inspection AfterInspection(ObservationSession session, RuleBase rule, Inspection result, DateTime now)
    {
        if (!_armed.ContainsKey(rule.Id) || !result.Success || result.Matches != false)
            return result;
        try
        {
            var (_, plan) = session.Plan(rule.Id, now);
            return Repair(session.Version, rule, plan, now);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            _armed.Remove(rule.Id);
            _message = "规则状态发生变化，本条保护已停止。";
            return new(false, null, _message);
        }
    }

    private Inspection Repair(string version, RuleBase rule, ProtectionPlan plan, DateTime now)
    {
        var result = RepairValues(version, rule, plan, now);
        // A successful value readback is not sufficient if the undo journal
        // failed its final check. Never let Apply re-arm a rule in that case.
        Refresh();
        return _journalFault ? new(false, null, _message!) : result;
    }

    private Inspection RepairValues(string version, RuleBase rule, ProtectionPlan plan, DateTime now)
    {
        var writes = 0;
        try
        {
            var store = Writer();
            // Read every target before the first write. An inaccessible key is
            // never interchangeable with a successfully queried absent value.
            var changes = new List<RepairEntry>();
            foreach (var item in plan.Values)
            {
                var before = store.Read(item.Target);
                if (!ProtectionPolicy.Valid(before)) throw new InvalidDataException();
                if (before != item.Desired)
                    changes.Add(new(version, rule.Id, item.Target, before, item.Desired));
            }
            if (changes.Count == 0)
            {
                _message = "所有目标已一致，无需写入。";
                return new(true, true, _message);
            }

            if (_armed.TryGetValue(rule.Id, out var times))
            {
                while (times.TryPeek(out var t) && now - t >= TimeSpan.FromSeconds(30)) times.Dequeue();
                if (times.Count >= 3)
                {
                    _armed.Remove(rule.Id);
                    _message = "30 秒内已多次修复，可能有其他程序持续写入。本条保护已停止。";
                    return new(false, false, _message);
                }
                times.Enqueue(now);
            }

            foreach (var change in changes)
            {
                _journal.Prepare(change);
                // Recheck process ownership after durable I/O, immediately before
                // each compare-and-replace. Writes to multiple keys are not atomic.
                if (!Writer().TryReplace(change.Target, change.Before, change.Desired) ||
                    store.Read(change.Target) != change.Desired)
                    throw new IOException();
                writes++;
            }
            _message = $"已修复并回读核实 {writes} 项。";
            return new(true, true, _message, Repaired: true);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            _armed.Remove(rule.Id);
            _message = $"修复中止，已核实 {writes} 项。请复查权限、并发变化和撤销记录。本条保护已停止。";
            return new(false, null, _message);
        }
    }

    public void Resolve(string version, bool undo, ObservationSession? session, DateTime now)
    {
        // The worker already validated the request revision and journal
        // version. End the live grants even if the on-disk batch changed.
        Disarm();
        var previous = _pending;
        Refresh();
        if (_journalFault || _pending.Count == 0 || version != _pending[0].Version ||
            !previous.SequenceEqual(_pending))
            throw new InvalidOperationException("撤销记录已变化或不可用，请刷新后重试。");

        // Keeping the changes destroys the undo record. Require the same user
        // and ownership checks as an undo, even though no value is replaced.
        Writer();
        int completed = 0;
        var affected = new HashSet<Guid>();
        try
        {
            if (undo)
            {
                var source = _archive.Load(version);
                var rules = source.Rules.ToDictionary(r => r.Id);
                var baselines = source.Baselines.ToLookup(b => b.RuleId);
                var plans = _pending.Select(e => e.RuleId).Distinct().ToDictionary(id => id,
                    id => ProtectionPolicy.Plan(rules[id], baselines[id].ToArray()));
                foreach (var entry in _pending)
                {
                    var plan = plans[entry.RuleId];
                    if (plan.Rejection != null || !plan.Values.Contains(new(entry.Target, entry.Desired)) ||
                        !ProtectionPolicy.Valid(entry.Before)) throw new InvalidDataException();
                }
            }

            foreach (var entry in _pending.Reverse())
            {
                if (undo)
                {
                    affected.Add(entry.RuleId);
                    var current = Writer().Read(entry.Target);
                    if (current != entry.Before)
                    {
                        // Do not overwrite an edit made after the repair.
                        if (current != entry.Desired) continue;
                        if (!Writer().TryReplace(entry.Target, entry.Desired, entry.Before) ||
                            _store!.Read(entry.Target) != entry.Before) continue;
                    }
                }
                _journal.Forget(entry.Target);
                completed++;
            }
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            throw new InvalidOperationException("未能完成操作，已停止写入。未完成的撤销记录会保留。");
        }
        finally
        {
            Refresh();
            if (!_journalFault)
                _message = (undo ? $"已撤销或核对 {completed} 项。" : $"已保留 {completed} 项更改。") +
                    (_pending.Count == 0 ? "" : $"另有 {_pending.Count} 项需要复核，未覆盖后续改动。");
            // Undo can stop partway or skip a later edit. Check actual values
            // once per affected rule, including manual rules with no watcher.
            if (affected.Count > 0 && session?.Version == version && !_scopeBlocked())
                session.RecheckAfterUndo(affected, now);
        }
    }
}
