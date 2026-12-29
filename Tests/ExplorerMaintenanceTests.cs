using System.Text.Json.Nodes;

namespace EverDefault.Next.Tests;

public sealed class ExplorerMaintenanceTests : IDisposable
{
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("ed-explorer-");
    private string Root => Path.Combine(_temp.FullName, "runtime");
    private string Files => Path.Combine(Root, "explorer-backups");
    private readonly Store _store = new();
    private static readonly ExplorerEntry Entry =
        ExplorerCatalog.UserEntry(false, Guid.NewGuid(), "示例");

    public void Dispose() => _temp.Delete(true);

    // The pure tests deliberately leave the payload readable so malformed
    // contents can exercise validation separately from Windows DPAPI.
    private sealed class Store : IExplorerStore
    {
        public ExplorerLeaf? Current = new(10, "示例");
        public int Reads, Writes;
        public Action? BeforeDelete;
        public Action? BeforeCreate;
        public bool Deny, CannotUnprotect;

        public ExplorerLeaf Inspect(bool desktop, Guid id)
        {
            Reads++;
            if (Deny || Current == null) throw new InvalidOperationException();
            return Current;
        }

        public void Remove(bool desktop, Guid id, ExplorerLeaf expected)
        {
            BeforeDelete?.Invoke();
            if (Current != expected) throw new InvalidOperationException();
            Writes++;
            Current = null;
        }

        public void Restore(bool desktop, Guid id, string? value)
        {
            BeforeCreate?.Invoke();
            if (Current != null) throw new InvalidOperationException();
            Writes++;
            Current = new(20, value);
        }

        public byte[] Protect(byte[] data) => data;
        public byte[] Unprotect(byte[] data) => CannotUnprotect ? throw new InvalidOperationException() : data;
    }

    [Fact]
    public void ScopeAndIdentityAreCheckedBeforeAnyStoreAccess()
    {
        var service = new ExplorerMaintenance(Root, _store);
        foreach (var item in new[]
        {
            Entry with { Root = Entry.Root.Replace("HKCU", "HKLM") },
            Entry with { Root = Entry.Root + @"\Child" },
            Entry with { Root = Entry.Root + "\0" },
            Entry with { Root = @"HKCU\Software\Classes\CLSID" },
            Entry with { Root = @"HKCU\Software\*" },
            Entry with { Id = Guid.Empty },
            Entry with { Id = Guid.Parse("645FF040-5081-101B-9F08-00AA002F954E"), Risk = "第三方" }
        })
        {
            Assert.False(ExplorerMaintenance.CanReview(item));
            Assert.Throws<InvalidOperationException>(() => service.Review(item));
        }
        Assert.Equal(0, _store.Reads);
        Assert.False(Directory.Exists(Root));
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("", true)]
    [InlineData("示例 & One", false)]
    public void BackupIsVerifiedBeforeRemovalAndSurvivesRestart(string? label, bool desktop)
    {
        _store.Current = new(10, label);
        var service = new ExplorerMaintenance(Root, _store);
        var entry = ExplorerCatalog.UserEntry(desktop, Entry.Id, label);
        var snapshot = service.Review(entry);
        Assert.False(Directory.Exists(Root));
        Assert.Equal(label, snapshot.DefaultValue);
        Assert.Throws<InvalidOperationException>(() => service.Remove(snapshot with { }));
        Assert.Throws<InvalidOperationException>(() => new ExplorerMaintenance(Root, _store).Remove(snapshot));
        _store.BeforeDelete = () =>
        {
            var verified = Assert.Single(new ExplorerMaintenance(Root, _store).Backups());
            Assert.Equal(snapshot, verified.Snapshot);
            Assert.Equal(entry.Root, verified.Snapshot.Item.Root);
        };
        var backup = service.Remove(snapshot);
        Assert.Null(_store.Current);
        Assert.Throws<InvalidOperationException>(() => service.Remove(snapshot));
        var restarted = new ExplorerMaintenance(Root, _store);
        var saved = Assert.Single(restarted.Backups());
        Assert.Equal(backup, saved);
        restarted.Restore(saved);
        Assert.NotNull(_store.Current);
        Assert.Equal(label, _store.Current.Value);
        Assert.Throws<InvalidOperationException>(() => restarted.Restore(saved));
        Assert.Equal(2, _store.Writes);
    }

