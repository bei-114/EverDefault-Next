namespace EverDefault.Next;

/// <summary>All commands and ticks are serialized by WorkerHost.</summary>
public sealed class WorkerEngine : IDisposable
{
    private readonly HandoverStore _versions;
    private readonly RuntimeJournal _journal;
    private readonly IRuntimeEnvironment _environment;
    private readonly string _mode;
    private readonly FileStream _lease;
    private readonly ActiveProtection _protection;
    private ObservationSession? _active;
    private string? _notice;
    private Guid _revision = Guid.NewGuid();
    private DateTime _checkLegacy, _flush;
    private bool _legacyBlocked;
    public bool StopRequested { get; private set; }

    public WorkerEngine(string root, IRuntimeEnvironment environment, string mode, DateTime now)
    {
        _environment = environment;
        _mode = mode;
        _versions = new HandoverStore(root);
        _journal = new RuntimeJournal(root);
        _protection = new ActiveProtection(root, environment.Values, LegacyRunning);
        Directory.CreateDirectory(root);
        _lease = File.Open(Path.Combine(root, "worker.lock"), FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None);
        try
        {
            if (_journal.ReadSelection() is { Version: { } version } state)
            {
                if (LegacyRunning())
                {
                    Release("检测到 2.x 后台或无法确认其状态，Next 未启动观察。");
                    return;
                }
                Activate(version, state.Paused, now);
            }
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            _notice = "上次版本恢复失败，已停止观察并保留原文件。请重新选择有效的版本。";
        }
    }

    private bool LegacyRunning()
    {
        try { return _environment.LegacyRunning; }
        catch (Exception e) when (e is not OutOfMemoryException) { return true; }
    }

    private void Activate(string version, bool paused, DateTime now)
    {
        if (LegacyRunning()) throw new InvalidOperationException("请先退出 2.x 后台并确认已停止。");
        var data = _versions.Load(version);
        if (data.Settings?.MonitoringEnabled != true)
            throw new InvalidOperationException("该备份未启用全局保护，请在 2.x 核对后重新备份。");
        _active?.Flush(_journal);
        var progress = _journal.ReadProgress(version);
        var candidate = new ObservationSession(version, data, progress, _environment, paused, now, _protection);
        try
        {
            candidate.Flush(_journal);
            if (LegacyRunning()) throw new InvalidOperationException("切换期间检测到 2.x 后台，切换已取消。");
            _journal.Select(version, paused);
        }
        catch
        {
            candidate.Dispose();
            throw;
        }

        var previous = _active;
        _protection.Disarm();
        _active = candidate;
        previous?.Dispose();
        _revision = Guid.NewGuid();
        _checkLegacy = now.AddSeconds(1);
        _flush = now.AddSeconds(2);
        _notice = null;
        _legacyBlocked = false;
    }

    private void Release(string? notice)
    {
        // A full disk or locked checkpoint must never hold the feed open.
        _legacyBlocked = true;
        _protection.Disarm();
        var previous = _active;
        previous?.Dispose();
        _active = null;
        _revision = Guid.NewGuid();
        _notice = notice;
        try { _journal.Select(null, false); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _notice = "已停止观察，但无法保存退出状态。下次启动前请检查运行目录权限与磁盘空间。";
        }
        if (previous?.Dirty != true) return;
        try { previous.Flush(_journal); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _notice += " 最近的检查进度未能保存。";
        }
    }

    public WorkerReply Execute(WorkerRequest request, DateTime now)
    {
        if (request.Protocol != 3 || !Enum.IsDefined(request.Action))
            return new(null, "协议版本或命令不兼容。");
        if (request.Action != WorkerAction.Status && request.Revision != _revision)
            return new(Status(), "运行状态已变化，请刷新后重试。");
        try
        {
            switch (request.Action)
            {
                case WorkerAction.Status: break;
                case WorkerAction.Protect:
                case WorkerAction.RepairOnce:
                    if (_active == null || _legacyBlocked || request.Version != _active.Version)
                        throw new InvalidOperationException("保护版本与当前运行版本不一致。");
                    _revision = Guid.NewGuid();
                    _protection.Enable(_active, request.RuleId, now, request.Action == WorkerAction.RepairOnce);
                    break;
                case WorkerAction.Disarm:
                    _protection.Disarm();
                    _revision = Guid.NewGuid();
                    break;
                case WorkerAction.Undo:
                case WorkerAction.KeepChanges:
                    _revision = Guid.NewGuid();
                    _protection.Resolve(request.Version, request.Action == WorkerAction.Undo);
                    break;
                case WorkerAction.Activate:
                    if (string.IsNullOrWhiteSpace(request.Version)) throw new InvalidDataException("请先选择版本。");
                    Activate(request.Version, false, now);
                    break;
                case WorkerAction.Resume:
                case WorkerAction.Pause:
                    if (_active == null) throw new InvalidOperationException("请先启用一个版本。");
                    Activate(_active.Version, request.Action == WorkerAction.Pause, now);
                    break;
                case WorkerAction.Check:
                    if (_active == null || _legacyBlocked || LegacyRunning())
                        throw new InvalidOperationException("没有可以独占观察的活动版本。");
                    _active.RequestCheck(now);
                    break;
                case WorkerAction.ReturnToLegacy:
                    Release("Next 已释放观察权。2.x 原文件保持不变，可以重新启动原版。");
                    break;
                case WorkerAction.Stop:
                    Release("后台已停止。");
                    StopRequested = true;
                    break;
            }
            return new(Status());
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return new(Status(), ex is InvalidDataException or InvalidOperationException
                ? ex.Message : "操作未完成，请检查版本完整性和目录权限。");
        }
    }

    public void Tick(DateTime now)
    {
        if (_active == null || _legacyBlocked) return;
        if (now >= _checkLegacy)
        {
            _checkLegacy = now.AddSeconds(1);
            if (LegacyRunning())
            {
                Release("检测到 2.x 后台或状态未知，已停止 Next 观察。");
                return;
            }
        }
        var before = _protection.Status;
        _active.Tick(now);
        var after = _protection.Status;
        if (before.Pending != after.Pending || before.Armed.Length != after.Armed.Length ||
            before.JournalFault != after.JournalFault) _revision = Guid.NewGuid();
        if (!_active.Dirty || now < _flush) return;
        _flush = now.AddSeconds(2);
        try
        {
            _active.Flush(_journal);
            _notice = null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _notice = "检查点写入失败，使用上次成功保存的进度，稍后重试。";
        }
    }

    public WorkerStatus Status()
    {
        var current = _active?.Status(_revision, _mode, _notice) ??
            new WorkerStatus(_revision, null, _mode, false, 0, 0, 0, 0, 0, 0, 0, _notice, []);
        return current with { Protection = _protection.Status };
    }

    public void Dispose()
    {
        try { if (_active?.Dirty == true) _active.Flush(_journal); }
        finally
        {
            _active?.Dispose();
            _lease.Dispose();
        }
    }
}
