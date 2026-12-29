using EverDefault.Core.Model;

namespace EverDefault.Next.Tests;

public sealed class ProtectionPolicyTests
{
    private const string Editor = @"Software\ExampleVendor\Editor";
    private const string Reader = @"Software\ExampleVendor\Reader";

    private static CustomRegistryRule Rule() => new()
    {
        KeyPatterns = [@"HKCU\" + Editor],
        ValueName = "Theme",
        MatchType = ValueMatchType.Exact,
        ExpectedKind = "String",
        ExpectedData = "dark"
    };

    private static BaselineRecord Record(CustomRegistryRule rule, string path) => new()
    {
        RuleId = rule.Id, KeyPath = @"HKEY_CURRENT_USER\" + path, ValueName = "theme",
        Exists = true, ValueKind = "DWord", Data = "42"
    };

    private static void Reject(RuleBase rule, params BaselineRecord[] records)
    {
        var plan = ProtectionPolicy.Plan(rule, records);
        Assert.Empty(plan.Values);
        Assert.False(string.IsNullOrWhiteSpace(plan.Rejection));
    }

    [Fact]
    public void ExactPlanIsIndependentOfOriginalObjectsAndDoesNotUseBaselines()
    {
        var rule = Rule();
        rule.KeyPatterns.Add(@"hkey_current_user\" + Reader);
        rule.ExpectedKind = "string";
        rule.ExpectedData = "";
        var plan = ProtectionPolicy.Plan(rule, [Record(rule, Editor)]);
        Assert.Null(plan.Rejection);
        rule.ExpectedData = "later";
        rule.KeyPatterns.Clear();
        Assert.Equal(new[] { Editor, Reader }, plan.Values.Select(x => x.Target.SubKey));
        Assert.All(plan.Values, item =>
        {
            Assert.Equal("Theme", item.Target.Name);
            Assert.Equal(new ProtectedValue(true, "String", ""), item.Desired);
        });
    }

    [Fact]
    public void MissingBaselineDoesNotMeanAbsentAndOneInvalidTargetRejectsWholePlan()
    {
        var rule = Rule();
        rule.KeyPatterns.Add(@"HKCU\" + Reader);
        rule.MatchType = ValueMatchType.AnyChange;
        var first = Record(rule, Editor);
        var second = Record(rule, Reader);
        Reject(rule, first);
        second.RuleId = Guid.NewGuid();
        Reject(rule, first, second);
        second.RuleId = rule.Id;
        second.ValueName = "Color";
        Reject(rule, first, second);
        second.ValueName = rule.ValueName;
        second.Data = null!;
        Reject(rule, first, second);
        second.ValueKind = null!;
        second.Exists = false;
        var plan = ProtectionPolicy.Plan(rule, [second, first]);
        Assert.Null(plan.Rejection);
        Assert.Equal(new ProtectedValue(true, "DWord", "42"), plan.Values[0].Desired);
        Assert.Equal(new ProtectedValue(false), plan.Values[1].Desired);
        second.Data = "unexpected";
        Reject(rule, first, second);
    }

    [Fact]
    public void RejectsDuplicateAliasesInPathsOrBaselineRows()
    {
        var rule = Rule();
        var same = @"hkcu\SOFTWARE\ExampleVendor\EDITOR";
        rule.KeyPatterns.Add(same);
        Reject(rule);
        rule.KeyPatterns.RemoveAt(1);
        rule.MatchType = ValueMatchType.AnyChange;
        var duplicate = Record(rule, Editor);
        duplicate.KeyPath = same;
        Reject(rule, Record(rule, Editor), duplicate);
    }

    [Fact]
    public void OnlyEnabledRestoreRulesWithCompleteExactValuesAreAccepted()
    {
        Reject(new NameSpaceRule());
        Reject(new DefaultAppRule());
        var rule = Rule();
        rule.Enabled = false;
        Reject(rule);
        rule.Enabled = true;
        foreach (var action in new[] { RuleAction.LogOnly, RuleAction.WritePolicy, RuleAction.Delete, (RuleAction)99 })
        {
            rule.Action = action;
            Reject(rule);
            rule.Action = RuleAction.Restore;
            rule.OnMismatch = action;
            Reject(rule);
            rule.OnMismatch = RuleAction.Restore;
        }
        rule.MatchType = ValueMatchType.Regex;
        Reject(rule);
        rule.MatchType = ValueMatchType.Contains;
        Reject(rule);
        rule.MatchType = ValueMatchType.Exact;
        rule.PolicyKey = "unexpected";
        Reject(rule);
        rule.PolicyKey = null!;
        rule.ExpectedKind = null!;
        Reject(rule, Record(rule, Editor));
        rule.ExpectedKind = "String";
        rule.ExpectedData = null!;
        Reject(rule, Record(rule, Editor));
    }

    [Fact]
    public void LimitsTargetsAndRequiresExplicitCurrentUserRoot()
    {
        var rule = Rule();
        rule.KeyPatterns.Clear();
        Reject(rule);
        rule.KeyPatterns = Enumerable.Range(0, 32).Select(i => @"HKCU\" + Editor + @"\View" + i).ToList();
        Assert.Equal(32, ProtectionPolicy.Plan(rule, []).Values.Count);
        rule.KeyPatterns.Add(@"HKCU\" + Reader);
        Reject(rule);
        foreach (var prefix in new[] { "", @"HKLM\", @"HKEY_USERS\", @" HKCU\", @"HKCU \", @"HKCU:\", @"HKCU\\" })
        {
            rule.KeyPatterns = [prefix + Editor];
            Reject(rule);
        }
    }

    [Fact]
    public void OrdinaryPreferencesOnly()
    {
        foreach (var name in ProtectionPolicy.AllowedNames)
            Assert.True(ProtectionPolicy.IsAllowed(new(Reader, name.ToLowerInvariant())));
        foreach (var name in new[] { "UI", "Width", "Color", "Theme", "Count", "Zoom", "Font", "Language", "Layout" })
            Assert.True(ProtectionPolicy.IsAllowed(new(@"sOfTwArE\示例厂商\编辑器\选项", name)));
        foreach (var name in new[] { "", " ", " Theme", "Theme\0", "*", "Command", "Script", "Open", "Path", "Password" })
            Assert.False(ProtectionPolicy.IsAllowed(new(Editor, name)));
    }

    [Theory]
    [InlineData(@"Software\ExampleVendor")]
    [InlineData(@"Software\\Editor")]
    [InlineData(@"Software\Vendor\..")]
    [InlineData(@"Software\Vendor\Editor.")]
    [InlineData(@"Software\Vendor\Editor ")]
    [InlineData(@"Software\Vendor\*")]
    [InlineData(@"Software\Vendor\Ed?tor")]
    [InlineData(@"Software\Vendor\Editor/Other")]
    [InlineData("Software\\Vendor\\Editor\0Other")]
    [InlineData(@"Software\MiCrOsOfT\Office")]
    [InlineData(@"Software\Classes\Example")]
    [InlineData(@"Software\Vendor\UserChoice")]
    [InlineData(@"Software\WOW6432Node\Example")]
    [InlineData(@"Software\Example\Policies")]
    [InlineData(@"Software\Example\Windows")]
    [InlineData(@"Software\Example\Scripts")]
    [InlineData(@"Software\Example\Run")]
    [InlineData(@"Software\Example\AutoStart")]
    [InlineData(@"Software\Example\Credentials")]
    [InlineData(@"Software\Example\Editor.exe")]
    [InlineData(@"Software\RegisteredApplications\Editor")]
    public void RejectsEntirePlanForAmbiguousOrRestrictedSubKey(string path)
    {
        Assert.False(ProtectionPolicy.IsAllowed(new(path, "Theme")));
        var rule = Rule();
        rule.KeyPatterns.Add(@"HKCU\" + path);
        Reject(rule);
    }

    [Fact]
    public void ValidatesStringLengthAndUtf16WithoutChangingData()
    {
        Assert.True(ProtectionPolicy.Valid(new(false)));
        Assert.False(ProtectionPolicy.Valid(new(false, "String", "")));
        Assert.False(ProtectionPolicy.Valid(new(true, "String", null)));
        Assert.True(ProtectionPolicy.Valid(new(true, "String", "")));
        Assert.True(ProtectionPolicy.Valid(new(true, "String", new string('a', 8189) + "\U0001F4A1")));
        foreach (var text in new[] { "a\0b", "\ud800", "\udfff", new string('a', 8192) })
            Assert.False(ProtectionPolicy.Valid(new(true, "String", text)));
    }

    [Theory]
    [InlineData("DWord", "0", true)]
    [InlineData("DWord", "-2147483648", true)]
    [InlineData("DWord", "2147483647", true)]
    [InlineData("DWord", "2147483648", false)]
    [InlineData("DWord", "1 ", false)]
    [InlineData("DWord", "-0", false)]
    [InlineData("DWord", "+2", false)]
    [InlineData("DWord", "042", false)]
    [InlineData("QWord", "-9223372036854775808", true)]
    [InlineData("QWord", "9223372036854775807", true)]
    [InlineData("QWord", "9223372036854775808", false)]
    [InlineData("QWord", "0x10", false)]
    [InlineData("ExpandString", "x", false)]
    [InlineData("Binary", "AA==", false)]
    [InlineData("Unknown", "x", false)]
    public void RequiresLosslessSupportedEncoding(string kind, string data, bool permitted)
    {
        Assert.Equal(permitted, ProtectionPolicy.Valid(new(true, kind, data)));
        var rule = Rule();
        rule.ExpectedKind = kind;
        rule.ExpectedData = data;
        var plan = ProtectionPolicy.Plan(rule, []);
        Assert.Equal(permitted, plan.Rejection == null);
        if (!permitted) Assert.Empty(plan.Values);
    }
}
