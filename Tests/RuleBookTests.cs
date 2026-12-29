using System.Text.Json;
using EverDefault.Core.Model;

namespace EverDefault.Next.Tests;

public sealed class RuleBookTests : IDisposable
{
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("edb-");
    private static string Fixture => Path.Combine(AppContext.BaseDirectory, "Fixtures", "v2");
    private string Temp(string name) => Path.Combine(_temp.FullName, name);
    private const string A = @"HKCU\Software\Example\Alpha";
    private const string B = @"HKCU\Software\Example\Beta";
    private const string C = @"HKCU\Software\Example\Gamma";
    private static readonly DateTime Later = new(2034, 1, 2, 3, 4, 5, DateTimeKind.Utc);
    public void Dispose() => _temp.Delete(true);

    private static PreviewData Book()
    {
        var rule = new CustomRegistryRule
        {
            KeyPatterns = [A, B], ValueName = "Color", Name = "主题", Priority = 45, PausedUntilUtc = Later
        };
        return RuleBook.Put(RuleBook.New(), rule) with
        {
            Baselines =
            [
                new() { RuleId = rule.Id, KeyPath = A, ValueName = "color", Exists = true, ValueKind = "String", Data = "" },
                new() { RuleId = rule.Id, KeyPath = B, ValueName = "Color", Exists = false }
            ]
        };
    }

    [Fact]
    public void EditsDoNotShareMutableRulesSettingsOrBaselineRecords()
    {
        var original = Book();
        var app = new DefaultAppRule
        {
            Extensions = [".pdf"], ProgIdMap = new() { [".pdf"] = "Reader" }, ManageOpenWith = false,
            Protocols = ["test"], ProtocolProgId = "Demo"
        };
        var added = RuleBook.Put(original, app);
        app.ProgIdMap.Clear();
        app.Protocols.Clear();
        var saved = Assert.IsType<DefaultAppRule>(added.Rules[1]);
        Assert.Equal("Reader", saved.ProgIdMap[".pdf"]);
        Assert.Equal("test", Assert.Single(saved.Protocols));
        Assert.False(saved.ManageOpenWith);
        var copy = RuleBook.SetEnabled(added, app.Id, false);
        Assert.False(copy.Rules[1].Enabled);
        Assert.True(saved.Enabled);
        Assert.IsType<DefaultAppRule>(copy.Rules[1]).Extensions.Clear();
        copy.Baselines[0].Data = "other";
        copy.Settings!.ServiceAuthorizedSids.Add("new");
        Assert.Single(saved.Extensions);
        Assert.Equal("", added.Baselines[0].Data);
        Assert.Empty(added.Settings!.ServiceAuthorizedSids);
        Assert.Single(original.Rules);
        var remaining = RuleBook.Remove(copy, original.Rules[0].Id);
        Assert.Equal(app.Id, Assert.Single(remaining.Rules).Id);
        Assert.Empty(remaining.Baselines);
    }

    [Fact]
    public void OnlyCommonTargetsKeepBaselinesAndMovingBackCannotReviveOldOnes()
    {
        var original = Book();
        var rule = Assert.IsType<CustomRegistryRule>(RuleBook.Clone(original.Rules[0]));
        rule.Name = "修改名称";
        rule.PausedUntilUtc = null;
        rule.CreatedUtc = Later;
        var renamed = RuleBook.Put(original, rule);
        Assert.Equal(2, renamed.Baselines.Count);
        Assert.Equal(Later, renamed.Rules[0].PausedUntilUtc);
        Assert.Equal(original.Rules[0].CreatedUtc, renamed.Rules[0].CreatedUtc);
        Assert.Equal(45, renamed.Rules[0].Priority);

        rule.KeyPatterns = [@"HKEY_CURRENT_USER\Software\Example\ALPHA", C];
        var moved = RuleBook.Put(renamed, rule);
        Assert.Equal(A, Assert.Single(moved.Baselines).KeyPath);
        Assert.Equal(A, Assert.Single(RuleBook.Put(moved, original.Rules[0]).Baselines).KeyPath);
        rule.ValueName = "Font";
        Assert.Empty(RuleBook.Put(moved, rule).Baselines);
        Assert.Equal(2, original.Baselines.Count);
    }

    [Fact]
    public void PausingAndResumingAtEachScopeIsIndependent()
    {
        var book = Book();
        var id = book.Rules[0].Id;
        var global = RuleBook.Pause(book, null, Later.AddDays(1));
        var local = RuleBook.Pause(global, id, null);
        Assert.Null(book.Settings!.PauseUntilUtc);
        Assert.Equal(Later, global.Rules[0].PausedUntilUtc);
        Assert.Equal(Later.AddDays(1), local.Settings!.PauseUntilUtc);
        Assert.Null(local.Rules[0].PausedUntilUtc);
        var disabled = RuleBook.SetMonitoring(RuleBook.Pause(local, null, null), false);
        Assert.False(disabled.Settings!.MonitoringEnabled);
        Assert.Null(disabled.Settings.PauseUntilUtc);
        Assert.True(disabled.Rules[0].Enabled);
        Assert.Throws<InvalidDataException>(() => RuleBook.Pause(book, id, Later.ToLocalTime()));
    }

