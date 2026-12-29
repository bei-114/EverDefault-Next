using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace EverDefault.Next.Tests;

public sealed class RepairJournalTests : IDisposable
{
    private readonly string _temp = Directory.CreateTempSubdirectory("edj-").FullName;
    private string Root => Path.Combine(_temp, "private-folder");
    private string FileName => Path.Combine(Root, "repairs.json");
    private RepairJournal Journal => new(Root);
    private static readonly string Version = "203104100800000000000-" + new string('A', 64);
    private static readonly RepairEntry First = new(Version, Guid.NewGuid(),
        new ValueTarget(@"Software\Example\PrivateApp", "Color"),
        new ProtectedValue(true, "String", "private-before"),
        new ProtectedValue(true, "String", "private-desired"));
    private static readonly ValueTarget AlternateCase = new(@"SOFTWARE\EXAMPLE\PRIVATEAPP", "color");
    private static readonly RepairEntry Second = First with
    {
        RuleId = Guid.NewGuid(), Target = First.Target with { Name = "Theme" },
        Before = new(true, "String", ""), Desired = new(false)
    };

    public void Dispose() => Directory.Delete(_temp, recursive: true);

    private static void Redacted(Exception error)
    {
        foreach (var secret in new[] { "private-folder", "PrivateApp", "private-before", "private-desired" })
            Assert.DoesNotContain(secret, error.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RepeatedPreparePreservesEarliestBeforeAcrossRestartAndCaseChanges()
    {
        Assert.Empty(Journal.Pending());
        Assert.False(Directory.Exists(Root));
        Journal.Prepare(First);
        Journal.Prepare(Second);
        var bytes = File.ReadAllBytes(FileName);
        Journal.Prepare(First with { Target = AlternateCase, Before = new(false) });
        Assert.Equal(bytes, File.ReadAllBytes(FileName));
        Assert.Equal([First, Second], Journal.Pending());

        Journal.Forget(AlternateCase);
        Assert.Equal(Second, Assert.Single(Journal.Pending()));
        Journal.Forget(AlternateCase);
        Assert.Equal(Second, Assert.Single(Journal.Pending()));
        Journal.Forget(Second.Target);
        Assert.Empty(Journal.Pending());

        var next = First with { Version = Version.Replace('A', 'B'), Before = new(false) };
        Journal.Prepare(next);
        Assert.Equal(next, Assert.Single(Journal.Pending()));
    }

    [Fact]
    public void ConflictsCannotChangeAnOpenBatch()
    {
        Journal.Prepare(First);
        var other = Version.Replace('A', 'B');
        foreach (var entry in new[]
        {
            First with { Version = other }, Second with { Version = other },
            First with { RuleId = Guid.NewGuid(), Target = AlternateCase },
            First with { Desired = new(false) },
            First with { Desired = First.Desired with { Data = "PRIVATE-DESIRED" } }
        })
        {
            Redacted(Assert.Throws<InvalidOperationException>(() => Journal.Prepare(entry)));
            Assert.Equal(First, Assert.Single(Journal.Pending()));
        }
    }

    [Fact]
    public void InvalidInputCannotCreateARecoveryFile()
    {
        foreach (var entry in new[]
        {
            First with { RuleId = Guid.Empty }, First with { Version = "../private-folder" },
            First with { Target = new("", "Color") }, First with { Target = new("private-folder", "") },
            First with { Desired = new(true) }, First with { Before = new(false, "String", "private-before") },
            First with { Before = new(true, "String", "\ud800") },
            First with { Desired = new(true, "String", new string('x', 8192)) }
        })
            Redacted(Assert.Throws<InvalidDataException>(() => Journal.Prepare(entry)));
        Assert.False(File.Exists(FileName));
    }

    [Theory]
    [InlineData("Before")]
    [InlineData("Desired")]
    public void AbsenceMustBeExplicitEvenWhenTheDefaultBooleanWouldMatch(string field)
    {
        Journal.Prepare(field == "Before" ? First with { Before = new(false) } : Second);
        var json = JsonNode.Parse(File.ReadAllText(FileName))!;
        Assert.True(json["Entries"]![0]![field]!.AsObject().Remove("Exists"));
        File.WriteAllText(FileName, json.ToJsonString());
        Redacted(Assert.Throws<InvalidDataException>(() => Journal.Pending()));
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("truncated")]
    [InlineData("schema")]
    [InlineData("changed")]
    [InlineData("duplicate")]
    public void DamagedJournalIsNeverReplacedOrTreatedAsEmpty(string change)
    {
        Journal.Prepare(First);
        var original = File.ReadAllText(FileName);
        var damaged = change switch
        {
            "empty" => "",
            "truncated" => original[..^1],
            "schema" => original.Replace("\"Schema\":1", "\"Schema\":42"),
            "changed" => original.Replace("private-before", "edited"),
            "duplicate" => original.Replace("\"Schema\":1", "\"Schema\":1,\"Schema\":1"),
            _ => throw new InvalidOperationException()
        };
        File.WriteAllText(FileName, damaged);
        Redacted(Assert.Throws<InvalidDataException>(() => Journal.Pending()));
        Redacted(Assert.Throws<InvalidDataException>(() => Journal.Prepare(Second)));
        Redacted(Assert.Throws<InvalidDataException>(() => Journal.Forget(First.Target)));
        Assert.Equal(damaged, File.ReadAllText(FileName));
    }

    [Fact]
    public void LockFailureDoesNotDiscardCommittedEntriesOrLeakPaths()
    {
        var journal = Journal;
        journal.Prepare(First);
        using (File.Open(FileName, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Redacted(Assert.ThrowsAny<IOException>(() => journal.Pending()));
            Redacted(Assert.ThrowsAny<IOException>(() => journal.Prepare(Second)));
        }

        if (OperatingSystem.IsWindows())
        {
            // Permit reading, deny replacing the file after the new batch has been flushed.
            using var held = File.Open(FileName, FileMode.Open, FileAccess.Read, FileShare.Read);
            Redacted(Assert.ThrowsAny<IOException>(() => journal.Prepare(Second)));
            Redacted(Assert.ThrowsAny<IOException>(() => journal.Forget(First.Target)));
        }

        Assert.Equal(First, Assert.Single(Journal.Pending()));
        Assert.Empty(Directory.GetFiles(Root, "*.tmp"));
        journal.Prepare(Second);
        Assert.Equal([First, Second], Journal.Pending());
        File.Move(FileName, FileName + ".missing");
        Redacted(Assert.ThrowsAny<IOException>(() => journal.Pending()));
    }

    [Fact]
    public void AtCapacityExistingTargetsRemainIdempotentAndUndoFreesSpace()
    {
        // Seed an actual v1 batch in one write to avoid 256 fsyncs on CI.
        var entries = Enumerable.Range(0, 256).Select(i => First with
        {
            Target = First.Target with { SubKey = First.Target.SubKey + i }
        }).ToArray();
        var sum = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(entries)));
        Directory.CreateDirectory(Root);
        File.WriteAllText(FileName, JsonSerializer.Serialize(new { Schema = 1, Entries = entries, Checksum = sum }));

        Journal.Prepare(entries[0] with { Before = new(false) });
        Redacted(Assert.Throws<InvalidOperationException>(() => Journal.Prepare(First)));
        Assert.Equal(entries, Journal.Pending());
        Journal.Forget(entries[0].Target);
        Journal.Prepare(First);
        Assert.Equal(First, Journal.Pending()[^1]);
    }
}
