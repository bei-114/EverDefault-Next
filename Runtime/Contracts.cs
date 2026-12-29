namespace EverDefault.Next;

public sealed record Inspection(bool Success, bool? Matches, string Message);

public sealed record Observation(DateTime CheckedUtc, Guid RuleId, string RuleName, bool Success,
    bool? Matches, string Message)
{
    public string Summary => $"{CheckedUtc.ToLocalTime():MM-dd HH:mm:ss}  ·  {RuleName}  ·  " +
        (!Success ? "检查失败" : Matches switch { true => "一致", false => "发现差异", _ => "需复核" }) +
        $"  ·  {Message}";
}

public sealed record WorkerStatus(Guid Revision, string? Version, string Mode, bool Paused,
    int Rules, int Monitored, int Scheduled, int Manual, int Watchers, int Fallback,
    long Checks, string? Notice, IReadOnlyList<Observation> Recent, ProtectionStatus? Protection = null);

public enum WorkerAction
{
    Status, Activate, Pause, Resume, Check, ReturnToLegacy, Stop,
    Protect, Disarm, RepairOnce, Undo, KeepChanges
}
public sealed record WorkerRequest(WorkerAction Action, Guid Revision = default, string? Version = null,
    [property: System.Text.Json.Serialization.JsonRequired] int Protocol = 3, Guid RuleId = default);
public sealed record WorkerReply(WorkerStatus? Status, string? Error = null,
    [property: System.Text.Json.Serialization.JsonRequired] int Protocol = 3);
