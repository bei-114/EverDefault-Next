using System.Text;
using System.Text.Json;
using EverDefault.Core.Model;

namespace EverDefault.Next.Tests;

public sealed class LegacyReaderTests : IDisposable
{
    private readonly DirectoryInfo _copy = Directory.CreateTempSubdirectory("ever-next-legacy-");
    private const string RuleId = "eb5c2180-ff1f-46d9-bb00-b4fe11c6af6f";
    private const string Custom = """
        {
          "$type": "EverDefault.Core.Model.CustomRegistryRule, EverDefault.Core",
          "Id": "eb5c2180-ff1f-46d9-bb00-b4fe11c6af6f",
          "Module": 3, "Mode": 1, "Action": 1, "OnMismatch": 1,
          "PausedUntilUtc": "2032-04-01T00:00:00Z",
          "KeyPatterns": ["HKCU\\Software\\Example"], "ValueName": "", "MatchType": 0
        }
        """;

    private string Write(string file, string json)
    {
        var path = Path.Combine(_copy.FullName, file);
        File.WriteAllText(path, json);
        return path;
    }

    public void Dispose() => _copy.Delete(recursive: true);

    [Fact]
    public void OffsetPauseDeadlinesAreNormalizedToUtc()
    {
        Write("rules.json", "[" + Custom.Replace("00:00:00Z", "08:00:00+08:00") + "]");
        Write("settings.json", """{"MonitoringEnabled":true,"PauseUntilUtc":"2032-03-31T20:00:00-04:00"}""");
        var data = LegacyReader.Read(_copy.FullName);
        var midnight = new DateTime(2032, 4, 1, 0, 0, 0, DateTimeKind.Utc);
        Assert.Equal(midnight, data.Settings!.PauseUntilUtc);
        Assert.Equal(midnight, data.Rules[0].PausedUntilUtc);
        Assert.Equal(DateTimeKind.Utc, data.Rules[0].PausedUntilUtc!.Value.Kind);
    }

    [Fact]
    public void OriginalNet48SerializerFixturesPreserveRuleOrderAndExplainMissingBaseline()
    {
        var folder = Path.Combine(AppContext.BaseDirectory, "Fixtures", "v2");
        var before = Directory.GetFiles(folder, "*.json").ToDictionary(p => p, File.ReadAllBytes);
        var offline = Preview.Open(folder);
        var backup = Preview.Open(Path.Combine(folder, "backup.json"));
        Assert.Equal(offline.Rows.Select(row => row.Name), backup.Rows.Select(row => row.Name));
        Assert.Equal(new[] { ReviewState.Conflict, ReviewState.Conflict, ReviewState.Review,
            ReviewState.Ready }, offline.Rows.Select(row => row.State));
        Assert.Equal(offline.Rows[3].Id, Assert.Single(offline.Data.Baselines).RuleId);
        Assert.Empty(backup.Data.Baselines);
        Assert.Equal(ReviewState.Review, backup.Rows[3].State);
        Assert.Contains("基线", backup.Rows[3].Reason);
        foreach (var (file, contents) in before)
            Assert.Equal(contents, File.ReadAllBytes(file));
    }

    [Fact]
    public void LockedBaselineIsNotTreatedAsMissing()
    {
        Write("rules.json", $"[{Custom}]");
        var path = Write("baselines.json", "[]");
        using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.Throws<IOException>(() => LegacyReader.Read(_copy.FullName));
        Assert.Empty(LegacyReader.Read(_copy.FullName).Baselines);
        Assert.Equal("[]", File.ReadAllText(path));
    }

    [Fact]
    public void OfflineMapsAndExtraTargetsSurvivePreviewAndExport()
    {
        Write("rules.json", """
            [{"$type":"EverDefault.Core.Model.DefaultAppRule, EverDefault.Core",
              "Id":"6e9617bb-436d-4a17-9845-ca607329fe40", "Module":1,
              "Extensions":[".a",".b",".c",".d",".e"], "ProgId":"Default.Reader",
              "ProgIdMap":{"A":"First.Reader",".D":"Fourth.Reader"},
              "Protocols":["mailto"],"ProtocolProgId":"Mail.Reader"}]
            """);
        var report = Preview.Open(_copy.FullName);
        var row = Assert.Single(report.Rows);
        Assert.Contains("First.Reader", row.Target);
        Assert.Contains(".d → Fourth.Reader", row.MoreTargets);
        Assert.Contains(".e → Default.Reader", row.MoreTargets);
        Assert.Contains("mailto → Mail.Reader", row.MoreTargets);
        var output = Path.Combine(_copy.FullName, "report.md");
        Preview.Export(report, output);
        Assert.Contains("Fourth.Reader", File.ReadAllText(output));
    }

