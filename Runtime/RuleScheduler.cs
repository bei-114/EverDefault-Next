using EverDefault.Core.Model;

namespace EverDefault.Next;

/// <summary>
/// 由单个后台循环串行驱动。时间均由调用者传入，每次领取都须以 Complete 结束。
/// 只保留调度所需的字段，不持有可变的规则对象。
/// </summary>
public sealed class RuleScheduler
{
    private static readonly TimeSpan QuietPeriod = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(2);

    private sealed class Entry(RuleMode mode, int interval, DateTime due)
    {
        public RuleMode Mode { get; } = mode;
        public int Interval { get; } = interval;
        public DateTime? Due = due;
        public DateTime? PauseUntil;
        public DateTime? FirstEvent;
        public int Failures;
        public int Order;

        public (DateTime Due, int Order, Guid Id) Key(Guid id)
        {
            var due = Due!.Value;
            return (PauseUntil is DateTime pause && pause > due ? pause : due, Order, id);
        }
    }

    private Dictionary<Guid, Entry> _entries = [];
    private readonly SortedSet<(DateTime Due, int Order, Guid Id)> _pending = [];
    private readonly Dictionary<Guid, (Entry Entry, DateTime Due)> _running = [];

    public void Configure(IEnumerable<RuleBase> rules, DateTime nowUtc,
        IReadOnlyDictionary<Guid, DateTime>? restored = null)
    {
        ArgumentNullException.ThrowIfNull(rules);
        var next = new Dictionary<Guid, Entry>();
        foreach (var rule in rules)
        {
            if (rule == null || !rule.Enabled || rule.Id == Guid.Empty ||
                rule.Mode is not (RuleMode.Monitor or RuleMode.Schedule) || next.ContainsKey(rule.Id))
                continue;

            var interval = rule.Mode == RuleMode.Schedule ? Math.Max(5, rule.IntervalSeconds) : 0;
            _entries.TryGetValue(rule.Id, out var entry);
            if (entry == null || entry.Mode != rule.Mode || entry.Interval != interval)
            {
                var due = entry == null && restored != null && restored.TryGetValue(rule.Id, out var saved)
                    ? saved
                    : After(nowUtc, TimeSpan.FromSeconds(interval));
                entry = new Entry(rule.Mode, interval, due);
            }

            entry.Order = next.Count;
            entry.PauseUntil = rule.PausedUntilUtc;
            // 实时监控暂停期间可能错过通知，恢复时主动复核一次。
            if (entry.Mode == RuleMode.Monitor && entry.PauseUntil > nowUtc)
                entry.Due ??= nowUtc;
            next.Add(rule.Id, entry);
        }

        _entries = next;
        _pending.Clear();
        foreach (var (id, entry) in _entries)
            Enqueue(id, entry);
    }

    public void Notify(Guid id, DateTime nowUtc)
    {
        if (!_entries.TryGetValue(id, out var entry) || entry.Mode != RuleMode.Monitor)
            return;

        // 不推迟首次检查、已到期事件或重试，也不让新事件绕过退避。
        if (entry.Due.HasValue)
        {
            if (!entry.FirstEvent.HasValue || entry.Due <= nowUtc)
                return;
            _pending.Remove(entry.Key(id));
        }

        entry.FirstEvent ??= nowUtc;
        var latest = After(entry.FirstEvent.Value, MaxWait);
        var quiet = After(nowUtc, QuietPeriod);
        entry.Due = quiet < latest ? quiet : latest;
        Enqueue(id, entry);
    }

    public IReadOnlyList<Guid> TakeDue(DateTime nowUtc, int limit = 256)
    {
        var batch = new List<Guid>();
        while (batch.Count < limit && _pending.Count != 0)
        {
            var first = _pending.Min;
            if (first.Due > nowUtc)
                break;

            _pending.Remove(first);
            var entry = _entries[first.Id];
            _running.Add(first.Id, (entry, entry.Due!.Value));
            entry.Due = null;
            entry.FirstEvent = null;
            batch.Add(first.Id);
        }
        return batch;
    }

    public void Complete(Guid id, DateTime nowUtc, bool success)
    {
        if (!_running.Remove(id, out var running) || !_entries.TryGetValue(id, out var entry))
            return;

        // 旧任务在规则被移除后才结束，不能改变同 ID 新计划的进度。
        if (ReferenceEquals(entry, running.Entry))
        {
            if (!success)
            {
                var seconds = Math.Min(60, 1 << entry.Failures);
                entry.Failures = Math.Min(6, entry.Failures + 1);
                entry.FirstEvent = null;
                entry.Due = After(nowUtc, TimeSpan.FromSeconds(seconds));
            }
            else
            {
                entry.Failures = 0;
                // 休眠或长任务错过的周期不补跑。实时规则保留执行中收到的新事件。
                if (entry.Mode == RuleMode.Schedule)
                    entry.Due = After(nowUtc, TimeSpan.FromSeconds(entry.Interval));
            }
        }
        Enqueue(id, entry);
    }

    /// <summary>
    /// 保存原期限，暂停由规则单独决定。未完成的领取在恢复后可以重试。
    /// 空闲实时规则不写入，重启后重新检查一次。检查点应与相应规则版本一起保存。
    /// </summary>
    public IReadOnlyDictionary<Guid, DateTime> Snapshot()
    {
        var result = new Dictionary<Guid, DateTime>();
        foreach (var (id, entry) in _entries)
        {
            if (_running.TryGetValue(id, out var active) && ReferenceEquals(entry, active.Entry))
                result[id] = active.Due;
            else if (entry.Due is DateTime due)
                result[id] = due;
        }
        return result;
    }

    private void Enqueue(Guid id, Entry entry)
    {
        if (entry.Due.HasValue && !_running.ContainsKey(id))
            _pending.Add(entry.Key(id));
    }

    private static DateTime After(DateTime now, TimeSpan delay) =>
        DateTime.MaxValue.Ticks - now.Ticks < delay.Ticks
            ? DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc)
            : now + delay;
}
