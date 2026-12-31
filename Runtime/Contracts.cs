namespace EverDefault.Next;

public sealed record Inspection(bool Success, bool? Matches, string Message, bool Repaired = false)
{
    // Per-format state and a process-local comparison of the chosen handlers.
    // Neither of these is part of the status response.
    internal string? AssociationPattern { get; init; }
    internal int? HandlerKey { get; init; }
}

public sealed record Observation(DateTime CheckedUtc, Guid RuleId, string RuleName, bool Success,
    bool? Matches, string Message, bool Repaired = false)
{
    public string Summary => $"{CheckedUtc.ToLocalTime():MM-dd HH:mm:ss}  ·  {RuleName}  ·  " +
        (!Success ? "检查失败" : Matches switch { true => "一致", false => "发现差异", _ => "需复核" }) +
        $"  ·  {Message}";
}

public sealed record WorkerStatus(Guid Revision, string? Version, string Mode, bool Paused,
    int Rules, int Monitored, int Scheduled, int Manual, int Watchers, int Fallback,
    long Checks, string? Notice, IReadOnlyList<Observation> Recent, ProtectionStatus? Protection = null,
    DateTime? PauseUntilUtc = null, IReadOnlyDictionary<Guid, DateTime>? RulePauses = null,
    long AlertSequence = 0, Observation? LastAlert = null)
{
    // Older workers only supply Recent. A new worker can report unresolved
    // rules even after their checks have left the 60-entry display history.
    public Guid[]? UnresolvedRules { get; init; }
    public bool SplitDefaults { get; init; }
    public bool ScopeBlocked { get; init; }
    public int ExcludedDefaults { get; init; }

    // Scope of AlertSequence. A missing ID means an older worker whose
    // sequence cannot be safely compared across a lost connection.
    public Guid ObservationId { get; init; }
}

public enum WorkerAction
{
    Status, Activate, Pause, Resume, Check, ReturnToLegacy, Stop,
    Protect, Disarm, RepairOnce, Undo, KeepChanges, PauseHour, PauseRule, ResumeRule,
    // Appended to keep the v3 wire values stable. Older workers reject new actions.
    ProtectRemembered, ForgetRule, ApplyEdits
}
public sealed record WorkerRequest(WorkerAction Action, Guid Revision = default, string? Version = null,
    [property: System.Text.Json.Serialization.JsonRequired] int Protocol = 3, Guid RuleId = default)
{
    public string? BasedOn { get; init; }
}
public sealed record WorkerReply(WorkerStatus? Status, string? Error = null,
    [property: System.Text.Json.Serialization.JsonRequired] int Protocol = 3);
