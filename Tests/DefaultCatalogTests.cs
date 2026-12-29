using EverDefault.Core.Model;

namespace EverDefault.Next.Tests;

public sealed class DefaultCatalogTests
{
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
