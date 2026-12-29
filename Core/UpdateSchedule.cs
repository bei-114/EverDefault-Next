using System.Text.Json.Serialization;

namespace EverDefault.Next;

public enum UpdateCadence { Off, Daily, Weekly, Monthly }

/// <summary>只计算时间和提示状态。请求前保存 Begin 的结果，以便异常退出后也遵守重试间隔。</summary>
public sealed record UpdateSchedule(
    UpdateCadence Cadence = UpdateCadence.Off,
    DateTime? FirstAttemptUtc = null,
    DateTime? LastAttemptUtc = null,
    DateTime? LastSuccessUtc = null,
    int Failures = 0,
    string? LastNotified = null,
    bool LastWasPreview = false,
    bool Pending = false)
{
    private const int MaxFailures = 8;

    [JsonIgnore]
    public bool IsValid =>
        Enum.IsDefined(Cadence) && Failures is >= 0 and <= MaxFailures &&
        LastNotified is not { Length: > 128 } && !(Pending && Cadence == UpdateCadence.Off) &&
        (FirstAttemptUtc == null
            ? LastAttemptUtc == null && LastSuccessUtc == null && !Pending && Failures == 0
            : FirstAttemptUtc.Value.Kind == DateTimeKind.Utc && LastAttemptUtc?.Kind == DateTimeKind.Utc &&
              FirstAttemptUtc <= LastAttemptUtc && (LastSuccessUtc == null ||
                  LastSuccessUtc.Value.Kind == DateTimeKind.Utc && FirstAttemptUtc <= LastSuccessUtc));

    public UpdateSchedule Configure(UpdateCadence cadence, DateTime utc)
    {
        if (!Enum.IsDefined(cadence)) throw new ArgumentOutOfRangeException(nameof(cadence));
        if (utc.Kind != DateTimeKind.Utc) throw new ArgumentException("请传入 UTC 时间。", nameof(utc));
        if (!IsValid || LastAttemptUtc > utc || LastSuccessUtc > utc) return new(cadence);
        if (Cadence == cadence) return this;
        return this with { Cadence = cadence, Pending = false };
    }

    public bool IsDue(DateTime utc)
    {
        if (utc.Kind != DateTimeKind.Utc || Cadence == UpdateCadence.Off || !IsValid) return false;
        if (Pending || Failures > 0)
        {
            // 中断的请求同样退避。15 分钟起，每次加倍，最多一天。
            int power = Pending ? Failures : Failures - 1;
            var retry = TimeSpan.FromMinutes(Math.Min(24 * 60, 15 << power));
            return utc - LastAttemptUtc!.Value >= retry;
        }

        if (LastSuccessUtc is not DateTime last) return true;
        return Cadence switch
        {
            UpdateCadence.Daily => utc - last >= TimeSpan.FromDays(1),
            UpdateCadence.Weekly => utc - last >= TimeSpan.FromDays(7),
            UpdateCadence.Monthly => !(last.Year == 9999 && last.Month == 12) && utc >= last.AddMonths(1),
            _ => false
        };
    }

    public UpdateSchedule Begin(DateTime utc) => !IsDue(utc) ? this : this with
    {
        FirstAttemptUtc = FirstAttemptUtc ?? utc,
        LastAttemptUtc = utc,
        Pending = true,
        Failures = Pending ? Math.Min(MaxFailures, Failures + 1) : Failures
    };

    public UpdateSchedule Complete(DateTime utc, ReleaseResult? result, out bool notify)
    {
        notify = false;
        if (!Pending || !IsValid || utc.Kind != DateTimeKind.Utc) return this;
        if (result == null)
            return this with { Pending = false, Failures = Math.Min(MaxFailures, Failures + 1) };

        notify = result.UpdateAvailable && !string.IsNullOrWhiteSpace(result.Latest) &&
            (LastNotified != result.Latest || LastWasPreview != result.IsPreview);
        return this with
        {
            Pending = false,
            Failures = 0,
            LastSuccessUtc = utc < LastAttemptUtc ? LastAttemptUtc : utc,
            LastNotified = notify ? result.Latest : LastNotified,
            LastWasPreview = notify ? result.IsPreview : LastWasPreview
        };
    }

    // 用户在设置窗口已成功手动查询，保存时不必立刻再查同一版本。
    public UpdateSchedule Seen(DateTime utc, ReleaseResult result)
    {
        if (Cadence == UpdateCadence.Off || !IsValid || utc.Kind != DateTimeKind.Utc ||
            LastAttemptUtc > utc || LastSuccessUtc > utc)
            return this;
        return (this with { FirstAttemptUtc = FirstAttemptUtc ?? utc, LastAttemptUtc = utc, Pending = true })
            .Complete(utc, result, out _);
    }
}
