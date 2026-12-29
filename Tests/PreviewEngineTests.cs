using EverDefault.Core.Model;

namespace EverDefault.Next.Tests;

public sealed class PreviewEngineTests
{
    private static readonly DateTime Now = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    private static IReadOnlyList<RulePreview> Inspect(RuleBase[] rules, BaselineRecord[]? records = null,
        AppSettings? settings = null, OsFamily os = OsFamily.Win11) =>
        PreviewEngine.Analyze(new PreviewData("合成规则", rules, records ?? [], settings, []), Now, os);

    private static CustomRegistryRule Color() => new()
    {
        KeyPatterns = [@"HKCU\Software\Sample"], ValueName = "Color"
    };

    [Fact]
    public void KeepsOrderAndNormalizesTargetsWithoutChangingInput()
    {
        var a = new DefaultAppRule
        {
            Extensions = ["PDF", ".PDF"], ProgId = "Other", ProgIdMap = new() { [".pdf"] = "Reader.A" }
        };
        var b = new DefaultAppRule { Extensions = [".pdf"], ProgId = "reader.a" };
        var off = new DefaultAppRule { Extensions = [".pdf"], ProgId = "Reader.B", Enabled = false };
        var c = new DefaultAppRule { Protocols = ["HTTP:"], ProtocolProgId = "Browser.A" };
        var d = new DefaultAppRule { Protocols = ["http"], ProtocolProgId = "Browser.B" };
        RuleBase[] input = [a, off, c, b, d];
        var rows = Inspect(input);

        Assert.Equal(input.Select(r => r.Id), rows.Select(r => r.Id));
        Assert.Equal(new[] { ReviewState.Ready, ReviewState.Disabled, ReviewState.Conflict,
            ReviewState.Ready, ReviewState.Conflict }, rows.Select(r => r.State));
        Assert.Contains("Reader.A", rows[0].Target);
        Assert.Equal("PDF", a.Extensions[0]);
    }

    [Fact]
    public void DenseInputMarksEveryParticipantWithoutCreatingPairReports()
    {
        var rules = Enumerable.Range(0, 10_000)
            .Select(i => new DefaultAppRule { Extensions = ["pdf"], ProgId = i == 9999 ? "B" : "A" })
            .ToArray();
        var rows = Inspect(rules);
        Assert.Equal(rules.Length, rows.Count);
        Assert.All(rows, r => Assert.Equal(ReviewState.Conflict, r.State));
    }

    [Fact]
    public void DistinguishesAnAbsentValueFromMissingOrIncompleteBaseline()
    {
        var rule = Color();
        var record = new BaselineRecord { RuleId = rule.Id, KeyPath = @"HKEY_CURRENT_USER\SOFTWARE\sample",
            ValueName = "color", Exists = false };
        var unknown = Inspect([rule])[0];
        Assert.Equal(ReviewState.Review, unknown.State);
        Assert.Contains("无法判断", unknown.Reason);

        var absent = Inspect([rule], [record])[0];
        Assert.Equal(ReviewState.Review, absent.State);
        Assert.Contains("原值不存在", absent.Reason);

        record.Exists = true;
        Assert.Equal(ReviewState.Review, Inspect([rule], [record])[0].State);
        record.ValueKind = "String";
        record.Data = "";
        Assert.Equal(ReviewState.Ready, Inspect([rule], [record])[0].State);
        Assert.Equal(ReviewState.Review, Inspect([rule], [record, record])[0].State);
        record.ValueName = "Other";
        Assert.Equal(ReviewState.Review, Inspect([rule], [record])[0].State);
        record.ValueName = "Color";
        rule.KeyPatterns.Add(@"HKCU\Software\Additional");
        Assert.Equal(ReviewState.Review, Inspect([rule], [record])[0].State);
    }

    [Fact]
    public void ExactValuesIncludingEmptyStringsDoNotNeedBaselineAndDataIsNotPrinted()
    {
        var rule = Color();
        rule.MatchType = ValueMatchType.Exact;
        rule.ExpectedData = "";
        Assert.Equal(ReviewState.Ready, Inspect([rule])[0].State);
        rule.ExpectedData = "private-payload";
        var result = Inspect([rule])[0];
        Assert.Equal(ReviewState.Ready, result.State);
        Assert.DoesNotContain(rule.ExpectedData, result.ToString());
        rule.MatchType = ValueMatchType.AnyChange;
        Assert.Equal(ReviewState.Review, Inspect([rule])[0].State);
    }

