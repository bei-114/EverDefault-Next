using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using WinRegistry = Microsoft.Win32.Registry;

namespace EverDefault.Next.Tests;

[SupportedOSPlatform("windows")]
public sealed class ExplorerWindowsTests
{
    private static bool Hosted => OperatingSystem.IsWindows() &&
        Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true" &&
        Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") == "github-hosted" &&
        Environment.GetEnvironmentVariable("CI") == "true";

    private sealed class HostedFactAttribute : FactAttribute
    {
        public HostedFactAttribute()
        {
            if (!Hosted) Skip = "仅在 GitHub 托管的 Windows 环境中操作随机用户测试键。";
        }
    }

    // The test process may be elevated on CI. Replace only the parent provider
    // with a random, isolated HKCU fixture. No real NameSpace root is opened.
    private sealed class FixtureStore(Guid fixture) : ExplorerWindowsStore
    {
        public string TestKey => $@"Software\EverDefaultNextTests\{fixture:N}";

        protected override SafeRegistryHandle Parent(bool desktop)
        {
            Assert.True(Hosted);
            Assert.False(desktop);
            return OpenPath(TestKey);
        }
    }

    [Fact]
    public void OnlyEquivalentParentDefaultsCanStandInForUnmarkedInheritance()
    {
        if (!OperatingSystem.IsWindows()) return;
        static CommonAce Entry(int mask, bool marked = false) => new(
            AceFlags.ContainerInherit | (marked ? AceFlags.Inherited : 0), AceQualifier.AccessAllowed, mask,
            new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), false, null);
        static RawAcl List(params CommonAce[] entries)
        {
            var result = new RawAcl(2, entries.Length);
            foreach (var entry in entries) result.InsertAce(result.Count, entry);
            return result;
        }
        var parent = List(Entry(1), Entry(2));
        var equal = List(Entry(1, true), Entry(2));
        Assert.True(ExplorerWindowsStore.MatchesParentDefaults(parent, equal));
        Assert.True(equal[0].IsInherited);
        Assert.False(ExplorerWindowsStore.MatchesParentDefaults(parent, List(Entry(2), Entry(1))));
        Assert.False(ExplorerWindowsStore.MatchesParentDefaults(parent, List(Entry(1))));
        Assert.False(ExplorerWindowsStore.MatchesParentDefaults(parent, List(Entry(1), Entry(3))));
        Assert.False(ExplorerWindowsStore.MatchesParentDefaults(parent, List(Entry(1), Entry(2), Entry(4))));
        Assert.False(ExplorerWindowsStore.MatchesParentDefaults(null, equal));
    }

    [HostedFact]
    public void HostedExplorerLeafRoundTripNeverReplacesExistingKey()
    {
        Assert.True(Hosted);
        var store = new FixtureStore(Guid.NewGuid());
        var entry = ExplorerCatalog.UserEntry(false, Guid.NewGuid(), "示例");
        var name = entry.Identifier;
        using (var existing = WinRegistry.CurrentUser.OpenSubKey(store.TestKey)) Assert.Null(existing);
        var temp = Directory.CreateTempSubdirectory("ed-explorer-ci-");
        try
        {
            using var parent = WinRegistry.CurrentUser.CreateSubKey(store.TestKey);
            var service = new ExplorerMaintenance(temp.FullName, store);
            using (var leaf = parent.CreateSubKey(name))
            {
                leaf.SetValue("", "示例", RegistryValueKind.String);
                leaf.SetValue("Extra", 1);
                Assert.Throws<InvalidOperationException>(() => service.Review(entry));
                leaf.DeleteValue("Extra");
                using (leaf.CreateSubKey("Nested")) { }
                Assert.Throws<InvalidOperationException>(() => service.Review(entry));
                leaf.DeleteSubKey("Nested");
                leaf.SetValue("", "%Temp%", RegistryValueKind.ExpandString);
                Assert.Throws<InvalidOperationException>(() => service.Review(entry));
                leaf.SetValue("", "示例", RegistryValueKind.String);
            }

            var review = service.Review(entry);
            using (var leaf = parent.OpenSubKey(name, true)!) leaf.SetValue("", "changed");
            Assert.Throws<InvalidOperationException>(() => service.Remove(review));
            Assert.Empty(service.Backups());

            var saved = service.Remove(service.Review(entry));
            using (var missing = parent.OpenSubKey(name)) Assert.Null(missing);
            var restarted = new ExplorerMaintenance(temp.FullName, store);
            Assert.Equal(saved, Assert.Single(restarted.Backups()));
            using (var existing = parent.CreateSubKey(name)) existing.SetValue("", "other");
            Assert.Throws<InvalidOperationException>(() => restarted.Restore(saved));
            using (var existing = parent.OpenSubKey(name)!) Assert.Equal("other", existing.GetValue(""));
            parent.DeleteSubKey(name);

            var path = Assert.Single(Directory.GetFiles(temp.FullName, "*.edx", SearchOption.AllDirectories));
            var original = File.ReadAllBytes(path);
            File.WriteAllBytes(path, original[..^1]);
            Assert.Throws<InvalidOperationException>(() => restarted.Restore(saved));
            using (var missing = parent.OpenSubKey(name)) Assert.Null(missing);
            File.WriteAllBytes(path, original);
            restarted.Restore(saved);
            using (var restored = parent.OpenSubKey(name)!)
            {
                Assert.Equal(RegistryValueKind.String, restored.GetValueKind(""));
                Assert.Equal("changed", restored.GetValue(""));
                Assert.Equal(0, restored.SubKeyCount);
                Assert.Equal(1, restored.ValueCount);
            }
        }
        finally
        {
            // Only the known test leaves, never a recursive or system deletion.
            using (var parent = WinRegistry.CurrentUser.OpenSubKey(store.TestKey, writable: true))
            {
                parent?.DeleteSubKey(name + @"\Nested", false);
                parent?.DeleteSubKey(name, false);
            }
            WinRegistry.CurrentUser.DeleteSubKey(store.TestKey, false);
            temp.Delete(true);
        }
    }
}
