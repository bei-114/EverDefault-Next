using EverDefault.Core.Model;

namespace EverDefault.Next.Tests;

public sealed class DefaultRuleCoverageTests
{
    [Fact]
    public void UsesEffectiveFileAndProtocolMappingsAndIgnoresApplicationNames()
    {
        var app = new DefaultAppRule
        {
            AppName = "Same label", Extensions = ["PNG", ".Jpg", ".http"],
            ProgId = " Viewer.Photo ", ProgIdMap = new() { [".png"] = "Viewer.Png" },
            Protocols = ["HTTP:", "https"], ProtocolProgId = " Demo.Browser "
        };
        var index = new DefaultRuleCoverage([new NameSpaceRule(), new CustomRegistryRule(), app]);
        Assert.Equal(DefaultCoverage.Covered, index.Check(".PNG", "viewer.png"));
        Assert.Equal(DefaultCoverage.Conflict, index.Check(".png", "Viewer.Photo"));
        Assert.Equal(DefaultCoverage.Covered, index.Check(".jpg", "Viewer.Photo"));
        Assert.Equal(DefaultCoverage.Covered, index.Check("http", "Demo.Browser"));
        Assert.Equal(DefaultCoverage.Conflict, index.Check("HTTPS:", "Viewer.Photo"));
        Assert.Equal(DefaultCoverage.Covered, index.Check(".http", "Viewer.Photo"));
        Assert.Equal(DefaultCoverage.Available, index.Check(".gif", "Viewer.Photo"));
        Assert.Equal(DefaultCoverage.Available, index.Check("mailto", "Demo.Browser"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExistingConflictsAndDisabledCopiesDoNotDependOnIterationOrder(bool reverse)
    {
        DefaultAppRule[] rules =
        [
            new() { Extensions = [".abc", ".off", ".xyz"], ProgId = "Disabled", Enabled = false },
            new() { Extensions = [".abc", ".xyz"], ProgId = "Preferred" },
            new() { Extensions = [".xyz"], ProgId = "Other" },
            new() { Extensions = [".xyz"], ProgId = "Preferred" }
        ];
        var index = new DefaultRuleCoverage(reverse ? rules.Reverse() : rules);
        Assert.Equal(DefaultCoverage.Covered, index.Check(".abc", "Preferred"));
        Assert.Equal(DefaultCoverage.Disabled, index.Check(".off", "Disabled"));
        Assert.Equal(DefaultCoverage.Conflict, index.Check(".xyz", "Preferred"));
        Assert.Equal(DefaultCoverage.Conflict, index.Check(".xyz", "Other"));
    }

    [Fact]
    public void PausedAndIncompleteRulesStillOwnTheirTargets()
    {
        var app = new DefaultAppRule
        {
            Extensions = [".jpg"], ProgId = "Demo.Pic", Protocols = ["http"],
            PausedUntilUtc = DateTime.UtcNow.AddHours(1)
        };
        var index = new DefaultRuleCoverage([app]);
        Assert.Equal(DefaultCoverage.Covered, index.Check(".jpg", "Demo.Pic"));
        Assert.Equal(DefaultCoverage.Conflict, index.Check("http", "Demo.Browser"));
    }
}
