using EverDefault.Core.Model;

namespace EverDefault.Next.Tests;

public sealed class RuleDraftTests
{
    [Fact]
    public void NewAssociationsAreReadOnlyAndResolveEachMapping()
    {
        var draft = new RuleDraft
        {
            Name = "阅读器", Extensions = "PDF, .txt", ProgId = "Reader.Text", Mappings = "pdf=Reader.Pdf",
            Protocols = "HTTP:\nhttps", ProtocolProgId = "Browser",
            Enabled = false, Mode = RuleMode.Schedule, Interval = "90", Priority = "-1"
        };
        var app = Assert.IsType<DefaultAppRule>(draft.Build());
        Assert.Equal(RuleAction.LogOnly, app.Action);
        Assert.Equal("Reader.Pdf", app.ResolveProgId(".pdf"));
        Assert.Equal("Reader.Text", app.ResolveProgId("txt"));
        Assert.Equal(new[] { "http", "https" }, app.Protocols);
        Assert.Equal("Browser", app.ResolveProtocolProgId());
        Assert.False(app.Enabled);
        Assert.Equal(RuleMode.Schedule, app.Mode);
        Assert.Equal(90, app.IntervalSeconds);
        Assert.Equal(-1, app.Priority);
    }

    [Theory]
    [InlineData("pdf=App\n.PDF=Other")]
    [InlineData("pdf=")]
    [InlineData("txt=Other")]
    [InlineData("missing")]
    public void MappingsMustBeUnambiguous(string mappings)
    {
        var draft = new RuleDraft { Name = "PDF", Extensions = ".pdf", Mappings = mappings };
        Assert.Throws<InvalidDataException>(() => draft.Build());
    }

    [Fact]
    public void RemovingAnExtensionRequiresResolvingItsHiddenMapping()
    {
        var original = new DefaultAppRule
        {
            Name = "图片", Extensions = [".png", ".jpg"], ProgId = "Image", ProgIdMap = new() { [".jpg"] = "Photo" }
        };
        var draft = new RuleDraft(original) { Extensions = ".png" };
        Assert.Throws<InvalidDataException>(() => draft.Build());
        Assert.Equal(".jpg=Photo", draft.Mappings);
        draft.Mappings = "";
        var result = Assert.IsType<DefaultAppRule>(draft.Build());
        Assert.Empty(result.ProgIdMap);
        Assert.Single(original.ProgIdMap);
    }

    [Theory]
    [InlineData(".txt,TXT", "")]
    [InlineData("..pdf", "")]
    [InlineData("pdf.", "")]
    [InlineData("", "http::")]
    [InlineData("", "https://example.org")]
    public void InvalidTargetsAreNotSilentlyCoerced(string extensions, string protocols)
    {
        var draft = new RuleDraft
        {
            Name = "测试", Extensions = extensions, ProgId = "File", Protocols = protocols, ProtocolProgId = "Link"
        };
        Assert.Throws<InvalidDataException>(() => draft.Build());
    }

    [Fact]
    public void InvalidAdvancedFieldsStayIntactAfterValidation()
    {
        var draft = new RuleDraft { Name = "PDF", Extensions = ".pdf", ProgId = "Reader", Priority = "10x" };
        Assert.Throws<InvalidDataException>(() => draft.Build());
        Assert.Equal("10x", draft.Priority);
        draft.Priority = "10";
        draft.MinOs = OsFamily.Win11;
        draft.MaxOs = OsFamily.Win10;
        Assert.Throws<InvalidDataException>(() => draft.Build());
        draft.MaxOs = OsFamily.Win11;
        Assert.Equal(10, draft.Build().Priority);
    }

    [Fact]
    public void EditingOnePropertyDoesNotRewriteLegacyTargetsOrShareCollections()
    {
        var source = new DefaultAppRule
        {
            Name = "旧", Extensions = ["PDF", ".Pdf"], ProgIdMap = new() { [".pdf"] = "Reader" },
            Protocols = ["Http:"], ProtocolProgId = "Web", ManageFileAssociation = false,
            ManageOpenWith = false, AppPath = @"C:\Tools\App.exe", PausedUntilUtc = DateTime.UtcNow.AddDays(2),
            Mode = RuleMode.Schedule, IntervalSeconds = 2, MinOs = OsFamily.Win10
        };
        var draft = new RuleDraft(source) { Name = "新" };
        var app = Assert.IsType<DefaultAppRule>(draft.Build());
        Assert.Equal(source.Id, app.Id);
        Assert.Equal(source.CreatedUtc, app.CreatedUtc);
        Assert.Equal(source.PausedUntilUtc, app.PausedUntilUtc);
        Assert.Equal(source.MinOs, app.MinOs);
        Assert.Equal(source.IntervalSeconds, app.IntervalSeconds);
        Assert.Equal(source.Extensions, app.Extensions);
        Assert.Equal(source.Protocols, app.Protocols);
        Assert.False(app.ManageFileAssociation);
        Assert.False(app.ManageOpenWith);
        Assert.Null(app.AppName);
        Assert.Equal(source.AppPath, app.AppPath);
        app.ProgIdMap.Clear();
        app.Extensions.Clear();
        Assert.Equal("Reader", source.ProgIdMap[".pdf"]);
        Assert.Equal(2, source.Extensions.Count);
        Assert.Equal("旧", source.Name);
        draft.Module = RuleModule.NameSpace;
        Assert.Throws<InvalidDataException>(() => draft.Build());
    }

