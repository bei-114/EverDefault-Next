namespace EverDefault.Next.Desktop;

// Owned by the desktop dispatcher. The window handles IPC and process lifetime.
// A status reply is only usable until the next command starts. The local generation
// is independent of the worker's revision, which protects requests over IPC.
internal sealed class WorkerConnectionState
{
    private Probe? _probe;
    private int _remaining = 2; // Initial status request and one retry.
    private int _restartAttempts;
    private bool _stopped;

    public int Generation { get; private set; }
    public string? LoginBlock { get; private set; }

    public void ReportLoginBlock(string reason) => LoginBlock = "登录时未能恢复保护或观察。 " + reason;
    public bool Probing => _probe != null;

    public int BeginCommand() => ++Generation;

    // Login and the timer share a single outstanding probe, even across awaits.
    // Manual refresh remains available after an explicit stop.
    public Probe? TryBeginProbe()
    {
        if (Probing) return null;
        _probe = new Probe(this, Generation);
        return _probe;
    }

    internal sealed class Probe(WorkerConnectionState owner, int generation) : IDisposable
    {
        public bool IsCurrent => owner._probe == this && owner.Generation == generation;

        public void Dispose()
        {
            if (owner._probe == this) owner._probe = null;
        }
    }

    public bool ShouldPoll(bool runtimeVisible, bool notifications) =>
        !_stopped && !Probing && (_remaining > 0 || runtimeVisible || notifications);

    public void Received(bool stopped = false)
    {
        LoginBlock = null;
        _stopped = stopped;
        _remaining = stopped ? 0 : 4; // Next scheduled request plus three retries.
    }

    public void Missed()
    {
        if (_remaining > 0) _remaining--;
    }

    // Probe retries never launch a process. Crash recovery has its own budget,
    // reset only by an explicit new launch, never by a successful status reply.
    public TimeSpan? RestartDelay => _stopped || _restartAttempts >= 3
        ? null : TimeSpan.FromSeconds(1 << _restartAttempts);

    public void RecordRestart() => _restartAttempts++;
    public void ResetRestarts() => _restartAttempts = 0;
}
