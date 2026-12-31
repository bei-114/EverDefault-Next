using System.Runtime.Versioning;
using System.Threading.Channels;
using EverDefault.Core.Model;
using Microsoft.Win32;
using WinRegistry = Microsoft.Win32.Registry;

namespace EverDefault.Next.Tests;

public sealed class RegistryMonitorTests
{
    private static CustomRegistryRule Rule(string path) => new()
    {
        KeyPatterns = [path], ValueName = "Color", ExpectedKind = "String",
        ExpectedData = "PrivateExampleData", MatchType = ValueMatchType.Exact
    };

    private static string NewSubkey() => @"Software\EverDefault.Next.Tests." + Guid.NewGuid().ToString("N");

    [Fact]
    public void DefaultAppInspectionChecksEffectiveChoiceForEveryDistinctWatchedTarget()
    {
        if (!OperatingSystem.IsWindows()) return;
        var rule = new DefaultAppRule
        {
            Extensions = ["PDF", ".pdf", ".private"], ProgId = "Private.Viewer",
            ProgIdMap = new() { [".pdf"] = "Reader" }, Protocols = ["MAILTO:", "mailto"],
            ProtocolProgId = "Private.Mail", Action = RuleAction.Restore
        };
        var targets = RegistryInspector.Targets(rule);
        Assert.Equal(3, targets.Count);
        Assert.EndsWith(@"\FileExts\.pdf\UserChoice", targets[0].Path.SubKey);
        Assert.EndsWith(@"\UrlAssociations\mailto\UserChoice", targets[2].Path.SubKey);
        var choices = new Dictionary<string, DefaultCatalog.Choice>
        {
            [".pdf"] = new("READER", "Reader"),
            [".private"] = new("Private.Viewer", "Private.Viewer"),
            ["mailto"] = new("Private.Mail", "Undecided")
        };
        Inspection Inspect() => RegistryInspector.CheckAssociations(targets, key => choices[key]);

        var stale = Inspect();
        Assert.True(stale.Success);
        Assert.False(stale.Matches);
        Assert.False(stale.Repaired);
        Assert.Contains("仅观察", stale.Message);
        Assert.Contains("1 项", stale.Message);
        Assert.DoesNotContain("Private", stale.Message);
        Assert.DoesNotContain("mailto", stale.Message);
        choices["mailto"] = new(null, "Private.Mail");
        Assert.False(Inspect().Matches);
        choices["mailto"] = new("Other", "Other");
        Assert.False(Inspect().Matches);
        choices["mailto"] = new("Private.Mail", "private.mail");
        Assert.True(Inspect().Matches);
    }

    [Fact]
    public void PartialShellFailuresNeverReportAgreementOrExposeIdentifiers()
    {
        if (!OperatingSystem.IsWindows()) return;
        var targets = RegistryInspector.Targets(new DefaultAppRule
        {
            Extensions = [".example", ".denied", ".unknown"], ProgId = "Private"
        });
        var inspection = RegistryInspector.CheckAssociations(targets, key => key switch
        {
            ".denied" => throw new UnauthorizedAccessException("Private"),
            ".unknown" => throw new System.Runtime.InteropServices.COMException("Private"),
            _ => new("Private", "Other")
        });
        Assert.False(inspection.Success);
        Assert.Null(inspection.Matches);
        Assert.Contains("1 项有差异", inspection.Message);
        Assert.Contains("1 项无读取权限", inspection.Message);
        Assert.Contains("1 项查询失败", inspection.Message);
        Assert.DoesNotContain("Private", inspection.Message);
    }

    [Fact]
    public void InvalidFormatsPreventPartialSubscriptionsAndShellQueries()
    {
        if (!OperatingSystem.IsWindows()) return;
        foreach (var invalid in new[] { @"..\bad", "C:file", "..txt", "a/b", ".bad\0", ".a|b", ".a b" })
            Assert.Empty(RegistryInspector.Targets(new DefaultAppRule { Extensions = [".pdf", invalid], ProgId = "Reader" }));
        foreach (var invalid in new[] { ".jpg", "1http", "scheme::", "x y", "mailto:user", "http://a" })
            Assert.Empty(RegistryInspector.Targets(new DefaultAppRule { Protocols = ["https", invalid], ProtocolProgId = "Web" }));
    }

    [Fact]
    public void RejectsUnsupportedTargetsWithoutGuessingOrDisclosingDetails()
    {
        if (!OperatingSystem.IsWindows()) return;
        RuleBase[] rules =
        [
            Rule(@"HKCU\Software\PrivateExample\*"),
            Rule(@"HKCR\PrivateExample"),
            Rule(@"HKLM"),
            Rule("HKCU\\Software\\PrivateExample\0Ignored"),
            new DefaultAppRule { Extensions = [@"..\PrivateExample"], ProgId = "PrivateExample" },
            new NameSpaceRule { MatchType = NameSpaceMatchType.DisplayName, MatchPattern = "PrivateExample" }
        ];
        foreach (var rule in rules)
        {
            var check = RegistryInspector.Check(rule, []);
            Assert.True(check.Success);
            Assert.Null(check.Matches);
            Assert.DoesNotContain("PrivateExample", check.Message);
        }
    }

