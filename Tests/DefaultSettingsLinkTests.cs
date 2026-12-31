using App = EverDefault.Next.DefaultSettingsLink.Registration;

namespace EverDefault.Next.Tests;

// Pure fixtures only. No registry reads or Settings activation on any OS.
public sealed class DefaultSettingsLinkTests
{
    private const string General = "ms-settings:defaultapps";
    private const string Capabilities = @"Software\Demo\Capabilities";
    private static readonly App Demo = new(false, "Demo", Capabilities);

    [Theory]
    [InlineData(19045, 9999, false)]
    [InlineData(22000, 1816, false)]
    [InlineData(22000, 1817, true)]
    [InlineData(22621, 1554, false)]
    [InlineData(22621, 1555, true)]
    [InlineData(22631, 0, true)]
    [InlineData(26100, 0, true)]
    public void ProbesOnlySupportedBuilds(int build, int revision, bool supported)
    {
        int checkedRevision = 0, enumerated = 0, queried = 0;
        string uri = DefaultSettingsLink.Resolve(".pdf", "Demo.PDF", build,
            () => { checkedRevision++; return revision; },
            () => { enumerated++; return [Demo]; },
            (_, _, _) => { queried++; return "demo.pdf"; });
        Assert.Equal(build is 22000 or 22621 ? 1 : 0, checkedRevision);
        Assert.Equal(supported ? 1 : 0, enumerated);
        Assert.Equal(enumerated, queried);
        Assert.Equal(supported ? General + "?registeredAppMachine=Demo" : General, uri);
    }

    [Theory]
    [InlineData(true, ".png", "FileAssociations", "registeredAppUser")]
    [InlineData(false, "https", "URLAssociations", "registeredAppMachine")]
    public void ReadsOnlyTheRequestedCapabilityAndEscapesTheRegisteredName(bool user, string target,
        string category, string parameter)
    {
        List<(bool, string, string)> reads = [];
        var uri = DefaultSettingsLink.Resolve(target, "Reader.1", 22631, () => 0,
            () => [new(user, "图 A+&x=?#%", Capabilities)],
            (scope, path, key) => { reads.Add((scope, path, key)); return "Reader.1"; });
        Assert.Equal((user, Capabilities + "\\" + category, target), Assert.Single(reads));
        Assert.Equal(General + "?" + parameter + "=%E5%9B%BE%20A%2B%26x%3D%3F%23%25", uri);
    }

    [Theory]
    [InlineData("", "X")]
    [InlineData("https:", "X")]
    [InlineData(".png&name=foo", "X")]
    [InlineData(".png\0.jpg", "X")]
    [InlineData(@"..\Test", "X")]
    [InlineData("https", "Undecided")]
    [InlineData(".png", "")]
    [InlineData(".png", "X\0Y")]
    [InlineData(".pdf", @"C:\App\open.exe")]
    public void InvalidInputDoesNotTriggerRegistrationReads(string target, string expected)
    {
        bool probed = false;
        var uri = DefaultSettingsLink.Resolve(target, expected, 22000, () => { probed = true; return 1817; },
            () => { probed = true; return [Demo]; }, (_, _, _) => expected);
        Assert.Equal(General, uri);
        Assert.False(probed);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(@"Software\..\Capabilities")]
    [InlineData(@"Software\Foo\Shell\Open\Command")]
    [InlineData(@"\\server\share\Capabilities")]
    [InlineData(@"Software\%variable%\Capabilities")]
    [InlineData(@"System\Demo\Capabilities")]
    public void DoesNotFollowArbitraryRegistryPaths(string? path)
    {
        bool opened = false;
        var uri = DefaultSettingsLink.Resolve(".jpg", "X", 22631, () => 0,
            () => [Demo with { Capabilities = path }], (_, _, _) => { opened = true; return "X"; });
        Assert.False(opened);
        Assert.Equal(General, uri);
    }

    [Fact]
    public void MustFindOneExactMatchAcrossBothHives()
    {
        string Link(params App[] apps) => DefaultSettingsLink.Resolve("mailto", "Mail.1", 22631, () => 0,
            () => apps, (_, path, _) => path.StartsWith(Capabilities) ? "Mail.1" : "Mail.10");
        var other = new App(true, "Other", @"Software\Other\Capabilities");
        Assert.Equal(General, Link());
        Assert.Equal(General, Link(other));
        Assert.Equal(General, Link(Demo, Demo with { User = true }));
        Assert.Equal(General, Link(Demo, Demo with { Name = "Another" }));
        Assert.Equal(General, Link(Demo with { Name = "Bad\nName" }));
        Assert.Equal(General + "?registeredAppMachine=Demo", Link(other, Demo));
    }

    [Fact]
    public void FailuresAndTruncatedScansNeverReuseAPartialMatch()
    {
        var other = new App(true, "Other", @"Software\Other\Capabilities");
        Assert.Equal(General, DefaultSettingsLink.Resolve(".png", "X", 22000, () => throw new IOException(),
            () => [Demo], (_, _, _) => "X"));
        Assert.Equal(General, DefaultSettingsLink.Resolve(".png", "X", 22631, () => 0,
            () => [Demo, other], (user, _, _) => user ? throw new UnauthorizedAccessException() : "X"));
        int queries = 0;
        var link = DefaultSettingsLink.Resolve(".png", "X", 22631, () => 0,
            () => Enumerable.Repeat(other, DefaultSettingsLink.MaxRegistrations).Prepend(Demo),
            (user, _, _) => { queries++; return user ? null : "X"; });
        Assert.Equal(DefaultSettingsLink.MaxRegistrations, queries);
        Assert.Equal(General, link);
    }
}
