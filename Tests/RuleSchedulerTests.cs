using EverDefault.Core.Model;

namespace EverDefault.Next.Tests;

public sealed class RuleSchedulerTests
{
    private static readonly DateTime Start = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
    private readonly RuleScheduler _scheduler = new();

    private static DefaultAppRule Periodic(int seconds) =>
        new() { Mode = RuleMode.Schedule, IntervalSeconds = seconds };

    [Fact]
    public void OnlyMonitorsStartImmediatelyAndBatchesAreStable()
    {
        var first = new DefaultAppRule();
        var second = new DefaultAppRule();
        var periodic = Periodic(1);
        var manual = new DefaultAppRule { Mode = RuleMode.Manual };
        var disabled = new DefaultAppRule { Enabled = false };
        _scheduler.Configure([first, second, manual, periodic, disabled, first], Start);
        foreach (var id in new[] { first.Id, manual.Id, periodic.Id, disabled.Id, Guid.NewGuid() })
            _scheduler.Notify(id, Start);

        Assert.Empty(_scheduler.TakeDue(Start, 0));
        Assert.Equal(first.Id, Assert.Single(_scheduler.TakeDue(Start, 1)));
        Assert.Equal(second.Id, Assert.Single(_scheduler.TakeDue(Start)));
        Assert.Empty(_scheduler.TakeDue(Start.AddSeconds(4)));
        Assert.Equal(periodic.Id, Assert.Single(_scheduler.TakeDue(Start.AddSeconds(5))));
        Assert.Empty(_scheduler.TakeDue(Start.AddDays(1)));
    }

    [Fact]
    public void ReconfigureMaintainsUnchangedDeadlineButResetsChangedInterval()
    {
        var old = Periodic(60);
        _scheduler.Configure([old], Start);
        var updated = Periodic(60);
        updated.Id = old.Id;
        updated.Name = "已改名";
        _scheduler.Configure([updated], Start.AddSeconds(58));
        Assert.Equal(Start.AddSeconds(60), _scheduler.Snapshot()[old.Id]);
        Assert.Equal(old.Id, Assert.Single(_scheduler.TakeDue(Start.AddSeconds(60))));
        _scheduler.Complete(old.Id, Start.AddSeconds(60), true);
        updated.IntervalSeconds = 30;
        _scheduler.Configure([updated], Start.AddSeconds(61));
        Assert.Equal(Start.AddSeconds(91), _scheduler.Snapshot()[old.Id]);
    }

    [Fact]
    public void PauseKeepsProgressAndWillRecheckIdleMonitorAtExpiry()
    {
        var periodic = Periodic(10);
        var monitor = new DefaultAppRule();
        _scheduler.Configure([monitor, periodic], Start);
        Assert.Equal(monitor.Id, Assert.Single(_scheduler.TakeDue(Start)));
        _scheduler.Complete(monitor.Id, Start, true);

        monitor.PausedUntilUtc = periodic.PausedUntilUtc = Start.AddSeconds(25);
        _scheduler.Configure([monitor, periodic], Start.AddSeconds(8));
        var checkpoint = _scheduler.Snapshot();
        Assert.Equal(Start.AddSeconds(10), checkpoint[periodic.Id]);
        Assert.Empty(_scheduler.TakeDue(Start.AddSeconds(24)));
        Assert.Equal(new[] { monitor.Id, periodic.Id }, _scheduler.TakeDue(Start.AddSeconds(25)));
    }

    [Fact]
    public void EndingPauseEarlyUsesOriginalDueTime()
    {
        var rule = Periodic(20);
        rule.PausedUntilUtc = Start.AddDays(1);
        _scheduler.Configure([rule], Start);
        rule.PausedUntilUtc = null;
        _scheduler.Configure([rule], Start.AddSeconds(10));
        Assert.Empty(_scheduler.TakeDue(Start.AddSeconds(19)));
        Assert.Equal(rule.Id, Assert.Single(_scheduler.TakeDue(Start.AddSeconds(20))));
    }

    [Fact]
    public void SleepSkipsMissedIntervalsAndRestartCanReplayUnfinishedWork()
    {
        var rule = Periodic(30);
        _scheduler.Configure([rule], Start);
        var wake = Start.AddDays(30);
        Assert.Equal(rule.Id, Assert.Single(_scheduler.TakeDue(wake)));
        var checkpoint = _scheduler.Snapshot();
        var restored = new RuleScheduler();
        restored.Configure([rule], wake, checkpoint);
        Assert.Equal(rule.Id, Assert.Single(restored.TakeDue(wake)));
        Assert.Empty(restored.TakeDue(wake));
        restored.Complete(rule.Id, wake.AddMinutes(10), true);
        Assert.Empty(restored.TakeDue(wake.AddMinutes(10)));
        Assert.Equal(wake.AddMinutes(10).AddSeconds(30), restored.Snapshot()[rule.Id]);
        Assert.Equal(Start.AddSeconds(30), checkpoint[rule.Id]);
    }

