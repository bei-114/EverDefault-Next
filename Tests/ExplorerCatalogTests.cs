using EverDefault.Core.Model;

namespace EverDefault.Next.Tests;

public sealed class ExplorerCatalogTests
{
    private const string MyComputer = @"HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\MyComputer\NameSpace";
    private const string Desktop = @"HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\Desktop\NameSpace";
    private const string RecycleBin = "{645FF040-5081-101B-9F08-00AA002F954E}";
    private const string Other = "{7D538940-ACD9-41BB-BCEA-CDB0B5476151}";

    [Fact]
    public void OnlyReadsSixKnownLocationsAndDistinguishesMissingFromDenied()
    {
        var roots = new HashSet<string>();
        var scan = ExplorerCatalog.Scan(root =>
        {
            Assert.True(roots.Add(root));
            return root switch
            {
                MyComputer => throw new UnauthorizedAccessException(),
                Desktop => [(RecycleBin, "伪装名称")],
                _ when root.Contains("WOW6432Node") => null,
                _ => []
            };
        });
        Assert.Equal(6, roots.Count);
        Assert.Equal(2, roots.Count(k => k.StartsWith("HKCU", StringComparison.Ordinal)));
        Assert.Equal(4, roots.Count(k => k.StartsWith("HKLM", StringComparison.Ordinal)));
        Assert.All(roots, root => Assert.EndsWith(@"\NameSpace", root));
        Assert.Equal(2, scan.MissingRoots);
        Assert.Equal(1, scan.UnavailableRoots);
        var item = Assert.Single(scan.Items);
        Assert.Equal("回收站", item.Label);
        Assert.Contains("内置标识", item.Risk);
        Assert.True(item.Matches(" 桌面 "));
        Assert.True(item.Matches("645FF"));
        Assert.False(item.Matches("此电脑"));
    }

    [Fact]
    public void OnlyCanonicalGuidsBecomeObservationRulesAndEachRootRetainsItsOwnTarget()
    {
        var scan = ExplorerCatalog.Scan(root => root switch
        {
            MyComputer => [(Other, "My Drive"), (Other.ToLowerInvariant(), null), ("*" , null),
                (Other[1..^1], null), (" " + Other, null), (Guid.Empty.ToString("B"), null)],
            Desktop => [(Other, "My Drive")],
            _ => null
        });
        Assert.Equal(5, scan.Skipped);
        Assert.Equal(2, scan.Items.Count);
        var rules = scan.Items.Select(item => item.ToRule()).ToArray();
        Assert.Equal(MyComputer, Assert.Single(rules[0].PathPatterns));
        Assert.Equal(Desktop, Assert.Single(rules[1].PathPatterns));
        Assert.All(rules, rule =>
        {
            Assert.Equal(NameSpaceMatchType.Guid, rule.MatchType);
            Assert.Equal(Other.ToLowerInvariant(), rule.MatchPattern);
            Assert.Equal(RuleAction.LogOnly, rule.Action);
            Assert.Equal(RuleMode.Monitor, rule.Mode);
            Assert.False(rule.RefreshShell);
        });
    }

    [Fact]
    public void ExportIsStableAndOmitsCommandsResourceReferencesAndControlCharacters()
    {
        const string third = "{BD791413-F1C4-4FF4-9D55-8462EB8D9D22}";
        const string fourth = "{AB12B374-A53B-46AF-97EA-B7BECC8AA123}";
        (string, string?)[] entries =
        [
            (Other, @"C:\Private\Run.exe --open"),
            (third, @"@%SystemRoot%\shell32.dll,-23"),
            (fourth, "注入\r\n文本\t表头")
        ];
        var scan = ExplorerCatalog.Scan(root => root == MyComputer ? entries : null);
        var report = scan.ToText();
        Assert.Equal(3, scan.Items.Count);
        Assert.Contains(MyComputer, report);
        Assert.Contains(Other.ToLowerInvariant(), report);
        Assert.DoesNotContain("Private", report);
        Assert.DoesNotContain("shell32", report);
        Assert.DoesNotContain("注入", report);
        Array.Reverse(entries);
        Assert.Equal(report, ExplorerCatalog.Scan(root => root == MyComputer ? entries : null).ToText());
    }
}
