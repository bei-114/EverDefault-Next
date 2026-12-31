namespace EverDefault.Next.Desktop;

// Tracks which alerts have reached the tray. Delivery and WPF controls belong to the window.
internal sealed class AlertCursor
{
    private Guid _observation;
    private string? _version;
    private long _notified;
    private bool _reportedBlock;

    // A blocked worker stays connected and may publish other revisions.
    // Reset only after an explicit non-blocked status, not a pipe timeout.
    public void ReportBlock(WorkerStatus? state, bool enabled, bool ready, Func<bool> deliver,
        bool loginBlocked = false)
    {
        if (state == null && !loginBlocked) return;
        if (state != null && (!state.ScopeBlocked || state.Version != null)) _reportedBlock = false;
        else if (!enabled) _reportedBlock = true;
        else if (!_reportedBlock && ready) _reportedBlock = deliver();
    }

    public (bool ClearTarget, long Delta) Read(WorkerStatus? state, bool atLogin, bool enabled, bool ready,
        Func<Observation, long, bool>? deliver = null)
    {
        if (state?.Version == null)
        {
            // A missing reply may be a transient disconnect. Keep only the
            // cursor, never a stale worker status or permission to write.
            if (state != null || _observation == Guid.Empty || !enabled) _version = null;
            return (true, 0);
        }
        bool fresh = _version != state.Version || _observation != state.ObservationId ||
            state.AlertSequence < _notified;
        if (fresh) _notified = atLogin ? 0 : state.AlertSequence;
        _version = state.Version;
        _observation = state.ObservationId;
        if (!enabled) _notified = state.AlertSequence;
        if (!ready || state.LastAlert == null) return (fresh, 0);
        var delta = state.AlertSequence - _notified;
        if (delta > 0 && deliver?.Invoke(state.LastAlert, delta) == false) return (fresh, 0);
        _notified = state.AlertSequence;
        return (fresh, delta);
    }
}
