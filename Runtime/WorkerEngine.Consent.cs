namespace EverDefault.Next;

public sealed partial class WorkerEngine
{
    private readonly string _root;
    private Guid[] _remembered = [];
    private bool SupportsRemembering => OperatingSystem.IsWindows() && _mode == "用户进程" &&
        _protection.Status.Available;

    private Guid[] ReadGrants(Selection state)
    {
        if (state.Grants == null || !SupportsRemembering) return [];
        try { return RememberedGrants.Open(_root, _journal, state); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return []; }
    }

    private void RestoreGrants(Guid[] ids, DateTime now)
    {
        if (_active == null || ids.Length == 0)
        {
            _notice = "未能核对原授权或当前后台只可观察。需要保护时，请在普通用户后台重新确认。";
            return;
        }
        try
        {
            var next = RememberedGrants.Seal(_root, _active.Version, _overrides, ids, _activeScope);
            _protection.Restore(_active, ids, now);
            PublishConsent(ids, next);
            _notice = $"已恢复 {ids.Length} 条已记住的保护。";
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _protection.Disarm();
            InvalidateGrants();
            _notice = "未能恢复保护，已清除本次授权。请复核目标、暂停状态和撤销记录后重新确认。";
        }
    }

    private void Remember(ObservationSession session, Guid id, DateTime now)
    {
        if (!SupportsRemembering)
            throw new InvalidOperationException("仅普通用户后台可以记住授权。");
        var ids = _remembered.Append(id).Distinct().ToArray();
        // Check DPAPI availability before any new write. An existing session
        // grant is upgraded without applying the preference a second time.
        var next = RememberedGrants.Seal(_root, session.Version, _overrides, ids, _activeScope);
        _protection.Enable(session, id, now, once: false);
        PublishConsent(ids, next);
        _notice = "已记住这条保护。登录后自动恢复还需在设置中开启登录启动。";
    }

    private void PublishConsent(Guid[] ids, (Guid Epoch, string Sealed) data)
    {
        try
        {
            _journal.PublishEpoch(data.Epoch);
            _journal.Select(_active!.Version, false, _overrides, data.Sealed, _activeScope);
            _remembered = ids;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _protection.Disarm();
            // Publishing a subset can fail before the previous epoch was
            // replaced. Revoke both records so a locked epoch cannot bring a
            // forgotten rule back when the worker restarts.
            ClearConsent(force: true);
            throw new InvalidOperationException("无法保存授权，已停止保护。已执行的修复仍可从撤销记录核对。", ex);
        }
    }

    private void InvalidateGrants()
    {
        _remembered = [];
        try { _journal.RevokeEpoch(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _notice = "无法移除旧的授权标记。请检查运行目录权限及授权状态。";
        }
    }

    private void ClearConsent(bool force = false)
    {
        if (!force && _remembered.Length == 0) return;
        _notice = null;
        InvalidateGrants();
        try { _journal.Select(_active?.Version, _active?.UserPaused ?? false, _overrides, scope: _activeScope); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _protection.Disarm();
            throw new InvalidOperationException("已停止当前保护。无法更新授权文件，请检查运行目录权限并复核后再重启。", ex);
        }
    }

    private void ReconcileGrants()
    {
        if (_remembered.Length == 0) return;
        var remaining = _remembered.Intersect(_protection.Status.Armed).ToArray();
        if (remaining.Length == _remembered.Length) return;
        if (remaining.Length == 0) { ClearConsent(); return; }
        try
        {
            var data = RememberedGrants.Seal(_root, _active!.Version, _overrides, remaining, _activeScope);
            PublishConsent(remaining, data);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ClearConsent();
            throw new InvalidOperationException("无法更新剩余的记忆授权，请重新核对当前保护状态。", ex);
        }
    }

    private void PruneStoppedRules()
    {
        try { ReconcileGrants(); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _notice = "无法更新授权，请在后台查看当前状态并检查运行目录。";
        }
    }
}