    [Fact]
    public void BusyMonitorCoalescesUntilQuietAndRetainsEventsDuringExecution()
    {
        var rule = new DefaultAppRule();
        _scheduler.Configure([rule], Start);
        Assert.Equal(rule.Id, Assert.Single(_scheduler.TakeDue(Start)));
        _scheduler.Notify(rule.Id, Start.AddMilliseconds(10));
        _scheduler.Notify(rule.Id, Start.AddMilliseconds(150));
        _scheduler.Complete(rule.Id, Start.AddMilliseconds(200), true);
        Assert.Empty(_scheduler.TakeDue(Start.AddMilliseconds(399)));
        Assert.Equal(rule.Id, Assert.Single(_scheduler.TakeDue(Start.AddMilliseconds(400))));
        _scheduler.Complete(rule.Id, Start.AddSeconds(1), true);
        Assert.Empty(_scheduler.Snapshot());
        Assert.Empty(_scheduler.TakeDue(Start.AddDays(1)));
    }

    [Fact]
    public void ContinuousEventsCannotPostponeWorkIndefinitely()
    {
        var rule = new DefaultAppRule();
        _scheduler.Configure([rule], Start);
        Assert.Single(_scheduler.TakeDue(Start));
        _scheduler.Complete(rule.Id, Start, true);
        for (int i = 0; i < 20; i++)
        {
            var now = Start.AddMilliseconds(i * 100);
            _scheduler.Notify(rule.Id, now);
            _scheduler.Configure([rule], now);
        }
        Assert.Empty(_scheduler.TakeDue(Start.AddMilliseconds(1999)));
        Assert.Equal(rule.Id, Assert.Single(_scheduler.TakeDue(Start.AddSeconds(2))));
    }

    [Theory]
    [InlineData(RuleMode.Schedule)]
    [InlineData(RuleMode.Monitor)]
    public void RetryDelaySurvivesReconfigurationAndResetsOnSuccess(RuleMode mode)
    {
        var rule = new DefaultAppRule { Mode = mode, IntervalSeconds = 5 };
        _scheduler.Configure([rule], Start);
        var now = Start.AddSeconds(5);
        foreach (int seconds in new[] { 1, 2, 4, 8, 16, 32, 60, 60 })
        {
            Assert.Equal(rule.Id, Assert.Single(_scheduler.TakeDue(now)));
            _scheduler.Complete(rule.Id, now, false);
            _scheduler.Configure([rule], now);
            _scheduler.Notify(rule.Id, now);
            now = now.AddSeconds(seconds);
            Assert.Empty(_scheduler.TakeDue(now.AddTicks(-1)));
        }

        Assert.Single(_scheduler.TakeDue(now));
        _scheduler.Complete(rule.Id, now, true);
        _scheduler.Notify(rule.Id, now);
        now = now.AddSeconds(5);
        Assert.Single(_scheduler.TakeDue(now));
        _scheduler.Complete(rule.Id, now, false);
        Assert.Equal(now.AddSeconds(1), _scheduler.Snapshot()[rule.Id]);
    }

    [Fact]
    public void OldCompletionCannotRescheduleNewRuleOrDispatchSameIdConcurrently()
    {
        var rule = new DefaultAppRule();
        _scheduler.Configure([rule], Start);
        Assert.Single(_scheduler.TakeDue(Start));
        _scheduler.Configure([], Start);
        Assert.Empty(_scheduler.Snapshot());
        _scheduler.Configure([rule], Start.AddSeconds(1));
        Assert.Empty(_scheduler.TakeDue(Start.AddSeconds(2)));
        _scheduler.Complete(rule.Id, Start.AddSeconds(2), false);
        Assert.Equal(rule.Id, Assert.Single(_scheduler.TakeDue(Start.AddSeconds(2))));
        _scheduler.Complete(rule.Id, Start.AddSeconds(2), true);
        _scheduler.Complete(rule.Id, Start.AddSeconds(2), false);
        Assert.Empty(_scheduler.Snapshot());
    }
}