    [Fact]
    public void ExportV1UsesNamesAndExplainsUnavailableState()
    {
        var source = new DefaultAppRule
        {
            Name = "图片",
            Extensions = [".png"],
            ProgIdMap = new() { [".png"] = "Example.Png" },
            PausedUntilUtc = DateTime.UtcNow.AddHours(1),
            Mode = RuleMode.Manual,
            ManageOpenWith = false
        };
        var doc = RuleDocumentMapper.ToDocument([source]);
        var path = Write("export.json", JsonSerializer.Serialize(doc));
        var before = File.ReadAllBytes(path);

        var data = LegacyReader.Read(path);

        Assert.Equal("export.json", data.SourceName);
        var app = Assert.IsType<DefaultAppRule>(Assert.Single(data.Rules));
        Assert.Equal("Example.Png", app.ProgIdMap[".png"]);
        Assert.False(app.ManageOpenWith);
        Assert.Equal(RuleMode.Manual, app.Mode);
        Assert.NotEqual(source.Id, app.Id);
        Assert.Null(app.PausedUntilUtc);
        Assert.Null(data.Settings);
        Assert.Empty(data.Baselines);
        Assert.Contains(data.Warnings, w => w.Contains("ID") && w.Contains("暂停"));
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    [Fact]
    public void ReadsOfflineNewtonsoftObjectsWithoutChangingIdsOrTouchingOtherFiles()
    {
        var path = Write("rules.json", $$$"""
            [
              {{{Custom}}},
              {"$type":"EverDefault.Core.Model.DefaultAppRule, EverDefault.Core",
               "Id":"6e9617bb-436d-4a17-9845-ca607329fe40","Module":1,
               "Extensions":[".txt"],"ProgIdMap":{".txt":"Example.Text"}},
              {"$type":"EverDefault.Core.Model.NameSpaceRule, EverDefault.Core",
               "Id":"83dc4321-1821-4c3a-be80-fb38c6ad5f36","Module":2,"MatchType":1,
               "MatchPattern":"Example","DeleteScope":1,"Action":2}
            ]
            """);
        Write("settings.json", """
            {"$type":"EverDefault.Core.Model.AppSettings, EverDefault.Core",
             "MonitoringEnabled":false,"Theme":2,"OsOverride":3,"TargetUserScope":0}
            """);
        Write("baselines.json", $$"""
            [{"$type":"EverDefault.Core.Model.BaselineRecord, EverDefault.Core",
              "RuleId":"{{RuleId}}","KeyPath":"HKCU\\Software\\Example","ValueName":"","Exists":false}]
            """);
        Write("changelog.json", "not a JSON document");
        var original = File.ReadAllBytes(path);

        var data = LegacyReader.Read(_copy.FullName + Path.DirectorySeparatorChar);

        Assert.Equal(_copy.Name, data.SourceName);
        var first = Assert.IsType<CustomRegistryRule>(data.Rules[0]);
        Assert.Equal(Guid.Parse(RuleId), first.Id);
        Assert.Equal(RuleMode.Schedule, first.Mode);
        Assert.Equal(2032, first.PausedUntilUtc?.Year);
        Assert.Equal("Example.Text", Assert.IsType<DefaultAppRule>(data.Rules[1]).ProgIdMap[".txt"]);
        Assert.Equal(NameSpaceDeleteScope.WithClsid, Assert.IsType<NameSpaceRule>(data.Rules[2]).DeleteScope);
        Assert.False(data.Settings!.MonitoringEnabled);
        Assert.Equal(ThemeMode.Dark, data.Settings.Theme);
        var baseline = Assert.Single(data.Baselines);
        Assert.Equal(first.Id, baseline.RuleId);
        Assert.False(baseline.Exists);
        Assert.Equal(original, File.ReadAllBytes(path));
    }

    [Fact]
    public void MissingOrEmptyBaselineNeverCreatesAnAbsentValue()
    {
        Write("rules.json", $"[{Custom}]");
        var missing = LegacyReader.Read(_copy.FullName);
        Assert.Empty(missing.Baselines);
        Assert.Null(missing.Settings);
        Assert.Contains(missing.Warnings, w => w.Contains("baselines.json"));
        Write("baselines.json", "[]");
        var empty = LegacyReader.Read(_copy.FullName);
        Assert.Empty(empty.Baselines);
        Assert.Contains(empty.Warnings, w => w.Contains("未知"));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"Version":2,"Rules":[]}""")]
    [InlineData("""{"Version":1,"Rules":[null]}""")]
    [InlineData("""{"Version":1,"Version":1,"Rules":[]}""")]
    [InlineData("""{"Version":1,"Rules":[{"Kind":"Unexpected"}]}""")]
    [InlineData("""{"Version":1,"Rules":[{"Kind":"DefaultApp","Mode":"Monitor, Manual"}]}""")]
    [InlineData("""{"Version":1,"Rules":[{"Kind":"CustomRegistry","OnMismatch":"99"}]}""")]
    [InlineData("""{"Version":1,"Rules":[{"Kind":"NameSpace","DeleteScope":"Oops"}]}""")]
    [InlineData("""{"Version":1,"Rules":[{"Kind":"DefaultApp","$type":"Other"}]}""")]
    [InlineData("""{"Version":1,"Rules":[{"Kind":"DefaultApp","ProgIdMap":{"$type":"Other"}}]}""")]
    public void RejectsBadExportRatherThanUsingMapperDefaults(string json)
    {
        var path = Write("export.json", json);
        Assert.Throws<InvalidDataException>(() => LegacyReader.Read(path));
        Assert.Equal(json, File.ReadAllText(path));
    }

    [Fact]
    public void RejectsDuplicateIdsUnknownTypesAndInconsistentMetadata()
    {
        foreach (var json in new[]
        {
            $"[{Custom},{Custom}]",
            "[" + Custom.Replace("CustomRegistryRule,", "OtherRule,") + "]",
            "[" + Custom.Replace(", EverDefault.Core", ", Other") + "]",
            "[" + Custom.Replace(RuleId, Guid.Empty.ToString()) + "]",
            "[" + Custom.Replace("\"Mode\": 1", "\"Mode\": 123") + "]",
            "[" + Custom.Replace("\"Module\": 3", "\"Module\": 2") + "]"
        })
        {
            Write("rules.json", json);
            Assert.Throws<InvalidDataException>(() => LegacyReader.Read(_copy.FullName));
        }
    }

    [Theory]
    [InlineData("settings.json", "")]
    [InlineData("settings.json", """{"MonitoringEnabled":true,"Theme":9}""")]
    [InlineData("settings.json", """{"$type":"Other","MonitoringEnabled":true}""")]
    [InlineData("baselines.json", "[")]
    [InlineData("baselines.json", """[{"RuleId":"eb5c2180-ff1f-46d9-bb00-b4fe11c6af6f","KeyPath":"test"}]""")]
    [InlineData("baselines.json", """[{"RuleId":"06098412-875b-4bde-9411-c8d72fb7dfad","KeyPath":"test","Exists":false}]""")]
    public void PresentButInvalidSidecarFailsWithoutQuarantine(string file, string json)
    {
        Write("rules.json", $"[{Custom}]");
        var path = Write(file, json);
        Assert.Throws<InvalidDataException>(() => LegacyReader.Read(_copy.FullName));
        Assert.Equal(json, File.ReadAllText(path));
        Assert.Empty(_copy.GetFiles("*.corrupt-*"));
    }

    [Fact]
    public void ReadsUtf8BomAndEnforcesSizeAndCountLimits()
    {
        var path = Write("export.json", "");
        File.WriteAllText(path, """{"Version":1,"Rules":[{"Kind":"DefaultApp","Extensions":[".pdf"],"ProgId":"A"}]}""",
            new UTF8Encoding(true));
        Assert.Single(LegacyReader.Read(path).Rules);
        using (var stream = File.OpenWrite(path))
            stream.SetLength(16 * 1024 * 1024 + 1);
        Assert.Throws<InvalidDataException>(() => LegacyReader.Read(path));

        var many = string.Join(",", Enumerable.Repeat("""{"Kind":"DefaultApp"}""", 10_001));
        Write("export.json", "{\"Version\":1,\"Rules\":[" + many + "]}");
        Assert.Throws<InvalidDataException>(() => LegacyReader.Read(path));
    }
}