    [Fact]
    public void RiskyActionsAndWildcardsAreNeverShownAsReady()
    {
        var rule = Color();
        rule.OnMismatch = RuleAction.WritePolicy;
        Assert.Equal(ReviewState.Blocked, Inspect([rule])[0].State);
        rule.PolicyKey = @"HKLM\Software\Example";
        Assert.Equal(ReviewState.Review, Inspect([rule])[0].State);
        rule.OnMismatch = RuleAction.Delete;
        Assert.Equal(ReviewState.Review, Inspect([rule])[0].State);
        rule.OnMismatch = RuleAction.LogOnly;
        Assert.Equal(ReviewState.Ready, Inspect([rule])[0].State);
        rule.KeyPatterns = [@"HKCU\Software\*"];
        Assert.Equal(ReviewState.Review, Inspect([rule])[0].State);
        var ns = new NameSpaceRule { MatchType = NameSpaceMatchType.DisplayName, MatchPattern = "云盘" };
        Assert.Equal(ReviewState.Review, Inspect([ns])[0].State);
    }

    [Fact]
    public void RegistryConflictUsesCanonicalPathValueNameAndEffectiveAction()
    {
        var a = Color();
        var b = Color();
        b.KeyPatterns = [@"HKEY_CURRENT_USER\Software\sample"];
        b.ValueName = "COLOR";
        b.OnMismatch = RuleAction.Delete;
        var third = Color();
        third.ValueName = "Else";
        third.Action = RuleAction.LogOnly;
        Assert.Equal(new[] { ReviewState.Conflict, ReviewState.Conflict, ReviewState.Ready },
            Inspect([a, b, third]).Select(r => r.State));
    }

    [Fact]
    public void InactiveOrPartiallyInvalidRulesCannotCauseConflicts()
    {
        var active = new DefaultAppRule { Extensions = [".txt"], ProgId = "Editor" };
        var paused = new DefaultAppRule { Extensions = [".txt"], ProgId = "B", PausedUntilUtc = Now.AddMinutes(1) };
        var disabled = new DefaultAppRule { Extensions = [".txt"], ProgId = "C", Enabled = false };
        var olderOs = new DefaultAppRule { Extensions = [".txt"], ProgId = "D", MaxOs = OsFamily.Win10 };
        var invalid = new DefaultAppRule { Extensions = [".txt", ".pdf"], ProgIdMap = new() { [".txt"] = "E" } };
        var rows = Inspect([paused, active, disabled, olderOs, invalid]);
        Assert.Equal(new[] { ReviewState.Paused, ReviewState.Ready, ReviewState.Disabled,
            ReviewState.Blocked, ReviewState.Blocked }, rows.Select(r => r.State));

        paused.PausedUntilUtc = Now;
        Assert.All(Inspect([active, paused]), r => Assert.Equal(ReviewState.Conflict, r.State));
        var settings = new AppSettings { PauseUntilUtc = Now.AddHours(1) };
        Assert.All(Inspect([active, paused], settings: settings), r => Assert.Equal(ReviewState.Paused, r.State));
    }

    [Fact]
    public void InactiveWildcardAndIncompleteRuleDoNotChangeAnActiveRegistryResult()
    {
        var active = Color();
        active.Action = RuleAction.LogOnly;
        var wildcard = Color();
        wildcard.KeyPatterns = [@"HKCU\Software\*"];
        wildcard.PausedUntilUtc = Now.AddMinutes(1);
        var invalid = Color();
        invalid.KeyPatterns.Add("invalid");
        var paused = Color();
        paused.PausedUntilUtc = Now.AddMinutes(1);
        var rows = Inspect([active, wildcard, invalid, paused]);
        Assert.Equal(new[] { ReviewState.Ready, ReviewState.Paused, ReviewState.Blocked, ReviewState.Paused },
            rows.Select(r => r.State));
    }

