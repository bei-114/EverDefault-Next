using System.Text.Json;
using EverDefault.Core.Model;

namespace EverDefault.Next.Tests;

public sealed class Legacy21Tests : IDisposable
{
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("edn-21-");
    private string Source => Path.Combine(_temp.FullName, "source");
    private string FileAt(string name) => Path.Combine(Source, name);

    public Legacy21Tests()
    {
        WorkerEngineTests.WriteLegacy(Source);
        File.WriteAllText(FileAt("settings.json"), """{"MonitoringEnabled":true}""");
        File.WriteAllText(FileAt("baselines.json"), "[]");
    }

    public void Dispose() => _temp.Delete(true);

    [Fact]
    public void UpstreamV21PortableBackupRetainsAllTargetsInOrder()
    {
        // Written by 2.x RuleBackupFile.Write at f2fdef5 using .NET Framework and synthetic data.
        var input = Path.Combine(AppContext.BaseDirectory, "Fixtures", "v21", "portable.json");
        var data = LegacyReader.Read(input);
        var apps = data.Rules.OfType<DefaultAppRule>().ToArray();
        Assert.Equal(6, apps.Length);
        Assert.Equal(35, apps.Sum(a => a.Extensions.Count));
        Assert.Equal(3, apps.Sum(a => a.Protocols.Count));
        Assert.Equal(8, data.Rules.Count);
        var output = FileAt("out.json");
        RuleBook.Export(data, output);
        var expected = JsonSerializer.Deserialize<RuleDocument>(File.ReadAllText(input))!.Rules;
        var actual = JsonSerializer.Deserialize<RuleDocument>(File.ReadAllText(output))!.Rules;
        Assert.Equal(JsonSerializer.Serialize(expected), JsonSerializer.Serialize(actual));
    }

    [Fact]
    public void UnfinishedPairCannotBeReadArchivedOrAuthorized()
    {
        var store = new HandoverStore(Path.Combine(_temp.FullName, "next"));
        Assert.Null(WorkerScope.Inspect(true, true, Source).BlockReason);
        File.WriteAllText(FileAt("rules.json.pending"), """{"Version":1,"Id":"synthetic"}""");
        var original = Directory.GetFiles(Source).ToDictionary(f => f, File.ReadAllBytes);
        Assert.Throws<InvalidDataException>(() => LegacyReader.Read(Source));
        Assert.Throws<InvalidDataException>(() => store.Capture(Source));
        Assert.Empty(store.Versions());
        Assert.NotNull(WorkerScope.Inspect(true, true, Source).BlockReason);
        foreach (var pair in original) Assert.Equal(pair.Value, File.ReadAllBytes(pair.Key));
        File.Delete(FileAt("rules.json.pending"));
        Assert.Equal(6, store.Load(store.Capture(Source)).Rules.Count);
        Assert.Null(WorkerScope.Inspect(true, true, Source).BlockReason);
    }