    [Fact]
    public void MergeRetainsCurrentSettingsRejectsIdCollisionsAndIsolatesBaselines()
    {
        var first = RuleBook.SetMonitoring(Book(), false);
        var second = Book();
        var combined = RuleBook.Merge(first, second);
        Assert.False(combined.Settings!.MonitoringEnabled);
        Assert.Equal(4, combined.Baselines.Count);
        Assert.Equal(second.Rules[0].Id, combined.Rules[1].Id);
        var reduced = RuleBook.Remove(combined, first.Rules[0].Id);
        Assert.Equal(2, reduced.Baselines.Count);
        Assert.All(reduced.Baselines, b => Assert.Equal(second.Rules[0].Id, b.RuleId));
        Assert.Throws<InvalidDataException>(() => RuleBook.Merge(first, first));
        var orphan = second with { Rules = [] };
        Assert.Throws<InvalidDataException>(() => RuleBook.Merge(second, orphan));
    }

    [Fact]
    public void InvalidIdsModulesAndEnumsCannotSilentlyReplaceARule()
    {
        var data = Book();
        var id = data.Rules[0].Id;
        Assert.Throws<InvalidDataException>(() => RuleBook.Remove(data, Guid.NewGuid()));
        Assert.Throws<InvalidDataException>(() => RuleBook.SetEnabled(data, Guid.Empty, false));
        Assert.Throws<InvalidDataException>(() => RuleBook.Put(data, new NameSpaceRule { Id = id }));
        Assert.Throws<InvalidDataException>(() => RuleBook.Put(data, new DefaultAppRule { Id = Guid.Empty }));
        Assert.Throws<InvalidDataException>(() => RuleBook.Put(data, new DefaultAppRule { Mode = (RuleMode)999 }));
        var duplicate = data with { Rules = [data.Rules[0], data.Rules[0]] };
        Assert.Throws<InvalidDataException>(() => RuleBook.Pause(duplicate, id, null));
        Assert.Throws<InvalidDataException>(() => RuleBook.Export(duplicate, Temp("bad.json")));
        Assert.False(File.Exists(Temp("bad.json")));
    }

    [Fact]
    public void ExportMatchesOriginalV1MapperAndNeverOverwrites()
    {
        var old = LegacyReader.Read(Fixture);
        var path = Temp("export.json");
        RuleBook.Export(RuleBook.Pause(old, old.Rules[0].Id, Later), path);
        var text = File.ReadAllText(path);
        Assert.DoesNotContain("$type", text);
        Assert.DoesNotContain("PausedUntilUtc", text);
        var doc = JsonSerializer.Deserialize<RuleDocument>(text)!;
        Assert.Equal(1, doc.Version);
        Assert.Equal(JsonSerializer.Serialize(RuleDocumentMapper.ToDocument(old.Rules).Rules),
            JsonSerializer.Serialize(doc.Rules));
        var roundtrip = LegacyReader.Read(path);
        Assert.Equal(old.Rules.Select(r => r.Module), roundtrip.Rules.Select(r => r.Module));
        Assert.NotEqual(old.Rules[0].Id, roundtrip.Rules[0].Id);
        Assert.Empty(roundtrip.Baselines);
        Assert.Null(roundtrip.Settings);
        Assert.Throws<IOException>(() => RuleBook.Export(RuleBook.New(), path));
        Assert.Equal(text, File.ReadAllText(path));
        Assert.Single(_temp.GetFiles());
    }

    [Fact]
    public void EditorFieldsRoundTripThroughBothTheArchiveAndReadableV1Document()
    {
        var app = new RuleDraft
        {
            Name = "图片查看器", AppName = "查看器", AppPath = @"C:\Apps\Viewer.exe",
            Extensions = "png,jpg", Mappings = ".png=Demo.Png", ProgId = "Demo.Image",
            Protocols = "viewer", ProtocolProgId = "Demo.Link", Mode = RuleMode.Schedule,
            Interval = "17", Priority = "-12", MinOs = OsFamily.Win10
        }.Build();
        var setting = new RuleDraft
        {
            Module = RuleModule.CustomRegistry, Name = "配色", Keys = A, ValueName = "Color",
            Kind = "String", Data = "", Action = RuleAction.Restore, Mode = RuleMode.Manual
        }.Build();
        var explorer = new RuleDraft
        {
            Module = RuleModule.NameSpace, Name = "云盘", EntryPaths = B, EntryId = Guid.NewGuid().ToString("B")
        }.Build();
        var book = RuleBook.Put(RuleBook.Put(RuleBook.Put(RuleBook.New(), app), setting), explorer);
        var version = new EditionWriter(Temp("archive")).Save(book);
        var saved = new HandoverStore(Temp("archive")).Load(version);
        var path = Temp("rules.json");
        RuleBook.Export(saved, path);
        var text = File.ReadAllText(path);
        Assert.Contains("图片查看器", text);
        Assert.Contains("\n  \"Version\"", text);
        var portable = LegacyReader.Read(path);
        var expected = JsonSerializer.Serialize(RuleDocumentMapper.ToDocument([app, setting, explorer]).Rules);
        Assert.Equal(expected, JsonSerializer.Serialize(RuleDocumentMapper.ToDocument(saved.Rules).Rules));
        Assert.Equal(expected, JsonSerializer.Serialize(RuleDocumentMapper.ToDocument(portable.Rules).Rules));
    }

