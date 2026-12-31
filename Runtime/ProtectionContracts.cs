namespace EverDefault.Next;

// SubKey is relative to HKCU. A missing key is an error. Only a successful
// lookup of a missing named value may return ProtectedValue(false).
public sealed record ValueTarget(string SubKey, string Name);
public sealed record ProtectedValue(bool Exists, string? Kind = null, string? Data = null);
public sealed record PlannedValue(ValueTarget Target, ProtectedValue Desired);
public sealed record ProtectionPlan(IReadOnlyList<PlannedValue> Values, string? Rejection = null);
public sealed record RepairEntry(string Version, Guid RuleId, ValueTarget Target,
    ProtectedValue Before, ProtectedValue Desired);

public interface IValueStore
{
    ProtectedValue Read(ValueTarget target);
    bool TryReplace(ValueTarget target, ProtectedValue expected, ProtectedValue desired);
}

public sealed record ProtectionStatus(bool Available, Guid[] Armed, int Pending, string? JournalVersion,
    string? Message, bool JournalFault = false)
{
    public Guid[] Remembered { get; init; } = [];
    public bool SupportsRemembering { get; init; }
}
