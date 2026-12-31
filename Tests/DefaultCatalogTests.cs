using EverDefault.Core.Model;

namespace EverDefault.Next.Tests;

public sealed class DefaultCatalogTests
{
    [Fact]
    public void LegacyRestoreIntentIsPreservedButNeverAdvertisedAsAvailable()
    {
        var mail = new DefaultAppRule { Protocols = ["mailto"], ProtocolProgId = "Demo.Mail", Action = RuleAction.Restore };
        var report = Preview.Analyze(RuleBook.New() with { Rules = [mail] }, system: OsFamily.Win10);
        Assert.Equal("Windows 10", report.TargetSystem);
        Assert.Contains("仅观察", Assert.Single(report.Rows).Action);
        Assert.Equal(RuleAction.Restore, mail.Action);
        Assert.NotNull(ProtectionPolicy.Plan(mail, []).Rejection);
    }

    [Fact]
    public void PickerDoesNotOfferStaleChoicesOrMachineFallbacks()
    {
        var scan = DefaultCatalog.ScanCurrent(target => target switch
        {
            ".pdf" => new("Reader.Document", "reader.DOCUMENT"),
            "mailto" => new("Old.Mail", "Undecided"),
            "http" => new("User.Web", "Other.Web"),
            "https" => new("Undecided", "Undecided"),
            ".jpg" => new("Old.Images", null),
            _ => new(null, "System.Fallback")
        }, target =>
        {
            Assert.Equal(".pdf", target);
            return "示例阅读器";
        });

        Assert.Equal("Reader.Document", Assert.Single(scan.Items).ProgId);
        Assert.Equal(4, scan.Unavailable);
        Assert.Equal(DefaultCatalog.Scan(_ => (null, null)).Missing - 5, scan.Missing);
    }

    [Theory]
    [InlineData(".pdf", 0)]
    [InlineData("mailto", 1)]
    public void QueryChecksSavedAndEffectiveLevelsOnTheSameTarget(string key, int expectedType)
    {
        var levels = new List<int>();
        int Query(string target, int type, int level, out string? id)
        {
            Assert.Equal(key, target);
            Assert.Equal(expectedType, type);
            levels.Add(level);
            id = level == 2 ? "Saved" : "Undecided";
            return 0;
        }

        var choice = DefaultCatalog.QueryBoth(key, Query);
        Assert.Equal(new[] { 2, 1 }, levels);
        Assert.False(choice.Confirmed);
    }

    [Fact]
    public void NoAssociationIsDistinctFromAnUnreadableOrMalformedShellResponse()
    {
        int status = unchecked((int)0x80070483);
        int Query(string target, int type, int level, out string? id)
        {
            id = level == 2 ? "Saved" : null;
            return level == 2 ? 0 : status;
        }

        var missing = DefaultCatalog.QueryBoth("mailto", Query);
        Assert.Equal("Saved", missing.Saved);
        Assert.Null(missing.Effective);
        status = unchecked((int)0x80070005);
        Assert.Throws<UnauthorizedAccessException>(() => DefaultCatalog.QueryBoth("mailto", Query));
        status = unchecked((int)0x80004005);
        Assert.Throws<System.Runtime.InteropServices.COMException>(() => DefaultCatalog.QueryBoth("mailto", Query));
        status = 0;
        Assert.Throws<InvalidDataException>(() => DefaultCatalog.QueryBoth("mailto", Query));
    }

    [Fact]
    public void ScanSkipsMissingOrUnreadableFormatsAndFiltersByNameIdAndFormat()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var scan = DefaultCatalog.Scan(target =>
        {
            Assert.True(seen.Add(target));
            return target switch
            {
                ".pdf" => ("Reader.Document", "示例阅读器"),
                "http" => ("WebBrowser", null),
                ".txt" => throw new UnauthorizedAccessException(),
                ".png" => ("invalid\nvalue", null),
                "mailto" => (@"""C:\Apps\NotAnId.exe"" ""%1""", null),
                _ => (null, null)
            };
        });

        Assert.Equal(2, scan.Items.Count);
        Assert.Equal(3, scan.Unavailable);
        Assert.Equal(seen.Count, scan.Missing + scan.Unavailable + scan.Items.Count);
        var file = scan.Items.Single(i => !i.IsProtocol);
        Assert.True(file.Matches(" 文档 "));
        Assert.True(file.Matches("ReAdEr"));
        Assert.True(file.Matches("阅读器"));
        Assert.True(file.Matches("PDF"));
        Assert.False(file.Matches("jpg"));
        var link = scan.Items.Single(i => i.IsProtocol);
        Assert.Equal("WebBrowser", link.AppName);
        Assert.True(link.Matches("HTTP:"));
    }

    [Fact]
    public void GroupsApplicationsPreservingEachFileMappingAndSeparateProtocolIdentifiers()
    {
        var scan = DefaultCatalog.Scan(target => target switch
        {
            "http" or "https" => ("Browser.Web", "Example"),
            "mailto" => ("Browser.Mail", "Example"),
            ".pdf" => ("Browser.Pdf", "Example"),
            ".html" => ("Browser.Html", "EXAMPLE"),
            ".jpg" => ("Image", "示例看图"),
            _ => (null, null)
        });
        var rows = DefaultCatalog.CreateRules(scan.Items);
        Assert.Equal(3, rows.Count);
        var web = rows.Single(r => r.ProtocolProgId == "Browser.Web");
        Assert.Equal(new[] { "http", "https" }, web.Protocols);
        Assert.Equal("Browser.Pdf", web.ResolveProgId(".PDF"));
        Assert.Equal("Browser.Html", web.ResolveProgId(".html"));
        var mail = rows.Single(r => r.ProtocolProgId == "Browser.Mail");
        Assert.Equal("mailto", Assert.Single(mail.Protocols));
        Assert.Empty(mail.Extensions);
        Assert.Equal(6, rows.Sum(r => r.Protocols.Count + r.Extensions.Count));
        Assert.All(rows, rule =>
        {
            Assert.Equal(RuleAction.LogOnly, rule.Action);
            Assert.Equal(RuleMode.Monitor, rule.Mode);
            Assert.False(rule.ManageFileAssociation);
            Assert.False(rule.ManageOpenWith);
        });
    }

    [Fact]
    public void DuplicateSelectionsAreCoalescedAndConflictingTargetsCannotBeSilentlyReplaced()
    {
        var file = new DefaultAssociation("图片", ".png", "Pictures", "示例");
        Assert.Empty(DefaultCatalog.CreateRules([]));
        var rule = Assert.Single(DefaultCatalog.CreateRules([file, file]));
        Assert.Equal(".png", Assert.Single(rule.Extensions));
        Assert.Throws<InvalidOperationException>(() =>
            DefaultCatalog.CreateRules([file, file with { ProgId = "Other" }]));
    }
}