    [Fact]
    public void EmptyAndPortableBooksBecomeNewVersionsWithNoInventedBaseline()
    {
        var writer = new EditionWriter(Temp("library"));
        var store = new HandoverStore(Temp("library"));
        var empty = writer.Save(RuleBook.New());
        Assert.Empty(store.Load(empty).Rules);
        var imported = LegacyReader.Read(Path.Combine(Fixture, "backup.json"));
        var edition = store.Load(writer.Save(imported));
        Assert.Equal(imported.Rules.Select(r => r.Id), edition.Rules.Select(r => r.Id));
        Assert.True(edition.Settings!.MonitoringEnabled);
        Assert.Empty(edition.Baselines);
        Assert.Null(imported.Settings);
        Assert.Equal(2, store.Versions().Count);
    }

    [Fact]
    public void DerivedEditionPreservesSidecarsAndTheParentCanStillBeExportedByteForByte()
    {
        var folder = Directory.CreateDirectory(Temp("source")).FullName;
        foreach (var file in Directory.GetFiles(Fixture))
            File.Copy(file, Path.Combine(folder, Path.GetFileName(file)));
        var logs = Directory.CreateDirectory(Path.Combine(folder, "logs"));
        logs.CreateSubdirectory("empty");
        byte[] log = [0, 1, 255, 254];
        File.WriteAllBytes(Path.Combine(logs.FullName, "extra.bin"), log);
        var store = new HandoverStore(Temp("library"));
        var original = store.Capture(folder);
        var data = store.Load(original);
        var edited = RuleBook.Pause(data, data.Rules[0].Id, Later);
        var version = new EditionWriter(Temp("library")).Save(edited, original);
        Assert.NotEqual(original, version);
        Assert.Null(store.Load(original).Rules[0].PausedUntilUtc);
        store.Export(original, Temp("old"));
        store.Export(version, Temp("new"));
        foreach (var path in Directory.GetFiles(folder))
            Assert.Equal(File.ReadAllBytes(path), File.ReadAllBytes(Path.Combine(Temp("old"), Path.GetFileName(path))));
        Assert.Equal(log, File.ReadAllBytes(Path.Combine(Temp("new"), "logs", "extra.bin")));
        Assert.True(Directory.Exists(Path.Combine(Temp("new"), "logs", "empty")));
        var saved = LegacyReader.Read(Temp("new"));
        Assert.Equal(Later, saved.Rules[0].PausedUntilUtc);
        Assert.Equal(data.Rules.Select(r => r.Id), saved.Rules.Select(r => r.Id));
        Assert.Equal(JsonSerializer.Serialize(data.Settings), JsonSerializer.Serialize(saved.Settings));
        Assert.Equal(JsonSerializer.Serialize(data.Baselines), JsonSerializer.Serialize(saved.Baselines));
        foreach (var name in new[] { "rules.json", "settings.json", "baselines.json" })
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(Temp("new"), name)));
            var first = doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement[0] : doc.RootElement;
            Assert.Equal("$type", first.EnumerateObject().First().Name);
            Assert.EndsWith(", EverDefault.Core", first.GetProperty("$type").GetString());
        }
    }

    [Fact]
    public void FailedSaveCannotPublishOrMutateAnExistingVersion()
    {
        var writer = new EditionWriter(Temp("library"));
        var store = new HandoverStore(Temp("library"));
        var book = Book();
        var original = writer.Save(book);
        Assert.Throws<InvalidDataException>(() => writer.Save(book, "../wrong"));
        var malformed = book with { Rules = [] };
        Assert.Throws<InvalidDataException>(() => writer.Save(malformed, original));
        Assert.Equal(original, Assert.Single(store.Versions()));
        var saved = store.Load(original);
        Assert.Equal("", saved.Baselines[0].Data);
        Assert.True(saved.Baselines[0].Exists);
        Assert.False(saved.Baselines[1].Exists);
    }
}
