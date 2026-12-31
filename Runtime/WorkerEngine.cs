namespace EverDefault.Next;

/// <summary>All commands and ticks are serialized by WorkerHost.</summary>
public sealed partial class WorkerEngine : IDisposable
{
    private readonly HandoverStore _versions;
    private readonly RuntimeJournal _journal;
    private readonly IRuntimeEnvironment _environment;
    private readonly string _mode;
    private readonly FileStream _lease;
    private readonly ActiveProtection _protection;
    private readonly ActivityLog _activity;
    private PauseOverrides? _overrides;
    private ObservationSession? _active;
    private ScopeKey _activeScope;
    private string? _notice;
    private Guid _revision = Guid.NewGuid();
    private DateTime _checkLegacy, _flush;
    private bool _legacyBlocked;
    private const string ScopeChanged = "与 2.x 的分工设置已变化，Next 已停止观察并清除授权。请重新启用版本。";
    private sealed class ScopeException(string message) : InvalidOperationException(message);
    private sealed class NoSplitTargetsException() :
        InvalidOperationException("分工时 Next 不运行默认应用规则。请先添加或启用应用偏好或资源管理器规则。");
    public bool StopRequested { get; private set; }

    public WorkerEngine(string root, IRuntimeEnvironment environment, string mode, DateTime now)
    {
        _environment = environment;
        _root = Path.GetFullPath(root);
        _mode = mode;
        _versions = new HandoverStore(root);
        _journal = new RuntimeJournal(root);
        _activity = new ActivityLog(root);
        _protection = new ActiveProtection(root, environment.Values, ScopeBlocked);
        Directory.CreateDirectory(root);
        _lease = File.Open(Path.Combine(root, "worker.lock"), FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None);
        try
        {
            if (_journal.ReadSelection() is { Version: { } version } state)
            {
                var scope = RequireScope(ReadScope(), state.Scope);
                var remembered = ReadGrants(state);
                // First commit observation without grants. An interruption or a
                // failed repair during revalidation must not create a retry loop.
                Activate(version, state.Paused, now, state.Overrides, scope);
                if (state.Grants != null) RestoreGrants(remembered, now);
            }
        }
        catch (ScopeException e) { Release(e.Message); }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            _protection.Disarm();
            _notice = e is NoSplitTargetsException ? e.Message :
                "上次版本恢复失败，已停止观察并保留原文件。请重新选择有效的版本。";
            InvalidateGrants();
        }
    }

    private WorkerScope ReadScope()
    {
        try { return _environment.Scope; }
        catch (Exception e) when (e is not OutOfMemoryException) { return WorkerScope.Unknown; }
    }

    private string? ScopeBlockReason()
    {
        var scope = ReadScope();
        return scope.BlockReason ?? (_active != null && _activeScope != scope.Key ? ScopeChanged : null);
    }

    private bool ScopeBlocked() => ScopeBlockReason() != null;

    private static WorkerScope RequireScope(WorkerScope scope, ScopeKey? expected)
    {
        if (scope.BlockReason != null) throw new ScopeException(scope.BlockReason);
        if (expected != null && scope.Key != expected) throw new ScopeException(ScopeChanged);
        return scope;
    }

    private void Activate(string version, bool paused, DateTime now, PauseOverrides? overrides = null,
        WorkerScope? initial = null, bool editing = false)
    {
        var scope = initial ?? RequireScope(ReadScope(), _active == null ? null : _activeScope);
        var data = _versions.Load(version);
        if (editing)
        {
            // Editing the active set never means resuming it. Keep temporary
            // pauses for surviving IDs only. A fresh edition still clears grants.
            if (!WorkerScope.HasTargets(data, scope.SplitDefaults))
            {
                RequireScope(ReadScope(), scope.Key);
                // The last edit, like every other edit, needs a durable selection
                // before we acknowledge it. A locked file must not report idle
                // now and silently restore the previous list at the next launch.
                try { _journal.Select(null, false); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _protection.Disarm();
                    _revision = Guid.NewGuid();
                    _notice = null;
                    InvalidateGrants();
                    _notice = "无法保存停止状态，原规则仍在观察。本次保护已关闭。" +
                        (_notice ?? "请检查目录权限与磁盘空间后重试。");
                    throw new InvalidOperationException(_notice, ex);
                }
                Release("没有需要观察的规则，已停止观察。", scopeBlocked: false, selectionCleared: true);
                return;
            }
            if (overrides?.Rules.Count > 0)
            {
                var ids = data.Rules.Select(r => r.Id).ToHashSet();
                overrides = overrides with { Rules = overrides.Rules.Where(x => ids.Contains(x.Key)).ToDictionary() };
            }
        }
        if (scope.SplitDefaults && !WorkerScope.HasTargets(data, true))
            throw new NoSplitTargetsException();
        if (data.Settings?.MonitoringEnabled != true)
            throw new InvalidOperationException("这组规则已关闭观察。请在「我的规则 → 更多」中允许观察。");
        ObservationPlan.ApplyPauses(data, overrides);
        _active?.Flush(_journal);
        var progress = _journal.ReadProgress(version);
        if (editing && progress == null) progress = _active!.ProgressForEdit(version, data);
        var candidate = new ObservationSession(version, data, progress, _environment, paused, now, _protection, _activity,
            _active, scope.SplitDefaults);
        try
        {
            candidate.Flush(_journal);
            RequireScope(ReadScope(), scope.Key);
            _journal.Select(version, paused, overrides, scope: scope.Key);
        }
        catch
        {
            candidate.Dispose();
            throw;
        }

        var previous = _active;
        _protection.Disarm();
        _notice = null;
        InvalidateGrants();
        _active = candidate;
        _activeScope = scope.Key;
        _overrides = overrides;
        previous?.Dispose();
        _revision = Guid.NewGuid();
        _checkLegacy = now.AddSeconds(1);
        _flush = now.AddSeconds(2);
        _legacyBlocked = false;
    }

    private void Release(string? notice, bool scopeBlocked = true, bool selectionCleared = false)
    {
        // A full disk or locked checkpoint must never hold the feed open.
        _legacyBlocked = scopeBlocked;
        _protection.Disarm();
        var previous = _active;
        previous?.Dispose();
        _active = null;
        _activeScope = default;
        _revision = Guid.NewGuid();
        _notice = notice;
        InvalidateGrants();
        try { if (!selectionCleared) _journal.Select(null, false); }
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

    private void ChangePause(WorkerRequest request, DateTime now)
    {
        var session = _active ?? throw new InvalidOperationException("请先启用一个版本。");
        bool single = request.Action is WorkerAction.PauseRule or WorkerAction.ResumeRule;
        if ((single || request.Version != null) && request.Version != session.Version)
            throw new InvalidOperationException("暂停版本与当前运行版本不一致。");
        if (single && (request.RuleId == Guid.Empty || !session.ContainsRule(request.RuleId)))
            throw new InvalidOperationException("请重新打开活动版本并选择规则。");

        // Once the request is validated, a damaged archive or a full disk must
        // never leave an old write grant alive after the user asks to pause.
        _protection.Disarm();
        _revision = Guid.NewGuid();
        ClearConsent();
        try
        {
            var until = request.Action is WorkerAction.PauseHour or WorkerAction.PauseRule
                ? now.AddHours(1) : DateTime.UnixEpoch;
            var rules = new Dictionary<Guid, DateTime>(_overrides?.Rules ?? []);
            if (single) rules[request.RuleId] = until;
            Activate(session.Version, single ? session.UserPaused : request.Action == WorkerAction.Pause, now,
                new PauseOverrides(single ? _overrides?.Global : until, rules));
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or ScopeException))
        {
            throw new InvalidOperationException("无法更新暂停状态。主动保护已关闭，请检查版本、目录权限和后台状态。", ex);
        }
    }

    public WorkerReply Execute(WorkerRequest request, DateTime now)
    {
        if (request.Protocol != 3 || !Enum.IsDefined(request.Action))
            return new(null, "协议版本或命令不兼容。");
        try
        {
            Advance(now);
            if (request.Action != WorkerAction.Status && request.Revision != _revision)
                return new(Status(), "运行状态已变化，请刷新后重试。");
            switch (request.Action)
            {
                case WorkerAction.Status: break;
                case WorkerAction.ForgetRule:
                    if (_active == null || request.Version != _active.Version || _legacyBlocked)
                        throw new InvalidOperationException("请选择当前运行的规则。");
                    _protection.Forget(request.RuleId);
                    _notice = null;
                    _revision = Guid.NewGuid();
                    ReconcileGrants();
                    break;
                case WorkerAction.ProtectRemembered:
                case WorkerAction.Protect:
                case WorkerAction.RepairOnce:
                    if (_active == null || _legacyBlocked || request.Version != _active.Version)
                        throw new InvalidOperationException("保护版本与当前运行版本不一致。");
                    _revision = Guid.NewGuid();
                    if (request.Action == WorkerAction.ProtectRemembered)
                        Remember(_active, request.RuleId, now);
                    else
                        _protection.Enable(_active, request.RuleId, now, request.Action == WorkerAction.RepairOnce);
                    break;
                case WorkerAction.Disarm:
                    _protection.Disarm();
                    _revision = Guid.NewGuid();
                    ClearConsent();
                    break;
                case WorkerAction.Undo:
                case WorkerAction.KeepChanges:
                    if (request.Version == null || request.Version != _protection.Status.JournalVersion)
                        throw new InvalidOperationException("撤销记录版本不一致，请刷新后重试。");
                    _revision = Guid.NewGuid();
                    ClearConsent();
                    _protection.Resolve(request.Version, request.Action == WorkerAction.Undo, _active, now);
                    break;
                case WorkerAction.Activate:
                    if (string.IsNullOrWhiteSpace(request.Version)) throw new InvalidDataException("请先选择版本。");
                    Activate(request.Version, false, now);
                    break;
                case WorkerAction.ApplyEdits:
                    if (_active == null || _legacyBlocked || request.BasedOn != _active.Version ||
                        request.Version == _active.Version || !HandoverStore.IsVersion(request.Version))
                        throw new InvalidOperationException("正在运行的规则已变化。请重新打开「我的规则」再修改。");
                    Activate(request.Version!, _active.UserPaused, now, _overrides, editing: true);
                    break;
                case WorkerAction.Resume:
                case WorkerAction.Pause:
                case WorkerAction.PauseHour:
                case WorkerAction.PauseRule:
                case WorkerAction.ResumeRule:
                    ChangePause(request, now);
                    break;
                case WorkerAction.Check:
                    if (_active == null || _legacyBlocked ||
                        (request.Version != null && request.Version != _active.Version) || ScopeBlocked())
                        throw new InvalidOperationException("没有可以检查的活动版本，请核对后台与分工状态。");
                    _active.RequestCheck(now);
                    break;
                case WorkerAction.ReturnToLegacy:
                    Release("Next 已释放观察权。2.x 原文件保持不变，可以重新启动原版。", scopeBlocked: false);
                    break;
                case WorkerAction.Stop:
                    Release("后台已停止。", scopeBlocked: false);
                    StopRequested = true;
                    break;
            }
            return new(Status());
        }
        catch (ScopeException ex)
        {
            Release(ex.Message);
            return new(Status(), ex.Message);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // A failed repair or journal read can itself disarm a rule.
            PruneStoppedRules();
            return new(Status(), ex is InvalidDataException or InvalidOperationException
                ? ex.Message : "操作未完成，请检查版本完整性和目录权限。");
        }
    }

    private void Advance(DateTime now)
    {
        if (_active == null || _legacyBlocked) return;
        if (now >= _checkLegacy)
        {
            _checkLegacy = now.AddSeconds(1);
            if (ScopeBlockReason() is { } blocked)
            {
                Release(blocked);
                return;
            }
        }
        if (_active.Advance(now)) _revision = Guid.NewGuid();
    }

    public void Tick(DateTime now)
    {
        Advance(now);
        if (_active == null || _legacyBlocked) return;
        var before = _protection.Status;
        _active.Tick(now);
        var after = _protection.Status;
        if (before.Armed.Length != after.Armed.Length) PruneStoppedRules();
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
        return current with { ScopeBlocked = _legacyBlocked, Protection = _protection.Status with
        {
            Remembered = _remembered.ToArray(), SupportsRemembering = SupportsRemembering
        } };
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