    [Fact]
    public void ChangedStampOrContentAndLateInterferenceAreNeverRemoved()
    {
        var service = new ExplorerMaintenance(Root, _store);
        var original = _store.Current!;
        var review = service.Review(Entry);
        _store.Current = original with { LastWrite = 11 };
        Assert.Throws<InvalidOperationException>(() => service.Remove(review));
        _store.Current = original with { Value = "new" };
        Assert.Throws<InvalidOperationException>(() => service.Remove(review));
        Assert.Empty(service.Backups());
        _store.Current = original;
        _store.BeforeDelete = () => _store.Current = new(12, "concurrent");
        Assert.Throws<InvalidOperationException>(() => service.Remove(review));
        Assert.Single(service.Backups());
        Assert.Equal("concurrent", _store.Current.Value);
        Assert.Equal(0, _store.Writes);
    }

    [Fact]
    public void InvalidDataOrUnavailableBackupDirectoryCannotTriggerRemoval()
    {
        var service = new ExplorerMaintenance(Root, _store);
        _store.Deny = true;
        Assert.Throws<InvalidOperationException>(() => service.Review(Entry));
        _store.Deny = false;
        foreach (var text in new[] { "a\0b", "a\r\nb", "\u202E", new string('x', 1025) })
        {
            _store.Current = new(1, text);
            Assert.Throws<InvalidOperationException>(() => service.Review(Entry));
        }
        _store.Current = new(2, "simple");
        var confirmed = service.Review(Entry);
        File.WriteAllText(Root, "occupied");
        Assert.Throws<InvalidOperationException>(() => service.Remove(confirmed));
        Assert.Equal(0, _store.Writes);
        Assert.NotNull(_store.Current);
    }

    [Fact]
    public void UnverifiableFreshBackupPreventsRemovalAndRemainsForDiagnosis()
    {
        var service = new ExplorerMaintenance(Root, _store);
        var review = service.Review(Entry);
        _store.CannotUnprotect = true;
        Assert.Throws<InvalidOperationException>(() => service.Remove(review));
        Assert.Equal(0, _store.Writes);
        Assert.NotNull(_store.Current);
        Assert.Empty(service.Backups(out int skipped));
        Assert.Equal(1, skipped);
        _store.CannotUnprotect = false;
        Assert.Equal(review, Assert.Single(service.Backups()).Snapshot);
    }

    [Fact]
    public void MultipleReviewsRemainBoundToTheirOwnInstanceAndLeaf()
    {
        var service = new ExplorerMaintenance(Root, _store);
        var first = service.Review(Entry);
        var other = service.Review(Entry with { Id = Guid.NewGuid() });
        Assert.Throws<InvalidOperationException>(() => service.Remove(first with { Item = other.Item }));
        Assert.Equal(0, _store.Writes);
        Assert.Equal(first, service.Remove(first).Snapshot);
        Assert.Throws<InvalidOperationException>(() => service.Remove(other));
        Assert.Equal(1, _store.Writes);
    }

    [Fact]
    public void UnreadableBackupIsReportedWithoutBlockingOtherRestores()
    {
        var service = new ExplorerMaintenance(Root, _store);
        var saved = service.Remove(service.Review(Entry));
        var damaged = Path.Combine(Files, $"{Guid.NewGuid():N}.edx");
        File.WriteAllText(damaged, "{");
        Assert.Throws<InvalidOperationException>(() => service.Backups());
        var usable = Assert.Single(service.Backups(out int skipped));
        Assert.Equal(1, skipped);
        Assert.Equal(saved, usable);
        service.Restore(usable);
        Assert.Equal(saved.Snapshot.DefaultValue, _store.Current?.Value);
        Assert.True(File.Exists(damaged));
    }

    [Fact]
    public void ForgedSnapshotsAndPayloadsCannotRedirectRestoration()
    {
        var service = new ExplorerMaintenance(Root, _store);
        var saved = service.Remove(service.Review(Entry));
        var otherRoot = Entry with { Root = @"HKLM\Software" };
        Assert.Throws<InvalidOperationException>(() =>
            service.Restore(saved with { Snapshot = saved.Snapshot with { Item = otherRoot } }));
        var path = Assert.Single(Directory.GetFiles(Files, "*.edx"));
        var original = File.ReadAllText(path);
        Assert.DoesNotContain("HKCU", original);
        foreach (var field in new[] { "Root", "EntryId", "Desktop", "Id" })
        {
            var json = JsonNode.Parse(original)!.AsObject();
            if (field == "Root") json[field] = @"HKLM\Software";
            else if (field == "Desktop") json[field] = true;
            else json[field] = Guid.NewGuid();
            File.WriteAllText(path, json.ToJsonString());
            Assert.Throws<InvalidOperationException>(() => service.Restore(saved));
        }
        File.WriteAllText(path, original);
        _store.BeforeCreate = () => _store.Current = new(22, "other");
        Assert.Throws<InvalidOperationException>(() => service.Restore(saved));
        Assert.Equal("other", _store.Current!.Value);
        Assert.Equal(1, _store.Writes);
    }
}