    private static RuleDraft Preference() => new()
    {
        Module = RuleModule.CustomRegistry, Name = "主题", Keys = @"HKCU\Software\Vendor\App",
        ValueName = "Theme", Action = RuleAction.Restore, Match = ValueMatchType.Exact
    };

    [Theory]
    [InlineData("String", "")]
    [InlineData("String", " 中文 \r\n ")]
    [InlineData("DWord", "-2147483648")]
    [InlineData("QWord", "9223372036854775807")]
    public void ExactDataIsNeverTrimmedOrCoerced(string kind, string data)
    {
        var draft = Preference();
        draft.Kind = kind;
        draft.Data = data;
        var rule = Assert.IsType<CustomRegistryRule>(draft.Build());
        Assert.Equal(RuleAction.Restore, rule.Action);
        Assert.Equal(rule.Action, rule.OnMismatch);
        Assert.Equal(kind, rule.ExpectedKind);
        Assert.Equal(data, rule.ExpectedData);
        Assert.Equal(ValueMatchType.Exact, rule.MatchType);
    }

    [Theory]
    [InlineData("String", "a\0b")]
    [InlineData("DWord", "01")]
    [InlineData("DWord", "2147483648")]
    [InlineData("DWord", " 5")]
    [InlineData("QWord", "9223372036854775808")]
    [InlineData("Binary", "01")]
    public void InvalidLiteralsCannotBecomeDifferentValues(string kind, string data)
    {
        var draft = Preference();
        draft.Kind = kind;
        draft.Data = data;
        Assert.Throws<InvalidDataException>(() => draft.Build());
    }

    [Fact]
    public void BaselineModeDoesNotCreateAnEmptyExpectedString()
    {
        var draft = Preference();
        draft.Match = ValueMatchType.AnyChange;
        draft.Action = RuleAction.LogOnly;
        var result = Assert.IsType<CustomRegistryRule>(draft.Build());
        Assert.Null(result.ExpectedKind);
        Assert.Null(result.ExpectedData);
        Assert.Equal(RuleAction.LogOnly, result.Action);
        Assert.Equal(result.Action, result.OnMismatch);
    }

    [Theory]
    [InlineData(@"HKCU\Software\Vendor\*")]
    [InlineData(@"HKCU")]
    [InlineData(@"HKCU \Software\Vendor\App")]
    [InlineData("HKCU\\Software\\Vendor\\App\nHKEY_CURRENT_USER\\Software\\Vendor\\APP")]
    [InlineData(@"HKU\Other")]
    public void OnlyConcreteNonDuplicatePathsAreAccepted(string paths)
    {
        var draft = Preference();
        draft.Keys = paths;
        Assert.Throws<InvalidDataException>(() => draft.Build());
    }

    [Fact]
    public void LegacyPolicyAndPatternArePreservedEvenWhenChangingMode()
    {
        var source = new CustomRegistryRule
        {
            Name = "旧配置", MatchType = ValueMatchType.Regex, KeyPatterns = [@"HKCU\Software\Vendor\*"],
            Action = RuleAction.LogOnly, OnMismatch = RuleAction.WritePolicy, PolicyKey = @"HKCU\Example",
            ExpectedKind = "Legacy", ExpectedData = "^pattern$", ValueName = "Color"
        };
        var draft = new RuleDraft(source) { Mode = RuleMode.Manual };
        Assert.True(draft.LegacyConditions);
        var result = Assert.IsType<CustomRegistryRule>(draft.Build());
        Assert.Equal(source.MatchType, result.MatchType);
        Assert.Equal(source.Action, result.Action);
        Assert.Equal(source.OnMismatch, result.OnMismatch);
        Assert.Equal(source.PolicyKey, result.PolicyKey);
        Assert.Equal(source.ExpectedData, result.ExpectedData);
        Assert.Equal(RuleMode.Manual, result.Mode);
        draft.ValueName = "Theme";
        Assert.Throws<InvalidDataException>(() => draft.Build());
    }

    [Fact]
    public void EntryRequiresGuidAndDoesNotSetDeletionOrShellRefresh()
    {
        var draft = new RuleDraft
        {
            Module = RuleModule.NameSpace, Name = "入口", EntryPaths = @"HKLM\Software\Example\NameSpace",
            Mode = RuleMode.Schedule, Interval = "5"
        };
        Assert.Throws<InvalidDataException>(() => draft.Build());
        draft.EntryId = Guid.NewGuid().ToString("B");
        var entry = Assert.IsType<NameSpaceRule>(draft.Build());
        Assert.Equal(draft.EntryId, entry.MatchPattern);
        Assert.Equal(RuleAction.LogOnly, entry.Action);
        Assert.False(entry.RefreshShell);
        draft.Interval = "4";
        Assert.Throws<InvalidDataException>(() => draft.Build());
    }
}
