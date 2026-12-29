using EverDefault.Core.Model;

namespace EverDefault.Next.Tests;

public sealed class BaselineCaptureTests
{
    private const string Alpha = @"Software\Example\Editor";
    private const string Beta = @"Software\Example\Viewer";
    private static readonly DateTime Now = new(2031, 8, 7, 6, 5, 4, DateTimeKind.Utc);

    private sealed class Store(Func<int, ProtectedValue> read) : IValueStore
    {
        public List<ValueTarget> Reads { get; } = [];
        public int Writes { get; private set; }

        public ProtectedValue Read(ValueTarget target)
        {
            Reads.Add(target);
            return read(Reads.Count);
        }

        public bool TryReplace(ValueTarget target, ProtectedValue expected, ProtectedValue desired)
        {
            Writes++;
            throw new InvalidOperationException("Unexpected write");
        }
    }

    private static CustomRegistryRule Rule() => new()
    {
        Name = "主题", ValueName = "Theme", MatchType = ValueMatchType.AnyChange,
        KeyPatterns = [@"HKCU\" + Alpha, @"hkey_current_user\" + Beta]
    };

    private static PreviewData Book(CustomRegistryRule rule)
    {
        var other = Rule();
        return RuleBook.New() with
        {
            Rules = [rule, other],
            Baselines =
            [
                new() { RuleId = rule.Id, KeyPath = @"HKCU\Software\Example\Old", ValueName = "Theme",
                    Exists = true, ValueKind = "String", Data = "previous" },
                new() { RuleId = other.Id, KeyPath = other.KeyPatterns[0], ValueName = "Theme",
                    Exists = true, ValueKind = "String", Data = "unrelated" }
            ]
        };
    }

    [Theory]
    [InlineData(RuleAction.LogOnly)]
    [InlineData(RuleAction.Restore)]
    public void CapturesExactlyOneRuleWithoutConflatingMissingWithEmpty(RuleAction action)
    {
        var rule = Rule();
        rule.Action = rule.OnMismatch = action;
        var book = Book(rule);
        var store = new Store(i => i == 1 ? new(true, "String", "") : new(false));
        var result = BaselineCapture.Capture(book, rule.Id, store, Now);
        Assert.Equal(new[] { new ValueTarget(Alpha, "Theme"), new ValueTarget(Beta, "Theme") }, store.Reads);
        Assert.Equal(0, store.Writes);
        var rows = result.Baselines.Where(row => row.RuleId == rule.Id).ToArray();
        Assert.Equal(rule.KeyPatterns, rows.Select(row => row.KeyPath));
        Assert.All(rows, row => Assert.Equal(Now, row.CapturedUtc));
        Assert.True(rows[0].Exists);
        Assert.Equal("String", rows[0].ValueKind);
        Assert.Equal("", rows[0].Data);
        Assert.False(rows[1].Exists);
        Assert.Null(rows[1].ValueKind);
        Assert.Null(rows[1].Data);

        var saved = Assert.IsType<CustomRegistryRule>(result.Rules[0]);
        Assert.Equal(action, saved.Action);
        Assert.Equal(action, saved.OnMismatch);
        Assert.Equal(action == RuleAction.Restore, ProtectionPolicy.Plan(saved, rows).Rejection == null);
        var unrelated = Assert.Single(result.Baselines, b => b.RuleId != rule.Id);
        Assert.Equal("unrelated", unrelated.Data);
        unrelated.Data = "modified";
        saved.KeyPatterns.Clear();
        result.Settings!.MonitoringEnabled = false;
        Assert.True(book.Settings!.MonitoringEnabled);
        Assert.Equal(2, rule.KeyPatterns.Count);
        Assert.Equal("previous", book.Baselines[0].Data);
        Assert.Equal("unrelated", book.Baselines[1].Data);
    }

    [Fact]
    public void CapturedSignedValuesAreUsableByTheExistingRestorePlanner()
    {
        var rule = Rule();
        var data = Book(rule);
        ProtectedValue[] values = [new(true, "DWord", "-2147483648"), new(true, "QWord", "9223372036854775807")];
        var store = new Store(i =>
        {
            if (i == 1) rule.KeyPatterns.Clear(); // A caller still owns the source model.
            return values[i - 1];
        });
        var result = BaselineCapture.Capture(data, rule.Id, store, Now);
        var plan = ProtectionPolicy.Plan(result.Rules[0], result.Baselines);
        Assert.Null(plan.Rejection);
        Assert.Equal(values, plan.Values.Select(row => row.Desired));
        Assert.Equal(Beta, store.Reads[1].SubKey);
        Assert.Equal(0, store.Writes);
    }

    [Theory]
    [InlineData(@"HKLM\Software\Example\Viewer")]
    [InlineData(@"Software\Example\Viewer")]
    [InlineData(@" HKCU\Software\Example\Viewer")]
    [InlineData(@"HKCU\\Software\Example\Viewer")]
    [InlineData(@"HKCU\Software\Example\*")]
    [InlineData(@"HKCU\Software\Example\Policies")]
    [InlineData(@"HKEY_CURRENT_USER\software\EXAMPLE\EDITOR")]
    [InlineData(@"HKCU\Software\Example\Viewer ")]
    public void OneOutOfScopeOrDuplicateTargetRejectsEverythingBeforeReading(string bad)
    {
        var rule = Rule();
        rule.KeyPatterns[1] = bad;
        var store = new Store(_ => new(false));
        Assert.Throws<InvalidDataException>(() => BaselineCapture.Targets(rule));
        Assert.Throws<InvalidDataException>(() => BaselineCapture.Capture(Book(rule), rule.Id, store, Now));
        Assert.Empty(store.Reads);
    }

    [Fact]
    public void RejectsInvalidModesNamesActionsAndTooManyTargets()
    {
        var store = new Store(_ => new(false));
        void Reject(Action<CustomRegistryRule> change)
        {
            var rule = Rule();
            change(rule);
            Assert.Throws<InvalidDataException>(() => BaselineCapture.Targets(rule));
            Assert.Throws<InvalidDataException>(() => BaselineCapture.Capture(Book(rule), rule.Id, store, Now));
        }
        Reject(r => r.MatchType = ValueMatchType.Exact);
        Reject(r => r.MatchType = ValueMatchType.Contains);
        Reject(r => r.MatchType = ValueMatchType.Regex);
        Reject(r => r.Action = RuleAction.Delete);
        Reject(r => r.OnMismatch = RuleAction.WritePolicy);
        Reject(r => r.PolicyKey = "path");
        Reject(r => r.ValueName = "");
        Reject(r => r.ValueName = "Path");
        Reject(r => r.Id = Guid.Empty);
        Reject(r => r.KeyPatterns.Clear());
        Reject(r => r.KeyPatterns = null!);
        Reject(r => r.KeyPatterns[0] = null!);
        var paths = Enumerable.Range(0, 32).Select(i => @"HKCU\" + Alpha + i).ToList();
        var allowed = Rule();
        allowed.KeyPatterns = paths;
        Assert.Equal(32, BaselineCapture.Targets(allowed).Count);
        Reject(r => r.KeyPatterns = [.. paths, @"HKCU\" + Beta]);
        Assert.Empty(store.Reads);
    }

    [Fact]
    public void UnknownOrAmbiguousRuleAndLocalClockAreRejectedBeforeReading()
    {
        var rule = Rule();
        var data = Book(rule);
        var store = new Store(_ => new(false));
        var duplicate = data with { Rules = [.. data.Rules, rule] };
        var app = new DefaultAppRule();
        var other = data with { Rules = [.. data.Rules, app] };
        Assert.Throws<InvalidDataException>(() => BaselineCapture.Capture(data, Guid.NewGuid(), store, Now));
        Assert.Throws<InvalidDataException>(() => BaselineCapture.Capture(duplicate, rule.Id, store, Now));
        Assert.Throws<InvalidDataException>(() => BaselineCapture.Capture(other, app.Id, store, Now));
        Assert.Throws<InvalidDataException>(() => BaselineCapture.Capture(data, rule.Id, store, Now.ToLocalTime()));
        Assert.Empty(store.Reads);
    }

    [Fact]
    public void InaccessibleOrInvalidSecondValueLeavesOldDataIntact()
    {
        var rule = Rule();
        var book = Book(rule);
        Func<ProtectedValue>[] failures =
        [
            () => throw new UnauthorizedAccessException("private-fixture"),
            () => throw new IOException("private-fixture"),
            () => null!,
            () => new(false, "String", "private-fixture"),
            () => new(true, "Binary", "private-fixture"),
            () => new(true, "DWord", "2147483648"),
            () => new(true, "String", new string('x', 8192))
        ];
        foreach (var failure in failures)
        {
            var store = new Store(i => i == 1 ? new(true, "String", "first") : failure());
            var error = Assert.Throws<InvalidDataException>(() => BaselineCapture.Capture(book, rule.Id, store, Now));
            Assert.DoesNotContain("private-fixture", error.ToString());
            Assert.Equal(2, store.Reads.Count);
            Assert.Equal(0, store.Writes);
            Assert.Equal("previous", book.Baselines[0].Data);
            Assert.Equal("unrelated", book.Baselines[1].Data);
        }
    }
}
