using EverDefault.Core.Model;

namespace EverDefault.Next.Tests;

public class ObservationPlanTests
{
    private static CustomRegistryRule Preference() => new()
    {
        Name = "Theme", KeyPatterns = [@"HKCU\Software\Fixture"], ValueName = "Colour",
        MatchType = ValueMatchType.Exact, ExpectedKind = "String", ExpectedData = "mint",
        Action = RuleAction.LogOnly, OnMismatch = RuleAction.LogOnly
    };

    [Fact]
    public void SplitBuildsPreviewsForOwnedTargetsOnlyAndKeepsTheEditionIntact()
    {
        var preference = Preference();
        var apps = Enumerable.Range(0, 9999).Select(i => new DefaultAppRule
        {
            Name = $"Example-{i}", Extensions = [$".demo{i}"], ProgId = "Demo", Action = RuleAction.LogOnly
        }).ToArray();
        var data = RuleBook.New() with
        {
            Rules = [.. apps, preference],
            Baselines = [new() { RuleId = apps[0].Id }, new() { RuleId = preference.Id }]
        };
        Assert.Same(data, ObservationPlan.Owned(data, false));
        var owned = ObservationPlan.Owned(data, true);
        Assert.Same(preference, Assert.Single(owned.Rules));
        Assert.Equal(preference.Id, Assert.Single(owned.Baselines).RuleId);
        Assert.Same(preference, Assert.Single(ObservationPlan.Candidates(owned, DateTime.UtcNow, OsFamily.Win11, false)));
        Assert.Equal(10000, data.Rules.Count);
        Assert.Equal(2, data.Baselines.Count);
    }

    [Fact]
    public void SamePauseControlsLoginAndSessionButOnlySessionSchedulesTheWakeup()
    {
        var preference = Preference();
        var data = RuleBook.New() with { Rules = [preference] };
        var now = DateTime.UtcNow;
        var until = now.AddHours(1);
        ObservationPlan.ApplyPauses(data, new(null, new() { [preference.Id] = until }));
        Assert.Empty(ObservationPlan.Candidates(data, now, OsFamily.Win11, false));
        Assert.Single(ObservationPlan.Candidates(data, now, OsFamily.Win11, true));
        Assert.Single(ObservationPlan.Candidates(data, until, OsFamily.Win11, false));
        ObservationPlan.ApplyPauses(data, new(until, new() { [preference.Id] = DateTime.UnixEpoch }));
        Assert.Empty(ObservationPlan.Candidates(data, now, OsFamily.Win11, false));
        ObservationPlan.ApplyPauses(data, new(DateTime.UnixEpoch, []));
        Assert.Single(ObservationPlan.Candidates(data, now, OsFamily.Win11, false));
        Assert.Throws<InvalidOperationException>(() =>
            ObservationPlan.ApplyPauses(data, new(null, new() { [Guid.NewGuid()] = until })));
    }
}
