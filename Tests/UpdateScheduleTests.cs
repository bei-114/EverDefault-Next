using System.Text.Json;

namespace EverDefault.Next.Tests;

public sealed class UpdateScheduleTests
{
    private static readonly DateTime Start = new(2028, 1, 31, 12, 0, 0, DateTimeKind.Utc);
    private static readonly ReleaseResult NewRelease = new("3.0.1", true, false, "新版");

    private static UpdateSchedule RoundTrip(UpdateSchedule value) =>
        JsonSerializer.Deserialize<UpdateSchedule>(JsonSerializer.Serialize(value))!;

    [Fact]
    public void DefaultsAndInvalidPersistedSettingsCannotStartRequests()
    {
        var disabled = new UpdateSchedule();
        Assert.False(disabled.IsDue(Start));
        Assert.False(disabled.Begin(Start).Pending);
        Assert.False(new UpdateSchedule((UpdateCadence)99).IsDue(Start));
        Assert.False(new UpdateSchedule(UpdateCadence.Daily, Failures: -1).IsDue(Start));
        Assert.False(new UpdateSchedule(UpdateCadence.Daily, LastAttemptUtc: Start).IsDue(Start));
        Assert.False(new UpdateSchedule(UpdateCadence.Daily, Pending: true).IsDue(Start));
        Assert.False(new UpdateSchedule(UpdateCadence.Daily).IsDue(DateTime.SpecifyKind(Start, DateTimeKind.Local)));
    }

    [Theory]
    [InlineData(UpdateCadence.Daily, 1)]
    [InlineData(UpdateCadence.Weekly, 7)]
    [InlineData(UpdateCadence.Monthly, 29)]
    public void CadencesCountFromCompletionAndSurviveReload(UpdateCadence cadence, int days)
    {
        var schedule = new UpdateSchedule().Configure(cadence, Start);
        Assert.True(schedule.IsDue(Start));
        var pending = RoundTrip(schedule.Begin(Start));
        Assert.True(pending.Pending);
        Assert.False(pending.IsDue(Start.AddSeconds(1)));
        Assert.Equal(pending, pending.Begin(Start.AddSeconds(1)));
        var done = Start.AddSeconds(2);
        var finished = RoundTrip(pending.Complete(done, NewRelease, out var notify));
        Assert.True(notify);
        Assert.False(finished.Pending);
        Assert.Equal(Start, finished.FirstAttemptUtc);
        Assert.Equal(Start, finished.LastAttemptUtc);
        Assert.Equal(done, finished.LastSuccessUtc);
        Assert.False(finished.IsDue(done.AddDays(days).AddTicks(-1)));
        Assert.True(finished.IsDue(done.AddDays(days)));
        Assert.False(finished.IsDue(Start.AddDays(-1)));
    }

    [Fact]
    public void InterruptedCheckRetriesAfterDelayAndFailuresBackOffToOneDay()
    {
        var state = RoundTrip(new UpdateSchedule(UpdateCadence.Weekly).Begin(Start));
        Assert.False(state.IsDue(Start.AddMinutes(14)));
        Assert.True(state.IsDue(Start.AddMinutes(15)));
        state = state.Begin(Start.AddMinutes(15));
        var time = Start.AddMinutes(15);
        foreach (int minutes in new[] { 30, 60, 120, 240, 480, 960, 1440, 1440 })
        {
            state = RoundTrip(state.Complete(time, null, out var notify));
            Assert.False(notify);
            Assert.Null(state.LastSuccessUtc);
            time = time.AddMinutes(minutes);
            Assert.False(state.IsDue(time.AddTicks(-1)));
            Assert.True(state.IsDue(time));
            state = state.Begin(time);
        }

        state = state.Complete(time, new ReleaseResult(null, false, false, "尚未发布"), out var found);
        Assert.False(found);
        Assert.Equal(0, state.Failures);
        Assert.Equal(Start, state.FirstAttemptUtc);
        Assert.Equal(time, state.LastAttemptUtc);
        Assert.Equal(time, state.LastSuccessUtc);
        Assert.False(state.IsDue(time.AddDays(1)));
        Assert.True(state.IsDue(time.AddDays(7)));
    }

    [Fact]
    public void OneNotificationPerReleaseIncludingPromotionFromPreview()
    {
        var preview = NewRelease with { IsPreview = true };
        var state = new UpdateSchedule(UpdateCadence.Daily).Begin(Start).Complete(Start, preview, out var first);
        Assert.True(first);
        state = RoundTrip(state).Begin(Start.AddDays(1)).Complete(Start.AddDays(1), preview, out var again);
        Assert.False(again);
        state = state.Begin(Start.AddDays(2)).Complete(Start.AddDays(2), NewRelease, out var stable);
        Assert.True(stable);
        state = RoundTrip(state).Begin(Start.AddDays(3)).Complete(Start.AddDays(3), NewRelease, out var repeat);
        Assert.False(repeat);
        Assert.Equal(NewRelease.Latest, state.LastNotified);
        var newer = NewRelease with { Latest = "3.1.0" };
        state = state.Begin(Start.AddDays(4)).Complete(Start.AddDays(4), newer, out var updated);
        Assert.True(updated);
        Assert.Equal(newer.Latest, state.LastNotified);
    }

    [Fact]
    public void DisableWhilePendingRejectsLateResults()
    {
        var pending = new UpdateSchedule(UpdateCadence.Daily).Begin(Start);
        var off = pending.Configure(UpdateCadence.Off, Start.AddSeconds(1));
        Assert.False(off.Pending);
        Assert.False(off.IsDue(Start.AddYears(1)));
        Assert.Equal(off, off.Complete(Start.AddSeconds(2), NewRelease, out var ignored));
        Assert.False(ignored);
        Assert.Null(off.LastSuccessUtc);
    }

    [Fact]
    public void SuccessfulManualCheckAvoidsImmediateAutomaticQueryAndDuplicateNotification()
    {
        var state = new UpdateSchedule(UpdateCadence.Daily).Seen(Start, NewRelease);
        Assert.False(state.IsDue(Start));
        var tomorrow = Start.AddDays(1);
        state = state.Begin(tomorrow).Complete(tomorrow, NewRelease, out var duplicate);
        Assert.False(duplicate);
        Assert.Equal(Start, state.FirstAttemptUtc);
        Assert.Equal(tomorrow, state.LastAttemptUtc);
    }
}
