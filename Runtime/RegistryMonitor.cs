using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using EverDefault.Core.Model;
using EverDefault.Registry.Access;
using Microsoft.Win32.SafeHandles;

namespace EverDefault.Next;

/// <summary>
/// 每个具体键只订阅一次。回调仅通知规则 ID，读值、去抖和定时补查由主循环负责。
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class RegistryMonitor : IDisposable
{
    private const int MaxActiveKeys = 128;
    private const int MaxOpenAttempts = 512;
    private readonly object _gate = new();
    private readonly HashSet<Subscription> _active = [];
    private readonly Action<Guid> _changed;
    private long _generation;
    private int _fallback;
    private bool _disposed;

    public RegistryMonitor(Action<Guid> changed) => _changed = changed ?? throw new ArgumentNullException(nameof(changed));

    public int ActiveCount { get { lock (_gate) return _active.Count; } }

    /// <summary>未能订阅的不同键数，另计无法解析出具体目标的规则。</summary>
    public int FallbackCount { get { lock (_gate) return _fallback; } }

    public void Configure(IEnumerable<RuleBase> rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        var groups = new Dictionary<string, (RegPath Path, HashSet<Guid> Ids)>(StringComparer.OrdinalIgnoreCase);
        int unsupported = 0;
        foreach (var rule in rules)
        {
            if (rule == null || !rule.Enabled || rule.Mode != RuleMode.Monitor || rule.Id == Guid.Empty)
                continue;
            var targets = RegistryInspector.Targets(rule);
            if (targets.Count == 0) unsupported++;
            foreach (var target in targets)
            {
                var name = target.Path.Canonical;
                if (!groups.TryGetValue(name, out var group))
                {
                    group = (target.Path, []);
                    groups.Add(name, group);
                }
                group.Ids.Add(rule.Id);
            }
        }

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            Reset();
            _fallback = unsupported + groups.Count;
            int attempts = 0;
            foreach (var (path, ids) in groups.Values)
            {
                if (_active.Count >= MaxActiveKeys || attempts++ >= MaxOpenAttempts)
                    break;
                SafeRegistryHandle? key;
                try
                {
                    key = RegistryInspector.Open(path, notifyOnly: true);
                }
                catch (Win32Exception)
                {
                    continue;
                }
                if (key == null) continue;

                var sub = new Subscription(this, key, ids.ToArray(), _generation);
                if (!sub.Arm() || !sub.Wait())
                {
                    sub.Dispose();
                    continue;
                }
                _active.Add(sub);
                _fallback--;
            }
        }
    }

    private void OnSignal(Subscription sub)
    {
        lock (_gate)
        {
            if (!_active.Contains(sub)) return;
            // 先向系统重新订阅，处理回调时的后续变化由自动重置事件合并。
            // 键被删除时即使重新订阅失败，也需要通知一次之前的观察者。
            if (!sub.Arm()) FallBack(sub);
        }

        foreach (var id in sub.Ids)
        {
            if (Volatile.Read(ref _generation) != sub.Generation) return;
            try { _changed(id); }
            catch (Exception)
            {
                // 单条通知的消费者失败不能终止线程池或影响同键的其他规则。
            }
        }

        lock (_gate)
        {
            if (_active.Contains(sub) && !sub.Wait()) FallBack(sub);
        }
    }

    private void FallBack(Subscription sub)
    {
        _active.Remove(sub);
        sub.Dispose();
        _fallback++;
    }

    private void Reset()
    {
        Interlocked.Increment(ref _generation);
        foreach (var sub in _active) sub.Dispose();
        _active.Clear();
        _fallback = 0;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            Reset();
        }
    }

    private sealed class Subscription(RegistryMonitor owner, SafeRegistryHandle key, Guid[] ids, long generation) : IDisposable
    {
        // Windows 8+ 将订阅绑定到键而非发起订阅的线程，避免线程池线程退出导致误通知。
        private const int ThreadAgnostic = 0x10000000;
        private const int NotifyName = 1;
        private const int NotifyLastSet = 4;
        private readonly AutoResetEvent _signal = new(false);
        private RegisteredWaitHandle? _wait;

        public Guid[] Ids { get; } = ids;
        public long Generation { get; } = generation;

        public bool Arm() => RegNotifyChangeKeyValue(key, false, ThreadAgnostic | NotifyName | NotifyLastSet,
            _signal.SafeWaitHandle, true) == 0;

        public bool Wait()
        {
            try
            {
                _wait = ThreadPool.RegisterWaitForSingleObject(_signal, static (state, _) =>
                {
                    var self = (Subscription)state!;
                    self.Dispatch();
                }, this, Timeout.Infinite, executeOnlyOnce: true);
                return true;
            }
            catch (NotSupportedException) { return false; }
            catch (InvalidOperationException) { return false; }
        }

        private void Dispatch() => owner.OnSignal(this);

        public void Dispose()
        {
            _wait?.Unregister(null);
            key.Dispose();
            _signal.Dispose();
        }
    }

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern int RegNotifyChangeKeyValue(SafeRegistryHandle key, bool subtree, int filter,
        SafeWaitHandle signal, bool async);
}