    [Fact]
    public void OnlyHeldPairLockBlocksReaders()
    {
        var path = FileAt("rules.json.pair.lock");
        using (File.Open(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.NotNull(WorkerScope.Inspect(true, true, Source).BlockReason);
            Assert.ThrowsAny<IOException>(() => LegacyReader.Read(Source));
        }
        Assert.True(File.Exists(path));
        Assert.Null(WorkerScope.Inspect(true, true, Source).BlockReason);
        Assert.Equal(6, LegacyReader.Read(Source).Rules.Count);
        Assert.Empty(File.ReadAllBytes(path));
    }

    [Fact]
    public void SameLengthSameTimestampCannotReuseOldDecision()
    {
        var path = FileAt("rules.json");
        var date = File.GetLastWriteTimeUtc(path);
        var original = File.ReadAllText(path);
        Assert.Null(WorkerScope.Inspect(true, true, Source).BlockReason);
        File.WriteAllText(path, original.Replace("\"Module\":1", "\"Module\":3"));
        File.SetLastWriteTimeUtc(path, date);
        Assert.NotNull(WorkerScope.Inspect(true, true, Source).BlockReason);
        File.WriteAllText(path, original);
        File.SetLastWriteTimeUtc(path, date);
        Assert.Null(WorkerScope.Inspect(true, true, Source).BlockReason);
    }

    [Fact]
    public void ValidLargeRuleSetWorksAndLastRuleIsStillChecked()
    {
        var path = FileAt("rules.json");
        var data = Enumerable.Range(0, 10000).Select(i => new Dictionary<string, object> {
            ["$type"] = "EverDefault.Core.Model.DefaultAppRule, EverDefault.Core",
            ["Module"] = 1, ["Id"] = Guid.NewGuid(), ["Name"] = "Demo-" + i, ["Enabled"] = true,
            ["Extensions"] = new [] { ".demo" + i }, ["ProgId"] = "Demo.Reader"
        }).ToList();
        File.WriteAllText(path, JsonSerializer.Serialize(data));
        Assert.True(new FileInfo(path).Length > 524288);
        Assert.Equal(10000, WorkerScope.Inspect(true, true, Source).CheckedRuleCount);
        Assert.Equal(10000, WorkerScope.Inspect(true, true, Source).CheckedRuleCount);
        data[^1]["Module"] = 3;
        File.WriteAllText(path, JsonSerializer.Serialize(data));
        Assert.NotNull(WorkerScope.Inspect(true, true, Source).BlockReason);
        data[^1]["Module"] = 1;
        data.Add(new(data[^1]) { ["Id"] = Guid.NewGuid() });
        File.WriteAllText(path, JsonSerializer.Serialize(data));
        Assert.NotNull(WorkerScope.Inspect(true, true, Source).BlockReason);
    }

    [Fact]
    public void ExportCannotPublishAFileRejectedByTheNewBackupReader()
    {
        var source = RuleBook.New() with { Rules = [new DefaultAppRule { Extensions = [".demo"], ProgId = "Demo" },
            new CustomRegistryRule { Name = "Incomplete", KeyPatterns = [] }] };
        var path = FileAt("out.json");
        var ex = Assert.Throws<InvalidDataException>(() => RuleBook.Export(source, path));
        Assert.Contains("2", ex.Message);
        Assert.False(File.Exists(path));
        Assert.Equal(3, Directory.GetFiles(Source).Length);
    }

    [Fact]
    public void AllEditableRuleCollectionsAreIndependentAndMetadataSurvives()
    {
        RuleBase[] rows = [
            new DefaultAppRule { Extensions = [".a"], Protocols = ["demo"], ProgIdMap = new() { [".a"] = "Demo" },
                AppPath = "test.exe", ProtocolProgId = "Example", ManageOpenWith = false, ManageFileAssociation = false },
            new NameSpaceRule { PathPatterns = ["example"], MatchPattern = "item", RefreshShell = true },
            new CustomRegistryRule { KeyPatterns = ["test"], ValueName = "Color", ExpectedData = "blue",
                ExpectedKind = "String", PolicyKey = "test", OnMismatch = RuleAction.LogOnly }
        ];
        foreach (var row in rows)
        {
            row.Name = "test";
            row.Priority = 37;
            row.PausedUntilUtc = DateTime.UtcNow.AddDays(1);
            var copy = RuleBook.Clone(row);
            Assert.Equal(JsonSerializer.Serialize((object)row), JsonSerializer.Serialize((object)copy));
            foreach (var p in row.GetType().GetProperties().Where(p => !p.PropertyType.IsValueType && p.PropertyType != typeof(string)))
                Assert.NotSame(p.GetValue(row), p.GetValue(copy));
        }
    }

    [Fact]
    public void PortableReaderBoundsCollectionsAndNormalizesProtocolOrder()
    {
        var path = FileAt("v1.json");
        string Payload(int count) => JsonSerializer.Serialize(new { Version = 1, Rules = new[] {
            new { Kind = "DefaultApp", Protocols = new [] { "demo", "other", "DEMO" },
                Extensions = Enumerable.Range(0, count).Select(i => ".test" + i), ProgId = "Demo.Viewer" } } });
        File.WriteAllText(path, Payload(4096));
        var valid = Assert.IsType<DefaultAppRule>(Assert.Single(LegacyReader.Read(path).Rules));
        Assert.Equal(4096, valid.Extensions.Count);
        Assert.Equal(new[] { "demo", "other" }, valid.Protocols);
        File.WriteAllText(path, Payload(4097));
        Assert.Throws<InvalidDataException>(() => LegacyReader.Read(path));
    }

    [Theory]
    [InlineData("""{"Rules":[]}""")]
    [InlineData("""{"Version":1}""")]
    [InlineData("""{"Version":1,"Rules":[],"Extra":0}""")]
    [InlineData("""{"Version":1,"Rules":[{"Kind":"DefaultApp","Enabled":false,"Enabled":true}]}""")]
    [InlineData("""{"Version":1,"Rules":[{"Kind":"DefaultApp","ProgIdMap":{"a":"A","a":"B"}}]}""")]
    [InlineData("""{"Version":1,"Rules":[{"Kind":"DefaultApp","ProgIdMap":{".A":"A","a":"B"}}]}""")]
    [InlineData("""{"Version":1,"Rules":[{"Kind":"DefaultApp","ProgIdMap":{"a":null}}]}""")]
    public void PortableReaderRejectsMissingDuplicateOrUnexpectedFields(string json)
    {
        var file = FileAt("v1.json");
        File.WriteAllText(file, json);
        Assert.Throws<InvalidDataException>(() => LegacyReader.Read(file));
    }

    [Fact]
    public void OfflineTimesAndBaselineTimesUseUtc()
    {
        const string offset = "2032-04-01T08:00:00+08:00";
        var id = Guid.NewGuid();
        File.WriteAllText(FileAt("rules.json"), $$"""
            [{"$type":"EverDefault.Core.Model.CustomRegistryRule, EverDefault.Core","Id":"{{id}}",
              "CreatedUtc":"{{offset}}","UpdatedUtc":"{{offset}}","KeyPatterns":["HKCU\\Software\\Demo"]}]
            """);
        File.WriteAllText(FileAt("baselines.json"), $$"""
            [{"RuleId":"{{id}}","KeyPath":"HKCU\\Software\\Demo","Exists":false,
              "CapturedUtc":"{{offset}}","KeyLastWriteTimeUtc":12345}]
            """);
        var report = LegacyReader.Read(Source);
        var rule = Assert.Single(report.Rules);
        var row = Assert.Single(report.Baselines);
        var expected = new DateTime(2032,4,1,0,0,0,DateTimeKind.Utc);
        Assert.Equal(12345L, row.KeyLastWriteTimeUtc);
        foreach (var time in new[] { rule.CreatedUtc, rule.UpdatedUtc, row.CapturedUtc })
        {
            Assert.Equal(DateTimeKind.Utc, time.Kind);
            Assert.Equal(expected, time);
        }
    }
}
