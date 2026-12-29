using System.Runtime.Versioning;
using Microsoft.Win32;
using WinRegistry = Microsoft.Win32.Registry;

namespace EverDefault.Next.Tests;

[SupportedOSPlatform("windows")]
public sealed class WindowsValueStoreTests
{
    private static readonly ProtectedValue Absent = new(false);
    private static ValueTarget NewTarget() =>
        new(@"Software\EverDefaultNextTests\" + Guid.NewGuid().ToString("N"), "Color");

    [Fact]
    public void RejectsForbiddenTargetsBeforeAccess()
    {
        if (!OperatingSystem.IsWindows()) return;
        var target = NewTarget();
        var store = new WindowsValueStore();
        foreach (var invalid in new[]
        {
            target with { Name = "" },
            target with { Name = "Color\0Suffix" },
            target with { SubKey = @"HKLM\" + target.SubKey },
            target with { SubKey = target.SubKey + @"\*" }
        })
        {
            Assert.False(ProtectionPolicy.IsAllowed(invalid));
            Assert.Throws<ArgumentException>(() => store.Read(invalid));
            Assert.Throws<ArgumentException>(() => store.TryReplace(invalid, Absent, new(true, "String", "blue")));
        }
    }

    [Fact]
    public void RejectsInvalidSnapshotsBeforeOpeningEvenAMissingKey()
    {
        if (!OperatingSystem.IsWindows()) return;
        var target = NewTarget();
        Assert.True(ProtectionPolicy.IsAllowed(target));
        var store = new WindowsValueStore();
        ProtectedValue[] invalid =
        [
            new(false, "String", "leftover"), new(true, "String", "private\0text"),
            new(true, "String", "\ud800"), new(true, "String", new string('a', 8192)),
            new(true, "DWord", "001"), new(true, "QWord", "9223372036854775808"),
            new(true, "ExpandString", "private")
        ];
        foreach (var value in invalid)
        {
            Assert.False(ProtectionPolicy.Valid(value));
            Assert.Throws<ArgumentException>(() => store.TryReplace(target, value, Absent));
            var error = Assert.Throws<ArgumentException>(() => store.TryReplace(target, Absent, value));
            Assert.DoesNotContain("private", error.Message);
            Assert.DoesNotContain(target.SubKey, error.Message);
        }
    }

    private static bool HostedCi => OperatingSystem.IsWindows() &&
        Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true" &&
        Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") == "github-hosted" &&
        Environment.GetEnvironmentVariable("CI") == "true";

    private sealed class WindowsCiFactAttribute : FactAttribute
    {
        public WindowsCiFactAttribute()
        {
            if (!HostedCi)
                Skip = "只在 Windows GitHub 托管运行器上使用随机测试键。";
        }
    }

    [WindowsCiFact]
    public void HostedRoundTripChecksNamedValuesAndRejectsConcurrentChanges()
    {
        // Also guard the method itself in case a runner bypasses attribute discovery.
        Assert.True(HostedCi);
        var target = NewTarget();
        Assert.True(ProtectionPolicy.IsAllowed(target));
        using (var existing = WinRegistry.CurrentUser.OpenSubKey(target.SubKey, false))
            Assert.Null(existing);

        var store = new WindowsValueStore();
        try
        {
            var blue = new ProtectedValue(true, "String", "蓝色🌊");
            var missing = Assert.Throws<IOException>(() => store.Read(target));
            Assert.DoesNotContain(target.SubKey, missing.Message);
            Assert.Throws<IOException>(() => store.TryReplace(target, Absent, blue));
            using (var missingKey = WinRegistry.CurrentUser.OpenSubKey(target.SubKey, false))
                Assert.Null(missingKey);

            using var key = WinRegistry.CurrentUser.CreateSubKey(target.SubKey);
            key.SetValue("Other", "untouched");
            Assert.Equal(Absent, store.Read(target));
            var before = Absent;
            void Replace(ProtectedValue after, RegistryValueKind kind, object value)
            {
                Assert.True(store.TryReplace(target, before, after));
                Assert.Equal(after, store.Read(target));
                Assert.Equal(kind, key.GetValueKind(target.Name));
                Assert.Equal(value, key.GetValue(target.Name));
                before = after;
            }

            Replace(blue, RegistryValueKind.String, blue.Data!);
            Replace(new(true, "String", ""), RegistryValueKind.String, "");
            var longest = new string('a', 8191);
            Replace(new(true, "String", longest), RegistryValueKind.String, longest);
            Replace(new(true, "DWord", "-2147483648"), RegistryValueKind.DWord, int.MinValue);
            Replace(new(true, "QWord", "9223372036854775807"), RegistryValueKind.QWord, long.MaxValue);

            key.SetValue(target.Name, "changed");
            var changed = new ProtectedValue(true, "String", "changed");
            Assert.False(store.TryReplace(target, before, blue));
            Assert.False(store.TryReplace(target, before, Absent));
            Assert.Equal(changed, store.Read(target));
            Assert.True(store.TryReplace(target, changed, Absent));
            Assert.True(store.TryReplace(target, Absent, Absent));
            Assert.Equal(Absent, store.Read(target));
            Assert.Equal("untouched", key.GetValue("Other"));

            key.SetValue(target.Name, "private", RegistryValueKind.ExpandString);
            var unsupported = Assert.Throws<InvalidDataException>(() => store.Read(target));
            Assert.DoesNotContain("private", unsupported.Message);
            Assert.Throws<InvalidDataException>(() => store.TryReplace(target, Absent, blue));
            Assert.Equal(RegistryValueKind.ExpandString, key.GetValueKind(target.Name));
        }
        finally
        {
            // Never remove a parent or recursively delete anything outside the test's leaf.
            WinRegistry.CurrentUser.DeleteSubKey(target.SubKey, throwOnMissingSubKey: false);
        }
    }
}
