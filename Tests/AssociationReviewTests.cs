using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Xml.Linq;
using EverDefault.Core.Model;

namespace EverDefault.Next.Tests;

// Only synthetic rule books and injected lookups. Never call the live Shell reader.
[SupportedOSPlatform("windows")]
public sealed class AssociationReviewTests
{
    private static DefaultAppRule Rule(string extensions, string id = "Reader.Document", string name = "Demo") =>
        new()
        {
            Name = "private-rule-label", AppPath = @"C:\private-install\example.exe",
            AppName = name, ProgId = id, Extensions = [.. extensions.Split(' ', StringSplitOptions.RemoveEmptyEntries)],
            Action = RuleAction.Restore
        };

    private static ReviewReport Report(params RuleBase[] rules) =>
        Preview.Analyze(RuleBook.New() with { SourceName = @"C:\private-source\backup", Rules = rules },
            system: OsFamily.Win10);

    [Fact]
    public void SingleRuleReviewOnlyChecksSelectedFormatsAndNeverExportsAPartialPolicy()
    {
        var rule = Rule(".jpeg .jpg", "Demo.Photo");
        var report = Report(rule, Rule(".pdf"));
        var selected = new AssociationReview(report, rule.Id);
        Assert.Equal([".jpeg", ".jpg"], selected.Goals.Select(g => g.Target));
        Assert.Throws<InvalidOperationException>(() => selected.PolicyXml());
        Assert.Equal(3, new AssociationReview(report).PolicyCount);
        Assert.Empty(new AssociationReview(report, Guid.NewGuid()).Goals);
        Assert.Empty(new AssociationReview(Report(rule, Rule(".jpg", "Other.Handler")), rule.Id).Goals);
    }

    private static XElement Policy(AssociationReview review)
    {
        using var bytes = new MemoryStream(review.PolicyXml());
        var root = XDocument.Load(bytes).Root!;
        Assert.Equal("DefaultAssociations", root.Name.LocalName);
        Assert.All(root.Elements(), item =>
        {
            Assert.Equal("Association", item.Name.LocalName);
            Assert.Equal(new[] { "ApplicationName", "Identifier", "ProgId" },
                item.Attributes().Select(a => a.Name.LocalName).Order(StringComparer.Ordinal));
        });
        return root;
    }