    private static BaselineRecord SavedColor(CustomRegistryRule rule, string data) => new()
    {
        RuleId = rule.Id, KeyPath = @"HKEY_CURRENT_USER\Software\Sample", ValueName = "Color",
        Exists = true, Data = data, ValueKind = "String"
    };

    [Fact]
    public void ComparesOnlyKnownBaselinesAndNeverPrintsTheValues()
    {
        var a = Color();
        var b = Color();
        var unknown = Color();
        var first = SavedColor(a, "private-a");
        var second = SavedColor(b, "private-b");
        var rows = Inspect([unknown, a, b], [first, second]);
        Assert.Equal(new[] { ReviewState.Review, ReviewState.Conflict, ReviewState.Conflict },
            rows.Select(r => r.State));
        Assert.All(rows, row => Assert.DoesNotContain("private-", row.ToString()));

        second.Data = first.Data;
        second.ValueKind = "STRING";
        Assert.All(Inspect([a, b], [first, second]), row => Assert.Equal(ReviewState.Ready, row.State));
        second.ValueKind = "ExpandString";
        Assert.All(Inspect([a, b], [first, second]), row => Assert.Equal(ReviewState.Conflict, row.State));
        second.Data = null!;
        Assert.Equal(new[] { ReviewState.Ready, ReviewState.Review },
            Inspect([a, b], [first, second]).Select(r => r.State));
        second.Exists = false;
        Assert.All(Inspect([a, b], [first, second]), row => Assert.Equal(ReviewState.Conflict, row.State));
        Assert.Equal(new[] { ReviewState.Ready, ReviewState.Review },
            Inspect([a, b], [first]).Select(r => r.State));
        first.Exists = false;
        Assert.All(Inspect([a, b], [first, second]), row => Assert.Equal(ReviewState.Review, row.State));
    }

    [Fact]
    public void ExplicitRestoreIgnoresHistoricalDifferences()
    {
        var a = Color();
        var b = Color();
        a.MatchType = b.MatchType = ValueMatchType.Exact;
        a.ExpectedData = b.ExpectedData = "same";
        var rows = Inspect([a, b], [SavedColor(a, "private-a"), SavedColor(b, "private-b")]);
        Assert.All(rows, row => Assert.Equal(ReviewState.Ready, row.State));
    }

    [Fact]
    public void ChecksWindowsVersionPauseDeadlineAndModeUsingSuppliedClock()
    {
        var rule = new DefaultAppRule { Extensions = [".txt"], ProgId = "Editor",
            Mode = RuleMode.Schedule, IntervalSeconds = 1, MinOs = OsFamily.Win11, PausedUntilUtc = Now };
        var settings = new AppSettings { OsOverride = OsFamily.Win10 };
        Assert.Equal(ReviewState.Blocked, Inspect([rule], settings: settings, os: OsFamily.Unknown)[0].State);
        var active = Inspect([rule], settings: settings)[0];
        Assert.Equal(ReviewState.Ready, active.State);
        Assert.Contains("5 秒", active.Action);
        rule.Mode = RuleMode.Manual;
        rule.PausedUntilUtc = Now.AddMinutes(20);
        var paused = Inspect([rule])[0];
        Assert.Contains("手动", paused.Action);
        Assert.Equal(ReviewState.Paused, paused.State);
        settings.PauseUntilUtc = Now.AddHours(1);
        Assert.Contains("13:00:00", Inspect([rule], settings: settings)[0].Reason);
        settings.MonitoringEnabled = false;
        Assert.Equal(ReviewState.Disabled, Inspect([rule], settings: settings)[0].State);
    }

    [Fact]
    public void MalformedOrAmbiguousTargetsStayVisibleAndBlocked()
    {
        var a = new DefaultAppRule { Extensions = [".pdf", ".txt"], ProgIdMap = new() { [".pdf"] = "Reader" } };
        var b = new CustomRegistryRule { KeyPatterns = ["HKCU"] };
        var c = new CustomRegistryRule { KeyPatterns = null! };
        var d = Color();
        RuleBase[] input = [a, b, c, null!, d, d, new DefaultAppRule { Protocols = null!, Extensions = null! }];
        var rows = Inspect(input, [null!]);
        Assert.Equal(input.Length, rows.Count);
        Assert.All(rows, r => Assert.Equal(ReviewState.Blocked, r.State));
    }
}