    [Fact]
    public void MissingValueAndMissingBaselineAreDifferent()
    {
        if (!OperatingSystem.IsWindows()) return;
        var subkey = NewSubkey();
        var rule = Rule(@"HKCU\" + subkey);
        var missing = RegistryInspector.Check(rule, []);
        Assert.True(missing.Success);
        Assert.False(missing.Matches);
        Assert.DoesNotContain(subkey, missing.Message);
        Assert.DoesNotContain(rule.ExpectedData, missing.Message);

        rule.MatchType = ValueMatchType.AnyChange;
        var baseline = new BaselineRecord
        {
            RuleId = rule.Id, KeyPath = @"HKEY_CURRENT_USER\" + subkey.ToUpperInvariant(),
            ValueName = "color", Exists = false
        };
        Assert.Null(RegistryInspector.Check(rule, []).Matches);
        Assert.True(RegistryInspector.Check(rule, [baseline]).Matches);
        Assert.Null(RegistryInspector.Check(rule, [baseline, baseline]).Matches);
        baseline.Exists = true;
        Assert.Null(RegistryInspector.Check(rule, [baseline]).Matches);
        baseline.ValueKind = "String";
        baseline.Data = "";
        Assert.False(RegistryInspector.Check(rule, [baseline]).Matches);
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void GroupsMissingKeysAndReleasesFallbacksOnReconfigure()
    {
        if (!OperatingSystem.IsWindows()) return;
        var subkey = NewSubkey();
        var first = Rule(@"HKCU\" + subkey);
        var second = Rule(@"HKEY_CURRENT_USER\" + subkey.ToUpperInvariant());
        first.PausedUntilUtc = DateTime.UtcNow.AddHours(1);
        second.ValueName = "Theme";
        using var monitor = new RegistryMonitor(_ => { });
        monitor.Configure([first, second, new CustomRegistryRule { Mode = RuleMode.Manual },
            new CustomRegistryRule { Mode = RuleMode.Schedule }, new CustomRegistryRule { Enabled = false }]);
        Assert.Equal(0, monitor.ActiveCount);
        Assert.Equal(1, monitor.FallbackCount);
        monitor.Configure([]);
        Assert.Equal(0, monitor.FallbackCount);
        monitor.Dispose();
        Assert.Throws<ObjectDisposedException>(() => monitor.Configure([]));
    }

    // Only hosted Windows CI writes a single private, newly generated HKCU test key.
    private static bool HostedCi => OperatingSystem.IsWindows() &&
        Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true" &&
        Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") == "github-hosted" &&
        Environment.GetEnvironmentVariable("CI") == "true";

    private sealed class WindowsCiFactAttribute : FactAttribute
    {
        public WindowsCiFactAttribute()
        {
            if (!HostedCi)
                Skip = "仅在 Windows GitHub Actions 中创建临时事件测试键。";
        }
    }

    [WindowsCiFact]
    [SupportedOSPlatform("windows")]
    public async Task NativeSignalIsSharedRearmedAndReconfigured()
    {
        Assert.True(HostedCi);
        var subkey = NewSubkey();
        using (var existing = WinRegistry.CurrentUser.OpenSubKey(subkey, false))
            Assert.Null(existing);

        var key = WinRegistry.CurrentUser.CreateSubKey(subkey);
        try
        {
            var first = Rule(@"HKCU\" + subkey);
            var second = Rule(@"HKEY_CURRENT_USER\" + subkey);
            second.PausedUntilUtc = DateTime.UtcNow.AddMinutes(5);
            var changes = Channel.CreateUnbounded<Guid>();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            using var monitor = new RegistryMonitor(id => changes.Writer.TryWrite(id));
            monitor.Configure([first, second]);
            Assert.Equal(1, monitor.ActiveCount);
            Assert.Equal(0, monitor.FallbackCount);

            key.SetValue("Color", first.ExpectedData, RegistryValueKind.String);
            var ids = new HashSet<Guid>();
            while (ids.Count < 2)
                ids.Add(await changes.Reader.ReadAsync(deadline.Token));
            Assert.True(ids.SetEquals([first.Id, second.Id]));
            Assert.True(RegistryInspector.Check(first, []).Matches);

            key.SetValue("Color", 7, RegistryValueKind.DWord);
            await changes.Reader.ReadAsync(deadline.Token);
            Assert.False(RegistryInspector.Check(first, []).Matches);
            first.ExpectedKind = "DWord";
            first.ExpectedData = "7";
            Assert.True(RegistryInspector.Check(first, []).Matches);

            monitor.Configure([second]);
            Assert.Equal(1, monitor.ActiveCount);
            while (changes.Reader.TryRead(out _)) { }
            key.SetValue("Color", "Third");
            Assert.Equal(second.Id, await changes.Reader.ReadAsync(deadline.Token));
            monitor.Configure([]);
            Assert.Equal(0, monitor.ActiveCount);
        }
        finally
        {
            key.Dispose();
            WinRegistry.CurrentUser.DeleteSubKey(subkey, throwOnMissingSubKey: false);
        }
    }
}