    [Fact]
    public void SixGroupsScanAndExportAllThirtyEightTargetsWithoutLeakingOtherFields()
    {
        var documents = Rule(".pdf .doc .docx .odt .rtf .txt", "Docs.Shared", "文档 & \"阅读\"");
        documents.ProgIdMap[".pdf"] = "Docs.Pdf";
        documents.Protocols = ["MAILTO:"];
        documents.ProtocolProgId = "Docs.Mail";
        var browser = Rule(".htm .html", "Web.Document", "Web");
        browser.Protocols = ["http", "HTTPS:"];
        browser.ProtocolProgId = "Web.Protocol";
        var report = Report(documents, browser,
            Rule(".png .jpg .jpeg .bmp .webp .tiff .avif", "Pictures.File", "Images"),
            Rule(".mp3 .wav .ogg .aac .flac .m4a .wma", "Music.File", "Music"),
            Rule(".mov .mkv .mp4 .avi .wmv .webm", "Video.File", "Videos"),
            Rule(".zip .7z .tar .rar .gz .bz2 .xz", "Archive.File", "Archives"));
        Assert.Equal(6, report.Rows.Count);
        var review = new AssociationReview(report);
        Assert.Null(review.PolicyError);
        Assert.Equal(0, review.ExcludedRules);
        Assert.Equal(38, review.PolicyCount);
        Assert.Equal(35, review.Goals.Count(g => !g.Protocol));
        Assert.Equal(new[] { "http:", "https:", "mailto:" },
            review.Goals.Where(g => g.Protocol).Select(g => g.Label).Order(StringComparer.Ordinal));

        var calls = new List<string>();
        var results = review.Scan(key =>
        {
            calls.Add(key);
            return new("private-current-app", "private-current-app");
        });
        Assert.Equal(review.Goals.Select(g => g.Target), calls);
        Assert.Equal(38, calls.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.All(results, r => Assert.Equal(AssociationState.Changed, r.State));

        var root = Policy(review);
        var rows = root.Elements().ToDictionary(x => (string)x.Attribute("Identifier")!,
            x => ((string)x.Attribute("ProgId")!, (string)x.Attribute("ApplicationName")!));
        Assert.Equal(38, rows.Count);
        Assert.Equal(("Docs.Pdf", documents.AppName), rows[".pdf"]);
        Assert.Equal(("Docs.Shared", documents.AppName), rows[".doc"]);
        Assert.Equal(("Docs.Mail", documents.AppName), rows["mailto"]);
        Assert.Equal(("Web.Document", "Web"), rows[".html"]);
        Assert.Equal(("Web.Protocol", "Web"), rows["https"]);
        Assert.Equal(("Web.Protocol", "Web"), rows["http"]);
        Assert.Equal(("Archive.File", "Archives"), rows[".xz"]);
        Assert.DoesNotContain("private-", root.ToString());
        Assert.DoesNotContain(documents.Id.ToString(), root.ToString());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SameTargetIsQueriedOnceAndOnlyExplicitRestoreIntentIsExported(bool observeFirst)
    {
        var watch = Rule("PDF .pdf .TXT", "reader.document", "Watch");
        watch.Action = RuleAction.LogOnly;
        var restore = Rule(".PdF", "Reader.Document", "Reader");
        var duplicate = Rule(".PDF", "READER.DOCUMENT", "reader");
        var review = new AssociationReview(observeFirst ? Report(watch, restore, duplicate) : Report(restore, duplicate, watch));
        var queried = new List<string>();
        var rows = review.Scan(target =>
        {
            queried.Add(target);
            return new("READER.document", "reader.DOCUMENT");
        });
        Assert.Equal(new[] { ".pdf", ".txt" }, queried.Order(StringComparer.Ordinal));
        Assert.All(rows, r => Assert.True(r.Matches));
        Assert.Equal(1, review.PolicyCount);
        var entry = Assert.Single(Policy(review).Elements());
        Assert.Equal(".pdf", (string?)entry.Attribute("Identifier"));
        Assert.Equal("Reader", (string?)entry.Attribute("ApplicationName"));
    }

    [Fact]
    public void ConflictsBlockPartialPolicyAndKeepUnrelatedChecks()
    {
        var review = new AssociationReview(Report(Rule(".png", "A"), Rule("PNG", "B"), Rule(".ok")));
        Assert.Equal(2, review.ExcludedRules);
        Assert.Equal(".ok", Assert.Single(review.Goals).Target);
        Assert.NotNull(review.PolicyError);
        Assert.Throws<InvalidOperationException>(() => review.PolicyXml());
    }

    [Fact]
    public void AmbiguousApplicationNamesBlockExportButNotUniqueTargetChecks()
    {
        var review = new AssociationReview(Report(Rule(".png", "Demo.Image", "App One"),
            Rule("PNG", "demo.image", "App Two"), Rule(".txt", "Demo.Text", "Editor")));
        var rows = review.Scan(target => target == ".png"
            ? new("Demo.Image", "Demo.Image") : new("Demo.Text", "Demo.Text"));
        Assert.Equal(new[] { ".png", ".txt" }, rows.Select(r => r.Goal.Target).Order(StringComparer.Ordinal));
        Assert.All(rows, r => Assert.True(r.Matches));
        Assert.NotNull(review.PolicyError);
        Assert.Throws<InvalidOperationException>(() => review.PolicyXml());
    }

    [Theory]
    [InlineData(".png", "Undecided")]
    [InlineData(".png", @"C:\app.exe")]
    [InlineData(".png", "Demo\nBad")]
    [InlineData(".png", "")]
    [InlineData(".png .bad/path", "Demo")]
    [InlineData("..png", "Demo")]
    public void InvalidTargetsOrProgIdsBlockTheWholeExport(string extension, string id)
    {
        var rule = Rule(extension, id);
        var report = Report(rule, Rule(".ok"));
        Assert.Equal(ReviewState.Blocked, report.Rows[0].State);
        Assert.Empty(RegistryInspector.Targets(rule));
        var review = new AssociationReview(report);
        Assert.Equal(".ok", Assert.Single(review.Goals).Target);
        Assert.NotNull(review.PolicyError);
        Assert.Throws<InvalidOperationException>(() => review.PolicyXml());
    }

    [Theory]
    [InlineData("Undecided")]
    [InlineData(@"C:\app.exe")]
    [InlineData("Bad|Value")]
    public void InvalidProtocolIdDoesNotStartObservation(string id)
    {
        var rule = Rule(".pdf");
        rule.Protocols = ["https"];
        rule.ProtocolProgId = id;
        Assert.Equal(ReviewState.Blocked, Assert.Single(Report(rule).Rows).State);
        Assert.Empty(RegistryInspector.Targets(rule));
    }

    [Fact]
    public void APerExtensionMappingCanReplaceAnUnusableFallback()
    {
        var rule = Rule(".pdf", "Undecided");
        rule.ProgIdMap[".pdf"] = @"Applications\Example.exe";
        var report = Report(rule);
        Assert.Equal(ReviewState.Ready, Assert.Single(report.Rows).State);
        Assert.Equal(@"Applications\Example.exe", Assert.Single(RegistryInspector.Targets(rule)).ProgId);
        Assert.Null(new AssociationReview(report).PolicyError);
    }

    [Theory]
    [InlineData("https::")]
    [InlineData("http://example.invalid")]
    [InlineData("123")]
    public void InvalidProtocolDoesNotBecomeAPolicyIdentifier(string protocol)
    {
        var rule = Rule(".pdf");
        rule.Protocols = [protocol];
        rule.ProtocolProgId = "Reader.Web";
        var review = new AssociationReview(Report(rule));
        Assert.Empty(review.Goals);
        Assert.Throws<InvalidOperationException>(() => review.PolicyXml());
    }

    [Fact]
    public void PausedDisabledAndObservationOnlyRulesNeverCreatePolicyEntries()
    {
        var paused = Rule(".old");
        paused.PausedUntilUtc = DateTime.UtcNow.AddDays(1);
        var disabled = Rule(".off");
        disabled.Enabled = false;
        var watch = Rule(".watch", name: "");
        watch.Action = RuleAction.LogOnly;
        var review = new AssociationReview(Report(paused, disabled, watch, Rule(".ok"), new NameSpaceRule()));
        Assert.Equal(2, review.ExcludedRules);
        Assert.Equal(2, review.Goals.Count);
        Assert.Equal(".ok", (string?)Assert.Single(Policy(review).Elements()).Attribute("Identifier"));
        var readOnly = new AssociationReview(Report(watch));
        Assert.False(Assert.Single(readOnly.Goals).Restore);
        Assert.Equal(0, readOnly.PolicyCount);
        Assert.Throws<InvalidOperationException>(() => readOnly.PolicyXml());

        var live = Preview.Analyze(RuleBook.New() with { Rules = [Rule(".txt")] },
            new PauseView(true, null, new Dictionary<Guid, DateTime>()));
        Assert.Empty(new AssociationReview(live).Goals);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("Bad\nName")]
    [InlineData(@"C:\private-install\app.exe")]
    [InlineData(@"\\server\private-share\app.exe")]
    [InlineData("C:/private-install/app.exe")]
    public void InvalidApplicationNameAllowsDiagnosisButNotExport(string name)
    {
        var review = new AssociationReview(Report(Rule(".txt", name: name)));
        Assert.Equal(".txt", Assert.Single(review.Goals).Target);
        Assert.NotNull(review.PolicyError);
        Assert.Throws<InvalidOperationException>(() => review.PolicyXml());
    }

    [Fact]
    public void MismatchedReportCannotAuthorizeAnExport()
    {
        var report = Report(Rule(".pdf"));
        Assert.Throws<InvalidDataException>(() => new AssociationReview(report with { Rows = [] }));
        Assert.Throws<InvalidDataException>(() =>
            new AssociationReview(report with { Rows = [report.Rows[0] with { Id = Guid.NewGuid() }] }));
    }

    [Fact]
    public void AtomicExportRequiresANewXmlFileAndCleansUpAfterCollision()
    {
        var temp = Directory.CreateTempSubdirectory("ed-associations-");
        try
        {
            var review = new AssociationReview(Report(Rule(".png")));
            var file = Path.Combine(temp.FullName, "policy.XML");
            Assert.Throws<InvalidDataException>(() => review.ExportPolicy(file + ".txt"));
            review.ExportPolicy(file);
            Assert.True(XNode.DeepEquals(Policy(review), XDocument.Load(file).Root));
            File.WriteAllText(file, "prior document");
            Assert.Throws<IOException>(() => review.ExportPolicy(file));
            Assert.Equal("prior document", File.ReadAllText(file));
            Assert.Equal(file, Assert.Single(Directory.GetFiles(temp.FullName)));
        }
        finally { temp.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(".jpg", 0)]
    [InlineData("mailto", 1)]
    public void SystemFallbackIsShownButNotCountedAsAnExplicitMatch(string target, int expectedType)
    {
        var calls = new List<(string, int, int)>();
        int Query(string key, int type, int level, out string? id)
        {
            calls.Add((key, type, level));
            id = level == 2 ? null : "System.Demo";
            return level == 2 ? unchecked((int)0x80070483) : 0;
        }
        var goal = new AssociationGoal(target, "System.Demo", "Demo", true);
        var row = AssociationResult.Check(goal, key => DefaultCatalog.QueryBoth(key, Query));
        Assert.Equal(new[] { (target, expectedType, 2), (target, expectedType, 1) }, calls);
        Assert.Null(row.Saved);
        Assert.Equal("System.Demo", row.Effective);
        Assert.Equal(AssociationState.Missing, row.State);
        Assert.False(row.Matches);
        Assert.False(row.Unavailable);
    }

    [Fact]
    public void EachFailureIsLocalAndAnUnconfirmedChoiceIsNeverAccepted()
    {
        var review = new AssociationReview(Report(Rule(".a .b .c .d .e .f .g .h .i .j", "Demo")));
        var rows = review.Scan(target => target switch
        {
            ".a" => throw new UnauthorizedAccessException(),
            ".b" => throw new COMException(),
            ".c" => new(null, null),
            ".d" => new("Demo", null),
            ".e" => new("Demo", "Other"),
            ".f" => new("Undecided", "Undecided"),
            ".g" => new("Other", "other"),
            ".h" => throw new InvalidDataException(),
            ".i" => throw new System.Security.SecurityException(),
            _ => new("demo", "DEMO")
        });
        Assert.Equal(new[]
        {
            AssociationState.Denied, AssociationState.Unknown, AssociationState.Missing,
            AssociationState.Ineffective, AssociationState.Ineffective, AssociationState.Ineffective,
            AssociationState.Changed, AssociationState.Unknown, AssociationState.Denied, AssociationState.Match
        }, rows.Select(r => r.State));
        Assert.Equal(new[] { ".a", ".b", ".h", ".i" }, rows.Where(r => r.Unavailable).Select(r => r.Goal.Target));
        Assert.Equal(".j", Assert.Single(rows, r => r.Matches).Goal.Target);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(3)]
    public void CancellationStopsFurtherQueries(int stopAfter)
    {
        var review = new AssociationReview(Report(Rule(".a .b .c")));
        using var source = new CancellationTokenSource();
        if (stopAfter == 0) source.Cancel();
        int calls = 0;
        var error = Assert.Throws<OperationCanceledException>(() => review.Scan(_ =>
        {
            if (++calls == stopAfter) source.Cancel();
            return new("Demo", "Demo");
        }, source.Token));
        Assert.Equal(source.Token, error.CancellationToken);
        Assert.Equal(stopAfter, calls);
    }
}
