using EverDefault.Core.Model;
using Microsoft.Data.Sqlite;

namespace EverDefault.Next.Tests;

public sealed class PreviewIntegrationTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("EverDefaultNext-").FullName;
    private PreviewStore Store => new(Path.Combine(_folder, "local", "preview.sqlite"));

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public void OriginalPackagingExampleCanBeReadWithoutCreatingLocalState()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "sample-rules.json");
        var bytes = File.ReadAllBytes(path);
        var report = Preview.Open(path);
        Assert.Equal(5, report.Rows.Count);
        Assert.Equal([ReviewState.Ready, ReviewState.Disabled, ReviewState.Ready,
            ReviewState.Disabled, ReviewState.Disabled], report.Rows.Select(row => row.State));
        Assert.True(report.Data.Warnings.Count > 0);
        Assert.Equal(bytes, File.ReadAllBytes(path));
        Assert.Null(Store.Load());
        Store.Clear();
        Assert.False(Directory.Exists(Path.GetDirectoryName(Store.DatabasePath)));
    }

    [Fact]
    public void ReopenRestoresEveryRuleKindAndItsIdAndReevaluatesPauses()
    {
        var input = Preview.Demo().Data;
        var custom = input.Rules.OfType<CustomRegistryRule>().First();
        custom.PausedUntilUtc = DateTime.UtcNow.AddDays(-1);
        var marked = input with
        {
            Baselines = [new BaselineRecord
            {
                RuleId = custom.Id, KeyPath = custom.KeyPatterns[0], ValueName = custom.ValueName,
                Exists = true, ValueKind = "String", Data = "test-only"
            }]
        };
        var report = Preview.Analyze(marked);
        Store.Save(marked);
        custom.Name = "changed";
        var reopened = Assert.IsType<PreviewData>(Store.Load());
        Assert.Equal(marked.Rules.Select(r => r.Id), reopened.Rules.Select(r => r.Id));
        Assert.Equal(report.Rows, Preview.Analyze(reopened).Rows);
        Assert.Equal(marked.Warnings, reopened.Warnings);
        Assert.Equal("test-only", Assert.Single(reopened.Baselines).Data);
        Assert.Equal(ReviewState.Ready, report.Rows.Single(r => r.Id == custom.Id).State);
        Assert.Equal(2, report.Rows.Count(r => r.State == ReviewState.Conflict));
        Store.Clear();
        Assert.Null(Store.Load());
    }

    [Fact]
    public void FailureInsideBaselineInsertRollsBackTheWholeReplacement()
    {
        var first = Preview.Demo().Data;
        Store.Save(first);
        Execute("CREATE TRIGGER fail BEFORE INSERT ON baselines BEGIN SELECT RAISE(ABORT, 'simulated failure'); END");
        var next = first with { SourceName = "replacement", Rules = [first.Rules[0]],
            Baselines = [new BaselineRecord { RuleId = first.Rules[0].Id }] };
        Assert.Throws<SqliteException>(() => Store.Save(next));
        var after = Assert.IsType<PreviewData>(Store.Load());
        Assert.Equal(first.SourceName, after.SourceName);
        Assert.Equal(first.Rules.Select(r => r.Id), after.Rules.Select(r => r.Id));
        Assert.Empty(after.Baselines);
    }

    [Fact]
    public void FutureSchemaCannotBeSilentlyOverwrittenOrCleared()
    {
        Store.Save(Preview.Demo().Data);
        Execute("PRAGMA user_version = 100");
        Assert.Throws<InvalidDataException>(() => Store.Save(Preview.Demo().Data));
        Assert.Throws<InvalidDataException>(() => Store.Load());
        Assert.Throws<InvalidDataException>(() => Store.Clear());
        Execute("PRAGMA user_version = 1");
        Assert.NotNull(Store.Load());
    }

    [Fact]
    public void CannotInterpretPartialDatabaseAsSuccessfulImport()
    {
        Store.Save(Preview.Demo().Data);
        Execute("DELETE FROM rules WHERE ordinal=1");
        Assert.Throws<InvalidDataException>(() => Store.Load());
    }

    [Theory]
    [InlineData("DELETE FROM snapshot")]
    [InlineData("DELETE FROM snapshot; DELETE FROM rules")]
    [InlineData("DELETE FROM snapshot; DELETE FROM baselines")]
    [InlineData("UPDATE snapshot SET payload='{'")]
    [InlineData("UPDATE rules SET ordinal=9")]
    [InlineData("UPDATE baselines SET ordinal=-1")]
    [InlineData("UPDATE rules SET module=42")]
    [InlineData("UPDATE rules SET module=1")]
    [InlineData("""UPDATE baselines SET payload=replace(payload, '"Exists":false,', '')""")]
    [InlineData("""UPDATE baselines SET payload=replace(payload, '"Exists":false', '"Exists":null')""")]
    [InlineData("""UPDATE baselines SET payload=replace(payload, '"Exists":false', '"Exists":true,"Exists":false')""")]
    public void RejectsDamagedSnapshotButPreservesExplicitAbsence(string damage)
    {
        var rule = new CustomRegistryRule { KeyPatterns = [@"HKCU\Software\Example"], ValueName = "Color" };
        var baseline = new BaselineRecord
        {
            RuleId = rule.Id, KeyPath = rule.KeyPatterns[0], ValueName = rule.ValueName, Exists = false
        };
        Store.Save(new PreviewData("offline", [rule], [baseline], null, []));
        var original = Assert.IsType<PreviewData>(Store.Load());
        Assert.False(Assert.Single(original.Baselines).Exists);

        Execute(damage);
        Assert.Throws<InvalidDataException>(() => Store.Load());
    }

    [Fact]
    public void EmptySnapshotStillRequiresExplicitCounts()
    {
        Store.Save(new PreviewData("empty", [], [], null, []));
        Assert.NotNull(Store.Load());
        Execute("""UPDATE snapshot SET payload='{"SourceName":"empty","Settings":null,"Warnings":[]}'""");
        Assert.Throws<InvalidDataException>(() => Store.Load());
    }

    private void Execute(string sql)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Store.DatabasePath, Pooling = false
        }.ToString());
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    [Fact]
    public void MarkdownDoesNotOverwriteOrIncludeRawSettingsOrBaselineValues()
    {
        var row = new CustomRegistryRule { Name = "示例|<img>\n[link](test)", ValueName = "Color",
            KeyPatterns = [@"HKCU\Software\Example"], ExpectedData = "secretValue", MatchType = ValueMatchType.Exact };
        var data = new PreviewData("A", [row],
            [new BaselineRecord { RuleId = row.Id, Data = "secretBaseline" }],
            new AppSettings { OsOverride = OsFamily.Win10, ServiceAuthorizedSids = ["sensitive"] }, []);
        var report = Preview.Analyze(data);
        var path = Path.Combine(_folder, "preview.md");
        Preview.Export(report, path);
        var output = File.ReadAllText(path);
        Assert.Contains("Windows 10", output);
        Assert.Contains("示例", output);
        foreach (var hidden in new[] { "secretBaseline", "sensitive", "secretValue", "<img>", "[link]" })
            Assert.DoesNotContain(hidden, output);
        Assert.Throws<IOException>(() => Preview.Export(Preview.Demo(), path));
        Assert.Equal(output, File.ReadAllText(path));
        Assert.Throws<ArgumentException>(() => Preview.Export(report, Path.Combine(_folder, "rules.json")));
    }
}
